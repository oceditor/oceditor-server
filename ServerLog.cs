using System.Text;
using System.Text.RegularExpressions;
using OcEditor.Protocol.Generated;

namespace OcEditor.Server;

/// <summary>运行日志级别：数值越大越严重；默认最低输出级别为 Info。</summary>
public enum ServerLogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3
}

public sealed record ServerLogEntry(long Seq, DateTimeOffset At, ServerLogLevel Level, string Source, string Message);

/// <summary>
/// Minecraft 风格统一运行日志：内存环形缓冲（供 admin.logs.list 与控制台 logs 命令查询）、
/// 终端 stdout 输出、按天滚动文件 &lt;data-dir&gt;/logs/server-YYYY-MM-DD.log。
/// 所有文本先经过脱敏；绝不记录密码、令牌、邀请码、引导码与请求载荷字节。
/// </summary>
public static class ServerLog
{
    private const int RingCapacity = 5000;
    private static readonly object Sync = new();
    private static readonly Queue<ServerLogEntry> Ring = new();
    private static long _seq;
    private static ServerLogLevel _minLevel = ServerLogLevel.Info;
    private static string? _logDir;
    private static int _retainDays = 14;
    private static string? _currentFileDate;
    private static StreamWriter? _writer;
    private static bool _fileFailureReported;
    private static Timer? _cleanupTimer;

    private static readonly Regex TokenPattern = new(@"(ocb|ocp|oci)_[A-Za-z0-9_]+", RegexOptions.Compiled);
    private static readonly Regex PasswordPattern = new(@"密码\s*[:：=]\s*\S+", RegexOptions.Compiled);
    private static readonly Regex PasswordAssignPattern = new(@"(password|passwd|pwd)\s*[:=]\s*\S+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SecretAssignPattern = new(@"(sessionToken|authKey|secret|token)\s*[:=]\s*\S+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex InvitePattern = new(@"\b[a-z2-9]{4}(?:-[a-z2-9]{4}){3}\b", RegexOptions.Compiled);

    public static ServerLogLevel MinLevel
    {
        get
        {
            lock (Sync) return _minLevel;
        }
    }

    public static string? LogDirectory
    {
        get
        {
            lock (Sync) return _logDir;
        }
    }

    /// <summary>启动时调用一次：设置最低级别、日志目录与保留天数，并启动每日清理。</summary>
    public static void Configure(ServerLogLevel minLevel, string dataDir, int retainDays)
    {
        lock (Sync)
        {
            _minLevel = minLevel;
            _retainDays = retainDays;
            if (!string.IsNullOrWhiteSpace(dataDir))
            {
                try
                {
                    _logDir = Path.Combine(dataDir, "logs");
                    Directory.CreateDirectory(_logDir);
                }
                catch
                {
                    _logDir = null;
                }
            }
        }
        CleanupExpired();
        lock (Sync)
        {
            _cleanupTimer?.Dispose();
            _cleanupTimer = new Timer(_ => CleanupExpired(), null, TimeSpan.FromHours(24), TimeSpan.FromHours(24));
        }
    }

    /// <summary>运行时调整最低日志级别（不写回 config.yml）。</summary>
    public static void SetMinLevel(ServerLogLevel level)
    {
        lock (Sync) _minLevel = level;
    }

    public static void Debug(string source, string message) => Write(ServerLogLevel.Debug, source, message);
    public static void Info(string source, string message) => Write(ServerLogLevel.Info, source, message);
    public static void Warn(string source, string message) => Write(ServerLogLevel.Warn, source, message);
    public static void Error(string source, string message) => Write(ServerLogLevel.Error, source, message);

    public static void LogException(string source, string context, Exception error)
    {
        Write(ServerLogLevel.Error, source, $"{context}：{error}");
    }

    public static void Write(ServerLogLevel level, string source, string message)
    {
        var safeSource = string.IsNullOrWhiteSpace(source) ? "server" : source.Trim();
        var text = Redact(message ?? string.Empty);
        var now = DateTimeOffset.Now;
        ServerLogEntry entry;
        lock (Sync)
        {
            if (level < _minLevel) return;
            entry = new ServerLogEntry(++_seq, now, level, safeSource, text);
            Ring.Enqueue(entry);
            while (Ring.Count > RingCapacity) Ring.Dequeue();
            var line = FormatEntry(entry);
            try
            {
                Console.Out.WriteLine(line);
            }
            catch
            {
                // 终端不可写不影响后续文件记录
            }
            WriteFileLocked(entry, line, now);
        }
    }

    public static string FormatEntry(ServerLogEntry entry)
    {
        return $"[{entry.At:HH:mm:ss}] [{entry.Source}/{LevelLabel(entry.Level)}] {entry.Message}";
    }

    public static string LevelLabel(ServerLogLevel level) => level switch
    {
        ServerLogLevel.Debug => "DEBUG",
        ServerLogLevel.Info => "INFO",
        ServerLogLevel.Warn => "WARN",
        _ => "ERROR"
    };

    public static string LevelName(ServerLogLevel level) => level switch
    {
        ServerLogLevel.Debug => "debug",
        ServerLogLevel.Info => "info",
        ServerLogLevel.Warn => "warn",
        _ => "error"
    };

    public static bool TryParseLevel(string? text, out ServerLogLevel level)
    {
        switch ((text ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "debug":
                level = ServerLogLevel.Debug;
                return true;
            case "info":
                level = ServerLogLevel.Info;
                return true;
            case "warn":
            case "warning":
                level = ServerLogLevel.Warn;
                return true;
            case "error":
                level = ServerLogLevel.Error;
                return true;
            default:
                level = ServerLogLevel.Info;
                return false;
        }
    }

    /// <summary>统一脱敏：凭据、令牌、引导码与邀请码形态一律打码。</summary>
    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var result = TokenPattern.Replace(text, "$1_***");
        result = PasswordPattern.Replace(result, "密码=***");
        result = PasswordAssignPattern.Replace(result, "$1=***");
        result = SecretAssignPattern.Replace(result, "$1=***");
        result = InvitePattern.Replace(result, "***-****-****-****");
        return result;
    }

    private static void WriteFileLocked(ServerLogEntry entry, string line, DateTimeOffset now)
    {
        if (_logDir is null) return;
        try
        {
            var date = now.ToString("yyyy-MM-dd");
            if (_writer is null || _currentFileDate != date)
            {
                _writer?.Dispose();
                _writer = new StreamWriter(
                    Path.Combine(_logDir, $"server-{date}.log"),
                    append: true,
                    new UTF8Encoding(false))
                {
                    AutoFlush = true
                };
                _currentFileDate = date;
            }
            _writer.WriteLine(line);
        }
        catch (Exception error)
        {
            if (!_fileFailureReported)
            {
                _fileFailureReported = true;
                try
                {
                    Console.Out.WriteLine($"[{now:HH:mm:ss}] [server/WARN] 无法写入运行日志文件，已降级为仅终端输出：{error.Message}");
                }
                catch
                {
                    // 忽略
                }
            }
            try
            {
                _writer?.Dispose();
            }
            catch
            {
                // 忽略
            }
            _writer = null;
            _currentFileDate = null;
        }
    }

    private static void CleanupExpired()
    {
        string? dir;
        int days;
        lock (Sync)
        {
            dir = _logDir;
            days = _retainDays;
        }
        if (string.IsNullOrEmpty(dir) || days <= 0 || !Directory.Exists(dir)) return;
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-days);
            foreach (var file in Directory.EnumerateFiles(dir, "server-*.log"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
                }
                catch
                {
                    // 单个文件清理失败不影响其余文件
                }
            }
        }
        catch
        {
            // 清理失败不影响服务运行
        }
    }

    /// <summary>
    /// 查询内存环形缓冲：返回 { logs: [{seq, at, level, source, message}], hasMore }。
    /// 结果一律按 seq 升序；带 afterSeq 取其后最早的 limit 条；带 beforeSeq 取其前最新的一页；
    /// 都不带时取符合条件的最新 limit 条。
    /// </summary>
    public static Dictionary<string, object?> Query(
        int? limit,
        string? level,
        string? source,
        string? text,
        long? afterSeq,
        long? beforeSeq)
    {
        var take = Math.Clamp(limit ?? 200, 1, 500);
        ServerLogLevel? minLevel = null;
        if (!string.IsNullOrWhiteSpace(level))
        {
            if (!TryParseLevel(level, out var parsed))
            {
                throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"日志级别不合法：{level}（可选 debug|info|warn|error）");
            }
            minLevel = parsed;
        }
        List<ServerLogEntry> snapshot;
        lock (Sync)
        {
            snapshot = Ring.ToList();
        }

        IEnumerable<ServerLogEntry> filtered = snapshot;
        if (minLevel is not null) filtered = filtered.Where(entry => entry.Level >= minLevel.Value);
        if (!string.IsNullOrWhiteSpace(source))
        {
            filtered = filtered.Where(entry => string.Equals(entry.Source, source.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(text))
        {
            var needle = text.Trim();
            filtered = filtered.Where(entry => entry.Message.Contains(needle, StringComparison.OrdinalIgnoreCase));
        }
        if (afterSeq is not null) filtered = filtered.Where(entry => entry.Seq > afterSeq.Value);
        if (beforeSeq is not null) filtered = filtered.Where(entry => entry.Seq < beforeSeq.Value);

        var ordered = filtered.OrderBy(entry => entry.Seq).ToList();
        List<ServerLogEntry> page;
        bool hasMore;
        if (afterSeq is not null)
        {
            page = ordered.Take(take).ToList();
            hasMore = ordered.Count > page.Count;
        }
        else if (beforeSeq is not null)
        {
            page = ordered.Count > take ? ordered.Skip(ordered.Count - take).ToList() : ordered;
            hasMore = ordered.Count > page.Count;
        }
        else
        {
            page = ordered.Count > take ? ordered.Skip(ordered.Count - take).ToList() : ordered;
            hasMore = ordered.Count > page.Count;
        }

        var logs = page.Select(entry => (object?)new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["seq"] = entry.Seq,
            ["at"] = entry.At.ToString("O"),
            ["level"] = LevelName(entry.Level),
            ["source"] = entry.Source,
            ["message"] = entry.Message
        }).ToList();

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["logs"] = logs,
            ["hasMore"] = hasMore
        };
    }
}
