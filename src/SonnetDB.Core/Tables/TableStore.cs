using System.Buffers.Binary;
using SonnetDB.Diagnostics;
using SonnetDB.Kv;
using SonnetDB.Sql.Execution;

namespace SonnetDB.Tables;

/// <summary>
/// 单个关系表的 KV-backed 行存储。
/// </summary>
public sealed partial class TableStore : IDisposable
{
    private static readonly byte[] _autoIncrementStateKey = [(byte)'m', (byte)'a'];
    private static readonly byte[] _statisticsStateKey = [(byte)'m', (byte)'s'];
    private const int AutomaticStatisticsSampleRows = 4_096;
    private const int MaintenanceKeyPageSize = 256;
    private const int IndexRebuildRowPageSize = 4;
    private const int IndexRepairMutationPageSize = 1024;
    private readonly object _sync = new();
    private KvKeyspace _keyspace;
    private readonly TableStatisticsRefreshBudget _statisticsRefreshBudget;
    private TableSchema _schema;
    private int _rowCount;
    private long _fullScanCount;
    private long _primaryKeyLookupCount;
    private long _multiGetCount;
    private TableStatistics? _statistics;
    private string? _statisticsLoadFailureReason;
    private AutomaticStatisticsRefreshWork? _automaticStatisticsRefresh;
    private TableStatisticsRefreshStatus _automaticStatisticsRefreshStatus = new("idle", null);
    private long _nextAutomaticStatisticsRefreshTick;
    private bool _automaticStatisticsRefreshPaused;
    private bool _disposing;
    private bool _disposed;
    private Exception? _transactionFailure;

    internal TableStore(TableSchema schema, KvKeyspace keyspace, TableStatisticsRefreshBudget? statisticsRefreshBudget = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(keyspace);
        _schema = schema;
        _keyspace = keyspace;
        _statisticsRefreshBudget = statisticsRefreshBudget ?? new TableStatisticsRefreshBudget();
        byte[] schemaFingerprint = TableStoreMaintenanceFile.ComputeSchemaFingerprint(schema);
        if (!TableStoreMaintenanceFile.IsLegacyMigrationComplete(
            keyspace,
            keyspace.Generation,
            schemaFingerprint))
        {
            // 旧格式迁移会按 key 分页并写回；先建立一次有序覆盖层，避免每页重新排序全部剩余 key。
            keyspace.EnableOrderedOverlayScans(CancellationToken.None);
            MigrateLegacyRowsLocked();
            keyspace.SyncWalForMaintenance();
            TableStoreMaintenanceFile.MarkLegacyMigrationComplete(
                keyspace,
                keyspace.Generation,
                schemaFingerprint);
        }

        LoadOnlineIndexBuildLocked();
        if (!TableStoreMaintenanceFile.ConsumeCleanIndexes(
            keyspace,
            keyspace.Generation,
            keyspace.LastSequence,
            schemaFingerprint))
        {
            RebuildIndexesLocked();
        }
        _rowCount = _keyspace.LoadTableRowCount();
        LoadStatisticsLocked();
    }

    /// <summary>表 schema。</summary>
    public TableSchema Schema
    {
        get
        {
            using (AcquireReadLock())
            {
                RecordSerializableReadLocked();
                return _schema;
            }
        }
    }

    /// <summary>当前 generation 中的关系行数。</summary>
    public int RowCount
    {
        get
        {
            using (AcquireReadLock())
            {
                RecordSerializableReadLocked();
                return _rowCount;
            }
        }
    }

    /// <summary>底层 rowstore 当前 generation。</summary>
    public long Generation => _keyspace.Generation;

    /// <summary>最近一次持久化的统计快照；缺失或格式损坏时为空。</summary>
    public TableStatistics? Statistics
    {
        get
        {
            lock (_sync)
                return GetUsableStatisticsLocked(includeStale: true);
        }
    }

    /// <summary>统计缺失、generation/schema 不匹配或采样后已有写入时为 true。</summary>
    public bool AreStatisticsStale
    {
        get
        {
            lock (_sync)
                return IsStatisticsStaleLocked(_statistics);
        }
    }

    /// <summary>最近一次自动统计任务的状态及失败原因；读取此属性不会启动维护。</summary>
    public TableStatisticsRefreshStatus AutomaticStatisticsRefreshStatus
    {
        get
        {
            lock (_sync)
                return _automaticStatisticsRefreshStatus;
        }
    }

    /// <summary>供测试在后台扫描前观察执行上下文和取消。</summary>
    internal Action<CancellationToken>? AutomaticStatisticsRefreshStartedTestHook { get; set; }

    /// <summary>供测试缩短重命名等待时间；不得超过生产环境的十秒上限。</summary>
    internal TimeSpan? AutomaticStatisticsRefreshRenameTimeoutTestOverride { get; set; }

    /// <summary>供测试等待本表当前维护任务释放所有资源。</summary>
    internal Task AutomaticStatisticsRefreshCompletion
    {
        get
        {
            lock (_sync)
                return _automaticStatisticsRefresh?.Completion.Task ?? Task.CompletedTask;
        }
    }

    /// <summary>
    /// 返回当前表 active WAL 的逻辑长度，供基准和恢复证据读取。共享 LSM 实例中的表返回整个共享 WAL 的长度。
    /// </summary>
    internal long ActiveWalLengthForEvidence => _keyspace.ActiveWalLength;

    /// <summary>当前表 active WAL 文件路径（共享 LSM 实例中多张表相同），用于去重统计。</summary>
    internal string ActiveWalPathForEvidence => _keyspace.CurrentWalPath;

    /// <summary>当前表所在的 KV 是否是共享 LSM 实例中的逻辑 keyspace。</summary>
    internal bool UsesSharedStorageForEvidence => _keyspace.LsmBackend?.IsShared == true;

    /// <summary>供在线索引回归核对自动检查点没有被重复调度。</summary>
    internal long AutoCheckpointScheduleCount => _keyspace.AutoCheckpointScheduleCount;

    /// <summary>供在线索引回归观察已排队或运行中的自动检查点。</summary>
    internal bool AutoCheckpointQueued => _keyspace.AutoCheckpointQueued;

    /// <summary>供在线索引回归观察检查点失败及后续恢复。</summary>
    internal Exception? LastCheckpointException => _keyspace.LastCheckpointException;

    /// <summary>供在线索引回归在冻结与发布阶段建立确定性同步点。</summary>
    internal Action<KvCheckpointPhase>? CheckpointTestHook
    {
        get => _keyspace.CheckpointTestHook;
        set => _keyspace.CheckpointTestHook = value;
    }

    /// <summary>公开全表扫描累计次数，供访问计划回归测试观测。</summary>
    internal long FullScanCount => Interlocked.Read(ref _fullScanCount);

    /// <summary>公开主键点读累计次数，供访问计划回归测试观测。</summary>
    internal long PrimaryKeyLookupCount => Interlocked.Read(ref _primaryKeyLookupCount);

    /// <summary>公开单快照批量点读累计次数，供 IN/MultiGet 回归测试观测。</summary>
    internal long MultiGetCount => Interlocked.Read(ref _multiGetCount);

    /// <summary>唯一性校验已改用精确点读，不再范围扫描；保留既有回归观测接口。</summary>
    internal long UniqueIndexValidationScanCount => 0;

    /// <summary>测试范围查询时记录实际下推到索引扫描的候选上限。</summary>
    internal Action<int>? RangeScanLimitTestHook { get; set; }

    /// <summary>测试范围分页是否从上一页索引键继续扫描。</summary>
    internal Action<bool>? RangeScanContinuationTestHook { get; set; }

    /// <summary>测试并列组因页字节预算截页时的续读；生产仍使用原 Int32 字节上限。</summary>
    internal int? RangeScanPageByteLimitTestOverride { get; set; }

    /// <summary>测试普通查询实际解码的关系行数，验证分页完成后是否提前停止。</summary>
    internal Action<int>? RowDecodedTestHook { get; set; }

    /// <summary>测试复合访问路径取得稳定读快照的次数。</summary>
    internal Action? ReadSnapshotAcquiredTestHook { get; set; }

    /// <summary>供 TableManager 在固定顺序下原子捕获多表快照的 rowstore 同步根。</summary>
    internal object SynchronizationRoot => _sync;

    /// <summary>为无主键事务插入捕获代际与可串行化读令牌，二者在同一表锁内固定。</summary>
    internal long ReserveRowIdentityGeneration()
    {
        using (AcquireReadLock())
        {
            ThrowIfDisposedLocked();
            RecordSerializableReadLocked(_keyspace.LastSequence);
            return _keyspace.Generation;
        }
    }

    /// <summary>供跨表并发回归在取得物理读取许可后建立确定性同步点。</summary>
    internal void ConfigureDiskReadTestHook(Action? readStarted)
        => _keyspace.ConfigureDiskReadTestHook(readStarted);

    /// <summary>取得当前 rowstore 的稳定读快照，供一个复合访问路径共享。</summary>
    internal KvReadSnapshot AcquireReadSnapshot()
    {
        KvReadSnapshot snapshot;
        long lockWait = SonnetDbMeter.StartLockWaitTiming();
        using (AcquireReadLock())
        {
            SonnetDbMeter.RecordTableStoreLockWait(lockWait);
            ThrowIfDisposedLocked();
            snapshot = _keyspace.AcquireReadSnapshot();
            // Shared LSM snapshots carry the engine-wide sequence, while
            // serializable validation compares this logical keyspace's version.
            // Capture that version under the same table lock as the snapshot.
            RecordSerializableReadLocked(_keyspace.LastSequence);
        }

        try
        {
            ReadSnapshotAcquiredTestHook?.Invoke();
            return snapshot;
        }
        catch
        {
            snapshot.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 在短表锁内绑定不可变 schema 与稳定 KV 视图，供锁外读取和解码。
    /// </summary>
    internal TableReadSnapshot AcquireTableReadSnapshot()
    {
        TableSchema schema;
        KvReadSnapshot snapshot;
        int rowCount;
        long generation;
        long lockWait = SonnetDbMeter.StartLockWaitTiming();
        using (AcquireReadLock())
        {
            SonnetDbMeter.RecordTableStoreLockWait(lockWait);
            ThrowIfDisposedLocked();
            schema = _schema;
            snapshot = _keyspace.AcquireReadSnapshot();
            rowCount = _rowCount;
            generation = _keyspace.Generation;
            // The snapshot sequence is global for shared LSM storage; the read
            // token and commit comparison must both use this table's sequence.
            RecordSerializableReadLocked(_keyspace.LastSequence);
        }

        try
        {
            ReadSnapshotAcquiredTestHook?.Invoke();
            return new TableReadSnapshot(schema, snapshot, rowCount, generation);
        }
        catch
        {
            snapshot.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 在稳定 KV 快照上逐页刷新关系表统计；扫描期间不持有表锁，完成后通过 WAL 持久化派生元数据。
    /// </summary>
    /// <param name="options">采样、分页和统计项预算；为空时使用默认预算。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>完成刷新的统计快照。</returns>
    public TableStatistics RefreshStatistics(
        TableStatisticsRefreshOptions? options = null,
        CancellationToken cancellationToken = default)
        => RefreshStatisticsCore(options, cancellationToken, automatic: false);

    private TableStatistics RefreshStatisticsCore(
        TableStatisticsRefreshOptions? options,
        CancellationToken cancellationToken,
        bool automatic)
    {
        options ??= new TableStatisticsRefreshOptions();
        options.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        using TableReadSnapshot snapshot = AcquireTableReadSnapshot();
        TableStatistics statistics = TableStatisticsCalculator.Refresh(snapshot, options, cancellationToken);
        byte[] schemaFingerprint = TableStoreMaintenanceFile.ComputeSchemaFingerprint(snapshot.Schema);

        lock (_sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposedLocked();
            byte[] currentFingerprint = TableStoreMaintenanceFile.ComputeSchemaFingerprint(_schema);
            if (_keyspace.Generation != statistics.Generation
                || !schemaFingerprint.AsSpan().SequenceEqual(currentFingerprint))
            {
                throw new InvalidOperationException(
                    $"table '{_schema.Name}' 在统计刷新期间发生 generation 或 schema 变更；本次结果未发布。");
            }

            // A slower sample must not replace a newer explicit ANALYZE result.
            if (_statistics is { } current
                && (current.SourceSequence > statistics.SourceSequence
                    || (automatic && current.SourceSequence == statistics.SourceSequence)))
                return current;

            _keyspace.Put(_statisticsStateKey, TableStatisticsCodec.Encode(_schema, statistics));
            _statistics = statistics;
            _statisticsLoadFailureReason = null;
            return statistics;
        }
    }

    /// <summary>请求有界后台采样，立即返回已有统计；业务规划线程不扫描或持久化统计。</summary>
    internal TableStatistics? TryAutomaticStatisticsRefresh()
    {
        lock (_sync)
        {
            ThrowIfDisposedLocked();
            TableStatistics? current = GetUsableStatisticsLocked(includeStale: true);
            long sequenceDelta = current is null
                ? long.MaxValue
                : Math.Max(0, _keyspace.LastSequence - current.SourceSequence - 1);
            long refreshThreshold = current is null
                ? 0
                : Math.Max(128, current.RowCount / 5);
            bool shouldRefresh = current is null || sequenceDelta >= refreshThreshold;
            if (!shouldRefresh)
                return current;
            if (_automaticStatisticsRefreshPaused
                || _automaticStatisticsRefresh is not null
                || Environment.TickCount64 < _nextAutomaticStatisticsRefreshTick)
                return current;
            if (!_statisticsRefreshBudget.TryAcquire())
            {
                _automaticStatisticsRefreshStatus = new("deferred", "statistics_refresh_busy");
                return current;
            }

            AutomaticStatisticsRefreshWork? work = null;
            try
            {
                work = new AutomaticStatisticsRefreshWork(this);
                _automaticStatisticsRefresh = work;
                _automaticStatisticsRefreshStatus = new("queued", null);
                // Do not inherit the foreground transaction, cancellation, or SQL metrics.
                if (!ThreadPool.UnsafeQueueUserWorkItem(
                    static (AutomaticStatisticsRefreshWork item) => item.Store.RunAutomaticStatisticsRefresh(item),
                    work,
                    preferLocal: false))
                {
                    throw new InvalidOperationException("无法调度自动统计维护。");
                }
            }
            catch
            {
                work?.Cancellation.Dispose();
                _automaticStatisticsRefresh = null;
                _statisticsRefreshBudget.Release();
                _automaticStatisticsRefreshStatus = new("failed", "statistics_refresh_schedule_failed");
                throw;
            }
            return current;
        }
    }

    /// <summary>重命名前暂停自动统计并有界等待快照释放；超时不关闭原表。</summary>
    internal IDisposable PauseAutomaticStatisticsRefreshForRename()
    {
        TimeSpan maximumTimeout = TimeSpan.FromSeconds(10);
        TimeSpan timeout = AutomaticStatisticsRefreshRenameTimeoutTestOverride ?? maximumTimeout;
        if (timeout < TimeSpan.Zero || timeout > maximumTimeout)
            throw new ArgumentOutOfRangeException(nameof(AutomaticStatisticsRefreshRenameTimeoutTestOverride));

        Task completion;
        lock (_sync)
        {
            ThrowIfDisposedLocked();
            if (_automaticStatisticsRefreshPaused)
                throw new InvalidOperationException("表已经暂停自动统计以准备重命名。");
            _automaticStatisticsRefreshPaused = true;
            completion = _automaticStatisticsRefresh?.Completion.Task ?? Task.CompletedTask;
        }

        try
        {
            lock (_sync)
                _automaticStatisticsRefresh?.Cancellation.Cancel();

            // Windows cannot move the parent directory while a statistics snapshot
            // retains its disk file. Do not hold the table lock while the worker exits.
            if (!completion.Wait(timeout))
                throw new TimeoutException("自动统计尚未释放读快照；原表保持可用，请稍后重试重命名。");
            return new AutomaticStatisticsRefreshPause(this);
        }
        catch
        {
            lock (_sync)
                _automaticStatisticsRefreshPaused = false;
            throw;
        }
    }

    private sealed class AutomaticStatisticsRefreshPause(TableStore store) : IDisposable
    {
        private TableStore? _store = store;

        public void Dispose()
        {
            TableStore? owner = Interlocked.Exchange(ref _store, null);
            if (owner is null)
                return;
            lock (owner._sync)
                owner._automaticStatisticsRefreshPaused = false;
        }
    }

    private void RunAutomaticStatisticsRefresh(AutomaticStatisticsRefreshWork work)
    {
        var status = new TableStatisticsRefreshStatus("completed", null);
        try
        {
            lock (_sync)
                _automaticStatisticsRefreshStatus = new("running", null);
            work.Cancellation.Token.ThrowIfCancellationRequested();
            AutomaticStatisticsRefreshStartedTestHook?.Invoke(work.Cancellation.Token);
            _ = RefreshStatisticsCore(new TableStatisticsRefreshOptions
            {
                MaxSampleRows = AutomaticStatisticsSampleRows,
                MaxHistogramSamples = 1_024,
            }, work.Cancellation.Token, automatic: true);
        }
        catch (OperationCanceledException)
        {
            status = new("cancelled", "statistics_refresh_cancelled");
        }
        catch (Exception error)
        {
            // Derived maintenance failures remain visible without failing a business query.
            status = new("failed", error switch
            {
                ObjectDisposedException => "statistics_refresh_store_closed",
                InvalidDataException => "statistics_refresh_invalid_data",
                IOException => "statistics_refresh_io_error",
                InvalidOperationException => "statistics_refresh_source_changed",
                _ => "statistics_refresh_failed",
            });
        }
        finally
        {
            lock (_sync)
            {
                work.Cancellation.Dispose();
                _automaticStatisticsRefreshStatus = status;
                _nextAutomaticStatisticsRefreshTick = Environment.TickCount64 + 30_000;
                _automaticStatisticsRefresh = null;
                _statisticsRefreshBudget.Release();
                work.Completion.SetResult();
            }
        }
    }

    private sealed class AutomaticStatisticsRefreshWork(TableStore store)
    {
        internal TableStore Store { get; } = store;
        internal CancellationTokenSource Cancellation { get; } = new(TimeSpan.FromSeconds(5));
        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>返回统计及其稳定状态，默认 EXPLAIN 只读取此元数据，不触发采样。</summary>
    internal TableStatisticsState GetStatisticsState()
    {
        lock (_sync)
        {
            TableStatistics? statistics = GetUsableStatisticsLocked(includeStale: true);
            bool stale = IsStatisticsStaleLocked(statistics);
            string source = statistics is null
                ? string.Equals(_statisticsLoadFailureReason, "statistics_corrupt", StringComparison.Ordinal)
                    ? "statistics_corrupt"
                    : "statistics_missing"
                : stale ? "statistics_stale" : "refreshed";
            long? freshnessMs = statistics is null
                ? null
                : Math.Max(0, (long)(DateTimeOffset.UtcNow - statistics.RefreshedAtUtc).TotalMilliseconds);
            return new TableStatisticsState(statistics, stale, source, freshnessMs);
        }
    }

    /// <summary>底层 rowstore generation 旧文件回收状态。</summary>
    public KvCleanupStatus GetCleanupStatus() => _keyspace.GetCleanupStatus();

    /// <summary>
    /// 为待插入行填充自增列，并持久化新的序列高水位。
    /// </summary>
    /// <param name="rows">按 schema 列顺序排列的可变行值。</param>
    /// <returns>完成预留时底层 rowstore 的 generation。</returns>
    internal long ApplyAutoIncrement(IReadOnlyList<object?[]> rows)
    {
        return RunRowLocked(() =>
        {

            ArgumentNullException.ThrowIfNull(rows);
            using (AcquireReadLock())
            {
                long beforeSequence = _keyspace.LastSequence;
                if (rows.Count > 0)
                {
                    foreach (var row in rows)
                        DecimalDeclarationValidator.NormalizeForWrite(_schema, row);
                    ApplyAutoIncrementLocked(_schema, rows);
                }
                SonnetDB.Sql.Execution.SqlTransactionContext.Current?.RecordSerializableReservation(
                    this, _schema, _keyspace.Generation, beforeSequence, _keyspace.LastSequence);
                return _keyspace.Generation;
            }
        });
    }

    /// <summary>
    /// 插入或覆盖一行。
    /// </summary>
    /// <param name="values">按 schema 列顺序排列的行值。</param>
    public void Upsert(IReadOnlyList<object?> values)
    {
        RunRowLocked(() =>
        {

            ArgumentNullException.ThrowIfNull(values);
            lock (_sync)
            {
                var schema = _schema;
                TableKeyCodec.EnsurePrimaryKeyForWrite(schema);
                var normalizedValues = values.ToArray();
                DecimalDeclarationValidator.NormalizeForWrite(schema, normalizedValues);
                _ = PrepareInsertRowLocks(schema, [normalizedValues]);
                ApplyAutoIncrementLocked(schema, [normalizedValues]);
                ValidateRow(schema, normalizedValues);
                byte[] primaryKey = TableKeyCodec.EncodePrimaryKey(schema, normalizedValues);
                byte[] rowKey = TableIndexCodec.EncodePrimaryRowKey(primaryKey);
                var oldRow = TryGetByRowKeyLocked(schema, rowKey);
                var operation = TableMutationOperation.Update(rowKey, oldRow, new TableRow(normalizedValues, primaryKey));
                ValidateUniqueIndexesLocked(schema, operation);
                ApplyMutationLocked(schema, operation);
                if (oldRow is null)
                    _rowCount++;
            }
        });
    }

    /// <summary>
    /// 插入一行；若主键已存在则抛出异常。
    /// </summary>
    /// <param name="values">按 schema 列顺序排列的行值。</param>
    public void Insert(IReadOnlyList<object?> values)
    {
        RunRowLocked(() =>
        {

            ArgumentNullException.ThrowIfNull(values);
            lock (_sync)
            {
                var schema = _schema;
                var normalizedValues = values.ToArray();
                DecimalDeclarationValidator.NormalizeForWrite(schema, normalizedValues);
                byte[] primaryKey = PrepareInsertRowLocks(schema, [normalizedValues])[0];
                ApplyAutoIncrementLocked(schema, [normalizedValues]);
                ValidateRow(schema, normalizedValues);
                byte[] rowKey = TableIndexCodec.EncodePrimaryRowKey(primaryKey);
                if (_keyspace.Get(rowKey) is not null)
                    throw new InvalidOperationException($"table '{schema.Name}' 中主键已存在。");

                var newRow = new TableRow(normalizedValues, primaryKey);
                var operation = TableMutationOperation.Insert(rowKey, newRow);
                ValidateUniqueIndexesLocked(schema, operation);
                ApplyMutationLocked(schema, operation);
                _rowCount++;
            }
        });
    }

    /// <summary>
    /// 批量插入多行；任意一行失败时回滚本批已经写入的行和索引。
    /// </summary>
    /// <param name="rows">按 schema 列顺序排列的行值集合。</param>
    /// <returns>成功插入的行数。</returns>
    public int InsertMany(IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        return RunRowLocked(() =>
        {

            ArgumentNullException.ThrowIfNull(rows);
            if (rows.Count == 0)
                return 0;

            lock (_sync)
            {
                var schema = _schema;
                var normalizedRows = rows.Select(static row => row.ToArray()).ToArray();
                foreach (var values in normalizedRows)
                    DecimalDeclarationValidator.NormalizeForWrite(schema, values);
                var lockedKeys = PrepareInsertRowLocks(schema, normalizedRows);
                ApplyAutoIncrementLocked(schema, normalizedRows);
                var operations = new List<TableMutationOperation>(rows.Count);
                var pendingRowKeys = new HashSet<string>(StringComparer.Ordinal);
                var pendingUniqueKeys = new HashSet<string>(StringComparer.Ordinal);
                for (int rowIndex = 0; rowIndex < normalizedRows.Length; rowIndex++)
                {
                    var values = normalizedRows[rowIndex];
                    ValidateRow(schema, values);
                    byte[] primaryKey = lockedKeys[rowIndex];
                    byte[] rowKey = TableIndexCodec.EncodePrimaryRowKey(primaryKey);
                    if (!pendingRowKeys.Add(Convert.ToHexString(rowKey)))
                        throw new InvalidOperationException($"table '{schema.Name}' 中同一批 INSERT 存在重复主键。");
                    if (_keyspace.Get(rowKey) is not null)
                        throw new InvalidOperationException($"table '{schema.Name}' 中主键已存在。");

                    var row = new TableRow(values.ToArray(), primaryKey);
                    foreach (var index in schema.Indexes.Where(static i => i.IsUnique))
                    {
                        byte[]? indexKey = TableIndexCodec.TryEncodeIndexEntryKey(index, row.Values, schema, primaryKey);
                        if (indexKey is null)
                            continue;
                        string uniqueKey = index.Name + ":" + Convert.ToHexString(indexKey);
                        if (!pendingUniqueKeys.Add(uniqueKey))
                            throw UniqueViolation(schema, index);
                        // 保留新版行锁与数值规范化，唯一性校验只读取完整索引键。
                        if (_keyspace.Get(indexKey) is not null)
                            throw UniqueViolation(schema, index);
                    }

                    operations.Add(TableMutationOperation.Insert(rowKey, row));
                }

                var applied = new List<RollbackAction>(operations.Count * Math.Max(1, schema.Indexes.Count + 1));
                try
                {
                    ApplyMutationsLocked(schema, operations, applied);
                    _rowCount = checked(_rowCount + operations.Count);
                }
                catch
                {
                    RollbackAppliedLocked(applied);
                    throw;
                }

                return operations.Count;
            }
        });
    }

    /// <summary>
    /// 应用一组 upsert / delete 变更；任意变更失败时回滚已经应用的变更。
    /// </summary>
    /// <param name="mutations">变更集合。</param>
    /// <returns>实际写入或删除的行数。</returns>
    public int ApplyBatch(IReadOnlyList<TableRowMutation> mutations)
    {
        return RunRowLocked(() =>
        {

            ArgumentNullException.ThrowIfNull(mutations);
            if (mutations.Count == 0)
                return 0;

            lock (_sync)
            {
                var batch = PrepareBatchLocked(mutations);
                try
                {
                    ApplyPreparedBatchLocked(batch);
                }
                catch
                {
                    RollbackAppliedLocked(batch.Applied);
                    throw;
                }

                return batch.AffectedRows;
            }
        });
    }

    internal PreparedTableBatch PrepareBatch(IReadOnlyList<TableRowMutation> mutations)
    {
        ArgumentNullException.ThrowIfNull(mutations);
        return RunRowLocked(() =>
        {
            lock (_sync)
                return PrepareBatchLocked(mutations);
        });
    }

    internal int ApplyPreparedBatch(PreparedTableBatch batch)
    {
        return RunRowLocked(() =>
        {
            ArgumentNullException.ThrowIfNull(batch);
            lock (_sync)
            {
                try
                {
                    ApplyPreparedBatchLocked(batch);
                    return batch.AffectedRows;
                }
                catch
                {
                    RollbackAppliedLocked(batch.Applied);
                    throw;
                }
            }
        });
    }

    internal void RollbackPreparedBatch(PreparedTableBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        lock (_sync)
        {
            RollbackAppliedLocked(batch.Applied);
            if (batch.RowCountApplied)
            {
                _rowCount = checked(_rowCount - batch.RowCountDelta);
                batch.RowCountApplied = false;
            }
        }
    }

    internal TableTransactionUndo CaptureTransactionUndo(PreparedTableBatch batch)
    {
        lock (_sync)
        {
            var keys = new HashSet<byte[]>(KvKeyComparer.Instance);
            foreach (var operation in batch.Operations)
            {
                keys.Add(operation.RowKey);
                if (operation.OldRow is not null)
                    foreach (var entry in BuildMutationIndexEntries(batch.Schema, operation.OldRow)) keys.Add(entry.Key);
                if (operation.NewRow is not null)
                {
                    keys.Add(TableIndexCodec.EncodePrimaryRowKey(operation.NewRow.PrimaryKey.Span));
                    foreach (var entry in BuildMutationIndexEntries(batch.Schema, operation.NewRow)) keys.Add(entry.Key);
                }
            }
            return new TableTransactionUndo(batch.Schema.ObjectName, Generation,
                TableStoreMaintenanceFile.ComputeSchemaFingerprint(batch.Schema),
                keys.Select(key => new RollbackAction(key, _keyspace.Get(key))).ToArray());
        }
    }

    internal void RestoreTransactionUndo(TableTransactionUndo undo)
    {
        lock (_sync)
        {
            if (undo.Generation != Generation || !undo.SchemaFingerprint.AsSpan().SequenceEqual(
                    TableStoreMaintenanceFile.ComputeSchemaFingerprint(_schema)))
                throw new InvalidDataException($"table '{_schema.Name}' 的事务恢复 schema 或 generation 不匹配。");
            _keyspace.ApplyBatch(undo.Actions.Select(static action => action.Value is null
                ? KvBatchMutation.Delete(action.Key) : KvBatchMutation.Put(action.Key, action.Value)).ToArray());
            _keyspace.SyncWalForMaintenance();
            _rowCount = _keyspace.CountPrefix([(byte)'r']);
        }
    }

    internal void SyncTransactionWal() => _keyspace.SyncWalForMaintenance();

    internal void InvalidateTransaction(Exception exception)
    {
        lock (_sync) _transactionFailure = exception;
    }

    /// <summary>
    /// 按主键读取一行。
    /// </summary>
    /// <param name="primaryKeyValues">主键值。</param>
    /// <returns>找到时返回行；否则返回 null。</returns>
    public TableRow? GetByPrimaryKey(IReadOnlyList<object?> primaryKeyValues)
    {
        ArgumentNullException.ThrowIfNull(primaryKeyValues);
        long lockWait = SonnetDbMeter.StartLockWaitTiming();
        using (AcquireReadLock())
        {
            SonnetDbMeter.RecordTableStoreLockWait(lockWait);
            ThrowIfDisposedLocked();
            TableSchema schema = _schema;
            Interlocked.Increment(ref _primaryKeyLookupCount);
            RecordSerializableReadLocked();

            byte[] key = TableKeyCodec.EncodePrimaryKeyValues(schema, primaryKeyValues);
            byte[] rowKey = TableIndexCodec.EncodePrimaryRowKey(key);
            KvEntry? payload = _keyspace.GetEntry(rowKey);
            return payload is null
                ? null
                : new TableRow(TableRowCodec.Decode(schema, payload.Value.Span), key);
        }
    }

    /// <summary>在调用方持有的稳定读快照内按主键读取一行。</summary>
    internal TableRow? GetByPrimaryKey(
        KvReadSnapshot snapshot,
        TableSchema schema,
        IReadOnlyList<object?> primaryKeyValues)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(primaryKeyValues);
        byte[] key = TableKeyCodec.EncodePrimaryKeyValues(schema, primaryKeyValues);
        return GetByEncodedPrimaryKey(snapshot, schema, key);
    }

    /// <summary>在调用方持有的稳定读快照内按已编码主键读取一行。</summary>
    internal TableRow? GetByEncodedPrimaryKey(
        KvReadSnapshot snapshot,
        TableSchema schema,
        byte[] primaryKey)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(primaryKey);
        Interlocked.Increment(ref _primaryKeyLookupCount);

        byte[] rowKey = TableIndexCodec.EncodePrimaryRowKey(primaryKey);
        KvEntry? payload = snapshot.GetEntry(rowKey);
        return payload is null
            ? null
            : new TableRow(TableRowCodec.Decode(schema, payload.Value.Span), primaryKey);
    }

    /// <summary>
    /// 在同一个稳定读快照内按已编码主键批量读取，保持输入键顺序并跳过未命中项。
    /// </summary>
    /// <param name="plannedSchema">物理主键编码使用的表结构，必须与读取快照一致。</param>
    /// <param name="primaryKeys">已完成类型转换、物理编码和去重的完整主键。</param>
    /// <param name="limit">最多返回的有效行数；为空表示读取全部命中。</param>
    /// <returns>按输入键顺序排列的命中行。</returns>
    internal IReadOnlyList<TableRow> GetByEncodedPrimaryKeys(
        TableSchema plannedSchema,
        IReadOnlyList<byte[]> primaryKeys,
        int? limit = null)
    {
        ArgumentNullException.ThrowIfNull(plannedSchema);
        ArgumentNullException.ThrowIfNull(primaryKeys);
        Interlocked.Increment(ref _multiGetCount);

        using TableReadSnapshot tableSnapshot = AcquireTableReadSnapshot();
        TableSchema schema = tableSnapshot.Schema;
        if (schema.PrimaryKey.Count == 0 || !ReferenceEquals(schema, plannedSchema))
            throw new InvalidOperationException("批量主键点读要求存在主键且表结构与规划时一致。");

        int take = limit ?? int.MaxValue;
        if (primaryKeys.Count == 0 || take <= 0)
            return [];

        var rows = new List<TableRow>(Math.Min(primaryKeys.Count, take));
        foreach (byte[] primaryKey in primaryKeys)
        {
            if (rows.Count >= take)
                break;

            if (GetByEncodedPrimaryKey(tableSnapshot.Snapshot, schema, primaryKey) is { } row)
                rows.Add(row);
        }

        return rows;
    }

    /// <summary>
    /// 删除主键对应的行。
    /// </summary>
    /// <param name="primaryKeyValues">主键值。</param>
    /// <returns>存在并删除时返回 true。</returns>
    public bool DeleteByPrimaryKey(IReadOnlyList<object?> primaryKeyValues)
    {
        return RunRowLocked(() =>
        {

            lock (_sync)
            {
                var schema = _schema;
                byte[] key = TableKeyCodec.EncodePrimaryKeyValues(schema, primaryKeyValues);
                byte[] rowKey = TableIndexCodec.EncodePrimaryRowKey(key);
                var oldRow = TryGetByRowKeyLocked(schema, rowKey);
                if (oldRow is null)
                    return false;

                ApplyMutationLocked(schema, TableMutationOperation.Delete(rowKey, oldRow));
                _rowCount--;
                return true;
            }
        });
    }

    /// <summary>切换到底层 KV 的新 generation，并返回被清空的关系行数。</summary>
    internal (int Rows, KvClearResult Clear) Truncate()
    {
        lock (_sync)
        {
            EnsureNoOnlineIndexBuild();
            int rows = _rowCount;
            KvClearResult result = _keyspace.Clear();
            _rowCount = 0;
            _statistics = null;
            _statisticsLoadFailureReason = null;
            return (rows, result);
        }
    }

    internal int CleanupPendingFiles(int maxFiles) => _keyspace.CleanupPendingFiles(maxFiles);

    internal KvCleanupRoundResult CleanupPendingFilesWithResult(int maxFiles)
        => _keyspace.CleanupPendingFilesWithResult(maxFiles);

    /// <summary>
    /// 扫描当前表的所有行，按主键字节序升序返回。
    /// </summary>
    /// <param name="limit">最多返回行数。</param>
    public IReadOnlyList<TableRow> Scan(int? limit = null)
    {
        return EnumerateScan(limit).ToArray();
    }

    /// <summary>
    /// 按主键顺序惰性扫描关系表。每次只保留一个 KV 页，调用方停止枚举时立即释放快照。
    /// </summary>
    /// <param name="limit">最多返回的行数；为空表示扫描到末尾。</param>
    /// <returns>按主键升序排列的关系行序列。</returns>
    internal IEnumerable<TableRow> EnumerateScan(int? limit = null)
    {
        if (limit is <= 0)
            yield break;

        using TableReadSnapshot tableSnapshot = AcquireTableReadSnapshot();
        foreach (TableRow row in EnumerateScan(
            tableSnapshot.Snapshot,
            tableSnapshot.Schema,
            limit))
        {
            yield return row;
        }
    }

    /// <summary>在调用方持有的稳定读快照内按主键顺序惰性扫描关系行。</summary>
    internal IEnumerable<TableRow> EnumerateScan(
        KvReadSnapshot snapshot,
        TableSchema schema,
        int? limit = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(schema);
        Interlocked.Increment(ref _fullScanCount);
        if (limit is <= 0)
            yield break;

        using var cursor = snapshot.OpenRangeCursor(new KvRangeScanOptions
        {
            Prefix = new byte[] { (byte)'r' },
            PageSize = 256,
        });

        int emitted = 0;
        while (!cursor.IsExhausted && (limit is null || emitted < limit.Value))
        {
            IReadOnlyList<KvEntry> page = cursor.ReadNextPage();
            if (page.Count == 0)
                yield break;

            foreach (var entry in page)
            {
                if (limit is int && emitted >= limit.Value)
                    yield break;

                var primaryKey = TableIndexCodec.DecodePrimaryKeyFromRowKey(entry.Key);
                emitted++;
                RowDecodedTestHook?.Invoke(emitted);
                yield return new TableRow(
                    TableRowCodec.Decode(schema, entry.Value.Span),
                    primaryKey.ToArray());
            }
        }
    }

    /// <summary>
    /// 按完整二级索引等值键读取候选行。
    /// </summary>
    /// <param name="index">索引声明。</param>
    /// <param name="indexColumnValues">与索引列数量一致的等值谓词。</param>
    /// <param name="limit">最多返回行数。</param>
    public IReadOnlyList<TableRow> GetByIndex(TableIndex index, IReadOnlyList<object?> indexColumnValues, int? limit = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(indexColumnValues);
        if (indexColumnValues.Count != index.Columns.Count)
            throw new ArgumentException("索引值数量与索引列数量不一致。", nameof(indexColumnValues));

        if (limit is not <= 0 && TryReadUniqueIndexPoint(index, indexColumnValues, covered: false, out var pointRow))
            return pointRow is null ? [] : [pointRow];

        using TableReadSnapshot tableSnapshot = AcquireTableReadSnapshot();
        return EnumerateByIndexPrefix(
            tableSnapshot.Snapshot,
            tableSnapshot.Schema,
            index,
            indexColumnValues,
            limit).ToArray();
    }

    /// <summary>
    /// 在同一个一致读取窗口内批量探测已编码的二级索引前缀，保持输入键及索引项顺序。
    /// </summary>
    /// <param name="index">普通二级索引。</param>
    /// <param name="lookupPrefixes">已完成类型转换、物理编码和去重的索引查找前缀。</param>
    /// <param name="uniquePointLookup">每个查找前缀是否覆盖完整唯一索引键。</param>
    /// <param name="limit">最多返回的有效行数；为空表示读取全部命中。</param>
    /// <returns>批量索引探测命中的候选行。</returns>
    internal IReadOnlyList<TableRow> GetByEncodedIndexPrefixes(
        TableIndex index,
        IReadOnlyList<byte[]> lookupPrefixes,
        bool uniquePointLookup,
        int? limit = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(lookupPrefixes);
        Interlocked.Increment(ref _multiGetCount);

        if (uniquePointLookup && index.IsUnique && string.IsNullOrWhiteSpace(index.JsonPath))
            return ReadUniqueIndexPoints(index, lookupPrefixes, limit);

        using TableReadSnapshot tableSnapshot = AcquireTableReadSnapshot();
        TableSchema schema = tableSnapshot.Schema;
        if (!string.IsNullOrWhiteSpace(index.JsonPath) || (uniquePointLookup && !index.IsUnique))
        {
            throw new InvalidOperationException(
                "批量二级索引点读要求普通索引，且完整键点读只能用于唯一索引。");
        }

        int take = limit ?? int.MaxValue;
        if (take <= 0 || lookupPrefixes.Count == 0)
            return [];

        var rows = new List<TableRow>(Math.Min(lookupPrefixes.Count, take));
        foreach (byte[] prefix in lookupPrefixes)
        {
            if (rows.Count >= take)
                break;

            foreach (TableRow row in EnumerateByEncodedIndexPrefix(
                tableSnapshot.Snapshot,
                schema,
                index,
                prefix,
                uniquePointLookup,
                take - rows.Count))
            {
                rows.Add(row);
            }
        }

        return rows;
    }

    /// <summary>
    /// 按联合二级索引的连续首列等值前缀读取候选行。
    /// </summary>
    /// <param name="index">索引声明。</param>
    /// <param name="indexColumnValues">从索引首列开始连续匹配的等值谓词值。</param>
    /// <param name="limit">最多返回行数。</param>
    /// <returns>索引中命中该前缀的候选行。</returns>
    public IReadOnlyList<TableRow> GetByIndexPrefix(
        TableIndex index,
        IReadOnlyList<object?> indexColumnValues,
        int? limit = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(indexColumnValues);
        if (indexColumnValues.Count == 0 || indexColumnValues.Count > index.Columns.Count)
        {
            throw new ArgumentException(
                "索引前缀值必须从首列开始连续提供，且不能超过索引列数量。",
                nameof(indexColumnValues));
        }

        if (limit is not <= 0 && TryReadUniqueIndexPoint(index, indexColumnValues, covered: false, out var pointRow))
            return pointRow is null ? [] : [pointRow];

        using TableReadSnapshot tableSnapshot = AcquireTableReadSnapshot();
        return EnumerateByIndexPrefix(
            tableSnapshot.Snapshot,
            tableSnapshot.Schema,
            index,
            indexColumnValues,
            limit).ToArray();
    }

    /// <summary>
    /// 按二级索引前缀惰性读取候选行，使用同一 KV 快照完成索引项和回表读取。
    /// </summary>
    /// <param name="index">索引声明。</param>
    /// <param name="indexColumnValues">从索引首列开始连续匹配的等值谓词值。</param>
    /// <param name="limit">最多返回的有效行数。</param>
    /// <returns>按索引键顺序返回的候选行。</returns>
    internal IEnumerable<TableRow> EnumerateByIndexPrefix(
        TableIndex index,
        IReadOnlyList<object?> indexColumnValues,
        int? limit = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(indexColumnValues);

        if (limit is not <= 0 && TryReadUniqueIndexPoint(index, indexColumnValues, covered: false, out var pointRow))
        {
            if (pointRow is not null)
                yield return pointRow;
            yield break;
        }

        using TableReadSnapshot tableSnapshot = AcquireTableReadSnapshot();
        foreach (var row in EnumerateByIndexPrefix(
            tableSnapshot.Snapshot,
            tableSnapshot.Schema,
            index,
            indexColumnValues,
            limit))
            yield return row;
    }

    /// <summary>
    /// 对普通索引等值前缀或范围执行 index-only scan。返回行只填充索引列，
    /// 调用方必须证明谓词和所需列均被该索引覆盖。
    /// </summary>
    /// <param name="index">覆盖所需列的普通二级索引。</param>
    /// <param name="indexColumnValues">索引连续等值前缀。</param>
    /// <param name="range">等值前缀后的范围约束。</param>
    /// <param name="limit">最多返回的索引行数。</param>
    /// <param name="cancellationToken">取消查询的令牌。</param>
    /// <param name="descending">范围列按逻辑降序扫描，独立于索引声明方向。</param>
    internal IEnumerable<TableRow> EnumerateCoveredIndex(
        TableIndex index,
        IReadOnlyList<object?> indexColumnValues,
        TableIndexRange? range = null,
        int? limit = null,
        CancellationToken cancellationToken = default,
        bool descending = false)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(indexColumnValues);
        if (!string.IsNullOrWhiteSpace(index.JsonPath)
            || indexColumnValues.Count > index.Columns.Count)
        {
            throw new ArgumentException("Index-only scan 需要普通索引的连续等值前缀。", nameof(indexColumnValues));
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (limit is <= 0)
            yield break;

        if (range is null && TryReadUniqueIndexPoint(index, indexColumnValues, covered: true, out var pointRow))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pointRow is not null)
                yield return pointRow;
            yield break;
        }

        using TableReadSnapshot tableSnapshot = AcquireTableReadSnapshot();
        if (range is not null
            && (indexColumnValues.Count >= index.Columns.Count
                || !string.Equals(index.Columns[indexColumnValues.Count], range.Column.Name, StringComparison.Ordinal)
                || range.Column.DataType is not (TableColumnType.Int64 or TableColumnType.DateTime or TableColumnType.DateTime2)))
        {
            throw new ArgumentException("范围列必须是索引等值前缀后的 Int64、DATETIME 或 DATETIME2 列。", nameof(range));
        }
        byte[] prefix = TableIndexCodec.EncodeLookupPrefix(
            index,
            indexColumnValues,
            tableSnapshot.Schema)
            ?? throw new InvalidOperationException($"索引 '{index.Name}' 的等值键无法编码。");
        byte[] indexNamePrefix = TableIndexCodec.EncodeLookupPrefix(index, [], tableSnapshot.Schema)!;
        IReadOnlyList<TableIndexKeyRange> keyRanges = range is null
            ? [new(prefix, TableIndexCodec.GetPrefixSuccessor(prefix))]
            : BuildSignedKeyRanges(index, indexColumnValues, range, tableSnapshot.Schema);
        int emitted = 0;
        for (int rangeIndex = 0; rangeIndex < keyRanges.Count && (limit is null || emitted < limit.Value); rangeIndex++)
        {
            TableIndexKeyRange keyRange = descending ? keyRanges[keyRanges.Count - 1 - rangeIndex] : keyRanges[rangeIndex];
            using var cursor = tableSnapshot.Snapshot.OpenRangeCursor(new KvRangeScanOptions
            {
                Prefix = prefix,
                StartInclusive = keyRange.StartInclusive,
                EndExclusive = keyRange.EndExclusive,
                Descending = range is not null && (descending ^ index.IsDescending(indexColumnValues.Count)),
                PageSize = limit is int take ? Math.Min(256, take - emitted) : 256,
            });
            while (!cursor.IsExhausted && (limit is null || emitted < limit.Value))
            {
                IReadOnlyList<KvEntry> page = cursor.ReadNextPage(cancellationToken);
                if (page.Count == 0)
                    break;
                foreach (KvEntry entry in page)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (limit is int && emitted >= limit.Value)
                        yield break;
                    object?[] values = TableIndexCodec.DecodeCoveredValues(
                        index, tableSnapshot.Schema, entry.Key.Span, entry.Value.Span, indexNamePrefix);
                    emitted++;
                    yield return new TableRow(values, TableIndexCodec.DecodeIndexPrimaryKey(index, entry.Value.Span).ToArray());
                }
            }
        }
    }

    /// <summary>在调用方持有的稳定读快照内按二级索引前缀惰性读取候选行。</summary>
    internal IEnumerable<TableRow> EnumerateByIndexPrefix(
        KvReadSnapshot snapshot,
        TableSchema schema,
        TableIndex index,
        IReadOnlyList<object?> indexColumnValues,
        int? limit = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(indexColumnValues);

        byte[] prefix = TableIndexCodec.EncodeLookupPrefix(index, indexColumnValues, schema)
            ?? throw new InvalidOperationException($"索引 '{index.Name}' 的等值前缀无法编码。");
        foreach (TableRow row in EnumerateByEncodedIndexPrefix(
            snapshot,
            schema,
            index,
            prefix,
            uniquePointLookup: index.IsUnique && indexColumnValues.Count == index.Columns.Count,
            limit))
        {
            yield return row;
        }
    }

    /// <summary>在调用方持有的稳定读快照内按已编码二级索引前缀惰性读取候选行。</summary>
    internal IEnumerable<TableRow> EnumerateByEncodedIndexPrefix(
        KvReadSnapshot snapshot,
        TableSchema schema,
        TableIndex index,
        byte[] prefix,
        bool uniquePointLookup,
        int? limit = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(prefix);

        if (limit is <= 0)
            yield break;
        if (uniquePointLookup)
        {
            if (!index.IsUnique)
                throw new InvalidOperationException("完整索引键点读只能用于唯一索引。");

            KvEntry? entry = snapshot.GetEntry(prefix);
            if (entry is not null)
            {
                byte[] rowKey = TableIndexCodec.EncodePrimaryRowKey(TableIndexCodec.DecodeIndexPrimaryKey(index, entry.Value.Span));
                KvEntry? payload = snapshot.GetEntry(rowKey);
                if (payload is not null)
                {
                    RowDecodedTestHook?.Invoke(1);
                    yield return new TableRow(
                        TableRowCodec.Decode(schema, payload.Value.Span),
                        TableIndexCodec.DecodeIndexPrimaryKey(index, entry.Value.Span).ToArray());
                }
            }
            yield break;
        }

        using var cursor = snapshot.OpenRangeCursor(new KvRangeScanOptions
        {
            Prefix = prefix,
            PageSize = 256,
        });

        int emitted = 0;
        while (!cursor.IsExhausted && (limit is null || emitted < limit.Value))
        {
            IReadOnlyList<KvEntry> page = cursor.ReadNextPage();
            if (page.Count == 0)
                yield break;

            foreach (var entry in page)
            {
                if (limit is int && emitted >= limit.Value)
                    yield break;

                byte[] rowKey = TableIndexCodec.EncodePrimaryRowKey(TableIndexCodec.DecodeIndexPrimaryKey(index, entry.Value.Span));
                var payload = snapshot.GetEntry(rowKey);
                if (payload is null)
                    continue;

                emitted++;
                RowDecodedTestHook?.Invoke(emitted);
                yield return new TableRow(
                    TableRowCodec.Decode(schema, payload.Value.Span),
                    TableIndexCodec.DecodeIndexPrimaryKey(index, entry.Value.Span).ToArray());
            }
        }
    }

    /// <summary>
    /// 按范围索引的物理区间惰性读取候选行；不改变范围值的逻辑排序语义。
    /// </summary>
    /// <param name="index">普通联合索引。</param>
    /// <param name="equalityPrefixValues">索引连续等值前缀。</param>
    /// <param name="range">范围列约束。</param>
    /// <param name="limit">最多返回的有效行数。</param>
    /// <returns>按索引范围物理顺序返回的候选行。</returns>
    internal IEnumerable<TableRow> EnumerateByIndexRange(
        TableIndex index,
        IReadOnlyList<object?> equalityPrefixValues,
        TableIndexRange range,
        int? limit = null,
        bool descending = false)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(equalityPrefixValues);
        ArgumentNullException.ThrowIfNull(range);

        using TableReadSnapshot tableSnapshot = AcquireTableReadSnapshot();
        foreach (var row in EnumerateByIndexRange(
            tableSnapshot.Snapshot,
            tableSnapshot.Schema,
            index,
            equalityPrefixValues,
            range,
            limit,
            descending))
        {
            yield return row;
        }
    }

    /// <summary>在调用方持有的稳定读快照内按范围索引惰性读取候选行。</summary>
    internal IEnumerable<TableRow> EnumerateByIndexRange(
        KvReadSnapshot snapshot,
        TableSchema schema,
        TableIndex index,
        IReadOnlyList<object?> equalityPrefixValues,
        TableIndexRange range,
        int? limit = null,
        bool descending = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(equalityPrefixValues);
        ArgumentNullException.ThrowIfNull(range);

        if (!string.IsNullOrWhiteSpace(index.JsonPath)
            || equalityPrefixValues.Count >= index.Columns.Count)
        {
            throw new ArgumentException("范围扫描要求普通联合索引仍有一个未绑定的下一列。", nameof(equalityPrefixValues));
        }

        var expectedColumn = schema.TryGetColumn(index.Columns[equalityPrefixValues.Count])
            ?? throw new InvalidOperationException($"索引 '{index.Name}' 引用了未知列。");
        if (!string.Equals(expectedColumn.Name, range.Column.Name, StringComparison.Ordinal)
            || expectedColumn.DataType is not (TableColumnType.Int64 or TableColumnType.DateTime or TableColumnType.DateTime2))
        {
            throw new ArgumentException("范围列必须是索引等值前缀后的 Int64、DATETIME 或 DATETIME2 列。", nameof(range));
        }

        int take = limit ?? int.MaxValue;
        if (take <= 0)
            yield break;
        RangeScanLimitTestHook?.Invoke(take);

        byte[] prefix = TableIndexCodec.EncodeLookupPrefix(index, equalityPrefixValues, schema)
            ?? throw new InvalidOperationException($"索引 '{index.Name}' 的等值前缀无法编码。");
        IReadOnlyList<TableIndexKeyRange> keyRanges = BuildSignedKeyRanges(
            index,
            equalityPrefixValues,
            range,
            schema);
        int emitted = 0;
        for (int rangeIndex = 0; rangeIndex < keyRanges.Count; rangeIndex++)
        {
            TableIndexKeyRange keyRange = descending
                ? keyRanges[keyRanges.Count - 1 - rangeIndex]
                : keyRanges[rangeIndex];
            using var cursor = snapshot.OpenRangeCursor(new KvRangeScanOptions
            {
                Prefix = prefix,
                StartInclusive = keyRange.StartInclusive,
                EndExclusive = keyRange.EndExclusive,
                Descending = descending ^ index.IsDescending(equalityPrefixValues.Count),
                PageSize = 256,
            });

            while (!cursor.IsExhausted && emitted < take)
            {
                IReadOnlyList<KvEntry> page = cursor.ReadNextPage();
                if (page.Count == 0)
                    break;

                foreach (var entry in page)
                {
                    if (emitted >= take)
                        yield break;

                    byte[] rowKey = TableIndexCodec.EncodePrimaryRowKey(TableIndexCodec.DecodeIndexPrimaryKey(index, entry.Value.Span));
                    var payload = snapshot.GetEntry(rowKey);
                    if (payload is null)
                        continue;

                    emitted++;
                    RowDecodedTestHook?.Invoke(emitted);
                    yield return new TableRow(
                        TableRowCodec.Decode(schema, payload.Value.Span),
                        TableIndexCodec.DecodeIndexPrimaryKey(index, entry.Value.Span).ToArray());
                }
            }
        }
    }

    /// <summary>
    /// 按联合二级索引的连续等值前缀和下一列 Int64/DATETIME 范围读取候选行。
    /// 返回顺序是范围列的逻辑升序，不受现有 signed big-endian 物理排序跨零影响。
    /// </summary>
    internal IReadOnlyList<TableRow> GetByIndexRange(
        TableIndex index,
        IReadOnlyList<object?> equalityPrefixValues,
        TableIndexRange range,
        int? limit = null,
        bool descending = false)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(equalityPrefixValues);
        ArgumentNullException.ThrowIfNull(range);
        return EnumerateByIndexRange(
            index,
            equalityPrefixValues,
            range,
            limit,
            descending).ToArray();
    }

    /// <summary>
    /// 按范围索引顺序读取至少指定数量的有效行，并继续到该范围值的完整并列组结束。
    /// 每页使用上一页末尾索引键续读，避免为扩展并列组而反复从范围起点扫描。
    /// </summary>
    /// <param name="index">已选中的普通二级索引。</param>
    /// <param name="equalityPrefixValues">索引连续等值前缀。</param>
    /// <param name="range">等值前缀后范围列的边界。</param>
    /// <param name="candidateLimit">SQL OFFSET 加 LIMIT 得到的候选行数。</param>
    /// <param name="descending">按范围值降序读取；并列组仍由 SQL 层校正排序。</param>
    /// <param name="cancellationToken">查询取消或墙钟超时令牌。</param>
    /// <returns>包含分页边界范围值完整并列组的候选行。</returns>
    internal IReadOnlyList<TableRow> GetByIndexRangeThroughValueGroup(
        TableIndex index,
        IReadOnlyList<object?> equalityPrefixValues,
        TableIndexRange range,
        int candidateLimit,
        bool descending = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(equalityPrefixValues);
        ArgumentNullException.ThrowIfNull(range);
        if (candidateLimit <= 0)
            return [];

        using TableReadSnapshot tableSnapshot = AcquireTableReadSnapshot();
        TableSchema schema = tableSnapshot.Schema;
        if (!string.IsNullOrWhiteSpace(index.JsonPath)
            || equalityPrefixValues.Count >= index.Columns.Count)
        {
            throw new ArgumentException("范围扫描要求普通联合索引仍有一个未绑定的下一列。", nameof(equalityPrefixValues));
        }

        var expectedColumn = schema.TryGetColumn(index.Columns[equalityPrefixValues.Count])
            ?? throw new InvalidOperationException($"索引 '{index.Name}' 引用了未知列 '{index.Columns[equalityPrefixValues.Count]}'。");
        if (!string.Equals(expectedColumn.Name, range.Column.Name, StringComparison.Ordinal)
            || expectedColumn.DataType is not (TableColumnType.Int64 or TableColumnType.DateTime or TableColumnType.DateTime2))
        {
            throw new ArgumentException("范围列必须是索引等值前缀后的 Int64、DATETIME 或 DATETIME2 列。", nameof(range));
        }

        byte[] prefix = TableIndexCodec.EncodeLookupPrefix(index, equalityPrefixValues, schema)
            ?? throw new InvalidOperationException($"索引 '{index.Name}' 的等值前缀无法编码。");
        var rows = new List<TableRow>();
        object? boundaryValue = null;
        bool boundaryReached = false;
        int pageLimit = candidateLimit == int.MaxValue ? int.MaxValue : candidateLimit + 1;

        IReadOnlyList<TableIndexKeyRange> keyRanges = BuildSignedKeyRanges(index, equalityPrefixValues, range, schema);
        for (int rangeIndex = 0; rangeIndex < keyRanges.Count; rangeIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TableIndexKeyRange keyRange = descending
                ? keyRanges[keyRanges.Count - 1 - rangeIndex]
                : keyRanges[rangeIndex];
            byte[] afterKey = [];
            bool rangeExhausted = false;
            // 页容量饱和倍增，32 页足以覆盖 Int32 大小的索引；超过边界明确失败，避免无界续页。
            for (int pageNumber = 0; pageNumber < 32; pageNumber++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RangeScanLimitTestHook?.Invoke(pageLimit);
                RangeScanContinuationTestHook?.Invoke(afterKey.Length != 0);
                using KvRangeCursor cursor = tableSnapshot.Snapshot.OpenRangeCursor(new KvRangeScanOptions
                {
                    Prefix = prefix,
                    StartInclusive = keyRange.StartInclusive,
                    EndExclusive = keyRange.EndExclusive,
                    AfterKey = afterKey,
                    Descending = descending ^ index.IsDescending(equalityPrefixValues.Count),
                    PageSize = pageLimit,
                    MaxPageBytes = RangeScanPageByteLimitTestOverride ?? int.MaxValue,
                });
                IReadOnlyList<KvEntry> entries = cursor.ReadNextPage(cancellationToken);
                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    TableRow? row = TryMaterializeIndexEntry(tableSnapshot.Snapshot, schema, entry, cancellationToken);
                    if (row is null)
                        continue;

                    object? rangeValue = row.Values[range.Column.Ordinal];
                    if (!boundaryReached)
                    {
                        rows.Add(row);
                        if (rows.Count == candidateLimit)
                        {
                            boundaryValue = rangeValue;
                            boundaryReached = true;
                        }

                        continue;
                    }

                    if (!RangeValuesEqual(boundaryValue, rangeValue))
                        return rows;

                    rows.Add(row);
                }

                // 不足一页也可能只是字节预算截页，必须由游标确认范围耗尽。
                if (cursor.IsExhausted)
                {
                    rangeExhausted = true;
                    break;
                }

                afterKey = entries[^1].Key.ToArray();
                pageLimit = DoubleRangeScanPageLimit(pageLimit);
            }
            if (!rangeExhausted)
                throw new InvalidOperationException("范围并列组续页超过有界读取次数，查询未返回截断结果。");
        }

        return rows;
    }

    /// <summary>
    /// 以饱和倍增扩展范围页大小，使超大并列组只被顺序读取一次。
    /// </summary>
    private static int DoubleRangeScanPageLimit(int pageLimit)
        => pageLimit >= int.MaxValue / 2 ? int.MaxValue : pageLimit * 2;

    /// <summary>
    /// 比较范围列值；DATETIME 统一到 UTC ticks，避免 Kind 差异拆分同一时刻的并列组。
    /// </summary>
    private static bool RangeValuesEqual(object? left, object? right)
        => left is DateTime leftTime && right is DateTime rightTime
            ? leftTime.ToUniversalTime().Ticks == rightTime.ToUniversalTime().Ticks
            : Equals(left, right);

    /// <summary>
    /// 把 signed big-endian 的物理顺序拆成负数、非负数两个逻辑升序区间。
    /// </summary>
    private static IReadOnlyList<TableIndexKeyRange> BuildSignedKeyRanges(
        TableIndex index,
        IReadOnlyList<object?> equalityPrefixValues,
        TableIndexRange range,
        TableSchema schema)
    {
        var ranges = new List<TableIndexKeyRange>(2);
        TryAddSignedSegment(long.MinValue, -1, index, equalityPrefixValues, range, schema, ranges);
        TryAddSignedSegment(0, long.MaxValue, index, equalityPrefixValues, range, schema, ranges);
        return ranges;
    }

    /// <summary>
    /// 求逻辑范围与一个同号区间的交集，并转换为半开物理 key 范围。
    /// </summary>
    private static void TryAddSignedSegment(
        long segmentMinimum,
        long segmentMaximum,
        TableIndex index,
        IReadOnlyList<object?> equalityPrefixValues,
        TableIndexRange range,
        TableSchema schema,
        List<TableIndexKeyRange> destination)
    {
        var lower = range.Lower is { } requestedLower && requestedLower.Value >= segmentMinimum
            ? requestedLower
            : new TableIndexRangeBound(segmentMinimum, Inclusive: true);
        var upper = range.Upper is { } requestedUpper && requestedUpper.Value <= segmentMaximum
            ? requestedUpper
            : new TableIndexRangeBound(segmentMaximum, Inclusive: true);

        if (lower.Value < segmentMinimum
            || lower.Value > segmentMaximum
            || upper.Value < segmentMinimum
            || upper.Value > segmentMaximum
            || lower.Value > upper.Value
            || (lower.Value == upper.Value && (!lower.Inclusive || !upper.Inclusive)))
        {
            return;
        }

        byte[] lowerPrefix = TableIndexCodec.EncodeRangeValuePrefix(
            index,
            equalityPrefixValues,
            lower.Value,
            schema);
        byte[] upperPrefix = TableIndexCodec.EncodeRangeValuePrefix(
            index,
            equalityPrefixValues,
            upper.Value,
            schema);
        if (index.IsDescending(equalityPrefixValues.Count))
        {
            (lowerPrefix, upperPrefix) = (upperPrefix, lowerPrefix);
            (lower, upper) = (upper, lower);
        }
        byte[] startInclusive = lower.Inclusive
            ? lowerPrefix
            : TableIndexCodec.GetPrefixSuccessor(lowerPrefix);
        byte[] endExclusive = upper.Inclusive
            ? TableIndexCodec.GetPrefixSuccessor(upperPrefix)
            : upperPrefix;
        if (SonnetDB.Kv.KvKeyComparer.Instance.Compare(startInclusive, endExclusive) < 0)
            destination.Add(new TableIndexKeyRange(startInclusive, endExclusive));
    }

    /// <summary>在稳定 KV 视图内回表物化二级索引条目，主行已删除时返回空。</summary>
    private static TableRow? TryMaterializeIndexEntry(
        KvReadSnapshot snapshot,
        TableSchema schema,
        KvEntry entry,
        CancellationToken cancellationToken = default)
    {
        byte[] primaryKey = TableIndexCodec.DecodeIndexPrimaryKey(schema, entry.Key.Span, entry.Value.Span).ToArray();
        byte[] rowKey = TableIndexCodec.EncodePrimaryRowKey(primaryKey);
        KvEntry? payload = snapshot.GetEntry(rowKey, cancellationToken);
        return payload is null
            ? null
            : new TableRow(TableRowCodec.Decode(schema, payload.Value.Span), primaryKey);
    }

    internal void ApplySchema(TableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        lock (_sync)
        {
            EnsureNoOnlineIndexBuild();
            var previous = _schema;
            TableStatistics? previousStatistics = _statistics;
            _schema = schema;
            try
            {
                RebuildIndexesLocked();
                _statistics = null;
                _statisticsLoadFailureReason = "schema_changed";
            }
            catch
            {
                _schema = previous;
                _statistics = previousStatistics;
                RebuildIndexesLocked();
                throw;
            }
        }
    }

    internal void ApplyMetadataSchema(TableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        lock (_sync)
        {
            EnsureNoOnlineIndexBuild();
            _schema = schema;
            _statistics = null;
            _statisticsLoadFailureReason = "schema_changed";
        }
    }

    internal void ValidateExistingRows(
        TableSchema schema,
        Action<TableSchema, IReadOnlyList<object?>>? validate = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        lock (_sync)
        {
            EnsureNoOnlineIndexBuild();
            byte[] afterKey = [];
            while (true)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                var entries = _keyspace.ScanPrefixAfter(
                    [(byte)'r'],
                    afterKey,
                    MaintenanceKeyPageSize);
                if (entries.Count == 0)
                    break;

                afterKey = entries[^1].Key.ToArray();
                foreach (var entry in entries)
                {
                    SqlExecutor.ThrowIfCancellationRequested();
                    var values = TableRowCodec.Decode(_schema, entry.Value.Span);
                    ValidateRow(schema, values);
                    validate?.Invoke(schema, values);
                }
            }
        }
    }

    internal Action ApplySchemaTransform(
        TableSchema schema,
        Func<TableSchema, TableRow, IReadOnlyList<object?>> transform,
        Action<TableSchema, IReadOnlyList<object?>>? validate = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(transform);
        lock (_sync)
        {
            EnsureNoOnlineIndexBuild();
            var previous = _schema;
            var originalPayloads = _keyspace.ScanPrefix(new byte[] { (byte)'r' }, int.MaxValue)
                .Select(entry => (Key: entry.Key.ToArray(), Value: entry.Value.ToArray()))
                .ToArray();
            var transformedRows = new List<(byte[] Key, byte[] Value)>(originalPayloads.Length);
            bool startsAutoIncrement = previous.AutoIncrementColumn is null
                && schema.AutoIncrementColumn is { };
            byte[]? priorAutoIncrementState = startsAutoIncrement
                ? _keyspace.Get(_autoIncrementStateKey) : null;
            long autoIncrementHighWater = 0;
            var payloadsApplied = false;

            try
            {
                foreach (var entry in originalPayloads)
                {
                    var primaryKey = TableIndexCodec.DecodePrimaryKeyFromRowKey(entry.Key).ToArray();
                    var row = new TableRow(TableRowCodec.Decode(previous, entry.Value.AsSpan()), primaryKey);
                    var values = transform(previous, row);
                    ValidateRow(schema, values);
                    validate?.Invoke(schema, values);
                    if (startsAutoIncrement)
                    {
                        var column = schema.AutoIncrementColumn!;
                        autoIncrementHighWater = Math.Max(
                            autoIncrementHighWater,
                            ToAutoIncrementValue(values[column.Ordinal]!, column.Name));
                    }

                    var transformedPrimaryKey = schema.PrimaryKey.Count == 0
                        ? primaryKey : TableKeyCodec.EncodePrimaryKey(schema, values);
                    if (!transformedPrimaryKey.AsSpan().SequenceEqual(primaryKey))
                        throw new InvalidOperationException("ALTER TABLE 当前不支持改变 PRIMARY KEY 值或列定义。");

                    transformedRows.Add((entry.Key, TableRowCodec.Encode(schema, values)));
                }

                var mutations = transformedRows
                    .Select(static row => KvBatchMutation.Put(row.Key, row.Value))
                    .ToList();
                if (startsAutoIncrement)
                {
                    Span<byte> highWater = stackalloc byte[sizeof(long)];
                    BinaryPrimitives.WriteInt64LittleEndian(highWater, autoIncrementHighWater);
                    mutations.Add(KvBatchMutation.Put(_autoIncrementStateKey, highWater.ToArray()));
                }
                _keyspace.ApplyBatch(mutations);
                payloadsApplied = true;

                _schema = schema;
                RebuildIndexesLocked();
                return () => RestoreSchemaTransform(previous, originalPayloads, startsAutoIncrement, priorAutoIncrementState);
            }
            catch
            {
                if (payloadsApplied)
                {
                    foreach (var entry in originalPayloads)
                        _keyspace.Put(entry.Key, entry.Value);
                    RestoreAutoIncrementState(startsAutoIncrement, priorAutoIncrementState);
                    _schema = previous;
                    RebuildIndexesLocked();
                }
                throw;
            }
        }
    }

    private void RestoreSchemaTransform(
        TableSchema schema,
        IReadOnlyList<(byte[] Key, byte[] Value)> payloads,
        bool restoreAutoIncrementState,
        byte[]? priorAutoIncrementState)
    {
        lock (_sync)
        {
            foreach (var entry in payloads)
                _keyspace.Put(entry.Key, entry.Value);
            RestoreAutoIncrementState(restoreAutoIncrementState, priorAutoIncrementState);
            _schema = schema;
            RebuildIndexesLocked();
        }
    }

    private void RestoreAutoIncrementState(bool restore, byte[]? priorState)
    {
        if (!restore)
            return;
        if (priorState is null)
            _keyspace.Delete(_autoIncrementStateKey);
        else
            _keyspace.Put(_autoIncrementStateKey, priorState);
    }

    private void LoadStatisticsLocked()
    {
        byte[]? payload = _keyspace.Get(_statisticsStateKey);
        if (payload is null)
            return;

        try
        {
            _statistics = TableStatisticsCodec.Decode(_schema, _keyspace.Generation, payload);
            _statisticsLoadFailureReason = null;
        }
        catch (InvalidDataException)
        {
            // Statistics are rebuildable derived metadata. Keep the rowstore usable and
            // report the stable missing/corrupt source to EXPLAIN until ANALYZE repairs it.
            _statistics = null;
            _statisticsLoadFailureReason = "statistics_corrupt";
        }
    }

    private TableStatistics? GetUsableStatisticsLocked(bool includeStale)
    {
        if (_statistics is null)
            return null;
        if (_statistics.Generation != _keyspace.Generation)
            return null;
        return includeStale || !IsStatisticsStaleLocked(_statistics) ? _statistics : null;
    }

    private bool IsStatisticsStaleLocked(TableStatistics? statistics)
        => statistics is null
            || statistics.Generation != _keyspace.Generation
            || _keyspace.LastSequence > statistics.SourceSequence + 1;

    internal void Compact() => _keyspace.Compact();

    internal long CreateSnapshot() => _keyspace.CreateSnapshot();

    /// <summary>
    /// 关闭底层 KV keyspace，并在 WAL 成功同步后发布索引干净关闭令牌。
    /// </summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposing = true;
            _automaticStatisticsRefresh?.Cancellation.Cancel();

            // Snapshots own independent disk leases. Close the writer without waiting for a
            // delayed reader; _disposing prevents that reader from publishing statistics.
            long generation = _keyspace.Generation;
            long sequence = _keyspace.LastSequence;
            byte[] schemaFingerprint = TableStoreMaintenanceFile.ComputeSchemaFingerprint(_schema);
            bool shared = _keyspace.SharedStore is not null;
            if (!shared)
                _keyspace.Dispose();
            try
            {
                // 未完成在线索引或共享 WAL 故障时不发布 clean 令牌。
                if (_onlineIndexBuild is null && _keyspace.SharedStore?.Engine.Fault is null)
                {
                    TableStoreMaintenanceFile.MarkIndexesClean(
                        _keyspace,
                        generation,
                        sequence,
                        schemaFingerprint);
                }
            }
            finally
            {
                if (shared)
                    _keyspace.Dispose();
                _disposed = true;
            }
        }
    }

    private void ValidateRow(TableSchema schema, IReadOnlyList<object?> values)
    {
        DecimalDeclarationValidator.ValidateForWrite(schema, values);
        if (values.Count != schema.Columns.Count)
            throw new ArgumentException("行值数量必须与表 schema 列数量一致。", nameof(values));

        for (int i = 0; i < schema.Columns.Count; i++)
        {
            var column = schema.Columns[i];
            StringLengthValidator.Validate(column, values[i], schema.Name);
            if (values[i] is null && !column.IsNullable)
                throw new InvalidOperationException($"列 '{column.Name}' 不允许为 NULL。");
        }
    }

    private void ApplyAutoIncrementLocked(TableSchema schema, IReadOnlyList<object?[]> rows)
    {
        var column = schema.AutoIncrementColumn;
        if (column is null || rows.Count == 0)
            return;

        long current = ReadAutoIncrementStateLocked();
        bool changed = false;
        try
        {
            foreach (var values in rows)
            {
                if (values.Length != schema.Columns.Count)
                    throw new ArgumentException("行值数量必须与表 schema 列数量一致。", nameof(rows));

                ApplyAutoIncrementValue(column, values, allocateMissing: true, ref current, ref changed);
            }
        }
        finally
        {
            WriteAutoIncrementStateLocked(current, changed);
        }
    }

    private void ApplyAutoIncrementMutationsLocked(
        TableSchema schema,
        IReadOnlyList<(object?[] Values, bool AllocateMissing)> rows)
    {
        var column = schema.AutoIncrementColumn;
        if (column is null || rows.Count == 0)
            return;

        long current = ReadAutoIncrementStateLocked();
        bool changed = false;
        try
        {
            foreach (var row in rows)
            {
                if (row.Values.Length != schema.Columns.Count)
                    throw new ArgumentException("行值数量必须与表 schema 列数量一致。", nameof(rows));

                ApplyAutoIncrementValue(
                    column,
                    row.Values,
                    row.AllocateMissing,
                    ref current,
                    ref changed);
            }
        }
        finally
        {
            WriteAutoIncrementStateLocked(current, changed);
        }
    }

    private static void ApplyAutoIncrementValue(
        TableColumn column,
        object?[] values,
        bool allocateMissing,
        ref long current,
        ref bool changed)
    {
        if (values[column.Ordinal] is null)
        {
            if (!allocateMissing)
                return;

            values[column.Ordinal] = checked(current + 1);
            current = (long)values[column.Ordinal]!;
            changed = true;
            return;
        }

        long explicitValue = ToAutoIncrementValue(values[column.Ordinal]!, column.Name);
        if (explicitValue <= current)
            return;

        current = explicitValue;
        changed = true;
    }

    private void ThrowIfDisposedLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed || _disposing, this);
        if (_transactionFailure is not null)
            throw new SonnetDB.Exceptions.TableTransactionRecoveryException("关系表需要重启恢复。", _transactionFailure);
    }

    private void WriteAutoIncrementStateLocked(long current, bool changed)
    {
        if (!changed)
            return;

        RequireIdentityWrite();

        Span<byte> buffer = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, current);
        _keyspace.Put(_autoIncrementStateKey, buffer.ToArray());
    }

    private long ReadAutoIncrementStateLocked()
    {
        byte[]? payload = _keyspace.Get(_autoIncrementStateKey);
        if (payload is null)
            return 0L;
        if (payload.Length != sizeof(long))
            throw new InvalidDataException("关系表自增序列状态损坏。");
        return BinaryPrimitives.ReadInt64LittleEndian(payload);
    }

    private static long ToAutoIncrementValue(object value, string columnName)
        => value switch
        {
            byte v => v,
            sbyte v => v,
            short v => v,
            ushort v => v,
            int v => v,
            uint v => v,
            long v => v,
            ulong v => checked((long)v),
            _ => throw new InvalidOperationException($"AUTO_INCREMENT 列 '{columnName}' 只能写入整数值。"),
        };

    private TableRow? TryGetByRowKeyLocked(TableSchema schema, ReadOnlySpan<byte> rowKey)
    {
        byte[]? payload = _keyspace.Get(rowKey);
        if (payload is null)
            return null;

        var primaryKey = TableIndexCodec.DecodePrimaryKeyFromRowKey(rowKey.ToArray()).ToArray();
        return new TableRow(TableRowCodec.Decode(schema, payload), primaryKey);
    }

    private void ValidateUniqueIndexesLocked(TableSchema schema, TableMutationOperation operation)
    {
        if (operation.NewRow is null)
            return;

        foreach (var index in schema.Indexes.Where(static i => i.IsUnique))
        {
            byte[]? indexKey = TableIndexCodec.TryEncodeIndexEntryKey(
                index,
                operation.NewRow.Values,
                schema,
                operation.NewRow.PrimaryKey.Span);
            if (indexKey is null)
                continue;
            if (operation.OldRow is not null)
            {
                byte[]? oldIndexKey = TableIndexCodec.TryEncodeIndexEntryKey(
                    index,
                    operation.OldRow.Values,
                    schema,
                    operation.OldRow.PrimaryKey.Span);
                if (oldIndexKey is not null
                    && oldIndexKey.AsSpan().SequenceEqual(indexKey)
                    && operation.OldRow.PrimaryKey.Span.SequenceEqual(operation.NewRow.PrimaryKey.Span))
                {
                    continue;
                }
            }

            // 完整唯一索引键没有主键后缀；精确读取即可校验冲突，无须扫描整个覆盖层。
            byte[]? existingPrimaryKey = _keyspace.Get(indexKey);
            if (existingPrimaryKey is not null
                && (operation.OldRow is null || !TableIndexCodec.DecodeIndexPrimaryKey(index, existingPrimaryKey).SequenceEqual(operation.OldRow.PrimaryKey.Span)))
                throw UniqueViolation(schema, index);
        }
    }

    /// <summary>完整非空普通唯一索引在同一表锁内点读索引和主行，避免复制、排序全表覆盖层。</summary>
    private bool TryReadUniqueIndexPoint(
        TableIndex index,
        IReadOnlyList<object?> indexColumnValues,
        bool covered,
        out TableRow? row)
    {
        row = null;
        if (!index.IsUnique || !string.IsNullOrWhiteSpace(index.JsonPath)
            || indexColumnValues.Count != index.Columns.Count || indexColumnValues.Any(static value => value is null))
            return false;

        long lockWait = SonnetDbMeter.StartLockWaitTiming();
        lock (_sync)
        {
            SonnetDbMeter.RecordTableStoreLockWait(lockWait);
            ThrowIfDisposedLocked();
            byte[] key = TableIndexCodec.EncodeLookupPrefix(index, indexColumnValues, _schema)!;
            row = ReadUniqueIndexPointLocked(index, key, covered);
        }
        if (row is not null && !covered)
            RowDecodedTestHook?.Invoke(1);
        return true;
    }

    /// <summary>在一个表锁窗口内批量点读已编码的完整唯一索引键，保持输入键顺序和行数上限。</summary>
    private IReadOnlyList<TableRow> ReadUniqueIndexPoints(
        TableIndex index,
        IReadOnlyList<byte[]> lookupPrefixes,
        int? limit)
    {
        int take = limit ?? int.MaxValue;
        long lockWait = SonnetDbMeter.StartLockWaitTiming();
        List<TableRow> rows;
        lock (_sync)
        {
            SonnetDbMeter.RecordTableStoreLockWait(lockWait);
            ThrowIfDisposedLocked();
            rows = new List<TableRow>(Math.Max(0, Math.Min(lookupPrefixes.Count, take)));
            for (int position = 0; position < lookupPrefixes.Count && rows.Count < take; position++)
            {
                // 同表写入也持有此锁，索引与主行不会跨越一次提交读取。
                if (ReadUniqueIndexPointLocked(index, lookupPrefixes[position], covered: false) is { } row)
                    rows.Add(row);
            }
        }
        for (int position = 0; position < rows.Count; position++)
            RowDecodedTestHook?.Invoke(1);
        return rows;
    }

    /// <summary>调用方持有表锁时精确读取唯一索引；覆盖查询只解码索引，普通查询核对主行。</summary>
    private TableRow? ReadUniqueIndexPointLocked(TableIndex index, byte[] key, bool covered)
    {
        KvEntry? entry = _keyspace.GetEntry(key);
        if (entry is null)
            return null;
        // INCLUDE 索引值包含覆盖列，必须沿新版编码合同取主键，不能把整个索引值作为主键。
        byte[] primaryKey = TableIndexCodec.DecodeIndexPrimaryKey(index, entry.Value.Span).ToArray();
        if (covered)
        {
            byte[] indexNamePrefix = TableIndexCodec.EncodeLookupPrefix(index, [], _schema)!;
            return new TableRow(
                TableIndexCodec.DecodeCoveredValues(index, _schema, entry.Key.Span, entry.Value.Span, indexNamePrefix),
                primaryKey);
        }
        byte[] rowKey = TableIndexCodec.EncodePrimaryRowKey(primaryKey);
        KvEntry? payload = _keyspace.GetEntry(rowKey);
        return payload is null ? null : new TableRow(TableRowCodec.Decode(_schema, payload.Value.Span), primaryKey);
    }

    private static void ValidatePendingUniqueIndexes(
        TableSchema schema,
        TableRow row,
        Dictionary<string, string> pendingUniqueKeys)
    {
        string primaryKeyText = Convert.ToHexString(row.PrimaryKey.Span);
        foreach (var index in schema.Indexes.Where(static i => i.IsUnique))
        {
            byte[]? key = TableIndexCodec.TryEncodeIndexEntryKey(index, row.Values, schema, row.PrimaryKey.Span);
            if (key is null)
                continue;
            string scopedKey = index.Name + ":" + Convert.ToHexString(key);
            if (pendingUniqueKeys.TryGetValue(scopedKey, out var existingPrimaryKey)
                && !string.Equals(existingPrimaryKey, primaryKeyText, StringComparison.Ordinal))
            {
                throw UniqueViolation(schema, index);
            }

            pendingUniqueKeys[scopedKey] = primaryKeyText;
        }
    }

    private void ApplyMutationLocked(TableSchema schema, TableMutationOperation operation)
        => ApplyMutationsLocked(schema, [operation], applied: null);

    private void ApplyMutationsLocked(
        TableSchema schema,
        IReadOnlyList<TableMutationOperation> operations,
        List<RollbackAction>? applied)
    {
        (List<KvBatchMutation> mutations, List<RollbackAction>? rollback) = BuildMutationsLocked(schema, operations, applied is not null);
        if (mutations.Count == 0)
            return;

        // 仅重等尚未追加 WAL 的预算背压，不拆分关系批次，也不重试已开始的提交。
        _keyspace.ApplyBatchWithCheckpointBackpressure(
            mutations,
            SqlQueryResources.Current?.CancellationToken ?? default);
        if (rollback is not null)
            applied!.AddRange(rollback);
    }

    private (List<KvBatchMutation> Mutations, List<RollbackAction>? Rollback) BuildMutationsLocked(
        TableSchema schema,
        IReadOnlyList<TableMutationOperation> operations,
        bool captureRollback)
    {
        ThrowIfDisposedLocked();
        RequireRowWrites(operations);
        var desiredValues = new Dictionary<byte[], byte[]?>(KvKeyComparer.Instance);
        if (SqlTransactionContext.Current?.UsesReplacementSemantics(RowLockIdentity) == true)
        {
            desiredValues = BuildFinalMutationValues(schema, operations);
        }
        else
        {
            for (int i = 0; i < operations.Count; i++)
            {
                TableMutationOperation operation = operations[i];
                if (operation.OldRow is null && operation.NewRow is null)
                    continue;

                if (operation.OldRow is not null)
                {
                    foreach (IndexEntry indexEntry in BuildMutationIndexEntries(schema, operation.OldRow))
                        desiredValues[indexEntry.Key] = null;
                    // 旧主行、旧索引和新主行/索引统一进入同一个 WAL mutation batch，读者不会看到中间态。
                    desiredValues[operation.RowKey] = null;
                }

                if (operation.NewRow is null)
                {
                    desiredValues[operation.RowKey] = null;
                }
                else
                {
                    byte[] newRowKey = TableIndexCodec.EncodePrimaryRowKey(operation.NewRow.PrimaryKey.Span);
                    desiredValues[newRowKey] = TableRowCodec.Encode(schema, operation.NewRow.Values);
                    foreach (IndexEntry indexEntry in BuildMutationIndexEntries(schema, operation.NewRow))
                        desiredValues[indexEntry.Key] = indexEntry.Value;
                }
            }
        }

        var mutations = new List<KvBatchMutation>(desiredValues.Count);
        var rollback = captureRollback ? new List<RollbackAction>(desiredValues.Count) : null;
        foreach ((byte[] key, byte[]? desiredValue) in desiredValues)
        {
            byte[]? previous = _keyspace.Get(key);
            if (desiredValue is null)
            {
                if (previous is null)
                    continue;
                mutations.Add(KvBatchMutation.Delete(key));
            }
            else
            {
                bool isPrimaryRow = key.Length > 0 && key[0] == (byte)'r';
                if (!isPrimaryRow
                    && previous is not null
                    && previous.AsSpan().SequenceEqual(desiredValue))
                {
                    continue;
                }
                mutations.Add(KvBatchMutation.Put(key, desiredValue));
            }

            rollback?.Add(previous is null
                ? RollbackAction.Delete(key)
                : RollbackAction.Put(key, previous));
        }

        return (mutations, rollback);
    }

    private static IReadOnlyList<IndexEntry> BuildIndexEntries(TableSchema schema, TableRow row)
    {
        if (schema.Indexes.Count == 0)
            return [];

        var entries = new List<IndexEntry>(schema.Indexes.Count);
        for (int indexOrdinal = 0; indexOrdinal < schema.Indexes.Count; indexOrdinal++)
        {
            var index = schema.Indexes[indexOrdinal];
            byte[]? key = TableIndexCodec.TryEncodeIndexEntryKey(index, row.Values, schema, row.PrimaryKey.Span);
            if (key is null)
                continue;
            byte[] value = TableIndexCodec.EncodeIndexEntryValue(index, schema, row.Values, row.PrimaryKey.Span);
            entries.Add(new IndexEntry(index, indexOrdinal, key, value));
        }

        return entries;
    }

    /// <summary>按主行修复索引，并仅实例化主键和已发布及待构建索引所需列。</summary>
    private void RebuildIndexesLocked()
    {
        using var budgetScope = _keyspace.EnterIndexRebuildBudgetScope();
        bool[] materializedColumns = CreateIndexRecoveryProjectionLocked();
        int actualIndexCount;
        int expectedIndexCount;
        int addedIndexCount;
        if (_schema.Indexes.Count == 0)
        {
            actualIndexCount = _keyspace.CountPrefix([(byte)'i']);
            if (_onlineIndexBuild is not null)
                actualIndexCount -= _keyspace.CountPrefix(TableIndexCodec.EncodeLookupPrefix(_onlineIndexBuild.Index, [], _schema)!);
            expectedIndexCount = addedIndexCount = 0;
        }
        else
        {
            expectedIndexCount = RepairExpectedIndexesLocked(materializedColumns, out addedIndexCount, out actualIndexCount);
        }

        // 期望键均已校验或补齐；实际数量相等时不可能再存在额外 stale/orphan 键。
        if (checked(actualIndexCount + addedIndexCount) == expectedIndexCount)
            return;

        RemoveUnexpectedIndexesLocked(materializedColumns);
    }

    /// <summary>每次恢复按当前 schema 创建投影，包含在线索引列，防止清理时误删其有效条目。</summary>
    private bool[] CreateIndexRecoveryProjectionLocked()
    {
        var materializedColumns = new bool[_schema.Columns.Count];
        foreach (string columnName in _schema.PrimaryKey)
            materializedColumns[_schema.TryGetColumn(columnName)!.Ordinal] = true;
        foreach (TableIndex index in _schema.Indexes)
        {
            foreach (string columnName in index.Columns.Concat(index.IncludedColumns))
                materializedColumns[_schema.TryGetColumn(columnName)!.Ordinal] = true;
        }
        if (_onlineIndexBuild is { } pending)
        {
            foreach (string columnName in pending.Index.Columns.Concat(pending.Index.IncludedColumns))
                materializedColumns[_schema.TryGetColumn(columnName)!.Ordinal] = true;
        }
        return materializedColumns;
    }

    /// <summary>
    /// 单次稳定扫描全部主行，把需要修复的索引顺序写入临时 spool，扫描结束后再按页原子回放。
    /// 扫描阶段不扩张 KV overlay，内存中始终只保留一页主行及其索引。
    /// </summary>
    /// <param name="addedIndexCount">本次实际补写的缺失索引键数量。</param>
    /// <returns>当前 schema 与全部主行共同要求的索引键数量。</returns>
    private int RepairExpectedIndexesLocked(bool[] materializedColumns, out int addedIndexCount, out int actualIndexCount)
    {
        int added = 0;
        int actual = 0;
        int expectedIndexCount = 0;
        byte[]? pendingPrefix = _onlineIndexBuild is not null && _schema.TryGetIndex(_onlineIndexBuild.Index.Name) is null
            ? TableIndexCodec.EncodeLookupPrefix(_onlineIndexBuild.Index, [], _schema) : null;

        using var repairSpool = new TableIndexRepairSpool();
        // Count index keys in the same stable pass as projecting primary rows. A separate
        // prefix count can read the next large row block just to discover the prefix end.
        _keyspace.ReadStablePrefixProjectedPages<TableRow?>([], IndexRebuildRowPageSize,
            (key, value) =>
            {
                if (key.Length > 0 && key[0] == (byte)'i' && (pendingPrefix is null || !key.StartsWith(pendingPrefix)))
                    actual = checked(actual + 1);
                return key.Length > 0 && key[0] == (byte)'r'
                    ? new TableRow(TableRowCodec.DecodeProjection(_schema, value, materializedColumns),
                        TableIndexCodec.DecodePrimaryKeyFromRowKey(key.ToArray()).ToArray()) : null;
            }, rows =>
        {
            var desiredEntries = new Dictionary<byte[], DesiredIndexEntry>(KvKeyComparer.Instance);
            foreach (var row in rows)
            {
                if (row is null) continue;
                var entries = BuildIndexEntries(_schema, row);
                foreach (var entry in entries)
                {
                    TableIndex? uniqueIndex = entry.Index.IsUnique ? entry.Index : null;
                    if (desiredEntries.TryGetValue(entry.Key, out var previous))
                    {
                        if (uniqueIndex is not null
                            && !TableIndexCodec.DecodeIndexPrimaryKey(uniqueIndex, previous.Entry.Value)
                                .SequenceEqual(TableIndexCodec.DecodeIndexPrimaryKey(uniqueIndex, entry.Value)))
                        {
                            throw UniqueViolation(_schema, uniqueIndex, "无法重建索引");
                        }
                        continue;
                    }

                    desiredEntries.Add(entry.Key, new DesiredIndexEntry(entry, uniqueIndex));
                    expectedIndexCount = checked(expectedIndexCount + 1);
                }
            }

            foreach (var desired in desiredEntries.Values)
            {
                byte[]? persistedValue = _keyspace.Get(desired.Entry.Key);
                if (persistedValue is not null
                    && persistedValue.AsSpan().SequenceEqual(desired.Entry.Value))
                {
                    continue;
                }

                if (persistedValue is not null
                    && desired.UniqueIndex is { } uniqueIndex
                    && !TableIndexCodec.DecodeIndexPrimaryKey(uniqueIndex, persistedValue).SequenceEqual(TableIndexCodec.DecodeIndexPrimaryKey(uniqueIndex, desired.Entry.Value))
                    && IsLiveUniqueIndexConflictLocked(desired.Entry.Key, persistedValue, materializedColumns))
                {
                    throw UniqueViolation(_schema, uniqueIndex, "无法重建索引");
                }

                int uniqueIndexOrdinal = desired.UniqueIndex is null
                    ? -1
                    : desired.Entry.IndexOrdinal;
                repairSpool.AppendPut(
                    desired.Entry.Key,
                    desired.Entry.Value,
                    uniqueIndexOrdinal);
                if (persistedValue is null)
                    added = checked(added + 1);
            }
        });

        int mutationPageSize = _keyspace.GetIndexRebuildBatchEntryLimit(IndexRepairMutationPageSize);
        repairSpool.ReplayPages(mutationPageSize, entries => ApplyExpectedIndexRepairPageLocked(entries, materializedColumns));
        addedIndexCount = added;
        actualIndexCount = actual;
        return expectedIndexCount;
    }

    /// <summary>
    /// 原子应用一页期望索引修复，并在回放时复核跨扫描页的唯一键冲突。
    /// 前页已写入的唯一键通过持久值发现，本页重复键通过有界字典发现。
    /// </summary>
    private void ApplyExpectedIndexRepairPageLocked(
        IReadOnlyList<TableIndexRepairSpoolEntry> entries,
        bool[] materializedColumns)
    {
        var mutations = new List<KvBatchMutation>(entries.Count);
        var pendingUniqueValues = new Dictionary<byte[], byte[]>(KvKeyComparer.Instance);
        foreach (var entry in entries)
        {
            if (entry.IsDelete || entry.Value is null)
                throw new InvalidDataException("Index repair spool contains an unexpected delete record.");

            if (entry.UniqueIndexOrdinal >= 0)
            {
                if ((uint)entry.UniqueIndexOrdinal >= (uint)_schema.Indexes.Count
                    || !_schema.Indexes[entry.UniqueIndexOrdinal].IsUnique)
                {
                    throw new InvalidDataException("Index repair spool unique index ordinal is invalid.");
                }

                var uniqueIndex = _schema.Indexes[entry.UniqueIndexOrdinal];
                if (pendingUniqueValues.TryGetValue(entry.Key, out byte[]? pendingValue))
                {
                    if (!TableIndexCodec.DecodeIndexPrimaryKey(uniqueIndex, pendingValue)
                        .SequenceEqual(TableIndexCodec.DecodeIndexPrimaryKey(uniqueIndex, entry.Value)))
                        throw UniqueViolation(_schema, uniqueIndex, "无法重建索引");
                    continue;
                }

                byte[]? persistedValue = _keyspace.Get(entry.Key);
                if (persistedValue is not null
                    && persistedValue.AsSpan().SequenceEqual(entry.Value))
                {
                    continue;
                }

                if (persistedValue is not null
                    && !TableIndexCodec.DecodeIndexPrimaryKey(uniqueIndex, persistedValue).SequenceEqual(TableIndexCodec.DecodeIndexPrimaryKey(uniqueIndex, entry.Value))
                    && IsLiveUniqueIndexConflictLocked(entry.Key, persistedValue, materializedColumns))
                {
                    throw UniqueViolation(_schema, uniqueIndex, "无法重建索引");
                }

                pendingUniqueValues.Add(entry.Key, entry.Value);
            }

            mutations.Add(KvBatchMutation.Put(entry.Key, entry.Value));
        }

        if (mutations.Count > 0)
            _keyspace.ApplyIndexRebuildBatch(mutations);
    }

    /// <summary>
    /// 单次稳定扫描现有索引，把无主行、未知索引或已不符合当前主行内容的 key 写入临时 spool，
    /// 扫描结束后再按页原子删除，避免删除 tombstone 反复扩大后续分页扫描成本。
    /// </summary>
    private void RemoveUnexpectedIndexesLocked(bool[] materializedColumns)
    {
        using var deleteSpool = new TableIndexRepairSpool();
        _keyspace.ReadStablePrefixPages([(byte)'i'], MaintenanceKeyPageSize, entries =>
        {
            foreach (var entry in entries)
            {
                if (!IsCurrentIndexEntryLocked(entry, materializedColumns))
                    deleteSpool.AppendDelete(entry.Key.ToArray());
            }
        });

        int mutationPageSize = _keyspace.GetIndexRebuildBatchEntryLimit(MaintenanceKeyPageSize);
        deleteSpool.ReplayPages(mutationPageSize, ApplyUnexpectedIndexDeletePageLocked);
    }

    /// <summary>原子应用一页已确认无效的索引删除。</summary>
    private void ApplyUnexpectedIndexDeletePageLocked(
        IReadOnlyList<TableIndexRepairSpoolEntry> entries)
    {
        var mutations = new List<KvBatchMutation>(entries.Count);
        foreach (var entry in entries)
        {
            if (!entry.IsDelete || entry.Value is not null || entry.UniqueIndexOrdinal != -1)
                throw new InvalidDataException("Index repair spool contains an unexpected put record.");
            mutations.Add(KvBatchMutation.Delete(entry.Key));
        }

        if (mutations.Count > 0)
            _keyspace.ApplyIndexRebuildBatch(mutations);
    }

    /// <summary>核对一个现有索引条目是否仍由其指向的当前主行产生。</summary>
    private bool IsCurrentIndexEntryLocked(KvEntry entry, bool[] materializedColumns)
    {
        TableIndex? index = TableIndexCodec.FindIndex(_schema, entry.Key.Span);
        index ??= _onlineIndexBuild?.Index is { } pending && entry.Key.Span.StartsWith(TableIndexCodec.EncodeLookupPrefix(pending, [], _schema)) ? pending : null;
        if (index is null) return false;
        byte[] rowKey = TableIndexCodec.EncodePrimaryRowKey(TableIndexCodec.DecodeIndexPrimaryKey(index, entry.Value.Span));
        var row = _keyspace.ReadProjectedValue(rowKey, value => new TableRow(
            TableRowCodec.DecodeProjection(_schema, value, materializedColumns),
            TableIndexCodec.DecodeIndexPrimaryKey(index, entry.Value.Span).ToArray()));
        if (row is null)
            return false;
        return BuildMutationIndexEntries(_schema, row).Any(expected =>
            expected.Key.AsSpan().SequenceEqual(entry.Key.Span)
            && expected.Value.AsSpan().SequenceEqual(entry.Value.Span));
    }

    /// <summary>
    /// 判断唯一索引当前指向的另一主行是否仍真实产生同一个索引键；无主行或行值已变化均属于可修复 stale 条目。
    /// </summary>
    private bool IsLiveUniqueIndexConflictLocked(ReadOnlySpan<byte> indexKey, ReadOnlySpan<byte> persistedPrimaryKey, bool[] materializedColumns)
    {
        TableIndex index = TableIndexCodec.FindIndex(_schema, indexKey)
            ?? throw new InvalidDataException("唯一索引引用未知目录项。");
        ReadOnlySpan<byte> primaryKey = TableIndexCodec.DecodeIndexPrimaryKey(index, persistedPrimaryKey);
        byte[] rowKey = TableIndexCodec.EncodePrimaryRowKey(primaryKey);
        byte[] primaryKeyCopy = primaryKey.ToArray();
        var row = _keyspace.ReadProjectedValue(rowKey, value => new TableRow(
            TableRowCodec.DecodeProjection(_schema, value, materializedColumns), primaryKeyCopy));
        if (row is null)
            return false;
        foreach (var entry in BuildIndexEntries(_schema, row))
        {
            if (entry.Key.AsSpan().SequenceEqual(indexKey)
                && TableIndexCodec.DecodeIndexPrimaryKey(index, entry.Value).SequenceEqual(primaryKey))
            {
                return true;
            }
        }

        return false;
    }

    private void MigrateLegacyRowsLocked()
    {
        byte[] afterKey = [];
        while (true)
        {
            var keys = _keyspace.ScanKeysPrefixAfter(
                ReadOnlySpan<byte>.Empty,
                afterKey,
                MaintenanceKeyPageSize);
            if (keys.Count == 0)
                break;

            afterKey = keys[^1];
            foreach (var key in keys)
            {
                if (!TableKeyCodec.IsEncodedPrimaryKey(_schema, key))
                    continue;

                byte[]? value = _keyspace.Get(key);
                if (value is null || !IsLegacyRowEntry(_schema, key, value))
                    continue;

                byte[] rowKey = TableIndexCodec.EncodePrimaryRowKey(key);
                if (_keyspace.Get(rowKey) is null)
                    _keyspace.Put(rowKey, value);
                _keyspace.Delete(key);
            }
        }
    }

    private static bool IsLegacyRowEntry(
        TableSchema schema,
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> value)
    {
        try
        {
            var values = TableRowCodec.Decode(schema, value);
            byte[] primaryKey = TableKeyCodec.EncodePrimaryKey(schema, values);
            if (key.SequenceEqual(primaryKey))
                return true;

            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidDataException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void RollbackAppliedLocked(List<RollbackAction> applied)
    {
        if (applied.Count == 0)
            return;

        var mutations = new List<KvBatchMutation>(applied.Count);
        for (int i = applied.Count - 1; i >= 0; i--)
        {
            var action = applied[i];
            if (action.Value is null)
                mutations.Add(KvBatchMutation.Delete(action.Key));
            else
                mutations.Add(KvBatchMutation.Put(action.Key, action.Value));
        }

        _keyspace.ApplyBatch(mutations);
        applied.Clear();
    }

    private PreparedTableBatch PrepareBatchLocked(IReadOnlyList<TableRowMutation> mutations)
    {
        ThrowIfDisposedLocked();
        bool replacement = SqlTransactionContext.Current?.UsesReplacementSemantics(RowLockIdentity) == true;
        var schema = _schema;
        mutations = PrepareLockingMutations(mutations);
        var normalizedMutations = new List<TableRowMutation>(mutations.Count);
        var autoIncrementRows = new List<(object?[] Values, bool AllocateMissing)>(mutations.Count);
        foreach (var mutation in mutations)
        {
            if (mutation.NewValues is null)
            {
                normalizedMutations.Add(mutation);
                continue;
            }

            var values = mutation.NewValues.ToArray();
            DecimalDeclarationValidator.NormalizeForWrite(schema, values);
            autoIncrementRows.Add((values, mutation.PrimaryKeyValues is null));
            normalizedMutations.Add(TableRowIdentity.PrepareInsert(schema, mutation with { NewValues = values }));
        }

        ApplyAutoIncrementMutationsLocked(schema, autoIncrementRows);
        RequireMutationRows(schema, normalizedMutations);

        var operations = new List<TableMutationOperation>(normalizedMutations.Count);
        var pendingRowKeys = new HashSet<string>(StringComparer.Ordinal);
        var pendingTargetKeys = new HashSet<string>(StringComparer.Ordinal);
        var pendingUniqueKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var mutation in normalizedMutations)
        {
            if (mutation.NewValues is not null)
                ValidateRow(schema, mutation.NewValues);

            bool isInsert = mutation.PrimaryKeyValues is null && mutation.NewValues is not null;
            byte[] primaryKey = TableRowIdentity.TargetKey(schema, mutation);

            byte[] rowKey = TableIndexCodec.EncodePrimaryRowKey(primaryKey);
            string rowKeyText = Convert.ToHexString(rowKey);
            if (!pendingRowKeys.Add(rowKeyText))
            {
                if (isInsert)
                    throw new TableConstraintException(TableConstraintException.UniqueViolation,
                        schema.Name, "PRIMARY KEY", $"table '{schema.Name}' 中主键已存在。");
                throw new InvalidOperationException($"轻事务中同一行被多次修改：table '{schema.Name}'。");
            }

            var oldRow = TryGetByRowKeyLocked(schema, rowKey);
            if (isInsert && oldRow is not null)
                throw new TableConstraintException(TableConstraintException.UniqueViolation,
                    schema.Name, "PRIMARY KEY", $"table '{schema.Name}' 中主键已存在。");
            ValidateRowVersion(schema, mutation, oldRow);
            if (mutation.ExpectedRowState is { } expectedState
                && (oldRow is null || !expectedState.AsSpan().SequenceEqual(TableRowCodec.Encode(schema, oldRow.Values))))
                throw new TableConstraintException(TableConstraintException.ConcurrencyConflict, schema.Name, "row_state",
                    $"table '{schema.Name}' 的行在事务读取后发生变化，请重试整个事务。");
            TableRow? newRow = null;
            if (mutation.NewValues is not null)
            {
                byte[] newPrimaryKey = TableRowIdentity.CurrentKey(schema, mutation);
                if (!pendingTargetKeys.Add(Convert.ToHexString(newPrimaryKey)))
                    throw new TableConstraintException(TableConstraintException.UniqueViolation,
                        schema.Name, "PRIMARY KEY", $"table '{schema.Name}' 中目标主键重复。");
                if (!newPrimaryKey.AsSpan().SequenceEqual(primaryKey))
                {
                    var primaryColumn = schema.TryGetColumn(schema.PrimaryKey[0])!;
                    if (schema.PrimaryKey.Count != 1 || primaryColumn.DataType != TableColumnType.Int64
                        || primaryColumn.IsAutoIncrement || primaryColumn.IsRowVersion)
                        throw new NotSupportedException("UPDATE PRIMARY KEY 仅支持普通单列 INT 主键。");
                    if (TryGetByRowKeyLocked(schema, TableIndexCodec.EncodePrimaryRowKey(newPrimaryKey)) is not null)
                        throw new TableConstraintException(TableConstraintException.UniqueViolation,
                            schema.Name, "PRIMARY KEY", $"table '{schema.Name}' 中目标主键已存在。");
                }
                newRow = new TableRow(mutation.NewValues.ToArray(), newPrimaryKey);
            }
            var operation = new TableMutationOperation(rowKey, oldRow, newRow);
            if (operation.NewRow is not null && !replacement)
            {
                ValidateUniqueIndexesLocked(schema, operation);
                ValidatePendingUniqueIndexes(schema, operation.NewRow, pendingUniqueKeys);
            }
            operations.Add(operation);
        }

        if (replacement)
            ValidateFinalUniqueIndexesLocked(schema, operations);

        var affected = operations.Count(static operation => operation.OldRow is not null || operation.NewRow is not null);
        int rowCountDelta = 0;
        for (int i = 0; i < operations.Count; i++)
        {
            var operation = operations[i];
            if (operation.OldRow is null && operation.NewRow is not null)
                rowCountDelta++;
            else if (operation.OldRow is not null && operation.NewRow is null)
                rowCountDelta--;
        }
        return new PreparedTableBatch(
            schema,
            operations,
            affected,
            new List<RollbackAction>(operations.Count * Math.Max(1, schema.Indexes.Count + 1)),
            rowCountDelta,
            _keyspace.LastSequence,
            _keyspace.Generation);
    }

    private void ApplyPreparedBatchLocked(PreparedTableBatch batch)
    {
        ValidatePreparedBatchLocked(batch);

        ApplyMutationsLocked(batch.Schema, batch.Operations, batch.Applied);

        _rowCount = checked(_rowCount + batch.RowCountDelta);
        batch.RowCountApplied = true;
    }

    private void ValidatePreparedBatchLocked(PreparedTableBatch batch)
    {
        ThrowIfDisposedLocked();
        RequireRowWrites(batch.Operations);
        if (!ReferenceEquals(batch.Schema, _schema))
            throw new InvalidOperationException($"table '{_schema.Name}' schema 已变化，无法提交已准备的轻事务批次。");
        // TableManager 在准备到应用期间持有外层操作及全部表监视器。独立内部调用
        // 允许在两阶段间释放租约，但必须在重新取得行锁后拒绝任何陈旧批次（包括 ABA）。
        if (batch.Sequence != _keyspace.LastSequence || batch.Generation != _keyspace.Generation)
            throw new TableConstraintException(TableConstraintException.ConcurrencyConflict,
                _schema.Name, "prepared_batch", $"table '{_schema.Name}' 在批次准备后发生变化，请重新准备整个事务。");

    }

    /// <summary>共享事务在持有所有表监视器时准备物理批次，提交后统一发布行数。</summary>
    internal (KvKeyspace Keyspace, IReadOnlyList<KvBatchMutation> Mutations, long Sequence, long Generation) PrepareSharedBatch(PreparedTableBatch batch)
    {
        ValidatePreparedBatchLocked(batch);
        _ = checked(_rowCount + batch.RowCountDelta);
        return (_keyspace, BuildMutationsLocked(batch.Schema, batch.Operations, captureRollback: false).Mutations, batch.Sequence, batch.Generation);
    }

    internal KvLsmStore? SharedStore => _keyspace.SharedStore;

    internal void PublishSharedBatch(PreparedTableBatch batch)
    {
        _rowCount = checked(_rowCount + batch.RowCountDelta);
        batch.RowCountApplied = true;
    }

    private static void ValidateRowVersion(TableSchema schema, TableRowMutation mutation, TableRow? oldRow)
    {
        if (schema.RowVersionColumn is not { } column || mutation.ExpectedRowVersion is null)
            return;

        var actual = oldRow is null || oldRow.Values[column.Ordinal] is null
            ? 0L
            : Convert.ToInt64(oldRow.Values[column.Ordinal], System.Globalization.CultureInfo.InvariantCulture);
        if (actual != mutation.ExpectedRowVersion.Value)
        {
            throw new TableConstraintException(
                TableConstraintException.ConcurrencyConflict,
                schema.Name,
                column.Name,
                $"table '{schema.Name}' 乐观并发冲突：列 '{column.Name}' 当前版本已变化。");
        }
    }

    private static TableConstraintException UniqueViolation(TableSchema schema, TableIndex index, string? suffix = null)
        => new(
            TableConstraintException.UniqueViolation,
            schema.Name,
            index.Name,
            suffix is null
                ? $"唯一索引 '{index.Name}' 冲突。"
                : $"唯一索引 '{index.Name}' 冲突，{suffix}。");

    private sealed record IndexEntry(
        TableIndex Index,
        int IndexOrdinal,
        byte[] Key,
        byte[] Value);

    /// <summary>一页主行计算出的期望索引条目及其唯一约束信息。</summary>
    private sealed record DesiredIndexEntry(IndexEntry Entry, TableIndex? UniqueIndex);

    internal sealed record TableMutationOperation(
        byte[] RowKey,
        TableRow? OldRow,
        TableRow? NewRow)
    {
        public static TableMutationOperation Insert(byte[] rowKey, TableRow row)
            => new(rowKey, OldRow: null, NewRow: row);

        public static TableMutationOperation Update(byte[] rowKey, TableRow? oldRow, TableRow row)
            => new(rowKey, oldRow, row);

        public static TableMutationOperation Delete(byte[] rowKey, TableRow oldRow)
            => new(rowKey, oldRow, NewRow: null);
    }

    internal sealed record RollbackAction(byte[] Key, byte[]? Value)
    {
        public static RollbackAction Delete(byte[] key)
            => new(key.ToArray(), null);

        public static RollbackAction Put(byte[] key, byte[] value)
            => new(key.ToArray(), value.ToArray());
    }

    internal sealed record PreparedTableBatch(
        TableSchema Schema,
        IReadOnlyList<TableMutationOperation> Operations,
        int AffectedRows,
        List<RollbackAction> Applied,
        int RowCountDelta,
        long Sequence,
        long Generation)
    {
        public bool RowCountApplied { get; set; }
        public IReadOnlyList<TableRow> FinalRows
            => Operations
                .Where(static operation => operation.NewRow is not null)
                .Select(static operation => operation.NewRow!)
                .ToArray();

        public IReadOnlyList<TableRow> DeletedRows
            => Operations
                .Where(static operation => operation.OldRow is not null && operation.NewRow is null)
                .Select(static operation => operation.OldRow!)
                .ToArray();
    }
}
