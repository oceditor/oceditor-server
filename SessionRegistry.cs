namespace OcEditor.Server;

/// <summary>
/// 在线会话注册表：记录每条已认证连接对应的用户、令牌与设备，
/// 用于吊销令牌/设备、禁用/删除用户、改角色、重置密码后把在线连接踢下线。
/// 踢人通过 Task.Run 投递，避免占用数据库锁或当前请求线程；会话发送统一经 Session 的发送互斥。
/// </summary>
internal sealed class SessionRegistry
{
    private sealed record Entry(string ConnectionId, Session Session, string UserId, string TokenId, string? DeviceId);

    private readonly object _gate = new();
    private readonly List<Entry> _entries = new();

    /// <summary>连接建立时注册（尚未登录时 UserId/TokenId 为空）。</summary>
    public string Register(Session session)
    {
        var connectionId = Ids.New("conn");
        lock (_gate)
        {
            _entries.Add(new Entry(connectionId, session, string.Empty, string.Empty, null));
        }
        return connectionId;
    }

    /// <summary>登录成功后把账号凭据绑定到连接。</summary>
    public void Bind(string connectionId, AccountSession account)
    {
        lock (_gate)
        {
            var index = _entries.FindIndex(item => item.ConnectionId == connectionId);
            if (index < 0) return;
            _entries[index] = new Entry(connectionId, _entries[index].Session, account.UserId, account.TokenId, account.DeviceId);
        }
    }

    public void Unregister(string connectionId)
    {
        lock (_gate)
        {
            _entries.RemoveAll(item => item.ConnectionId == connectionId);
        }
    }

    public void KickToken(string tokenId, string reason)
    {
        if (string.IsNullOrEmpty(tokenId)) return;
        KickWhere(item => item.TokenId == tokenId, reason);
    }

    public void KickUser(string userId, string? exceptTokenId, string reason)
    {
        if (string.IsNullOrEmpty(userId)) return;
        KickWhere(item => item.UserId == userId && (exceptTokenId is null || item.TokenId != exceptTokenId), reason);
    }

    public void KickDevice(string deviceId, string reason)
    {
        if (string.IsNullOrEmpty(deviceId)) return;
        KickWhere(item => item.DeviceId == deviceId, reason);
    }

    private void KickWhere(Func<Entry, bool> predicate, string reason)
    {
        List<Session> targets;
        lock (_gate)
        {
            targets = _entries.Where(predicate).Select(item => item.Session).Distinct().ToList();
        }
        foreach (var session in targets)
        {
            var target = session;
            _ = Task.Run(async () =>
            {
                try
                {
                    await target.KickAsync(4401, reason, "session_expired");
                }
                catch
                {
                    // 连接已断开时忽略
                }
            });
        }
    }
}
