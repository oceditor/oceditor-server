namespace OcEditor.Protocol;

/// <summary>ULEB128 变长无符号整数，与 TS/Kotlin 实现逐字节一致。</summary>
public static class Varint
{
    public static int Size(ulong value)
    {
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
        for (var index = 0; index < 9; index++)
        {
            if (offset >= data.Length) throw new ProtocolException("ULEB128 数据截断");
            var current = data[offset++];
            result |= (ulong)(current & 0x7f) << shift;
            if ((current & 0x80) == 0) return result;
            shift += 7;
        }
        throw new ProtocolException("ULEB128 超过 9 字节");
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
