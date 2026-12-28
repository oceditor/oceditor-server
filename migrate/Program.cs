namespace OcEditor.Server;

/// <summary>
/// 独立升级迁移程序：把旧版（在 v0.3.0 / v0.3.1 中创建）及半迁移状态的数据目录安全迁移到当前版本（v0.3.3，数据格式 v9）。
/// 与服务端启动时自动执行的迁移共用同一引擎（SchemaMigrator）。
/// </summary>
internal static class Program
{
    private const string ToolVersion = "0.3.3";

    private const string Usage = """
        oceditor-migrate (C#) 0.3.3  —— OCEditor 数据目录升级迁移程序
        将旧版数据目录（在 v0.3.0 / v0.3.1 中创建，数据格式 v3/v4/v5/v8）迁移到 v0.3.3（数据格式 v9）。

        用法：
          oceditor-migrate [--data-dir <path>] [--dry-run] [--no-backup] [--backup-dir <path>]

        选项：
          --data-dir <path>    数据目录（默认 %LOCALAPPDATA%\OCEditor\server-data）
          --dry-run            只检查并报告待办事项，不备份、不写入、不修改数据库
          --no-backup          跳过迁移前一致性备份（默认会在 <data-dir>\migrations 下备份）
          --backup-dir <path>  自定义备份根目录（默认 <data-dir>\migrations）
          --help, -h           显示本帮助

        行为：
          1) 预检数据格式版本、锁占用与写权限；旧版服务端仍在占用数据库时会拒绝并提示先停止；
          2) 默认把 oceditor.db / audit.db / auth-epoch 一致性备份到 <data-dir>\migrations\pre-0.3.1-<时间戳>；
          3) 业务库在单个事务内补表/补列/补索引、回填 auth_epoch=0 令牌、写入内置权限角色、
             迁移工程所有权与设备去重，最后写入 user_version = 9；失败整体回滚；
          4) 建立/补齐独立审计库 audit.db 并迁移旧业务库 audit_log 历史行；
          5) 迁移后执行完整性校验与结构校验。

        退出码：
          0  成功（已是最新 / 无需迁移 / 迁移完成 / dry-run 正常）
          2  参数错误
          3  数据目录或数据库不可用、不可写或被其他进程占用
          4  不支持的数据格式版本（高于 v9）或不是有效的 SQLite 数据库文件
          5  完整性或迁移后校验失败
          6  迁移执行失败（业务库已回滚）
        """;

    public static int Main(string[] args)
    {
        string? dataDir = null;
        string? backupDir = null;
        var dryRun = false;
        var noBackup = false;

        for (var index = 0; index < args.Length; index++)
        {
            var current = args[index];
            switch (current)
            {
                case "--help":
                case "-h":
                    Console.WriteLine(Usage);
                    return MigrationExitCodes.Ok;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--no-backup":
                    noBackup = true;
                    break;
                case "--data-dir":
                    if (index + 1 >= args.Length)
                    {
                        Console.Error.WriteLine("参数错误：--data-dir 缺少参数");
                        return MigrationExitCodes.BadArguments;
                    }
                    dataDir = args[++index];
                    break;
                case "--backup-dir":
                    if (index + 1 >= args.Length)
                    {
                        Console.Error.WriteLine("参数错误：--backup-dir 缺少参数");
                        return MigrationExitCodes.BadArguments;
                    }
                    backupDir = args[++index];
                    break;
                default:
                    Console.Error.WriteLine($"参数错误：未知参数 {current}（使用 --help 查看用法）");
                    return MigrationExitCodes.BadArguments;
            }
        }

        dataDir ??= DefaultDataDir();
        var options = new MigrationOptions
        {
            DryRun = dryRun,
            CreateBackup = !noBackup,
            BackupRoot = backupDir,
            Log = Console.WriteLine,
            BusyTimeoutMs = 10000
        };

        var result = SchemaMigrator.Run(dataDir, options);
        if (!result.Ok)
        {
            Console.Error.WriteLine($"[migrate] {result.Message}");
            if (result.BackupDir is not null)
            {
                Console.Error.WriteLine($"[migrate] 迁移前备份：{result.BackupDir}");
            }
            Console.Error.WriteLine($"[migrate] 建议：{Hint(result.ExitCode)}");
            return result.ExitCode;
        }

        switch (result.Status)
        {
            case MigrationStatus.Fresh:
            case MigrationStatus.UpToDate:
                Console.WriteLine($"[migrate] {result.Message}");
                break;
            case MigrationStatus.Migrated:
                Console.WriteLine("[migrate] 迁移完成");
                break;
            case MigrationStatus.DryRunNeeded:
                break;
        }
        return MigrationExitCodes.Ok;
    }

    private static string Hint(int exitCode) => exitCode switch
    {
        MigrationExitCodes.Unavailable =>
            "请先停止占用数据目录的旧版 OCEditor 服务端/进程，并检查数据目录与数据库文件是否可读写。",
        MigrationExitCodes.UnsupportedVersion =>
            "请使用与该数据目录对应的服务端版本；如文件损坏，请从 backups/ 或迁移备份目录还原。",
        MigrationExitCodes.VerificationFailed =>
            "不要继续启动服务端；可从输出中列出的迁移前备份目录恢复 oceditor.db 后重试或人工排查。",
        MigrationExitCodes.Failed =>
            "业务库已回滚到迁移前状态，请根据上方错误信息处理（如磁盘空间/权限）后重新运行。",
        _ => "请检查命令参数后重试。"
    };

    private static string DefaultDataDir()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local))
        {
            local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        }
        return Path.Combine(local, "OCEditor", "server-data");
    }
}
