using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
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
    public string? Token { get; private init; }
    public string? ServeWebui { get; private init; }
    public bool ShowHelp { get; private init; }
    public bool BackupEnabled { get; private init; } = true;
    public string? BackupDir { get; private init; }
    public double BackupIntervalHours { get; private init; } = 24;
    public int BackupRetain { get; private init; } = 7;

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
          --token <secret>     连接令牌；非回环 host 必填
          --serve-webui <dir>  托管 webui 静态站点（SPA 回退）
          --no-backup          关闭定时备份
          --backup-dir <path>  备份目录（默认 <data-dir>/backups）
          --backup-interval-hours <n>  定时备份间隔小时（默认 24，正数）
          --backup-retain <n>  自动备份保留份数（默认 7，正整数）
          --help               显示帮助
        """;

    public static ServerConfig Parse(string[] args)
    {
        var host = "127.0.0.1";
        var port = 4318;
        var dataDir = DefaultDataDir();
        string? token = null;
        string? serveWebui = null;
        var help = false;
        var backupEnabled = true;
        string? backupDir = null;
        var backupIntervalHours = 24d;
        var backupRetain = 7;

        for (var index = 0; index < args.Length; index++)
        {
            var current = args[index];
            string Next() => index + 1 < args.Length ? args[++index] : throw new ArgumentException($"{current} 缺少参数");
            switch (current)
            {
                case "--host": host = Next(); break;
                case "--port": port = int.Parse(Next()); break;
                case "--data-dir": dataDir = Next(); break;
                case "--token": token = Next(); break;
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
                default: throw new ArgumentException($"未知参数：{current}");
            }
        }

        if (port is < 0 or > 65535) throw new ArgumentException("端口必须在 0..65535");
        if (serveWebui is not null && !File.Exists(Path.Combine(serveWebui, "index.html")))
        {
            throw new ArgumentException("--serve-webui 目录缺少 index.html");
        }
        var loopback = host is "127.0.0.1" or "localhost" or "::1";
        if (!loopback && string.IsNullOrEmpty(token)) throw new ArgumentException("非回环 host 必须提供 --token");

        return new ServerConfig
        {
            Host = host,
            Port = port,
            DataDir = Path.GetFullPath(dataDir),
            Token = token,
            ServeWebui = serveWebui is null ? null : Path.GetFullPath(serveWebui),
            ShowHelp = help,
            BackupEnabled = backupEnabled,
            BackupDir = backupDir is null ? null : Path.GetFullPath(backupDir),
            BackupIntervalHours = backupIntervalHours,
            BackupRetain = backupRetain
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

        using var store = new Store(config.DataDir);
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
            options.Listen(address, config.Port);
            options.Limits.MaxRequestBodySize = null;
        });

        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

        var startedAt = DateTimeOffset.UtcNow;
        var epochBase = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);

        app.Map("/ws/v2", context => RpcEndpoint.Handle(context, store, backups, config, startedAt, epochBase));

        if (config.ServeWebui is not null)
        {
            app.UseDefaultFiles();
            app.UseStaticFiles();
            app.MapFallbackToFile("index.html");
        }

        await app.StartAsync();
        var boundPort = ResolvePort(app, config.Port);
        var ready = new Dictionary<string, object?>
        {
            ["port"] = boundPort,
            ["token"] = config.Token,
            ["dataDir"] = config.DataDir,
            ["version"] = ServerConfig.Version,
            ["wsPath"] = ProtocolConstants.WsPathV2
        };
        Console.WriteLine($"OCEDITOR_READY {JsonSerializer.Serialize(ready)}");
        Console.Out.Flush();

        backups.Schedule();
        await app.WaitForShutdownAsync();
        return 0;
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
        BackupManager backups,
        ServerConfig config,
        DateTimeOffset startedAt,
        uint epochBase)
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
        var session = new Session(socket, store, backups, config, startedAt, epochBase);
        await session.RunAsync(context.RequestAborted);
    }
}

internal sealed class Session
{
    private const int MaxMessageBytes = 1024 * 1024;
    /// <summary>PBKDF2 迭代次数：登录一次算一次，够用又不至于让重连卡顿。</summary>
    private const int AuthIterations = 120000;
    private const int AuthSaltBytes = 32;
    private const int AuthProofBytes = 32;
    /// <summary>挑战模式名，与客户端 transportSecurity 中的白名单一致。</summary>
    private const string AuthMode = "pbkdf2-sha256";
    private readonly WebSocket _socket;
    private readonly Store _store;
    private readonly BackupManager _backups;
    private readonly ServerConfig _config;
    private readonly DateTimeOffset _startedAt;
    private readonly uint _connEpoch;
    /// <summary>每条连接独立的盐；token 为空时不生成。</summary>
    private readonly byte[]? _authSalt;
    private bool _authenticated;

    public Session(
        WebSocket socket,
        Store store,
        BackupManager backups,
        ServerConfig config,
        DateTimeOffset startedAt,
        uint epochBase)
    {
        _socket = socket;
        _store = store;
        _backups = backups;
        _config = config;
        _startedAt = startedAt;
        _connEpoch = epochBase + (uint)RandomNumberGenerator.GetInt32(1, 1000);
        _authSalt = string.IsNullOrEmpty(config.Token)
            ? null
            : RandomNumberGenerator.GetBytes(AuthSaltBytes);
    }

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
                if (_authenticated) throw new ProtocolException("重复 HELLO");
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
                // 未认证时只放行 auth.proof，其他 op 一律按未认证处理
                if (!_authenticated && frame.OpId != ProtocolConstants.OpIds.AuthProof)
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

        var expectedToken = _config.Token;
        var tokenConfigured = !string.IsNullOrEmpty(expectedToken);
        if (tokenConfigured)
        {
            // 旧客户端仍可能在 HELLO 里带 token：这是兼容路径，命中即认证通过。
            // 新客户端不带 token，等信息在 HELLO_ACK.auth 里下发后再用 auth.proof 认证。
            var provided = hello.TryGetValue("token", out var value) ? value as string ?? string.Empty : string.Empty;
            if (provided.Length > 0)
            {
                if (!ConstantTimeEquals(provided, expectedToken!))
                {
                    await CloseAsync(ProtocolConstants.CloseCodes.Unauthorized, "token 无效");
                    throw new ProtocolException("token 无效", "unauthorized");
                }
                _authenticated = true;
            }
        }
        else
        {
            _authenticated = true;
        }

        var server = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["version"] = ServerConfig.Version,
            ["apiVersion"] = ServerConfig.ApiVersion,
            ["dataDir"] = _config.DataDir,
            ["uptime"] = (long)(DateTimeOffset.UtcNow - _startedAt).TotalSeconds,
            ["formats"] = new List<object?> { "oce", "json", "md", "html" },
            ["maxAssetBytes"] = ProtocolConstants.MaxAssetBytes,
            ["wsPath"] = ProtocolConstants.WsPathV2
        };

        var ack = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["version"] = ProtocolConstants.Major,
            ["encoding"] = ProtocolConstants.Encodings.Cbor,
            ["compAlg"] = ProtocolConstants.CompressionAlgorithms.None,
            ["compThreshold"] = ProtocolConstants.CompressionDefaultThreshold,
            ["compMinRatio"] = ProtocolConstants.CompressionDefaultMinRatio,
            ["schemaHash"] = DatabaseSchema.Version.ToString(),
            ["server"] = server,
            ["modOps"] = new List<object?>(),
            ["caps"] = 0,
            ["auth"] = tokenConfigured
                ? new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["mode"] = AuthMode,
                    ["salt"] = Convert.ToBase64String(_authSalt!),
                    ["iterations"] = (long)AuthIterations,
                    ["digest"] = "sha256",
                    ["required"] = !_authenticated
                }
                : new Dictionary<string, object?>(StringComparer.Ordinal) { ["required"] = false }
        };

        await SendAsync(new Frame
        {
            Type = ProtocolConstants.FrameTypes.HelloAck,
            ConnEpoch = _connEpoch,
            Payload = Cbor.EncodeStrings(ack)
        }, cancellationToken);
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
    /// 校验 auth.proof：客户端用本连接下发的盐 + PBKDF2 口令派生值，
    /// 服务端按同一参数重算并常量时间比较。口令本身从不上线路。
    /// </summary>
    private async Task HandleAuthProofAsync(Frame frame, CancellationToken cancellationToken)
    {
        var request = JsonValues.Normalize(Cbor.Decode(frame.Payload)) as Dictionary<string, object?>
                      ?? new Dictionary<string, object?>(StringComparer.Ordinal);

        if (string.IsNullOrEmpty(_config.Token))
        {
            _authenticated = true;
            await SendResultAsync(frame.ReqId, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ok"] = true,
                ["required"] = false
            }, cancellationToken);
            return;
        }

        var mode = request.GetValueOrDefault("authMode") as string ?? AuthMode;
        var proof = request.GetValueOrDefault("authProof") as string ?? string.Empty;
        if (mode != AuthMode || proof.Length != 64)
        {
            await SendErrorAsync(frame.ReqId, ProtocolConstants.ErrorIds.InvalidRequest,
                $"鉴权证明格式非法：mode={mode}", null, cancellationToken);
            return;
        }

        var expected = DeriveProof(_config.Token!, _authSalt!, AuthIterations);
        if (!ConstantTimeEquals(proof.ToLowerInvariant(), expected))
        {
            await CloseAsync(ProtocolConstants.CloseCodes.Unauthorized, "token 无效");
            throw new ProtocolException("token 无效", "unauthorized");
        }

        _authenticated = true;
        await SendResultAsync(frame.ReqId, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["ok"] = true,
            ["required"] = true
        }, cancellationToken);
    }

    private static string DeriveProof(string token, byte[] salt, int iterations)
    {
        var derived = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(token),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            AuthProofBytes);
        return Convert.ToHexString(derived).ToLowerInvariant();
    }

    private async Task HandleRequestAsync(Frame frame, CancellationToken cancellationToken)
    {
        var request = JsonValues.Normalize(Cbor.Decode(frame.Payload)) as Dictionary<string, object?>
                      ?? new Dictionary<string, object?>(StringComparer.Ordinal);

        if (frame.OpId == ProtocolConstants.OpIds.AuthProof)
        {
            await HandleAuthProofAsync(frame, cancellationToken);
            return;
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

    private Task SendAsync(Frame frame, CancellationToken cancellationToken)
        => _socket.SendAsync(FrameCodec.Encode(frame), WebSocketMessageType.Binary, true, cancellationToken);

    private async Task CloseAsync(ushort code, string reason)
    {
        // .NET 的 WebSocketCloseStatus 不允许自定义关闭码，因此先发 BYE 帧携带合同码，
        // 再用 1008 关闭；客户端应以 BYE.closeCode 为准。
        var name = code switch
        {
            4401 => "unauthorized",
            4403 => "forbidden_origin",
            4408 => "idle_timeout",
            4400 => "protocol_error",
            4409 => "server_shutdown",
            _ => "server_shutdown"
        };
        if (_socket.State is WebSocketState.Open)
        {
            try
            {
                await SendAsync(new Frame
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

    private static bool ConstantTimeEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length &&
               CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }
}
