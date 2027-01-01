using System.Text.Json;
using Microsoft.Extensions.Logging;
using SonnetDB.Analysis;
using SonnetDB.Engine;
using SonnetDB.Hosting;
using SonnetDB.Json;
using SonnetMQ;

namespace SonnetDB;

/// <summary>
/// 把持久化分析任务接入 SonnetMQ，并负责有界投递、消费、恢复和终态确认。
/// </summary>
public sealed class AnalysisJobDispatcher
{
    /// <summary>分析任务持久队列主题。</summary>
    public const string QueueTopic = "__analysis_jobs";

    /// <summary>分析 worker 消费组名称。</summary>
    public const string ConsumerGroup = "analysis-worker-v1";

    private const int MaximumDatabasesPerCycle = 1024;
    private const int MaximumJobsPerDatabasePerCycle = 256;
    private const int PageSize = 128;
    private const int MaximumPagesPerDatabase = 2;
    private const int MaximumMessagesPerCycle = 32;
    private readonly TsdbRegistry _registry;
    private readonly SonnetMqStore _messageQueue;
    private readonly IAnalysisJobRunner _runner;
    private readonly ILogger<AnalysisJobDispatcher> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly object _recoverySync = new();
    private readonly HashSet<string> _recoveredDatabases = new(StringComparer.Ordinal);
    private readonly string _workerId = $"analysis-worker-{Environment.MachineName}-{Guid.NewGuid():N}";

    /// <summary>创建分析任务 dispatcher。</summary>
    public AnalysisJobDispatcher(
        TsdbRegistry registry,
        SonnetMqStore messageQueue,
        IAnalysisJobRunner runner,
        ILogger<AnalysisJobDispatcher> logger,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(messageQueue);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _registry = registry;
        _messageQueue = messageQueue;
        _runner = runner;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    /// <summary>执行一轮启动恢复、持久投递和有限消费。</summary>
    /// <returns>本轮已处理的持久状态或消息数量。</returns>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        int changed = RecoverRunningJobs(cancellationToken);
        changed += DispatchQueuedJobs(cancellationToken);
        changed += await ConsumeAvailableAsync(cancellationToken).ConfigureAwait(false);
        return changed;
    }

    /// <summary>把当前 queued 任务投递到持久 SonnetMQ 主题。</summary>
    public int DispatchQueuedJobs(CancellationToken cancellationToken = default)
    {
        int published = 0;
        int databaseCount = 0;
        foreach (string databaseName in _registry.ListDatabases())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++databaseCount > MaximumDatabasesPerCycle)
            {
                _logger.LogWarning("分析任务投递达到数据库扫描上限 {Limit}，剩余数据库延后到下一轮。", MaximumDatabasesPerCycle);
                break;
            }

            if (!_registry.TryGet(databaseName, out Tsdb? database))
                continue;

            var store = new AnalysisJobStore(database);
            foreach (AnalysisJobRecord job in ReadJobs(store, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (job.Status != AnalysisJobStatuses.Queued)
                    continue;

                byte[] payload = JsonSerializer.SerializeToUtf8Bytes(
                    new AnalysisJobQueueEnvelope(databaseName, job.JobId),
                    AnalysisJobWorkerJsonContext.Default.AnalysisJobQueueEnvelope);
                _messageQueue.Publish(
                    QueueTopic,
                    payload,
                    new SonnetMqPublishOptions(new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["message-id"] = MessageId(databaseName, job.JobId, job.QueueGeneration),
                        ["analysis-database"] = databaseName,
                        ["analysis-job-id"] = job.JobId.ToString("N"),
                    }));
                published++;
            }
        }

        return published;
    }

    /// <summary>把进程中断时残留的 running 任务转为显式对账状态。</summary>
    public int RecoverRunningJobs(CancellationToken cancellationToken = default)
    {
        int recovered = 0;
        int databaseCount = 0;
        foreach (string databaseName in _registry.ListDatabases())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++databaseCount > MaximumDatabasesPerCycle)
                break;
            lock (_recoverySync)
            {
                if (!_recoveredDatabases.Add(databaseName))
                    continue;
            }
            if (!_registry.TryGet(databaseName, out Tsdb? database))
                continue;

            var store = new AnalysisJobStore(database);
            foreach (AnalysisJobRecord job in ReadJobs(store, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (job.Status != AnalysisJobStatuses.Running)
                    continue;

                DateTimeOffset now = _timeProvider.GetUtcNow();
                var failure = new AnalysisFailure(
                    "analysis_worker_restarted",
                    "recovery",
                    "宿主在分析尝试完成前停止，结果无法确认，需要显式对账。",
                    Retryable: false,
                    OutcomeUnknown: true,
                    now);
                AnalysisJobDetails? details = store.GetDetails(job.JobId);
                bool changed;
                if (job.CurrentAttemptId is Guid attemptId
                    && details?.Attempts.Any(attempt => attempt.AttemptId == attemptId) == true)
                {
                    changed = !store.TryRecordFailure(job.JobId, attemptId, null, failure, now, cancellationToken);
                    AnalysisJobRecord? current = store.Get(job.JobId);
                    changed = current?.Status == AnalysisJobStatuses.AwaitingReconciliation || changed;
                }
                else
                {
                    changed = store.MarkAwaitingReconciliation(job.JobId, failure, now, cancellationToken);
                }

                if (changed)
                {
                    recovered++;
                    _logger.LogWarning(
                        "分析任务 {Database}/{JobId} 在启动恢复中进入 awaiting-reconciliation。",
                        databaseName,
                        job.JobId);
                }
            }
        }

        return recovered;
    }

    /// <summary>消费有限数量的 SonnetMQ 消息。</summary>
    public async Task<int> ConsumeAvailableAsync(CancellationToken cancellationToken = default)
    {
        _messageQueue.EnsureConsumerGroup(QueueTopic, ConsumerGroup);
        IReadOnlyList<SonnetMqMessage> messages = _messageQueue.Pull(
            QueueTopic,
            ConsumerGroup,
            MaximumMessagesPerCycle);
        int processed = 0;
        foreach (SonnetMqMessage message in messages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool continueBatch = await ProcessMessageAsync(message, cancellationToken).ConfigureAwait(false);
            processed++;
            if (!continueBatch)
                break;
        }

        return processed;
    }

    private async Task<bool> ProcessMessageAsync(SonnetMqMessage message, CancellationToken cancellationToken)
    {
        AnalysisJobQueueEnvelope envelope;
        try
        {
            envelope = JsonSerializer.Deserialize(
                message.Payload,
                AnalysisJobWorkerJsonContext.Default.AnalysisJobQueueEnvelope)
                ?? throw new JsonException("分析任务队列消息为空。");
            if (!TsdbRegistry.IsValidName(envelope.Database) || envelope.JobId == Guid.Empty)
                throw new JsonException("分析任务队列消息身份无效。");
        }
        catch (JsonException exception)
        {
            return NackAndStop(message, $"invalid-analysis-envelope:{exception.GetType().Name}");
        }

        if (!_registry.TryGet(envelope.Database, out Tsdb? database))
            return NackAndStop(message, "analysis-database-unavailable");

        var store = new AnalysisJobStore(database);
        AnalysisJobRecord? job = store.Get(envelope.JobId);
        if (job is null)
        {
            Acknowledge(message);
            return true;
        }

        if (IsTerminal(job.Status))
        {
            Acknowledge(message);
            return true;
        }

        if (job.Status == AnalysisJobStatuses.Running)
        {
            // 同一任务可能有重复消息。当前执行者保留原消息，重复消息可以安全确认。
            Acknowledge(message);
            return true;
        }

        AnalysisJobAttemptRecord? attempt = store.TryStartAttempt(
            envelope.JobId,
            _workerId,
            QueueTopic,
            message.Offset,
            _timeProvider.GetUtcNow(),
            cancellationToken);
        if (attempt is null)
        {
            job = store.Get(envelope.JobId);
            if (job is not null && (IsTerminal(job.Status) || job.Status == AnalysisJobStatuses.Running))
                Acknowledge(message);
            else
                NackAndStop(message, "analysis-attempt-claim-conflict");
            return true;
        }

        AnalysisJobRunResult? run = null;
        AnalysisFailure? failure = null;
        using var executionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        executionCts.CancelAfter(TimeSpan.FromSeconds(job.TimeoutSeconds));
        try
        {
            run = await _runner.RunAsync(job, attempt, executionCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            failure = new AnalysisFailure(
                "analysis_timeout",
                "timeout",
                "分析 provider 调用超时，提交结果无法确认，需要显式对账。",
                Retryable: false,
                OutcomeUnknown: true,
                now);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "分析任务 {Database}/{JobId} runner 执行失败。", envelope.Database, envelope.JobId);
            DateTimeOffset now = _timeProvider.GetUtcNow();
            failure = new AnalysisFailure(
                "analysis_runner_exception",
                "provider",
                "分析 runner 执行失败。",
                Retryable: true,
                OutcomeUnknown: false,
                now);
        }

        if (run is not null && run.IsSuccess)
        {
            if (store.TryPublishResult(
                    envelope.JobId,
                    attempt.AttemptId,
                    run.ModelRun,
                    run.Result!,
                    _timeProvider.GetUtcNow(),
                    cancellationToken))
            {
                Acknowledge(message);
                return true;
            }

            job = store.Get(envelope.JobId);
            if (job is not null && IsTerminal(job.Status))
            {
                Acknowledge(message);
                return true;
            }

            return NackAndStop(message, "analysis-result-publish-conflict");
        }

        failure ??= run?.Failure;
        if (failure is null)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            failure = new AnalysisFailure(
                "analysis_runner_contract_invalid",
                "provider",
                "分析 runner 返回了无效结果。",
                Retryable: false,
                OutcomeUnknown: false,
                now);
        }

        bool requeued = store.TryRecordFailure(
            envelope.JobId,
            attempt.AttemptId,
            run?.ModelRun,
            failure,
            _timeProvider.GetUtcNow(),
            cancellationToken);
        job = store.Get(envelope.JobId);
        if (failure.OutcomeUnknown || job?.Status == AnalysisJobStatuses.AwaitingReconciliation)
        {
            Acknowledge(message);
            return true;
        }

        if (requeued)
        {
            SonnetMqNackResult nack = _messageQueue.Nack(
                QueueTopic,
                ConsumerGroup,
                message.Offset,
                failure.Code);
            if (nack.DeadLettered)
            {
                bool marked = store.MarkDeadLettered(
                    envelope.JobId,
                    "SonnetMQ 投递次数达到上限。",
                    _timeProvider.GetUtcNow(),
                    cancellationToken);
                if (!marked)
                    _logger.LogError("分析任务 {Database}/{JobId} 已进入 SonnetMQ DLQ，但任务状态未能标记 dead-lettered。", envelope.Database, envelope.JobId);
                return true;
            }

            return false;
        }

        if (job is not null && IsTerminal(job.Status))
        {
            Acknowledge(message);
            return true;
        }

        return NackAndStop(message, "analysis-failure-state-conflict");
    }

    private bool NackAndStop(SonnetMqMessage message, string reason)
    {
        try
        {
            SonnetMqNackResult result = _messageQueue.Nack(
                QueueTopic,
                ConsumerGroup,
                message.Offset,
                reason);
            if (result.DeadLettered)
                _logger.LogWarning("分析任务队列消息 offset {Offset} 已进入 DLQ，原因 {Reason}。", message.Offset, reason);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "分析任务队列消息 offset {Offset} NACK 失败。", message.Offset);
        }

        return false;
    }

    private void Acknowledge(SonnetMqMessage message)
        => _messageQueue.Ack(QueueTopic, ConsumerGroup, message.Offset);

    private static bool IsTerminal(string status)
        => status is AnalysisJobStatuses.Completed
            or AnalysisJobStatuses.Failed
            or AnalysisJobStatuses.Cancelled
            or AnalysisJobStatuses.AwaitingReconciliation
            or AnalysisJobStatuses.Unknown
            or AnalysisJobStatuses.DeadLettered
            or AnalysisJobStatuses.HumanReviewed;

    private static string MessageId(string databaseName, Guid jobId, long queueGeneration)
        => $"analysis-job:{databaseName}:{jobId:N}:generation:{queueGeneration}";

    private static IEnumerable<AnalysisJobRecord> ReadJobs(
        AnalysisJobStore store,
        CancellationToken cancellationToken)
    {
        string? continuation = null;
        int returned = 0;
        for (int page = 0; page < MaximumPagesPerDatabase && returned < MaximumJobsPerDatabasePerCycle; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int limit = Math.Min(PageSize, MaximumJobsPerDatabasePerCycle - returned);
            AnalysisJobPage current = store.List(limit, continuation);
            foreach (AnalysisJobRecord job in current.Jobs)
            {
                returned++;
                yield return job;
            }

            if (current.ContinuationToken is null)
                yield break;
            continuation = current.ContinuationToken;
        }
    }
}
