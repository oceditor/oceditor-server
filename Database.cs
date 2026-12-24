using OcEditor.Protocol.Generated;

namespace OcEditor.Server;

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
        AuthEpochPath = Path.Combine(dataDir, "auth-epoch");
        AuthEpoch = LoadOrCreateAuthEpoch();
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
        // 旧库在创建 v9 新索引前必须先补齐 entities 的新列，否则 Ddl 中的 CREATE INDEX 会失败
        var hasEntitiesTable = Convert.ToInt64(Scalar(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'entities';") ?? 0L) > 0;
        if (hasEntitiesTable)
        {
            foreach (var spec in DatabaseSchema.TableColumns["entities"])
            {
                if (HasColumn("entities", spec.Name)) continue;
                Execute($"ALTER TABLE entities ADD COLUMN {spec.Name} {spec.AddDefinition};");
            }
        }
        Execute(DatabaseSchema.Sql);
        // 老库兼容：补 tokens.device_id 列之后再建索引（索引不能放进首次执行的多语句脚本）
        if (!HasColumn("tokens", "device_id"))
        {
            Execute("ALTER TABLE tokens ADD COLUMN device_id TEXT;");
        }
        if (!HasColumn("tokens", "auth_epoch"))
        {
            Execute("ALTER TABLE tokens ADD COLUMN auth_epoch INTEGER NOT NULL DEFAULT 0;");
            // 升级前签发的旧令牌视为当前世代，避免升级即全员掉线
            Execute("UPDATE tokens SET auth_epoch = $epoch WHERE auth_epoch = 0;", ("$epoch", AuthEpoch));
        }
        if (!HasColumn("idempotency", "claim_token"))
        {
            Execute("ALTER TABLE idempotency ADD COLUMN claim_token TEXT;");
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
    /// <summary>不可回滚的鉴权世代号侧车文件路径（位于数据库之外，不进入备份）。</summary>
    public string AuthEpochPath { get; }
    /// <summary>当前鉴权世代号；备份还原会递增它，使备份中的旧令牌全部失效。</summary>
    public long AuthEpoch { get; private set; }

    private long LoadOrCreateAuthEpoch()
    {
        try
        {
            if (File.Exists(AuthEpochPath) &&
                long.TryParse(File.ReadAllText(AuthEpochPath).Trim(), out var parsed) && parsed > 0)
            {
                return parsed;
            }
            const long initial = 1;
            File.WriteAllText(AuthEpochPath, initial.ToString());
            return initial;
        }
        catch
        {
            return 1;
        }
    }

    /// <summary>还原备份后调用：递增并持久化世代号，所有旧令牌与在线会话必须失效。</summary>
    public long IncrementAuthEpoch()
    {
        lock (_gate)
        {
            AuthEpoch = Math.Max(1, AuthEpoch) + 1;
            var temp = AuthEpochPath + ".tmp";
            File.WriteAllText(temp, AuthEpoch.ToString());
            File.Move(temp, AuthEpochPath, overwrite: true);
            return AuthEpoch;
        }
    }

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

    /// <summary>
    /// 以 BEGIN IMMEDIATE 语义执行事务；异常时回滚并重新抛出。
    /// 支持嵌套调用：内部调用复用外层事务（由外层统一提交/回滚）。
    /// </summary>
    public void Transaction(Action action)
    {
        lock (_gate)
        {
            if (_transaction is not null)
            {
                action();
                return;
            }
            using var transaction = _connection.BeginTransaction(deferred: false);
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
