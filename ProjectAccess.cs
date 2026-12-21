using OcEditor.Protocol.Generated;

namespace OcEditor.Server;

/// <summary>
/// 工程级访问控制：project_members 为唯一真源（owner 不在 projects 上重复存储）。
///
/// 判定顺序：成员行 → 其 role；其余 → none。
/// server_admin 不再拥有跨工程特权；需要查看/修改全部工程时必须使用服务端本机控制台（物理登录）。
/// 服务端所有工程 op 都必须先经过 <see cref="Ensure"/>。
/// </summary>
internal sealed class ProjectAccess
{
    public const string Owner = "owner";
    public const string Write = "write";
    public const string Read = "read";
    public const string None = "none";

    private const string MigratedKey = "acl.migrated";

    private readonly Database _db;

    public ProjectAccess(Database db)
    {
        _db = db;
    }

    public static int Rank(string access) => access switch
    {
        Owner => 3,
        Write => 2,
        Read => 1,
        _ => 0
    };

    public static bool IsValidRole(string? role) => role is Owner or Write or Read;

    // ------------------------------------------------------------- 判定

    public string Resolve(string projectId, string? userId, bool isServerAdmin = false)
    {
        _ = isServerAdmin;
        if (string.IsNullOrEmpty(userId)) return None;
        var role = MemberRole(projectId, userId);
        return NormalizeOrNone(role);
    }

    /// <summary>给 projects.list 的每行补 access；无权工程由调用方过滤，不再返回给普通用户。</summary>
    public void Annotate(List<object?> rows, string? userId, bool isServerAdmin = false)
    {
        _ = isServerAdmin;
        if (rows.Count == 0) return;
        var mine = string.IsNullOrEmpty(userId)
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : _db.Query(
                    "SELECT project_id, role FROM project_members WHERE user_id = $user;",
                    ("$user", userId))
                .ToDictionary(
                    row => row.GetValueOrDefault("project_id") as string ?? string.Empty,
                    row => Normalize(row.GetValueOrDefault("role") as string),
                    StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row is not Dictionary<string, object?> meta) continue;
            var id = meta.GetValueOrDefault("id") as string ?? string.Empty;
            meta["access"] = mine.TryGetValue(id, out var role) ? role : None;
        }
    }

    private static string NormalizeOrNone(string? role) => role is Owner or Write or Read ? role : None;

    /// <summary>不足所需级别时抛 forbidden（details 含 projectId / required / access）。</summary>
    public string Ensure(string projectId, string? userId, string required, bool isServerAdmin = false)
    {
        var access = Resolve(projectId, userId, isServerAdmin);
        if (Rank(access) >= Rank(required)) return access;
        throw new RpcException(ProtocolConstants.ErrorIds.Forbidden,
            $"没有该工程的{Describe(required)}权限",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["projectId"] = projectId,
                ["required"] = required,
                ["access"] = access
            });
    }

    public void EnsureOwner(string projectId, string? userId, bool isServerAdmin = false)
    {
        _ = isServerAdmin;
        var access = Resolve(projectId, userId, false);
        if (access == Owner) return;
        throw new RpcException(ProtocolConstants.ErrorIds.Forbidden,
            "只有工程所有者可以执行该操作",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["projectId"] = projectId,
                ["required"] = Owner,
                ["access"] = access
            });
    }

    private static string Describe(string required) => required switch
    {
        Owner => "管理",
        Write => "写入",
        Read => "读取",
        _ => required
    };

    // ------------------------------------------------------------- 成员读取

    public List<Dictionary<string, object?>> ListMembers(string projectId)
    {
        var rows = _db.Query(
            """
            SELECT m.user_id AS userId, u.name AS username, u.display_name AS displayName,
                   m.role AS access, m.created_at AS createdAt, m.updated_at AS updatedAt
            FROM project_members m JOIN users u ON u.id = m.user_id
            WHERE m.project_id = $project
            ORDER BY CASE m.role WHEN 'owner' THEN 0 WHEN 'write' THEN 1 ELSE 2 END, u.name;
            """,
            ("$project", projectId));
        return rows.Select(row => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["userId"] = row.GetValueOrDefault("userId") as string ?? string.Empty,
            ["username"] = row.GetValueOrDefault("username") as string ?? string.Empty,
            ["displayName"] = row.GetValueOrDefault("displayName") as string ?? string.Empty,
            ["access"] = Normalize(row.GetValueOrDefault("access") as string),
            ["createdAt"] = row.GetValueOrDefault("createdAt") as string ?? string.Empty,
            ["updatedAt"] = row.GetValueOrDefault("updatedAt") as string ?? string.Empty
        }).ToList();
    }

    public List<Dictionary<string, object?>> ListCandidates(string projectId)
    {
        var rows = _db.Query(
            """
            SELECT u.id AS id, u.name AS username, u.display_name AS displayName
            FROM users u
            WHERE u.disabled_at IS NULL
              AND NOT EXISTS (
                SELECT 1 FROM project_members m WHERE m.project_id = $project AND m.user_id = u.id
              )
            ORDER BY u.name;
            """,
            ("$project", projectId));
        return rows.Select(row => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = row.GetValueOrDefault("id") as string ?? string.Empty,
            ["username"] = row.GetValueOrDefault("username") as string ?? string.Empty,
            ["displayName"] = row.GetValueOrDefault("displayName") as string ?? string.Empty
        }).ToList();
    }

    // ------------------------------------------------------------- 成员写入

    /// <summary>添加成员或调整级别；access=owner 等价转移所有权（旧 owner 降为 write）。</summary>
    public void SetMember(string projectId, string userId, string access)
    {
        if (!IsValidRole(access))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest,
                "access 只能是 read / write / owner");
        }
        if (!UserExists(userId))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"用户不存在：{userId}");
        }
        var now = Ids.NowIso();
        _db.Transaction(() =>
        {
            if (access == Owner)
            {
                _db.Execute(
                    "UPDATE project_members SET role = $write, updated_at = $now WHERE project_id = $project AND role = $owner;",
                    ("$write", Write),
                    ("$now", now),
                    ("$project", projectId),
                    ("$owner", Owner));
            }
            _db.Execute(
                """
                INSERT INTO project_members (project_id, user_id, role, created_at, updated_at)
                VALUES ($project, $user, $role, $now, $now)
                ON CONFLICT(project_id, user_id) DO UPDATE SET role = excluded.role, updated_at = excluded.updated_at;
                """,
                ("$project", projectId),
                ("$user", userId),
                ("$role", access),
                ("$now", now));
        });
    }

    public void RemoveMember(string projectId, string userId)
    {
        var role = MemberRole(projectId, userId);
        if (role is null)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.NotFound, "该用户不是工程成员");
        }
        if (role == Owner)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest,
                "不能移除工程所有者，请先转移所有权");
        }
        _db.Execute(
            "DELETE FROM project_members WHERE project_id = $project AND user_id = $user;",
            ("$project", projectId),
            ("$user", userId));
    }

    /// <summary>建工程 / 导入新工程时把创建者写成 owner。</summary>
    public void AssignOwner(string projectId, string userId)
    {
        if (!UserExists(userId)) return;
        var now = Ids.NowIso();
        _db.Execute(
            """
            INSERT OR IGNORE INTO project_members (project_id, user_id, role, created_at, updated_at)
            VALUES ($project, $user, $owner, $now, $now);
            """,
            ("$project", projectId),
            ("$user", userId),
            ("$owner", Owner),
            ("$now", now));
    }

    /// <summary>工程已存在成员时不再改写所有权（覆盖导入场景）。</summary>
    public void AssignOwnerIfUnclaimed(string projectId, string userId)
    {
        if (HasMembers(projectId)) return;
        AssignOwner(projectId, userId);
    }

    public bool HasOwner(string projectId) =>
        _db.Scalar(
            "SELECT COUNT(*) FROM project_members WHERE project_id = $project AND role = $owner;",
            ("$project", projectId),
            ("$owner", Owner)) is long count && count > 0;

    /// <summary>转移所有权：新 owner 写入后，其余 owner 降为 write。</summary>
    public void TakeOwnership(string projectId, string userId) => SetMember(projectId, userId, Owner);

    // ------------------------------------------------------------- 迁移 / 清理

    /// <summary>旧库一次性迁移：无成员行的工程归给最早的启用中 server_admin（无则最早用户）。</summary>
    public bool MigrateLegacyOwners()
    {
        var done = _db.Scalar("SELECT value FROM meta WHERE key = $key;", ("$key", MigratedKey)) as string;
        if (done == "1") return false;
        var ownerId = _db.Query(
                "SELECT id FROM users WHERE role = $role AND disabled_at IS NULL ORDER BY created_at LIMIT 1;",
                ("$role", Roles.ServerAdminKey))
            .Select(row => row.GetValueOrDefault("id") as string)
            .FirstOrDefault();
        ownerId ??= _db.Query("SELECT id FROM users ORDER BY created_at LIMIT 1;")
            .Select(row => row.GetValueOrDefault("id") as string)
            .FirstOrDefault();
        if (!string.IsNullOrEmpty(ownerId))
        {
            var projects = _db.Query(
                """
                SELECT p.id FROM projects p
                WHERE NOT EXISTS (SELECT 1 FROM project_members m WHERE m.project_id = p.id);
                """);
            var now = Ids.NowIso();
            foreach (var row in projects)
            {
                var projectId = row.GetValueOrDefault("id") as string;
                if (string.IsNullOrEmpty(projectId)) continue;
                _db.Execute(
                    """
                    INSERT OR IGNORE INTO project_members (project_id, user_id, role, created_at, updated_at)
                    VALUES ($project, $user, $owner, $now, $now);
                    """,
                    ("$project", projectId),
                    ("$user", ownerId),
                    ("$owner", Owner),
                    ("$now", now));
            }
        }
        _db.Execute(
            "INSERT INTO meta (key, value) VALUES ($key, '1') ON CONFLICT(key) DO UPDATE SET value = '1';",
            ("$key", MigratedKey));
        return true;
    }

    /// <summary>用户拥有 owner 身份的工程数量（删除用户前检查是否有可接收者）。</summary>
    public int OwnedProjectCount(string userId) =>
        Convert.ToInt32(_db.Scalar(
            "SELECT COUNT(*) FROM project_members WHERE user_id = $user AND role = $owner;",
            ("$user", userId),
            ("$owner", Owner)) ?? 0L);

    /// <summary>删除用户前把其名下 owner 工程转给新所有者，避免出现无主工程。</summary>
    public int ReassignOwnedProjects(string fromUserId, string? toUserId)
    {
        if (string.IsNullOrEmpty(toUserId) || toUserId == fromUserId) return 0;
        var owned = _db.Query(
            "SELECT project_id FROM project_members WHERE user_id = $user AND role = $owner;",
            ("$user", fromUserId),
            ("$owner", Owner));
        foreach (var row in owned)
        {
            var projectId = row.GetValueOrDefault("project_id") as string;
            if (!string.IsNullOrEmpty(projectId)) TakeOwnership(projectId, toUserId!);
        }
        return owned.Count;
    }

    // ------------------------------------------------------------- helpers

    public bool HasMembers(string projectId) =>
        _db.Scalar(
            "SELECT COUNT(*) FROM project_members WHERE project_id = $project;",
            ("$project", projectId)) is long count && count > 0;

    public string? MemberRole(string projectId, string userId) =>
        _db.Scalar(
            "SELECT role FROM project_members WHERE project_id = $project AND user_id = $user;",
            ("$project", projectId),
            ("$user", userId)) as string;

    private bool UserExists(string userId) =>
        _db.Scalar("SELECT 1 FROM users WHERE id = $id LIMIT 1;", ("$id", userId)) is not null;

    private static string Normalize(string? role) => role is Owner or Write or Read ? role : Read;
}
