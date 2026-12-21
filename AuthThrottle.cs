using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace OcEditor.Server;

/// <summary>
/// 登录失败退避：按 (维度, 键) 持久化到 SQLite，跨连接、跨重启生效。
/// 维度约定：user_ip（归一化用户名 + 来源 IP）、method_ip（登录方式 + 来源 IP）。
/// 连续失败 5 次后按 1s/2s/4s… 指数退避，单次锁上限 5 分钟。
/// </summary>
internal sealed class AuthThrottle
{
    public const int FailureThreshold = 5;
    private const int MaxBackoffSeconds = 300;
    private readonly Database _db;

    public AuthThrottle(Database db)
    {
        _db = db;
    }

    private static string KeyHash(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

    private static string Format(DateTimeOffset when) =>
        when.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>仍处于锁定期时返回剩余等待时间；否则返回 null。</summary>
    public TimeSpan? RetryAfter(string scope, string key)
    {
        var rows = _db.Query(
            "SELECT locked_until FROM auth_throttle WHERE scope = $scope AND key_hash = $key;",
            ("$scope", scope), ("$key", KeyHash(key)));
        if (rows.Count == 0) return null;
        if (rows[0]["locked_until"] is not string locked || locked.Length == 0) return null;
        if (!DateTimeOffset.TryParse(locked, out var when)) return null;
        var remaining = when - DateTimeOffset.UtcNow;
        return remaining > TimeSpan.Zero ? remaining : null;
    }

    /// <summary>记录一次失败并更新退避锁；返回当前连续失败次数。</summary>
    public int RecordFailure(string scope, string key)
    {
        var hash = KeyHash(key);
        var now = DateTimeOffset.UtcNow;
        var rows = _db.Query(
            "SELECT failures FROM auth_throttle WHERE scope = $scope AND key_hash = $key;",
            ("$scope", scope), ("$key", hash));
        var failures = rows.Count == 0 ? 1 : Convert.ToInt32(rows[0]["failures"] ?? 0) + 1;
        string? lockedUntil = null;
        if (failures >= FailureThreshold)
        {
            var exponent = Math.Min(failures - FailureThreshold, 9);
            var seconds = Math.Min(MaxBackoffSeconds, 1 << exponent);
            lockedUntil = Format(now.AddSeconds(seconds));
        }
        _db.Execute(
            """
            INSERT INTO auth_throttle (scope, key_hash, failures, locked_until, updated_at)
            VALUES ($scope, $key, $failures, $locked, $now)
            ON CONFLICT(scope, key_hash) DO UPDATE SET
              failures = excluded.failures,
              locked_until = excluded.locked_until,
              updated_at = excluded.updated_at;
            """,
            ("$scope", scope),
            ("$key", hash),
            ("$failures", failures),
            ("$locked", (object?)lockedUntil ?? DBNull.Value),
            ("$now", Format(now)));
        return failures;
    }

    /// <summary>登录成功后仅清除对应维度的失败计数。</summary>
    public void Reset(string scope, string key)
    {
        _db.Execute(
            "DELETE FROM auth_throttle WHERE scope = $scope AND key_hash = $key;",
            ("$scope", scope), ("$key", KeyHash(key)));
    }

    /// <summary>清理超过 24 小时未更新的退避记录。</summary>
    public void Cleanup()
    {
        var cutoff = Format(DateTimeOffset.UtcNow.AddHours(-24));
        _db.Execute("DELETE FROM auth_throttle WHERE updated_at < $cutoff;", ("$cutoff", cutoff));
    }
}
