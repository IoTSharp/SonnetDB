using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using SonnetDB.Configuration;

namespace SonnetDB.Hosting;

/// <summary>
/// 对 SQL HTTP 请求执行数据库级、有界、异步并发准入。
/// </summary>
internal sealed partial class SqlHttpRequestAdmission : IDisposable
{
    internal const int RetryAfterSeconds = 1;

    internal int? MaxUpdateLockWaitersPerDatabase { get; }

    private readonly PartitionedRateLimiter<string> _limiter;
    private readonly TimeSpan _queueTimeout;
    private readonly long _queueByteLimit;
    private readonly int _globalQueueLimit;
    private readonly long _globalQueueByteLimit;
    private int _globalQueuedCount;
    private long _globalQueuedBytes;
    private readonly Dictionary<string, long> _queuedBytes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Meter AdmissionMeter = new("SonnetDB.Server", "1.0.0");
    private static readonly Counter<long> Outcomes = AdmissionMeter.CreateCounter<long>(
        "sonnetdb.sql.admission.outcomes", description: "SQL admission outcomes before execution.");
    private static readonly Histogram<double> WaitDuration = AdmissionMeter.CreateHistogram<double>(
        "sonnetdb.sql.admission.wait.duration", unit: "ms", description: "SQL admission wait including rejection, timeout and cancellation.");

    public SqlHttpRequestAdmission(IOptions<ServerOptions> serverOptions)
    {
        var options = serverOptions.Value.SqlHttpAdmission;
        int permitLimit = options.PermitLimit;
        MaxUpdateLockWaitersPerDatabase = options.GetUpdateLockWaiterLimit();
        int queueLimit = options.QueueLimit;
        _queueByteLimit = options.QueueByteLimit;
        ArgumentOutOfRangeException.ThrowIfNegative(_queueByteLimit);
        _globalQueueLimit = options.GlobalQueueLimit;
        _globalQueueByteLimit = options.GlobalQueueByteLimit;
        ArgumentOutOfRangeException.ThrowIfNegative(_globalQueueLimit);
        ArgumentOutOfRangeException.ThrowIfNegative(_globalQueueByteLimit);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.QueueTimeoutMilliseconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.QueueTimeoutMilliseconds, 300_000);
        _queueTimeout = TimeSpan.FromMilliseconds(options.QueueTimeoutMilliseconds);
        ArgumentOutOfRangeException.ThrowIfNegative(options.DrainTimeoutMilliseconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.DrainTimeoutMilliseconds, 300_000);
        if (options.DrainTimeoutMilliseconds > 0)
            _drain = new DrainState(TimeSpan.FromMilliseconds(options.DrainTimeoutMilliseconds));

        _limiter = PartitionedRateLimiter.Create<string, string>(
            database => RateLimitPartition.GetConcurrencyLimiter(
                database,
                _ => new ConcurrencyLimiterOptions
                {
                    PermitLimit = permitLimit,
                    QueueLimit = queueLimit,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                }),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 异步取得指定数据库的一个请求许可。队列已满时返回未取得的 lease；等待取消时抛出
    /// <see cref="OperationCanceledException"/>，由限流器同时移除该等待项。排队超时返回未取得的 lease；
    /// 期限只覆盖准入等待，不中断已经取得许可的执行。调用方取消优先于排队超时。
    /// </summary>
    public async ValueTask<RateLimitLease> AcquireAsync(
        string database,
        CancellationToken cancellationToken,
        long? requestBytes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        long started = Stopwatch.GetTimestamp();
        string outcome = "faulted";
        long? reserved = null;
        bool tracked = false;
        using var deadline = _drain is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _drain.Token);
        deadline.CancelAfter(_queueTimeout);
        try
        {
            ArgumentOutOfRangeException.ThrowIfNegative(requestBytes.GetValueOrDefault());
            cancellationToken.ThrowIfCancellationRequested();
            if (_drain is not null)
            {
                tracked = _drain.TryEnter();
                if (!tracked)
                {
                    outcome = "rejected";
                    return UnavailableLease.Rejected;
                }
            }
            var pending = _globalQueueLimit == 0 && _globalQueueByteLimit == 0 && _queueByteLimit == 0
                ? _limiter.AcquireAsync(database, permitCount: 1, deadline.Token)
                : AcquireWithBudget(database, requestBytes, deadline.Token, out reserved);
            RateLimitLease lease = await pending.ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                lease.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (_drain is not null && lease.IsAcquired)
            {
                // 许可与关停并发到达时，在发布给执行方之前再检查一次。
                if (_drain.IsStopping)
                {
                    lease.Dispose();
                    outcome = "rejected";
                    return UnavailableLease.Rejected;
                }
                lease = new TrackedLease(lease, _drain);
                tracked = false; // 由活动租约归还计数。
            }
            outcome = lease.IsAcquired ? "acquired" : "rejected";
            return lease;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            if (_drain is { IsStopping: true })
            {
                outcome = "rejected";
                return UnavailableLease.Rejected;
            }
            outcome = "timeout";
            return UnavailableLease.TimedOut;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = "canceled";
            throw;
        }
        finally
        {
            if (reserved.HasValue)
                ReleaseQueueReservation(database, reserved.Value);
            if (tracked)
                _drain!.Leave();
            RecordOutcome(outcome, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private ValueTask<RateLimitLease> AcquireWithBudget(
        string database, long? requestBytes, CancellationToken cancellationToken, out long? reserved)
    {
        reserved = null;
        // 长度未知的流式请求和超预算请求只允许立即取得许可，不能绕过 FIFO 进入队列。
        // 在同一临界区内检查剩余额度、发起排队并记账，不持锁等待许可。
        lock (_queuedBytes)
        {
            bool limitBytes = _queueByteLimit > 0 || _globalQueueByteLimit > 0;
            long bytes = limitBytes ? requestBytes.GetValueOrDefault() : 0;
            long current = _queueByteLimit > 0 ? _queuedBytes.GetValueOrDefault(database) : 0;
            if ((_globalQueueLimit > 0 && _globalQueuedCount >= _globalQueueLimit)
                || (limitBytes && !requestBytes.HasValue)
                || (_queueByteLimit > 0 && bytes > _queueByteLimit - current)
                || (_globalQueueByteLimit > 0 && bytes > _globalQueueByteLimit - _globalQueuedBytes))
                return ValueTask.FromResult(_limiter.AttemptAcquire(database, permitCount: 1));

            var pending = _limiter.AcquireAsync(database, permitCount: 1, cancellationToken);
            if (!pending.IsCompleted)
            {
                // null 表示未排队。空正文和只启用请求数预算的等待者仍须归还名额。
                reserved = bytes;
                if (_globalQueueLimit > 0)
                    _globalQueuedCount++;
                if (_globalQueueByteLimit > 0)
                    _globalQueuedBytes += bytes;
                if (_queueByteLimit > 0 && bytes > 0)
                    _queuedBytes[database] = current + bytes;
            }
            return pending;
        }
    }

    private void ReleaseQueueReservation(string database, long requestBytes)
    {
        lock (_queuedBytes)
        {
            if (_globalQueueLimit > 0)
                _globalQueuedCount--;
            if (_globalQueueByteLimit > 0)
                _globalQueuedBytes -= requestBytes;
            if (_queueByteLimit == 0 || requestBytes == 0)
                return;
            long remaining = _queuedBytes[database] - requestBytes;
            if (remaining == 0)
                _queuedBytes.Remove(database);
            else
                _queuedBytes[database] = remaining;
        }
    }

    internal long GetQueuedBytes(string database)
    {
        lock (_queuedBytes)
            return _queuedBytes.GetValueOrDefault(database);
    }

    internal int GlobalQueuedCount
    {
        get { lock (_queuedBytes) return _globalQueuedCount; }
    }

    internal long GlobalQueuedBytes
    {
        get { lock (_queuedBytes) return _globalQueuedBytes; }
    }

    internal static bool IsQueueTimeout(RateLimitLease lease) => ReferenceEquals(lease, UnavailableLease.TimedOut);

    private static void RecordOutcome(string outcome, double elapsedMilliseconds)
    {
        // Listener callbacks are external code: telemetry must not lose an acquired lease or replace cancellation.
        try
        {
            var tag = new KeyValuePair<string, object?>("outcome", outcome);
            Outcomes.Add(1, tag);
            WaitDuration.Record(elapsedMilliseconds, tag);
        }
        catch (Exception)
        {
            // Admission and lease ownership remain authoritative if a metrics listener fails.
        }
    }

    private sealed class UnavailableLease : RateLimitLease
    {
        internal static readonly UnavailableLease TimedOut = new();
        internal static readonly UnavailableLease Rejected = new();
        public override bool IsAcquired => false;
        public override IEnumerable<string> MetadataNames => [];
        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = null;
            return false;
        }
    }

    internal RateLimiterStatistics? GetStatistics(string database)
        => _limiter.GetStatistics(database);

    public void Dispose()
    {
        _limiter.Dispose();
        _drain?.Dispose();
    }
}
