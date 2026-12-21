using System.IO.Compression;
using OcEditor.Protocol.Generated;

namespace OcEditor.Protocol;

/// <summary>协议帧级压缩（RFC1951 raw deflate）与压缩决策。</summary>
public static class CompressionCodec
{
    public static byte[] Compress(byte algorithm, byte[] data, int level = 6)
    {
        if (algorithm != ProtocolConstants.CompressionAlgorithms.Deflate)
        {
            throw new ProtocolException($"未实现的压缩算法：{algorithm}");
        }
        var compressionLevel = level switch
        {
            0 => CompressionLevel.NoCompression,
            <= 3 => CompressionLevel.Fastest,
            >= 8 => CompressionLevel.SmallestSize,
            _ => CompressionLevel.Optimal
        };
        using var output = new MemoryStream();
        using (var stream = new DeflateStream(output, compressionLevel, leaveOpen: true))
        {
            stream.Write(data, 0, data.Length);
        }
        return output.ToArray();
    }

    public static byte[] Decompress(byte algorithm, byte[] data, int expectedLength, int maxBytes = ProtocolConstants.MaxInflateBytes)
    {
        if (algorithm != ProtocolConstants.CompressionAlgorithms.Deflate)
        {
            throw new ProtocolException($"未实现的压缩算法：{algorithm}");
        }
        if (expectedLength < 0 || expectedLength > maxBytes)
        {
            throw new ProtocolException("解压后长度超过上限", "payload_too_large");
        }
        using var input = new MemoryStream(data);
        using var stream = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        // 有界流式解压：累计超过声明长度立即中止，不信任压缩流实际产物
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + read > expectedLength)
            {
                throw new ProtocolException($"解压后长度超过声明：> {expectedLength}");
            }
            output.Write(buffer, 0, read);
        }
        if (output.Length != expectedLength)
        {
            throw new ProtocolException($"解压后长度不符：期望 {expectedLength}，实际 {output.Length}");
        }
        return output.ToArray();
    }

    public static Frame MaybeCompress(
        Frame frame,
        byte algorithm = ProtocolConstants.CompressionAlgorithms.Deflate,
        int threshold = ProtocolConstants.CompressionDefaultThreshold,
        int minRatio = ProtocolConstants.CompressionDefaultMinRatio,
        int level = 6)
    {
        var payload = frame.Payload;
        var ext = frame.Ext ?? Array.Empty<byte>();
        var raw = new byte[payload.Length + ext.Length];
        Buffer.BlockCopy(payload, 0, raw, 0, payload.Length);
        Buffer.BlockCopy(ext, 0, raw, payload.Length, ext.Length);
        if (raw.Length < threshold) return frame;

        var compressed = Compress(algorithm, raw, level);
        // compMinRatio 语义：压缩后长度相对原文的最大百分比；夹到 [10,100]，不再接受“压胀”帧
        var effectiveMinRatio = Math.Clamp(minRatio, 10, 100);
        if (compressed.Length * 100 > raw.Length * effectiveMinRatio) return frame;

        return new Frame
        {
            Type = frame.Type,
            ConnEpoch = frame.ConnEpoch,
            OpId = frame.OpId,
            ReqId = frame.ReqId,
            CorrId = frame.CorrId,
            StreamId = frame.StreamId,
            Seq = frame.Seq,
            StatusCode = frame.StatusCode,
            UncompressedLen = raw.Length,
            ExtLen = ext.Length > 0 ? ext.Length : frame.ExtLen,
            Encoding = frame.Encoding,
            CompressionAlgorithm = algorithm,
            More = frame.More,
            Compressed = true,
            HasExt = ext.Length > 0,
            HasCrc32c = frame.HasCrc32c,
            HasStatus = frame.HasStatus,
            Idempotent = frame.Idempotent,
            Payload = compressed,
            Ext = null
        };
    }

    public static Frame Inflate(Frame frame)
    {
        if (!frame.Compressed) return frame;
        var raw = Decompress(frame.CompressionAlgorithm, frame.Payload, frame.UncompressedLen ?? 0);
        var extLength = frame.ExtLen ?? 0;
        var payloadLength = raw.Length - extLength;
        if (payloadLength < 0) throw new ProtocolException("解压后长度小于扩展段长度");

        var payload = new byte[payloadLength];
        Buffer.BlockCopy(raw, 0, payload, 0, payloadLength);
        byte[]? ext = null;
        if (extLength > 0)
        {
            ext = new byte[extLength];
            Buffer.BlockCopy(raw, payloadLength, ext, 0, extLength);
        }
        return new Frame
        {
            Type = frame.Type,
            ConnEpoch = frame.ConnEpoch,
            OpId = frame.OpId,
            ReqId = frame.ReqId,
            CorrId = frame.CorrId,
            StreamId = frame.StreamId,
            Seq = frame.Seq,
            StatusCode = frame.StatusCode,
            UncompressedLen = null,
            ExtLen = extLength > 0 ? extLength : null,
            Encoding = frame.Encoding,
            CompressionAlgorithm = frame.CompressionAlgorithm,
            More = frame.More,
            Compressed = false,
            HasExt = extLength > 0,
            HasCrc32c = frame.HasCrc32c,
            HasStatus = frame.HasStatus,
            Idempotent = frame.Idempotent,
            Payload = payload,
            Ext = ext
        };
    }
}
