namespace OcEditor.Server;

/// <summary>
/// 进程级有序行锁：按资源键字典序获取，覆盖“权限检查 → 业务写入”临界区，避免 actor/target 并发漂移与死锁。
/// 跨进程一致性由 SQLite BEGIN IMMEDIATE 写锁兜底。
/// </summary>
internal static class RowLockManager
{
    private sealed class Node
    {
        public readonly object Gate = new();
        public int RefCount;
    }

    private static readonly object RegistryGate = new();
    private static readonly Dictionary<string, Node> Nodes = new(StringComparer.Ordinal);

    public static IDisposable Acquire(params string?[] keys)
    {
        var ordered = keys
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Select(key => key!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
        if (ordered.Length == 0) return new Releaser(new List<Node>());

        var acquired = new List<Node>(ordered.Length);
        foreach (var key in ordered)
        {
            Node node;
            lock (RegistryGate)
            {
                if (!Nodes.TryGetValue(key, out node!))
                {
                    node = new Node();
                    Nodes[key] = node;
                }
                node.RefCount++;
            }
            Monitor.Enter(node.Gate);
            acquired.Add(node);
        }
        return new Releaser(acquired);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly List<Node> _nodes;
        private bool _disposed;

        public Releaser(List<Node> nodes)
        {
            _nodes = nodes;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            for (var index = _nodes.Count - 1; index >= 0; index--)
            {
                Monitor.Exit(_nodes[index].Gate);
            }
            lock (RegistryGate)
            {
                // 引用计数只用于说明生命周期；节点数量有限，保留对象避免竞态即可
                foreach (var node in _nodes) node.RefCount = Math.Max(0, node.RefCount - 1);
            }
        }
    }
}
