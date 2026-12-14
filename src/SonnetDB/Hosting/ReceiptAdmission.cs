using SonnetDB.Configuration;
using SonnetDB.Engine;

namespace SonnetDB.Hosting;

/// <summary>逐项回执写入在读取请求体之前按数据库实例和写入类别取得并发许可。</summary>
internal sealed class ReceiptAdmission
{
    private readonly int _realtime;
    private readonly int _backfill;
    private readonly Dictionary<(Tsdb Database, bool Backfill), int> _active = [];

    internal ReceiptAdmission(ServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxRealtimeReceiptRequestsPerDatabase);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxBackfillReceiptRequestsPerDatabase);
        _realtime = options.MaxRealtimeReceiptRequestsPerDatabase;
        _backfill = options.MaxBackfillReceiptRequestsPerDatabase;
    }

    /// <summary>满额时返回 false，不排队。关闭限制时返回 true 且无需释放租约。</summary>
    internal bool TryEnter(Tsdb db, bool backfill, out IDisposable? lease)
    {
        ArgumentNullException.ThrowIfNull(db);
        lease = null;
        int limit = backfill ? _backfill : _realtime;
        if (limit == 0)
            return true;

        var key = (db, backfill);
        lock (_active)
        {
            _active.TryGetValue(key, out int count);
            if (count >= limit)
                return false;
            lease = new Lease(this, key);
            _active[key] = count + 1;
            return true;
        }
    }

    private sealed class Lease(ReceiptAdmission owner, (Tsdb Database, bool Backfill) key) : IDisposable
    {
        private bool _released;

        /// <inheritdoc />
        public void Dispose()
        {
            lock (owner._active)
            {
                if (_released)
                    return;
                _released = true;
                int remaining = owner._active[key] - 1;
                if (remaining == 0)
                    owner._active.Remove(key);
                else
                    owner._active[key] = remaining;
            }
        }
    }
}
