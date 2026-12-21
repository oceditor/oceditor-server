using OcEditor.Protocol.Generated;

namespace OcEditor.Server;

/// <summary>
/// 管理业务：admin.* RPC 与服务器控制台共用同一实例与全部校验逻辑。
/// actorUserId 为 null 表示本机控制台（不受「不能操作自己」限制，但同样保护最后一个 server_admin）。
/// </summary>
internal sealed class AdminService
{
    private readonly Accounts _accounts;
    private readonly Roles _roles;
    private readonly Store _store;
    private readonly BackupManager _backups;
    private readonly SessionRegistry _sessions;
    private readonly ServerConfig _config;
    private readonly DateTimeOffset _startedAt;
    private readonly ProjectAccess _access;
    private readonly AuditLog _audit;

    public AdminService(
        Accounts accounts,
        Roles roles,
        Store store,
        BackupManager backups,
        SessionRegistry sessions,
        ServerConfig config,
        DateTimeOffset startedAt,
        ProjectAccess access,
        AuditLog audit)
    {
        _accounts = accounts;
        _roles = roles;
        _store = store;
        _backups = backups;
        _sessions = sessions;
        _config = config;
        _startedAt = startedAt;
        _access = access;
        _audit = audit;
    }

    public Accounts Accounts => _accounts;
    public Roles Roles => _roles;
    public Store Store => _store;
    public BackupManager Backups => _backups;
    public SessionRegistry Sessions => _sessions;
    public ProjectAccess Access => _access;
    public AuditLog Audit => _audit;

    // ------------------------------------------------------------- 状态

    public Dictionary<string, object?> Status()
    {
        long databaseSize = 0;
        try
        {
            var info = new FileInfo(_store.Db.DatabasePath);
            if (info.Exists) databaseSize = info.Length;
        }
        catch
        {
            // 文件不可读时留 0
        }
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["version"] = ServerConfig.Version,
            ["apiVersion"] = (long)ServerConfig.ApiVersion,
            ["uptime"] = (long)(DateTimeOffset.UtcNow - _startedAt).TotalSeconds,
            ["dataDir"] = _config.DataDir,
            ["schemaVersion"] = (long)DatabaseSchema.Version,
            ["databaseSize"] = databaseSize,
            ["userCount"] = (long)_accounts.UserCount()
        };
    }

    // ------------------------------------------------------------- 用户

    public Dictionary<string, object?> ListUsers()
    {
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["users"] = _accounts.ListUserRows().Select(MapUser).Cast<object?>().ToList()
        };
    }

    /// <summary>操作者权限集；null 表示本机控制台（不受角色天花板限制）。</summary>
    private HashSet<string>? ActorPermissions(string? actorUserId)
    {
        if (actorUserId is null) return null;
        var actor = _accounts.FindById(actorUserId)
                    ?? throw new RpcException(ProtocolConstants.ErrorIds.Unauthorized, "操作者账号不存在");
        return new HashSet<string>(_roles.PermissionsForRole(actor.Role), StringComparer.Ordinal);
    }

    /// <summary>角色天花板：只能授予权限集 ⊆ 自身的角色。</summary>
    private void EnsureCanGrantRole(string? actorUserId, string role)
    {
        var actorPerms = ActorPermissions(actorUserId);
        if (actorPerms is null) return;
        foreach (var permission in _roles.PermissionsForRole(role))
        {
            if (actorPerms.Contains(permission)) continue;
            throw new RpcException(ProtocolConstants.ErrorIds.Forbidden,
                $"不能授予超出自身的角色/权限：{role}",
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["permission"] = permission });
        }
    }

    /// <summary>角色/权限编辑天花板：不能引入自己不具备的权限标识。</summary>
    private void EnsureCanGrantPermissions(string? actorUserId, IEnumerable<string> permissions)
    {
        var actorPerms = ActorPermissions(actorUserId);
        if (actorPerms is null) return;
        foreach (var permission in permissions)
        {
            if (actorPerms.Contains(permission)) continue;
            throw new RpcException(ProtocolConstants.ErrorIds.Forbidden,
                $"不能授予超出自身的权限：{permission}",
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["permission"] = permission });
        }
    }

    /// <summary>不能操作权限集高于/不等于自身的目标账号。</summary>
    private void EnsureCanManageUser(string? actorUserId, AccountUser target)
    {
        var actorPerms = ActorPermissions(actorUserId);
        if (actorPerms is null) return;
        foreach (var permission in _roles.PermissionsForRole(target.Role))
        {
            if (actorPerms.Contains(permission)) continue;
            throw new RpcException(ProtocolConstants.ErrorIds.Forbidden,
                $"不能操作权限高于自身的账号：{target.Name}",
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["permission"] = permission });
        }
    }

    public Dictionary<string, object?> CreateUser(
        string name,
        string? displayName,
        string? password,
        string? role,
        string? actorUserId = null)
    {
        var normalized = Accounts.NormalizeName(name ?? string.Empty);
        if (normalized.Length < 2)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, "用户名至少 2 个字符");
        }
        if (_accounts.FindByName(normalized) is not null)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"用户 {normalized} 已存在");
        }
        var finalRole = string.IsNullOrWhiteSpace(role) ? "member" : role!.Trim();
        if (!_roles.RoleExists(finalRole))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.RoleInvalid, $"角色不存在：{finalRole}");
        }
        EnsureCanGrantRole(actorUserId, finalRole);
        if (password is { Length: > 0 } && password.Length < 8)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, "密码至少 8 位");
        }
        var user = _accounts.CreateUser(
            normalized,
            password is { Length: > 0 } ? password : null,
            role: finalRole,
            displayName: string.IsNullOrWhiteSpace(displayName) ? normalized : displayName);
        _audit.Write(actorUserId, "admin.user.create", target: normalized, details: new Dictionary<string, object?>
        {
            ["role"] = finalRole
        });
        return MapUser(_accounts.GetUserRow(user.Id)!)!;
    }

    public Dictionary<string, object?> UpdateUser(
        string id,
        string? displayName,
        string? role,
        bool? disabled,
        string? actorUserId)
    {
        var existing = _accounts.FindById(id)
                       ?? throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"用户不存在：{id}");
        if (actorUserId is not null && actorUserId == id)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest,
                "不能在管理接口中修改自己的账号（请使用账号设置）");
        }
        EnsureCanManageUser(actorUserId, existing);
        var finalRole = role is null ? null : role.Trim();
        if (finalRole is not null && finalRole.Length == 0)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.RoleInvalid, "角色不能为空");
        }
        if (finalRole is not null && !_roles.RoleExists(finalRole))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.RoleInvalid, $"角色不存在：{finalRole}");
        }
        if (finalRole is not null) EnsureCanGrantRole(actorUserId, finalRole);
        if (displayName is not null && displayName.Trim().Length == 0)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, "显示名不能为空");
        }

        var roleChanged = finalRole is not null && finalRole != existing.Role;
        var willDisable = disabled == true && !existing.Disabled;
        var losingAdmin = existing.Role == Roles.ServerAdminKey &&
                          !existing.Disabled &&
                          (willDisable || roleChanged);
        if (losingAdmin && EnabledServerAdminCount() <= 1)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest,
                "不能禁用或降级最后一个启用中的服务器管理员");
        }

        _accounts.UpdateUser(id, displayName, roleChanged ? finalRole : null, disabled);
        if (roleChanged || willDisable)
        {
            _accounts.RevokeUserTokens(id);
            _sessions.KickUser(id, null, willDisable ? "账号已被禁用" : "账号角色已变更，请重新登录");
        }
        if (roleChanged)
        {
            _audit.Write(actorUserId, "admin.user.role", target: existing.Name, details: new Dictionary<string, object?>
            {
                ["role"] = finalRole
            });
        }
        if (willDisable)
        {
            _audit.Write(actorUserId, "admin.user.update", target: existing.Name, details: new Dictionary<string, object?>
            {
                ["kind"] = "disable"
            });
        }
        return MapUser(_accounts.GetUserRow(id)!)!;
    }

    public void DeleteUser(string id, string? actorUserId)
    {
        var existing = _accounts.FindById(id)
                       ?? throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"用户不存在：{id}");
        if (actorUserId is not null && actorUserId == id)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, "不能在管理接口中删除自己的账号");
        }
        EnsureCanManageUser(actorUserId, existing);
        if (existing.Role == Roles.ServerAdminKey && !existing.Disabled && EnabledServerAdminCount() <= 1)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest,
                "不能删除最后一个启用中的服务器管理员");
        }
        // 名下工程转给操作者或最早的管理员，避免出现「无主工程」
        var fallback = _accounts.List()
            .FirstOrDefault(user => user.Id != id && user.Role == Roles.ServerAdminKey && !user.Disabled)?.Id
            ?? (actorUserId == id ? null : actorUserId)
            ?? _accounts.List().FirstOrDefault(user => user.Id != id && !user.Disabled)?.Id;
        if (fallback is null && _access.OwnedProjectCount(id) > 0)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest,
                "没有可接收其工程的其他启用账号，无法删除该用户");
        }
        _access.ReassignOwnedProjects(id, fallback);
        _accounts.RevokeUserTokens(id);
        _sessions.KickUser(id, null, "账号已被删除");
        _accounts.DeleteUser(id);
        _audit.Write(actorUserId, "admin.user.delete", target: existing.Name);
    }

    public void SetPassword(string id, string newPassword, string? actorUserId)
    {
        var existing = _accounts.FindById(id)
                       ?? throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"用户不存在：{id}");
        if (actorUserId is not null && actorUserId == id)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest,
                "不能在管理接口中重置自己的密码（请使用账号设置或本机 CLI）");
        }
        EnsureCanManageUser(actorUserId, existing);
        if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 8)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, "新密码至少 8 位");
        }
        _ = existing;
        _accounts.SetPassword(id, newPassword);
        _accounts.RevokeUserTokens(id);
        _sessions.KickUser(id, null, "密码已被管理员重置，请重新登录");
        _audit.Write(actorUserId, "admin.user.password", target: existing.Name);
    }

    private int EnabledServerAdminCount() =>
        _accounts.List().Count(user => user.Role == Roles.ServerAdminKey && !user.Disabled);

    // ------------------------------------------------------------- 角色

    public Dictionary<string, object?> ListRoles() =>
        new(StringComparer.Ordinal) { ["roles"] = _roles.ListRoles().Cast<object?>().ToList() };

    public Dictionary<string, object?> CreateRole(
        string key,
        string? name,
        string? description,
        List<string>? permissions,
        string? actorUserId = null)
    {
        EnsureCanGrantPermissions(actorUserId, permissions ?? new List<string>());
        return _roles.CreateRole(key, name, description, permissions ?? new List<string>());
    }

    public Dictionary<string, object?> UpdateRole(
        string key,
        string? name,
        string? description,
        List<string>? permissions,
        string? actorUserId = null)
    {
        if (permissions is not null) EnsureCanGrantPermissions(actorUserId, permissions);
        return _roles.UpdateRole(key, name, description, permissions);
    }

    public void DeleteRole(string key, string? actorUserId = null)
    {
        _ = actorUserId;
        _roles.DeleteRole(key);
    }

    // ------------------------------------------------------------- 权限标识

    public Dictionary<string, object?> ListPermissions() =>
        new(StringComparer.Ordinal) { ["catalog"] = _roles.ListPermissions().Cast<object?>().ToList() };

    public Dictionary<string, object?> CreatePermission(string code, string? name, string? description, string? group) =>
        _roles.CreatePermission(code, name, description, group);

    public Dictionary<string, object?> UpdatePermission(string code, string? name, string? description, string? group) =>
        _roles.UpdatePermission(code, name, description, group);

    public void DeletePermission(string code) => _roles.DeletePermission(code);

    // ------------------------------------------------------------- 会话与设备

    public Dictionary<string, object?> ListSessions(bool activeOnly = true)
    {
        var sessions = _accounts.ListTokens(activeOnly).Select(row =>
        {
            var revokedAt = row.GetValueOrDefault("revokedAt") as string;
            var expiresAt = row.GetValueOrDefault("expiresAt") as string;
            var active = string.IsNullOrEmpty(revokedAt) && IsFutureOrEmpty(expiresAt);
            return (object?)new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = row.GetValueOrDefault("id") as string ?? string.Empty,
                ["userId"] = row.GetValueOrDefault("userId") as string ?? string.Empty,
                ["userName"] = row.GetValueOrDefault("userName") as string ?? string.Empty,
                ["kind"] = row.GetValueOrDefault("kind") as string ?? string.Empty,
                ["label"] = row.GetValueOrDefault("label") as string ?? string.Empty,
                ["deviceId"] = row.GetValueOrDefault("deviceId") as string ?? string.Empty,
                ["createdAt"] = row.GetValueOrDefault("createdAt") as string ?? string.Empty,
                ["lastUsedAt"] = row.GetValueOrDefault("lastUsedAt") as string,
                ["expiresAt"] = expiresAt,
                ["revokedAt"] = revokedAt,
                ["active"] = active
            };
        }).ToList();
        return new Dictionary<string, object?>(StringComparer.Ordinal) { ["sessions"] = sessions };
    }

    public void RevokeSession(string id, string? actorUserId = null)
    {
        var token = _accounts.GetToken(id)
                    ?? throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"会话不存在：{id}");
        var kind = token.GetValueOrDefault("kind") as string;
        if (kind is not ("session" or "pat"))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"会话不存在：{id}");
        }
        var ownerId = token.GetValueOrDefault("user_id") as string;
        if (!string.IsNullOrEmpty(ownerId))
        {
            var owner = _accounts.FindById(ownerId!);
            if (owner is not null) EnsureCanManageUser(actorUserId, owner);
        }
        _accounts.RevokeToken(id);
        _sessions.KickToken(id, "会话已被管理员吊销，请重新登录");
        _audit.Write(actorUserId, "admin.session.revoke", target: id);
    }

    public Dictionary<string, object?> ListDevices() =>
        new(StringComparer.Ordinal)
        {
            ["devices"] = _accounts.ListDevices().Select(row => (object?)new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = row.GetValueOrDefault("id") as string ?? string.Empty,
                ["userId"] = row.GetValueOrDefault("userId") as string ?? string.Empty,
                ["userName"] = row.GetValueOrDefault("userName") as string ?? string.Empty,
                ["name"] = row.GetValueOrDefault("name") as string ?? string.Empty,
                ["platform"] = row.GetValueOrDefault("platform") as string ?? string.Empty,
                ["clientName"] = row.GetValueOrDefault("clientName") as string ?? string.Empty,
                ["clientVersion"] = row.GetValueOrDefault("clientVersion") as string ?? string.Empty,
                ["createdAt"] = row.GetValueOrDefault("createdAt") as string ?? string.Empty,
                ["lastUsedAt"] = row.GetValueOrDefault("lastUsedAt") as string ?? string.Empty,
                ["revokedAt"] = row.GetValueOrDefault("revokedAt") as string
            }).ToList()
        };

    public void RevokeDevice(string id, string? actorUserId = null)
    {
        if (!_accounts.RevokeDevice(id))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"设备不存在：{id}");
        }
        _sessions.KickDevice(id, "设备已被管理员吊销");
        _audit.Write(actorUserId, "admin.device.revoke", target: id, details: new Dictionary<string, object?>
        {
            ["deviceId"] = id
        });
    }

    // ------------------------------------------------------------- 工程成员

    public Dictionary<string, object?> ListProjectMembers(string projectId) =>
        new(StringComparer.Ordinal)
        {
            ["members"] = _access.ListMembers(projectId).Cast<object?>().ToList()
        };

    public Dictionary<string, object?> ListProjectCandidates(string projectId) =>
        new(StringComparer.Ordinal)
        {
            ["users"] = _access.ListCandidates(projectId).Cast<object?>().ToList()
        };

    public Dictionary<string, object?> SetProjectMember(
        string projectId,
        string userId,
        string access,
        string? actorUserId)
    {
        var target = _accounts.FindById(userId)
                     ?? throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"用户不存在：{userId}");
        if (!ProjectAccess.IsValidRole(access))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest,
                "access 只能是 read / write / owner");
        }
        var before = _access.MemberRole(projectId, userId);
        _access.SetMember(projectId, userId, access);
        _audit.Write(
            actorUserId,
            access == ProjectAccess.Owner ? "project.member.takeown" : "project.member.grant",
            projectId,
            target.Name,
            details: new Dictionary<string, object?> { ["access"] = access });
        _ = before;
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["members"] = _access.ListMembers(projectId).Cast<object?>().ToList()
        };
    }

    public Dictionary<string, object?> RemoveProjectMember(string projectId, string userId, string? actorUserId)
    {
        var target = _accounts.FindById(userId);
        _access.RemoveMember(projectId, userId);
        _audit.Write(actorUserId, "project.member.revoke", projectId, target?.Name ?? userId);
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["members"] = _access.ListMembers(projectId).Cast<object?>().ToList()
        };
    }

    // ------------------------------------------------------------- 审计日志

    public Dictionary<string, object?> ListAudit(
        int? limit,
        string? before,
        string? projectId,
        string? userId,
        string? action,
        string? result) =>
        _audit.List(limit ?? 50, before, projectId, userId, action, result);

    // ------------------------------------------------------------- 邀请码

    public Dictionary<string, object?> ListInvites()
    {
        var invites = _accounts.ListInvites().Select(row =>
        {
            var revokedAt = row.GetValueOrDefault("revokedAt") as string;
            var expiresAt = row.GetValueOrDefault("expiresAt") as string;
            var active = string.IsNullOrEmpty(revokedAt) && IsFutureOrEmpty(expiresAt);
            return (object?)new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = row.GetValueOrDefault("id") as string ?? string.Empty,
                ["role"] = row.GetValueOrDefault("role") as string ?? string.Empty,
                ["createdAt"] = row.GetValueOrDefault("createdAt") as string ?? string.Empty,
                ["expiresAt"] = expiresAt,
                ["revokedAt"] = revokedAt,
                ["active"] = active
            };
        }).ToList();
        return new Dictionary<string, object?>(StringComparer.Ordinal) { ["invites"] = invites };
    }

    public Dictionary<string, object?> CreateInvite(string role, int? ttlHours, string? actorUserId = null)
    {
        var finalRole = (role ?? string.Empty).Trim();
        if (finalRole.Length == 0 || !_roles.RoleExists(finalRole))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.RoleInvalid, $"角色不存在：{finalRole}");
        }
        EnsureCanGrantRole(actorUserId, finalRole);
        var hours = ttlHours ?? 168;
        if (hours < 1 || hours > 720)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, "邀请码有效期需在 1~720 小时之间");
        }
        var createdAt = Ids.NowIso();
        var issued = _accounts.IssueInvite(finalRole, TimeSpan.FromHours(hours));
        var invite = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = issued.TokenId,
            ["role"] = finalRole,
            ["createdAt"] = createdAt,
            ["expiresAt"] = issued.ExpiresAt,
            ["revokedAt"] = null,
            ["active"] = true
        };
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["invite"] = invite,
            ["token"] = issued.Token
        };
    }

    public void RevokeInvite(string id)
    {
        if (!_accounts.RevokeInvite(id))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"邀请码不存在：{id}");
        }
    }

    // ------------------------------------------------------------- 备份（控制台复用）

    public Dictionary<string, object?> RestoreBackup(string id, string? actorUserId = null)
    {
        try
        {
            var preRestore = _backups.Create("pre-restore");
            var restored = _backups.ApplyRestore(id);
            // 鉴权世代号位于数据库之外且不可回滚：还原后递增，让备份里的旧令牌/旧会话全部失效
            _accounts.IncrementAuthEpoch();
            _sessions.KickAll("备份已还原，请重新登录");
            _audit.Write(actorUserId, "backup.restore", target: id);
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["restored"] = restored,
                ["preRestore"] = preRestore
            };
        }
        catch (RpcException)
        {
            throw;
        }
        catch (Exception error)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.RestoreFailed, error.Message);
        }
    }

    // ------------------------------------------------------------- 解析 helper

    /// <summary>从请求 map 读取可选字符串字段（缺省返回 null；类型不符报 invalid_request）。</summary>
    public static string? OptionalString(Dictionary<string, object?> payload, string field)
    {
        if (!payload.TryGetValue(field, out var value) || value is null) return null;
        if (value is string text) return text;
        throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"{field} 必须是字符串");
    }

    public static string RequireString(Dictionary<string, object?> payload, string field)
    {
        if (payload.GetValueOrDefault(field) is string value && value.Length > 0) return value;
        throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"{field} 必须是非空字符串");
    }

    public static bool? OptionalBool(Dictionary<string, object?> payload, string field)
    {
        if (!payload.TryGetValue(field, out var value) || value is null) return null;
        if (value is bool flag) return flag;
        throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"{field} 必须是布尔值");
    }

    public static int? OptionalInt(Dictionary<string, object?> payload, string field)
    {
        if (!payload.TryGetValue(field, out var value) || value is null) return null;
        return value switch
        {
            long number => checked((int)Math.Clamp(number, int.MinValue, int.MaxValue)),
            int number => number,
            ulong number when number <= long.MaxValue => checked((int)Math.Clamp((long)number, int.MinValue, int.MaxValue)),
            double number when Math.Abs(number % 1) < double.Epsilon => checked((int)Math.Clamp(number, int.MinValue, int.MaxValue)),
            _ => throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"{field} 必须是整数")
        };
    }

    /// <summary>读取字符串数组字段：缺省返回 null；传入非数组或含非字符串元素报 invalid_request。</summary>
    public static List<string>? OptionalStringList(Dictionary<string, object?> payload, string field)
    {
        if (!payload.TryGetValue(field, out var value) || value is null) return null;
        if (value is not List<object?> list)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"{field} 必须是字符串数组");
        }
        var result = new List<string>();
        foreach (var item in list)
        {
            if (item is not string text)
            {
                throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"{field} 必须是字符串数组");
            }
            result.Add(text);
        }
        return result;
    }

    // ------------------------------------------------------------- 映射 helper

    public static Dictionary<string, object?>? MapUser(Dictionary<string, object?>? row)
    {
        if (row is null) return null;
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = row.GetValueOrDefault("id") as string ?? string.Empty,
            ["name"] = row.GetValueOrDefault("name") as string ?? string.Empty,
            ["displayName"] = row.GetValueOrDefault("display_name") as string ?? string.Empty,
            ["role"] = row.GetValueOrDefault("role") as string ?? "member",
            ["disabled"] = row.GetValueOrDefault("disabled_at") is not null,
            ["passwordSet"] = Convert.ToInt64(row.GetValueOrDefault("password_set") ?? 0L) != 0,
            ["createdAt"] = row.GetValueOrDefault("created_at") as string ?? string.Empty,
            ["updatedAt"] = row.GetValueOrDefault("updated_at") as string ?? string.Empty
        };
    }

    private static bool IsFutureOrEmpty(string? expiresAt)
    {
        if (string.IsNullOrEmpty(expiresAt)) return true;
        return DateTimeOffset.TryParse(expiresAt, out var when) && when >= DateTimeOffset.UtcNow;
    }
}
