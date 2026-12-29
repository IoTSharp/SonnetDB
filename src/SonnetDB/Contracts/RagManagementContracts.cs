using System.Text.Json.Serialization;

namespace SonnetDB.Contracts;

/// <summary>RAG 管理请求；只接受服务端已配置 profile 的身份，不接受凭据或 provider 地址。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RagManagementRequest
{
    /// <summary>generation stream。</summary>
    public string Stream { get; init; } = string.Empty;
    /// <summary>调用方观察到的 active revision；无 active 时为 0，必须显式提供。</summary>
    public long? ExpectedRevision { get; init; }
    /// <summary>ingest/rebuild/resume 使用的已配置 profile ID。</summary>
    public string? ProfileId { get; init; }
    /// <summary>resume/discard 使用的待处理 generation 身份。</summary>
    public string? PendingGenerationId { get; init; }
    /// <summary>cleanup 的 retired 发布时间截止点。</summary>
    public DateTimeOffset? RetiredBeforeUtc { get; init; }
    /// <summary>cleanup 最大处理 generation 数，范围 1 至 100。</summary>
    public int MaxGenerations { get; init; } = 20;
    /// <summary>ingest 的对象源引用；正文不会通过管理请求传输。</summary>
    public IReadOnlyList<RagDocumentSourceRequest>? Sources { get; init; }
}

/// <summary>RAG 文档源对象引用；必须固定到版本或 ETag。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RagDocumentSourceRequest
{
    /// <summary>公开网页 URL。与 bucket/key/versionId/ETag 互斥。</summary>
    public string? Url { get; init; }
    /// <summary>对象桶。</summary>
    public string Bucket { get; init; } = string.Empty;
    /// <summary>对象键。</summary>
    public string Key { get; init; } = string.Empty;
    /// <summary>可选的对象版本，提供后必须精确匹配。</summary>
    public string? VersionId { get; init; }
    /// <summary>可选的 ETag，提供后必须精确匹配。</summary>
    public string? ETag { get; init; }
    /// <summary>跨对象版本保持稳定的文档身份。</summary>
    public string? DocumentId { get; init; }
    /// <summary>可选 MIME 类型声明。已知对象类型必须匹配，不能把二进制改标为文本。</summary>
    public string? MimeType { get; init; }
    /// <summary>对象源可选预处理方式。layout 用于 PDF、DOCX、Markdown、XLSX、CSV 和 TSV。</summary>
    public string? Preprocessing { get; init; }
    /// <summary>可选的期望源 SHA-256。</summary>
    public string? ExpectedSha256 { get; init; }
}

/// <summary>不包含凭据、外发地址、文件路径或内容的 profile 摘要。</summary>
/// <param name="Id">profile ID。</param><param name="Provider">provider 名称。</param>
/// <param name="Model">模型名称。</param><param name="Revision">模型版本。</param>
/// <param name="Dimensions">向量维度。</param><param name="Normalization">归一化。</param><param name="Metric">距离度量。</param>
public sealed record RagManagementProfile(string Id, string Provider, string Model, string Revision,
    int Dimensions, string Normalization, string Metric);

/// <summary>当前已配置且可由管理 API 选择的 profile 列表。</summary>
/// <param name="Profiles">可信 profile 摘要。</param>
public sealed record RagManagementProfiles(IReadOnlyList<RagManagementProfile> Profiles);

/// <summary>持久待处理任务的脱敏摘要。</summary>
/// <param name="GenerationId">任务 generation 身份。</param><param name="ProfileId">profile 身份。</param>
/// <param name="ExpectedRevision">任务冻结时的 active revision。</param><param name="Contents">内容数。</param><param name="Chunks">分块数。</param>
public sealed record RagManagementPending(string GenerationId, string ProfileId, long ExpectedRevision, int Contents, int Chunks);

/// <summary>单个 stream 的 active 与 pending 状态，不包含正文或向量。</summary>
/// <param name="Stream">stream。</param><param name="ActiveRevision">active revision，无 active 时为 0。</param>
/// <param name="ActiveProfileId">active profile ID。</param><param name="ActiveContents">active 内容数。</param>
/// <param name="ActiveChunks">active 分块数。</param><param name="Pending">待处理任务。</param>
public sealed record RagManagementStatus(string Stream, long ActiveRevision, string? ActiveProfileId,
    int ActiveContents, int ActiveChunks, RagManagementPending? Pending);

/// <summary>管理操作完成结果；数据库 revision 是并发写入检查依据。</summary>
/// <param name="Operation">操作名称。</param><param name="Stream">stream。</param><param name="Status">completed 或 no_pending_task。</param>
/// <param name="Revision">结果 revision。</param><param name="RemovedRevisions">已清理版本。</param><param name="DeferredRevisions">因租约或保留期延迟的版本。</param>
public sealed record RagManagementResult(string Operation, string Stream, string Status, long Revision,
    IReadOnlyList<long> RemovedRevisions, IReadOnlyList<long> DeferredRevisions)
{
    /// <summary>文件摄取摘要；其他管理操作为空。</summary>
    public RagManagementIngestionSummary? Ingestion { get; init; }
}

/// <summary>一次文件摄取的脱敏结果与源摘要。</summary>
public sealed record RagManagementIngestionSummary(
    int Sources,
    int AddedContents,
    int UpdatedContents,
    int DeletedContents,
    int EmbeddedChunks,
    int ReusedChunks,
    IReadOnlyList<RagManagementAuditSource> SourceSummaries);

/// <summary>脱敏的 RAG 管理审计，不保存正文、向量、外发地址或异常正文。</summary>
/// <param name="OperationId">操作身份。</param><param name="StartedUtc">开始时间。</param><param name="Principal">主体。</param>
/// <param name="Operation">操作。</param><param name="StreamHash">stream 摘要。</param><param name="Status">started/succeeded/failed/cancelled。</param>
/// <param name="ExpectedRevision">调用方声明 revision。</param><param name="Revision">结果 revision。</param><param name="ErrorCode">稳定错误码。</param>
public sealed record RagManagementAuditEntry(Guid OperationId, DateTimeOffset StartedUtc, string Principal, string Operation,
    string StreamHash, string Status, long ExpectedRevision, long? Revision, string? ErrorCode)
{
    /// <summary>解析器、文件 hash、MIME 和对象版本摘要，不含正文。</summary>
    public IReadOnlyList<RagManagementAuditSource> Sources { get; init; }
        = Array.Empty<RagManagementAuditSource>();
}

/// <summary>RAG 文档摄取审计摘要，不保存文件名正文或异常正文。</summary>
public sealed record RagManagementAuditSource(
    string ParserId,
    string ParserVersion,
    string SourceHash,
    string MimeType,
    string ObjectVersion,
    int PageCount,
    int ParagraphCount)
{
    /// <summary>本次是否复用了同库、同流、同版本和同源摘要的文本快照。</summary>
    public bool ParseCacheHit { get; init; }
}

/// <summary>数据库范围内按开始时间倒序的有界审计页。</summary>
/// <param name="Entries">记录。</param><param name="ContinuationToken">后续游标。</param>
public sealed record RagManagementAuditPage(IReadOnlyList<RagManagementAuditEntry> Entries, string? ContinuationToken);
