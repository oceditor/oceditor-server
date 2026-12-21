using System.Text;
using OcEditor.Protocol.Generated;

namespace OcEditor.Protocol;

/// <summary>解码后的业务对象：命名值 + 扩展段 + 未知整数键（原始字节透传）。</summary>
public sealed class CborObject
{
    public Dictionary<string, object?> Values { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, object?>? Extension { get; set; }
    public List<UnknownEntry> Unknown { get; } = new();
}

public readonly record struct UnknownEntry(int Key, byte[] Raw);

/// <summary>协议 v2 的 CBOR 子集：字段字典映射、确定性排序、未知字段透传。</summary>
public static class Cbor
{
    private const int MajorUint = 0;
    private const int MajorNint = 1;
    private const int MajorBytes = 2;
    private const int MajorText = 3;
    private const int MajorArray = 4;
    private const int MajorMap = 5;
    private const int MajorTag = 6;
    private static int MaxDepth => ProtocolConstants.MaxCborDepth;
    private static int MaxItems => ProtocolConstants.MaxCborContainerItems;
    private static int MaxStringBytes => ProtocolConstants.MaxCborStringBytes;

    public static byte[] Encode(object? value) => EncodeValue(value, true, 0);

    public static byte[] EncodeStrings(object? value) => EncodeValue(value, false, 0);

    private static byte[] EncodeValue(object? value, bool useFieldIds, int depth)
    {
        if (depth > MaxDepth) throw new ProtocolException("CBOR 嵌套超过上限");
        switch (value)
        {
            case null:
                return new byte[] { 0xf6 };
            case bool flag:
                return new[] { flag ? (byte)0xf5 : (byte)0xf4 };
            case byte or sbyte or short or ushort or int or uint or long:
                return EncodeNumber(Convert.ToInt64(value));
            case ulong unsigned:
                return EncodeHead(MajorUint, unsigned);
            case float or double or decimal:
                return EncodeDouble(Convert.ToDouble(value));
            case string text:
                return EncodeText(text);
            case byte[] bytes:
                if (bytes.Length > MaxStringBytes) throw new ProtocolException("CBOR 字节串超过长度上限");
                return Concat(EncodeHead(MajorBytes, (ulong)bytes.Length), bytes);
            case CborObject cborObject:
                return EncodeObject(cborObject, depth);
            case IDictionary<string, object?> dictionary:
                return EncodeDictionary(dictionary, useFieldIds, depth);
            case System.Collections.IEnumerable sequence:
                return EncodeArray(sequence, useFieldIds, depth);
            default:
                throw new ProtocolException($"CBOR 不支持的类型：{value.GetType().Name}");
        }
    }

    private static byte[] EncodeNumber(long value)
    {
        if (value >= 0) return EncodeHead(MajorUint, (ulong)value);
        return EncodeHead(MajorNint, (ulong)(-1 - value));
    }

    private static byte[] EncodeDouble(double value)
    {
        var buffer = new byte[9];
        buffer[0] = 0xfb;
        var bits = BitConverter.DoubleToInt64Bits(value);
        for (var index = 0; index < 8; index++)
        {
            buffer[1 + index] = (byte)((ulong)bits >> (56 - index * 8));
        }
        return buffer;
    }

    private static byte[] EncodeText(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > MaxStringBytes) throw new ProtocolException("CBOR 文本超过长度上限");
        return Concat(EncodeHead(MajorText, (ulong)bytes.Length), bytes);
    }

    private static byte[] EncodeHead(int major, ulong value)
    {
        var prefix = (byte)(major << 5);
        if (value < 24) return new[] { (byte)(prefix | (byte)value) };
        if (value <= 0xff) return new[] { (byte)(prefix | 24), (byte)value };
        if (value <= 0xffff)
            return new[] { (byte)(prefix | 25), (byte)(value >> 8), (byte)(value & 0xff) };
        if (value <= 0xffffffff)
            return new[]
            {
                (byte)(prefix | 26),
                (byte)((value >> 24) & 0xff),
                (byte)((value >> 16) & 0xff),
                (byte)((value >> 8) & 0xff),
                (byte)(value & 0xff)
            };
        var buffer = new byte[9];
        buffer[0] = (byte)(prefix | 27);
        for (var index = 0; index < 8; index++)
        {
            buffer[8 - index] = (byte)((value >> (index * 8)) & 0xff);
        }
        return buffer;
    }

    private static byte[] EncodeArray(System.Collections.IEnumerable sequence, bool useFieldIds, int depth)
    {
        var items = new List<byte[]>();
        foreach (var item in sequence)
        {
            if (items.Count >= MaxItems) throw new ProtocolException("CBOR 数组元素数超过上限");
            items.Add(EncodeValue(item, useFieldIds, depth + 1));
        }
        var chunks = new List<byte[]> { EncodeHead(MajorArray, (ulong)items.Count) };
        chunks.AddRange(items);
        return Concat(chunks.ToArray());
    }

    private static byte[] EncodeDictionary(IDictionary<string, object?> dictionary, bool useFieldIds, int depth)
    {
        if (dictionary.Count > MaxItems) throw new ProtocolException("CBOR 映射元素数超过上限");
        var entries = new List<(byte[] Key, byte[] Value)>();
        var legacy = new Dictionary<string, object?>(StringComparer.Ordinal);
        Dictionary<string, object?>? extension = null;

        foreach (var (key, item) in dictionary)
        {
            if (useFieldIds && key == "x")
            {
                if (item is IDictionary<string, object?> ext)
                {
                    extension = new Dictionary<string, object?>(ext, StringComparer.Ordinal);
                }
                continue;
            }
            if (useFieldIds)
            {
                if (!FieldIds.Ids.TryGetValue(key, out var id))
                {
                    legacy[key] = item;
                    continue;
                }
                entries.Add((EncodeHead(MajorUint, (ulong)id), EncodeValue(item, true, depth + 1)));
            }
            else
            {
                entries.Add((EncodeText(key), EncodeValue(item, false, depth + 1)));
            }
        }

        if (legacy.Count > 0)
        {
            extension ??= new Dictionary<string, object?>(StringComparer.Ordinal);
            if (extension.TryGetValue("legacy", out var previous) &&
                previous is IDictionary<string, object?> previousMap)
            {
                var merged = new Dictionary<string, object?>(previousMap, StringComparer.Ordinal);
                foreach (var (key, item) in legacy) merged[key] = item;
                extension["legacy"] = merged;
            }
            else
            {
                extension["legacy"] = legacy;
            }
        }

        if (extension is not null)
        {
            entries.Add((EncodeHead(MajorUint, FieldIds.Extension), EncodeDictionary(extension, false, depth + 1)));
        }

        return EmitMap(entries);
    }

    private static byte[] EncodeObject(CborObject value, int depth)
    {
        var entries = new List<(byte[] Key, byte[] Value)>();
        foreach (var (key, item) in value.Values)
        {
            if (!FieldIds.Ids.TryGetValue(key, out var id))
            {
                throw new ProtocolException($"CborObject 含未登记字段：{key}");
            }
            entries.Add((EncodeHead(MajorUint, (ulong)id), EncodeValue(item, true, depth + 1)));
        }
        if (value.Extension is { Count: > 0 } extension)
        {
            entries.Add((EncodeHead(MajorUint, FieldIds.Extension), EncodeDictionary(extension, false, depth + 1)));
        }
        foreach (var unknown in value.Unknown)
        {
            entries.Add((EncodeHead(MajorUint, (ulong)unknown.Key), unknown.Raw));
        }
        return EmitMap(entries);
    }

    private static byte[] EmitMap(List<(byte[] Key, byte[] Value)> entries)
    {
        if (entries.Count > MaxItems) throw new ProtocolException("CBOR 映射元素数超过上限");
        entries.Sort((left, right) => Compare(left.Key, right.Key));
        var chunks = new List<byte[]> { EncodeHead(MajorMap, (ulong)entries.Count) };
        foreach (var (key, item) in entries)
        {
            chunks.Add(key);
            chunks.Add(item);
        }
        return Concat(chunks.ToArray());
    }

    private static int Compare(byte[] left, byte[] right)
    {
        var limit = Math.Min(left.Length, right.Length);
        for (var index = 0; index < limit; index++)
        {
            var diff = left[index] - right[index];
            if (diff != 0) return diff;
        }
        return left.Length - right.Length;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var total = parts.Sum(part => part.Length);
        var output = new byte[total];
        var offset = 0;
        foreach (var part in parts)
        {
            Buffer.BlockCopy(part, 0, output, offset, part.Length);
            offset += part.Length;
        }
        return output;
    }

    /* ------------------------------ 解码 ------------------------------ */

    public static object? Decode(byte[] data)
    {
        var offset = 0;
        var value = DecodeValue(data, ref offset, 0);
        if (offset != data.Length)
        {
            throw new ProtocolException($"CBOR 尾部有多余字节：{data.Length - offset}");
        }
        return value;
    }

    private static object? DecodeValue(byte[] data, ref int offset, int depth)
    {
        if (depth > MaxDepth) throw new ProtocolException("CBOR 嵌套超过上限");
        if (offset >= data.Length) throw new ProtocolException("CBOR 数据截断");
        if ((data[offset] >> 5) == 7) return DecodeSimple(data, ref offset);
        var (major, value, next) = ReadHead(data, offset);
        offset = next;
        switch (major)
        {
            case MajorUint:
                return value;
            case MajorNint:
                return -1 - (long)value;
            case MajorBytes:
            {
                if (value > (ulong)MaxStringBytes) throw new ProtocolException("CBOR 字节串超过长度上限");
                var length = checked((int)value);
                if (offset + length > data.Length) throw new ProtocolException("CBOR 字节串截断");
                var bytes = new byte[length];
                Buffer.BlockCopy(data, offset, bytes, 0, length);
                offset += length;
                return bytes;
            }
            case MajorText:
            {
                if (value > (ulong)MaxStringBytes) throw new ProtocolException("CBOR 文本超过长度上限");
                var length = checked((int)value);
                if (offset + length > data.Length) throw new ProtocolException("CBOR 文本截断");
                var text = Encoding.UTF8.GetString(data, offset, length);
                offset += length;
                return text;
            }
            case MajorArray:
            {
                if (value > (ulong)MaxItems) throw new ProtocolException("CBOR 数组元素数超过上限");
                var items = new List<object?>();
                for (var index = 0; index < (int)value; index++)
                {
                    items.Add(DecodeValue(data, ref offset, depth + 1));
                }
                return items;
            }
            case MajorMap:
                return DecodeMap(data, ref offset, checked((int)value), depth);
            case MajorTag:
                return DecodeValue(data, ref offset, depth + 1);
            default:
                throw new ProtocolException($"未知 CBOR major：{major}");
        }
    }

    private static object? DecodeSimple(byte[] data, ref int offset)
    {
        var start = offset;
        var first = data[start];
        switch (first)
        {
            case 0xf4:
                offset = start + 1;
                return false;
            case 0xf5:
                offset = start + 1;
                return true;
            case 0xf6:
            case 0xf7:
                offset = start + 1;
                return null;
            case 0xfa:
            {
                if (start + 5 > data.Length) throw new ProtocolException("CBOR 浮点截断");
                var bits = 0u;
                for (var index = 0; index < 4; index++) bits = (bits << 8) | data[start + 1 + index];
                offset = start + 5;
                return (double)BitConverter.Int32BitsToSingle((int)bits);
            }
            case 0xfb:
            {
                if (start + 9 > data.Length) throw new ProtocolException("CBOR 浮点截断");
                long bits = 0;
                for (var index = 0; index < 8; index++) bits = (bits << 8) | data[start + 1 + index];
                offset = start + 9;
                return BitConverter.Int64BitsToDouble(bits);
            }
            default:
                throw new ProtocolException($"不支持的 CBOR simple 值：0x{first:x2}");
        }
    }

    private static object? DecodeMap(byte[] data, ref int offset, int count, int depth)
    {
        if (count > MaxItems) throw new ProtocolException("CBOR 映射元素数超过上限");
        var entries = new List<(object? Key, object? Value, byte[] Raw, int? IntKey)>(count);
        for (var index = 0; index < count; index++)
        {
            var key = DecodeValue(data, ref offset, depth + 1);
            var valueStart = offset;
            var value = DecodeValue(data, ref offset, depth + 1);
            var raw = new byte[offset - valueStart];
            Buffer.BlockCopy(data, valueStart, raw, 0, raw.Length);
            var intKey = key switch
            {
                long signed => (int)signed,
                ulong unsigned => (int)unsigned,
                _ => (int?)null
            };
            entries.Add((key, value, raw, intKey));
        }

        var hasIntKey = entries.Any(entry => entry.IntKey.HasValue);
        var hasStringKey = entries.Any(entry => entry.Key is string);
        if (!hasIntKey && hasStringKey)
        {
            var dictionary = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var entry in entries) dictionary[entry.Key?.ToString() ?? string.Empty] = entry.Value;
            return dictionary;
        }

        var result = new CborObject();
        foreach (var entry in entries)
        {
            if (!entry.IntKey.HasValue)
            {
                result.Values[entry.Key?.ToString() ?? string.Empty] = entry.Value;
                continue;
            }
            var key = entry.IntKey.Value;
            if (key == FieldIds.Extension)
            {
                result.Extension = entry.Value as Dictionary<string, object?>;
                continue;
            }
            if (FieldIds.Names.TryGetValue(key, out var name))
            {
                result.Values[name] = entry.Value;
                continue;
            }
            result.Unknown.Add(new UnknownEntry(key, entry.Raw));
        }
        return result;
    }

    private static (int Major, ulong Value, int Next) ReadHead(byte[] data, int offset)
    {
        if (offset >= data.Length) throw new ProtocolException("CBOR 数据截断");
        var first = data[offset];
        var major = first >> 5;
        var info = first & 0x1f;
        if (info < 24) return (major, (ulong)info, offset + 1);
        if (info == 24)
        {
            if (offset + 2 > data.Length) throw new ProtocolException("CBOR 数据截断");
            return (major, data[offset + 1], offset + 2);
        }
        if (info == 25)
        {
            if (offset + 3 > data.Length) throw new ProtocolException("CBOR 数据截断");
            return (major, (ulong)((data[offset + 1] << 8) | data[offset + 2]), offset + 3);
        }
        if (info == 26)
        {
            if (offset + 5 > data.Length) throw new ProtocolException("CBOR 数据截断");
            ulong value = 0;
            for (var index = 0; index < 4; index++) value = (value << 8) | (ulong)data[offset + 1 + index];
            return (major, value, offset + 5);
        }
        if (info == 27)
        {
            if (offset + 9 > data.Length) throw new ProtocolException("CBOR 数据截断");
            ulong value = 0;
            for (var index = 0; index < 8; index++) value = (value << 8) | (ulong)data[offset + 1 + index];
            if (value > long.MaxValue) throw new ProtocolException("CBOR 整数超出安全范围");
            return (major, value, offset + 9);
        }
        if (info == 31) throw new ProtocolException("不支持不定长 CBOR");
        throw new ProtocolException($"非法 CBOR 头：0x{first:x2}");
    }
}
