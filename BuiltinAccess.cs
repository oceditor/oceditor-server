namespace OcEditor.Server;

/// <summary>
/// 内置权限与角色种子数据：服务端 Roles 与独立迁移程序共用本文件，禁止各自维护副本。
/// </summary>
internal static class BuiltinAccess
{
    public const string ServerAdminKey = "server_admin";

    public static readonly (string Group, string Code, string Name)[] BuiltinPermissions =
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
        ("operations", "server.maintenance.run", "维护报告与修复"),
        ("operations", "server.audit.read", "查看审计日志"),
        ("operations", "server.logs.read", "查看运行日志")
    };

    public static readonly (string Key, string Name, string Description, string[] Permissions)[] BuiltinRoles =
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

    public static List<string> AllBuiltinPermissionCodes() =>
        BuiltinPermissions.Select(item => item.Code).ToList();
}
