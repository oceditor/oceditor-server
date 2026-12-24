using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OcEditor.Server;

/// <summary>多作品内容模型在 SQLite 列上的派生与迁移辅助（与 core services/contentIndex.ts 语义对齐）。</summary>
public static class ContentSupport
{
    public const string DefaultWorldbookId = "wrk_default_worldbook";
    public const string DefaultNovelId = "wrk_default_novel";
    public const long OrderStep = 1024;
    private const string MigratedKeyPrefix = "content.migrated:";

    public static readonly string[] ArticleKinds = { "document", "worldEntry", "currency", "chart" };

    private static readonly Regex WikiPattern = new("\\[\\[([^\\]\\n]{1,120})\\]\\]", RegexOptions.Compiled);
    private static readonly Regex MentionPattern = new("@([\\u3400-\\u9fffA-Za-z0-9_·-]{1,40})", RegexOptions.Compiled);

    public static Dictionary<string, object?>? Dict(object? value) => value as Dictionary<string, object?>;

    public static List<object?> List(object? value) => value as List<object?> ?? new List<object?>();

    public static string Str(Dictionary<string, object?>? map, string key)
    {
        if (map is null) return string.Empty;
        return map.GetValueOrDefault(key) switch
        {
            string text => text,
            null => string.Empty,
            var other => Convert.ToString(other, CultureInfo.InvariantCulture) ?? string.Empty
        };
    }

    public static long Long(Dictionary<string, object?>? map, string key, long fallback = 0)
    {
        if (map is null) return fallback;
        return map.GetValueOrDefault(key) switch
        {
            long number => number,
            int number => number,
            ulong number => (long)number,
            double number => (long)number,
            string text when long.TryParse(text, out var parsed) => parsed,
            _ => fallback
        };
    }

    public static string Truncate(string input, int max = 160)
    {
        var text = Regex.Replace(input ?? string.Empty, "\\s+", " ").Trim();
        if (text.Length <= max) return text;
        return text[..max] + "…";
    }

    public static string RichTextPlain(object? doc)
    {
        var parts = new StringBuilder();
        void Walk(object? node)
        {
            if (node is not Dictionary<string, object?> map) return;
            if (map.GetValueOrDefault("text") is string text && text.Length > 0) parts.Append(text);
            if (map.GetValueOrDefault("type") is string type &&
                type is "paragraph" or "heading" or "blockquote" or "listItem")
            {
                parts.Append('\n');
            }
            if (map.GetValueOrDefault("content") is List<object?> children)
            {
                foreach (var child in children) Walk(child);
            }
        }
        Walk(doc);
        return Regex.Replace(parts.ToString(), "\\n{3,}", "\n\n").Trim();
    }

    public static int CountWords(string? input)
    {
        if (string.IsNullOrEmpty(input)) return 0;
        var count = 0;
        var rest = new StringBuilder();
        foreach (var ch in input)
        {
            if (ch is >= '\u3400' and <= '\u9fff' or >= '\uf900' and <= '\ufaff')
            {
                count++;
                rest.Append(' ');
            }
            else
            {
                rest.Append(ch);
            }
        }
        foreach (var word in rest.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.Any(ch => char.IsAsciiLetterOrDigit(ch))) count++;
        }
        return count;
    }

    public static string BuildEntityText(string kind, Dictionary<string, object?> entity)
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
            case "currency":
                Add(entity.GetValueOrDefault("title"));
                Add(entity.GetValueOrDefault("code"));
                Add(entity.GetValueOrDefault("symbol"));
                Add(entity.GetValueOrDefault("description"));
                Add(entity.GetValueOrDefault("bodyText"));
                Add(entity.GetValueOrDefault("tags"));
                foreach (var anchor in List(entity.GetValueOrDefault("anchors")))
                {
                    if (anchor is not Dictionary<string, object?> anchorMap) continue;
                    if (Str(anchorMap, "type") == "currency")
                    {
                        Add(Str(anchorMap, "targetCurrencyId"));
                    }
                    else
                    {
                        Add(Str(anchorMap, "name"));
                        Add(Str(anchorMap, "unit"));
                    }
                }
                break;
            case "chartTemplate":
                Add(entity.GetValueOrDefault("title"));
                Add(entity.GetValueOrDefault("description"));
                Add(entity.GetValueOrDefault("tags"));
                foreach (var dim in List(entity.GetValueOrDefault("dimensions")))
                {
                    if (dim is Dictionary<string, object?> dimMap) Add(dimMap.GetValueOrDefault("label"));
                }
                break;
            case "chart":
                Add(entity.GetValueOrDefault("title"));
                Add(entity.GetValueOrDefault("note"));
                Add(entity.GetValueOrDefault("tags"));
                foreach (var dim in List(entity.GetValueOrDefault("dimensions")))
                {
                    if (dim is Dictionary<string, object?> dimMap) Add(dimMap.GetValueOrDefault("label"));
                }
                break;
            case "work":
                Add(entity.GetValueOrDefault("title"));
                Add(entity.GetValueOrDefault("description"));
                break;
            case "workNode":
                Add(entity.GetValueOrDefault("title"));
                Add(entity.GetValueOrDefault("description"));
                break;
        }
        return string.Join("\n", parts);
    }

    public static Dictionary<string, object?> BuildColumns(string kind, Dictionary<string, object?> entity, out string textBlob)
    {
        textBlob = BuildEntityText(kind, entity);
        var columns = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["work_id"] = "",
            ["parent_id"] = "",
            ["order_num"] = 0L,
            ["title"] = "",
            ["summary_text"] = "",
            ["status"] = "",
            ["tags_json"] = "[]",
            ["category_id"] = "",
            ["word_count"] = 0L,
            ["node_type"] = "",
            ["target_kind"] = "",
            ["target_id"] = "",
            ["template_id"] = "",
            ["chart_target_key"] = "",
            ["currency_json"] = "{}",
            ["deleted_at"] = null
        };
        var deletedAt = entity.GetValueOrDefault("deletedAt") as string;
        if (!string.IsNullOrEmpty(deletedAt)) columns["deleted_at"] = deletedAt;
        var tags = List(entity.GetValueOrDefault("tags")).OfType<string>().ToList();
        columns["tags_json"] = JsonValues.Stringify(tags);
        columns["status"] = Str(entity, "status");

        switch (kind)
        {
            case "document":
                columns["title"] = Str(entity, "title");
                columns["summary_text"] = Truncate(
                    Str(entity, "summary").Length > 0 ? Str(entity, "summary") : Str(entity, "contentText"));
                columns["word_count"] = Long(entity, "wordCount");
                break;
            case "worldEntry":
                columns["title"] = Str(entity, "title");
                columns["summary_text"] = Truncate(
                    Str(entity, "summary").Length > 0 ? Str(entity, "summary") : Str(entity, "bodyText"));
                columns["category_id"] = Str(entity, "categoryId");
                columns["word_count"] = (long)Str(entity, "bodyText").Length;
                break;
            case "currency":
                columns["title"] = Str(entity, "title");
                columns["summary_text"] = Truncate(
                    Str(entity, "description").Length > 0 ? Str(entity, "description") : Str(entity, "bodyText"));
                columns["word_count"] = (long)Str(entity, "bodyText").Length;
                columns["currency_json"] = JsonValues.Stringify(entity);
                break;
            case "chart":
                columns["title"] = Str(entity, "title");
                columns["summary_text"] = Truncate(Str(entity, "note"));
                columns["template_id"] = Str(entity, "templateId");
                if (entity.GetValueOrDefault("target") is Dictionary<string, object?> target)
                {
                    columns["target_kind"] = Str(target, "kind");
                    columns["target_id"] = Str(target, "id");
                    columns["chart_target_key"] = $"{Str(target, "kind")}:{Str(target, "id")}";
                }
                if (entity.GetValueOrDefault("values") is Dictionary<string, object?> values)
                {
                    columns["word_count"] = (long)values.Count;
                }
                break;
            case "chartTemplate":
                columns["title"] = Str(entity, "title");
                columns["summary_text"] = Str(entity, "description");
                break;
            case "work":
                columns["title"] = Str(entity, "title");
                columns["summary_text"] = Str(entity, "description");
                columns["order_num"] = Long(entity, "order");
                break;
            case "workNode":
                columns["work_id"] = Str(entity, "workId");
                columns["parent_id"] = Str(entity, "parentId");
                columns["order_num"] = Long(entity, "order");
                columns["node_type"] = Str(entity, "nodeType");
                columns["title"] = Str(entity, "title");
                columns["summary_text"] = Str(entity, "description");
                if (Str(entity, "nodeType") == "article")
                {
                    columns["target_kind"] = Str(entity, "targetKind");
                    columns["target_id"] = Str(entity, "targetId");
                }
                break;
            case "character":
                columns["title"] = Str(entity, "name");
                columns["summary_text"] = Truncate(Str(entity, "summary"));
                break;
            case "event":
                columns["title"] = Str(entity, "title");
                break;
            case "map":
                columns["title"] = Str(entity, "name");
                break;
            case "relation":
                columns["title"] = Str(entity, "label");
                break;
        }
        return columns;
    }

    public static string NormalizeTitle(string input) =>
        Regex.Replace(input.Trim(), "\\s+", " ").ToLowerInvariant();

    public static List<(string TargetKey, string SourceTitle)> BuildLinkKeys(string kind, Dictionary<string, object?> entity)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var title = Str(entity, "title");
        if (title.Length == 0 && kind == "document") title = Str(entity, "title");
        var texts = new List<string> { title };
        if (kind == "document")
        {
            texts.Add(Str(entity, "summary"));
            texts.Add(Str(entity, "contentText"));
            texts.Add(RichTextPlain(entity.GetValueOrDefault("content")));
            foreach (var item in List(entity.GetValueOrDefault("entityRefs")))
            {
                if (item is Dictionary<string, object?> reference)
                {
                    result.Add($"{Str(reference, "kind")}:{Str(reference, "id")}");
                }
            }
        }
        else if (kind == "worldEntry")
        {
            texts.Add(Str(entity, "summary"));
            texts.Add(Str(entity, "bodyText"));
            texts.Add(RichTextPlain(entity.GetValueOrDefault("body")));
            foreach (var item in List(entity.GetValueOrDefault("linkedEntityRefs")))
            {
                if (item is Dictionary<string, object?> reference)
                {
                    result.Add($"{Str(reference, "kind")}:{Str(reference, "id")}");
                }
            }
        }
        else if (kind == "currency")
        {
            texts.Add(Str(entity, "description"));
            texts.Add(Str(entity, "bodyText"));
            texts.Add(RichTextPlain(entity.GetValueOrDefault("body")));
        }
        else if (kind == "chart")
        {
            texts.Add(Str(entity, "note"));
            foreach (var dim in List(entity.GetValueOrDefault("dimensions")))
            {
                if (dim is Dictionary<string, object?> dimMap) texts.Add(Str(dimMap, "label"));
            }
        }
        else
        {
            return new List<(string, string)>();
        }

        foreach (var text in texts)
        {
            if (string.IsNullOrEmpty(text)) continue;
            foreach (Match match in WikiPattern.Matches(text))
            {
                var label = match.Groups[1].Value.Trim();
                if (label.Length > 0) result.Add("title:" + NormalizeTitle(label));
            }
            foreach (Match match in MentionPattern.Matches(text))
            {
                var label = match.Groups[1].Value.Trim();
                if (label.Length > 0) result.Add("title:" + NormalizeTitle(label));
            }
        }
        return result.Select(key => (key, title)).ToList();
    }

    public static void SaveEntityColumns(Database db, string projectId, string kind, string id, string textBlob,
        Dictionary<string, object?> columns)
    {
        db.Execute(
            """
            UPDATE entities SET text_blob = $text, work_id = $workId, parent_id = $parentId, order_num = $orderNum,
              title = $title, summary_text = $summary, status = $status, tags_json = $tags, category_id = $categoryId,
              word_count = $wordCount, node_type = $nodeType, target_kind = $targetKind, target_id = $targetId,
              template_id = $templateId, chart_target_key = $chartTargetKey, currency_json = $currencyJson,
              deleted_at = $deletedAt
            WHERE project_id = $projectId AND kind = $kind AND id = $id;
            """,
            ("$text", textBlob),
            ("$workId", columns["work_id"]),
            ("$parentId", columns["parent_id"]),
            ("$orderNum", columns["order_num"]),
            ("$title", columns["title"]),
            ("$summary", columns["summary_text"]),
            ("$status", columns["status"]),
            ("$tags", columns["tags_json"]),
            ("$categoryId", columns["category_id"]),
            ("$wordCount", columns["word_count"]),
            ("$nodeType", columns["node_type"]),
            ("$targetKind", columns["target_kind"]),
            ("$targetId", columns["target_id"]),
            ("$templateId", columns["template_id"]),
            ("$chartTargetKey", columns["chart_target_key"]),
            ("$currencyJson", columns["currency_json"]),
            ("$deletedAt", columns["deleted_at"]),
            ("$projectId", projectId),
            ("$kind", kind),
            ("$id", id));
    }

    public static Dictionary<string, object?> InsertEntityRowSql(Dictionary<string, object?> entity, string textBlob,
        Dictionary<string, object?> columns)
    {
        var row = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["text"] = textBlob
        };
        foreach (var (key, value) in columns) row[key] = value;
        row["data"] = JsonValues.Stringify(entity);
        return row;
    }

    public static void ReplaceEntityLinks(Database db, string projectId, string kind, string id, Dictionary<string, object?>? entity)
    {
        db.Execute("DELETE FROM article_links WHERE project_id = $projectId AND source_kind = $kind AND source_id = $id;",
            ("$projectId", projectId), ("$kind", kind), ("$id", id));
        if (entity is null) return;
        foreach (var (targetKey, sourceTitle) in BuildLinkKeys(kind, entity))
        {
            db.Execute(
                """
                INSERT OR REPLACE INTO article_links (project_id, target_key, source_kind, source_id, source_title)
                VALUES ($projectId, $targetKey, $kind, $id, $title);
                """,
                ("$projectId", projectId), ("$targetKey", targetKey), ("$kind", kind), ("$id", id),
                ("$title", sourceTitle));
        }
    }

    public static void RefreshEntityColumnsAndLinks(Database db, string projectId, string kind, string id,
        Dictionary<string, object?> entity, Dictionary<string, object?>? columns = null, string? textBlob = null)
    {
        if (columns is null || textBlob is null)
        {
            columns = BuildColumns(kind, entity, out var derivedText);
            textBlob = derivedText;
        }
        SaveEntityColumns(db, projectId, kind, id, textBlob, columns);
        if (ArticleKinds.Contains(kind)) ReplaceEntityLinks(db, projectId, kind, id, entity);
    }

    private static Dictionary<string, object?> MakeWorkJson(string id, string kind, string title, int order, string now)
    {
        object views;
        string articleKind;
        var color = kind == "worldbook" ? "teal" : "indigo";
        var icon = kind == "worldbook" ? "globe" : "book";
        if (kind == "worldbook")
        {
            articleKind = "worldEntry";
            views = new List<object?>
            {
                new Dictionary<string, object?> { ["id"] = "vw_tree", ["name"] = "目录树", ["mode"] = "tree", ["groupBy"] = "none", ["sort"] = "manual", ["builtin"] = true },
                new Dictionary<string, object?> { ["id"] = "vw_category", ["name"] = "按分类", ["mode"] = "list", ["groupBy"] = "category", ["sort"] = "title", ["builtin"] = true },
                new Dictionary<string, object?> { ["id"] = "vw_currency", ["name"] = "货币", ["mode"] = "list", ["groupBy"] = "none", ["sort"] = "title", ["filter"] = new Dictionary<string, object?> { ["targetKinds"] = new List<object?> { "currency" } }, ["builtin"] = true },
                new Dictionary<string, object?> { ["id"] = "vw_recent", ["name"] = "最近编辑", ["mode"] = "list", ["groupBy"] = "none", ["sort"] = "updatedAt", ["builtin"] = true }
            };
        }
        else
        {
            articleKind = "document";
            views = new List<object?>
            {
                new Dictionary<string, object?> { ["id"] = "vw_tree", ["name"] = "目录树", ["mode"] = "tree", ["groupBy"] = "none", ["sort"] = "manual", ["builtin"] = true },
                new Dictionary<string, object?> { ["id"] = "vw_recent", ["name"] = "最近编辑", ["mode"] = "list", ["groupBy"] = "none", ["sort"] = "updatedAt", ["builtin"] = true }
            };
        }
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = id,
            ["kind"] = kind,
            ["title"] = title,
            ["description"] = "",
            ["icon"] = icon,
            ["color"] = color,
            ["order"] = (long)order,
            ["status"] = "active",
            ["articleKind"] = articleKind,
            ["views"] = views,
            ["defaultViewId"] = "vw_tree",
            ["createdAt"] = now,
            ["updatedAt"] = now,
            ["revision"] = 1L
        };
    }

    private static string MigrationNodeId(string articleId)
    {
        var candidate = "nod_mig_" + articleId;
        if (Regex.IsMatch(candidate, "^nod_[A-Za-z0-9_]{3,40}$")) return candidate;
        var cleaned = Regex.Replace(articleId, "[^A-Za-z0-9_]", "");
        if (cleaned.Length > 28) cleaned = cleaned[^28..];
        return "nod_mig_" + cleaned;
    }

    private static void InsertEntity(Database db, string projectId, string kind, Dictionary<string, object?> entity,
        long revision, string updatedAt)
    {
        var entityWithAudit = new Dictionary<string, object?>(entity, StringComparer.Ordinal)
        {
            ["revision"] = revision,
            ["updatedAt"] = updatedAt
        };
        var columns = BuildColumns(kind, entityWithAudit, out var textBlob);
        db.Execute(
            """
            INSERT INTO entities (project_id, kind, id, data_json, text_blob, revision, updated_at,
              work_id, parent_id, order_num, title, summary_text, status, tags_json, category_id, word_count,
              node_type, target_kind, target_id, template_id, chart_target_key, currency_json, deleted_at)
            VALUES ($projectId, $kind, $id, $data, $text, $revision, $updatedAt,
              $workId, $parentId, $orderNum, $title, $summary, $status, $tags, $categoryId, $wordCount,
              $nodeType, $targetKind, $targetId, $templateId, $chartTargetKey, $currencyJson, $deletedAt);
            """,
            ("$projectId", projectId), ("$kind", kind), ("$id", Str(entityWithAudit, "id")),
            ("$data", JsonValues.Stringify(entityWithAudit)), ("$text", textBlob),
            ("$revision", revision), ("$updatedAt", updatedAt),
            ("$workId", columns["work_id"]), ("$parentId", columns["parent_id"]), ("$orderNum", columns["order_num"]),
            ("$title", columns["title"]), ("$summary", columns["summary_text"]), ("$status", columns["status"]),
            ("$tags", columns["tags_json"]), ("$categoryId", columns["category_id"]), ("$wordCount", columns["word_count"]),
            ("$nodeType", columns["node_type"]), ("$targetKind", columns["target_kind"]),
            ("$targetId", columns["target_id"]), ("$templateId", columns["template_id"]),
            ("$chartTargetKey", columns["chart_target_key"]), ("$currencyJson", columns["currency_json"]),
            ("$deletedAt", columns["deleted_at"]));
    }

    /// <summary>
    /// 幂等的工程内容迁移：补默认作品、为旧文档/条目补建 WorkNode、回填全部新列、反链索引。
    /// 每个工程只执行一次（meta key 标记）。
    /// </summary>
    public static void EnsureProjectContent(Database db, string projectId, string? now = null)
    {
        var marker = db.Scalar("SELECT value FROM meta WHERE key = $key;", ("$key", MigratedKeyPrefix + projectId)) as string;
        if (marker == "1") return;
        now ??= Ids.NowIso();

        var workRows = db.Query(
            "SELECT id, data_json FROM entities WHERE project_id = $projectId AND kind = 'work';",
            ("$projectId", projectId));
        var hasWorldbook = workRows.Any(row => Str(JsonValues.Parse(Str(row, "data_json")) as Dictionary<string, object?>, "id") == DefaultWorldbookId);
        var hasNovel = workRows.Any(row => Str(JsonValues.Parse(Str(row, "data_json")) as Dictionary<string, object?>, "id") == DefaultNovelId);
        var workCount = workRows.Count;
        if (!hasWorldbook)
        {
            InsertEntity(db, projectId, "work",
                MakeWorkJson(DefaultWorldbookId, "worldbook", "世界观文档库", workCount, now), 1, now);
            workCount++;
        }
        if (!hasNovel)
        {
            InsertEntity(db, projectId, "work",
                MakeWorkJson(DefaultNovelId, "novel", "正文作品", workCount, now), 1, now);
        }

        var nodeRows = db.Query(
            "SELECT id, data_json FROM entities WHERE project_id = $projectId AND kind = 'workNode';",
            ("$projectId", projectId));
        var targetNodeIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var existingNodes = new List<(string Id, Dictionary<string, object?> Node)>();
        foreach (var row in nodeRows)
        {
            if (JsonValues.Parse(Str(row, "data_json")) is not Dictionary<string, object?> node) continue;
            existingNodes.Add((Str(row, "id"), node));
            if (Str(node, "nodeType") == "article" && Str(node, "targetKind").Length > 0 && Str(node, "targetId").Length > 0)
            {
                targetNodeIds[$"{Str(node, "targetKind")}:{Str(node, "targetId")}"] = Str(row, "id");
            }
        }

        var articles = db.Query(
            "SELECT kind, id, data_json, revision, updated_at FROM entities WHERE project_id = $projectId AND kind IN ('document','worldEntry');",
            ("$projectId", projectId));
        // 先为所有尚无节点的文章分配目标节点 ID，保证父节点映射完整
        foreach (var row in articles)
        {
            var kind = Str(row, "kind");
            var id = Str(row, "id");
            var targetKey = $"{kind}:{id}";
            if (targetNodeIds.ContainsKey(targetKey)) continue;
            targetNodeIds[targetKey] = MigrationNodeId(id);
        }
        var pendingNodes = new List<Dictionary<string, object?>>();
        var pendingByKey = new Dictionary<string, (Dictionary<string, object?> Node, long LegacyOrder, string UpdatedAt)>(StringComparer.Ordinal);
        foreach (var row in articles)
        {
            var kind = Str(row, "kind");
            var id = Str(row, "id");
            var targetKey = $"{kind}:{id}";
            var nodeId = targetNodeIds[targetKey];
            var alreadyHasNode = existingNodes.Any(item =>
                Str(item.Node, "nodeType") == "article" &&
                Str(item.Node, "targetKind") == kind && Str(item.Node, "targetId") == id);
            if (alreadyHasNode) continue;
            var entity = JsonValues.Parse(Str(row, "data_json")) as Dictionary<string, object?> ?? new();
            var workId = kind == "document" ? DefaultNovelId : DefaultWorldbookId;
            var legacyParent = Str(entity, "parentId");
            string? parentNodeId = null;
            if (legacyParent.Length > 0)
            {
                var parentKey = $"{kind}:{legacyParent}";
                if (targetNodeIds.TryGetValue(parentKey, out var mapped) && mapped != nodeId) parentNodeId = mapped;
            }
            var entityUpdatedAt = Str(entity, "updatedAt");
            if (entityUpdatedAt.Length == 0) entityUpdatedAt = Str(row, "updated_at");
            var revision = Long(entity, "revision", 1);
            if (revision <= 0) revision = 1;
            var node = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = nodeId,
                ["workId"] = workId,
                ["nodeType"] = "article",
                ["targetKind"] = kind,
                ["targetId"] = id,
                ["order"] = Long(entity, "order"),
                ["createdAt"] = Str(entity, "createdAt"),
                ["updatedAt"] = entityUpdatedAt,
                ["revision"] = revision
            };
            if (parentNodeId is not null) node["parentId"] = parentNodeId;
            if (entity.GetValueOrDefault("deletedAt") is string deletedAt && deletedAt.Length > 0) node["deletedAt"] = deletedAt;
            pendingNodes.Add(node);
            pendingByKey[nodeId] = (node, Long(entity, "order"), entityUpdatedAt);
        }

        // 按 (workId,parentId) 分组排序并分配间隔；已有兄弟不重排，仅把新节点插到现有排序之后/按索引位置
        var groups = new Dictionary<string, List<(string Id, long Order, string UpdatedAt, bool IsNew)>>(StringComparer.Ordinal);
        void AddToGroup(string workId, string parentId, string id, long order, string updatedAt, bool isNew)
        {
            var key = $"{workId}|{parentId}";
            if (!groups.TryGetValue(key, out var list))
            {
                list = new List<(string, long, string, bool)>();
                groups[key] = list;
            }
            list.Add((id, order, updatedAt, isNew));
        }
        foreach (var (id, node) in existingNodes)
        {
            AddToGroup(Str(node, "workId"), Str(node, "parentId"), id, Long(node, "order"),
                Str(node, "updatedAt"), false);
        }
        foreach (var (id, info) in pendingByKey)
        {
            AddToGroup(Str(info.Node, "workId"), Str(info.Node, "parentId"), id, info.LegacyOrder, info.UpdatedAt, true);
        }
        foreach (var list in groups.Values)
        {
            var ordered = list
                .OrderBy(item => item.Order.ToString("D12", CultureInfo.InvariantCulture))
                .ThenBy(item => item.UpdatedAt, StringComparer.Ordinal)
                .ThenBy(item => item.Id, StringComparer.Ordinal)
                .ToList();
            for (var index = 0; index < ordered.Count; index++)
            {
                var item = ordered[index];
                if (!item.IsNew) continue;
                var node = pendingByKey[item.Id].Node;
                node["order"] = (long)(index + 1) * OrderStep;
            }
        }
        foreach (var node in pendingNodes)
        {
            var revision = Long(node, "revision", 1);
            var updatedAt = Str(node, "updatedAt");
            var id = Str(node, "id");
            node.Remove("revision");
            node.Remove("updatedAt");
            InsertEntity(db, projectId, "workNode", node, revision, updatedAt.Length > 0 ? updatedAt : now);
            _ = id;
        }

        // 回填所有实体列与反链
        var allRows = db.Query(
            "SELECT kind, id, data_json FROM entities WHERE project_id = $projectId;",
            ("$projectId", projectId));
        foreach (var row in allRows)
        {
            var kind = Str(row, "kind");
            var id = Str(row, "id");
            if (JsonValues.Parse(Str(row, "data_json")) is not Dictionary<string, object?> entity) continue;
            // 若 id 是刚补的默认作品/节点，也重新计算一次列（幂等）
            RefreshEntityColumnsAndLinks(db, projectId, kind, id, entity);
        }

        db.Execute(
            "INSERT INTO meta (key, value) VALUES ($key, '1') ON CONFLICT(key) DO UPDATE SET value = '1';",
            ("$key", MigratedKeyPrefix + projectId));
    }
}
