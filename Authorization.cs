using OcEditor.Protocol.Generated;

namespace OcEditor.Server;

internal enum ActorKind
{
    Anonymous,
    Account,
    Console,
    System
}

internal sealed class ActorContext
{
    public ActorKind Kind { get; init; } = ActorKind.Anonymous;
    public string? UserId { get; init; }
    public string UserName { get; init; } = string.Empty;
    public string Role { get; init; } = string.Empty;
    public string Ip { get; init; } = string.Empty;
    public HashSet<string> Permissions { get; init; } = new(StringComparer.Ordinal);

    public bool IsConsoleLike => Kind is ActorKind.Console or ActorKind.System;

    public string ActorLabel => Kind switch
    {
        ActorKind.Anonymous => "anonymous",
        ActorKind.Console => "本机控制台",
        ActorKind.System => "系统",
        _ => UserName
    };

    public static ActorContext Console(string ip = "") => new()
    {
        Kind = ActorKind.Console,
        UserName = "console",
        Ip = ip,
        Permissions = new HashSet<string>(StringComparer.Ordinal)
    };
}

internal sealed class GuardDecision
{
    public bool Allowed { get; init; }
    public ushort ErrorCode { get; init; }
    public string Message { get; init; } = string.Empty;
    public Dictionary<string, object?>? Details { get; init; }
    public string OpName { get; init; } = string.Empty;
    public string Permission { get; init; } = string.Empty;
    public List<string> TargetPermissions { get; init; } = new();
    public List<string> TargetScopes { get; init; } = new();
    public string Check { get; init; } = string.Empty;
    public bool IsWrite { get; init; }
    public string ResultKind { get; init; } = "scalar";
    public string? ProjectId { get; init; }
}

/// <summary>
/// 统一授权闸门：① op.permission ∈ effective(actor) ② target_permissions ⊆ effective(actor)
/// ③ target_scope ⊆ effective_scope(actor, resource)；所有失败均 fail-closed 并交由调用方写 op.audit。
/// </summary>
internal sealed class OperationGuard
{
    private readonly Store _store;
    private readonly Accounts _accounts;
    private readonly Roles _roles;
    private readonly ProjectAccess _access;
    private readonly AuditLog _audit;

    public OperationGuard(Store store, Accounts accounts, Roles roles, ProjectAccess access, AuditLog audit)
    {
        _store = store;
        _accounts = accounts;
        _roles = roles;
        _access = access;
        _audit = audit;
    }

    public AuditLog Audit => _audit;

    /// <summary>启动自检：遍历全部 op，任一缺失/非法声明立即阻断启动。</summary>
    public static void ValidateStartup()
    {
        var errors = new List<string>();
        var knownScopes = new HashSet<string>(StringComparer.Ordinal) { "auth", "global", "project", "server" };
        var knownKinds = new HashSet<string>(StringComparer.Ordinal) { "collection", "single", "stream", "scalar" };
        var knownGrants = new HashSet<string>(StringComparer.Ordinal)
        {
            "none", "user.role", "user.existing", "role.permissions", "invite.role", "backup.all"
        };
        foreach (var (opId, opName) in ProtocolConstants.OpNames)
        {
            if (!ProtocolConstants.OpScopes.TryGetValue(opId, out var scope) || !knownScopes.Contains(scope))
            {
                errors.Add($"{opName}({opId}) 缺少合法 scope");
            }
            if (!ProtocolConstants.OpPermissions.TryGetValue(opId, out var permission) || string.IsNullOrWhiteSpace(permission))
            {
                errors.Add($"{opName}({opId}) 缺少 permission");
            }
            else if (scope == "server" && !permission.StartsWith("server.", StringComparison.Ordinal))
            {
                errors.Add($"{opName}({opId}) server op 权限非法：{permission}");
            }
            else if (scope == "auth" && !permission.StartsWith("auth.", StringComparison.Ordinal))
            {
                errors.Add($"{opName}({opId}) auth op 权限非法：{permission}");
            }
            if (scope == "project")
            {
                if (!ProtocolConstants.OpProjectGuards.TryGetValue(opId, out var guard) ||
                    string.IsNullOrWhiteSpace(guard.Field) ||
                    guard.Access is not ("read" or "write" or "owner"))
                {
                    errors.Add($"{opName}({opId}) 缺少合法工程守卫声明");
                }
            }
            if (!ProtocolConstants.OpGrants.TryGetValue(opId, out var grant) || !knownGrants.Contains(grant))
            {
                errors.Add($"{opName}({opId}) 缺少合法 grant 声明");
            }
            if (!ProtocolConstants.OpResultKinds.TryGetValue(opId, out var kind) || !knownKinds.Contains(kind))
            {
                errors.Add($"{opName}({opId}) 缺少合法 resultKind 声明");
            }
        }
        foreach (var opId in ProtocolConstants.OpPermissions.Keys.Concat(ProtocolConstants.OpScopes.Keys)
                     .Concat(ProtocolConstants.OpProjectGuards.Keys).Concat(ProtocolConstants.OpGrants.Keys)
                     .Concat(ProtocolConstants.OpResultKinds.Keys).Distinct())
        {
            if (!ProtocolConstants.OpNames.ContainsKey(opId)) errors.Add($"生成表引用了未知 opId：{opId}");
        }
        foreach (var opId in ProtocolConstants.ReadOnlyOps.Concat(ProtocolConstants.IdempotentOps))
        {
            if (!ProtocolConstants.OpNames.ContainsKey(opId)) errors.Add($"readOnly/idempotent 引用了未知 opId：{opId}");
        }
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("协议 op 策略启动自检失败（fail-closed 拒绝启动）：\n - " + string.Join("\n - ", errors));
        }
    }

    // ------------------------------------------------------------ Actor 构建

    public ActorContext BuildAccountActor(AccountUser user, string ip)
    {
        var permissions = new HashSet<string>(_roles.PermissionsForRole(user.Role), StringComparer.Ordinal)
        {
            "project.list", "project.create", "project.import", "auth.self", "auth.login"
        };
        var memberships = _store.Db.Query(
            "SELECT role FROM project_members WHERE user_id = $user;", ("$user", user.Id));
        foreach (var row in memberships)
        {
            var role = row.GetValueOrDefault("role") as string;
            permissions.Add("project.read");
            if (role is "write" or "owner") permissions.Add("project.write");
            if (role == "owner") permissions.Add("project.owner");
        }
        return new ActorContext
        {
            Kind = ActorKind.Account,
            UserId = user.Id,
            UserName = user.Name,
            Role = user.Role,
            Ip = ip,
            Permissions = permissions
        };
    }

    public ActorContext BuildAnonymousActor(string ip, bool bootstrapAllowed)
    {
        var permissions = new HashSet<string>(StringComparer.Ordinal) { "auth.login" };
        if (bootstrapAllowed)
        {
            permissions.Add("auth.bootstrap");
            foreach (var code in Roles.AllBuiltinPermissionCodes()) permissions.Add(code);
        }
        return new ActorContext
        {
            Kind = ActorKind.Anonymous,
            Ip = ip,
            Permissions = permissions
        };
    }

    public ActorContext BuildInviteActor(string? inviteRole, string ip)
    {
        var permissions = new HashSet<string>(StringComparer.Ordinal) { "auth.login" };
        if (!string.IsNullOrEmpty(inviteRole) && _roles.RoleExists(inviteRole!))
        {
            foreach (var code in _roles.PermissionsForRole(inviteRole!)) permissions.Add(code);
        }
        return new ActorContext
        {
            Kind = ActorKind.Anonymous,
            Ip = ip,
            Permissions = permissions
        };
    }

    // ------------------------------------------------------------ 三套检查

    public GuardDecision Evaluate(ActorContext actor, uint opId, Dictionary<string, object?> payload)
    {
        var isWrite = !ProtocolConstants.ReadOnlyOps.Contains(opId);
        var hasName = ProtocolConstants.OpNames.TryGetValue(opId, out var opName);
        var hasScope = ProtocolConstants.OpScopes.TryGetValue(opId, out var scope);
        var hasPermission = ProtocolConstants.OpPermissions.TryGetValue(opId, out var permission);
        var hasKind = ProtocolConstants.OpResultKinds.TryGetValue(opId, out var kindValue);
        var resultKind = kindValue ?? "scalar";
        if (!hasName || (opId & ProtocolConstants.ModOpFlag) != 0 || !hasScope ||
            !hasPermission || string.IsNullOrWhiteSpace(permission) || !hasKind)
        {
            return Deny(opId, opName ?? opId.ToString(), string.Empty, string.Empty, Array.Empty<string>(),
                Array.Empty<string>(), Array.Empty<string>(), "op", isWrite, resultKind, null,
                ProtocolConstants.ErrorIds.UnknownOp, $"未实现的操作：{opId}");
        }
        scope ??= string.Empty;
        permission ??= string.Empty;
        opName ??= string.Empty;

        // ① 操作权：op.permission ∈ effective(actor)。必须先于目标解析，避免向无权限调用者泄露目标存在性。
        if (!actor.Permissions.Contains(permission))
        {
            return Deny(opId, opName, permission, scope, Array.Empty<string>(), Array.Empty<string>(),
                new List<string> { permission }, "permission", isWrite, resultKind, null,
                ProtocolConstants.ErrorIds.Forbidden, $"缺少权限：{permission}",
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["permission"] = permission,
                    ["check"] = "permission"
                });
        }

        List<string> targetPermissions;
        List<string> targetScopes;
        string? projectId;
        try
        {
            (targetPermissions, targetScopes, projectId) = ResolveTargets(actor, opId, scope, permission, payload);
        }
        catch (TargetException error)
        {
            return Deny(opId, opName, permission, scope, Array.Empty<string>(), Array.Empty<string>(),
                Array.Empty<string>(), "target", isWrite, resultKind, null, error.Code, error.Message);
        }

        // ② 授予上限：target_permissions ⊆ effective(actor)
        var missing = targetPermissions.Where(item => !actor.Permissions.Contains(item)).ToList();
        if (missing.Count > 0)
        {
            return Deny(opId, opName, permission, scope, targetPermissions, targetScopes, missing,
                "ceiling", isWrite, resultKind, projectId, ProtocolConstants.ErrorIds.Forbidden,
                $"不能授予超出自身的权限：{missing[0]}",
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["permission"] = missing[0],
                    ["check"] = "ceiling",
                    ["targetPermissions"] = string.Join(",", missing)
                });
        }

        // ③ 作用域：target_scope ⊆ effective_scope(actor, resource)
        var deniedScope = targetScopes.FirstOrDefault(token => !ScopeAllows(actor, token));
        if (deniedScope is not null)
        {
            return Deny(opId, opName, permission, scope, targetPermissions, targetScopes,
                targetScopes.Where(token => !ScopeAllows(actor, token)).ToList(),
                "scope", isWrite, resultKind, projectId, ProtocolConstants.ErrorIds.Forbidden,
                "缺少目标资源的作用域权限",
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["check"] = "scope",
                    ["required"] = deniedScope,
                    ["access"] = actor.Kind == ActorKind.Account && projectId is not null
                        ? _access.Resolve(projectId, actor.UserId)
                        : "none"
                });
        }

        return new GuardDecision
        {
            Allowed = true,
            OpName = opName,
            Permission = permission,
            TargetPermissions = targetPermissions,
            TargetScopes = targetScopes,
            Check = "all",
            IsWrite = isWrite,
            ResultKind = resultKind,
            ProjectId = projectId
        };
    }

    private static GuardDecision Deny(
        uint opId,
        string opName,
        string permission,
        string scope,
        IReadOnlyCollection<string> targetPermissions,
        IReadOnlyCollection<string> targetScopes,
        IReadOnlyCollection<string> effectiveScope,
        string check,
        bool isWrite,
        string resultKind,
        string? projectId,
        ushort errorCode,
        string message,
        Dictionary<string, object?>? details = null)
    {
        details ??= new Dictionary<string, object?>(StringComparer.Ordinal);
        details["check"] = check;
        return new GuardDecision
        {
            Allowed = false,
            ErrorCode = errorCode,
            Message = message,
            Details = details,
            OpName = opName,
            Permission = permission,
            TargetPermissions = targetPermissions.ToList(),
            TargetScopes = targetScopes.ToList(),
            Check = check,
            IsWrite = isWrite,
            ResultKind = resultKind,
            ProjectId = projectId
        };
    }

    private sealed class TargetException : Exception
    {
        public ushort Code { get; }

        public TargetException(ushort code, string message) : base(message)
        {
            Code = code;
        }
    }

    private (List<string> TargetPermissions, List<string> TargetScopes, string? ProjectId) ResolveTargets(
        ActorContext actor,
        uint opId,
        string scope,
        string permission,
        Dictionary<string, object?> payload)
    {
        var targetPermissions = new HashSet<string>(StringComparer.Ordinal);
        var targetScopes = new List<string>();
        string? projectId = null;

        // ② 目标权限解析（按 opMeta.grant 与 auth 能力）
        var grant = ProtocolConstants.OpGrants.GetValueOrDefault(opId, "none");
        switch (grant)
        {
            case "user.role":
            {
                if (opId == ProtocolConstants.OpIds.AdminUsersCreate)
                {
                    var role = payload.GetValueOrDefault("role") as string;
                    role = string.IsNullOrWhiteSpace(role) ? "member" : role!.Trim();
                    AddRolePermissions(targetPermissions, role);
                }
                else if (opId == ProtocolConstants.OpIds.AdminUsersUpdate)
                {
                    var id = payload.GetValueOrDefault("id") as string ?? string.Empty;
                    var existing = _accounts.FindById(id) ?? throw new TargetException(ProtocolConstants.ErrorIds.NotFound, $"用户不存在：{id}");
                    foreach (var code in _roles.PermissionsForRole(existing.Role)) targetPermissions.Add(code);
                    var role = payload.GetValueOrDefault("role") as string;
                    if (!string.IsNullOrWhiteSpace(role))
                    {
                        AddRolePermissions(targetPermissions, role!.Trim());
                    }
                }
                break;
            }
            case "user.existing":
            {
                var id = payload.GetValueOrDefault("id") as string ?? string.Empty;
                AccountUser? target;
                if (opId is ProtocolConstants.OpIds.AdminUsersDelete or ProtocolConstants.OpIds.AdminUsersSetPassword)
                {
                    target = _accounts.FindById(id);
                }
                else if (opId == ProtocolConstants.OpIds.AdminSessionsRevoke)
                {
                    var token = _accounts.GetToken(id);
                    if (token is null || token.GetValueOrDefault("kind") as string is not ("session" or "pat"))
                    {
                        throw new TargetException(ProtocolConstants.ErrorIds.NotFound, $"会话不存在：{id}");
                    }
                    target = _accounts.FindById(token.GetValueOrDefault("user_id") as string ?? string.Empty);
                }
                else
                {
                    var userId = _accounts.GetDeviceUserId(id);
                    target = userId is null ? null : _accounts.FindById(userId);
                }
                if (target is null) throw new TargetException(ProtocolConstants.ErrorIds.NotFound, "目标账号不存在");
                foreach (var code in _roles.PermissionsForRole(target.Role)) targetPermissions.Add(code);
                break;
            }
            case "role.permissions":
            {
                if (opId == ProtocolConstants.OpIds.AdminRolesCreate)
                {
                    foreach (var code in ReadStringList(payload, "permissions")) targetPermissions.Add(code);
                }
                else
                {
                    var key = payload.GetValueOrDefault("key") as string ?? string.Empty;
                    var existing = _roles.GetRole(key)
                                   ?? throw new TargetException(ProtocolConstants.ErrorIds.NotFound, $"角色不存在：{key}");
                    foreach (var item in existing.GetValueOrDefault("permissions") as List<object?> ?? new List<object?>())
                    {
                        if (item is string code) targetPermissions.Add(code);
                    }
                    if (opId == ProtocolConstants.OpIds.AdminRolesUpdate && payload.ContainsKey("permissions"))
                    {
                        foreach (var code in ReadStringList(payload, "permissions")) targetPermissions.Add(code);
                    }
                }
                break;
            }
            case "invite.role":
            {
                if (opId == ProtocolConstants.OpIds.AdminInvitesCreate)
                {
                    var role = (payload.GetValueOrDefault("role") as string ?? string.Empty).Trim();
                    AddRolePermissions(targetPermissions, role);
                }
                else
                {
                    var id = payload.GetValueOrDefault("id") as string ?? string.Empty;
                    var role = _accounts.GetInviteRole(id)
                               ?? throw new TargetException(ProtocolConstants.ErrorIds.NotFound, $"邀请码不存在：{id}");
                    AddRolePermissions(targetPermissions, role);
                }
                break;
            }
            case "backup.all":
                foreach (var code in Roles.AllBuiltinPermissionCodes()) targetPermissions.Add(code);
                break;
        }

        if (opId == ProtocolConstants.OpIds.AuthLogin)
        {
            var method = payload.GetValueOrDefault("authMethod") as string ?? "password";
            if (method == "invite")
            {
                var code = payload.GetValueOrDefault("authCode") as string ?? string.Empty;
                var role = _accounts.PeekInviteRole(code)
                           ?? throw new TargetException(ProtocolConstants.ErrorIds.InviteInvalid, "邀请码无效、已过期或已被使用");
                foreach (var permissionCode in _roles.PermissionsForRole(role)) targetPermissions.Add(permissionCode);
            }
        }
        else if (opId == ProtocolConstants.OpIds.AuthBootstrap)
        {
            if (!_accounts.IsBootstrapOpen)
            {
                throw new TargetException(ProtocolConstants.ErrorIds.Unauthorized, "引导码无效或已过期（bootstrap 在首个账号创建后永久关闭）");
            }
            foreach (var code in Roles.AllBuiltinPermissionCodes()) targetPermissions.Add(code);
        }

        // ③ 目标作用域解析
        if (permission.StartsWith("server.", StringComparison.Ordinal))
        {
            targetScopes.Add("server:" + PermissionGroup(permission));
        }
        switch (scope)
        {
            case "auth":
                targetScopes.Add(actor.Kind == ActorKind.Anonymous ? "anonymous" : "self");
                break;
            case "global":
                targetScopes.Add("global");
                if (opId == ProtocolConstants.OpIds.MaintenanceReport &&
                    payload.GetValueOrDefault("projectId") is string reportProject && reportProject.Length > 0)
                {
                    projectId = reportProject;
                    targetScopes.Add($"project:{reportProject}:read");
                }
                break;
            case "server":
                break;
            case "project":
            {
                if (!ProtocolConstants.OpProjectGuards.TryGetValue(opId, out var guard))
                {
                    throw new TargetException(ProtocolConstants.ErrorIds.Forbidden, "缺少工程守卫声明");
                }
                var pid = ReadField(payload, guard.Field);
                if (string.IsNullOrEmpty(pid))
                {
                    throw new TargetException(ProtocolConstants.ErrorIds.InvalidRequest, $"{guard.Field} 必须是非空字符串");
                }
                projectId = pid!;
                if (opId == ProtocolConstants.OpIds.ImportUpload)
                {
                    if (!_store.ProjectExists(pid))
                    {
                        targetScopes.Add("project:*:create");
                    }
                    else if (payload.GetValueOrDefault("overwrite") is true)
                    {
                        targetScopes.Add($"project:{pid}:owner");
                    }
                    else
                    {
                        targetScopes.Add($"project:{pid}:write");
                    }
                }
                else
                {
                    targetScopes.Add($"project:{pid}:{guard.Access}");
                    if (opId == ProtocolConstants.OpIds.ProjectsMembersSet)
                    {
                        var access = payload.GetValueOrDefault("access") as string ?? string.Empty;
                        if (!ProjectAccess.IsValidRole(access))
                        {
                            throw new TargetException(ProtocolConstants.ErrorIds.InvalidRequest, "access 只能是 read / write / owner");
                        }
                        targetScopes.Add($"project:{pid}:{access}");
                    }
                }
                break;
            }
        }

        return (targetPermissions.ToList(), targetScopes, projectId);
    }

    private void AddRolePermissions(HashSet<string> target, string role)
    {
        if (string.IsNullOrEmpty(role) || !_roles.RoleExists(role))
        {
            throw new TargetException(ProtocolConstants.ErrorIds.RoleInvalid, $"角色不存在：{role}");
        }
        foreach (var code in _roles.PermissionsForRole(role)) target.Add(code);
    }

    private static List<string> ReadStringList(Dictionary<string, object?> payload, string field)
    {
        if (!payload.ContainsKey(field) || payload[field] is null) return new List<string>();
        if (payload[field] is not List<object?> list)
        {
            throw new TargetException(ProtocolConstants.ErrorIds.InvalidRequest, $"{field} 必须是字符串数组");
        }
        var result = new List<string>();
        foreach (var item in list)
        {
            if (item is string text) result.Add(text);
            else throw new TargetException(ProtocolConstants.ErrorIds.InvalidRequest, $"{field} 必须是字符串数组");
        }
        return result;
    }

    public static string PermissionGroup(string permission)
    {
        var parts = permission.Split('.');
        return parts.Length >= 2 ? parts[0] + "." + parts[1] : permission;
    }

    private static string? ReadField(Dictionary<string, object?> payload, string field)
    {
        object? current = payload;
        foreach (var segment in field.Split('.'))
        {
            if (current is not Dictionary<string, object?> map) return null;
            current = map.GetValueOrDefault(segment);
        }
        return current as string;
    }

    /// <summary>effective_scope(actor, resource) 判定：目标作用域 token 是否被 actor 当前作用域包含。</summary>
    public bool ScopeAllows(ActorContext actor, string token)
    {
        if (actor.IsConsoleLike) return true;
        if (token == "global") return actor.Kind == ActorKind.Account;
        if (token == "self") return actor.Kind == ActorKind.Account;
        if (token == "anonymous") return actor.Kind == ActorKind.Anonymous;
        if (token == "project:*:create") return actor.Kind == ActorKind.Account;
        if (token.StartsWith("server:", StringComparison.Ordinal))
        {
            if (actor.Kind != ActorKind.Account) return false;
            var group = token["server:".Length..];
            return actor.Permissions.Any(code => code.StartsWith("server.", StringComparison.Ordinal) &&
                                                 PermissionGroup(code) == group);
        }
        if (token.StartsWith("project:", StringComparison.Ordinal))
        {
            if (actor.Kind != ActorKind.Account || string.IsNullOrEmpty(actor.UserId)) return false;
            var parts = token.Split(':', 3);
            if (parts.Length != 3) return false;
            var projectId = parts[1];
            var required = parts[2] switch { "owner" => 3, "write" => 2, "read" => 1, _ => 9 };
            if (required == 9) return false;
            var access = _access.Resolve(projectId, actor.UserId);
            return ProjectAccess.Rank(access) >= required;
        }
        return false;
    }

    // ------------------------------------------------------------ 第 4 类规则：集合可见性

    public object? ApplyCollectionVisibility(ActorContext actor, uint opId, object? result, out bool resultEmpty)
    {
        resultEmpty = false;
        if (!ProtocolConstants.OpResultKinds.TryGetValue(opId, out var kind) || kind != "collection")
        {
            return result;
        }
        if (result is null)
        {
            resultEmpty = true;
            return new List<object?>();
        }
        if (result is Dictionary<string, object?> map && opId == ProtocolConstants.OpIds.MaintenanceReport &&
            map.GetValueOrDefault("reports") is List<object?> reports)
        {
            var visible = VisibleProjectIds(actor);
            var filtered = reports.Where(item =>
            {
                if (item is not Dictionary<string, object?> report) return true;
                var id = report.GetValueOrDefault("projectId") as string ?? string.Empty;
                return visible is null || visible.Contains(id);
            }).ToList();
            var copy = new Dictionary<string, object?>(map, StringComparer.Ordinal) { ["reports"] = filtered };
            if (filtered.Count == 0 && map.GetValueOrDefault("projectId") is null)
            {
                copy["issueCount"] = 0L;
            }
            resultEmpty = filtered.Count == 0;
            return copy;
        }
        if (result is not List<object?> list)
        {
            return result;
        }
        List<object?> filteredList = list;
        if (opId == ProtocolConstants.OpIds.ProjectsList)
        {
            var visible = VisibleProjectIds(actor);
            filteredList = list.Where(item =>
            {
                if (visible is null) return true;
                var id = (item as Dictionary<string, object?>)?.GetValueOrDefault("id") as string ?? string.Empty;
                return visible.Contains(id);
            }).ToList();
        }
        else if (opId is ProtocolConstants.OpIds.AdminAuditList or ProtocolConstants.OpIds.ProjectsAuditList)
        {
            var visible = VisibleProjectIds(actor);
            if (visible is not null)
            {
                filteredList = list.Where(item =>
                {
                    if (item is not Dictionary<string, object?> row) return true;
                    var pid = row.GetValueOrDefault("projectId") as string;
                    return string.IsNullOrEmpty(pid) || visible.Contains(pid!);
                }).ToList();
            }
        }
        resultEmpty = filteredList.Count == 0;
        return filteredList;
    }

    private HashSet<string>? VisibleProjectIds(ActorContext actor)
    {
        if (actor.IsConsoleLike) return null;
        if (actor.Kind != ActorKind.Account || string.IsNullOrEmpty(actor.UserId)) return new HashSet<string>();
        return _store.Db.Query(
                "SELECT project_id FROM project_members WHERE user_id = $user;", ("$user", actor.UserId))
            .Select(row => row.GetValueOrDefault("project_id") as string ?? string.Empty)
            .Where(id => id.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
    }

    // ------------------------------------------------------------ 行锁键与审计

    public string[] BuildLockKeys(ActorContext actor, uint opId, Dictionary<string, object?> payload)
    {
        var keys = new List<string?>();
        if (actor.Kind == ActorKind.Account && !string.IsNullOrEmpty(actor.UserId))
        {
            keys.Add("users:" + actor.UserId);
        }
        var opName = ProtocolConstants.OpNames.GetValueOrDefault(opId, string.Empty);
        var id = payload.GetValueOrDefault("id") as string;
        var key = payload.GetValueOrDefault("key") as string;
        if (opName.StartsWith("admin.users.", StringComparison.Ordinal) && !string.IsNullOrEmpty(id))
            keys.Add("users:" + id);
        if (opName.StartsWith("admin.roles.", StringComparison.Ordinal) && !string.IsNullOrEmpty(key))
            keys.Add("roles:" + key);
        if (opName.StartsWith("admin.permissions.", StringComparison.Ordinal) &&
            payload.GetValueOrDefault("code") is string code)
            keys.Add("permissions:" + code);
        if (opName.StartsWith("admin.sessions.", StringComparison.Ordinal) && !string.IsNullOrEmpty(id))
            keys.Add("tokens:" + id);
        if (opName.StartsWith("admin.devices.", StringComparison.Ordinal) && !string.IsNullOrEmpty(id))
            keys.Add("devices:" + id);
        if (opName.StartsWith("admin.invites.", StringComparison.Ordinal))
        {
            if (!string.IsNullOrEmpty(id)) keys.Add("tokens:" + id);
            if (payload.GetValueOrDefault("role") is string inviteRole) keys.Add("roles:" + inviteRole);
        }
        if (opId == ProtocolConstants.OpIds.ProjectsMembersSet &&
            payload.GetValueOrDefault("userId") is string memberUser)
            keys.Add("users:" + memberUser);
        if (ProtocolConstants.OpProjectGuards.TryGetValue(opId, out var guard))
        {
            var pid = ReadField(payload, guard.Field);
            if (!string.IsNullOrEmpty(pid)) keys.Add("projects:" + pid);
        }
        return keys.Where(item => item is not null).Select(item => item!).ToArray();
    }

    /// <summary>写 op 准入审计严格（失败抛异常→拒绝执行）；读 op 审计失败放行并告警。</summary>
    public bool WriteAudit(
        ActorContext actor,
        uint opId,
        GuardDecision? decision,
        string phase,
        string result,
        string? errorCode = null,
        bool? replayed = null,
        bool? resultEmpty = null,
        string? check = null,
        string? projectId = null,
        string? extra = null)
    {
        var opName = ProtocolConstants.OpNames.GetValueOrDefault(opId, opId.ToString());
        var isWrite = decision?.IsWrite ?? !ProtocolConstants.ReadOnlyOps.Contains(opId);
        var details = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["op"] = opName,
            ["opId"] = (long)opId,
            ["phase"] = phase,
            ["actorKind"] = actor.Kind.ToString().ToLowerInvariant(),
            ["permission"] = decision?.Permission ?? string.Empty,
            ["targetPermissions"] = string.Join(",", decision?.TargetPermissions ?? new List<string>()),
            ["targetScope"] = string.Join(",", decision?.TargetScopes ?? new List<string>()),
            ["check"] = check ?? decision?.Check ?? string.Empty,
            ["errorCode"] = errorCode ?? string.Empty,
            ["replayed"] = replayed ?? false,
            ["resultEmpty"] = resultEmpty ?? false
        };
        if (!string.IsNullOrEmpty(extra)) details["checks"] = extra;
        var actorId = actor.Kind == ActorKind.Account ? actor.UserId : null;
        var ip = string.IsNullOrEmpty(actor.Ip) ? null : actor.Ip;
        if (isWrite && phase == "admit" && result == "allowed")
        {
            _audit.WriteOrThrow(actorId, "op.audit", projectId ?? decision?.ProjectId, opName, result, ip, details, actor.ActorLabel);
            return true;
        }
        return _audit.Write(actorId, "op.audit", projectId ?? decision?.ProjectId, opName, result, ip, details, actor.ActorLabel);
    }

    public void WriteReplayAudit(ActorContext actor, uint opId, string result, string? errorCode = null, string check = "replay")
    {
        _audit.Write(
            actor.Kind == ActorKind.Account ? actor.UserId : null,
            "op.audit",
            null,
            ProtocolConstants.OpNames.GetValueOrDefault(opId, opId.ToString()),
            result,
            string.IsNullOrEmpty(actor.Ip) ? null : actor.Ip,
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["op"] = ProtocolConstants.OpNames.GetValueOrDefault(opId, opId.ToString()),
                ["opId"] = (long)opId,
                ["phase"] = "replay",
                ["actorKind"] = actor.Kind.ToString().ToLowerInvariant(),
                ["checks"] = "skipped_replay",
                ["replayed"] = true,
                ["errorCode"] = errorCode ?? string.Empty,
                ["check"] = check
            },
            actor.ActorLabel);
    }
}
