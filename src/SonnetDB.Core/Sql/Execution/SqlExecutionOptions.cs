namespace SonnetDB.Sql.Execution;

/// <summary>单次 SQL 执行及过程/触发器调用链的治理选项。</summary>
public sealed record SqlExecutionOptions
{
    /// <summary>默认嵌入式执行选项。</summary>
    public static SqlExecutionOptions Default { get; } = new();

    /// <summary>取消令牌。</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>
    /// 允许直接有序查询返回需要释放的 <see cref="SqlStreamingSelectResult"/>。
    /// 不适用的语句仍返回原先的执行结果。
    /// </summary>
    public bool StreamResults { get; init; }

    /// <summary>
    /// 实验性选项，允许单字段时序窗口直接从有序点流更新状态。默认关闭。
    /// 仅影响嵌入式 SQL 的输入处理，结果仍按原有方式物化。混合读写需先评估写入尾延迟。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool EnableSingleFieldWindowStreaming { get; init; }

    /// <summary>当前逻辑连接拥有的临时关系对象会话；内部过程调用沿用同一个实例。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SqlSessionContext? SessionContext { get; init; }

    /// <summary>
    /// 可选的绝对执行截止时间（UTC）。到达截止时间后，SQL 执行按取消处理；调用方仍可通过
    /// <see cref="CancellationToken"/> 提前取消。该属性只约束当前调用，不改变事务持久化后的恢复语义。
    /// </summary>
    public DateTimeOffset? DeadlineUtc { get; init; }

    /// <summary>审计调用方标识；不记录参数值或行数据。</summary>
    public string Caller { get; init; } = "embedded";

    /// <summary>调用方是否具备当前数据库写权限。</summary>
    public bool CanWrite { get; init; } = true;

    /// <summary>
    /// 调用方是否具备当前数据库的 Admin 权限。创建或修改可能触发外部网络连接、监听端口等
    /// 高风险基础设施定义时，必须同时检查此权限；嵌入式默认值保持向后兼容。
    /// </summary>
    public bool CanAdminister { get; init; } = true;

    /// <summary>单次调用链最多执行的 body 语句数。</summary>
    public int MaxRoutineStatements { get; init; } = 64;

    /// <summary>过程与触发器调用链最大深度。</summary>
    public int MaxRoutineDepth { get; init; } = 8;

    /// <summary>单次过程调用累计允许返回的最大结果行数。</summary>
    public int MaxRoutineResultRows { get; init; } = 10_000;

    /// <summary>供数据客户端保留文本 CALL 的全部结果；默认保持直接 SQL 执行的最后结果返回形态。</summary>
    public bool CaptureProcedureResults { get; init; }

    /// <summary>调用链中同时存活的 transition set 最大行数；UPDATE 的 OLD/NEW 算一对。</summary>
    public int MaxTriggerTransitionRows { get; init; } = 100_000;

    /// <summary>调用链中 transition set 的保守内存预算（字节），超限则回滚语句。</summary>
    public long MaxTriggerTransitionBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>单事务最多保留的提交阶段触发器调用数。</summary>
    public int MaxDeferredTriggerInvocations { get; init; } = 100_000;

    /// <summary>单事务延迟触发器队列的保守内存上限（字节）。</summary>
    public long MaxDeferredTriggerBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>提交锁等待及延迟触发器执行的协作超时（毫秒）；持久化开始后不再中断。</summary>
    public int TransactionCommitTimeoutMilliseconds { get; init; } = 30_000;

    /// <summary>普通自动提交 UPDATE 发生单行锁冲突时，同一行可排队的请求数。默认 0 关闭，启用范围为 1～1024。</summary>
    public int MaxWaitersPerRow { get; init; }

    /// <summary>
    /// 同一数据库内启用本预算的普通自动提交 UPDATE 可同时等待行锁的请求总数。
    /// 默认 <c>null</c> 关闭，允许 0～1024。0 表示仅允许无需等待的更新。
    /// </summary>
    public int? MaxUpdateLockWaitersPerDatabase { get; init; }

    /// <summary>
    /// 可选的单查询阻塞算子内存上限（字节）；为空时使用数据库的
    /// <see cref="SonnetDB.Engine.SqlMemoryOptions.QueryLimitBytes"/>。
    /// </summary>
    public long? BlockingOperatorMemoryLimitBytes { get; init; }

    /// <summary>
    /// 单条语句的有序临时文件 live 字节上限，涵盖归并时并存的输入和输出文件。
    /// 未配置时，流式排序使用 8 GiB 上限。
    /// </summary>
    public long? SortSpillMaxBytes { get; init; }

    /// <summary>
    /// 可选的单条受支持查询或关系 DML 调用链累计物化行数上限。子查询、CTE、集合运算、阻塞算子
    /// 和 DML mutation 共用预算，同一行在不同物化阶段会重复计入；超限拒绝执行，不返回截断结果。
    /// 为空时不增加物化行数限制。显式设置此属性或 <see cref="MaxMaterializedBytes"/> 时，
    /// 支持关系表 SELECT、EXPLAIN SELECT、关系表 INSERT/UPDATE/DELETE（含 INSERT SELECT 和 RETURNING），
    /// 以及直接 measurement 的 raw SELECT、标量投影、WHERE、多键 ORDER BY 和 LIMIT/OFFSET，
    /// 以及直接文档集合（含 TTL）raw SELECT 和单列结果名排序、直接原生 Graph 标量查询，
    /// 以及直接 knn、vector_search 和 json_each/json_table 的有界候选与标量投影。
    /// 各模型只支持已声明的过滤和分页子集；候选、排序快照与结果可能分别计费。
    /// 未支持的聚合、窗口、JOIN、去重、嵌套来源、例程、用户函数、DDL 与事务控制在执行前拒绝。
    /// </summary>
    public long? MaxMaterializedRows { get; init; }

    /// <summary>
    /// 可选的单条受支持查询或关系 DML 调用链累计物化估算字节上限。包含 mutation 行容器、标量、
    /// 字符串和二进制值的估算，并收紧共享阻塞算子的字节预算；不代表 CLR heap 的精确硬上限。
    /// 为空时不增加物化字节限制。该选项的支持范围与 <see cref="MaxMaterializedRows"/> 一致。
    /// </summary>
    public long? MaxMaterializedBytes { get; init; }

    /// <summary>REST 显式预览的内部行数上限；仅顶层单表 SELECT 可在执行期早停。</summary>
    internal int? PreviewMaxRows { get; init; }

    /// <summary>REST 显式预览的估算结果保留字节上限；不代表物理堆内存上限。</summary>
    internal long? PreviewMaxBytes { get; init; }

    /// <summary>是否允许在估算收益成立且资源足够时启用受控 SQL 并行。</summary>
    public bool EnableParallelism { get; init; } = true;

    /// <summary>单条 SQL 的并行 worker 上限；为空时使用数据库配置。</summary>
    public int? MaxDegreeOfParallelism { get; init; }

    /// <summary>覆盖数据库默认并行准入行数阈值；为空时使用数据库配置。</summary>
    public long? ParallelismMinRows { get; init; }

    /// <summary>
    /// 参数无关的查询 fingerprint。未提供时由 AST 生成；不会保存 SQL 参数或行内容。
    /// </summary>
    public string? QueryFingerprint { get; init; }

    /// <summary>参数敏感运行时反馈指纹；仅由已绑定参数的 SQL 入口设置。</summary>
    internal string? ParameterSensitiveQueryFingerprint { get; init; }

    /// <summary>可选的内部执行证据收集器；不进入公开 JSON 或持久化合同。</summary>
    internal SqlExecutionMetrics? Metrics { get; init; }

    /// <summary>当前 HTTP INSERT 的阶段诊断，仅随单条语句传入。</summary>
    internal SqlMeasurementInsertTiming? MeasurementInsertTiming { get; init; }

    /// <summary>远程旧协议不能接收原生时长；内部子调用继承根执行合同。</summary>
    internal bool AllowDurationResults { get; init; } = true;

    /// <summary>远程 v6 以下的协议不能接收原生 DateTimeOffset。</summary>
    internal bool AllowDateTimeOffsetResults { get; init; } = true;

    /// <summary>远程 v7 以下的协议不能接收精确 DATETIME2 声明。</summary>
    internal bool AllowDateTime2Results { get; init; } = true;

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Caller);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxRoutineStatements);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxRoutineDepth);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxRoutineDepth, 64);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxRoutineResultRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxTriggerTransitionRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxTriggerTransitionBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxDeferredTriggerInvocations);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxDeferredTriggerInvocations, 100_000);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxDeferredTriggerBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(TransactionCommitTimeoutMilliseconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(TransactionCommitTimeoutMilliseconds, 120_000);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxWaitersPerRow);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxWaitersPerRow, 1_024);
        if (MaxUpdateLockWaitersPerDatabase is { } updateLimit)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(updateLimit);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(updateLimit, 1_024);
        }
        if (BlockingOperatorMemoryLimitBytes is { } memoryLimit)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(memoryLimit);
        if (SortSpillMaxBytes is { } spillLimit)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(spillLimit);
        if (MaxMaterializedRows is { } materializedRows)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(materializedRows);
        if (MaxMaterializedBytes is { } materializedBytes)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(materializedBytes);
        if (PreviewMaxRows is { } previewRows)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(previewRows);
        if (PreviewMaxBytes is { } previewBytes)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(previewBytes);
        if (PreviewMaxBytes is not null && PreviewMaxRows is null)
            throw new ArgumentException("预览字节预算需要同时指定预览行数预算。", nameof(PreviewMaxBytes));
        if (MaxDegreeOfParallelism is { } degree)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(degree);
        if (ParallelismMinRows is { } minRows)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minRows);
    }

    internal bool HasMaterializationLimits => MaxMaterializedRows is not null || MaxMaterializedBytes is not null;

    /// <summary>
    /// 创建把调用方取消令牌和绝对截止时间合并起来的有界令牌源。
    /// </summary>
    /// <returns>需要由调用方释放的令牌源；没有截止时间时返回 <see langword="null"/>。</returns>
    internal CancellationTokenSource? CreateDeadlineSource()
    {
        if (DeadlineUtc is not { } deadline)
            return null;

        var source = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        TimeSpan remaining = deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
            source.Cancel();
        else if (remaining > TimeSpan.FromMilliseconds(int.MaxValue))
            // CancellationTokenSource 的计时器接受 int 毫秒；超长绝对期限先设置
            // 最大可表示的单次预算，执行循环仍会在每次入口重新检查绝对期限。
            source.CancelAfter(int.MaxValue);
        else
            source.CancelAfter(remaining);
        return source;
    }
}
