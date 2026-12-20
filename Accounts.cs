using System.Security.Cryptography;
using System.Text;

namespace OcEditor.Server;

/// <summary>账号行：密码只保存派生值与每用户随机盐，不可逆。</summary>
internal sealed record AccountUser(
    string Id,
    string Name,
    string DisplayName,
    string Role,
    byte[]? PasswordHash,
    byte[]? PasswordSalt,
    string PasswordAlgo,
    string? DisabledAt)
{
    public bool Disabled => !string.IsNullOrEmpty(DisabledAt);
}

/// <summary>登录成功后返回给会话的凭据信息。</summary>
internal sealed record AccountSession(
    string TokenId,
    string Token,
    string UserId,
    string UserName,
    string DisplayName,
    string Role,
    string ExpiresAt,
    string? DeviceId = null);

/// <summary>
/// 账号与会话。
///
/// 口令策略：
/// - 用户密码：PBKDF2-HMAC-SHA256 + 每用户 16 字节随机盐，210k 迭代，库里只存派生值；
/// - 连接证明：客户端用服务端下发的「每条连接独立盐」再派生一次，密码/派生值本身不上线路；
/// - API 密钥与会话令牌：格式 ocp_&lt;tokenId&gt;_&lt;secret&gt;，库里只存 SHA-256(secret)，
///   比较用常量时间；会话有有效期且可吊销。
/// </summary>
internal sealed class Accounts
{
    public const int PasswordIterations = 210000;
    public const int ProofIterations = 120000;
    public const int SaltBytes = 16;
    public const int TokenHashBytes = 32;
    public static readonly TimeSpan SessionTtl = TimeSpan.FromDays(7);
    public static readonly TimeSpan ApiKeyTtl = TimeSpan.FromDays(90);

    private readonly Database _db;

    public Accounts(Database db)
    {
        _db = db;
    }

    // ------------------------------------------------------------- 用户

    public int UserCount()
    {
        var value = _db.Scalar("SELECT COUNT(*) FROM users;");
        return value is null or DBNull ? 0 : Convert.ToInt32(value);
    }

    public AccountUser? FindByName(string name)
    {
        var rows = _db.Query(
            "SELECT id, name, display_name, role, password_hash, password_salt, password_algo, disabled_at FROM users WHERE name = $name;",
            ("$name", name.Trim().ToLowerInvariant()));
        return rows.Count == 0 ? null : MapUser(rows[0]);
    }

    public AccountUser? FindById(string id)
    {
        var rows = _db.Query(
            "SELECT id, name, display_name, role, password_hash, password_salt, password_algo, disabled_at FROM users WHERE id = $id;",
            ("$id", id));
        return rows.Count == 0 ? null : MapUser(rows[0]);
    }

    public List<AccountUser> List()
    {
        var rows = _db.Query(
            "SELECT id, name, display_name, role, password_hash, password_salt, password_algo, disabled_at FROM users ORDER BY created_at;");
        return rows.Select(MapUser).ToList();
    }

    /// <summary>管理端用户列表原始行（含创建/更新时间与是否已设密码，不返回密码与盐）。</summary>
    public List<Dictionary<string, object?>> ListUserRows()
    {
        return _db.Query(
            """
            SELECT id, name, display_name, role, created_at, updated_at, disabled_at,
                   (password_hash IS NOT NULL) AS password_set
            FROM users ORDER BY created_at;
            """);
    }

    public Dictionary<string, object?>? GetUserRow(string userId)
    {
        var rows = _db.Query(
            """
            SELECT id, name, display_name, role, created_at, updated_at, disabled_at,
                   (password_hash IS NOT NULL) AS password_set
            FROM users WHERE id = $id;
            """,
            ("$id", userId));
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>创建用户；密码为空表示免密（只能用 API 密钥或会话登录）。</summary>
    public AccountUser CreateUser(string name, string? password, string role = "member", string? displayName = null)
    {
        var normalized = NormalizeName(name);
        if (FindByName(normalized) is not null) throw new InvalidOperationException($"用户 {normalized} 已存在");
        var (hash, salt) = password is { Length: > 0 }
            ? DerivePassword(password)
            : (null, null);
        var id = Ids.New("usr");
        var now = Ids.NowIso();
        _db.Execute(
            """
            INSERT INTO users (id, name, display_name, role, password_hash, password_salt, password_algo, created_at, updated_at)
            VALUES ($id, $name, $display, $role, $hash, $salt, 'pbkdf2-sha256-210k', $now, $now);
            """,
            ("$id", id),
            ("$name", normalized),
            ("$display", string.IsNullOrWhiteSpace(displayName) ? normalized : displayName!.Trim()),
            ("$role", role),
            ("$hash", hash),
            ("$salt", salt),
            ("$now", now));
        return FindById(id)!;
    }

    public void SetPassword(string userId, string password)
    {
        var (hash, salt) = DerivePassword(password);
        _db.Execute(
            "UPDATE users SET password_hash = $hash, password_salt = $salt, updated_at = $now WHERE id = $id;",
            ("$hash", hash),
            ("$salt", salt),
            ("$now", Ids.NowIso()),
            ("$id", userId));
    }

    /// <summary>编辑用户：只更新传入的字段；disabled=true 写禁用时间，false 清空。</summary>
    public AccountUser? UpdateUser(string userId, string? displayName, string? role, bool? disabled)
    {
        var sets = new List<string>();
        var parameters = new List<(string Name, object? Value)> { ("$id", userId), ("$now", Ids.NowIso()) };
        if (displayName is not null)
        {
            sets.Add("display_name = $display");
            parameters.Add(("$display", displayName.Trim()));
        }
        if (role is not null)
        {
            sets.Add("role = $role");
            parameters.Add(("$role", role));
        }
        if (disabled is bool flag)
        {
            if (flag)
            {
                sets.Add("disabled_at = $now");
            }
            else
            {
                sets.Add("disabled_at = NULL");
            }
        }
        sets.Add("updated_at = $now");
        _db.Execute($"UPDATE users SET {string.Join(", ", sets)} WHERE id = $id;", parameters.ToArray());
        return FindById(userId);
    }

    public void DeleteUser(string userId)
    {
        _db.Execute("DELETE FROM users WHERE id = $id;", ("$id", userId));
    }

    /// <summary>把密码派生值转成十六进制串，供连接证明做二次派生。</summary>
    public static string PasswordDigestHex(AccountUser user)
    {
        if (user.PasswordHash is null || user.PasswordHash.Length == 0) return string.Empty;
        return Convert.ToHexString(user.PasswordHash).ToLowerInvariant();
    }

    /// <summary>服务端按同一参数重算连接证明，与客户端提交值常量时间比较。</summary>
    public static string ExpectedProof(AccountUser user, byte[] salt, int iterations)
    {
        var digest = PasswordDigestHex(user);
        if (digest.Length == 0) return string.Empty;
        var derived = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(digest),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            TokenHashBytes);
        return Convert.ToHexString(derived).ToLowerInvariant();
    }

    public static string DerivePasswordHex(string password, byte[] salt, int iterations = PasswordIterations)
    {
        var derived = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            TokenHashBytes);
        return Convert.ToHexString(derived).ToLowerInvariant();
    }

    private static (byte[] Hash, byte[] Salt) DerivePassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var derived = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            PasswordIterations,
            HashAlgorithmName.SHA256,
            TokenHashBytes);
        return (derived, salt);
    }

    // ------------------------------------------------------------- 会话 / 密钥

    /// <summary>签发短期会话令牌；返回明文只此一次，库里存的是摘要。</summary>
    public AccountSession IssueSession(
        AccountUser user,
        string tokenId,
        string deviceId,
        string deviceName,
        string platform,
        string clientName,
        string clientVersion,
        TimeSpan? ttl = null)
    {
        var token = IssueToken(user, "session", label: deviceName, ttl ?? SessionTtl, tokenId, deviceId);
        UpsertDevice(deviceId, user.Id, deviceName, platform, clientName, clientVersion);
        return token;
    }

    /// <summary>为用户签发 API 密钥（PAT），供无人值守客户端使用。</summary>
    public AccountSession IssueApiKey(AccountUser user, string label, TimeSpan? ttl = null)
        => IssueToken(user, "pat", label, ttl ?? ApiKeyTtl, Ids.New("tok"), null);

    private AccountSession IssueToken(AccountUser user, string kind, string label, TimeSpan ttl, string tokenId, string? deviceId)
    {
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(TokenHashBytes)).ToLowerInvariant();
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var now = Ids.NowIso();
        var expiresAt = DateTimeOffset.UtcNow.Add(ttl)
            .UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var finalDeviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;
        _db.Execute(
            """
            INSERT INTO tokens (id, user_id, kind, token_hash, salt, label, device_id, created_at, expires_at)
            VALUES ($id, $user, $kind, $hash, $salt, $label, $device, $now, $expires);
            """,
            ("$id", tokenId),
            ("$user", user.Id),
            ("$kind", kind),
            ("$hash", HashSecret(secret)),
            ("$salt", salt),
            ("$label", label),
            ("$device", finalDeviceId),
            ("$now", now),
            ("$expires", expiresAt));
        return new AccountSession(tokenId, $"ocp_{tokenId}_{secret}", user.Id, user.Name, user.DisplayName, user.Role, expiresAt, finalDeviceId);
    }

    /// <summary>校验会话令牌或 API 密钥；过期、吊销、用户停用都返回 null。</summary>
    public AccountSession? ValidateToken(string text)
    {
        if (!TrySplitToken(text, out var tokenId, out var secret)) return null;
        var rows = _db.Query(
            "SELECT id, user_id, kind, token_hash, device_id, expires_at, revoked_at FROM tokens WHERE id = $id;",
            ("$id", tokenId));
        if (rows.Count == 0) return null;
        var row = rows[0];
        var hash = row["token_hash"] as byte[];
        if (hash is null || !ConstantTimeEquals(Convert.ToHexString(hash).ToLowerInvariant(), HashSecretHex(secret)))
            return null;
        if (row["revoked_at"] is not null) return null;
        if (row["expires_at"] is string expires && DateTimeOffset.TryParse(expires, out var when) && when < DateTimeOffset.UtcNow)
            return null;
        var deviceId = row["device_id"] as string;
        if (!string.IsNullOrEmpty(deviceId))
        {
            var revoked = _db.Scalar("SELECT revoked_at FROM devices WHERE id = $id;", ("$id", deviceId));
            if (revoked is not null and not DBNull) return null;
        }
        var user = FindById(row["user_id"] as string ?? string.Empty);
        if (user is null || user.Disabled) return null;
        _db.Execute("UPDATE tokens SET last_used_at = $now WHERE id = $id;", ("$now", Ids.NowIso()), ("$id", tokenId));
        return new AccountSession(
            tokenId,
            text,
            user.Id,
            user.Name,
            user.DisplayName,
            user.Role,
            row["expires_at"] as string ?? string.Empty,
            deviceId);
    }

    public void RevokeToken(string tokenId)
    {
        _db.Execute(
            "UPDATE tokens SET revoked_at = $now WHERE id = $id AND revoked_at IS NULL;",
            ("$now", Ids.NowIso()),
            ("$id", tokenId));
    }

    /// <summary>吊销用户全部未吊销令牌（禁用、改角色、重置密码、删除用户时使用）。</summary>
    public void RevokeUserTokens(string userId)
    {
        _db.Execute(
            "UPDATE tokens SET revoked_at = $now WHERE user_id = $user AND revoked_at IS NULL;",
            ("$now", Ids.NowIso()),
            ("$user", userId));
    }

    /// <summary>会话/PAT 列表（排除邀请码），按创建时间倒序取最近 200 条。</summary>
    public List<Dictionary<string, object?>> ListTokens()
    {
        return _db.Query(
            """
            SELECT t.id AS id, t.user_id AS userId, u.name AS userName, t.kind AS kind, t.label AS label,
                   t.device_id AS deviceId, t.created_at AS createdAt, t.last_used_at AS lastUsedAt,
                   t.expires_at AS expiresAt, t.revoked_at AS revokedAt
            FROM tokens t JOIN users u ON u.id = t.user_id
            WHERE t.kind != 'invite'
            ORDER BY t.created_at DESC LIMIT 200;
            """);
    }

    public Dictionary<string, object?>? GetToken(string tokenId)
    {
        var rows = _db.Query(
            "SELECT id, kind, revoked_at FROM tokens WHERE id = $id;", ("$id", tokenId));
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>设备列表，按最近使用倒序取最近 200 条。</summary>
    public List<Dictionary<string, object?>> ListDevices()
    {
        return _db.Query(
            """
            SELECT d.id AS id, d.user_id AS userId, u.name AS userName, d.name AS name, d.platform AS platform,
                   d.client_name AS clientName, d.client_ver AS clientVersion,
                   d.first_seen AS createdAt, d.last_seen AS lastUsedAt, d.revoked_at AS revokedAt
            FROM devices d JOIN users u ON u.id = d.user_id
            ORDER BY d.last_seen DESC LIMIT 200;
            """);
    }

    /// <summary>吊销设备：同时吊销关联该设备的全部令牌。设备不存在返回 false。</summary>
    public bool RevokeDevice(string deviceId)
    {
        var exists = _db.Scalar("SELECT COUNT(*) FROM devices WHERE id = $id;", ("$id", deviceId));
        if (exists is not long count || count == 0) return false;
        var now = Ids.NowIso();
        _db.Transaction(() =>
        {
            _db.Execute(
                "UPDATE devices SET revoked_at = $now WHERE id = $id AND revoked_at IS NULL;",
                ("$now", now),
                ("$id", deviceId));
            _db.Execute(
                "UPDATE tokens SET revoked_at = $now WHERE device_id = $id AND revoked_at IS NULL;",
                ("$now", now),
                ("$id", deviceId));
        });
        return true;
    }

    public static bool TrySplitToken(string text, out string tokenId, out string secret)
    {
        tokenId = string.Empty;
        secret = string.Empty;
        if (string.IsNullOrEmpty(text) || !text.StartsWith("ocp_", StringComparison.Ordinal)) return false;
        var rest = text[4..];
        var split = rest.LastIndexOf('_');
        if (split <= 0 || split >= rest.Length - 1) return false;
        tokenId = rest[..split];
        secret = rest[(split + 1)..];
        return tokenId.Length > 0 && secret.Length >= 16;
    }

    private static byte[] HashSecret(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));

    private static string HashSecretHex(string secret) => Convert.ToHexString(HashSecret(secret)).ToLowerInvariant();

    private void UpsertDevice(string deviceId, string userId, string name, string platform, string clientName, string clientVersion)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        var now = Ids.NowIso();
        _db.Execute(
            """
            INSERT INTO devices (id, user_id, name, platform, client_name, client_ver, first_seen, last_seen)
            VALUES ($id, $user, $name, $platform, $client, $ver, $now, $now)
            ON CONFLICT(id) DO UPDATE SET
              last_seen = excluded.last_seen,
              name = excluded.name,
              platform = excluded.platform,
              client_name = excluded.client_name,
              client_ver = excluded.client_ver;
            """,
            ("$id", deviceId),
            ("$user", userId),
            ("$name", name),
            ("$platform", platform),
            ("$client", clientName),
            ("$ver", clientVersion),
            ("$now", now));
    }

    public static string NormalizeName(string name) => name.Trim().ToLowerInvariant();

    // ------------------------------------------------------------- 首启引导码

    private const string BootstrapHashKey = "bootstrap.code_hash";
    private const string BootstrapExpiryKey = "bootstrap.expires_at";

    /// <summary>生成一次性引导码（只打印给运维），库里只存摘要与过期时间。</summary>
    public string CreateBootstrapCode(TimeSpan ttl)
    {
        var code = $"ocb_{Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()}";
        var expiresAt = DateTimeOffset.UtcNow.Add(ttl)
            .UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        SetMeta(BootstrapHashKey, HashSecretHex(code));
        SetMeta(BootstrapExpiryKey, expiresAt);
        return code;
    }

    /// <summary>消费引导码：过期或已用（库里已删）都返回 false。</summary>
    public bool TryConsumeBootstrapCode(string code)
    {
        var stored = GetMeta(BootstrapHashKey);
        var expires = GetMeta(BootstrapExpiryKey);
        if (string.IsNullOrEmpty(stored) || string.IsNullOrEmpty(expires)) return false;
        if (!DateTimeOffset.TryParse(expires, out var when) || when < DateTimeOffset.UtcNow) return false;
        if (!ConstantTimeEquals(HashSecretHex(code.Trim()), stored)) return false;
        SetMeta(BootstrapHashKey, string.Empty);
        SetMeta(BootstrapExpiryKey, string.Empty);
        return true;
    }

    private string? GetMeta(string key)
    {
        var value = _db.Scalar("SELECT value FROM meta WHERE key = $key;", ("$key", key));
        return value as string;
    }

    private void SetMeta(string key, string value)
    {
        _db.Execute(
            "INSERT INTO meta (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value;",
            ("$key", key),
            ("$value", value));
    }

    // ------------------------------------------------------------- 邀请码

    /// <summary>签发一次性邀请码；角色写在 label 里，兑换时读取。</summary>
    public AccountSession IssueInvite(string role, TimeSpan? ttl = null)
    {
        var tokenId = Ids.New("inv");
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(TokenHashBytes)).ToLowerInvariant();
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var now = Ids.NowIso();
        var expiresAt = DateTimeOffset.UtcNow.Add(ttl ?? TimeSpan.FromDays(7))
            .UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        _db.Execute(
            """
            INSERT INTO tokens (id, user_id, kind, token_hash, salt, label, created_at, expires_at)
            VALUES ($id, NULL, 'invite', $hash, $salt, $label, $now, $expires);
            """,
            ("$id", tokenId),
            ("$hash", HashSecret(secret)),
            ("$salt", salt),
            ("$label", role),
            ("$now", now),
            ("$expires", expiresAt));
        return new AccountSession(tokenId, $"oci_{tokenId}_{secret}", string.Empty, string.Empty, string.Empty, role, expiresAt);
    }

    /// <summary>兑换邀请码：成功即吊销，返回邀请里携带的角色。</summary>
    public string? RedeemInvite(string inviteCode)
    {
        var rows = _db.Query(
            "SELECT id, label, expires_at, revoked_at FROM tokens WHERE kind = 'invite' AND id = $id;",
            ("$id", ParseInviteId(inviteCode) ?? string.Empty));
        if (rows.Count == 0) return null;
        var row = rows[0];
        if (row["revoked_at"] is not null) return null;
        if (row["expires_at"] is string expires &&
            DateTimeOffset.TryParse(expires, out var when) &&
            when < DateTimeOffset.UtcNow)
            return null;
        RevokeToken(row["id"] as string ?? string.Empty);
        return row["label"] as string ?? "member";
    }

    public static string? ParseInviteId(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.StartsWith("oci_", StringComparison.Ordinal)) return null;
        var rest = text[4..];
        var split = rest.LastIndexOf('_');
        return split > 0 ? rest[..split] : null;
    }

    /// <summary>邀请码列表，按创建时间倒序取最近 200 条；label 即角色 key。</summary>
    public List<Dictionary<string, object?>> ListInvites()
    {
        return _db.Query(
            """
            SELECT id AS id, label AS role, created_at AS createdAt, expires_at AS expiresAt, revoked_at AS revokedAt
            FROM tokens WHERE kind = 'invite'
            ORDER BY created_at DESC LIMIT 200;
            """);
    }

    /// <summary>撤销邀请码；id 不存在或不是邀请码返回 false。</summary>
    public bool RevokeInvite(string id)
    {
        var rows = _db.Query("SELECT kind FROM tokens WHERE id = $id;", ("$id", id));
        if (rows.Count == 0 || (rows[0]["kind"] as string) != "invite") return false;
        RevokeToken(id);
        return true;
    }

    /// <summary>设置或清除密码：传 null/空表示该账号只能用邀请码、密钥或设备令牌入场。</summary>
    public void ClearPassword(string userId)
    {
        _db.Execute(
            "UPDATE users SET password_hash = NULL, password_salt = NULL, updated_at = $now WHERE id = $id;",
            ("$now", Ids.NowIso()),
            ("$id", userId));
    }

    private static bool ConstantTimeEquals(string left, string right)
    {
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static AccountUser MapUser(Dictionary<string, object?> row) => new(
        row["id"] as string ?? string.Empty,
        row["name"] as string ?? string.Empty,
        row["display_name"] as string ?? string.Empty,
        row["role"] as string ?? "member",
        row["password_hash"] as byte[],
        row["password_salt"] as byte[],
        row["password_algo"] as string ?? "pbkdf2-sha256-210k",
        row["disabled_at"] as string);
}
