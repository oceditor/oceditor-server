using System.Text.Json;
using System.Text.RegularExpressions;
using OcEditor.Protocol.Generated;

namespace OcEditor.Server;

/// <summary>
/// 权限目录与角色（权限字符）。内置权限/角色由 <see cref="EnsureSeed"/> 幂等写入；
/// server_admin 每次启动强制同步为全部内置权限，不存在任何虚拟角色或回环特权身份。
/// </summary>
internal sealed class Roles
{
    private static readonly Regex KeyPattern = new("^[a-z][a-z0-9_]{1,31}$", RegexOptions.CultureInvariant);
    private static readonly Regex CodePattern = new("^[a-z][a-z0-9._-]{2,63}$", RegexOptions.CultureInvariant);

    public const string ServerAdminKey = "server_admin";

    private static readonly (string Group, string Code, string Name)[] BuiltinPermissions =
    {
        ("users", "server.users.read", "查看用户"),
        ("users", "server.users.create", "创建用户"),
        ("users", "server.users.update", "编辑/禁用用户"),
        ("users", "server.users.delete", "删除用户"),
        ("users", "server.users.password", "重置用户密码"),
        ("roles", "server.roles.read", "查看角色"),
        ("roles", "server.roles.create", "创建角色"),
        ("roles", "server.roles.update", "编辑角色与授权"),
        ("roles", "server.roles.delete", "删除角色"),
        ("permissions", "server.permissions.read", "查看权限标识"),
        ("permissions", "server.permissions.create", "新增权限标识"),
        ("permissions", "server.permissions.update", "编辑权限标识"),
        ("permissions", "server.permissions.delete", "删除权限标识"),
        ("sessions", "server.sessions.read", "查看会话与令牌"),
        ("sessions", "server.sessions.revoke", "吊销会话与令牌"),
        ("sessions", "server.devices.read", "查看设备"),
        ("sessions", "server.devices.revoke", "吊销设备"),
        ("invites", "server.invites.read", "查看邀请码"),
        ("invites", "server.invites.create", "生成邀请码"),
        ("invites", "server.invites.revoke", "撤销邀请码"),
        ("operations", "server.status.read", "查看服务器状态"),
        ("operations", "server.backups.read", "查看备份"),
        ("operations", "server.backups.write", "创建/删除备份"),
        ("operations", "server.backups.restore", "还原备份"),
        ("operations", "server.maintenance.run", "维护报告与修复")
    };

    private static readonly (string Key, string Name, string Description, string[] Permissions)[] BuiltinRoles =
    {
        ("server_admin", "服务器管理员", "拥有全部服务器管理权限（固定，不可修改）",
            BuiltinPermissions.Select(item => item.Code).ToArray()),
        ("project_admin", "项目管理员", "可查看服务器状态、备份与邀请码",
            new[]
            {
                "server.status.read", "server.backups.read",
                "server.invites.read", "server.invites.create", "server.invites.revoke"
            }),
        ("member", "成员", "普通成员", Array.Empty<string>()),
        ("viewer", "只读成员", "只读成员", Array.Empty<string>())
    };

    private readonly Database _db;

    public Roles(Database db)
    {
        _db = db;
    }

    // ------------------------------------------------------------- 种子

    public void EnsureSeed()
    {
        var now = Ids.NowIso();
        foreach (var (group, code, name) in BuiltinPermissions)
        {
            _db.Execute(
                """
                INSERT OR IGNORE INTO permissions (code, name, description, group_name, builtin, created_at, updated_at)
                VALUES ($code, $name, '', $group, 1, $now, $now);
                """,
                ("$code", code),
                ("$name", name),
                ("$group", group),
                ("$now", now));
        }
        foreach (var (key, name, description, permissions) in BuiltinRoles)
        {
            _db.Execute(
                """
                INSERT OR IGNORE INTO roles (key, name, description, permissions_json, builtin, created_at, updated_at)
                VALUES ($key, $name, $desc, $perms, 1, $now, $now);
                """,
                ("$key", key),
                ("$name", name),
                ("$desc", description),
                ("$perms", JsonSerializer.Serialize(permissions)),
                ("$now", now));
        }
        // server_admin 固定拥有全部内置权限，每次启动强制同步
        var builtinPerms = JsonSerializer.Serialize(AllBuiltinPermissionCodes());
        _db.Execute(
            "UPDATE roles SET permissions_json = $perms, updated_at = $now WHERE key = $key;",
            ("$perms", builtinPerms),
            ("$now", now),
            ("$key", ServerAdminKey));
    }

    public static List<string> AllBuiltinPermissionCodes() =>
        BuiltinPermissions.Select(item => item.Code).ToList();

    // ------------------------------------------------------------- 权限目录

    public List<Dictionary<string, object?>> ListPermissions()
    {
        var rows = _db.Query(
            "SELECT code, name, description, group_name, builtin, created_at, updated_at FROM permissions ORDER BY group_name, code;");
        return rows.Select(MapPermission).ToList();
    }

    public Dictionary<string, object?>? GetPermission(string code)
    {
        var rows = _db.Query(
            "SELECT code, name, description, group_name, builtin, created_at, updated_at FROM permissions WHERE code = $code;",
            ("$code", code));
        return rows.Count == 0 ? null : MapPermission(rows[0]);
    }

    public Dictionary<string, object?> CreatePermission(string code, string? name, string? description, string? group)
    {
        code = (code ?? string.Empty).Trim();
        if (!CodePattern.IsMatch(code))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest,
                "权限标识需以小写字母开头，仅含小写字母、数字、点、下划线或连字符（3~64 位）");
        }
        if (GetPermission(code) is not null)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"权限标识已存在：{code}");
        }
        var now = Ids.NowIso();
        var finalName = string.IsNullOrWhiteSpace(name) ? code : name!.Trim();
        var finalGroup = string.IsNullOrWhiteSpace(group) ? "server" : group!.Trim();
        _db.Execute(
            """
            INSERT INTO permissions (code, name, description, group_name, builtin, created_at, updated_at)
            VALUES ($code, $name, $desc, $group, 0, $now, $now);
            """,
            ("$code", code),
            ("$name", finalName),
            ("$desc", (description ?? string.Empty).Trim()),
            ("$group", finalGroup),
            ("$now", now));
        return GetPermission(code)!;
    }

    public Dictionary<string, object?> UpdatePermission(string code, string? name, string? description, string? group)
    {
        var existing = GetPermission(code)
                       ?? throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"权限标识不存在：{code}");
        var finalName = string.IsNullOrWhiteSpace(name)
            ? existing["name"] as string ?? code
            : name!.Trim();
        var finalDescription = description is null
            ? existing["description"] as string ?? string.Empty
            : description.Trim();
        var finalGroup = string.IsNullOrWhiteSpace(group)
            ? existing["group"] as string ?? "server"
            : group!.Trim();
        _db.Execute(
            "UPDATE permissions SET name = $name, description = $desc, group_name = $group, updated_at = $now WHERE code = $code;",
            ("$name", finalName),
            ("$desc", finalDescription),
            ("$group", finalGroup),
            ("$now", Ids.NowIso()),
            ("$code", code));
        return GetPermission(code)!;
    }

    public void DeletePermission(string code)
    {
        var existing = GetPermission(code)
                       ?? throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"权限标识不存在：{code}");
        if (Convert.ToInt64(existing["builtin"]) != 0)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"内置权限标识不可删除：{code}");
        }
        _db.Transaction(() =>
        {
            _db.Execute("DELETE FROM permissions WHERE code = $code;", ("$code", code));
            var now = Ids.NowIso();
            var roles = _db.Query("SELECT key, permissions_json FROM roles;");
            foreach (var row in roles)
            {
                var list = ParsePermissions(row["permissions_json"] as string);
                if (!list.Remove(code)) continue;
                _db.Execute(
                    "UPDATE roles SET permissions_json = $perms, updated_at = $now WHERE key = $key;",
                    ("$perms", JsonSerializer.Serialize(list)),
                    ("$now", now),
                    ("$key", row["key"] as string ?? string.Empty));
            }
        });
    }

    // ------------------------------------------------------------- 角色

    public bool RoleExists(string key) =>
        _db.Scalar("SELECT COUNT(*) FROM roles WHERE key = $key;", ("$key", key)) is long count && count > 0;

    public List<Dictionary<string, object?>> ListRoles()
    {
        var rows = _db.Query(
            """
            SELECT r.key, r.name, r.description, r.permissions_json, r.builtin, r.created_at, r.updated_at,
                   (SELECT COUNT(*) FROM users u WHERE u.role = r.key) AS user_count
            FROM roles r ORDER BY r.created_at, r.key;
            """);
        return rows.Select(MapRole).ToList();
    }

    public Dictionary<string, object?>? GetRole(string key)
    {
        var rows = _db.Query(
            """
            SELECT r.key, r.name, r.description, r.permissions_json, r.builtin, r.created_at, r.updated_at,
                   (SELECT COUNT(*) FROM users u WHERE u.role = r.key) AS user_count
            FROM roles r WHERE r.key = $key;
            """,
            ("$key", key));
        return rows.Count == 0 ? null : MapRole(rows[0]);
    }

    public Dictionary<string, object?> CreateRole(string key, string? name, string? description, List<string>? permissions)
    {
        key = (key ?? string.Empty).Trim();
        if (!KeyPattern.IsMatch(key))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.RoleInvalid,
                "角色 key 需以小写字母开头，仅含小写字母、数字、下划线（2~32 位）");
        }
        if (RoleExists(key))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"角色已存在：{key}");
        }
        var normalized = ValidatePermissions(permissions);
        var now = Ids.NowIso();
        _db.Execute(
            """
            INSERT INTO roles (key, name, description, permissions_json, builtin, created_at, updated_at)
            VALUES ($key, $name, $desc, $perms, 0, $now, $now);
            """,
            ("$key", key),
            ("$name", string.IsNullOrWhiteSpace(name) ? key : name!.Trim()),
            ("$desc", (description ?? string.Empty).Trim()),
            ("$perms", JsonSerializer.Serialize(normalized)),
            ("$now", now));
        return GetRole(key)!;
    }

    public Dictionary<string, object?> UpdateRole(string key, string? name, string? description, List<string>? permissions)
    {
        var existing = GetRole(key)
                       ?? throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"角色不存在：{key}");
        if (key == ServerAdminKey)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest,
                "服务器管理员角色固定拥有全部内置权限，不可修改");
        }
        var finalName = string.IsNullOrWhiteSpace(name) ? existing["name"] as string ?? key : name!.Trim();
        var finalDescription = description is null
            ? existing["description"] as string ?? string.Empty
            : description.Trim();
        var finalPermissions = permissions is null
            ? (existing["permissions"] as List<object?> ?? new List<object?>()).OfType<string>().ToList()
            : ValidatePermissions(permissions);
        _db.Execute(
            "UPDATE roles SET name = $name, description = $desc, permissions_json = $perms, updated_at = $now WHERE key = $key;",
            ("$name", finalName),
            ("$desc", finalDescription),
            ("$perms", JsonSerializer.Serialize(finalPermissions)),
            ("$now", Ids.NowIso()),
            ("$key", key));
        return GetRole(key)!;
    }

    public void DeleteRole(string key)
    {
        var existing = GetRole(key)
                       ?? throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"角色不存在：{key}");
        if (Convert.ToInt64(existing["builtin"]) != 0)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"内置角色不可删除：{key}");
        }
        var userCount = Convert.ToInt64(_db.Scalar("SELECT COUNT(*) FROM users WHERE role = $key;", ("$key", key)) ?? 0L);
        if (userCount > 0)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest,
                $"仍有 {userCount} 个用户使用该角色，请先调整这些用户的角色");
        }
        var invites = _db.Query(
            "SELECT expires_at, revoked_at FROM tokens WHERE kind = 'invite' AND label = $key;", ("$key", key));
        var activeInvites = invites.Count(row =>
            row["revoked_at"] is null &&
            !(row["expires_at"] is string expires &&
              DateTimeOffset.TryParse(expires, out var when) && when < DateTimeOffset.UtcNow));
        if (activeInvites > 0)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest,
                $"仍有 {activeInvites} 个有效邀请码关联该角色，请先撤销这些邀请码");
        }
        _db.Execute("DELETE FROM roles WHERE key = $key;", ("$key", key));
    }

    /// <summary>角色对应的权限标识列表；角色不存在返回空列表；server_admin 始终返回全部内置权限。</summary>
    public List<string> PermissionsForRole(string roleKey)
    {
        if (roleKey == ServerAdminKey) return AllBuiltinPermissionCodes();
        var value = _db.Scalar("SELECT permissions_json FROM roles WHERE key = $key;", ("$key", roleKey)) as string;
        return value is null ? new List<string>() : ParsePermissions(value);
    }

    // ------------------------------------------------------------- op 权限映射

    /// <summary>管理类与运维类 op 所需权限标识；其余 op 返回 null（本次不做访问控制）。</summary>
    public static string? RequiredPermissionOf(uint opId) => opId switch
    {
        ProtocolConstants.OpIds.AdminStatus => "server.status.read",
        ProtocolConstants.OpIds.AdminUsersList => "server.users.read",
        ProtocolConstants.OpIds.AdminUsersCreate => "server.users.create",
        ProtocolConstants.OpIds.AdminUsersUpdate => "server.users.update",
        ProtocolConstants.OpIds.AdminUsersDelete => "server.users.delete",
        ProtocolConstants.OpIds.AdminUsersSetPassword => "server.users.password",
        ProtocolConstants.OpIds.AdminRolesList => "server.roles.read",
        ProtocolConstants.OpIds.AdminRolesCreate => "server.roles.create",
        ProtocolConstants.OpIds.AdminRolesUpdate => "server.roles.update",
        ProtocolConstants.OpIds.AdminRolesDelete => "server.roles.delete",
        ProtocolConstants.OpIds.AdminPermissionsList => "server.permissions.read",
        ProtocolConstants.OpIds.AdminPermissionsCreate => "server.permissions.create",
        ProtocolConstants.OpIds.AdminPermissionsUpdate => "server.permissions.update",
        ProtocolConstants.OpIds.AdminPermissionsDelete => "server.permissions.delete",
        ProtocolConstants.OpIds.AdminSessionsList => "server.sessions.read",
        ProtocolConstants.OpIds.AdminSessionsRevoke => "server.sessions.revoke",
        ProtocolConstants.OpIds.AdminDevicesList => "server.devices.read",
        ProtocolConstants.OpIds.AdminDevicesRevoke => "server.devices.revoke",
        ProtocolConstants.OpIds.AdminInvitesList => "server.invites.read",
        ProtocolConstants.OpIds.AdminInvitesCreate => "server.invites.create",
        ProtocolConstants.OpIds.AdminInvitesRevoke => "server.invites.revoke",
        ProtocolConstants.OpIds.BackupsList => "server.backups.read",
        ProtocolConstants.OpIds.BackupsCreate => "server.backups.write",
        ProtocolConstants.OpIds.BackupsDelete => "server.backups.write",
        ProtocolConstants.OpIds.BackupsRestore => "server.backups.restore",
        ProtocolConstants.OpIds.MaintenanceReport => "server.maintenance.run",
        ProtocolConstants.OpIds.MaintenanceRepair => "server.maintenance.run",
        _ => null
    };

    // ------------------------------------------------------------- helpers

    private List<string> ValidatePermissions(List<string>? permissions)
    {
        var list = permissions ?? new List<string>();
        var known = _db.Query("SELECT code FROM permissions;")
            .Select(row => row["code"] as string ?? string.Empty)
            .ToHashSet(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var item in list)
        {
            if (item is null || !known.Contains(item))
            {
                throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"权限标识不存在：{item}");
            }
            if (!result.Contains(item)) result.Add(item);
        }
        return result;
    }

    private static List<string> ParsePermissions(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<string>();
        try
        {
            var parsed = JsonValues.Parse(json!);
            if (parsed is List<object?> list)
            {
                return list.OfType<string>().ToList();
            }
        }
        catch
        {
            // 损坏的旧数据按无权限处理
        }
        return new List<string>();
    }

    private static Dictionary<string, object?> MapPermission(Dictionary<string, object?> row) =>
        new(StringComparer.Ordinal)
        {
            ["code"] = row["code"] as string ?? string.Empty,
            ["name"] = row["name"] as string ?? string.Empty,
            ["description"] = row["description"] as string ?? string.Empty,
            ["group"] = row["group_name"] as string ?? "server",
            ["builtin"] = Convert.ToInt64(row["builtin"] ?? 0L) != 0,
            ["createdAt"] = row["created_at"] as string ?? string.Empty,
            ["updatedAt"] = row["updated_at"] as string ?? string.Empty
        };

    private static Dictionary<string, object?> MapRole(Dictionary<string, object?> row) =>
        new(StringComparer.Ordinal)
        {
            ["key"] = row["key"] as string ?? string.Empty,
            ["name"] = row["name"] as string ?? string.Empty,
            ["description"] = row["description"] as string ?? string.Empty,
            ["permissions"] = ParsePermissions(row["permissions_json"] as string)
                .Select(item => (object?)item).ToList(),
            ["builtin"] = Convert.ToInt64(row["builtin"] ?? 0L) != 0,
            ["userCount"] = Convert.ToInt64(row["user_count"] ?? 0L),
            ["createdAt"] = row["created_at"] as string ?? string.Empty,
            ["updatedAt"] = row["updated_at"] as string ?? string.Empty
        };
}
