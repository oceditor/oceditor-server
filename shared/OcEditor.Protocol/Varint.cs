using OcEditor.Protocol.Generated;

namespace OcEditor.Protocol;

/// <summary>ULEB128 变长无符号整数，与 TS/Kotlin 实现逐字节一致；最多 5 字节且值不超过 2^32-1。</summary>
public static class Varint
{
    private static void Validate(ulong value)
    {
        if (value > ProtocolConstants.MaxVarintValue)
        {
            throw new ProtocolException($"ULEB128 超过 32 位上限：{value}");
        }
    }

    public static int Size(ulong value)
    {
        Validate(value);
        var size = 1;
        while (value >= 0x80)
        {
            value >>= 7;
            size++;
        }
        return size;
    }

    public static int Write(Span<byte> target, int offset, ulong value)
    {
        Validate(value);
        var cursor = offset;
        do
        {
            var current = (byte)(value & 0x7f);
            value >>= 7;
            target[cursor++] = value > 0 ? (byte)(current | 0x80) : current;
        }
        while (value > 0);
        return cursor - offset;
    }

    public static byte[] Encode(ulong value)
    {
        var buffer = new byte[Size(value)];
        Write(buffer, 0, value);
        return buffer;
    }

    public static ulong Read(byte[] data, ref int offset)
    {
        ulong result = 0;
        var shift = 0;
        for (var index = 0; index < ProtocolConstants.MaxVarintBytes; index++)
        {
            if (offset >= data.Length) throw new ProtocolException("ULEB128 数据截断");
            var current = data[offset++];
            result |= (ulong)(current & 0x7f) << shift;
            if (result > ProtocolConstants.MaxVarintValue)
            {
                throw new ProtocolException("ULEB128 超过 32 位上限");
            }
            if ((current & 0x80) == 0) return result;
            shift += 7;
        }
        throw new ProtocolException($"ULEB128 超过 {ProtocolConstants.MaxVarintBytes} 字节");
    }
}

public sealed class ProtocolException : Exception
{
    public string Code { get; }

    public ProtocolException(string message, string code = "invalid_frame") : base(message)
    {
        Code = code;
    }
}
