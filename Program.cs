using System.Collections.Concurrent;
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
    /// <summary>当前生效的配置文件完整路径（默认位于可执行文件同目录）。</summary>
    public string ConfigPath { get; private init; } = string.Empty;
    public string Host { get; private init; } = "127.0.0.1";
    public int Port { get; private init; } = 4318;
    public string DataDir { get; private init; } = string.Empty;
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
    /// <summary>本机交互式管理控制台：auto（默认）| on | off。</summary>
    public string ConsoleMode { get; private init; } = "auto";
    /// <summary>审计日志保留天数；0 表示不自动清理。</summary>
    public int AuditRetainDays { get; private init; } = 180;
    /// <summary>运行日志最低输出级别（debug | info | warn | error），默认 info。</summary>
    public ServerLogLevel LogLevel { get; private init; } = ServerLogLevel.Info;
    /// <summary>运行日志文件保留天数；0 表示不自动清理。</summary>
    public int LogRetainDays { get; private init; } = 14;
    /// <summary>额外允许的 Host 头主机名（逗号分隔，防 DNS rebinding）。</summary>
    public string[] AllowedHosts { get; private init; } = Array.Empty<string>();
    /// <summary>额外允许的浏览器 Origin（逗号分隔，如 https://user.github.io）。</summary>
    public string[] AllowedOrigins { get; private init; } = Array.Empty<string>();

    public const string Version = "0.3.3";
    public const int ApiVersion = 2;
    /// <summary>HELLO_ACK.caps 位 1：支持 content.* 按需内容接口。</summary>
    public const int ContentV1 = 1 << 1;

    private static readonly HashSet<string> KnownConfigKeys = new(StringComparer.Ordinal)
    {
        "host", "port", "data-dir", "allow-insecure", "allowed-hosts", "allowed-origins",
        "tls-cert", "tls-key", "tls-cert-password", "serve-webui",
        "backup-enabled", "backup-dir", "backup-interval-hours", "backup-retain",
        "audit-retain-days", "log-level", "log-retain-days", "console", "debug"
    };

    private static string ResolveFromExeDir(string path)
    {
        var trimmed = path.Trim();
        return Path.IsPathRooted(trimmed)
            ? Path.GetFullPath(trimmed)
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, trimmed));
    }

    public const string Usage = """
        oceditor-server (C#) 0.3.1
          配置文件：默认读取可执行文件同目录下的 config.yml（缺失时自动生成默认配置）
          --config <path>, -c <path>  指定其他配置文件（相对路径按当前工作目录解析）

        配置项（写入 config.yml，相对路径均相对可执行文件目录解析）：
          host: 127.0.0.1                  监听地址
          port: 4318                       监听端口，0 表示随机端口
          data-dir: ./data                 数据目录（数据库、资产、备份）
          allow-insecure: false            允许非回环监听且不套 TLS（有明文风险，仅限受信内网；与 tls-cert 互斥）
          allowed-hosts: []                额外允许的 Host 头主机名（列表，只写主机名，如 frp-gap.com；用于反代/自定义域名）
          allowed-origins: [https://oceditor.github.io]  额外允许的浏览器 Origin（列表，需含协议；默认允许官方 WebUI）
          tls-cert: ""                     服务器证书：.pfx/.p12，或 .pem/.crt（需同时配置 tls-key）
          tls-key: ""                      PEM/CRT 证书的私钥文件
          tls-cert-password: ""            PFX 证书密码（可空）
          serve-webui: ""                  托管 webui 静态站点目录（需包含 index.html，启用 SPA 回退）
          backup-enabled: true             是否启用定时备份
          backup-dir: ""                   备份目录（默认 <data-dir>/backups）
          backup-interval-hours: 24        定时备份间隔小时（正数）
          backup-retain: 7                 自动备份保留份数（正整数）
          audit-retain-days: 180           审计日志保留天数（0 表示不自动清理）
          log-level: info                  运行日志最低级别：debug | info | warn | error
          log-retain-days: 14              运行日志文件保留天数（0 表示不自动清理）
          console: auto                    本机交互式管理控制台：auto | on | off
          debug: false                     保留原有用途（机器可读的 READY/ADMIN 行等）；不再控制运行日志级别

        一次性动作参数（仍然通过命令行传入）：
          --tls-generate <dir>             生成自签证书与私钥后退出（安装程序使用）
          --tls-generate-host <list>       自签证书附加的主机名 / IP，逗号分隔
          --tls-generate-days <n>          自签证书有效期天数（默认 3650）
          --new-invite <role>              签发一次性邀请码并退出（role: 任意已存在角色 key，如 server_admin）
          --admin-user <name>              可选：脚本化部署时直接创建（或重置）管理员
          --admin-password <pwd>           与 --admin-user 同用；会出现在进程参数里
          --admin-only                     只应用管理员账号后退出（安装程序使用）
          --help, -h                       显示帮助

          旧配置参数（--host/--port/--data-dir 等）已移除，配置项请写入 config.yml。

        启动输出（无需任何开关）：
          监听地址、WebSocket 路径、数据目录、配置文件、版本号与当前鉴权模式默认打印。

        鉴权说明：
          所有连接（包括本机回环、反向代理转发）都必须通过真实账号登录，
          不存在任何回环免鉴权或虚拟角色；bootstrap 仅在“尚未创建任何账号”时可用。

        首次启动（空库）：
          不自动创建账号，仅生成一次性引导码（30 分钟有效、用后失效）并写入仅当前用户可读的
          <data-dir>/bootstrap-code.txt（交互式 TTY 下同时输出到终端，绝不写日志）。
          用引导码创建首个服务器管理员后，bootstrap 永久关闭且文件被删除。
          脚本化部署可用 --admin-user/--admin-password 直接创建或重置管理员（创建后同样永久关闭 bootstrap）。
          也可在服务端本机控制台（oceditor>）执行 user list / user passwd 等管理指令。
          服务器管理员不再拥有跨工程特权，管理他人工程需使用本机控制台。

        非回环访问建议启用 TLS：在 config.yml 中配置 tls-cert/tls-key 让服务端提供 wss，
        或把 oceditor-server 放在 nginx / frp 等反向代理后面终止 TLS。
        只有受信内网临时调试才在 config.yml 中设置 allow-insecure: true 显式接受明文风险。
        共享 --token 已彻底移除；旧配置会被提示迁移，不会被静默忽略。
        """;

    public static ServerConfig Parse(string[] args)
    {
        string? configPathArg = null;
        var help = false;
        string? newInvite = null;
        string? adminUser = null;
        string? adminPassword = null;
        var adminOnly = false;
        string? tlsGenerateDir = null;
        string? tlsGenerateHosts = null;
        var tlsGenerateDays = 3650;

        for (var index = 0; index < args.Length; index++)
        {
            var current = args[index];
            string Next() => index + 1 < args.Length ? args[++index] : throw new ArgumentException($"{current} 缺少参数");
            switch (current)
            {
                case "--config":
                case "-c":
                    configPathArg = Next();
                    break;
                case "--new-invite":
                    newInvite = Next();
                    break;
                case "--admin-user":
                    adminUser = Next();
                    break;
                case "--admin-password":
                    adminPassword = Next();
                    break;
                case "--admin-only":
                    adminOnly = true;
                    break;
                case "--tls-generate":
                    tlsGenerateDir = Next();
                    break;
                case "--tls-generate-host":
                    tlsGenerateHosts = Next();
                    break;
                case "--tls-generate-days":
                {
                    var value = int.Parse(Next());
                    if (value < 1 || value > 36500) throw new ArgumentException("--tls-generate-days 必须在 1..36500");
                    tlsGenerateDays = value;
                    break;
                }
                case "--help":
                case "-h":
                    help = true;
                    break;
                case "--token":
                    throw new ArgumentException(
                        "--token 已被移除：共享令牌无法区分用户。请改用首启引导码创建账号，或用 --new-invite 签发邀请码");
                default:
                    throw new ArgumentException(
                        $"未知参数：{current}。配置项请在 config.yml 中设置，仅支持 --config 指定配置文件");
            }
        }

        if (help)
        {
            return new ServerConfig { ShowHelp = true };
        }

        var explicitConfig = configPathArg is not null;
        var configPath = explicitConfig
            ? Path.GetFullPath(configPathArg!)
            : Path.Combine(AppContext.BaseDirectory, "config.yml");
        if (!File.Exists(configPath))
        {
            if (explicitConfig)
            {
                throw new ArgumentException($"配置文件不存在：{configPath}");
            }
            try
            {
                File.WriteAllText(configPath, ConfigFile.DefaultTemplate, new UTF8Encoding(false));
            }
            catch (Exception error)
            {
                throw new ArgumentException($"无法生成默认配置文件 {configPath}：{error.Message}");
            }
            Console.WriteLine($"[config] 已生成默认配置文件：{configPath}");
        }

        var file = ConfigFile.Load(configPath);
        file.EnsureKnownKeys(KnownConfigKeys);
        var host = file.GetString("host", "127.0.0.1").Trim();
        if (host.Length == 0) throw new ArgumentException("配置项 \"host\" 不能为空");
        var port = file.GetInt("port", 4318);
        var dataDirText = file.GetString("data-dir", "./data").Trim();
        if (dataDirText.Length == 0) throw new ArgumentException("配置项 \"data-dir\" 不能为空");
        var dataDir = ResolveFromExeDir(dataDirText);
        var allowInsecure = file.GetBool("allow-insecure", false);
        var allowedHosts = file.GetList("allowed-hosts")
            .Select(item => item.Trim())
            .Where(item => item.Length > 0)
            .ToArray();
        var allowedOrigins = file.GetList("allowed-origins")
            .Select(NormalizeOrigin)
            .Where(item => item.Length > 0)
            .ToArray();
        var tlsCertText = file.GetOptionalString("tls-cert")?.Trim();
        var tlsKeyText = file.GetOptionalString("tls-key")?.Trim();
        var tlsPassword = file.GetOptionalString("tls-cert-password");
        var serveWebuiText = file.GetOptionalString("serve-webui")?.Trim();
        var backupEnabled = file.GetBool("backup-enabled", true);
        var backupDirText = file.GetOptionalString("backup-dir")?.Trim();
        var backupIntervalHours = file.GetDouble("backup-interval-hours", 24d);
        var backupRetain = file.GetInt("backup-retain", 7);
        var auditRetainDays = file.GetInt("audit-retain-days", 180);
        var logLevelText = file.GetString("log-level", "info").Trim();
        if (!ServerLog.TryParseLevel(logLevelText, out var logLevel))
        {
            throw new ArgumentException("配置项 \"log-level\" 只能是 debug、info、warn 或 error");
        }
        var logRetainDays = file.GetInt("log-retain-days", 14);
        if (logRetainDays < 0) throw new ArgumentException("配置项 \"log-retain-days\" 不能为负数");
        var consoleMode = file.GetString("console", "auto").Trim().ToLowerInvariant();
        var debug = file.GetBool("debug", false);

        if (port is < 0 or > 65535) throw new ArgumentException("配置项 \"port\" 必须在 0..65535");
        if (consoleMode is not ("auto" or "on" or "off"))
        {
            throw new ArgumentException("配置项 \"console\" 只能是 auto、on 或 off");
        }
        if (!double.IsFinite(backupIntervalHours) || backupIntervalHours <= 0)
        {
            throw new ArgumentException("配置项 \"backup-interval-hours\" 必须是正数");
        }
        if (backupRetain < 1) throw new ArgumentException("配置项 \"backup-retain\" 必须是正整数");
        if (auditRetainDays < 0) throw new ArgumentException("配置项 \"audit-retain-days\" 不能为负数");

        var serveWebui = string.IsNullOrEmpty(serveWebuiText) ? null : ResolveFromExeDir(serveWebuiText);
        var backupDir = string.IsNullOrEmpty(backupDirText) ? null : ResolveFromExeDir(backupDirText);
        var tlsCert = string.IsNullOrEmpty(tlsCertText) ? null : ResolveFromExeDir(tlsCertText);
        var tlsKey = string.IsNullOrEmpty(tlsKeyText) ? null : ResolveFromExeDir(tlsKeyText);

        if (serveWebui is not null && !File.Exists(Path.Combine(serveWebui, "index.html")))
        {
            throw new ArgumentException("配置项 \"serve-webui\" 目录缺少 index.html");
        }
        if (tlsCert is not null && tlsGenerateDir is not null)
        {
            throw new ArgumentException("配置项 \"tls-cert\" 与 --tls-generate 不能同时使用");
        }
        if (tlsCert is not null)
        {
            if (!File.Exists(tlsCert))
            {
                throw new ArgumentException($"配置项 \"tls-cert\" 文件不存在：{tlsCert}");
            }
            var extension = Path.GetExtension(tlsCert).ToLowerInvariant();
            var pkcs12 = extension is ".pfx" or ".p12";
            if (pkcs12 && tlsKey is not null)
            {
                throw new ArgumentException("PFX/P12 证书已包含私钥，不能再配置 \"tls-key\"");
            }
            if (!pkcs12 && tlsKey is null)
            {
                throw new ArgumentException("PEM/CRT 证书需要同时用 \"tls-key\" 配置私钥文件");
            }
            if (tlsKey is not null && !File.Exists(tlsKey))
            {
                throw new ArgumentException($"配置项 \"tls-key\" 文件不存在：{tlsKey}");
            }
            if (tlsKey is not null && tlsPassword is not null)
            {
                throw new ArgumentException("PEM/CRT 证书不使用密码，请移除配置项 \"tls-cert-password\"");
            }
        }
        else if (tlsKey is not null || tlsPassword is not null)
        {
            throw new ArgumentException("配置项 \"tls-key\" / \"tls-cert-password\" 必须与 \"tls-cert\" 同用");
        }
        if (tlsCert is not null && allowInsecure)
        {
            throw new ArgumentException("已配置 \"tls-cert\" 时不需要 \"allow-insecure\"：TLS 已提供加密");
        }
        if (tlsGenerateDir is not null && string.IsNullOrWhiteSpace(tlsGenerateDir))
        {
            throw new ArgumentException("--tls-generate 目录不能为空");
        }
        var loopback = host is "127.0.0.1" or "localhost" or "::1";
        if (!loopback && !allowInsecure && tlsCert is null)
        {
            throw new ArgumentException(
                $"host={host} 不是回环地址：请在 config.yml 中配置 tls-cert/tls-key 启用 TLS，" +
                "或置于反向代理后使用 wss://，或配置 allow-insecure: true 明确接受明文风险");
        }
        if (!loopback && tlsCert is not null)
        {
            ServerLog.Info("net", "已启用 TLS：对外请使用 wss://，并确认客户端信任该证书（自签证书需在客户端手动信任）。");
        }
        else if (!loopback && allowInsecure)
        {
            ServerLog.Warn(
                "net",
                "警告：已在 config.yml 中启用 allow-insecure 放行非回环明文监听。口令派生证明、会话令牌与工程内容都可能被旁听，" +
                "仅限受信内网临时使用。推荐做法：在 config.yml 中配置 tls-cert/tls-key 启用 TLS，或用 nginx / Caddy 终止 TLS 后反代到 127.0.0.1。");
        }
        else if (!loopback)
        {
            ServerLog.Warn(
                "net",
                "警告：非回环监听依赖前置反向代理终止 TLS（对外只暴露 wss://）。" +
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
            ConfigPath = configPath,
            Host = host,
            Port = port,
            DataDir = dataDir,
            AllowInsecure = allowInsecure,
            NewInviteRole = newInvite,
            AdminUser = adminUser,
            AdminPassword = adminPassword,
            AdminOnly = adminOnly,
            ServeWebui = serveWebui,
            ShowHelp = help,
            Debug = debug,
            BackupEnabled = backupEnabled,
            BackupDir = backupDir,
            BackupIntervalHours = backupIntervalHours,
            BackupRetain = backupRetain,
            TlsCertPath = tlsCert,
            TlsKeyPath = tlsKey,
            TlsCertPassword = tlsPassword,
            TlsGenerateDir = tlsGenerateDir is null ? null : Path.GetFullPath(tlsGenerateDir),
            TlsGenerateHosts = tlsGenerateHosts,
            TlsGenerateDays = tlsGenerateDays,
            ConsoleMode = consoleMode,
            AuditRetainDays = auditRetainDays,
            LogLevel = logLevel,
            LogRetainDays = logRetainDays,
            AllowedHosts = allowedHosts,
            AllowedOrigins = allowedOrigins
        };
    }

    private static string NormalizeOrigin(string raw)
    {
        var text = raw.Trim().TrimEnd('/').ToLowerInvariant();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
        {
            return string.Empty;
        }
        return uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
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
        ServerLog.Configure(config.LogLevel, config.DataDir, config.LogRetainDays);
        try
        {
            OperationGuard.ValidateStartup();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 3;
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

        // 打开数据库之前自动执行升级迁移：已是目标结构则零开销跳过；失败时拒绝启动，绝不半开库。
        var migration = SchemaMigrator.Run(config.DataDir, MigrationOptions.ForServerStartup(line => ServerLog.Info("server", line)));
        if (!migration.Ok)
        {
            ServerLog.Error("server", $"[migrate] 数据目录升级失败：{migration.Message}");
            if (migration.BackupDir is not null)
            {
                ServerLog.Error("server", $"[migrate] 迁移前备份：{migration.BackupDir}");
            }
            ServerLog.Error("server", "[migrate] 服务端已拒绝启动；可用 oceditor-migrate --data-dir <目录> --dry-run 查看详情，修复后重试。");
            return migration.ExitCode;
        }

        using var store = new Store(config.DataDir);
        using var auditDb = new AuditDatabase(config.DataDir);
        var accounts = new Accounts(store.Db);
        var roles = new Roles(store.Db);
        roles.EnsureSeed();
        var projectAccess = new ProjectAccess(store.Db);
        var audit = new AuditLog(auditDb, store.Db);
        audit.MigrateLegacy(store.Db);
        var throttle = new AuthThrottle(store.Db);
        throttle.Cleanup();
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
        BootstrapAccounts(config, accounts, audit);
        // 启动期一次性数据收口：旧设备合并、旧工程归属迁移、审计日志按保留期清理
        var dedupedDevices = accounts.DedupDevices();
        if (dedupedDevices > 0) ServerLog.Info("auth", $"已合并 {dedupedDevices} 条历史重复设备");
        if (projectAccess.MigrateLegacyOwners())
        {
            ServerLog.Info("auth", "已完成旧工程所有权迁移（无成员行的工程归给最早的服务器管理员）");
        }
        audit.Cleanup(config.AuditRetainDays);
        if (config.AdminOnly)
        {
            ServerLog.Info("auth", "管理员账号已就绪，退出。");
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
        builder.Logging.AddProvider(ServerLogProvider.Create());
        if (OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService())
        {
            // 服务模式下没有控制台：仅 Error 及以上同时写入 Windows 事件日志（来源 oceditor-server）
            builder.Logging.AddEventLog();
            builder.Logging.AddFilter<Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider>(null, LogLevel.Error);
        }
        builder.Logging.SetMinimumLevel(LogLevel.Information);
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
        var admin = new AdminService(accounts, roles, store, backups, sessionRegistry, config, startedAt, projectAccess, audit);

        app.Map("/ws/v2", context =>
            RpcEndpoint.Handle(context, store, accounts, backups, config, startedAt, epochBase, roles, admin, sessionRegistry, projectAccess, audit, throttle));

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
            Console.Out.WriteLine($"OCEDITOR_READY {JsonSerializer.Serialize(ready)}");
            Console.Out.Flush();
        }

        backups.Schedule();
        // 审计日志每 24 小时清理一次（audit-retain-days 为 0 表示关闭）
        if (config.AuditRetainDays > 0)
        {
            _ = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromHours(24));
                while (await timer.WaitForNextTickAsync())
                {
                    try
                    {
                        audit.Cleanup(config.AuditRetainDays);
                    }
                    catch
                    {
                        // 清理失败不影响服务
                    }
                }
            });
        }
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

    public const string BootstrapCodeFileName = "bootstrap-code.txt";

    /// <summary>
    /// 启动期账号引导（引导码优先）：
    /// - `--admin-user/--admin-password`：脚本化部署直接创建/重置管理员，创建后 bootstrap 因已有账号自动永久关闭；
    /// - 空库：不自动创建管理员，只生成一次性引导码并写入 0600 文件（TTY 下额外输出到终端，绝不写日志）；
    /// - 已有账号：bootstrap 永久关闭，清理遗留引导码文件。
    /// </summary>
    private static void BootstrapAccounts(ServerConfig config, Accounts accounts, AuditLog audit)
    {
        var codeFile = Path.Combine(config.DataDir, BootstrapCodeFileName);
        if (!string.IsNullOrEmpty(config.AdminUser) && !string.IsNullOrEmpty(config.AdminPassword))
        {
            var name = Accounts.NormalizeName(config.AdminUser);
            var existing = accounts.FindByName(name);
            if (existing is null)
            {
                accounts.CreateUser(name, config.AdminPassword, role: "server_admin", displayName: config.AdminUser);
                ServerLog.Info("auth", $"已创建管理员账号 {name}（bootstrap 已永久关闭）");
                audit.Write(null, "op.audit", target: "admin.users.create", result: "ok",
                    details: new Dictionary<string, object?> { ["op"] = "admin.users.create", ["phase"] = "admit", ["actorKind"] = "console", ["checks"] = "startup_cli" },
                    actorName: "本机控制台");
            }
            else
            {
                accounts.SetPassword(existing.Id, config.AdminPassword);
                Console.WriteLine($"[auth] 已重置管理员账号 {name} 的密码");
                audit.Write(null, "op.audit", target: "admin.users.setPassword", result: "ok",
                    details: new Dictionary<string, object?> { ["op"] = "admin.users.setPassword", ["phase"] = "admit", ["actorKind"] = "console", ["checks"] = "startup_cli" },
                    actorName: "本机控制台");
            }
            TryDeleteFile(codeFile);
            return;
        }

        if (accounts.UserCount() > 0)
        {
            TryDeleteFile(codeFile);
            return;
        }

        var code = accounts.CreateBootstrapCode(TimeSpan.FromMinutes(30));
        var interactive = !Console.IsOutputRedirected && !Console.IsInputRedirected && !WindowsServiceHelpers.IsWindowsService();
        if (interactive)
        {
            Console.WriteLine();
            Console.WriteLine("  未认领实例：一次性引导码（30 分钟内有效，用后失效；创建首个管理员后 bootstrap 永久关闭）");
            Console.WriteLine($"    BOOTSTRAP-CODE {code}");
            Console.WriteLine($"  同时写入仅当前用户可读的 {codeFile}");
            Console.WriteLine();
        }
        try
        {
            WriteOwnerOnlyFile(codeFile, code + Environment.NewLine);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"[auth] 无法写入引导码文件：{error.Message}");
        }
        ServerLog.Info("auth", $"存在未认领实例；引导码已写入仅当前用户可读的 {codeFile}（不在日志中打印）。");
        Console.Out.Flush();
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 清理失败不影响启动
        }
    }

    /// <summary>写入仅当前用户可读的敏感文件：Unix 0600；Windows 仅保留当前用户 ACL。</summary>
    private static void WriteOwnerOnlyFile(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        File.WriteAllText(path, content);
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var info = new FileInfo(path);
                var security = info.GetAccessControl();
                security.SetAccessRuleProtection(true, false);
                var current = System.Security.Principal.WindowsIdentity.GetCurrent().User;
                if (current is not null)
                {
                    security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                        current, System.Security.AccessControl.FileSystemRights.FullControl,
                        System.Security.AccessControl.AccessControlType.Allow));
                }
                info.SetAccessControl(security);
            }
            catch
            {
                // 文件系统不支持 ACL 时保留默认用户目录权限
            }
        }
        else
        {
            try
            {
                File.SetUnixFileMode(path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // 忽略不支持 chmod 的文件系统
            }
        }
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

    /// <summary>首启管理员凭据：醒目打印一次；debug 开启时额外给出机器可读行供宿主展示。</summary>
    private static void PrintFirstRunAdmin(ServerConfig config, string name, string password)
    {
        var rule = new string('=', 68);
        Console.WriteLine();
        Console.WriteLine(rule);
        Console.WriteLine("  首次启动：已创建管理员账号（仅显示一次，请立即保存）");
        Console.WriteLine($"    用户名：{name}");
        Console.WriteLine($"    密码：  {password}");
        Console.WriteLine($"  忘记密码：oceditor-server --config \"{config.ConfigPath}\" --admin-user {name} --admin-password <新密码>");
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
        ServerLog.Info("server", $"oceditor-server {ServerConfig.Version} 已启动");
        ServerLog.Info("server", $"  监听地址：{scheme}://{host}:{boundPort}");
        ServerLog.Info("server", $"  WebSocket：{wsScheme}://{host}:{boundPort}{ProtocolConstants.WsPathV2}（子协议 {ProtocolConstants.WsSubprotocolV2}）");
        ServerLog.Info("server", $"  配置文件：{config.ConfigPath}");
        ServerLog.Info("server", $"  数据目录：{config.DataDir}");
        if (tls)
        {
            ServerLog.Info("server", $"  TLS：已启用（{Path.GetFileName(config.TlsCertPath!)}）");
        }
        ServerLog.Info("server", $"  鉴权模式：{(accounts.UserCount() > 0 ? "已有账号（密码 / API 密钥 / 邀请码），所有连接都需登录" : "空库（可用回环 + 一次性引导码或本机控制台创建账号）")}");
        ServerLog.Info("server", config.BackupEnabled
            ? $"  定时备份：每 {config.BackupIntervalHours:0.##} 小时，保留 {config.BackupRetain} 份 → {backupDir}"
            : "  定时备份：已关闭");
        if (config.AllowInsecure)
        {
            ServerLog.Warn("server", "  明文监听：已开启 allow-insecure（仅限受信内网）");
        }
        ServerLog.Info("server", $"  日志级别：{ServerLog.LevelName(config.LogLevel)}（可在控制台用 log-level 临时调整；debug 输出帧/握手/请求细节）");
        ServerLog.Info("server", $"  日志目录：{ServerLog.LogDirectory ?? "（不可用）"}（保留 {config.LogRetainDays} 天）");
        ServerLog.Info("server", config.Debug
            ? "  诊断：debug 已开启（机器可读 READY/ADMIN 行）"
            : "  提示：debug: true 控制机器可读的 READY/ADMIN 行；运行日志级别由 log-level 决定");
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
        SessionRegistry sessionRegistry,
        ProjectAccess projectAccess,
        AuditLog audit,
        AuthThrottle throttle)
    {
        var loopbackPeer = IsLoopbackPeer(context.Connection.RemoteIpAddress);
        var peerAddress = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (!IsAllowedHost(config, loopbackPeer, context.Request.Host.Host))
        {
            ServerLog.Warn("net", $"拒绝连接 peer={peerAddress} 原因=host_rejected host={context.Request.Host.Host}");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.Headers["X-OCEditor-Error"] = "host_rejected";
            await context.Response.WriteAsync("Host 不在允许列表内");
            return;
        }
        if (!IsAllowedOrigin(context.Request.Headers.Origin.ToString(), context.Request.Host.Host, config))
        {
            ServerLog.Warn("net", $"拒绝连接 peer={peerAddress} 原因=origin_rejected origin={context.Request.Headers.Origin}");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.Headers["X-OCEditor-Error"] = "origin_rejected";
            await context.Response.WriteAsync("Origin 不在允许列表内");
            return;
        }
        if (!context.WebSockets.IsWebSocketRequest)
        {
            ServerLog.Warn("net", $"拒绝连接 peer={peerAddress} 原因=非 WebSocket 请求");
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!context.WebSockets.WebSocketRequestedProtocols.Contains(ProtocolConstants.WsSubprotocolV2))
        {
            ServerLog.Warn("net", $"拒绝连接 peer={peerAddress} 原因=subprotocol_missing");
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            // 浏览器拿不到响应体，这里额外给出可抓包的标记，便于反代/日志定位
            context.Response.Headers["X-OCEditor-Error"] = "subprotocol_missing";
            await context.Response.WriteAsync("需要子协议 oceditor-v2");
            return;
        }
        using var socket = await context.WebSockets.AcceptWebSocketAsync(ProtocolConstants.WsSubprotocolV2);
        var peer = peerAddress;
        var connectedAt = DateTimeOffset.UtcNow;
        ServerLog.Info("net", $"WebSocket 接入 peer={peer} tls={(context.Request.IsHttps ? "是" : "否")}");
        if (config.Debug) ServerLog.Debug("net", $"新连接 {peer}（子协议 {ProtocolConstants.WsSubprotocolV2}）");
        var session = new Session(
            socket,
            store,
            accounts,
            backups,
            config,
            startedAt,
            epochBase,
            loopbackPeer,
            roles,
            admin,
            sessionRegistry,
            projectAccess,
            audit,
            throttle,
            peer,
            context.Request.IsHttps);
        await session.RunAsync(context.RequestAborted);
        var durationMs = (long)(DateTimeOffset.UtcNow - connectedAt).TotalMilliseconds;
        ServerLog.Info("net", $"连接结束 peer={peer} 持续={durationMs}ms");
        if (config.Debug) ServerLog.Debug("net", $"连接结束 {peer}");
    }

    /// <summary>对端是否来自本机回环（只用于通道安全判定，不再决定 bootstrap 可用性）。</summary>
    private static bool IsLoopbackPeer(System.Net.IPAddress? address)
    {
        if (address is null) return false;
        if (System.Net.IPAddress.IsLoopback(address)) return true;
        return address.IsIPv4MappedToIPv6 && System.Net.IPAddress.IsLoopback(address.MapToIPv4());
    }

    private static readonly System.Text.RegularExpressions.Regex HostNamePattern =
        new("^[a-z0-9.-]+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool IsLoopbackHostName(string host) =>
        host is "localhost" or "127.0.0.1" or "::1" or "[::1]" || host.EndsWith(".localhost", StringComparison.Ordinal) ||
        System.Text.RegularExpressions.Regex.IsMatch(host, "^127(\\.\\d{1,3}){3}$");

    /// <summary>Host 白名单：回环名、任意 IP 字面量、监听主机与 config.yml 的 allowed-hosts；防 DNS rebinding。</summary>
    private static bool IsAllowedHost(ServerConfig config, bool loopbackPeer, string? rawHost)
    {
        var host = (rawHost ?? string.Empty).Trim().ToLowerInvariant().TrimEnd('.');
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        if (host.Length == 0 || !HostNamePattern.IsMatch(host))
        {
            // IPv6 字面量包含冒号，单独放行
            if (!System.Net.IPAddress.TryParse(host, out _)) return false;
        }
        if (IsLoopbackHostName(host)) return true;
        if (System.Net.IPAddress.TryParse(host, out _)) return true;
        if (string.Equals(host, config.Host, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return true;
        if (config.AllowedHosts.Any(item => string.Equals(item.Trim().TrimEnd('.'), host, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        _ = loopbackPeer;
        return false;
    }

    /// <summary>Origin 白名单：无 Origin（非浏览器客户端）放行；浏览器 Origin 必须同主机、回环源或 config.yml 的 allowed-origins。</summary>
    private static bool IsAllowedOrigin(string? originHeader, string? requestHost, ServerConfig config)
    {
        if (string.IsNullOrWhiteSpace(originHeader)) return true;
        var origin = originHeader.Trim().TrimEnd('/').ToLowerInvariant();
        if (origin == "null") return false;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
        {
            return false;
        }
        var normalized = uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
        if (config.AllowedOrigins.Contains(normalized, StringComparer.Ordinal)) return true;
        var originHost = uri.Host.ToLowerInvariant();
        if (IsLoopbackHostName(originHost)) return true;
        var host = (requestHost ?? string.Empty).Trim().ToLowerInvariant();
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        if (host.Length > 0 && string.Equals(originHost, host, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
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
    private readonly ProjectAccess _access;
    private readonly AuditLog _audit;
    private readonly AuthThrottle _throttle;
    private readonly IdempotencyStore _idempotency;
    private readonly OperationGuard _guard;
    private bool _lastResponseWasError;
    private string? _lastErrorCode;

    private sealed class StreamContext
    {
        public uint StreamId { get; init; }
        public uint OpId { get; init; }
        public ActorContext Actor { get; init; } = null!;
        public List<string> Scope { get; init; } = new();
        public bool Verified { get; set; }
        public bool IsUpload { get; init; }
        public uint ReqId { get; init; }
        public string ProjectId { get; init; } = string.Empty;
        public uint ConnEpoch { get; init; }
        public uint NextSeq { get; set; }
        public DateTimeOffset CreatedAt { get; init; }
    }

    /// <summary>流上下文表：streamId → (op, actor, scope, verified)，STREAM 每帧校验。</summary>
    private readonly ConcurrentDictionary<uint, StreamContext> _streams = new();
    /// <summary>对端地址，仅用于审计日志的 ip 列。</summary>
    private readonly string _peer;
    private readonly string _connectionId;
    private readonly DateTimeOffset _startedAt;
    private readonly uint _connEpoch;
    /// <summary>每条连接独立的盐；没有任何可登录凭据时不生成。</summary>
    private readonly byte[]? _authSalt;
    /// <summary>对端来自本机回环（仅用于通道安全判定）。</summary>
    private readonly bool _loopback;
    /// <summary>是否允许在该通道提交登录凭据：TLS、回环或显式 --allow-insecure。</summary>
    private readonly bool _credentialChannelAllowed;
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
        SessionRegistry registry,
        ProjectAccess access,
        AuditLog audit,
        AuthThrottle throttle,
        string peer,
        bool isHttps)
    {
        _socket = socket;
        _store = store;
        _accounts = accounts;
        _backups = backups;
        _config = config;
        _roles = roles;
        _admin = admin;
        _registry = registry;
        _access = access;
        _audit = audit;
        _throttle = throttle;
        _idempotency = new IdempotencyStore(store.Db);
        _guard = new OperationGuard(store, accounts, roles, access, audit);
        _peer = peer;
        _startedAt = startedAt;
        _connEpoch = epochBase + (uint)RandomNumberGenerator.GetInt32(1, 1000);
        _loopback = loopbackPeer;
        _credentialChannelAllowed = isHttps || loopbackPeer || config.AllowInsecure;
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
                var message = await ReceiveAsync(timeout.Token,
                    _authenticated ? MaxMessageBytes : ProtocolConstants.PreAuthPayloadMaxBytes + 4096);
                if (message is null) break;
                if (!_authenticated && DateTimeOffset.UtcNow > handshakeDeadline)
                {
                    await CloseAsync(ProtocolConstants.CloseCodes.Unauthorized, "handshake timeout");
                    return;
                }
                var decodeLimits = new FrameDecodeLimits
                {
                    PreAuth = !_authenticated,
                    // 服务端只实现 CBOR 载荷解码；生产与调试模式均拒绝 ENC=JSON，不保留双解析器入口
                    AllowJson = false,
                    AllowCompressed = false
                };
                var frame = FrameCodec.Decode(message, decodeLimits);
                if (_config.Debug)
                {
                    ServerLog.Debug(
                        "rpc",
                        $"← 入站帧 type={frame.Type} op={frame.OpId} req={frame.ReqId} corr={frame.CorrId} bytes={message.Length} conn={_connectionId} peer={_peer}");
                }
                if (!await HandleFrameAsync(frame, timeout.Token)) return;
            }
        }
        catch (ProtocolException error)
        {
            var closeCode = error.Code == "unauthorized"
                ? ProtocolConstants.CloseCodes.Unauthorized
                : ProtocolConstants.CloseCodes.ProtocolError;
            ServerLog.Warn("net", $"连接 {_connectionId} 协议异常关闭 peer={_peer} code={error.Code} closeCode={closeCode} message={error.Message}");
            await CloseAsync(closeCode, error.Message);
        }
        catch (WebSocketException error)
        {
            // 对端断开
            ServerLog.Info("net", $"连接 {_connectionId} 对端断开 peer={_peer} reason={error.Message}");
        }
        catch (OperationCanceledException)
        {
            // 主动关闭
            ServerLog.Debug("net", $"连接 {_connectionId} 被取消（主动关闭或空闲超时）peer={_peer}");
        }
        catch (Exception error)
        {
            ServerLog.Error("net", $"连接 {_connectionId} 异常终止 peer={_peer}：{error}");
        }
        finally
        {
            // 断连即回收未完成的上传缓冲与 streamId 生命周期，并写 aborted 审计
            List<UploadSession> aborted;
            lock (_uploadSync)
            {
                aborted = _uploads.Values.ToList();
                foreach (var session in aborted)
                {
                    RemoveUploadLocked(session);
                }
                _uploads.Clear();
            }
            foreach (var abortedUpload in aborted)
            {
                ReleaseUploadIdempotency(abortedUpload);
                TryWriteUploadAudit(abortedUpload, "aborted", "connection_closed");
            }
            _streams.Clear();
            _registry.Unregister(_connectionId);
        }
    }

    private async Task<byte[]?> ReceiveAsync(CancellationToken cancellationToken, int maxBytes = MaxMessageBytes)
    {
        var buffer = new byte[64 * 1024];
        using var stream = new MemoryStream();
        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Binary) throw new ProtocolException("只接受二进制帧");
            stream.Write(buffer, 0, result.Count);
            if (stream.Length > maxBytes) throw new ProtocolException("帧超过大小上限", "payload_too_large");
            if (result.EndOfMessage) return stream.ToArray();
        }
    }

    private void AuditUnauthorizedFrame(Frame frame)
    {
        try
        {
            var anon = _guard.BuildAnonymousActor(_peer, false);
            _guard.WriteAudit(anon, frame.OpId, null, "admit", "denied", "unauthorized", check: "actor");
        }
        catch
        {
            // 审计失败不改变拒绝结果
        }
    }

    private async Task<bool> HandleFrameAsync(Frame frame, CancellationToken cancellationToken)
    {
        if (!_helloSeen)
        {
            if (frame.Type != ProtocolConstants.FrameTypes.Hello)
            {
                throw new ProtocolException("必须先发送 HELLO");
            }
            if (frame.ConnEpoch != 0)
            {
                throw new ProtocolException("HELLO 的 connEpoch 必须为 0");
            }
        }
        else
        {
            if (frame.Type == ProtocolConstants.FrameTypes.Hello)
            {
                throw new ProtocolException("重复 HELLO");
            }
            // P10：严格代际匹配（0 视为迟到/伪造帧，不再豁免）
            if (frame.ConnEpoch != _connEpoch)
            {
                throw new ProtocolException("连接代际不匹配（connEpoch）");
            }
        }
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
                // 未认证时只放行 auth.login / auth.bootstrap，其他 op 一律按未认证处理并写审计
                if (!_authenticated &&
                    frame.OpId != ProtocolConstants.OpIds.AuthLogin &&
                    frame.OpId != ProtocolConstants.OpIds.AuthBootstrap)
                {
                    AuditUnauthorizedFrame(frame);
                    throw new ProtocolException("未认证", "unauthorized");
                }
                await HandleRequestAsync(frame, cancellationToken);
                return true;
            case ProtocolConstants.FrameTypes.Stream:
                if (!_authenticated)
                {
                    AuditUnauthorizedFrame(frame);
                    throw new ProtocolException("未认证", "unauthorized");
                }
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
        if (hasAccounts && _credentialChannelAllowed)
        {
            methods.Add("password");
            methods.Add("apikey");
            methods.Add("session");
            methods.Add("invite");
        }
        // bootstrap 改为能力型：仅当尚未创建任何账号且存在未消费引导码时开放，不再依赖回环地址
        if (_credentialChannelAllowed && _accounts.IsBootstrapOpen)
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
            ["compMinRatio"] = Math.Clamp(ProtocolConstants.CompressionDefaultMinRatio, 10, 100),
            // schemaHash 保持数据契约版本（加账号表不改工程数据语义），
            // 让 ≤0.2.0 的客户端继续按旧语义判定；新客户端看 server.contractVersion / dbEpoch。
            ["schemaHash"] = DataContractVersion,
            ["server"] = server,
            ["modOps"] = new List<object?>(),
            // caps 位 0 = 支持账号与会话（客户端据此显示登录入口）；位 1 = 支持 content.* 按需内容接口
            ["caps"] = (hasAccounts ? 1 : 0) | ServerConfig.ContentV1,
            // 所有连接（含回环）都要求登录；空库只能通过回环引导码或本机控制台建号
            ["auth"] = authInfo
        };

        await SendAsync(new Frame
        {
            Type = ProtocolConstants.FrameTypes.HelloAck,
            ConnEpoch = _connEpoch,
            Payload = Cbor.EncodeStrings(ack)
        }, cancellationToken);
        ServerLog.Info("auth", $"握手完成 connEpoch={_connEpoch} peer={_peer} loopback={_loopback} mode={AuthMode} methods={string.Join('/', methods)}");
        if (_config.Debug)
        {
            ServerLog.Debug("auth", $"握手细节 connEpoch={_connEpoch} authenticated={_authenticated} schemaHash={DataContractVersion}");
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

        if (!_credentialChannelAllowed)
        {
            await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.Unauthorized,
                "非安全明文连接禁止提交登录凭据，请改用 wss:// 或本机回环", null, cancellationToken);
            return;
        }
        if (_authFailures >= MaxAuthFailures)
        {
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.RateLimited,
                "登录尝试过于频繁，请稍后再试", cancellationToken);
            return;
        }

        var method = request.GetValueOrDefault("authMethod") as string ?? "password";
        if (method is not ("password" or "apikey" or "session" or "invite"))
        {
            await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.InvalidRequest,
                $"不支持的登录方式：{method}", null, cancellationToken);
            return;
        }
        if (await IsThrottledAsync(frame.ReqId, "method_ip", $"{method}|{_peer}", cancellationToken)) return;
        switch (method)
        {
            case "password":
                await HandlePasswordLoginAsync(frame, request, cancellationToken);
                return;
            case "apikey":
            case "session":
                await HandleTokenLoginAsync(frame, request, method, cancellationToken);
                return;
            default:
                await HandleInviteLoginAsync(frame, request, cancellationToken);
                return;
        }
    }

    /// <summary>持久化退避锁检查：命中时回 rate_limited（带 retryAfterSeconds），不重置计数。</summary>
    private async Task<bool> IsThrottledAsync(uint reqId, string scope, string key, CancellationToken cancellationToken)
    {
        var retry = _throttle.RetryAfter(scope, key);
        if (retry is null) return false;
        await SendErrorAsync(reqId, ProtocolConstants.ErrorIds.RateLimited,
            "登录尝试过于频繁，请稍后再试",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["retryAfterSeconds"] = (long)Math.Max(1, Math.Ceiling(retry.Value.TotalSeconds))
            }, cancellationToken);
        return true;
    }

    private static string NormalizeDeviceId(object? raw)
    {
        if (raw is string text)
        {
            var trimmed = text.Trim();
            if (trimmed.Length is >= 1 and <= 64 &&
                System.Text.RegularExpressions.Regex.IsMatch(trimmed, "^[A-Za-z0-9_.-]+$"))
            {
                return trimmed;
            }
        }
        return Ids.New("dev");
    }

    /// <summary>
    /// 首启引导：能力型一次性入口（仅在尚无任何账号 + 引导码有效时开放，不按回环地址判定）。
    /// 消费引导码、创建首个 server_admin、签发会话、永久关闭 bootstrap 在同一事务内完成。
    /// </summary>
    private async Task HandleBootstrapAsync(Frame frame, CancellationToken cancellationToken)
    {
        var request = JsonValues.Normalize(Cbor.Decode(frame.Payload)) as Dictionary<string, object?>
                      ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        if (!_credentialChannelAllowed)
        {
            await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.Unauthorized,
                "非安全明文连接禁止提交登录凭据，请改用 wss:// 或本机回环", null, cancellationToken);
            return;
        }
        if (await IsThrottledAsync(frame.ReqId, "method_ip", $"bootstrap|{_peer}", cancellationToken)) return;
        var code = request.GetValueOrDefault("authCode") as string ?? string.Empty;
        var name = request.GetValueOrDefault("authUser") as string ?? string.Empty;
        var password = request.GetValueOrDefault("authPassword") as string ?? string.Empty;
        if (name.Trim().Length < 2)
        {
            await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.InvalidRequest,
                "用户名至少 2 个字符", null, cancellationToken);
            return;
        }
        if (password.Length is > 0 and < 8)
        {
            await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.InvalidRequest,
                "密码至少 8 位", null, cancellationToken);
            return;
        }
        var normalized = Accounts.NormalizeName(name);
        AccountSession? session;
        try
        {
            session = _accounts.BootstrapAdmin(
                code,
                normalized,
                name.Trim(),
                password.Length > 0 ? password : null,
                NormalizeDeviceId(request.GetValueOrDefault("deviceId")),
                request.GetValueOrDefault("deviceName") as string ?? "bootstrap",
                request.GetValueOrDefault("platform") as string ?? "unknown",
                request.GetValueOrDefault("clientName") as string ?? "oceditor",
                request.GetValueOrDefault("clientVersion") as string ?? string.Empty);
        }
        catch (InvalidOperationException)
        {
            session = null;
        }
        if (session is null)
        {
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.Unauthorized,
                "引导码无效或已过期（bootstrap 在首个账号创建后永久关闭）", cancellationToken, "bootstrap");
            return;
        }
        _throttle.Reset("method_ip", $"bootstrap|{_peer}");
        try
        {
            var codeFile = Path.Combine(_config.DataDir, "bootstrap-code.txt");
            if (File.Exists(codeFile)) File.Delete(codeFile);
        }
        catch
        {
            // 文件清理失败不影响登录
        }
        await CompleteLoginAsync(frame.ReqId, session, cancellationToken);
    }

    private async Task HandlePasswordLoginAsync(
        Frame frame,
        Dictionary<string, object?> request,
        CancellationToken cancellationToken)
    {
        var userText = request.GetValueOrDefault("authUser") as string ?? string.Empty;
        var normalized = Accounts.NormalizeName(userText);
        var proof = request.GetValueOrDefault("authProof") as string ?? string.Empty;
        if (await IsThrottledAsync(frame.ReqId, "user_ip", $"{normalized}|{_peer}", cancellationToken)) return;
        var user = _accounts.FindByName(userText);

        // 第一段：对不存在/禁用/未设密码用户也返回确定性伪盐与相同响应形状，防用户名枚举
        if (proof.Length == 0)
        {
            string? userSalt = null;
            if (user is not null && !user.Disabled && user.PasswordHash is not null && _authSalt is not null)
            {
                userSalt = Convert.ToBase64String(user.PasswordSalt!);
            }
            else if (_authSalt is not null)
            {
                userSalt = _accounts.FakePasswordSaltBase64(normalized);
            }
            if (userSalt is null)
            {
                await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.Unauthorized,
                    "用户名或密码不正确", cancellationToken, "password", normalized);
                return;
            }
            await SendResultAsync(frame.ReqId, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ok"] = true,
                ["step"] = "challenge",
                ["userSalt"] = userSalt,
                ["passwordIterations"] = (long)Accounts.PasswordIterations,
                ["iterations"] = (long)AuthIterations
            }, cancellationToken);
            return;
        }

        var validUser = user is not null && !user.Disabled && user.PasswordHash is not null && _authSalt is not null;
        if (!validUser)
        {
            if (_authSalt is not null)
            {
                // 等代价 PBKDF2，避免用响应耗时区分用户是否存在
                _ = Accounts.ExpectedProofForDigest(_accounts.FakeDigestHex(normalized), _authSalt, AuthIterations);
            }
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.Unauthorized,
                "用户名或密码不正确", cancellationToken, "password", normalized);
            return;
        }
        var expected = Accounts.ExpectedProof(user!, _authSalt!, AuthIterations);
        if (!ConstantTimeEquals(proof.ToLowerInvariant(), expected))
        {
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.Unauthorized,
                "用户名或密码不正确", cancellationToken, "password", normalized);
            return;
        }
        _throttle.Reset("user_ip", $"{normalized}|{_peer}");
        _throttle.Reset("method_ip", $"password|{_peer}");
        await CompleteLoginAsync(frame.ReqId, IssueSessionFor(user!, request), cancellationToken);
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
        var deviceId = request.GetValueOrDefault("deviceId") as string;
        if (method == "session" && string.IsNullOrWhiteSpace(deviceId))
        {
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.SessionExpired,
                "会话续期必须携带 deviceId", cancellationToken, method);
            return;
        }
        if (!Accounts.TrySplitToken(tokenText, out _, out _))
        {
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.Unauthorized,
                method == "apikey" ? "API 密钥格式不正确" : "设备令牌格式不正确", cancellationToken, method);
            return;
        }
        // 令牌类型必须与登录方式匹配；session 还要求 deviceId 与令牌绑定一致
        var session = _accounts.ValidateToken(
            tokenText,
            method == "apikey" ? "pat" : "session",
            method == "session" ? deviceId : null);
        if (session is null)
        {
            await FailAuthAsync(frame.ReqId,
                method == "apikey" ? ProtocolConstants.ErrorIds.Unauthorized : ProtocolConstants.ErrorIds.SessionExpired,
                method == "apikey" ? "API 密钥无效或已吊销" : "会话已过期、被吊销或设备不匹配，请重新登录",
                cancellationToken, method);
            return;
        }
        var userText = request.GetValueOrDefault("authUser") as string ?? string.Empty;
        if (userText.Length > 0 && Accounts.NormalizeName(userText) != session.UserName)
        {
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.Unauthorized,
                "API 密钥不属于该用户名", cancellationToken, method);
            return;
        }
        _throttle.Reset("method_ip", $"{method}|{_peer}");
        await CompleteLoginAsync(frame.ReqId, session, cancellationToken);
    }

    /// <summary>邀请码入场：仅用于创建新账号；禁止用邀请码顶替已有账号登录，角色只取自邀请记录。</summary>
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
                "用户名至少 2 个字符", cancellationToken, "invite");
            return;
        }
        if (password.Length is > 0 and < 8)
        {
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.InvalidRequest,
                "密码至少 8 位", cancellationToken, "invite");
            return;
        }
        var normalized = Accounts.NormalizeName(name);
        if (_accounts.FindByName(normalized) is not null)
        {
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.InvalidRequest,
                "该用户名不可用，请更换用户名", cancellationToken, "invite");
            return;
        }
        var role = _accounts.RedeemInvite(inviteCode);
        if (role is null)
        {
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.InviteInvalid,
                "邀请码无效、已过期或已被使用", cancellationToken, "invite");
            return;
        }
        AccountUser user;
        try
        {
            user = _accounts.CreateUser(normalized, password.Length > 0 ? password : null,
                role: role, displayName: name);
        }
        catch (InvalidOperationException)
        {
            await FailAuthAsync(frame.ReqId, ProtocolConstants.ErrorIds.InvalidRequest,
                "该用户名不可用，请更换用户名", cancellationToken, "invite");
            return;
        }
        _throttle.Reset("method_ip", $"invite|{_peer}");
        await CompleteLoginAsync(frame.ReqId, IssueSessionFor(user, request), cancellationToken);
    }

    private AccountSession IssueSessionFor(AccountUser user, Dictionary<string, object?> request) =>
        _accounts.IssueSession(
            user,
            Ids.New("tok"),
            deviceId: NormalizeDeviceId(request.GetValueOrDefault("deviceId")),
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
        _audit.Write(session.UserId, "auth.login", target: session.UserName, ip: _peer,
            details: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["role"] = session.Role,
                ["deviceId"] = session.DeviceId
            });
        ServerLog.Info("auth", $"用户 {session.UserName} 登录成功（角色 {session.Role}，来自 {_peer}）");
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

    private async Task FailAuthAsync(
        uint reqId,
        int errorId,
        string message,
        CancellationToken cancellationToken,
        string? method = null,
        string? username = null)
    {
        // 持久化退避：按 (method, IP) 与 (归一化用户名, IP) 双维度计数，重连/重启不清零
        if (!string.IsNullOrEmpty(method)) _throttle.RecordFailure("method_ip", $"{method}|{_peer}");
        if (!string.IsNullOrEmpty(username)) _throttle.RecordFailure("user_ip", $"{Accounts.NormalizeName(username!)}|{_peer}");
        _authFailures += 1;
        _audit.Write(_session?.UserId, "auth.login.failed", result: "failed", ip: _peer,
            details: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["reason"] = message
            });
        await SendErrorAsync(reqId, (ushort)errorId, message, null, cancellationToken);
        if (_authFailures >= MaxAuthFailures)
        {
            await CloseAsync(ProtocolConstants.CloseCodes.Unauthorized, "登录尝试过于频繁", "rate_limited");
            throw new ProtocolException("登录尝试过于频繁", "rate_limited");
        }
    }

    private async Task HandleRequestAsync(Frame frame, CancellationToken cancellationToken)
    {
        var requestStarted = Environment.TickCount64;
        var request = JsonValues.Normalize(Cbor.Decode(frame.Payload)) as Dictionary<string, object?>
                      ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        _lastResponseWasError = false;
        _lastErrorCode = null;

        // 未知/高位模组 op：经统一闸门拒绝并写审计（不默认放行）
        if ((frame.OpId & ProtocolConstants.ModOpFlag) != 0 || !ProtocolConstants.OpNames.ContainsKey(frame.OpId))
        {
            var unknownActor = SafeActorForAudit(frame.OpId, request);
            var unknownDecision = _guard.Evaluate(unknownActor, frame.OpId, request);
            try { _guard.WriteAudit(unknownActor, frame.OpId, unknownDecision, "admit", "denied", "unknown_op", check: "op"); } catch { }
            ServerLog.Warn("rpc", $"拒绝未知操作 op={frame.OpId} user={_session?.UserName ?? "匿名"} peer={_peer} code=unknown_op");
            await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.UnknownOp,
                $"未实现的操作：{frame.OpId}", null, cancellationToken);
            return;
        }

        var isAuthOp = frame.OpId is ProtocolConstants.OpIds.AuthLogin or ProtocolConstants.OpIds.AuthBootstrap
            or ProtocolConstants.OpIds.AuthWhoami or ProtocolConstants.OpIds.AuthLogout;
        var isIdempotentOp = ProtocolConstants.IdempotentOps.Contains(frame.OpId);
        var idempotencyKey = request.GetValueOrDefault("idempotencyKey") as string;
        var trimmedKey = !isIdempotentOp && !isAuthOp && !string.IsNullOrWhiteSpace(idempotencyKey)
            ? idempotencyKey!.Trim()
            : null;

        // 幂等去重前置：key 命中即回放，不再三套鉴权、不再执行 handler
        if (trimmedKey is not null && _session is not null)
        {
            if (trimmedKey.Length is < 1 or > 128)
            {
                await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.InvalidRequest,
                    "idempotencyKey 长度需为 1~128", null, cancellationToken);
                return;
            }
            var existing = _idempotency.FindAny(_session.UserId, trimmedKey);
            if (existing is not null)
            {
                var replayActor = TryBuildAccountActorForReplay();
                var requestHash = IdempotencyStore.HashRequest(frame.OpId, request);
                if (existing.OpId != frame.OpId || !string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
                {
                    if (replayActor is not null)
                    {
                        _guard.WriteReplayAudit(replayActor, frame.OpId, "denied", "invalid_request", "replay_conflict");
                    }
                    await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.InvalidRequest,
                        "幂等键已用于其他请求", null, cancellationToken);
                    return;
                }
                if (existing.StatusCode is null)
                {
                    if (replayActor is not null)
                    {
                        _guard.WriteReplayAudit(replayActor, frame.OpId, "denied", "invalid_request", "replay_in_flight");
                    }
                    await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.InvalidRequest,
                        "相同幂等键的请求正在处理中", null, cancellationToken);
                    return;
                }
                if (replayActor is not null)
                {
                    _guard.WriteReplayAudit(replayActor, frame.OpId, "replayed",
                        existing.StatusCode == 0 ? null : "cached_error");
                }
                await ReplayCachedAsync(frame, existing, cancellationToken);
                return;
            }
        }

        ActorContext actor;
        try
        {
            actor = BuildActorForOp(frame.OpId, request);
        }
        catch (RpcException error)
        {
            var anon = _guard.BuildAnonymousActor(_peer, false);
            try { _guard.WriteAudit(anon, frame.OpId, null, "admit", "denied", "unauthorized", check: "actor"); } catch { }
            await SendErrorAsync(frame.ReqId, error.Code, error.Message, error.Details, cancellationToken);
            return;
        }

        var resultKind = ProtocolConstants.OpResultKinds.GetValueOrDefault(frame.OpId, "scalar");
        var isWrite = !ProtocolConstants.ReadOnlyOps.Contains(frame.OpId);

        // 流式 op（上传/下载）：准入时三套检查 + 登记 StreamContext，STREAM 每帧校验
        if (frame.OpId is ProtocolConstants.OpIds.AssetsUpload or ProtocolConstants.OpIds.ImportUpload
            or ProtocolConstants.OpIds.AssetsDownload or ProtocolConstants.OpIds.ExportDownload)
        {
            var streamDecision = _guard.Evaluate(actor, frame.OpId, request);
            if (!streamDecision.Allowed)
            {
                await DenyWithAuditAsync(frame, actor, streamDecision, cancellationToken);
                return;
            }
            var streamAdmitted = TryWriteAdmitAudit(frame, actor, streamDecision);
            if (isWrite && !streamAdmitted)
            {
                await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.InternalError,
                    "审计服务不可用，操作已拒绝", null, cancellationToken);
                return;
            }
            if (frame.OpId is ProtocolConstants.OpIds.AssetsUpload or ProtocolConstants.OpIds.ImportUpload)
            {
                string? streamClaimToken = null;
                string? streamClaimHash = null;
                if (trimmedKey is not null && _session is not null)
                {
                    if (!TryClaimStreamIdempotency(frame, request, trimmedKey, out streamClaimToken, out var claim, out var claimOutcome))
                    {
                        var replayActor2 = TryBuildAccountActorForReplay();
                        if (claimOutcome == IdempotencyClaimStatus.Completed && claim?.Entry is not null)
                        {
                            if (replayActor2 is not null) _guard.WriteReplayAudit(replayActor2, frame.OpId, "replayed");
                            await ReplayCachedAsync(frame, claim.Entry, cancellationToken);
                        }
                        else
                        {
                            var checkName = claimOutcome == IdempotencyClaimStatus.Conflict ? "replay_conflict" : "replay_in_flight";
                            if (replayActor2 is not null)
                            {
                                _guard.WriteReplayAudit(replayActor2, frame.OpId, "denied", "invalid_request", checkName);
                            }
                            await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.InvalidRequest,
                                claimOutcome == IdempotencyClaimStatus.Conflict
                                    ? "幂等键已用于其他请求"
                                    : "相同幂等键的请求正在处理中", null, cancellationToken);
                        }
                        return;
                    }
                    streamClaimHash = IdempotencyStore.HashRequest(frame.OpId, request);
                }
                await BeginUploadAsync(frame, request, actor, streamDecision, cancellationToken,
                    trimmedKey, streamClaimToken, streamClaimHash, _session?.UserId);
                return;
            }
            if (frame.OpId == ProtocolConstants.OpIds.AssetsDownload)
            {
                await SendAssetAsync(frame, request, actor, streamDecision, cancellationToken);
            }
            else
            {
                await SendExportAsync(frame, request, actor, streamDecision, cancellationToken);
            }
            CompleteAudit(frame.OpId, actor, streamDecision);
            return;
        }

        if (!isWrite)
        {
            var decision = _guard.Evaluate(actor, frame.OpId, request);
            if (!decision.Allowed)
            {
                await DenyWithAuditAsync(frame, actor, decision, cancellationToken);
                return;
            }
            TryWriteAdmitAudit(frame, actor, decision);
            try
            {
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
                    }, cancellationToken, idempotent: isIdempotentOp);
                    CompleteAudit(frame.OpId, actor, decision);
                    return;
                }
                if (frame.OpId == ProtocolConstants.OpIds.AuthLogin)
                {
                    await HandleAuthLoginAsync(frame, cancellationToken);
                    CompleteAudit(frame.OpId, actor, decision);
                    return;
                }
                var rawResult = Dispatch(frame.OpId, request);
                var filtered = _guard.ApplyCollectionVisibility(actor, frame.OpId, rawResult, out var resultEmpty);
                CompleteAudit(frame.OpId, actor, decision, resultEmpty: resultEmpty);
                await SendResultAsync(frame.ReqId, filtered, cancellationToken, idempotent: isIdempotentOp);
                ServerLog.Debug("rpc", $"读操作完成 op={ProtocolConstants.OpNames.GetValueOrDefault(frame.OpId, $"op#{frame.OpId}")} user={_session?.UserName ?? "匿名"} 耗时={Environment.TickCount64 - requestStarted}ms");
                return;
            }
            catch (RpcException error)
            {
                ServerLog.Warn("rpc", $"读操作被拒绝 op={ProtocolConstants.OpNames.GetValueOrDefault(frame.OpId, $"op#{frame.OpId}")} user={_session?.UserName ?? "匿名"} code={ProtocolConstants.ErrorNames.GetValueOrDefault(error.Code, error.Code.ToString())} message={error.Message}");
                await SendErrorAsync(frame.ReqId, error.Code, error.Message, error.Details, cancellationToken, idempotent: isIdempotentOp);
                CompleteAudit(frame.OpId, actor, decision);
                return;
            }
            catch (Exception error)
            {
                ServerLog.LogException("rpc", $"读操作异常 op={ProtocolConstants.OpNames.GetValueOrDefault(frame.OpId, $"op#{frame.OpId}")} user={_session?.UserName ?? "匿名"}", error);
                CompleteAudit(frame.OpId, actor, decision, forcedError: "exception");
                throw;
            }
        }

        // 写操作：三套检查、目标解析、业务写入、幂等落库在同一 BEGIN IMMEDIATE 事务 + 行锁内完成
        var idemKey = trimmedKey;
        var idemHash = idemKey is null ? null : IdempotencyStore.HashRequest(frame.OpId, request);
        var claimToken = idemKey is null || _session is null ? null : Ids.New("claim");
        IdempotencyStore.ClaimResult? claimResult = null;
        GuardDecision? writeDecision = null;
        RpcException? writeFailure = null;
        object? writeResult = null;
        var auditAdmitFailed = false;
        using (RowLockManager.Acquire(_guard.BuildLockKeys(actor, frame.OpId, request)))
        {
            try
            {
                _store.Db.Transaction(() =>
                {
                    writeDecision = _guard.Evaluate(actor, frame.OpId, request);
                    if (!writeDecision.Allowed) return;
                    try
                    {
                        _guard.WriteAudit(actor, frame.OpId, writeDecision, "admit", "allowed", extra: "checked_in_tx");
                    }
                    catch (Exception)
                    {
                        auditAdmitFailed = true;
                        return;
                    }
                    if (idemKey is not null && claimToken is not null && _session is not null)
                    {
                        claimResult = _idempotency.TryClaim(_session.UserId, idemKey, frame.OpId, idemHash!, claimToken);
                        if (claimResult.Status != IdempotencyClaimStatus.Claimed) return;
                    }
                    try
                    {
                        if (frame.OpId == ProtocolConstants.OpIds.AuthLogout)
                        {
                            if (_session is not null)
                            {
                                var logoutUserId = _session.UserId;
                                var logoutUserName = _session.UserName;
                                _accounts.RevokeToken(_session.TokenId);
                                _audit.Write(logoutUserId, "auth.logout", target: logoutUserName, ip: _peer);
                            }
                            // A06：logout 后本连接立即失去认证态并解绑注册表，后续业务请求一律拒绝
                            _registry.Unbind(_connectionId);
                            _authenticated = false;
                            _session = null;
                            writeResult = new Dictionary<string, object?>(StringComparer.Ordinal) { ["ok"] = true };
                        }
                        else if (frame.OpId is ProtocolConstants.OpIds.AuthLogin or ProtocolConstants.OpIds.AuthBootstrap)
                        {
                            writeResult = null;
                        }
                        else
                        {
                            writeResult = Dispatch(frame.OpId, request);
                        }
                        if (idemKey is not null && claimToken is not null && _session is not null)
                        {
                            _idempotency.Complete(_session.UserId, idemKey, claimToken, 0, JsonValues.Stringify(writeResult));
                        }
                    }
                    catch (RpcException error)
                    {
                        writeFailure = error;
                        if (idemKey is not null && claimToken is not null && _session is not null)
                        {
                            var envelope = new Dictionary<string, object?>(StringComparer.Ordinal)
                            {
                                ["message"] = error.Message,
                                ["details"] = error.Details
                            };
                            _idempotency.Complete(_session.UserId, idemKey, claimToken, error.Code, JsonValues.Stringify(envelope));
                        }
                    }
                });
            }
            catch (Exception error)
            {
                if (idemKey is not null && claimToken is not null && _session is not null)
                {
                    _idempotency.Release(_session.UserId, idemKey, claimToken);
                }
                ServerLog.LogException("rpc", $"写操作异常 op={ProtocolConstants.OpNames.GetValueOrDefault(frame.OpId, $"op#{frame.OpId}")} user={_session?.UserName ?? "本机"}", error);
                await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.InternalError,
                    $"操作失败：{error.Message}", null, cancellationToken, idempotent: isIdempotentOp);
                return;
            }
        }

        // 并发/竞态占位结果：已完成则回放，IN_FLIGHT/冲突则拒绝且不执行
        if (claimResult is not null && claimResult.Status != IdempotencyClaimStatus.Claimed)
        {
            var replayActor = TryBuildAccountActorForReplay();
            if (claimResult.Status == IdempotencyClaimStatus.Completed && claimResult.Entry is not null)
            {
                if (replayActor is not null) _guard.WriteReplayAudit(replayActor, frame.OpId, "replayed");
                await ReplayCachedAsync(frame, claimResult.Entry, cancellationToken);
                return;
            }
            var checkName = claimResult.Status == IdempotencyClaimStatus.Conflict ? "replay_conflict" : "replay_in_flight";
            if (replayActor is not null)
            {
                _guard.WriteReplayAudit(replayActor, frame.OpId, "denied", "invalid_request", checkName);
            }
            await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.InvalidRequest,
                claimResult.Status == IdempotencyClaimStatus.Conflict
                    ? "幂等键已用于其他请求"
                    : "相同幂等键的请求正在处理中", null, cancellationToken, idempotent: isIdempotentOp);
            return;
        }

        if (auditAdmitFailed)
        {
            await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.InternalError,
                "审计服务不可用，写操作已拒绝", null, cancellationToken, idempotent: isIdempotentOp);
            return;
        }
        if (writeDecision is not null && !writeDecision.Allowed)
        {
            await DenyWithAuditAsync(frame, actor, writeDecision, cancellationToken);
            return;
        }
        if (writeDecision is null)
        {
            await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.InternalError,
                "授权检查未完成", null, cancellationToken, idempotent: isIdempotentOp);
            return;
        }
        if (writeFailure is not null)
        {
            ServerLog.Warn("rpc", $"写操作被拒绝 op={ProtocolConstants.OpNames.GetValueOrDefault(frame.OpId, $"op#{frame.OpId}")} user={_session?.UserName ?? "本机"} code={ProtocolConstants.ErrorNames.GetValueOrDefault(writeFailure.Code, writeFailure.Code.ToString())} message={writeFailure.Message}");
            await SendErrorAsync(frame.ReqId, writeFailure.Code, writeFailure.Message, writeFailure.Details,
                cancellationToken, idempotent: isIdempotentOp);
            CompleteAudit(frame.OpId, actor, writeDecision, idempotent: isIdempotentOp);
            return;
        }

        if (frame.OpId == ProtocolConstants.OpIds.AuthLogin)
        {
            try
            {
                await HandleAuthLoginAsync(frame, cancellationToken);
                CompleteAudit(frame.OpId, actor, writeDecision);
            }
            catch
            {
                CompleteAudit(frame.OpId, actor, writeDecision, forcedError: "exception");
                throw;
            }
            return;
        }
        if (frame.OpId == ProtocolConstants.OpIds.AuthBootstrap)
        {
            try
            {
                await HandleBootstrapAsync(frame, cancellationToken);
                CompleteAudit(frame.OpId, actor, writeDecision);
            }
            catch
            {
                CompleteAudit(frame.OpId, actor, writeDecision, forcedError: "exception");
                throw;
            }
            return;
        }

        var finalResult = _guard.ApplyCollectionVisibility(actor, frame.OpId, writeResult, out var writeEmpty);
        CompleteAudit(frame.OpId, actor, writeDecision, resultEmpty: writeEmpty, idempotent: isIdempotentOp);
        var writeOpName = ProtocolConstants.OpNames.GetValueOrDefault(frame.OpId, $"op#{frame.OpId}");
        ServerLog.Info("rpc", $"用户 {_session?.UserName ?? "本机"} 执行 {writeOpName} 成功（op={frame.OpId}，耗时={Environment.TickCount64 - requestStarted}ms，目标={request.GetValueOrDefault("id") ?? "-"}）");
        await SendResultAsync(frame.ReqId, finalResult, cancellationToken, idempotent: isIdempotentOp);
    }

    private async Task ReplayCachedAsync(Frame frame, IdempotencyStore.Entry entry, CancellationToken cancellationToken)
    {
        if (entry.StatusCode == 0)
        {
            var cached = entry.ResponseJson is null ? null : JsonValues.Parse(entry.ResponseJson);
            await SendResultAsync(frame.ReqId, cached, cancellationToken);
            return;
        }
        var envelope = entry.ResponseJson is null
            ? null
            : JsonValues.Parse(entry.ResponseJson) as Dictionary<string, object?>;
        await SendErrorAsync(frame.ReqId,
            (ushort)(entry.StatusCode ?? (int)ProtocolConstants.ErrorIds.InternalError),
            envelope?.GetValueOrDefault("message") as string ?? "请求失败",
            envelope?.GetValueOrDefault("details"), cancellationToken);
    }

    private bool TryClaimStreamIdempotency(
        Frame frame,
        Dictionary<string, object?> request,
        string key,
        out string? claimToken,
        out IdempotencyStore.ClaimResult? claimResult,
        out IdempotencyClaimStatus status)
    {
        claimToken = null;
        claimResult = null;
        status = IdempotencyClaimStatus.InFlight;
        if (_session is null) return false;
        var hash = IdempotencyStore.HashRequest(frame.OpId, request);
        var token = Ids.New("claim");
        IdempotencyStore.ClaimResult? claim = null;
        _store.Db.Transaction(() => claim = _idempotency.TryClaim(_session.UserId, key, frame.OpId, hash, token));
        claimResult = claim;
        status = claim?.Status ?? IdempotencyClaimStatus.InFlight;
        if (claim?.Status != IdempotencyClaimStatus.Claimed) return false;
        claimToken = token;
        return true;
    }

    private ActorContext SafeActorForAudit(uint opId, Dictionary<string, object?> request)
    {
        try
        {
            return BuildActorForOp(opId, request);
        }
        catch
        {
            return _guard.BuildAnonymousActor(_peer, false);
        }
    }

    private ActorContext? TryBuildAccountActorForReplay()
    {
        try
        {
            var user = RequireCurrentUser();
            return _guard.BuildAccountActor(user, _peer);
        }
        catch
        {
            return null;
        }
    }

    private ActorContext BuildActorForOp(uint opId, Dictionary<string, object?> request)
    {
        if (opId == ProtocolConstants.OpIds.AuthLogin)
        {
            var method = request.GetValueOrDefault("authMethod") as string ?? "password";
            if (method == "invite")
            {
                var code = request.GetValueOrDefault("authCode") as string ?? string.Empty;
                return _guard.BuildInviteActor(_accounts.PeekInviteRole(code), _peer);
            }
            return _guard.BuildAnonymousActor(_peer, false);
        }
        if (opId == ProtocolConstants.OpIds.AuthBootstrap)
        {
            return _guard.BuildAnonymousActor(_peer, _credentialChannelAllowed && _accounts.IsBootstrapOpen);
        }
        var user = RequireCurrentUser();
        return _guard.BuildAccountActor(user, _peer);
    }

    private bool TryWriteAdmitAudit(Frame frame, ActorContext actor, GuardDecision decision)
    {
        try
        {
            return _guard.WriteAudit(actor, frame.OpId, decision, "admit", "allowed");
        }
        catch (Exception error)
        {
            ServerLog.Error("audit", $"写操作准入审计失败，已拒绝执行：{error.Message}");
            return false;
        }
    }

    private async Task DenyWithAuditAsync(Frame frame, ActorContext actor, GuardDecision decision, CancellationToken cancellationToken)
    {
        try
        {
            _guard.WriteAudit(actor, frame.OpId, decision, "admit", "denied",
                errorCode: ProtocolConstants.ErrorNames.GetValueOrDefault(decision.ErrorCode, "forbidden"),
                check: decision.Check);
        }
        catch
        {
            // 审计不可用时仍拒绝该操作
        }
        ServerLog.Warn("rpc", $"权限拒绝 op={ProtocolConstants.OpNames.GetValueOrDefault(frame.OpId, $"op#{frame.OpId}")} user={_session?.UserName ?? "匿名"} check={decision.Check} code={ProtocolConstants.ErrorNames.GetValueOrDefault(decision.ErrorCode, "forbidden")}");
        await SendErrorAsync(frame.ReqId, decision.ErrorCode, decision.Message, decision.Details, cancellationToken);
    }

    private void CompleteAudit(
        uint opId,
        ActorContext actor,
        GuardDecision? decision,
        bool? resultEmpty = null,
        string? forcedError = null,
        bool idempotent = false)
    {
        _ = idempotent;
        var failed = forcedError is not null || _lastResponseWasError;
        var result = failed ? "failed" : "ok";
        var errorCode = forcedError ?? _lastErrorCode;
        try
        {
            _guard.WriteAudit(actor, opId, decision, "complete", result, errorCode, resultEmpty: resultEmpty);
        }
        catch (Exception error)
        {
            ServerLog.Error("audit", $"操作结果审计写入失败：{error.Message}");
        }
    }

    /// <summary>op → 最低工程访问级别 + 工程 id 来源（来自 ops.yaml opMeta 生成表）；返回 null 表示与工程无关。</summary>
    private static (string Level, string? ProjectId)? ProjectGuardOf(
        uint opId,
        Dictionary<string, object?> payload)
    {
        if (!ProtocolConstants.OpProjectGuards.TryGetValue(opId, out var rule)) return null;
        var level = rule.Access switch
        {
            "owner" => ProjectAccess.Owner,
            "write" => ProjectAccess.Write,
            _ => ProjectAccess.Read
        };
        return (level, ReadProjectField(payload, rule.Field));
    }

    private static string? ReadProjectField(Dictionary<string, object?> payload, string field)
    {
        object? current = payload;
        foreach (var segment in field.Split('.'))
        {
            if (current is not Dictionary<string, object?> map) return null;
            current = map.GetValueOrDefault(segment);
        }
        return current as string;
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
        public long DeclaredSize { get; init; }
        public long MaxBytes { get; init; }
        public ActorContext Actor { get; init; } = null!;
        public GuardDecision Decision { get; init; } = null!;
        public Dictionary<string, object?> InitialPayload { get; init; } = new(StringComparer.Ordinal);
        public uint Epoch { get; init; }
        public string? IdemUser { get; init; }
        public string? IdemKey { get; init; }
        public string? IdemToken { get; init; }
        public string? IdemHash { get; init; }
        public DateTimeOffset StartedAt { get; init; }
        public DateTimeOffset LastActivityAt { get; set; }
        public MemoryStream Buffer { get; } = new();
        public uint NextSeq { get; set; }
        public Timer? IdleTimer { get; set; }
    }

    /// <summary>未完成上传按 streamId 索引，允许同一连接并发多个上传；状态由 _uploadSync 保护。</summary>
    private readonly object _uploadSync = new();
    private readonly Dictionary<uint, UploadSession> _uploads = new();

    private uint NextStreamId() => (uint)Interlocked.Increment(ref _nextStreamId);

    private void RemoveStreamContext(uint streamId)
    {
        _streams.TryRemove(streamId, out _);
    }

    /// <summary>调用方必须持有 _uploadSync：按空闲超时与最长持续时间调度下一次回收。</summary>
    private void ScheduleUploadTimeoutLocked(UploadSession session)
    {
        var now = DateTimeOffset.UtcNow;
        var idleRemaining = session.LastActivityAt.AddMilliseconds(ProtocolConstants.StreamIdleTimeoutMs) - now;
        var maxRemaining = session.StartedAt.AddMilliseconds(ProtocolConstants.StreamMaxDurationMs) - now;
        var due = idleRemaining < maxRemaining ? idleRemaining : maxRemaining;
        if (due < TimeSpan.Zero) due = TimeSpan.Zero;
        if (session.IdleTimer is null)
        {
            session.IdleTimer = new Timer(_ => OnUploadTimeout(session), null, due, Timeout.InfiniteTimeSpan);
        }
        else
        {
            session.IdleTimer.Change(due, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>调用方必须持有 _uploadSync：移除上传会话并释放缓冲、定时器与流上下文。</summary>
    private void RemoveUploadLocked(UploadSession session)
    {
        _uploads.Remove(session.StreamId);
        RemoveStreamContext(session.StreamId);
        var timer = session.IdleTimer;
        session.IdleTimer = null;
        if (timer is not null)
        {
            try { timer.Dispose(); } catch { }
        }
        try { session.Buffer.Dispose(); } catch { }
    }

    private void ReleaseUploadIdempotency(UploadSession session)
    {
        if (session.IdemToken is null || session.IdemKey is null || session.IdemUser is null) return;
        try
        {
            _store.Db.Transaction(() => _idempotency.Release(session.IdemUser, session.IdemKey, session.IdemToken));
        }
        catch
        {
            // 清理阶段忽略幂等占位清理异常
        }
    }

    private void TryWriteUploadAudit(UploadSession session, string result, string? errorCode)
    {
        try
        {
            _guard.WriteAudit(session.Actor, session.OpId, session.Decision, "complete", result, errorCode);
        }
        catch
        {
            // 清理阶段忽略审计异常
        }
    }

    /// <summary>无人继续发送 STREAM 帧时也能按空闲/最长持续时间回收上传会话，避免占住上传通道。</summary>
    private void OnUploadTimeout(UploadSession session)
    {
        var reason = string.Empty;
        lock (_uploadSync)
        {
            if (!_uploads.TryGetValue(session.StreamId, out var current) || !ReferenceEquals(current, session)) return;
            var now = DateTimeOffset.UtcNow;
            var idleExpired = now - session.LastActivityAt > TimeSpan.FromMilliseconds(ProtocolConstants.StreamIdleTimeoutMs);
            var maxExpired = now - session.StartedAt > TimeSpan.FromMilliseconds(ProtocolConstants.StreamMaxDurationMs);
            if (!idleExpired && !maxExpired)
            {
                // 定时器提前触发（时钟精度等）：按剩余时间重新调度
                ScheduleUploadTimeoutLocked(session);
                return;
            }
            reason = maxExpired ? "max_duration" : "idle_timeout";
            RemoveUploadLocked(session);
        }
        ReleaseUploadIdempotency(session);
        TryWriteUploadAudit(session, "aborted", reason);
        ServerLog.Info("net", $"连接 {_connectionId} 上传流超时回收 streamId={session.StreamId} reason={reason}");
    }

    private async Task BeginUploadAsync(
        Frame frame,
        Dictionary<string, object?> payload,
        ActorContext actor,
        GuardDecision decision,
        CancellationToken cancellationToken,
        string? idemKey = null,
        string? idemToken = null,
        string? idemHash = null,
        string? idemUser = null)
    {
        try
        {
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
                var declaredSize = RequireInteger(payload, "size", required: true)
                                   ?? throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, "size 必填");
                if (declaredSize < 0 || declaredSize > Store.MaxAssetBytes)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.AssetTooLarge,
                        "资产超过大小上限",
                        new Dictionary<string, object?>(StringComparer.Ordinal) { ["maxBytes"] = Store.MaxAssetBytes });
                }
                var rawName = payload.GetValueOrDefault("name") as string;
                var now = DateTimeOffset.UtcNow;
                session = new UploadSession
                {
                    ReqId = frame.ReqId,
                    OpId = frame.OpId,
                    StreamId = NextStreamId(),
                    ProjectId = projectId,
                    Name = string.IsNullOrWhiteSpace(rawName) ? "asset" : rawName!.Trim(),
                    Mime = mime,
                    DeclaredSize = declaredSize,
                    MaxBytes = Store.MaxAssetBytes,
                    Actor = actor,
                    Decision = decision,
                    InitialPayload = payload,
                    Epoch = frame.ConnEpoch,
                    IdemUser = idemUser,
                    IdemKey = idemKey,
                    IdemToken = idemToken,
                    IdemHash = idemHash,
                    StartedAt = now,
                    LastActivityAt = now
                };
            }
            else
            {
                // import.upload：整包工程，上限为 MAX_IMPORT_BYTES（64 MiB）；size 强制声明。
                var projectId = RequireString(payload, "projectId");
                var declaredSize = RequireInteger(payload, "size", required: true)
                                   ?? throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, "size 必填");
                if (declaredSize < 0 || declaredSize > ProtocolConstants.MaxImportBytes)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.PayloadTooLarge,
                        "工程包超过大小上限",
                        new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["maxBytes"] = ProtocolConstants.MaxImportBytes
                        });
                }
                var now = DateTimeOffset.UtcNow;
                session = new UploadSession
                {
                    ReqId = frame.ReqId,
                    OpId = frame.OpId,
                    StreamId = NextStreamId(),
                    ProjectId = projectId,
                    Overwrite = payload.GetValueOrDefault("overwrite") is true,
                    DeclaredSize = declaredSize,
                    MaxBytes = ProtocolConstants.MaxImportBytes,
                    Actor = actor,
                    Decision = decision,
                    InitialPayload = payload,
                    Epoch = frame.ConnEpoch,
                    IdemUser = idemUser,
                    IdemKey = idemKey,
                    IdemToken = idemToken,
                    IdemHash = idemHash,
                    StartedAt = now,
                    LastActivityAt = now
                };
            }

            lock (_uploadSync)
            {
                _uploads[session.StreamId] = session;
                _streams[session.StreamId] = new StreamContext
                {
                    StreamId = session.StreamId,
                    OpId = frame.OpId,
                    Actor = actor,
                    Scope = decision.TargetScopes.ToList(),
                    Verified = true,
                    IsUpload = true,
                    ReqId = frame.ReqId,
                    ProjectId = session.ProjectId,
                    ConnEpoch = frame.ConnEpoch,
                    CreatedAt = DateTimeOffset.UtcNow
                };
                ScheduleUploadTimeoutLocked(session);
            }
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
            CompleteAudit(frame.OpId, actor, decision);
            if (idemToken is not null && idemKey is not null && idemUser is not null)
            {
                _store.Db.Transaction(() => _idempotency.Release(idemUser, idemKey, idemToken));
            }
        }
    }

    private async Task HandleStreamFrameAsync(Frame frame, CancellationToken cancellationToken)
    {
        _lastResponseWasError = false;
        _lastErrorCode = null;
        UploadSession? upload = null;
        try
        {
            byte[]? completed = null;
            lock (_uploadSync)
            {
                // 每帧按 streamId 查询上传会话与流上下文表并校验 (op, actor, scope, verified, reqId, projectId, epoch)
                if (frame.StreamId is null ||
                    !_uploads.TryGetValue(frame.StreamId.Value, out var current) ||
                    !_streams.TryGetValue(frame.StreamId.Value, out var streamContext))
                {
                    throw new ProtocolException("非法的 STREAM 帧（上下文不匹配、未校验、换项目或 seq 不连续）");
                }
                upload = current;
                if (!streamContext.Verified ||
                    !streamContext.IsUpload ||
                    streamContext.ReqId != upload.ReqId ||
                    !string.Equals(streamContext.ProjectId, upload.ProjectId, StringComparison.Ordinal) ||
                    streamContext.ConnEpoch != upload.Epoch ||
                    frame.StreamId != upload.StreamId ||
                    frame.Seq != upload.NextSeq ||
                    frame.ReqId != upload.ReqId ||
                    (frame.OpId != 0 && frame.OpId != upload.OpId) ||
                    streamContext.OpId != upload.OpId ||
                    streamContext.Actor.UserId != upload.Actor.UserId ||
                    streamContext.Actor.Kind != upload.Actor.Kind)
                {
                    throw new ProtocolException("非法的 STREAM 帧（上下文不匹配、未校验、换项目或 seq 不连续）");
                }
                var now = DateTimeOffset.UtcNow;
                if (now - upload.LastActivityAt > TimeSpan.FromMilliseconds(ProtocolConstants.StreamIdleTimeoutMs) ||
                    now - upload.StartedAt > TimeSpan.FromMilliseconds(ProtocolConstants.StreamMaxDurationMs))
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.InvalidUpload, "上传流超时");
                }
                upload.LastActivityAt = now;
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
                if (frame.More)
                {
                    ScheduleUploadTimeoutLocked(upload);
                    return;
                }
                completed = upload.Buffer.ToArray();
                RemoveUploadLocked(upload);
            }

            var session = upload!;
            var bytes = completed!;
            if (session.DeclaredSize != bytes.Length)
            {
                throw new RpcException(ProtocolConstants.ErrorIds.InvalidUpload, "声明大小与实际内容不一致");
            }

            object? result = null;
            GuardDecision? finalDecision = null;
            using (RowLockManager.Acquire(_guard.BuildLockKeys(session.Actor, session.OpId, session.InitialPayload)))
            {
                _store.Db.Transaction(() =>
                {
                    finalDecision = _guard.Evaluate(session.Actor, session.OpId, session.InitialPayload);
                    if (!finalDecision.Allowed)
                    {
                        throw new RpcException(finalDecision.ErrorCode, finalDecision.Message, finalDecision.Details);
                    }
                    if (session.OpId == ProtocolConstants.OpIds.ImportUpload)
                    {
                        var imported = ImportPackage(bytes, session.ProjectId, session.Overwrite);
                        var importedId = imported.GetValueOrDefault("id") as string ?? session.ProjectId;
                        if (_session is not null)
                        {
                            _access.AssignOwnerIfUnclaimed(importedId, _session.UserId);
                            _audit.Write(_session.UserId, "project.import", importedId, ip: _peer,
                                details: new Dictionary<string, object?>(StringComparer.Ordinal)
                                {
                                    ["kind"] = session.Overwrite ? "overwrite" : "create"
                                });
                        }
                        result = imported;
                    }
                    else
                    {
                        result = _store.PutAsset(session.ProjectId, session.Name, session.Mime, bytes);
                    }
                    if (session.IdemToken is not null && session.IdemKey is not null && session.IdemUser is not null)
                    {
                        _idempotency.Complete(session.IdemUser, session.IdemKey, session.IdemToken, 0, JsonValues.Stringify(result));
                    }
                });
            }
            CompleteAudit(session.OpId, session.Actor, finalDecision ?? session.Decision);
            await SendResultAsync(session.ReqId, result, cancellationToken);
        }
        catch (RpcException error)
        {
            if (upload is null) throw;
            lock (_uploadSync)
            {
                RemoveUploadLocked(upload);
            }
            if (upload.IdemToken is not null && upload.IdemKey is not null && upload.IdemUser is not null)
            {
                var envelope = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["message"] = error.Message,
                    ["details"] = error.Details
                };
                _store.Db.Transaction(() =>
                    _idempotency.Complete(upload.IdemUser, upload.IdemKey, upload.IdemToken, error.Code, JsonValues.Stringify(envelope)));
            }
            await SendErrorAsync(upload.ReqId, error.Code, error.Message, error.Details, cancellationToken);
            CompleteAudit(upload.OpId, upload.Actor, upload.Decision);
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
        var packageId = project.GetValueOrDefault("id") as string ?? string.Empty;
        if (packageId.Length == 0)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidPackage, "工程数据校验失败：缺少 id");
        }
        // 双 id 一致性：请求 projectId 必须与包内 id 一致，避免 ACL 与落库目标错配
        if (!string.Equals(packageId, projectId, StringComparison.Ordinal))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidPackage,
                "工程包内的 id 与请求的 projectId 不一致");
        }
        var id = packageId;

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
        ActorContext actor,
        GuardDecision decision,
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
            if (bytes.Length > ProtocolConstants.MaxExportBytes)
            {
                throw new RpcException(ProtocolConstants.ErrorIds.PayloadTooLarge, "导出内容超过大小上限",
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["maxBytes"] = ProtocolConstants.MaxExportBytes
                    });
            }
            if (_session is not null) _audit.Write(_session.UserId, "project.export", projectId, format, ip: _peer);
            await SendBinaryAsync(frame, mime, filename, bytes, actor, decision, cancellationToken);
        }
        catch (RpcException error)
        {
            await SendErrorAsync(frame.ReqId, error.Code, error.Message, error.Details, cancellationToken);
        }
    }

    /// <summary>与资产下载相同的 STREAM 序列：先 RES{streamMeta}，再连续分片，末帧 MORE=0；每帧校验流上下文。</summary>
    private async Task SendBinaryAsync(
        Frame frame,
        string mime,
        string filename,
        byte[] bytes,
        ActorContext actor,
        GuardDecision decision,
        CancellationToken cancellationToken)
    {
        var streamId = NextStreamId();
        _streams[streamId] = new StreamContext
        {
            StreamId = streamId,
            OpId = frame.OpId,
            Actor = actor,
            Scope = decision.TargetScopes.ToList(),
            Verified = true,
            IsUpload = false,
            NextSeq = 0,
            CreatedAt = DateTimeOffset.UtcNow
        };
        try
        {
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
                VerifyDownloadFrame(streamId, frame.OpId, actor, seq);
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
                VerifyDownloadFrame(streamId, frame.OpId, actor, 0);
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
        finally
        {
            RemoveStreamContext(streamId);
        }
    }

    private void VerifyDownloadFrame(uint streamId, uint opId, ActorContext actor, uint seq)
    {
        if (!_streams.TryGetValue(streamId, out var context) ||
            !context.Verified || context.IsUpload ||
            context.OpId != opId ||
            context.Actor.UserId != actor.UserId ||
            context.Actor.Kind != actor.Kind ||
            context.NextSeq != seq)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidFrame, "非法或已失效的 STREAM 上下文");
        }
        context.NextSeq++;
    }

    private async Task SendAssetAsync(
        Frame frame,
        Dictionary<string, object?> payload,
        ActorContext actor,
        GuardDecision decision,
        CancellationToken cancellationToken)
    {
        try
        {
            var projectId = RequireString(payload, "projectId");
            var assetId = RequireString(payload, "assetId");
            var (meta, bytes) = _store.ReadAssetFile(projectId, assetId);
            var filename = Store.SafeFileName(meta.GetValueOrDefault("name") as string ?? "asset", "asset");
            var mime = meta.GetValueOrDefault("mime") as string ?? "application/octet-stream";
            await SendBinaryAsync(frame, mime, filename, bytes, actor, decision, cancellationToken);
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
            {
                var trash = payload.GetValueOrDefault("trash") is true;
                var rows = _store.ListProjects(trash);
                var current = RequireCurrentUser();
                _access.Annotate(rows, current.Id);
                // 只返回当前用户有成员权限（access != none）的工程；server_admin 不再看到他人工程
                var visible = rows
                    .Where(row => (row as Dictionary<string, object?>)?.GetValueOrDefault("access") as string is not (null or ProjectAccess.None))
                    .ToList();
                if (!trash) return visible;
                // 回收站只返回可管理的工程（owner）
                return visible
                    .Where(row => (row as Dictionary<string, object?>)?.GetValueOrDefault("access") as string == ProjectAccess.Owner)
                    .ToList();
            }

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
                var created = _store.CreateProject(name, description);
                var current = RequireCurrentUser();
                var createdId = (created as Dictionary<string, object?>)?.GetValueOrDefault("id") as string;
                if (!string.IsNullOrEmpty(createdId))
                {
                    _access.AssignOwner(createdId!, current.Id);
                    _audit.Write(current.Id, "project.create", createdId, name, ip: _peer);
                }
                return created;
            }

            case ProtocolConstants.OpIds.ProjectsGet:
            {
                var id = RequireString(payload, "id");
                var current = RequireCurrentUser();
                var isAdmin = current.Role == Roles.ServerAdminKey;
                var access = _access.Ensure(id, current.Id, ProjectAccess.Read, isAdmin);
                var project = _store.GetProject(id, OptionalString(payload, "contentMode"));
                if (project is Dictionary<string, object?> map) map["access"] = access;
                return project;
            }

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
                if (_session is not null)
                {
                    _audit.Write(_session.UserId, "project.delete", id, projectName, ip: _peer,
                        details: new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["kind"] = payload.GetValueOrDefault("purge") is true ? "purge" : "trash"
                        });
                }
                return null;
            }

            case ProtocolConstants.OpIds.ProjectsRestore:
            {
                var id = RequireString(payload, "id");
                _store.RestoreProject(id);
                if (_session is not null) _audit.Write(_session.UserId, "project.restore", id, ip: _peer);
                return null;
            }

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
                return _admin.RestoreBackup(id, _session?.UserId);
            }

            case ProtocolConstants.OpIds.MaintenanceReport:
            {
                var projectId = OptionalString(payload, "projectId");
                var current = RequireCurrentUser();
                return new MaintenanceService(_store).Report(
                    string.IsNullOrWhiteSpace(projectId) ? null : projectId,
                    id => _access.Resolve(id, current.Id) != ProjectAccess.None);
            }

            case ProtocolConstants.OpIds.MaintenanceRepair:
            {
                var projectId = RequireString(payload, "projectId");
                var safeOnly = payload.GetValueOrDefault("safeOnly") is bool flag ? flag : true;
                var repaired = new MaintenanceService(_store).Repair(projectId, safeOnly);
                if (_session is not null)
                {
                    _audit.Write(_session.UserId, "maintenance.repair", projectId, ip: _peer,
                        details: new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["kind"] = safeOnly ? "safe" : "all"
                        });
                }
                return repaired;
            }

            case ProtocolConstants.OpIds.AdminLogsList:
                return ServerLog.Query(
                    AdminService.OptionalInt(payload, "limit"),
                    AdminService.OptionalString(payload, "level"),
                    AdminService.OptionalString(payload, "source"),
                    AdminService.OptionalString(payload, "text"),
                    OptionalLong(payload, "afterSeq"),
                    OptionalLong(payload, "beforeSeq"));

            case ProtocolConstants.OpIds.AdminStatus:
                return _admin.Status();

            case ProtocolConstants.OpIds.AdminUsersList:
                return _admin.ListUsers();

            case ProtocolConstants.OpIds.AdminUsersCreate:
                return _admin.CreateUser(
                    AdminService.RequireString(payload, "name"),
                    AdminService.OptionalString(payload, "displayName"),
                    AdminService.OptionalString(payload, "password"),
                    AdminService.OptionalString(payload, "role"),
                    _session?.UserId);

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
                    AdminService.OptionalStringList(payload, "permissions") ?? new List<string>(),
                    _session?.UserId);

            case ProtocolConstants.OpIds.AdminRolesUpdate:
                return _admin.UpdateRole(
                    RequireString(payload, "key"),
                    AdminService.OptionalString(payload, "name"),
                    AdminService.OptionalString(payload, "description"),
                    AdminService.OptionalStringList(payload, "permissions"),
                    _session?.UserId);

            case ProtocolConstants.OpIds.AdminRolesDelete:
                _admin.DeleteRole(RequireString(payload, "key"), _session?.UserId);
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
                _admin.RevokeSession(RequireString(payload, "id"), _session?.UserId);
                return null;

            case ProtocolConstants.OpIds.AdminDevicesList:
                return _admin.ListDevices();

            case ProtocolConstants.OpIds.AdminDevicesRevoke:
                _admin.RevokeDevice(RequireString(payload, "id"), _session?.UserId);
                return null;

            case ProtocolConstants.OpIds.AdminAuditList:
                return _admin.ListAudit(
                    AdminService.OptionalInt(payload, "limit"),
                    OptionalString(payload, "before"),
                    OptionalString(payload, "projectId"),
                    OptionalString(payload, "userId"),
                    OptionalString(payload, "action"),
                    OptionalString(payload, "result"));

            // ------------------------------------------------- 工程成员与工程日志
            case ProtocolConstants.OpIds.ProjectsMembersList:
                return _admin.ListProjectMembers(RequireString(payload, "id"));

            case ProtocolConstants.OpIds.ProjectsMembersCandidates:
                return _admin.ListProjectCandidates(RequireString(payload, "id"));

            case ProtocolConstants.OpIds.ProjectsMembersSet:
                return _admin.SetProjectMember(
                    RequireString(payload, "id"),
                    RequireString(payload, "userId"),
                    RequireString(payload, "access"),
                    _session?.UserId);

            case ProtocolConstants.OpIds.ProjectsMembersRemove:
                return _admin.RemoveProjectMember(
                    RequireString(payload, "id"),
                    RequireString(payload, "userId"),
                    _session?.UserId);

            case ProtocolConstants.OpIds.ProjectsAuditList:
                return _admin.ListAudit(
                    AdminService.OptionalInt(payload, "limit"),
                    OptionalString(payload, "before"),
                    RequireString(payload, "id"),
                    OptionalString(payload, "userId"),
                    OptionalString(payload, "action"),
                    OptionalString(payload, "result"));

            case ProtocolConstants.OpIds.ContentShell:
                return _store.GetContentShell(RequireString(payload, "id"));

            case ProtocolConstants.OpIds.ContentList:
            {
                var id = RequireString(payload, "id");
                var query = payload.GetValueOrDefault("query") as Dictionary<string, object?> ?? payload;
                return _store.ListArticles(id, query);
            }

            case ProtocolConstants.OpIds.ContentGet:
                return _store.GetArticle(
                    RequireString(payload, "id"),
                    RequireString(payload, "kind"),
                    RequireString(payload, "targetId"));

            case ProtocolConstants.OpIds.ContentCommit:
            {
                var id = RequireString(payload, "id");
                var batch = payload.GetValueOrDefault("batch") as Dictionary<string, object?> ?? payload;
                return _store.CommitContent(id, batch);
            }

            case ProtocolConstants.OpIds.ContentSearch:
            {
                var id = RequireString(payload, "id");
                var query = payload.GetValueOrDefault("query") as Dictionary<string, object?> ?? payload;
                return _store.SearchArticles(id, query);
            }

            case ProtocolConstants.OpIds.ContentLocate:
                return _store.LocateArticle(
                    RequireString(payload, "id"),
                    RequireString(payload, "kind"),
                    RequireString(payload, "targetId"));

            case ProtocolConstants.OpIds.ContentBacklinks:
            {
                var id = RequireString(payload, "id");
                var target = payload.GetValueOrDefault("target") as Dictionary<string, object?> ?? payload;
                return _store.Backlinks(id, target);
            }

            case ProtocolConstants.OpIds.ContentChartTemplates:
                return _store.ListChartTemplates(RequireString(payload, "id"));

            case ProtocolConstants.OpIds.ContentCharts:
            {
                var id = RequireString(payload, "id");
                var query = payload.GetValueOrDefault("query") as Dictionary<string, object?> ?? payload;
                return _store.ListCharts(id, query);
            }

            case ProtocolConstants.OpIds.AdminInvitesList:
                return _admin.ListInvites();

            case ProtocolConstants.OpIds.AdminInvitesCreate:
                return _admin.CreateInvite(
                    RequireString(payload, "role"),
                    AdminService.OptionalInt(payload, "ttlHours"),
                    _session?.UserId);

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

    private static long? OptionalLong(Dictionary<string, object?> payload, string field)
    {
        if (!payload.TryGetValue(field, out var raw) || raw is null) return null;
        return raw switch
        {
            long value => value,
            int value => value,
            double value when value == Math.Floor(value) => (long)value,
            string text when long.TryParse(text, out var parsed) => parsed,
            _ => null
        };
    }

    private Task SendResultAsync(uint reqId, object? payload, CancellationToken cancellationToken, bool idempotent = false)
    {
        _lastResponseWasError = false;
        _lastErrorCode = null;
        return SendAsync(new Frame
        {
            Type = ProtocolConstants.FrameTypes.Res,
            ConnEpoch = _connEpoch,
            ReqId = reqId,
            Idempotent = idempotent,
            Payload = Cbor.EncodeStrings(payload)
        }, cancellationToken);
    }

    private Task SendErrorAsync(
        uint reqId,
        ushort statusCode,
        string message,
        object? details,
        CancellationToken cancellationToken,
        bool idempotent = false)
    {
        var name = ProtocolConstants.ErrorNames.TryGetValue(statusCode, out var value) ? value : "internal_error";
        _lastResponseWasError = true;
        _lastErrorCode = name;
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
            Idempotent = idempotent,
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
            ServerLog.Debug(
                "rpc",
                $"→ 出站帧 type={frame.Type} op={frame.OpId} req={frame.ReqId} corr={frame.CorrId} bytes={frame.Payload.Length} conn={_connectionId} peer={_peer}");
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
