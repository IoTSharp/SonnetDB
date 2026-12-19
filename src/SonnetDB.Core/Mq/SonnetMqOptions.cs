namespace SonnetMQ;

/// <summary>
/// SonnetMQ 本地队列选项。
/// </summary>
public sealed record SonnetMqOptions
{
    /// <summary>
    /// 默认段大小：64 MiB。
    /// </summary>
    public const long DefaultSegmentMaxBytes = 64L * 1024L * 1024L;

    /// <summary>
    /// 队列目录或单文件路径。
    /// </summary>
    public required string Path { get; init; }

    /// <summary>
    /// 可选的受信任外置缓存绝对目录。未设置时不生成或读取已封口段摘要。
    /// 不可与队列目录重叠，不同实例应各用独立目录。
    /// </summary>
    public string? RecoveryCacheRoot { get; init; }

    /// <summary>
    /// 存储打开模式。默认使用单目录模式。
    /// </summary>
    public SonnetMqOpenMode OpenMode { get; init; } = SonnetMqOpenMode.Directory;

    /// <summary>
    /// 发布消息后是否立即 flush 到操作系统页缓存。
    /// </summary>
    public bool FlushOnPublish { get; init; } = true;

    /// <summary>
    /// 发布消息后是否调用 durable flush。吞吐优先场景建议关闭，由宿主批量刷盘。
    /// </summary>
    public bool SyncOnPublish { get; init; }

    /// <summary>
    /// 是否启用发布组提交（leader-flush 合并刷盘）。默认启用。
    /// <para>
    /// 启用后，并发发布到同一 topic 的多个 publish 会把各自的落盘/ fsync 合并到一次刷盘：
    /// 一个「leader」执行一次 <c>Flush</c> 覆盖此刻已追加的全部记录，其字节已被覆盖的并发发布者
    /// 直接跳过自己的刷盘系统调用。合并窗口 = 该次刷盘（<see cref="FlushOnPublish"/> 的 OS flush 或
    /// <see cref="SyncOnPublish"/> 的 fsync）本身的在途时长，<b>不引入任何定时等待</b>——单发布者无争用
    /// 时立即刷盘，延迟与逐条刷盘一致；仅在并发争用下减少刷盘次数。
    /// </para>
    /// <para>
    /// 持久性语义不变：每个 publish 仍在其数据被刷盘到所配置的持久层（OS 页缓存或磁盘）后才返回。
    /// 关闭时回退为每次 publish 各自刷盘（严格逐条隔离）。单文件模式（所有 topic 共享一个流）始终逐条刷盘。
    /// </para>
    /// </summary>
    public bool GroupCommitPublish { get; init; } = true;

    /// <summary>
    /// Topic 内 offset 稀疏索引步长。值越小 pull 定位越快，但内存占用越高。
    /// </summary>
    public int OffsetIndexStride { get; init; } = 1024;

    /// <summary>
    /// 单个 Topic 段文件最大字节数。目录模式下达到该大小后滚动新段。
    /// </summary>
    public long SegmentMaxBytes { get; init; } = DefaultSegmentMaxBytes;

    /// <summary>
    /// Retention 按时间保留的最长消息年龄；为空表示不按时间裁剪。
    /// </summary>
    public TimeSpan? RetentionMaxAge { get; init; }

    /// <summary>
    /// Retention 按 Topic 保留的最大段文件字节数；为空表示不按大小裁剪。
    /// </summary>
    public long? RetentionMaxBytes { get; init; }

    /// <summary>
    /// 后台 RetentionWorker 检查间隔；小于等于零表示禁用后台 worker，仅保留手动 <c>TrimRetention()</c>。
    /// </summary>
    public TimeSpan RetentionInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 是否基于所有消费者组已确认的最小 offset 裁剪已消费消息。
    /// </summary>
    public bool TrimAcknowledgedMessages { get; init; } = true;

    /// <summary>
    /// Ack retention 每次推进 tombstone 的最小 offset 间隔，用于避免逐条 ack 产生 tombstone 写放大。
    /// </summary>
    public long AckRetentionMinOffsetDelta { get; init; } = 1024;

    /// <summary>
    /// 目录模式下所有 Topic 共享的空闲只读段句柄数量上限（LRU 上限）。
    /// <para>
    /// 每次读取期间独占当前段的只读句柄，归还后才参与淘汰。并发读取的句柄另计。
    /// 活跃段中已逐出热尾的消息也使用只读句柄，写入流独立管理。
    /// 单文件模式不使用该缓存（全量常驻内存）。
    /// </para>
    /// </summary>
    public int SegmentCacheSize { get; init; } = 8;

    /// <summary>
    /// 单个 Topic 常驻内存「热尾部」的 payload 累计字节上限（仅目录模式生效），默认 64 MiB。
    /// <para>
    /// 追加消息使热尾 payload 超过该上限时，从内存头部驱逐最老消息，仅保留有界的近期热尾 + offset
    /// 稀疏位置索引；被驱逐的冷 offset 在 <c>Pull</c> 时经位置索引定位、通过 <see cref="SegmentCacheSize"/>
    /// 有界只读句柄 LRU 从段文件按需读盘。至少保留最后一条新消息。此预算不含头、索引、
    /// 旧共享日志的常驻消息及读取中的副本，不能作为进程内存上限。
    /// </para>
    /// <para>
    /// 原生目录段重开时按需读取历史正文，小规模负载也可能触发冷读。
    /// 冷读不改变对外 offset / retention / replay / durability 语义。<b>单文件模式不生效</b>（共享单流、
    /// 无 per-topic 段边界，延续全量常驻惯例）。
    /// </para>
    /// </summary>
    public long HotTailMaxBytes { get; init; } = 64L * 1024L * 1024L;

    /// <summary>
    /// 单个消费者组对同一消息允许的最大投递次数。达到上限后，消息会被发布到死信 Topic 并推进消费组位点。
    /// 小于等于零表示不自动转入死信（仅记录 nack）。
    /// </summary>
    public int MaxDeliveryAttempts { get; init; } = 5;

    /// <summary>
    /// 死信 Topic 后缀。默认将 <c>events</c> 的死信发布到 <c>events.dlq</c>。
    /// </summary>
    public string DeadLetterTopicSuffix { get; init; } = ".dlq";

    /// <summary>
    /// 按消息头 <c>message-id</c> 去重时保留的最近带 ID 消息数。零表示关闭去重。
    /// 去重命中返回原消息 offset，不追加新的日志记录；窗口在重开后从持久消息尾部恢复。
    /// </summary>
    public int MessageIdDeduplicationWindow { get; init; } = 100_000;
}
