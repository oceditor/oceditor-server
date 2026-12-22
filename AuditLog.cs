using System.Text.Json;

namespace OcEditor.Server;

/// <summary>
/// 审计日志：写入独立 <c>audit.db</c>（append-only，不随业务库备份/还原回滚）。
/// details 只接受白名单键，避免口令 / 令牌 / 派生值被写进日志。
/// </summary>
internal sealed class AuditLog
{
    /// <summary>允许写入 details 的键；其他键在落库前被丢弃。</summary>
    private static readonly HashSet<string> DetailKeys = new(StringComparer.Ordinal)
    {
        "access", "required", "deviceId", "kind", "role", "projectName", "userName", "reason",
        "op", "opId", "phase", "check", "permission", "targetPermissions", "targetScope",
        "effectiveScope", "actorKind", "errorCode", "replayed", "resultEmpty", "checks", "grantBasis"
    };

    private readonly AuditDatabase _db;
    private readonly Database? _businessDb;

    public AuditLog(AuditDatabase db, Database? businessDb = null)
    {
        _db = db;
        _businessDb = businessDb;
    }

    public AuditDatabase Database => _db;

    /// <summary>把旧业务库中的 audit_log 历史行迁移到独立审计库并清空旧表（幂等）。</summary>
    public void MigrateLegacy(Database businessDb)
    {
        try
        {
            var rows = businessDb.Query(
                "SELECT id, at, actor_id, actor_name, action, project_id, target, result, ip, details_json FROM audit_log;");
            if (rows.Count == 0) return;
            foreach (var row in rows)
            {
                _db.Execute(
                    """
                    INSERT OR IGNORE INTO audit_log (id, at, actor_id, actor_name, action, project_id, target, result, ip, details_json)
                    VALUES ($id, $at, $actor, $actorName, $action, $project, $target, $result, $ip, $details);
                    """,
                    ("$id", row.GetValueOrDefault("id") as string ?? Ids.New("log")),
                    ("$at", row.GetValueOrDefault("at") as string ?? Ids.NowIso()),
                    ("$actor", row.GetValueOrDefault("actor_id")),
                    ("$actorName", row.GetValueOrDefault("actor_name") as string ?? string.Empty),
                    ("$action", row.GetValueOrDefault("action") as string ?? string.Empty),
                    ("$project", row.GetValueOrDefault("project_id")),
                    ("$target", row.GetValueOrDefault("target") as string ?? string.Empty),
                    ("$result", row.GetValueOrDefault("result") as string ?? "ok"),
                    ("$ip", row.GetValueOrDefault("ip")),
                    ("$details", row.GetValueOrDefault("details_json") as string ?? "{}"));
            }
            businessDb.Execute("DELETE FROM audit_log;");
        }
        catch (Exception error)
        {
            // 迁移失败保留旧表，下次启动重试；输出告警便于排查（不再静默吞错）。
            Console.Error.WriteLine($"[audit] 旧审计日志迁移失败：{error.Message}");
        }
    }

    /// <summary>尽力写审计；失败返回 false 并告警（读操作放行策略使用）。</summary>
    public bool Write(
        string? actorId,
        string action,
        string? projectId = null,
        string target = "",
        string result = "ok",
        string? ip = null,
        IReadOnlyDictionary<string, object?>? details = null,
        string? actorName = null)
    {
        try
        {
            WriteOrThrow(actorId, action, projectId, target, result, ip, details, actorName);
            return true;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"[audit] 审计写入失败（{action}）：{error.Message}");
            return false;
        }
    }

    /// <summary>严格写审计；失败抛异常（写操作准入 fail-closed 使用）。</summary>
    public void WriteOrThrow(
        string? actorId,
        string action,
        string? projectId = null,
        string target = "",
        string result = "ok",
        string? ip = null,
        IReadOnlyDictionary<string, object?>? details = null,
        string? actorName = null)
    {
        var resolvedName = actorName ?? ResolveActorName(actorId);
        _db.Execute(
            """
            INSERT INTO audit_log (id, at, actor_id, actor_name, action, project_id, target, result, ip, details_json)
            VALUES ($id, $at, $actor, $actorName, $action, $project, $target, $result, $ip, $details);
            """,
            ("$id", Ids.New("log")),
            ("$at", Ids.NowIso()),
            ("$actor", string.IsNullOrEmpty(actorId) ? null : actorId),
            ("$actorName", resolvedName),
            ("$action", action),
            ("$project", string.IsNullOrEmpty(projectId) ? null : projectId),
            ("$target", target),
            ("$result", string.IsNullOrEmpty(result) ? "ok" : result),
            ("$ip", string.IsNullOrEmpty(ip) ? null : ip),
            ("$details", SerializeDetails(details)));
    }

    /// <summary>按 at DESC, id DESC 游标分页；before 传上一页最后一条的 id。</summary>
    public Dictionary<string, object?> List(
        int limit,
        string? before,
        string? projectId,
        string? userId,
        string? action,
        string? result)
    {
        var size = Math.Clamp(limit <= 0 ? 50 : limit, 1, 200);
        var where = new List<string>();
        var parameters = new List<(string, object?)>();
        if (!string.IsNullOrEmpty(projectId))
        {
            where.Add("project_id = $project");
            parameters.Add(("$project", projectId));
        }
        if (!string.IsNullOrEmpty(userId))
        {
            where.Add("actor_id = $actor");
            parameters.Add(("$actor", userId));
        }
        if (!string.IsNullOrEmpty(action))
        {
            where.Add("action LIKE $action");
            parameters.Add(("$action", action.Replace("%", string.Empty) + "%"));
        }
        if (!string.IsNullOrEmpty(result))
        {
            where.Add("result = $result");
            parameters.Add(("$result", result));
        }
        if (!string.IsNullOrEmpty(before))
        {
            where.Add("(at, id) < (SELECT at, id FROM audit_log WHERE id = $before)");
            parameters.Add(("$before", before));
        }
        var clause = where.Count == 0 ? string.Empty : $"WHERE {string.Join(" AND ", where)}";
        parameters.Add(("$limit", size + 1));
        var rows = _db.Query(
            $"""
            SELECT id, at, actor_id, actor_name, action, project_id, target, result, ip, details_json
            FROM audit_log {clause}
            ORDER BY at DESC, id DESC LIMIT $limit;
            """,
            parameters.ToArray());
        var hasMore = rows.Count > size;
        var logs = rows.Take(size).Select(MapRow).ToList();
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["logs"] = logs,
            ["hasMore"] = hasMore
        };
    }

    /// <summary>删除超过保留期的日志；retentionDays ≤ 0 表示不清理。</summary>
    public int Cleanup(int retentionDays)
    {
        if (retentionDays <= 0) return 0;
        var cutoff = DateTimeOffset.UtcNow.AddDays(-retentionDays)
            .UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        return _db.Execute("DELETE FROM audit_log WHERE at < $cutoff;", ("$cutoff", cutoff));
    }

    private string ResolveActorName(string? actorId)
    {
        if (string.IsNullOrEmpty(actorId)) return "本机控制台";
        var name = _businessDb?.Scalar("SELECT name FROM users WHERE id = $id;", ("$id", actorId)) as string;
        return string.IsNullOrEmpty(name) ? actorId! : name;
    }

    private static string SerializeDetails(IReadOnlyDictionary<string, object?>? details)
    {
        if (details is null || details.Count == 0) return "{}";
        var filtered = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in details)
        {
            if (!DetailKeys.Contains(key)) continue;
            filtered[key] = value;
        }
        return filtered.Count == 0 ? "{}" : JsonSerializer.Serialize(filtered);
    }

    private static Dictionary<string, object?> MapRow(Dictionary<string, object?> row)
    {
        Dictionary<string, object?> details;
        try
        {
            details = JsonValues.Parse(row.GetValueOrDefault("details_json") as string ?? "{}")
                          as Dictionary<string, object?>
                      ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        }
        catch
        {
            details = new Dictionary<string, object?>(StringComparer.Ordinal);
        }
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = row.GetValueOrDefault("id") as string ?? string.Empty,
            ["at"] = row.GetValueOrDefault("at") as string ?? string.Empty,
            ["actorId"] = row.GetValueOrDefault("actor_id") as string,
            ["actorName"] = row.GetValueOrDefault("actor_name") as string ?? string.Empty,
            ["action"] = row.GetValueOrDefault("action") as string ?? string.Empty,
            ["projectId"] = row.GetValueOrDefault("project_id") as string,
            ["target"] = row.GetValueOrDefault("target") as string ?? string.Empty,
            ["result"] = row.GetValueOrDefault("result") as string ?? "ok",
            ["ip"] = row.GetValueOrDefault("ip") as string,
            ["details"] = details
        };
    }
}
