using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using OcEditor.Protocol.Generated;

namespace OcEditor.Server;

/// <summary>
/// 数据目录级备份管理，移植自 packages/oceditor-server/src/services/backup.ts：
/// 目录 backups/&lt;stamp-id&gt;/，数据库用 VACUUM INTO 快照，资产按 sha256 存入 _assets 内容寻址缓存。
/// 与 TS 的差异：资产扫描递归（本项目布局为 assets/&lt;sha前2&gt;/&lt;sha256&gt;），manifest.assets 记录相对路径。
/// </summary>
public sealed class BackupManager : IDisposable
{
    private const string DbFileName = "oceditor.db";
    private static readonly Regex BackupIdPattern = new("^[A-Za-z0-9._-]+$", RegexOptions.CultureInvariant);

    private readonly Store _store;
    private readonly string _backupDir;
    private readonly int _retain;
    private readonly object _gate = new();
    private Timer? _timer;

    public BackupManager(Store store, bool enabled, string? backupDir, double intervalHours, int retain)
    {
        _store = store;
        Enabled = enabled;
        IntervalHours = intervalHours > 0 ? intervalHours : 24;
        _retain = Math.Max(1, retain);
        _backupDir = string.IsNullOrWhiteSpace(backupDir)
            ? Path.Combine(store.DataDir, "backups")
            : backupDir!;
        Directory.CreateDirectory(_backupDir);
    }

    public bool Enabled { get; }
    public double IntervalHours { get; }

    /// <summary>backups.list 的完整结果。</summary>
    public Dictionary<string, object?> ListResult()
    {
        lock (_gate)
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["enabled"] = Enabled,
                ["intervalHours"] = IntervalHours % 1 == 0 ? (object)(long)IntervalHours : IntervalHours,
                ["retain"] = (long)_retain,
                ["backups"] = List().Select(manifest => (object?)manifest).ToList()
            };
        }
    }

    /// <summary>按 createdAt 倒序读取全部备份清单（跳过 _assets 等隐藏目录）。</summary>
    public List<Dictionary<string, object?>> List()
    {
        var manifests = new List<Dictionary<string, object?>>();
        if (!Directory.Exists(_backupDir)) return manifests;
        foreach (var dir in Directory.EnumerateDirectories(_backupDir))
        {
            var name = Path.GetFileName(dir);
            if (name.StartsWith("_", StringComparison.Ordinal)) continue;
            var manifest = ReadManifest(Path.Combine(dir, "manifest.json"));
            if (manifest is not null) manifests.Add(manifest);
        }
        return manifests
            .OrderByDescending(manifest => manifest.GetValueOrDefault("createdAt") as string ?? string.Empty,
                StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>创建备份：VACUUM INTO 数据库快照 + 递归扫描资产并写入内容寻址缓存。</summary>
    public Dictionary<string, object?> Create(string label)
    {
        lock (_gate)
        {
            var id = $"{Stamp()}-{RandomSuffix()}";
            var dir = Path.Combine(_backupDir, id);
            Directory.CreateDirectory(dir);
            var database = DbFileName;
            var dbPath = Path.Combine(dir, database);
            _store.BackupDatabaseTo(dbPath);

            var cacheDir = CacheDir();
            var assets = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (relativePath, fullPath) in ScanAssets())
            {
                string hash;
                using (var stream = File.OpenRead(fullPath))
                {
                    hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                }
                var cached = Path.Combine(cacheDir, hash);
                if (!File.Exists(cached)) File.Copy(fullPath, cached);
                assets[relativePath] = hash;
            }

            var manifest = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = id,
                ["createdAt"] = Ids.NowIso(),
                ["label"] = label,
                ["database"] = database,
                ["databaseSize"] = new FileInfo(dbPath).Length,
                ["assetCount"] = (long)assets.Count,
                ["assets"] = assets
            };
            File.WriteAllText(
                Path.Combine(dir, "manifest.json"),
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            Prune();
            return manifest;
        }
    }

    /// <summary>删除备份目录；id 只允许 [A-Za-z0-9._-]。</summary>
    public void Delete(string id)
    {
        if (!BackupIdPattern.IsMatch(id))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, "非法的备份 ID");
        }
        lock (_gate)
        {
            try
            {
                var dir = Path.Combine(_backupDir, id);
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch
            {
                // 与 TS rmSync force 一致：目录不存在或删除失败不报错
            }
        }
    }

    /// <summary>
    /// 还原备份：数据库按页覆盖（内部处理 WAL/SHM），再用 _assets 缓存重建 assets/。
    /// 调用方负责先创建 pre-restore 备份。
    /// </summary>
    public Dictionary<string, object?> ApplyRestore(string id)
    {
        lock (_gate)
        {
            var manifest = List().FirstOrDefault(item => (item.GetValueOrDefault("id") as string) == id);
            if (manifest is null)
            {
                throw new RpcException(ProtocolConstants.ErrorIds.RestoreFailed, $"备份不存在：{id}");
            }
            var databaseName = manifest.GetValueOrDefault("database") as string ?? DbFileName;
            // 清单里的数据库文件名只允许基名，防止被篡改的 manifest 指向备份目录之外
            if (databaseName.Length == 0 || Path.GetFileName(databaseName) != databaseName || databaseName.Contains(".."))
            {
                throw new RpcException(ProtocolConstants.ErrorIds.RestoreFailed, $"非法的备份清单数据库路径：{id}");
            }
            var source = Path.Combine(_backupDir, id, databaseName);
            if (!File.Exists(source))
            {
                throw new RpcException(ProtocolConstants.ErrorIds.RestoreFailed, $"备份文件缺失：{id}");
            }

            _store.RestoreDatabaseFrom(source);
            RestoreAssets(manifest);
            return manifest;
        }
    }

    /// <summary>启动定时备份；失败吞掉并等待下一轮。</summary>
    public void Schedule()
    {
        if (!Enabled) return;
        var interval = TimeSpan.FromHours(Math.Max(1, IntervalHours));
        _timer = new Timer(_ =>
        {
            try
            {
                Create("scheduled");
            }
            catch
            {
                // 定时备份失败时等待下一轮
            }
        }, null, interval, interval);
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }

    // ----------------------------------------------------------------- helpers

    private void RestoreAssets(Dictionary<string, object?> manifest)
    {
        var assetsDir = Path.GetFullPath(_store.AssetsDir);
        try
        {
            if (Directory.Exists(assetsDir)) Directory.Delete(assetsDir, true);
        }
        catch
        {
            // 目录被占用时继续尝试逐文件覆盖
        }
        Directory.CreateDirectory(assetsDir);

        if (manifest.GetValueOrDefault("assets") is not Dictionary<string, object?> assets) return;
        var cacheDir = CacheDir();
        foreach (var (relativePath, value) in assets)
        {
            if (value is not string hash || hash.Length == 0) continue;
            var cached = Path.Combine(cacheDir, hash);
            if (!File.Exists(cached)) continue;
            var target = Path.GetFullPath(
                Path.Combine(assetsDir, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            // 防御清单中的路径穿越
            if (!target.StartsWith(assetsDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(cached, target, true);
        }
    }

    /// <summary>递归扫描 assets/，返回 (相对路径含 /, 磁盘完整路径)。</summary>
    private IEnumerable<(string RelativePath, string FullPath)> ScanAssets()
    {
        var root = _store.AssetsDir;
        if (!Directory.Exists(root)) yield break;
        foreach (var fullPath in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, fullPath).Replace(Path.DirectorySeparatorChar, '/');
            yield return (relative, fullPath);
        }
    }

    /// <summary>只清理 auto/scheduled 备份，保留最近 retain 个。</summary>
    private void Prune()
    {
        var automatic = List()
            .Where(manifest => manifest.GetValueOrDefault("label") is "auto" or "scheduled")
            .Skip(_retain);
        foreach (var manifest in automatic)
        {
            var id = manifest.GetValueOrDefault("id") as string;
            if (!string.IsNullOrEmpty(id)) Delete(id!);
        }
    }

    private string CacheDir()
    {
        var dir = Path.Combine(_backupDir, "_assets");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static Dictionary<string, object?>? ReadManifest(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonValues.Parse(File.ReadAllText(path)) as Dictionary<string, object?>;
        }
        catch
        {
            return null;
        }
    }

    private static string Stamp() => Ids.NowIso().Replace(":", "-").Replace(".", "-");

    private static string RandomSuffix() => Guid.NewGuid().ToString("N")[..4];
}
