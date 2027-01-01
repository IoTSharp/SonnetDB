using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SonnetDB;
using SonnetDB.Analysis;
using SonnetDB.Auth;
using SonnetDB.Copilot;
using SonnetDB.Exceptions;
using SonnetDB.Json;

namespace SonnetDB.Mcp;

/// <summary>知识授权失败，保留稳定 MCP 错误码。</summary>
internal sealed class McpKnowledgeAuthorizationException(string code, string message) : InvalidOperationException(message)
{
    internal string Code { get; } = code;
}

/// <summary>MCP 分析任务的脱敏摘要，不包含输入正文或结构化模型原文。</summary>
internal sealed record McpAnalysisJobSummary(
    string Database,
    string JobId,
    string Status,
    string AnalysisType,
    string BusinessObjectType,
    string BusinessObjectId,
    string InputSnapshotHash,
    string Provider,
    string Model,
    string PromptVersion,
    int AttemptCount,
    int MaxAttempts,
    int TimeoutSeconds,
    long ResultVersion,
    bool CancellationRequested,
    int AllowedDocumentCount,
    string? PermissionSnapshotId,
    string? FailureCode,
    string? FailureCategory,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? CompletedUtc,
    string AuthorizationSnapshotId,
    string BudgetId,
    string TraceId) : McpContractResult;

/// <summary>MCP 分析任务详情的有界摘要。</summary>
internal sealed record McpAnalysisJobDetailsResult(
    McpAnalysisJobSummary Job,
    int AttemptCount,
    int ModelRunCount,
    int ResultCount,
    int FeedbackCount,
    string TraceId) : McpContractResult;

/// <summary>MCP 分析结果的可追溯摘要，不返回未授权原文。</summary>
internal sealed record McpAnalysisResultResult(
    string Database,
    string JobId,
    long Version,
    string ResultId,
    string AttemptId,
    string ModelRunId,
    string Status,
    string Summary,
    IReadOnlyList<AnalysisClaim> Claims,
    IReadOnlyList<AnalysisEvidenceReference> Evidence,
    string HumanReviewStatus,
    DateTimeOffset PublishedUtc,
    string AuthorizationSnapshotId,
    string BudgetId,
    string TraceId) : McpContractResult;

/// <summary>MCP 分析证据回读结果，只返回证据引用和 hash。</summary>
internal sealed record McpAnalysisEvidenceResult(
    string Database,
    string JobId,
    long Version,
    string EvidenceId,
    string SourceType,
    string SourceId,
    string? ChunkId,
    string ContentHash,
    DateTimeOffset ObservedUtc,
    long? StartOffset,
    long? EndOffset,
    string? QuoteHash,
    string? AccessScope,
    string AuthorizationSnapshotId,
    string BudgetId,
    string TraceId) : McpContractResult;

/// <summary>MCP 模型运行列表项。</summary>
internal sealed record McpAnalysisRunItem(
    string ModelRunId,
    string AttemptId,
    string Provider,
    string Model,
    string PromptVersion,
    string Status,
    DateTimeOffset StartedUtc,
    DateTimeOffset? CompletedUtc,
    long? InputTokens,
    long? OutputTokens,
    long? TotalTokens,
    string? ResponseHash,
    string? FailureCode);

/// <summary>MCP 分析模型运行分页结果。</summary>
internal sealed record McpAnalysisRunsResult(
    string Database,
    string JobId,
    IReadOnlyList<McpAnalysisRunItem> Runs,
    bool Truncated,
    string AuthorizationSnapshotId,
    string BudgetId,
    string TraceId) : McpContractResult;

/// <summary>MCP 分析任务分页结果。</summary>
internal sealed record McpAnalysisJobListResult(
    string Database,
    IReadOnlyList<McpAnalysisJobSummary> Jobs,
    string? ContinuationToken,
    string AuthorizationSnapshotId,
    string BudgetId,
    string TraceId) : McpContractResult;

/// <summary>明确声明当前 MCP facade 暂不支持的检索操作。</summary>
internal sealed record McpNotSupportedResult(
    string Code,
    string Operation,
    string Message,
    string Database,
    string? Stream,
    long? GenerationRevision,
    string? AuthorizationSnapshotId,
    string FilterId,
    string BudgetId,
    string TraceId) : McpContractResult;

internal sealed partial class SonnetDbMcpTools
{
    private const string FacadeBudgetId = "mcp-facade-v1-15s-256k";
    private const int MaxAnalysisListLimit = 100;
    private const int MaxAnalysisRuns = 100;

    /// <summary>在当前 RAG generation 上提供明确的 hybrid 检索名称。</summary>
    [Description("在同一 database、stream 和 generation 快照内执行有界 hybrid knowledge search。")]
    [McpServerTool(Name = "search_knowledge_hybrid", Title = "Search Knowledge Hybrid", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(McpKnowledgeSearchResult))]
    public static Task<CallToolResult> SearchKnowledgeHybridAsync(
        string query,
        SonnetDbMcpContextAccessor contextAccessor,
        CopilotRagKnowledgeStore ragStore,
        CancellationToken cancellationToken,
        int? k = null,
        string? database = null,
        string? stream = null,
        long? generationRevision = null,
        string[]? allowedDocumentIds = null,
        Dictionary<string, string>? metadata = null)
        => SearchKnowledgeAsync(query, contextAccessor, ragStore, cancellationToken, k, database, stream, generationRevision, allowedDocumentIds, metadata);

    /// <summary>返回当前安全 facade 尚未提供的 keyword knowledge search。</summary>
    [Description("keyword knowledge search 当前没有可复用的安全 RAG service，返回 typed not-supported，不执行未授权全文扫描。")]
    [McpServerTool(Name = "search_knowledge_keyword", Title = "Search Knowledge Keyword", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(McpNotSupportedResult))]
    public static CallToolResult SearchKnowledgeKeyword(
        string query,
        SonnetDbMcpContextAccessor contextAccessor,
        CancellationToken cancellationToken,
        int? k = null,
        string? database = null,
        string? stream = null,
        long? generationRevision = null,
        string[]? allowedDocumentIds = null,
        Dictionary<string, string>? metadata = null)
        => KnowledgeNotSupported(contextAccessor, "search_knowledge_keyword", stream, generationRevision, allowedDocumentIds, metadata);

    /// <summary>返回当前安全 facade 尚未提供的显式向量 knowledge search。</summary>
    [Description("显式向量 knowledge search 当前没有可复用的安全 RAG service，返回 typed not-supported，不绕过 generation/profile 校验。")]
    [McpServerTool(Name = "search_knowledge_vector", Title = "Search Knowledge Vector", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(McpNotSupportedResult))]
    public static CallToolResult SearchKnowledgeVector(
        float[] vector,
        SonnetDbMcpContextAccessor contextAccessor,
        CancellationToken cancellationToken,
        int? k = null,
        string? database = null,
        string? stream = null,
        long? generationRevision = null,
        string[]? allowedDocumentIds = null,
        Dictionary<string, string>? metadata = null)
        => KnowledgeNotSupported(contextAccessor, "search_knowledge_vector", stream, generationRevision, allowedDocumentIds, metadata);

    /// <summary>发布一个已脱敏输入的分析任务，并保留幂等结果。</summary>
    [Description("创建有界、可恢复的分析任务。输入 JSON 必须已经脱敏，任务正文不会通过 MCP 回传。")]
    [McpServerTool(Name = "publish_analysis_job", Title = "Publish Analysis Job", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(McpAnalysisJobSummary))]
    public static Task<CallToolResult> PublishAnalysisJob(
        string idempotencyKey,
        string analysisType,
        string businessObjectType,
        string businessObjectId,
        string inputSnapshotHash,
        string provider,
        string model,
        string promptVersion,
        SonnetDbMcpContextAccessor contextAccessor,
        AnalysisJobService analysisJobService,
        CancellationToken cancellationToken,
        string? inputVersion = null,
        string? sourceVersion = null,
        DateTimeOffset? inputRangeStartUtc = null,
        DateTimeOffset? inputRangeEndUtc = null,
        string? embeddingProfile = null,
        Dictionary<string, string>? capabilitySnapshot = null,
        string[]? allowedDocumentIds = null,
        string? permissionSnapshotId = null,
        string? inputJson = null,
        int? maxAttempts = null,
        int? timeoutSeconds = null)
        => RunAnalysisFacadeAsync(
            contextAccessor,
            grants: null,
            DatabasePermission.Admin,
            mutation: true,
            async token =>
            {
                string databaseName = contextAccessor.GetDatabaseName();
                var request = new AnalysisJobCreateRequest
                {
                    IdempotencyKey = idempotencyKey,
                    AnalysisType = analysisType,
                    BusinessObjectType = businessObjectType,
                    BusinessObjectId = businessObjectId,
                    InputSnapshotHash = inputSnapshotHash,
                    InputVersion = inputVersion,
                    SourceVersion = sourceVersion,
                    InputRangeStartUtc = inputRangeStartUtc,
                    InputRangeEndUtc = inputRangeEndUtc,
                    Provider = provider,
                    Model = model,
                    EmbeddingProfile = embeddingProfile,
                    PromptVersion = promptVersion,
                    CapabilitySnapshot = capabilitySnapshot ?? new Dictionary<string, string>(StringComparer.Ordinal),
                    AllowedDocumentIds = NormalizeAnalysisDocumentIds(allowedDocumentIds),
                    PermissionSnapshotId = permissionSnapshotId,
                    InputJson = inputJson,
                    MaxAttempts = maxAttempts ?? 3,
                    TimeoutSeconds = timeoutSeconds ?? 120,
                };
                var response = analysisJobService.Create(contextAccessor.GetDatabase(), request, token);
                return ToAnalysisSummary(databaseName, response.Job, contextAccessor, response.Job.PermissionSnapshotId);
            },
            ServerJsonContext.Default.McpAnalysisJobSummary,
            cancellationToken);

    /// <summary>读取分析任务的脱敏详情和有界计数。</summary>
    [Description("读取分析任务状态、尝试数、模型运行数、结果数和反馈数，不返回输入正文。")]
    [McpServerTool(Name = "get_analysis_job", Title = "Get Analysis Job", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(McpAnalysisJobDetailsResult))]
    public static Task<CallToolResult> GetAnalysisJob(
        Guid jobId,
        SonnetDbMcpContextAccessor contextAccessor,
        AnalysisJobService analysisJobService,
        GrantsStore grants,
        CancellationToken cancellationToken)
        => RunAnalysisFacadeAsync(
            contextAccessor,
            grants,
            DatabasePermission.Admin,
            mutation: false,
            token =>
            {
                string databaseName = contextAccessor.GetDatabaseName();
                var details = analysisJobService.GetDetails(contextAccessor.GetDatabase(), jobId)
                    ?? throw new KeyNotFoundException();
                var summary = ToAnalysisSummary(databaseName, details.Job, contextAccessor, details.Job.PermissionSnapshotId);
                return Task.FromResult(new McpAnalysisJobDetailsResult(
                    summary,
                    details.Attempts.Count,
                    details.ModelRuns.Count,
                    details.Results.Count,
                    details.Feedback.Count,
                    summary.TraceId));
            },
            ServerJsonContext.Default.McpAnalysisJobDetailsResult,
            cancellationToken);

    /// <summary>请求取消分析任务并回读任务状态。</summary>
    [Description("请求取消 queued 或 running 分析任务，并返回回读后的脱敏状态。")]
    [McpServerTool(Name = "cancel_analysis_job", Title = "Cancel Analysis Job", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(McpAnalysisJobSummary))]
    public static Task<CallToolResult> CancelAnalysisJob(
        Guid jobId,
        SonnetDbMcpContextAccessor contextAccessor,
        AnalysisJobService analysisJobService,
        GrantsStore grants,
        CancellationToken cancellationToken)
        => RunAnalysisFacadeAsync(
            contextAccessor,
            grants,
            DatabasePermission.Admin,
            mutation: true,
            token =>
            {
                string databaseName = contextAccessor.GetDatabaseName();
                var current = analysisJobService.Get(contextAccessor.GetDatabase(), jobId)
                    ?? throw new KeyNotFoundException();
                if (!analysisJobService.Cancel(contextAccessor.GetDatabase(), jobId, token))
                    throw new InvalidOperationException("analysis_state_conflict");
                var job = analysisJobService.Get(contextAccessor.GetDatabase(), jobId)
                    ?? throw new KeyNotFoundException();
                return Task.FromResult(ToAnalysisSummary(databaseName, job, contextAccessor, current.PermissionSnapshotId));
            },
            ServerJsonContext.Default.McpAnalysisJobSummary,
            cancellationToken);

    /// <summary>读取一个分析结果版本的摘要、声明和证据引用。</summary>
    [Description("按任务和结果版本读取脱敏分析结果，不返回结构化模型原文。")]
    [McpServerTool(Name = "get_analysis_result", Title = "Get Analysis Result", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(McpAnalysisResultResult))]
    public static Task<CallToolResult> GetAnalysisResult(
        Guid jobId,
        SonnetDbMcpContextAccessor contextAccessor,
        AnalysisJobService analysisJobService,
        GrantsStore grants,
        CancellationToken cancellationToken,
        long? version = null)
        => RunAnalysisFacadeAsync(
            contextAccessor,
            grants,
            DatabasePermission.Admin,
            mutation: false,
            token =>
            {
                string databaseName = contextAccessor.GetDatabaseName();
                var details = analysisJobService.GetDetails(contextAccessor.GetDatabase(), jobId)
                    ?? throw new KeyNotFoundException();
                long resultVersion = version ?? details.Job.ResultVersion;
                var result = details.Results.SingleOrDefault(item => item.Version == resultVersion)
                    ?? throw new KeyNotFoundException();
                string traceId = CreateTraceId(contextAccessor);
                return Task.FromResult(new McpAnalysisResultResult(
                    databaseName,
                    jobId.ToString("D"),
                    result.Version,
                    result.ResultId.ToString("D"),
                    result.AttemptId.ToString("D"),
                    result.ModelRunId.ToString("D"),
                    result.Status,
                    result.Summary,
                    result.Claims,
                    result.Evidence,
                    result.HumanReviewStatus,
                    result.PublishedUtc,
                    CreateAuthorizationSnapshotId(databaseName, null, null, details.Job.AllowedDocumentIds),
                    FacadeBudgetId,
                    traceId));
            },
            ServerJsonContext.Default.McpAnalysisResultResult,
            cancellationToken);

    /// <summary>读取一个分析结果中的单条证据引用。</summary>
    [Description("按任务、结果版本和 evidence ID 回读证据引用、hash、范围和权限范围，不读取原文。")]
    [McpServerTool(Name = "get_analysis_evidence", Title = "Get Analysis Evidence", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(McpAnalysisEvidenceResult))]
    public static Task<CallToolResult> GetAnalysisEvidence(
        Guid jobId,
        string evidenceId,
        SonnetDbMcpContextAccessor contextAccessor,
        AnalysisJobService analysisJobService,
        GrantsStore grants,
        CancellationToken cancellationToken,
        long? version = null)
        => RunAnalysisFacadeAsync(
            contextAccessor,
            grants,
            DatabasePermission.Admin,
            mutation: false,
            token =>
            {
                SonnetDbMcpResults.ValidateRequiredText(evidenceId, nameof(evidenceId));
                string databaseName = contextAccessor.GetDatabaseName();
                var details = analysisJobService.GetDetails(contextAccessor.GetDatabase(), jobId)
                    ?? throw new KeyNotFoundException();
                long resultVersion = version ?? details.Job.ResultVersion;
                var result = details.Results.SingleOrDefault(item => item.Version == resultVersion)
                    ?? throw new KeyNotFoundException();
                var evidence = result.Evidence.SingleOrDefault(item => string.Equals(item.EvidenceId, evidenceId, StringComparison.Ordinal))
                    ?? throw new KeyNotFoundException();
                string traceId = CreateTraceId(contextAccessor);
                return Task.FromResult(new McpAnalysisEvidenceResult(
                    databaseName,
                    jobId.ToString("D"),
                    result.Version,
                    evidence.EvidenceId,
                    evidence.SourceType,
                    evidence.SourceId,
                    evidence.ChunkId,
                    evidence.ContentHash,
                    evidence.ObservedUtc,
                    evidence.StartOffset,
                    evidence.EndOffset,
                    evidence.QuoteHash,
                    evidence.AccessScope,
                    CreateAuthorizationSnapshotId(databaseName, null, null, details.Job.AllowedDocumentIds),
                    FacadeBudgetId,
                    traceId));
            },
            ServerJsonContext.Default.McpAnalysisEvidenceResult,
            cancellationToken);

    /// <summary>列出一个分析任务的模型运行记录。</summary>
    [Description("列出分析任务的有界模型运行记录，不返回 prompt、response 或输入正文。")]
    [McpServerTool(Name = "list_analysis_runs", Title = "List Analysis Runs", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(McpAnalysisRunsResult))]
    public static Task<CallToolResult> ListAnalysisRuns(
        Guid jobId,
        SonnetDbMcpContextAccessor contextAccessor,
        AnalysisJobService analysisJobService,
        GrantsStore grants,
        CancellationToken cancellationToken)
        => RunAnalysisFacadeAsync(
            contextAccessor,
            grants,
            DatabasePermission.Admin,
            mutation: false,
            token =>
            {
                string databaseName = contextAccessor.GetDatabaseName();
                var details = analysisJobService.GetDetails(contextAccessor.GetDatabase(), jobId)
                    ?? throw new KeyNotFoundException();
                var runs = details.ModelRuns.Take(MaxAnalysisRuns + 1).Select(static run => new McpAnalysisRunItem(
                    run.ModelRunId.ToString("D"),
                    run.AttemptId.ToString("D"),
                    run.Provider,
                    run.Model,
                    run.PromptVersion,
                    run.Status,
                    run.StartedUtc,
                    run.CompletedUtc,
                    run.InputTokens,
                    run.OutputTokens,
                    run.TotalTokens,
                    run.ResponseHash,
                    run.Failure?.Code)).ToArray();
                bool truncated = runs.Length > MaxAnalysisRuns;
                if (truncated)
                    runs = runs[..MaxAnalysisRuns];
                string traceId = CreateTraceId(contextAccessor);
                return Task.FromResult(new McpAnalysisRunsResult(
                    databaseName,
                    jobId.ToString("D"),
                    runs,
                    truncated,
                    CreateAuthorizationSnapshotId(databaseName, null, null, details.Job.AllowedDocumentIds),
                    FacadeBudgetId,
                    traceId));
            },
            ServerJsonContext.Default.McpAnalysisRunsResult,
            cancellationToken);

    /// <summary>列出当前数据库的有界分析任务页。</summary>
    [Description("列出当前数据库的分析任务摘要，限制数量并支持 continuation token。")]
    [McpServerTool(Name = "list_analysis_jobs", Title = "List Analysis Jobs", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(McpAnalysisJobListResult))]
    public static Task<CallToolResult> ListAnalysisJobs(
        SonnetDbMcpContextAccessor contextAccessor,
        AnalysisJobService analysisJobService,
        GrantsStore grants,
        CancellationToken cancellationToken,
        int? limit = null,
        string? continuationToken = null)
        => RunAnalysisFacadeAsync(
            contextAccessor,
            grants,
            DatabasePermission.Admin,
            mutation: false,
            token =>
            {
                int requested = limit ?? 50;
                if (requested is < 1 or > MaxAnalysisListLimit)
                    throw new ArgumentOutOfRangeException(nameof(limit));
                string databaseName = contextAccessor.GetDatabaseName();
                var page = analysisJobService.List(contextAccessor.GetDatabase(), requested, continuationToken);
                string traceId = CreateTraceId(contextAccessor);
                var jobs = page.Jobs.Select(job => ToAnalysisSummary(databaseName, job, contextAccessor, job.PermissionSnapshotId)).ToArray();
                return Task.FromResult(new McpAnalysisJobListResult(
                    databaseName,
                    jobs,
                    page.ContinuationToken,
                    CreateAuthorizationSnapshotId(databaseName, null, null, null),
                    FacadeBudgetId,
                    traceId));
            },
            ServerJsonContext.Default.McpAnalysisJobListResult,
            cancellationToken);

    private static CallToolResult KnowledgeNotSupported(
        SonnetDbMcpContextAccessor contextAccessor,
        string operation,
        string? stream,
        long? generationRevision,
        string[]? allowedDocumentIds,
        Dictionary<string, string>? metadata)
    {
        try
        {
            string database = contextAccessor.GetDatabaseName();
            IReadOnlySet<string>? allowed = NormalizeKnowledgeDocumentIds(allowedDocumentIds);
            string? normalizedStream = string.IsNullOrWhiteSpace(stream) ? null : stream.Trim();
            string authorization = CreateAuthorizationSnapshotId(database, normalizedStream, generationRevision, allowed);
            string filter = CreateFilterId(metadata);
            var payload = new McpNotSupportedResult(
                "not_supported",
                operation,
                "当前 MCP facade 没有安全、可复用的实现，未执行潜在越权扫描。",
                database,
                normalizedStream,
                generationRevision,
                authorization,
                filter,
                FacadeBudgetId,
                CreateTraceId(contextAccessor));
            return SonnetDbMcpResults.StructuredError(
                "not_supported",
                payload.Message,
                payload,
                ServerJsonContext.Default.McpNotSupportedResult);
        }
        catch (McpKnowledgeAuthorizationException exception)
        {
            return SonnetDbMcpResults.Error(SonnetDbMcpErrorCodes.AuthorizationDenied, exception.Message);
        }
        catch (Exception)
        {
            return SonnetDbMcpResults.Error(SonnetDbMcpErrorCodes.OperationFailed, "MCP facade 操作失败。");
        }
    }

    private static async Task<CallToolResult> RunAnalysisFacadeAsync<T>(
        SonnetDbMcpContextAccessor context,
        GrantsStore? grants,
        DatabasePermission requiredPermission,
        bool mutation,
        Func<CancellationToken, Task<T>> operation,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        bool started = false;
        try
        {
            var http = context.GetHttpContext();
            if (grants is null)
                grants = http.RequestServices.GetRequiredService<GrantsStore>();
            var permission = DatabaseAccessEvaluator.GetEffectivePermission(http, grants, context.GetDatabaseName());
            if (!DatabaseAccessEvaluator.HasPermission(permission, requiredPermission))
                return SonnetDbMcpResults.StructuredError(
                    SonnetDbMcpErrorCodes.Forbidden,
                    "当前凭据没有此分析操作所需的 Admin 权限。",
                    new McpToolErrorResult(SonnetDbMcpErrorCodes.Forbidden, "当前凭据没有此分析操作所需的 Admin 权限。", false),
                    ServerJsonContext.Default.McpToolErrorResult);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            deadline.Token.ThrowIfCancellationRequested();
            started = true;
            T payload = await operation(deadline.Token).ConfigureAwait(false);
            ReadOnlyMemory<byte> bytes = EncodeBoundedModel(payload, typeInfo, MaxModelResponseBytes);
            using var document = System.Text.Json.JsonDocument.Parse(bytes);
            return new CallToolResult
            {
                IsError = false,
                Content = [new TextContentBlock { Text = Encoding.UTF8.GetString(bytes.Span) }],
                StructuredContent = document.RootElement.Clone(),
            };
        }
        catch (McpKnowledgeAuthorizationException exception)
        {
            return SonnetDbMcpResults.StructuredError(exception.Code, exception.Message,
                new McpToolErrorResult(exception.Code, exception.Message, false),
                ServerJsonContext.Default.McpToolErrorResult);
        }
        catch (PayloadLimitExceededException)
        {
            return SonnetDbMcpResults.StructuredError("limit_exceeded", "响应超过 MCP 字节预算，请缩小参数。",
                new McpToolErrorResult("limit_exceeded", "响应超过 MCP 字节预算，请缩小参数。", false),
                ServerJsonContext.Default.McpToolErrorResult);
        }
        catch (KeyNotFoundException)
        {
            return SonnetDbMcpResults.StructuredError("analysis_job_not_found", "分析任务、结果或证据不存在。",
                new McpToolErrorResult("analysis_job_not_found", "分析任务、结果或证据不存在。", false),
                ServerJsonContext.Default.McpToolErrorResult);
        }
        catch (InvalidOperationException exception) when (exception.Message.StartsWith("analysis_idempotency_conflict", StringComparison.Ordinal))
        {
            return SonnetDbMcpResults.StructuredError("analysis_idempotency_conflict", "幂等键已经绑定到不同的分析输入。",
                new McpToolErrorResult("analysis_idempotency_conflict", "幂等键已经绑定到不同的分析输入。", false),
                ServerJsonContext.Default.McpToolErrorResult);
        }
        catch (InvalidOperationException exception) when (exception.Message.StartsWith("analysis_state_conflict", StringComparison.Ordinal))
        {
            return SonnetDbMcpResults.StructuredError("analysis_state_conflict", "分析任务当前状态不允许执行该操作。",
                new McpToolErrorResult("analysis_state_conflict", "分析任务当前状态不允许执行该操作。", false),
                ServerJsonContext.Default.McpToolErrorResult);
        }
        catch (ArgumentException)
        {
            return SonnetDbMcpResults.StructuredError(SonnetDbMcpErrorCodes.InvalidArgument, "分析任务参数无效。",
                new McpToolErrorResult(SonnetDbMcpErrorCodes.InvalidArgument, "分析任务参数无效。", false),
                ServerJsonContext.Default.McpToolErrorResult);
        }
        catch (OperationCanceledException)
        {
            string code = mutation && started ? "write_outcome_unknown" : SonnetDbMcpErrorCodes.RequestCancelled;
            string message = mutation && started
                ? "分析写入结果可能未知，请先回读任务状态，禁止盲目重试。"
                : "分析操作已取消。";
            return SonnetDbMcpResults.StructuredError(code, message,
                new McpToolErrorResult(code, message, true),
                ServerJsonContext.Default.McpToolErrorResult);
        }
        catch (IOException)
        {
            string code = mutation && started ? "write_outcome_unknown" : "analysis_unavailable";
            string message = mutation && started
                ? "分析写入结果可能未知，请先回读任务状态。"
                : "分析任务存储暂时不可用。";
            return SonnetDbMcpResults.StructuredError(code, message,
                new McpToolErrorResult(code, message, true),
                ServerJsonContext.Default.McpToolErrorResult);
        }
        catch (Exception)
        {
            return SonnetDbMcpResults.StructuredError(SonnetDbMcpErrorCodes.OperationFailed, "分析 MCP facade 执行失败。",
                new McpToolErrorResult(SonnetDbMcpErrorCodes.OperationFailed, "分析 MCP facade 执行失败。", false),
                ServerJsonContext.Default.McpToolErrorResult);
        }
    }

    private static McpAnalysisJobSummary ToAnalysisSummary(
        string database,
        AnalysisJobRecord job,
        SonnetDbMcpContextAccessor context,
        string? permissionSnapshotId)
    {
        return new(
            database,
            job.JobId.ToString("D"),
            job.Status,
            job.AnalysisType,
            job.BusinessObjectType,
            job.BusinessObjectId,
            job.InputSnapshotHash,
            job.Provider,
            job.Model,
            job.PromptVersion,
            job.AttemptCount,
            job.MaxAttempts,
            job.TimeoutSeconds,
            job.ResultVersion,
            job.CancellationRequested,
            job.AllowedDocumentIds.Count,
            permissionSnapshotId,
            job.Failure?.Code,
            job.Failure?.Category,
            job.CreatedUtc,
            job.StartedUtc,
            job.CompletedUtc,
            CreateAuthorizationSnapshotId(database, null, null, job.AllowedDocumentIds),
            FacadeBudgetId,
            CreateTraceId(context));
    }

    private static List<string> NormalizeAnalysisDocumentIds(string[]? values)
    {
        if (values is null)
            return [];
        if (values.Length > 4096)
            throw new ArgumentOutOfRangeException(nameof(values));
        var result = new List<string>(values.Length);
        foreach (string value in values)
        {
            SonnetDbMcpResults.ValidateRequiredText(value, nameof(values));
            if (value.Length > 512 || !result.Contains(value, StringComparer.Ordinal))
                throw new ArgumentException("allowedDocumentIds 必须唯一且每项不超过 512 个字符。", nameof(values));
            result.Add(value);
        }
        return result;
    }

    private static string CreateTraceId(SonnetDbMcpContextAccessor context)
    {
        try
        {
            return Activity.Current?.TraceId.ToString() ?? context.GetHttpContext().TraceIdentifier;
        }
        catch (Exception)
        {
            return "mcp-unknown-trace";
        }
    }

    private static string CreateAuthorizationSnapshotId(
        string database,
        string? stream,
        long? generationRevision,
        IEnumerable<string>? allowedDocumentIds)
    {
        string canonical = database + "\n" + (stream ?? string.Empty) + "\n"
            + (generationRevision?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty) + "\n"
            + string.Join("\n", (allowedDocumentIds ?? []).Order(StringComparer.Ordinal));
        return "auth-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..24];
    }

    private static string CreateFilterId(Dictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
            return "filter-none";
        string canonical = string.Join("\n", metadata.OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => pair.Key + "=" + pair.Value));
        return "filter-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..24];
    }
}
