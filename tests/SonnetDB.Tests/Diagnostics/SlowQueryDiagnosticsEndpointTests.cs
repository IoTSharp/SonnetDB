using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SonnetDB.Configuration;
using SonnetDB.Contracts;
using SonnetDB.Json;
using Xunit;

namespace SonnetDB.Tests.Diagnostics;

/// <summary>
/// M17 #95 慢查询与 Top-N 诊断端点端到端测试。
/// </summary>
public sealed class SlowQueryDiagnosticsEndpointTests : IAsyncLifetime
{
    private const string AdminToken = "admin-diagnostics-token";
    private const string VisibleDatabase = "diag_visible";
    private const string HiddenDatabase = "diag_hidden";

    private WebApplication? _app;
    private string? _baseUrl;
    private string? _dataRoot;

    public async Task InitializeAsync()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), "sndb-diagnostics-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);
        var options = new ServerOptions
        {
            DataRoot = _dataRoot,
            AutoLoadExistingDatabases = true,
            Tokens = new Dictionary<string, string> { [AdminToken] = ServerRoles.Admin },
        };
        options.Observability.SlowQueryLog.ThresholdMs = 0;
        options.Observability.SlowQueryLog.Capacity = 32;
        options.Copilot.Docs.AutoIngestOnStartup = false;
        options.Copilot.Skills.AutoIngestOnStartup = false;

        _app = TestServerHost.Build(options);
        await _app.StartAsync();
        var addresses = _app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()
            ?? throw new InvalidOperationException("Kestrel 未暴露监听地址。");
        _baseUrl = addresses.Addresses.First();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        if (_dataRoot is not null && Directory.Exists(_dataRoot))
        {
            try { Directory.Delete(_dataRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ModelProbeDiagnostics_DisabledSnapshotRequiresServerAdmin()
    {
        const string path = "/v1/diagnostics/model-probes";
        using var anonymous = new HttpClient { BaseAddress = new Uri(_baseUrl!) };
        using var unauthorized = await anonymous.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        using var admin = CreateClient(AdminToken);
        await CreateDatabaseAsync(admin, VisibleDatabase);
        await ExecuteSqlAsync(admin, VisibleDatabase, "CREATE USER model_probe_reader WITH PASSWORD 'p'");
        using var reader = CreateClient(await LoginAsync("model_probe_reader", "p"));
        using var forbidden = await reader.GetAsync(path);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        using var response = await admin.GetAsync(path);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var snapshot = await response.Content.ReadFromJsonAsync(ServerJsonContext.Default.ModelProbeDiagnosticsResponse);
        Assert.NotNull(snapshot);
        Assert.False(snapshot.Enabled);
        Assert.Empty(snapshot.Rows);
    }

    [Fact]
    public async Task PasswordMaintenance_DiagnosticsNeverReturnPasswordLiterals()
    {
        using var admin = CreateClient(AdminToken);
        const string password = "diagnostics-must-hide-this";
        using var response = await admin.PostAsJsonAsync("/v1/sql",
            new SqlRequest($"CREATE USER \"demo@example.test\" WITH PASSWORD '{password}'"),
            ServerJsonContext.Default.SqlRequest);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("\"error\"", result, StringComparison.Ordinal);
        var diagnostics = await admin.GetStringAsync("/v1/diagnostics/slow-queries?limit=32");
        Assert.DoesNotContain(password, diagnostics, StringComparison.Ordinal);
        Assert.Contains("PASSWORD", diagnostics, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diagnostics_WithSlowQueries_ReturnsDetailsTopNAndPermissionFilteredData()
    {
        using var admin = CreateClient(AdminToken);
        await CreateDatabaseAsync(admin, VisibleDatabase);
        await CreateDatabaseAsync(admin, HiddenDatabase);
        await ExecuteSqlAsync(admin, VisibleDatabase, "CREATE MEASUREMENT cpu (host TAG, value FIELD FLOAT)");
        await ExecuteSqlAsync(admin, HiddenDatabase, "CREATE MEASUREMENT secrets (host TAG, value FIELD FLOAT)");
        await ExecuteSqlAsync(admin, VisibleDatabase, "SELECT * FROM cpu WHERE time >= 1000");
        await ExecuteSqlAsync(admin, VisibleDatabase, "select * from cpu where time >= 9000 -- same shape");
        await ExecuteSqlAsync(admin, HiddenDatabase, "SELECT * FROM secrets");
        await ExecuteSqlAsync(admin, VisibleDatabase,
            "CREATE TABLE diagnostics_audits (id INT, idempotency_key STRING, status STRING, PRIMARY KEY (id))");
        await ExecuteSqlAsync(admin, VisibleDatabase,
            "CREATE UNIQUE INDEX ux_diagnostics_audits_key ON diagnostics_audits (idempotency_key)");
        await ExecuteSqlAsync(admin, VisibleDatabase,
            "INSERT INTO diagnostics_audits (id, idempotency_key, status) VALUES (1, 'key-1', 'ready')");
        await ExecuteSqlAsync(admin, VisibleDatabase,
            "SELECT id FROM diagnostics_audits WHERE idempotency_key = 'key-1' AND status = 'ready'");

        var slowResponse = await admin.GetFromJsonAsync(
            $"/v1/diagnostics/slow-queries?database={VisibleDatabase}&limit=32",
            ServerJsonContext.Default.SlowQueryListResponse);
        Assert.NotNull(slowResponse);
        Assert.True(slowResponse.Enabled);
        Assert.Equal(32, slowResponse.Capacity);
        Assert.DoesNotContain(slowResponse.Items, static item => item.Database != VisibleDatabase);
        Assert.Contains(slowResponse.Items, static item => item.NormalizedSql.Contains("time >= ?", StringComparison.OrdinalIgnoreCase));
        var indexed = Assert.Single(
            slowResponse.Items,
            static item => item.NormalizedSql.Contains("FROM diagnostics_audits", StringComparison.Ordinal));
        Assert.Equal("secondary_index", indexed.AccessPath);
        Assert.Equal("ux_diagnostics_audits_key", indexed.IndexName);
        Assert.Equal(1, indexed.CandidateRows);
        Assert.Equal(1, indexed.ExaminedRows);
        Assert.True(indexed.PhysicalReadSnapshotComplete);
        Assert.True(indexed.AllocatedBytes >= 0);
        Assert.True(indexed.QueueWaitMs >= 0);

        var topResponse = await admin.GetFromJsonAsync(
            $"/v1/diagnostics/top-queries?database={VisibleDatabase}&limit=20",
            ServerJsonContext.Default.TopQueryListResponse);
        Assert.NotNull(topResponse);
        Assert.Equal(1024, topResponse.AggregateCapacity);
        var selectGroup = Assert.Single(
            topResponse.Items,
            static item => item.NormalizedSql.Contains("time >= ?", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, selectGroup.Count);
        Assert.Equal(2, selectGroup.LifetimeCount);
        Assert.Equal(2, selectGroup.PhysicalReadSampleCount);
        Assert.Equal(0, selectGroup.PhysicalReadDegradedSampleCount);
        Assert.True(selectGroup.P95Ms >= selectGroup.P50Ms);
        Assert.True(topResponse.LifetimeSampleCount >= topResponse.SampleCount);

        await ExecuteSqlAsync(admin, VisibleDatabase, "CREATE USER diag_reader WITH PASSWORD 'p'");
        await ExecuteSqlAsync(admin, VisibleDatabase, $"GRANT READ ON DATABASE {VisibleDatabase} TO diag_reader");
        var userToken = await LoginAsync("diag_reader", "p");
        using var reader = CreateClient(userToken);

        var visibleOnly = await reader.GetFromJsonAsync(
            "/v1/diagnostics/slow-queries?limit=32",
            ServerJsonContext.Default.SlowQueryListResponse);
        Assert.NotNull(visibleOnly);
        Assert.NotEmpty(visibleOnly.Items);
        Assert.All(visibleOnly.Items, static item => Assert.Equal(VisibleDatabase, item.Database));

        var forbidden = await reader.GetAsync($"/v1/diagnostics/slow-queries?database={HiddenDatabase}");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task Metrics_WithSqlQuery_UsesOnlyBoundedLabels()
    {
        var measurements = new ConcurrentQueue<(string Name, KeyValuePair<string, object?>[] Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "SonnetDB.Server"
                && instrument.Name.StartsWith("sonnetdb.sql.", StringComparison.Ordinal))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measurements.Enqueue((instrument.Name, tags.ToArray())));
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
            measurements.Enqueue((instrument.Name, tags.ToArray())));
        listener.Start();

        using var admin = CreateClient(AdminToken);
        await CreateDatabaseAsync(admin, VisibleDatabase);
        await ExecuteSqlAsync(admin, VisibleDatabase, "CREATE MEASUREMENT cpu (host TAG, value FIELD FLOAT)");
        await ExecuteSqlAsync(admin, VisibleDatabase, "SELECT * FROM cpu WHERE time >= 123456");

        (string Name, KeyValuePair<string, object?>[] Tags)[] snapshot = measurements.ToArray();
        Assert.Contains(snapshot, static value => value.Name == "sonnetdb.sql.query.count");
        Assert.All(snapshot, static measurement =>
        {
            Assert.All(measurement.Tags, static tag =>
                Assert.Contains(tag.Key, new[] { "outcome", "access.path", "fallback.reason" }));
            Assert.DoesNotContain(measurement.Tags, static tag =>
                tag.Key.Contains("fingerprint", StringComparison.OrdinalIgnoreCase)
                || tag.Key.Contains("index", StringComparison.OrdinalIgnoreCase)
                || tag.Key.Contains("database", StringComparison.OrdinalIgnoreCase)
                || tag.Key.Contains("parameter", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public async Task TopQueries_BelowSlowThreshold_AggregatesWithoutSlowSample()
    {
        var options = _app!.Services.GetRequiredService<IOptions<ServerOptions>>();
        options.Value.Observability.SlowQueryLog.ThresholdMs = int.MaxValue;

        using var admin = CreateClient(AdminToken);
        await CreateDatabaseAsync(admin, VisibleDatabase);
        await ExecuteSqlAsync(admin, VisibleDatabase, "CREATE MEASUREMENT quiet_cpu (value FIELD FLOAT)");
        await ExecuteSqlAsync(admin, VisibleDatabase, "SELECT * FROM quiet_cpu WHERE time >= 24680");

        var slowResponse = await admin.GetFromJsonAsync(
            $"/v1/diagnostics/slow-queries?database={VisibleDatabase}&limit=32",
            ServerJsonContext.Default.SlowQueryListResponse);
        Assert.NotNull(slowResponse);
        Assert.DoesNotContain(slowResponse.Items,
            static item => item.NormalizedSql.Contains("quiet_cpu", StringComparison.Ordinal));

        var topResponse = await admin.GetFromJsonAsync(
            $"/v1/diagnostics/top-queries?database={VisibleDatabase}&limit=32",
            ServerJsonContext.Default.TopQueryListResponse);
        Assert.NotNull(topResponse);
        Assert.Contains(topResponse.Items,
            static item => item.NormalizedSql.Contains("quiet_cpu", StringComparison.Ordinal));
    }

    /// <summary>核对单条 REST UPDATE 的阶段耗时和慢查询接口的可空合同。</summary>
    [Fact]
    public async Task SlowQueries_ReportsMeasuredStagesForSingleRestUpdate()
    {
        const string update = "UPDATE stage_test SET val = val + 1 WHERE id = 1 /* measured */";
        const string unmatched = "UPDATE stage_test SET val = val + 1 WHERE id = 2 /* unmatched */";
        const string invalid = "UPDATE stage_test SET missing = 3 WHERE id = 1";
        const string select = "SELECT val FROM stage_test WHERE id = 1";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var admin = CreateClient(AdminToken);
        await CreateDatabaseAsync(admin, VisibleDatabase, deadline.Token);
        await ExecuteSqlAsync(admin, VisibleDatabase,
            "CREATE TABLE stage_test (id INT NOT NULL, val INT NOT NULL, PRIMARY KEY (id))", deadline.Token);
        await ExecuteSqlAsync(admin, VisibleDatabase, "INSERT INTO stage_test (id, val) VALUES (1, 0)", deadline.Token);
        await ExecuteSqlAsync(admin, VisibleDatabase, update, deadline.Token);
        await ExecuteSqlAsync(admin, VisibleDatabase, unmatched, deadline.Token);
        using var rejected = await admin.PostAsJsonAsync($"/v1/db/{VisibleDatabase}/sql",
            new SqlRequest(invalid), ServerJsonContext.Default.SqlRequest, deadline.Token);
        string failureBody = await rejected.Content.ReadAsStringAsync(deadline.Token);
        Assert.Contains("\"error\":\"sql_error\"", failureBody, StringComparison.Ordinal);
        await ExecuteSqlAsync(admin, VisibleDatabase, select, deadline.Token);

        byte[] payload = await admin.GetByteArrayAsync(
            $"/v1/diagnostics/slow-queries?database={VisibleDatabase}&limit=32",
            deadline.Token);
        var response = JsonSerializer.Deserialize(payload, ServerJsonContext.Default.SlowQueryListResponse);
        Assert.NotNull(response);
        var measured = Assert.Single(response.Items, item => item.Sql == update);
        Assert.False(measured.Failed);
        Assert.Equal(1, measured.RecordsAffected);
        var stages = Assert.IsType<SqlStageTimings>(measured.StageTimings);
        Assert.All(new[] { stages.ParseMs, stages.BindMs, stages.ExecuteMs, stages.ResponseMs },
            elapsed => Assert.InRange(elapsed, 0, double.MaxValue));
        Assert.Null(stages.DiagnosticsMs);
        using var json = JsonDocument.Parse(payload);
        var raw = Assert.Single(json.RootElement.GetProperty("items").EnumerateArray(),
            static item => item.GetProperty("sql").GetString() == update);
        Assert.Equal(JsonValueKind.Null, raw.GetProperty("stageTimings").GetProperty("diagnosticsMs").ValueKind);

        var noMatch = Assert.Single(response.Items, item => item.Sql == unmatched);
        Assert.False(noMatch.Failed);
        Assert.Equal(0, noMatch.RecordsAffected);
        Assert.NotNull(noMatch.StageTimings);
        var failed = Assert.Single(response.Items, item => item.Sql == invalid);
        Assert.True(failed.Failed);
        Assert.Null(failed.StageTimings);
        Assert.Null(Assert.Single(response.Items, item => item.Sql == select).StageTimings);
    }

    private HttpClient CreateClient(string token)
    {
        var client = new HttpClient { BaseAddress = new Uri(_baseUrl!) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<string> LoginAsync(string username, string password)
    {
        using var client = new HttpClient { BaseAddress = new Uri(_baseUrl!) };
        var response = await client.PostAsync(
            "/v1/auth/login",
            JsonContent.Create(new LoginRequest(username, password), ServerJsonContext.Default.LoginRequest));
        response.EnsureSuccessStatusCode();
        var login = await response.Content.ReadFromJsonAsync(ServerJsonContext.Default.LoginResponse);
        return login?.Token ?? throw new InvalidOperationException("登录响应缺少 token。");
    }

    private static async Task CreateDatabaseAsync(HttpClient client, string database, CancellationToken cancellationToken = default)
    {
        using var response = await client.PostAsync(
            "/v1/db",
            JsonContent.Create(new CreateDatabaseRequest(database), ServerJsonContext.Default.CreateDatabaseRequest),
            cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private static async Task ExecuteSqlAsync(HttpClient client, string database, string sql, CancellationToken cancellationToken = default)
    {
        using var response = await client.PostAsync(
            $"/v1/db/{database}/sql",
            JsonContent.Create(new SqlRequest(sql), ServerJsonContext.Default.SqlRequest), cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"SQL 失败：{(int)response.StatusCode} {body}");
    }
}
