namespace OcEditor.Server;

/// <summary>表中某一列的声明；<see cref="AddDefinition"/> 用于旧库 ALTER TABLE ADD COLUMN。</summary>
public sealed record ColumnSpec(string Name, string AddDefinition);

/// <summary>
/// SQLite 结构，必须与 packages/oceditor-server/src/db/schema.ts 逐字一致（schema v3）。
/// 目标 user_version 为 9；服务端与独立迁移程序共用本文件，禁止各自维护副本。
/// </summary>
public static class DatabaseSchema
{
    public const int Version = 9;

    /// <summary>可安全放进事务内执行的建表/建索引语句（不含 PRAGMA）。</summary>
    public const string Ddl = """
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
          work_id TEXT NOT NULL DEFAULT '',
          parent_id TEXT NOT NULL DEFAULT '',
          order_num INTEGER NOT NULL DEFAULT 0,
          title TEXT NOT NULL DEFAULT '',
          summary_text TEXT NOT NULL DEFAULT '',
          status TEXT NOT NULL DEFAULT '',
          tags_json TEXT NOT NULL DEFAULT '[]',
          category_id TEXT NOT NULL DEFAULT '',
          word_count INTEGER NOT NULL DEFAULT 0,
          node_type TEXT NOT NULL DEFAULT '',
          target_kind TEXT NOT NULL DEFAULT '',
          target_id TEXT NOT NULL DEFAULT '',
          template_id TEXT NOT NULL DEFAULT '',
          chart_target_key TEXT NOT NULL DEFAULT '',
          currency_json TEXT NOT NULL DEFAULT '{}',
          deleted_at TEXT,
          PRIMARY KEY (project_id, kind, id)
        );

        CREATE INDEX IF NOT EXISTS idx_entities_kind ON entities(project_id, kind);
        CREATE INDEX IF NOT EXISTS idx_entities_updated ON entities(project_id, updated_at DESC);
        CREATE INDEX IF NOT EXISTS idx_entities_tree ON entities(project_id, kind, work_id, parent_id, order_num, id);
        CREATE INDEX IF NOT EXISTS idx_entities_work_updated ON entities(project_id, work_id, updated_at DESC);
        CREATE INDEX IF NOT EXISTS idx_entities_target ON entities(project_id, target_kind, target_id);
        CREATE INDEX IF NOT EXISTS idx_entities_chart_target ON entities(project_id, kind, chart_target_key, template_id);
        CREATE INDEX IF NOT EXISTS idx_entities_template ON entities(project_id, kind, template_id);
        CREATE INDEX IF NOT EXISTS idx_entities_kind_updated ON entities(project_id, kind, updated_at DESC);
        CREATE INDEX IF NOT EXISTS idx_entities_title ON entities(project_id, work_id, title);

        CREATE TABLE IF NOT EXISTS article_links (
          project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
          target_key TEXT NOT NULL,
          source_kind TEXT NOT NULL,
          source_id TEXT NOT NULL,
          source_title TEXT NOT NULL DEFAULT '',
          PRIMARY KEY (project_id, target_key, source_kind, source_id)
        );

        CREATE INDEX IF NOT EXISTS idx_article_links_source ON article_links(project_id, source_kind, source_id);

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
          auth_epoch INTEGER NOT NULL DEFAULT 0,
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

        -- 工程成员：一个工程一行一个用户，role 为 owner / write / read
        CREATE TABLE IF NOT EXISTS project_members (
          project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
          user_id    TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
          role       TEXT NOT NULL DEFAULT 'read',
          created_at TEXT NOT NULL,
          updated_at TEXT NOT NULL,
          PRIMARY KEY (project_id, user_id)
        );

        CREATE INDEX IF NOT EXISTS idx_project_members_user ON project_members(user_id);

        -- 审计日志：只追加，不参与业务事务回滚；details 内禁止出现口令/令牌
        CREATE TABLE IF NOT EXISTS audit_log (
          id           TEXT PRIMARY KEY,
          at           TEXT NOT NULL,
          actor_id     TEXT,
          actor_name   TEXT NOT NULL DEFAULT '',
          action       TEXT NOT NULL,
          project_id   TEXT,
          target       TEXT NOT NULL DEFAULT '',
          result       TEXT NOT NULL DEFAULT 'ok',
          ip           TEXT,
          details_json TEXT NOT NULL DEFAULT '{}'
        );

        CREATE INDEX IF NOT EXISTS idx_audit_at ON audit_log(at DESC);
        CREATE INDEX IF NOT EXISTS idx_audit_project ON audit_log(project_id, at DESC);
        CREATE INDEX IF NOT EXISTS idx_audit_actor ON audit_log(actor_id, at DESC);

        -- 登录失败退避：按 (维度, 键摘要) 跨连接、跨重启持久化
        CREATE TABLE IF NOT EXISTS auth_throttle (
          scope TEXT NOT NULL,
          key_hash TEXT NOT NULL,
          failures INTEGER NOT NULL DEFAULT 0,
          locked_until TEXT,
          updated_at TEXT NOT NULL,
          PRIMARY KEY (scope, key_hash)
        );

        -- 非幂等 op 幂等键结果缓存（按 user_id + idempotency_key 去重）
        CREATE TABLE IF NOT EXISTS idempotency (
          user_id TEXT NOT NULL,
          idempotency_key TEXT NOT NULL,
          op_id INTEGER NOT NULL,
          request_hash TEXT NOT NULL,
          status_code INTEGER,
          response_json TEXT,
          claim_token TEXT,
          created_at TEXT NOT NULL,
          expires_at TEXT NOT NULL,
          PRIMARY KEY (user_id, idempotency_key)
        );

        CREATE INDEX IF NOT EXISTS idx_idempotency_expires ON idempotency(expires_at);
        """;

    /// <summary>服务端启动/建库使用的完整脚本（含 PRAGMA）；旧库补列依赖后续单独执行，索引不在此重复创建。</summary>
    public const string Sql = "PRAGMA journal_mode = WAL;\nPRAGMA foreign_keys = ON;\n\n" + Ddl;

    /// <summary>目标结构中每张表应有的列（用于迁移预检、补列与迁移后校验）。</summary>
    public static readonly IReadOnlyDictionary<string, ColumnSpec[]> TableColumns =
        new Dictionary<string, ColumnSpec[]>(StringComparer.Ordinal)
        {
            ["projects"] = new ColumnSpec[]
            {
                new("id", "TEXT"), new("name", "TEXT NOT NULL"), new("description", "TEXT NOT NULL DEFAULT ''"),
                new("cover_asset_id", "TEXT"), new("format_version", "INTEGER NOT NULL"),
                new("revision", "INTEGER NOT NULL DEFAULT 1"), new("settings_json", "TEXT NOT NULL"),
                new("created_at", "TEXT NOT NULL"), new("updated_at", "TEXT NOT NULL"), new("deleted_at", "TEXT")
            },
            ["entities"] = new ColumnSpec[]
            {
                new("project_id", "TEXT NOT NULL"), new("kind", "TEXT NOT NULL"), new("id", "TEXT NOT NULL"),
                new("data_json", "TEXT NOT NULL"), new("text_blob", "TEXT NOT NULL DEFAULT ''"),
                new("revision", "INTEGER NOT NULL DEFAULT 1"), new("updated_at", "TEXT NOT NULL"),
                new("work_id", "TEXT NOT NULL DEFAULT ''"), new("parent_id", "TEXT NOT NULL DEFAULT ''"),
                new("order_num", "INTEGER NOT NULL DEFAULT 0"), new("title", "TEXT NOT NULL DEFAULT ''"),
                new("summary_text", "TEXT NOT NULL DEFAULT ''"), new("status", "TEXT NOT NULL DEFAULT ''"),
                new("tags_json", "TEXT NOT NULL DEFAULT '[]'"), new("category_id", "TEXT NOT NULL DEFAULT ''"),
                new("word_count", "INTEGER NOT NULL DEFAULT 0"), new("node_type", "TEXT NOT NULL DEFAULT ''"),
                new("target_kind", "TEXT NOT NULL DEFAULT ''"), new("target_id", "TEXT NOT NULL DEFAULT ''"),
                new("template_id", "TEXT NOT NULL DEFAULT ''"), new("chart_target_key", "TEXT NOT NULL DEFAULT ''"),
                new("currency_json", "TEXT NOT NULL DEFAULT '{}'"), new("deleted_at", "TEXT")
            },
            ["article_links"] = new ColumnSpec[]
            {
                new("project_id", "TEXT NOT NULL"), new("target_key", "TEXT NOT NULL"),
                new("source_kind", "TEXT NOT NULL"), new("source_id", "TEXT NOT NULL"),
                new("source_title", "TEXT NOT NULL DEFAULT ''")
            },
            ["assets"] = new ColumnSpec[]
            {
                new("id", "TEXT"), new("project_id", "TEXT NOT NULL"), new("name", "TEXT NOT NULL"),
                new("mime", "TEXT NOT NULL"), new("size", "INTEGER NOT NULL"), new("sha256", "TEXT NOT NULL"),
                new("width", "INTEGER"), new("height", "INTEGER"), new("rel_path", "TEXT NOT NULL"),
                new("created_at", "TEXT NOT NULL")
            },
            ["snapshots"] = new ColumnSpec[]
            {
                new("id", "TEXT"), new("project_id", "TEXT NOT NULL"), new("kind", "TEXT NOT NULL"),
                new("label", "TEXT"), new("created_at", "TEXT NOT NULL"), new("revision", "INTEGER NOT NULL"),
                new("size_bytes", "INTEGER NOT NULL"), new("entity_count", "INTEGER NOT NULL DEFAULT 0"),
                new("asset_hashes_json", "TEXT NOT NULL DEFAULT '[]'"), new("payload", "BLOB NOT NULL")
            },
            ["commits"] = new ColumnSpec[]
            {
                new("id", "TEXT"), new("project_id", "TEXT NOT NULL"), new("revision", "INTEGER NOT NULL"),
                new("source", "TEXT NOT NULL"), new("label", "TEXT"), new("branch_id", "TEXT"),
                new("created_at", "TEXT NOT NULL"), new("summary_json", "TEXT NOT NULL"),
                new("changes_json", "TEXT NOT NULL"), new("truncated", "INTEGER NOT NULL DEFAULT 0")
            },
            ["branches"] = new ColumnSpec[]
            {
                new("id", "TEXT"), new("project_id", "TEXT NOT NULL"), new("name", "TEXT NOT NULL"),
                new("color", "TEXT NOT NULL"), new("head_revision", "INTEGER NOT NULL"),
                new("head_snapshot_id", "TEXT"), new("base_revision", "INTEGER NOT NULL"),
                new("created_at", "TEXT NOT NULL"), new("updated_at", "TEXT NOT NULL"), new("deleted_at", "TEXT")
            },
            ["search_caches"] = new ColumnSpec[]
            {
                new("project_id", "TEXT NOT NULL"), new("revision", "INTEGER NOT NULL"),
                new("doc_count", "INTEGER NOT NULL"), new("payload", "TEXT NOT NULL"),
                new("updated_at", "TEXT NOT NULL")
            },
            ["meta"] = new ColumnSpec[]
            {
                new("key", "TEXT NOT NULL"), new("value", "TEXT NOT NULL")
            },
            ["users"] = new ColumnSpec[]
            {
                new("id", "TEXT"), new("name", "TEXT NOT NULL"), new("display_name", "TEXT NOT NULL"),
                new("role", "TEXT NOT NULL DEFAULT 'member'"), new("password_hash", "BLOB"),
                new("password_salt", "BLOB"), new("password_algo", "TEXT NOT NULL DEFAULT 'pbkdf2-sha256-210k'"),
                new("created_at", "TEXT NOT NULL"), new("updated_at", "TEXT NOT NULL"), new("disabled_at", "TEXT")
            },
            ["tokens"] = new ColumnSpec[]
            {
                new("id", "TEXT"), new("user_id", "TEXT"), new("kind", "TEXT NOT NULL"),
                new("token_hash", "BLOB NOT NULL"), new("salt", "BLOB NOT NULL"),
                new("label", "TEXT NOT NULL DEFAULT ''"), new("device_id", "TEXT"),
                new("auth_epoch", "INTEGER NOT NULL DEFAULT 0"), new("created_at", "TEXT NOT NULL"),
                new("last_used_at", "TEXT"), new("expires_at", "TEXT"), new("revoked_at", "TEXT")
            },
            ["devices"] = new ColumnSpec[]
            {
                new("id", "TEXT"), new("user_id", "TEXT NOT NULL"), new("name", "TEXT NOT NULL DEFAULT ''"),
                new("platform", "TEXT NOT NULL DEFAULT ''"), new("client_name", "TEXT NOT NULL DEFAULT ''"),
                new("client_ver", "TEXT NOT NULL DEFAULT ''"), new("first_seen", "TEXT NOT NULL"),
                new("last_seen", "TEXT NOT NULL"), new("revoked_at", "TEXT")
            },
            ["permissions"] = new ColumnSpec[]
            {
                new("code", "TEXT NOT NULL"), new("name", "TEXT NOT NULL"),
                new("description", "TEXT NOT NULL DEFAULT ''"), new("group_name", "TEXT NOT NULL DEFAULT 'server'"),
                new("builtin", "INTEGER NOT NULL DEFAULT 0"), new("created_at", "TEXT NOT NULL"),
                new("updated_at", "TEXT NOT NULL")
            },
            ["roles"] = new ColumnSpec[]
            {
                new("key", "TEXT NOT NULL"), new("name", "TEXT NOT NULL"),
                new("description", "TEXT NOT NULL DEFAULT ''"), new("permissions_json", "TEXT NOT NULL DEFAULT '[]'"),
                new("builtin", "INTEGER NOT NULL DEFAULT 0"), new("created_at", "TEXT NOT NULL"),
                new("updated_at", "TEXT NOT NULL")
            },
            ["project_members"] = new ColumnSpec[]
            {
                new("project_id", "TEXT NOT NULL"), new("user_id", "TEXT NOT NULL"),
                new("role", "TEXT NOT NULL DEFAULT 'read'"), new("created_at", "TEXT NOT NULL"),
                new("updated_at", "TEXT NOT NULL")
            },
            ["audit_log"] = new ColumnSpec[]
            {
                new("id", "TEXT"), new("at", "TEXT NOT NULL"), new("actor_id", "TEXT"),
                new("actor_name", "TEXT NOT NULL DEFAULT ''"), new("action", "TEXT NOT NULL"),
                new("project_id", "TEXT"), new("target", "TEXT NOT NULL DEFAULT ''"),
                new("result", "TEXT NOT NULL DEFAULT 'ok'"), new("ip", "TEXT"),
                new("details_json", "TEXT NOT NULL DEFAULT '{}'")
            },
            ["auth_throttle"] = new ColumnSpec[]
            {
                new("scope", "TEXT NOT NULL"), new("key_hash", "TEXT NOT NULL"),
                new("failures", "INTEGER NOT NULL DEFAULT 0"), new("locked_until", "TEXT"),
                new("updated_at", "TEXT NOT NULL")
            },
            ["idempotency"] = new ColumnSpec[]
            {
                new("user_id", "TEXT NOT NULL"), new("idempotency_key", "TEXT NOT NULL"),
                new("op_id", "INTEGER NOT NULL"), new("request_hash", "TEXT NOT NULL"),
                new("status_code", "INTEGER"), new("response_json", "TEXT"), new("claim_token", "TEXT"),
                new("created_at", "TEXT NOT NULL"), new("expires_at", "TEXT NOT NULL")
            }
        };

    /// <summary>目标结构应存在的索引名。</summary>
    public static readonly string[] RequiredIndexes =
    {
        "idx_entities_kind", "idx_entities_updated", "idx_assets_project", "idx_assets_sha",
        "idx_entities_tree", "idx_entities_work_updated", "idx_entities_target", "idx_entities_chart_target",
        "idx_entities_template", "idx_entities_kind_updated", "idx_entities_title", "idx_article_links_source",
        "idx_snapshots_project", "idx_commits_project", "idx_commits_branch", "idx_branches_project",
        "idx_tokens_user", "idx_tokens_device", "idx_project_members_user",
        "idx_audit_at", "idx_audit_project", "idx_audit_actor", "idx_idempotency_expires"
    };
}

/// <summary>独立审计库 <c>audit.db</c> 的结构；服务端 AuditDatabase 与迁移程序共用。</summary>
public static class AuditDatabaseSchema
{
    public const string Ddl = """
        CREATE TABLE IF NOT EXISTS audit_log (
          id           TEXT PRIMARY KEY,
          at           TEXT NOT NULL,
          actor_id     TEXT,
          actor_name   TEXT NOT NULL DEFAULT '',
          action       TEXT NOT NULL,
          project_id   TEXT,
          target       TEXT NOT NULL DEFAULT '',
          result       TEXT NOT NULL DEFAULT 'ok',
          ip           TEXT,
          details_json TEXT NOT NULL DEFAULT '{}'
        );
        CREATE INDEX IF NOT EXISTS idx_audit_at ON audit_log(at DESC);
        CREATE INDEX IF NOT EXISTS idx_audit_project ON audit_log(project_id, at DESC);
        CREATE INDEX IF NOT EXISTS idx_audit_actor ON audit_log(actor_id, at DESC);
        CREATE INDEX IF NOT EXISTS idx_audit_action ON audit_log(action, at DESC);
        """;

    public const string Sql = "PRAGMA journal_mode = WAL;\nPRAGMA synchronous = NORMAL;\n\n" + Ddl;

    public static readonly string[] RequiredIndexes =
    {
        "idx_audit_at", "idx_audit_project", "idx_audit_actor", "idx_audit_action"
    };
}
