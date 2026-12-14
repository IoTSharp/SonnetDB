namespace SonnetDB.Engine.Compaction;

using SonnetDB.Model;
using SonnetDB.Wal;

/// <summary>
/// 后台 Compaction 工作线程：周期性执行 Plan + Execute + Swap。
/// <para>
/// 生命周期模型：
/// <list type="bullet">
///   <item><description>构造后调用 <see cref="Start"/> 启动后台线程；</description></item>
///   <item><description><see cref="Dispose"/> 取消 token，并在后台线程真正退出后才返回。</description></item>
/// </list>
/// </para>
/// </summary>
internal sealed class CompactionWorker : IDisposable
{
    private readonly Tsdb _owner;
    private readonly CompactionPolicy _policy;
    private readonly SegmentCompactor _compactor;
    private readonly CancellationTokenSource _cts = new();
    private readonly ManualResetEventSlim _disposeCompleted = new(initialState: false);
    private Thread? _thread;
    private int _disposeState;
    private int _workerExited;
    private Exception? _disposeError;

    private long _executedCount;
    private long _failureCount;
    private Exception? _lastError;

    /// <summary>已成功执行的 Compaction 次数。</summary>
    public long ExecutedCount => Interlocked.Read(ref _executedCount);

    /// <summary>执行失败的 Compaction 次数。</summary>
    public long FailureCount => Interlocked.Read(ref _failureCount);

    /// <summary>最近一次执行失败的异常（仅诊断用）。</summary>
    public Exception? LastError => Volatile.Read(ref _lastError);

    internal Action? BeforeMaintenanceRoundTestHook { get; set; }

    internal Action? BeforeTombstonePublicationTestHook { get; set; }

    internal bool HasExited => Volatile.Read(ref _workerExited) != 0;

    /// <summary>
    /// 创建 <see cref="CompactionWorker"/> 实例（尚未启动）。
    /// </summary>
    /// <param name="owner">所属 <see cref="Tsdb"/> 实例。</param>
    /// <param name="policy">Compaction 触发策略。</param>
    public CompactionWorker(Tsdb owner, CompactionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(policy);
        _owner = owner;
        _policy = policy;
        _compactor = new SegmentCompactor(owner.CompactionWriterOptions);
    }

    /// <summary>
    /// 启动后台工作线程。只能调用一次。
    /// </summary>
    public void Start()
    {
        if (_thread != null)
            throw new InvalidOperationException("CompactionWorker 已启动。");

        _thread = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "SonnetDB-CompactionWorker",
        };
        _thread.Start();
    }

    /// <summary>
    /// 取消后台线程并等待其真实退出；超过关闭预算时记录诊断，但仍阻止 owner 继续释放依赖。
    /// </summary>
    public void Dispose()
    {
        Thread? thread = _thread;
        if (thread is not null && ReferenceEquals(Thread.CurrentThread, thread))
            throw new InvalidOperationException("CompactionWorker 不能从自身后台线程执行 Dispose。");

        if (Interlocked.CompareExchange(ref _disposeState, 1, 0) != 0)
        {
            WaitForDisposeCompletion();
            return;
        }

        try
        {
            _cts.Cancel();

            if (thread is not null && !thread.Join(_policy.ShutdownTimeout))
            {
                Volatile.Write(ref _lastError,
                    new TimeoutException($"CompactionWorker 关闭超时（{_policy.ShutdownTimeout}）；将继续等待线程安全退出。"));
                thread.Join();
            }

            _cts.Dispose();
        }
        catch (Exception exception)
        {
            Volatile.Write(ref _disposeError, exception);
            throw;
        }
        finally
        {
            Volatile.Write(ref _disposeState, 2);
            _disposeCompleted.Set();
        }
    }

    private void WaitForDisposeCompletion()
    {
        _disposeCompleted.Wait();
        if (Volatile.Read(ref _disposeError) is { } error)
            throw new InvalidOperationException("CompactionWorker 关闭失败。", error);
    }

    // ── 私有 ──────────────────────────────────────────────────────────────────

    private void WorkerLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                if (_cts.Token.WaitHandle.WaitOne(_policy.PollInterval))
                    break;

                if (_cts.IsCancellationRequested)
                    break;

                BeforeMaintenanceRoundTestHook?.Invoke();
                if (_cts.IsCancellationRequested)
                    break;

                // 整轮在维护串行锁内执行，序列化与 Retention / DropMeasurement 的段变更（防过期数据复活）；
                // 外层 try/catch 兜住 plan 获取与 lease 获取阶段的异常，避免后台线程静默死亡（C6）。
                try
                {
                    RunOnce();
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _failureCount);
                    Volatile.Write(ref _lastError, ex);
                    _owner.ReportBackgroundWorkerDiagnostic(
                        "CompactionWorker.Plan",
                        TsdbDiagnosticSeverity.Error,
                        "后台 Compaction 规划阶段失败；异常已被捕获，后续轮询会继续尝试。",
                        ex);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _workerExited, 1);
        }
    }

    /// <summary>同步执行一轮压缩，串行化段替换和过期维护。</summary>
    internal void RunOnce() => _owner.RunUnderMaintenanceLock(RunCompactionRound);

    /// <summary>在维护锁内持读租约执行本轮压缩计划。</summary>
    private void RunCompactionRound()
    {
        // 持租约：lease 期间被合并的旧 reader 不会被并发 Swap/Drop 物理 Dispose，
        // 保证 _compactor.Execute 解码 block 时不会踩到 ObjectDisposedException（#191）。
        using var lease = _owner.AcquireReadSnapshot();
        var readers = lease.Readers;
        var plans = CompactionPlanner.Plan(readers, _policy);
        if (plans.Count == 0)
            return;

        var readerDict = readers.ToDictionary(static r => r.Header.SegmentId);

        foreach (var plan in plans)
        {
            if (_cts.IsCancellationRequested)
                break;

            using var activity = Diagnostics.SonnetDbActivitySource.StartOperation("sonnetdb.compaction", "compaction");
            long startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();

            try
            {
                var newId = _owner.AllocateSegmentId();
                activity?.SetTag("sonnetdb.segment.id", newId);
                activity?.SetTag("sonnetdb.compaction.source.count", plan.SourceSegmentIds.Count);
                var newPath = TsdbPaths.SegmentPath(_owner.RootDirectory, newId);
                SegmentReplacementManifest.RecordPendingReplacement(
                    _owner.RootDirectory,
                    newId,
                    plan.SourceSegmentIds);
                var result = _compactor.Execute(
                    plan,
                    readerDict,
                    newId,
                    newPath,
                    _owner.Tombstones,
                    _owner.Catalog,
                    _owner.Measurements,
                    _cts.Token);

                SegmentReplacementManifest.CommitReplacement(
                    _owner.RootDirectory,
                    newId,
                    plan.SourceSegmentIds);

                _owner.Segments.SwapSegments(plan.SourceSegmentIds, newPath);

                // SwapSegments 已把旧 reader 标记 retire（本 lease 释放后才真正 Dispose）；删除旧文件（失败不抛）
                foreach (long oldId in plan.SourceSegmentIds)
                {
                    foreach (string artifactPath in TsdbPaths.SegmentArtifactPaths(_owner.RootDirectory, oldId))
                        TryDelete(artifactPath);
                }

                // 仅回收不再覆盖任何段或内存表的墓碑。
                RecycleDiscardedTombstones();

                Interlocked.Increment(ref _executedCount);
                Diagnostics.SonnetDbMeter.CompactionDuration.Record(
                    System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                    Diagnostics.SonnetDbMeter.OutcomeOk);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _failureCount);
                Volatile.Write(ref _lastError, ex);
                Diagnostics.SonnetDbActivitySource.RecordFailure(activity, ex);
                Diagnostics.SonnetDbMeter.CompactionDuration.Record(
                    System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                    Diagnostics.SonnetDbMeter.OutcomeError);
                _owner.ReportBackgroundWorkerDiagnostic(
                    "CompactionWorker.Execute",
                    TsdbDiagnosticSeverity.Error,
                    "后台 Compaction 执行失败；异常已被捕获，后续轮询会继续尝试。",
                    ex);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 删除旧段文件失败不阻塞（Windows 文件锁等情况），下次 Compaction 会再处理
        }
    }

    /// <summary>
    /// 合并后从同一份快照检查段和活动、密封内存表。时间范围可能相交就保留，防止补录点重新可见。
    /// </summary>
    private void RecycleDiscardedTombstones()
    {
        var tombstones = _owner.Tombstones;
        var all = tombstones.All;
        if (all.Count == 0)
            return;

        using var lease = _owner.AcquireReadSnapshot();
        var index = lease.Snapshot.Index;
        var tables = lease.AllMemTables();
        long? activeLsn = lease.ActiveMemTable?.LastLsn;
        var retained = new List<Tombstone>(all.Count);

        foreach (var tomb in all)
        {
            if (_cts.IsCancellationRequested)
                return;
            if (index.LookupCandidates(tomb.SeriesId, tomb.FieldName, tomb.FromTimestamp, tomb.ToTimestamp).Count > 0)
            {
                retained.Add(tomb);
                continue;
            }

            var key = new SeriesFieldKey(tomb.SeriesId, tomb.FieldName);
            foreach (var table in tables)
            {
                var series = table.TryGet(key);
                if (series is not null && series.MinTimestamp <= tomb.ToTimestamp && series.MaxTimestamp >= tomb.FromTimestamp)
                {
                    retained.Add(tomb);
                    break;
                }
            }
        }

        if (retained.Count == all.Count)
            return;
        var publish = tombstones.PrepareCompaction(all, retained);
        BeforeTombstonePublicationTestHook?.Invoke();
        if (_cts.IsCancellationRequested || !_owner.TryPublishCompactedTombstones(lease.Snapshot, activeLsn, publish))
            return;

        try
        {
            TombstoneManifestCodec.Save(
                TsdbPaths.TombstoneManifestPath(_owner.RootDirectory),
                tombstones.All);
        }
        catch (Exception ex)
        {
            _owner.ReportBackgroundWorkerDiagnostic(
                "CompactionWorker.Tombstones",
                TsdbDiagnosticSeverity.Warning,
                "压缩后墓碑清单写入失败，下次刷盘或启动时重写。",
                ex);
        }
    }
}
