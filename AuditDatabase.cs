using Microsoft.Data.Sqlite;

namespace OcEditor.Server;

/// <summary>
/// 独立审计存储：<c>&lt;dataDir&gt;/audit.db</c>，与业务库物理分离，不进入备份/还原范围。
/// 表结构保持 append-only（仅 INSERT 与查询；保留期清理为显式维护任务）。
/// </summary>
public sealed class AuditDatabase : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly object _gate = new();

    public string DatabasePath { get; }

    public AuditDatabase(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        DatabasePath = Path.Combine(dataDir, "audit.db");
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = false
        };
        _connection = new SqliteConnection(builder.ToString());
        _connection.Open();
        Execute(AuditDatabaseSchema.Sql);
    }

    public int Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }
            return command.ExecuteNonQuery();
        }
    }

    public List<Dictionary<string, object?>> Query(string sql, params (string Name, object? Value)[] parameters)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }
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
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }
            return command.ExecuteScalar();
        }
    }

    public void Dispose() => _connection.Dispose();
}
