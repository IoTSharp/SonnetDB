using BenchmarkDotNet.Running;
using SonnetDB.Benchmarks.Benchmarks;

if (args is ["--mq-replay", ..])
{
    MqReplayProbe.Run(args);
    return;
}

if (args is ["--window-concurrent", ..])
{
    await WindowConcurrentProbe.RunAsync(args);
    return;
}

if (args is ["--window-workload", ..])
{
    await WindowWorkloadProbe.RunAsync(args);
    return;
}

if (args is ["--receipt-load", ..])
{
    Environment.ExitCode = await ReceiptLoadProbe.RunAsync(args);
    return;
}

if (args is ["--telemetry-backlog", ..])
{
    await TelemetryBacklogProbe.RunAsync(args);
    return;
}

if (args.Contains("--kv-lsm-capacity", StringComparer.Ordinal))
{
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, signal) => { signal.Cancel = true; cancellation.Cancel(); };
    Console.CancelKeyPress += cancel;
    try
    {
        KvLsmCapacityReport report = KvLsmCapacityBenchmark.Run(KvLsmCapacityCommand.Parse(args), cancellation.Token);
        Console.WriteLine($"kv-lsm-capacity={report.Status} output={report.Options.Output} cleanup={report.CleanupComplete}");
        if (report.Error is not null) Console.Error.WriteLine(report.Error);
        Environment.ExitCode = report.Status == "PASS" ? 0 : 1;
    }
    finally { Console.CancelKeyPress -= cancel; }
    return;
}

// BenchmarkDotNet 需要在 Release 模式下运行。
// 使用示例：
//   dotnet run -c Release -- --filter *Insert*
//   dotnet run -c Release -- --filter *Query*
//   dotnet run -c Release -- --filter *Aggregate*
//   dotnet run -c Release -- --filter *Compaction*
//   dotnet run -c Release -- --filter *SegmentManagerMaintenance*
//   dotnet run -c Release -- --filter *Vector*
//   dotnet run -c Release -- --filter *MqThroughput*
//   dotnet run -c Release -- --filter *FrameEncoding*   （二进制帧 vs JSON+Base64 编解码）
//   dotnet run -c Release -- --filter *SparkplugDecode* （Sparkplug protobuf 解码与 Point 映射）
//   dotnet run -c Release -- --mq-latency   （SonnetMQ publish 尾延迟百分位）
//   dotnet run -c Release -- --segment-maintenance-smoke （#124 基准生命周期烟测）
//   dotnet run -c Release -- --table-delete-smoke （#126.1 delete/truncate 路径烟测）
//   dotnet run -c Release -- --m39-trigger-baseline-smoke （#333 触发器基线证据）
//   dotnet run -c Release -- --m39-trigger-evidence --output artifacts/m39-trigger-v2 （#333 JSON/Markdown 报告）
//   dotnet run -c Release -- --m40-graph-evidence --quick （M40 Native Graph Preview 本地 evidence）
//   dotnet run -c Release -- --m40-preview-gate --quick （M40 #352 本地恢复验证与正式清单模板）
//   dotnet run -c Release -- --m40-preview-gate --manifest <path> （M40 #352 严格双门禁）
//   dotnet run -c Release -- --m40-weighted-path-evidence --quick （#362 加权路径收益矩阵）
//   dotnet run -c Release -- --m40-production-gate --quick （#367 门禁管线 smoke）
//   dotnet run -c Release -- --m40-production-gate --manifest <path> （#367 完整 evidence 判定）
//   dotnet run -c Release -- --m40-verify-artifact <path> （#367 原始 artifact schema 验证）
//   dotnet run -c Release -- --filter *GraphWeightedPath* （#362 Dijkstra/A*/双向 Dijkstra 基准）
//   dotnet run -c Release -- --m41-baseline-evidence --quick （#368 性能合同与可观测性基线）
//   dotnet run -c Release -- --m41-production-closeout --quick （#381 本地收口，现场验证后置）
//   dotnet run -c Release -- --m42-sql-preview-evidence --quick --output artifacts/m42-sql-preview （SQL-002 本地对照）
//   dotnet run -c Release -- --model-read-latency-evidence --quick --output artifacts/model-read-latency （KV/Document/Object 请求级 P50/P95/P99）
//   dotnet run -c Release -- --m36-object-validation-evidence --quick --output artifacts/m36-object-validation （#323 本机预检，不是固定硬件容量通过）
//   dotnet run -c Release -- --m36-verify-object-validation <report> （验证 #323 本机预检报告边界）
//   dotnet run -c Release -- --m27-local-onnx-evidence --model <path> --tokenizer <path> --profile <path> --corpus <path> --environment <name> --intra-op-threads <n> --inter-op-threads <n>
//   dotnet run -c Release -- --m27-verify-local-onnx <report> [--require-ready]
//   dotnet run -c Release -- --filter *M41P0AccessPath* （#369～#371 P0 快速路径对拍）
//   dotnet run -c Release -- --filter *M41RelationInputPushdown* （#372 关系输入下推对拍）
//   dotnet run -c Release -- --filter *M41JoinAlgorithm* （#378 JOIN 算法对拍）
//   dotnet run -c Release -- --filter *         （运行所有基准）
//
// 运行前请先启动外部数据库（见 docker/docker-compose.yml）：
//   docker compose -f tests/SonnetDB.Benchmarks/docker/docker-compose.yml up -d
if (args.Length > 0
    && string.Equals(args[0], GraphEvidenceProcessLauncher.Command, StringComparison.Ordinal))
{
    Environment.ExitCode = await GraphEvidenceProcessLauncher.RunAsync(args).ConfigureAwait(false);
    return;
}

if (args.Contains("--m27-verify-local-onnx", StringComparer.OrdinalIgnoreCase))
{
    string? reportPath = ReadOption(args, "--m27-verify-local-onnx");
    if (reportPath is null || reportPath.StartsWith("--", StringComparison.Ordinal))
        throw new ArgumentException("--m27-verify-local-onnx 必须提供 evidence report 路径。");
    M27LocalOnnxVerificationResult verification = M27LocalOnnxEvidenceVerifier.Verify(reportPath);
    Console.WriteLine(
        $"m27-local-onnx-verification={verification.Status} report={reportPath} "
        + $"recall-at-k={verification.RecomputedSummary.RecallAtK:F6} "
        + $"p95-ms={verification.RecomputedSummary.P95Milliseconds:F3} "
        + $"findings={verification.Findings.Length}");
    if (verification.Status == "INVALID"
        || (args.Contains("--require-ready", StringComparer.OrdinalIgnoreCase)
            && verification.Status != "PASS"))
    {
        Environment.ExitCode = 1;
    }
    return;
}

if (args.Contains("--m27-local-onnx-evidence", StringComparer.OrdinalIgnoreCase))
{
    string outputDirectory = ReadOutputDirectory(args, Path.Combine("artifacts", "m27-local-onnx-evidence"));
    M27LocalOnnxEvidenceReport report = await M27LocalOnnxEvidenceRunner.RunAsync(
        new M27LocalOnnxEvidenceRunOptions(
            RequireOption(args, "--model"),
            RequireOption(args, "--tokenizer"),
            RequireOption(args, "--profile"),
            RequireOption(args, "--corpus"),
            RequireOption(args, "--model-source"),
            RequireOption(args, "--model-version"),
            RequireOption(args, "--model-license"),
            outputDirectory,
            RequireOption(args, "--environment"),
            ReadNonNegativeIntOption(args, "--intra-op-threads", 0),
            ReadNonNegativeIntOption(args, "--inter-op-threads", 0),
            args.Contains("--target-model-evidence", StringComparer.OrdinalIgnoreCase),
            ReadPositiveIntOption(args, "--warmup", 3),
            ReadPositiveIntOption(args, "--iterations", 10))).ConfigureAwait(false);
    Console.WriteLine(
        $"m27-local-onnx-evidence={report.Status} output={outputDirectory} "
        + $"fallback={report.ProviderFallback} recall-at-k={report.Summary.RecallAtK:F6} "
        + $"p95-ms={report.Summary.P95Milliseconds:F3} failures={report.Summary.FailureCount}");
    if (report.Status != "PASS")
        Environment.ExitCode = 2;
    return;
}

if (args.Contains("--m40-verify-artifact", StringComparer.OrdinalIgnoreCase))
{
    string? artifactPath = ReadOption(args, "--m40-verify-artifact");
    if (artifactPath is null || artifactPath.StartsWith("--", StringComparison.Ordinal))
        throw new ArgumentException("--m40-verify-artifact 必须提供 artifact 路径。");
    GraphProductionGateRunner.VerifyArtifact(artifactPath);
    Console.WriteLine($"m40-artifact-schema=PASS path={artifactPath}");
    return;
}

if (args.Contains("--m40-production-crash-child", StringComparer.OrdinalIgnoreCase))
{
    string? crashRoot = ReadOption(args, "--root");
    if (crashRoot is null || crashRoot.StartsWith("--", StringComparison.Ordinal))
        throw new ArgumentException("--m40-production-crash-child 必须提供 --root <path>。");
    int parentProcessId = ReadRequiredPositiveIntOption(args, "--parent-pid");
    string parentIdentityToken = RequireOption(args, "--parent-identity-token");
    GraphProductionGateRunner.RunCrashReopenChild(
        crashRoot,
        parentProcessId,
        parentIdentityToken);
    return;
}

if (args.Contains("--segment-maintenance-smoke", StringComparer.OrdinalIgnoreCase))
{
    RunSegmentMaintenanceSmoke();
    return;
}

if (args.Contains("--table-delete-smoke", StringComparer.OrdinalIgnoreCase))
{
    RunTableDeleteSmoke();
    return;
}

if (args.Contains("--m39-trigger-baseline-smoke", StringComparer.OrdinalIgnoreCase))
{
    RunTriggerBaselineSmoke();
    return;
}

if (args.Contains("--m39-trigger-evidence", StringComparer.OrdinalIgnoreCase))
{
    string outputDirectory = ReadOutputDirectory(args, Path.Combine("artifacts", "m39-trigger-v2"));
    TriggerEvidenceReportRunner.Run(
        outputDirectory,
        args.Contains("--quick", StringComparer.OrdinalIgnoreCase) ? [1] : [1, 100, 10_000]);
    Console.WriteLine($"m39-trigger-evidence=PASS output={outputDirectory}");
    return;
}

if (args.Contains("--m40-graph-evidence", StringComparer.OrdinalIgnoreCase))
{
    string outputDirectory = ReadOutputDirectory(args, Path.Combine("artifacts", "m40-native-graph-preview"));
    GraphPreviewEvidenceReport report = GraphPreviewEvidenceRunner.Run(
        outputDirectory,
        args.Contains("--quick", StringComparer.OrdinalIgnoreCase));
    Console.WriteLine(
        $"m40-graph-local-smoke={report.Correctness} output={outputDirectory} "
        + $"correctness-recovery={report.CorrectnessRecovery} performance-capacity={report.PerformanceCapacity} "
        + $"release-decision={report.ReleaseDecision} fixed-hardware={report.FixedHardware} neo4j={report.Neo4jComparison}");
    if (report.Correctness != GraphProductionEvidenceStatus.Pass)
        Environment.ExitCode = 1;
    return;
}

if (args.Contains("--m40-preview-gate", StringComparer.OrdinalIgnoreCase))
{
    string outputDirectory = args.Contains("--output", StringComparer.OrdinalIgnoreCase)
        ? RequireOption(args, "--output")
        : Path.Combine("artifacts", "m40-graph-preview-gate");
    bool quick = args.Contains("--quick", StringComparer.OrdinalIgnoreCase);
    bool manifestRequested = args.Contains("--manifest", StringComparer.OrdinalIgnoreCase);
    string? manifestPath = ReadOption(args, "--manifest");
    if (quick && manifestRequested)
        throw new ArgumentException("--quick 与 --manifest 不能同时使用。");
    if (manifestRequested
        && (manifestPath is null || manifestPath.StartsWith("--", StringComparison.Ordinal)))
        throw new ArgumentException("--manifest 必须提供 M40 #352 evidence 清单路径。");
    if (!quick && manifestPath is null)
        throw new ArgumentException("--m40-preview-gate 必须显式提供 --quick 或 --manifest <path>。");
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cancellation.Cancel();
    };
    Console.CancelKeyPress += cancelHandler;
    GraphPreviewGateReport report;
    try
    {
        report = manifestPath is null
            ? GraphPreviewGateRunner.RunQuick(outputDirectory, cancellation.Token)
            : GraphPreviewGateRunner.EvaluateManifest(manifestPath, outputDirectory, cancellation.Token);
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
    }
    Console.WriteLine(
        $"m40-preview-local={report.LocalSmoke} output={outputDirectory} "
        + $"correctness-recovery={report.CorrectnessRecovery} "
        + $"performance-capacity={report.PerformanceCapacity} "
        + $"release-decision={report.ReleaseDecision} findings={report.Findings.Count}");
    if ((manifestPath is null && report.LocalSmoke != GraphProductionEvidenceStatus.Pass)
        || (manifestPath is not null && report.ReleaseDecision != GraphProductionEvidenceStatus.Pass))
    {
        Environment.ExitCode = 1;
    }
    return;
}

if (args.Contains("--m40-weighted-path-evidence", StringComparer.OrdinalIgnoreCase))
{
    string outputDirectory = ReadOutputDirectory(args, Path.Combine("artifacts", "m40-graph-weighted-path"));
    GraphWeightedPathEvidenceReport report = GraphWeightedPathEvidenceRunner.Run(
        outputDirectory,
        args.Contains("--quick", StringComparer.OrdinalIgnoreCase));
    Console.WriteLine(
        $"m40-weighted-path-local={report.LocalCorrectness} output={outputDirectory} "
        + $"algorithm-benefit={report.AlgorithmBenefit} fixed-hardware={report.FixedHardware} "
        + $"production-gate={report.ProductionGate}");
    return;
}

if (args.Contains("--m40-production-gate", StringComparer.OrdinalIgnoreCase))
{
    string outputDirectory = ReadOutputDirectory(args, Path.Combine("artifacts", "m40-graph-production-gate"));
    bool quick = args.Contains("--quick", StringComparer.OrdinalIgnoreCase);
    bool manifestRequested = args.Contains("--manifest", StringComparer.OrdinalIgnoreCase);
    string? manifestPath = ReadOption(args, "--manifest");
    if (quick && manifestRequested)
        throw new ArgumentException("--quick 与 --manifest 不能同时使用。");
    if (manifestRequested
        && (manifestPath is null || manifestPath.StartsWith("--", StringComparison.Ordinal)))
        throw new ArgumentException("--manifest 必须提供 M40 #367 evidence 清单路径。");
    if (!quick && manifestPath is null)
        throw new ArgumentException("--m40-production-gate 必须显式提供 --quick 或 --manifest <path>。");
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cancellation.Cancel();
    };
    Console.CancelKeyPress += cancelHandler;
    GraphProductionGateReport report;
    try
    {
        report = manifestPath is null
            ? GraphProductionGateRunner.RunQuick(outputDirectory, cancellation.Token)
            : GraphProductionGateRunner.EvaluateManifest(manifestPath, outputDirectory, cancellation.Token);
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
    }
    Console.WriteLine(
        $"m40-production-local={report.LocalSmoke} output={outputDirectory} "
        + $"correctness-recovery={report.CorrectnessRecovery} "
        + $"performance-capacity={report.PerformanceCapacity} "
        + $"release-decision={report.ReleaseDecision} findings={report.Findings.Count}");
    if ((manifestPath is null && report.LocalSmoke != GraphProductionEvidenceStatus.Pass)
        || (manifestPath is not null && report.ReleaseDecision != GraphProductionEvidenceStatus.Pass))
    {
        Environment.ExitCode = 1;
    }
    return;
}

if (args.Contains("--m41-baseline-evidence", StringComparer.OrdinalIgnoreCase))
{
    string outputDirectory = ReadOutputDirectory(args, Path.Combine("artifacts", "m41-performance-baseline"));
    M41PerformanceBaselineReport report = M41PerformanceBaselineRunner.Run(
        outputDirectory,
        args.Contains("--quick", StringComparer.OrdinalIgnoreCase));
    Console.WriteLine(
        $"m41-baseline-local={report.LocalCorrectness} output={outputDirectory} "
        + $"fixed-hardware={report.FixedHardware} production-gate={report.ProductionGate}");
    return;
}

if (args.Contains("--m41-production-closeout", StringComparer.OrdinalIgnoreCase))
{
    string outputDirectory = ReadOutputDirectory(args, Path.Combine("artifacts", "m41-production-closeout"));
    M41ProductionCloseoutReport report = M41ProductionCloseoutRunner.Run(
        outputDirectory,
        args.Contains("--quick", StringComparer.OrdinalIgnoreCase));
    Console.WriteLine(
        $"m41-production-local={report.LocalCloseout} output={outputDirectory} "
        + $"release-decision={report.ReleaseDecision} deferred={report.DeferredValidations.Count}");
    if (report.LocalCloseout != M41ProductionCloseoutStatus.Pass)
        Environment.ExitCode = 1;
    return;
}

if (args.Contains("--m42-hot-write-baseline", StringComparer.OrdinalIgnoreCase))
{
    string outputDirectory = ReadOutputDirectory(
        args, Path.Combine("artifacts", "m42-hot-write-" + Guid.NewGuid().ToString("N")));
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, signal) =>
    {
        signal.Cancel = true;
        cancellation.Cancel();
    };
    Console.CancelKeyPress += cancel;
    try
    {
        Environment.ExitCode = await M42HotWriteBaseline.RunAsync(
            outputDirectory, args.Contains("--quick", StringComparer.OrdinalIgnoreCase), cancellation.Token);
    }
    finally
    {
        Console.CancelKeyPress -= cancel;
    }
    return;
}

if (args.Contains("--m42-hot-write-server", StringComparer.OrdinalIgnoreCase))
{
    string outputDirectory = ReadOutputDirectory(
        args, Path.Combine("artifacts", "m42-hot-write-server-" + Guid.NewGuid().ToString("N")));
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, signal) =>
    {
        signal.Cancel = true;
        cancellation.Cancel();
    };
    Console.CancelKeyPress += cancel;
    try
    {
        Environment.ExitCode = await M42HotWriteServerProbe.RunAsync(
            outputDirectory, args.Contains("--quick", StringComparer.OrdinalIgnoreCase), cancellation.Token);
    }
    finally
    {
        Console.CancelKeyPress -= cancel;
    }
    return;
}

if (args.Contains("--m42-sql-preview-evidence", StringComparer.OrdinalIgnoreCase))
{
    string outputDirectory = ReadOutputDirectory(args, Path.Combine("artifacts", "m42-sql-preview-evidence"));
    bool quick = args.Contains("--quick", StringComparer.OrdinalIgnoreCase);
    using var timeout = new CancellationTokenSource(quick ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(5));
    string reportPath = await M42SqlPreviewEvidenceRunner.RunAsync(
        outputDirectory, quick, timeout.Token).ConfigureAwait(false);
    Console.WriteLine($"m42-sql-preview-evidence=PASS output={reportPath} mode={(quick ? "quick" : "local")}");
    return;
}

if (args.Contains("--model-read-latency-evidence", StringComparer.OrdinalIgnoreCase))
{
    string outputDirectory = ReadOutputDirectory(args, Path.Combine("artifacts", "model-read-latency"));
    bool quick = args.Contains("--quick", StringComparer.OrdinalIgnoreCase);
    using var timeout = new CancellationTokenSource(quick ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(10));
    ModelReadLatencyEvidenceReport report = await ModelReadLatencyEvidenceRunner.RunAsync(
        outputDirectory,
        quick,
        timeout.Token).ConfigureAwait(false);
    Console.WriteLine(
        $"model-read-latency={report.Status} output={outputDirectory} "
        + $"mode={report.Mode} samples={report.SampleCount} operations={report.Operations.Count}");
    return;
}

if (args.Contains("--m36-object-validation-evidence", StringComparer.OrdinalIgnoreCase))
{
    string outputDirectory = ReadOutputDirectory(args, Path.Combine("artifacts", "m36-object-validation"));
    bool quick = args.Contains("--quick", StringComparer.OrdinalIgnoreCase);
    using var timeout = new CancellationTokenSource(quick ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(15));
    ObjectM36ValidationReport report = await ObjectM36ValidationEvidenceRunner.RunAsync(
        outputDirectory,
        quick,
        timeout.Token).ConfigureAwait(false);
    Console.WriteLine(
        $"m36-object-validation={report.LocalPrecheck} output={outputDirectory} mode={report.Mode} "
        + $"fixed-hardware={report.FixedHardware} capacity={report.Capacity} release={report.ReleaseDecision}");
    return;
}

if (args.Contains("--m36-verify-object-validation", StringComparer.OrdinalIgnoreCase))
{
    string? reportPath = ReadOption(args, "--m36-verify-object-validation");
    if (string.IsNullOrWhiteSpace(reportPath) || reportPath.StartsWith("--", StringComparison.Ordinal))
    {
        Console.Error.WriteLine("--m36-verify-object-validation requires a report path.");
        Environment.ExitCode = 1;
        return;
    }

    ObjectM36ValidationVerification verification = ObjectM36ValidationEvidenceRunner.Verify(reportPath);
    Console.WriteLine($"m36-object-validation-verification={(verification.IsValid ? "PASS" : "FAIL")} failures={verification.Failures.Count}");
    foreach (string failure in verification.Failures)
        Console.Error.WriteLine(failure);
    if (!verification.IsValid)
        Environment.ExitCode = 1;
    return;
}

if (args.Contains("--mq-latency", StringComparer.OrdinalIgnoreCase))
{
    MqLatencyBenchmark.Run();
    return;
}

if (args.Contains("--comparison-smoke", StringComparer.OrdinalIgnoreCase))
{
    await DatabaseComparisonBenchmark.RunSmokeComparison().ConfigureAwait(false);
    return;
}

if (args.Contains("--comparison-server-smoke", StringComparer.OrdinalIgnoreCase))
{
    await DatabaseComparisonBenchmark.RunServerSmokeComparison().ConfigureAwait(false);
    return;
}

if (args.Contains("--comparison-full", StringComparer.OrdinalIgnoreCase))
{
    await DatabaseComparisonBenchmark.RunFullComparison().ConfigureAwait(false);
    return;
}

if (args.Contains("--comparison", StringComparer.OrdinalIgnoreCase))
{
    await DatabaseComparisonBenchmark.RunComparison().ConfigureAwait(false);
    return;
}

if (args.Contains("--comparison-server", StringComparer.OrdinalIgnoreCase))
{
    await DatabaseComparisonBenchmark.RunServerComparison().ConfigureAwait(false);
    return;
}

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);

// 执行 SegmentManager 生命周期烟测并验证每个动作返回有效段数量。
static void RunSegmentMaintenanceSmoke()
{
    var benchmark = new SegmentManagerMaintenanceBenchmark
    {
        LoadedSegments = 16,
        QueryWorkers = 4,
    };

    benchmark.GlobalSetup();
    try
    {
        RunIteration(benchmark, static value => value.FullIndexRebuildReference());
        RunIteration(benchmark, static value => value.AddSegment());
        RunIteration(benchmark, static value => value.SwapSegments());
        RunIteration(benchmark, static value => value.DropSegments());
    }
    finally
    {
        benchmark.GlobalCleanup();
    }

    Console.WriteLine("segment-maintenance-smoke=PASS");
}

// 在独立迭代生命周期内执行一次 SegmentManager 动作。
static void RunIteration(
    SegmentManagerMaintenanceBenchmark benchmark,
    Func<SegmentManagerMaintenanceBenchmark, int> action)
{
    benchmark.IterationSetup();
    try
    {
        if (action(benchmark) <= 0)
            throw new InvalidDataException("SegmentManager 维护烟测返回了无效段数量。");
    }
    finally
    {
        benchmark.IterationCleanup();
    }
}

// 执行关系表 DELETE/TRUNCATE 各路径烟测并核对受影响行数。
static void RunTableDeleteSmoke()
{
    var benchmark = new TableDeleteBenchmark { Rows = 1_000 };
    benchmark.IterationSetup();
    try
    {
        if (benchmark.DeleteRowByRow() != benchmark.Rows
            || benchmark.DeleteWithBatchTombstones() != benchmark.Rows
            || benchmark.DeleteWithGeneration() != benchmark.Rows
            || benchmark.TruncateTable() != benchmark.Rows)
        {
            throw new InvalidDataException("table delete smoke 返回的受影响行数不一致。");
        }
    }
    finally
    {
        benchmark.IterationCleanup();
    }

    Console.WriteLine("table-delete-smoke=PASS");
}

// 执行 M39 三种 DML、三条路径的成功与回滚证据矩阵。
static void RunTriggerBaselineSmoke()
{
    Console.WriteLine(
        "rows\toperation\tpath\trows_affected\telapsed_ms\twal_bytes\trowstore_bytes_delta\t"
        + "working_set_bytes\tmanaged_bytes\tallocated_bytes");
    foreach (int rows in new[] { 1, 100, 10_000 })
    {
        foreach (TriggerDmlOperation operation in Enum.GetValues<TriggerDmlOperation>())
        {
            foreach (TriggerPath path in Enum.GetValues<TriggerPath>())
            {
                var sample = new TriggerBaselineBenchmark
                {
                    Rows = rows,
                    Operation = operation,
                    Path = path,
                }.RunSingleIteration();
                Console.WriteLine(
                    $"{sample.Rows}\t{sample.Operation}\t{sample.Path}\t{sample.RowsAffected}\t"
                    + $"{sample.ElapsedMilliseconds:F3}\t{sample.WalBytes}\t{sample.RowStoreBytesDelta}\t"
                    + $"{sample.WorkingSetBytes}\t{sample.ManagedBytes}\t{sample.AllocatedBytes}");
                CollectBetweenEvidenceSamples();
            }
        }
    }

    Console.WriteLine(
        "rollback_rows\toperation\tpath\telapsed_ms\twal_bytes\tsource_rows_after_rollback\t"
        + "source_state_restored\taudit_state_restored\taudit_rows_after_rollback\t"
        + "allocated_bytes\tfailure_code");
    foreach (int rows in new[] { 1, 100, 10_000 })
    {
        foreach (TriggerDmlOperation operation in Enum.GetValues<TriggerDmlOperation>())
        {
            foreach (TriggerPath path in Enum.GetValues<TriggerPath>())
            {
                var sample = TriggerRollbackEvidence.RunSingleIteration(rows, path, operation);
                int expectedSourceRows = operation == TriggerDmlOperation.Insert ? 0 : rows;
                const int expectedAuditRows = 1;
                if (!sample.SourceStateRestored
                    || !sample.AuditStateRestored
                    || sample.SourceRowsAfterRollback != expectedSourceRows
                    || sample.AuditRowsAfterRollback != expectedAuditRows)
                {
                    throw new InvalidDataException(
                        $"M39 rollback evidence mismatch: rows={rows}, operation={operation}, path={path}, "
                        + $"source={sample.SourceRowsAfterRollback}, restored={sample.SourceStateRestored}, "
                        + $"audit={sample.AuditRowsAfterRollback}, auditRestored={sample.AuditStateRestored}");
                }

                Console.WriteLine(
                    $"{sample.Rows}\t{sample.Operation}\t{sample.Path}\t"
                    + $"{sample.ElapsedMilliseconds:F3}\t{sample.WalBytes}\t"
                    + $"{sample.SourceRowsAfterRollback}\t{sample.SourceStateRestored}\t{sample.AuditStateRestored}\t"
                    + $"{sample.AuditRowsAfterRollback}\t{sample.AllocatedBytes}\t{sample.FailureCode}");
                CollectBetweenEvidenceSamples();
            }
        }
    }

    Console.WriteLine("m39-trigger-baseline-smoke=PASS");
}

// 在证据样本之间回收托管堆，降低前序样本的保留内存干扰。
static void CollectBetweenEvidenceSamples()
{
    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    GC.WaitForPendingFinalizers();
}

// 读取报告输出目录；未指定时返回仓库内的默认 artifact 路径。
static string ReadOutputDirectory(string[] args, string defaultDirectory)
{
    const string option = "--output";
    for (int index = 0; index < args.Length - 1; index++)
    {
        if (string.Equals(args[index], option, StringComparison.OrdinalIgnoreCase))
        {
            string value = args[index + 1];
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }
    }

    return defaultDirectory;
}

// 读取单值命令行选项；未提供时返回 null。
static string? ReadOption(string[] args, string option)
{
    for (int index = 0; index < args.Length - 1; index++)
    {
        if (string.Equals(args[index], option, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(args[index + 1]))
        {
            return args[index + 1];
        }
    }

    return null;
}

// 读取必填单值选项。
static string RequireOption(string[] args, string option)
{
    string? value = ReadOption(args, option);
    if (value is null || value.StartsWith("--", StringComparison.Ordinal))
        throw new ArgumentException($"{option} 必须提供路径。");
    return value;
}

// 读取正整数选项。
static int ReadPositiveIntOption(string[] args, string option, int defaultValue)
{
    string? value = ReadOption(args, option);
    if (value is null)
        return defaultValue;
    if (!int.TryParse(value, out int parsed) || parsed <= 0)
        throw new ArgumentException($"{option} 必须为正整数。");
    return parsed;
}

// 读取必填正整数选项。
static int ReadRequiredPositiveIntOption(string[] args, string option)
{
    string? value = ReadOption(args, option);
    if (!int.TryParse(value, out int parsed) || parsed <= 0)
        throw new ArgumentException($"{option} 必须为正整数。");
    return parsed;
}

// 读取非负整数选项；零表示由运行时选择默认值。
static int ReadNonNegativeIntOption(string[] args, string option, int defaultValue)
{
    string? value = ReadOption(args, option);
    if (value is null)
        return defaultValue;
    if (!int.TryParse(value, out int parsed) || parsed < 0)
        throw new ArgumentException($"{option} 必须为非负整数。");
    return parsed;
}
