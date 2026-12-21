using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using OcEditor.Protocol.Generated;

namespace OcEditor.Server;

/// <summary>
/// 导出与导入：JSON 直接序列化工程对象图，Markdown / HTML / OCE 的渲染语义忠实移植自
/// TS 版 <c>export/toMarkdown.ts</c>、<c>export/toHtml.ts</c>、<c>export/toOce.ts</c>，
/// ZIP 打包使用 <see cref="ZipArchive"/>（不引入第三方包）。
/// </summary>
public static class Export
{
    public static readonly string[] Formats = { "oce", "json", "md", "html" };

    /// <summary>等价 JSON.stringify(value, null, 2)：缩进 2 空格、不排序键、非 ASCII 原样输出。</summary>
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>用于区分「属性不存在」与「属性值为 null」，与 TS 的 undefined 语义对齐。</summary>
    private static readonly object Undefined = new();

    private const string Style = """
        :root { color-scheme: light; --ink:#242220; --muted:#6f6a63; --line:#e6e1d8; --paper:#fbf9f4; --accent:#8a5a3b; }
        * { box-sizing: border-box; }
        body { margin:0; background:var(--paper); color:var(--ink); font-family: -apple-system, "Segoe UI", "PingFang SC", "Microsoft YaHei", sans-serif; line-height:1.75; }
        .layout { display:grid; grid-template-columns: 260px minmax(0,1fr); min-height:100vh; }
        nav { position:sticky; top:0; align-self:start; height:100vh; overflow:auto; padding:24px 18px; border-right:1px solid var(--line); background:#fffdf8; }
        nav h1 { font-size:16px; margin:0 0 16px; }
        nav a { display:block; color:var(--muted); text-decoration:none; font-size:13px; padding:4px 6px; border-radius:6px; }
        nav a:hover { background:#f1ece2; color:var(--ink); }
        nav .group { margin:14px 0 4px; font-size:11px; letter-spacing:.08em; color:#a49c90; text-transform:uppercase; }
        main { padding:40px 56px 120px; max-width:860px; }
        h1 { font-size:30px; margin:0 0 8px; }
        h2 { font-size:22px; margin:36px 0 10px; padding-top:18px; border-top:1px solid var(--line); }
        h3 { font-size:17px; margin:22px 0 8px; }
        p { margin:8px 0; }
        .meta { color:var(--muted); font-size:13px; margin-bottom:18px; }
        .mention, .wikilink { color:var(--accent); text-decoration:none; border-bottom:1px dashed #c9a88b; }
        .tags { display:flex; gap:6px; flex-wrap:wrap; margin:8px 0 16px; }
        .tag { font-size:12px; color:var(--muted); border:1px solid var(--line); border-radius:999px; padding:1px 8px; }
        figure { margin:16px 0; }
        img { max-width:100%; border-radius:8px; }
        blockquote { margin:12px 0; padding:4px 16px; border-left:3px solid #d9c9b5; color:var(--muted); }
        table { border-collapse:collapse; width:100%; font-size:14px; margin:12px 0; }
        th, td { border-bottom:1px solid var(--line); text-align:left; padding:8px 10px; vertical-align:top; }
        .missing-image { color:#a49c90; font-size:13px; }
        .empty { min-height:12px; }
        .card { border:1px solid var(--line); border-radius:10px; padding:14px 16px; margin:12px 0; background:#fffdf8; }
        @media print {
          nav { display:none; }
          .layout { display:block; }
          main { padding:0; max-width:none; }
          h2 { break-before: page; }
        }
        """;

    // ------------------------------------------------------------------ 导出入口

    /// <summary>按格式生成 (mime, 文件名, 字节)。project 必须来自 <c>Store.GetProject</c>。</summary>
    public static (string Mime, string FileName, byte[] Bytes) Build(
        Dictionary<string, object?> project,
        string format,
        List<(Dictionary<string, object?> Meta, byte[] Bytes)> assetFiles)
    {
        var baseName = Store.SafeFileName(project.GetValueOrDefault("name") as string ?? string.Empty,
            "oceditor-project");

        switch (format)
        {
            case "json":
                return ("application/json; charset=utf-8", $"{baseName}.json",
                    Encoding.UTF8.GetBytes(Json(project)));

            case "html":
            {
                var fileById = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                foreach (var (meta, bytes) in assetFiles)
                {
                    var id = meta.GetValueOrDefault("id") as string;
                    if (!string.IsNullOrEmpty(id)) fileById[id] = bytes;
                }

                var assetUrls = new Dictionary<string, string>(StringComparer.Ordinal);
                if (project.GetValueOrDefault("assetIndex") is List<object?> assetIndex)
                {
                    foreach (var item in assetIndex)
                    {
                        if (item is not Dictionary<string, object?> asset) continue;
                        var id = asset.GetValueOrDefault("id") as string ?? string.Empty;
                        if (id.Length == 0) continue;
                        assetUrls[id] = fileById.TryGetValue(id, out var bytes)
                            ? $"data:{InlineMime(asset.GetValueOrDefault("mime") as string)};base64,{Convert.ToBase64String(bytes)}"
                            : "data:,";
                    }
                }

                return ("text/html; charset=utf-8", $"{baseName}.html",
                    Encoding.UTF8.GetBytes(ToHtml(project, assetUrls)));
            }

            case "md":
            {
                var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                foreach (var (path, content) in ToMarkdown(project))
                {
                    files[path] = Encoding.UTF8.GetBytes(content);
                }
                foreach (var (path, bytes) in MarkdownAssets(project, assetFiles))
                {
                    files[path] = bytes;
                }
                return ("application/zip", $"{baseName}-markdown.zip", Zip(files));
            }

            case "oce":
            {
                var assets = assetFiles
                    .Select(item => ($"assets/{Store.SafeFileName(item.Meta.GetValueOrDefault("name") as string ?? string.Empty, "asset")}", item.Bytes))
                    .ToList();
                return ("application/zip", $"{baseName}.oce", ToOce(project, assets));
            }

            default:
                throw new RpcException(ProtocolConstants.ErrorIds.InvalidFormat,
                    "不支持的导出格式",
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["formats"] = Formats.Select(format => (object?)format).ToList()
                    });
        }
    }

    /// <summary>HTML 导出内联 data: 的 mime 白名单：仅栅格图片原样保留，其余（含 SVG/HTML）降级为 application/octet-stream。</summary>
    private static readonly HashSet<string> InlineImageMimes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/webp", "image/gif"
    };

    private static string InlineMime(string? raw)
    {
        var mime = (raw ?? string.Empty).Trim();
        return InlineImageMimes.Contains(mime) ? mime.ToLowerInvariant() : "application/octet-stream";
    }

    /// <summary>链接 scheme 白名单：仅 http/https/mailto 与相对地址，其余降级为 #。</summary>
    private static string SafeLinkHref(string? raw)
    {
        var href = (raw ?? string.Empty).Trim();
        if (href.Length == 0) return "#";
        if (href.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            href.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            return href;
        }
        if (System.Text.RegularExpressions.Regex.IsMatch(href, "^[a-z][a-z0-9+.-]*:", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            return "#";
        }
        return href;
    }

    /// <summary>等价 JSON.stringify(value, null, 2)：缩进 2 空格、不排序键、非 ASCII 原样输出、换行统一为 LF。</summary>
    public static string Json(object? value) =>
        JsonSerializer.Serialize(value, PrettyJson).Replace("\r\n", "\n");

    // ------------------------------------------------------------------ 回收站过滤

    private static readonly string[] EntityCollections =
    {
        "characters", "worldEntries", "relations", "events", "maps", "documents"
    };

    private static bool IsDeleted(Dictionary<string, object?> entity) =>
        entity.GetValueOrDefault("deletedAt") is string deletedAt && deletedAt.Length > 0;

    /// <summary>与 core services/trash.ts withoutTrashed 一致：剔除软删除实体。</summary>
    public static Dictionary<string, object?> WithoutTrashed(Dictionary<string, object?> project)
    {
        var copy = new Dictionary<string, object?>(project, StringComparer.Ordinal);
        if (project.GetValueOrDefault("entities") is not Dictionary<string, object?> entities) return copy;
        var filtered = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var collection in EntityCollections)
        {
            var live = new List<object?>();
            if (entities.GetValueOrDefault(collection) is List<object?> source)
            {
                foreach (var item in source)
                {
                    if (item is Dictionary<string, object?> entity && !IsDeleted(entity)) live.Add(entity);
                }
            }
            filtered[collection] = live;
        }
        copy["entities"] = filtered;
        return copy;
    }

    // ------------------------------------------------------------------ 富文本渲染

    private static Dictionary<string, object?>? AsNode(object? value) =>
        value as Dictionary<string, object?>;

    private static List<object?> Content(Dictionary<string, object?> node) =>
        node.GetValueOrDefault("content") as List<object?> ?? new List<object?>();

    private static object? Attr(Dictionary<string, object?> node, string key) =>
        (node.GetValueOrDefault("attrs") as Dictionary<string, object?>)?.GetValueOrDefault(key);

    /// <summary>等价 JS String(value)；null 视为空串（调用点都已用 ?? '' 归一）。</summary>
    private static string JsStr(object? value) => value switch
    {
        null => string.Empty,
        string text => text,
        bool flag => flag ? "true" : "false",
        long number => number.ToString(CultureInfo.InvariantCulture),
        int number => number.ToString(CultureInfo.InvariantCulture),
        ulong number => number.ToString(CultureInfo.InvariantCulture),
        double number => number.ToString("R", CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };

    /// <summary>与 utils/text.ts escapeHtml 完全一致（顺序敏感）。</summary>
    private static string EscapeHtml(string input) => input
        .Replace("&", "&amp;")
        .Replace("<", "&lt;")
        .Replace(">", "&gt;")
        .Replace("\"", "&quot;")
        .Replace("'", "&#39;");

    private static double HeadingLevel(Dictionary<string, object?> node)
    {
        var raw = Attr(node, "level");
        double number;
        switch (raw)
        {
            case long left: number = left; break;
            case int left: number = left; break;
            case double left: number = left; break;
            case string text when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed):
                number = parsed;
                break;
            default: number = 2; break;
        }
        if (double.IsNaN(number)) return 0;
        return Math.Min(6, Math.Max(1, number));
    }

    /// <summary>移植 export/renderBlocks.ts blocksToMarkdown。</summary>
    public static string BlocksToMarkdown(object? doc, Func<string, string?>? assetPath = null)
    {
        var root = AsNode(doc);
        if (root is null) return string.Empty;

        string Inline(Dictionary<string, object?>? node)
        {
            if (node is null) return string.Empty;
            var type = node.GetValueOrDefault("type") as string ?? string.Empty;
            if (type == "text")
            {
                var text = node.GetValueOrDefault("text") as string ?? string.Empty;
                if (node.GetValueOrDefault("marks") is List<object?> marks)
                {
                    foreach (var item in marks)
                    {
                        if (item is not Dictionary<string, object?> mark) continue;
                        switch (mark.GetValueOrDefault("type") as string)
                        {
                            case "bold": text = $"**{text}**"; break;
                            case "italic": text = $"*{text}*"; break;
                            case "strike": text = $"~~{text}~~"; break;
                            case "code": text = $"`{text}`"; break;
                            case "link": text = $"[{text}]({JsStr(Attr(mark, "href") ?? string.Empty)})"; break;
                        }
                    }
                }
                return text;
            }
            if (type == "hardBreak") return "  \n";
            if (type == "mention") return $"@{JsStr(Attr(node, "label") ?? string.Empty)}";
            if (type == "wikiLink") return $"[[{JsStr(Attr(node, "title") ?? string.Empty)}]]";
            if (type == "image")
            {
                var assetId = JsStr(Attr(node, "assetId") ?? string.Empty);
                var path = assetId.Length > 0 ? assetPath?.Invoke(assetId) : null;
                return $"![{JsStr(Attr(node, "alt") ?? string.Empty)}]({path ?? string.Empty})";
            }
            return string.Join(string.Empty, Content(node).Select(child => Inline(AsNode(child))));
        }

        string Block(Dictionary<string, object?>? node, int depth)
        {
            if (node is null) return string.Empty;
            var children = Content(node);
            var indent = new string(' ', depth * 2);
            switch (node.GetValueOrDefault("type") as string)
            {
                case "paragraph":
                    return string.Join(string.Empty, children.Select(child => Inline(AsNode(child))));
                case "heading":
                {
                    var level = (int)HeadingLevel(node);
                    return $"{new string('#', level)} {string.Join(string.Empty, children.Select(child => Inline(AsNode(child))))}";
                }
                case "bulletList":
                    return string.Join("\n", children.Select(item =>
                        $"{indent}- {string.Join("\n", Content(AsNode(item) ?? new Dictionary<string, object?>()).Select(child => Block(AsNode(child), depth + 1)))}"));
                case "orderedList":
                {
                    var lines = new List<string>();
                    for (var index = 0; index < children.Count; index++)
                    {
                        lines.Add(
                            $"{indent}{index + 1}. {string.Join("\n", Content(AsNode(children[index]) ?? new Dictionary<string, object?>()).Select(child => Block(AsNode(child), depth + 1)))}");
                    }
                    return string.Join("\n", lines);
                }
                case "listItem":
                    return string.Join("\n", children.Select(child => Block(AsNode(child), depth)));
                case "blockquote":
                    return string.Join("\n", string.Join("\n", children.Select(child => Block(AsNode(child), depth)))
                        .Split('\n')
                        .Select(line => $"> {line}"));
                case "codeBlock":
                    return $"```\n{string.Join(string.Empty, children.Select(child => AsNode(child)?.GetValueOrDefault("text") as string ?? string.Empty))}\n```";
                case "horizontalRule":
                    return "---";
                case "image":
                    return Inline(node);
                default:
                    return string.Join("\n\n", children.Select(child => Block(AsNode(child), depth)));
            }
        }

        return string.Join("\n\n", Content(root)
            .Select(child => Block(AsNode(child), 0))
            .Where(text => text.Trim().Length > 0));
    }

    private static string RenderMarks(string text, object? marks)
    {
        var html = EscapeHtml(text);
        if (marks is not List<object?> list) return html;
        foreach (var item in list)
        {
            if (item is not Dictionary<string, object?> mark) continue;
            var type = mark.GetValueOrDefault("type") as string;
            html = type switch
            {
                "bold" => $"<strong>{html}</strong>",
                "italic" => $"<em>{html}</em>",
                "strike" => $"<del>{html}</del>",
                "underline" => $"<u>{html}</u>",
                "code" => $"<code>{html}</code>",
                "link" => $"<a href=\"{EscapeHtml(SafeLinkHref(JsStr(Attr(mark, "href") ?? "#")))}\" rel=\"noreferrer\">{html}</a>",
                _ => html
            };
        }
        return html;
    }

    private static string RenderInline(Dictionary<string, object?>? node, Func<string, string?>? resolveAsset)
    {
        if (node is null) return string.Empty;
        var type = node.GetValueOrDefault("type") as string ?? string.Empty;
        if (type == "text")
        {
            return RenderMarks(node.GetValueOrDefault("text") as string ?? string.Empty, node.GetValueOrDefault("marks"));
        }
        if (type == "hardBreak") return "<br />";
        if (type == "mention")
        {
            var label = JsStr(Attr(node, "label") ?? Attr(node, "name") ?? string.Empty);
            var id = JsStr(Attr(node, "id") ?? string.Empty);
            var kind = JsStr(Attr(node, "kind") ?? "character");
            return $"<a class=\"mention\" href=\"#{kind}-{EscapeHtml(id)}\">@{EscapeHtml(label)}</a>";
        }
        if (type == "wikiLink")
        {
            var title = JsStr(Attr(node, "title") ?? string.Empty);
            var id = JsStr(Attr(node, "id") ?? string.Empty);
            var kind = JsStr(Attr(node, "kind") ?? "worldEntry");
            return $"<a class=\"wikilink\" href=\"#{kind}-{EscapeHtml(id)}\">{EscapeHtml(title)}</a>";
        }
        if (type == "image")
        {
            var assetId = JsStr(Attr(node, "assetId") ?? string.Empty);
            var src = assetId.Length > 0 ? resolveAsset?.Invoke(assetId) : null;
            var alt = JsStr(Attr(node, "alt") ?? string.Empty);
            if (string.IsNullOrEmpty(src))
            {
                return $"<span class=\"missing-image\">[图片 {EscapeHtml(assetId.Length > 0 ? assetId : "未设置")}]</span>";
            }
            return $"<img src=\"{EscapeHtml(src)}\" alt=\"{EscapeHtml(alt)}\" loading=\"lazy\" />";
        }
        return string.Join(string.Empty, Content(node).Select(child => RenderInline(AsNode(child), resolveAsset)));
    }

    /// <summary>移植 export/renderBlocks.ts blocksToHtml。</summary>
    public static string BlocksToHtml(object? doc, Func<string, string?>? resolveAsset = null)
    {
        string RenderNode(Dictionary<string, object?>? node)
        {
            if (node is null) return string.Empty;
            var type = node.GetValueOrDefault("type") as string ?? string.Empty;
            var children = Content(node);
            switch (type)
            {
                case "paragraph":
                {
                    var inner = string.Join(string.Empty, children.Select(child => RenderInline(AsNode(child), resolveAsset)));
                    return inner.Length > 0 ? $"<p>{inner}</p>" : "<p class=\"empty\"></p>";
                }
                case "heading":
                {
                    var level = JsStr(HeadingLevel(node));
                    return $"<h{level}>{string.Join(string.Empty, children.Select(child => RenderInline(AsNode(child), resolveAsset)))}</h{level}>";
                }
                case "bulletList":
                    return $"<ul>{string.Join(string.Empty, children.Select(child => RenderNode(AsNode(child))))}</ul>";
                case "orderedList":
                    return $"<ol>{string.Join(string.Empty, children.Select(child => RenderNode(AsNode(child))))}</ol>";
                case "listItem":
                    return $"<li>{string.Join(string.Empty, children.Select(child => RenderNode(AsNode(child))))}</li>";
                case "blockquote":
                    return $"<blockquote>{string.Join(string.Empty, children.Select(child => RenderNode(AsNode(child))))}</blockquote>";
                case "codeBlock":
                    return $"<pre><code>{EscapeHtml(string.Join(string.Empty, children.Select(child => AsNode(child)?.GetValueOrDefault("text") as string ?? string.Empty)))}</code></pre>";
                case "horizontalRule":
                    return "<hr />";
                case "image":
                    return $"<p>{RenderInline(node, resolveAsset)}</p>";
                case "text":
                case "mention":
                case "wikiLink":
                case "hardBreak":
                    return RenderInline(node, resolveAsset);
                default:
                    return children.Count > 0
                        ? $"<div class=\"block-{EscapeHtml(type)}\">{string.Join(string.Empty, children.Select(child => RenderNode(AsNode(child))))}</div>"
                        : string.Empty;
            }
        }

        var root = AsNode(doc);
        if (root is null) return string.Empty;
        return string.Join("\n", Content(root).Select(child => RenderNode(AsNode(child))));
    }

    // ------------------------------------------------------------------ Markdown

    private static List<Dictionary<string, object?>> Entities(Dictionary<string, object?> project, string collection)
    {
        var result = new List<Dictionary<string, object?>>();
        if (project.GetValueOrDefault("entities") is not Dictionary<string, object?> entities) return result;
        if (entities.GetValueOrDefault(collection) is not List<object?> list) return result;
        foreach (var item in list)
        {
            if (item is Dictionary<string, object?> entity) result.Add(entity);
        }
        return result;
    }

    private static Dictionary<string, object?> SettingsOf(Dictionary<string, object?> project) =>
        project.GetValueOrDefault("settings") as Dictionary<string, object?> ??
        new Dictionary<string, object?>(StringComparer.Ordinal);

    private static List<Dictionary<string, object?>> FieldDefs(Dictionary<string, object?> project)
    {
        var result = new List<Dictionary<string, object?>>();
        if (SettingsOf(project).GetValueOrDefault("fieldDefs") is not List<object?> defs) return result;
        foreach (var item in defs)
        {
            if (item is Dictionary<string, object?> def) result.Add(def);
        }
        return result;
    }

    private static long OrderOf(Dictionary<string, object?> node) => LongOf(node, "order");

    private static long LongOf(Dictionary<string, object?> node, string key) =>
        node.GetValueOrDefault(key) switch
        {
            long number => number,
            int number => number,
            double number => (long)number,
            _ => 0L
        };

    private static string Frontmatter(params (string Key, object? Value)[] pairs)
    {
        var lines = new List<string> { "---" };
        foreach (var (key, value) in pairs)
        {
            if (ReferenceEquals(value, Undefined)) continue;
            if (value is string text && text.Length == 0) continue;
            if (value is List<object?> items)
            {
                lines.Add($"{key}:");
                foreach (var item in items) lines.Add($"  - {JsStr(item)}");
            }
            else
            {
                lines.Add($"{key}: {JsStr(value)}");
            }
        }
        lines.Add("---");
        lines.Add(string.Empty);
        return string.Join("\n", lines);
    }

    private static string FieldsTable(
        Dictionary<string, object?> project,
        string scope,
        Dictionary<string, object?>? fields)
    {
        var defs = FieldDefs(project)
            .Where(def => (def.GetValueOrDefault("scope") as string) == scope)
            .OrderBy(OrderOf)
            .ToList();
        var rows = new List<string>();
        foreach (var def in defs)
        {
            var defId = def.GetValueOrDefault("id") as string ?? string.Empty;
            if (fields is null || !fields.TryGetValue(defId, out var rawEntry)) continue;
            if (rawEntry is not Dictionary<string, object?> entry) continue;
            var value = entry.GetValueOrDefault("value");
            if (value is null || value is string empty && empty.Length == 0) continue;
            var text = value is List<object?> list
                ? string.Join("、", list.Select(JsStr))
                : JsStr(value);
            rows.Add($"| {JsStr(def.GetValueOrDefault("label"))} | {text.Replace("|", "\\|")} |");
        }
        if (rows.Count == 0) return string.Empty;
        var lines = new List<string> { "| 字段 | 内容 |", "| --- | --- |" };
        lines.AddRange(rows);
        lines.Add(string.Empty);
        return string.Join("\n", lines);
    }

    private static Dictionary<string, string> AssetPathMap(Dictionary<string, object?> project)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (project.GetValueOrDefault("assetIndex") is not List<object?> assets) return map;
        foreach (var item in assets)
        {
            if (item is not Dictionary<string, object?> asset) continue;
            var id = asset.GetValueOrDefault("id") as string ?? string.Empty;
            if (id.Length == 0) continue;
            map[id] = $"assets/{Store.SafeFileName(asset.GetValueOrDefault("name") as string ?? string.Empty, "未命名")}";
        }
        return map;
    }

    private static string CharacterMarkdown(
        Dictionary<string, object?> project,
        Dictionary<string, object?> character,
        Func<string, string?> assetPath)
    {
        var head = Frontmatter(
            ("id", character.GetValueOrDefault("id") ?? Undefined),
            ("type", "character"),
            ("status", character.GetValueOrDefault("status") ?? Undefined),
            ("aliases", character.GetValueOrDefault("aliases") ?? Undefined),
            ("tags", character.GetValueOrDefault("tags") ?? Undefined));

        var name = JsStr(character.GetValueOrDefault("name"));
        var parts = new List<string> { head, $"# {name}", string.Empty };
        if (character.GetValueOrDefault("tagline") is string tagline && tagline.Length > 0)
        {
            parts.Add($"> {tagline}");
            parts.Add(string.Empty);
        }
        if (character.GetValueOrDefault("summary") is string summary && summary.Length > 0)
        {
            parts.Add(summary);
            parts.Add(string.Empty);
        }
        var table = FieldsTable(project, "character",
            character.GetValueOrDefault("fields") as Dictionary<string, object?>);
        if (table.Length > 0) parts.Add(table);

        var bioText = character.GetValueOrDefault("bioText") as string;
        var bio = character.GetValueOrDefault("bio");
        if ((bioText is { Length: > 0 }) || bio is not null)
        {
            parts.Add("## 档案");
            parts.Add(string.Empty);
            parts.Add(BlocksToMarkdown(bio, assetPath));
            parts.Add(string.Empty);
        }

        if (character.GetValueOrDefault("gallery") is List<object?> gallery && gallery.Count > 0)
        {
            parts.Add("## 图集");
            parts.Add(string.Empty);
            foreach (var item in gallery)
            {
                var path = assetPath(JsStr(item));
                if (path is not null)
                {
                    parts.Add($"![{name}]({path})");
                    parts.Add(string.Empty);
                }
            }
        }
        return string.Join("\n", parts);
    }

    private static string EntryMarkdown(
        Dictionary<string, object?> project,
        Dictionary<string, object?> entry,
        Func<string, string?> assetPath)
    {
        var categoryId = entry.GetValueOrDefault("categoryId") as string;
        object? categoryName = Undefined;
        if (SettingsOf(project).GetValueOrDefault("categories") is List<object?> categories)
        {
            foreach (var item in categories)
            {
                if (item is Dictionary<string, object?> category &&
                    (category.GetValueOrDefault("id") as string) == categoryId)
                {
                    categoryName = category.GetValueOrDefault("name") ?? Undefined;
                    break;
                }
            }
        }

        var head = Frontmatter(
            ("id", entry.GetValueOrDefault("id") ?? Undefined),
            ("type", "worldEntry"),
            ("category", categoryName),
            ("status", entry.GetValueOrDefault("status") ?? Undefined),
            ("aliases", entry.GetValueOrDefault("aliases") ?? Undefined),
            ("tags", entry.GetValueOrDefault("tags") ?? Undefined));

        var title = JsStr(entry.GetValueOrDefault("title"));
        var parts = new List<string> { head, $"# {title}", string.Empty };
        if (entry.GetValueOrDefault("summary") is string summary && summary.Length > 0)
        {
            parts.Add(summary);
            parts.Add(string.Empty);
        }
        var table = FieldsTable(project, "worldEntry",
            entry.GetValueOrDefault("fields") as Dictionary<string, object?>);
        if (table.Length > 0) parts.Add(table);

        parts.Add(BlocksToMarkdown(entry.GetValueOrDefault("body"), assetPath));
        parts.Add(string.Empty);
        return string.Join("\n", parts);
    }

    private static string DocumentMarkdown(Dictionary<string, object?> doc, Func<string, string?> assetPath)
    {
        var head = Frontmatter(
            ("id", doc.GetValueOrDefault("id") ?? Undefined),
            ("type", "document"),
            ("status", doc.GetValueOrDefault("status") ?? Undefined),
            ("wordCount", doc.GetValueOrDefault("wordCount") ?? Undefined),
            ("tags", doc.GetValueOrDefault("tags") ?? Undefined));
        return string.Join("\n", new List<string>
        {
            head,
            $"# {JsStr(doc.GetValueOrDefault("title"))}",
            string.Empty,
            BlocksToMarkdown(doc.GetValueOrDefault("content"), assetPath),
            string.Empty
        });
    }

    private static string FormatEventDate(Dictionary<string, object?> project, Dictionary<string, object?> timelineEvent)
    {
        if (timelineEvent.GetValueOrDefault("date") is not Dictionary<string, object?> date)
        {
            return string.Empty;
        }
        if (date.GetValueOrDefault("display") is string display && display.Length > 0) return display;

        var eraName = string.Empty;
        var eraId = date.GetValueOrDefault("eraId") as string;
        if (SettingsOf(project).GetValueOrDefault("eras") is List<object?> eras)
        {
            foreach (var item in eras)
            {
                if (item is Dictionary<string, object?> era && (era.GetValueOrDefault("id") as string) == eraId)
                {
                    eraName = era.GetValueOrDefault("name") as string ?? string.Empty;
                    break;
                }
            }
        }

        var yearValue = LongOf(date, "year");
        var year = yearValue < 0 ? $"前 {Math.Abs(yearValue)} 年" : $"{yearValue} 年";
        var parts = new List<string>();
        if (eraName.Length > 0) parts.Add(eraName);
        parts.Add(year);
        var precision = date.GetValueOrDefault("precision") as string;
        var month = LongOf(date, "month");
        if (precision != "year" && month != 0) parts.Add($"{month} 月");
        var day = LongOf(date, "day");
        if (precision == "day" && day != 0) parts.Add($"{day} 日");
        return string.Join(" ", parts);
    }

    /// <summary>移植 export/toMarkdown.ts toMarkdown。</summary>
    public static Dictionary<string, string> ToMarkdown(Dictionary<string, object?> project)
    {
        var data = WithoutTrashed(project);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var assetPaths = AssetPathMap(project);
        string? Resolve(string assetId) => assetPaths.TryGetValue(assetId, out var path) ? path : null;

        var characterFiles = new List<string>();
        foreach (var character in Entities(data, "characters"))
        {
            var name = $"characters/{Store.SafeFileName(JsStr(character.GetValueOrDefault("name")), "未命名")}.md";
            files[name] = CharacterMarkdown(project, character, Resolve);
            characterFiles.Add(name);
        }

        var entryFiles = new List<string>();
        foreach (var entry in Entities(data, "worldEntries"))
        {
            var name = $"world/{Store.SafeFileName(JsStr(entry.GetValueOrDefault("title")), "未命名")}.md";
            files[name] = EntryMarkdown(project, entry, Resolve);
            entryFiles.Add(name);
        }

        var docFiles = new List<string>();
        foreach (var doc in Entities(data, "documents").OrderBy(doc => OrderOf(doc)))
        {
            var order = JsStr(doc.GetValueOrDefault("order")).PadLeft(2, '0');
            var name = $"documents/{order}-{Store.SafeFileName(JsStr(doc.GetValueOrDefault("title")), "未命名")}.md";
            files[name] = DocumentMarkdown(doc, Resolve);
            docFiles.Add(name);
        }

        var timelineLines = new List<string> { "# 时间线", string.Empty };
        foreach (var timelineEvent in Entities(data, "events"))
        {
            timelineLines.Add(
                $"- **{FormatEventDate(project, timelineEvent)}** · {JsStr(timelineEvent.GetValueOrDefault("title"))}");
            if (timelineEvent.GetValueOrDefault("descriptionText") is string descriptionText &&
                descriptionText.Length > 0)
            {
                timelineLines.Add($"  {descriptionText.Replace("\n", " ")}");
            }
        }
        files["timeline.md"] = string.Join("\n", timelineLines);

        var relationLines = new List<string> { "# 关系", string.Empty };
        var nameOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var character in Entities(data, "characters"))
        {
            var characterId = character.GetValueOrDefault("id") as string ?? string.Empty;
            if (character.GetValueOrDefault("name") is string characterName) nameOf[characterId] = characterName;
        }
        foreach (var relation in Entities(data, "relations"))
        {
            var typeName = string.Empty;
            var typeFound = false;
            var typeId = relation.GetValueOrDefault("typeId") as string;
            if (SettingsOf(project).GetValueOrDefault("relationTypes") is List<object?> types)
            {
                foreach (var item in types)
                {
                    if (item is Dictionary<string, object?> type &&
                        (type.GetValueOrDefault("id") as string) == typeId)
                    {
                        typeName = type.GetValueOrDefault("name") as string ?? string.Empty;
                        typeFound = true;
                        break;
                    }
                }
            }
            var from = relation.GetValueOrDefault("from") as Dictionary<string, object?>;
            var to = relation.GetValueOrDefault("to") as Dictionary<string, object?>;
            var fromId = from?.GetValueOrDefault("id") as string ?? string.Empty;
            var toId = to?.GetValueOrDefault("id") as string ?? string.Empty;
            var label = relation.GetValueOrDefault("label") as string;
            var finalLabel = label is not null ? label : typeFound ? typeName : "关系";
            var fromName = nameOf.TryGetValue(fromId, out var left) ? left : fromId;
            var toName = nameOf.TryGetValue(toId, out var right) ? right : toId;
            relationLines.Add($"- {fromName} —{finalLabel}→ {toName}");
        }
        files["relations.md"] = string.Join("\n", relationLines);

        var mapLines = new List<string> { "# 地图", string.Empty };
        foreach (var map in Entities(data, "maps"))
        {
            mapLines.Add($"## {JsStr(map.GetValueOrDefault("name"))}");
            mapLines.Add(string.Empty);
            if (map.GetValueOrDefault("markers") is List<object?> markers)
            {
                foreach (var item in markers)
                {
                    if (item is not Dictionary<string, object?> marker) continue;
                    var x = JsRound(ToDouble(marker.GetValueOrDefault("x")) * 100);
                    var y = JsRound(ToDouble(marker.GetValueOrDefault("y")) * 100);
                    mapLines.Add($"- {JsStr(marker.GetValueOrDefault("label"))}（{x}%, {y}%）");
                }
            }
            mapLines.Add(string.Empty);
        }
        files["maps/README.md"] = string.Join("\n", mapLines);

        var readme = new List<string>
        {
            $"# {JsStr(project.GetValueOrDefault("name"))}",
            string.Empty,
            project.GetValueOrDefault("description") is string description && description.Length > 0
                ? description
                : "（暂无简介）",
            string.Empty,
            "## 目录",
            string.Empty,
            $"- 角色：{Entities(data, "characters").Count} 个",
            $"- 世界观条目：{Entities(data, "worldEntries").Count} 个",
            $"- 正文文档：{Entities(data, "documents").Count} 篇",
            $"- 时间线事件：{Entities(data, "events").Count} 个",
            $"- 关系：{Entities(data, "relations").Count} 条",
            string.Empty,
            "## 文件索引",
            string.Empty
        };
        readme.AddRange(characterFiles.Select(file => $"- [{file}]({EncodeUri(file)})"));
        readme.AddRange(entryFiles.Select(file => $"- [{file}]({EncodeUri(file)})"));
        readme.AddRange(docFiles.Select(file => $"- [{file}]({EncodeUri(file)})"));
        readme.Add("- [时间线](timeline.md)");
        readme.Add("- [关系](relations.md)");
        readme.Add("- [地图](maps/README.md)");
        readme.Add(string.Empty);
        files["README.md"] = string.Join("\n", readme);

        return files;
    }

    /// <summary>移植 export/toMarkdown.ts markdownAssets：只保留能映射到资产路径的字节。</summary>
    public static List<(string Path, byte[] Bytes)> MarkdownAssets(
        Dictionary<string, object?> project,
        List<(Dictionary<string, object?> Meta, byte[] Bytes)> assets)
    {
        var paths = AssetPathMap(project);
        var result = new List<(string Path, byte[] Bytes)>();
        foreach (var (meta, bytes) in assets)
        {
            var id = meta.GetValueOrDefault("id") as string ?? string.Empty;
            if (paths.TryGetValue(id, out var path)) result.Add((path, bytes));
        }
        return result;
    }

    // ------------------------------------------------------------------ HTML

    /// <summary>移植 export/toHtml.ts toHtml；assetUrls 为「资产 id → data: URL」。</summary>
    public static string ToHtml(Dictionary<string, object?> project, Dictionary<string, string> assetUrls)
    {
        var data = WithoutTrashed(project);
        string? ResolveAsset(string assetId) => assetUrls.TryGetValue(assetId, out var url) ? url : null;

        var assetName = new Dictionary<string, string>(StringComparer.Ordinal);
        if (project.GetValueOrDefault("assetIndex") is List<object?> assetIndex)
        {
            foreach (var item in assetIndex)
            {
                if (item is not Dictionary<string, object?> asset) continue;
                var id = asset.GetValueOrDefault("id") as string ?? string.Empty;
                if (id.Length > 0) assetName[id] = asset.GetValueOrDefault("name") as string ?? string.Empty;
            }
        }

        var categoryName = new Dictionary<string, string>(StringComparer.Ordinal);
        if (SettingsOf(project).GetValueOrDefault("categories") is List<object?> categories)
        {
            foreach (var item in categories)
            {
                if (item is not Dictionary<string, object?> category) continue;
                var id = category.GetValueOrDefault("id") as string ?? string.Empty;
                if (id.Length > 0) categoryName[id] = category.GetValueOrDefault("name") as string ?? string.Empty;
            }
        }

        string RenderFields(string scope, Dictionary<string, object?>? fields)
        {
            var defs = FieldDefs(project)
                .Where(def => (def.GetValueOrDefault("scope") as string) == scope)
                .OrderBy(OrderOf)
                .ToList();
            var rows = new List<string>();
            foreach (var def in defs)
            {
                var defId = def.GetValueOrDefault("id") as string ?? string.Empty;
                if (fields is null || !fields.TryGetValue(defId, out var rawEntry)) continue;
                if (rawEntry is not Dictionary<string, object?> entry) continue;
                var value = entry.GetValueOrDefault("value");
                if (value is null || value is string empty && empty.Length == 0) continue;
                var text = value is List<object?> list ? string.Join("、", list.Select(JsStr)) : JsStr(value);
                rows.Add($"<tr><th>{EscapeHtml(JsStr(def.GetValueOrDefault("label")))}</th><td>{EscapeHtml(text)}</td></tr>");
            }
            return rows.Count == 0 ? string.Empty : $"<table>{string.Join(string.Empty, rows)}</table>";
        }

        var nav = new List<string>();
        var sections = new List<string>();

        nav.Add("<div class=\"group\">角色</div>");
        foreach (var character in Entities(data, "characters"))
        {
            var id = character.GetValueOrDefault("id") as string ?? string.Empty;
            var name = JsStr(character.GetValueOrDefault("name"));
            nav.Add($"<a href=\"#character-{id}\">{EscapeHtml(name)}</a>");

            var avatarId = character.GetValueOrDefault("avatarAssetId") as string;
            var avatar = !string.IsNullOrEmpty(avatarId) ? ResolveAsset(avatarId!) : null;
            var gallery = new StringBuilder();
            if (character.GetValueOrDefault("gallery") is List<object?> galleryIds)
            {
                foreach (var item in galleryIds)
                {
                    var assetId = JsStr(item);
                    var url = ResolveAsset(assetId);
                    if (string.IsNullOrEmpty(url)) continue;
                    gallery.Append($"<img src=\"{EscapeHtml(url)}\" alt=\"{EscapeHtml(assetName.GetValueOrDefault(assetId) ?? string.Empty)}\" />");
                }
            }

            var tagline = character.GetValueOrDefault("tagline") as string;
            var tags = character.GetValueOrDefault("tags") as List<object?>;
            var summary = character.GetValueOrDefault("summary") as string;

            var lines = new List<string>
            {
                $"<section id=\"character-{id}\">",
                $"      <h2>{EscapeHtml(name)}</h2>",
                $"      <div class=\"meta\">{EscapeHtml(!string.IsNullOrEmpty(tagline) ? tagline! : "角色")} · {EscapeHtml(JsStr(character.GetValueOrDefault("status")))}</div>",
                $"      {(!string.IsNullOrEmpty(avatar) ? $"<figure><img src=\"{EscapeHtml(avatar!)}\" alt=\"{EscapeHtml(name)}\" /></figure>" : string.Empty)}",
                $"      {(!string.IsNullOrEmpty(summary) ? $"<p>{EscapeHtml(summary!)}</p>" : string.Empty)}",
                $"      {(tags is { Count: > 0 } ? $"<div class=\"tags\">{string.Join(string.Empty, tags.Select(tag => $"<span class=\"tag\">{EscapeHtml(JsStr(tag))}</span>"))}</div>" : string.Empty)}",
                $"      {RenderFields("character", character.GetValueOrDefault("fields") as Dictionary<string, object?>)}",
                $"      <div class=\"bio\">{BlocksToHtml(character.GetValueOrDefault("bio"), ResolveAsset)}</div>",
                $"      {(gallery.Length > 0 ? $"<h3>图集</h3><div class=\"gallery\">{gallery}</div>" : string.Empty)}",
                "    </section>"
            };
            sections.Add(string.Join("\n", lines));
        }

        nav.Add("<div class=\"group\">世界观</div>");
        foreach (var entry in Entities(data, "worldEntries"))
        {
            var id = entry.GetValueOrDefault("id") as string ?? string.Empty;
            var title = JsStr(entry.GetValueOrDefault("title"));
            nav.Add($"<a href=\"#worldEntry-{id}\">{EscapeHtml(title)}</a>");

            var categoryId = entry.GetValueOrDefault("categoryId") as string ?? string.Empty;
            var category = categoryName.TryGetValue(categoryId, out var name) ? name : "条目";
            var summary = entry.GetValueOrDefault("summary") as string;
            var tags = entry.GetValueOrDefault("tags") as List<object?>;

            var lines = new List<string>
            {
                $"<section id=\"worldEntry-{id}\">",
                $"      <h2>{EscapeHtml(title)}</h2>",
                $"      <div class=\"meta\">{EscapeHtml(category)} · {EscapeHtml(JsStr(entry.GetValueOrDefault("status")))}</div>",
                $"      {(!string.IsNullOrEmpty(summary) ? $"<p>{EscapeHtml(summary!)}</p>" : string.Empty)}",
                $"      {(tags is { Count: > 0 } ? $"<div class=\"tags\">{string.Join(string.Empty, tags.Select(tag => $"<span class=\"tag\">{EscapeHtml(JsStr(tag))}</span>"))}</div>" : string.Empty)}",
                $"      {RenderFields("worldEntry", entry.GetValueOrDefault("fields") as Dictionary<string, object?>)}",
                $"      {BlocksToHtml(entry.GetValueOrDefault("body"), ResolveAsset)}",
                "    </section>"
            };
            sections.Add(string.Join("\n", lines));
        }

        nav.Add("<div class=\"group\">正文</div>");
        var orderedDocs = Entities(data, "documents").OrderBy(doc => OrderOf(doc)).ToList();
        foreach (var doc in orderedDocs)
        {
            var id = doc.GetValueOrDefault("id") as string ?? string.Empty;
            var title = JsStr(doc.GetValueOrDefault("title"));
            nav.Add($"<a href=\"#document-{id}\">{EscapeHtml(title)}</a>");
            var lines = new List<string>
            {
                $"<article id=\"document-{id}\">",
                $"      <h2>{EscapeHtml(title)}</h2>",
                $"      <div class=\"meta\">{EscapeHtml(JsStr(doc.GetValueOrDefault("status")))} · {JsStr(doc.GetValueOrDefault("wordCount"))} 字</div>",
                $"      {BlocksToHtml(doc.GetValueOrDefault("content"), ResolveAsset)}",
                "    </article>"
            };
            sections.Add(string.Join("\n", lines));
        }

        var events = Entities(data, "events");
        if (events.Count > 0)
        {
            nav.Add("<div class=\"group\">时间线</div>");
            nav.Add("<a href=\"#timeline\">大事年表</a>");
            var rows = new StringBuilder();
            foreach (var timelineEvent in events)
            {
                rows.Append(
                    $"<tr><td>{EscapeHtml(FormatEventDate(project, timelineEvent))}</td><td>{EscapeHtml(JsStr(timelineEvent.GetValueOrDefault("title")))}</td><td>{EscapeHtml(JsStr(timelineEvent.GetValueOrDefault("descriptionText")))}</td></tr>");
            }
            sections.Add(
                $"<section id=\"timeline\"><h2>大事年表</h2><table><thead><tr><th>时间</th><th>事件</th><th>说明</th></tr></thead><tbody>{rows}</tbody></table></section>");
        }

        var relations = Entities(data, "relations");
        if (relations.Count > 0)
        {
            nav.Add("<a href=\"#relations\">关系一览</a>");
            var nameOf = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var character in Entities(data, "characters"))
            {
                var characterId = character.GetValueOrDefault("id") as string ?? string.Empty;
                if (character.GetValueOrDefault("name") is string characterName) nameOf[characterId] = characterName;
            }
            var items = new StringBuilder();
            foreach (var relation in relations)
            {
                var typeName = string.Empty;
                var typeFound = false;
                var typeId = relation.GetValueOrDefault("typeId") as string;
                if (SettingsOf(project).GetValueOrDefault("relationTypes") is List<object?> types)
                {
                    foreach (var item in types)
                    {
                        if (item is Dictionary<string, object?> type && (type.GetValueOrDefault("id") as string) == typeId)
                        {
                            typeName = type.GetValueOrDefault("name") as string ?? string.Empty;
                            typeFound = true;
                            break;
                        }
                    }
                }
                var fromId = (relation.GetValueOrDefault("from") as Dictionary<string, object?>)?.GetValueOrDefault("id") as string ?? string.Empty;
                var toId = (relation.GetValueOrDefault("to") as Dictionary<string, object?>)?.GetValueOrDefault("id") as string ?? string.Empty;
                var label = relation.GetValueOrDefault("label") as string;
                var finalLabel = label is not null ? label : typeFound ? typeName : "关系";
                var fromName = nameOf.TryGetValue(fromId, out var left) ? left : fromId;
                var toName = nameOf.TryGetValue(toId, out var right) ? right : toId;
                items.Append($"<li>{EscapeHtml(fromName)} — {EscapeHtml(finalLabel)} → {EscapeHtml(toName)}</li>");
            }
            sections.Add($"<section id=\"relations\"><h2>关系一览</h2><ul>{items}</ul></section>");
        }

        var name0 = JsStr(project.GetValueOrDefault("name"));
        var description = project.GetValueOrDefault("description") as string ?? string.Empty;
        var linesOut = new List<string>
        {
            "<!doctype html>",
            "<html lang=\"zh-CN\">",
            "<head>",
            "<meta charset=\"utf-8\" />",
            "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />",
            $"<title>{EscapeHtml(name0)} · OCEditor</title>",
            $"<style>\n{Style}\n</style>",
            "</head>",
            "<body>",
            "<div class=\"layout\">",
            "<nav>",
            $"<h1>{EscapeHtml(name0)}</h1>",
            description.Length > 0 ? $"<p class=\"meta\">{EscapeHtml(description)}</p>" : string.Empty,
            string.Join("\n", nav),
            "</nav>",
            "<main>",
            $"<h1>{EscapeHtml(name0)}</h1>",
            $"<div class=\"meta\">共 {Entities(data, "characters").Count} 个角色 · {Entities(data, "worldEntries").Count} 个条目 · {orderedDocs.Count} 篇正文</div>",
            string.Join("\n", sections),
            string.Empty,
            "</main>",
            "</div>",
            "</body>",
            "</html>"
        };
        return string.Join("\n", linesOut);
    }

    // ------------------------------------------------------------------ OCE 包

    public const int OcePackageVersion = 1;

    /// <summary>移植 export/toOce.ts toOce：manifest.json + project.json + assets/*（重名自动加序号）。</summary>
    public static byte[] ToOce(
        Dictionary<string, object?> project,
        List<(string Path, byte[] Bytes)> assets)
    {
        var manifest = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["app"] = "oceditor",
            ["packageVersion"] = (long)OcePackageVersion,
            ["formatVersion"] = project.GetValueOrDefault("formatVersion") ?? 1L,
            ["exportedAt"] = Ids.NowIso(),
            ["assetCount"] = (long)assets.Count
        };
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["manifest.json"] = Encoding.UTF8.GetBytes(Json(manifest)),
            ["project.json"] = Encoding.UTF8.GetBytes(Json(WithoutTrashed(project)))
        };

        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, bytes) in assets)
        {
            var raw = path.StartsWith("assets/", StringComparison.Ordinal) ? path[7..] : path;
            var baseName = Store.SafeFileName(raw, "asset");
            var current = $"assets/{baseName}";
            var counter = 1;
            while (used.Contains(current))
            {
                var dot = baseName.LastIndexOf('.');
                var stem = dot > 0 ? baseName[..dot] : baseName;
                var extension = dot > 0 ? baseName[dot..] : string.Empty;
                current = $"assets/{stem}-{counter}{extension}";
                counter++;
            }
            used.Add(current);
            files[current] = bytes;
        }
        return Zip(files);
    }

    private static readonly System.Text.RegularExpressions.Regex WindowsReservedEntry =
        new("^(con|prn|aux|nul|com[1-9]|lpt[1-9])(\\..*)?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>归档条目名校验：仅允许 manifest.json / project.json / assets/&lt;单级安全文件名&gt;，拒绝路径穿越与保留名。</summary>
    private static bool IsSafeArchiveEntryName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 255) return false;
        if (name == "manifest.json" || name == "project.json") return true;
        if (name.Contains('\\') || name.StartsWith("/", StringComparison.Ordinal)) return false;
        var parts = name.Split('/');
        if (parts.Length != 2 || parts[0] != "assets") return false;
        var file = parts[1];
        if (file.Length == 0 || file == "." || file == "..") return false;
        foreach (var ch in file)
        {
            if (ch < 0x20 || ch == 0x7f) return false;
            if ("/:*?\"<>|".Contains(ch)) return false;
        }
        if (WindowsReservedEntry.IsMatch(file)) return false;
        return true;
    }

    /// <summary>解析 .oce 包；结构或版本非法时抛 invalid_package。</summary>
    public static (Dictionary<string, object?> Project, Dictionary<string, object?> Manifest, List<(string Path, byte[] Bytes)> Assets) FromOce(byte[] bytes)
    {
        byte[]? manifestBytes = null;
        byte[]? projectBytes = null;
        var assets = new List<(string Path, byte[] Bytes)>();
        long actualTotal = 0;
        try
        {
            using var input = new MemoryStream(bytes);
            using var archive = new ZipArchive(input, ZipArchiveMode.Read);
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                if (!IsSafeArchiveEntryName(entry.FullName))
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.InvalidPackage,
                        $"工程包包含非法条目路径：{entry.FullName}");
                }
                // 不信任 ZIP 头声明的 Length：按实际解压字节累计并受 64 MiB 上限约束
                var remaining = ProtocolConstants.MaxImportBytes - actualTotal;
                if (remaining <= 0)
                {
                    throw new RpcException(ProtocolConstants.ErrorIds.PayloadTooLarge,
                        "工程包解压后超过大小上限",
                        new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["maxBytes"] = ProtocolConstants.MaxImportBytes
                        });
                }
                if (entry.FullName == "manifest.json")
                {
                    manifestBytes = ReadEntry(entry, remaining);
                    actualTotal += manifestBytes.Length;
                }
                else if (entry.FullName == "project.json")
                {
                    projectBytes = ReadEntry(entry, remaining);
                    actualTotal += projectBytes.Length;
                }
                else if (entry.FullName.StartsWith("assets/", StringComparison.Ordinal))
                {
                    var data = ReadEntry(entry, remaining);
                    actualTotal += data.Length;
                    assets.Add((entry.FullName, data));
                }
            }
        }
        catch (InvalidDataException)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidPackage, "工程包格式非法");
        }

        if (manifestBytes is null || projectBytes is null)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidPackage,
                "不是有效的 .oce 工程包：缺少 manifest.json 或 project.json");
        }

        var manifest = JsonValues.Normalize(JsonValues.Parse(Encoding.UTF8.GetString(manifestBytes)))
                       as Dictionary<string, object?>;
        if (manifest is null || (manifest.GetValueOrDefault("app") as string) != "oceditor")
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidPackage, "不是有效的 .oce 工程包");
        }
        var packageVersion = manifest.GetValueOrDefault("packageVersion") switch
        {
            long number => number,
            int number => number,
            double number => (long)number,
            _ => 0L
        };
        if (packageVersion > OcePackageVersion)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidPackage,
                $"工程包版本 {packageVersion} 高于当前支持版本 {OcePackageVersion}");
        }

        var project = JsonValues.Normalize(JsonValues.Parse(Encoding.UTF8.GetString(projectBytes)))
                      as Dictionary<string, object?>;
        if (project is null)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidPackage, "工程数据校验失败");
        }
        var issue = ValidateProject(project);
        if (issue.Length > 0)
        {
            throw new RpcException(ProtocolConstants.ErrorIds.InvalidPackage, $"工程数据校验失败{issue}");
        }
        return (project, manifest, assets);
    }

    /// <summary>轻量校验（id/name/entities/settings 的基本形状），返回空串表示通过。</summary>
    private static string ValidateProject(Dictionary<string, object?> project)
    {
        if (project.GetValueOrDefault("id") is not string id || id.Length == 0) return "：id 缺失";
        if (project.GetValueOrDefault("name") is not string) return "：name 缺失";
        if (project.GetValueOrDefault("entities") is not Dictionary<string, object?> entities)
        {
            return "：entities 缺失";
        }
        foreach (var collection in EntityCollections)
        {
            if (entities.GetValueOrDefault(collection) is not List<object?>) return $"：entities.{collection} 缺失";
        }
        if (project.GetValueOrDefault("settings") is not Dictionary<string, object?>) return "：settings 缺失";
        return string.Empty;
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry, long remaining)
    {
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > remaining)
            {
                throw new RpcException(ProtocolConstants.ErrorIds.PayloadTooLarge,
                    "工程包解压后超过大小上限",
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["maxBytes"] = ProtocolConstants.MaxImportBytes
                    });
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    // ------------------------------------------------------------------ 工具

    private static byte[] Zip(Dictionary<string, byte[]> files)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, bytes) in files)
            {
                var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
                using var stream = entry.Open();
                stream.Write(bytes, 0, bytes.Length);
            }
        }
        return output.ToArray();
    }

    private static double ToDouble(object? value) => value switch
    {
        double number => number,
        long number => number,
        int number => number,
        _ => 0d
    };

    /// <summary>JS Math.round：0.5 向 +∞ 取整（C# 默认是银行家舍入）。</summary>
    private static long JsRound(double value) => (long)Math.Floor(value + 0.5);

    /// <summary>等价 JS encodeURI（用于 README 文件索引链接）。</summary>
    private static string EncodeUri(string input)
    {
        const string unescaped = "-_.!~*'()";
        const string reserved = ";/?:@&=+$#,";
        var builder = new StringBuilder(input.Length);
        foreach (var character in input)
        {
            if (character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' ||
                unescaped.IndexOf(character) >= 0 || reserved.IndexOf(character) >= 0)
            {
                builder.Append(character);
                continue;
            }
            foreach (var value in Encoding.UTF8.GetBytes(character.ToString()))
            {
                builder.Append('%').Append(value.ToString("X2", CultureInfo.InvariantCulture));
            }
        }
        return builder.ToString();
    }
}
