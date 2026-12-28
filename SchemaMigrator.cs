using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace OcEditor.Server;

/// <summary>迁移程序的退出码约定（服务端启动自动迁移与独立 oceditor-migrate 共用）。</summary>
public static class MigrationExitCodes
{
    public const int Ok = 0;
    public const int BadArguments = 2;
    public const int Unavailable = 3;
    public const int UnsupportedVersion = 4;
    public const int VerificationFailed = 5;
    public const int Failed = 6;
}

public sealed class MigrationOptions
{
    /// <summary>只检查并报告，不写任何数据库/文件。</summary>
    public bool DryRun { get; init; }
    /// <summary>迁移前是否生成一致性备份（服务端自动迁移始终开启）。</summary>
    public bool CreateBackup { get; init; } = true;
    /// <summary>备份根目录，默认 &lt;dataDir&gt;/migrations。</summary>
    public string? BackupRoot { get; init; }
    /// <summary>进度/结果日志输出；null 表示静默。</summary>
    public Action<string>? Log { get; init; }
    /// <summary>占用数据库时的等待毫秒数。</summary>
    public int BusyTimeoutMs { get; init; } = 5000;

    public static MigrationOptions ForServerStartup(Action<string>? log = null) => new()
    {
        DryRun = false,
        CreateBackup = true,
        Log = log,
        BusyTimeoutMs = 10000
    };
}

public enum MigrationStatus
{
    Fresh,
    UpToDate,
    Migrated,
    DryRunNeeded,
    Failed
}

public sealed class MigrationResult
{
    public MigrationStatus Status { get; init; }
    public int ExitCode { get; init; }
    public string Message { get; init; } = string.Empty;
    public int FromVersion { get; init; }
    public string? BackupDir { get; init; }
    public IReadOnlyList<string> Actions { get; init; } = Array.Empty<string>();
    public bool Ok => Status != MigrationStatus.Failed;
}

/// <summary>
/// 旧版数据目录（在 v0.3.0 / v0.3.1 中创建）升级到当前版本（v0.3.3，数据格式 v9）的迁移引擎：
/// 预检（版本/结构差集/占用/可写）→ 一致性备份 → 业务库单事务迁移 → 独立审计库迁移 → 完整性校验。
/// 全程幂等：对半迁移库按“目标结构差集 + 数据规则”修复，不依赖 user_version 单调推进。
/// </summary>
public static class SchemaMigrator
{
    private const string DatabaseFileName = "oceditor.db";
    private const string AuditFileName = "audit.db";
    private const string AuthEpochFileName = "auth-epoch";
    private const string LegacyAuditTable = "audit_log";
    private const string AclMigratedKey = "acl.migrated";
    private const string DevicesDedupedKey = "devices.deduped";

    public static MigrationResult Run(string dataDir, MigrationOptions? options = null)
    {
        options ??= new MigrationOptions();
        var log = options.Log ?? (_ => { });
        string? backupDir = null;
        int fromVersion = -1;
        try
        {
            if (string.IsNullOrWhiteSpace(dataDir))
            {
                return Failure(MigrationExitCodes.BadArguments, "数据目录不能为空");
            }
            var fullDir = Path.GetFullPath(dataDir);
            var dbPath = Path.Combine(fullDir, DatabaseFileName);
            if (!Directory.Exists(fullDir) || !File.Exists(dbPath))
            {
                return new MigrationResult
                {
                    Status = MigrationStatus.Fresh,
                    ExitCode = MigrationExitCodes.Ok,
                    Message = "数据目录尚无 oceditor.db，无需迁移",
                    FromVersion = 0
                };
            }

            var inspection = Inspect(fullDir, dbPath);
            fromVersion = inspection.Version;
            if (inspection.Fatal is not null)
            {
                return Failure(inspection.FatalCode, inspection.Fatal, fromVersion);
            }
            if (inspection.Fresh)
            {
                return new MigrationResult
                {
                    Status = MigrationStatus.Fresh,
                    ExitCode = MigrationExitCodes.Ok,
                    Message = "oceditor.db 为空白数据库文件，无需迁移（服务端将按目标结构新建）",
                    FromVersion = 0
                };
            }

            if (!inspection.NeedsMigration)
            {
                return new MigrationResult
                {
                    Status = MigrationStatus.UpToDate,
                    ExitCode = MigrationExitCodes.Ok,
                    Message = $"数据结构已是目标版本 {SchemaVersions.Describe(DatabaseSchema.Version)}，无需迁移",
                    FromVersion = fromVersion
                };
            }

            var actions = DescribePending(inspection);
            if (options.DryRun)
            {
                log($"[migrate] 检测到待迁移的数据目录（源数据格式：{SchemaVersions.Describe(fromVersion)}）：");
                foreach (var action in actions) log($"[migrate]   待办：{action}");
                log("[migrate] 以上为 --dry-run 结果，未写入任何文件");
                return new MigrationResult
                {
                    Status = MigrationStatus.DryRunNeeded,
                    ExitCode = MigrationExitCodes.Ok,
                    Message = "检测到需要迁移，尚未执行",
                    FromVersion = fromVersion,
                    Actions = actions
                };
            }

            log($"[migrate] 检测到旧版数据目录（源数据格式：{SchemaVersions.Describe(fromVersion)}），开始升级到 {SchemaVersions.Describe(DatabaseSchema.Version)}…");

            // 进程级迁移锁，避免两个迁移/服务端进程同时升级同一目录。
            using var migrationLock = AcquireProcessLock(fullDir);

            // 占用探测：旧 0.3.0 服务端仍在运行时尽早给出可操作提示。
            ProbeDatabaseAvailable(dbPath, options.BusyTimeoutMs, "业务数据库 oceditor.db");
            var auditPath = Path.Combine(fullDir, AuditFileName);
            if (File.Exists(auditPath) && inspection.AuditDb != AuditState.Corrupt)
            {
                ProbeDatabaseAvailable(auditPath, options.BusyTimeoutMs, "审计数据库 audit.db");
            }

            if (options.CreateBackup)
            {
                backupDir = CreateBackup(fullDir, dbPath, inspection, options);
            }

            var summary = MigrateBusiness(fullDir, dbPath, inspection, options);
            var auditSummary = MigrateAudit(fullDir, dbPath, inspection, backupDir, options);

            actions.AddRange(summary);
            actions.AddRange(auditSummary);
            var integrity = VerifyAfterMigration(fullDir, dbPath);
            if (integrity is not null)
            {
                return Failure(MigrationExitCodes.VerificationFailed,
                    $"{integrity}；迁移前备份保留在：{backupDir ?? "（未启用备份）"}", fromVersion, backupDir, actions);
            }

            if (backupDir is not null) log($"[migrate] 迁移前备份已保存：{backupDir}");
            foreach (var line in actions) log($"[migrate] {line}");
            log($"[migrate] 已升级到 {SchemaVersions.Describe(DatabaseSchema.Version)}，完整性校验通过");

            return new MigrationResult
            {
                Status = MigrationStatus.Migrated,
                ExitCode = MigrationExitCodes.Ok,
                Message = "迁移完成",
                FromVersion = fromVersion,
                BackupDir = backupDir,
                Actions = actions
            };
        }
        catch (MigrationException error)
        {
            return Failure(error.Code, error.Message, fromVersion, backupDir);
        }
        catch (SqliteException error) when (IsBusy(error))
        {
            return Failure(MigrationExitCodes.Unavailable,
                $"数据库被其他进程占用（可能旧版 OCEditor 服务端仍在运行），请先停止旧服务后重试：{error.Message}",
                fromVersion, backupDir);
        }
        catch (SqliteException error) when (IsUnavailable(error))
        {
            return Failure(MigrationExitCodes.Unavailable, $"数据库无法打开或写入：{error.Message}", fromVersion, backupDir);
        }
        catch (Exception error)
        {
            return Failure(MigrationExitCodes.Failed, $"迁移失败并已回滚：{error.Message}", fromVersion, backupDir);
        }
    }

    private static MigrationResult Failure(int code, string message, int fromVersion = -1, string? backupDir = null,
        IReadOnlyList<string>? actions = null) => new()
    {
        Status = MigrationStatus.Failed,
        ExitCode = code,
        Message = message,
        FromVersion = fromVersion,
        BackupDir = backupDir,
        Actions = actions ?? Array.Empty<string>()
    };

    private static bool IsBusy(SqliteException error) => error.SqliteErrorCode is 5 or 6;

    private static bool IsUnavailable(SqliteException error) =>
        error.SqliteErrorCode is 3 or 7 or 8 or 10 or 11 or 12 or 13 or 14 or 18 or 26;

    private sealed class MigrationException : Exception
    {
        public int Code { get; }

        public MigrationException(int code, string message) : base(message) => Code = code;
    }

    private enum AuditState
    {
        Healthy,
        Missing,
        NeedsSchema,
        Corrupt
    }

    private sealed class Inspection
    {
        public bool Fresh { get; set; }
        public int Version { get; set; }
        public string? Fatal { get; set; }
        public int FatalCode { get; set; }
        public List<string> MissingTables { get; } = new();
        public List<(string Table, ColumnSpec Column)> MissingColumns { get; } = new();
        public List<string> MissingIndexes { get; } = new();
        public int ZeroEpochTokens { get; set; }
        public long LegacyAuditRows { get; set; }
        public bool AclMigrated { get; set; }
        public bool DevicesDeduped { get; set; }
        public bool AuthEpochValid { get; set; }
        public int UserCount { get; set; }
        public int UnownedProjects { get; set; }
        public AuditState AuditDb { get; set; }
        public long AuditDbRows { get; set; }

        /// <summary>旧库尚无任何账号：工程归属迁移需等到启动引导创建管理员后由服务端完成，不视为未迁移。</summary>
        public bool OwnerMigrationDeferred => !AclMigrated && UserCount == 0 && UnownedProjects > 0;

        public bool NeedsMigration =>
            Version != DatabaseSchema.Version ||
            MissingTables.Count > 0 ||
            MissingColumns.Count > 0 ||
            MissingIndexes.Count > 0 ||
            ZeroEpochTokens > 0 ||
            LegacyAuditRows > 0 ||
            (!AclMigrated && !OwnerMigrationDeferred) ||
            !DevicesDeduped ||
            !AuthEpochValid ||
            AuditDb != AuditState.Healthy;
    }

    private static List<string> DescribePending(Inspection inspection)
    {
        var list = new List<string>();
        if (inspection.Version != DatabaseSchema.Version)
        {
            list.Add($"{SchemaVersions.Describe(inspection.Version)} → {SchemaVersions.Describe(DatabaseSchema.Version)}");
        }
        if (inspection.MissingTables.Count > 0)
        {
            list.Add($"新建数据表：{string.Join(", ", inspection.MissingTables)}");
        }
        if (inspection.MissingColumns.Count > 0)
        {
            list.Add("补齐字段：" + string.Join(", ", inspection.MissingColumns.Select(item => $"{item.Table}.{item.Column.Name}")));
        }
        if (inspection.MissingIndexes.Count > 0)
        {
            list.Add($"新建索引：{string.Join(", ", inspection.MissingIndexes)}");
        }
        if (inspection.ZeroEpochTokens > 0)
        {
            list.Add($"回填鉴权世代 auth_epoch 的令牌：{inspection.ZeroEpochTokens} 条");
        }
        if (inspection.LegacyAuditRows > 0)
        {
            list.Add($"迁移旧业务库审计日志到 audit.db：{inspection.LegacyAuditRows} 条");
        }
        if (!inspection.AclMigrated && !inspection.OwnerMigrationDeferred)
        {
            list.Add("迁移旧工程所有权（project_members）");
        }
        else if (inspection.OwnerMigrationDeferred)
        {
            list.Add("旧工程所有权：当前尚无账号，将在创建管理员后由服务端自动完成");
        }
        if (!inspection.DevicesDeduped) list.Add("合并历史重复设备");
        if (!inspection.AuthEpochValid) list.Add("创建/修复 auth-epoch 侧车文件");
        if (inspection.AuditDb == AuditState.Missing) list.Add("创建独立审计库 audit.db");
        else if (inspection.AuditDb == AuditState.NeedsSchema) list.Add("补齐独立审计库 audit.db 的表与索引");
        else if (inspection.AuditDb == AuditState.Corrupt) list.Add("重建损坏的独立审计库 audit.db（原文件移入备份）");
        return list;
    }

    // ------------------------------------------------------------------ inspect

    private static Inspection Inspect(string dataDir, string dbPath)
    {
        var inspection = new Inspection();
        using var connection = OpenForInspection(dbPath, 3000);
        try
        {
            inspection.Version = Convert.ToInt32(Scalar(connection, null, "PRAGMA user_version;") ?? 0);
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 26)
        {
            inspection.Fatal = "oceditor.db 不是有效的 SQLite 数据库文件（可能已损坏）；请先用 backups/ 或迁移备份还原";
            inspection.FatalCode = MigrationExitCodes.UnsupportedVersion;
            return inspection;
        }
        if (inspection.Version > DatabaseSchema.Version)
        {
            inspection.Fatal =
                $"数据目录来自更高版本的客户端（{SchemaVersions.Describe(inspection.Version)}，本工具仅支持到 {SchemaVersions.Describe(DatabaseSchema.Version)}）；请使用对应版本或先备份";
            inspection.FatalCode = MigrationExitCodes.UnsupportedVersion;
            return inspection;
        }

        if (inspection.Version < 0)
        {
            inspection.Fatal = "oceditor.db 的 user_version 非法";
            inspection.FatalCode = MigrationExitCodes.VerificationFailed;
            return inspection;
        }

        var tables = GetTables(connection, null);
        // 空库（仅 0 字节文件或无任何表）：由服务端按目标结构新建，不视为迁移。
        if (tables.Count == 0)
        {
            return new Inspection { Fresh = true, Version = 0 };
        }

        foreach (var table in DatabaseSchema.TableColumns.Keys)
        {
            if (!tables.Contains(table))
            {
                inspection.MissingTables.Add(table);
                continue;
            }
            var columns = GetColumns(connection, null, table);
            foreach (var spec in DatabaseSchema.TableColumns[table])
            {
                if (!columns.Contains(spec.Name)) inspection.MissingColumns.Add((table, spec));
            }
        }

        var indexes = GetIndexes(connection, null);
        foreach (var index in DatabaseSchema.RequiredIndexes)
        {
            if (!indexes.Contains(index)) inspection.MissingIndexes.Add(index);
        }

        if (tables.Contains("tokens"))
        {
            var tokenColumns = GetColumns(connection, null, "tokens");
            inspection.ZeroEpochTokens = tokenColumns.Contains("auth_epoch")
                ? Convert.ToInt32(Scalar(connection, null, "SELECT COUNT(*) FROM tokens WHERE auth_epoch = 0;") ?? 0L)
                : Convert.ToInt32(Scalar(connection, null, "SELECT COUNT(*) FROM tokens;") ?? 0L);
        }

        if (tables.Contains(LegacyAuditTable))
        {
            try
            {
                inspection.LegacyAuditRows =
                    Convert.ToInt64(Scalar(connection, null, "SELECT COUNT(*) FROM audit_log;") ?? 0L);
            }
            catch (SqliteException)
            {
                inspection.LegacyAuditRows = 0;
            }
        }

        if (tables.Contains("meta"))
        {
            inspection.AclMigrated = Scalar(connection, null,
                "SELECT value FROM meta WHERE key = $key;", ("$key", AclMigratedKey)) as string == "1";
            inspection.DevicesDeduped = Scalar(connection, null,
                "SELECT value FROM meta WHERE key = $key;", ("$key", DevicesDedupedKey)) as string == "1";
        }
        if (tables.Contains("users"))
        {
            inspection.UserCount =
                Convert.ToInt32(Scalar(connection, null, "SELECT COUNT(*) FROM users;") ?? 0L);
        }
        if (tables.Contains("projects"))
        {
            var memberTableExists = tables.Contains("project_members");
            inspection.UnownedProjects = memberTableExists
                ? Convert.ToInt32(Scalar(connection, null,
                    "SELECT COUNT(*) FROM projects p WHERE NOT EXISTS (SELECT 1 FROM project_members m WHERE m.project_id = p.id);") ?? 0L)
                : Convert.ToInt32(Scalar(connection, null, "SELECT COUNT(*) FROM projects;") ?? 0L);
        }

        inspection.AuthEpochValid = TryReadAuthEpoch(dataDir, out _);
        inspection.AuditDb = InspectAuditDb(Path.Combine(dataDir, AuditFileName), out var auditRows);
        inspection.AuditDbRows = auditRows;
        return inspection;
    }

    private static AuditState InspectAuditDb(string auditPath, out long rows)
    {
        rows = 0;
        if (!File.Exists(auditPath)) return AuditState.Missing;
        try
        {
            using var connection = OpenForInspection(auditPath, 3000);
            var check = Convert.ToString(Scalar(connection, null, "PRAGMA quick_check;") ?? string.Empty,
                CultureInfo.InvariantCulture);
            if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase))
            {
                return AuditState.Corrupt;
            }
            var tables = GetTables(connection, null);
            if (!tables.Contains(LegacyAuditTable)) return AuditState.NeedsSchema;
            var indexes = GetIndexes(connection, null);
            if (AuditDatabaseSchema.RequiredIndexes.Any(index => !indexes.Contains(index)))
            {
                return AuditState.NeedsSchema;
            }
            rows = Convert.ToInt64(Scalar(connection, null, "SELECT COUNT(*) FROM audit_log;") ?? 0L);
            return AuditState.Healthy;
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 26)
        {
            return AuditState.Corrupt;
        }
        catch (SqliteException error) when (IsUnavailable(error))
        {
            return AuditState.Corrupt;
        }
    }

    // ------------------------------------------------------------ preflight/backup

    private sealed class ProcessLock : IDisposable
    {
        private readonly string _path;
        private readonly FileStream _stream;

        public ProcessLock(string path, FileStream stream)
        {
            _path = path;
            _stream = stream;
        }

        public void Dispose()
        {
            try
            {
                _stream.Dispose();
            }
            finally
            {
                TryDelete(_path);
            }
        }
    }

    private static ProcessLock AcquireProcessLock(string dataDir)
    {
        var lockPath = Path.Combine(dataDir, "migration.lock");
        try
        {
            var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new ProcessLock(lockPath, stream);
        }
        catch (IOException)
        {
            throw new MigrationException(MigrationExitCodes.Unavailable,
                "另一个迁移进程正在处理该数据目录（migration.lock 被占用），请稍后重试");
        }
        catch (UnauthorizedAccessException error)
        {
            throw new MigrationException(MigrationExitCodes.Unavailable,
                $"数据目录不可写，无法执行迁移：{error.Message}");
        }
    }

    private static void ProbeDatabaseAvailable(string path, int busyTimeoutMs, string label)
    {
        try
        {
            using var connection = Open(path, readOnly: false, busyTimeoutMs);
            using var transaction = connection.BeginTransaction(deferred: false);
            transaction.Rollback();
        }
        catch (SqliteException error) when (IsBusy(error))
        {
            throw new MigrationException(MigrationExitCodes.Unavailable,
                $"{label} 正被其他进程占用（可能旧版 OCEditor 服务端仍在运行），请先停止旧服务后重试：{error.Message}");
        }
        catch (SqliteException error) when (IsUnavailable(error))
        {
            throw new MigrationException(MigrationExitCodes.Unavailable,
                $"{label} 无法打开或不可写，请检查文件/目录权限：{error.Message}");
        }
        catch (UnauthorizedAccessException error)
        {
            throw new MigrationException(MigrationExitCodes.Unavailable,
                $"{label} 无法打开或不可写，请检查文件/目录权限：{error.Message}");
        }
    }

    private static string CreateBackup(string dataDir, string dbPath, Inspection inspection,
        MigrationOptions options)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        var root = string.IsNullOrWhiteSpace(options.BackupRoot)
            ? Path.Combine(dataDir, "migrations")
            : Path.GetFullPath(options.BackupRoot!);
        var backupDir = Path.Combine(root, $"pre-0.3.1-{stamp}");
        try
        {
            Directory.CreateDirectory(backupDir);
            var backupDb = Path.Combine(backupDir, DatabaseFileName);
            VacuumInto(dbPath, backupDb);
            VerifyBackup(backupDb, DatabaseFileName);

            var auditPath = Path.Combine(dataDir, AuditFileName);
            if (File.Exists(auditPath))
            {
                var backupAudit = Path.Combine(backupDir, AuditFileName);
                try
                {
                    VacuumInto(auditPath, backupAudit);
                    VerifyBackup(backupAudit, AuditFileName);
                }
                catch
                {
                    // 旧审计库可能已损坏，直接复制原文件留档（不阻塞业务库迁移）。
                    TryDelete(backupAudit);
                    File.Copy(auditPath, backupAudit, overwrite: true);
                }
            }

            var epochPath = Path.Combine(dataDir, AuthEpochFileName);
            if (File.Exists(epochPath))
            {
                File.Copy(epochPath, Path.Combine(backupDir, AuthEpochFileName), overwrite: true);
            }

            var manifest = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["createdAt"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                ["fromVersion"] = inspection.Version,
                ["toVersion"] = DatabaseSchema.Version,
                ["database"] = DatabaseFileName,
                ["auditDatabase"] = File.Exists(Path.Combine(backupDir, AuditFileName)) ? AuditFileName : null,
                ["authEpoch"] = File.Exists(epochPath),
                ["tool"] = "oceditor-migrate 0.3.1"
            };
            File.WriteAllText(Path.Combine(backupDir, "manifest.json"),
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            return backupDir;
        }
        catch (SqliteException error)
        {
            throw new MigrationException(MigrationExitCodes.VerificationFailed,
                $"迁移前备份失败（未修改原数据库）：{error.Message}");
        }
        catch (IOException error)
        {
            throw new MigrationException(MigrationExitCodes.Unavailable,
                $"迁移前备份失败（未修改原数据库，请检查磁盘空间/目录权限）：{error.Message}");
        }
        catch (UnauthorizedAccessException error)
        {
            throw new MigrationException(MigrationExitCodes.Unavailable,
                $"迁移前备份失败（未修改原数据库，请检查目录权限）：{error.Message}");
        }
    }

    private static void VacuumInto(string sourcePath, string destinationPath)
    {
        var escaped = destinationPath.Replace("'", "''");
        using var connection = Open(sourcePath, readOnly: false, 5000);
        Exec(connection, null, $"VACUUM INTO '{escaped}';");
    }

    private static void VerifyBackup(string backupPath, string label)
    {
        using var connection = OpenForInspection(backupPath, 3000);
        var check = Convert.ToString(Scalar(connection, null, "PRAGMA quick_check;") ?? string.Empty,
            CultureInfo.InvariantCulture);
        if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new MigrationException(MigrationExitCodes.VerificationFailed,
                $"迁移前备份的 {label} 完整性校验失败");
        }
    }

    // ------------------------------------------------------------ business migrate

    private static List<string> MigrateBusiness(string dataDir, string dbPath, Inspection inspection,
        MigrationOptions options)
    {
        var actions = new List<string>();
        var authEpoch = ResolveAuthEpoch(dataDir, inspection, actions);

        using var connection = Open(dbPath, readOnly: false, options.BusyTimeoutMs);
        Exec(connection, null, "PRAGMA journal_mode = WAL;");
        Exec(connection, null, "PRAGMA foreign_keys = OFF;");

        SqliteTransaction? transaction = null;
        try
        {
            transaction = connection.BeginTransaction(deferred: false);

            var tablesBefore = GetTables(connection, transaction);
            var tablesCreated = new List<string>();
            foreach (var table in DatabaseSchema.TableColumns.Keys)
            {
                if (!tablesBefore.Contains(table)) tablesCreated.Add(table);
            }

            // Ddl 内包含依赖新列的 CREATE INDEX（如 idx_entities_tree 的 work_id）：
            // 旧库必须先补齐已存在表的缺失列，再执行建表/建索引脚本，否则会报 no such column。
            var columnsAdded = new List<string>();
            AddMissingColumns(connection, transaction,
                DatabaseSchema.TableColumns.Keys.Where(tablesBefore.Contains), columnsAdded);

            Exec(connection, transaction, DatabaseSchema.Ddl);

            // 新建表由 Ddl 保证列齐全；这里再兜底一次半迁移库（幂等）。
            var tablesNow = GetTables(connection, transaction);
            AddMissingColumns(connection, transaction,
                DatabaseSchema.TableColumns.Keys.Where(tablesNow.Contains), columnsAdded);

            var indexesBefore = GetIndexes(connection, transaction);
            var indexesCreated = new List<string>();
            if (!indexesBefore.Contains("idx_tokens_device"))
            {
                Exec(connection, transaction, "CREATE INDEX IF NOT EXISTS idx_tokens_device ON tokens(device_id);");
                indexesCreated.Add("idx_tokens_device");
            }
            foreach (var index in DatabaseSchema.RequiredIndexes)
            {
                if (!indexesBefore.Contains(index) && !indexesCreated.Contains(index)) indexesCreated.Add(index);
            }

            // 鉴权世代：对所有 auth_epoch = 0 的令牌无条件回填（修复半迁移及 0.3.0 回退运行签发的令牌）。
            var backfilled = Exec(connection, transaction,
                "UPDATE tokens SET auth_epoch = $epoch WHERE auth_epoch = 0;", ("$epoch", authEpoch));

            var now = NowIso();
            var permissionsInserted = 0;
            foreach (var (group, code, name) in BuiltinAccess.BuiltinPermissions)
            {
                permissionsInserted += Exec(connection, transaction,
                    """
                    INSERT OR IGNORE INTO permissions (code, name, description, group_name, builtin, created_at, updated_at)
                    VALUES ($code, $name, '', $group, 1, $now, $now);
                    """,
                    ("$code", code), ("$name", name), ("$group", group), ("$now", now));
            }

            foreach (var (key, name, description, permissions) in BuiltinAccess.BuiltinRoles)
            {
                Exec(connection, transaction,
                    """
                    INSERT OR IGNORE INTO roles (key, name, description, permissions_json, builtin, created_at, updated_at)
                    VALUES ($key, $name, $desc, $perms, 1, $now, $now);
                    """,
                    ("$key", key), ("$name", name), ("$desc", description),
                    ("$perms", JsonSerializer.Serialize(permissions)), ("$now", now));
            }
            Exec(connection, transaction,
                "UPDATE roles SET permissions_json = $perms, updated_at = $now WHERE key = $key;",
                ("$perms", JsonSerializer.Serialize(BuiltinAccess.AllBuiltinPermissionCodes())),
                ("$now", now), ("$key", BuiltinAccess.ServerAdminKey));

            var ownersMigrated = MigrateLegacyOwners(connection, transaction, now);
            var devicesMerged = DedupeDevices(connection, transaction);

            Exec(connection, transaction, $"PRAGMA user_version = {DatabaseSchema.Version};");

            // 事务提交前校验目标结构、外键与快速完整性。
            var missing = FindMissingStructure(connection, transaction);
            if (missing.Count > 0)
            {
                throw new MigrationException(MigrationExitCodes.VerificationFailed,
                    $"迁移后结构校验未通过：缺少 {string.Join(", ", missing)}（已回滚）");
            }
            var quickCheck = Convert.ToString(Scalar(connection, transaction, "PRAGMA quick_check;") ?? string.Empty,
                CultureInfo.InvariantCulture);
            if (!string.Equals(quickCheck, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new MigrationException(MigrationExitCodes.VerificationFailed,
                    $"业务库完整性校验失败：{quickCheck}（已回滚）");
            }
            var foreignKeyViolations = Query(connection, transaction, "PRAGMA foreign_key_check;").Count;

            transaction.Commit();

            if (tablesCreated.Count > 0) actions.Add($"业务库新建表：{string.Join(", ", tablesCreated)}");
            if (columnsAdded.Count > 0) actions.Add($"业务库补齐字段：{string.Join(", ", columnsAdded)}");
            if (indexesCreated.Count > 0) actions.Add($"业务库新建索引：{string.Join(", ", indexesCreated)}");
            if (permissionsInserted > 0) actions.Add($"内置权限新增 {permissionsInserted} 条");
            if (backfilled > 0) actions.Add($"回填 auth_epoch 令牌 {backfilled} 条（世代 {authEpoch}）");
            if (ownersMigrated > 0) actions.Add($"工程所有权迁移：为 {ownersMigrated} 个工程补写 owner 成员");
            if (devicesMerged > 0) actions.Add($"合并历史重复设备 {devicesMerged} 条");
            if (foreignKeyViolations > 0) actions.Add($"告警：历史外键违规 {foreignKeyViolations} 条（未阻断迁移）");
        }
        catch
        {
            try { transaction?.Rollback(); } catch { /* 保留原始异常 */ }
            throw;
        }
        finally
        {
            transaction?.Dispose();
        }

        Exec(connection, null, "PRAGMA foreign_keys = ON;");
        try
        {
            Exec(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);");
        }
        catch
        {
            // checkpoint 失败不影响已提交数据，后续连接会继续读取 WAL。
        }
        return actions;
    }

    private static long ResolveAuthEpoch(string dataDir, Inspection inspection, List<string> actions)
    {
        if (TryReadAuthEpoch(dataDir, out var existing)) return existing;
        const long initial = 1;
        var epochPath = Path.Combine(dataDir, AuthEpochFileName);
        try
        {
            var temp = epochPath + ".tmp";
            File.WriteAllText(temp, initial.ToString(CultureInfo.InvariantCulture));
            File.Move(temp, epochPath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new MigrationException(MigrationExitCodes.Unavailable,
                $"无法写入 {AuthEpochFileName} 侧车文件，请检查数据目录权限：{error.Message}");
        }
        actions.Add($"创建/修复鉴权世代文件 {AuthEpochFileName} = {initial}");
        return initial;
    }

    private static bool TryReadAuthEpoch(string dataDir, out long epoch)
    {
        epoch = 0;
        var path = Path.Combine(dataDir, AuthEpochFileName);
        if (!File.Exists(path)) return false;
        try
        {
            return long.TryParse(File.ReadAllText(path).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                       out epoch) && epoch > 0;
        }
        catch
        {
            return false;
        }
    }

    private static int MigrateLegacyOwners(SqliteConnection connection, SqliteTransaction transaction, string now)
    {
        var done = Scalar(connection, transaction, "SELECT value FROM meta WHERE key = $key;",
            ("$key", AclMigratedKey)) as string;
        if (done == "1") return -1;

        var ownerId = Convert.ToString(Scalar(connection, transaction,
                "SELECT id FROM users WHERE role = $role AND disabled_at IS NULL ORDER BY created_at LIMIT 1;",
                ("$role", BuiltinAccess.ServerAdminKey)) ?? string.Empty, CultureInfo.InvariantCulture);
        if (string.IsNullOrEmpty(ownerId))
        {
            ownerId = Convert.ToString(Scalar(connection, transaction,
                "SELECT id FROM users ORDER BY created_at LIMIT 1;") ?? string.Empty, CultureInfo.InvariantCulture);
        }

        var unowned = Query(connection, transaction,
            "SELECT p.id FROM projects p WHERE NOT EXISTS (SELECT 1 FROM project_members m WHERE m.project_id = p.id);");
        if (unowned.Count > 0 && string.IsNullOrEmpty(ownerId))
        {
            // 尚无任何账号（例如旧库 + --admin-user 首启）：留给启动引导创建管理员后再迁移。
            return 0;
        }

        foreach (var row in unowned)
        {
            var projectId = row.GetValueOrDefault("id") as string;
            if (string.IsNullOrEmpty(projectId)) continue;
            Exec(connection, transaction,
                """
                INSERT OR IGNORE INTO project_members (project_id, user_id, role, created_at, updated_at)
                VALUES ($project, $user, $owner, $now, $now);
                """,
                ("$project", projectId), ("$user", ownerId), ("$owner", "owner"), ("$now", now));
        }
        Exec(connection, transaction,
            "INSERT INTO meta (key, value) VALUES ($key, '1') ON CONFLICT(key) DO UPDATE SET value = '1';",
            ("$key", AclMigratedKey));
        return unowned.Count;
    }

    private static int DedupeDevices(SqliteConnection connection, SqliteTransaction transaction)
    {
        var done = Scalar(connection, transaction, "SELECT value FROM meta WHERE key = $key;",
            ("$key", DevicesDedupedKey)) as string;
        if (done == "1") return 0;

        var merged = 0;
        var groups = Query(connection, transaction,
            """
            SELECT user_id, name, platform, client_name, client_ver
            FROM devices
            GROUP BY user_id, name, platform, client_name, client_ver
            HAVING COUNT(*) > 1;
            """);
        foreach (var group in groups)
        {
            var rows = Query(connection, transaction,
                """
                SELECT id FROM devices
                WHERE user_id = $user AND name = $name AND platform = $platform
                  AND client_name = $client AND client_ver = $ver
                ORDER BY last_seen DESC, first_seen DESC, id DESC;
                """,
                ("$user", group.GetValueOrDefault("user_id")),
                ("$name", group.GetValueOrDefault("name")),
                ("$platform", group.GetValueOrDefault("platform")),
                ("$client", group.GetValueOrDefault("client_name")),
                ("$ver", group.GetValueOrDefault("client_ver")));
            if (rows.Count < 2) continue;
            var keep = rows[0].GetValueOrDefault("id") as string;
            if (string.IsNullOrEmpty(keep)) continue;
            foreach (var row in rows.Skip(1))
            {
                var duplicate = row.GetValueOrDefault("id") as string;
                if (string.IsNullOrEmpty(duplicate)) continue;
                Exec(connection, transaction,
                    "UPDATE tokens SET device_id = $keep WHERE device_id = $duplicate;",
                    ("$keep", keep), ("$duplicate", duplicate));
                Exec(connection, transaction, "DELETE FROM devices WHERE id = $id;", ("$id", duplicate));
                merged++;
            }
        }
        Exec(connection, transaction,
            "INSERT INTO meta (key, value) VALUES ($key, '1') ON CONFLICT(key) DO UPDATE SET value = '1';",
            ("$key", DevicesDedupedKey));
        return merged;
    }

    // ---------------------------------------------------------------- audit migrate

    private static List<string> MigrateAudit(string dataDir, string dbPath, Inspection inspection,
        string? backupDir, MigrationOptions options)
    {
        var actions = new List<string>();
        var auditPath = Path.Combine(dataDir, AuditFileName);

        if (inspection.AuditDb == AuditState.Corrupt && File.Exists(auditPath))
        {
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
            var quarantined = Path.Combine(backupDir ?? dataDir, $"{AuditFileName}.corrupt-{stamp}");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(quarantined)!);
                File.Move(auditPath, quarantined);
                TryDelete(auditPath + "-wal");
                TryDelete(auditPath + "-shm");
                actions.Add($"旧审计库已损坏，已移至 {quarantined} 并重建");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new MigrationException(MigrationExitCodes.Unavailable,
                    $"无法移除损坏的 audit.db，请检查目录权限：{error.Message}");
            }
        }

        using var audit = Open(auditPath, readOnly: false, options.BusyTimeoutMs, createIfMissing: true);
        Exec(audit, null, "PRAGMA journal_mode = WAL;");
        Exec(audit, null, "PRAGMA synchronous = NORMAL;");
        using (var transaction = audit.BeginTransaction(deferred: false))
        {
            Exec(audit, transaction, AuditDatabaseSchema.Ddl);
            transaction.Commit();
        }

        // 写入探针：SAVEPOINT 内写入后回滚，确认审计库真实可写且不留下探测行。
        using (var probe = audit.BeginTransaction(deferred: false))
        {
            Exec(audit, probe,
                """
                INSERT INTO audit_log (id, at, actor_id, actor_name, action, project_id, target, result, ip, details_json)
                VALUES ($id, $at, NULL, '', '__migrate_probe__', NULL, '', 'ok', NULL, '{}');
                """,
                ("$id", "__migrate_probe__"), ("$at", NowIso()));
            probe.Rollback();
        }

        // 迁移旧业务库 audit_log 历史行到独立审计库（幂等：INSERT OR IGNORE）。
        long movedRows = 0;
        using (var business = Open(dbPath, readOnly: false, options.BusyTimeoutMs))
        {
            var tables = GetTables(business, null);
            if (tables.Contains(LegacyAuditTable))
            {
                List<Dictionary<string, object?>> rows;
                try
                {
                    rows = Query(business, null,
                        "SELECT id, at, actor_id, actor_name, action, project_id, target, result, ip, details_json FROM audit_log;");
                }
                catch (SqliteException error)
                {
                    rows = new List<Dictionary<string, object?>>();
                    actions.Add($"告警：旧业务库 audit_log 结构异常，已跳过迁移（原表保留）：{error.Message}");
                }
                if (rows.Count > 0)
                {
                    using (var transaction = audit.BeginTransaction(deferred: false))
                    {
                        foreach (var row in rows)
                        {
                            Exec(audit, transaction,
                                """
                                INSERT OR IGNORE INTO audit_log (id, at, actor_id, actor_name, action, project_id, target, result, ip, details_json)
                                VALUES ($id, $at, $actor, $actorName, $action, $project, $target, $result, $ip, $details);
                                """,
                                ("$id", row.GetValueOrDefault("id") as string ?? $"log_{Guid.NewGuid():N}"),
                                ("$at", row.GetValueOrDefault("at") as string ?? NowIso()),
                                ("$actor", row.GetValueOrDefault("actor_id")),
                                ("$actorName", row.GetValueOrDefault("actor_name") as string ?? string.Empty),
                                ("$action", row.GetValueOrDefault("action") as string ?? string.Empty),
                                ("$project", row.GetValueOrDefault("project_id")),
                                ("$target", row.GetValueOrDefault("target") as string ?? string.Empty),
                                ("$result", row.GetValueOrDefault("result") as string ?? "ok"),
                                ("$ip", row.GetValueOrDefault("ip")),
                                ("$details", row.GetValueOrDefault("details_json") as string ?? "{}"));
                        }
                        transaction.Commit();
                    }
                    movedRows = rows.Count;

                    // 审计库写入成功后再清空旧表；中途失败下次运行会继续补齐（INSERT OR IGNORE）。
                    using var cleanup = business.BeginTransaction(deferred: false);
                    Exec(business, cleanup, "DELETE FROM audit_log;");
                    cleanup.Commit();
                }
            }
        }

        var auditTables = GetTables(audit, null);
        var auditIndexes = GetIndexes(audit, null);
        if (!auditTables.Contains(LegacyAuditTable) ||
            AuditDatabaseSchema.RequiredIndexes.Any(index => !auditIndexes.Contains(index)))
        {
            throw new MigrationException(MigrationExitCodes.VerificationFailed,
                "独立审计库 audit.db 结构校验未通过");
        }
        var auditCheck = Convert.ToString(Scalar(audit, null, "PRAGMA quick_check;") ?? string.Empty,
            CultureInfo.InvariantCulture);
        if (!string.Equals(auditCheck, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new MigrationException(MigrationExitCodes.VerificationFailed,
                $"独立审计库 audit.db 完整性校验失败：{auditCheck}");
        }
        if (movedRows > 0) actions.Add($"旧审计日志迁移到 audit.db：{movedRows} 条");
        else if (inspection.AuditDb == AuditState.Missing) actions.Add("已创建独立审计库 audit.db");
        else if (inspection.AuditDb == AuditState.NeedsSchema) actions.Add("已补齐独立审计库 audit.db 的表与索引");
        return actions;
    }

    // --------------------------------------------------------------------- verify

    private static string? VerifyAfterMigration(string dataDir, string dbPath)
    {
        try
        {
            using var business = Open(dbPath, readOnly: false, 5000);
            var version = Convert.ToInt32(Scalar(business, null, "PRAGMA user_version;") ?? 0);
            if (version != DatabaseSchema.Version)
            {
                return $"迁移后 user_version 为 {version}，期望 {DatabaseSchema.Version}";
            }
            var missing = FindMissingStructure(business, null);
            if (missing.Count > 0) return "迁移后结构不完整，缺少：" + string.Join(", ", missing);
            var zeroEpoch = Convert.ToInt32(Scalar(business, null,
                "SELECT COUNT(*) FROM tokens WHERE auth_epoch = 0;") ?? 0L);
            if (zeroEpoch > 0) return $"迁移后仍有 {zeroEpoch} 条令牌 auth_epoch = 0";
            var integrity = Convert.ToString(Scalar(business, null, "PRAGMA integrity_check;") ?? string.Empty,
                CultureInfo.InvariantCulture);
            if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
            {
                return $"业务库完整性校验未通过：{integrity}";
            }

            var auditPath = Path.Combine(dataDir, AuditFileName);
            if (!File.Exists(auditPath)) return "独立审计库 audit.db 不存在";
            using var audit = Open(auditPath, readOnly: false, 5000);
            var auditIntegrity = Convert.ToString(Scalar(audit, null, "PRAGMA integrity_check;") ?? string.Empty,
                CultureInfo.InvariantCulture);
            if (!string.Equals(auditIntegrity, "ok", StringComparison.OrdinalIgnoreCase))
            {
                return $"独立审计库完整性校验未通过：{auditIntegrity}";
            }
            if (!GetTables(audit, null).Contains(LegacyAuditTable))
            {
                return "独立审计库缺少 audit_log 表";
            }
            return null;
        }
        catch (SqliteException error)
        {
            return $"迁移后校验异常：{error.Message}";
        }
    }

    private static List<string> FindMissingStructure(SqliteConnection connection, SqliteTransaction? transaction)
    {
        var missing = new List<string>();
        var tables = GetTables(connection, transaction);
        foreach (var (table, specs) in DatabaseSchema.TableColumns)
        {
            if (!tables.Contains(table))
            {
                missing.Add($"表 {table}");
                continue;
            }
            var columns = GetColumns(connection, transaction, table);
            foreach (var spec in specs)
            {
                if (!columns.Contains(spec.Name)) missing.Add($"{table}.{spec.Name}");
            }
        }
        var indexes = GetIndexes(connection, transaction);
        foreach (var index in DatabaseSchema.RequiredIndexes)
        {
            if (!indexes.Contains(index)) missing.Add($"索引 {index}");
        }
        return missing;
    }

    // -------------------------------------------------------------------- sqlite

    private static SqliteConnection Open(string path, bool readOnly, int busyTimeoutMs, bool createIfMissing = false)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = createIfMissing
                ? SqliteOpenMode.ReadWriteCreate
                : readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Default,
            Pooling = false
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        try
        {
            using var pragma = connection.CreateCommand();
            pragma.CommandText = $"PRAGMA busy_timeout = {Math.Max(0, busyTimeoutMs)};";
            pragma.ExecuteNonQuery();
        }
        catch
        {
            connection.Dispose();
            throw;
        }
        return connection;
    }

    /// <summary>只读检查连接；WAL 但缺少 -shm 时只读打开可能失败，退回读写打开（仍只执行读取语句）。</summary>
    private static SqliteConnection OpenForInspection(string path, int busyTimeoutMs)
    {
        try
        {
            return Open(path, readOnly: true, busyTimeoutMs);
        }
        catch (SqliteException)
        {
            return Open(path, readOnly: false, busyTimeoutMs);
        }
    }

    private static int Exec(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = CreateCommand(connection, transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = CreateCommand(connection, transaction, sql, parameters);
        return command.ExecuteScalar();
    }

    private static List<Dictionary<string, object?>> Query(SqliteConnection connection,
        SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = CreateCommand(connection, transaction, sql, parameters);
        using var reader = command.ExecuteReader();
        var rows = new List<Dictionary<string, object?>>();
        while (reader.Read())
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var index = 0; index < reader.FieldCount; index++)
            {
                row[reader.GetName(index)] = reader.IsDBNull(index) ? null : reader.GetValue(index);
            }
            rows.Add(row);
        }
        return rows;
    }

    private static SqliteCommand CreateCommand(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        return command;
    }

    private static HashSet<string> GetTables(SqliteConnection connection, SqliteTransaction? transaction)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Query(connection, transaction,
                     "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';"))
        {
            if (row.GetValueOrDefault("name") is string name) set.Add(name);
        }
        return set;
    }

    private static HashSet<string> GetIndexes(SqliteConnection connection, SqliteTransaction? transaction)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Query(connection, transaction,
                     "SELECT name FROM sqlite_master WHERE type = 'index' AND name NOT LIKE 'sqlite_%';"))
        {
            if (row.GetValueOrDefault("name") is string name) set.Add(name);
        }
        return set;
    }

    /// <summary>为已存在的表补齐 <see cref="DatabaseSchema.TableColumns"/> 中缺失的列。</summary>
    private static void AddMissingColumns(SqliteConnection connection, SqliteTransaction? transaction,
        IEnumerable<string> tables, List<string> columnsAdded)
    {
        foreach (var table in tables.Distinct(StringComparer.Ordinal))
        {
            var columns = GetColumns(connection, transaction, table);
            foreach (var columnSpec in DatabaseSchema.TableColumns[table])
            {
                if (columns.Contains(columnSpec.Name)) continue;
                if (string.IsNullOrWhiteSpace(columnSpec.AddDefinition))
                {
                    throw new MigrationException(MigrationExitCodes.Failed,
                        $"无法自动补齐字段 {table}.{columnSpec.Name}：缺少可用的列定义");
                }
                Exec(connection, transaction,
                    $"ALTER TABLE {Quote(table)} ADD COLUMN {Quote(columnSpec.Name)} {columnSpec.AddDefinition};");
                columns.Add(columnSpec.Name);
                columnsAdded.Add($"{table}.{columnSpec.Name}");
            }
        }
    }

    private static HashSet<string> GetColumns(SqliteConnection connection, SqliteTransaction? transaction,
        string table)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Query(connection, transaction, $"PRAGMA table_info({Quote(table)});"))
        {
            if (row.GetValueOrDefault("name") is string name) set.Add(name);
        }
        return set;
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    private static string NowIso() =>
        DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 清理失败不影响迁移结果
        }
    }
}
