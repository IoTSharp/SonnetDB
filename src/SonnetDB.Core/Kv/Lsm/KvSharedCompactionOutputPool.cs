namespace SonnetDB.Kv.Lsm;

/// <summary>同一组 KV 选项中的后台合并共用临时输出额度。每个引擎最多排队一次，不占用调度线程。</summary>
internal sealed class KvSharedCompactionOutputPool
{
    private readonly object _sync = new();
    private readonly LinkedList<Request> _waiting = new();
    private long _reserved;

    internal KvSharedCompactionOutputPool(long capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        Capacity = capacity;
    }

    internal long Capacity { get; }
    internal long ReservedBytes { get { lock (_sync) return _reserved; } }
    internal int Waiters { get { lock (_sync) return _waiting.Count; } }

    /// <summary>先一次性预留本次作业可使用的最大字节，防止多个作业各持部分额度互相等待。</summary>
    internal sealed class Request
    {
        private readonly KvSharedCompactionOutputPool _pool;
        private readonly Action _reschedule;
        private readonly LinkedListNode<Request> _node;
        private bool _active;
        private bool _closed;
        private long _deferrals;

        internal Request(KvSharedCompactionOutputPool pool, long jobLimit, Action reschedule)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(jobLimit);
            _pool = pool;
            _reschedule = reschedule;
            _node = new LinkedListNode<Request>(this);
            Bytes = jobLimit == 0 ? pool.Capacity : Math.Min(pool.Capacity, jobLimit);
        }

        internal long Bytes { get; }
        internal long Deferrals => Interlocked.Read(ref _deferrals);

        internal bool TryReserve()
        {
            Action? wake;
            lock (_pool._sync)
            {
                if (_closed)
                    return false;
                if (_active)
                    throw new InvalidOperationException("同一引擎不能重复预留后台合并额度。");
                if ((_pool._waiting.First is { } first && first != _node) || Bytes > _pool.Capacity - _pool._reserved)
                {
                    if (_node.List is null)
                    {
                        _pool._waiting.AddLast(_node);
                        Interlocked.Increment(ref _deferrals);
                    }
                    return false;
                }
                if (_node.List is not null)
                    _pool._waiting.Remove(_node);
                _pool._reserved += Bytes;
                _active = true;
                wake = NextLocked();
            }
            wake?.Invoke();
            return true;
        }

        // Finish 在合并门内调用。Close 可由关闭线程并发调用，只撤回等待；写入仍在进行时必须保留额度。
        internal void Finish() => Release(close: false);
        internal void Close() => Release(close: true);

        private void Release(bool close)
        {
            Action? wake;
            lock (_pool._sync)
            {
                _closed |= close;
                if (_node.List is not null)
                    _pool._waiting.Remove(_node);
                else if (_active && !close)
                {
                    _pool._reserved -= Bytes;
                    _active = false;
                }
                else
                    return;
                wake = NextLocked();
            }
            wake?.Invoke();
        }

        // 仅通知可运行的队首。它真正取到额度或撤回时再通知下一项，避免唤醒全部等待者。
        private Action? NextLocked()
            => _pool._waiting.First?.Value is { } next && next.Bytes <= _pool.Capacity - _pool._reserved
                ? next._reschedule : null;
    }
}
