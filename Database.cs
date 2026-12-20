using OcEditor.Protocol.Generated;

namespace OcEditor.Server;

/// <summary>SQLite 结构，必须与 packages/oceditor-server/src/db/schema.ts 逐字一致（schema v3）。</summary>
public static class DatabaseSchema
{
    public const int Version = 5;

    public const string Sql = """
        PRAGMA journal_mode = WAL;
        PRAGMA foreign_keys = ON;

        CREATE TABLE IF NOT EXISTS projects (
          id TEXT PRIMARY KEY,
          name TEXT NOT NULL,
          description TEXT NOT NULL DEFAULT '',
          cover_asset_id TEXT,
          format_version INTEGER NOT NULL,
          revision INTEGER NOT NULL DEFAULT 1,
          settings_json TEXT NOT NULL,
          created_at TEXT NOT NULL,
          updated_at TEXT NOT NULL,
          deleted_at TEXT
        );

        CREATE TABLE IF NOT EXISTS entities (
          project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
          kind TEXT NOT NULL,
          id TEXT NOT NULL,
          data_json TEXT NOT NULL,
          text_blob TEXT NOT NULL DEFAULT '',
          revision INTEGER NOT NULL DEFAULT 1,
          updated_at TEXT NOT NULL,
          PRIMARY KEY (project_id, kind, id)
        );

        CREATE INDEX IF NOT EXISTS idx_entities_kind ON entities(project_id, kind);
        CREATE INDEX IF NOT EXISTS idx_entities_updated ON entities(project_id, updated_at DESC);

        CREATE TABLE IF NOT EXISTS assets (
          id TEXT PRIMARY KEY,
          project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
          name TEXT NOT NULL,
          mime TEXT NOT NULL,
          size INTEGER NOT NULL,
          sha256 TEXT NOT NULL,
          width INTEGER,
          height INTEGER,
          rel_path TEXT NOT NULL,
          created_at TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_assets_project ON assets(project_id);
        CREATE INDEX IF NOT EXISTS idx_assets_sha ON assets(sha256);

        CREATE TABLE IF NOT EXISTS snapshots (
          id TEXT PRIMARY KEY,
          project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
          kind TEXT NOT NULL,
          label TEXT,
          created_at TEXT NOT NULL,
          revision INTEGER NOT NULL,
          size_bytes INTEGER NOT NULL,
          entity_count INTEGER NOT NULL DEFAULT 0,
          asset_hashes_json TEXT NOT NULL DEFAULT '[]',
          payload BLOB NOT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_snapshots_project ON snapshots(project_id, created_at DESC);

        CREATE TABLE IF NOT EXISTS commits (
          id TEXT PRIMARY KEY,
          project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
          revision INTEGER NOT NULL,
          source TEXT NOT NULL,
          label TEXT,
          branch_id TEXT,
          created_at TEXT NOT NULL,
          summary_json TEXT NOT NULL,
          changes_json TEXT NOT NULL,
          truncated INTEGER NOT NULL DEFAULT 0
        );

        CREATE INDEX IF NOT EXISTS idx_commits_project ON commits(project_id, created_at DESC);
        CREATE INDEX IF NOT EXISTS idx_commits_branch ON commits(project_id, branch_id, created_at DESC);

        CREATE TABLE IF NOT EXISTS branches (
          id TEXT PRIMARY KEY,
          project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
          name TEXT NOT NULL,
          color TEXT NOT NULL,
          head_revision INTEGER NOT NULL,
          head_snapshot_id TEXT,
          base_revision INTEGER NOT NULL,
          created_at TEXT NOT NULL,
          updated_at TEXT NOT NULL,
          deleted_at TEXT
        );

        CREATE INDEX IF NOT EXISTS idx_branches_project ON branches(project_id, created_at);

        CREATE TABLE IF NOT EXISTS search_caches (
          project_id TEXT PRIMARY KEY REFERENCES projects(id) ON DELETE CASCADE,
          revision INTEGER NOT NULL,
          doc_count INTEGER NOT NULL,
          payload TEXT NOT NULL,
          updated_at TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS meta (
          key TEXT PRIMARY KEY,
          value TEXT NOT NULL
        );

        -- 账号：用户名唯一，密码只存 PBKDF2 派生值与每用户随机盐
        CREATE TABLE IF NOT EXISTS users (
          id TEXT PRIMARY KEY,
          name TEXT NOT NULL UNIQUE,
          display_name TEXT NOT NULL,
          role TEXT NOT NULL DEFAULT 'member',
          password_hash BLOB,
          password_salt BLOB,
          password_algo TEXT NOT NULL DEFAULT 'pbkdf2-sha256-210k',
          created_at TEXT NOT NULL,
          updated_at TEXT NOT NULL,
          disabled_at TEXT
        );

        -- 令牌：会话令牌与 API 密钥共用一张表，只存其摘要
        CREATE TABLE IF NOT EXISTS tokens (
          id TEXT PRIMARY KEY,
          -- 邀请码没有归属用户，因此允许 NULL
          user_id TEXT REFERENCES users(id) ON DELETE CASCADE,
          kind TEXT NOT NULL,
          token_hash BLOB NOT NULL,
          salt BLOB NOT NULL,
          label TEXT NOT NULL DEFAULT '',
          device_id TEXT,
          created_at TEXT NOT NULL,
          last_used_at TEXT,
          expires_at TEXT,
          revoked_at TEXT
        );

        CREATE INDEX IF NOT EXISTS idx_tokens_user ON tokens(user_id, revoked_at);

        -- 设备：记录签发来源，便于吊销与排查
        CREATE TABLE IF NOT EXISTS devices (
          id TEXT PRIMARY KEY,
          user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
          name TEXT NOT NULL DEFAULT '',
          platform TEXT NOT NULL DEFAULT '',
          client_name TEXT NOT NULL DEFAULT '',
          client_ver TEXT NOT NULL DEFAULT '',
          first_seen TEXT NOT NULL,
          last_seen TEXT NOT NULL,
          revoked_at TEXT
        );

        -- 权限目录：权限标识码及其说明
        CREATE TABLE IF NOT EXISTS permissions (
          code TEXT PRIMARY KEY,
          name TEXT NOT NULL,
          description TEXT NOT NULL DEFAULT '',
          group_name TEXT NOT NULL DEFAULT 'server',
          builtin INTEGER NOT NULL DEFAULT 0,
          created_at TEXT NOT NULL,
          updated_at TEXT NOT NULL
        );

        -- 角色：key 即权限字符，permissions_json 为权限标识码数组
        CREATE TABLE IF NOT EXISTS roles (
          key TEXT PRIMARY KEY,
          name TEXT NOT NULL,
          description TEXT NOT NULL DEFAULT '',
          permissions_json TEXT NOT NULL DEFAULT '[]',
          builtin INTEGER NOT NULL DEFAULT 0,
          created_at TEXT NOT NULL,
          updated_at TEXT NOT NULL
        );
        """;
}

/// <summary>SQLite 连接与参数化查询助手。</summary>
public sealed class Database : IDisposable
{
    private readonly Microsoft.Data.Sqlite.SqliteConnection _connection;
    private Microsoft.Data.Sqlite.SqliteTransaction? _transaction;
    /// <summary>所有数据库访问串行化：单连接同时被多个 WS 会话与备份定时器使用，必须互斥。</summary>
    private readonly object _gate = new();

    public Database(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        DataDir = dataDir;
        AssetsDir = Path.Combine(dataDir, "assets");
        Directory.CreateDirectory(AssetsDir);
        DatabasePath = Path.Combine(dataDir, "oceditor.db");
        var builder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate,
            Cache = Microsoft.Data.Sqlite.SqliteCacheMode.Default,
            // 还原时需要真正关闭连接（删除/重开 WAL），连接池会保留底层句柄，故禁用。
            Pooling = false
        };
        _connection = new Microsoft.Data.Sqlite.SqliteConnection(builder.ToString());
        _connection.Open();
        Execute(DatabaseSchema.Sql);
        // 老库兼容：补 tokens.device_id 列之后再建索引（索引不能放进首次执行的多语句脚本）
        if (!HasColumn("tokens", "device_id"))
        {
            Execute("ALTER TABLE tokens ADD COLUMN device_id TEXT;");
        }
        Execute("CREATE INDEX IF NOT EXISTS idx_tokens_device ON tokens(device_id);");
        // 只在升级后写版本号，避免每次启动都改文件（幂等）
        var applied = Convert.ToInt64(Scalar("PRAGMA user_version;") ?? 0L);
        if (applied != DatabaseSchema.Version)
        {
            Execute($"PRAGMA user_version = {DatabaseSchema.Version};");
        }
    }

    public string DataDir { get; }
    public string DatabasePath { get; }
    public string AssetsDir { get; }

    private bool HasColumn(string table, string column)
    {
        var rows = Query($"PRAGMA table_info({table});");
        return rows.Any(row => (row.GetValueOrDefault("name") as string) == column);
    }

    public void Execute(string sql)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }

    public int Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        lock (_gate)
        {
            using var command = CreateCommand(sql, parameters);
            return command.ExecuteNonQuery();
        }
    }

    public List<Dictionary<string, object?>> Query(string sql, params (string Name, object? Value)[] parameters)
    {
        lock (_gate)
        {
            using var command = CreateCommand(sql, parameters);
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
    }

    public object? Scalar(string sql, params (string Name, object? Value)[] parameters)
    {
        lock (_gate)
        {
            using var command = CreateCommand(sql, parameters);
            return command.ExecuteScalar();
        }
    }

    /// <summary>以 BEGIN IMMEDIATE 语义执行事务；异常时回滚并重新抛出。</summary>
    public void Transaction(Action action)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            _transaction = transaction;
            try
            {
                action();
                transaction.Commit();
            }
            catch
            {
                try
                {
                    transaction.Rollback();
                }
                catch
                {
                    // 保留原始异常
                }
                throw;
            }
            finally
            {
                _transaction = null;
            }
        }
    }

    /// <summary>用 VACUUM INTO 生成一份一致的数据库快照（路径中的单引号需转义）。</summary>
    public void VacuumInto(string destinationPath)
    {
        var escaped = destinationPath.Replace("'", "''");
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = $"VACUUM INTO '{escaped}'";
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 用备份库覆盖当前库。先 checkpoint 折叠 WAL 并关闭连接、删除 WAL/SHM，
    /// 避免旧日志在还原后的库上重放；再用 SQLite 备份 API 按页复制并重开连接。
    /// </summary>
    public void RestoreFrom(string backupDbPath)
    {
        lock (_gate)
        {
            if (_transaction is not null) throw new InvalidOperationException("还原数据库时不能处于事务中");

            Execute("PRAGMA wal_checkpoint(TRUNCATE);");
            _connection.Close();
            TryDelete(DatabasePath + "-wal");
            TryDelete(DatabasePath + "-shm");

            try
            {
                var builder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                {
                    DataSource = backupDbPath,
                    Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
                    Pooling = false
                };
                using var source = new Microsoft.Data.Sqlite.SqliteConnection(builder.ToString());
                source.Open();
                _connection.Open();
                source.BackupDatabase(_connection);
            }
            catch
            {
                // 还原失败时尽力恢复可用连接，避免后续请求全部失败。
                if (_connection.State != System.Data.ConnectionState.Open) _connection.Open();
                throw;
            }

            // 连接级 PRAGMA 需在重开后重新应用。
            Execute("PRAGMA foreign_keys = ON;");
            Execute("PRAGMA journal_mode = WAL;");
            Execute("PRAGMA wal_checkpoint(TRUNCATE);");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 文件仍被占用时忽略，连接关闭后的 checkpoint 已保证一致性
        }
    }

    private Microsoft.Data.Sqlite.SqliteCommand CreateCommand(
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = _transaction;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        return command;
    }

    public void Dispose() => _connection.Dispose();
}
