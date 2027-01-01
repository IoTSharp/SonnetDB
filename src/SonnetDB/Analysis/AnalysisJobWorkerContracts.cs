using SonnetDB.Analysis;

namespace SonnetDB;

/// <summary>分析任务持久队列中的消息正文。</summary>
public sealed record AnalysisJobQueueEnvelope(string Database, Guid JobId);

/// <summary>一次分析 runner 的结构化执行结果。</summary>
public sealed record AnalysisJobRunResult(
    AnalysisModelRunRecord ModelRun,
    AnalysisResultRecord? Result,
    AnalysisFailure? Failure)
{
    /// <summary>是否产生了可原子发布的结果。</summary>
    public bool IsSuccess => Result is not null && Failure is null;
}

/// <summary>可注入的分析任务执行器。</summary>
public interface IAnalysisJobRunner
{
    /// <summary>执行已由任务仓储持久领取的一次分析尝试。</summary>
    /// <param name="job">任务快照。</param>
    /// <param name="attempt">持久化的尝试记录。</param>
    /// <param name="cancellationToken">任务超时或宿主停止令牌。</param>
    /// <returns>成功结果或结构化失败。</returns>
    Task<AnalysisJobRunResult> RunAsync(
        AnalysisJobRecord job,
        AnalysisJobAttemptRecord attempt,
        CancellationToken cancellationToken);
}

/// <summary>使用强类型委托提供分析 runner 的适配器。</summary>
public sealed class DelegateAnalysisJobRunner : IAnalysisJobRunner
{
    private readonly Func<AnalysisJobRecord, AnalysisJobAttemptRecord, CancellationToken, Task<AnalysisJobRunResult>> _handler;

    /// <summary>创建委托适配器。</summary>
    /// <param name="handler">任务执行委托。</param>
    public DelegateAnalysisJobRunner(
        Func<AnalysisJobRecord, AnalysisJobAttemptRecord, CancellationToken, Task<AnalysisJobRunResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _handler = handler;
    }

    /// <inheritdoc />
    public Task<AnalysisJobRunResult> RunAsync(
        AnalysisJobRecord job,
        AnalysisJobAttemptRecord attempt,
        CancellationToken cancellationToken)
        => _handler(job, attempt, cancellationToken);
}

/// <summary>未配置 provider 时使用的明确 not-supported runner。</summary>
public sealed class NotSupportedAnalysisJobRunner : IAnalysisJobRunner
{
    /// <inheritdoc />
    public Task<AnalysisJobRunResult> RunAsync(
        AnalysisJobRecord job,
        AnalysisJobAttemptRecord attempt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(attempt);
        cancellationToken.ThrowIfCancellationRequested();

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var failure = new AnalysisFailure(
            "analysis_provider_not_supported",
            "provider",
            "未注册可用的分析 provider runner。",
            Retryable: false,
            OutcomeUnknown: false,
            now);
        var modelRun = new AnalysisModelRunRecord
        {
            ModelRunId = Guid.NewGuid(),
            JobId = job.JobId,
            AttemptId = attempt.AttemptId,
            Provider = job.Provider,
            Model = job.Model,
            PromptVersion = job.PromptVersion,
            CapabilitySnapshot = new Dictionary<string, string>(job.CapabilitySnapshot, StringComparer.Ordinal),
            Status = AnalysisJobStatuses.Failed,
            StartedUtc = attempt.StartedUtc,
            CompletedUtc = now,
            Failure = failure,
        };
        return Task.FromResult(new AnalysisJobRunResult(modelRun, null, failure));
    }
}
