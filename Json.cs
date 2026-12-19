using System.Text.Json;
using System.Text.Json.Nodes;
using OcEditor.Protocol;

namespace OcEditor.Server;

/// <summary>JSON 文本与 CBOR 可编码对象图（Dictionary/List/原始值）之间的转换。</summary>
public static class JsonValues
{
    /// <summary>
    /// 把 CBOR 解码结果规整为普通字典：展开字段 id 扩展（x）与被折叠进 legacy 的字符串键。
    /// 这样无论客户端用字符串键还是字段 id 编码，领域层看到的都是同一种结构。
    /// </summary>
    public static object? Normalize(object? value)
    {
        switch (value)
        {
            case CborObject cbor:
            {
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (key, item) in cbor.Values) map[key] = Normalize(item);
                if (cbor.Extension is { Count: > 0 } extension)
                {
                    foreach (var (key, item) in extension)
                    {
                        if (key != "legacy" && !map.ContainsKey(key)) map[key] = Normalize(item);
                    }
                    if (extension.GetValueOrDefault("legacy") is Dictionary<string, object?> legacy)
                    {
                        foreach (var (key, item) in legacy) map[key] = Normalize(item);
                    }
                }
                return map;
            }
            case Dictionary<string, object?> dictionary:
            {
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (key, item) in dictionary) map[key] = Normalize(item);
                return map;
            }
            case List<object?> list:
                return list.Select(Normalize).ToList();
            default:
                return value;
        }
    }

    public static object? Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return FromElement(document.RootElement);
    }

    public static object? FromElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject()) map[property.Name] = FromElement(property.Value);
                return map;
            }
            case JsonValueKind.Array:
            {
                var list = new List<object?>();
                foreach (var item in element.EnumerateArray()) list.Add(FromElement(item));
                return list;
            }
            case JsonValueKind.String:
                return element.GetString();
            case JsonValueKind.Number:
                // 注意：不能用三元表达式返回 long/double，C# 会把 long 统一提升为 double，
                // 导致 CBOR 用 float64 编码整数，JS 端 readHead 会把尾数位当作超大整数而报错。
                if (element.TryGetInt64(out var number)) return number;
                return element.GetDouble();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            default:
                return null;
        }
    }

    public static string Stringify(object? value) => JsonSerializer.Serialize(value);
}
