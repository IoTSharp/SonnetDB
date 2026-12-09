using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SonnetDB.Engine;
using SonnetDB.Exceptions;
using SonnetDB.Kv;
using SonnetDB.Sql.Execution;
using SonnetDB.Tables;

namespace SonnetDB.Benchmarks.Benchmarks;

internal static class M42HotWriteBaseline
{
    private const int Partitions = 4;
    private const string Increment = "increment";
    private const string Reserve = "reserve";
    private const string Read = "read";
    private const string Checkpoint = "checkpoint";
    private const string Pass = "PASS";
    private const string Fail = "FAIL";
    private const string Unknown = "UNKNOWN";
    private const string NotRun = "NOT_RUN";
    private static readonly string[] Scenarios =
        ["A-same-key", "B-distinct-key", "C-distinct-table", "D-distinct-database", "D-mixed"];

    internal static async Task<int> RunAsync(string outputDirectory, bool quick, CancellationToken cancellationToken)
    {
        outputDirectory = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(outputDirectory);
        DateTimeOffset started = DateTimeOffset.UtcNow;
        int requests = quick ? 8 : 256;
        int repetitions = quick ? 0 : 3;
        int caseSeconds = quick ? 10 : 30;
        int runSeconds = quick ? 10 : 900;
        using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        runCancellation.CancelAfter(TimeSpan.FromSeconds(runSeconds));
        CancellationToken token = runCancellation.Token;
        using var process = Process.GetCurrentProcess();
        var configuration = new M42HotWriteConfiguration(
            "m42-hot-write-h01-v1", started, quick, Scenarios, requests, repetitions,
            caseSeconds, runSeconds, Partitions, RuntimeInformation.FrameworkDescription,
            RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture.ToString(),
            Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
            Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            new DriveInfo(Path.GetPathRoot(outputDirectory)!).DriveFormat,
            typeof(Tsdb).Assembly.GetName().Version?.ToString() ?? "unknown",
            typeof(Tsdb).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            typeof(M42HotWriteBaseline).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            HashAssembly(typeof(Tsdb).Assembly.Location), HashAssembly(typeof(M42HotWriteBaseline).Assembly.Location),
            "Embedded SqlExecutor autocommit", "LSM, relational KV SyncWalOnEveryWrite=true",
            "One requested Tables.CheckpointAll in D-mixed, automatic KV checkpoints disabled",
            "No separate warmup. Raw samples include SQL parsing/binding and request diagnostics overhead.",
            [
                "Server admission and queue stages",
                "Lock hold and individual commit phase durations",
                "Complete WAL bytes and fsync coverage, including the separate maintenance operation",
                "External arrival-rate load, constraints/conflicts, concurrent DDL and hard-kill recovery",
                "Target hardware, workload SLO and observation overhead calibration",
            ],
            new M42HotWriteThresholds("NOT_READY", null, null, null, null, null, null, null, null, 0));
        WriteJson(Path.Combine(outputDirectory, "configuration.json"),
            configuration, M42HotWriteJsonContext.Default.M42HotWriteConfiguration);

        var summaries = new List<M42HotWriteSummary>();
        for (int repetition = 0; repetition <= repetitions; repetition++)
        {
            foreach (string scenario in Scenarios)
            {
                if (token.IsCancellationRequested)
                    break;

                int workers = repetition == 0 ? 1 : Partitions;
                string caseId = $"{scenario}-{workers}w-{repetition}";
                Console.WriteLine($"{caseId} started");
                using var caseCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                caseCancellation.CancelAfter(TimeSpan.FromSeconds(caseSeconds));
                string workspace = Path.Combine(outputDirectory, "db-" + Guid.NewGuid().ToString("N"));
                if (Directory.Exists(workspace))
                    throw new IOException("M42 临时数据库目录已存在。");
                Directory.CreateDirectory(workspace);
                M42HotWriteCase evidence;
                bool cleanupComplete = false;
                try
                {
                    evidence = await MeasureAsync(
                        caseId, scenario, workspace, workers, requests, process, caseCancellation.Token);
                }
                catch (OperationCanceledException) when (caseCancellation.IsCancellationRequested)
                {
                    evidence = InterruptedCase(caseId, workers, requests, Unknown, "Case deadline or cancellation");
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    evidence = InterruptedCase(caseId, workers, requests, Fail, exception.ToString());
                }
                finally
                {
                    try
                    {
                        Directory.Delete(workspace, recursive: true);
                        cleanupComplete = true;
                    }
                    catch (IOException)
                    {
                        Console.Error.WriteLine($"M42 case workspace retained: {workspace}");
                    }
                    catch (UnauthorizedAccessException)
                    {
                        Console.Error.WriteLine($"M42 case workspace retained: {workspace}");
                    }
                }

                if (!cleanupComplete)
                    evidence = evidence with { Status = Fail, Error = $"{evidence.Error} Temporary database cleanup incomplete." };
                if (caseCancellation.IsCancellationRequested && evidence.Status == Pass)
                    evidence = evidence with { Status = Unknown, Error = "Case deadline reached before completion." };

                WriteJson(Path.Combine(outputDirectory, caseId + ".json"),
                    evidence, M42HotWriteJsonContext.Default.M42HotWriteCase);
                M42HotWriteRequest[] foreground = evidence.Requests
                    .Where(static request => request.Operation != Checkpoint).ToArray();
                double[] durations = foreground.Where(static request => request.ElapsedMs.HasValue)
                    .Select(static request => request.ElapsedMs!.Value).Order().ToArray();
                int failures = foreground.Count(static request => request.Status == Fail);
                int unknowns = foreground.Count(static request => request.Status == Unknown);
                int cancelled = foreground.Count(static request => request.Status == "CANCELLED");
                int notRun = requests - durations.Length;
                M42HotWriteRequest? maintenance = evidence.Requests.SingleOrDefault(static request => request.Operation == Checkpoint);
                int? maintenanceOverlap = maintenance?.StartedMs is double start && maintenance.ElapsedMs is double length
                    ? foreground.Count(request => request.StartedMs < start + length && request.StartedMs + request.ElapsedMs > start)
                    : null;
                summaries.Add(new M42HotWriteSummary(
                    caseId, evidence.Status, cleanupComplete, durations.Length, failures, unknowns, cancelled, notRun,
                    foreground.Count(static request => request.Status == Pass && request.RowsAffected != 0),
                    foreground.Count(static request => request.Operation == Reserve && request.RowsAffected == 0),
                    maintenance?.Status, maintenanceOverlap,
                    evidence.ElapsedMs > 0 ? durations.Length * 1000 / evidence.ElapsedMs : null,
                    Percentile(durations, 0.50), Percentile(durations, 0.95), Percentile(durations, 0.99)));
                Console.WriteLine($"{caseId} {evidence.Status} {durations.Length}/{requests}");
                if (evidence.Status != Pass)
                    break;
            }
            if (token.IsCancellationRequested || summaries.LastOrDefault()?.Status != Pass)
                break;
        }

        string status = summaries.Any(static result => result.Status == Fail)
            ? Fail
            : summaries.Count == Scenarios.Length * (repetitions + 1)
                && summaries.All(static result => result.Status == Pass) && !token.IsCancellationRequested
                ? Pass
                : Unknown;
        WriteJson(Path.Combine(outputDirectory, "summary.json"),
            new M42HotWriteRun(status, "NOT_READY", DateTimeOffset.UtcNow, summaries.ToArray()),
            M42HotWriteJsonContext.Default.M42HotWriteRun);
        Console.WriteLine($"m42-hot-write-baseline={status} thresholds=NOT_READY output={outputDirectory}");
        return status == Pass ? 0 : 1;
    }

    private static async Task<M42HotWriteCase> MeasureAsync(
        string caseId, string scenario, string workspace, int workers, int requestCount,
        Process process, CancellationToken token)
    {
        int databaseCount = scenario == "D-distinct-database" ? Partitions : 1;
        int tableCount = scenario == "C-distinct-table" ? Partitions : 1;
        bool mixed = scenario == "D-mixed";
        bool sameKey = scenario == "A-same-key";
        int initialStock = sameKey ? requestCount / 4 : 0;
        int rowCount = scenario == "B-distinct-key" ? Partitions : mixed ? 2 : 1;
        var databases = new List<Tsdb>(databaseCount);
        var expectations = new Dictionary<(int Database, int Table, int Key), (int Value, int Stock)>();
        try
        {
            for (int database = 0; database < databaseCount; database++)
            {
                token.ThrowIfCancellationRequested();
                var instance = Tsdb.Open(new TsdbOptions
                {
                    RootDirectory = Path.Combine(workspace, $"db{database}"),
                    BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
                    Kv = new KvOptions
                    {
                        StorageEngine = KvStorageEngine.Lsm,
                        SyncWalOnEveryWrite = true,
                        AutoCheckpointEnabled = false,
                    },
                }, token);
                databases.Add(instance);
                for (int table = 0; table < tableCount; table++)
                {
                    Execute(instance,
                        FormattableString.Invariant($"CREATE TABLE hot{table} (id INT NOT NULL, val INT NOT NULL, stock INT NOT NULL, PRIMARY KEY (id), CHECK (stock >= 0))"),
                        token);
                    for (int key = 0; key < rowCount; key++)
                    {
                        expectations.Add((database, table, key), (0, initialStock));
                        Execute(instance,
                            FormattableString.Invariant($"INSERT INTO hot{table} (id, val, stock) VALUES ({key}, 0, {initialStock})"),
                            token);
                    }
                }
            }

            var plans = new RequestPlan[requestCount];
            int reserves = 0;
            for (int id = 0; id < plans.Length; id++)
            {
                token.ThrowIfCancellationRequested();
                int shard = id % Partitions;
                int database = shard % databaseCount;
                int table = shard % tableCount;
                int key = mixed ? (id % 4 >= 2 ? 1 : 0) : shard % rowCount;
                string operation = sameKey && id % 2 == 1 ? Reserve : mixed && id % 4 == 3 ? Read : Increment;
                string sql = operation switch
                {
                    Reserve => FormattableString.Invariant($"UPDATE hot{table} SET stock = stock - 1 WHERE id = {key} AND stock > 0"),
                    Read => FormattableString.Invariant($"SELECT val FROM hot{table} WHERE id = {key}"),
                    _ => FormattableString.Invariant($"UPDATE hot{table} SET val = val + 1 WHERE id = {key}"),
                };
                plans[id] = new RequestPlan(database, table, key, operation, sql);
                var expected = expectations[(database, table, key)];
                if (operation == Increment)
                    expectations[(database, table, key)] = (expected.Value + 1, expected.Stock);
                if (operation == Reserve && ++reserves <= initialStock)
                    expectations[(database, table, key)] = (expected.Value, expected.Stock - 1);
            }

            int slots = requestCount + (mixed ? 1 : 0);
            var samples = new M42HotWriteRequest?[slots];
            using var start = new ManualResetEventSlim(false);
            using var ready = new CountdownEvent(workers + (mixed ? 1 : 0));
            var tasks = new Task[ready.InitialCount];
            long startTick = 0;
            TimeSpan cpuBefore;
            long allocationsBefore;
            int gc0, gc1, gc2;
            try
            {
                for (int worker = 0; worker < workers; worker++)
                {
                    int workerId = worker;
                    tasks[worker] = StartWorker(() =>
                    {
                        for (int id = workerId; id < plans.Length && !token.IsCancellationRequested; id += workers)
                        {
                            RequestPlan plan = plans[id];
                            samples[id] = MeasureRequest(databases[plan.Database], id, workerId, plan, startTick, token);
                        }
                    }, ready, start, token);
                }
                if (mixed)
                {
                    tasks[^1] = StartWorker(() =>
                    {
                        long begin = Stopwatch.GetTimestamp();
                        try
                        {
                            databases[0].Tables.CheckpointAll();
                            samples[^1] = Sample(requestCount, workers, new RequestPlan(0, -1, -1, Checkpoint, ""),
                                startTick, begin, Pass, null, null, null, null);
                        }
                        catch (Exception exception) when (exception is not OutOfMemoryException)
                        {
                            samples[^1] = Sample(requestCount, workers, new RequestPlan(0, -1, -1, Checkpoint, ""),
                                startTick, begin, Fail, null, null, exception.ToString(), null);
                        }
                    }, ready, start, token);
                }

                ready.Wait(token);
                process.Refresh();
                cpuBefore = process.TotalProcessorTime;
                allocationsBefore = GC.GetTotalAllocatedBytes(precise: true);
                gc0 = GC.CollectionCount(0);
                gc1 = GC.CollectionCount(1);
                gc2 = GC.CollectionCount(2);
                startTick = Stopwatch.GetTimestamp();
            }
            finally
            {
                start.Set();
                await Task.WhenAll(tasks.OfType<Task>());
            }

            double elapsed = Stopwatch.GetElapsedTime(startTick).TotalMilliseconds;
            process.Refresh();
            var resources = new M42HotWriteResources(
                (process.TotalProcessorTime - cpuBefore).TotalMilliseconds,
                GC.GetTotalAllocatedBytes(precise: true) - allocationsBefore,
                process.WorkingSet64, process.PeakWorkingSet64,
                GC.CollectionCount(0) - gc0, GC.CollectionCount(1) - gc1, GC.CollectionCount(2) - gc2);

            // Bind the zero-effect outcomes and final state to the input counts, independently of the worker ledger.
            bool incomplete = token.IsCancellationRequested || samples.Any(static sample => sample?.Status != Pass);
            M42HotWriteRequest[] ledger = samples.Select((sample, id) =>
                sample ?? new M42HotWriteRequest(id, id == requestCount ? workers : id % workers,
                    id == requestCount ? new RequestPlan(0, -1, -1, Checkpoint, "") : plans[id],
                    null, null, NotRun, null, null, null, null)).ToArray();
            if (incomplete)
            {
                string status = samples.Any(static sample => sample?.Status == Fail) ? Fail : Unknown;
                return new M42HotWriteCase(caseId, workers, requestCount, status, elapsed, ledger, [], resources,
                    "One or more requests did not complete successfully.");
            }

            var finalRows = new List<M42HotWriteRow>(expectations.Count);
            try
            {
                foreach (var (target, expected) in expectations)
                {
                    token.ThrowIfCancellationRequested();
                    var result = (SelectExecutionResult)Execute(
                        databases[target.Database],
                        FormattableString.Invariant($"SELECT val, stock FROM hot{target.Table} WHERE id = {target.Key}"),
                        token)!;
                    var cells = result.Rows.Single();
                    if (result.ColumnInfo is not { Count: 2 } metadata
                        || metadata[0].DataType != TableColumnType.Int64
                        || metadata[1].DataType != TableColumnType.Int64
                        || metadata[0].IsNullable != false || metadata[1].IsNullable != false
                        || metadata.Any(static item => item.IsKey || !item.IsDeclared))
                    {
                        throw new InvalidDataException("Final row metadata is missing.");
                    }
                    finalRows.Add(new M42HotWriteRow(target.Database, target.Table, target.Key,
                        expected.Value, expected.Stock, (long)cells[0]!, (long)cells[1]!,
                        metadata.Select((item, index) => new M42HotWriteColumnMetadata(
                            result.Columns[index], item.DataType?.ToString(), item.IsNullable, item.IsKey,
                            item.IsDeclared)).ToArray()));
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new M42HotWriteCase(caseId, workers, requestCount, Unknown, elapsed, ledger,
                    finalRows.ToArray(), resources, "Final row verification was cancelled.");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return new M42HotWriteCase(caseId, workers, requestCount, Fail, elapsed, ledger,
                    finalRows.ToArray(), resources, $"Final row verification failed: {exception}");
            }

            bool valid = finalRows.All(static row => row.ExpectedValue == row.Value && row.ExpectedStock == row.Stock)
                && ledger.Count(static request => request.Operation == Reserve && request.RowsAffected == 1)
                    == Math.Min(reserves, initialStock)
                && (!mixed || VerifyReadVisibility(ledger, token));
            if (token.IsCancellationRequested)
                return new M42HotWriteCase(caseId, workers, requestCount, Unknown, elapsed, ledger,
                    finalRows.ToArray(), resources, "Read visibility verification was cancelled.");
            return new M42HotWriteCase(caseId, workers, requestCount, valid ? Pass : Fail, elapsed, ledger,
                finalRows.ToArray(), resources, valid ? null : "Request or final-row oracle mismatch.");
        }
        finally
        {
            foreach (Tsdb database in databases)
                database.Dispose();
        }
    }

    private static bool VerifyReadVisibility(M42HotWriteRequest[] ledger, CancellationToken token)
    {
        M42HotWriteRequest[] updates = ledger.Where(static request => request.Operation == Increment
            && request.Plan.Key == 1).ToArray();
        foreach (M42HotWriteRequest read in ledger)
        {
            if (token.IsCancellationRequested)
                return false;
            if (read.Operation != Read)
                continue;

            int beforeRead = updates.Count(write => write.StartedMs + write.ElapsedMs < read.StartedMs);
            int beforeReadEnd = updates.Count(write => write.StartedMs <= read.StartedMs + read.ElapsedMs);
            if (read.Value is not long value || value < beforeRead || value > beforeReadEnd)
                return false;
        }
        return true;
    }

    private static Task StartWorker(Action action, CountdownEvent ready, ManualResetEventSlim start, CancellationToken token)
        => Task.Factory.StartNew(() =>
        {
            ready.Signal();
            start.Wait();
            if (!token.IsCancellationRequested)
                action();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static M42HotWriteRequest MeasureRequest(
        Tsdb database, int id, int worker, RequestPlan plan, long startTick, CancellationToken token)
    {
        var metrics = new SqlExecutionMetrics();
        long begin = Stopwatch.GetTimestamp();
        try
        {
            object? result = Execute(database, plan.Sql, token, metrics);
            return result switch
            {
                RowsAffectedExecutionResult affected when affected.RowsAffected == 1
                    || (plan.Operation == Reserve && affected.RowsAffected == 0)
                    => Sample(id, worker, plan, startTick, begin, Pass, affected.RowsAffected, null, null, metrics),
                SelectExecutionResult { Rows.Count: 1 } read when plan.Operation == Read && read.Rows[0][0] is long value
                    => Sample(id, worker, plan, startTick, begin, Pass, null, value, null, metrics),
                _ => Sample(id, worker, plan, startTick, begin, Fail,
                    (result as RowsAffectedExecutionResult)?.RowsAffected, null, "Unexpected SQL result.", metrics),
            };
        }
        catch (OperationCanceledException exception) when (token.IsCancellationRequested)
        {
            return Sample(id, worker, plan, startTick, begin, plan.Operation == Read ? "CANCELLED" : Unknown,
                null, null, exception.Message, metrics);
        }
        catch (TableTransactionRecoveryException exception) when (plan.Operation != Read)
        {
            return Sample(id, worker, plan, startTick, begin, Unknown, null, null, exception.Message, metrics);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Sample(id, worker, plan, startTick, begin, Fail, null, null, exception.ToString(), metrics);
        }
    }

    private static M42HotWriteRequest Sample(int id, int worker, RequestPlan plan, long startTick, long begin,
        string status, int? rowsAffected, long? value, string? error, SqlExecutionMetrics? metrics)
    {
        double elapsed = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
        SqlExecutionMetricsSnapshot? snapshot = metrics?.Complete();
        return new M42HotWriteRequest(id, worker, plan,
            Stopwatch.GetElapsedTime(startTick, begin).TotalMilliseconds, elapsed, status, rowsAffected, value, error,
            snapshot is null ? null : new M42HotWriteSqlMetrics(snapshot.TableLockWaitMs, snapshot.KvLockWaitMs,
                snapshot.WalFsyncMs, snapshot.WalFsyncCount, snapshot.PhysicalWriteBytes,
                snapshot.CandidateRows, snapshot.ExaminedRows, snapshot.AccessPath));
    }

    private static object? Execute(Tsdb database, string sql, CancellationToken token, SqlExecutionMetrics? metrics = null)
        => SqlExecutor.Execute(database, databaseName: null, sql, parameters: null, controlPlane: null,
            new SqlExecutionOptions { CancellationToken = token, Metrics = metrics });

    private static M42HotWriteCase InterruptedCase(string id, int workers, int requests, string status, string error)
        => new(id, workers, requests, status, 0, [], [], null, error);

    private static double? Percentile(double[] sorted, double fraction)
        => sorted.Length == 0 ? null : sorted[(int)Math.Ceiling(sorted.Length * fraction) - 1];

    private static string HashAssembly(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static void WriteJson<T>(string path, T content, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        JsonSerializer.Serialize(file, content, type);
    }
}

internal sealed record RequestPlan(int Database, int Table, int Key, string Operation, string Sql);
internal sealed record M42HotWriteConfiguration(
    string Schema, DateTimeOffset StartedUtc, bool Quick, string[] Scenarios, int RequestsPerCase,
    int ContendedRepetitions, int CaseTimeoutSeconds, int RunTimeoutSeconds, int Partitions,
    string Framework, string OperatingSystem, string Architecture, string? Processor, int Processors, long AvailableMemoryBytes,
    string FileSystem, string CoreAssemblyVersion, string? CoreInformationalVersion, string? BenchmarkInformationalVersion,
    string CoreSha256, string BenchmarkSha256, string Client,
    string Durability, string Maintenance, string Warmup, string[] ObservationGaps, M42HotWriteThresholds Thresholds);
internal sealed record M42HotWriteThresholds(
    string Status, double? MinimumThroughputImprovementPercent, double? MaximumThroughputRegressionPercent,
    double? MaximumP95Ms, double? MaximumP99Ms, double? MaximumOrdinaryTrafficP99RegressionPercent,
    int? MaximumQueueDepth, long? MaximumWorkingSetBytes, double? MaximumRejectionRate, int AllowedCorrectnessMismatches);
internal sealed record M42HotWriteRun(string Status, string ThresholdStatus, DateTimeOffset FinishedUtc, M42HotWriteSummary[] Cases);
internal sealed record M42HotWriteSummary(
    string Id, string Status, bool CleanupComplete, int Attempted, int Failures, int Unknowns, int Cancelled, int NotRun,
    int SuccessfulOperations, int ZeroEffectOperations, string? MaintenanceStatus, int? MaintenanceOverlap,
    double? RequestsPerSecond, double? P50Ms, double? P95Ms, double? P99Ms);
internal sealed record M42HotWriteCase(
    string Id, int Workers, int PlannedRequests, string Status, double ElapsedMs,
    M42HotWriteRequest[] Requests, M42HotWriteRow[] FinalRows, M42HotWriteResources? Resources, string? Error);
internal sealed record M42HotWriteRequest(
    int Id, int Worker, RequestPlan Plan, double? StartedMs, double? ElapsedMs, string Status,
    int? RowsAffected, long? Value, string? Error, M42HotWriteSqlMetrics? SqlMetrics)
{
    public string Operation => Plan.Operation;
}
internal sealed record M42HotWriteRow(
    int Database, int Table, int Key, long ExpectedValue, long ExpectedStock, long Value, long Stock,
    M42HotWriteColumnMetadata[] Metadata);
internal sealed record M42HotWriteColumnMetadata(
    string Name, string? DataType, bool? IsNullable, bool IsKey, bool IsDeclared);
internal sealed record M42HotWriteSqlMetrics(
    double TableLockWaitMs, double KvLockWaitMs, double WalFsyncMs, int WalFsyncCount,
    long InstrumentedPhysicalWriteBytes, long CandidateRows, long ExaminedRows, string? AccessPath);
internal sealed record M42HotWriteResources(
    double CpuMs, long AllocatedBytes, long EndingWorkingSetBytes, long ProcessLifetimePeakWorkingSetBytes,
    int Gen0, int Gen1, int Gen2);

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(M42HotWriteConfiguration))]
[JsonSerializable(typeof(M42HotWriteCase))]
[JsonSerializable(typeof(M42HotWriteRun))]
internal sealed partial class M42HotWriteJsonContext : JsonSerializerContext;
