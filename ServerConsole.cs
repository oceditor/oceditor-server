using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using OcEditor.Protocol.Generated;

namespace OcEditor.Server;

/// <summary>
/// 本机交互式管理控制台（oceditor&gt;）。直接调用与 admin.* RPC 相同的 AdminService 校验逻辑，
/// 不经过 WebSocket 鉴权（拥有主机终端即拥有本机管理权），但同样保护最后一个 server_admin。
/// </summary>
internal static class ServerConsole
{
    private sealed class ConsoleCommandException : Exception
    {
        public ConsoleCommandException(string message) : base(message) { }
    }

    private sealed class ParsedArgs
    {
        public List<string> Positional { get; } = new();
        public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? Value(string name) => Values.TryGetValue(name, out var value) ? value : null;
        public bool Flag(string name) => Flags.Contains(name);
    }

    private static readonly string HelpText = """
        可用指令（子命令大小写不敏感；支持单/双引号包裹含空格参数）：
          status                                     查看服务器状态
          user list                                  列出用户
          user add <name> [--display <name>] [--role <key>] [--password <pwd>]
                                                     创建用户（角色缺省 member）
          user set <name> [--display <name>] [--role <key>] [--enable|--disable]
                                                     编辑显示名 / 角色 / 禁用状态
          user passwd <name> [--password <pwd>]      设置密码（省略 --password 时生成随机密码并只打印一次）
          user delete <name> [--yes]                 删除用户
          role list                                  列出角色（权限字符）
          role add <key> [--name <name>] [--desc <text>] [--perms <a,b|all|none>]
                                                     创建角色
          role set <key> [--name <name>] [--desc <text>] [--perms <a,b|all|none>]
                                                     编辑角色（server_admin 固定全部权限，不可修改）
          role delete <key> [--yes]                  删除自定义角色
          perm list                                  列出权限标识
          perm add <code> [--name <name>] [--group <group>] [--desc <text>]
                                                     新增自定义权限标识
          perm set <code> [--name <name>] [--group <group>] [--desc <text>]
                                                     编辑权限标识说明 / 分组
          perm delete <code> [--yes]                 删除自定义权限标识（并从角色中移除）
          session list                               列出会话与 API 令牌
          session revoke <id> [--yes]                吊销会话 / 令牌（同时踢下线）
          device list                                列出设备
          device revoke <id> [--yes]                 吊销设备（同时吊销其令牌并踢下线）
          invite list                                列出邀请码
          invite create <role> [--hours <n>]         生成邀请码（默认 168 小时）
          invite revoke <id> [--yes]                 撤销邀请码
          backup list                                列出备份
          backup create [label]                      创建备份（label 缺省 manual）
          backup delete <id> [--yes]                 删除备份
          backup restore <id> [--yes]                还原备份（先自动创建 pre-restore 备份）
          maintenance report [projectId]             维护报告（省略 projectId 为全量）
          maintenance repair <projectId> [--all|--safe-only] [--yes]
                                                     维护修复（默认仅安全修复）
          project list                               列出工程（所有者、成员数、访问摘要）
          project members <project>                  列出某工程成员与访问级别
          project permission give <project> <user> [--access read|write|owner]
                                                     授权或调整级别（owner 等价转移所有权）
          project permission revoke <project> <user> [--yes]
                                                     撤销授权（不能撤销 owner，需先 takeown）
          project takeown <project> [--user <name>] [--yes]
                                                     转移所有权（缺省给最早的管理员）
          audit list [--limit <n>] [--project <id|name>] [--user <name>] [--action <prefix>] [--result ok|denied|failed]
                                                     查看审计日志（主机终端直连，不受 RPC 权限限制）
          logs [--level <l>] [--source <s>] [--limit <n>] [--text <kw>]
                                                     查看最近的服务端运行日志（内存环形缓冲）
          log-level [debug|info|warn|error]          查看或临时调整本进程的运行日志级别（不写回 config.yml）
          help [command]                             帮助；help <command> 查看子命令用法
          exit / quit                                优雅退出服务
        """;

    public static async Task RunAsync(AdminService admin, DateTimeOffset startedAt, IHostApplicationLifetime lifetime)
    {
        var interactive = !Console.IsInputRedirected;
        if (interactive)
        {
            ServerLog.Info("console", "本机管理控制台已就绪，输入 help 查看指令（exit 退出服务）。");
            Console.Write("oceditor> ");
        }
        while (true)
        {
            string? line;
            try
            {
                line = await Console.In.ReadLineAsync();
            }
            catch
            {
                break;
            }
            if (line is null) break; // stdin EOF：仅结束控制台任务，服务继续运行
            var shouldExit = false;
            if (!string.IsNullOrWhiteSpace(line))
            {
                shouldExit = Execute(line, admin, lifetime);
            }
            if (shouldExit) break;
            if (interactive) Console.Write("oceditor> ");
        }
    }

    private static bool Execute(string line, AdminService admin, IHostApplicationLifetime lifetime)
    {
        var opName = "console.unknown";
        var result = "ok";
        string? errorCode = null;
        var shouldExit = false;
        try
        {
            var tokens = Tokenize(line);
            if (tokens.Count == 0) return false;
            var command = tokens[0].ToLowerInvariant();
            var sub = tokens.Count > 1 ? tokens[1].ToLowerInvariant() : string.Empty;
            // 控制台主体：物理登录，effective permissions 全量、effective scope 通配；仍经统一策略与审计记录
            opName = "console." + command + (sub.Length > 0 ? "." + sub : string.Empty);

            switch (command)
            {
                case "help":
                case "?":
                    PrintHelp(tokens.Count > 1 ? tokens[1] : null);
                    break;
                case "exit":
                case "quit":
                    ServerLog.Info("console", "正在优雅退出服务…");
                    lifetime.StopApplication();
                    shouldExit = true;
                    break;
                case "status":
                    PrintStatus(admin);
                    break;
                case "user":
                    HandleUser(sub, tokens, admin);
                    break;
                case "role":
                    HandleRole(sub, tokens, admin);
                    break;
                case "perm":
                    HandlePerm(sub, tokens, admin);
                    break;
                case "session":
                    HandleSession(sub, tokens, admin);
                    break;
                case "device":
                    HandleDevice(sub, tokens, admin);
                    break;
                case "invite":
                    HandleInvite(sub, tokens, admin);
                    break;
                case "backup":
                    HandleBackup(sub, tokens, admin);
                    break;
                case "maintenance":
                    HandleMaintenance(sub, tokens, admin);
                    break;
                case "project":
                    HandleProject(sub, tokens, admin);
                    break;
                case "audit":
                    HandleAudit(sub, tokens, admin);
                    break;
                case "logs":
                    HandleLogs(tokens);
                    break;
                case "log-level":
                    HandleLogLevel(tokens);
                    break;
                default:
                    Console.Error.WriteLine("未知命令，输入 help 查看全部指令");
                    result = "failed";
                    errorCode = "unknown_op";
                    break;
            }
        }
        catch (ConsoleCommandException error)
        {
            Console.Error.WriteLine($"错误：{error.Message}");
            result = "failed";
            errorCode = "invalid_request";
        }
        catch (RpcException error)
        {
            Console.Error.WriteLine($"错误：{error.Message}");
            result = "failed";
            errorCode = ProtocolConstants.ErrorNames.TryGetValue(error.Code, out var name) ? name : "error";
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"错误：{error.Message}");
            result = "failed";
            errorCode = "internal_error";
        }
        finally
        {
            try
            {
                admin.Audit.Write(null, "op.audit", target: opName, result: result,
                    details: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["op"] = opName,
                        ["phase"] = "complete",
                        ["actorKind"] = "console",
                        ["checks"] = "console_physical_actor",
                        ["errorCode"] = errorCode ?? string.Empty
                    }, actorName: "本机控制台");
            }
            catch
            {
                // 控制台审计失败不应影响终端使用
            }
            ServerLog.Info("console", $"控制台命令 {opName} 执行结果={result}{(errorCode is null ? string.Empty : $"（{errorCode}）")}");
        }
        return shouldExit;
    }

    private static void HandleLogs(List<string> tokens)
    {
        var args = Parse(tokens, 2, new[] { "--level", "--source", "--limit", "--text" }, Array.Empty<string>());
        int? limit = null;
        if (args.Value("--limit") is string rawLimit)
        {
            if (!int.TryParse(rawLimit, out var parsed))
            {
                throw new ConsoleCommandException("--limit 必须是整数");
            }
            limit = parsed;
        }
        var result = ServerLog.Query(limit, args.Value("--level"), args.Value("--source"), args.Value("--text"), null, null);
        var logs = (result["logs"] as System.Collections.IEnumerable)
            ?.Cast<Dictionary<string, object?>>()
            .ToList() ?? new List<Dictionary<string, object?>>();
        PrintTable(
            new[] { "时间", "级别", "来源", "内容" },
            logs.Select(item => new[]
            {
                item.GetValueOrDefault("at") as string ?? string.Empty,
                item.GetValueOrDefault("level") as string ?? string.Empty,
                item.GetValueOrDefault("source") as string ?? string.Empty,
                (item.GetValueOrDefault("message") as string ?? string.Empty).Replace('\n', ' ')
            }));
    }

    private static void HandleLogLevel(List<string> tokens)
    {
        if (tokens.Count < 2)
        {
            Console.WriteLine($"当前运行日志级别：{ServerLog.LevelName(ServerLog.MinLevel)}");
            return;
        }
        if (!ServerLog.TryParseLevel(tokens[1], out var level))
        {
            throw new ConsoleCommandException("日志级别只能是 debug、info、warn 或 error");
        }
        ServerLog.SetMinLevel(level);
        Console.WriteLine($"运行日志级别已调整为 {ServerLog.LevelName(level)}（仅本进程生效，不写回 config.yml）");
    }

    // ------------------------------------------------------------- 命令实现

    private static void PrintStatus(AdminService admin)
    {
        var status = admin.Status();
        Console.WriteLine($"版本：{status["version"]}");
        Console.WriteLine($"apiVersion：{status["apiVersion"]}");
        Console.WriteLine($"运行时长：{FormatDuration((long)status["uptime"]!)}");
        Console.WriteLine($"数据目录：{status["dataDir"]}");
        Console.WriteLine($"schemaVersion：{status["schemaVersion"]}");
        Console.WriteLine($"数据库大小：{status["databaseSize"]} 字节");
        Console.WriteLine($"用户数：{status["userCount"]}");
    }

    private static void HandleUser(string sub, List<string> tokens, AdminService admin)
    {
        switch (sub)
        {
            case "list":
            {
                var users = ((List<object?>)admin.ListUsers()["users"]!).Cast<Dictionary<string, object?>>().ToList();
                PrintTable(
                    new[] { "ID", "用户名", "显示名", "角色", "禁用", "设密码", "创建时间" },
                    users.Select(user => new[]
                    {
                        user["id"] as string ?? string.Empty,
                        user["name"] as string ?? string.Empty,
                        user["displayName"] as string ?? string.Empty,
                        user["role"] as string ?? string.Empty,
                        (bool)(user["disabled"] ?? false) ? "是" : "否",
                        (bool)(user["passwordSet"] ?? false) ? "是" : "否",
                        user["createdAt"] as string ?? string.Empty
                    }));
                return;
            }
            case "add":
            {
                var args = Parse(tokens, 2, new[] { "--display", "--role", "--password" }, Array.Empty<string>());
                var name = RequirePositional(args, 0, "user add <name> [--display <name>] [--role <key>] [--password <pwd>]");
                var password = args.Value("--password");
                var created = admin.CreateUser(name, args.Value("--display"), password, args.Value("--role") ?? "member");
                Console.WriteLine(
                    $"已创建用户 {created["name"]}（id={created["id"]}，角色={created["role"]}，显示名={created["displayName"]}）");
                if (string.IsNullOrEmpty(password))
                {
                    Console.WriteLine($"提示：未设置密码，可用 user passwd {created["name"]} 设置");
                }
                return;
            }
            case "set":
            {
                var args = Parse(tokens, 2, new[] { "--display", "--role" }, new[] { "--enable", "--disable" });
                var name = RequirePositional(args, 0, "user set <name> [--display <name>] [--role <key>] [--enable|--disable]");
                if (args.Flag("--enable") && args.Flag("--disable"))
                {
                    throw new ConsoleCommandException("--enable 与 --disable 不能同时使用");
                }
                var target = admin.Accounts.FindByName(name)
                             ?? throw new ConsoleCommandException($"用户不存在：{name}");
                bool? disabled = args.Flag("--disable") ? true : args.Flag("--enable") ? false : null;
                var updated = admin.UpdateUser(target.Id, args.Value("--display"), args.Value("--role"), disabled, null);
                Console.WriteLine(
                    $"已更新用户 {updated["name"]}（角色={updated["role"]}，显示名={updated["displayName"]}，禁用={((bool)(updated["disabled"] ?? false) ? "是" : "否")}）");
                return;
            }
            case "passwd":
            {
                var args = Parse(tokens, 2, new[] { "--password" }, Array.Empty<string>());
                var name = RequirePositional(args, 0, "user passwd <name> [--password <pwd>]");
                var target = admin.Accounts.FindByName(name)
                             ?? throw new ConsoleCommandException($"用户不存在：{name}");
                var generated = args.Value("--password") is null;
                var password = args.Value("--password") ?? NewRandomPassword();
                admin.SetPassword(target.Id, password, null);
                Console.WriteLine($"已重置用户 {target.Name} 的密码，并吊销其全部令牌、踢下线所有连接。");
                if (generated)
                {
                    Console.WriteLine($"新密码（仅显示一次，请立即保存）：{password}");
                }
                return;
            }
            case "delete":
            {
                var args = Parse(tokens, 2, Array.Empty<string>(), new[] { "--yes" });
                var name = RequirePositional(args, 0, "user delete <name> [--yes]");
                var target = admin.Accounts.FindByName(name)
                             ?? throw new ConsoleCommandException($"用户不存在：{name}");
                if (!Confirm($"确认删除用户 {target.Name}（id={target.Id}）？", args.Flag("--yes"))) return;
                admin.DeleteUser(target.Id, null);
                Console.WriteLine($"已删除用户 {target.Name}");
                return;
            }
            default:
                PrintHelp("user");
                return;
        }
    }

    private static void HandleRole(string sub, List<string> tokens, AdminService admin)
    {
        switch (sub)
        {
            case "list":
            {
                var roles = ((List<object?>)admin.ListRoles()["roles"]!).Cast<Dictionary<string, object?>>().ToList();
                PrintTable(
                    new[] { "权限字符", "名称", "权限数", "用户数", "内置", "描述" },
                    roles.Select(role => new[]
                    {
                        role["key"] as string ?? string.Empty,
                        role["name"] as string ?? string.Empty,
                        ((List<object?>)role["permissions"]!).Count.ToString(),
                        Convert.ToString(role["userCount"]) ?? "0",
                        (bool)(role["builtin"] ?? false) ? "是" : "否",
                        role["description"] as string ?? string.Empty
                    }));
                return;
            }
            case "add":
            {
                var args = Parse(tokens, 2, new[] { "--name", "--desc", "--perms" }, Array.Empty<string>());
                var key = RequirePositional(args, 0, "role add <key> [--name <name>] [--desc <text>] [--perms <a,b|all|none>]");
                var permissions = ParsePerms(args.Value("--perms"), admin);
                var created = admin.CreateRole(key, args.Value("--name"), args.Value("--desc"), permissions);
                Console.WriteLine(
                    $"已创建角色 {created["key"]}（名称={created["name"]}，权限数={((List<object?>)created["permissions"]!).Count}）");
                return;
            }
            case "set":
            {
                var args = Parse(tokens, 2, new[] { "--name", "--desc", "--perms" }, Array.Empty<string>());
                var key = RequirePositional(args, 0, "role set <key> [--name <name>] [--desc <text>] [--perms <a,b|all|none>]");
                var permissions = args.Value("--perms") is null ? null : ParsePerms(args.Value("--perms"), admin);
                var updated = admin.UpdateRole(key, args.Value("--name"), args.Value("--desc"), permissions);
                Console.WriteLine(
                    $"已更新角色 {updated["key"]}（名称={updated["name"]}，权限数={((List<object?>)updated["permissions"]!).Count}）");
                return;
            }
            case "delete":
            {
                var args = Parse(tokens, 2, Array.Empty<string>(), new[] { "--yes" });
                var key = RequirePositional(args, 0, "role delete <key> [--yes]");
                if (!Confirm($"确认删除角色 {key}？", args.Flag("--yes"))) return;
                admin.DeleteRole(key);
                Console.WriteLine($"已删除角色 {key}");
                return;
            }
            default:
                PrintHelp("role");
                return;
        }
    }

    private static void HandlePerm(string sub, List<string> tokens, AdminService admin)
    {
        switch (sub)
        {
            case "list":
            {
                var catalog = ((List<object?>)admin.ListPermissions()["catalog"]!).Cast<Dictionary<string, object?>>().ToList();
                PrintTable(
                    new[] { "分组", "权限标识", "名称", "内置", "描述" },
                    catalog.Select(item => new[]
                    {
                        item["group"] as string ?? string.Empty,
                        item["code"] as string ?? string.Empty,
                        item["name"] as string ?? string.Empty,
                        (bool)(item["builtin"] ?? false) ? "是" : "否",
                        item["description"] as string ?? string.Empty
                    }));
                return;
            }
            case "add":
            {
                var args = Parse(tokens, 2, new[] { "--name", "--group", "--desc" }, Array.Empty<string>());
                var code = RequirePositional(args, 0, "perm add <code> [--name <name>] [--group <group>] [--desc <text>]");
                var created = admin.CreatePermission(code, args.Value("--name"), args.Value("--desc"), args.Value("--group"));
                Console.WriteLine(
                    $"已新增权限标识 {created["code"]}（名称={created["name"]}，分组={created["group"]}）");
                return;
            }
            case "set":
            {
                var args = Parse(tokens, 2, new[] { "--name", "--group", "--desc" }, Array.Empty<string>());
                var code = RequirePositional(args, 0, "perm set <code> [--name <name>] [--group <group>] [--desc <text>]");
                var updated = admin.UpdatePermission(code, args.Value("--name"), args.Value("--desc"), args.Value("--group"));
                Console.WriteLine(
                    $"已更新权限标识 {updated["code"]}（名称={updated["name"]}，分组={updated["group"]}，描述={updated["description"]}）");
                return;
            }
            case "delete":
            {
                var args = Parse(tokens, 2, Array.Empty<string>(), new[] { "--yes" });
                var code = RequirePositional(args, 0, "perm delete <code> [--yes]");
                if (!Confirm($"确认删除权限标识 {code}（并会从所有角色中移除）？", args.Flag("--yes"))) return;
                admin.DeletePermission(code);
                Console.WriteLine($"已删除权限标识 {code}");
                return;
            }
            default:
                PrintHelp("perm");
                return;
        }
    }

    private static void HandleSession(string sub, List<string> tokens, AdminService admin)
    {
        switch (sub)
        {
            case "list":
            {
                var args = Parse(tokens, 2, Array.Empty<string>(), new[] { "--all" });
                var sessions = ((List<object?>)admin.ListSessions(!args.Flag("--all"))["sessions"]!)
                    .Cast<Dictionary<string, object?>>().ToList();
                PrintTable(
                    new[] { "ID", "用户", "类型", "Label", "设备", "有效", "创建时间", "过期时间" },
                    sessions.Select(item => new[]
                    {
                        item["id"] as string ?? string.Empty,
                        item["userName"] as string ?? string.Empty,
                        item["kind"] as string ?? string.Empty,
                        item["label"] as string ?? string.Empty,
                        item["deviceId"] as string ?? string.Empty,
                        (bool)(item["active"] ?? false) ? "是" : "否",
                        item["createdAt"] as string ?? string.Empty,
                        item["expiresAt"] as string ?? "-"
                    }));
                return;
            }
            case "revoke":
            {
                var args = Parse(tokens, 2, Array.Empty<string>(), new[] { "--yes" });
                var id = RequirePositional(args, 0, "session revoke <id> [--yes]");
                if (!Confirm($"确认吊销会话 {id}（在线连接会立即下线）？", args.Flag("--yes"))) return;
                admin.RevokeSession(id);
                Console.WriteLine($"已吊销会话 {id}");
                return;
            }
            default:
                PrintHelp("session");
                return;
        }
    }

    private static void HandleDevice(string sub, List<string> tokens, AdminService admin)
    {
        switch (sub)
        {
            case "list":
            {
                var devices = ((List<object?>)admin.ListDevices()["devices"]!).Cast<Dictionary<string, object?>>().ToList();
                PrintTable(
                    new[] { "ID", "用户", "设备", "平台", "客户端", "版本", "最近使用", "已吊销" },
                    devices.Select(item => new[]
                    {
                        item["id"] as string ?? string.Empty,
                        item["userName"] as string ?? string.Empty,
                        item["name"] as string ?? string.Empty,
                        item["platform"] as string ?? string.Empty,
                        item["clientName"] as string ?? string.Empty,
                        item["clientVersion"] as string ?? string.Empty,
                        item["lastUsedAt"] as string ?? string.Empty,
                        item["revokedAt"] is null ? "否" : "是"
                    }));
                return;
            }
            case "revoke":
            {
                var args = Parse(tokens, 2, Array.Empty<string>(), new[] { "--yes" });
                var id = RequirePositional(args, 0, "device revoke <id> [--yes]");
                if (!Confirm($"确认吊销设备 {id}（其令牌一并吊销并踢下线）？", args.Flag("--yes"))) return;
                admin.RevokeDevice(id);
                Console.WriteLine($"已吊销设备 {id}");
                return;
            }
            default:
                PrintHelp("device");
                return;
        }
    }

    private static void HandleInvite(string sub, List<string> tokens, AdminService admin)
    {
        switch (sub)
        {
            case "list":
            {
                var invites = ((List<object?>)admin.ListInvites()["invites"]!).Cast<Dictionary<string, object?>>().ToList();
                PrintTable(
                    new[] { "ID", "角色", "有效", "创建时间", "过期时间", "吊销时间" },
                    invites.Select(item => new[]
                    {
                        item["id"] as string ?? string.Empty,
                        item["role"] as string ?? string.Empty,
                        (bool)(item["active"] ?? false) ? "是" : "否",
                        item["createdAt"] as string ?? string.Empty,
                        item["expiresAt"] as string ?? "-",
                        item["revokedAt"] as string ?? "-"
                    }));
                return;
            }
            case "create":
            {
                var args = Parse(tokens, 2, new[] { "--hours" }, Array.Empty<string>());
                var role = RequirePositional(args, 0, "invite create <role> [--hours <n>]");
                int? hours = null;
                if (args.Value("--hours") is string rawHours)
                {
                    if (!int.TryParse(rawHours, out var parsed))
                    {
                        throw new ConsoleCommandException("--hours 必须是整数");
                    }
                    hours = parsed;
                }
                var created = admin.CreateInvite(role, hours);
                var invite = (Dictionary<string, object?>)created["invite"]!;
                Console.WriteLine(
                    $"OCEDITOR_INVITE {created["token"]} id={invite["id"]} role={invite["role"]} expiresAt={invite["expiresAt"]}");
                Console.WriteLine("邀请码一次性有效：请立即保存，明文不会再次显示。");
                return;
            }
            case "revoke":
            {
                var args = Parse(tokens, 2, Array.Empty<string>(), new[] { "--yes" });
                var id = RequirePositional(args, 0, "invite revoke <id> [--yes]");
                if (!Confirm($"确认撤销邀请码 {id}？", args.Flag("--yes"))) return;
                admin.RevokeInvite(id);
                Console.WriteLine($"已撤销邀请码 {id}");
                return;
            }
            default:
                PrintHelp("invite");
                return;
        }
    }

    private static void HandleBackup(string sub, List<string> tokens, AdminService admin)
    {
        switch (sub)
        {
            case "list":
            {
                var backups = admin.Backups.List();
                PrintTable(
                    new[] { "ID", "标签", "创建时间", "数据库大小", "资产数" },
                    backups.Select(item => new[]
                    {
                        item["id"] as string ?? string.Empty,
                        item["label"] as string ?? string.Empty,
                        item["createdAt"] as string ?? string.Empty,
                        Convert.ToString(item["databaseSize"]) ?? "0",
                        Convert.ToString(item["assetCount"]) ?? "0"
                    }));
                return;
            }
            case "create":
            {
                var label = tokens.Count > 2 ? tokens[2].Trim() : "manual";
                var created = admin.Backups.Create(string.IsNullOrWhiteSpace(label) ? "manual" : label);
                Console.WriteLine($"已创建备份 {created["id"]}（标签={created["label"]}，时间={created["createdAt"]}）");
                return;
            }
            case "delete":
            {
                var args = Parse(tokens, 2, Array.Empty<string>(), new[] { "--yes" });
                var id = RequirePositional(args, 0, "backup delete <id> [--yes]");
                if (!admin.Backups.List().Any(item => (item.GetValueOrDefault("id") as string) == id))
                {
                    throw new ConsoleCommandException($"备份不存在：{id}");
                }
                if (!Confirm($"确认删除备份 {id}？", args.Flag("--yes"))) return;
                admin.Backups.Delete(id);
                Console.WriteLine($"已删除备份 {id}");
                return;
            }
            case "restore":
            {
                var args = Parse(tokens, 2, Array.Empty<string>(), new[] { "--yes" });
                var id = RequirePositional(args, 0, "backup restore <id> [--yes]");
                if (!admin.Backups.List().Any(item => (item.GetValueOrDefault("id") as string) == id))
                {
                    throw new ConsoleCommandException($"备份不存在：{id}");
                }
                if (!Confirm($"确认还原备份 {id}（会先创建 pre-restore 备份，并覆盖当前数据库与资产）？", args.Flag("--yes"))) return;
                var result = admin.RestoreBackup(id);
                var restored = (Dictionary<string, object?>)result["restored"]!;
                var preRestore = (Dictionary<string, object?>)result["preRestore"]!;
                Console.WriteLine($"已还原备份 {restored.GetValueOrDefault("id")}；还原前备份：{preRestore.GetValueOrDefault("id")}");
                return;
            }
            default:
                PrintHelp("backup");
                return;
        }
    }

    private static void HandleMaintenance(string sub, List<string> tokens, AdminService admin)
    {
        switch (sub)
        {
            case "report":
            {
                var args = Parse(tokens, 2, Array.Empty<string>(), Array.Empty<string>());
                var projectId = args.Positional.Count > 0 ? args.Positional[0] : null;
                var result = new MaintenanceService(admin.Store).Report(projectId);
                if (result.TryGetValue("issueCount", out var count))
                {
                    Console.WriteLine($"问题总数：{count}");
                }
                Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }));
                return;
            }
            case "repair":
            {
                var args = Parse(tokens, 2, Array.Empty<string>(), new[] { "--all", "--safe-only", "--yes" });
                var projectId = RequirePositional(args, 0, "maintenance repair <projectId> [--all|--safe-only] [--yes]");
                if (args.Flag("--all") && args.Flag("--safe-only"))
                {
                    throw new ConsoleCommandException("--all 与 --safe-only 不能同时使用");
                }
                var safeOnly = !args.Flag("--all");
                if (!Confirm($"确认修复工程 {projectId}（{(safeOnly ? "仅安全修复" : "全部问题")}，会修改工程 revision）？", args.Flag("--yes")))
                    return;
                var result = new MaintenanceService(admin.Store).Repair(projectId, safeOnly);
                Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }));
                return;
            }
            default:
                PrintHelp("maintenance");
                return;
        }
    }

    // ------------------------------------------------------------- 工程与审计

    private static void HandleProject(string sub, List<string> tokens, AdminService admin)
    {
        switch (sub)
        {
            case "list":
            {
                var rows = admin.Store.Db.Query(
                    """
                    SELECT p.id AS id, p.name AS name, p.deleted_at AS deletedAt,
                           (SELECT COUNT(*) FROM project_members m WHERE m.project_id = p.id) AS memberCount,
                           (SELECT u.name FROM project_members m JOIN users u ON u.id = m.user_id
                              WHERE m.project_id = p.id AND m.role = 'owner' LIMIT 1) AS owner
                    FROM projects p ORDER BY p.updated_at DESC;
                    """);
                PrintTable(
                    new[] { "ID", "名称", "所有者", "成员数", "回收站" },
                    rows.Select(row => new[]
                    {
                        row.GetValueOrDefault("id") as string ?? string.Empty,
                        row.GetValueOrDefault("name") as string ?? string.Empty,
                        row.GetValueOrDefault("owner") as string ?? "（无成员：历史共享）",
                        Convert.ToString(row.GetValueOrDefault("memberCount")) ?? "0",
                        row.GetValueOrDefault("deletedAt") is null ? "否" : "是"
                    }));
                return;
            }
            case "members":
            {
                var args = Parse(tokens, 2, Array.Empty<string>(), Array.Empty<string>());
                var text = RequirePositional(args, 0, "project members <project>");
                var project = ResolveProject(admin, text);
                var projectId = project.GetValueOrDefault("id") as string ?? string.Empty;
                PrintTable(
                    new[] { "用户", "显示名", "访问级别", "加入时间" },
                    admin.Access.ListMembers(projectId).Select(item => new[]
                    {
                        item.GetValueOrDefault("username") as string ?? string.Empty,
                        item.GetValueOrDefault("displayName") as string ?? string.Empty,
                        item.GetValueOrDefault("access") as string ?? string.Empty,
                        item.GetValueOrDefault("createdAt") as string ?? string.Empty
                    }));
                return;
            }
            case "give":
                HandleGrant(tokens, admin, 2);
                return;
            case "revoke":
                HandleRevoke(tokens, admin, 2);
                return;
            case "permission":
            {
                var action = tokens.Count > 2 ? tokens[2].ToLowerInvariant() : string.Empty;
                if (action == "give") HandleGrant(tokens, admin, 3);
                else if (action == "revoke") HandleRevoke(tokens, admin, 3);
                else PrintHelp("project");
                return;
            }
            case "takeown":
            {
                var args = Parse(tokens, 2, new[] { "--user" }, new[] { "--yes" });
                var text = RequirePositional(args, 0, "project takeown <project> [--user <name>] [--yes]");
                var project = ResolveProject(admin, text);
                var projectId = project.GetValueOrDefault("id") as string ?? string.Empty;
                var ownerName = args.Value("--user") ?? EarliestAdminName(admin)
                    ?? throw new ConsoleCommandException("没有可用的服务器管理员，请用 --user 指定新所有者");
                var target = admin.Accounts.FindByName(ownerName)
                             ?? throw new ConsoleCommandException($"用户不存在：{ownerName}");
                if (!Confirm($"确认把工程「{project.GetValueOrDefault("name")}」的所有权转给 {target.Name}？", args.Flag("--yes")))
                    return;
                admin.Access.TakeOwnership(projectId, target.Id);
                admin.Audit.Write(null, "project.member.takeown", projectId, target.Name,
                    details: new Dictionary<string, object?>(StringComparer.Ordinal) { ["access"] = "owner" });
                Console.WriteLine($"已把工程所有权转给 {target.Name}（原 owner 降为可写）");
                return;
            }
            default:
                PrintHelp("project");
                return;
        }
    }

    private static void HandleGrant(List<string> tokens, AdminService admin, int start)
    {
        var args = Parse(tokens, start, new[] { "--access" }, Array.Empty<string>());
        var spec = "project permission give <project> <user> [--access read|write|owner]";
        var projectText = RequirePositional(args, 0, spec);
        var userName = RequirePositional(args, 1, spec);
        var access = (args.Value("--access") ?? "write").Trim().ToLowerInvariant();
        if (access is not ("read" or "write" or "owner"))
        {
            throw new ConsoleCommandException("--access 只能是 read / write / owner");
        }
        var project = ResolveProject(admin, projectText);
        var projectId = project.GetValueOrDefault("id") as string ?? string.Empty;
        var user = admin.Accounts.FindByName(userName)
                   ?? throw new ConsoleCommandException($"用户不存在：{userName}");
        admin.SetProjectMember(projectId, user.Id, access, null);
        Console.WriteLine($"已授权 {user.Name} 访问工程「{project.GetValueOrDefault("name")}」，级别 {access}");
    }

    private static void HandleRevoke(List<string> tokens, AdminService admin, int start)
    {
        var args = Parse(tokens, start, Array.Empty<string>(), new[] { "--yes" });
        var spec = "project permission revoke <project> <user> [--yes]";
        var projectText = RequirePositional(args, 0, spec);
        var userName = RequirePositional(args, 1, spec);
        var project = ResolveProject(admin, projectText);
        var projectId = project.GetValueOrDefault("id") as string ?? string.Empty;
        var user = admin.Accounts.FindByName(userName)
                   ?? throw new ConsoleCommandException($"用户不存在：{userName}");
        if (!Confirm($"确认撤销 {user.Name} 对工程「{project.GetValueOrDefault("name")}」的访问？", args.Flag("--yes")))
            return;
        admin.RemoveProjectMember(projectId, user.Id, null);
        Console.WriteLine($"已撤销 {user.Name} 对该工程的访问");
    }

    private static void HandleAudit(string sub, List<string> tokens, AdminService admin)
    {
        if (sub != "list")
        {
            PrintHelp("audit");
            return;
        }
        var args = Parse(tokens, 2, new[] { "--limit", "--project", "--user", "--action", "--result" }, Array.Empty<string>());
        int? limit = null;
        if (args.Value("--limit") is string rawLimit)
        {
            if (!int.TryParse(rawLimit, out var parsed))
            {
                throw new ConsoleCommandException("--limit 必须是整数");
            }
            limit = parsed;
        }
        string? projectId = null;
        if (args.Value("--project") is string projectText)
        {
            projectId = ResolveProject(admin, projectText).GetValueOrDefault("id") as string;
        }
        string? userId = null;
        if (args.Value("--user") is string userName)
        {
            userId = (admin.Accounts.FindByName(userName)
                      ?? throw new ConsoleCommandException($"用户不存在：{userName}")).Id;
        }
        var result = admin.ListAudit(limit, null, projectId, userId, args.Value("--action"), args.Value("--result"));
        var logs = (result["logs"] as System.Collections.IEnumerable)
            ?.Cast<Dictionary<string, object?>>()
            .ToList() ?? new List<Dictionary<string, object?>>();
        PrintTable(
            new[] { "时间", "操作者", "动作", "工程", "目标", "结果", "来源" },
            logs.Select(item => new[]
            {
                item.GetValueOrDefault("at") as string ?? string.Empty,
                item.GetValueOrDefault("actorName") as string ?? string.Empty,
                item.GetValueOrDefault("action") as string ?? string.Empty,
                item.GetValueOrDefault("projectId") as string ?? "-",
                item.GetValueOrDefault("target") as string ?? string.Empty,
                item.GetValueOrDefault("result") as string ?? string.Empty,
                item.GetValueOrDefault("ip") as string ?? "-"
            }));
        if (result["hasMore"] is true)
        {
            Console.WriteLine("（还有更早的记录：用 --limit 调大或按项目 / 用户过滤）");
        }
    }

    private static Dictionary<string, object?> ResolveProject(AdminService admin, string text)
    {
        var rows = admin.Store.Db.Query(
            "SELECT id, name FROM projects WHERE id = $text OR name = $text ORDER BY updated_at DESC;",
            ("$text", text));
        if (rows.Count == 0) throw new ConsoleCommandException($"工程不存在：{text}");
        if (rows.Count > 1) throw new ConsoleCommandException($"工程名称有歧义（{text}），请改用工程 id");
        return rows[0];
    }

    private static string? EarliestAdminName(AdminService admin)
    {
        var users = admin.Accounts.List()
            .Where(user => user.Role == OcEditor.Server.Roles.ServerAdminKey && !user.Disabled)
            .ToList();
        return users.Count == 0 ? null : users[0].Name;
    }

    // ------------------------------------------------------------- 解析 / 输出 helper

    private static void PrintHelp(string? command)
    {
        if (command is null)
        {
            Console.WriteLine(HelpText);
            return;
        }
        var key = command.ToLowerInvariant();
        var lines = HelpText.Split('\n')
            .Where(line => line.TrimStart().StartsWith(key + " ", StringComparison.Ordinal))
            .ToList();
        if (lines.Count == 0)
        {
            Console.WriteLine($"未找到命令帮助：{command}；输入 help 查看全部指令");
            return;
        }
        foreach (var line in lines)
        {
            Console.WriteLine(line);
            Console.WriteLine();
        }
    }

    private static void PrintTable(IReadOnlyList<string> headers, IEnumerable<string[]> rows)
    {
        var data = rows.ToList();
        var widths = headers.Select(header => header.Length).ToArray();
        foreach (var row in data)
        {
            for (var index = 0; index < widths.Length && index < row.Length; index++)
            {
                widths[index] = Math.Max(widths[index], DisplayWidth(row[index]));
            }
        }
        Console.WriteLine(FormatRow(headers.ToArray(), widths));
        Console.WriteLine(string.Join("-+-", widths.Select(width => new string('-', width))));
        foreach (var row in data)
        {
            Console.WriteLine(FormatRow(row, widths));
        }
        if (data.Count == 0)
        {
            Console.WriteLine("（无数据）");
        }
    }

    private static string FormatRow(string[] cells, int[] widths)
    {
        var builder = new StringBuilder();
        for (var index = 0; index < cells.Length; index++)
        {
            if (index > 0) builder.Append(" | ");
            var cell = cells[index] ?? string.Empty;
            builder.Append(cell);
            var pad = widths[index] - DisplayWidth(cell);
            if (pad > 0 && index < cells.Length - 1) builder.Append(' ', pad);
        }
        return builder.ToString();
    }

    /// <summary>粗略显示宽度：中日韩字符按 2 列计，便于表格对齐。</summary>
    private static int DisplayWidth(string text) =>
        text.Sum(ch => ch >= 0x2E80 ? 2 : 1);

    private static List<string> Tokenize(string line)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        var hasToken = false;
        foreach (var ch in line)
        {
            if (quote is not null)
            {
                if (ch == quote) quote = null;
                else current.Append(ch);
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (hasToken || current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
            }
            else
            {
                current.Append(ch);
            }
        }
        if (quote is not null) throw new ConsoleCommandException("引号未闭合");
        if (hasToken || current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }

    private static ParsedArgs Parse(
        IReadOnlyList<string> tokens,
        int start,
        IEnumerable<string> valueOptions,
        IEnumerable<string> flagOptions)
    {
        var values = new HashSet<string>(valueOptions, StringComparer.OrdinalIgnoreCase);
        var flags = new HashSet<string>(flagOptions, StringComparer.OrdinalIgnoreCase);
        var result = new ParsedArgs();
        for (var index = start; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                if (values.Contains(token))
                {
                    if (index + 1 >= tokens.Count) throw new ConsoleCommandException($"{token} 缺少参数");
                    result.Values[token] = tokens[++index];
                }
                else if (flags.Contains(token))
                {
                    result.Flags.Add(token);
                }
                else
                {
                    throw new ConsoleCommandException($"未知选项：{token}");
                }
            }
            else
            {
                result.Positional.Add(token);
            }
        }
        return result;
    }

    private static string RequirePositional(ParsedArgs args, int index, string usage)
    {
        if (args.Positional.Count <= index)
        {
            throw new ConsoleCommandException($"缺少参数，用法：{usage}");
        }
        return args.Positional[index];
    }

    private static List<string> ParsePerms(string? spec, AdminService admin)
    {
        var text = (spec ?? "none").Trim();
        if (text.Length == 0 || text.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return new List<string>();
        }
        if (text.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            var catalog = ((List<object?>)admin.ListPermissions()["catalog"]!).Cast<Dictionary<string, object?>>();
            return catalog.Select(item => item["code"] as string ?? string.Empty)
                .Where(code => code.Length > 0)
                .ToList();
        }
        return text.Split(',').Select(item => item.Trim()).Where(item => item.Length > 0).ToList();
    }

    private static bool Confirm(string prompt, bool yes)
    {
        if (yes) return true;
        if (Console.IsInputRedirected)
        {
            throw new ConsoleCommandException("非交互模式下必须带 --yes 才会执行该危险操作");
        }
        Console.Write($"{prompt} [y/N] ");
        var answer = Console.ReadLine();
        if (answer is not null &&
            (answer.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) ||
             answer.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        Console.WriteLine("已取消。");
        return false;
    }

    private const string PasswordAlphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    private static string NewRandomPassword()
    {
        var chars = new char[16];
        for (var index = 0; index < chars.Length; index++)
        {
            chars[index] = PasswordAlphabet[System.Security.Cryptography.RandomNumberGenerator.GetInt32(PasswordAlphabet.Length)];
        }
        var text = new string(chars);
        return string.Join('-', Enumerable.Range(0, 4).Select(group => text.Substring(group * 4, 4)));
    }

    private static string FormatDuration(long seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)span.TotalHours} 小时 {span.Minutes} 分 {span.Seconds} 秒";
    }
}
