using System.Runtime.CompilerServices;
using SonnetDB.Configuration;
using SonnetDB.Engine;

namespace SonnetDB.Hosting;

/// <summary>单个数据库实例、单个写入类别的当前预留和累计准入拒绝次数。</summary>
internal readonly record struct ReceiptLaneSnapshot(int ActiveRequests, long ActiveBytes, long Rejected, int RequestLimit, long ByteLimit);

/// <summary>逐项回执写入在读取请求体之前按数据库实例和写入类别同时预留请求数和字节数。</summary>
internal sealed class ReceiptAdmission
{
    private readonly Lane _realtime;
    private readonly Lane _backfill;
    private readonly TimeProvider _clock;
    private readonly ConditionalWeakTable<Tsdb, PointBudget> _budgets = new();
    internal int BackfillRate { get; }

    internal ReceiptAdmission(ServerOptions options, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxBackfillReceiptPointsPerSecondPerDatabase);
        BackfillRate = options.MaxBackfillReceiptPointsPerSecondPerDatabase;
        _clock = clock ?? TimeProvider.System;
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxRealtimeReceiptRequestsPerDatabase);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxBackfillReceiptRequestsPerDatabase);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxRealtimeReceiptBytesPerDatabase);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxBackfillReceiptBytesPerDatabase);
        _realtime = new Lane(options.MaxRealtimeReceiptRequestsPerDatabase, options.MaxRealtimeReceiptBytesPerDatabase);
        _backfill = new Lane(options.MaxBackfillReceiptRequestsPerDatabase, options.MaxBackfillReceiptBytesPerDatabase);
    }

    /// <summary>兼容不提供长度的调用。两个限制都关闭时保留无需释放租约的语义。</summary>
    internal bool TryEnter(Tsdb db, bool backfill, out IDisposable? lease)
    {
        ArgumentNullException.ThrowIfNull(db);
        var lane = backfill ? _backfill : _realtime;
        lease = null;
        return lane.Unlimited || lane.TryEnter(db, MeasurementReceipt.MaxBytes, out lease);
    }

    /// <summary>HTTP 写入始终统计在途预留，未知长度按单批上限预留。满额直接拒绝，不排队。</summary>
    internal bool TryEnter(Tsdb db, bool backfill, long? contentLength, out IDisposable? lease)
    {
        ArgumentNullException.ThrowIfNull(db);
        long bytes = contentLength ?? MeasurementReceipt.MaxBytes;
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        return (backfill ? _backfill : _realtime).TryEnter(db, bytes, out lease);
    }

    internal ReceiptLaneSnapshot Snapshot(Tsdb db, bool backfill)
        => (backfill ? _backfill : _realtime).Snapshot(db);

    private sealed class PointBudget(int rate, long timestamp)
    {
        internal double Remaining = rate;
        internal long Last = timestamp;
        internal long Rejected;
    }

    internal long BackfillRateRejections(Tsdb db)
        => _budgets.TryGetValue(db, out var budget) ? Interlocked.Read(ref budget.Rejected) : 0;

    // 仅新 ID 在发布写意图前消耗一次。累计最多一秒，避免空闲后无限突发。
    internal bool TryChargeBackfill(Tsdb db, int points)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(points);
        if (BackfillRate == 0)
            return true;
        var budget = _budgets.GetValue(db, _ => new PointBudget(BackfillRate, _clock.GetTimestamp()));
        lock (budget)
        {
            long now = _clock.GetTimestamp();
            double elapsed = _clock.GetElapsedTime(budget.Last, now).TotalSeconds;
            if (elapsed > 0)
            {
                budget.Last = now;
                budget.Remaining = Math.Min(BackfillRate, budget.Remaining + elapsed * BackfillRate);
            }
            if (budget.Remaining < points)
            {
                Interlocked.Increment(ref budget.Rejected);
                return false;
            }
            budget.Remaining -= points;
            return true;
        }
    }

    private sealed class Lane(int requestLimit, long byteLimit)
    {
        // 拒绝数在空闲时仍保留，已卸载的数据库不由计数器或租约持有。
        private readonly ConditionalWeakTable<Tsdb, Counters> _instances = new();
        internal bool Unlimited => requestLimit == 0 && byteLimit == 0;

        internal bool TryEnter(Tsdb db, long bytes, out IDisposable? lease)
        {
            var counters = _instances.GetValue(db, static _ => new Counters());
            lock (counters)
            {
                if (counters.Requests >= (requestLimit == 0 ? int.MaxValue : requestLimit)
                    || bytes > (byteLimit == 0 ? long.MaxValue : byteLimit) - counters.Bytes)
                {
                    if (counters.Rejected < long.MaxValue)
                        counters.Rejected++;
                    lease = null;
                    return false;
                }
                lease = new Lease(counters, bytes);
                counters.Requests++;
                counters.Bytes += bytes;
                return true;
            }
        }

        internal ReceiptLaneSnapshot Snapshot(Tsdb db)
        {
            if (!_instances.TryGetValue(db, out var counters))
                return new(0, 0, 0, requestLimit, byteLimit);
            lock (counters)
                return new(counters.Requests, counters.Bytes, counters.Rejected, requestLimit, byteLimit);
        }
    }

    private sealed class Counters
    {
        internal int Requests;
        internal long Bytes;
        internal long Rejected;
    }

    private sealed class Lease(Counters counters, long bytes) : IDisposable
    {
        private bool _released;

        /// <inheritdoc />
        public void Dispose()
        {
            lock (counters)
            {
                if (_released)
                    return;
                _released = true;
                counters.Requests--;
                counters.Bytes -= bytes;
            }
        }
    }
}
