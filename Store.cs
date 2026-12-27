using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using OcEditor.Protocol.Generated;

namespace OcEditor.Server;

/// <summary>携带协议错误码的业务异常，由会话层转换为 RES(statusCode)。</summary>
public sealed class RpcException : Exception
{
    public ushort Code { get; }
    public object? Details { get; }

    public RpcException(ushort code, string message, object? details = null) : base(message)
    {
        Code = code;
        Details = details;
    }
}

/// <summary>工程领域存储：SQLite 读写与 TS 版 SqliteStore 语义保持一致。</summary>
public sealed partial class Store : IDisposable
{
    private const string DefaultBranchName = "main";
    private const int HistoryLimit = 300;
    private const int HistoryMaxChanges = 500;
    private const int HistoryMaxBytes = 256 * 1024;

    private static readonly string[] BranchColors =
    {
        "#6366f1", "#0ea5e9", "#10b981", "#f59e0b", "#ef4444", "#8b5cf6", "#ec4899", "#14b8a6"
    };

    private static readonly Dictionary<string, string> KindToCollection = new(StringComparer.Ordinal)
    {
        ["character"] = "characters",
        ["worldEntry"] = "worldEntries",
        ["relation"] = "relations",
        ["event"] = "events",
        ["map"] = "maps",
        ["document"] = "documents",
        ["work"] = "works",
        ["workNode"] = "workNodes",
        ["currency"] = "currencies",
        ["chartTemplate"] = "chartTemplates",
        ["chart"] = "charts"
    };

    private static readonly string[] Collections =
    {
        "characters", "worldEntries", "relations", "events", "maps", "documents",
        "works", "workNodes", "currencies", "chartTemplates", "charts"
    };

    private readonly Database _db;

    public Store(string dataDir)
    {
        _db = new Database(dataDir);
    }

    public void Dispose() => _db.Dispose();

    public string DataDir => _db.DataDir;
    public string AssetsDir => _db.AssetsDir;

    /// <summary>账号与会话直接复用同一个连接，避免多连接写锁竞争。</summary>
    internal Database Db => _db;

    // ---------------------------------------------------------------- backups

    /// <summary>生成数据库一致性快照（VACUUM INTO），供备份管理器使用。</summary>
    public void BackupDatabaseTo(string destinationPath) => _db.VacuumInto(destinationPath);

    /// <summary>用指定备份库覆盖当前数据库，并处理 WAL/SHM。</summary>
    public void RestoreDatabaseFrom(string backupDbPath) => _db.RestoreFrom(backupDbPath);

    // ---------------------------------------------------------------- projects

    public List<object?> ListProjects(bool trash)
    {
        var where = trash ? "p.deleted_at IS NOT NULL" : "p.deleted_at IS NULL";
        var order = trash ? "p.deleted_at DESC" : "p.updated_at DESC";
        var rows = _db.Query($"""
            SELECT p.*, (SELECT COUNT(*) FROM entities e WHERE e.project_id = p.id AND e.kind NOT IN ('work','workNode')) AS entity_count
            FROM projects p WHERE {where} ORDER BY {order}
            """);
        return rows.Select(row => (object?)ToProjectMeta(row)).ToList();
    }

    public object CreateProject(string name, string description)
    {
        var id = Ids.New("prj");
        var now = Ids.NowIso();
        var trimmed = name.Trim();
        var finalName = trimmed.Length > 0 ? trimmed : "未命名工程";
        _db.Execute(
            """
            INSERT INTO projects
              (id, name, description, cover_asset_id, format_version, revision, settings_json, created_at, updated_at, deleted_at)
            VALUES ($id, $name, $description, NULL, 1, 1, $settings, $createdAt, $updatedAt, NULL)
            """,
            ("$id", id),
            ("$name", finalName),
            ("$description", description),
            ("$settings", ProjectDefaults.SettingsJson),
            ("$createdAt", now),
            ("$updatedAt", now));
        ContentSupport.EnsureProjectContent(_db, id, now);

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = id,
            ["name"] = finalName,
            ["description"] = description,
            ["formatVersion"] = 1L,
            ["revision"] = 1L,
            ["createdAt"] = now,
            ["updatedAt"] = now,
            ["entityCount"] = 0L
        };
    }

    public object GetProject(string id, string? contentMode = null)
    {
        var row = RequireProject(id);
        ContentSupport.EnsureProjectContent(_db, id);
        var metadata = string.Equals(contentMode, "metadata", StringComparison.Ordinal);
        var entities = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var collection in Collections) entities[collection] = new List<object?>();

        var entityRows = _db.Query(
            "SELECT kind, data_json FROM entities WHERE project_id = $id ORDER BY rowid",
            ("$id", id));
        foreach (var entityRow in entityRows)
        {
            var kind = RowString(entityRow, "kind");
            if (!KindToCollection.TryGetValue(kind, out var collection)) continue;
            var parsed = JsonValues.Parse(RowString(entityRow, "data_json"));
            if (metadata && parsed is Dictionary<string, object?> entityMap)
            {
                if (kind == "document")
                {
                    entityMap["content"] = new Dictionary<string, object?> { ["type"] = "doc", ["content"] = new List<object?>() };
                    entityMap["contentText"] = string.Empty;
                }
                else if (kind == "worldEntry")
                {
                    entityMap["body"] = new Dictionary<string, object?> { ["type"] = "doc", ["content"] = new List<object?>() };
                    entityMap["bodyText"] = string.Empty;
                }
                else if (kind == "currency")
                {
                    // 货币只裁正文，不裁实体本身：workNode 会引用它，缺了会让前端数据检查误判并自动修复删节点
                    entityMap["body"] = new Dictionary<string, object?> { ["type"] = "doc", ["content"] = new List<object?>() };
                    entityMap["bodyText"] = string.Empty;
                }
            }
            ((List<object?>)entities[collection]!).Add(parsed);
        }

        var assetRows = _db.Query(
            "SELECT * FROM assets WHERE project_id = $id ORDER BY created_at",
            ("$id", id));

        var result = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["formatVersion"] = 1L,
            ["id"] = RowString(row, "id"),
            ["name"] = RowString(row, "name"),
            ["description"] = RowString(row, "description")
        };
        var cover = row.GetValueOrDefault("cover_asset_id") as string;
        if (!string.IsNullOrEmpty(cover)) result["coverAssetId"] = cover;
        result["settings"] = JsonValues.Parse(RowString(row, "settings_json"));
        result["entities"] = entities;
        result["assetIndex"] = assetRows.Select(item => (object?)ToAssetMeta(item)).ToList();
        result["createdAt"] = RowString(row, "created_at");
        result["updatedAt"] = RowString(row, "updated_at");
        result["revision"] = RowLong(row, "revision");
        var deletedAt = row.GetValueOrDefault("deleted_at") as string;
        if (!string.IsNullOrEmpty(deletedAt)) result["deletedAt"] = deletedAt;
        return result;
    }

    /// <summary>PATCH 语义：可带 baseRevision 做乐观锁校验。</summary>
    public object PatchProject(
        string id,
        string? name,
        string? description,
        object? coverAssetId,
        bool hasCoverAssetId,
        long? baseRevision)
    {
        return _db.Transaction(() =>
        {
            var row = RequireProject(id);
            var revision = RowLong(row, "revision");
            if (baseRevision is not null && baseRevision.Value != revision)
            {
                throw new RpcException(ProtocolConstants.ErrorIds.RevisionConflict,
                    "版本冲突：数据已被其他窗口修改",
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["expectedRevision"] = baseRevision.Value,
                        ["currentRevision"] = revision
                    });
            }

            var nextRevision = revision + 1;
            var updatedAt = Ids.NowIso();
            var finalName = string.IsNullOrWhiteSpace(name) ? RowString(row, "name") : name!.Trim();
            var finalDescription = description ?? RowString(row, "description");
            var finalCover = hasCoverAssetId
                ? coverAssetId as string
                : row.GetValueOrDefault("cover_asset_id") as string;

            _db.Execute(
                """
                UPDATE projects SET name = $name, description = $description, cover_asset_id = $cover,
                  revision = $revision, updated_at = $updatedAt WHERE id = $id
                """,
                ("$name", finalName),
                ("$description", finalDescription),
                ("$cover", finalCover),
                ("$revision", nextRevision),
                ("$updatedAt", updatedAt),
                ("$id", id));

            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["revision"] = nextRevision,
                ["updatedAt"] = updatedAt
            };
        });
    }

    public void DeleteProject(string id)
    {
        var row = RequireProject(id);
        var now = Ids.NowIso();
        _db.Execute(
            "UPDATE projects SET deleted_at = $deletedAt, updated_at = $updatedAt, revision = $revision WHERE id = $id",
            ("$deletedAt", now),
            ("$updatedAt", now),
            ("$revision", RowLong(row, "revision") + 1),
            ("$id", id));
    }

    public void RestoreProject(string id)
    {
        var row = RequireProject(id);
        var now = Ids.NowIso();
        _db.Execute(
            "UPDATE projects SET deleted_at = NULL, updated_at = $updatedAt, revision = $revision WHERE id = $id",
            ("$updatedAt", now),
            ("$revision", RowLong(row, "revision") + 1),
            ("$id", id));
    }

    public void PurgeProject(string id)
    {
        RequireProject(id);
        var assets = _db.Query("SELECT rel_path FROM assets WHERE project_id = $id", ("$id", id));
        _db.Transaction(() => DeleteProjectRows(id));
        foreach (var asset in assets)
        {
            var relPath = asset.GetValueOrDefault("rel_path") as string;
            if (string.IsNullOrEmpty(relPath)) continue;
            try
            {
                var path = ResolveAssetPath(relPath!);
                if (path is not null && File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // 文件被占用时留给后续清理
            }
        }
    }

    // ------------------------------------------------------------------ commit

    public object UpdateSettings(string id, Dictionary<string, object?> settings, long? baseRevision)
    {
        var row = RequireProject(id);
        var batch = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["baseRevision"] = baseRevision ?? RowLong(row, "revision"),
            ["puts"] = new List<object?>(),
            ["deletes"] = new List<object?>(),
            ["settings"] = settings,
            ["commit"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["source"] = "settings" }
        };
        return Commit(id, batch);
    }

    public object Commit(string id, Dictionary<string, object?> batch)
    {
        var baseRevision = RequireLong(batch.GetValueOrDefault("baseRevision"), "baseRevision 必须是整数");
        var puts = AsList(batch.GetValueOrDefault("puts"), "puts 与 deletes 必须是数组");
        var deletes = AsList(batch.GetValueOrDefault("deletes"), "puts 与 deletes 必须是数组");

        var parsedPuts = new List<(string Kind, Dictionary<string, object?> Entity)>();
        foreach (var item in puts)
        {
            var record = AsMap(item, "put 项必须是对象");
            var kind = record.GetValueOrDefault("kind") as string ?? string.Empty;
            if (!KindToCollection.ContainsKey(kind))
            {
                throw new RpcException(ProtocolConstants.ErrorIds.InvalidKind, "未知的实体类型",
                    new Dictionary<string, object?>(StringComparer.Ordinal) { ["kind"] = kind });
            }
            var entity = AsMap(record.GetValueOrDefault("entity"), "实体必须是对象");
            if (entity.GetValueOrDefault("id") is not string entityId || entityId.Length == 0)
            {
                throw new RpcException(ProtocolConstants.ErrorIds.InvalidEntity, "实体缺少 id",
                    new Dictionary<string, object?>(StringComparer.Ordinal) { ["kind"] = kind });
            }
            parsedPuts.Add((kind, entity));
        }

        var parsedDeletes = new List<(string Kind, string Id)>();
        foreach (var item in deletes)
        {
            var record = AsMap(item, "delete 项必须是对象");
            var kind = record.GetValueOrDefault("kind") as string ?? string.Empty;
            var entityId = record.GetValueOrDefault("id") as string ?? string.Empty;
            if (!KindToCollection.ContainsKey(kind) || entityId.Length == 0)
            {
                throw new RpcException(ProtocolConstants.ErrorIds.InvalidDelete,
                    "删除项缺少合法的 kind 或 id",
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["kind"] = kind,
                        ["id"] = entityId
                    });
            }
            parsedDeletes.Add((kind, entityId));
        }

        var settings = batch.GetValueOrDefault("settings") as Dictionary<string, object?>;
        var projectPatch = batch.GetValueOrDefault("project") as Dictionary<string, object?>;
        var commitMeta = batch.GetValueOrDefault("commit") as Dictionary<string, object?>;
        var branchId = (commitMeta?.GetValueOrDefault("branchId") as string) ??
                       (batch.GetValueOrDefault("branchId") as string);

        return _db.Transaction(() =>
        {
            var row = RequireProject(id);
            var currentRevision = RowLong(row, "revision");
            if (currentRevision != baseRevision)
            {
                throw new RpcException(ProtocolConstants.ErrorIds.RevisionConflict,
                    "版本冲突：数据已被其他窗口修改",
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["expectedRevision"] = baseRevision,
                        ["currentRevision"] = currentRevision
                    });
            }

            var revision = currentRevision + 1;
            var committedAt = Ids.NowIso();

            ContentSupport.EnsureProjectContent(_db, id, committedAt);
            foreach (var (kind, entity) in parsedPuts)
            {
                entity["revision"] = revision;
                entity["updatedAt"] = committedAt;
                var entityId = (string)entity["id"]!;
                _db.Execute(
                    """
                    INSERT INTO entities (project_id, kind, id, data_json, text_blob, revision, updated_at)
                    VALUES ($projectId, $kind, $id, $data, $text, $revision, $updatedAt)
                    ON CONFLICT(project_id, kind, id) DO UPDATE SET
                      data_json = excluded.data_json,
                      text_blob = excluded.text_blob,
                      revision = excluded.revision,
                      updated_at = excluded.updated_at
                    """,
                    ("$projectId", id),
                    ("$kind", kind),
                    ("$id", entityId),
                    ("$data", JsonValues.Stringify(entity)),
                    ("$text", ContentSupport.BuildEntityText(kind, entity)),
                    ("$revision", revision),
                    ("$updatedAt", committedAt));
                ContentSupport.RefreshEntityColumnsAndLinks(_db, id, kind, entityId, entity);
            }

            foreach (var (kind, entityId) in parsedDeletes)
            {
                _db.Execute(
                    "DELETE FROM entities WHERE project_id = $projectId AND kind = $kind AND id = $id",
                    ("$projectId", id),
                    ("$kind", kind),
                    ("$id", entityId));
                ContentSupport.ReplaceEntityLinks(_db, id, kind, entityId, null);
            }

            var settingsJson = RowString(row, "settings_json");
            if (settings is not null)
            {
                var merged = JsonValues.Parse(settingsJson) as Dictionary<string, object?> ??
                             new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (key, value) in settings) merged[key] = value;
                settingsJson = JsonValues.Stringify(merged);
            }

            var name = RowString(row, "name");
            if (projectPatch?.GetValueOrDefault("name") is string patchedName && patchedName.Trim().Length > 0)
            {
                name = patchedName.Trim();
            }
            var description = projectPatch?.TryGetValue("description", out var patchedDescription) == true
                ? patchedDescription as string ?? RowString(row, "description")
                : RowString(row, "description");
            object? coverAssetId = row.GetValueOrDefault("cover_asset_id");
            if (projectPatch is not null && projectPatch.TryGetValue("coverAssetId", out var patchedCover))
            {
                coverAssetId = patchedCover;
            }

            _db.Execute(
                """
                UPDATE projects SET name = $name, description = $description, cover_asset_id = $cover,
                  settings_json = $settings, revision = $revision, updated_at = $updatedAt WHERE id = $id
                """,
                ("$name", name),
                ("$description", description),
                ("$cover", coverAssetId),
                ("$settings", settingsJson),
                ("$revision", revision),
                ("$updatedAt", committedAt),
                ("$id", id));

            InsertCommit(BuildCommitRecord(id, revision, committedAt, parsedPuts, parsedDeletes, settings,
                projectPatch, commitMeta, branchId));
            TouchBranch(id, branchId, revision, currentRevision);

            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["revision"] = revision,
                ["committedAt"] = committedAt
            };
        });
    }

    private void InsertCommit(Dictionary<string, object?> record)
    {
        var projectId = (string)record["projectId"]!;
        _db.Execute(
            """
            INSERT INTO commits
              (id, project_id, revision, source, label, branch_id, created_at, summary_json, changes_json, truncated)
            VALUES ($id, $projectId, $revision, $source, $label, $branchId, $createdAt, $summary, $changes, $truncated)
            """,
            ("$id", record["id"]),
            ("$projectId", projectId),
            ("$revision", record["revision"]),
            ("$source", record["source"]),
            ("$label", record.GetValueOrDefault("label")),
            ("$branchId", record.GetValueOrDefault("branchId")),
            ("$createdAt", record["createdAt"]),
            ("$summary", JsonValues.Stringify(record["summary"])),
            ("$changes", JsonValues.Stringify(record["changes"])),
            ("$truncated", (bool)record["truncated"]! ? 1 : 0));

        _db.Execute(
            """
            DELETE FROM commits WHERE project_id = $projectId AND id NOT IN (
              SELECT id FROM commits WHERE project_id = $projectId ORDER BY created_at DESC, id DESC LIMIT $limit
            )
            """,
            ("$projectId", projectId),
            ("$limit", (long)HistoryLimit));
    }

    private Dictionary<string, object?> BuildCommitRecord(
        string projectId,
        long revision,
        string createdAt,
        List<(string Kind, Dictionary<string, object?> Entity)> puts,
        List<(string Kind, string Id)> deletes,
        Dictionary<string, object?>? settings,
        Dictionary<string, object?>? projectPatch,
        Dictionary<string, object?>? commitMeta,
        string? branchId)
    {
        var source = commitMeta?.GetValueOrDefault("source") as string ?? "local";
        List<object?> changes;
        if (commitMeta?.GetValueOrDefault("changes") is List<object?> provided)
        {
            changes = provided;
        }
        else
        {
            changes = new List<object?>();
            foreach (var (kind, entity) in puts)
            {
                changes.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["kind"] = kind,
                    ["id"] = entity.GetValueOrDefault("id"),
                    ["label"] = EntityLabel(kind, entity),
                    ["action"] = "modified"
                });
            }
            foreach (var (kind, entityId) in deletes)
            {
                changes.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["kind"] = kind,
                    ["id"] = entityId,
                    ["label"] = entityId,
                    ["action"] = "removed"
                });
            }
            if (settings is not null)
            {
                changes.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["kind"] = "settings",
                    ["id"] = "settings",
                    ["label"] = "工程设置",
                    ["action"] = "modified"
                });
            }
            if (projectPatch is not null)
            {
                changes.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["kind"] = "meta",
                    ["id"] = "meta",
                    ["label"] = "工程信息",
                    ["action"] = "modified"
                });
            }
        }

        var limited = LimitChanges(changes);
        var record = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = Ids.New("cmt"),
            ["projectId"] = projectId,
            ["revision"] = revision,
            ["source"] = source
        };
        if (commitMeta?.GetValueOrDefault("label") is string label && label.Length > 0) record["label"] = label;
        if (!string.IsNullOrEmpty(branchId)) record["branchId"] = branchId;
        record["createdAt"] = createdAt;
        record["summary"] = CountChanges(limited.Changes);
        record["changes"] = limited.Changes;
        record["truncated"] = limited.Truncated;
        return record;
    }

    private static (List<object?> Changes, bool Truncated) LimitChanges(List<object?> changes)
    {
        var truncated = changes.Count > HistoryMaxChanges;
        var list = truncated ? changes.Take(HistoryMaxChanges).ToList() : new List<object?>(changes);
        var encoded = System.Text.Encoding.UTF8.GetByteCount(JsonValues.Stringify(list));
        while (list.Count > 1 && encoded > HistoryMaxBytes)
        {
            list = list.Take(Math.Max(1, list.Count / 2)).ToList();
            truncated = true;
            encoded = System.Text.Encoding.UTF8.GetByteCount(JsonValues.Stringify(list));
        }
        return (list, truncated);
    }

    private static Dictionary<string, object?> CountChanges(List<object?> changes)
    {
        var summary = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["added"] = 0L,
            ["removed"] = 0L,
            ["modified"] = 0L,
            ["byKind"] = new Dictionary<string, object?>(StringComparer.Ordinal)
        };
        var byKind = (Dictionary<string, object?>)summary["byKind"]!;
        foreach (var item in changes)
        {
            if (item is not Dictionary<string, object?> change) continue;
            var action = change.GetValueOrDefault("action") as string;
            if (action is not ("added" or "removed" or "modified")) continue;
            var kind = change.GetValueOrDefault("kind") as string ?? string.Empty;
            summary[action] = (long)summary[action]! + 1;
            if (byKind.GetValueOrDefault(kind) is not Dictionary<string, object?> bucket)
            {
                bucket = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["added"] = 0L,
                    ["removed"] = 0L,
                    ["modified"] = 0L
                };
                byKind[kind] = bucket;
            }
            bucket[action] = (long)bucket[action]! + 1;
        }
        return summary;
    }

    private void TouchBranch(string projectId, string? branchId, long revision, long previousRevision)
    {
        Dictionary<string, object?>? target = null;
        if (!string.IsNullOrEmpty(branchId))
        {
            target = First(_db.Query(
                "SELECT * FROM branches WHERE id = $id AND project_id = $projectId",
                ("$id", branchId), ("$projectId", projectId)));
        }
        target ??= First(_db.Query(
            """
            SELECT * FROM branches WHERE project_id = $projectId AND deleted_at IS NULL AND head_revision = $revision
            ORDER BY created_at LIMIT 1
            """,
            ("$projectId", projectId), ("$revision", previousRevision)));
        target ??= First(_db.Query(
            "SELECT * FROM branches WHERE project_id = $projectId AND deleted_at IS NULL AND name = $name",
            ("$projectId", projectId), ("$name", DefaultBranchName)));

        if (target is null)
        {
            var branch = NewDefaultBranch(projectId, revision);
            _db.Execute(
                """
                INSERT INTO branches
                  (id, project_id, name, color, head_revision, head_snapshot_id, base_revision, created_at, updated_at, deleted_at)
                VALUES ($id, $projectId, $name, $color, $head, NULL, $base, $createdAt, $updatedAt, NULL)
                """,
                ("$id", branch["id"]),
                ("$projectId", projectId),
                ("$name", branch["name"]),
                ("$color", branch["color"]),
                ("$head", branch["headRevision"]),
                ("$base", branch["baseRevision"]),
                ("$createdAt", branch["createdAt"]),
                ("$updatedAt", branch["updatedAt"]));
            return;
        }

        _db.Execute(
            "UPDATE branches SET head_revision = $revision, updated_at = $updatedAt WHERE id = $id",
            ("$revision", revision),
            ("$updatedAt", Ids.NowIso()),
            ("$id", RowString(target, "id")));
    }

    // ----------------------------------------------------------------- history

    public List<object?> ListCommits(string projectId, int limit, string? before, string? branchId)
    {
        RequireProject(projectId);
        var branchClause = string.IsNullOrEmpty(branchId) ? string.Empty : " AND branch_id = $branchId";

        List<Dictionary<string, object?>> rows;
        if (string.IsNullOrEmpty(before))
        {
            rows = _db.Query(
                $"""
                SELECT * FROM commits WHERE project_id = $projectId{branchClause}
                ORDER BY created_at DESC, id DESC LIMIT $limit
                """,
                ("$projectId", projectId),
                ("$branchId", branchId),
                ("$limit", (long)limit));
        }
        else
        {
            var cursor = First(_db.Query(
                "SELECT created_at, id FROM commits WHERE id = $id AND project_id = $projectId",
                ("$id", before), ("$projectId", projectId)));
            if (cursor is null) return new List<object?>();
            var cursorCreatedAt = RowString(cursor, "created_at");
            var cursorId = RowString(cursor, "id");
            rows = _db.Query(
                $"""
                SELECT * FROM commits WHERE project_id = $projectId{branchClause}
                  AND (created_at < $createdAt OR (created_at = $createdAt AND id < $id))
                ORDER BY created_at DESC, id DESC LIMIT $limit
                """,
                ("$projectId", projectId),
                ("$branchId", branchId),
                ("$createdAt", cursorCreatedAt),
                ("$id", cursorId),
                ("$limit", (long)limit));
        }

        return rows.Select(row =>
        {
            var record = ToCommitRecord(row);
            record.Remove("changes");
            return (object?)record;
        }).ToList();
    }

    public object ReadCommit(string projectId, string commitId)
    {
        var row = First(_db.Query(
            "SELECT * FROM commits WHERE id = $id AND project_id = $projectId",
            ("$id", commitId), ("$projectId", projectId)));
        if (row is null) throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"未找到推送记录：{commitId}");
        return ToCommitRecord(row);
    }

    public List<object?> ListBranches(string projectId)
    {
        return EnsureBranches(projectId).Select(row => (object?)ToBranch(row)).ToList();
    }

    private List<Dictionary<string, object?>> EnsureBranches(string projectId)
    {
        var rows = _db.Query(
            "SELECT * FROM branches WHERE project_id = $projectId AND deleted_at IS NULL ORDER BY created_at",
            ("$projectId", projectId));
        if (rows.Count > 0) return rows;

        var project = RequireProject(projectId);
        var branch = NewDefaultBranch(projectId, RowLong(project, "revision"));
        _db.Execute(
            """
            INSERT INTO branches
              (id, project_id, name, color, head_revision, head_snapshot_id, base_revision, created_at, updated_at, deleted_at)
            VALUES ($id, $projectId, $name, $color, $head, NULL, $base, $createdAt, $updatedAt, NULL)
            """,
            ("$id", branch["id"]),
            ("$projectId", projectId),
            ("$name", branch["name"]),
            ("$color", branch["color"]),
            ("$head", branch["headRevision"]),
            ("$base", branch["baseRevision"]),
            ("$createdAt", branch["createdAt"]),
            ("$updatedAt", branch["updatedAt"]));

        return _db.Query(
            "SELECT * FROM branches WHERE project_id = $projectId AND deleted_at IS NULL ORDER BY created_at",
            ("$projectId", projectId));
    }

    private static Dictionary<string, object?> NewDefaultBranch(string projectId, long revision)
    {
        var now = Ids.NowIso();
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = Ids.New("brc"),
            ["name"] = DefaultBranchName,
            ["color"] = BranchColors[0],
            ["headRevision"] = revision,
            ["baseRevision"] = revision,
            ["createdAt"] = now,
            ["updatedAt"] = now
        };
    }

    // --------------------------------------------------------------- snapshots

    public List<object?> ListSnapshots(string projectId)
    {
        RequireProject(projectId);
        var rows = _db.Query(
            "SELECT * FROM snapshots WHERE project_id = $projectId ORDER BY created_at DESC",
            ("$projectId", projectId));
        return rows.Select(row => (object?)ToSnapshotMeta(row)).ToList();
    }

    // ------------------------------------------------------------ search cache

    public object? ReadSearchCache(string projectId)
    {
        var row = First(_db.Query(
            "SELECT * FROM search_caches WHERE project_id = $projectId",
            ("$projectId", projectId)));
        if (row is null) return null;
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["projectId"] = RowString(row, "project_id"),
            ["revision"] = RowLong(row, "revision"),
            ["docCount"] = RowLong(row, "doc_count"),
            ["payload"] = RowString(row, "payload"),
            ["updatedAt"] = RowString(row, "updated_at")
        };
    }

    public void WriteSearchCache(Dictionary<string, object?> record)
    {
        var projectId = record.GetValueOrDefault("projectId") as string ?? string.Empty;
        if (projectId.Length == 0 || !ProjectExists(projectId))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.NotFound, "工程不存在");
        }
        _db.Execute(
            """
            INSERT INTO search_caches (project_id, revision, doc_count, payload, updated_at)
            VALUES ($projectId, $revision, $docCount, $payload, $updatedAt)
            ON CONFLICT(project_id) DO UPDATE SET
              revision = excluded.revision,
              doc_count = excluded.doc_count,
              payload = excluded.payload,
              updated_at = excluded.updated_at
            """,
            ("$projectId", projectId),
            ("$revision", RequireLong(record.GetValueOrDefault("revision"), "revision 必须是整数")),
            ("$docCount", RequireLong(record.GetValueOrDefault("docCount"), "docCount 必须是整数")),
            ("$payload", record.GetValueOrDefault("payload") as string ?? string.Empty),
            ("$updatedAt", record.GetValueOrDefault("updatedAt") as string ?? Ids.NowIso()));
    }

    // ------------------------------------------------------------- branch write

    public object CreateBranch(string projectId, string name, string? color)
    {
        var project = RequireProject(projectId);
        var rows = EnsureBranches(projectId);
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidBranch, "分支名称不能为空");
        }
        if (rows.Any(row => RowString(row, "name") == trimmed))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidBranch, $"分支「{trimmed}」已存在");
        }

        var snapshot = CreateSnapshot(projectId, $"分支 {trimmed} 起点", "branch-base");
        var now = Ids.NowIso();
        var revision = RowLong(project, "revision");
        var branch = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = Ids.New("brc"),
            ["projectId"] = projectId,
            ["name"] = trimmed,
            ["color"] = color ?? BranchColor(trimmed),
            ["headRevision"] = revision,
            ["headSnapshotId"] = snapshot.GetValueOrDefault("id"),
            ["baseRevision"] = revision,
            ["createdAt"] = now,
            ["updatedAt"] = now
        };

        _db.Execute(
            """
            INSERT INTO branches
              (id, project_id, name, color, head_revision, head_snapshot_id, base_revision, created_at, updated_at, deleted_at)
            VALUES ($id, $projectId, $name, $color, $head, $snapshot, $base, $createdAt, $updatedAt, NULL)
            """,
            ("$id", branch["id"]),
            ("$projectId", projectId),
            ("$name", branch["name"]),
            ("$color", branch["color"]),
            ("$head", branch["headRevision"]),
            ("$snapshot", branch["headSnapshotId"]),
            ("$base", branch["baseRevision"]),
            ("$createdAt", branch["createdAt"]),
            ("$updatedAt", branch["updatedAt"]));
        return branch;
    }

    public object UpdateBranch(string projectId, string branchId, string? name, string? color)
    {
        var rows = EnsureBranches(projectId);
        var branch = rows.FirstOrDefault(row => RowString(row, "id") == branchId) ??
                     throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"未找到分支：{branchId}");
        var finalName = string.IsNullOrWhiteSpace(name) ? RowString(branch, "name") : name!.Trim();
        if (rows.Any(row => RowString(row, "id") != branchId && RowString(row, "name") == finalName))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidBranch, $"分支「{finalName}」已存在");
        }
        var finalColor = color ?? RowString(branch, "color");
        var updatedAt = Ids.NowIso();
        _db.Execute(
            "UPDATE branches SET name = $name, color = $color, updated_at = $updatedAt WHERE id = $id",
            ("$name", finalName),
            ("$color", finalColor),
            ("$updatedAt", updatedAt),
            ("$id", branchId));
        branch["name"] = finalName;
        branch["color"] = finalColor;
        branch["updatedAt"] = updatedAt;
        return ToBranch(branch);
    }

    public void DeleteBranch(string projectId, string branchId)
    {
        var rows = EnsureBranches(projectId);
        var branch = rows.FirstOrDefault(row => RowString(row, "id") == branchId) ??
                     throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"未找到分支：{branchId}");
        if (RowString(branch, "name") == DefaultBranchName)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidBranch, "默认分支不可删除");
        }
        if (rows.Count <= 1)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidBranch, "至少保留一个分支");
        }
        var now = Ids.NowIso();
        _db.Execute(
            "UPDATE branches SET deleted_at = $deletedAt, updated_at = $updatedAt WHERE id = $id",
            ("$deletedAt", now),
            ("$updatedAt", now),
            ("$id", branchId));
    }

    public object SwitchBranch(string projectId, string branchId)
    {
        var project = (Dictionary<string, object?>)GetProject(projectId);
        var row = RequireProject(projectId);
        var revision = RowLong(row, "revision");
        var rows = EnsureBranches(projectId);
        var target = rows.FirstOrDefault(item => RowString(item, "id") == branchId) ??
                     throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"未找到分支：{branchId}");
        var current = rows.FirstOrDefault(item => RowLong(item, "head_revision") == revision) ??
                      rows.FirstOrDefault(item => RowString(item, "name") == DefaultBranchName) ??
                      target;
        if (RowString(current, "id") == RowString(target, "id"))
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["revision"] = revision,
                ["committedAt"] = Ids.NowIso()
            };
        }

        var leaving = CreateSnapshot(projectId, $"离开分支 {RowString(current, "name")}", "branch-base");
        _db.Execute(
            "UPDATE branches SET head_snapshot_id = $snapshot, head_revision = $revision, updated_at = $updatedAt WHERE id = $id",
            ("$snapshot", leaving.GetValueOrDefault("id")),
            ("$revision", revision),
            ("$updatedAt", Ids.NowIso()),
            ("$id", RowString(current, "id")));

        var headSnapshotId = RowString(target, "head_snapshot_id");
        if (headSnapshotId.Length == 0)
        {
            var now = Ids.NowIso();
            _db.Transaction(() =>
            {
                InsertCommit(BuildCommitRecord(
                    projectId,
                    revision,
                    now,
                    new List<(string, Dictionary<string, object?>)>(),
                    new List<(string, string)>(),
                    null,
                    null,
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["source"] = "branch-switch",
                        ["label"] = $"切换到 {RowString(target, "name")}"
                    },
                    RowString(target, "id")));
                _db.Execute(
                    "UPDATE branches SET head_revision = $revision, updated_at = $updatedAt WHERE id = $id",
                    ("$revision", revision),
                    ("$updatedAt", now),
                    ("$id", RowString(target, "id")));
            });
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["revision"] = revision,
                ["committedAt"] = now
            };
        }

        var restored = (Dictionary<string, object?>)ReadSnapshot(projectId, headSnapshotId);
        return _db.Transaction(() =>
        {
            return ApplyProjectRestore(
                projectId,
                project,
                restored,
                "branch-switch",
                RowString(target, "id"),
                $"切换到 {RowString(target, "name")}");
        });
    }

    // ----------------------------------------------------------- snapshot write

    public Dictionary<string, object?> CreateSnapshot(string projectId, string? label, string kind = "manual")
    {
        var project = (Dictionary<string, object?>)GetProject(projectId);
        var payload = Gzip(JsonValues.Stringify(project));
        var createdAt = Ids.NowIso();
        var meta = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = Ids.New("snap"),
            ["projectId"] = projectId,
            ["kind"] = kind
        };
        if (!string.IsNullOrWhiteSpace(label)) meta["label"] = label.Trim();
        meta["createdAt"] = createdAt;
        meta["revision"] = RowLong(project, "revision");
        meta["sizeBytes"] = (long)payload.Length;
        meta["entityCount"] = CountEntities(project);
        meta["assetHashes"] = AssetHashes(project);

        _db.Execute(
            """
            INSERT INTO snapshots
              (id, project_id, kind, label, created_at, revision, size_bytes, entity_count, asset_hashes_json, payload)
            VALUES ($id, $projectId, $kind, $label, $createdAt, $revision, $sizeBytes, $entityCount, $hashes, $payload)
            """,
            ("$id", meta["id"]),
            ("$projectId", projectId),
            ("$kind", kind),
            ("$label", meta.GetValueOrDefault("label")),
            ("$createdAt", createdAt),
            ("$revision", meta["revision"]),
            ("$sizeBytes", meta["sizeBytes"]),
            ("$entityCount", meta["entityCount"]),
            ("$hashes", JsonValues.Stringify(meta["assetHashes"])),
            ("$payload", payload));
        return meta;
    }

    public object ReadSnapshot(string projectId, string snapshotId)
    {
        var row = First(_db.Query(
            "SELECT project_id, payload FROM snapshots WHERE id = $id",
            ("$id", snapshotId)));
        if (row is null || RowString(row, "project_id") != projectId)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"未找到快照：{snapshotId}");
        }
        var raw = row.GetValueOrDefault("payload") as byte[] ??
                  throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"快照载荷损坏：{snapshotId}");
        return JsonValues.Parse(Gunzip(raw)) ?? new Dictionary<string, object?>(StringComparer.Ordinal);
    }

    public object RestoreSnapshot(string projectId, string snapshotId)
    {
        var before = (Dictionary<string, object?>)GetProject(projectId);
        var restored = (Dictionary<string, object?>)ReadSnapshot(projectId, snapshotId);
        CreateSnapshot(projectId, "回滚前自动备份", "pre-restore");
        return _db.Transaction(() =>
        {
            return ApplyProjectRestore(projectId, before, restored, "snapshot-restore", null, null);
        });
    }

    /// <summary>把快照工程整体写回（实体全量替换、revision+1、提交记录、分支推进、搜索缓存失效）。</summary>
    private Dictionary<string, object?> ApplyProjectRestore(
        string projectId,
        Dictionary<string, object?> before,
        Dictionary<string, object?> restored,
        string source,
        string? branchId,
        string? label)
    {
        var row = RequireProject(projectId);
        var previousRevision = RowLong(row, "revision");
        var revision = previousRevision + 1;
        var committedAt = Ids.NowIso();

        _db.Execute("DELETE FROM entities WHERE project_id = $projectId", ("$projectId", projectId));
        _db.Execute("DELETE FROM article_links WHERE project_id = $projectId", ("$projectId", projectId));
        _db.Execute("DELETE FROM meta WHERE key = $key", ("$key", "content.migrated:" + projectId));
        InsertEntitiesFromProject(projectId, restored, revision, committedAt);
        ContentSupport.EnsureProjectContent(_db, projectId, committedAt);

        var name = restored.GetValueOrDefault("name") as string ?? RowString(row, "name");
        var description = restored.GetValueOrDefault("description") as string ?? RowString(row, "description");
        var coverAssetId = restored.GetValueOrDefault("coverAssetId");
        var settingsJson = JsonValues.Stringify(
            restored.GetValueOrDefault("settings") ?? JsonValues.Parse(ProjectDefaults.SettingsJson));

        _db.Execute(
            """
            UPDATE projects SET name = $name, description = $description, cover_asset_id = $cover,
              settings_json = $settings, revision = $revision, updated_at = $updatedAt WHERE id = $id
            """,
            ("$name", name),
            ("$description", description),
            ("$cover", coverAssetId),
            ("$settings", settingsJson),
            ("$revision", revision),
            ("$updatedAt", committedAt),
            ("$id", projectId));

        var commitMeta = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["source"] = source,
            ["changes"] = DiffProjects(before, restored)
        };
        if (!string.IsNullOrEmpty(label)) commitMeta["label"] = label;

        InsertCommit(BuildCommitRecord(
            projectId,
            revision,
            committedAt,
            new List<(string, Dictionary<string, object?>)>(),
            new List<(string, string)>(),
            null,
            null,
            commitMeta,
            branchId));

        if (string.IsNullOrEmpty(branchId))
        {
            TouchBranch(projectId, null, revision, previousRevision);
        }
        else
        {
            _db.Execute(
                "UPDATE branches SET head_revision = $revision, updated_at = $updatedAt WHERE id = $id",
                ("$revision", revision),
                ("$updatedAt", committedAt),
                ("$id", branchId));
        }

        _db.Execute("DELETE FROM search_caches WHERE project_id = $projectId", ("$projectId", projectId));

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["revision"] = revision,
            ["committedAt"] = committedAt
        };
    }

    private void InsertEntitiesFromProject(
        string projectId,
        Dictionary<string, object?> project,
        long revision,
        string committedAt)
    {
        if (project.GetValueOrDefault("entities") is not Dictionary<string, object?> entities) return;
        foreach (var (kind, collection) in KindToCollection)
        {
            if (entities.GetValueOrDefault(collection) is not List<object?> list) continue;
            foreach (var item in list)
            {
                if (item is not Dictionary<string, object?> entity) continue;
                var entityId = entity.GetValueOrDefault("id") as string ?? string.Empty;
                if (entityId.Length == 0) continue;
                entity["revision"] = revision;
                entity["updatedAt"] = committedAt;
                _db.Execute(
                    """
                    INSERT INTO entities (project_id, kind, id, data_json, text_blob, revision, updated_at)
                    VALUES ($projectId, $kind, $id, $data, $text, $revision, $updatedAt)
                    """,
                    ("$projectId", projectId),
                    ("$kind", kind),
                    ("$id", entityId),
                    ("$data", JsonValues.Stringify(entity)),
                    ("$text", ContentSupport.BuildEntityText(kind, entity)),
                    ("$revision", revision),
                    ("$updatedAt", committedAt));
                ContentSupport.RefreshEntityColumnsAndLinks(_db, projectId, kind, entityId, entity);
            }
        }
    }

    // ----------------------------------------------------------------- assets

    public const int MaxAssetBytes = 25 * 1024 * 1024;

    private static readonly HashSet<string> AllowedAssetMime = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/webp",
        "image/gif",
        "image/svg+xml",
        "application/pdf",
        "text/plain",
        "text/markdown",
        "application/json"
    };

    /// <summary>写入资产：按 sha256 去重，磁盘布局 assets/&lt;sha前2&gt;/&lt;sha256&gt;。</summary>
    public static bool IsAllowedAssetMime(string mime) => AllowedAssetMime.Contains(mime);

    public Dictionary<string, object?> PutAsset(string projectId, string name, string mime, byte[] bytes)
    {
        if (!AllowedAssetMime.Contains(mime))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.UnsupportedMediaType,
                $"不支持的资产类型：{mime}",
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["mime"] = mime });
        }
        if (bytes.Length > MaxAssetBytes)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.AssetTooLarge,
                "资产超过大小上限",
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["maxBytes"] = MaxAssetBytes });
        }
        RequireProject(projectId);

        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var existing = First(_db.Query(
            "SELECT * FROM assets WHERE project_id = $projectId AND sha256 = $sha256",
            ("$projectId", projectId), ("$sha256", sha256)));
        if (existing is not null) return ToAssetMeta(existing);

        var relPath = Path.Combine(sha256[..2], sha256);
        var file = Path.Combine(_db.AssetsDir, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        if (!File.Exists(file)) File.WriteAllBytes(file, bytes);

        var createdAt = Ids.NowIso();
        var meta = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = Ids.New("ast"),
            ["projectId"] = projectId,
            ["name"] = name,
            ["mime"] = mime,
            ["size"] = (long)bytes.Length,
            ["sha256"] = sha256,
            ["createdAt"] = createdAt
        };
        _db.Execute(
            """
            INSERT INTO assets (id, project_id, name, mime, size, sha256, width, height, rel_path, created_at)
            VALUES ($id, $projectId, $name, $mime, $size, $sha256, NULL, NULL, $relPath, $createdAt)
            """,
            ("$id", meta["id"]),
            ("$projectId", projectId),
            ("$name", name),
            ("$mime", mime),
            ("$size", meta["size"]),
            ("$sha256", sha256),
            ("$relPath", relPath),
            ("$createdAt", createdAt));
        return meta;
    }

    private static readonly System.Text.RegularExpressions.Regex Sha256Pattern =
        new("^[a-f0-9]{64}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>把数据库中的 rel_path 解析为 assets 目录内路径；任何越界或非内容寻址格式一律拒绝。</summary>
    private string? ResolveAssetPath(string relPath)
    {
        if (string.IsNullOrEmpty(relPath)) return null;
        var normalized = relPath.Replace('\\', '/');
        var segments = normalized.Split('/');
        if (segments.Length != 2) return null;
        if (!Sha256Pattern.IsMatch(segments[1])) return null;
        if (segments[0] != segments[1][..2]) return null;
        var root = Path.GetFullPath(_db.AssetsDir + Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(_db.AssetsDir, segments[0], segments[1]));
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    public (Dictionary<string, object?> Meta, byte[] Bytes) ReadAssetFile(string projectId, string assetId)
    {
        var row = First(_db.Query(
            "SELECT * FROM assets WHERE project_id = $projectId AND id = $id",
            ("$projectId", projectId), ("$id", assetId))) ??
            throw new RpcException(ProtocolConstants.ErrorIds.NotFound, "资产不存在");
        var relPath = RowString(row, "rel_path");
        var file = ResolveAssetPath(relPath);
        if (file is null) throw new RpcException(ProtocolConstants.ErrorIds.NotFound, "资产路径非法");
        return (ToAssetMeta(row), File.Exists(file) ? File.ReadAllBytes(file) : Array.Empty<byte>());
    }

    /// <summary>
    /// 读取工程全部资产（含二进制，按 created_at 升序）。磁盘文件缺失的记录跳过，
    /// 与 TS <c>SqliteStore.listAssetFiles</c> 一致；供导出打包使用。
    /// </summary>
    public List<(Dictionary<string, object?> Meta, byte[] Bytes)> ListAssetFiles(string projectId)
    {
        var rows = _db.Query(
            "SELECT * FROM assets WHERE project_id = $projectId ORDER BY created_at",
            ("$projectId", projectId));
        var result = new List<(Dictionary<string, object?>, byte[])>();
        foreach (var row in rows)
        {
            var file = ResolveAssetPath(RowString(row, "rel_path"));
            if (file is null || !File.Exists(file)) continue;
            result.Add((ToAssetMeta(row), File.ReadAllBytes(file)));
        }
        return result;
    }

    public void DeleteAsset(string projectId, string assetId)
    {
        var project = (Dictionary<string, object?>)GetProject(projectId);
        var references = CollectAssetReferences(project, assetId);
        if (references.Count > 0)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.AssetInUse,
                "资产正在被引用，无法删除",
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["references"] = references });
        }
        var row = First(_db.Query(
            "SELECT * FROM assets WHERE project_id = $projectId AND id = $id",
            ("$projectId", projectId), ("$id", assetId))) ??
            throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"未找到资产：{assetId}");

        _db.Execute("DELETE FROM assets WHERE id = $id", ("$id", assetId));
        CleanupAssetFile(RowString(row, "rel_path"));
    }

    /// <summary>资产文件已无任何记录引用时删除磁盘文件（与 TS cleanupAssetFile 一致）。</summary>
    private void CleanupAssetFile(string relPath)
    {
        if (relPath.Length == 0) return;
        if (ToLong(_db.Scalar(
                "SELECT COUNT(*) FROM assets WHERE rel_path = $relPath", ("$relPath", relPath))) > 0)
        {
            return;
        }
        try
        {
            var file = ResolveAssetPath(relPath);
            if (file is not null && File.Exists(file)) File.Delete(file);
        }
        catch
        {
            // 文件被占用时留给后续清理
        }
    }

    /// <summary>与 core services/assets.ts collectAssetReferences 一致。</summary>
    private static List<object?> CollectAssetReferences(Dictionary<string, object?> project, string assetId)
    {
        var references = new List<object?>();
        void Add(string kind, string id, string label)
        {
            references.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["kind"] = kind,
                ["id"] = id,
                ["label"] = label
            });
        }

        if ((project.GetValueOrDefault("coverAssetId") as string) == assetId)
        {
            Add("project", project.GetValueOrDefault("id") as string ?? string.Empty, "工程封面");
        }

        foreach (var character in Entities(project, "characters"))
        {
            var id = character.GetValueOrDefault("id") as string ?? string.Empty;
            var name = character.GetValueOrDefault("name") as string ?? id;
            if ((character.GetValueOrDefault("avatarAssetId") as string) == assetId) Add("character", id, $"{name} 的头像");
            if (character.GetValueOrDefault("gallery") is List<object?> gallery && gallery.Contains(assetId))
            {
                Add("character", id, $"{name} 的图集");
            }
            if (DocAssetIds(character.GetValueOrDefault("bio")).Contains(assetId)) Add("character", id, $"{name} 的简介配图");
        }

        foreach (var entry in Entities(project, "worldEntries"))
        {
            var id = entry.GetValueOrDefault("id") as string ?? string.Empty;
            var title = entry.GetValueOrDefault("title") as string ?? id;
            if (DocAssetIds(entry.GetValueOrDefault("body")).Contains(assetId)) Add("worldEntry", id, $"{title} 的正文配图");
        }

        foreach (var document in Entities(project, "documents"))
        {
            var id = document.GetValueOrDefault("id") as string ?? string.Empty;
            var title = document.GetValueOrDefault("title") as string ?? id;
            if (DocAssetIds(document.GetValueOrDefault("content")).Contains(assetId))
            {
                Add("document", id, $"{title} 的正文配图");
            }
        }

        foreach (var map in Entities(project, "maps"))
        {
            if ((map.GetValueOrDefault("imageAssetId") as string) == assetId)
            {
                Add("map", map.GetValueOrDefault("id") as string ?? string.Empty,
                    $"{map.GetValueOrDefault("name") as string ?? "地图"} 的底图");
            }
        }
        return references;
    }

    private static IEnumerable<Dictionary<string, object?>> Entities(
        Dictionary<string, object?> project,
        string collection)
    {
        if (project.GetValueOrDefault("entities") is not Dictionary<string, object?> entities) yield break;
        if (entities.GetValueOrDefault(collection) is not List<object?> list) yield break;
        foreach (var item in list)
        {
            if (item is Dictionary<string, object?> entity) yield return entity;
        }
    }

    private static HashSet<string> DocAssetIds(object? document)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        void Walk(object? node)
        {
            if (node is not Dictionary<string, object?> map) return;
            if (map.GetValueOrDefault("attrs") is Dictionary<string, object?> attrs &&
                attrs.GetValueOrDefault("assetId") is string assetId)
            {
                ids.Add(assetId);
            }
            if (map.GetValueOrDefault("content") is List<object?> children)
            {
                foreach (var child in children) Walk(child);
            }
        }
        Walk(document);
        return ids;
    }

    /// <summary>
    /// 导入整包工程（.oce / JSON）：overwrite=false 且同 id 已存在时返回 project_exists；
    /// 资产按 sha256 去重写入 <c>assets/&lt;sha前2&gt;/&lt;sha256&gt;</c>，实体/设置/名称整体替换。
    /// 语义与 TS <c>SqliteStore.importProject</c> 一致（不生成提交记录与分支，分支按需惰性创建）。
    /// </summary>
    public Dictionary<string, object?> ImportProject(
        Dictionary<string, object?> project,
        List<(Dictionary<string, object?> Meta, byte[] Bytes)> assets,
        bool overwrite)
    {
        var id = project.GetValueOrDefault("id") as string ?? string.Empty;
        if (id.Length == 0)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidProject, "工程数据校验失败");
        }

        var existing = ProjectExists(id);
        if (existing && !overwrite)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.ProjectExists, "工程已存在",
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = id });
        }
        var oldAssets = existing
            ? _db.Query("SELECT rel_path FROM assets WHERE project_id = $projectId", ("$projectId", id))
            : new List<Dictionary<string, object?>>();

        foreach (var (meta, bytes) in assets)
        {
            // 不信任包内声明的 sha256：按实际字节重算并校验，路径永远由重算后的内容哈希派生
            var actualSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var declared = meta.GetValueOrDefault("sha256") as string ?? string.Empty;
            if (declared.Length > 0 && !string.Equals(declared, actualSha, StringComparison.OrdinalIgnoreCase))
            {
                throw new RpcException(ProtocolConstants.ErrorIds.InvalidPackage, "资产内容与声明的 sha256 不一致");
            }
            meta["sha256"] = actualSha;
            meta["size"] = (long)bytes.Length;
            var file = ResolveAssetPath($"{actualSha[..2]}/{actualSha}")
                       ?? throw new RpcException(ProtocolConstants.ErrorIds.InvalidPackage, "资产路径非法");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (!File.Exists(file)) File.WriteAllBytes(file, bytes);
        }

        _db.Transaction(() =>
        {
            // 覆盖导入不得丢失原有成员/所有权：先保存成员行，重建工程后恢复
            var members = existing
                ? _db.Query(
                    "SELECT user_id, role, created_at, updated_at FROM project_members WHERE project_id = $id;",
                    ("$id", id))
                : new List<Dictionary<string, object?>>();
            DeleteProjectRows(id);
            InsertProject(project);
            ContentSupport.EnsureProjectContent(_db, id);
            foreach (var member in members)
            {
                var memberUserId = member.GetValueOrDefault("user_id") as string;
                if (string.IsNullOrEmpty(memberUserId)) continue;
                _db.Execute(
                    """
                    INSERT OR IGNORE INTO project_members (project_id, user_id, role, created_at, updated_at)
                    VALUES ($project, $user, $role, $createdAt, $updatedAt);
                    """,
                    ("$project", id),
                    ("$user", memberUserId),
                    ("$role", member.GetValueOrDefault("role") as string ?? "read"),
                    ("$createdAt", member.GetValueOrDefault("created_at") as string ?? Ids.NowIso()),
                    ("$updatedAt", member.GetValueOrDefault("updated_at") as string ?? Ids.NowIso()));
            }
        });

        foreach (var old in oldAssets)
        {
            var relPath = old.GetValueOrDefault("rel_path") as string;
            if (!string.IsNullOrEmpty(relPath)) CleanupAssetFile(relPath!);
        }

        var result = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = id,
            ["name"] = project.GetValueOrDefault("name") as string ?? string.Empty,
            ["description"] = project.GetValueOrDefault("description") as string ?? string.Empty
        };
        if (project.GetValueOrDefault("coverAssetId") is string cover && cover.Length > 0)
        {
            result["coverAssetId"] = cover;
        }
        result["formatVersion"] = 1L;
        result["revision"] = LongOr(project.GetValueOrDefault("revision"), 1L);
        result["createdAt"] = project.GetValueOrDefault("createdAt") as string ?? Ids.NowIso();
        result["updatedAt"] = project.GetValueOrDefault("updatedAt") as string ?? Ids.NowIso();
        result["entityCount"] = CountEntities(project);
        if (project.GetValueOrDefault("deletedAt") is string deletedAt && deletedAt.Length > 0)
        {
            result["deletedAt"] = deletedAt;
        }
        return result;
    }

    /// <summary>把导入工程写入 projects/entities/assets 三表（实体保留原 revision 与 updatedAt）。</summary>
    private void InsertProject(Dictionary<string, object?> project)
    {
        var id = (string)project["id"]!;
        var revision = LongOr(project.GetValueOrDefault("revision"), 1L);
        var createdAt = project.GetValueOrDefault("createdAt") as string ?? Ids.NowIso();
        var updatedAt = project.GetValueOrDefault("updatedAt") as string ?? createdAt;
        var settingsJson = JsonValues.Stringify(
            project.GetValueOrDefault("settings") ?? JsonValues.Parse(ProjectDefaults.SettingsJson));

        _db.Execute(
            """
            INSERT INTO projects
              (id, name, description, cover_asset_id, format_version, revision, settings_json, created_at, updated_at, deleted_at)
            VALUES ($id, $name, $description, $cover, $formatVersion, $revision, $settings, $createdAt, $updatedAt, $deletedAt)
            """,
            ("$id", id),
            ("$name", project.GetValueOrDefault("name") as string ?? "未命名工程"),
            ("$description", project.GetValueOrDefault("description") as string ?? string.Empty),
            ("$cover", project.GetValueOrDefault("coverAssetId")),
            ("$formatVersion", LongOr(project.GetValueOrDefault("formatVersion"), 1L)),
            ("$revision", revision),
            ("$settings", settingsJson),
            ("$createdAt", createdAt),
            ("$updatedAt", updatedAt),
            ("$deletedAt", project.GetValueOrDefault("deletedAt")));

        if (project.GetValueOrDefault("entities") is Dictionary<string, object?> entities)
        {
            foreach (var (kind, collection) in KindToCollection)
            {
                if (entities.GetValueOrDefault(collection) is not List<object?> list) continue;
                foreach (var item in list)
                {
                    if (item is not Dictionary<string, object?> entity) continue;
                    var entityId = entity.GetValueOrDefault("id") as string ?? string.Empty;
                    if (entityId.Length == 0) continue;
                    _db.Execute(
                        """
                        INSERT INTO entities (project_id, kind, id, data_json, text_blob, revision, updated_at)
                        VALUES ($projectId, $kind, $id, $data, $text, $revision, $updatedAt)
                        """,
                        ("$projectId", id),
                        ("$kind", kind),
                        ("$id", entityId),
                        ("$data", JsonValues.Stringify(entity)),
                        ("$text", DeriveText(kind, entity)),
                        ("$revision", LongOr(entity.GetValueOrDefault("revision"), revision)),
                        ("$updatedAt", entity.GetValueOrDefault("updatedAt") as string ?? updatedAt));
                }
            }
        }

        if (project.GetValueOrDefault("assetIndex") is not List<object?> assetIndex) return;
        foreach (var item in assetIndex)
        {
            if (item is not Dictionary<string, object?> asset) continue;
            var assetId = asset.GetValueOrDefault("id") as string ?? string.Empty;
            var sha256 = (asset.GetValueOrDefault("sha256") as string ?? string.Empty).ToLowerInvariant();
            if (assetId.Length == 0) continue;
            if (!Sha256Pattern.IsMatch(sha256))
            {
                throw new RpcException(ProtocolConstants.ErrorIds.InvalidPackage, "资产 sha256 非法");
            }
            var mime = asset.GetValueOrDefault("mime") as string ?? "application/octet-stream";
            if (!AllowedAssetMime.Contains(mime)) mime = "application/octet-stream";
            _db.Execute(
                """
                INSERT INTO assets (id, project_id, name, mime, size, sha256, width, height, rel_path, created_at)
                VALUES ($id, $projectId, $name, $mime, $size, $sha256, $width, $height, $relPath, $createdAt)
                """,
                ("$id", assetId),
                ("$projectId", id),
                ("$name", asset.GetValueOrDefault("name") as string ?? "asset"),
                ("$mime", mime),
                ("$size", LongOr(asset.GetValueOrDefault("size"), 0L)),
                ("$sha256", sha256),
                ("$width", asset.GetValueOrDefault("width")),
                ("$height", asset.GetValueOrDefault("height")),
                ("$relPath", $"{sha256[..2]}/{sha256}"),
                ("$createdAt", asset.GetValueOrDefault("createdAt") as string ?? updatedAt));
        }
    }

    private static readonly System.Text.RegularExpressions.Regex WindowsReservedName =
        new("^(con|prn|aux|nul|com[1-9]|lpt[1-9])(\\..*)?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>与 core export/toMarkdown.ts safeFileName 一致：拒绝 ./..、控制字符、Windows 保留名与尾随点空格。</summary>
    public static string SafeFileName(string input, string fallback)
    {
        var name = System.Text.RegularExpressions.Regex
            .Replace(input ?? string.Empty, "[\\\\/:*?\"<>|]", "_");
        name = System.Text.RegularExpressions.Regex
            .Replace(name, "[\\u0000-\\u001f\\u007f]", string.Empty);
        name = System.Text.RegularExpressions.Regex.Replace(name, "\\s+", " ").Trim();
        name = name.TrimEnd('.', ' ');
        if (name.Length == 0 || name == "." || name == ".." || System.Text.RegularExpressions.Regex.IsMatch(name, "^\\.+$"))
        {
            return fallback;
        }
        if (WindowsReservedName.IsMatch(name)) name = "_" + name;
        return name.Length > 0 ? name : fallback;
    }

    // ------------------------------------------------------------------ helpers

    public bool ProjectExists(string id) =>
        _db.Scalar("SELECT 1 FROM projects WHERE id = $id LIMIT 1", ("$id", id)) is not null;

    private Dictionary<string, object?> RequireProject(string id) =>
        First(_db.Query("SELECT * FROM projects WHERE id = $id", ("$id", id))) ??
        throw new RpcException(ProtocolConstants.ErrorIds.NotFound, $"未找到工程：{id}");

    private void DeleteProjectRows(string id)
    {
        _db.Execute("DELETE FROM entities WHERE project_id = $id", ("$id", id));
        _db.Execute("DELETE FROM article_links WHERE project_id = $id", ("$id", id));
        _db.Execute("DELETE FROM meta WHERE key = $key", ("$key", "content.migrated:" + id));
        _db.Execute("DELETE FROM assets WHERE project_id = $id", ("$id", id));
        _db.Execute("DELETE FROM snapshots WHERE project_id = $id", ("$id", id));
        _db.Execute("DELETE FROM commits WHERE project_id = $id", ("$id", id));
        _db.Execute("DELETE FROM branches WHERE project_id = $id", ("$id", id));
        _db.Execute("DELETE FROM search_caches WHERE project_id = $id", ("$id", id));
        _db.Execute("DELETE FROM projects WHERE id = $id", ("$id", id));
    }

    private static Dictionary<string, object?>? First(List<Dictionary<string, object?>> rows) =>
        rows.Count > 0 ? rows[0] : null;

    private static string RowString(Dictionary<string, object?> row, string key) =>
        row.GetValueOrDefault(key) as string ?? string.Empty;

    private static long RowLong(Dictionary<string, object?> row, string key) =>
        ToLong(row.GetValueOrDefault(key));

    private static long ToLong(object? value) => value switch
    {
        long number => number,
        int number => number,
        ulong number => (long)number,
        double number => (long)number,
        _ => 0L
    };

    /// <summary>读取整数字段，缺失或类型不符时回退到默认值（用于导入工程）。</summary>
    private static long LongOr(object? value, long fallback) => value switch
    {
        long number => number,
        int number => number,
        ulong number when number <= long.MaxValue => (long)number,
        double number when Math.Abs(number % 1) < double.Epsilon => (long)number,
        _ => fallback
    };

    private static long RequireLong(object? value, string message)
    {
        return value switch
        {
            long number => number,
            int number => number,
            ulong number when number <= long.MaxValue => (long)number,
            double number when Math.Abs(number % 1) < double.Epsilon => (long)number,
            _ => throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, message)
        };
    }

    private static List<object?> AsList(object? value, string message) =>
        value as List<object?> ??
        throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, message);

    private static Dictionary<string, object?> AsMap(object? value, string message) =>
        value as Dictionary<string, object?> ??
        throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, message);

    private static Dictionary<string, object?> ToProjectMeta(Dictionary<string, object?> row)
    {
        var meta = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = RowString(row, "id"),
            ["name"] = RowString(row, "name"),
            ["description"] = RowString(row, "description")
        };
        var cover = row.GetValueOrDefault("cover_asset_id") as string;
        if (!string.IsNullOrEmpty(cover)) meta["coverAssetId"] = cover;
        meta["formatVersion"] = 1L;
        meta["revision"] = RowLong(row, "revision");
        meta["entityCount"] = RowLong(row, "entity_count");
        meta["createdAt"] = RowString(row, "created_at");
        meta["updatedAt"] = RowString(row, "updated_at");
        var deletedAt = row.GetValueOrDefault("deleted_at") as string;
        if (!string.IsNullOrEmpty(deletedAt)) meta["deletedAt"] = deletedAt;
        return meta;
    }

    private static Dictionary<string, object?> ToAssetMeta(Dictionary<string, object?> row)
    {
        var meta = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = RowString(row, "id"),
            ["projectId"] = RowString(row, "project_id"),
            ["name"] = RowString(row, "name"),
            ["mime"] = RowString(row, "mime"),
            ["size"] = RowLong(row, "size"),
            ["sha256"] = RowString(row, "sha256")
        };
        var width = RowLong(row, "width");
        if (width > 0) meta["width"] = width;
        var height = RowLong(row, "height");
        if (height > 0) meta["height"] = height;
        meta["createdAt"] = RowString(row, "created_at");
        return meta;
    }

    private static Dictionary<string, object?> ToSnapshotMeta(Dictionary<string, object?> row)
    {
        var meta = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = RowString(row, "id"),
            ["projectId"] = RowString(row, "project_id"),
            ["kind"] = RowString(row, "kind")
        };
        var label = RowString(row, "label");
        if (label.Length > 0) meta["label"] = label;
        meta["createdAt"] = RowString(row, "created_at");
        meta["revision"] = RowLong(row, "revision");
        meta["sizeBytes"] = RowLong(row, "size_bytes");
        meta["entityCount"] = RowLong(row, "entity_count");
        meta["assetHashes"] = JsonValues.Parse(RowString(row, "asset_hashes_json")) ?? new List<object?>();
        return meta;
    }

    private static Dictionary<string, object?> ToCommitRecord(Dictionary<string, object?> row)
    {
        var record = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = RowString(row, "id"),
            ["projectId"] = RowString(row, "project_id"),
            ["revision"] = RowLong(row, "revision"),
            ["source"] = RowString(row, "source")
        };
        var label = RowString(row, "label");
        if (label.Length > 0) record["label"] = label;
        var branchId = RowString(row, "branch_id");
        if (branchId.Length > 0) record["branchId"] = branchId;
        record["createdAt"] = RowString(row, "created_at");
        record["summary"] = JsonValues.Parse(RowString(row, "summary_json"));
        record["changes"] = JsonValues.Parse(RowString(row, "changes_json")) ?? new List<object?>();
        record["truncated"] = RowLong(row, "truncated") == 1;
        return record;
    }

    private static Dictionary<string, object?> ToBranch(Dictionary<string, object?> row)
    {
        var branch = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = RowString(row, "id"),
            ["projectId"] = RowString(row, "project_id"),
            ["name"] = RowString(row, "name"),
            ["color"] = RowString(row, "color"),
            ["headRevision"] = RowLong(row, "head_revision")
        };
        var headSnapshotId = RowString(row, "head_snapshot_id");
        if (headSnapshotId.Length > 0) branch["headSnapshotId"] = headSnapshotId;
        branch["baseRevision"] = RowLong(row, "base_revision");
        branch["createdAt"] = RowString(row, "created_at");
        branch["updatedAt"] = RowString(row, "updated_at");
        var deletedAt = RowString(row, "deleted_at");
        if (deletedAt.Length > 0) branch["deletedAt"] = deletedAt;
        return branch;
    }

    private static string BranchColor(string seed)
    {
        var hash = 0u;
        foreach (var character in seed) hash = unchecked(hash * 31u + character);
        return BranchColors[hash % (uint)BranchColors.Length];
    }

    private static long CountEntities(Dictionary<string, object?> project)
    {
        if (project.GetValueOrDefault("entities") is not Dictionary<string, object?> entities) return 0L;
        long total = 0;
        foreach (var collection in Collections)
        {
            if (collection is "works" or "workNodes") continue;
            if (entities.GetValueOrDefault(collection) is List<object?> list) total += list.Count;
        }
        return total;
    }

    private static List<object?> AssetHashes(Dictionary<string, object?> project)
    {
        var hashes = new List<object?>();
        if (project.GetValueOrDefault("assetIndex") is not List<object?> assets) return hashes;
        foreach (var item in assets)
        {
            if (item is Dictionary<string, object?> asset && asset.GetValueOrDefault("sha256") is string sha256)
            {
                hashes.Add(sha256);
            }
        }
        return hashes;
    }

    private static byte[] Gzip(string text)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            gzip.Write(bytes, 0, bytes.Length);
        }
        return output.ToArray();
    }

    private static string Gunzip(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>整体替换场景（回滚/切分支）的差异摘要：只区分新增/删除/修改，字段级差异由客户端提交时自带。</summary>
    private static List<object?> DiffProjects(
        Dictionary<string, object?> before,
        Dictionary<string, object?> after)
    {
        var changes = new List<object?>();
        var beforeEntities = before.GetValueOrDefault("entities") as Dictionary<string, object?>;
        var afterEntities = after.GetValueOrDefault("entities") as Dictionary<string, object?>;

        foreach (var (kind, collection) in KindToCollection)
        {
            var beforeMap = EntityMap(beforeEntities, collection);
            var afterMap = EntityMap(afterEntities, collection);
            foreach (var (id, entity) in afterMap)
            {
                AddChange(changes, kind, id, EntityLabel(kind, entity),
                    beforeMap.ContainsKey(id) ? "modified" : "added");
            }
            foreach (var (id, entity) in beforeMap)
            {
                if (!afterMap.ContainsKey(id)) AddChange(changes, kind, id, EntityLabel(kind, entity), "removed");
            }
        }

        if (JsonValues.Stringify(before.GetValueOrDefault("settings")) !=
            JsonValues.Stringify(after.GetValueOrDefault("settings")))
        {
            AddChange(changes, "settings", "settings", "工程设置", "modified");
        }

        var beforeName = before.GetValueOrDefault("name") as string;
        var afterName = after.GetValueOrDefault("name") as string;
        var beforeDescription = before.GetValueOrDefault("description") as string;
        var afterDescription = after.GetValueOrDefault("description") as string;
        var beforeCover = before.GetValueOrDefault("coverAssetId") as string;
        var afterCover = after.GetValueOrDefault("coverAssetId") as string;
        if (beforeName != afterName || beforeDescription != afterDescription || beforeCover != afterCover)
        {
            AddChange(changes, "meta", after.GetValueOrDefault("id") as string ?? "meta", "工程信息", "modified");
        }
        return changes;
    }

    private static Dictionary<string, Dictionary<string, object?>> EntityMap(
        Dictionary<string, object?>? entities,
        string collection)
    {
        var map = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        if (entities?.GetValueOrDefault(collection) is not List<object?> list) return map;
        foreach (var item in list)
        {
            if (item is Dictionary<string, object?> entity &&
                entity.GetValueOrDefault("id") is string id && id.Length > 0)
            {
                map[id] = entity;
            }
        }
        return map;
    }

    private static void AddChange(List<object?> changes, string kind, string id, string label, string action)
    {
        changes.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["kind"] = kind,
            ["id"] = id,
            ["label"] = label,
            ["action"] = action
        });
    }

    private static string EntityLabel(string kind, Dictionary<string, object?> entity)    {
        foreach (var key in new[] { "name", "title", "label" })
        {
            if (entity.GetValueOrDefault(key) is string candidate && candidate.Trim().Length > 0) return candidate;
        }
        return kind == "relation" ? "关系" : entity.GetValueOrDefault("id") as string ?? string.Empty;
    }

    /// <summary>与 packages/oceditor-server/src/db/text.ts 一致的检索文本派生。</summary>
    private static string DeriveText(string kind, Dictionary<string, object?> entity)
    {
        var parts = new List<string>();
        void Add(object? value)
        {
            if (value is string text && text.Trim().Length > 0) parts.Add(text);
            else if (value is List<object?> list)
            {
                foreach (var item in list)
                {
                    if (item is string entry && entry.Trim().Length > 0) parts.Add(entry);
                }
            }
        }

        switch (kind)
        {
            case "character":
                Add(entity.GetValueOrDefault("name"));
                Add(entity.GetValueOrDefault("aliases"));
                Add(entity.GetValueOrDefault("tagline"));
                Add(entity.GetValueOrDefault("summary"));
                Add(entity.GetValueOrDefault("bioText"));
                Add(entity.GetValueOrDefault("tags"));
                break;
            case "worldEntry":
                Add(entity.GetValueOrDefault("title"));
                Add(entity.GetValueOrDefault("aliases"));
                Add(entity.GetValueOrDefault("summary"));
                Add(entity.GetValueOrDefault("bodyText"));
                Add(entity.GetValueOrDefault("tags"));
                break;
            case "relation":
                Add(entity.GetValueOrDefault("label"));
                Add(entity.GetValueOrDefault("notes"));
                Add(entity.GetValueOrDefault("tags"));
                break;
            case "event":
                Add(entity.GetValueOrDefault("title"));
                Add(entity.GetValueOrDefault("descriptionText"));
                Add(entity.GetValueOrDefault("tags"));
                break;
            case "map":
                Add(entity.GetValueOrDefault("name"));
                if (entity.GetValueOrDefault("markers") is List<object?> markers)
                {
                    foreach (var marker in markers)
                    {
                        if (marker is Dictionary<string, object?> map) Add(map.GetValueOrDefault("label"));
                    }
                }
                break;
            case "document":
                Add(entity.GetValueOrDefault("title"));
                Add(entity.GetValueOrDefault("contentText"));
                Add(entity.GetValueOrDefault("tags"));
                break;
        }
        return string.Join("\n", parts);
    }
}

internal static class TransactionExtensions
{
    public static T Transaction<T>(this Database database, Func<T> action)
    {
        T result = default!;
        database.Transaction(() => result = action());
        return result;
    }
}
