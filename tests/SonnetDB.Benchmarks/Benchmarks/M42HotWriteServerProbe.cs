using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SonnetDB.Auth;
using SonnetDB.Configuration;
using SonnetDB.Contracts;
using SonnetDB.Endpoints;
using SonnetDB.Engine;
using SonnetDB.Hosting;
using SonnetDB.Json;
using SonnetDB.Kv;
using SonnetDB.Sql.Execution;

namespace SonnetDB.Benchmarks.Benchmarks;

internal static class M42HotWriteServerProbe
{
    private const string Pass = "PASS";
    private const string Fail = "FAIL";
    private const string Unknown = "UNKNOWN";
    private const string NotRun = "NOT_RUN";
    private const int QueueProbePermitLimit = 1;
    private const int ComparisonPermitLimit = 4;
    private const int QueueLimit = 32;
    private const int QueueTimeoutMilliseconds = 10_000;

    internal static async Task<int> RunAsync(string outputDirectory, bool quick, CancellationToken cancellationToken)
    {
        outputDirectory = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(outputDirectory);
        string reportPath = Path.Combine(outputDirectory, "server-report.json");
        using var output = new FileStream(reportPath, FileMode.CreateNew, FileAccess.Write);
        string ownedRoot = Path.Combine(outputDirectory, "server-db-" + Guid.NewGuid().ToString("N"));
        int requestCount = quick ? 8 : 32;
        int runSeconds = quick ? 20 : 60;
        DateTimeOffset startedUtc = DateTimeOffset.UtcNow;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(runSeconds));
        CancellationToken token = deadline.Token;
        M42HotWriteServerScene[] scenes = CreateScenes(requestCount);
        bool cleanupComplete = false;
        string? error = null;

        if (Path.Exists(ownedRoot))
            throw new IOException("The M42 Server probe's temporary path already exists.");
        Directory.CreateDirectory(ownedRoot);
        try
        {
            await RunScenesAsync(Path.Combine(ownedRoot, "admission"), scenes, 0, 1, QueueProbePermitLimit, token)
                .ConfigureAwait(false);
            await RunScenesAsync(
                    Path.Combine(ownedRoot, "comparison"), scenes, 1, scenes.Length - 1, ComparisonPermitLimit, token)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            error = exception.Message;
        }
        finally
        {
            try
            {
                Directory.Delete(ownedRoot, recursive: true);
                cleanupComplete = true;
            }
            catch (IOException exception)
            {
                error = $"{error} Cleanup of {ownedRoot} failed: {exception.Message}";
            }
            catch (UnauthorizedAccessException exception)
            {
                error = $"{error} Cleanup of {ownedRoot} failed: {exception.Message}";
            }
        }

        M42HotWriteServerScene queueScene = scenes[0];
        string status = !cleanupComplete || scenes.Any(static scene => scene.Status == Fail)
            ? Fail
            : error is null && !token.IsCancellationRequested && scenes.All(static scene => scene.Status == Pass)
                ? Pass
                : Unknown;
        using var process = Process.GetCurrentProcess();
        var report = new M42HotWriteServerReport(
            "m42-hot-write-h01-server-v2", status, "NOT_READY", startedUtc, DateTimeOffset.UtcNow, quick,
            process.Id, process.StartTime.ToUniversalTime(), RuntimeInformation.FrameworkDescription,
            RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture.ToString(),
            Environment.ProcessorCount, new DriveInfo(Path.GetPathRoot(outputDirectory)!).DriveFormat,
            IdentifyAssembly(typeof(M42HotWriteServerProbe)), IdentifyAssembly(typeof(SonnetDB.Program)),
            IdentifyAssembly(typeof(Tsdb)), requestCount, runSeconds, QueueProbePermitLimit, QueueLimit,
            QueueTimeoutMilliseconds, "HTTP/1.1 REST, in-process production Kestrel request pipeline",
            "LSM with SyncWalOnEveryWrite=true and AutoCheckpointEnabled=false",
            "One permit held until the production limiter reports a queued request or the observation window ends",
            queueScene.AcknowledgedRequests, queueScene.Rows[0].FinalValue, queueScene.ObservedQueuedRequests ?? 0,
            queueScene.VerifiedDiagnostics, cleanupComplete, queueScene.Requests, queueScene.Diagnostics, error, scenes);
        JsonSerializer.Serialize(output, report, M42HotWriteServerJsonContext.Default.M42HotWriteServerReport);
        Console.WriteLine($"m42-hot-write-server={status} scenes={scenes.Count(static scene => scene.Status == Pass)}/{scenes.Length} requests={scenes.Sum(static scene => scene.AcknowledgedRequests)}/{scenes.Length * requestCount} output={reportPath}");
        return status == Pass ? 0 : 1;
    }

    private static async Task RunScenesAsync(
        string root, M42HotWriteServerScene[] scenes, int startIndex, int count, int permitLimit, CancellationToken token)
    {
        Directory.CreateDirectory(root);
        string bearer = ApiToken.Generate();
        await using WebApplication app = CreateHost(root, bearer, permitLimit);
        await app.StartAsync(token).ConfigureAwait(false);
        try
        {
            string address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()?.Addresses.Single()
                ?? throw new InvalidOperationException("Kestrel did not publish its bound loopback address.");
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri(address),
                DefaultRequestVersion = HttpVersion.Version11,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Timeout = Timeout.InfiniteTimeSpan,
            };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            var registry = app.Services.GetRequiredService<TsdbRegistry>();
            var admission = app.Services.GetRequiredService<SqlHttpRequestAdmission>();
            for (int index = 0; index < count; index++)
            {
                token.ThrowIfCancellationRequested();
                M42HotWriteServerScene result = await RunSceneAsync(
                    scenes[startIndex + index], registry, admission, client, token).ConfigureAwait(false);
                scenes[startIndex + index] = result;
            }
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StopAsync(shutdown.Token).ConfigureAwait(false);
        }
    }

    private static WebApplication CreateHost(string root, string bearer, int permitLimit)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = root,
            EnvironmentName = Environments.Production,
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
            options.Listen(IPAddress.Loopback, 0, endpoint => endpoint.Protocols = HttpProtocols.Http1));
        var serverOptions = new ServerOptions
        {
            DataRoot = root,
            AutoLoadExistingDatabases = false,
            Tokens = new Dictionary<string, string> { [bearer] = "admin" },
            Copilot = new CopilotOptions { Enabled = false },
            SqlHttpAdmission = new SqlHttpAdmissionOptions
            {
                PermitLimit = permitLimit,
                QueueLimit = QueueLimit,
                QueueTimeoutMilliseconds = QueueTimeoutMilliseconds,
            },
            Observability = new ObservabilityOptions { SlowQueryLog = new SlowQueryLogOptions { ThresholdMs = 0 } },
        };
        ServerOptionsBinder.ApplyDefaults(serverOptions);
        builder.Services.AddSingleton<IOptions<ServerOptions>>(Options.Create(serverOptions));
        SonnetDbServiceRegistration.Configure(builder, serverOptions);
        builder.Services.AddSingleton(services => new TsdbRegistry(
            root, services.GetRequiredService<EventBroadcaster>(), new KvOptions
            {
                StorageEngine = KvStorageEngine.Lsm,
                SyncWalOnEveryWrite = true,
                AutoCheckpointEnabled = false,
            }));
        var app = builder.Build();
        SonnetDbRequestPipeline.Configure(app, serverOptions);
        app.MapSonnetDbEndpoints(serverOptions);
        return app;
    }

    private static M42HotWriteServerScene[] CreateScenes(int requestCount)
    {
        return
        [
            CreateScene("same-key-admission", QueueProbePermitLimit, true, false, 0, [new("m42_server", "hot", 0)]),
            CreateScene("same-key", ComparisonPermitLimit, false, false, 0, [new("m42_same_key", "hot", 0)]),
            CreateScene("same-table-different-key", ComparisonPermitLimit, false, false, 0,
                [new("m42_different_key", "hot", 0), new("m42_different_key", "hot", 1)]),
            CreateScene("same-database-different-table", ComparisonPermitLimit, false, false, 0,
                [new("m42_different_table", "hot", 0), new("m42_different_table", "cold", 0)]),
            CreateScene("different-database", ComparisonPermitLimit, false, false, 0,
                [new("m42_left", "hot", 0), new("m42_right", "hot", 0)]),
            CreateScene("mixed-read-write", ComparisonPermitLimit, false, true, 100, [new("m42_mixed", "hot", 0)]),
        ];

        M42HotWriteServerScene CreateScene(
            string name, int permitLimit, bool holdPermit, bool mixed, long seedValue, M42HotWriteServerTarget[] targets)
        {
            var requests = new M42HotWriteServerRequest[requestCount];
            string marker = holdPermit ? "m42-h01" : $"m42-h01-{name}";
            for (int id = 0; id < requests.Length; id++)
            {
                M42HotWriteServerTarget target = targets[id % targets.Length];
                bool isRead = mixed && id % 4 == 3;
                string sql = isRead ? SelectSql(target) : Invariant($"UPDATE {target.Table} SET val = val + 1 WHERE id = {target.Key}");
                requests[id] = new M42HotWriteServerRequest(id, Invariant($"{sql} /* {marker}-{id} */"),
                    NotRun, null, null, null, isRead ? "select" : "update", target, null);
            }
            var rows = targets.Select(target => new M42HotWriteServerRow(
                target, seedValue, null, seedValue + requests.Count(request => request.Target == target && request.Operation == "update"), null))
                .ToArray();
            return new M42HotWriteServerScene(name, permitLimit, holdPermit, NotRun, requestCount, 0, null, false, null, requests, [], rows, null);
        }
    }

    private static async Task<M42HotWriteServerScene> RunSceneAsync(
        M42HotWriteServerScene scene, TsdbRegistry registry, SqlHttpRequestAdmission admission, HttpClient client, CancellationToken token)
    {
        M42HotWriteServerRow[] rows = scene.Rows;
        M42HotWriteServerRequest[] requests = scene.Requests;
        SlowQueryDiagnosticEntry[] diagnostics = [];
        long? observedQueued = null;
        double? workloadElapsedMs = null;
        string? error = null;
        bool initialMismatch = false;
        try
        {
            SeedScene(registry, rows, token);
            for (int index = 0; index < rows.Length; index++)
            {
                long value = await ReadValueAsync(client, rows[index].Target, token).ConfigureAwait(false);
                rows[index] = rows[index] with { InitialValue = value };
                initialMismatch |= value != rows[index].SeedValue;
            }
            if (initialMismatch)
                throw new InvalidDataException("The initial readback did not match the seeded values.");

            long workloadStart = Stopwatch.GetTimestamp();
            observedQueued = await RunRequestsAsync(scene, admission, client, token).ConfigureAwait(false);
            workloadElapsedMs = Stopwatch.GetElapsedTime(workloadStart).TotalMilliseconds;
            for (int index = 0; index < rows.Length; index++)
            {
                long value = await ReadValueAsync(client, rows[index].Target, token).ConfigureAwait(false);
                rows[index] = rows[index] with { FinalValue = value };
            }
            diagnostics = await ReadDiagnosticsAsync(client, scene, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            error = exception.Message;
        }

        int acknowledged = requests.Count(static request => request.Status == Pass);
        bool stateMismatch = rows.Any(row => RowStateMismatch(row, requests));
        bool verifiedDiagnostics = VerifyDiagnostics(scene, diagnostics);
        string status = initialMismatch || stateMismatch || requests.Any(static request => request.Status == Fail)
            ? Fail
            : error is null && !token.IsCancellationRequested && acknowledged == requests.Length
                && rows.All(static row => row.FinalValue == row.ExpectedFinalValue) && verifiedDiagnostics
                && (!scene.HoldPermit || observedQueued is > 0)
                ? Pass
                : Unknown;
        double[] latencies = requests.Where(static request => request.ElapsedMs.HasValue)
            .Select(static request => request.ElapsedMs!.Value)
            .Order()
            .ToArray();
        return scene with
        {
            Status = status,
            AcknowledgedRequests = acknowledged,
            ObservedQueuedRequests = observedQueued,
            VerifiedDiagnostics = verifiedDiagnostics,
            WorkloadElapsedMs = workloadElapsedMs,
            Diagnostics = diagnostics,
            Error = error,
            P50Ms = Percentile(0.50),
            P95Ms = Percentile(0.95),
            P99Ms = Percentile(0.99),
        };

        double? Percentile(double percentile) => latencies.Length == 0
            ? null
            : latencies[(int)Math.Ceiling(percentile * latencies.Length) - 1];
    }

    private static void SeedScene(TsdbRegistry registry, M42HotWriteServerRow[] rows, CancellationToken token)
    {
        foreach (var databaseRows in rows.GroupBy(static row => row.Target.Database))
        {
            token.ThrowIfCancellationRequested();
            if (!registry.TryCreate(databaseRows.Key, out Tsdb database))
                throw new InvalidOperationException($"Could not create the fresh probe database '{databaseRows.Key}'.");
            foreach (var tableRows in databaseRows.GroupBy(static row => row.Target.Table))
            {
                SqlExecutor.Execute(database,
                    $"CREATE TABLE {tableRows.Key} (id INT NOT NULL, val INT NOT NULL, PRIMARY KEY (id))");
                foreach (M42HotWriteServerRow row in tableRows)
                    SqlExecutor.Execute(database, Invariant($"INSERT INTO {tableRows.Key} (id, val) VALUES ({row.Target.Key}, {row.SeedValue})"));
            }
        }
    }

    private static bool RowStateMismatch(M42HotWriteServerRow row, M42HotWriteServerRequest[] requests)
    {
        int acknowledgedWrites = 0;
        int unknownWrites = 0;
        foreach (M42HotWriteServerRequest request in requests)
        {
            if (request.Target != row.Target || request.Operation != "update")
                continue;
            if (request.Status == Pass)
                acknowledgedWrites++;
            else if (request.Status == Unknown)
                unknownWrites++;
        }
        long minimum = row.SeedValue + acknowledgedWrites;
        long maximum = minimum + unknownWrites;
        return (row.FinalValue is long actual && (actual < minimum || actual > maximum))
            || requests.Any(request => request.Target == row.Target
                && request.ReadValue is long value && (value < row.SeedValue || value > (row.FinalValue ?? maximum)));
    }

    private static async Task<long?> RunRequestsAsync(
        M42HotWriteServerScene scene, SqlHttpRequestAdmission admission, HttpClient client, CancellationToken token)
    {
        M42HotWriteServerRequest[] requests = scene.Requests;
        if (!scene.HoldPermit)
        {
            await Task.WhenAll(Enumerable.Range(0, requests.Length).Select(RecordOutcomeAsync)).ConfigureAwait(false);
            return null;
        }

        string database = scene.Rows[0].Target.Database;
        using var gate = await admission.AcquireAsync(database, token).ConfigureAwait(false);
        if (!gate.IsAcquired)
            throw new InvalidOperationException("Could not acquire the M42 setup permit.");
        var pending = new Task[requests.Length];
        long queued = 0;
        try
        {
            for (int index = 0; index < requests.Length; index++)
                pending[index] = RecordOutcomeAsync(index);
            long start = Stopwatch.GetTimestamp();
            for (int attempt = 0; attempt < 100 && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(2); attempt++)
            {
                queued = admission.GetStatistics(database)?.CurrentQueuedCount ?? 0;
                if (queued > 0)
                    break;
                await Task.Delay(10, token).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Dispose();
            await Task.WhenAll(pending.OfType<Task>()).ConfigureAwait(false);
        }
        return queued;

        async Task RecordOutcomeAsync(int index)
        {
            requests[index] = await SendRequestAsync(client, requests[index], token).ConfigureAwait(false);
        }
    }

    private static async Task<M42HotWriteServerRequest> SendRequestAsync(
        HttpClient client, M42HotWriteServerRequest item, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return item;
        long start = Stopwatch.GetTimestamp();
        try
        {
            string[] lines = await SendSqlAsync(client, item.Target.Database, item.Sql, token).ConfigureAwait(false);
            if (item.Operation == "select")
            {
                long value = ReadValue(lines);
                return item with { Status = Pass, ElapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds, RowsAffected = -1, ReadValue = value };
            }
            ResultEnd end = ReadEnd(lines, 1, 0);
            string status = end.RecordsAffected == 1 ? Pass : Fail;
            return item with { Status = status, ElapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds, RowsAffected = end.RecordsAffected };
        }
        catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            return item with { Status = Fail, ElapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds, Error = exception.Message };
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or JsonException
            or OperationCanceledException)
        {
            return item with { Status = Unknown, ElapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds, Error = exception.Message };
        }
    }

    private static async Task<long> ReadValueAsync(HttpClient client, M42HotWriteServerTarget target, CancellationToken token)
        => ReadValue(await SendSqlAsync(client, target.Database, SelectSql(target), token).ConfigureAwait(false));

    private static long ReadValue(string[] lines)
    {
        if (ReadEnd(lines, 3, 1).RecordsAffected != -1)
            throw new InvalidDataException("The SELECT terminal recordsAffected field must be -1.");
        ResultMeta? meta = JsonSerializer.Deserialize(lines[0], ServerJsonContext.Default.ResultMeta);
        if (meta is not { Type: "meta", Columns: ["val"], ColumnTypes: ["int64"] })
            throw new InvalidDataException("The SELECT response did not declare an Int64 val column.");
        using JsonDocument row = JsonDocument.Parse(lines[1]);
        if (row.RootElement.ValueKind != JsonValueKind.Array || row.RootElement.GetArrayLength() != 1
            || row.RootElement[0].ValueKind != JsonValueKind.Number || !row.RootElement[0].TryGetInt64(out long value))
            throw new InvalidDataException("The SELECT response did not contain one Int64 value.");
        return value;
    }

    private static ResultEnd ReadEnd(string[] lines, int expectedLines, int expectedRows)
    {
        ResultEnd? end = lines.Length == expectedLines
            ? JsonSerializer.Deserialize(lines[^1], ServerJsonContext.Default.ResultEnd)
            : null;
        if (end is not { Type: "end", Truncated: false } || end.RowCount != expectedRows)
            throw new InvalidDataException("The SQL response lacks its complete expected NDJSON terminal.");
        return end;
    }

    private static async Task<string[]> SendSqlAsync(HttpClient client, string database, string sql, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/db/{database}/sql")
        {
            Content = JsonContent.Create(new SqlRequest(sql), ServerJsonContext.Default.SqlRequest),
        };
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Version != HttpVersion.Version11 || response.Content.Headers.ContentType?.MediaType != "application/x-ndjson")
            throw new InvalidDataException("The SQL response did not use the expected HTTP/1.1 NDJSON contract.");
        byte[] bytes = await ReadBoundedAsync(response, 4096, token).ConfigureAwait(false);
        if (bytes.Length == 0 || bytes[^1] != (byte)'\n')
            throw new InvalidDataException("The SQL response lacks the terminal newline.");
        return Encoding.UTF8.GetString(bytes, 0, bytes.Length - 1).Split('\n');
    }

    private static async Task<SlowQueryDiagnosticEntry[]> ReadDiagnosticsAsync(
        HttpClient client, M42HotWriteServerScene scene, CancellationToken token)
    {
        var samples = new List<SlowQueryDiagnosticEntry>(scene.Requests.Length);
        foreach (var databaseRequests in scene.Requests.GroupBy(static request => request.Target.Database))
        {
            var statements = databaseRequests.Select(static request => request.Sql).ToHashSet(StringComparer.Ordinal);
            int readbacks = scene.Rows.Count(row => row.Target.Database == databaseRequests.Key) * 2;
            string path = Invariant($"/v1/diagnostics/slow-queries?database={databaseRequests.Key}&limit={statements.Count + readbacks}");
            using HttpResponseMessage response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            byte[] bytes = await ReadBoundedAsync(response, 128 * 1024, token).ConfigureAwait(false);
            var result = JsonSerializer.Deserialize(bytes, ServerJsonContext.Default.SlowQueryListResponse);
            if (result is { Enabled: true, ThresholdMs: 0 })
                samples.AddRange(result.Items.Where(item => statements.Contains(item.Sql)));
        }
        return samples.ToArray();
    }

    private static bool VerifyDiagnostics(M42HotWriteServerScene scene, SlowQueryDiagnosticEntry[] diagnostics)
    {
        if (diagnostics.Length != scene.Requests.Length)
            return false;
        var unmatched = scene.Requests.ToDictionary(static request => (request.Target.Database, request.Sql));
        foreach (SlowQueryDiagnosticEntry sample in diagnostics)
        {
            if (!unmatched.Remove((sample.Database, sample.Sql), out M42HotWriteServerRequest? request)
                || sample.Failed || sample.QueueWaitMs < 0 || sample.TableLockWaitMs < 0
                || sample.KvLockWaitMs < 0 || sample.WalFsyncMs < 0 || sample.ExecutionElapsedMs < 0)
                return false;
            if (request.Operation == "select")
            {
                if (sample.RowCount != 1 || sample.RecordsAffected != -1 || sample.WalFsyncCount != 0)
                    return false;
            }
            else if (sample.RowCount != 0 || sample.RecordsAffected != 1
                || sample.WalFsyncCount <= 0 || sample.PhysicalWriteBytes <= 0
                || sample.StageTimings is not { } timings
                || !IsDuration(timings.ParseMs) || !IsDuration(timings.BindMs)
                || !IsDuration(timings.ExecuteMs) || !IsDuration(timings.ResponseMs))
            {
                return false;
            }
        }
        return !scene.HoldPermit || diagnostics.Any(static sample => sample.QueueWaitMs > 0);
    }

    private static bool IsDuration(double duration) => double.IsFinite(duration) && duration >= 0;

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int maximumBytes, CancellationToken token)
    {
        await using Stream body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var bytes = new byte[maximumBytes + 1];
        int count = await body.ReadAtLeastAsync(
            bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: token).ConfigureAwait(false);
        if (count > maximumBytes)
            throw new InvalidDataException("The response exceeded the M42 probe's read limit.");
        return bytes[..count];
    }

    private static string SelectSql(M42HotWriteServerTarget target)
        => Invariant($"SELECT val FROM {target.Table} WHERE id = {target.Key}");

    private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);

    private static M42HotWriteServerAssembly IdentifyAssembly(Type type)
    {
        Assembly assembly = type.Assembly;
        using var stream = File.OpenRead(assembly.Location);
        return new M42HotWriteServerAssembly(
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            Convert.ToHexStringLower(SHA256.HashData(stream)));
    }
}

internal sealed record M42HotWriteServerAssembly(string? InformationalVersion, string Sha256);
internal sealed record M42HotWriteServerTarget(string Database, string Table, int Key);
internal sealed record M42HotWriteServerRow(
    M42HotWriteServerTarget Target, long SeedValue, long? InitialValue, long ExpectedFinalValue, long? FinalValue);
internal sealed record M42HotWriteServerRequest(
    int Id, string Sql, string Status, double? ElapsedMs, int? RowsAffected, string? Error,
    string Operation, M42HotWriteServerTarget Target, long? ReadValue);
internal sealed record M42HotWriteServerScene(
    string Name, int PermitLimit, bool HoldPermit, string Status, int PlannedRequests, int AcknowledgedRequests,
    long? ObservedQueuedRequests, bool VerifiedDiagnostics, double? WorkloadElapsedMs,
    M42HotWriteServerRequest[] Requests, SlowQueryDiagnosticEntry[] Diagnostics, M42HotWriteServerRow[] Rows, string? Error)
{
    public double? P50Ms { get; init; }
    public double? P95Ms { get; init; }
    public double? P99Ms { get; init; }
}
internal sealed record M42HotWriteServerReport(
    string Schema, string Status, string ThresholdStatus, DateTimeOffset StartedUtc, DateTimeOffset FinishedUtc,
    bool Quick, int ProcessId, DateTime ProcessStartedUtc, string Framework, string OperatingSystem,
    string Architecture, int Processors, string FileSystem, M42HotWriteServerAssembly Benchmark,
    M42HotWriteServerAssembly Server, M42HotWriteServerAssembly Core, int PlannedRequests, int RunTimeoutSeconds,
    int PermitLimit, int QueueLimit, int QueueTimeoutMilliseconds, string Transport, string Durability,
    string Contention, int AcknowledgedRequests, long? FinalValue, long ObservedQueuedRequests,
    bool VerifiedDiagnostics, bool CleanupComplete, M42HotWriteServerRequest[] Requests,
    SlowQueryDiagnosticEntry[] Diagnostics, string? Error, M42HotWriteServerScene[] Scenes);

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(M42HotWriteServerReport))]
internal sealed partial class M42HotWriteServerJsonContext : JsonSerializerContext;
