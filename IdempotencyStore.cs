using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OcEditor.Protocol.Generated;

namespace OcEditor.Server;

internal enum IdempotencyClaimStatus
{
    Claimed,
    InFlight,
    Completed,
    Conflict
}

internal sealed class IdempotencyStore
{
    internal sealed record Entry(long OpId, string RequestHash, int? StatusCode, string? ResponseJson);

    internal sealed record ClaimResult(IdempotencyClaimStatus Status, Entry? Entry = null);

    private readonly Database _db;

    public IdempotencyStore(Database db)
    {
        _db = db;
    }

    private static string Format(DateTimeOffset when) =>
        when.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>请求哈希：opId + 规范化后的 JSON 文本，保证同一逻辑请求重放命中同一键。</summary>
    public static string HashRequest(uint opId, Dictionary<string, object?> request)
    {
        var clone = new Dictionary<string, object?>(request, StringComparer.Ordinal);
        clone.Remove("idempotencyKey");
        var payload = $"{opId}:{JsonValues.Stringify(clone)}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    /// <summary>前端快路径：返回任意记录（含 IN_FLIGHT / 已完成），不删除未过期记录。</summary>
    public Entry? FindAny(string userId, string key)
    {
        var nowIso = Ids.NowIso();
        _db.Execute(
            """
            DELETE FROM idempotency
            WHERE expires_at < $now AND (status_code IS NOT NULL OR created_at < $stale);
            """,
            ("$now", nowIso),
            ("$stale", Format(DateTimeOffset.UtcNow.AddHours(-1))));
        var rows = _db.Query(
            """
            SELECT op_id, request_hash, status_code, response_json
            FROM idempotency WHERE user_id = $user AND idempotency_key = $key;
            """,
            ("$user", userId), ("$key", key));
        if (rows.Count == 0) return null;
        var row = rows[0];
        var status = row["status_code"] is null or DBNull ? (int?)null : Convert.ToInt32(row["status_code"]);
        return new Entry(
            Convert.ToInt64(row["op_id"] ?? 0L),
            row["request_hash"] as string ?? string.Empty,
            status,
            row["response_json"] as string);
    }

    /// <summary>
    /// 原子占位（必须在 BEGIN IMMEDIATE 事务内调用）：INSERT OR IGNORE 抢占；冲突时按现有行返回
    /// Conflict / InFlight / Completed，绝不覆盖或删除其它请求的记录。
    /// </summary>
    public ClaimResult TryClaim(string userId, string key, uint opId, string requestHash, string claimToken)
    {
        var now = DateTimeOffset.UtcNow;
        var expires = now.AddHours(ProtocolConstants.IdempotencyTtlHours);
        var inserted = _db.Execute(
            """
            INSERT OR IGNORE INTO idempotency
              (user_id, idempotency_key, op_id, request_hash, status_code, response_json, claim_token, created_at, expires_at)
            VALUES ($user, $key, $op, $hash, NULL, NULL, $token, $now, $expires);
            """,
            ("$user", userId),
            ("$key", key),
            ("$op", (long)opId),
            ("$hash", requestHash),
            ("$token", claimToken),
            ("$now", Format(now)),
            ("$expires", Format(expires)));
        if (inserted == 1) return new ClaimResult(IdempotencyClaimStatus.Claimed);

        var rows = _db.Query(
            """
            SELECT op_id, request_hash, status_code, response_json
            FROM idempotency WHERE user_id = $user AND idempotency_key = $key;
            """,
            ("$user", userId), ("$key", key));
        if (rows.Count == 0) return new ClaimResult(IdempotencyClaimStatus.InFlight);
        var row = rows[0];
        var existingOp = Convert.ToInt64(row["op_id"] ?? 0L);
        var existingHash = row["request_hash"] as string ?? string.Empty;
        var status = row["status_code"] is null or DBNull ? (int?)null : Convert.ToInt32(row["status_code"]);
        var entry = new Entry(existingOp, existingHash, status, row["response_json"] as string);
        if (existingOp != opId || !string.Equals(existingHash, requestHash, StringComparison.Ordinal))
        {
            return new ClaimResult(IdempotencyClaimStatus.Conflict, entry);
        }
        return status is null
            ? new ClaimResult(IdempotencyClaimStatus.InFlight, entry)
            : new ClaimResult(IdempotencyClaimStatus.Completed, entry);
    }

    public bool Complete(string userId, string key, string claimToken, int statusCode, string? responseJson)
    {
        var rows = _db.Execute(
            """
            UPDATE idempotency SET status_code = $status, response_json = $response
            WHERE user_id = $user AND idempotency_key = $key AND claim_token = $token AND status_code IS NULL;
            """,
            ("$status", (long)statusCode),
            ("$response", (object?)responseJson ?? DBNull.Value),
            ("$user", userId),
            ("$key", key),
            ("$token", claimToken));
        return rows > 0;
    }

    /// <summary>仅释放本次 claim  token 持有的 IN_FLIGHT 占位，禁止按 (user,key) 无条件删除。</summary>
    public void Release(string userId, string key, string claimToken)
    {
        _db.Execute(
            """
            DELETE FROM idempotency
            WHERE user_id = $user AND idempotency_key = $key AND claim_token = $token AND status_code IS NULL;
            """,
            ("$user", userId), ("$key", key), ("$token", claimToken));
    }
}
