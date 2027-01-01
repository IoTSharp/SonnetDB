using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB.Analysis;
using SonnetDB.Auth;
using SonnetDB.Configuration;
using SonnetDB.Engine;
using SonnetDB.Hosting;
using SonnetDB.Json;
using Xunit;

namespace SonnetDB.Tests;

/// <summary>覆盖分析任务管理入口的幂等、读取、取消、证据约束和重开。</summary>
public sealed class AnalysisJobEndpointTests : IAsyncLifetime
{
    private const string AdminToken = "analysis-job-admin";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sonnetdb-analysis-jobs-" + Guid.NewGuid().ToString("N"));
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var options = new ServerOptions
        {
            DataRoot = Path.Combine(_root, "data"),
            AutoLoadExistingDatabases = false,
            Tokens = new() { [AdminToken] = ServerRoles.Admin },
        };
        _app = TestServerHost.Build(options);
        await _app.StartAsync();
        string address = _app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();
        _client = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(15) };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AdminToken);
        Assert.True(_app.Services.GetRequiredService<TsdbRegistry>().TryCreate("one", out _));
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        _client.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Create_IsIdempotent_ReadsAndCancels()
    {
        var request = CreateRequest("endpoint-idem");
        using HttpResponseMessage first = await _client.PostAsJsonAsync(
            "/v1/db/one/analysis/jobs", request, ServerJsonContext.Default.AnalysisJobCreateRequest);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        AnalysisJobCreateResponse firstBody = Assert.IsType<AnalysisJobCreateResponse>(
            await first.Content.ReadFromJsonAsync(ServerJsonContext.Default.AnalysisJobCreateResponse));
        Assert.False(firstBody.ExistingIdempotentJob);
        Assert.Equal(AnalysisJobStatuses.Queued, firstBody.Job.Status);

        using HttpResponseMessage second = await _client.PostAsJsonAsync(
            "/v1/db/one/analysis/jobs", request, ServerJsonContext.Default.AnalysisJobCreateRequest);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        AnalysisJobCreateResponse secondBody = Assert.IsType<AnalysisJobCreateResponse>(
            await second.Content.ReadFromJsonAsync(ServerJsonContext.Default.AnalysisJobCreateResponse));
        Assert.True(secondBody.ExistingIdempotentJob);
        Assert.Equal(firstBody.Job.JobId, secondBody.Job.JobId);

        AnalysisJobDetails? details = await _client.GetFromJsonAsync(
            $"/v1/db/one/analysis/jobs/{firstBody.Job.JobId}", ServerJsonContext.Default.AnalysisJobDetails);
        Assert.NotNull(details);
        Assert.Equal(firstBody.Job.JobId, details!.Job.JobId);
        Assert.Empty(details.Attempts);

        using HttpResponseMessage cancelled = await _client.PostAsync(
            $"/v1/db/one/analysis/jobs/{firstBody.Job.JobId}/cancel", content: null);
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        AnalysisJobDetails? cancelledDetails = await _client.GetFromJsonAsync(
            $"/v1/db/one/analysis/jobs/{firstBody.Job.JobId}", ServerJsonContext.Default.AnalysisJobDetails);
        Assert.Equal(AnalysisJobStatuses.Cancelled, cancelledDetails!.Job.Status);
    }

    [Fact]
    public void EvidenceReferenceWithoutEvidence_IsRejected_AndJobReopens()
    {
        string databaseRoot = Path.Combine(_root, "reopen-data");
        Guid jobId;
        using (Tsdb database = Tsdb.Open(new TsdbOptions { RootDirectory = databaseRoot }))
        {
            var store = new AnalysisJobStore(database);
            jobId = store.Create(CreateRequest("reopen-idem")).Job.JobId;
            AnalysisJobAttemptRecord attempt = Assert.IsType<AnalysisJobAttemptRecord>(
                store.TryStartAttempt(jobId, "test-worker", "analysis-jobs", 0));
            Guid modelRunId = Guid.NewGuid();
            var modelRun = new AnalysisModelRunRecord
            {
                ModelRunId = modelRunId,
                JobId = jobId,
                AttemptId = attempt.AttemptId,
                Provider = "test",
                Model = "test-model",
                PromptVersion = "v1",
                Status = AnalysisJobStatuses.Running,
                StartedUtc = DateTimeOffset.UtcNow,
            };
            var result = new AnalysisResultRecord
            {
                ResultId = Guid.NewGuid(),
                JobId = jobId,
                AttemptId = attempt.AttemptId,
                ModelRunId = modelRunId,
                Summary = "result",
                Claims =
                [
                    new AnalysisClaim
                    {
                        ClaimId = "claim-1",
                        ClaimText = "claim",
                        EvidenceIds = ["missing-evidence"],
                    },
                ],
            };

            InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
                () => store.TryPublishResult(jobId, attempt.AttemptId, modelRun, result));
            Assert.StartsWith("analysis_claim_evidence_missing:", exception.Message, StringComparison.Ordinal);
        }

        using Tsdb reopened = Tsdb.Open(new TsdbOptions { RootDirectory = databaseRoot });
        AnalysisJobRecord? persisted = new AnalysisJobStore(reopened).Get(jobId);
        Assert.NotNull(persisted);
        Assert.Equal(AnalysisJobStatuses.Running, persisted!.Status);
    }

    private static AnalysisJobCreateRequest CreateRequest(string idempotencyKey)
        => new()
        {
            IdempotencyKey = idempotencyKey,
            AnalysisType = AnalysisJobTypes.WorkOrder,
            BusinessObjectType = "ticket",
            BusinessObjectId = "ticket-1",
            InputSnapshotHash = "sha256-input",
            Provider = "test-provider",
            Model = "test-model",
            PromptVersion = "prompt-v1",
            CapabilitySnapshot = new() { ["supportsEvidence"] = "true" },
            AllowedDocumentIds = ["doc-1"],
            InputJson = "{\"safe\":true}",
            MaxAttempts = 2,
            TimeoutSeconds = 30,
        };
}
