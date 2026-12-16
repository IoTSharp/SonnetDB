using System.Diagnostics;
using System.Globalization;
using SonnetDB.Diagnostics;
using SonnetDB.Engine;
using SonnetDB.Engine.Compaction;
using SonnetDB.Model;
using SonnetDB.Sql.Execution;
using SonnetDB.Storage.Segments;

namespace SonnetDB.Benchmarks.Benchmarks;

/// <summary>用相同输入比较单字段窗口、对照查询和并发写入，分别记录每一项的耗时与开销。</summary>
internal static class WindowWorkloadProbe
{
    private const string Prefix = "sndb-window-workload-";
    private const int Batch = 64;
    private readonly record struct Sample(double Ms, long Bytes, long Candidates, long Reads, long ReadBytes);
    private readonly record struct WriteSample(long Start, long End, bool Collected, double PauseMs, double EntryMs, double PublicationMs)
    {
        internal double Ms => Stopwatch.GetElapsedTime(Start, End).TotalMilliseconds;
    }

    internal static async Task RunAsync(string[] args)
    {
        ConfigureBenchmarkAffinity();
        bool smoke = args.Contains("--smoke");
        bool uncached = args.Contains("--no-block-cache");
        bool streaming = args.Contains("--stream");
        bool reverse = args.Contains("--paired-reverse");
        bool paired = args.Contains("--paired") || reverse;
        bool irregular = args.Contains("--irregular");
        bool control = args.Contains("--control");
        bool paced = args.Contains("--paced");
        bool trace = args.Contains("--trace-write");
        if (args.Length > 8 || args.Distinct().Count() != args.Length || (paired && streaming) || ((control || paced || irregular || trace) && !paired)
            || (reverse && args.Contains("--paired"))
            || args.Skip(1).Any(a => a is not ("--smoke" or "--no-block-cache" or "--stream" or "--paired" or "--paired-reverse" or "--irregular" or "--control" or "--paced" or "--trace-write")))
            throw new ArgumentException("用法 --window-workload [--smoke] [--no-block-cache] [--stream | (--paired | --paired-reverse) [--irregular] [--control] [--paced] [--trace-write]]");
        int count = smoke ? 16 : 8192;
        int rounds = paired ? (smoke ? 4 : 192) : (smoke ? 1 : 48);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; timeout.Cancel(); };
        string parent = Path.GetFullPath(Path.GetTempPath());
        string id = Guid.NewGuid().ToString("N");
        string root = Path.Combine(parent, Prefix + id);
        string owner = Path.Combine(root, ".owner");
        if (Path.Exists(root))
            throw new IOException($"临时目录已存在 {root}");
        Directory.CreateDirectory(root);
        Console.CancelKeyPress += cancel;
        try
        {
            File.WriteAllText(owner, id);
            Console.WriteLine(paired ? $"decodeCache={!uncached} paired=True irregular={irregular} reverse={reverse} control={control} paced={paced}" : $"decodeCache={!uncached} streaming={streaming}");
            Console.WriteLine($"window-v3 utc={DateTimeOffset.UtcNow:O} pid={Environment.ProcessId} machine={Environment.MachineName} runtime={Environment.Version} cpu={Environment.ProcessorCount} core={typeof(Tsdb).Module.ModuleVersionId} points={count} rounds={rounds} root={root}");
            using var db = Tsdb.Open(new TsdbOptions
            {
                RootDirectory = root,
                BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
                Compaction = new CompactionPolicy { Enabled = false },
                SegmentReaderOptions = uncached
                    ? new SegmentReaderOptions { DecodeBlockCacheMaxBytes = 0 }
                    : SegmentReaderOptions.Default,
            });
            await MeasureAsync(db, count, rounds, streaming, paired ? new WindowPairedProbe(reverse, irregular, control, paced, trace) : null, timeout.Token);
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
            if (!GraphEvidenceOwnedDirectoryCleanup.TryValidateRoot(root, parent, Prefix, out bool exists, out string reason)
                || !exists || File.ReadAllText(owner) != id
                || !GraphEvidenceOwnedDirectoryCleanup.TryDelete(root, parent, Prefix, out reason))
                throw new IOException($"临时目录归属或清理检查失败 {root} {reason}");
            Console.WriteLine("cleanup=PASS");
        }
    }

    // 仅限独立基准进程。要求目标逻辑处理器已在当前允许集合内，不修改系统或生产进程。
    internal static void ConfigureBenchmarkAffinity()
    {
        string? mask = Environment.GetEnvironmentVariable("SONNETDB_WINDOW_AFFINITY_HEX");
        if (string.IsNullOrEmpty(mask))
            return;
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("此基准的处理器绑定只支持 Windows。");
        using var process = Process.GetCurrentProcess();
        if (!long.TryParse(mask, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long requested)
            || requested <= 0 || (process.ProcessorAffinity.ToInt64() & requested) != requested)
            throw new ArgumentException("请指定当前进程可用的非零十六进制逻辑处理器掩码。");
        process.ProcessorAffinity = checked((nint)requested);
        process.Refresh();
        if (process.ProcessorAffinity.ToInt64() != requested)
            throw new InvalidOperationException("处理器绑定读回不一致。");
        Console.WriteLine($"affinityHex={requested:X}");
    }

    private static async Task MeasureAsync(Tsdb db, int count, int rounds, bool streaming, WindowPairedProbe? paired, CancellationToken token)
    {
        var tags = new Dictionary<string, string> { ["host"] = "device" };
        SqlExecutor.Execute(db, "CREATE MEASUREMENT cpu (host TAG, usage FIELD FLOAT, extra FIELD FLOAT)");
        Point Create(int i)
        {
            double value = paired?.Irregular == true ? Math.Sin(i * 0.12345) * i : i % 101;
            var fields = new Dictionary<string, FieldValue> { ["usage"] = FieldValue.FromDouble(value) };
            if (i % 7 == 0)
                fields["extra"] = FieldValue.FromDouble(i);
            return Point.Create("cpu", i * 1000L, tags, fields);
        }

        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            db.Write(Create(i));
            if (i + 1 == count / 2)
                db.FlushNow();
        }

        string source = FormattableString.Invariant($" FROM cpu WHERE time < {count * 1000L}");
        string windows = "SELECT time, usage, moving_average(usage, 8), difference(usage), rate(usage)" + source;
        if (paired is not null)
        {
            paired.Run(db, windows, Create, count, rounds, Batch, token);
            return;
        }
        (string Name, string Sql, int Rows)[] cases =
        [
            ("raw", "SELECT time, usage" + source, count),
            ("sparse", "SELECT time, usage, extra" + source, count),
            ("latest", "SELECT time, usage" + source + " ORDER BY time DESC LIMIT 1", 1),
            ("aggregate", "SELECT count(usage), sum(usage), avg(usage), max(usage)" + source, 1),
            ("fallback", "SELECT time, extra, moving_average(usage, 8)" + source, count),
            ("moving", "SELECT moving_average(usage, 8)" + source, count),
            ("windows", windows, count),
            ("mixed", windows, count),
            ("paced", windows, count),
        ];
        foreach (var (name, sql, expected) in cases)
        {
            var samples = new List<Sample>(rounds);
            var writes = new List<WriteSample>(rounds);
            var leases = new List<double>(rounds);
            int overlaps = 0;
            int writeCollections = 0;
            long lastStart = 0;
            ulong? reference = null;
            int warmups = rounds == 1 ? 1 : 6;
            for (int i = -warmups; i < rounds; i++)
            {
                token.ThrowIfCancellationRequested();
                Task<WriteSample>? writer = null;
                if (name is "mixed" or "paced" && i >= 0)
                {
                    if (name == "paced" && lastStart != 0)
                    {
                        TimeSpan delay = TimeSpan.FromMilliseconds(20) - Stopwatch.GetElapsedTime(lastStart);
                        if (delay > TimeSpan.Zero)
                            await Task.Delay(delay, token);
                    }
                    lastStart = Stopwatch.GetTimestamp();
                    int offset = name == "paced" ? rounds : 0;
                    var batch = Enumerable.Range(count + (offset + i) * Batch, Batch).Select(Create).ToArray();
                    writer = Task.Run(() =>
                    {
                        using var timing = new TimeSeriesOperationTiming();
                        int collections = GC.CollectionCount(0);
                        TimeSpan paused = GC.GetTotalPauseDuration();
                        long first = Stopwatch.GetTimestamp();
                        if (db.WriteMany(batch) != Batch)
                            throw new InvalidDataException("并发写入不完整。");
                        return new WriteSample(first, Stopwatch.GetTimestamp(), GC.CollectionCount(0) != collections,
                            (GC.GetTotalPauseDuration() - paused).TotalMilliseconds,
                            Stopwatch.GetElapsedTime(0, timing.WriteEntryTicks).TotalMilliseconds,
                            Stopwatch.GetElapsedTime(0, timing.PublicationEntryTicks).TotalMilliseconds);
                    }, token);
                }
                var metrics = new SqlExecutionMetrics();
                var options = new SqlExecutionOptions
                {
                    CancellationToken = token,
                    Metrics = metrics,
                    EnableSingleFieldWindowStreaming = streaming,
                };
                long start = Stopwatch.GetTimestamp();
                SelectExecutionResult result;
                SqlExecutionMetricsSnapshot snapshot;
                long end = start;
                try
                {
                    using var timing = writer is null ? null : new TimeSeriesOperationTiming();
                    result = (SelectExecutionResult)SqlExecutor.Execute(db, null, sql, null, null, options)!;
                    end = Stopwatch.GetTimestamp();
                    snapshot = metrics.Complete();
                    if (timing is not null)
                    {
                        if (timing.LeaseCount != 1)
                            throw new InvalidDataException($"点流租约计量不完整 {timing.LeaseCount}。");
                        leases.Add(Stopwatch.GetElapsedTime(0, timing.LeaseTicks).TotalMilliseconds);
                    }
                }
                finally
                {
                    if (writer is not null)
                    {
                        var write = await writer;
                        writes.Add(write);
                        if (write.Start < end && write.End > start)
                            overlaps++;
                        if (write.Collected)
                            writeCollections++;
                    }
                }
                if (result.Truncated || result.Rows.Count != expected || !snapshot.PhysicalReadSnapshotComplete
                    || snapshot.AllocatedBytes < 0)
                    throw new InvalidDataException($"{name} 返回行数或计量不完整。");
                ulong digest = Digest(result, token);
                reference ??= digest;
                if (digest != reference)
                    throw new InvalidDataException($"{name} 结果发生变化。");
                if (i >= 0)
                    samples.Add(new(Stopwatch.GetElapsedTime(start, end).TotalMilliseconds, snapshot.AllocatedBytes,
                        snapshot.CandidateRows, snapshot.PhysicalReads, snapshot.PhysicalReadBytes));
            }
            double[] times = samples.Select(s => s.Ms).Order().ToArray();
            Console.WriteLine(FormattableString.Invariant(
                $"{name} digest={reference:X16} p50Ms={Percentile(times, 0.50):F4} p95Ms={Percentile(times, 0.95):F4} allocB={samples.Average(s => s.Bytes):F0} candidates={samples.Sum(s => s.Candidates)} reads={samples.Sum(s => s.Reads)} readB={samples.Sum(s => s.ReadBytes)}"));
            if (writes.Count != 0)
            {
                double[] durations = writes.Select(w => w.Ms).Order().ToArray();
                double p95 = Percentile(durations, 0.95);
                Console.WriteLine(FormattableString.Invariant(
                    $"{name}-write batch={Batch} overlap={overlaps}/{rounds} gc={writeCollections} p50Ms={Percentile(durations, 0.50):F4} p95Ms={p95:F4}"));
                double P95(Func<WriteSample, double> value) => Percentile(writes.Select(value).Order().ToArray(), 0.95);
                leases.Sort();
                Console.WriteLine(FormattableString.Invariant(
                    $"{name}-timing leaseP50Ms={Percentile(leases, 0.50):F4} leaseP95Ms={Percentile(leases, 0.95):F4} entryP95Ms={P95(w => w.EntryMs):F4} publicationP95Ms={P95(w => w.PublicationMs):F4} pauseP95Ms={P95(w => w.PauseMs):F4}"));
                foreach (var w in writes.OrderByDescending(w => w.Ms).Take(3))
                    Console.WriteLine(FormattableString.Invariant(
                        $"{name}-tail writeMs={w.Ms:F4} entryMs={w.EntryMs:F4} publicationMs={w.PublicationMs:F4} pauseMs={w.PauseMs:F4}"));
            }
        }
        var check = (SelectExecutionResult)SqlExecutor.Execute(db, "SELECT count(usage) FROM cpu")!;
        if (Convert.ToInt64(check.Rows.Single().Single(), CultureInfo.InvariantCulture) != count + 2 * rounds * Batch)
            throw new InvalidDataException("写后读回点数不匹配。");
    }

    private static double Percentile(IReadOnlyList<double> sorted, double fraction)
        => sorted[(int)Math.Ceiling(fraction * sorted.Count) - 1];

    // 固定列型的数值结果，逐行比较摘要。计算在查询计时范围之外。
    internal static ulong Digest(SelectExecutionResult result, CancellationToken token)
    {
        ulong hash = 14695981039346656037UL;
        foreach (var row in result.Rows)
        {
            token.ThrowIfCancellationRequested();
            foreach (var cell in row)
            {
                ulong bits = cell switch
                {
                    null => ulong.MaxValue,
                    long integer => unchecked((ulong)integer),
                    double number => BitConverter.DoubleToUInt64Bits(number),
                    _ => throw new InvalidDataException("未预期的结果类型。"),
                };
                hash = unchecked((hash ^ bits) * 1099511628211UL);
            }
        }
        return hash;
    }
}
