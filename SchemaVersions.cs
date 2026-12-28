namespace OcEditor.Server;

/// <summary>
/// 数据格式版本（schemaVersion）↔ 客户端（发行）版本对照表。
/// 与客户端 packages/oceditor-webui/workspace/src/lib/appVersion.ts 的 SCHEMA_CLIENT_VERSIONS 保持一致。
/// 对外文案一律以客户端版本为主口径，schema 号只作括号备注。
/// </summary>
public static class SchemaVersions
{
    public static readonly IReadOnlyDictionary<int, string> ClientVersions = new Dictionary<int, string>
    {
        [3] = "0.3.0",
        [4] = "0.3.0",
        [5] = "0.3.0",
        [8] = "0.3.1",
        [9] = "0.3.3"
    };

    /// <summary>由数据格式版本查出对应的客户端版本；查不到返回 null。</summary>
    public static string? ClientVersionFor(int schemaVersion) =>
        ClientVersions.TryGetValue(schemaVersion, out var version) ? version : null;

    /// <summary>形如「v0.3.3（数据格式 v9）」；查不到对照时退回「数据格式 v9」。</summary>
    public static string Describe(int schemaVersion)
    {
        var client = ClientVersionFor(schemaVersion);
        return client is null ? $"数据格式 v{schemaVersion}" : $"v{client}（数据格式 v{schemaVersion}）";
    }
}
