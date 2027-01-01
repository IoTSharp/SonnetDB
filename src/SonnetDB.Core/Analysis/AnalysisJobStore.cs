using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SonnetDB.Analysis;
using SonnetDB.Engine;
using SonnetDB.Kv;

namespace SonnetDB.Analysis;

/// <summary>
/// 数据库范围内的可恢复分析任务仓储。
/// 任务、尝试、模型运行、结果、证据和反馈保存在同一个 KV keyspace 中，
/// 通过条件批次保证状态与结果发布的原子性。
/// </summary>
public sealed class AnalysisJobStore
{
    /// <summary>分析任务专用 keyspace 名称。</summary>
    public const string KeyspaceName = "__analysis_jobs";

    private const int MaxIdentityLength = 512;
    private const int MaxInputJsonLength = 128 * 1024;
    private const int MaxCapabilityCount = 64;
    private const int MaxAllowedDocumentIds = 4096;
    private const int MaxEvidencePerResult = 256;
    private const int MaxClaimsPerResult = 256;
    private const string JobPrefix = "job:";
    private const string IdempotencyPrefix = "idem:";
    private const string AttemptPrefix = "attempt:";
    private const string ModelRunPrefix = "model:";
    private const string ResultPrefix = "result:";
    private const string EvidencePrefix = "evidence:";
    private const string FeedbackPrefix = "feedback:";

    private readonly KvKeyspace _keyspace;

    /// <summary>初始化指定数据库的分析任务仓储。</summary>
    public AnalysisJobStore(Tsdb database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _keyspace = database.Keyspaces.Open(KeyspaceName);
    }

    /// <summary>创建任务，重复幂等键返回最初创建的任务。</summary>
    public AnalysisJobCreateResponse Create(
        AnalysisJobCreateRequest request,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateCreateRequest(request);
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        string idempotencyKey = IdempotencyKey(request.IdempotencyKey);
        if (_keyspace.Get(idempotencyKey) is { } existingBytes)
        {
            AnalysisJobRecord existing = GetJobFromIdempotency(existingBytes)
                ?? throw new InvalidDataException("分析任务幂等索引损坏。");
            if (!IsEquivalent(existing, request))
                throw new InvalidOperationException("analysis_idempotency_conflict: 幂等键已经绑定到不同的分析输入。");
            return new(existing, true);
        }

        Guid jobId = Guid.NewGuid();
        AnalysisJobRecord job = new()
        {
            JobId = jobId,
            IdempotencyKey = request.IdempotencyKey,
            AnalysisType = request.AnalysisType,
            BusinessObjectType = request.BusinessObjectType,
            BusinessObjectId = request.BusinessObjectId,
            InputSnapshotHash = request.InputSnapshotHash,
            InputVersion = request.InputVersion,
            SourceVersion = request.SourceVersion,
            InputRangeStartUtc = request.InputRangeStartUtc,
            InputRangeEndUtc = request.InputRangeEndUtc,
            Provider = request.Provider,
            Model = request.Model,
            EmbeddingProfile = request.EmbeddingProfile,
            PromptVersion = request.PromptVersion,
            CapabilitySnapshot = new Dictionary<string, string>(request.CapabilitySnapshot, StringComparer.Ordinal),
            AllowedDocumentIds = request.AllowedDocumentIds.Distinct(StringComparer.Ordinal).ToList(),
            PermissionSnapshotId = request.PermissionSnapshotId,
            InputJson = request.InputJson,
            Status = AnalysisJobStatuses.Queued,
            AttemptCount = 0,
            MaxAttempts = request.MaxAttempts,
            TimeoutSeconds = request.TimeoutSeconds,
            CreatedUtc = now,
        };

        byte[] jobKey = Utf8(JobKey(jobId));
        byte[] idemKey = Utf8(idempotencyKey);
        byte[] jobValue = Serialize(job);
        KvConditionalBatchResult result = _keyspace.ApplyConditionalBatch(
            [
                KvBatchMutation.Put(jobKey, jobValue),
                KvBatchMutation.Put(idemKey, Utf8(jobId.ToString("N"))),
            ],
            [KvBatchPrecondition.KeyVersion(idemKey, 0)],
            cancellationToken);
        if (result.Applied)
            return new(job, false);

        if (_keyspace.Get(idempotencyKey) is not { } winnerBytes)
            throw new IOException("分析任务幂等写入冲突后无法回读现有任务。");
        AnalysisJobRecord winner = GetJobFromIdempotency(winnerBytes)
            ?? throw new InvalidDataException("分析任务幂等索引损坏。");
        if (!IsEquivalent(winner, request))
            throw new InvalidOperationException("analysis_idempotency_conflict: 幂等键已经绑定到不同的分析输入。");
        return new(winner, true);
    }

    /// <summary>按任务 ID 读取当前任务。</summary>
    public AnalysisJobRecord? Get(Guid jobId)
        => ReadJob(jobId, out _, out var job) ? job : null;

    /// <summary>读取任务、尝试、模型运行、结果和反馈。</summary>
    public AnalysisJobDetails? GetDetails(Guid jobId)
    {
        if (!ReadJob(jobId, out _, out AnalysisJobRecord? job) || job is null)
            return null;

        var attempts = ReadMany<AnalysisJobAttemptRecord>(AttemptPrefix + jobId.ToString("N") + ":", DeserializeAttempt);
        var modelRuns = ReadMany<AnalysisModelRunRecord>(ModelRunPrefix + jobId.ToString("N") + ":", DeserializeModelRun);
        var results = ReadMany<AnalysisResultRecord>(ResultPrefix + jobId.ToString("N") + ":", DeserializeResult);
        var feedback = ReadMany<AnalysisFeedbackRecord>(FeedbackPrefix + jobId.ToString("N") + ":", DeserializeFeedback);
        return new(job, attempts, modelRuns, results, feedback);
    }

    /// <summary>读取按任务 ID 排序的有界任务页。</summary>
    public AnalysisJobPage List(int limit = 100, string? continuationToken = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 200);
        string? after = null;
        if (!string.IsNullOrWhiteSpace(continuationToken))
        {
            if (continuationToken.Length > 1024)
                throw new ArgumentException("分析任务游标无效。", nameof(continuationToken));
            try
            {
                after = Encoding.UTF8.GetString(Convert.FromBase64String(continuationToken));
            }
            catch (FormatException exception)
            {
                throw new ArgumentException("分析任务游标无效。", nameof(continuationToken), exception);
            }
            if (!after.StartsWith(JobPrefix, StringComparison.Ordinal))
                throw new ArgumentException("分析任务游标无效。", nameof(continuationToken));
        }

        IReadOnlyList<KvEntry> rows = _keyspace.ScanPrefixAfter(JobPrefix, after, limit + 1);
        var jobs = new List<AnalysisJobRecord>(Math.Min(limit, rows.Count));
        foreach (KvEntry row in rows.Take(limit))
            jobs.Add(DeserializeJob(row.Value.Span));
        string? next = rows.Count > limit && jobs.Count > 0
            ? Convert.ToBase64String(Utf8(JobKey(jobs[^1].JobId)))
            : null;
        return new(jobs, next);
    }

    /// <summary>为队列 worker 抢占一个 queued 任务的尝试。</summary>
    public AnalysisJobAttemptRecord? TryStartAttempt(
        Guid jobId,
        string workerId,
        string queueTopic,
        long queueOffset,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(workerId, nameof(workerId));
        ValidateIdentity(queueTopic, nameof(queueTopic));
        ArgumentOutOfRangeException.ThrowIfNegative(queueOffset);
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;

        for (int pass = 0; pass < 3; pass++)
        {
            if (!ReadJob(jobId, out KvEntry? jobEntry, out AnalysisJobRecord? job) || jobEntry is null || job is null)
                return null;
            if (job.Status is AnalysisJobStatuses.Completed or AnalysisJobStatuses.Failed or AnalysisJobStatuses.Cancelled
                or AnalysisJobStatuses.Unknown or AnalysisJobStatuses.AwaitingReconciliation
                or AnalysisJobStatuses.DeadLettered or AnalysisJobStatuses.HumanReviewed)
                return null;
            if (job.Status == AnalysisJobStatuses.Running)
                return null;
            if (job.CancellationRequested)
            {
                AnalysisJobRecord cancelled = job with
                {
                    Status = AnalysisJobStatuses.Cancelled,
                    CompletedUtc = now,
                    Failure = new AnalysisFailure(
                        "cancelled", "cancellation", "任务在执行前已取消。", false, false, now),
                };
                if (TryWriteJob(cancelled, jobEntry.Version, cancellationToken))
                    return null;
                continue;
            }
            if (job.AttemptCount >= job.MaxAttempts)
            {
                AnalysisJobRecord failed = job with
                {
                    Status = AnalysisJobStatuses.Failed,
                    CompletedUtc = now,
                    Failure = new AnalysisFailure(
                        "max_attempts_exceeded", "delivery", "任务已达到最大尝试次数。", false, false, now),
                };
                if (TryWriteJob(failed, jobEntry.Version, cancellationToken))
                    return null;
                continue;
            }

            Guid attemptId = Guid.NewGuid();
            AnalysisJobAttemptRecord attempt = new()
            {
                AttemptId = attemptId,
                JobId = jobId,
                AttemptNumber = job.AttemptCount + 1,
                Status = AnalysisJobStatuses.Running,
                WorkerId = workerId,
                StartedUtc = now,
                QueueTopic = queueTopic,
                QueueOffset = queueOffset,
            };
            AnalysisJobRecord running = job with
            {
                Status = AnalysisJobStatuses.Running,
                AttemptCount = attempt.AttemptNumber,
                StartedUtc = job.StartedUtc ?? now,
                CurrentAttemptId = attemptId,
                Failure = null,
            };
            KvConditionalBatchResult write = _keyspace.ApplyConditionalBatch(
                [
                    KvBatchMutation.Put(Utf8(JobKey(jobId)), Serialize(running)),
                    KvBatchMutation.Put(Utf8(AttemptKey(jobId, attemptId)), Serialize(attempt)),
                ],
                [KvBatchPrecondition.KeyVersion(Utf8(JobKey(jobId)), jobEntry.Version)],
                cancellationToken);
            if (write.Applied)
                return attempt;
        }
        return null;
    }

    /// <summary>以原子批次发布一个带证据的结果版本。</summary>
    public bool TryPublishResult(
        Guid jobId,
        Guid attemptId,
        AnalysisModelRunRecord modelRun,
        AnalysisResultRecord result,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelRun);
        ArgumentNullException.ThrowIfNull(result);
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        if (result.JobId != jobId || result.AttemptId != attemptId || modelRun.JobId != jobId || modelRun.AttemptId != attemptId)
            throw new ArgumentException("模型运行、结果和任务身份不一致。", nameof(result));
        ValidateResult(result);

        for (int pass = 0; pass < 3; pass++)
        {
            if (!ReadJob(jobId, out KvEntry? jobEntry, out AnalysisJobRecord? job) || jobEntry is null || job is null)
                return false;
            if (job.Status is AnalysisJobStatuses.Completed or AnalysisJobStatuses.HumanReviewed)
                return false;
            if (job.CurrentAttemptId != attemptId || job.Status != AnalysisJobStatuses.Running)
                return false;
            if (_keyspace.GetEntry(AttemptKey(jobId, attemptId)) is not { } attemptEntry)
                return false;
            AnalysisJobAttemptRecord attempt = DeserializeAttempt(attemptEntry.Value.Span);
            long version = checked(job.ResultVersion + 1);
            AnalysisResultRecord versioned = result with
            {
                Version = version,
                PublishedUtc = result.PublishedUtc == default ? now : result.PublishedUtc,
            };
            AnalysisJobAttemptRecord completedAttempt = attempt with
            {
                Status = AnalysisJobStatuses.Completed,
                CompletedUtc = now,
                Failure = null,
            };
            AnalysisJobRecord completedJob = job with
            {
                Status = AnalysisJobStatuses.Completed,
                CompletedUtc = now,
                ResultVersion = version,
                Failure = null,
            };
            var mutations = new List<KvBatchMutation>
            {
                KvBatchMutation.Put(Utf8(JobKey(jobId)), Serialize(completedJob)),
                KvBatchMutation.Put(Utf8(AttemptKey(jobId, attemptId)), Serialize(completedAttempt)),
                KvBatchMutation.Put(Utf8(ModelRunKey(jobId, modelRun.ModelRunId)), Serialize(modelRun with
                {
                    Status = AnalysisJobStatuses.Completed,
                    CompletedUtc = now,
                })),
                KvBatchMutation.Put(Utf8(ResultKey(jobId, version)), Serialize(versioned)),
            };
            foreach (AnalysisEvidenceReference evidence in versioned.Evidence)
                mutations.Add(KvBatchMutation.Put(Utf8(EvidenceKey(jobId, version, evidence.EvidenceId)), Serialize(evidence)));

            KvConditionalBatchResult write = _keyspace.ApplyConditionalBatch(
                mutations,
                [
                    KvBatchPrecondition.KeyVersion(Utf8(JobKey(jobId)), jobEntry.Version),
                    KvBatchPrecondition.KeyVersion(Utf8(AttemptKey(jobId, attemptId)), attemptEntry.Version),
                ],
                cancellationToken);
            if (write.Applied)
                return true;
        }
        return false;
    }

    /// <summary>记录失败、取消或未知结果，并决定是否回到 queued。</summary>
    public bool TryRecordFailure(
        Guid jobId,
        Guid attemptId,
        AnalysisModelRunRecord? modelRun,
        AnalysisFailure failure,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(failure);
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        for (int pass = 0; pass < 3; pass++)
        {
            if (!ReadJob(jobId, out KvEntry? jobEntry, out AnalysisJobRecord? job) || jobEntry is null || job is null)
                return false;
            if (job.CurrentAttemptId != attemptId)
                return false;
            if (_keyspace.GetEntry(AttemptKey(jobId, attemptId)) is not { } attemptEntry)
                return false;
            AnalysisJobAttemptRecord attempt = DeserializeAttempt(attemptEntry.Value.Span);
            string attemptStatus = failure.OutcomeUnknown
                ? AnalysisJobStatuses.Unknown
                : failure.Category == "cancellation"
                    ? AnalysisJobStatuses.Cancelled
                    : AnalysisJobStatuses.Failed;
            bool retry = failure.Retryable && !failure.OutcomeUnknown
                && failure.Category != "cancellation"
                && job.AttemptCount < job.MaxAttempts;
            string jobStatus = failure.OutcomeUnknown
                ? AnalysisJobStatuses.AwaitingReconciliation
                : failure.Category == "cancellation"
                    ? AnalysisJobStatuses.Cancelled
                    : retry ? AnalysisJobStatuses.Queued : AnalysisJobStatuses.Failed;
            AnalysisJobRecord nextJob = job with
            {
                Status = jobStatus,
                CompletedUtc = jobStatus is AnalysisJobStatuses.Cancelled or AnalysisJobStatuses.Failed ? now : null,
                CurrentAttemptId = retry ? null : job.CurrentAttemptId,
                Failure = failure,
            };
            AnalysisJobAttemptRecord nextAttempt = attempt with
            {
                Status = attemptStatus,
                CompletedUtc = now,
                Failure = failure,
            };
            var mutations = new List<KvBatchMutation>
            {
                KvBatchMutation.Put(Utf8(JobKey(jobId)), Serialize(nextJob)),
                KvBatchMutation.Put(Utf8(AttemptKey(jobId, attemptId)), Serialize(nextAttempt)),
            };
            if (modelRun is not null)
            {
                mutations.Add(KvBatchMutation.Put(
                    Utf8(ModelRunKey(jobId, modelRun.ModelRunId)),
                    Serialize(modelRun with { Status = attemptStatus, CompletedUtc = now, Failure = failure })));
            }
            KvConditionalBatchResult write = _keyspace.ApplyConditionalBatch(
                mutations,
                [
                    KvBatchPrecondition.KeyVersion(Utf8(JobKey(jobId)), jobEntry.Version),
                    KvBatchPrecondition.KeyVersion(Utf8(AttemptKey(jobId, attemptId)), attemptEntry.Version),
                ],
                cancellationToken);
            if (write.Applied)
                return retry;
        }
        return false;
    }

    /// <summary>把已经进入死信的队列消息映射为任务终态。</summary>
    public bool MarkDeadLettered(Guid jobId, string reason, DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        for (int pass = 0; pass < 3; pass++)
        {
            if (!ReadJob(jobId, out KvEntry? entry, out AnalysisJobRecord? job) || entry is null || job is null)
                return false;
            AnalysisJobRecord next = job with
            {
                Status = AnalysisJobStatuses.DeadLettered,
                CompletedUtc = now,
                Failure = new AnalysisFailure("dead_lettered", "delivery", reason, false, false, now),
            };
            if (TryWriteJob(next, entry.Version, cancellationToken))
                return true;
        }
        return false;
    }

    /// <summary>把没有可关联尝试记录的 running 任务转为显式对账状态。</summary>
    public bool MarkAwaitingReconciliation(
        Guid jobId,
        AnalysisFailure failure,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(failure);
        if (!failure.OutcomeUnknown)
            throw new ArgumentException("恢复对账失败必须标记为 unknown。", nameof(failure));
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        for (int pass = 0; pass < 3; pass++)
        {
            if (!ReadJob(jobId, out KvEntry? entry, out AnalysisJobRecord? job) || entry is null || job is null)
                return false;
            if (job.Status != AnalysisJobStatuses.Running)
                return false;
            AnalysisJobRecord next = job with
            {
                Status = AnalysisJobStatuses.AwaitingReconciliation,
                Failure = failure with { OccurredAtUtc = now },
            };
            if (TryWriteJob(next, entry.Version, cancellationToken))
                return true;
        }
        return false;
    }

    /// <summary>请求取消任务。queued 任务立即终止，running 任务设置取消标记供 worker 观察。</summary>
    public bool RequestCancellation(Guid jobId, DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        for (int pass = 0; pass < 3; pass++)
        {
            if (!ReadJob(jobId, out KvEntry? entry, out AnalysisJobRecord? job) || entry is null || job is null)
                return false;
            if (job.Status is AnalysisJobStatuses.Completed or AnalysisJobStatuses.Failed or AnalysisJobStatuses.Cancelled
                or AnalysisJobStatuses.Unknown or AnalysisJobStatuses.AwaitingReconciliation
                or AnalysisJobStatuses.DeadLettered or AnalysisJobStatuses.HumanReviewed)
                return false;
            AnalysisJobRecord next = job.Status == AnalysisJobStatuses.Queued
                ? job with
                {
                    Status = AnalysisJobStatuses.Cancelled,
                    CompletedUtc = now,
                    CancellationRequested = true,
                    Failure = new AnalysisFailure("cancelled", "cancellation", "任务在执行前被取消。", false, false, now),
                }
                : job with { CancellationRequested = true };
            if (TryWriteJob(next, entry.Version, cancellationToken))
                return true;
        }
        return false;
    }

    /// <summary>对 awaiting-reconciliation 任务执行 retry 或 fail 对账。</summary>
    public AnalysisJobRecord Reconcile(Guid jobId, AnalysisReconciliationRequest request,
        DateTimeOffset? nowUtc = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateIdentity(request.Action, nameof(request.Action));
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        for (int pass = 0; pass < 3; pass++)
        {
            if (!ReadJob(jobId, out KvEntry? entry, out AnalysisJobRecord? job) || entry is null || job is null)
                throw new KeyNotFoundException("分析任务不存在。");
            if (job.Status != AnalysisJobStatuses.AwaitingReconciliation)
                throw new InvalidOperationException("只有 awaiting-reconciliation 任务可以对账。");
            AnalysisJobRecord next = request.Action switch
            {
                "retry" => job with
                {
                    Status = AnalysisJobStatuses.Queued,
                    CurrentAttemptId = null,
                    QueueGeneration = checked(job.QueueGeneration + 1),
                    Failure = (job.Failure ?? new AnalysisFailure(
                        "reconciliation", "reconciliation", request.Reason, true, true, now)) with
                    {
                        Message = request.Reason,
                    },
                },
                "fail" => job with
                {
                    Status = AnalysisJobStatuses.Failed,
                    CompletedUtc = now,
                    Failure = (job.Failure ?? new AnalysisFailure(
                        "reconciliation", "reconciliation", request.Reason, false, true, now)) with
                    {
                        Message = request.Reason,
                        Retryable = false,
                    },
                },
                _ => throw new ArgumentException("对账 action 只能是 retry 或 fail。", nameof(request)),
            };
            if (TryWriteJob(next, entry.Version, cancellationToken))
                return next;
        }
        throw new IOException("分析任务对账并发冲突，请重新读取后再执行。");
    }

    /// <summary>提交人工反馈并把指定结果标记为 human-reviewed。</summary>
    public bool AddFeedback(Guid jobId, AnalysisFeedbackRecord feedback,
        DateTimeOffset? nowUtc = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(feedback);
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        if (feedback.JobId != jobId)
            throw new ArgumentException("反馈任务身份不一致。", nameof(feedback));
        for (int pass = 0; pass < 3; pass++)
        {
            if (!ReadJob(jobId, out KvEntry? jobEntry, out AnalysisJobRecord? job) || jobEntry is null || job is null)
                return false;
            if (job.ResultVersion != feedback.ResultVersion)
                throw new InvalidOperationException("反馈引用的结果版本不是当前已发布版本。");
            string resultKey = ResultKey(jobId, feedback.ResultVersion);
            if (_keyspace.GetEntry(resultKey) is not { } resultEntry)
                throw new InvalidDataException("反馈引用的结果不存在。");
            AnalysisResultRecord result = DeserializeResult(resultEntry.Value.Span);
            AnalysisFeedbackRecord savedFeedback = feedback with
            {
                FeedbackId = feedback.FeedbackId == Guid.Empty ? Guid.NewGuid() : feedback.FeedbackId,
                CreatedUtc = feedback.CreatedUtc == default ? now : feedback.CreatedUtc,
            };
            AnalysisResultRecord reviewed = result with { HumanReviewStatus = savedFeedback.ReviewStatus };
            AnalysisJobRecord reviewedJob = job with { Status = AnalysisJobStatuses.HumanReviewed, CompletedUtc = now };
            KvConditionalBatchResult write = _keyspace.ApplyConditionalBatch(
                [
                    KvBatchMutation.Put(Utf8(JobKey(jobId)), Serialize(reviewedJob)),
                    KvBatchMutation.Put(Utf8(resultKey), Serialize(reviewed)),
                    KvBatchMutation.Put(Utf8(FeedbackKey(jobId, savedFeedback.FeedbackId)), Serialize(savedFeedback)),
                ],
                [
                    KvBatchPrecondition.KeyVersion(Utf8(JobKey(jobId)), jobEntry.Version),
                    KvBatchPrecondition.KeyVersion(Utf8(resultKey), resultEntry.Version),
                ],
                cancellationToken);
            if (write.Applied)
                return true;
        }
        return false;
    }

    private bool TryWriteJob(AnalysisJobRecord job, long expectedVersion, CancellationToken cancellationToken)
    {
        KvConditionalBatchResult result = _keyspace.ApplyConditionalBatch(
            [KvBatchMutation.Put(Utf8(JobKey(job.JobId)), Serialize(job))],
            [KvBatchPrecondition.KeyVersion(Utf8(JobKey(job.JobId)), expectedVersion)],
            cancellationToken);
        return result.Applied;
    }

    private bool ReadJob(Guid jobId, out KvEntry? entry, out AnalysisJobRecord? job)
    {
        entry = _keyspace.GetEntry(JobKey(jobId));
        if (entry is null)
        {
            job = null;
            return false;
        }
        job = DeserializeJob(entry.Value.Span);
        return true;
    }

    private AnalysisJobRecord? GetJobFromIdempotency(byte[] bytes)
    {
        string text = Encoding.UTF8.GetString(bytes);
        if (!Guid.TryParseExact(text, "N", out Guid jobId))
            return null;
        return Get(jobId);
    }

    private List<T> ReadMany<T>(string prefix, Func<ReadOnlySpan<byte>, T> deserialize)
    {
        IReadOnlyList<KvEntry> rows = _keyspace.ScanPrefix(prefix, 1000);
        var values = new List<T>(rows.Count);
        foreach (KvEntry row in rows)
            values.Add(deserialize(row.Value.Span));
        return values;
    }

    private static void ValidateCreateRequest(AnalysisJobCreateRequest request)
    {
        ValidateIdentity(request.IdempotencyKey, nameof(request.IdempotencyKey));
        ValidateIdentity(request.AnalysisType, nameof(request.AnalysisType));
        ValidateIdentity(request.BusinessObjectType, nameof(request.BusinessObjectType));
        ValidateIdentity(request.BusinessObjectId, nameof(request.BusinessObjectId));
        ValidateIdentity(request.InputSnapshotHash, nameof(request.InputSnapshotHash));
        ValidateIdentity(request.Provider, nameof(request.Provider));
        ValidateIdentity(request.Model, nameof(request.Model));
        ValidateIdentity(request.PromptVersion, nameof(request.PromptVersion));
        if (request.AnalysisType is not (AnalysisJobTypes.WorkOrder or AnalysisJobTypes.Inspection or AnalysisJobTypes.HealthSummary))
            throw new ArgumentException("analysisType 不受支持。", nameof(request));
        ArgumentOutOfRangeException.ThrowIfLessThan(request.MaxAttempts, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(request.MaxAttempts, 10);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.TimeoutSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(request.TimeoutSeconds, 3600);
        if (request.InputJson is { Length: > MaxInputJsonLength })
            throw new ArgumentOutOfRangeException(nameof(request.InputJson));
        if (request.CapabilitySnapshot.Count > MaxCapabilityCount)
            throw new ArgumentOutOfRangeException(nameof(request.CapabilitySnapshot));
        foreach (var pair in request.CapabilitySnapshot)
        {
            ValidateIdentity(pair.Key, nameof(request.CapabilitySnapshot));
            ValidateIdentity(pair.Value, nameof(request.CapabilitySnapshot));
        }
        if (request.AllowedDocumentIds.Count > MaxAllowedDocumentIds)
            throw new ArgumentOutOfRangeException(nameof(request.AllowedDocumentIds));
        foreach (string id in request.AllowedDocumentIds)
            ValidateIdentity(id, nameof(request.AllowedDocumentIds));
        if (request.InputRangeStartUtc is { } start && request.InputRangeEndUtc is { } end && end < start)
            throw new ArgumentException("输入时间范围结束时间不能早于开始时间。", nameof(request));
    }

    private static void ValidateResult(AnalysisResultRecord result)
    {
        if (result.Summary.Length > 1_048_576)
            throw new ArgumentOutOfRangeException(nameof(result.Summary));
        if (result.StructuredResultJson is { Length: > 2 * 1024 * 1024 })
            throw new ArgumentOutOfRangeException(nameof(result.StructuredResultJson));
        if (result.Evidence.Count > MaxEvidencePerResult || result.Claims.Count > MaxClaimsPerResult)
            throw new ArgumentOutOfRangeException(nameof(result));
        var evidenceIds = new HashSet<string>(result.Evidence.Select(static item => item.EvidenceId), StringComparer.Ordinal);
        if (evidenceIds.Count != result.Evidence.Count)
            throw new ArgumentException("结果不能重复引用同一 evidence ID。", nameof(result));
        foreach (AnalysisClaim claim in result.Claims)
        {
            ValidateIdentity(claim.ClaimId, nameof(result));
            if (string.IsNullOrWhiteSpace(claim.ClaimText))
                throw new ArgumentException("声明正文不能为空。", nameof(result));
            if (claim.EvidenceIds.Count == 0)
                throw new InvalidOperationException("analysis_claim_without_evidence: 声明必须至少引用一条证据。");
            if (claim.EvidenceIds.Any(id => !evidenceIds.Contains(id)))
                throw new InvalidOperationException("analysis_claim_evidence_missing: 声明引用了不存在的证据。");
        }
        foreach (AnalysisEvidenceReference evidence in result.Evidence)
        {
            ValidateIdentity(evidence.EvidenceId, nameof(result));
            ValidateIdentity(evidence.SourceType, nameof(result));
            ValidateIdentity(evidence.SourceId, nameof(result));
            ValidateIdentity(evidence.ContentHash, nameof(result));
            if (evidence.StartOffset is { } start && evidence.EndOffset is { } end && (start < 0 || end <= start))
                throw new ArgumentException("证据范围无效。", nameof(result));
        }
    }

    private static bool IsEquivalent(AnalysisJobRecord existing, AnalysisJobCreateRequest request)
        => existing.AnalysisType == request.AnalysisType
            && existing.BusinessObjectType == request.BusinessObjectType
            && existing.BusinessObjectId == request.BusinessObjectId
            && existing.InputSnapshotHash == request.InputSnapshotHash
            && existing.InputVersion == request.InputVersion
            && existing.SourceVersion == request.SourceVersion
            && existing.Provider == request.Provider
            && existing.Model == request.Model
            && existing.EmbeddingProfile == request.EmbeddingProfile
            && existing.PromptVersion == request.PromptVersion
            && existing.InputJson == request.InputJson;

    private static void ValidateIdentity(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Length > MaxIdentityLength)
            throw new ArgumentOutOfRangeException(parameterName);
    }

    private static string JobKey(Guid jobId) => JobPrefix + jobId.ToString("N");
    private static string AttemptKey(Guid jobId, Guid attemptId) => AttemptPrefix + jobId.ToString("N") + ":" + attemptId.ToString("N");
    private static string ModelRunKey(Guid jobId, Guid modelRunId) => ModelRunPrefix + jobId.ToString("N") + ":" + modelRunId.ToString("N");
    private static string ResultKey(Guid jobId, long version) => ResultPrefix + jobId.ToString("N") + ":" + version.ToString("D20");
    private static string EvidenceKey(Guid jobId, long version, string evidenceId) => EvidencePrefix + jobId.ToString("N") + ":" + version.ToString("D20") + ":" + evidenceId;
    private static string FeedbackKey(Guid jobId, Guid feedbackId) => FeedbackPrefix + jobId.ToString("N") + ":" + feedbackId.ToString("N");
    private static string IdempotencyKey(string key) => IdempotencyPrefix + Convert.ToHexString(SHA256.HashData(Utf8(key)));
    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);

    private static byte[] Serialize(AnalysisJobRecord value) => JsonSerializer.SerializeToUtf8Bytes(value, AnalysisJobJsonContext.Default.AnalysisJobRecord);
    private static byte[] Serialize(AnalysisJobAttemptRecord value) => JsonSerializer.SerializeToUtf8Bytes(value, AnalysisJobJsonContext.Default.AnalysisJobAttemptRecord);
    private static byte[] Serialize(AnalysisModelRunRecord value) => JsonSerializer.SerializeToUtf8Bytes(value, AnalysisJobJsonContext.Default.AnalysisModelRunRecord);
    private static byte[] Serialize(AnalysisResultRecord value) => JsonSerializer.SerializeToUtf8Bytes(value, AnalysisJobJsonContext.Default.AnalysisResultRecord);
    private static byte[] Serialize(AnalysisFeedbackRecord value) => JsonSerializer.SerializeToUtf8Bytes(value, AnalysisJobJsonContext.Default.AnalysisFeedbackRecord);
    private static byte[] Serialize(AnalysisEvidenceReference value) => JsonSerializer.SerializeToUtf8Bytes(value, AnalysisJobJsonContext.Default.AnalysisEvidenceReference);
    private static AnalysisJobRecord DeserializeJob(ReadOnlySpan<byte> value) => JsonSerializer.Deserialize(value, AnalysisJobJsonContext.Default.AnalysisJobRecord) ?? throw new InvalidDataException("分析任务记录为空。");
    private static AnalysisJobAttemptRecord DeserializeAttempt(ReadOnlySpan<byte> value) => JsonSerializer.Deserialize(value, AnalysisJobJsonContext.Default.AnalysisJobAttemptRecord) ?? throw new InvalidDataException("分析尝试记录为空。");
    private static AnalysisModelRunRecord DeserializeModelRun(ReadOnlySpan<byte> value) => JsonSerializer.Deserialize(value, AnalysisJobJsonContext.Default.AnalysisModelRunRecord) ?? throw new InvalidDataException("模型运行记录为空。");
    private static AnalysisResultRecord DeserializeResult(ReadOnlySpan<byte> value) => JsonSerializer.Deserialize(value, AnalysisJobJsonContext.Default.AnalysisResultRecord) ?? throw new InvalidDataException("分析结果记录为空。");
    private static AnalysisFeedbackRecord DeserializeFeedback(ReadOnlySpan<byte> value) => JsonSerializer.Deserialize(value, AnalysisJobJsonContext.Default.AnalysisFeedbackRecord) ?? throw new InvalidDataException("反馈记录为空。");
}
