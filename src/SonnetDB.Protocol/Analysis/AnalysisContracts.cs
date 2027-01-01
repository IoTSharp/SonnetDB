using System.Text.Json.Serialization;

namespace SonnetDB.Analysis;

/// <summary>业务分析任务的稳定状态名称。</summary>
public static class AnalysisJobStatuses
{
    /// <summary>已创建，等待队列投递或恢复。</summary>
    public const string Queued = "queued";
    /// <summary>已有 worker 执行。</summary>
    public const string Running = "running";
    /// <summary>结果已原子发布。</summary>
    public const string Completed = "completed";
    /// <summary>已确认失败且不会自动继续。</summary>
    public const string Failed = "failed";
    /// <summary>调用方请求取消，任务已停止。</summary>
    public const string Cancelled = "cancelled";
    /// <summary>外部提交结果无法确认。</summary>
    public const string Unknown = "unknown";
    /// <summary>需要显式对账后才能继续。</summary>
    public const string AwaitingReconciliation = "awaiting-reconciliation";
    /// <summary>结果已由人工审核。</summary>
    public const string HumanReviewed = "human-reviewed";
    /// <summary>消息达到队列重试上限并进入死信。</summary>
    public const string DeadLettered = "dead-lettered";
}

/// <summary>平台内置的通用分析类型。</summary>
public static class AnalysisJobTypes
{
    /// <summary>工单或问题分析。</summary>
    public const string WorkOrder = "work_order";
    /// <summary>巡检或检查分析。</summary>
    public const string Inspection = "inspection";
    /// <summary>健康摘要分析。</summary>
    public const string HealthSummary = "health_summary";
}

/// <summary>分析任务创建请求。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AnalysisJobCreateRequest
{
    /// <summary>调用方提供的幂等键。</summary>
    public string IdempotencyKey { get; init; } = string.Empty;
    /// <summary>分析类型。使用 <see cref="AnalysisJobTypes"/> 中的稳定名称。</summary>
    public string AnalysisType { get; init; } = string.Empty;
    /// <summary>业务对象类型，例如 ticket 或 inspection。</summary>
    public string BusinessObjectType { get; init; } = string.Empty;
    /// <summary>业务对象稳定 ID。</summary>
    public string BusinessObjectId { get; init; } = string.Empty;
    /// <summary>输入快照内容 hash。</summary>
    public string InputSnapshotHash { get; init; } = string.Empty;
    /// <summary>输入来源版本。</summary>
    public string? InputVersion { get; init; }
    /// <summary>来源版本或业务数据版本。</summary>
    public string? SourceVersion { get; init; }
    /// <summary>输入覆盖开始时间。</summary>
    public DateTimeOffset? InputRangeStartUtc { get; init; }
    /// <summary>输入覆盖结束时间。</summary>
    public DateTimeOffset? InputRangeEndUtc { get; init; }
    /// <summary>Provider 名称。</summary>
    public string Provider { get; init; } = string.Empty;
    /// <summary>模型名称。</summary>
    public string Model { get; init; } = string.Empty;
    /// <summary>embedding profile 名称。</summary>
    public string? EmbeddingProfile { get; init; }
    /// <summary>prompt 合同版本。</summary>
    public string PromptVersion { get; init; } = string.Empty;
    /// <summary>创建时冻结的 provider 能力快照。</summary>
    public Dictionary<string, string> CapabilitySnapshot { get; init; } = new(StringComparer.Ordinal);
    /// <summary>经权限过滤后允许进入上下文的知识文档 ID。</summary>
    public List<string> AllowedDocumentIds { get; init; } = [];
    /// <summary>权限快照身份。</summary>
    public string? PermissionSnapshotId { get; init; }
    /// <summary>供分析 runner 使用的脱敏输入 JSON。</summary>
    public string? InputJson { get; init; }
    /// <summary>最大尝试次数，范围 1 至 10。</summary>
    public int MaxAttempts { get; init; } = 3;
    /// <summary>单次模型调用的超时秒数，范围 1 至 3600。</summary>
    public int TimeoutSeconds { get; init; } = 120;
}

/// <summary>结构化失败或未知结果原因。</summary>
public sealed record AnalysisFailure(
    string Code,
    string Category,
    string Message,
    bool Retryable,
    bool OutcomeUnknown,
    DateTimeOffset OccurredAtUtc);

/// <summary>持久化的业务分析任务。</summary>
public sealed record AnalysisJobRecord
{
    /// <summary>任务稳定身份。</summary>
    public Guid JobId { get; init; }
    /// <summary>幂等键。</summary>
    public string IdempotencyKey { get; init; } = string.Empty;
    /// <summary>分析类型。</summary>
    public string AnalysisType { get; init; } = string.Empty;
    /// <summary>业务对象类型。</summary>
    public string BusinessObjectType { get; init; } = string.Empty;
    /// <summary>业务对象 ID。</summary>
    public string BusinessObjectId { get; init; } = string.Empty;
    /// <summary>输入快照 hash。</summary>
    public string InputSnapshotHash { get; init; } = string.Empty;
    /// <summary>输入来源版本。</summary>
    public string? InputVersion { get; init; }
    /// <summary>来源版本。</summary>
    public string? SourceVersion { get; init; }
    /// <summary>输入时间范围开始。</summary>
    public DateTimeOffset? InputRangeStartUtc { get; init; }
    /// <summary>输入时间范围结束。</summary>
    public DateTimeOffset? InputRangeEndUtc { get; init; }
    /// <summary>Provider 名称。</summary>
    public string Provider { get; init; } = string.Empty;
    /// <summary>模型名称。</summary>
    public string Model { get; init; } = string.Empty;
    /// <summary>embedding profile。</summary>
    public string? EmbeddingProfile { get; init; }
    /// <summary>prompt 版本。</summary>
    public string PromptVersion { get; init; } = string.Empty;
    /// <summary>能力快照。</summary>
    public Dictionary<string, string> CapabilitySnapshot { get; init; } = new(StringComparer.Ordinal);
    /// <summary>权限允许的知识文档 ID。</summary>
    public List<string> AllowedDocumentIds { get; init; } = [];
    /// <summary>权限快照身份。</summary>
    public string? PermissionSnapshotId { get; init; }
    /// <summary>脱敏输入 JSON。</summary>
    public string? InputJson { get; init; }
    /// <summary>任务状态。</summary>
    public string Status { get; init; } = AnalysisJobStatuses.Queued;
    /// <summary>已创建的尝试次数。</summary>
    public int AttemptCount { get; init; }
    /// <summary>显式对账 retry 使用的队列消息代次。</summary>
    public long QueueGeneration { get; init; }
    /// <summary>最大尝试次数。</summary>
    public int MaxAttempts { get; init; }
    /// <summary>单次调用超时秒数。</summary>
    public int TimeoutSeconds { get; init; }
    /// <summary>创建时间。</summary>
    public DateTimeOffset CreatedUtc { get; init; }
    /// <summary>开始执行时间。</summary>
    public DateTimeOffset? StartedUtc { get; init; }
    /// <summary>完成时间。</summary>
    public DateTimeOffset? CompletedUtc { get; init; }
    /// <summary>当前尝试 ID。</summary>
    public Guid? CurrentAttemptId { get; init; }
    /// <summary>当前已发布结果版本。</summary>
    public long ResultVersion { get; init; }
    /// <summary>是否收到取消请求。</summary>
    public bool CancellationRequested { get; init; }
    /// <summary>最近一次结构化失败或未知原因。</summary>
    public AnalysisFailure? Failure { get; init; }
}

/// <summary>一次模型执行尝试。</summary>
public sealed record AnalysisJobAttemptRecord
{
    /// <summary>尝试 ID。</summary>
    public Guid AttemptId { get; init; }
    /// <summary>所属任务 ID。</summary>
    public Guid JobId { get; init; }
    /// <summary>从一开始计数的尝试序号。</summary>
    public int AttemptNumber { get; init; }
    /// <summary>尝试状态。</summary>
    public string Status { get; init; } = AnalysisJobStatuses.Running;
    /// <summary>worker 身份。</summary>
    public string WorkerId { get; init; } = string.Empty;
    /// <summary>开始时间。</summary>
    public DateTimeOffset StartedUtc { get; init; }
    /// <summary>完成时间。</summary>
    public DateTimeOffset? CompletedUtc { get; init; }
    /// <summary>队列主题。</summary>
    public string QueueTopic { get; init; } = string.Empty;
    /// <summary>队列 offset。</summary>
    public long? QueueOffset { get; init; }
    /// <summary>结构化失败或未知原因。</summary>
    public AnalysisFailure? Failure { get; init; }
}

/// <summary>一次模型 provider 调用记录。</summary>
public sealed record AnalysisModelRunRecord
{
    /// <summary>模型运行 ID。</summary>
    public Guid ModelRunId { get; init; }
    /// <summary>所属任务 ID。</summary>
    public Guid JobId { get; init; }
    /// <summary>所属尝试 ID。</summary>
    public Guid AttemptId { get; init; }
    /// <summary>Provider 名称。</summary>
    public string Provider { get; init; } = string.Empty;
    /// <summary>模型名称。</summary>
    public string Model { get; init; } = string.Empty;
    /// <summary>prompt 版本。</summary>
    public string PromptVersion { get; init; } = string.Empty;
    /// <summary>能力快照。</summary>
    public Dictionary<string, string> CapabilitySnapshot { get; init; } = new(StringComparer.Ordinal);
    /// <summary>运行状态。</summary>
    public string Status { get; init; } = string.Empty;
    /// <summary>开始时间。</summary>
    public DateTimeOffset StartedUtc { get; init; }
    /// <summary>完成时间。</summary>
    public DateTimeOffset? CompletedUtc { get; init; }
    /// <summary>输入 token 数。</summary>
    public long? InputTokens { get; init; }
    /// <summary>输出 token 数。</summary>
    public long? OutputTokens { get; init; }
    /// <summary>总 token 数。</summary>
    public long? TotalTokens { get; init; }
    /// <summary>响应正文 hash。</summary>
    public string? ResponseHash { get; init; }
    /// <summary>结构化失败或未知原因。</summary>
    public AnalysisFailure? Failure { get; init; }
}

/// <summary>结果中的一条可追溯业务声明。</summary>
public sealed record AnalysisClaim
{
    /// <summary>声明 ID。</summary>
    public string ClaimId { get; init; } = string.Empty;
    /// <summary>声明正文。</summary>
    public string ClaimText { get; init; } = string.Empty;
    /// <summary>支撑该声明的 evidence ID。</summary>
    public List<string> EvidenceIds { get; init; } = [];
    /// <summary>声明状态。</summary>
    public string Status { get; init; } = "supported";
    /// <summary>可选置信度。</summary>
    public double? Confidence { get; init; }
}

/// <summary>结果引用的一条原始来源或知识片段证据。</summary>
public sealed record AnalysisEvidenceReference
{
    /// <summary>证据稳定 ID。</summary>
    public string EvidenceId { get; init; } = string.Empty;
    /// <summary>来源类型，例如 rag-chunk、ticket 或 inspection。</summary>
    public string SourceType { get; init; } = string.Empty;
    /// <summary>来源稳定 ID。</summary>
    public string SourceId { get; init; } = string.Empty;
    /// <summary>可选 chunk ID。</summary>
    public string? ChunkId { get; init; }
    /// <summary>来源内容 hash。</summary>
    public string ContentHash { get; init; } = string.Empty;
    /// <summary>观察时间。</summary>
    public DateTimeOffset ObservedUtc { get; init; }
    /// <summary>引用起始 UTF-16 偏移。</summary>
    public long? StartOffset { get; init; }
    /// <summary>引用结束 UTF-16 偏移。</summary>
    public long? EndOffset { get; init; }
    /// <summary>引用正文 hash。</summary>
    public string? QuoteHash { get; init; }
    /// <summary>权限范围快照。</summary>
    public string? AccessScope { get; init; }
}

/// <summary>原子发布的分析结果版本。</summary>
public sealed record AnalysisResultRecord
{
    /// <summary>结果 ID。</summary>
    public Guid ResultId { get; init; }
    /// <summary>所属任务 ID。</summary>
    public Guid JobId { get; init; }
    /// <summary>结果版本，从 1 开始递增。</summary>
    public long Version { get; init; }
    /// <summary>产生该结果的尝试 ID。</summary>
    public Guid AttemptId { get; init; }
    /// <summary>产生该结果的模型运行 ID。</summary>
    public Guid ModelRunId { get; init; }
    /// <summary>结果状态。</summary>
    public string Status { get; init; } = AnalysisJobStatuses.Completed;
    /// <summary>结果摘要。</summary>
    public string Summary { get; init; } = string.Empty;
    /// <summary>结构化结果 JSON。</summary>
    public string? StructuredResultJson { get; init; }
    /// <summary>可追溯声明。</summary>
    public List<AnalysisClaim> Claims { get; init; } = [];
    /// <summary>证据引用。</summary>
    public List<AnalysisEvidenceReference> Evidence { get; init; } = [];
    /// <summary>人工审核状态。</summary>
    public string HumanReviewStatus { get; init; } = "pending";
    /// <summary>发布时间。</summary>
    public DateTimeOffset PublishedUtc { get; init; }
}

/// <summary>人工反馈记录。</summary>
public sealed record AnalysisFeedbackRecord
{
    /// <summary>反馈 ID。</summary>
    public Guid FeedbackId { get; init; }
    /// <summary>所属任务 ID。</summary>
    public Guid JobId { get; init; }
    /// <summary>被审核的结果版本。</summary>
    public long ResultVersion { get; init; }
    /// <summary>审核主体。</summary>
    public string Reviewer { get; init; } = string.Empty;
    /// <summary>审核状态。</summary>
    public string ReviewStatus { get; init; } = "human-reviewed";
    /// <summary>可选标签。</summary>
    public string? Label { get; init; }
    /// <summary>可选反馈文本。</summary>
    public string? Comment { get; init; }
    /// <summary>创建时间。</summary>
    public DateTimeOffset CreatedUtc { get; init; }
}

/// <summary>人工反馈请求。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AnalysisFeedbackRequest
{
    /// <summary>被审核的结果版本。</summary>
    public long ResultVersion { get; init; }
    /// <summary>审核主体。</summary>
    public string Reviewer { get; init; } = string.Empty;
    /// <summary>审核状态。</summary>
    public string ReviewStatus { get; init; } = "human-reviewed";
    /// <summary>可选标签。</summary>
    public string? Label { get; init; }
    /// <summary>可选反馈文本。</summary>
    public string? Comment { get; init; }
}

/// <summary>任务创建结果。</summary>
public sealed record AnalysisJobCreateResponse(AnalysisJobRecord Job, bool ExistingIdempotentJob);

/// <summary>任务详情，包含当前尝试、结果和证据。</summary>
public sealed record AnalysisJobDetails(
    AnalysisJobRecord Job,
    IReadOnlyList<AnalysisJobAttemptRecord> Attempts,
    IReadOnlyList<AnalysisModelRunRecord> ModelRuns,
    IReadOnlyList<AnalysisResultRecord> Results,
    IReadOnlyList<AnalysisFeedbackRecord> Feedback);

/// <summary>任务分页结果。</summary>
public sealed record AnalysisJobPage(IReadOnlyList<AnalysisJobRecord> Jobs, string? ContinuationToken);

/// <summary>分析任务管理动作结果。</summary>
public sealed record AnalysisJobMutationResponse(Guid JobId, string Action);

/// <summary>显式对账请求。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AnalysisReconciliationRequest
{
    /// <summary>对账动作，retry、fail 或 complete。</summary>
    public string Action { get; init; } = string.Empty;
    /// <summary>对账说明。</summary>
    public string Reason { get; init; } = string.Empty;
    /// <summary>complete 时的结果摘要。</summary>
    public string? Summary { get; init; }
    /// <summary>complete 时的结构化 JSON。</summary>
    public string? StructuredResultJson { get; init; }
}
