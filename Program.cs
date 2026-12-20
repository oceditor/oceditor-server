using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting.WindowsServices;
using OcEditor.Protocol;
using OcEditor.Protocol.Generated;

namespace OcEditor.Server;

public sealed class ServerConfig
{
    public string Host { get; private init; } = "127.0.0.1";
    public int Port { get; private init; } = 4318;
    public string DataDir { get; private init; } = DefaultDataDir();
    /// <summary>允许非回环明文监听（更推荐放在 TLS 反代之后）。</summary>
    public bool AllowInsecure { get; private init; }
    /// <summary>执行 --new-invite 时先签发邀请码再退出。</summary>
    public string? NewInviteRole { get; private init; }
    public string? AdminUser { get; private init; }
    public string? AdminPassword { get; private init; }
    public string? ServeWebui { get; private init; }
    public bool ShowHelp { get; private init; }
    /// <summary>叠加更细的诊断输出（帧日志、握手细节、机器可读的 READY 行）。</summary>
    public bool Debug { get; private init; }
    public bool BackupEnabled { get; private init; } = true;
    public string? BackupDir { get; private init; }
    public double BackupIntervalHours { get; private init; } = 24;
    public int BackupRetain { get; private init; } = 7;
    /// <summary>服务端直接提供 TLS 时使用的证书（PFX/P12 或 PEM/CRT）。</summary>
    public string? TlsCertPath { get; private init; }
    /// <summary>PEM/CRT 证书对应的私钥文件。</summary>
    public string? TlsKeyPath { get; private init; }
    public string? TlsCertPassword { get; private init; }
    /// <summary>生成自签证书到指定目录后退出（安装程序使用）。</summary>
    public string? TlsGenerateDir { get; private init; }
    /// <summary>自签证书的额外主机名 / IP，逗号分隔。</summary>
    public string? TlsGenerateHosts { get; private init; }
    public int TlsGenerateDays { get; private init; } = 3650;
    /// <summary>只创建或重置管理员账号，不启动监听（安装程序使用）。</summary>
    public bool AdminOnly { get; private init; }
    /// <summary>本机交互式管理控制台：auto（默认）| on（--console）| off（--no-console）。</summary>
    public string ConsoleMode { get; private init; } = "auto";

    public const string Version = "0.3.0";
    public const int ApiVersion = 2;

    private static string DefaultDataDir()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local)) local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return Path.Combine(local, "OCEditor", "server-data");
    }

    public const string Usage = """
        oceditor-server (C#) 0.3.0
          --host <addr>        默认 127.0.0.1
          --port <n>           默认 4318，0 表示随机端口
          --data-dir <path>    数据目录
          --allow-insecure     允许非回环监听且不套 TLS（有明文风险，仅限受信内网；与 --tls-cert 互斥）
          --tls-cert <path>    服务器证书：.pfx/.p12，或 .pem/.crt（需同时给 --tls-key）
          --tls-key <path>     PEM/CRT 证书的私钥文件
          --tls-cert-password <pwd>  PFX 证书密码（可空；会出现在进程参数里）
          --tls-generate <dir> 生成自签证书与私钥后退出（安装程序使用）
          --tls-generate-host <list>  自签证书附加的主机名 / IP，逗号分隔
          --tls-generate-days <n>     自签证书有效期天数（默认 3650）
          --new-invite <role>  签发一次性邀请码并退出（role: 任意已存在角色 key，如 server_admin）
          --admin-user <name>  可选：脚本化部署时直接创建（或重置）管理员
          --admin-password <pwd>  与 --admin-user 同用；会出现在进程参数里
          --admin-only         只应用管理员账号后退出（安装程序使用）
          --console            强制开启本机交互式管理控制台（stdin 被重定向时也可用）
          --no-console         关闭本机交互式管理控制台
          --serve-webui <dir>  托管 webui 静态站点（SPA 回退）
          --no-backup          关闭定时备份
          --backup-dir <path>  备份目录（默认 <data-dir>/backups）
          --backup-interval-hours <n>  定时备份间隔小时（默认 24，正数）
          --backup-retain <n>  自动备份保留份数（默认 7，正整数）
          --debug              叠加更细的诊断输出（帧日志、握手细节、机器可读的 OCEDITOR_READY JSON）
          --help               显示帮助

        启动输出（无需任何开关）：
          监听地址、WebSocket 路径、数据目录、版本号与当前鉴权模式默认打印。

        鉴权说明：
          所有连接（包括本机回环、反向代理转发）都必须通过真实账号登录，
          不存在任何回环免鉴权或虚拟角色；回环仅决定一次性引导码是否可用。

        首次启动（空库）：
          自动创建管理员账号，并打印用户名与随机密码（仅显示一次，请立即保存）。
          忘记密码时用 --admin-user/--admin-password 重置，不会再回显旧密码。
          同时仍会打印一次性引导码（30 分钟有效、用后失效，仅本机回环可用），
          可任选其一：直接用上面的管理员账号登录，或用引导码新建自己的管理员账号。
          也可在服务端本机控制台（oceditor>）执行 user list / user passwd 等管理指令。

        非回环访问建议启用 TLS：直接用 --tls-cert/--tls-key 让服务端提供 wss，
        或把 oceditor-server 放在 nginx / frp 等反向代理后面终止 TLS。
        只有受信内网临时调试才用 `--allow-insecure` 显式接受明文风险。
        共享 --token 已彻底移除；旧配置会被提示迁移，不会被静默忽略。
        """;

    public static ServerConfig Parse(string[] args)
    {
        var host = "127.0.0.1";
        var port = 4318;
        var dataDir = DefaultDataDir();
        var allowInsecure = false;
        string? newInvite = null;
        string? adminUser = null;
        string? adminPassword = null;
        string? serveWebui = null;
        var help = false;
        var debug = false;
        var backupEnabled = true;
        string? backupDir = null;
        var backupIntervalHours = 24d;
        var backupRetain = 7;
        string? tlsCert = null;
        string? tlsKey = null;
        string? tlsPassword = null;
        string? tlsGenerateDir = null;
        string? tlsGenerateHosts = null;
        var tlsGenerateDays = 3650;
        var adminOnly = false;
        var consoleMode = "auto";

        for (var index = 0; index < args.Length; index++)
        {
            var current = args[index];
            string Next() => index + 1 < args.Length ? args[++index] : throw new ArgumentException($"{current} 缺少参数");
            switch (current)
            {
                case "--host": host = Next(); break;
                case "--port": port = int.Parse(Next()); break;
                case "--data-dir": dataDir = Next(); break;
                case "--allow-insecure": allowInsecure = true; break;
                case "--new-invite": newInvite = Next(); break;
                case "--admin-user": adminUser = Next(); break;
                case "--admin-password": adminPassword = Next(); break;
                case "--admin-only": adminOnly = true; break;
                case "--console": consoleMode = "on"; break;
                case "--no-console": consoleMode = "off"; break;
                case "--tls-cert": tlsCert = Next(); break;
                case "--tls-key": tlsKey = Next(); break;
                case "--tls-cert-password": tlsPassword = Next(); break;
                case "--tls-generate": tlsGenerateDir = Next(); break;
                case "--tls-generate-host": tlsGenerateHosts = Next(); break;
                case "--tls-generate-days":
                {
                    var value = int.Parse(Next());
                    if (value < 1 || value > 36500) throw new ArgumentException("--tls-generate-days 必须在 1..36500");
                    tlsGenerateDays = value;
                    break;
                }
                case "--token":
                    throw new ArgumentException(
                        "--token 已被移除：共享令牌无法区分用户。请改用首启引导码创建账号，或用 --new-invite 签发邀请码");
                case "--serve-webui": serveWebui = Next(); break;
                case "--no-backup": backupEnabled = false; break;
                case "--backup-dir": backupDir = Next(); break;
                case "--backup-interval-hours":
                {
                    var value = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture);
                    if (!double.IsFinite(value) || value <= 0) throw new ArgumentException("--backup-interval-hours 必须是正数");
                    backupIntervalHours = value;
                    break;
                }
                case "--backup-retain":
                {
                    var value = int.Parse(Next());
                    if (value < 1) throw new ArgumentException("--backup-retain 必须是正整数");
                    backupRetain = value;
                    break;
                }
                case "--help":
                case "-h": help = true; break;
                case "--debug": debug = true; break;
                default: throw new ArgumentException($"未知参数：{current}");
            }
        }

        if (port is < 0 or > 65535) throw new ArgumentException("端口必须在 0..65535");
        if (serveWebui is not null && !File.Exists(Path.Combine(serveWebui, "index.html")))
        {
            throw new ArgumentException("--serve-webui 目录缺少 index.html");
        }
        if (tlsCert is not null && tlsGenerateDir is not null)
        {
            throw new ArgumentException("--tls-cert 与 --tls-generate 不能同时使用");
        }
        if (tlsCert is not null)
        {
            if (!File.Exists(Path.GetFullPath(tlsCert)))
            {
                throw new ArgumentException($"--tls-cert 文件不存在：{tlsCert}");
            }
            var extension = Path.GetExtension(tlsCert).ToLowerInvariant();
            var pkcs12 = extension is ".pfx" or ".p12";
            if (pkcs12 && tlsKey is not null)
            {
                throw new ArgumentException("PFX/P12 证书已包含私钥，不能再指定 --tls-key");
            }
            if (!pkcs12 && tlsKey is null)
            {
                throw new ArgumentException("PEM/CRT 证书需要同时用 --tls-key 指定私钥文件");
            }
            if (tlsKey is not null && !File.Exists(Path.GetFullPath(tlsKey)))
            {
                throw new ArgumentException($"--tls-key 文件不存在：{tlsKey}");
            }
            if (tlsKey is not null && tlsPassword is not null)
            {
                throw new ArgumentException("PEM/CRT 证书不使用密码，请移除 --tls-cert-password");
            }
        }
        else if (tlsKey is not null || tlsPassword is not null)
        {
            throw new ArgumentException("--tls-key / --tls-cert-password 必须与 --tls-cert 同用");
        }
        if (tlsCert is not null && allowInsecure)
        {
            throw new ArgumentException("已配置 --tls-cert 时不需要 --allow-insecure：TLS 已提供加密");
        }
        if (tlsGenerateDir is not null && string.IsNullOrWhiteSpace(tlsGenerateDir))
        {
            throw new ArgumentException("--tls-generate 目录不能为空");
        }
        var loopback = host is "127.0.0.1" or "localhost" or "::1";
        if (!loopback && !allowInsecure && tlsCert is null && string.IsNullOrEmpty(serveWebui))
        {
            throw new ArgumentException(
                $"host={host} 不是回环地址：请用 --tls-cert/--tls-key 启用 TLS，" +
                "或置于反向代理后使用 wss://，或加 --allow-insecure 明确接受明文风险");
        }
        if (!loopback && tlsCert is not null)
        {
            Console.Error.WriteLine(
                "[net] 已启用 TLS：对外请使用 wss://，并确认客户端信任该证书（自签证书需在客户端手动信任）。");
        }
        else if (!loopback && allowInsecure)
        {
            Console.Error.WriteLine(
                "[net] 警告：已用 --allow-insecure 放行非回环明文监听。口令派生证明、会话令牌与工程内容都可能被旁听，" +
                "仅限受信内网临时使用。推荐做法：用 --tls-cert/--tls-key 启用 TLS，或用 nginx / Caddy 终止 TLS 后反代到 127.0.0.1。");
        }
        else if (!loopback)
        {
            Console.Error.WriteLine(
                "[net] 警告：非回环监听依赖前置反向代理终止 TLS（对外只暴露 wss://）。" +
                "请确认代理已透传 Upgrade 与 Sec-WebSocket-Protocol 头；或用 frp 把端口转发到本机回环。");
        }
        if (!string.IsNullOrEmpty(adminUser) != !string.IsNullOrEmpty(adminPassword))
        {
            throw new ArgumentException("--admin-user 与 --admin-password 必须同时提供");
        }
        if (adminPassword is { Length: < 8 })
        {
            throw new ArgumentException("--admin-password 至少 8 位");
        }
        if (adminOnly && string.IsNullOrEmpty(adminUser))
        {
            throw new ArgumentException("--admin-only 需要同时提供 --admin-user 与 --admin-password");
        }
        if (newInvite is not null && !System.Text.RegularExpressions.Regex.IsMatch(newInvite, "^[a-z][a-z0-9_]{1,31}$"))
        {
            throw new ArgumentException("--new-invite 的角色 key 需以小写字母开头，仅含小写字母、数字、下划线（2~32 位）");
        }

        return new ServerConfig
        {
            Host = host,
            Port = port,
            DataDir = Path.GetFullPath(dataDir),
            AllowInsecure = allowInsecure,
            NewInviteRole = newInvite,
            AdminUser = adminUser,
            AdminPassword = adminPassword,
            AdminOnly = adminOnly,
            ServeWebui = serveWebui is null ? null : Path.GetFullPath(serveWebui),
            ShowHelp = help,
            Debug = debug,
            BackupEnabled = backupEnabled,
            BackupDir = backupDir is null ? null : Path.GetFullPath(backupDir),
            BackupIntervalHours = backupIntervalHours,
            BackupRetain = backupRetain,
            TlsCertPath = tlsCert is null ? null : Path.GetFullPath(tlsCert),
            TlsKeyPath = tlsKey is null ? null : Path.GetFullPath(tlsKey),
            TlsCertPassword = tlsPassword,
            TlsGenerateDir = tlsGenerateDir is null ? null : Path.GetFullPath(tlsGenerateDir),
            TlsGenerateHosts = tlsGenerateHosts,
            TlsGenerateDays = tlsGenerateDays,
            ConsoleMode = consoleMode
        };
    }
}

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        ServerConfig config;
        try
        {
            config = ServerConfig.Parse(args);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"参数错误：{error.Message}");
            return 2;
        }
        if (config.ShowHelp)
        {
            Console.WriteLine(ServerConfig.Usage);
            return 0;
        }
        if (config.TlsGenerateDir is not null)
        {
            try
            {
                TlsCertificateFactory.Generate(config, Console.WriteLine);
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"证书生成失败：{error.Message}");
                return 2;
            }
        }

        X509Certificate2? tlsCertificate = null;
        if (config.TlsCertPath is not null)
        {
            try
            {
                tlsCertificate = TlsCertificateFactory.Load(config);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"证书加载失败：{error.Message}");
                return 2;
            }
        }

        using var store = new Store(config.DataDir);
        var accounts = new Accounts(store.Db);
        var roles = new Roles(store.Db);
        roles.EnsureSeed();
        if (!string.IsNullOrEmpty(config.NewInviteRole))
        {
            if (!roles.RoleExists(config.NewInviteRole))
            {
                var candidates = string.Join(", ", roles.ListRoles().Select(role => role.GetValueOrDefault("key") as string));
                Console.Error.WriteLine($"--new-invite 的角色不存在：{config.NewInviteRole}；可选角色：{candidates}");
                return 2;
            }
            var invite = accounts.IssueInvite(config.NewInviteRole);
            Console.WriteLine($"OCEDITOR_INVITE {invite.Token} role={config.NewInviteRole} expiresAt={invite.ExpiresAt}");
            Console.WriteLine("邀请码一次性有效：客户端「邀请码」方式登录后即失效。");
            return 0;
        }
        BootstrapAccounts(config, accounts);
        if (config.AdminOnly)
        {
            Console.WriteLine("[auth] 管理员账号已就绪，退出。");
            return 0;
        }
        using var backups = new BackupManager(
            store,
            config.BackupEnabled,
            config.BackupDir,
            config.BackupIntervalHours,
            config.BackupRetain);
        var builder = config.ServeWebui is null
            ? WebApplication.CreateBuilder()
            : WebApplication.CreateBuilder(new WebApplicationOptions { WebRootPath = config.ServeWebui });
        // 由 SCM（sc start）启动时切换到 WindowsServiceLifetime，向 SCM 上报启动/停止状态；
        // 普通控制台启动时该调用无副作用。
        builder.Host.UseWindowsService(options => options.ServiceName = "oceditor");
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(options => options.SingleLine = true);
        if (OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService())
        {
            // 服务模式下没有控制台，日志改写入 Windows 事件日志（来源 oceditor-server）
            builder.Logging.AddEventLog();
        }
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(options =>
        {
            var address = config.Host is "localhost" ? IPAddress.Loopback : IPAddress.Parse(config.Host);
            options.Listen(address, config.Port, listen =>
            {
                if (tlsCertificate is not null) listen.UseHttps(tlsCertificate);
            });
            options.Limits.MaxRequestBodySize = null;
        });

        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

        var startedAt = DateTimeOffset.UtcNow;
        var epochBase = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        var sessionRegistry = new SessionRegistry();
        var admin = new AdminService(accounts, roles, store, backups, sessionRegistry, config, startedAt);

        app.Map("/ws/v2", context =>
            RpcEndpoint.Handle(context, store, accounts, backups, config, startedAt, epochBase, roles, admin, sessionRegistry));

        if (config.ServeWebui is not null)
        {
            app.UseDefaultFiles();
            app.UseStaticFiles();
            app.MapFallbackToFile("index.html");
        }

        await app.StartAsync();
        var boundPort = ResolvePort(app, config.Port);
        PrintStartupSummary(config, boundPort, accounts);
        if (config.Debug)
        {
            var ready = new Dictionary<string, object?>
            {
                ["port"] = boundPort,
                ["host"] = config.Host,
                ["dataDir"] = config.DataDir,
                ["version"] = ServerConfig.Version,
                ["wsPath"] = ProtocolConstants.WsPathV2,
                ["tls"] = tlsCertificate is not null,
                ["auth"] = accounts.UserCount() > 0 ? "accounts" : "bootstrap"
            };
            Console.WriteLine($"OCEDITOR_READY {JsonSerializer.Serialize(ready)}");
            Console.Out.Flush();
        }

        backups.Schedule();
        var consoleEnabled = config.ConsoleMode switch
        {
            "on" => true,
            "off" => false,
            _ => !Console.IsInputRedirected && !WindowsServiceHelpers.IsWindowsService()
        };
        if (consoleEnabled)
        {
            _ = Task.Run(() => ServerConsole.RunAsync(admin, startedAt, app.Lifetime));
        }
        await app.WaitForShutdownAsync();
        return 0;
    }

    /// <summary>
    /// 启动期账号引导。
    /// - `--admin-user/--admin-password`：脚本化部署的可选捷径；
    /// - 空库：自动创建管理员并一次性打印用户名与随机密码，同时保留一次性引导码（30 分钟）；
    /// - 其余情况照常启动，不会有「空库谁都进不来」的死局。
    /// </summary>
    private static void BootstrapAccounts(ServerConfig config, Accounts accounts)
    {
        if (!string.IsNullOrEmpty(config.AdminUser) && !string.IsNullOrEmpty(config.AdminPassword))
        {
            var name = Accounts.NormalizeName(config.AdminUser);
            var existing = accounts.FindByName(name);
            if (existing is null)
            {
                accounts.CreateUser(name, config.AdminPassword, role: "server_admin", displayName: config.AdminUser);
                Console.WriteLine($"[auth] 已创建管理员账号 {name}");
            }
            else
            {
                accounts.SetPassword(existing.Id, config.AdminPassword);
                Console.WriteLine($"[auth] 已重置管理员账号 {name} 的密码");
            }
            return;
        }

        if (accounts.UserCount() > 0) return;

        var adminName = NewAdminName(accounts);
        var adminPassword = NewRandomPassword();
        accounts.CreateUser(adminName, adminPassword, role: "server_admin", displayName: adminName);
        PrintFirstRunAdmin(config, adminName, adminPassword);

        var code = accounts.CreateBootstrapCode(TimeSpan.FromMinutes(30));
        Console.Error.WriteLine(
            "[auth] 首次启动，另生成了一次性引导码（30 分钟内有效，用后失效，仅本机回环可用）：\n" +
            $"       BOOTSTRAP-CODE {code}\n" +
            "       它与上面的管理员账号二选一：\n" +
            "       1) 直接用上面打印的用户名 / 密码登录（推荐，找回密码见上面的重置命令）；\n" +
            "       2) 或在客户端「引导码」方式里用它新建一个你自己的管理员账号；\n" +
            "       远程使用请先执行 `oceditor-server --data-dir <dir> --new-invite server_admin` 签发邀请码。");
        Console.Out.Flush();
    }

    private const string PasswordAlphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    /// <summary>生成不重复的管理员用户名（admin_xxxx）。</summary>
    private static string NewAdminName(Accounts accounts)
    {
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var candidate = $"admin_{Convert.ToHexString(RandomNumberGenerator.GetBytes(2)).ToLowerInvariant()}";
            if (accounts.FindByName(candidate) is null) return candidate;
        }
        return $"admin_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
    }

    /// <summary>16 位随机密码，去掉易混淆字符，按 4 位分组便于抄写。</summary>
    private static string NewRandomPassword()
    {
        var chars = new char[16];
        for (var index = 0; index < chars.Length; index++)
        {
            chars[index] = PasswordAlphabet[RandomNumberGenerator.GetInt32(PasswordAlphabet.Length)];
        }
        var text = new string(chars);
        return string.Join('-', Enumerable.Range(0, 4).Select(group => text.Substring(group * 4, 4)));
    }

    /// <summary>首启管理员凭据：醒目打印一次；--debug 下额外给出机器可读行供宿主展示。</summary>
    private static void PrintFirstRunAdmin(ServerConfig config, string name, string password)
    {
        var rule = new string('=', 68);
        Console.WriteLine();
        Console.WriteLine(rule);
        Console.WriteLine("  首次启动：已创建管理员账号（仅显示一次，请立即保存）");
        Console.WriteLine($"    用户名：{name}");
        Console.WriteLine($"    密码：  {password}");
        Console.WriteLine($"  忘记密码：oceditor-server --data-dir \"{config.DataDir}\" --admin-user {name} --admin-password <新密码>");
        Console.WriteLine("  密码只在这里显示，不会写入任何日志文件；登录后请尽快在客户端修改。");
        Console.WriteLine(rule);
        Console.WriteLine();
        Console.Out.Flush();
        if (config.Debug)
        {
            var payload = new Dictionary<string, object?>
            {
                ["user"] = name,
                ["password"] = password
            };
            Console.WriteLine($"OCEDITOR_ADMIN {JsonSerializer.Serialize(payload)}");
            Console.Out.Flush();
        }
    }

    /// <summary>人读的启动摘要：无需任何开关，默认可见。</summary>
    private static void PrintStartupSummary(ServerConfig config, int boundPort, Accounts accounts)
    {
        var host = config.Host is "localhost" ? "127.0.0.1" : config.Host;
        var backupDir = config.BackupDir ?? Path.Combine(config.DataDir, "backups");
        var tls = config.TlsCertPath is not null;
        var scheme = tls ? "https" : "http";
        var wsScheme = tls ? "wss" : "ws";
        Console.WriteLine();
        Console.WriteLine($"oceditor-server {ServerConfig.Version} 已启动");
        Console.WriteLine($"  监听地址：{scheme}://{host}:{boundPort}");
        Console.WriteLine($"  WebSocket：{wsScheme}://{host}:{boundPort}{ProtocolConstants.WsPathV2}（子协议 {ProtocolConstants.WsSubprotocolV2}）");
        Console.WriteLine($"  数据目录：{config.DataDir}");
        if (tls)
        {
            Console.WriteLine($"  TLS：已启用（{Path.GetFileName(config.TlsCertPath!)}）");
        }
        Console.WriteLine($"  鉴权模式：{(accounts.UserCount() > 0 ? "已有账号（密码 / API 密钥 / 邀请码），所有连接都需登录" : "空库（可用回环 + 一次性引导码或本机控制台创建账号）")}");
        Console.WriteLine(config.BackupEnabled
            ? $"  定时备份：每 {config.BackupIntervalHours:0.##} 小时，保留 {config.BackupRetain} 份 → {backupDir}"
            : "  定时备份：已关闭");
        if (config.AllowInsecure)
        {
            Console.WriteLine("  明文监听：已开启 --allow-insecure（仅限受信内网）");
        }
        Console.WriteLine(config.Debug
            ? "  诊断：--debug 已开启（帧日志 / 握手细节）"
            : "  提示：加 --debug 可查看帧日志、握手细节与机器可读的 READY 行");
        Console.WriteLine();
        Console.Out.Flush();
    }

    private static int ResolvePort(WebApplication app, int fallback)
    {
        foreach (var url in app.Urls)
        {
            var segment = url.Split(':').LastOrDefault();
            if (int.TryParse(segment, out var port)) return port;
        }
        return fallback;
    }
}

internal sealed class RpcEndpoint
{
    public static async Task Handle(
        HttpContext context,
        Store store,
        Accounts accounts,
        BackupManager backups,
        ServerConfig config,
        DateTimeOffset startedAt,
        uint epochBase,
        Roles roles,
        AdminService admin,
        SessionRegistry sessionRegistry)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!context.WebSockets.WebSocketRequestedProtocols.Contains(ProtocolConstants.WsSubprotocolV2))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            // 浏览器拿不到响应体，这里额外给出可抓包的标记，便于反代/日志定位
            context.Response.Headers["X-OCEditor-Error"] = "subprotocol_missing";
            await context.Response.WriteAsync("需要子协议 oceditor-v2");
            return;
        }
        using var socket = await context.WebSockets.AcceptWebSocketAsync(ProtocolConstants.WsSubprotocolV2);
        var peer = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (config.Debug) Console.Error.WriteLine($"[debug] 新连接 {peer}（子协议 {ProtocolConstants.WsSubprotocolV2}）");
        var session = new Session(
            socket,
            store,
            accounts,
            backups,
            config,
            startedAt,
            epochBase,
            IsLoopbackPeer(context.Connection.RemoteIpAddress),
            roles,
            admin,
            sessionRegistry);
        await session.RunAsync(context.RequestAborted);
        if (config.Debug) Console.Error.WriteLine($"[debug] 连接结束 {peer}");
    }

    /// <summary>对端是否来自本机回环：仅决定一次性引导码入口是否可用，不参与任何鉴权或权限判定。</summary>
    private static bool IsLoopbackPeer(System.Net.IPAddress? address)
    {
        if (address is null) return false;
        if (System.Net.IPAddress.IsLoopback(address)) return true;
        return address.IsIPv4MappedToIPv6 && System.Net.IPAddress.IsLoopback(address.MapToIPv4());
    }
}

internal sealed class Session
{
    private const int MaxMessageBytes = 1024 * 1024;
    /// <summary>PBKDF2 迭代次数：登录一次算一次，够用又不至于让重连卡顿。</summary>
    /// <summary>工程数据契约版本：只有工程载荷语义变化时才升，账号表变化不影响它。</summary>
    private const string DataContractVersion = "3";
    private const int AuthIterations = 120000;
    private const int AuthSaltBytes = 32;
    private const int AuthProofBytes = 32;
    /// <summary>挑战模式名，与客户端 transportSecurity 中的白名单一致。</summary>
    private const string AuthMode = "pbkdf2-sha256";
    private readonly WebSocket _socket;
    private readonly Store _store;
    private readonly Accounts _accounts;
    private readonly BackupManager _backups;
    private readonly ServerConfig _config;
    private readonly Roles _roles;
    private readonly AdminService _admin;
    private readonly SessionRegistry _registry;
    private readonly string _connectionId;
    private readonly DateTimeOffset _startedAt;
    private readonly uint _connEpoch;
    /// <summary>每条连接独立的盐；没有任何可登录凭据时不生成。</summary>
    private readonly byte[]? _authSalt;
    /// <summary>对端来自本机回环：仅决定一次性引导码入口，不参与任何鉴权或权限判定。</summary>
    private readonly bool _loopback;
    private bool _authenticated;
    private bool _helloSeen;
    /// <summary>当前会话的凭据（账号登录成功后填充）。</summary>
    private AccountSession? _session;
    private int _authFailures;
    private const int MaxAuthFailures = 5;
    /// <summary>发送互斥：请求响应与注册表踢人共用，避免并发写同一个 WebSocket。</summary>
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    public Session(
        WebSocket socket,
        Store store,
        Accounts accounts,
        BackupManager backups,
        ServerConfig config,
        DateTimeOffset startedAt,
        uint epochBase,
        bool loopbackPeer,
        Roles roles,
        AdminService admin,
        SessionRegistry registry)
    {
        _socket = socket;
        _store = store;
        _accounts = accounts;
        _backups = backups;
        _config = config;
        _roles = roles;
        _admin = admin;
        _registry = registry;
        _startedAt = startedAt;
        _connEpoch = epochBase + (uint)RandomNumberGenerator.GetInt32(1, 1000);
        _loopback = loopbackPeer;
        var hasAccounts = accounts.UserCount() > 0;
        _authSalt = hasAccounts ? RandomNumberGenerator.GetBytes(AuthSaltBytes) : null;
        // 回环不再免鉴权：所有连接都必须通过 auth.login 使用真实账号登录
        _authenticated = false;
        _connectionId = registry.Register(this);
    }

    /// <summary>注册表要求踢下线：与普通响应共用发送互斥后关闭连接。</summary>
    public Task KickAsync(ushort code, string reason, string codeName) => CloseAsync(code, reason, codeName);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var handshakeDeadline = DateTimeOffset.UtcNow.AddMilliseconds(ProtocolConstants.HandshakeTimeoutMs);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        try
        {
            while (_socket.State == WebSocketState.Open)
            {
                timeout.CancelAfter(ProtocolConstants.IdleTimeoutMs);
                var message = await ReceiveAsync(timeout.Token);
                if (message is null) break;
                if (!_authenticated && DateTimeOffset.UtcNow > handshakeDeadline)
                {
                    await CloseAsync(ProtocolConstants.CloseCodes.Unauthorized, "handshake timeout");
                    return;
                }
                var frame = FrameCodec.Decode(message);
                if (_config.Debug)
                {
                    Console.Error.WriteLine(
                        $"[debug] ← 入站帧 type={frame.Type} op={frame.OpId} req={frame.ReqId} corr={frame.CorrId} bytes={message.Length}");
                }
                if (!await HandleFrameAsync(frame, timeout.Token)) return;
            }
        }
        catch (ProtocolException error)
        {
            await CloseAsync(ProtocolConstants.CloseCodes.ProtocolError, error.Message);
        }
        catch (WebSocketException)
        {
            // 对端断开
        }
        catch (OperationCanceledException)
        {
            // 主动关闭
        }
        finally
        {
            _registry.Unregister(_connectionId);
        }
    }

    private async Task<byte[]?> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        using var stream = new MemoryStream();
        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Binary) throw new ProtocolException("只接受二进制帧");
            stream.Write(buffer, 0, result.Count);
            if (stream.Length > MaxMessageBytes) throw new ProtocolException("帧超过 1 MiB", "payload_too_large");
            if (result.EndOfMessage) return stream.ToArray();
        }
    }

    private async Task<bool> HandleFrameAsync(Frame frame, CancellationToken cancellationToken)
    {
        switch (frame.Type)
        {
            case ProtocolConstants.FrameTypes.Hello:
                if (_helloSeen) throw new ProtocolException("重复 HELLO");
                _helloSeen = true;
                await HandleHelloAsync(frame, cancellationToken);
                return true;
            case ProtocolConstants.FrameTypes.Ping:
                await SendAsync(new Frame
                {
                    Type = ProtocolConstants.FrameTypes.Pong,
                    ConnEpoch = _connEpoch,
                    CorrId = frame.ReqId,
                    Payload = frame.Payload
                }, cancellationToken);
                return true;
            case ProtocolConstants.FrameTypes.Bye:
                await CloseAsync(ProtocolConstants.CloseCodes.ServerShutdown, "bye");
                return false;
            case ProtocolConstants.FrameTypes.Req:
                // 未认证时只放行 auth.login / auth.bootstrap，其他 op 一律按未认证处理
                if (!_authenticated &&
                    frame.OpId != ProtocolConstants.OpIds.AuthLogin &&
                    frame.OpId != ProtocolConstants.OpIds.AuthBootstrap)
                    throw new ProtocolException("未认证", "unauthorized");
                await HandleRequestAsync(frame, cancellationToken);
                return true;
            case ProtocolConstants.FrameTypes.Stream:
                if (!_authenticated) throw new ProtocolException("未认证", "unauthorized");
                await HandleStreamFrameAsync(frame, cancellationToken);
                return true;
            default:
                throw new ProtocolException($"该状态不接受帧类型 {frame.Type}");
        }
    }

    private async Task HandleHelloAsync(Frame frame, CancellationToken cancellationToken)
    {
        if (JsonValues.Normalize(Cbor.Decode(frame.Payload)) is not Dictionary<string, object?> hello)
        {
            throw new ProtocolException("HELLO 载荷必须是 CBOR map");
        }

        // 协议版本必须与本地主版本有交集；没有交集按 4400 拒绝（客户端据此提示升级）
        if (hello.GetValueOrDefault("versions") is List<object?> versions &&
            versions.Count > 0 &&
            !versions.Any(IsMajorVersion))
        {
            var offered = string.Join(",", versions.Select(item => item?.ToString()));
            await CloseAsync(
                ProtocolConstants.CloseCodes.ProtocolError,
                $"协议版本不兼容：服务端支持 {ProtocolConstants.Major}，客户端提供 {offered}");
            return;
        }

        if (hello.ContainsKey("token"))
        {
            // 共享令牌已移除：明确拒绝并提示迁移，而不是静默忽略
            await CloseAsync(ProtocolConstants.CloseCodes.Unauthorized,
                "共享 token 已移除，请改用账号、API 密钥或邀请码登录");
            throw new ProtocolException("共享 token 已移除", "unauthorized");
        }
        var hasAccounts = _accounts.UserCount() > 0;

        var server = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["version"] = ServerConfig.Version,
            ["apiVersion"] = ServerConfig.ApiVersion,
            ["dataDir"] = _config.DataDir,
            ["uptime"] = (long)(DateTimeOffset.UtcNow - _startedAt).TotalSeconds,
            ["formats"] = new List<object?> { "oce", "json", "md", "html" },
            ["maxAssetBytes"] = ProtocolConstants.MaxAssetBytes,
            ["wsPath"] = ProtocolConstants.WsPathV2,
            // 双字段过渡：老客户端只看 schemaHash，新客户端用 contractVersion + dbEpoch
            ["contractVersion"] = 1L,
            ["dbEpoch"] = (long)DatabaseSchema.Version
        };

        var methods = new List<object?>();
        if (hasAccounts)
        {
            methods.Add("password");
            methods.Add("apikey");
            methods.Add("session");
            methods.Add("invite");
        }
        if (_loopback)
        {
            methods.Add("bootstrap");
        }
        var authInfo = _authSalt is null
            ? new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["required"] = true,
                ["methods"] = methods
            }
            : new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["mode"] = AuthMode,
                ["salt"] = Convert.ToBase64String(_authSalt),
                ["iterations"] = (long)AuthIterations,
                ["digest"] = "sha256",
                ["required"] = true,
                ["methods"] = methods
            };

        var ack = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["version"] = ProtocolConstants.Major,
            ["encoding"] = ProtocolConstants.Encodings.Cbor,
            ["compAlg"] = ProtocolConstants.CompressionAlgorithms.None,
            ["compThreshold"] = ProtocolConstants.CompressionDefaultThreshold,
            ["compMinRatio"] = ProtocolConstants.CompressionDefaultMinRatio,
            // schemaHash 保持数据契约版本（加账号表不改工程数据语义），
            // 让 ≤0.2.0 的客户端继续按旧语义判定；新客户端看 server.contractVersion / dbEpoch。
            ["schemaHash"] = DataContractVersion,
            ["server"] = server,
            ["modOps"] = new List<object?>(),
            // caps 位 0 = 支持账号与会话（客户端据此显示登录入口）
            ["caps"] = hasAccounts ? 1 : 0,
            // 所有连接（含回环）都要求登录；空库只能通过回环引导码或本机控制台建号
            ["auth"] = authInfo
        };

        await SendAsync(new Frame
        {
            Type = ProtocolConstants.FrameTypes.HelloAck,
            ConnEpoch = _connEpoch,
            Payload = Cbor.EncodeStrings(ack)
        }, cancellationToken);
        if (_config.Debug)
        {
            Console.Error.WriteLine(
                $"[debug] 握手完成 connEpoch={_connEpoch} loopback={_loopback} authenticated={_authenticated} mode={AuthMode} methods={string.Join('/', methods)}");
        }
    }

    /// <summary>版本项可能被 CBOR 解码成 long / ulong / int，统一比较。</summary>
    private static bool IsMajorVersion(object? item) => item switch
    {
        long value => value == ProtocolConstants.Major,
        ulong value => value == (ulong)ProtocolConstants.Major,
        int value => value == ProtocolConstants.Major,
        _ => false
    };

    /// <summary>
    /// auth.login：未认证连接允许的 op 之一。
    /// - password：两段式，先取用户盐，再提交 PBKDF2 连接证明（密码不上线路）
    /// - apikey / session：提交 ocp_&lt;id&gt;_&lt;secret&gt; 令牌（库里只存摘要）
    /// - invite：用一次性邀请码入场，入场即创建账号并签发设备令牌
    /// </summary>
    private async Task HandleAuthLoginAsync(Frame frame, CancellationToken cancellationToken)
    {
        var request = JsonValues.Normalize(Cbor.Decode(frame.Payload)) as Dictionary<string, object?>
                      ?? new Dictionary<string, object?>(StringComparer.Ordinal);

        if (_authFailures >= MaxAuthFailures)
        {
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.RateLimited,
                "登录尝试过于频繁，请稍后再试", cancellationToken);
            return;
        }

        var method = request.GetValueOrDefault("authMethod") as string ?? "password";
        switch (method)
        {
            case "password":
                await HandlePasswordLoginAsync(frame, request, cancellationToken);
                return;
            case "apikey":
            case "session":
                await HandleTokenLoginAsync(frame, request, method, cancellationToken);
                return;
            case "invite":
                await HandleInviteLoginAsync(frame, request, cancellationToken);
                return;
            default:
                await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.InvalidRequest,
                    $"不支持的登录方式：{method}", null, cancellationToken);
                return;
        }
    }

    /// <summary>首启引导：仅本机回环 + 一次性引导码，用来创建首个管理员。</summary>
    private async Task HandleBootstrapAsync(Frame frame, CancellationToken cancellationToken)
    {
        var request = JsonValues.Normalize(Cbor.Decode(frame.Payload)) as Dictionary<string, object?>
                      ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        if (!_loopback)
        {
            await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.Forbidden,
                "引导码只能在本机回环连接上使用；远程请用邀请码", null, cancellationToken);
            return;
        }
        var code = request.GetValueOrDefault("authCode") as string ?? string.Empty;
        var name = request.GetValueOrDefault("authUser") as string ?? string.Empty;
        var password = request.GetValueOrDefault("authPassword") as string ?? string.Empty;
        if (name.Trim().Length < 2)
        {
            await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.InvalidRequest,
                "用户名至少 2 个字符", null, cancellationToken);
            return;
        }
        if (!_accounts.TryConsumeBootstrapCode(code))
        {
            await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.Unauthorized,
                "引导码无效或已过期，请查看服务端启动日志里最新的一次性引导码", null, cancellationToken);
            return;
        }
        var normalized = Accounts.NormalizeName(name);
        var user = _accounts.FindByName(normalized)
                   ?? _accounts.CreateUser(normalized, password.Length > 0 ? password : null,
                       role: "server_admin", displayName: name);
        var session = _accounts.IssueSession(
            user,
            Ids.New("tok"),
            deviceId: request.GetValueOrDefault("deviceId") as string ?? Ids.New("dev"),
            deviceName: request.GetValueOrDefault("deviceName") as string ?? "bootstrap",
            platform: request.GetValueOrDefault("platform") as string ?? "unknown",
            clientName: request.GetValueOrDefault("clientName") as string ?? "oceditor",
            clientVersion: request.GetValueOrDefault("clientVersion") as string ?? string.Empty);
        await CompleteLoginAsync(frame.ReqId, session, cancellationToken);
    }

    private async Task HandlePasswordLoginAsync(
        Frame frame,
        Dictionary<string, object?> request,
        CancellationToken cancellationToken)
    {
        var userText = request.GetValueOrDefault("authUser") as string ?? string.Empty;
        var proof = request.GetValueOrDefault("authProof") as string ?? string.Empty;
        var user = _accounts.FindByName(userText);

        // 第一段：只要用户盐，让客户端派生；用户不存在也回 unauthorized，避免枚举
        if (proof.Length == 0)
        {
            if (user is null || user.Disabled || user.PasswordHash is null || _authSalt is null)
            {
                await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.Unauthorized,
                    "用户名或密码不正确", cancellationToken);
                return;
            }
            await SendResultAsync(frame.ReqId, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ok"] = true,
                ["step"] = "challenge",
                ["userSalt"] = Convert.ToBase64String(user.PasswordSalt!),
                ["passwordIterations"] = (long)Accounts.PasswordIterations,
                ["iterations"] = (long)AuthIterations
            }, cancellationToken);
            return;
        }

        if (user is null || user.Disabled || user.PasswordHash is null || _authSalt is null)
        {
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.Unauthorized,
                "用户名或密码不正确", cancellationToken);
            return;
        }
        var expected = Accounts.ExpectedProof(user, _authSalt, AuthIterations);
        if (!ConstantTimeEquals(proof.ToLowerInvariant(), expected))
        {
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.Unauthorized,
                "用户名或密码不正确", cancellationToken);
            return;
        }

        await CompleteLoginAsync(frame.ReqId, IssueSessionFor(user, request), cancellationToken);
    }

    private async Task HandleTokenLoginAsync(
        Frame frame,
        Dictionary<string, object?> request,
        string method,
        CancellationToken cancellationToken)
    {
        var tokenText =
            (request.GetValueOrDefault("authKey") as string)
            ?? (request.GetValueOrDefault("sessionToken") as string)
            ?? string.Empty;
        if (!Accounts.TrySplitToken(tokenText, out _, out _))
        {
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.Unauthorized,
                method == "apikey" ? "API 密钥格式不正确" : "设备令牌格式不正确", cancellationToken);
            return;
        }
        var session = _accounts.ValidateToken(tokenText);
        if (session is null)
        {
            await FailAuthAsync(frame.ReqId,
                method == "apikey" ? ProtocolConstants.ErrorIds.Unauthorized : ProtocolConstants.ErrorIds.SessionExpired,
                method == "apikey" ? "API 密钥无效或已吊销" : "会话已过期或被吊销，请重新登录",
                cancellationToken);
            return;
        }
        var userText = request.GetValueOrDefault("authUser") as string ?? string.Empty;
        if (userText.Length > 0 && Accounts.NormalizeName(userText) != session.UserName)
        {
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.Unauthorized,
                "API 密钥不属于该用户名", cancellationToken);
            return;
        }
        await CompleteLoginAsync(frame.ReqId, session, cancellationToken);
    }

    /// <summary>邀请码入场：密码可选，成功后邀请码立即失效并签发设备令牌。</summary>
    private async Task HandleInviteLoginAsync(
        Frame frame,
        Dictionary<string, object?> request,
        CancellationToken cancellationToken)
    {
        var inviteCode = request.GetValueOrDefault("authCode") as string ?? string.Empty;
        var name = request.GetValueOrDefault("authUser") as string ?? string.Empty;
        var password = request.GetValueOrDefault("authPassword") as string ?? string.Empty;
        if (name.Trim().Length < 2)
        {
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.InvalidRequest,
                "用户名至少 2 个字符", cancellationToken);
            return;
        }
        var role = _accounts.RedeemInvite(inviteCode);
        if (role is null)
        {
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.InviteInvalid,
                "邀请码无效、已过期或已被使用", cancellationToken);
            return;
        }
        var normalized = Accounts.NormalizeName(name);
        var user = _accounts.FindByName(normalized);
        if (user is null)
        {
            user = _accounts.CreateUser(normalized, password.Length > 0 ? password : null,
                role: role, displayName: name);
        }
        else if (password.Length > 0 && user.PasswordHash is null)
        {
            _accounts.SetPassword(user.Id, password);
            user = _accounts.FindById(user.Id)!;
        }
        await CompleteLoginAsync(frame.ReqId, IssueSessionFor(user, request), cancellationToken);
    }

    private AccountSession IssueSessionFor(AccountUser user, Dictionary<string, object?> request) =>
        _accounts.IssueSession(
            user,
            Ids.New("tok"),
            deviceId: request.GetValueOrDefault("deviceId") as string ?? Ids.New("dev"),
            deviceName: request.GetValueOrDefault("deviceName") as string ?? "web",
            platform: request.GetValueOrDefault("platform") as string ?? "unknown",
            clientName: request.GetValueOrDefault("clientName") as string ?? "oceditor",
            clientVersion: request.GetValueOrDefault("clientVersion") as string ?? string.Empty);

    private async Task CompleteLoginAsync(uint reqId, AccountSession session, CancellationToken cancellationToken)
    {
        _authenticated = true;
        _session = session;
        _authFailures = 0;
        _registry.Bind(_connectionId, session);
        var permissions = _roles.PermissionsForRole(session.Role);
        await SendResultAsync(reqId, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["ok"] = true,
            ["method"] = "account",
            ["userId"] = session.UserId,
            ["username"] = session.UserName,
            ["displayName"] = session.DisplayName,
            ["role"] = session.Role,
            ["permissions"] = permissions.Select(item => (object?)item).ToList(),
            ["sessionToken"] = session.Token,
            ["sessionExpiresAt"] = session.ExpiresAt
        }, cancellationToken);
    }

    /// <summary>从数据库重新读取当前用户与角色权限；无会话、用户不存在或已禁用都按未认证处理。</summary>
    private AccountUser RequireCurrentUser()
    {
        if (_session is null)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.Unauthorized, "未认证");
        }
        var user = _accounts.FindById(_session.UserId);
        if (user is null || user.Disabled)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.Unauthorized, "账号不存在或已被禁用");
        }
        return user;
    }

    private void EnsurePermission(string code)
    {
        var user = RequireCurrentUser();
        var permissions = _roles.PermissionsForRole(user.Role);
        if (!permissions.Contains(code))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.Forbidden,
                $"缺少权限：{code}",
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["permission"] = code });
        }
    }

    private async Task FailAuthAsync(uint reqId, int errorId, string message, CancellationToken cancellationToken)
    {
        _authFailures += 1;
        await SendErrorAsync(reqId, (ushort)errorId, message, null, cancellationToken);
        if (_authFailures >= MaxAuthFailures)
        {
            await CloseAsync(ProtocolConstants.CloseCodes.Unauthorized, "登录尝试过于频繁", "rate_limited");
            throw new ProtocolException("登录尝试过于频繁", "rate_limited");
        }
    }

    private async Task HandleRequestAsync(Frame frame, CancellationToken cancellationToken)
    {
        var request = JsonValues.Normalize(Cbor.Decode(frame.Payload)) as Dictionary<string, object?>
                      ?? new Dictionary<string, object?>(StringComparer.Ordinal);

        if (frame.OpId == ProtocolConstants.OpIds.AuthLogin)
        {
            await HandleAuthLoginAsync(frame, cancellationToken);
            return;
        }
        if (frame.OpId == ProtocolConstants.OpIds.AuthBootstrap)
        {
            await HandleBootstrapAsync(frame, cancellationToken);
            return;
        }
        if (frame.OpId == ProtocolConstants.OpIds.AuthWhoami)
        {
            var current = RequireCurrentUser();
            var permissions = _roles.PermissionsForRole(current.Role);
            await SendResultAsync(frame.ReqId, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["userId"] = current.Id,
                ["username"] = current.Name,
                ["displayName"] = current.DisplayName,
                ["role"] = current.Role,
                ["permissions"] = permissions.Select(item => (object?)item).ToList(),
                ["expiresAt"] = _session?.ExpiresAt ?? string.Empty
            }, cancellationToken);
            return;
        }
        if (frame.OpId == ProtocolConstants.OpIds.AuthLogout)
        {
            if (_session is not null) _accounts.RevokeToken(_session.TokenId);
            await SendResultAsync(frame.ReqId, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ok"] = true
            }, cancellationToken);
            return;
        }

        // 管理类与运维类 op 强制权限校验；其余 op 本次不做访问控制
        var requiredPermission = Roles.RequiredPermissionOf(frame.OpId);
        if (requiredPermission is not null)
        {
            try
            {
                EnsurePermission(requiredPermission);
            }
            catch (RpcException error)
            {
                await SendErrorAsync(frame.ReqId, error.Code, error.Message, error.Details, cancellationToken);
                return;
            }
        }

        if (frame.OpId is ProtocolConstants.OpIds.AssetsUpload or ProtocolConstants.OpIds.ImportUpload)
        {
            await BeginUploadAsync(frame, request, cancellationToken);
            return;
        }
        if (frame.OpId == ProtocolConstants.OpIds.AssetsDownload)
        {
            await SendAssetAsync(frame, request, cancellationToken);
            return;
        }
        if (frame.OpId == ProtocolConstants.OpIds.ExportDownload)
        {
            await SendExportAsync(frame, request, cancellationToken);
            return;
        }

        try
        {
            var result = Dispatch(frame.OpId, request);
            await SendResultAsync(frame.ReqId, result, cancellationToken);
        }
        catch (RpcException error)
        {
            await SendErrorAsync(frame.ReqId, error.Code, error.Message, error.Details, cancellationToken);
        }
    }

    // ---------------------------------------------------- 资产流式上传 / 下载

    private long _nextStreamId;

    private sealed class UploadSession
    {
        public uint ReqId { get; init; }
        /// <summary>发起上传的 op（assets.upload / import.upload），完成时据此分派。</summary>
        public uint OpId { get; init; }
        public uint StreamId { get; init; }
        public string ProjectId { get; init; } = string.Empty;
        public string Name { get; init; } = "asset";
        public string Mime { get; init; } = string.Empty;
        public bool Overwrite { get; init; }
        public long? DeclaredSize { get; init; }
        public long MaxBytes { get; init; }
        public MemoryStream Buffer { get; } = new();
        public uint NextSeq { get; set; }
    }

    private UploadSession? _upload;

    private uint NextStreamId() => (uint)Interlocked.Increment(ref _nextStreamId);

    private async Task BeginUploadAsync(
        Frame frame,
        Dictionary<string, object?> payload,
        CancellationToken cancellationToken)
    {
        try
        {
            if (_upload is not null)
            {
                throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, "已有上传进行中");
            }

            UploadSession session;
            if (frame.OpId == ProtocolConstants.OpIds.AssetsUpload)
            {
                var projectId = RequireString(payload, "projectId");
                var mime = RequireString(payload, "mime");
                if (!Store.IsAllowedAssetMime(mime))
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.UnsupportedMediaType,
                        $"不支持的资产类型：{mime}",
                        new Dictionary<string, object?>(StringComparer.Ordinal) { ["mime"] = mime });
                }
                var declaredSize = RequireInteger(payload, "size", required: false);
                if (declaredSize is > Store.MaxAssetBytes)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.AssetTooLarge,
                        "资产超过大小上限",
                        new Dictionary<string, object?>(StringComparer.Ordinal) { ["maxBytes"] = Store.MaxAssetBytes });
                }
                var rawName = payload.GetValueOrDefault("name") as string;
                session = new UploadSession
                {
                    ReqId = frame.ReqId,
                    OpId = frame.OpId,
                    StreamId = NextStreamId(),
                    ProjectId = projectId,
                    Name = string.IsNullOrWhiteSpace(rawName) ? "asset" : rawName!.Trim(),
                    Mime = mime,
                    DeclaredSize = declaredSize,
                    MaxBytes = Store.MaxAssetBytes
                };
            }
            else
            {
                // import.upload：整包工程，上限为 MAX_IMPORT_BYTES（64 MiB）。
                var projectId = RequireString(payload, "projectId");
                var declaredSize = RequireInteger(payload, "size", required: false);
                if (declaredSize is > ProtocolConstants.MaxImportBytes)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.PayloadTooLarge,
                        "工程包超过大小上限",
                        new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["maxBytes"] = ProtocolConstants.MaxImportBytes
                        });
                }
                session = new UploadSession
                {
                    ReqId = frame.ReqId,
                    OpId = frame.OpId,
                    StreamId = NextStreamId(),
                    ProjectId = projectId,
                    Overwrite = payload.GetValueOrDefault("overwrite") is true,
                    DeclaredSize = declaredSize,
                    MaxBytes = ProtocolConstants.MaxImportBytes
                };
            }

            _upload = session;
            await SendResultAsync(frame.ReqId, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["uploadReady"] = true,
                ["streamId"] = (long)session.StreamId,
                ["maxBytes"] = (long)ProtocolConstants.ChunkSize
            }, cancellationToken);
        }
        catch (RpcException error)
        {
            await SendErrorAsync(frame.ReqId, error.Code, error.Message, error.Details, cancellationToken);
        }
    }

    private async Task HandleStreamFrameAsync(Frame frame, CancellationToken cancellationToken)
    {
        var upload = _upload;
        if (upload is null || frame.StreamId != upload.StreamId || frame.Seq != upload.NextSeq)
        {
            throw new ProtocolException("非法的 STREAM 帧（未知 streamId 或 seq 不连续）");
        }

        try
        {
            if (upload.Buffer.Length + frame.Payload.Length > upload.MaxBytes)
            {
                if (upload.OpId == ProtocolConstants.OpIds.ImportUpload)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.PayloadTooLarge,
                        "工程包超过大小上限",
                        new Dictionary<string, object?>(StringComparer.Ordinal) { ["maxBytes"] = upload.MaxBytes });
                }
                throw new RpcException(ProtocolConstants.ErrorIds.AssetTooLarge,
                    "资产超过大小上限",
                    new Dictionary<string, object?>(StringComparer.Ordinal) { ["maxBytes"] = upload.MaxBytes });
            }
            upload.Buffer.Write(frame.Payload);
            upload.NextSeq++;
            if (frame.More) return;

            var bytes = upload.Buffer.ToArray();
            _upload = null;

            object? result;
            if (upload.OpId == ProtocolConstants.OpIds.ImportUpload)
            {
                result = ImportPackage(bytes, upload.ProjectId, upload.Overwrite);
            }
            else
            {
                if (upload.DeclaredSize is not null && upload.DeclaredSize.Value != bytes.Length)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.InvalidUpload, "声明大小与实际内容不一致");
                }
                result = _store.PutAsset(upload.ProjectId, upload.Name, upload.Mime, bytes);
            }
            await SendResultAsync(upload.ReqId, result, cancellationToken);
        }
        catch (RpcException error)
        {
            _upload = null;
            await SendErrorAsync(upload.ReqId, error.Code, error.Message, error.Details, cancellationToken);
        }
    }

    /// <summary>解析 .oce 包并按 TS import.upload 语义匹配资产，落入 Store.ImportProject。</summary>
    private Dictionary<string, object?> ImportPackage(byte[] bytes, string projectId, bool overwrite)
    {
        if (bytes.Length > ProtocolConstants.MaxImportBytes)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.PayloadTooLarge,
                "工程包超过大小上限",
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["maxBytes"] = ProtocolConstants.MaxImportBytes
                });
        }

        var (project, _, packageAssets) = Export.FromOce(bytes);
        if (overwrite) project["id"] = projectId;
        var id = project.GetValueOrDefault("id") as string ?? string.Empty;
        if (id.Length == 0)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidProject, "工程数据校验失败");
        }

        var assets = new List<(Dictionary<string, object?> Meta, byte[] Bytes)>();
        if (project.GetValueOrDefault("assetIndex") is List<object?> assetIndex)
        {
            foreach (var item in assetIndex)
            {
                if (item is not Dictionary<string, object?> meta) continue;
                var wanted = Store.SafeFileName(meta.GetValueOrDefault("name") as string ?? string.Empty, "asset");
                foreach (var packageAsset in packageAssets)
                {
                    var slash = packageAsset.Path.LastIndexOf('/');
                    var name = slash >= 0 ? packageAsset.Path[(slash + 1)..] : packageAsset.Path;
                    if (name != wanted && !name.StartsWith($"{wanted}.", StringComparison.Ordinal)) continue;
                    assets.Add((meta, packageAsset.Bytes));
                    break;
                }
            }
        }
        return _store.ImportProject(project, assets, overwrite);
    }

    private async Task SendExportAsync(
        Frame frame,
        Dictionary<string, object?> payload,
        CancellationToken cancellationToken)
    {
        try
        {
            var projectId = RequireString(payload, "projectId");
            var format = OptionalString(payload, "format") ?? "json";
            if (!Export.Formats.Contains(format, StringComparer.Ordinal))
            {
                throw new RpcException(ProtocolConstants.ErrorIds.InvalidFormat,
                    "不支持的导出格式",
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["formats"] = Export.Formats.Select(item => (object?)item).ToList()
                    });
            }
            var project = (Dictionary<string, object?>)_store.GetProject(projectId);
            var (mime, filename, bytes) = Export.Build(project, format, _store.ListAssetFiles(projectId));
            await SendBinaryAsync(frame, mime, filename, bytes, cancellationToken);
        }
        catch (RpcException error)
        {
            await SendErrorAsync(frame.ReqId, error.Code, error.Message, error.Details, cancellationToken);
        }
    }

    /// <summary>与资产下载相同的 STREAM 序列：先 RES{streamMeta}，再连续分片，末帧 MORE=0。</summary>
    private async Task SendBinaryAsync(
        Frame frame,
        string mime,
        string filename,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        var streamId = NextStreamId();
        await SendResultAsync(frame.ReqId, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["streamMeta"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["mime"] = mime,
                ["filename"] = filename,
                ["size"] = (long)bytes.Length
            }
        }, cancellationToken);

        var chunkSize = ProtocolConstants.ChunkSize;
        uint seq = 0;
        for (var offset = 0; offset < bytes.Length; offset += chunkSize, seq++)
        {
            var count = Math.Min(chunkSize, bytes.Length - offset);
            var chunk = new byte[count];
            Buffer.BlockCopy(bytes, offset, chunk, 0, count);
            await SendAsync(new Frame
            {
                Type = ProtocolConstants.FrameTypes.Stream,
                ConnEpoch = _connEpoch,
                ReqId = frame.ReqId,
                StreamId = streamId,
                Seq = seq,
                More = offset + count < bytes.Length,
                Payload = chunk
            }, cancellationToken);
        }
        if (bytes.Length == 0)
        {
            await SendAsync(new Frame
            {
                Type = ProtocolConstants.FrameTypes.Stream,
                ConnEpoch = _connEpoch,
                ReqId = frame.ReqId,
                StreamId = streamId,
                Seq = 0,
                More = false,
                Payload = Array.Empty<byte>()
            }, cancellationToken);
        }
    }

    private async Task SendAssetAsync(
        Frame frame,
        Dictionary<string, object?> payload,
        CancellationToken cancellationToken)
    {
        try
        {
            var projectId = RequireString(payload, "projectId");
            var assetId = RequireString(payload, "assetId");
            var (meta, bytes) = _store.ReadAssetFile(projectId, assetId);
            var filename = Store.SafeFileName(meta.GetValueOrDefault("name") as string ?? "asset", "asset");
            var mime = meta.GetValueOrDefault("mime") as string ?? "application/octet-stream";
            await SendBinaryAsync(frame, mime, filename, bytes, cancellationToken);
        }
        catch (RpcException error)
        {
            await SendErrorAsync(frame.ReqId, error.Code, error.Message, error.Details, cancellationToken);
        }
    }

    private object? Dispatch(uint opId, Dictionary<string, object?> payload)
    {
        switch (opId)
        {
            case ProtocolConstants.OpIds.ProjectsList:
                return _store.ListProjects(payload.GetValueOrDefault("trash") is true);

            case ProtocolConstants.OpIds.ProjectsCreate:
            {
                if (payload.ContainsKey("project"))
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest,
                        "C# 服务端暂不支持 project 载荷创建，请使用 import.upload");
                }
                var name = RequireString(payload, "name");
                if (name.Trim().Length == 0)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, "name 不能为空");
                }
                var description = OptionalString(payload, "description") ?? string.Empty;
                return _store.CreateProject(name, description);
            }

            case ProtocolConstants.OpIds.ProjectsGet:
                return _store.GetProject(RequireString(payload, "id"));

            case ProtocolConstants.OpIds.ProjectsRename:
            {
                var id = RequireString(payload, "id");
                var baseRevision = RequireInteger(payload, "baseRevision", required: true);
                var hasCover = payload.ContainsKey("coverAssetId");
                var cover = hasCover ? payload.GetValueOrDefault("coverAssetId") : null;
                return _store.PatchProject(
                    id,
                    OptionalString(payload, "name"),
                    OptionalString(payload, "description"),
                    cover,
                    hasCover,
                    baseRevision);
            }

            case ProtocolConstants.OpIds.ProjectsDelete:
            {
                var id = RequireString(payload, "id");
                var project = (Dictionary<string, object?>)_store.GetProject(id);
                var projectName = project.GetValueOrDefault("name") as string ?? string.Empty;
                if (payload.GetValueOrDefault("confirm") is not string confirm || confirm != projectName)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.ConfirmRequired,
                        $"请使用 confirm=<工程名> 确认删除，当前工程名为「{projectName}」");
                }
                if (payload.GetValueOrDefault("purge") is true) _store.PurgeProject(id);
                else _store.DeleteProject(id);
                return null;
            }

            case ProtocolConstants.OpIds.ProjectsRestore:
                _store.RestoreProject(RequireString(payload, "id"));
                return null;

            case ProtocolConstants.OpIds.SettingsUpdate:
            {
                var id = RequireString(payload, "id");
                if (payload.GetValueOrDefault("settings") is not Dictionary<string, object?> settings)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.InvalidSettings, "设置校验失败");
                }
                return _store.UpdateSettings(id, settings, RequireInteger(payload, "baseRevision", required: false));
            }

            case ProtocolConstants.OpIds.CommitCreate:
            {
                var id = RequireString(payload, "id");
                if (payload.GetValueOrDefault("batch") is not Dictionary<string, object?> batch)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, "batch 必须是对象");
                }
                return _store.Commit(id, batch);
            }

            case ProtocolConstants.OpIds.HistoryList:
            {
                var id = RequireString(payload, "id");
                var limit = 50L;
                if (payload.TryGetValue("limit", out var rawLimit))
                {
                    if (rawLimit is not (long or int or ulong or double))
                    {
                        throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, "limit 必须是正整数");
                    }
                    limit = Math.Clamp(Convert.ToInt64(rawLimit), 1L, 200L);
                }
                return _store.ListCommits(
                    id,
                    (int)limit,
                    OptionalString(payload, "before"),
                    OptionalString(payload, "branchId"));
            }

            case ProtocolConstants.OpIds.HistoryGet:
                return _store.ReadCommit(RequireString(payload, "id"), RequireString(payload, "commitId"));

            case ProtocolConstants.OpIds.BranchesList:
                return _store.ListBranches(RequireString(payload, "id"));

            case ProtocolConstants.OpIds.BranchesCreate:
            {
                var id = RequireString(payload, "id");
                var input = payload.GetValueOrDefault("input") as Dictionary<string, object?> ??
                            throw new RpcException(ProtocolConstants.ErrorIds.InvalidBranch, "分支校验失败");
                var name = input.GetValueOrDefault("name") as string ?? string.Empty;
                if (name.Trim().Length == 0 || name.Trim().Length > 80)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.InvalidBranch, "分支名称需为 1~80 个字符");
                }
                return _store.CreateBranch(id, name, input.GetValueOrDefault("color") as string);
            }

            case ProtocolConstants.OpIds.BranchesUpdate:
            {
                var id = RequireString(payload, "id");
                var branchId = RequireString(payload, "branchId");
                var patch = payload.GetValueOrDefault("patch") as Dictionary<string, object?> ??
                            throw new RpcException(ProtocolConstants.ErrorIds.InvalidBranch, "分支校验失败");
                return _store.UpdateBranch(id, branchId,
                    patch.GetValueOrDefault("name") as string,
                    patch.GetValueOrDefault("color") as string);
            }

            case ProtocolConstants.OpIds.BranchesDelete:
                _store.DeleteBranch(RequireString(payload, "id"), RequireString(payload, "branchId"));
                return null;

            case ProtocolConstants.OpIds.BranchesSwitch:
                return _store.SwitchBranch(RequireString(payload, "id"), RequireString(payload, "branchId"));

            case ProtocolConstants.OpIds.SearchCacheRead:
                return _store.ReadSearchCache(RequireString(payload, "id"));

            case ProtocolConstants.OpIds.SearchCacheWrite:
                if (payload.GetValueOrDefault("record") is not Dictionary<string, object?> record)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.InvalidSearchCache, "搜索缓存校验失败");
                }
                _store.WriteSearchCache(record);
                return null;

            case ProtocolConstants.OpIds.BackupsList:
                return _backups.ListResult();

            case ProtocolConstants.OpIds.BackupsCreate:
            {
                var label = OptionalString(payload, "label");
                return _backups.Create(string.IsNullOrWhiteSpace(label) ? "manual" : label!.Trim());
            }

            case ProtocolConstants.OpIds.BackupsDelete:
                _backups.Delete(RequireString(payload, "id"));
                return null;

            case ProtocolConstants.OpIds.BackupsRestore:
            {
                var id = RequireString(payload, "id");
                try
                {
                    var preRestore = _backups.Create("pre-restore");
                    var restored = _backups.ApplyRestore(id);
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

            case ProtocolConstants.OpIds.MaintenanceReport:
            {
                var projectId = OptionalString(payload, "projectId");
                return new MaintenanceService(_store).Report(
                    string.IsNullOrWhiteSpace(projectId) ? null : projectId);
            }

            case ProtocolConstants.OpIds.MaintenanceRepair:
            {
                var projectId = RequireString(payload, "projectId");
                var safeOnly = payload.GetValueOrDefault("safeOnly") is bool flag ? flag : true;
                return new MaintenanceService(_store).Repair(projectId, safeOnly);
            }

            case ProtocolConstants.OpIds.AdminStatus:
                return _admin.Status();

            case ProtocolConstants.OpIds.AdminUsersList:
                return _admin.ListUsers();

            case ProtocolConstants.OpIds.AdminUsersCreate:
                return _admin.CreateUser(
                    AdminService.RequireString(payload, "name"),
                    AdminService.OptionalString(payload, "displayName"),
                    AdminService.OptionalString(payload, "password"),
                    AdminService.OptionalString(payload, "role"));

            case ProtocolConstants.OpIds.AdminUsersUpdate:
                return _admin.UpdateUser(
                    RequireString(payload, "id"),
                    AdminService.OptionalString(payload, "displayName"),
                    AdminService.OptionalString(payload, "role"),
                    AdminService.OptionalBool(payload, "disabled"),
                    _session?.UserId);

            case ProtocolConstants.OpIds.AdminUsersDelete:
                _admin.DeleteUser(RequireString(payload, "id"), _session?.UserId);
                return null;

            case ProtocolConstants.OpIds.AdminUsersSetPassword:
                _admin.SetPassword(
                    RequireString(payload, "id"),
                    AdminService.RequireString(payload, "newPassword"),
                    _session?.UserId);
                return null;

            case ProtocolConstants.OpIds.AdminRolesList:
                return _admin.ListRoles();

            case ProtocolConstants.OpIds.AdminRolesCreate:
                return _admin.CreateRole(
                    RequireString(payload, "key"),
                    AdminService.OptionalString(payload, "name"),
                    AdminService.OptionalString(payload, "description"),
                    AdminService.OptionalStringList(payload, "permissions") ?? new List<string>());

            case ProtocolConstants.OpIds.AdminRolesUpdate:
                return _admin.UpdateRole(
                    RequireString(payload, "key"),
                    AdminService.OptionalString(payload, "name"),
                    AdminService.OptionalString(payload, "description"),
                    AdminService.OptionalStringList(payload, "permissions"));

            case ProtocolConstants.OpIds.AdminRolesDelete:
                _admin.DeleteRole(RequireString(payload, "key"));
                return null;

            case ProtocolConstants.OpIds.AdminPermissionsList:
                return _admin.ListPermissions();

            case ProtocolConstants.OpIds.AdminPermissionsCreate:
                return _admin.CreatePermission(
                    RequireString(payload, "code"),
                    AdminService.OptionalString(payload, "name"),
                    AdminService.OptionalString(payload, "description"),
                    AdminService.OptionalString(payload, "group"));

            case ProtocolConstants.OpIds.AdminPermissionsUpdate:
                return _admin.UpdatePermission(
                    RequireString(payload, "code"),
                    AdminService.OptionalString(payload, "name"),
                    AdminService.OptionalString(payload, "description"),
                    AdminService.OptionalString(payload, "group"));

            case ProtocolConstants.OpIds.AdminPermissionsDelete:
                _admin.DeletePermission(RequireString(payload, "code"));
                return null;

            case ProtocolConstants.OpIds.AdminSessionsList:
                return _admin.ListSessions();

            case ProtocolConstants.OpIds.AdminSessionsRevoke:
                _admin.RevokeSession(RequireString(payload, "id"));
                return null;

            case ProtocolConstants.OpIds.AdminDevicesList:
                return _admin.ListDevices();

            case ProtocolConstants.OpIds.AdminDevicesRevoke:
                _admin.RevokeDevice(RequireString(payload, "id"));
                return null;

            case ProtocolConstants.OpIds.AdminInvitesList:
                return _admin.ListInvites();

            case ProtocolConstants.OpIds.AdminInvitesCreate:
                return _admin.CreateInvite(
                    RequireString(payload, "role"),
                    AdminService.OptionalInt(payload, "ttlHours"));

            case ProtocolConstants.OpIds.AdminInvitesRevoke:
                _admin.RevokeInvite(RequireString(payload, "id"));
                return null;

            case ProtocolConstants.OpIds.SnapshotsList:
                return _store.ListSnapshots(RequireString(payload, "id"));

            case ProtocolConstants.OpIds.SnapshotsCreate:
            {
                var id = RequireString(payload, "id");
                var label = OptionalString(payload, "label");
                return _store.CreateSnapshot(id, string.IsNullOrWhiteSpace(label) ? null : label!.Trim());
            }

            case ProtocolConstants.OpIds.SnapshotsGet:
                return _store.ReadSnapshot(RequireString(payload, "id"), RequireString(payload, "snapshotId"));

            case ProtocolConstants.OpIds.SnapshotsRestore:
                return _store.RestoreSnapshot(RequireString(payload, "id"), RequireString(payload, "snapshotId"));

            case ProtocolConstants.OpIds.AssetsDelete:
                _store.DeleteAsset(RequireString(payload, "projectId"), RequireString(payload, "assetId"));
                return null;

            default:
                throw new RpcException(ProtocolConstants.ErrorIds.UnknownOp,
                    $"未实现的操作：{opId}");
        }
    }

    private static string RequireString(Dictionary<string, object?> payload, string field)
    {
        if (payload.GetValueOrDefault(field) is string value && value.Length > 0) return value;
        throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"{field} 必须是非空字符串");
    }

    private static string? OptionalString(Dictionary<string, object?> payload, string field)
    {
        var value = payload.GetValueOrDefault(field);
        if (value is null) return null;
        if (value is string text) return text;
        throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"{field} 必须是字符串");
    }

    private static long? RequireInteger(Dictionary<string, object?> payload, string field, bool required)
    {
        if (!payload.TryGetValue(field, out var value) || value is null)
        {
            if (required) throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"{field} 必须是整数");
            return null;
        }
        var number = value switch
        {
            long left => left,
            int left => left,
            ulong left when left <= long.MaxValue => (long)left,
            double left when Math.Abs(left % 1) < double.Epsilon => (long)left,
            _ => throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"{field} 必须是整数")
        };
        if (required && number < 0)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"{field} 必须是整数");
        }
        return number;
    }

    private Task SendResultAsync(uint reqId, object? payload, CancellationToken cancellationToken)
        => SendAsync(new Frame
        {
            Type = ProtocolConstants.FrameTypes.Res,
            ConnEpoch = _connEpoch,
            ReqId = reqId,
            Payload = Cbor.EncodeStrings(payload)
        }, cancellationToken);

    private Task SendErrorAsync(
        uint reqId,
        ushort statusCode,
        string message,
        object? details,
        CancellationToken cancellationToken)
    {
        var name = ProtocolConstants.ErrorNames.TryGetValue(statusCode, out var value) ? value : "internal_error";
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["code"] = name,
            ["message"] = message
        };
        if (details is not null) payload["details"] = details;
        return SendAsync(new Frame
        {
            Type = ProtocolConstants.FrameTypes.Res,
            ConnEpoch = _connEpoch,
            ReqId = reqId,
            StatusCode = statusCode,
            HasStatus = true,
            Payload = Cbor.EncodeStrings(payload)
        }, cancellationToken);
    }

    private async Task SendAsync(Frame frame, CancellationToken cancellationToken)
    {
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            await SendRawAsync(frame, cancellationToken);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private Task SendRawAsync(Frame frame, CancellationToken cancellationToken)
    {
        if (_config.Debug)
        {
            Console.Error.WriteLine(
                $"[debug] → 出站帧 type={frame.Type} op={frame.OpId} req={frame.ReqId} corr={frame.CorrId} bytes={frame.Payload.Length}");
        }
        return _socket.SendAsync(FrameCodec.Encode(frame), WebSocketMessageType.Binary, true, cancellationToken);
    }

    private async Task CloseAsync(ushort code, string reason, string? codeName = null)
    {
        // .NET 的 WebSocketCloseStatus 不允许自定义关闭码，因此先发 BYE 帧携带合同码，
        // 再用 1008 关闭；客户端应以 BYE.closeCode 为准。
        var name = codeName ?? code switch
        {
            4401 => "unauthorized",
            4403 => "forbidden_origin",
            4408 => "idle_timeout",
            4400 => "protocol_error",
            4409 => "server_shutdown",
            _ => "server_shutdown"
        };
        await _sendGate.WaitAsync();
        try
        {
            if (_socket.State is WebSocketState.Open)
            {
                try
                {
                    await SendRawAsync(new Frame
                    {
                        Type = ProtocolConstants.FrameTypes.Bye,
                        ConnEpoch = _connEpoch,
                        Payload = Cbor.EncodeStrings(new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["code"] = name,
                            ["message"] = reason,
                            ["closeCode"] = (long)code
                        })
                    }, CancellationToken.None);
                }
                catch (WebSocketException)
                {
                    // 对端已断开
                }
            }
            if (_socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
            try
            {
                await _socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, reason, CancellationToken.None);
            }
            catch (WebSocketException)
            {
                // 对端已断开
            }
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private static bool ConstantTimeEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length &&
               CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }
}
