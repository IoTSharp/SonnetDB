using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SonnetDB;
using SonnetDB.Analysis;
using SonnetDB.Configuration;
using SonnetDB.Engine;
using SonnetDB.Hosting;
using SonnetMQ;
using Xunit;

namespace SonnetDB.Tests;

/// <summary>覆盖分析任务持久投递、显式对账和 SonnetMQ DLQ 收口。</summary>
public sealed class AnalysisJobWorkerTests
{
    [Fact]
    public async Task DefaultRunner_FailsWithNotSupported_AndAcknowledgesMessage()
    {
        await using WebApplication app = BuildApp(maxDeliveryAttempts: 3);
        TsdbRegistry registry = app.Services.GetRequiredService<TsdbRegistry>();
        Assert.True(registry.TryCreate("one", out Tsdb database));
        SonnetMqStore mq = app.Services.GetRequiredService<SonnetMqStore>();
        var dispatcher = new AnalysisJobDispatcher(
            registry,
            mq,
            new NotSupportedAnalysisJobRunner(),
            app.Services.GetRequiredService<ILogger<AnalysisJobDispatcher>>(),
            TimeProvider.System);
        var store = new AnalysisJobStore(database);
        Guid jobId = store.Create(CreateRequest("not-supported", maxAttempts: 2)).Job.JobId;

        await dispatcher.RunOnceAsync();

        AnalysisJobDetails details = Assert.IsType<AnalysisJobDetails>(store.GetDetails(jobId));
        Assert.Equal(AnalysisJobStatuses.Failed, details.Job.Status);
        Assert.Equal("analysis_provider_not_supported", details.Job.Failure!.Code);
        Assert.Empty(mq.Pull(AnalysisJobDispatcher.QueueTopic, AnalysisJobDispatcher.ConsumerGroup, 1));
    }

    [Fact]
    public async Task UnknownResult_WaitsForExplicitReconciliation_BeforeRetrying()
    {
        await using WebApplication app = BuildApp(maxDeliveryAttempts: 3);
        TsdbRegistry registry = app.Services.GetRequiredService<TsdbRegistry>();
        Assert.True(registry.TryCreate("one", out Tsdb database));
        var calls = 0;
        var runner = new DelegateAnalysisJobRunner((job, attempt, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            int call = Interlocked.Increment(ref calls);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (call == 1)
            {
                var failure = new AnalysisFailure(
                    "provider_timeout",
                    "timeout",
                    "结果未知。",
                    Retryable: false,
                    OutcomeUnknown: true,
                    now);
                return Task.FromResult(new AnalysisJobRunResult(
                    CreateModelRun(job, attempt, AnalysisJobStatuses.Unknown, failure),
                    null,
                    failure));
            }

            Guid modelRunId = Guid.NewGuid();
            var modelRun = CreateModelRun(job, attempt, AnalysisJobStatuses.Running, null, modelRunId);
            var result = new AnalysisResultRecord
            {
                ResultId = Guid.NewGuid(),
                JobId = job.JobId,
                AttemptId = attempt.AttemptId,
                ModelRunId = modelRunId,
                Summary = "completed after reconciliation",
            };
            return Task.FromResult(new AnalysisJobRunResult(modelRun, result, null));
        });
        var dispatcher = new AnalysisJobDispatcher(
            registry,
            app.Services.GetRequiredService<SonnetMqStore>(),
            runner,
            app.Services.GetRequiredService<ILogger<AnalysisJobDispatcher>>(),
            TimeProvider.System);
        var store = new AnalysisJobStore(database);
        Guid jobId = store.Create(CreateRequest("unknown-reconcile", maxAttempts: 2)).Job.JobId;

        await dispatcher.RunOnceAsync();
        Assert.Equal(AnalysisJobStatuses.AwaitingReconciliation, store.Get(jobId)!.Status);
        Assert.Equal(1, calls);

        store.Reconcile(jobId, new AnalysisReconciliationRequest
        {
            Action = "retry",
            Reason = "已核对 provider 未提交结果。",
        });
        await dispatcher.RunOnceAsync();

        Assert.Equal(AnalysisJobStatuses.Completed, store.Get(jobId)!.Status);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task RetryableFailure_UsesSonnetMqDeliveryBudget_AndMarksDeadLettered()
    {
        await using WebApplication app = BuildApp(maxDeliveryAttempts: 2);
        TsdbRegistry registry = app.Services.GetRequiredService<TsdbRegistry>();
        Assert.True(registry.TryCreate("one", out Tsdb database));
        var runner = new DelegateAnalysisJobRunner((job, attempt, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var failure = new AnalysisFailure(
                "provider_429",
                "provider",
                "provider 暂时拒绝请求。",
                Retryable: true,
                OutcomeUnknown: false,
                now);
            return Task.FromResult(new AnalysisJobRunResult(
                CreateModelRun(job, attempt, AnalysisJobStatuses.Failed, failure),
                null,
                failure));
        });
        var dispatcher = new AnalysisJobDispatcher(
            registry,
            app.Services.GetRequiredService<SonnetMqStore>(),
            runner,
            app.Services.GetRequiredService<ILogger<AnalysisJobDispatcher>>(),
            TimeProvider.System);
        var store = new AnalysisJobStore(database);
        Guid jobId = store.Create(CreateRequest("dead-letter", maxAttempts: 10)).Job.JobId;

        await dispatcher.RunOnceAsync();
        Assert.Equal(AnalysisJobStatuses.Queued, store.Get(jobId)!.Status);
        await dispatcher.RunOnceAsync();

        AnalysisJobRecord job = Assert.IsType<AnalysisJobRecord>(store.Get(jobId));
        Assert.Equal(AnalysisJobStatuses.DeadLettered, job.Status);
        Assert.Equal("dead_lettered", job.Failure!.Code);
    }

    private static WebApplication BuildApp(int maxDeliveryAttempts)
        => TestServerHost.Build(new ServerOptions
        {
            DataRoot = Path.Combine(Path.GetTempPath(), "sonnetdb-analysis-worker-" + Guid.NewGuid().ToString("N")),
            AutoLoadExistingDatabases = false,
            MqMaxDeliveryAttempts = maxDeliveryAttempts,
            MqMessageIdDeduplicationWindow = 10_000,
        });

    private static AnalysisJobCreateRequest CreateRequest(string idempotencyKey, int maxAttempts)
        => new()
        {
            IdempotencyKey = idempotencyKey,
            AnalysisType = AnalysisJobTypes.WorkOrder,
            BusinessObjectType = "ticket",
            BusinessObjectId = idempotencyKey,
            InputSnapshotHash = "sha256-input",
            Provider = "test-provider",
            Model = "test-model",
            PromptVersion = "prompt-v1",
            MaxAttempts = maxAttempts,
            TimeoutSeconds = 10,
        };

    private static AnalysisModelRunRecord CreateModelRun(
        AnalysisJobRecord job,
        AnalysisJobAttemptRecord attempt,
        string status,
        AnalysisFailure? failure,
        Guid? modelRunId = null)
        => new()
        {
            ModelRunId = modelRunId ?? Guid.NewGuid(),
            JobId = job.JobId,
            AttemptId = attempt.AttemptId,
            Provider = job.Provider,
            Model = job.Model,
            PromptVersion = job.PromptVersion,
            CapabilitySnapshot = new Dictionary<string, string>(job.CapabilitySnapshot, StringComparer.Ordinal),
            Status = status,
            StartedUtc = attempt.StartedUtc,
            CompletedUtc = DateTimeOffset.UtcNow,
            Failure = failure,
        };
}
