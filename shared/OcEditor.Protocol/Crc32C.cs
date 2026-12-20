namespace OcEditor.Protocol;

/// <summary>CRC32C（Castagnoli，反射多项式 0x82F63B78）。</summary>
public static class Crc32C
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint index = 0; index < 256; index++)
        {
            var crc = index;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x82f63b78u : crc >> 1;
            }
            table[index] = crc;
        }
        return table;
    }

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = 0xffffffffu;
        foreach (var value in data)
        {
            crc = (crc >> 8) ^ Table[(crc ^ value) & 0xff];
        }
        return crc ^ 0xffffffffu;
    }

    public static uint Compute(byte[] data, int offset, int length)
        => Compute(new ReadOnlySpan<byte>(data, offset, length));
}
