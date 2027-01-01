using SonnetDB.Analysis;
using SonnetDB.Engine;

namespace SonnetDB;

/// <summary>
/// Server 层分析任务服务。它把数据库实例解析之外的 HTTP 管理操作统一转发到 Core 仓储。
/// </summary>
public sealed class AnalysisJobService
{
    /// <summary>创建任务并保留幂等结果。</summary>
    public AnalysisJobCreateResponse Create(Tsdb database, AnalysisJobCreateRequest request, CancellationToken cancellationToken = default)
        => new AnalysisJobStore(database).Create(request, cancellationToken: cancellationToken);

    /// <summary>读取任务当前状态。</summary>
    public AnalysisJobRecord? Get(Tsdb database, Guid jobId)
        => new AnalysisJobStore(database).Get(jobId);

    /// <summary>读取任务详情。</summary>
    public AnalysisJobDetails? GetDetails(Tsdb database, Guid jobId)
        => new AnalysisJobStore(database).GetDetails(jobId);

    /// <summary>读取有界任务页。</summary>
    public AnalysisJobPage List(Tsdb database, int limit, string? continuationToken)
        => new AnalysisJobStore(database).List(limit, continuationToken);

    /// <summary>请求取消任务。</summary>
    public bool Cancel(Tsdb database, Guid jobId, CancellationToken cancellationToken = default)
        => new AnalysisJobStore(database).RequestCancellation(jobId, cancellationToken: cancellationToken);

    /// <summary>把 awaiting-reconciliation 任务重新放回 queued。</summary>
    public AnalysisJobRecord Retry(Tsdb database, Guid jobId, string reason, CancellationToken cancellationToken = default)
        => new AnalysisJobStore(database).Reconcile(
            jobId,
            new AnalysisReconciliationRequest { Action = "retry", Reason = reason },
            cancellationToken: cancellationToken);

    /// <summary>执行显式对账。</summary>
    public AnalysisJobRecord Reconcile(
        Tsdb database,
        Guid jobId,
        AnalysisReconciliationRequest request,
        CancellationToken cancellationToken = default)
        => new AnalysisJobStore(database).Reconcile(jobId, request, cancellationToken: cancellationToken);

    /// <summary>提交人工反馈。</summary>
    public bool AddFeedback(
        Tsdb database,
        Guid jobId,
        AnalysisFeedbackRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Reviewer);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ReviewStatus);
        return new AnalysisJobStore(database).AddFeedback(
            jobId,
            new AnalysisFeedbackRecord
            {
                JobId = jobId,
                ResultVersion = request.ResultVersion,
                Reviewer = request.Reviewer,
                ReviewStatus = request.ReviewStatus,
                Label = request.Label,
                Comment = request.Comment,
            },
            cancellationToken: cancellationToken);
    }
}
