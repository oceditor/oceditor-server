using System.Text.RegularExpressions;
using OcEditor.Protocol.Generated;

namespace OcEditor.Server;

/// <summary>
/// 语义校验与修复，忠实移植 @oceditor/core 的 validation.ts semanticIssues 与 repair.ts。
/// 注意：C# 侧不做 zod 结构校验（入站经 Store 反序列化已保证形状），只做语义检查。
/// </summary>
public sealed class MaintenanceService
{
    private static readonly (string Kind, string Collection)[] Kinds =
    {
        ("character", "characters"),
        ("worldEntry", "worldEntries"),
        ("relation", "relations"),
        ("event", "events"),
        ("map", "maps"),
        ("document", "documents")
    };

    private static readonly Regex RelationIssuePath = new("^relations\\.[^.]+$", RegexOptions.CultureInvariant);

    private readonly Store _store;

    public MaintenanceService(Store store) => _store = store;

    /// <summary>单工程报告或无 projectId 时的全量报告；全量报告只包含 canRead 返回 true 的工程。</summary>
    public Dictionary<string, object?> Report(string? projectId, Func<string, bool>? canRead = null)
    {
        if (!string.IsNullOrEmpty(projectId))
        {
            var project = (Dictionary<string, object?>)_store.GetProject(projectId!);
            var result = new Dictionary<string, object?>(StringComparer.Ordinal) { ["projectId"] = projectId };
            foreach (var (key, value) in Inspect(project)) result[key] = value;
            return result;
        }

        var reports = new List<object?>();
        long issueCount = 0;
        foreach (var item in _store.ListProjects(false))
        {
            if (item is not Dictionary<string, object?> meta) continue;
            var id = meta.GetValueOrDefault("id") as string ?? string.Empty;
            if (id.Length == 0) continue;
            if (canRead is not null && !canRead(id)) continue;
            var project = (Dictionary<string, object?>)_store.GetProject(id);
            var report = Inspect(project);
            issueCount += ((List<object?>)report["issues"]!).Count;
            var entry = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["projectId"] = id,
                ["name"] = project.GetValueOrDefault("name") as string ??
                           meta.GetValueOrDefault("name") as string ?? string.Empty
            };
            foreach (var (key, value) in report) entry[key] = value;
            reports.Add(entry);
        }
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["issueCount"] = issueCount,
            ["reports"] = reports
        };
    }

    /// <summary>按 repairProject 逐条修复；safeOnly=true 时只处理确定安全的项。</summary>
    public Dictionary<string, object?> Repair(string projectId, bool safeOnly)
    {
        var project = (Dictionary<string, object?>)_store.GetProject(projectId);
        var before = Inspect(project);
        var beforeIssues = (List<object?>)before["issues"]!;
        var targets = beforeIssues
            .Where(issue => !safeOnly || (bool)((Dictionary<string, object?>)issue!)["safe"]!)
            .ToList();

        var revision = Convert.ToInt64(project.GetValueOrDefault("revision") ?? 1L);
        if (targets.Count == 0)
        {
            return BuildResult(projectId, 0, beforeIssues.Count, revision, before);
        }

        var next = (Dictionary<string, object?>)JsonValues.Parse(JsonValues.Stringify(project))!;
        var at = Ids.NowIso();
        var fallbackCategory = FirstSettingId(next, "categories");
        var fallbackRelationType = FirstSettingId(next, "relationTypes");
        long fixedCount = 0;

        foreach (var item in targets)
        {
            var issue = (Dictionary<string, object?>)item!;
            var path = issue.GetValueOrDefault("path") as string ?? string.Empty;
            var segments = path.Split('.');
            var collection = segments.Length > 0 ? segments[0] : string.Empty;
            var id = segments.Length > 1 ? segments[1] : string.Empty;
            var field = segments.Length > 2 ? segments[2] : string.Empty;
            if (collection.Length == 0 || id.Length == 0) continue;

            switch (collection)
            {
                case "worldEntries":
                {
                    var entry = Find(next, "worldEntries", id);
                    if (entry is null) break;
                    if (field == "categoryId" && fallbackCategory is not null)
                    {
                        if ((entry.GetValueOrDefault("categoryId") as string) != fallbackCategory)
                        {
                            entry["categoryId"] = fallbackCategory;
                            entry["updatedAt"] = at;
                            fixedCount++;
                        }
                    }
                    else if (field == "parentId" && HasText(entry.GetValueOrDefault("parentId")))
                    {
                        entry.Remove("parentId");
                        entry["updatedAt"] = at;
                        fixedCount++;
                    }
                    else if (field == "linkedEntityRefs")
                    {
                        var known = KnownRefs(next);
                        var refs = ListOf(entry.GetValueOrDefault("linkedEntityRefs"));
                        var kept = refs
                            .Where(reference => reference is Dictionary<string, object?> map &&
                                                known(RefOf(map).Kind, RefOf(map).Id))
                            .ToList();
                        if (kept.Count != refs.Count)
                        {
                            entry["linkedEntityRefs"] = kept;
                            entry["updatedAt"] = at;
                            fixedCount++;
                        }
                    }
                    break;
                }

                case "documents":
                {
                    var doc = Find(next, "documents", id);
                    if (doc is not null && field == "parentId" && HasText(doc.GetValueOrDefault("parentId")))
                    {
                        doc.Remove("parentId");
                        doc["updatedAt"] = at;
                        fixedCount++;
                    }
                    break;
                }

                case "events":
                {
                    var evt = Find(next, "events", id);
                    if (evt is null) break;
                    if (field == "date")
                    {
                        if (evt.GetValueOrDefault("date") is Dictionary<string, object?> date &&
                            HasText(date.GetValueOrDefault("eraId")))
                        {
                            date.Remove("eraId");
                            evt["updatedAt"] = at;
                            fixedCount++;
                        }
                    }
                    else if (field == "entityRefs")
                    {
                        var known = KnownRefs(next);
                        var refs = ListOf(evt.GetValueOrDefault("entityRefs"));
                        var kept = refs
                            .Where(reference => reference is Dictionary<string, object?> map &&
                                                known(RefOf(map).Kind, RefOf(map).Id))
                            .ToList();
                        if (kept.Count != refs.Count)
                        {
                            evt["entityRefs"] = kept;
                            evt["updatedAt"] = at;
                            fixedCount++;
                        }
                    }
                    break;
                }

                case "relations":
                {
                    var relation = Find(next, "relations", id);
                    if (relation is null || IsDeleted(relation)) break;
                    if (field.Length > 0 && field != "typeId") break;
                    var known = KnownRefs(next);
                    var from = RefOf(relation.GetValueOrDefault("from"));
                    var to = RefOf(relation.GetValueOrDefault("to"));
                    var dangling = !known(from.Kind, from.Id) || !known(to.Kind, to.Id);
                    var selfLoop = from.Kind == to.Kind && from.Id == to.Id;
                    if (dangling || selfLoop)
                    {
                        relation["deletedAt"] = at;
                        relation["updatedAt"] = at;
                        fixedCount++;
                    }
                    else if (field == "typeId" && !HasSettingId(next, "relationTypes",
                                 relation.GetValueOrDefault("typeId") as string))
                    {
                        if (fallbackRelationType is not null)
                        {
                            relation["typeId"] = fallbackRelationType;
                        }
                        else
                        {
                            relation["deletedAt"] = at;
                        }
                        relation["updatedAt"] = at;
                        fixedCount++;
                    }
                    break;
                }

                case "characters":
                {
                    var character = Find(next, "characters", id);
                    if (character is null) break;
                    if (field == "avatarAssetId" && HasText(character.GetValueOrDefault("avatarAssetId")))
                    {
                        character.Remove("avatarAssetId");
                        character["updatedAt"] = at;
                        fixedCount++;
                    }
                    else if (field == "gallery")
                    {
                        var assetIds = AssetIds(next);
                        var gallery = ListOf(character.GetValueOrDefault("gallery"));
                        var kept = gallery.Where(value => value is string assetId && assetIds.Contains(assetId)).ToList();
                        if (kept.Count != gallery.Count)
                        {
                            character["gallery"] = kept;
                            character["updatedAt"] = at;
                            fixedCount++;
                        }
                    }
                    break;
                }

                case "maps":
                {
                    var map = Find(next, "maps", id);
                    if (map is null) break;
                    if (field == "imageAssetId" && HasText(map.GetValueOrDefault("imageAssetId")))
                    {
                        map.Remove("imageAssetId");
                        map["updatedAt"] = at;
                        fixedCount++;
                    }
                    else if (field == "markers")
                    {
                        var markerId = segments.Length > 3 ? segments[3] : string.Empty;
                        var marker = ListOf(map.GetValueOrDefault("markers"))
                            .OfType<Dictionary<string, object?>>()
                            .FirstOrDefault(item => (item.GetValueOrDefault("id") as string) == markerId);
                        if (marker is not null && marker.GetValueOrDefault("entityRef") is not null)
                        {
                            marker.Remove("entityRef");
                            fixedCount++;
                        }
                    }
                    break;
                }
            }
        }

        if (fixedCount > 0)
        {
            revision = CommitRepair(projectId, next, revision);
        }

        var after = Inspect(fixedCount > 0 ? next : project);
        return BuildResult(projectId, fixedCount, ((List<object?>)after["issues"]!).Count, revision, after);
    }

    // -------------------------------------------------------------- inspection

    private static Dictionary<string, object?> Inspect(Dictionary<string, object?> project)
    {
        var issues = new List<object?>();
        void Add(string path, string message, string severity) =>
            issues.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["path"] = path,
                ["message"] = message,
                ["severity"] = severity
            });

        var characterIds = LiveIds(project, "characters");
        var entryIds = LiveIds(project, "worldEntries");
        var docIds = LiveIds(project, "documents");
        var eventIds = LiveIds(project, "events");
        var mapIds = LiveIds(project, "maps");
        var assetIds = AssetIds(project);
        var categoryIds = SettingIds(project, "categories");
        var relationTypeIds = SettingIds(project, "relationTypes");
        var eraIds = SettingIds(project, "eras");

        bool Known(string kind, string id) => kind switch
        {
            "character" => characterIds.Contains(id),
            "worldEntry" => entryIds.Contains(id),
            "document" => docIds.Contains(id),
            "event" => eventIds.Contains(id),
            "map" => mapIds.Contains(id),
            _ => false
        };

        foreach (var character in Entities(project, "characters"))
        {
            if (IsDeleted(character)) continue;
            var id = Id(character);
            if (HasText(character.GetValueOrDefault("avatarAssetId")) &&
                !assetIds.Contains((string)character["avatarAssetId"]!))
            {
                Add($"characters.{id}.avatarAssetId", "头像引用的资产不存在", "warning");
            }
            foreach (var item in ListOf(character.GetValueOrDefault("gallery")))
            {
                if (item is string assetId && !assetIds.Contains(assetId))
                {
                    Add($"characters.{id}.gallery", $"图集引用的资产不存在：{assetId}", "warning");
                }
            }
        }

        foreach (var entry in Entities(project, "worldEntries"))
        {
            if (IsDeleted(entry)) continue;
            var id = Id(entry);
            var categoryId = entry.GetValueOrDefault("categoryId") as string ?? string.Empty;
            if (!categoryIds.Contains(categoryId))
            {
                Add($"worldEntries.{id}.categoryId", "分类不存在", "error");
            }
            if (HasText(entry.GetValueOrDefault("parentId")) &&
                !entryIds.Contains((string)entry["parentId"]!))
            {
                Add($"worldEntries.{id}.parentId", "父级条目不存在", "error");
            }
            foreach (var reference in Refs(entry.GetValueOrDefault("linkedEntityRefs")))
            {
                if (!Known(reference.Kind, reference.Id))
                {
                    Add($"worldEntries.{id}.linkedEntityRefs",
                        $"关联实体不存在：{reference.Kind}/{reference.Id}", "warning");
                }
            }
        }

        foreach (var relation in Entities(project, "relations"))
        {
            if (IsDeleted(relation)) continue;
            var id = Id(relation);
            var from = RefOf(relation.GetValueOrDefault("from"));
            var to = RefOf(relation.GetValueOrDefault("to"));
            if (!Known(from.Kind, from.Id) || !Known(to.Kind, to.Id))
            {
                Add($"relations.{id}", "关系端点实体不存在", "error");
            }
            var typeId = relation.GetValueOrDefault("typeId") as string ?? string.Empty;
            if (!relationTypeIds.Contains(typeId))
            {
                Add($"relations.{id}.typeId", "关系类型不存在", "error");
            }
            if (from.Kind == to.Kind && from.Id == to.Id)
            {
                Add($"relations.{id}", "不允许自环关系", "error");
            }
        }

        foreach (var evt in Entities(project, "events"))
        {
            if (IsDeleted(evt)) continue;
            var id = Id(evt);
            if (evt.GetValueOrDefault("date") is Dictionary<string, object?> date &&
                HasText(date.GetValueOrDefault("eraId")) && !eraIds.Contains((string)date["eraId"]!))
            {
                Add($"events.{id}.date.eraId", "纪年不存在", "warning");
            }
            foreach (var reference in Refs(evt.GetValueOrDefault("entityRefs")))
            {
                if (!Known(reference.Kind, reference.Id))
                {
                    Add($"events.{id}.entityRefs",
                        $"关联实体不存在：{reference.Kind}/{reference.Id}", "warning");
                }
            }
        }

        foreach (var doc in Entities(project, "documents"))
        {
            if (IsDeleted(doc)) continue;
            var id = Id(doc);
            if (HasText(doc.GetValueOrDefault("parentId")) && !docIds.Contains((string)doc["parentId"]!))
            {
                Add($"documents.{id}.parentId", "父级章节不存在", "error");
            }
        }

        foreach (var map in Entities(project, "maps"))
        {
            if (IsDeleted(map)) continue;
            var id = Id(map);
            if (HasText(map.GetValueOrDefault("imageAssetId")) &&
                !assetIds.Contains((string)map["imageAssetId"]!))
            {
                Add($"maps.{id}.imageAssetId", "地图底图资产不存在", "warning");
            }
            foreach (var marker in ListOf(map.GetValueOrDefault("markers")).OfType<Dictionary<string, object?>>())
            {
                var markerId = marker.GetValueOrDefault("id") as string ?? string.Empty;
                if (marker.GetValueOrDefault("entityRef") is not null)
                {
                    var reference = RefOf(marker.GetValueOrDefault("entityRef"));
                    if (!Known(reference.Kind, reference.Id))
                    {
                        Add($"maps.{id}.markers.{markerId}", "标记关联的实体不存在", "warning");
                    }
                }
            }
        }

        var repaired = new List<object?>();
        for (var index = 0; index < issues.Count; index++)
        {
            var issue = (Dictionary<string, object?>)issues[index]!;
            var path = issue.GetValueOrDefault("path") as string ?? string.Empty;
            var message = issue.GetValueOrDefault("message") as string ?? string.Empty;
            repaired.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = $"{index}:{path}",
                ["path"] = path,
                ["message"] = message,
                ["severity"] = issue.GetValueOrDefault("severity"),
                ["safe"] = IsSafePath(path, message)
            });
        }

        var safeCount = repaired.Count(item => (bool)((Dictionary<string, object?>)item!)["safe"]!);
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["issues"] = repaired,
            ["safeCount"] = (long)safeCount,
            ["riskyCount"] = (long)(repaired.Count - safeCount)
        };
    }

    /// <summary>与 repair.ts isSafePath 一致。</summary>
    private static bool IsSafePath(string path, string message)
    {
        if (path.EndsWith(".categoryId", StringComparison.Ordinal)) return true;
        if (path.EndsWith(".parentId", StringComparison.Ordinal)) return true;
        if (path.EndsWith(".date.eraId", StringComparison.Ordinal)) return true;
        if (path.EndsWith(".avatarAssetId", StringComparison.Ordinal)) return true;
        if (path.EndsWith(".gallery", StringComparison.Ordinal)) return true;
        if (path.EndsWith(".imageAssetId", StringComparison.Ordinal)) return true;
        if (path.Contains(".markers.", StringComparison.Ordinal)) return true;
        if (path.EndsWith(".linkedEntityRefs", StringComparison.Ordinal) ||
            path.EndsWith(".entityRefs", StringComparison.Ordinal)) return true;
        if (RelationIssuePath.IsMatch(path)) return true;
        return message.Contains("关系类型不存在", StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- commits

    private long CommitRepair(string projectId, Dictionary<string, object?> project, long baseRevision)
    {
        var puts = new List<object?>();
        foreach (var (kind, collection) in Kinds)
        {
            foreach (var entity in Entities(project, collection))
            {
                puts.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["kind"] = kind,
                    ["entity"] = entity
                });
            }
        }

        var batch = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["baseRevision"] = baseRevision,
            ["puts"] = puts,
            ["deletes"] = new List<object?>(),
            ["commit"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["source"] = "repair",
                ["changes"] = new List<object?>()
            }
        };
        var result = (Dictionary<string, object?>)_store.Commit(projectId, batch);
        return Convert.ToInt64(result.GetValueOrDefault("revision") ?? baseRevision + 1);
    }

    private static Dictionary<string, object?> BuildResult(
        string projectId,
        long fixedCount,
        int remaining,
        long revision,
        Dictionary<string, object?> report) =>
        new(StringComparer.Ordinal)
        {
            ["projectId"] = projectId,
            ["fixed"] = fixedCount,
            ["remaining"] = (long)remaining,
            ["revision"] = revision,
            ["report"] = report
        };

    // ----------------------------------------------------------------- helpers

    private static bool IsDeleted(Dictionary<string, object?> entity) =>
        entity.GetValueOrDefault("deletedAt") is string deletedAt && deletedAt.Length > 0;

    private static bool HasText(object? value) => value is string text && text.Length > 0;

    private static string Id(Dictionary<string, object?> entity) =>
        entity.GetValueOrDefault("id") as string ?? string.Empty;

    private static List<Dictionary<string, object?>> Entities(
        Dictionary<string, object?> project,
        string collection) =>
        ListOf(EntitiesMap(project)?.GetValueOrDefault(collection))
            .OfType<Dictionary<string, object?>>()
            .ToList();

    private static Dictionary<string, object?>? EntitiesMap(Dictionary<string, object?> project) =>
        project.GetValueOrDefault("entities") as Dictionary<string, object?>;

    private static Dictionary<string, object?>? Find(
        Dictionary<string, object?> project,
        string collection,
        string id) =>
        Entities(project, collection).FirstOrDefault(item => Id(item) == id);

    private static List<object?> ListOf(object? value) => value as List<object?> ?? new List<object?>();

    private static HashSet<string> LiveIds(Dictionary<string, object?> project, string collection)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in Entities(project, collection))
        {
            if (!IsDeleted(entity)) ids.Add(Id(entity));
        }
        return ids;
    }

    private static HashSet<string> AssetIds(Dictionary<string, object?> project)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in ListOf(project.GetValueOrDefault("assetIndex")))
        {
            if (item is Dictionary<string, object?> asset && asset.GetValueOrDefault("id") is string id)
            {
                ids.Add(id);
            }
        }
        return ids;
    }

    private static HashSet<string> SettingIds(Dictionary<string, object?> project, string collection)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in ListOf(Settings(project)?.GetValueOrDefault(collection)))
        {
            if (item is Dictionary<string, object?> setting && setting.GetValueOrDefault("id") is string id)
            {
                ids.Add(id);
            }
        }
        return ids;
    }

    private static string? FirstSettingId(Dictionary<string, object?> project, string collection)
    {
        foreach (var item in ListOf(Settings(project)?.GetValueOrDefault(collection)))
        {
            if (item is Dictionary<string, object?> setting) return setting.GetValueOrDefault("id") as string;
        }
        return null;
    }

    private static bool HasSettingId(Dictionary<string, object?> project, string collection, string? id) =>
        id is not null && SettingIds(project, collection).Contains(id);

    private static Dictionary<string, object?>? Settings(Dictionary<string, object?> project) =>
        project.GetValueOrDefault("settings") as Dictionary<string, object?>;

    private static (string Kind, string Id) RefOf(object? value)
    {
        if (value is not Dictionary<string, object?> map) return (string.Empty, string.Empty);
        return (map.GetValueOrDefault("kind") as string ?? string.Empty,
            map.GetValueOrDefault("id") as string ?? string.Empty);
    }

    private static List<(string Kind, string Id)> Refs(object? value)
    {
        var refs = new List<(string Kind, string Id)>();
        foreach (var item in ListOf(value))
        {
            if (item is not Dictionary<string, object?>) continue;
            var reference = RefOf(item);
            refs.Add(reference);
        }
        return refs;
    }

    private static List<object?> RefList(object? value) => ListOf(value);

    /// <summary>与 repair.ts knownRefs 一致：返回按 kind 判断实体是否存在的函数。</summary>
    private static Func<string, string, bool> KnownRefs(Dictionary<string, object?> project)
    {
        var characterIds = LiveIds(project, "characters");
        var entryIds = LiveIds(project, "worldEntries");
        var docIds = LiveIds(project, "documents");
        var eventIds = LiveIds(project, "events");
        var mapIds = LiveIds(project, "maps");
        return (kind, id) => kind switch
        {
            "character" => characterIds.Contains(id),
            "worldEntry" => entryIds.Contains(id),
            "document" => docIds.Contains(id),
            "event" => eventIds.Contains(id),
            "map" => mapIds.Contains(id),
            _ => false
        };
    }
}
