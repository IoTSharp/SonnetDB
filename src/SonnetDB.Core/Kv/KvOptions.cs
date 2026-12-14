namespace SonnetDB.Kv;

/// <summary>
/// 内置 KV Keyspace 的存储选项。
/// </summary>
public sealed record KvOptions
{
    /// <summary>
    /// keyspace 使用的存储引擎，默认 <see cref="KvStorageEngine.Lsm"/>（K8 起）。已是 LSM 布局的目录总是以 LSM 打开；
    /// 选择 LSM 时，已有 legacy 数据的目录按 <see cref="LegacyMigration"/> 在打开时迁移或继续以 legacy 打开。
    /// 选择 <see cref="KvStorageEngine.Legacy"/> 时新目录使用 legacy 布局（已是 LSM 布局的目录仍以 LSM 打开）。
    /// </summary>
    public KvStorageEngine StorageEngine { get; init; } = KvStorageEngineTestDefaults.Override ?? KvStorageEngine.Lsm;

    /// <summary>
    /// 选择 <see cref="KvStorageEngine.Lsm"/> 时如何处理已有 legacy 数据的目录，默认 <see cref="KvLegacyMigrationMode.Auto"/>：
    /// 在打开过程中迁移到 LSM（崩溃可续，旧文件保留在 <c>legacy-&lt;sequence&gt;</c> 子目录供回滚）。
    /// <see cref="KvLegacyMigrationMode.Disabled"/> 时继续以 legacy 打开。
    /// </summary>
    public KvLegacyMigrationMode LegacyMigration { get; init; } = KvLegacyMigrationMode.Auto;

    /// <summary>迁移后保留旧 legacy 文件的时长，超过后在打开时删除，默认 7 天。</summary>
    public TimeSpan LegacyMigrationRetention { get; init; } = TimeSpan.FromDays(7);

    /// <summary>KV WAL 写缓冲区大小（字节），默认 64 KB。</summary>
    public int WalBufferSize { get; init; } = 64 * 1024;

    /// <summary>
    /// 是否在每次 <c>Put</c> / <c>Delete</c> 后强制 fsync KV WAL。
    /// 默认开启，优先保证小对象和内部元数据写入的崩溃安全性。
    /// </summary>
    public bool SyncWalOnEveryWrite { get; init; } = true;

    /// <summary>是否在 WAL 或内存覆盖层达到预算后自动创建后台检查点。</summary>
    public bool AutoCheckpointEnabled { get; init; } = true;

    /// <summary>
    /// 自动检查点允许的活跃 WAL 最大字节数，默认 256 MB；小于等于 0 时关闭字节预算。
    /// 普通单条写入可能使文件短暂超过该值；原子 batch 则在追加前要求新 WAL 文件头与该 batch 的全部 records 一起装入预算。
    /// </summary>
    public long MaxWalBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>
    /// 自动检查点允许的可变内存覆盖层最大条目数，默认 100,000；小于等于 0 时关闭条目预算。
    /// </summary>
    public int MaxOverlayEntries { get; init; } = 100_000;

    /// <summary>
    /// 单个 KV 读快照创建时允许复制的可变与已冻结覆盖层合计最大条目数，默认 100,000。
    /// 必须为正数；两层合计超过该上限的快照会在创建时立即失败，不受 WAL 或检查点预算影响。
    /// </summary>
    public int MaxSnapshotOverlayEntries { get; init; } = 100_000;

    /// <summary>
    /// 索引恢复期间允许的活跃 WAL 最大字节数，默认 256 MB；小于等于 0 时关闭字节预算。
    /// 该预算只在关系表索引恢复 scope 内生效，不改变普通业务写入预算；若单条索引 mutation
    /// 连同空 WAL 文件头也无法装入该预算，恢复会在追加 WAL 前失败并要求提高或关闭预算。
    /// </summary>
    public long IndexRebuildMaxWalBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>
    /// 索引恢复期间允许的可变内存覆盖层最大条目数，默认 100,000；小于等于 0 时关闭条目预算。
    /// 该预算只在关系表索引恢复 scope 内生效，不改变普通业务写入预算。
    /// </summary>
    public int IndexRebuildMaxOverlayEntries { get; init; } = 1_000_000;

    /// <summary>
    /// 写入因检查点预算耗尽而等待的最长时间，默认 30 秒。超时或后台检查点失败时，
    /// 写入会在追加 WAL 之前失败，避免 WAL 与内存覆盖层无界增长。
    /// </summary>
    public TimeSpan CheckpointWriteBackpressureTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 关闭 keyspace 时等待在途检查点的最长时间，默认 5 秒。超时后关闭立即返回，
    /// 在途检查点结束时再释放它持有的只读 state；WAL 会在等待前同步关闭。
    /// </summary>
    public TimeSpan CheckpointShutdownTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>单个 key 的最大字节数，默认 64 KB。</summary>
    public int MaxKeyBytes { get; init; } = 64 * 1024;

    /// <summary>单个 value 的最大字节数，默认 16 MB。</summary>
    public int MaxValueBytes { get; init; } = 16 * 1024 * 1024;

    /// <summary>
    /// 同一关系表管理器或 KV keyspace 管理器内，全部 state 文件共享的 RandomAccess 读数，默认 8。
    /// 两类管理器各自持有预算；单独打开的 keyspace 使用自己的预算。
    /// 必须为正数；等待许可的读操作观察调用方取消，不占用 keyspace 写锁。
    /// </summary>
    public int MaxConcurrentStateReads { get; init; } = KvDiskReadBudget.DefaultMaxConcurrentReads;

    /// <summary>物理 KV 读等待队列的最大长度，默认 64；达到上限立即返回有界过载错误。</summary>
    public int MaxQueuedStateReads { get; init; } = KvDiskReadBudget.DefaultMaxQueuedReads;

    /// <summary>
    /// 每个读预算内前台 SST 物理读取的在途字节总上限，含元数据和块尾。默认 0 关闭。
    /// 单次读取超过上限时直接拒绝。缓存命中和维护读取不计入；不限制读取完成后的缓存或结果内存。
    /// </summary>
    public long MaxInFlightSstReadBytes { get; init; }

    /// <summary>
    /// 单次后台 compaction 的全部输出 SST 文件字节上限，默认 0 关闭。超过上限时放弃本次输出，
    /// 待输入版本变化后再试。普通刷盘和手动全量合并不受此项限制。
    /// </summary>
    public long MaxBackgroundCompactionOutputBytes { get; init; }

    /// <summary>后台合并写入 SST 前应保留的目标文件系统可用字节，0 关闭。按作业检查，不包含外部并发写入保证。</summary>
    public long MinBackgroundCompactionFreeBytes { get; init; }

    /// <summary>
    /// 共用本组选项的后台合并作业的临时 SST 输出预留总上限，0 关闭。未指定单作业上限时一次只执行一个输出作业。
    /// 使用 <c>with</c> 且未改变总上限时共享原额度。独立创建的选项各自持有额度。
    /// </summary>
    public long MaxSharedBackgroundCompactionOutputBytes
    {
        get => _sharedOutputLimit.Bytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            if (value != _sharedOutputLimit.Bytes)
                _sharedOutputLimit = new SharedOutputLimit(value);
        }
    }

    private readonly SharedOutputLimit _sharedOutputLimit;
    internal Lsm.KvSharedCompactionOutputPool? SharedCompactionPool => _sharedOutputLimit.Pool;

    // KvOptions 是值记录。只用配置值参与相等性和哈希计算，排队与占用变化不能改变它的值语义。
    private readonly record struct SharedOutputLimit(long Bytes)
    {
        internal Lsm.KvSharedCompactionOutputPool? Pool { get; } = Bytes > 0 ? new(Bytes) : null;
        public bool Equals(SharedOutputLimit other) => Bytes == other.Bytes;
        public override int GetHashCode() => Bytes.GetHashCode();
    }

    /// <summary>物理 KV 请求读等待许可的最长毫秒数，默认 5 秒；必须非负且有限。</summary>
    public int StateReadWaitTimeoutMilliseconds { get; init; } = KvDiskReadBudget.DefaultReadWaitTimeoutMilliseconds;

    /// <summary>单次前缀扫描的默认最大返回行数。</summary>
    public int DefaultScanLimit { get; init; } = 1024;

    /// <summary>单条 batch-delete WAL record 最多包含的 key 数，默认 4096。</summary>
    public int BatchDeleteMaxKeys { get; init; } = 4096;

    /// <summary>单条 batch-delete WAL record 的 key payload 最大字节数，默认 4 MB。</summary>
    public int BatchDeleteMaxBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>是否启用 KV 后台过期清理线程。</summary>
    public bool ExpirerEnabled { get; init; } = true;

    /// <summary>KV 后台过期清理线程的轮询间隔。</summary>
    public TimeSpan ExpirerPollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>KV 后台过期清理每轮每个已打开 keyspace 最多清理的 key 数。</summary>
    public int ExpirerBatchSize { get; init; } = 1024;

    /// <summary>KV 后台过期清理线程关闭等待超时。</summary>
    public TimeSpan ExpirerShutdownTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>是否启用 generation 旧文件后台回收。</summary>
    public bool CleanupEnabled { get; init; } = true;

    /// <summary>generation 旧文件后台回收轮询间隔。</summary>
    public TimeSpan CleanupPollInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>每轮每个 keyspace 最多删除的旧 state 文件数，用于限制维护 I/O 峰值。</summary>
    public int CleanupMaxFilesPerRound { get; init; } = 2;

    /// <summary>是否在活跃查询期间暂停 generation 文件回收。</summary>
    public bool CleanupPauseWhenQueriesActive { get; init; } = true;

    /// <summary>是否在后台 flush 尚有排队或在途任务时暂停 generation 文件回收。</summary>
    public bool CleanupPauseWhenFlushPending { get; init; } = true;

    /// <summary>
    /// generation 文件回收允许的进程 CPU 使用率上限；默认 90，设为 0 可关闭 CPU 压力检查。
    /// 使用相邻维护轮次间的进程 CPU 时间采样，不创建常驻采样线程。
    /// </summary>
    public double CleanupMaxCpuPercent { get; init; } = 90;

    /// <summary>
    /// generation 文件回收允许的 GC 内存负载百分比上限；默认 90，设为 0 可关闭内存压力检查。
    /// </summary>
    public double CleanupMaxMemoryLoadPercent { get; init; } = 90;

    /// <summary>默认 KV 选项实例。</summary>
    public static KvOptions Default { get; } = new();
}
