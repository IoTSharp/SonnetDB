using SonnetDB.Diagnostics;
using SonnetDB.Exceptions;

namespace SonnetDB.Kv;

/// <summary>限制同一管理器下各 keyspace 的随机读并发和请求等待，另保留一个 checkpoint 读取槽。</summary>
/// <remarks>许可只覆盖实际 I/O；CRC 与调用方消费不会占用物理读槽。</remarks>
internal sealed class KvDiskReadBudget : IDisposable
{
    internal const int DefaultMaxConcurrentReads = 8;
    internal const int DefaultMaxQueuedReads = 64;
    internal const int DefaultReadWaitTimeoutMilliseconds = 5000;
    internal const int DefaultMaintenanceReadWaitTimeoutMilliseconds = 120_000;
    private readonly SemaphoreSlim _permits;
    private readonly SemaphoreSlim _maintenancePermit = new(1, 1);
    private readonly LinkedList<WaitingRead>? _weightedQueue;
    private readonly object _lifecycleSync = new();
    private long _inFlightSstReadBytes;
    private int _activeReads;
    private int _queuedReads;
    private int _maintenanceActiveReads;
    private int _maintenanceQueuedReads;
    private int _peakConcurrentReads;
    private int _stateReferences;
    private int _keyspaceReferences;
    private bool _ownerReleased;
    private bool _semaphoreDisposed;
    private long _completedReads;
    private long _completedBytes;
    private long _canceledWaits;
    private long _rejectedReads;
    private long _timedOutWaits;

    /// <summary>为每个管理器或独立打开的 keyspace 绑定同一组读取上限。</summary>
    internal KvDiskReadBudget(KvOptions options)
        : this(options.MaxConcurrentStateReads, options.MaxQueuedStateReads,
            TimeSpan.FromMilliseconds(options.StateReadWaitTimeoutMilliseconds),
            maxInFlightSstReadBytes: options.MaxInFlightSstReadBytes)
    {
    }

    /// <summary>创建有界请求预算；维护槽不计入请求并发或字节额度。</summary>
    internal KvDiskReadBudget(int maxConcurrentReads,
        int maxQueuedReads = DefaultMaxQueuedReads, TimeSpan? readWaitTimeout = null,
        TimeSpan? maintenanceReadWaitTimeout = null, long maxInFlightSstReadBytes = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrentReads);
        ArgumentOutOfRangeException.ThrowIfNegative(maxQueuedReads);
        ArgumentOutOfRangeException.ThrowIfNegative(maxInFlightSstReadBytes);
        var timeout = readWaitTimeout ?? TimeSpan.FromMilliseconds(DefaultReadWaitTimeoutMilliseconds);
        if (timeout < TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(readWaitTimeout));
        var maintenanceTimeout = maintenanceReadWaitTimeout
            ?? TimeSpan.FromMilliseconds(DefaultMaintenanceReadWaitTimeoutMilliseconds);
        if (maintenanceTimeout < TimeSpan.Zero || maintenanceTimeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(maintenanceReadWaitTimeout));
        MaxConcurrentReads = maxConcurrentReads;
        MaxQueuedReads = maxQueuedReads;
        MaxInFlightSstReadBytes = maxInFlightSstReadBytes;
        if (maxInFlightSstReadBytes > 0)
            _weightedQueue = new LinkedList<WaitingRead>();
        ReadWaitTimeout = timeout;
        MaintenanceReadWaitTimeout = maintenanceTimeout;
        _permits = new SemaphoreSlim(maxConcurrentReads, maxConcurrentReads);
    }

    internal int MaxConcurrentReads { get; }
    internal int MaxQueuedReads { get; }
    internal long MaxInFlightSstReadBytes { get; }
    internal long InFlightSstReadBytes => Interlocked.Read(ref _inFlightSstReadBytes);
    internal TimeSpan ReadWaitTimeout { get; }
    internal TimeSpan MaintenanceReadWaitTimeout { get; }
    internal int ActiveReads => Volatile.Read(ref _activeReads);
    internal int QueuedReads => Volatile.Read(ref _queuedReads);
    internal int MaintenanceActiveReads => Volatile.Read(ref _maintenanceActiveReads);
    internal int MaintenanceQueuedReads => Volatile.Read(ref _maintenanceQueuedReads);
    internal int PeakConcurrentReads => Volatile.Read(ref _peakConcurrentReads);
    internal long CompletedReads => Interlocked.Read(ref _completedReads);
    internal long CompletedBytes => Interlocked.Read(ref _completedBytes);
    internal long CanceledWaits => Interlocked.Read(ref _canceledWaits);
    internal long RejectedReads => Interlocked.Read(ref _rejectedReads);
    internal long TimedOutWaits => Interlocked.Read(ref _timedOutWaits);

    /// <summary>保留 state 生命周期，允许现有快照在数据库关闭后完成读取。</summary>
    internal void AddStateReference()
    {
        lock (_lifecycleSync)
        {
            ThrowIfSemaphoreDisposedLocked();
            if (_ownerReleased && _keyspaceReferences == 0)
                throw new ObjectDisposedException(nameof(KvDiskReadBudget));
            _stateReferences = checked(_stateReferences + 1);
        }
    }

    /// <summary>保留 keyspace 完整生命周期，使管理器关闭后的在途 checkpoint 能验证临时 state。</summary>
    internal IDisposable AcquireKeyspaceReference()
    {
        lock (_lifecycleSync)
        {
            ThrowIfSemaphoreDisposedLocked();
            if (_ownerReleased)
                throw new ObjectDisposedException(nameof(KvDiskReadBudget));
            _keyspaceReferences = checked(_keyspaceReferences + 1);
            return new KeyspaceLease(this);
        }
    }

    /// <summary>在 keyspace 的延迟关闭完成后释放生命周期引用。</summary>
    private void ReleaseKeyspaceReference()
    {
        lock (_lifecycleSync)
        {
            if (_keyspaceReferences <= 0)
                throw new InvalidOperationException("KV disk read budget keyspace 引用计数无效。");
            _keyspaceReferences--;
            TryDisposeSemaphoreLocked();
        }
    }

    /// <summary>释放 state 引用，必要时关闭预算。</summary>
    internal void ReleaseStateReference()
    {
        lock (_lifecycleSync)
        {
            if (_stateReferences <= 0)
                throw new InvalidOperationException("KV disk read budget state 引用计数无效。");
            _stateReferences--;
            TryDisposeSemaphoreLocked();
        }
    }

    /// <summary>取得请求或维护许可；请求过载不会占用或拒绝维护槽。</summary>
    internal ReadLease Acquire(CancellationToken cancellationToken, bool maintenanceRead = false, int sstReadBytes = 0)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(sstReadBytes);
        SemaphoreSlim permits = maintenanceRead ? _maintenancePermit : _permits;
        var queue = maintenanceRead ? null : _weightedQueue;
        LinkedListNode<WaitingRead>? waiter = null;
        lock (_lifecycleSync)
        {
            ThrowIfSemaphoreDisposedLocked();
            if (_ownerReleased && _stateReferences == 0 && _keyspaceReferences == 0)
                throw new ObjectDisposedException(nameof(KvDiskReadBudget));
            // 启用字节预算时，在同一把锁下同时分配读槽和字节。等待字节时不占读槽。
            if (queue is not null)
            {
                if (sstReadBytes > MaxInFlightSstReadBytes)
                {
                    Interlocked.Increment(ref _rejectedReads);
                    SonnetDbMeter.KvStateReadRejected.Add(1, new KeyValuePair<string, object?>("reason", "sst_read_too_large"));
                    throw new KvReadOverloadedException("SST 单次物理读取超过在途字节上限。");
                }
                if (queue.Count == 0 && CanStartReadLocked(sstReadBytes))
                    return ActivateReadLocked(false, sstReadBytes);
            }
            else if (permits.Wait(0))
                return ActivateReadLocked(maintenanceRead);
            if (!maintenanceRead && _queuedReads >= MaxQueuedReads)
            {
                Interlocked.Increment(ref _rejectedReads);
                SonnetDbMeter.KvStateReadRejected.Add(1, new KeyValuePair<string, object?>("reason", "queue_full"));
                throw new KvReadOverloadedException("KV 物理读取等待队列已满。");
            }
            if (queue is not null)
                waiter = queue.AddLast(new WaitingRead(sstReadBytes));
            ChangeQueuedReadsLocked(maintenanceRead, 1);
        }

        long waitStarted = SonnetDbMeter.StartKvStateReadWaitTiming();
        try
        {
            if (maintenanceRead)
            {
                // 维护等待独立的有限期限，不套用请求队列容量或请求等待期限。
                if (!permits.Wait(MaintenanceReadWaitTimeout, cancellationToken))
                {
                    SonnetDbMeter.KvStateReadMaintenanceTimeouts.Add(1);
                    throw new TimeoutException("KV checkpoint 维护读取等待超过独立时限。");
                }
            }
            else if (!(waiter?.Value.Ready.Wait(ReadWaitTimeout, cancellationToken)
                ?? permits.Wait(ReadWaitTimeout, cancellationToken)))
            {
                Interlocked.Increment(ref _timedOutWaits);
                SonnetDbMeter.KvStateReadRejected.Add(1, new KeyValuePair<string, object?>("reason", "wait_timeout"));
                throw new KvReadOverloadedException("KV 物理读取等待超过有界时限。");
            }
            lock (_lifecycleSync)
            {
                // 已获通知的队首仍留在队列中，新读者无法抢走额度。
                if (waiter is not null)
                    cancellationToken.ThrowIfCancellationRequested();
                return ActivateReadLocked(maintenanceRead, waiter?.Value.Bytes ?? 0);
            }
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _canceledWaits);
            throw;
        }
        finally
        {
            lock (_lifecycleSync)
            {
                // 转为活跃读后才移出队列，Dispose 无法提前关闭许可。
                if (waiter is not null)
                {
                    queue!.Remove(waiter);
                    waiter.Value.Ready.Dispose();
                    NotifyHeadLocked();
                }
                ChangeQueuedReadsLocked(maintenanceRead, -1);
                TryDisposeSemaphoreLocked();
            }
            SonnetDbMeter.RecordKvStateReadWait(waitStarted);
        }
    }

    private bool CanStartReadLocked(int bytes)
        => _activeReads < MaxConcurrentReads && bytes <= MaxInFlightSstReadBytes - _inFlightSstReadBytes;

    // 仅唤醒可取得两种额度的队首。它成功、取消或超时退出时继续唤醒下一位。
    private void NotifyHeadLocked()
    {
        if (_weightedQueue?.First?.Value is { } head && CanStartReadLocked(head.Bytes))
            head.Ready.Set();
    }

    private sealed class WaitingRead(int bytes)
    {
        internal int Bytes { get; } = bytes;
        internal ManualResetEventSlim Ready { get; } = new(false);
    }

    /// <summary>登记活跃读取，避免等待、释放和关闭之间的竞态。</summary>
    private ReadLease ActivateReadLocked(bool maintenanceRead, int reservedBytes = 0)
    {
        if (maintenanceRead)
            _maintenanceActiveReads++;
        else
        {
            _peakConcurrentReads = Math.Max(_peakConcurrentReads, ++_activeReads);
            _inFlightSstReadBytes += reservedBytes;
        }
        SonnetDbMeter.KvStateReadActive.Add(1, ReadKindTag(maintenanceRead));
        return new ReadLease(this, maintenanceRead, reservedBytes);
    }

    /// <summary>更新排队数量及低基数指标。</summary>
    private void ChangeQueuedReadsLocked(bool maintenanceRead, int delta)
    {
        if (maintenanceRead)
            _maintenanceQueuedReads += delta;
        else
            _queuedReads += delta;
        SonnetDbMeter.KvStateReadQueued.Add(delta, ReadKindTag(maintenanceRead));
    }

    /// <summary>只区分请求与维护，避免数据库名和文件路径使指标维度膨胀。</summary>
    private static KeyValuePair<string, object?> ReadKindTag(bool maintenanceRead)
        => new("kind", maintenanceRead ? "maintenance" : "request");

    /// <summary>归还许可，并在同一临界区维护生命周期计数。</summary>
    private void Release(int bytesRead, bool completed, bool maintenanceRead, int reservedBytes)
    {
        if (completed)
        {
            Interlocked.Increment(ref _completedReads);
            Interlocked.Add(ref _completedBytes, bytesRead);
        }
        lock (_lifecycleSync)
        {
            if (maintenanceRead)
                _maintenanceActiveReads--;
            else
            {
                _activeReads--;
                _inFlightSstReadBytes -= reservedBytes;
            }
            SonnetDbMeter.KvStateReadActive.Add(-1, ReadKindTag(maintenanceRead));
            if (maintenanceRead || _weightedQueue is null)
                (maintenanceRead ? _maintenancePermit : _permits).Release();
            else
                NotifyHeadLocked();
            TryDisposeSemaphoreLocked();
        }
    }

    /// <summary>释放所有者；现有 state 和读租约继续保持许可存活。</summary>
    public void Dispose()
    {
        lock (_lifecycleSync)
        {
            _ownerReleased = true;
            TryDisposeSemaphoreLocked();
        }
    }

    /// <summary>在所有引用、请求和维护读取结束后关闭信号量。</summary>
    private void TryDisposeSemaphoreLocked()
    {
        if (_semaphoreDisposed || !_ownerReleased || _stateReferences != 0 || _keyspaceReferences != 0
            || _activeReads != 0 || _queuedReads != 0
            || _maintenanceActiveReads != 0 || _maintenanceQueuedReads != 0)
            return;
        _semaphoreDisposed = true;
        _permits.Dispose();
        _maintenancePermit.Dispose();
    }

    /// <summary>拒绝使用已关闭的预算。</summary>
    private void ThrowIfSemaphoreDisposedLocked()
    {
        if (_semaphoreDisposed)
            throw new ObjectDisposedException(nameof(KvDiskReadBudget));
    }

    /// <summary>以幂等租约覆盖 keyspace 与延迟 checkpoint 的存活区间。</summary>
    private sealed class KeyspaceLease(KvDiskReadBudget owner) : IDisposable
    {
        private KvDiskReadBudget? _owner = owner;

        /// <summary>仅归还一次 keyspace 生命周期引用。</summary>
        public void Dispose()
            => Interlocked.Exchange(ref _owner, null)?.ReleaseKeyspaceReference();
    }

    /// <summary>持有一个读取许可，允许幂等释放。</summary>
    internal sealed class ReadLease : IDisposable
    {
        private KvDiskReadBudget? _owner;
        private readonly bool _maintenanceRead;
        private readonly int _reservedBytes;
        private int _bytesRead;
        private bool _completed;

        /// <summary>记录预算及读取类型。</summary>
        internal ReadLease(KvDiskReadBudget owner, bool maintenanceRead, int reservedBytes)
        {
            _owner = owner;
            _maintenanceRead = maintenanceRead;
            _reservedBytes = reservedBytes;
        }

        /// <summary>记录一次实际读取的完成字节数。</summary>
        internal void RecordRead(int bytesRead)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(bytesRead);
            if (_owner is null)
                throw new ObjectDisposedException(nameof(ReadLease));
            if (_completed)
                throw new InvalidOperationException("KV state read lease 已经记录完成。");
            _bytesRead = bytesRead;
            _completed = true;
        }

        /// <summary>仅归还一次许可。</summary>
        public void Dispose()
        {
            KvDiskReadBudget? owner = Interlocked.Exchange(ref _owner, null);
            owner?.Release(_bytesRead, _completed, _maintenanceRead, _reservedBytes);
        }
    }
}
