using OcEditor.Protocol.Generated;

namespace OcEditor.Protocol;

public sealed class Frame
{
    public byte Type { get; set; }
    public uint ConnEpoch { get; set; }
    public uint OpId { get; set; }
    public uint ReqId { get; set; }
    public uint CorrId { get; set; }
    public uint? StreamId { get; set; }
    public uint? Seq { get; set; }
    public uint? StatusCode { get; set; }
    public int? UncompressedLen { get; set; }
    public int? ExtLen { get; set; }
    public byte Encoding { get; set; } = ProtocolConstants.Encodings.Cbor;
    public byte CompressionAlgorithm { get; set; } = ProtocolConstants.CompressionAlgorithms.None;
    public bool More { get; set; }
    public bool Compressed { get; set; }
    public bool HasExt { get; set; }
    public bool HasCrc32c { get; set; }
    public bool HasStatus { get; set; }
    public bool Idempotent { get; set; }
    public byte[] Payload { get; set; } = Array.Empty<byte>();
    public byte[]? Ext { get; set; }
}

/// <summary>帧解码上限配置：认证前收紧载荷/解压上限；JSON 仅调试允许；未协商压缩时拒绝压缩帧。</summary>
public sealed record FrameDecodeLimits
{
    public static readonly FrameDecodeLimits Default = new();

    public bool PreAuth { get; init; }
    public bool AllowJson { get; init; }
    public bool AllowCompressed { get; init; } = true;
}

public static class FrameCodec
{
    private const int HeaderBytes = 12;

    public static byte[] Encode(Frame frame)
    {
        if (!Enum.IsDefined(typeof(FrameTypeValues), (int)frame.Type))
        {
            throw new ProtocolException($"未知帧类型：{frame.Type}");
        }
        var hasExt = frame.HasExt || (frame.Ext?.Length ?? 0) > 0 || (frame.ExtLen ?? 0) > 0;
        var extLen = frame.Ext?.Length ?? frame.ExtLen ?? 0;
        var isStream = frame.Type == ProtocolConstants.FrameTypes.Stream;
        var payloadLimit = isStream ? ProtocolConstants.ChunkSize : ProtocolConstants.PayloadMaxBytes;
        if (frame.Payload.Length > payloadLimit)
        {
            throw new ProtocolException($"载荷超过上限：{frame.Payload.Length}", "payload_too_large");
        }
        if (extLen > ProtocolConstants.MaxExtBytes)
        {
            throw new ProtocolException("扩展段超过上限", "payload_too_large");
        }
        if (frame.Compressed && (frame.CompressionAlgorithm == ProtocolConstants.CompressionAlgorithms.None ||
                                frame.UncompressedLen is null))
        {
            throw new ProtocolException("压缩帧必须携带压缩算法与解压后长度");
        }
        if (!frame.Compressed && frame.UncompressedLen is not null)
        {
            throw new ProtocolException("非压缩帧不得携带解压后长度");
        }
        if (!frame.Compressed && extLen > 0 && (frame.Ext?.Length ?? 0) != extLen)
        {
            throw new ProtocolException("extLen 与实际扩展段长度不一致");
        }
        if (isStream && (frame.StreamId is null || frame.Seq is null))
        {
            throw new ProtocolException("STREAM 帧必须携带 streamId 与 seq");
        }
        if (frame.HasStatus && frame.StatusCode is null)
        {
            throw new ProtocolException("HAS_STATUS 置位但缺少状态码");
        }
        if (frame.Encoding is not (ProtocolConstants.Encodings.Cbor or ProtocolConstants.Encodings.Json or ProtocolConstants.Encodings.Raw))
        {
            throw new ProtocolException($"未知载荷编码：{frame.Encoding}");
        }
        if (frame.CompressionAlgorithm is not (ProtocolConstants.CompressionAlgorithms.None or ProtocolConstants.CompressionAlgorithms.Deflate))
        {
            throw new ProtocolException($"未知压缩算法：{frame.CompressionAlgorithm}");
        }

        byte flagsA = 0;
        if (frame.More) flagsA |= ProtocolConstants.FlagsA.More;
        if (frame.Compressed) flagsA |= ProtocolConstants.FlagsA.Compressed;
        if (hasExt) flagsA |= ProtocolConstants.FlagsA.HasExt;
        if (frame.HasCrc32c) flagsA |= ProtocolConstants.FlagsA.HasCrc32c;
        if (frame.HasStatus) flagsA |= ProtocolConstants.FlagsA.HasStatus;

        var flagsB = (byte)((frame.Encoding & 0b11) | ((frame.CompressionAlgorithm & 0b11) << 2));
        if (frame.Idempotent) flagsB |= 0b10000;

        var varints = new List<ulong> { frame.OpId, frame.ReqId, frame.CorrId };
        if (isStream)
        {
            varints.Add(frame.StreamId!.Value);
            varints.Add(frame.Seq!.Value);
        }
        if (frame.HasStatus) varints.Add(frame.StatusCode!.Value);
        varints.Add((ulong)frame.Payload.Length);
        if (hasExt) varints.Add((ulong)extLen);
        if (frame.Compressed) varints.Add((ulong)frame.UncompressedLen!.Value);

        var varintSize = varints.Sum(Varint.Size);
        var crcSize = frame.HasCrc32c ? 4 : 0;
        var total = HeaderBytes + varintSize + frame.Payload.Length + (frame.Ext?.Length ?? 0) + crcSize;
        var output = new byte[total];
        output[0] = ProtocolConstants.Magic0;
        output[1] = ProtocolConstants.Magic1;
        output[2] = ProtocolConstants.Major;
        output[3] = frame.Type;
        output[4] = flagsA;
        output[5] = flagsB;
        output[6] = 0;
        output[7] = 0;
        WriteUInt32(output, 8, frame.ConnEpoch);

        var cursor = HeaderBytes;
        foreach (var value in varints) cursor += Varint.Write(output, cursor, value);
        Buffer.BlockCopy(frame.Payload, 0, output, cursor, frame.Payload.Length);
        cursor += frame.Payload.Length;
        if (frame.Ext is { Length: > 0 } ext)
        {
            Buffer.BlockCopy(ext, 0, output, cursor, ext.Length);
            cursor += ext.Length;
        }
        if (frame.HasCrc32c)
        {
            var checksum = Crc32C.Compute(output, HeaderBytes + varintSize, frame.Payload.Length + extLen);
            WriteUInt32(output, cursor, checksum);
        }
        return output;
    }

    public static Frame Decode(byte[] data, FrameDecodeLimits? limits = null)
    {
        limits ??= FrameDecodeLimits.Default;
        if (data.Length < HeaderBytes) throw new ProtocolException("帧长度不足 12 字节");
        if (data[0] != ProtocolConstants.Magic0 || data[1] != ProtocolConstants.Magic1)
        {
            throw new ProtocolException("magic 不匹配");
        }
        if (data[2] != ProtocolConstants.Major) throw new ProtocolException($"不支持的协议版本：{data[2]}");
        var type = data[3];
        if (!Enum.IsDefined(typeof(FrameTypeValues), (int)type)) throw new ProtocolException($"未知帧类型：{type}");
        var flagsA = data[4];
        var flagsB = data[5];
        // flagsA bit5 为已废弃的 ACK_REQ，按保留位处理必须为 0
        if ((flagsA & 0b11100000) != 0) throw new ProtocolException("flagsA 保留位非 0");
        if ((flagsB & 0b11100000) != 0) throw new ProtocolException("flagsB 保留位非 0");
        if (data[6] != 0 || data[7] != 0) throw new ProtocolException("保留字节非 0");

        var encoding = (byte)(flagsB & 0b11);
        var compression = (byte)((flagsB >> 2) & 0b11);
        if (encoding is not (ProtocolConstants.Encodings.Cbor or ProtocolConstants.Encodings.Json or ProtocolConstants.Encodings.Raw))
        {
            throw new ProtocolException($"未知载荷编码：{encoding}");
        }
        if (encoding == ProtocolConstants.Encodings.Json && !limits.AllowJson)
        {
            throw new ProtocolException("JSON 编码仅限调试模式使用");
        }
        if (encoding == ProtocolConstants.Encodings.Raw &&
            type is not (ProtocolConstants.FrameTypes.Stream or ProtocolConstants.FrameTypes.Ext))
        {
            throw new ProtocolException("RAW 编码只能用于 STREAM/EXT 帧");
        }
        if (compression is not (ProtocolConstants.CompressionAlgorithms.None or ProtocolConstants.CompressionAlgorithms.Deflate))
        {
            throw new ProtocolException($"未知压缩算法：{compression}");
        }
        var connEpoch = ReadUInt32(data, 8);

        var more = (flagsA & ProtocolConstants.FlagsA.More) != 0;
        var compressed = (flagsA & ProtocolConstants.FlagsA.Compressed) != 0;
        var hasExt = (flagsA & ProtocolConstants.FlagsA.HasExt) != 0;
        var hasCrc32c = (flagsA & ProtocolConstants.FlagsA.HasCrc32c) != 0;
        var hasStatus = (flagsA & ProtocolConstants.FlagsA.HasStatus) != 0;
        var idempotent = (flagsB & 0b10000) != 0;
        var isStream = type == ProtocolConstants.FrameTypes.Stream;

        if (compressed && !limits.AllowCompressed) throw new ProtocolException("未协商压缩算法");
        if (isStream && compressed) throw new ProtocolException("分片帧不得压缩");
        if (type == ProtocolConstants.FrameTypes.Req && (more || hasStatus)) throw new ProtocolException("REQ 帧不得置 MORE/HAS_STATUS");
        if (type == ProtocolConstants.FrameTypes.Res && more) throw new ProtocolException("RES 帧不得置 MORE");
        if (isStream && hasStatus) throw new ProtocolException("STREAM 帧不得置 HAS_STATUS");
        if ((type is ProtocolConstants.FrameTypes.Hello or ProtocolConstants.FrameTypes.HelloAck
                or ProtocolConstants.FrameTypes.Ping or ProtocolConstants.FrameTypes.Pong
                or ProtocolConstants.FrameTypes.Bye) && (compressed || hasStatus || more))
        {
            throw new ProtocolException("握手/心跳/关闭帧不得置 COMPRESSED/HAS_STATUS/MORE");
        }

        var offset = HeaderBytes;
        var opId = (uint)Varint.Read(data, ref offset);
        var reqId = (uint)Varint.Read(data, ref offset);
        var corrId = (uint)Varint.Read(data, ref offset);
        uint? streamId = isStream ? (uint)Varint.Read(data, ref offset) : null;
        uint? seq = isStream ? (uint)Varint.Read(data, ref offset) : null;
        uint? statusCode = hasStatus ? (uint)Varint.Read(data, ref offset) : null;
        var payloadLenRaw = Varint.Read(data, ref offset);
        var extLenRaw = hasExt ? Varint.Read(data, ref offset) : 0UL;
        var uncompressedLenRaw = compressed ? Varint.Read(data, ref offset) : (ulong?)null;

        if (compressed && compression == ProtocolConstants.CompressionAlgorithms.None)
        {
            throw new ProtocolException("压缩帧缺少压缩算法");
        }
        var maxInflate = limits.PreAuth ? ProtocolConstants.PreAuthInflateMaxBytes : ProtocolConstants.MaxInflateBytes;
        if ((uncompressedLenRaw ?? 0UL) > (ulong)maxInflate)
        {
            throw new ProtocolException("解压后长度超过上限", "payload_too_large");
        }
        var payloadLimit = limits.PreAuth
            ? ProtocolConstants.PreAuthPayloadMaxBytes
            : isStream ? ProtocolConstants.ChunkSize : ProtocolConstants.PayloadMaxBytes;
        if (payloadLenRaw > (ulong)payloadLimit) throw new ProtocolException("载荷超过上限", "payload_too_large");
        var extLimit = limits.PreAuth
            ? ProtocolConstants.PreAuthPayloadMaxBytes
            : ProtocolConstants.MaxExtBytes;
        if (extLenRaw > (ulong)extLimit) throw new ProtocolException("扩展段超过上限", "payload_too_large");
        if (limits.PreAuth && payloadLenRaw + extLenRaw > (ulong)ProtocolConstants.PreAuthPayloadMaxBytes)
        {
            throw new ProtocolException("载荷超过上限", "payload_too_large");
        }
        // 所有长度均已通过上限校验，这里再做 checked 转换防止任何整数截断
        var payloadLen = checked((int)payloadLenRaw);
        var extLen = checked((int)extLenRaw);
        int? uncompressedLen = uncompressedLenRaw.HasValue ? checked((int)uncompressedLenRaw.Value) : null;

        var payloadStart = offset;
        var payloadEnd = payloadStart + payloadLen;
        var extEnd = payloadEnd + extLen;
        var crcEnd = extEnd + (hasCrc32c ? 4 : 0);
        if (crcEnd != data.Length)
        {
            throw new ProtocolException($"帧长度不一致：期望 {crcEnd}，实际 {data.Length}");
        }
        if (hasCrc32c)
        {
            var expected = ReadUInt32(data, extEnd);
            var actual = Crc32C.Compute(data, payloadStart, payloadLen + extLen);
            if (expected != actual) throw new ProtocolException("CRC32C 校验失败");
        }

        var payload = new byte[payloadLen];
        Buffer.BlockCopy(data, payloadStart, payload, 0, payloadLen);
        byte[]? ext = null;
        if (extLen > 0)
        {
            ext = new byte[extLen];
            Buffer.BlockCopy(data, payloadEnd, ext, 0, extLen);
        }

        return new Frame
        {
            Type = type,
            ConnEpoch = connEpoch,
            OpId = opId,
            ReqId = reqId,
            CorrId = corrId,
            StreamId = streamId,
            Seq = seq,
            StatusCode = statusCode,
            UncompressedLen = uncompressedLen,
            ExtLen = hasExt ? extLen : null,
            Encoding = encoding,
            CompressionAlgorithm = compression,
            More = more,
            Compressed = compressed,
            HasExt = hasExt,
            HasCrc32c = hasCrc32c,
            HasStatus = hasStatus,
            Idempotent = idempotent,
            Payload = payload,
            Ext = ext
        };
    }

    private static void WriteUInt32(byte[] target, int offset, uint value)
    {
        target[offset] = (byte)(value & 0xff);
        target[offset + 1] = (byte)((value >> 8) & 0xff);
        target[offset + 2] = (byte)((value >> 16) & 0xff);
        target[offset + 3] = (byte)((value >> 24) & 0xff);
    }

    private static uint ReadUInt32(byte[] source, int offset)
        => (uint)(source[offset] | (source[offset + 1] << 8) | (source[offset + 2] << 16) | (source[offset + 3] << 24));
}

/// <summary>仅为 Enum.IsDefined 提供枚举形态的帧类型（数值与 IDL 一致）。</summary>
public enum FrameTypeValues
{
    Hello = 1,
    HelloAck = 2,
    Req = 3,
    Res = 4,
    Event = 5,
    Stream = 6,
    Ping = 7,
    Pong = 8,
    Bye = 9,
    Ext = 10
}
