using System.Globalization;
using System.Text;

namespace OcEditor.Server;

internal sealed class ConfigValue
{
    public ConfigValue(string key, int line, string? scalar, List<string>? items)
    {
        Key = key;
        Line = line;
        Scalar = scalar;
        Items = items;
    }

    public string Key { get; }
    public int Line { get; }
    public string? Scalar { get; internal set; }
    public List<string>? Items { get; internal set; }
    public bool IsList => Items is not null;
}

/// <summary>
/// 轻量 YAML 子集解析器：仅支持顶层扁平的 key: value 标量、行内列表与缩进块列表，
/// 满足服务端 config.yml 需要，不引入第三方 YAML 依赖。
/// </summary>
internal sealed class ConfigFile
{
    private readonly Dictionary<string, ConfigValue> _values;

    private ConfigFile(Dictionary<string, ConfigValue> values) => _values = values;

    public const string DefaultTemplate = """
        # OCEditor Server 配置文件
        # 相对路径均相对于 oceditor-server 可执行文件所在目录解析
        # 修改后需重启服务端生效

        # 监听地址：127.0.0.1 / localhost / ::1 为回环地址
        host: 127.0.0.1
        # 监听端口：0 表示由系统随机分配
        port: 4318
        # 数据目录：oceditor.db、audit.db、assets/、backups/ 均位于此
        data-dir: ./data
        # 非回环地址是否允许不套 TLS 的明文监听（有明文风险，仅限受信内网）
        allow-insecure: false
        # 额外允许的 Host 头主机名（防 DNS rebinding；用于反代/自定义域名）
        # 只写主机名，不带协议和端口，例如：allowed-hosts: [example.com]
        allowed-hosts: []
        # 额外允许的浏览器 Origin（用于跨源 WebUI，需包含 http:// 或 https://）
        # 官方 WebUI（https://oceditor.github.io/oceditor-webui）的 Origin 默认允许
        allowed-origins: [https://oceditor.github.io]

        # TLS 证书：.pfx/.p12，或 .pem/.crt（需同时配置 tls-key）
        tls-cert: ""
        tls-key: ""
        tls-cert-password: ""

        # 托管静态 WebUI 目录（必须包含 index.html）；留空不启用
        serve-webui: ""

        # 定时备份
        backup-enabled: true
        backup-dir: ""
        backup-interval-hours: 24
        backup-retain: 7

        # 审计日志保留天数；0 表示不自动清理
        audit-retain-days: 180

        # 运行日志级别：debug | info | warn | error（debug 输出帧、握手、请求等全部细节）
        log-level: info
        # 运行日志文件保留天数（文件位于 <data-dir>/logs/server-YYYY-MM-DD.log；0 表示不自动清理）
        log-retain-days: 14

        # 本机交互式管理控制台：auto | on | off
        console: auto

        # 原有用途：机器可读的 OCEDITOR_READY / OCEDITOR_ADMIN 行等（不再控制运行日志级别）
        debug: false
        """;

    public static ConfigFile Load(string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new ArgumentException($"无法读取配置文件 {path}：{error.Message}");
        }
        return Parse(text);
    }

    public static ConfigFile Parse(string text)
    {
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        var values = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
        ConfigValue? pendingBlockList = null;
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var lineNumber = index + 1;
            var raw = lines[index];
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            var indented = char.IsWhiteSpace(raw[0]);
            if (trimmed == "-" || trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                if (pendingBlockList is null)
                {
                    throw Error(lineNumber, "列表项前没有对应的配置键");
                }
                if (!indented)
                {
                    throw Error(lineNumber, "列表项需要缩进");
                }
                var itemRaw = trimmed.Length == 1 ? string.Empty : trimmed[2..].Trim();
                if (itemRaw.Length == 0)
                {
                    throw Error(lineNumber, "列表项不能为空");
                }
                var item = ParseScalar(itemRaw, lineNumber);
                if (item is null)
                {
                    throw Error(lineNumber, "列表项不能为空");
                }
                pendingBlockList.Items ??= new List<string>();
                pendingBlockList.Items.Add(item);
                continue;
            }

            if (indented)
            {
                throw Error(lineNumber, "不支持嵌套配置，请使用顶层 key: value");
            }
            pendingBlockList = null;

            var colon = raw.IndexOf(':');
            if (colon <= 0)
            {
                throw Error(lineNumber, "无法解析配置行，应为 key: value");
            }
            var key = raw[..colon].Trim();
            if (!IsValidKey(key))
            {
                throw Error(lineNumber, $"配置键名不合法：{key}");
            }
            if (values.ContainsKey(key))
            {
                throw Error(lineNumber, $"配置键重复：{key}");
            }

            var valueText = raw[(colon + 1)..].Trim();
            if (valueText.Length == 0 || valueText.StartsWith('#'))
            {
                var empty = new ConfigValue(key, lineNumber, null, null);
                values[key] = empty;
                pendingBlockList = empty;
                continue;
            }
            if (valueText.StartsWith('['))
            {
                var items = ParseInlineList(valueText, lineNumber);
                values[key] = new ConfigValue(key, lineNumber, null, items);
                continue;
            }
            if (valueText.StartsWith('{'))
            {
                throw Error(lineNumber, $"不支持映射类型的配置值：{key}");
            }
            if (valueText.StartsWith('|') || valueText.StartsWith('>'))
            {
                throw Error(lineNumber, $"不支持多行文本配置：{key}");
            }
            values[key] = new ConfigValue(key, lineNumber, ParseScalar(valueText, lineNumber), null);
        }
        return new ConfigFile(values);
    }

    public void EnsureKnownKeys(IReadOnlySet<string> knownKeys)
    {
        foreach (var entry in _values.Values)
        {
            if (!knownKeys.Contains(entry.Key))
            {
                throw new ArgumentException($"未知配置项：\"{entry.Key}\"（配置第 {entry.Line} 行）");
            }
        }
    }

    public string GetString(string key, string defaultValue)
    {
        if (!_values.TryGetValue(key, out var entry)) return defaultValue;
        EnsureScalar(entry);
        return entry.Scalar ?? defaultValue;
    }

    public string? GetOptionalString(string key)
    {
        if (!_values.TryGetValue(key, out var entry)) return null;
        EnsureScalar(entry);
        return string.IsNullOrEmpty(entry.Scalar) ? null : entry.Scalar;
    }

    public bool GetBool(string key, bool defaultValue)
    {
        if (!_values.TryGetValue(key, out var entry)) return defaultValue;
        EnsureScalar(entry);
        if (entry.Scalar is null) return defaultValue;
        if (bool.TryParse(entry.Scalar, out var value)) return value;
        throw new ArgumentException($"配置项 \"{key}\" 必须是 true 或 false（配置第 {entry.Line} 行）");
    }

    public int GetInt(string key, int defaultValue)
    {
        if (!_values.TryGetValue(key, out var entry)) return defaultValue;
        EnsureScalar(entry);
        if (entry.Scalar is null) return defaultValue;
        if (int.TryParse(entry.Scalar, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) return value;
        throw new ArgumentException($"配置项 \"{key}\" 必须是整数（配置第 {entry.Line} 行）");
    }

    public double GetDouble(string key, double defaultValue)
    {
        if (!_values.TryGetValue(key, out var entry)) return defaultValue;
        EnsureScalar(entry);
        if (entry.Scalar is null) return defaultValue;
        if (double.TryParse(entry.Scalar, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return value;
        throw new ArgumentException($"配置项 \"{key}\" 必须是数字（配置第 {entry.Line} 行）");
    }

    public string[] GetList(string key)
    {
        if (!_values.TryGetValue(key, out var entry)) return Array.Empty<string>();
        if (entry.Items is not null) return entry.Items.ToArray();
        if (entry.Scalar is null) return Array.Empty<string>();
        throw new ArgumentException($"配置项 \"{key}\" 必须是列表，例如 [a, b]（配置第 {entry.Line} 行）");
    }

    private static void EnsureScalar(ConfigValue entry)
    {
        if (entry.IsList)
        {
            throw new ArgumentException($"配置项 \"{entry.Key}\" 不能是列表（配置第 {entry.Line} 行）");
        }
    }

    private static bool IsValidKey(string key)
    {
        if (key.Length == 0 || !char.IsAsciiLetter(key[0])) return false;
        foreach (var ch in key)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '-' && ch != '_') return false;
        }
        return true;
    }

    private static string? ParseScalar(string raw, int lineNumber)
    {
        var text = raw.Trim();
        if (text.Length == 0) return null;

        if (text[0] == '\'')
        {
            var builder = new StringBuilder();
            var index = 1;
            var closed = false;
            while (index < text.Length)
            {
                var ch = text[index];
                if (ch == '\'')
                {
                    if (index + 1 < text.Length && text[index + 1] == '\'')
                    {
                        builder.Append('\'');
                        index += 2;
                        continue;
                    }
                    closed = true;
                    index++;
                    break;
                }
                builder.Append(ch);
                index++;
            }
            if (!closed) throw Error(lineNumber, "单引号字符串未闭合");
            EnsureTrailing(text[index..], lineNumber);
            return builder.ToString();
        }

        if (text[0] == '"')
        {
            var builder = new StringBuilder();
            var index = 1;
            var closed = false;
            while (index < text.Length)
            {
                var ch = text[index];
                if (ch == '"')
                {
                    closed = true;
                    index++;
                    break;
                }
                if (ch == '\\')
                {
                    if (index + 1 >= text.Length) throw Error(lineNumber, "双引号字符串转义不完整");
                    var escaped = text[index + 1];
                    builder.Append(escaped switch
                    {
                        '"' => '"',
                        '\\' => '\\',
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        '/' => '/',
                        '0' => '\0',
                        _ => throw Error(lineNumber, $"不支持的转义序列：\\{escaped}")
                    });
                    index += 2;
                    continue;
                }
                builder.Append(ch);
                index++;
            }
            if (!closed) throw Error(lineNumber, "双引号字符串未闭合");
            EnsureTrailing(text[index..], lineNumber);
            return builder.ToString();
        }

        var commentIndex = FindCommentStart(text);
        if (commentIndex >= 0) text = text[..commentIndex].TrimEnd();
        if (text.Length == 0) return null;
        if (text is "~" or "null" or "Null" or "NULL") return null;
        return text;
    }

    private static List<string> ParseInlineList(string text, int lineNumber)
    {
        var items = new List<string>();
        var token = new StringBuilder();
        var quote = '\0';
        var index = 1;
        var closed = false;
        while (index < text.Length)
        {
            var ch = text[index];
            if (quote != '\0')
            {
                token.Append(ch);
                if (quote == '"' && ch == '\\' && index + 1 < text.Length)
                {
                    token.Append(text[index + 1]);
                    index += 2;
                    continue;
                }
                if (ch == quote)
                {
                    if (quote == '\'' && index + 1 < text.Length && text[index + 1] == '\'')
                    {
                        token.Append('\'');
                        index += 2;
                        continue;
                    }
                    quote = '\0';
                }
                index++;
                continue;
            }
            if (ch == '\'' || ch == '"')
            {
                quote = ch;
                token.Append(ch);
                index++;
                continue;
            }
            if (ch == '[')
            {
                throw Error(lineNumber, "列表项中不支持嵌套列表");
            }
            if (ch == ']')
            {
                closed = true;
                index++;
                break;
            }
            if (ch == ',')
            {
                AddListItem(items, token.ToString(), lineNumber);
                token.Clear();
                index++;
                continue;
            }
            token.Append(ch);
            index++;
        }
        if (!closed) throw Error(lineNumber, "行内列表缺少右括号 ]");
        EnsureTrailing(text[index..], lineNumber);
        if (token.ToString().Trim().Length > 0)
        {
            AddListItem(items, token.ToString(), lineNumber);
        }
        return items;
    }

    private static void AddListItem(List<string> items, string token, int lineNumber)
    {
        if (token.Trim().Length == 0)
        {
            throw Error(lineNumber, "列表项不能为空");
        }
        var item = ParseScalar(token.Trim(), lineNumber);
        if (item is null)
        {
            throw Error(lineNumber, "列表项不能为空");
        }
        if (item.Length > 0) items.Add(item);
    }

    private static int FindCommentStart(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] == '#' && (index == 0 || char.IsWhiteSpace(text[index - 1])))
            {
                return index;
            }
        }
        return -1;
    }

    private static void EnsureTrailing(string rest, int lineNumber)
    {
        var trimmed = rest.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith('#')) return;
        throw Error(lineNumber, "配置值后面存在无法解析的内容");
    }

    private static ArgumentException Error(int lineNumber, string message) =>
        new($"配置文件第 {lineNumber} 行：{message}");
}
