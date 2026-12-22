using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using SonnetDB.Engine;
using SonnetDB.Sql.Execution;

namespace SonnetDB.Diagnostics;

/// <summary>
/// SonnetDB.Core 的进程级 <see cref="Meter"/> 基线（M17 #89）。
/// <para>
/// 仅使用 BCL <c>System.Diagnostics.Metrics</c>，不依赖 OpenTelemetry SDK；无监听者时
/// 所有 <c>Add</c>/<c>Record</c> 近似零开销，热路径计时统一用 <see cref="Instrument.Enabled"/>
/// 先行短路，未监听时连 <c>Stopwatch.GetTimestamp()</c> 都不执行。
/// </para>
/// <para>
/// 计量维度约定：热路径 Counter/Histogram 不带 per-db tag（保持写入路径最小开销）；
/// per-db 可见性由 <see cref="RegisterEngine"/> 注册的 ObservableGauge 提供
/// （tag <c>sonnetdb.database</c> = 数据库根目录叶名）。时延单位统一毫秒（ms）。
/// </para>
/// </summary>
public static class SonnetDbMeter
{
    /// <summary>Meter 名称；服务端 OTel 引导用 <c>AddMeter(SonnetDbMeter.MeterName)</c> 订阅。</summary>
    public const string MeterName = "SonnetDB.Core";

    private static readonly Meter Meter = new(MeterName, "1.0.0");

    // ── 写入路径 ─────────────────────────────────────────────────────────────

    /// <summary>成功写入的数据点计数（<c>Tsdb.Write</c> / <c>WriteMany</c>）。</summary>
    internal static readonly Counter<long> WritePoints = Meter.CreateCounter<long>(
        "sonnetdb.write.points", unit: "{point}",
        description: "Total data points accepted by the write path.");

    /// <summary>单次写入调用端到端时延（含 WAL 落盘等待与硬上限背压；单条 Write 与批量 chunk 混合分布）。</summary>
    internal static readonly Histogram<double> WriteDuration = Meter.CreateHistogram<double>(
        "sonnetdb.write.duration", unit: "ms",
        description: "End-to-end write call latency including WAL durability and hard-cap backpressure waits.");

    /// <summary>已发布的 measurement schema 扩列数，无 measurement 名称维度。</summary>
    internal static readonly Counter<long> SchemaColumnsAdded = Meter.CreateCounter<long>(
        "sonnetdb.schema.columns.added", unit: "{column}",
        description: "Columns added to existing measurement schemas.");

    /// <summary>已发布的 measurement FIELD 列 INT64 到 FLOAT64 提升数。</summary>
    internal static readonly Counter<long> SchemaColumnsPromoted = Meter.CreateCounter<long>(
        "sonnetdb.schema.columns.promoted", unit: "{column}",
        description: "Measurement field columns promoted from INT64 to FLOAT64.");

    /// <summary>策略、额度或列冲突拒绝的 measurement schema 变更数。</summary>
    internal static readonly Counter<long> SchemaChangesRejected = Meter.CreateCounter<long>(
        "sonnetdb.schema.changes.rejected", unit: "{change}",
        description: "Measurement schema changes rejected by policy, quota, or column conflicts.");

    /// <summary>可靠收件箱处理时延，stage 仅使用内部限定值，不包含主题、组或业务标识。</summary>
    internal static readonly Histogram<double> InboxDuration = Meter.CreateHistogram<double>(
        "sonnetdb.mq.inbox.duration", unit: "ms",
        description: "Latency of individual reliable inbox processing stages.");

    /// <summary>实际推进的可靠消费位点数，重复确认不计入。</summary>
    internal static readonly Counter<long> InboxAcknowledged = Meter.CreateCounter<long>(
        "sonnetdb.mq.inbox.acknowledged", unit: "{message}",
        description: "Messages acknowledged by a durable reliable consumer position change.");

    /// <summary>活动窗口提交给私有 KV 的压缩字节数，不含额外日志及归档开销。</summary>
    internal static readonly Counter<long> InboxWindowBytes = Meter.CreateCounter<long>(
        "sonnetdb.mq.inbox.window.bytes", unit: "By",
        description: "Compressed active window bytes persisted to the private inbox keyspace.");

    /// <summary>格式 3 首次保存不可变批次的字节数。确认清理不再次计数。</summary>
    internal static readonly Counter<long> InboxImmutableBytes = Meter.CreateCounter<long>(
        "sonnetdb.mq.inbox.immutable.bytes", unit: "By",
        description: "Bytes committed for new immutable inbox batches.");

    // ── WAL ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// WAL fsync 时延；tag <c>wal.kind</c> ∈ tsdb|kv，分别覆盖时序 WAL 与 KV WAL。
    /// </summary>
    internal static readonly Histogram<double> WalFsyncDuration = Meter.CreateHistogram<double>(
        "sonnetdb.wal.fsync.duration", unit: "ms",
        description: "Latency of WAL fsync (FlushFileBuffers / fdatasync).");

    // WAL kind tags are deliberately closed over by the helpers below. This keeps callers from
    // introducing table/key names or other high-cardinality values on the shared histogram.
    private static readonly KeyValuePair<string, object?> WalKindTsdb = new("wal.kind", "tsdb");
    private static readonly KeyValuePair<string, object?> WalKindKv = new("wal.kind", "kv");

    /// <summary>仅在 WAL fsync 直方图启用时取得计时起点。</summary>
    internal static long StartWalFsyncTiming()
        => WalFsyncDuration.Enabled || SqlExecutionTelemetry.IsEnabled ? Stopwatch.GetTimestamp() : 0;

    /// <summary>记录 TSDB WAL fsync 耗时。</summary>
    internal static void RecordTsdbWalFsync(long startTimestamp)
        => RecordWalFsync(startTimestamp, WalKindTsdb);

    /// <summary>记录 KV WAL fsync 耗时。</summary>
    internal static void RecordKvWalFsync(long startTimestamp)
        => RecordWalFsync(startTimestamp, WalKindKv);

    // ── 锁等待 ──────────────────────────────────────────────────────────────

    /// <summary>获取关键存储锁前的等待耗时；tag <c>lock.name</c> 使用固定低基数集合。</summary>
    internal static readonly Histogram<double> LockWaitDuration = Meter.CreateHistogram<double>(
        "sonnetdb.lock.wait.duration", unit: "ms",
        description: "Time spent waiting to acquire a critical storage lock.");

    private static readonly KeyValuePair<string, object?> LockTableManager = new("lock.name", "table_manager");
    private static readonly KeyValuePair<string, object?> LockTableStore = new("lock.name", "table_store");
    private static readonly KeyValuePair<string, object?> LockKvKeyspace = new("lock.name", "kv_keyspace");

    /// <summary>仅在锁等待直方图启用时取得计时起点。</summary>
    internal static long StartLockWaitTiming()
        => LockWaitDuration.Enabled || SqlExecutionTelemetry.IsEnabled ? Stopwatch.GetTimestamp() : 0;

    /// <summary>记录关系事务管理器全局锁的等待耗时。</summary>
    internal static void RecordTableManagerLockWait(long startTimestamp)
        => RecordLockWait(startTimestamp, LockTableManager, tableManager: true);

    /// <summary>记录单张关系表存储锁的等待耗时。</summary>
    internal static void RecordTableStoreLockWait(long startTimestamp)
        => RecordLockWait(startTimestamp, LockTableStore, tableManager: true);

    /// <summary>记录 KV keyspace 锁的等待耗时。</summary>
    internal static void RecordKvKeyspaceLockWait(long startTimestamp)
        => RecordLockWait(startTimestamp, LockKvKeyspace, tableManager: false);

    // ── KV state 读取 ───────────────────────────────────────────────────────

    /// <summary>不可变 KV state 文件的按位置读取次数。</summary>
    internal static readonly Counter<long> KvStateReads = Meter.CreateCounter<long>(
        "sonnetdb.kv.state.reads", unit: "{read}",
        description: "Positional reads issued against immutable KV state files.");

    /// <summary>不可变 KV state 文件读取的 payload 字节数。</summary>
    internal static readonly Counter<long> KvStateReadBytes = Meter.CreateCounter<long>(
        "sonnetdb.kv.state.read.bytes", unit: "By",
        description: "Payload bytes read from immutable KV state files.");

    /// <summary>不可变 KV state 文件单次按位置读取耗时。</summary>
    internal static readonly Histogram<double> KvStateReadDuration = Meter.CreateHistogram<double>(
        "sonnetdb.kv.state.read.duration", unit: "ms",
        description: "Latency of a positional read from an immutable KV state file.");

    /// <summary>等待 KV state 随机读许可的时延。</summary>
    internal static readonly Histogram<double> KvStateReadWaitDuration = Meter.CreateHistogram<double>(
        "sonnetdb.kv.state.read.wait.duration", unit: "ms",
        description: "Time spent waiting for an embedded KV state read permit.");

    /// <summary>当前活跃 KV 物理读；kind 仅取 request 或 maintenance。</summary>
    internal static readonly UpDownCounter<long> KvStateReadActive = Meter.CreateUpDownCounter<long>(
        "sonnetdb.kv.state.read.active", unit: "{read}");

    /// <summary>当前等待物理读许可的数量；kind 仅取 request 或 maintenance。</summary>
    internal static readonly UpDownCounter<long> KvStateReadQueued = Meter.CreateUpDownCounter<long>(
        "sonnetdb.kv.state.read.queued", unit: "{read}");

    /// <summary>队列满或等待超时的拒绝次数；reason 使用固定低基数值。</summary>
    internal static readonly Counter<long> KvStateReadRejected = Meter.CreateCounter<long>(
        "sonnetdb.kv.state.read.rejected", unit: "{read}");

    /// <summary>维护槽超过独立等待时限的次数；不计作请求过载拒绝。</summary>
    internal static readonly Counter<long> KvStateReadMaintenanceTimeouts = Meter.CreateCounter<long>(
        "sonnetdb.kv.state.read.maintenance.timeouts", unit: "{read}");

    /// <summary>仅在 KV state 读取耗时直方图启用时取得计时起点。</summary>
    internal static long StartKvStateReadTiming()
        => KvStateReadDuration.Enabled ? Stopwatch.GetTimestamp() : 0;

    /// <summary>仅在 KV state 读许可等待直方图启用时取得计时起点。</summary>
    internal static long StartKvStateReadWaitTiming()
        => KvStateReadWaitDuration.Enabled ? Stopwatch.GetTimestamp() : 0;

    /// <summary>记录一次 KV state 读许可等待。</summary>
    internal static void RecordKvStateReadWait(long startTimestamp)
    {
        if (startTimestamp != 0 && KvStateReadWaitDuration.Enabled)
            KvStateReadWaitDuration.Record(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
    }

    /// <summary>记录一次已完成的 KV state payload 读取及其 SQL 物理读归属。</summary>
    internal static void RecordKvStateRead(long startTimestamp, int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (KvStateReads.Enabled)
            KvStateReads.Add(1);
        if (KvStateReadBytes.Enabled)
            KvStateReadBytes.Add(bytes);
        if (startTimestamp != 0 && KvStateReadDuration.Enabled)
            KvStateReadDuration.Record(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
        SqlExecutionTelemetry.RecordPhysicalRead(bytes);
    }

    // ── Flush ────────────────────────────────────────────────────────────────

    /// <summary>一次 flush（密封 MemTable → 段落盘 → checkpoint → WAL 回收）的总时延；tag <c>outcome</c>。</summary>
    internal static readonly Histogram<double> FlushDuration = Meter.CreateHistogram<double>(
        "sonnetdb.flush.duration", unit: "ms",
        description: "Latency of a sealed-MemTable flush (encode + persist + checkpoint + WAL recycle).");

    /// <summary>成功 flush 落盘的数据点计数。</summary>
    internal static readonly Counter<long> FlushPoints = Meter.CreateCounter<long>(
        "sonnetdb.flush.points", unit: "{point}",
        description: "Data points persisted to segments by flush.");

    /// <summary>成功 flush 写出的段文件字节数。</summary>
    internal static readonly Counter<long> FlushBytes = Meter.CreateCounter<long>(
        "sonnetdb.flush.bytes", unit: "By",
        description: "Segment bytes written by flush.");

    // ── Compaction ───────────────────────────────────────────────────────────

    /// <summary>单个 compaction plan 的执行时延（plan → 新段 → swap）；tag <c>outcome</c>。</summary>
    internal static readonly Histogram<double> CompactionDuration = Meter.CreateHistogram<double>(
        "sonnetdb.compaction.duration", unit: "ms",
        description: "Latency of executing one compaction plan (merge + swap).");

    // ── Segment 读取 ─────────────────────────────────────────────────────────

    /// <summary>物理读取（解码缓存未命中）的 block 数。</summary>
    internal static readonly Counter<long> SegmentBlockReads = Meter.CreateCounter<long>(
        "sonnetdb.segment.block.reads", unit: "{block}",
        description: "Segment blocks physically read (decode-cache misses included).");

    /// <summary>物理读取的 block payload 字节数。</summary>
    internal static readonly Counter<long> SegmentBlockReadBytes = Meter.CreateCounter<long>(
        "sonnetdb.segment.block.read.bytes", unit: "By",
        description: "Payload bytes physically read from segment blocks.");

    // ── 查询 ─────────────────────────────────────────────────────────────────

    /// <summary>查询执行时延（流式枚举从开始到耗尽/提前中止）；tag <c>db.operation</c> ∈ points|aggregate。</summary>
    internal static readonly Histogram<double> QueryDuration = Meter.CreateHistogram<double>(
        "sonnetdb.query.duration", unit: "ms",
        description: "Latency of query execution (streaming enumeration start to completion).");

    // ── KV generation / cleanup ─────────────────────────────────────────────

    /// <summary>Keyspace generation 切换次数。</summary>
    internal static readonly Counter<long> KvGenerationChanges = Meter.CreateCounter<long>(
        "sonnetdb.kv.generation.changes", unit: "{generation}",
        description: "KV keyspace generation changes committed by clear/truncate operations.");

    /// <summary>generation 切换一次隐藏的 key 数。</summary>
    internal static readonly Counter<long> KvClearedKeys = Meter.CreateCounter<long>(
        "sonnetdb.kv.clear.keys", unit: "{key}",
        description: "Keys made invisible by KV generation changes.");

    /// <summary>generation 切换端到端耗时。</summary>
    internal static readonly Histogram<double> KvClearDuration = Meter.CreateHistogram<double>(
        "sonnetdb.kv.clear.duration", unit: "ms",
        description: "Latency of a durable KV generation change including WAL and generation metadata fsync.");

    /// <summary>后台回收的旧 KV state 文件数。</summary>
    internal static readonly Counter<long> KvCleanupFiles = Meter.CreateCounter<long>(
        "sonnetdb.kv.cleanup.files", unit: "{file}",
        description: "Obsolete KV state files reclaimed by manifest-driven cleanup.");

    /// <summary>后台回收的旧 KV state 字节数。</summary>
    internal static readonly Counter<long> KvCleanupBytes = Meter.CreateCounter<long>(
        "sonnetdb.kv.cleanup.bytes", unit: "By",
        description: "Obsolete KV state bytes reclaimed by manifest-driven cleanup.");

    /// <summary>单轮 keyspace cleanup 耗时。</summary>
    internal static readonly Histogram<double> KvCleanupDuration = Meter.CreateHistogram<double>(
        "sonnetdb.kv.cleanup.duration", unit: "ms",
        description: "Latency of one manifest-driven KV cleanup round.");

    /// <summary>因资源压力暂停的 generation 回收轮数；tag <c>reason</c>。</summary>
    internal static readonly Counter<long> KvCleanupThrottled = Meter.CreateCounter<long>(
        "sonnetdb.kv.cleanup.throttled", unit: "{round}",
        description: "KV cleanup rounds paused by query, flush, CPU, or memory pressure.");

    /// <summary>generation 后台回收失败次数。</summary>
    internal static readonly Counter<long> KvCleanupFailures = Meter.CreateCounter<long>(
        "sonnetdb.kv.cleanup.failures", unit: "{failure}",
        description: "KV generation cleanup failures captured by the background worker.");

    /// <summary>KV 自动检查点后台失败次数。</summary>
    internal static readonly Counter<long> KvCheckpointFailures = Meter.CreateCounter<long>(
        "sonnetdb.kv.checkpoint.failures", unit: "{failure}",
        description: "KV automatic checkpoint failures scheduled for delayed retry.");

    /// <summary>KV 写入因检查点预算耗尽而等待的时长。</summary>
    internal static readonly Histogram<double> KvCheckpointBackpressureDuration = Meter.CreateHistogram<double>(
        "sonnetdb.kv.checkpoint.backpressure.duration", unit: "ms",
        description: "KV write latency spent waiting for checkpoint budget backpressure.");

    /// <summary>KV 因当前或 fresh 原子批次预算、检查点失败或背压超时而拒绝写入的次数。</summary>
    internal static readonly Counter<long> KvCheckpointWriteRejections = Meter.CreateCounter<long>(
        "sonnetdb.kv.checkpoint.write.rejections", unit: "{write}",
        description: "KV writes rejected before WAL append because an atomic batch exceeded the current or fresh budget, checkpoint failed, or backpressure timed out.");

    // ── 复用 tag（避免热路径每次分配 KeyValuePair 的装箱/字符串） ─────────────

    internal static readonly KeyValuePair<string, object?> OutcomeOk = new("outcome", "ok");
    internal static readonly KeyValuePair<string, object?> OutcomeError = new("outcome", "error");
    internal static readonly KeyValuePair<string, object?> OperationPoints = new("db.operation", "points");
    internal static readonly KeyValuePair<string, object?> OperationAggregate = new("db.operation", "aggregate");
    internal static readonly KeyValuePair<string, object?> ThrottleActiveQueries = new("reason", "active_queries");
    internal static readonly KeyValuePair<string, object?> ThrottleFlushPending = new("reason", "flush_pending");
    internal static readonly KeyValuePair<string, object?> ThrottleCpuPressure = new("reason", "cpu_pressure");
    internal static readonly KeyValuePair<string, object?> ThrottleMemoryPressure = new("reason", "memory_pressure");

    private static void RecordElapsed(
        Histogram<double> histogram,
        long startTimestamp,
        KeyValuePair<string, object?> tag)
    {
        if (startTimestamp == 0)
            return;

        histogram.Record(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, tag);
    }

    private static void RecordWalFsync(
        long startTimestamp,
        KeyValuePair<string, object?> tag)
    {
        if (startTimestamp == 0)
            return;

        double elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
        if (WalFsyncDuration.Enabled)
            WalFsyncDuration.Record(elapsedMs, tag);
        SqlExecutionTelemetry.RecordWalFsync(elapsedMs);
    }

    private static void RecordLockWait(
        long startTimestamp,
        KeyValuePair<string, object?> tag,
        bool tableManager)
    {
        if (startTimestamp == 0)
            return;

        double elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
        if (LockWaitDuration.Enabled)
            LockWaitDuration.Record(elapsedMs, tag);
        SqlExecutionTelemetry.RecordLockWait(tableManager, elapsedMs);
    }

    // ── per-db ObservableGauge（引擎实例注册表） ──────────────────────────────

    private static long s_nextEngineId;
    private static readonly ConcurrentDictionary<long, EngineEntry> Engines = new();

    private sealed record EngineEntry(WeakReference<Tsdb> Engine, KeyValuePair<string, object?> Tag);

    static SonnetDbMeter()
    {
        Meter.CreateObservableGauge(
            "sonnetdb.memtable.bytes", ObserveMemTableBytes, unit: "By",
            description: "Estimated bytes held by the active MemTable, per database.");
        Meter.CreateObservableGauge(
            "sonnetdb.memtable.points", ObserveMemTablePoints, unit: "{point}",
            description: "Data points held by the active MemTable, per database.");
        Meter.CreateObservableGauge(
            "sonnetdb.segments.count", ObserveSegmentCount, unit: "{segment}",
            description: "Active segment count, per database.");
        Meter.CreateObservableGauge(
            "sonnetdb.flush.pending", ObserveFlushPending, unit: "{request}",
            description: "Sealed MemTables queued (or in-flight) in the flush pump, per database.");
        Meter.CreateObservableGauge(
            "sonnetdb.kv.cleanup.pending.files", ObserveKvCleanupPendingFiles, unit: "{file}",
            description: "Obsolete KV state files still pending cleanup, per database.");
        Meter.CreateObservableGauge(
            "sonnetdb.kv.cleanup.pending.bytes", ObserveKvCleanupPendingBytes, unit: "By",
            description: "Obsolete KV state bytes still pending cleanup, per database.");
        Meter.CreateObservableGauge(
            "sonnetdb.kv.cleanup.rate", ObserveKvCleanupRate, unit: "By/s",
            description: "Bytes reclaimed per second by the most recent KV cleanup round, per database.");
    }

    /// <summary>
    /// 注册一个引擎实例，使 per-db ObservableGauge 覆盖它；返回句柄供 <see cref="UnregisterEngine"/>。
    /// 弱引用持有：未显式 Dispose 的实例不会因注册表而泄漏，其条目在观测时自动剔除。
    /// </summary>
    internal static long RegisterEngine(Tsdb engine)
    {
        long id = Interlocked.Increment(ref s_nextEngineId);
        string name = DatabaseLabel(engine.RootDirectory);
        Engines[id] = new EngineEntry(
            new WeakReference<Tsdb>(engine),
            new KeyValuePair<string, object?>("sonnetdb.database", name));
        return id;
    }

    /// <summary>注销引擎实例（<c>Tsdb.Dispose</c> 调用）。</summary>
    internal static void UnregisterEngine(long handle) => Engines.TryRemove(handle, out _);

    private static string DatabaseLabel(string rootDirectory)
    {
        string trimmed = rootDirectory.TrimEnd(
            System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        string name = System.IO.Path.GetFileName(trimmed);
        return name.Length > 0 ? name : trimmed;
    }

    private static IEnumerable<Measurement<long>> ObserveMemTableBytes()
        => Observe(static e => e.MemTable.EstimatedBytes);

    private static IEnumerable<Measurement<long>> ObserveMemTablePoints()
        => Observe(static e => e.MemTable.PointCount);

    private static IEnumerable<Measurement<long>> ObserveSegmentCount()
        => Observe(static e => e.Segments.SegmentCount);

    private static IEnumerable<Measurement<long>> ObserveFlushPending()
        => Observe(static e => e.FlushPumpPendingCount);

    private static IEnumerable<Measurement<long>> ObserveKvCleanupPendingFiles()
        => Observe(static e => e.KvCleanupPendingFiles);

    private static IEnumerable<Measurement<long>> ObserveKvCleanupPendingBytes()
        => Observe(static e => e.KvCleanupPendingBytes);

    private static IEnumerable<Measurement<double>> ObserveKvCleanupRate()
        => ObserveDouble(static e => e.KvCleanupBytesPerSecond);

    private static List<Measurement<long>> Observe(Func<Tsdb, long> selector)
    {
        var result = new List<Measurement<long>>(Engines.Count);
        foreach (var (id, entry) in Engines)
        {
            if (!entry.Engine.TryGetTarget(out var engine))
            {
                // 引擎已被 GC（调用方未 Dispose）：剔除死条目。
                Engines.TryRemove(id, out _);
                continue;
            }

            try
            {
                result.Add(new Measurement<long>(selector(engine), entry.Tag));
            }
            catch
            {
                // 与并发 Dispose 竞争时观测失败可安全跳过（下一轮观测不再包含该实例）。
            }
        }

        return result;
    }

    private static List<Measurement<double>> ObserveDouble(Func<Tsdb, double> selector)
    {
        var result = new List<Measurement<double>>(Engines.Count);
        foreach (var (id, entry) in Engines)
        {
            if (!entry.Engine.TryGetTarget(out var engine))
            {
                Engines.TryRemove(id, out _);
                continue;
            }

            try
            {
                result.Add(new Measurement<double>(selector(engine), entry.Tag));
            }
            catch
            {
                // 与并发 Dispose 竞争时跳过本轮观测。
            }
        }

        return result;
    }
}
