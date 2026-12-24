using System.Globalization;
using System.Text;
using OcEditor.Protocol.Generated;

namespace OcEditor.Server;

public sealed partial class Store
{
    private const string NodeSelectColumns = """
        n.id AS node_id, n.work_id, n.parent_id, n.order_num, n.node_type,
        n.target_kind, n.target_id, n.title AS node_title, n.summary_text AS node_summary,
        n.revision AS node_revision, n.updated_at AS node_updated, n.deleted_at AS node_deleted,
        t.title AS t_title, t.summary_text AS t_summary, t.status AS t_status, t.tags_json AS t_tags,
        t.category_id AS t_category, t.word_count AS t_word_count, t.updated_at AS t_updated,
        t.revision AS t_revision, t.deleted_at AS t_deleted, t.currency_json AS t_currency,
        (SELECT COUNT(*) FROM entities c WHERE c.project_id = n.project_id AND c.kind = 'workNode'
          AND c.work_id = n.work_id AND c.parent_id = n.id AND c.deleted_at IS NULL) AS child_count
        """;

    private static string Base64Url(string input)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(input)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private static string? TryBase64UrlDecode(string input)
    {
        try
        {
            var padded = input.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
            return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
        }
        catch
        {
            return null;
        }
    }

    private static int DecodeOffsetCursor(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor)) return 0;
        var text = TryBase64UrlDecode(cursor);
        if (text is null) return 0;
        try
        {
            var parsed = JsonValues.Parse(text) as Dictionary<string, object?>;
            var value = parsed?.GetValueOrDefault("o") switch
            {
                long number => number,
                double number => (long)number,
                _ => 0L
            };
            return (int)Math.Max(0, value);
        }
        catch
        {
            return 0;
        }
    }

    private static string EncodeOffsetCursor(int offset) => Base64Url(JsonValues.Stringify(new Dictionary<string, object?> { ["o"] = (long)offset }));

    private static string? JsonString(object? value) => value as string;

    private static List<string> StringList(object? value)
    {
        if (value is List<object?> list)
        {
            return list.OfType<string>().ToList();
        }
        return new List<string>();
    }

    // ---------------------------------------------------------------- shell

    public object GetContentShell(string projectId)
    {
        return _db.Transaction(() =>
        {
            ContentSupport.EnsureProjectContent(_db, projectId);
            var row = RequireProject(projectId);
            var workRows = _db.Query(
                "SELECT data_json FROM entities WHERE project_id = $projectId AND kind = 'work';",
                ("$projectId", projectId));
            var works = workRows
                .Select(item => JsonValues.Parse(RowString(item, "data_json")) as Dictionary<string, object?>)
                .Where(item => item is not null && item.GetValueOrDefault("deletedAt") is not string)
                .Select(item => (object?)item!)
                .OrderBy(item => ToLong(((Dictionary<string, object?>)item!).GetValueOrDefault("order")))
                .ThenBy(item => RowString((Dictionary<string, object?>)item!, "createdAt"), StringComparer.Ordinal)
                .ToList();
            long LiveCount(string kind) => Convert.ToInt64(_db.Scalar(
                "SELECT COUNT(*) FROM entities WHERE project_id = $projectId AND kind = $kind AND deleted_at IS NULL;",
                ("$projectId", projectId), ("$kind", kind)) ?? 0L);
            var counts = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["characters"] = LiveCount("character"),
                ["worldEntries"] = LiveCount("worldEntry"),
                ["relations"] = LiveCount("relation"),
                ["events"] = LiveCount("event"),
                ["maps"] = LiveCount("map"),
                ["documents"] = LiveCount("document"),
                ["workNodes"] = LiveCount("workNode"),
                ["works"] = LiveCount("work"),
                ["currencies"] = LiveCount("currency"),
                ["chartTemplates"] = LiveCount("chartTemplate"),
                ["charts"] = LiveCount("chart")
            };
            var shell = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = RowString(row, "id"),
                ["name"] = RowString(row, "name"),
                ["description"] = RowString(row, "description"),
                ["formatVersion"] = 1L,
                ["settings"] = JsonValues.Parse(RowString(row, "settings_json")),
                ["revision"] = RowLong(row, "revision"),
                ["createdAt"] = RowString(row, "created_at"),
                ["updatedAt"] = RowString(row, "updated_at"),
                ["works"] = works,
                ["counts"] = counts
            };
            var cover = row.GetValueOrDefault("cover_asset_id") as string;
            if (!string.IsNullOrEmpty(cover)) shell["coverAssetId"] = cover;
            return shell;
        });
    }

    // ---------------------------------------------------------------- articles

    private static Dictionary<string, object?> NodeSummaryFromRow(Dictionary<string, object?> row)
    {
        var folder = RowString(row, "node_type") == "folder";
        var targetKind = RowString(row, "target_kind");
        var summary = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["nodeId"] = RowString(row, "node_id"),
            ["workId"] = RowString(row, "work_id"),
            ["nodeType"] = folder ? "folder" : "article",
            ["order"] = ToLong(row.GetValueOrDefault("order_num")),
            ["childCount"] = LongOr(row.GetValueOrDefault("child_count"), 0L),
            ["nodeRevision"] = LongOr(row.GetValueOrDefault("node_revision"), 1L)
        };
        var parentId = RowString(row, "parent_id");
        if (parentId.Length > 0) summary["parentId"] = parentId;
        var nodeDeleted = row.GetValueOrDefault("node_deleted") as string;
        if (!folder)
        {
            if (targetKind.Length > 0) summary["targetKind"] = targetKind;
            var targetId = RowString(row, "target_id");
            if (targetId.Length > 0) summary["targetId"] = targetId;
        }
        if (folder)
        {
            var title = RowString(row, "node_title");
            summary["title"] = title.Length > 0 ? title : "未命名目录";
            summary["updatedAt"] = RowString(row, "node_updated");
            summary["revision"] = LongOr(row.GetValueOrDefault("node_revision"), 1L);
            var folderSummary = RowString(row, "node_summary");
            if (folderSummary.Length > 0) summary["summary"] = ContentSupport.Truncate(folderSummary);
        }
        else
        {
            var title = RowString(row, "t_title");
            if (title.Length == 0) title = RowString(row, "node_title");
            summary["title"] = title.Length > 0 ? title : "（已丢失的文章）";
            var textSummary = RowString(row, "t_summary");
            if (textSummary.Length > 0) summary["summary"] = textSummary;
            var status = RowString(row, "t_status");
            if (status.Length > 0) summary["status"] = status;
            try
            {
                var tags = JsonValues.Parse(RowString(row, "t_tags")) as List<object?>;
                if (tags is not null) summary["tags"] = tags.OfType<string>().Cast<object?>().ToList();
            }
            catch
            {
                // ignore malformed tags
            }
            var category = RowString(row, "t_category");
            if (category.Length > 0) summary["categoryId"] = category;
            if (row.GetValueOrDefault("t_word_count") is not null) summary["wordCount"] = LongOr(row.GetValueOrDefault("t_word_count"), 0L);
            var updated = RowString(row, "t_updated");
            summary["updatedAt"] = updated.Length > 0 ? updated : RowString(row, "node_updated");
            summary["revision"] = row.GetValueOrDefault("t_revision") is not null
                ? LongOr(row.GetValueOrDefault("t_revision"), 1L)
                : LongOr(row.GetValueOrDefault("node_revision"), 1L);
            if (targetKind == "currency")
            {
                var currencyJson = RowString(row, "t_currency");
                if (currencyJson.Length > 0 && currencyJson != "{}")
                {
                    try { summary["currency"] = JsonValues.Parse(currencyJson); } catch { /* ignore */ }
                }
            }
            var targetDeleted = row.GetValueOrDefault("t_deleted") as string;
            var deletedAt = !string.IsNullOrEmpty(nodeDeleted) ? nodeDeleted : targetDeleted;
            if (!string.IsNullOrEmpty(deletedAt)) summary["deletedAt"] = deletedAt;
        }
        if (folder && !string.IsNullOrEmpty(nodeDeleted)) summary["deletedAt"] = nodeDeleted;
        if (!folder && summary.TryGetValue("deletedAt", out var existing) && existing is null) summary.Remove("deletedAt");
        return summary;
    }

    private static Dictionary<string, object?> ArticleSummaryFromRow(Dictionary<string, object?> row, string workId)
    {
        var kind = RowString(row, "kind");
        var summary = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["nodeId"] = "",
            ["workId"] = workId,
            ["nodeType"] = "article",
            ["order"] = 0L,
            ["targetKind"] = kind,
            ["targetId"] = RowString(row, "id"),
            ["title"] = RowString(row, "title"),
            ["childCount"] = 0L,
            ["updatedAt"] = RowString(row, "updated_at"),
            ["revision"] = LongOr(row.GetValueOrDefault("revision"), 1L)
        };
        var summaryText = RowString(row, "summary_text");
        if (summaryText.Length > 0) summary["summary"] = summaryText;
        var status = RowString(row, "status");
        if (status.Length > 0) summary["status"] = status;
        try
        {
            var tags = JsonValues.Parse(RowString(row, "tags_json")) as List<object?>;
            if (tags is not null) summary["tags"] = tags.OfType<string>().Cast<object?>().ToList();
        }
        catch
        {
            // ignore
        }
        var category = RowString(row, "category_id");
        if (category.Length > 0) summary["categoryId"] = category;
        summary["wordCount"] = LongOr(row.GetValueOrDefault("word_count"), 0L);
        if (kind == "currency")
        {
            var currencyJson = RowString(row, "currency_json");
            if (currencyJson.Length > 0 && currencyJson != "{}")
            {
                try { summary["currency"] = JsonValues.Parse(currencyJson); } catch { /* ignore */ }
            }
        }
        var deleted = row.GetValueOrDefault("deleted_at") as string;
        if (!string.IsNullOrEmpty(deleted)) summary["deletedAt"] = deleted;
        return summary;
    }

    private static bool MatchesContentFilter(Dictionary<string, object?> summary, Dictionary<string, object?>? filter)
    {
        if (filter is null) return true;
        var statuses = StringList(filter.GetValueOrDefault("statuses"));
        if (statuses.Count > 0)
        {
            var status = summary.GetValueOrDefault("status") as string ?? string.Empty;
            if (!statuses.Contains(status)) return false;
        }
        var tagsFilter = StringList(filter.GetValueOrDefault("tags"));
        if (tagsFilter.Count > 0)
        {
            var tags = StringList(summary.GetValueOrDefault("tags"));
            if (!tagsFilter.Any(tags.Contains)) return false;
        }
        var categories = StringList(filter.GetValueOrDefault("categories"));
        if (categories.Count > 0)
        {
            var category = summary.GetValueOrDefault("categoryId") as string ?? string.Empty;
            if (!categories.Contains(category)) return false;
        }
        var nodeTypes = StringList(filter.GetValueOrDefault("nodeTypes"));
        if (nodeTypes.Count > 0)
        {
            var nodeType = summary.GetValueOrDefault("nodeType") as string ?? string.Empty;
            if (!nodeTypes.Contains(nodeType)) return false;
        }
        var targetKinds = StringList(filter.GetValueOrDefault("targetKinds"));
        if (targetKinds.Count > 0)
        {
            var kind = summary.GetValueOrDefault("nodeType") as string == "folder"
                ? "folder"
                : summary.GetValueOrDefault("targetKind") as string ?? string.Empty;
            if (!targetKinds.Contains(kind)) return false;
        }
        var text = filter.GetValueOrDefault("text") as string ?? string.Empty;
        if (text.Trim().Length > 0)
        {
            var needle = text.Trim();
            var haystack = new StringBuilder();
            haystack.Append(summary.GetValueOrDefault("title") as string ?? string.Empty);
            haystack.Append(' ');
            haystack.Append(summary.GetValueOrDefault("summary") as string ?? string.Empty);
            if (summary.GetValueOrDefault("currency") is Dictionary<string, object?> currency)
            {
                haystack.Append(' ').Append(ContentSupport.Str(currency, "code")).Append(' ').Append(ContentSupport.Str(currency, "symbol"));
                foreach (var anchor in ContentSupport.List(currency.GetValueOrDefault("anchors")))
                {
                    if (anchor is Dictionary<string, object?> anchorMap && ContentSupport.Str(anchorMap, "type") == "item")
                    {
                        haystack.Append(' ').Append(ContentSupport.Str(anchorMap, "name"));
                    }
                }
            }
            if (!haystack.ToString().Contains(needle, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    public object ListArticles(string projectId, Dictionary<string, object?> query)
    {
        return _db.Transaction(() =>
        {
            ContentSupport.EnsureProjectContent(_db, projectId);
            var mode = query.GetValueOrDefault("mode") as string ?? "tree";
            var scope = query.GetValueOrDefault("scope") as string ?? "work";
            var workId = query.GetValueOrDefault("workId") as string ?? string.Empty;
            var kindFilter = query.GetValueOrDefault("kind") as string ?? string.Empty;
            var includeDeleted = query.GetValueOrDefault("includeDeleted") is true;
            var filter = query.GetValueOrDefault("filter") as Dictionary<string, object?>;
            var updatedSince = query.GetValueOrDefault("updatedSince") as string ?? string.Empty;
            var items = new List<Dictionary<string, object?>>();

            if (scope == "unassigned")
            {
                var rows = _db.Query(
                    """
                    SELECT t.* FROM entities t
                    WHERE t.project_id = $projectId AND t.kind IN ('document','worldEntry','currency','chart')
                      AND NOT EXISTS (
                        SELECT 1 FROM entities n WHERE n.project_id = t.project_id AND n.kind = 'workNode'
                          AND n.node_type = 'article' AND n.deleted_at IS NULL
                          AND n.target_kind = t.kind AND n.target_id = t.id)
                    ORDER BY t.updated_at DESC, t.id;
                    """,
                    ("$projectId", projectId));
                foreach (var row in rows)
                {
                    if (!includeDeleted && !string.IsNullOrEmpty(row.GetValueOrDefault("deleted_at") as string)) continue;
                    if (kindFilter.Length > 0 && RowString(row, "kind") != kindFilter) continue;
                    var summary = ArticleSummaryFromRow(row, workId);
                    if (updatedSince.Length > 0 && string.CompareOrdinal(RowString(summary, "updatedAt"), updatedSince) < 0) continue;
                    if (!MatchesContentFilter(summary, filter)) continue;
                    items.Add(summary);
                }
            }
            else
            {
                var sql = new StringBuilder($"""
                    SELECT {NodeSelectColumns}
                    FROM entities n LEFT JOIN entities t
                      ON t.project_id = n.project_id AND t.kind = n.target_kind AND t.id = n.target_id
                    WHERE n.project_id = $projectId AND n.kind = 'workNode'
                    """);
                var parameters = new List<(string, object?)> { ("$projectId", projectId) };
                if (workId.Length > 0)
                {
                    sql.Append(" AND n.work_id = $workId");
                    parameters.Add(("$workId", workId));
                }
                if (mode == "tree")
                {
                    var parentId = query.GetValueOrDefault("parentId") as string ?? string.Empty;
                    sql.Append(" AND n.parent_id = $parentId");
                    parameters.Add(("$parentId", parentId));
                }
                sql.Append(" ORDER BY n.order_num, n.id;");
                var rows = _db.Query(sql.ToString(), parameters.ToArray());
                foreach (var row in rows)
                {
                    if (!includeDeleted && (!string.IsNullOrEmpty(row.GetValueOrDefault("node_deleted") as string) ||
                                            !string.IsNullOrEmpty(row.GetValueOrDefault("t_deleted") as string)))
                    {
                        continue;
                    }
                    if (kindFilter.Length > 0 && RowString(row, "target_kind") != kindFilter) continue;
                    var summary = NodeSummaryFromRow(row);
                    if (updatedSince.Length > 0 && string.CompareOrdinal(RowString(summary, "updatedAt"), updatedSince) < 0) continue;
                    if (!MatchesContentFilter(summary, filter)) continue;
                    items.Add(summary);
                }
            }

            var sort = query.GetValueOrDefault("sort") as string ?? "manual";
            items.Sort((a, b) =>
            {
                int primary;
                if (sort == "updatedAt")
                {
                    primary = string.CompareOrdinal(RowString(b, "updatedAt"), RowString(a, "updatedAt"));
                }
                else if (sort == "title")
                {
                    primary = string.CompareOrdinal(RowString(a, "title"), RowString(b, "title"));
                }
                else if (sort == "wordCount")
                {
                    primary = LongOr(b.GetValueOrDefault("wordCount"), 0L).CompareTo(LongOr(a.GetValueOrDefault("wordCount"), 0L));
                }
                else
                {
                    primary = LongOr(a.GetValueOrDefault("order"), 0L).CompareTo(LongOr(b.GetValueOrDefault("order"), 0L));
                }
                return primary != 0
                    ? primary
                    : string.CompareOrdinal(a.GetValueOrDefault("nodeId") as string ?? string.Empty,
                        b.GetValueOrDefault("nodeId") as string ?? string.Empty);
            });

            var limit = (int)Math.Clamp(LongOr(query.GetValueOrDefault("limit"), 100L), 1L, 500L);
            var cursor = query.GetValueOrDefault("cursor") as string;
            var offset = DecodeOffsetCursor(cursor);
            var page = items.Skip(offset).Take(limit).Select(item => (object?)item).ToList();
            var hasMore = items.Count > offset + limit;
            var result = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["items"] = page,
                ["hasMore"] = hasMore
            };
            if (hasMore) result["nextCursor"] = EncodeOffsetCursor(offset + limit);
            return result;
        });
    }

    public object GetArticle(string projectId, string kind, string id)
    {
        if (!ContentSupport.ArticleKinds.Contains(kind))
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidKind, "未知的文章类型",
                new Dictionary<string, object?> { ["kind"] = kind });
        }
        ContentSupport.EnsureProjectContent(_db, projectId);
        var row = First(_db.Query(
            "SELECT data_json FROM entities WHERE project_id = $projectId AND kind = $kind AND id = $id;",
            ("$projectId", projectId), ("$kind", kind), ("$id", id)));
        if (row is null)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.NotFound, "文章不存在",
                new Dictionary<string, object?> { ["kind"] = kind, ["id"] = id });
        }
        return JsonValues.Parse(RowString(row, "data_json"))!;
    }

    public object? LocateArticle(string projectId, string kind, string id)
    {
        ContentSupport.EnsureProjectContent(_db, projectId);
        var row = First(_db.Query(
            """
            SELECT work_id, id FROM entities
            WHERE project_id = $projectId AND kind = 'workNode' AND node_type = 'article'
              AND target_kind = $kind AND target_id = $id AND deleted_at IS NULL
            ORDER BY updated_at DESC LIMIT 1;
            """,
            ("$projectId", projectId), ("$kind", kind), ("$id", id)));
        if (row is null) return null;
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["workId"] = RowString(row, "work_id"),
            ["nodeId"] = RowString(row, "id")
        };
    }

    public List<object?> ListChartTemplates(string projectId)
    {
        ContentSupport.EnsureProjectContent(_db, projectId);
        var rows = _db.Query(
            """
            SELECT data_json FROM entities
            WHERE project_id = $projectId AND kind = 'chartTemplate' AND deleted_at IS NULL
            ORDER BY updated_at DESC, title;
            """,
            ("$projectId", projectId));
        return rows.Select(row => JsonValues.Parse(RowString(row, "data_json"))!).ToList();
    }

    public List<object?> ListCharts(string projectId, Dictionary<string, object?>? query = null)
    {
        ContentSupport.EnsureProjectContent(_db, projectId);
        query ??= new Dictionary<string, object?>();
        var includeDeleted = query.GetValueOrDefault("includeDeleted") is true;
        var rows = _db.Query(
            "SELECT * FROM entities WHERE project_id = $projectId AND kind = 'chart';",
            ("$projectId", projectId));
        var result = new List<object?>();
        foreach (var row in rows)
        {
            if (!includeDeleted && !string.IsNullOrEmpty(row.GetValueOrDefault("deleted_at") as string)) continue;
            var templateId = query.GetValueOrDefault("templateId") as string ?? string.Empty;
            if (templateId.Length > 0 && RowString(row, "template_id") != templateId) continue;
            if (query.GetValueOrDefault("standaloneOnly") is true && RowString(row, "chart_target_key").Length > 0) continue;
            var targetKind = query.GetValueOrDefault("targetKind") as string ?? string.Empty;
            if (targetKind.Length > 0 && RowString(row, "target_kind") != targetKind) continue;
            var targetId = query.GetValueOrDefault("targetId") as string ?? string.Empty;
            if (targetId.Length > 0 && RowString(row, "target_id") != targetId) continue;
            result.Add(JsonValues.Parse(RowString(row, "data_json"))!);
        }
        return result;
    }

    // ---------------------------------------------------------------- commit

    private static Dictionary<string, object?> CloneEntity(Dictionary<string, object?> entity)
    {
        return (Dictionary<string, object?>)JsonValues.Parse(JsonValues.Stringify(entity))!;
    }

    private static Dictionary<string, object?> MergeEntityPatch(Dictionary<string, object?> entity,
        Dictionary<string, object?> patch)
    {
        var kind = patch.GetValueOrDefault("kind") as string ?? string.Empty;
        var merged = CloneEntity(entity);
        var set = patch.GetValueOrDefault("set") as Dictionary<string, object?> ?? new();
        foreach (var (key, value) in set)
        {
            if (key == "id" || key == "revision" || key == "updatedAt") continue;
            merged[key] = value is null ? null : JsonValues.Parse(JsonValues.Stringify(value));
        }
        foreach (var key in StringList(patch.GetValueOrDefault("unset"))) merged.Remove(key);
        if (kind == "document")
        {
            var hasContent = set.ContainsKey("content");
            var hasText = set.ContainsKey("contentText");
            var hasWordCount = set.ContainsKey("wordCount");
            if (hasContent && !hasText) merged["contentText"] = ContentSupport.RichTextPlain(merged.GetValueOrDefault("content"));
            if ((hasContent || hasText) && !hasWordCount)
            {
                var text = merged.GetValueOrDefault("contentText") as string ?? string.Empty;
                merged["wordCount"] = (long)ContentSupport.CountWords(text);
            }
        }
        else if (kind is "worldEntry" or "currency")
        {
            var bodyKey = kind == "currency" ? "body" : "body";
            var hasBody = set.ContainsKey(bodyKey);
            var hasText = set.ContainsKey("bodyText");
            if (hasBody && !hasText) merged["bodyText"] = ContentSupport.RichTextPlain(merged.GetValueOrDefault(bodyKey));
        }
        return merged;
    }

    private static void CheckNodeStructure(Database db, string projectId,
        IReadOnlyDictionary<string, Dictionary<string, object?>> nodes,
        IEnumerable<Dictionary<string, object?>>? pendingWorks = null)
    {
        var works = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in db.Query("SELECT id, data_json FROM entities WHERE project_id = $projectId AND kind = 'work';",
                     ("$projectId", projectId)))
        {
            if (JsonValues.Parse(RowString(row, "data_json")) is Dictionary<string, object?> work)
            {
                works[RowString(row, "id")] = ContentSupport.Str(work, "kind");
            }
        }
        if (pendingWorks is not null)
        {
            foreach (var work in pendingWorks)
            {
                var id = ContentSupport.Str(work, "id");
                if (id.Length > 0) works[id] = ContentSupport.Str(work, "kind");
            }
        }
        var allowed = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["novel"] = new[] { "document", "chart" },
            ["worldbook"] = new[] { "worldEntry", "document", "currency", "chart" },
            ["setting"] = new[] { "document", "chart" },
            ["characterbook"] = new[] { "document", "chart" },
            ["chronicle"] = new[] { "document", "chart" },
            ["custom"] = new[] { "document", "chart" }
        };
        var active = nodes.Values.Where(node => node.GetValueOrDefault("deletedAt") is not string).ToList();
        var seenTargets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in active)
        {
            var id = ContentSupport.Str(node, "id");
            var workId = ContentSupport.Str(node, "workId");
            if (!works.TryGetValue(workId, out var workKind))
            {
                throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"节点 {id} 所属作品不存在",
                    new Dictionary<string, object?> { ["code"] = "work_missing", ["path"] = $"workNodes.{id}.workId" });
            }
            var nodeType = ContentSupport.Str(node, "nodeType");
            if (nodeType == "article")
            {
                var targetKind = ContentSupport.Str(node, "targetKind");
                var targetId = ContentSupport.Str(node, "targetId");
                if (targetKind.Length == 0 || targetId.Length == 0)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"文章节点 {id} 缺少 targetKind/targetId",
                        new Dictionary<string, object?> { ["code"] = "node_target_missing", ["path"] = $"workNodes.{id}" });
                }
                if (!allowed.TryGetValue(workKind, out var kinds) || !kinds.Contains(targetKind))
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"作品不允许放置 {targetKind} 类型条目",
                        new Dictionary<string, object?> { ["code"] = "target_kind_not_allowed", ["path"] = $"workNodes.{id}.targetKind" });
                }
                var key = $"{targetKind}:{targetId}";
                if (!seenTargets.Add(key))
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"同一文章被多个节点指向：{key}",
                        new Dictionary<string, object?> { ["code"] = "duplicate_target", ["path"] = $"workNodes.{id}" });
                }
            }
            var parentId = ContentSupport.Str(node, "parentId");
            if (parentId.Length > 0)
            {
                if (!nodes.TryGetValue(parentId, out var parent) || parent.GetValueOrDefault("deletedAt") is string)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"节点 {id} 的父节点不存在",
                        new Dictionary<string, object?> { ["code"] = "node_parent_invalid", ["path"] = $"workNodes.{id}.parentId" });
                }
                if (ContentSupport.Str(parent, "workId") != workId)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, "不能跨作品移动节点",
                        new Dictionary<string, object?> { ["code"] = "node_parent_invalid", ["path"] = $"workNodes.{id}.parentId" });
                }
                var guard = new HashSet<string>(StringComparer.Ordinal);
                var cursor = parentId;
                while (cursor.Length > 0 && guard.Add(cursor))
                {
                    if (cursor == id)
                    {
                        throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, "不能把节点移动到自身后代下面",
                            new Dictionary<string, object?> { ["code"] = "node_parent_invalid", ["path"] = $"workNodes.{id}.parentId" });
                    }
                    cursor = nodes.TryGetValue(cursor, out var next) ? ContentSupport.Str(next, "parentId") : string.Empty;
                }
            }
        }
    }

    private Dictionary<string, object?> QueryNodeSummary(string projectId, string nodeId)
    {
        var row = First(_db.Query(
            $"""
            SELECT {NodeSelectColumns}
            FROM entities n LEFT JOIN entities t
              ON t.project_id = n.project_id AND t.kind = n.target_kind AND t.id = n.target_id
            WHERE n.project_id = $projectId AND n.kind = 'workNode' AND n.id = $nodeId;
            """,
            ("$projectId", projectId), ("$nodeId", nodeId)));
        return row is null
            ? new Dictionary<string, object?>(StringComparer.Ordinal)
            : NodeSummaryFromRow(row);
    }

    private List<Dictionary<string, object?>> QueryNodeSummariesByTarget(string projectId, string kind, string id)
    {
        var rows = _db.Query(
            $"""
            SELECT {NodeSelectColumns}
            FROM entities n LEFT JOIN entities t
              ON t.project_id = n.project_id AND t.kind = n.target_kind AND t.id = n.target_id
            WHERE n.project_id = $projectId AND n.kind = 'workNode' AND n.node_type = 'article'
              AND n.target_kind = $kind AND n.target_id = $id;
            """,
            ("$projectId", projectId), ("$kind", kind), ("$id", id));
        return rows.Select(NodeSummaryFromRow).ToList();
    }

    public object CommitContent(string projectId, Dictionary<string, object?> batch)
    {
        var patches = batch.GetValueOrDefault("patches") as List<object?> ?? new List<object?>();
        var puts = batch.GetValueOrDefault("puts") as List<object?> ?? new List<object?>();
        var deletes = batch.GetValueOrDefault("deletes") as List<object?> ?? new List<object?>();
        var projectPatch = batch.GetValueOrDefault("project") as Dictionary<string, object?>;
        var settings = batch.GetValueOrDefault("settings") as Dictionary<string, object?>;
        var commitMeta = batch.GetValueOrDefault("commit") as Dictionary<string, object?>;

        return _db.Transaction(() =>
        {
            ContentSupport.EnsureProjectContent(_db, projectId);
            var row = RequireProject(projectId);
            var currentRevision = RowLong(row, "revision");
            if ((projectPatch is not null || settings is not null) &&
                LongOr(batch.GetValueOrDefault("projectBaseRevision"), -1L) != currentRevision)
            {
                var expected = LongOr(batch.GetValueOrDefault("projectBaseRevision"), -1L);
                throw new RpcException(ProtocolConstants.ErrorIds.RevisionConflict, "版本冲突：工程已被其他窗口修改",
                    new Dictionary<string, object?>
                    {
                        ["expectedRevision"] = expected,
                        ["currentRevision"] = currentRevision
                    });
            }

            var before = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
            var after = new Dictionary<string, Dictionary<string, object?>?>(StringComparer.Ordinal);
            var touched = new List<(string Kind, string Id)>();
            var touchedSet = new HashSet<string>(StringComparer.Ordinal);
            void Touch(string kind, string id)
            {
                var key = $"{kind}:{id}";
                if (touchedSet.Add(key)) touched.Add((kind, id));
            }

            foreach (var item in patches)
            {
                var patch = AsMap(item, "patch 必须是对象");
                var kind = patch.GetValueOrDefault("kind") as string ?? string.Empty;
                var id = patch.GetValueOrDefault("id") as string ?? string.Empty;
                if (!KindToCollection.ContainsKey(kind) || id.Length == 0)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, "patch 缺少合法的 kind 或 id");
                }
                var existing = First(_db.Query(
                    "SELECT data_json, revision FROM entities WHERE project_id = $p AND kind = $kind AND id = $id;",
                    ("$p", projectId), ("$kind", kind), ("$id", id)));
                if (existing is null)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.NotFound, "待更新实体不存在",
                        new Dictionary<string, object?> { ["kind"] = kind, ["id"] = id });
                }
                var baseRevision = BaseRevisionOf(patch, "baseRevision");
                var actual = RowLong(existing, "revision");
                if (baseRevision != actual)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.RevisionConflict,
                        $"实体 {kind}/{id} 已在别处更新（期望 {baseRevision}，实际 {actual}）",
                        new Dictionary<string, object?>
                        {
                            ["kind"] = kind, ["id"] = id, ["expected"] = baseRevision, ["actual"] = actual
                        });
                }
                var entity = JsonValues.Parse(RowString(existing, "data_json")) as Dictionary<string, object?> ?? new();
                before[$"{kind}:{id}"] = CloneEntity(entity);
                Touch(kind, id);
            }
            foreach (var item in deletes)
            {
                var del = AsMap(item, "delete 必须是对象");
                var kind = del.GetValueOrDefault("kind") as string ?? string.Empty;
                var id = del.GetValueOrDefault("id") as string ?? string.Empty;
                var existing = First(_db.Query(
                    "SELECT data_json, revision FROM entities WHERE project_id = $p AND kind = $kind AND id = $id;",
                    ("$p", projectId), ("$kind", kind), ("$id", id)));
                if (existing is null)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.NotFound, "待删除实体不存在",
                        new Dictionary<string, object?> { ["kind"] = kind, ["id"] = id });
                }
                var baseRevision = BaseRevisionOf(del, "baseRevision");
                var actual = RowLong(existing, "revision");
                if (baseRevision != actual)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.RevisionConflict,
                        $"实体 {kind}/{id} 已在别处更新（期望 {baseRevision}，实际 {actual}）",
                        new Dictionary<string, object?>
                        {
                            ["kind"] = kind, ["id"] = id, ["expected"] = baseRevision, ["actual"] = actual
                        });
                }
                var entity = JsonValues.Parse(RowString(existing, "data_json")) as Dictionary<string, object?> ?? new();
                before[$"{kind}:{id}"] = CloneEntity(entity);
                Touch(kind, id);
            }
            foreach (var item in puts)
            {
                var put = AsMap(item, "put 必须是对象");
                var kind = put.GetValueOrDefault("kind") as string ?? string.Empty;
                if (!KindToCollection.ContainsKey(kind))
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.InvalidKind, "未知的实体类型", new Dictionary<string, object?> { ["kind"] = kind });
                }
                var entity = AsMap(put.GetValueOrDefault("entity"), "实体必须是对象");
                var id = entity.GetValueOrDefault("id") as string ?? string.Empty;
                if (id.Length == 0)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.InvalidEntity, "实体缺少 id", new Dictionary<string, object?> { ["kind"] = kind });
                }
                var existing = First(_db.Query(
                    "SELECT data_json FROM entities WHERE project_id = $p AND kind = $kind AND id = $id;",
                    ("$p", projectId), ("$kind", kind), ("$id", id)));
                before[$"{kind}:{id}"] = existing is null
                    ? null!
                    : CloneEntity(JsonValues.Parse(RowString(existing, "data_json")) as Dictionary<string, object?> ?? new());
                if (!before.ContainsKey($"{kind}:{id}")) before[$"{kind}:{id}"] = null!;
                Touch(kind, id);
            }

            // 结构校验（只针对触及 workNode/work 时）
            if (touched.Any(t => t.Kind is "workNode" or "work"))
            {
                var nodes = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
                foreach (var nodeRow in _db.Query(
                             "SELECT data_json FROM entities WHERE project_id = $p AND kind = 'workNode';",
                             ("$p", projectId)))
                {
                    if (JsonValues.Parse(RowString(nodeRow, "data_json")) is Dictionary<string, object?> node)
                    {
                        nodes[ContentSupport.Str(node, "id")] = node;
                    }
                }
                foreach (var item in puts)
                {
                    var put = AsMap(item, "put 必须是对象");
                    if (put.GetValueOrDefault("kind") as string != "workNode") continue;
                    var entity = CloneEntity(AsMap(put.GetValueOrDefault("entity"), "实体必须是对象"));
                    nodes[ContentSupport.Str(entity, "id")] = entity;
                }
                foreach (var item in patches)
                {
                    var patch = AsMap(item, "patch 必须是对象");
                    if (patch.GetValueOrDefault("kind") as string != "workNode") continue;
                    var id = patch.GetValueOrDefault("id") as string ?? string.Empty;
                    if (nodes.TryGetValue(id, out var existingNode))
                    {
                        nodes[id] = MergeEntityPatch(existingNode, patch);
                    }
                }
                foreach (var item in deletes)
                {
                    var del = AsMap(item, "delete 必须是对象");
                    if (del.GetValueOrDefault("kind") as string != "workNode") continue;
                    var id = del.GetValueOrDefault("id") as string ?? string.Empty;
                    if (nodes.Values.Any(node => ContentSupport.Str(node, "parentId") == id &&
                                                 node.GetValueOrDefault("deletedAt") is not string))
                    {
                        throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"目录节点 {id} 仍有子节点",
                            new Dictionary<string, object?> { ["code"] = "delete_has_children", ["path"] = $"workNodes.{id}" });
                    }
                    nodes.Remove(id);
                }
                var pendingWorks = new List<Dictionary<string, object?>>();
                foreach (var item in puts)
                {
                    var put = AsMap(item, "put 必须是对象");
                    if (put.GetValueOrDefault("kind") as string != "work") continue;
                    pendingWorks.Add(CloneEntity(AsMap(put.GetValueOrDefault("entity"), "实体必须是对象")));
                }
                foreach (var item in patches)
                {
                    var patch = AsMap(item, "patch 必须是对象");
                    if (patch.GetValueOrDefault("kind") as string != "work") continue;
                    var id = patch.GetValueOrDefault("id") as string ?? string.Empty;
                    var baseWork = before.GetValueOrDefault($"work:{id}");
                    if (baseWork is not null) pendingWorks.Add(MergeEntityPatch(baseWork, patch));
                }
                CheckNodeStructure(_db, projectId, nodes, pendingWorks);
            }

            var revision = currentRevision + 1;
            var committedAt = Ids.NowIso();
            var commitPuts = new List<(string, Dictionary<string, object?>)>();
            var commitDeletes = new List<(string, string)>();
            var touchedEntities = new List<(string Kind, string Id)>();

            foreach (var item in puts)
            {
                var put = AsMap(item, "put 必须是对象");
                var kind = put.GetValueOrDefault("kind") as string ?? string.Empty;
                var entity = CloneEntity(AsMap(put.GetValueOrDefault("entity"), "实体必须是对象"));
                entity["revision"] = revision;
                entity["updatedAt"] = committedAt;
                var id = ContentSupport.Str(entity, "id");
                InsertContentRow(projectId, kind, entity, revision, committedAt);
                after[$"{kind}:{id}"] = entity;
                commitPuts.Add((kind, entity));
                touchedEntities.Add((kind, id));
            }
            foreach (var item in patches)
            {
                var patch = AsMap(item, "patch 必须是对象");
                var kind = patch.GetValueOrDefault("kind") as string ?? string.Empty;
                var id = patch.GetValueOrDefault("id") as string ?? string.Empty;
                var key = $"{kind}:{id}";
                var baseEntity = after.GetValueOrDefault(key) ?? before.GetValueOrDefault(key);
                if (baseEntity is null)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.NotFound, "待更新实体不存在");
                }
                var merged = MergeEntityPatch(baseEntity, patch);
                merged["id"] = id;
                merged["revision"] = revision;
                merged["updatedAt"] = committedAt;
                InsertContentRow(projectId, kind, id, merged, revision, committedAt);
                after[key] = merged;
                commitPuts.Add((kind, merged));
                touchedEntities.Add((kind, id));
            }
            foreach (var item in deletes)
            {
                var del = AsMap(item, "delete 必须是对象");
                var kind = del.GetValueOrDefault("kind") as string ?? string.Empty;
                var id = del.GetValueOrDefault("id") as string ?? string.Empty;
                _db.Execute("DELETE FROM entities WHERE project_id = $p AND kind = $kind AND id = $id;",
                    ("$p", projectId), ("$kind", kind), ("$id", id));
                ContentSupport.ReplaceEntityLinks(_db, projectId, kind, id, null);
                after[$"{kind}:{id}"] = null;
                commitDeletes.Add((kind, id));
                touchedEntities.Add((kind, id));
            }

            // 项目元信息
            var settingsJson = RowString(row, "settings_json");
            if (settings is not null)
            {
                var mergedSettings = JsonValues.Parse(settingsJson) as Dictionary<string, object?> ?? new();
                foreach (var (key, value) in settings) mergedSettings[key] = value;
                settingsJson = JsonValues.Stringify(mergedSettings);
            }
            var name = RowString(row, "name");
            if (projectPatch?.GetValueOrDefault("name") is string patchedName && patchedName.Trim().Length > 0) name = patchedName.Trim();
            var description = projectPatch?.TryGetValue("description", out var patchedDescription) == true
                ? patchedDescription as string ?? RowString(row, "description")
                : RowString(row, "description");
            object? coverAssetId = row.GetValueOrDefault("cover_asset_id");
            if (projectPatch is not null && projectPatch.TryGetValue("coverAssetId", out var patchedCover)) coverAssetId = patchedCover;
            _db.Execute(
                """
                UPDATE projects SET name = $name, description = $description, cover_asset_id = $cover,
                  settings_json = $settings, revision = $revision, updated_at = $updatedAt WHERE id = $id;
                """,
                ("$name", name), ("$description", description), ("$cover", coverAssetId),
                ("$settings", settingsJson), ("$revision", revision), ("$updatedAt", committedAt), ("$id", projectId));

            // 历史记录
            var changes = new List<object?>();
            foreach (var item in touchedEntities)
            {
                var key = $"{item.Kind}:{item.Id}";
                var beforeEntity = before.GetValueOrDefault(key);
                var afterEntity = after.GetValueOrDefault(key);
                if (beforeEntity is null && afterEntity is null) continue;
                var action = beforeEntity is null ? "added" : afterEntity is null ? "removed" : "modified";
                var labelEntity = afterEntity ?? beforeEntity!;
                changes.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["kind"] = item.Kind,
                    ["id"] = item.Id,
                    ["label"] = EntityLabel(item.Kind, labelEntity),
                    ["action"] = action
                });
            }
            if (settings is not null)
            {
                changes.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["kind"] = "settings", ["id"] = "settings", ["label"] = "工程设置", ["action"] = "modified"
                });
            }
            if (projectPatch is not null)
            {
                changes.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["kind"] = "meta", ["id"] = "meta", ["label"] = "工程信息", ["action"] = "modified"
                });
            }
            var metaForCommit = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["source"] = commitMeta?.GetValueOrDefault("source") as string ?? "local",
                ["changes"] = changes
            };
            if (commitMeta?.GetValueOrDefault("label") is string commitLabel && commitLabel.Length > 0) metaForCommit["label"] = commitLabel;
            var branchId = (commitMeta?.GetValueOrDefault("branchId") as string) ?? (batch.GetValueOrDefault("branchId") as string);
            InsertCommit(BuildCommitRecord(projectId, revision, committedAt, commitPuts, commitDeletes, settings,
                projectPatch, metaForCommit, branchId));
            TouchBranch(projectId, branchId, revision, currentRevision);

            // 返回值：entityRevisions 与受影响节点/文章摘要
            var entityRevisions = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var item in touchedEntities)
            {
                var key = $"{item.Kind}:{item.Id}";
                if (after.GetValueOrDefault(key) is not null) entityRevisions[key] = revision;
            }
            var summaries = new List<object?>();
            var summarizedNodes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in touchedEntities)
            {
                if (item.Kind == "workNode")
                {
                    if (!summarizedNodes.Add(item.Id)) continue;
                    var exists = _db.Scalar(
                        "SELECT COUNT(*) FROM entities WHERE project_id = $p AND kind = 'workNode' AND id = $id;",
                        ("$p", projectId), ("$id", item.Id)) is long count && count > 0;
                    if (exists) summaries.Add(QueryNodeSummary(projectId, item.Id));
                }
            }
            foreach (var item in touchedEntities)
            {
                if (!ContentSupport.ArticleKinds.Contains(item.Kind)) continue;
                var nodes = QueryNodeSummariesByTarget(projectId, item.Kind, item.Id);
                if (nodes.Count > 0)
                {
                    foreach (var nodeSummary in nodes)
                    {
                        var nodeId = nodeSummary.GetValueOrDefault("nodeId") as string ?? string.Empty;
                        if (summarizedNodes.Add(nodeId)) summaries.Add(nodeSummary);
                    }
                    continue;
                }
                var articleRow = First(_db.Query(
                    "SELECT * FROM entities WHERE project_id = $p AND kind = $kind AND id = $id;",
                    ("$p", projectId), ("$kind", item.Kind), ("$id", item.Id)));
                if (articleRow is not null) summaries.Add(ArticleSummaryFromRow(articleRow, string.Empty));
            }

            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["revision"] = revision,
                ["committedAt"] = committedAt,
                ["entityRevisions"] = entityRevisions,
                ["summaries"] = summaries
            };
        });
    }

    private static long BaseRevisionOf(Dictionary<string, object?> item, string key)
    {
        var value = item.GetValueOrDefault(key);
        if (value is long or int or ulong or double) return ToLong(value);
        throw new RpcException(ProtocolConstants.ErrorIds.InvalidRequest, $"{key} 必须是整数");
    }

    private void InsertContentRow(string projectId, string kind, Dictionary<string, object?> entity, long revision, string updatedAt)
    {
        InsertContentRow(projectId, kind, ContentSupport.Str(entity, "id"), entity, revision, updatedAt);
    }

    private void InsertContentRow(string projectId, string kind, string id, Dictionary<string, object?> entity, long revision, string updatedAt)
    {
        var columns = ContentSupport.BuildColumns(kind, entity, out var textBlob);
        _db.Execute(
            """
            INSERT INTO entities (project_id, kind, id, data_json, text_blob, revision, updated_at,
              work_id, parent_id, order_num, title, summary_text, status, tags_json, category_id, word_count,
              node_type, target_kind, target_id, template_id, chart_target_key, currency_json, deleted_at)
            VALUES ($projectId, $kind, $id, $data, $text, $revision, $updatedAt,
              $workId, $parentId, $orderNum, $title, $summary, $status, $tags, $categoryId, $wordCount,
              $nodeType, $targetKind, $targetId, $templateId, $chartTargetKey, $currencyJson, $deletedAt)
            ON CONFLICT(project_id, kind, id) DO UPDATE SET
              data_json = excluded.data_json, text_blob = excluded.text_blob, revision = excluded.revision,
              updated_at = excluded.updated_at, work_id = excluded.work_id, parent_id = excluded.parent_id,
              order_num = excluded.order_num, title = excluded.title, summary_text = excluded.summary_text,
              status = excluded.status, tags_json = excluded.tags_json, category_id = excluded.category_id,
              word_count = excluded.word_count, node_type = excluded.node_type, target_kind = excluded.target_kind,
              target_id = excluded.target_id, template_id = excluded.template_id,
              chart_target_key = excluded.chart_target_key, currency_json = excluded.currency_json,
              deleted_at = excluded.deleted_at;
            """,
            ("$projectId", projectId), ("$kind", kind), ("$id", id),
            ("$data", JsonValues.Stringify(entity)), ("$text", textBlob),
            ("$revision", revision), ("$updatedAt", updatedAt),
            ("$workId", columns["work_id"]), ("$parentId", columns["parent_id"]), ("$orderNum", columns["order_num"]),
            ("$title", columns["title"]), ("$summary", columns["summary_text"]), ("$status", columns["status"]),
            ("$tags", columns["tags_json"]), ("$categoryId", columns["category_id"]), ("$wordCount", columns["word_count"]),
            ("$nodeType", columns["node_type"]), ("$targetKind", columns["target_kind"]), ("$targetId", columns["target_id"]),
            ("$templateId", columns["template_id"]), ("$chartTargetKey", columns["chart_target_key"]),
            ("$currencyJson", columns["currency_json"]), ("$deletedAt", columns["deleted_at"]));
        if (ContentSupport.ArticleKinds.Contains(kind))
        {
            ContentSupport.ReplaceEntityLinks(_db, projectId, kind, id, entity);
        }
    }

    // ---------------------------------------------------------------- search/backlinks

    public object SearchArticles(string projectId, Dictionary<string, object?> query)
    {
        return _db.Transaction(() =>
        {
            ContentSupport.EnsureProjectContent(_db, projectId);
            var q = (query.GetValueOrDefault("q") as string ?? string.Empty).Trim();
            if (q.Length == 0)
            {
                return new Dictionary<string, object?> { ["items"] = new List<object?>() };
            }
            var workId = query.GetValueOrDefault("workId") as string ?? string.Empty;
            var kindFilter = query.GetValueOrDefault("kind") as string ?? string.Empty;
            var escaped = q.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            var like = $"%{escaped}%";
            var rows = _db.Query(
                """
                SELECT t.*, n.id AS node_id, n.work_id AS node_work_id FROM entities t
                LEFT JOIN entities n ON n.project_id = t.project_id AND n.kind = 'workNode'
                  AND n.node_type = 'article' AND n.deleted_at IS NULL
                  AND n.target_kind = t.kind AND n.target_id = t.id
                WHERE t.project_id = $p AND t.kind IN ('document','worldEntry','currency','chart','chartTemplate','character','event','map')
                  AND (t.text_blob LIKE $like ESCAPE '\' OR t.title LIKE $like ESCAPE '\')
                ORDER BY t.updated_at DESC LIMIT 500;
                """,
                ("$p", projectId), ("$like", like));
            var scored = new List<(int Score, string UpdatedAt, string Id, Dictionary<string, object?> Item)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var kind = RowString(row, "kind");
                var id = RowString(row, "id");
                if (kindFilter.Length > 0 && kind != kindFilter) continue;
                var isArticle = ContentSupport.ArticleKinds.Contains(kind);
                string? work = row.GetValueOrDefault("node_work_id") as string;
                string? nodeId = row.GetValueOrDefault("node_id") as string;
                if (workId.Length > 0)
                {
                    if (!isArticle || work != workId) continue;
                }
                if (!seen.Add($"{kind}:{id}")) continue;
                var title = RowString(row, "title");
                var titleHit = title.Contains(q, StringComparison.OrdinalIgnoreCase);
                var score = titleHit ? 5 : 1;
                var snippetSource = RowString(row, "text_blob");
                var item = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["kind"] = kind,
                    ["id"] = id,
                    ["title"] = title,
                    ["snippet"] = ContentSupport.Truncate(snippetSource, 120),
                    ["updatedAt"] = RowString(row, "updated_at")
                };
                if (!string.IsNullOrEmpty(work)) item["workId"] = work;
                if (!string.IsNullOrEmpty(nodeId)) item["nodeId"] = nodeId;
                scored.Add((score, RowString(row, "updated_at"), id, item));
            }
            var ordered = scored
                .OrderByDescending(entry => entry.Score)
                .ThenByDescending(entry => entry.UpdatedAt, StringComparer.Ordinal)
                .ThenBy(entry => entry.Id, StringComparer.Ordinal)
                .ToList();
            var limit = (int)Math.Clamp(LongOr(query.GetValueOrDefault("limit"), 30L), 1L, 100L);
            var offset = DecodeOffsetCursor(query.GetValueOrDefault("cursor") as string);
            var page = ordered.Skip(offset).Take(limit).Select(entry => (object?)entry.Item).ToList();
            var result = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["items"] = page
            };
            if (ordered.Count > offset + limit) result["nextCursor"] = EncodeOffsetCursor(offset + limit);
            return result;
        });
    }

    public List<object?> Backlinks(string projectId, Dictionary<string, object?> target)
    {
        return _db.Transaction(() =>
        {
            ContentSupport.EnsureProjectContent(_db, projectId);
            var kind = target.GetValueOrDefault("kind") as string ?? string.Empty;
            var id = target.GetValueOrDefault("id") as string ?? string.Empty;
            var title = target.GetValueOrDefault("title") as string ?? string.Empty;
            if (title.Length == 0 && id.Length > 0)
            {
                var row = First(_db.Query(
                    "SELECT title FROM entities WHERE project_id = $p AND kind = $kind AND id = $id;",
                    ("$p", projectId), ("$kind", kind), ("$id", id)));
                title = row is null ? string.Empty : RowString(row, "title");
            }
            var keys = new List<string>();
            if (id.Length > 0) keys.Add($"{kind}:{id}");
            if (title.Length > 0) keys.Add("title:" + ContentSupport.NormalizeTitle(title));
            var result = new List<Dictionary<string, object?>>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var targetKey in keys)
            {
                var rows = _db.Query(
                    "SELECT source_kind, source_id FROM article_links WHERE project_id = $p AND target_key = $key;",
                    ("$p", projectId), ("$key", targetKey));
                foreach (var row in rows)
                {
                    var sourceKind = RowString(row, "source_kind");
                    var sourceId = RowString(row, "source_id");
                    if (sourceKind == kind && sourceId == id) continue;
                    if (!seen.Add($"{sourceKind}:{sourceId}")) continue;
                    var articleRow = First(_db.Query(
                        "SELECT * FROM entities WHERE project_id = $p AND kind = $kind AND id = $id;",
                        ("$p", projectId), ("$kind", sourceKind), ("$id", sourceId)));
                    if (articleRow is null || !string.IsNullOrEmpty(articleRow.GetValueOrDefault("deleted_at") as string)) continue;
                    var nodes = QueryNodeSummariesByTarget(projectId, sourceKind, sourceId)
                        .Where(node => !string.IsNullOrEmpty(node.GetValueOrDefault("nodeId") as string) &&
                                       node.GetValueOrDefault("deletedAt") is not string)
                        .ToList();
                    if (nodes.Count > 0) result.AddRange(nodes);
                    else result.Add(ArticleSummaryFromRow(articleRow, string.Empty));
                }
            }
            return result
                .OrderByDescending(item => RowString(item, "updatedAt"), StringComparer.Ordinal)
                .Select(item => (object?)item)
                .ToList();
        });
    }
}
