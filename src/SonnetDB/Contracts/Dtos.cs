using System.Text.Json.Serialization;

namespace SonnetDB.Contracts;

/// <summary>
/// 单条 SQL 提交请求体。
/// </summary>
/// <param name="Sql">要执行的 SQL 文本。</param>
/// <param name="Parameters">可选命名参数集合（支持基础标量：bool/long/double/string/null）。</param>
public sealed record SqlRequest(string Sql, IReadOnlyDictionary<string, JsonElementValue>? Parameters = null)
{
    /// <summary>显式请求有界预览的最大行数；为空时返回完整结果。</summary>
    public int? PreviewMaxRows { get; init; }

    /// <summary>v7 精确参数的既有 Execute payload；数据库名为空，SQL 必须与本请求一致。</summary>
    public byte[]? TypedParameters { get; init; }
}

/// <summary>
/// 批量 SQL 提交请求体。所有语句按顺序、单事务语义执行。
/// </summary>
/// <param name="Statements">SQL 语句列表。</param>
public sealed record SqlBatchRequest(IReadOnlyList<SqlRequest> Statements);

internal sealed record SqlTransactionDmlBatchRequest(IReadOnlyList<SqlTransactionDmlBatchStatement?>? Statements);

internal sealed record SqlTransactionDmlBatchStatement(
    string Sql,
    IReadOnlyDictionary<string, JsonElementValue>? Parameters = null,
    byte[]? TypedParameters = null,
    int? ExpectedRecordsAffected = null);

internal sealed record SqlTransactionDmlBatchEnd(string Type, int StatementsExecuted, string StopReason);

/// <summary>
/// 简化的标量参数包装。仅支持时序场景常用的几个 JSON 类型，避免在 AOT 下处理任意 <c>JsonElement</c>。
/// </summary>
/// <param name="Kind">参数类型。</param>
/// <param name="StringValue">当 <see cref="Kind"/> 为 <see cref="ScalarKind.String"/> 时使用。</param>
/// <param name="IntegerValue">当 <see cref="Kind"/> 为 <see cref="ScalarKind.Integer"/> 时使用。</param>
/// <param name="DoubleValue">当 <see cref="Kind"/> 为 <see cref="ScalarKind.Double"/> 时使用。</param>
/// <param name="BooleanValue">当 <see cref="Kind"/> 为 <see cref="ScalarKind.Boolean"/> 时使用。</param>
public sealed record JsonElementValue(
    ScalarKind Kind,
    string? StringValue = null,
    long? IntegerValue = null,
    double? DoubleValue = null,
    bool? BooleanValue = null);

/// <summary>
/// 参数标量类型枚举。
/// </summary>
public enum ScalarKind
{
    /// <summary>JSON null。</summary>
    Null = 0,
    /// <summary>JSON 字符串。</summary>
    String,
    /// <summary>整数（fits in long）。</summary>
    Integer,
    /// <summary>双精度浮点。</summary>
    Double,
    /// <summary>布尔。</summary>
    Boolean,
}

/// <summary>
/// 通用错误响应。
/// </summary>
/// <param name="Error">错误标识，例如 <c>unauthorized</c> / <c>forbidden</c> / <c>db_not_found</c> / <c>sql_error</c>。</param>
/// <param name="Message">人类可读的描述。</param>
/// <param name="Code">可选的稳定领域错误码；未提供时使用 <paramref name="Error"/>。</param>
/// <param name="Position">可选的 SQL 字符位置（0-based）。</param>
/// <param name="Hint">可选的、不包含请求内容的可行动提示。</param>
public sealed record ErrorResponse(
    string Error,
    string Message,
    string? Code = null,
    int? Position = null,
    string? Hint = null);

/// <summary>
/// SQL 流式响应的元信息行（ndjson 第一行）。
/// </summary>
/// <param name="Type">固定为 <c>"meta"</c>。</param>
/// <param name="Columns">列名列表。</param>
public sealed record ResultMeta(string Type, IReadOnlyList<string> Columns)
{
    /// <summary>按列顺序排列的 SQL 结果类型；旧客户端可忽略，未知类型为 object。</summary>
    public IReadOnlyList<string>? ColumnTypes { get; init; }

    /// <summary>关系表 RETURNING 的声明列属性；普通查询不提供。</summary>
    public IReadOnlyList<ResultColumnSchema>? ColumnSchemas { get; init; }
}

/// <summary>关系表 RETURNING 列的 NDJSON 声明元数据。</summary>
/// <param name="DataType">传输后 ADO 值的类型码。</param>
/// <param name="IsNullable">列是否允许 NULL。</param>
/// <param name="IsKey">列是否属于主键。</param>
/// <param name="IsAutoIncrement">列是否自动生成整数键。</param>
/// <param name="IsRowVersion">列是否为 ROWVERSION。</param>
public sealed record ResultColumnSchema(
    string DataType,
    bool IsNullable,
    bool IsKey,
    bool IsAutoIncrement,
    bool IsRowVersion)
{
    /// <summary>声明的精度；未知时为 null。</summary>
    public byte? NumericPrecision { get; init; }

    /// <summary>声明的小数位数；未知时为 null。</summary>
    public byte? NumericScale { get; init; }

    /// <summary>声明的最大长度；无界或未知时为 null。</summary>
    public int? ColumnSize { get; init; }

    /// <summary>声明的可空性；无法静态确定时为 null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public bool? DeclaredNullable { get; init; }

    /// <summary>旧物化代际须显式 REFRESH 才能访问完整声明。</summary>
    public bool RequiresRefresh { get; init; }
}

/// <summary>
/// SQL 流式响应的尾部统计（ndjson 最后一行）。
/// </summary>
/// <param name="Type">固定为 <c>"end"</c>。</param>
/// <param name="RowCount">本次结果集行数。</param>
/// <param name="RecordsAffected">受影响的行数（非 SELECT 时有效；SELECT 始终为 -1）。</param>
/// <param name="ElapsedMilliseconds">服务端执行耗时（毫秒）。</param>
public sealed record ResultEnd(string Type, long RowCount, int RecordsAffected, double ElapsedMilliseconds)
{
    /// <summary>结果是否为显式请求的不完整预览。</summary>
    public bool Truncated { get; init; }
}

/// <summary>
/// CREATE DATABASE 请求体。
/// </summary>
/// <param name="Name">数据库名（仅允许 <c>[a-zA-Z0-9_-]</c>，长度 1–64）。</param>
public sealed record CreateDatabaseRequest(string Name);

/// <summary>
/// 数据库管理操作的统一返回体。
/// </summary>
/// <param name="Database">数据库名。</param>
/// <param name="Status">操作结果（<c>"created"</c> / <c>"dropped"</c> / <c>"exists"</c>）。</param>
public sealed record DatabaseOperationResponse(string Database, string Status);

/// <summary>
/// <c>GET /v1/db</c> 列表响应。
/// </summary>
/// <param name="Databases">已注册的数据库名列表。</param>
public sealed record DatabaseListResponse(IReadOnlyList<string> Databases);

/// <summary>
/// 健康检查响应。
/// </summary>
/// <param name="Status">固定为 <c>"ok"</c>。</param>
/// <param name="Databases">已加载的数据库数量。</param>
/// <param name="UptimeSeconds">服务端运行秒数。</param>
/// <param name="CopilotEnabled">Copilot 子系统是否启用。</param>
/// <param name="CopilotReady">Copilot 子系统是否已满足基础就绪条件。</param>
public sealed record HealthResponse(string Status, int Databases, double UptimeSeconds, bool CopilotEnabled, bool CopilotReady);

/// <summary>
/// <c>POST /v1/db/{db}/measurements/{m}/{lp|json|bulk}</c> 批量入库的成功响应。
/// </summary>
/// <param name="WrittenRows">实际写入数据库的行数。</param>
/// <param name="SkippedRows"><c>onerror=skip</c> 模式下跳过的非法行数；FailFast 模式始终为 0。</param>
/// <param name="ElapsedMilliseconds">服务端处理耗时（毫秒）。</param>
public sealed record BulkIngestResponse(long WrittenRows, long SkippedRows, double ElapsedMilliseconds);

/// <summary>某个原始输入点的回执，Index 从零开始，状态为 confirmed、failed 或 unknown。</summary>
public sealed record MeasurementReceiptItem(int Index, string Status, string? ErrorCode = null);

/// <summary>原始 JSON 请求的批次标识、请求体 SHA-256 和按原序号排列的回执。</summary>
public sealed record MeasurementReceiptResponse(Guid BatchId, string PayloadSha256, MeasurementReceiptItem[] Items);

/// <summary>回执摘要被调用方独立核对后的确认响应。</summary>
public sealed record MeasurementReceiptAcknowledgeResponse(Guid BatchId, string Status);

/// <summary>数据库级逐项回执存储容量快照。</summary>
public sealed record MeasurementReceiptCapacityResponse(long Bytes, int LiveBatches, int ExpiredBatches, bool Complete)
{
    /// <summary>实时批写在途和拒绝统计。</summary>
    public ReceiptLaneResponse? Realtime { get; init; }

    /// <summary>补算批写在途和拒绝统计。</summary>
    public ReceiptLaneResponse? Backfill { get; init; }

    /// <summary>补算每秒允许的新点数，0 表示不限。</summary>
    public int BackfillPointsPerSecond { get; init; }

    /// <summary>因补算点数额度不足拒绝的新批次数。</summary>
    public long BackfillRateRejected { get; init; }

    /// <summary>活动批次数上限。</summary>
    public int MaxLiveBatches { get; init; }

    /// <summary>逻辑字节准入上限。</summary>
    public long MaxBytes { get; init; }

    /// <summary>管理员清理前的确认保留小时数，0 禁用。</summary>
    public int RetentionHours { get; init; }
}

/// <summary>单个写入类别的在途预留、累计拒绝和配置上限。</summary>
public sealed record ReceiptLaneResponse(int ActiveRequests, long ActiveBytes, long Rejected, int RequestLimit, long ByteLimit);

/// <summary>显式清理或预览的逐批次结果。</summary>
public sealed record ReceiptCleanupResponse(MeasurementReceiptAcknowledgeResponse[] Items);

/// <summary>管理员按原始 UUID 核对回执，不修改原批次。</summary>
public sealed record ReceiptReviewResponse(ReceiptReviewItem[] Items);

/// <summary>回执核对结果。未知下标从零开始，冲突与未知可同时存在。</summary>
public sealed record ReceiptReviewItem(Guid BatchId, string Status, string? PayloadSha256, bool Conflict, int[] UnknownIndexes);

/// <summary>
/// KV 单 key 读取请求。
/// </summary>
/// <param name="Key">完整 key。调用方负责命名空间前缀。</param>
public sealed record KvGetRequest(string Key);

/// <summary>
/// KV 单 key 写入请求。
/// </summary>
/// <param name="Key">完整 key。调用方负责命名空间前缀。</param>
/// <param name="Value">二进制 value。</param>
/// <param name="ExpiresAtUtc">UTC 过期时间；为空表示永不过期。</param>
public sealed record KvSetRequest(string Key, byte[] Value, DateTimeOffset? ExpiresAtUtc);

/// <summary>
/// KV 单 key 删除请求。
/// </summary>
/// <param name="Key">完整 key。调用方负责命名空间前缀。</param>
public sealed record KvDeleteRequest(string Key);

/// <summary>
/// KV 批量读取请求。
/// </summary>
/// <param name="Keys">完整 key 列表。调用方负责命名空间前缀。</param>
public sealed record KvGetManyRequest(IReadOnlyList<string> Keys);

/// <summary>
/// KV 批量写入请求。
/// </summary>
/// <param name="Entries">完整 key/value 列表。调用方负责命名空间前缀。</param>
/// <param name="ExpiresAtUtc">本批次共享 UTC 过期时间；为空表示永不过期。</param>
public sealed record KvSetManyRequest(IReadOnlyList<KvSetManyEntry> Entries, DateTimeOffset? ExpiresAtUtc);

/// <summary>
/// KV 批量写入条目。
/// </summary>
public sealed record KvSetManyEntry(string Key, byte[] Value);

/// <summary>
/// KV 批量删除请求。
/// </summary>
/// <param name="Keys">完整 key 列表。调用方负责命名空间前缀。</param>
public sealed record KvDeleteManyRequest(IReadOnlyList<string> Keys);

/// <summary>
/// KV 前缀扫描/删除请求。
/// </summary>
/// <param name="Prefix">完整前缀。调用方负责命名空间前缀。</param>
/// <param name="Limit">最多处理数量。</param>
public sealed record KvPrefixRequest(string Prefix, int? Limit);

/// <summary>
/// KV 清理过期 key 请求。
/// </summary>
/// <param name="Limit">最多清理数量。</param>
public sealed record KvCleanExpiredRequest(int? Limit);

/// <summary>
/// KV 原子自增 / 自减请求。
/// </summary>
/// <param name="Key">完整 key。调用方负责命名空间前缀。</param>
/// <param name="Delta">增量；INCR 默认为 1，DECR 表示减少量。</param>
public sealed record KvIncrementRequest(string Key, long Delta = 1);

/// <summary>
/// KV 比较并交换请求。
/// </summary>
/// <param name="Key">完整 key。调用方负责命名空间前缀。</param>
/// <param name="ExpectedVersion">期望版本；0 表示 key 不存在。</param>
/// <param name="Value">比较成功后写入的二进制 value。</param>
/// <param name="ExpiresAtUtc">UTC 过期时间；为空表示永不过期。</param>
public sealed record KvCasRequest(string Key, long ExpectedVersion, byte[] Value, DateTimeOffset? ExpiresAtUtc);

/// <summary>
/// KV 绝对过期时间请求。
/// </summary>
/// <param name="Key">完整 key。调用方负责命名空间前缀。</param>
/// <param name="ExpiresAtUtc">UTC 过期时间。</param>
public sealed record KvExpireRequest(string Key, DateTimeOffset ExpiresAtUtc);

/// <summary>
/// KV 扫描返回的一条记录。
/// </summary>
public sealed record KvEntryResponse(string Key, byte[] Value, long Version, DateTimeOffset? ExpiresAtUtc);

/// <summary>
/// KV 单 key 读取响应。
/// </summary>
public sealed record KvValueResponse(bool Found, byte[]? Value, long? Version, DateTimeOffset? ExpiresAtUtc);

/// <summary>
/// KV 批量读取响应。
/// </summary>
public sealed record KvGetManyResponse(IReadOnlyList<KvValueItemResponse> Values);

/// <summary>
/// KV 批量读取中的单 key 结果。
/// </summary>
public sealed record KvValueItemResponse(string Key, bool Found, byte[]? Value, long? Version, DateTimeOffset? ExpiresAtUtc);

/// <summary>
/// KV 写入响应。
/// </summary>
public sealed record KvSetResponse(long Version);

/// <summary>
/// KV 批量写入响应。
/// </summary>
public sealed record KvSetManyResponse(IReadOnlyDictionary<string, long> Versions);

/// <summary>
/// KV 删除/清理响应。
/// </summary>
public sealed record KvDeleteResponse(int Removed);

/// <summary>
/// KV 原子自增 / 自减响应。
/// </summary>
public sealed record KvIncrementResponse(long Value, long Version);

/// <summary>
/// KV 比较并交换响应。
/// </summary>
public sealed record KvCasResponse(bool Succeeded, long CurrentVersion, long? NewVersion);

/// <summary>
/// KV 布尔操作响应。
/// </summary>
public sealed record KvBooleanResponse(bool Succeeded);

/// <summary>
/// KV TTL 查询响应。
/// </summary>
public sealed record KvTtlResponse(long Milliseconds, DateTimeOffset? ExpiresAtUtc);

/// <summary>
/// KV 前缀扫描响应。
/// </summary>
public sealed record KvScanResponse(IReadOnlyList<KvEntryResponse> Entries);

/// <summary>
/// KV 过期统计响应。
/// </summary>
public sealed record KvStatsResponse(
    int TotalKeys,
    int ActiveKeys,
    int ExpiredKeys,
    int ExpiringKeys,
    DateTimeOffset? NearestExpiresAtUtc);

/// <summary>KV 热点 key 诊断条目。</summary>
public sealed record KvHotKeyResponse(string Key, long Reads);

/// <summary>KV 容量、TTL 与热点诊断响应。</summary>
public sealed record KvDiagnosticsResponse(
    int TotalKeys,
    int ActiveKeys,
    int ExpiredKeys,
    int ExpiringKeys,
    DateTimeOffset? NearestExpiresAtUtc,
    int MutableOverlayEntries,
    int FrozenOverlayEntries,
    long WalBytes,
    int MaxSnapshotOverlayEntries,
    IReadOnlyList<KvHotKeyResponse> HotKeys)
{
    /// <summary>本次打开后因后台合并输出超限而放弃的作业数。共享 LSM 按整个实例统计。</summary>
    public long BackgroundCompactionOutputRejections { get; init; }

    /// <summary>本次打开后因目标文件系统可用空间不足而放弃的后台合并作业数。</summary>
    public long BackgroundCompactionSpaceRejections { get; init; }

    /// <summary>共享池当前预留的合并输出字节数，仅服务器管理员可见。</summary>
    public long? SharedCompactionReservedBytes { get; init; }

    /// <summary>等待共享池额度的引擎数，仅服务器管理员可见。</summary>
    public int? SharedCompactionWaiters { get; init; }

    /// <summary>当前引擎因共享池额度不足而延后合并的累计次数。</summary>
    public long SharedCompactionDeferrals { get; init; }
}

/// <summary>KV 诊断请求。</summary>
public sealed record KvDiagnosticsRequest(int? TopHotKeys = null);

/// <summary>
/// MQ 发布请求。
/// </summary>
/// <param name="Payload">消息体。</param>
/// <param name="Headers">可选消息头。</param>
public sealed record MqPublishRequest(byte[] Payload, IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>
/// MQ 发布响应。
/// </summary>
/// <param name="Topic">Topic 名称。</param>
/// <param name="Offset">写入后的消息 offset。</param>
public sealed record MqPublishResponse(string Topic, long Offset);

/// <summary>
/// MQ 批量发布单条消息。
/// </summary>
/// <param name="Payload">消息体。</param>
/// <param name="Headers">可选消息头。</param>
public sealed record MqPublishBatchEntry(byte[] Payload, IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>
/// MQ 批量发布请求：同一 topic 下的多条消息共享一次刷盘。
/// </summary>
/// <param name="Messages">消息集合，按顺序分配连续 offset。</param>
public sealed record MqPublishBatchRequest(IReadOnlyList<MqPublishBatchEntry> Messages);

/// <summary>
/// MQ 批量发布响应。
/// </summary>
/// <param name="Topic">Topic 名称。</param>
/// <param name="Offsets">按输入顺序分配的 offset。</param>
public sealed record MqPublishBatchResponse(string Topic, IReadOnlyList<long> Offsets);

/// <summary>
/// MQ 拉取请求。
/// </summary>
/// <param name="ConsumerGroup">消费者组名称。</param>
/// <param name="MaxCount">最多返回消息数量。</param>
public sealed record MqPullRequest(string ConsumerGroup, int? MaxCount = null);

/// <summary>
/// MQ 消息响应。
/// </summary>
/// <param name="Topic">Topic 名称。</param>
/// <param name="Offset">消息 offset。</param>
/// <param name="TimestampUtc">服务端写入时间。</param>
/// <param name="Headers">消息头。</param>
/// <param name="Payload">消息体。</param>
public sealed record MqMessageResponse(
    string Topic,
    long Offset,
    DateTimeOffset TimestampUtc,
    IReadOnlyDictionary<string, string> Headers,
    byte[] Payload);

/// <summary>
/// MQ 拉取响应。
/// </summary>
/// <param name="Messages">消息列表。</param>
public sealed record MqPullResponse(IReadOnlyList<MqMessageResponse> Messages);

/// <summary>
/// MQ 确认请求。
/// </summary>
/// <param name="ConsumerGroup">消费者组名称。</param>
/// <param name="Offset">已处理完成的最后一条 offset。</param>
public sealed record MqAckRequest(string ConsumerGroup, long Offset);

/// <summary>幂等登记 MQ 消费组的请求。</summary>
/// <param name="ConsumerGroup">消费组名称。</param>
public sealed record MqConsumerGroupEnsureRequest(string ConsumerGroup);

/// <summary>
/// MQ 确认响应。
/// </summary>
/// <param name="Topic">Topic 名称。</param>
/// <param name="ConsumerGroup">消费者组名称。</param>
/// <param name="NextOffset">消费者组下一条待消费 offset。</param>
public sealed record MqAckResponse(string Topic, string ConsumerGroup, long NextOffset);

/// <summary>MQ 拒绝投递请求。</summary>
public sealed record MqNackRequest(string ConsumerGroup, long Offset, string? Reason = null);

/// <summary>MQ 拒绝投递响应。</summary>
public sealed record MqNackResponse(
    string Topic,
    string ConsumerGroup,
    long NextOffset,
    int DeliveryAttempt,
    bool DeadLettered,
    long? DeadLetterOffset);

/// <summary>
/// MQ Topic 统计响应。
/// </summary>
/// <param name="Topic">Topic 名称。</param>
/// <param name="MessageCount">已追加消息数量。</param>
/// <param name="NextOffset">下一条消息 offset。</param>
/// <param name="ConsumerOffsets">消费者组 offset。</param>
public sealed record MqStatsResponse(
    string Topic,
    long MessageCount,
    long NextOffset,
    IReadOnlyDictionary<string, long> ConsumerOffsets);

/// <summary>MQ 投递治理诊断响应。</summary>
public sealed record MqDiagnosticsResponse(
    string Topic,
    long NextOffset,
    long EarliestOffset,
    IReadOnlyDictionary<string, long> ConsumerLag,
    long PendingRedeliveryCount,
    long DeadLetterCount,
    string? LastDiscardReason);

/// <summary>MQ 消费者组 offset 重置请求。</summary>
public sealed record MqOffsetResetRequest(string ConsumerGroup, byte Mode, long Value = 0);

/// <summary>MQ 消费者组 offset 重置响应。</summary>
public sealed record MqOffsetResetResponse(string Topic, string ConsumerGroup, long NextOffset);

/// <summary>
/// MQ Topic 保留窗口与运行期 retention 参数响应。
/// </summary>
/// <param name="Topic">Topic 名称。</param>
/// <param name="RetainedStartOffset">当前仍可读取的第一条 offset。</param>
/// <param name="RetainedEndOffset">当前仍可读取的最后一条 offset；空 topic 时为 <c>RetainedStartOffset - 1</c>。</param>
/// <param name="RetainedMessages">当前保留的消息数量。</param>
/// <param name="TrimmedBeforeOffset">已被 retention / ack tombstone 裁剪掉的边界 offset。</param>
/// <param name="RetentionMaxAgeSeconds">按时间保留的最长秒数；为空表示未启用时间裁剪。</param>
/// <param name="RetentionMaxBytes">按 topic 保留的最大段字节数；为空表示未启用大小裁剪。</param>
/// <param name="RetentionIntervalSeconds">后台 retention worker 检查间隔秒数；小于等于 0 表示仅手动裁剪。</param>
/// <param name="TrimAcknowledgedMessages">是否按所有消费者组最小 ack offset 裁剪已消费消息。</param>
/// <param name="AckRetentionMinOffsetDelta">Ack retention 写入 tombstone 的最小推进间隔。</param>
/// <param name="SegmentMaxBytes">单 topic 段文件最大字节数。</param>
/// <param name="HotTailMaxBytes">目录模式下单 topic 常驻热尾 payload 字节上限。</param>
/// <param name="SegmentCacheSize">冷读段句柄 LRU 缓存上限。</param>
public sealed record MqRetentionResponse(
    string Topic,
    long RetainedStartOffset,
    long RetainedEndOffset,
    long RetainedMessages,
    long TrimmedBeforeOffset,
    double? RetentionMaxAgeSeconds,
    long? RetentionMaxBytes,
    double RetentionIntervalSeconds,
    bool TrimAcknowledgedMessages,
    long AckRetentionMinOffsetDelta,
    long SegmentMaxBytes,
    long HotTailMaxBytes,
    int SegmentCacheSize);

// ---- M29 A #245 多模型只读管理契约 ----

/// <summary>
/// KV keyspace 列表响应。
/// </summary>
/// <param name="Keyspaces">按名称升序排列的 keyspace 名称。</param>
public sealed record KvKeyspaceListResponse(IReadOnlyList<string> Keyspaces);

/// <summary>
/// KV 游标扫描请求。
/// </summary>
/// <param name="Prefix">key 前缀；为空时扫描全部 key。</param>
/// <param name="Cursor">上一页返回的 <see cref="KvScanCursorResponse.NextCursor"/>；首页为空。</param>
/// <param name="Limit">单页最大返回行数；默认 100，上限 1000。</param>
public sealed record KvScanCursorRequest(string? Prefix = null, string? Cursor = null, int? Limit = null);

/// <summary>
/// KV 游标扫描响应。
/// </summary>
/// <param name="Entries">本页记录，按 key 字节序升序。</param>
/// <param name="NextCursor">下一页游标；无更多数据时为 null。</param>
/// <param name="HasMore">是否可能还有下一页。</param>
public sealed record KvScanCursorResponse(
    IReadOnlyList<KvEntryResponse> Entries,
    string? NextCursor,
    bool HasMore);

/// <summary>
/// 向量索引统计响应。
/// </summary>
/// <param name="Indexes">当前数据库声明的全部向量索引。</param>
public sealed record VectorIndexStatResponse(IReadOnlyList<VectorIndexStat> Indexes);

/// <summary>
/// 单个向量索引的声明级统计。
/// </summary>
/// <param name="Measurement">所属 measurement。</param>
/// <param name="Column">向量列名。</param>
/// <param name="Kind">索引类型（Hnsw / IvfFlat / IvfPq / Vamana）。</param>
/// <param name="Dimension">向量维度；未声明时为 null。</param>
/// <param name="Metric">距离度量（cosine / l2 / inner_product）。</param>
/// <param name="Params">图参数（如 HNSW m / ef）。</param>
/// <param name="RowCount">当前可见向量点数量；统计失败或未计算时为 null。</param>
public sealed record VectorIndexStat(
    string Measurement,
    string Column,
    string Kind,
    int? Dimension,
    string Metric,
    IReadOnlyList<KeyValueInfo> Params,
    long? RowCount = null);

/// <summary>
/// 向量检索预览请求。走既有 <c>knn(...)</c> data-plane，不新增查询语义。
/// </summary>
/// <param name="Measurement">目标 measurement。</param>
/// <param name="Column">向量列名。</param>
/// <param name="Query">查询向量。</param>
/// <param name="TopK">返回前 K 条；默认 10，上限 100。</param>
/// <param name="Metric">距离度量；为空时使用 cosine。</param>
/// <param name="Filter">受限 WHERE 条件，仅支持 TAG 等值与 time 数值范围的 AND 组合。</param>
public sealed record VectorSearchPreviewRequest(
    string Measurement,
    string Column,
    float[] Query,
    int? TopK = null,
    string? Metric = null,
    string? Filter = null);

/// <summary>
/// 向量 playground 文本嵌入请求。复用现有 Copilot embedding provider，不新增独立模型配置。
/// </summary>
/// <param name="Text">待嵌入文本。</param>
public sealed record VectorEmbedPreviewRequest(string Text);

/// <summary>
/// 向量 playground 文本嵌入响应。
/// </summary>
/// <param name="Vector">生成的 embedding 向量。</param>
/// <param name="Dimension">向量维度。</param>
public sealed record VectorEmbedPreviewResponse(float[] Vector, int Dimension);

/// <summary>
/// 向量检索预览响应。
/// </summary>
/// <param name="Hits">命中列表，按距离升序。</param>
public sealed record VectorSearchPreviewResponse(IReadOnlyList<VectorSearchPreviewHit> Hits);

/// <summary>
/// 向量检索预览命中项。
/// </summary>
/// <param name="TimestampUtc">命中点时间戳（UTC ticks）。</param>
/// <param name="Distance">与查询向量的距离。</param>
/// <param name="Tags">命中序列的 Tag 值。</param>
/// <param name="Fields">同一时间戳上的 Field 值（向量字段以预览字符串表示）。</param>
public sealed record VectorSearchPreviewHit(
    long TimestampUtc,
    double Distance,
    IReadOnlyList<KeyValueInfo>? Tags = null,
    IReadOnlyList<KeyValueInfo>? Fields = null);

/// <summary>
/// 全文索引统计响应。
/// </summary>
/// <param name="Indexes">当前数据库全部文档集合上的全文索引。</param>
public sealed record FullTextIndexStatResponse(IReadOnlyList<FullTextIndexStat> Indexes);

/// <summary>
/// 单个全文索引统计。
/// </summary>
/// <param name="Collection">所属文档集合。</param>
/// <param name="Name">索引名。</param>
/// <param name="Fields">被索引字段。</param>
/// <param name="Tokenizer">分词器 / analyzer 名称。</param>
/// <param name="DocumentCount">当前可见文档数。</param>
/// <param name="TermCount">当前可见字段词项数量；统计不可用时为空。</param>
public sealed record FullTextIndexStat(
    string Collection,
    string Name,
    IReadOnlyList<string> Fields,
    string Tokenizer,
    int DocumentCount,
    int? TermCount = null);

/// <summary>
/// 全文检索预览请求（BM25）。走既有全文检索 data-plane，不新增查询语义。
/// </summary>
/// <param name="Collection">文档集合。</param>
/// <param name="Index">全文索引名。</param>
/// <param name="Field">检索字段，或 <c>*</c>。</param>
/// <param name="Query">查询文本。</param>
/// <param name="TopK">返回前 K 条；默认 10，上限 100。</param>
/// <param name="Mode">检索模式：exact（默认）/ fuzzy。</param>
/// <param name="QueryKind">查询组合方式：all（默认）/ any / phrase。</param>
public sealed record FullTextSearchPreviewRequest(
    string Collection,
    string Index,
    string Field,
    string Query,
    int? TopK = null,
    string? Mode = null,
    string? QueryKind = null);

/// <summary>
/// 全文检索预览响应。
/// </summary>
/// <param name="Hits">命中列表，按 BM25 分数降序。</param>
public sealed record FullTextSearchPreviewResponse(IReadOnlyList<FullTextSearchPreviewHit> Hits);

/// <summary>
/// 全文检索预览命中项。
/// </summary>
/// <param name="DocumentId">文档 id。</param>
/// <param name="Score">BM25 相关性分数。</param>
public sealed record FullTextSearchPreviewHit(string DocumentId, double Score);

/// <summary>类型化全文检索请求，复用 Document 过滤、排序和分页语义。</summary>
/// <param name="Collection">文档集合名称。</param><param name="Index">全文索引名称。</param>
/// <param name="Field">索引字段或 <c>*</c>。</param><param name="Query">查询文本。</param>
/// <param name="PageSize">页大小。</param><param name="Skip">起始偏移。</param>
/// <param name="Mode">exact 或 fuzzy。</param><param name="QueryKind">all、any 或 phrase。</param>
/// <param name="Filter">可选 Document 过滤条件。</param><param name="Sort">稳定排序字段。</param>
/// <param name="Facets">facet 字段。</param><param name="Highlight">高亮配置。</param>
/// <param name="ContinuationToken">上一页 token。</param>
public sealed record FullTextSearchRequest(
    string Collection,
    string Index,
    string Field,
    string Query,
    int? PageSize = null,
    int Skip = 0,
    string? Mode = null,
    string? QueryKind = null,
    DocumentFilterContract? Filter = null,
    IReadOnlyList<DocumentSortContract>? Sort = null,
    IReadOnlyList<FullTextFacetRequest>? Facets = null,
    FullTextHighlightRequest? Highlight = null,
    string? ContinuationToken = null)
{
    /// <summary>可选执行预算；仅允许降低服务端硬上限。</summary>
    public SonnetDB.FullText.FullTextSearchBudgetOptions? Budget { get; init; }
}

/// <summary>全文 facet 请求。</summary>
/// <param name="Field">用于聚合的 JSON path。</param><param name="Limit">最多返回的桶数量。</param>
public sealed record FullTextFacetRequest(string Field, int Limit = 10);

/// <summary>全文高亮请求。</summary>
/// <param name="FragmentSize">单个片段最大字符数。</param><param name="MaxFragments">每条命中最多片段数。</param>
public sealed record FullTextHighlightRequest(int FragmentSize = 160, int MaxFragments = 3);

/// <summary>全文检索响应，包含稳定分页和 facet 元数据。</summary>
/// <param name="Collection">文档集合名称。</param><param name="Hits">命中列表。</param>
/// <param name="Facets">基于完整结构过滤命中集合计算的 facet 分布。</param><param name="NextContinuationToken">下一页 token。</param>
/// <param name="HasMore">是否还有下一页。</param><param name="PageSize">实际页大小。</param><param name="TotalHits">完整结构过滤命中总数；预算不足时请求失败且不返回部分结果。</param>
public sealed record FullTextSearchResponse(
    string Collection,
    IReadOnlyList<FullTextSearchHit> Hits,
    IReadOnlyList<FullTextFacetResult> Facets,
    string? NextContinuationToken,
    bool HasMore,
    int PageSize,
    int TotalHits);

/// <summary>一条全文检索命中。</summary>
/// <param name="DocumentId">稳定文档 ID。</param><param name="Score">BM25 评分。</param>
/// <param name="ScoreMetadata">评分元数据。</param><param name="MatchedTerms">实际命中词元。</param>
/// <param name="MatchedOffsets">命中文本偏移。</param><param name="Highlights">高亮片段。</param>
public sealed record FullTextSearchHit(
    string DocumentId,
    double Score,
    FullTextScoreMetadata ScoreMetadata,
    IReadOnlyList<string> MatchedTerms,
    IReadOnlyList<FullTextMatchedOffset> MatchedOffsets,
    IReadOnlyList<string> Highlights);

/// <summary>稳定的全文评分元数据。</summary>
/// <param name="Kind">评分算法名称。</param><param name="Version">元数据版本。</param><param name="QueryTerms">规范化查询词元。</param>
public sealed record FullTextScoreMetadata(string Kind, int Version, IReadOnlyList<string> QueryTerms);

/// <summary>命中文本的字符偏移。</summary>
/// <param name="Field">来源字段。</param><param name="Term">命中词元。</param><param name="Start">起始偏移。</param><param name="End">结束偏移。</param>
public sealed record FullTextMatchedOffset(string Field, string Term, int Start, int End);

/// <summary>facet 分布。</summary>
/// <param name="Field">facet 字段。</param><param name="Buckets">桶列表。</param>
public sealed record FullTextFacetResult(string Field, IReadOnlyList<FullTextFacetBucket> Buckets);

/// <summary>单个 facet 桶。</summary>
/// <param name="Value">facet 值。</param><param name="Count">命中数量。</param>
public sealed record FullTextFacetBucket(string Value, int Count);

/// <summary>
/// 分词器 analyze 请求。
/// </summary>
/// <param name="Tokenizer">分词器名称：unicode / cjk / jieba。</param>
/// <param name="Text">待分词文本。</param>
public sealed record FullTextAnalyzeRequest(string Tokenizer, string Text);

/// <summary>
/// 分词器 analyze 响应。
/// </summary>
/// <param name="Tokens">切词结果。</param>
public sealed record FullTextAnalyzeResponse(IReadOnlyList<FullTextTokenInfo> Tokens);

/// <summary>
/// 单个切词结果。
/// </summary>
/// <param name="Text">词元文本。</param>
/// <param name="StartOffset">在原文中的起始字符偏移。</param>
/// <param name="EndOffset">在原文中的结束字符偏移。</param>
/// <param name="PositionIncrement">相对上一个词元的位置增量。</param>
public sealed record FullTextTokenInfo(
    string Text,
    int StartOffset,
    int EndOffset,
    int PositionIncrement);

/// <summary>全文索引设置读取请求。</summary>
public sealed record FullTextSettingsRequest(string Collection, string Index);

/// <summary>全文分析器差异请求。</summary>
/// <param name="Collection">文档集合名称。</param><param name="Index">全文索引名称。</param>
/// <param name="Text">待分析文本。</param><param name="Tokenizer">可选的候选分词器。</param>
public sealed record FullTextAnalyzerDiffRequest(string Collection, string Index, string Text, string? Tokenizer = null);

/// <summary>全文分析器差异响应。</summary>
public sealed record FullTextAnalyzerDiffResponse(
    IReadOnlyList<FullTextTokenInfo> Current,
    IReadOnlyList<FullTextTokenInfo> Candidate,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Removed);

/// <summary>全文相关性解释请求。</summary>
public sealed record FullTextRelevanceExplainRequest(
    string Collection,
    string Index,
    string Field,
    string Query,
    string DocumentId,
    string? Mode = null,
    string? QueryKind = null);

/// <summary>全文重建任务请求。</summary>
public sealed record FullTextRebuildRequest(string Collection, string Index);

/// <summary>全文重建任务状态。</summary>
public sealed record FullTextRebuildStatusResponse(
    string State,
    int ProcessedDocuments,
    int? TotalDocuments,
    string? Error,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? CompletedUtc);

/// <summary>
/// MQ topic 列表响应。
/// </summary>
/// <param name="Topics">当前数据库下的全部 topic。</param>
public sealed record MqTopicListResponse(IReadOnlyList<MqTopicInfo> Topics);

/// <summary>
/// 单个 MQ topic 概览。
/// </summary>
/// <param name="Topic">Topic 名称（不含数据库前缀）。</param>
/// <param name="MessageCount">当前保留的消息数量。</param>
/// <param name="NextOffset">下一条消息 offset（高水位）。</param>
public sealed record MqTopicInfo(string Topic, long MessageCount, long NextOffset);

/// <summary>
/// MQ topic offset / 消费 lag 响应。
/// </summary>
/// <param name="Topic">Topic 名称。</param>
/// <param name="NextOffset">下一条消息 offset（高水位）。</param>
/// <param name="Consumers">各消费者组的已提交 offset 与 lag。</param>
public sealed record MqOffsetsResponse(
    string Topic,
    long NextOffset,
    IReadOnlyList<MqConsumerLag> Consumers);

/// <summary>
/// 单个消费者组的 offset / lag。
/// </summary>
/// <param name="ConsumerGroup">消费者组名称。</param>
/// <param name="CommittedOffset">已提交（下一条待消费）offset。</param>
/// <param name="Lag">落后高水位的消息数（NextOffset − CommittedOffset）。</param>
public sealed record MqConsumerLag(string ConsumerGroup, long CommittedOffset, long Lag);

/// <summary>
/// MQ 按 offset 浏览请求。只读，不改变任何消费者组状态。
/// </summary>
/// <param name="FromOffset">起始 offset；默认从 0 开始。</param>
/// <param name="MaxCount">最多返回消息数量；默认 100，上限 1000。</param>
public sealed record MqBrowseRequest(long? FromOffset = null, int? MaxCount = null);

/// <summary>
/// MQ 按 offset 浏览响应。
/// </summary>
/// <param name="Messages">消息列表，按 offset 升序。</param>
public sealed record MqBrowseResponse(IReadOnlyList<MqMessageResponse> Messages);

/// <summary>
/// MQ topic 管理面监控响应。
/// </summary>
/// <param name="Topic">Topic 名称。</param>
/// <param name="MessageCount">当前保留的消息数量。</param>
/// <param name="NextOffset">下一条消息 offset（高水位）。</param>
/// <param name="RetainedStartOffset">当前保留窗口的起始 offset。</param>
/// <param name="Consumers">消费组进度快照。</param>
/// <param name="Retention">当前 SonnetMQ retention 配置。</param>
/// <param name="DeadLetter">基于现有 topic 的 DLQ 展示信息；不改变队列投递语义。</param>
public sealed record MqMonitorResponse(
    string Topic,
    long MessageCount,
    long NextOffset,
    long RetainedStartOffset,
    IReadOnlyList<MqConsumerMonitorInfo> Consumers,
    MqRetentionPolicyInfo Retention,
    MqDeadLetterInfo DeadLetter);

/// <summary>
/// 单个消费组的管理面监控信息。
/// </summary>
/// <param name="ConsumerGroup">消费者组名称。</param>
/// <param name="CommittedOffset">已提交（下一条待消费）offset。</param>
/// <param name="Lag">落后高水位的消息数。</param>
/// <param name="ProgressRatio">在当前 topic 高水位内的进度比例，范围 0~1。</param>
/// <param name="Status">状态：caught_up / lagging / beyond_retention / idle。</param>
public sealed record MqConsumerMonitorInfo(
    string ConsumerGroup,
    long CommittedOffset,
    long Lag,
    double ProgressRatio,
    string Status);

/// <summary>
/// SonnetMQ retention 配置快照。
/// </summary>
/// <param name="MaxAgeMilliseconds">按时间保留的最大年龄；未配置时为 null。</param>
/// <param name="MaxBytes">按 topic 保留的最大段文件字节数；未配置时为 null。</param>
/// <param name="RetentionIntervalMilliseconds">后台 retention worker 检查间隔。</param>
/// <param name="TrimAcknowledgedMessages">是否按所有消费组最小 ack offset 裁剪已确认消息。</param>
/// <param name="AckRetentionMinOffsetDelta">ack retention 写入 tombstone 的最小 offset 推进量。</param>
/// <param name="SegmentMaxBytes">单个 topic 段文件最大字节数。</param>
/// <param name="HotTailMaxBytes">内存热尾部 payload 字节上限。</param>
/// <param name="SegmentCacheSize">冷读段句柄 LRU 缓存上限。</param>
public sealed record MqRetentionPolicyInfo(
    long? MaxAgeMilliseconds,
    long? MaxBytes,
    long RetentionIntervalMilliseconds,
    bool TrimAcknowledgedMessages,
    long AckRetentionMinOffsetDelta,
    long SegmentMaxBytes,
    long HotTailMaxBytes,
    int SegmentCacheSize);

/// <summary>
/// DLQ 展示信息。当前 SonnetMQ 未内置死信投递语义，管理面只按 topic 命名约定发现可浏览候选。
/// </summary>
/// <param name="Mode">候选发现模式：topic_convention / not_configured。</param>
/// <param name="CandidateTopics">可作为当前 topic DLQ 浏览入口的候选 topic。</param>
/// <param name="ActiveTopic">默认候选 topic；没有候选时为 null。</param>
public sealed record MqDeadLetterInfo(
    string Mode,
    IReadOnlyList<string> CandidateTopics,
    string? ActiveTopic);

/// <summary>
/// <c>POST /v1/auth/login</c> 请求体。
/// </summary>
/// <param name="Username">用户名。</param>
/// <param name="Password">明文密码。</param>
public sealed record LoginRequest(string Username, string Password);

/// <summary>
/// 登录成功响应：返回新颁发的 API token。token 明文仅在此处返回一次，
/// 服务端只持久化其 SHA-256 哈希。
/// </summary>
/// <param name="Username">用户名。</param>
/// <param name="Token">Bearer token 明文。</param>
/// <param name="TokenId">token 标识符（如 <c>tok_abcdef</c>）。</param>
/// <param name="IsSuperuser">是否为超级用户。</param>
public sealed record LoginResponse(string Username, string Token, string TokenId, bool IsSuperuser);

/// <summary>
/// <c>GET /v1/setup/status</c> 返回的安装状态。
/// </summary>
/// <param name="NeedsSetup">是否需要首次安装。</param>
/// <param name="SuggestedServerId">首次安装时推荐的服务器 ID。</param>
/// <param name="ServerId">当前已配置的服务器 ID。</param>
/// <param name="Organization">当前已配置的组织名称。</param>
/// <param name="UserCount">当前用户数。</param>
/// <param name="DatabaseCount">当前数据库数。</param>
public sealed record SetupStatusResponse(
    bool NeedsSetup,
    string SuggestedServerId,
    string? ServerId,
    string? Organization,
    int UserCount,
    int DatabaseCount);

/// <summary>
/// <c>POST /v1/setup/initialize</c> 的请求体。
/// </summary>
/// <param name="ServerId">当前服务器 ID。</param>
/// <param name="Organization">所属组织名称。</param>
/// <param name="Username">初始管理员用户名。</param>
/// <param name="Password">初始管理员密码。</param>
/// <param name="BearerToken">初始管理员 Bearer Token 明文。</param>
public sealed record SetupInitializeRequest(
    string ServerId,
    string Organization,
    string Username,
    string Password,
    string BearerToken);

/// <summary>
/// 首次安装成功响应。返回服务器身份信息以及可直接登录的管理员凭据。
/// </summary>
/// <param name="ServerId">当前服务器 ID。</param>
/// <param name="Organization">所属组织名称。</param>
/// <param name="Username">管理员用户名。</param>
/// <param name="Token">管理员 Bearer Token 明文。</param>
/// <param name="TokenId">管理员 Bearer Token 的 token id。</param>
/// <param name="IsSuperuser">是否超级用户。</param>
public sealed record SetupInitializeResponse(
    string ServerId,
    string Organization,
    string Username,
    string Token,
    string TokenId,
    bool IsSuperuser);
