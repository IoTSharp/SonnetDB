using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using SonnetDB.Diagnostics;
using SonnetDB.Engine;
using SonnetDB.Engine.Compaction;
using SonnetDB.Memory;
using SonnetDB.Model;
using SonnetDB.Sql.Execution;
using SonnetDB.Storage.Segments;

namespace SonnetDB.Benchmarks.Benchmarks;

/// <summary>两个独立窗口读者、一个连续写者和可选后台维护。每次调用独占一个基准进程。</summary>
internal static class WindowConcurrentProbe
{
    private const string Prefix = "sndb-window-concurrent-";
    private const int Series = 4;

    private readonly record struct Interval(long Start, long End)
    {
        internal double Ms => Stopwatch.GetElapsedTime(Start, End).TotalMilliseconds;
        internal bool Overlaps(Interval other) => Start < other.End && End > other.Start;
    }

    private readonly record struct Read(Interval Time, SqlExecutionMetricsSnapshot Metrics, ulong Digest);

    internal static async Task RunAsync(string[] args)
    {
        WindowWorkloadProbe.ConfigureBenchmarkAffinity();
        if (args.Length is < 1 or > 7 || args[0] != "--window-concurrent" || args.Distinct().Count() != args.Length
            || args.Skip(1).Any(a => a is not ("--smoke" or "--stream" or "--no-block-cache" or "--maintenance" or "--arrival" or "--trace-write")))
            throw new ArgumentException("用法 --window-concurrent [--smoke] [--stream] [--no-block-cache] [--maintenance] [--arrival] [--trace-write]");

        bool smoke = args.Contains("--smoke");
        bool stream = args.Contains("--stream");
        bool maintenance = args.Contains("--maintenance");
        bool uncached = args.Contains("--no-block-cache");
        int count = smoke ? 16 : 4096;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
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
            Console.WriteLine($"window-concurrent-v1 utc={DateTimeOffset.UtcNow:O} pid={Environment.ProcessId} machine={Environment.MachineName} runtime={Environment.Version} cpu={Environment.ProcessorCount} core={typeof(Tsdb).Module.ModuleVersionId} root={root}");
            Console.WriteLine($"decodeCache={!uncached} streaming={stream} maintenance={maintenance} points={count} series={Series} readers=2");
            using var db = Tsdb.Open(new TsdbOptions
            {
                RootDirectory = root,
                FlushPolicy = new MemTableFlushPolicy { MaxPoints = count / 2 + (smoke ? 8 : 128) },
                BackgroundFlush = new BackgroundFlushOptions { Enabled = maintenance, PollInterval = TimeSpan.FromMilliseconds(10) },
                Compaction = new CompactionPolicy { Enabled = maintenance, PollInterval = TimeSpan.FromMilliseconds(10), MinTierSize = 2 },
                SegmentReaderOptions = uncached
                    ? new SegmentReaderOptions { DecodeBlockCacheMaxBytes = 0 }
                    : SegmentReaderOptions.Default,
            });
            await MeasureAsync(db, count, smoke, stream, maintenance, args.Contains("--arrival"), args.Contains("--trace-write"), timeout.Token);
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

    private static async Task MeasureAsync(Tsdb db, int count, bool smoke, bool stream, bool maintenance,
        bool arrival, bool trace, CancellationToken token)
    {
        int batch = smoke ? 8 : 32;
        var writes = new Interval[smoke ? 2 : 256];
        var deadlines = new long[writes.Length];
        var profiles = new (TimeSeriesOperationTiming? Timing, double Pause)[writes.Length];
        var first = new Read[arrival ? writes.Length : smoke ? 2 : 48];
        var second = new Read[first.Length];
        SqlExecutor.Execute(db, "CREATE MEASUREMENT cpu (host TAG, usage FIELD FLOAT)");
        var tags = Enumerable.Range(0, Series).Select(i => new Dictionary<string, string> { ["host"] = $"device{i}" }).ToArray();
        Point Create(int i)
        {
            token.ThrowIfCancellationRequested();
            return Point.Create("cpu", i * 1000L, tags[i % Series],
                new Dictionary<string, FieldValue> { ["usage"] = FieldValue.FromDouble(i % 101) });
        }

        // 前半段手工刷盘，后半段未达到自动刷盘阈值。追加点严格位于查询时间上界之外。
        var points = Enumerable.Range(0, count + writes.Length * batch).Select(Create).ToArray();
        if (db.WriteMany(points.AsSpan(0, count / 2), token) != count / 2 || db.FlushNow() is null
            || db.WriteMany(points.AsSpan(count / 2, count / 2), token) != count / 2)
            throw new InvalidDataException("初始化不完整。");
        string sql = FormattableString.Invariant($"SELECT time, usage, moving_average(usage, 8), difference(usage), rate(usage) FROM cpu WHERE time < {count * 1000L} ORDER BY time");

        Read Query(bool streaming)
        {
            var metrics = new SqlExecutionMetrics();
            var options = new SqlExecutionOptions
            {
                CancellationToken = token,
                Metrics = metrics,
                EnableSingleFieldWindowStreaming = streaming,
            };
            long start = Stopwatch.GetTimestamp();
            var result = (SelectExecutionResult)SqlExecutor.Execute(db, null, sql, null, null, options)!;
            var elapsed = new Interval(start, Stopwatch.GetTimestamp());
            var snapshot = metrics.Complete();
            if (result.Truncated || result.Rows.Count != count || !snapshot.PhysicalReadSnapshotComplete || snapshot.AllocatedBytes < 0)
                throw new InvalidDataException("窗口读取行数或计量不完整。");
            return new Read(elapsed, snapshot, WindowWorkloadProbe.Digest(result, token));
        }

        ulong reference = Query(false).Digest;
        long origin = 0;
        long AwaitArrival(int index)
        {
            long target = origin + index * Stopwatch.Frequency / 250;
            for (int wait = 0; wait < 8 && Stopwatch.GetTimestamp() < target; wait++)
            {
                double remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), target).TotalMilliseconds;
                if (token.WaitHandle.WaitOne(Math.Max(1, (int)Math.Ceiling(remaining))))
                    token.ThrowIfCancellationRequested();
            }
            if (Stopwatch.GetTimestamp() < target)
                throw new TimeoutException("尚未到达计划时刻。");
            return target;
        }

        void ReadAll(Read[] samples)
        {
            for (int i = 0; i < samples.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                if (arrival && origin != 0)
                    AwaitArrival(i);
                samples[i] = Query(stream);
                if (samples[i].Digest != reference)
                    throw new InvalidDataException($"窗口结果与默认路径不符，轮次 {i}。");
            }
        }

        ReadAll(new Read[smoke ? 1 : 4]);
        void WriteAll()
        {
            for (int i = 0; i < writes.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var slice = points.AsSpan(count + i * batch, batch);
                // 从同一起点计算到达时刻，慢写积压照实计入。写者不等待读者完成。
                if (arrival)
                    deadlines[i] = AwaitArrival(i);
                using var timing = trace ? new TimeSeriesOperationTiming() : null;
                TimeSpan pause = trace ? GC.GetTotalPauseDuration() : default;
                long start = Stopwatch.GetTimestamp();
                int written = db.WriteMany(slice, token);
                writes[i] = new Interval(start, Stopwatch.GetTimestamp());
                if (timing is not null)
                    profiles[i] = (timing, (GC.GetTotalPauseDuration() - pause).TotalMilliseconds);
                if (written != batch)
                    throw new InvalidDataException($"并发写入不完整，批次 {i}。");
            }
        }

        // 在初始刷盘及预热之后订阅。只计成功发布的段和合并计划，错误单独记录。
        var events = new List<(long Tick, bool Flush, bool Ok)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument == SonnetDbMeter.FlushDuration || instrument == SonnetDbMeter.CompactionDuration)
                source.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((instrument, _, labels, _) =>
        {
            bool ok = labels.Length == 1 && labels[0].Equals(SonnetDbMeter.OutcomeOk);
            lock (events)
                events.Add((Stopwatch.GetTimestamp(), instrument == SonnetDbMeter.FlushDuration, ok));
        });
        listener.Start();
        Console.WriteLine($"concurrent-start readsPerWorker={first.Length} batches={writes.Length} batch={batch}");
        await RunTogetherAsync(() => ReadAll(first), () => ReadAll(second), WriteAll,
            () => origin = Stopwatch.GetTimestamp(), token);

        var reads = first.Concat(second).ToArray();
        Interval[] overlapping = writes.Where(w => reads.Any(r => w.Overlaps(r.Time))).ToArray();
        int both = writes.Count(w => first.Any(a => a.Time.Overlaps(w) && second.Any(b =>
            b.Time.Overlaps(w) && b.Time.Overlaps(a.Time))));
        var phase = new Interval(Math.Min(writes[0].Start, reads.Min(r => r.Time.Start)), Math.Max(writes[^1].End, reads.Max(r => r.Time.End)));
        Console.WriteLine(FormattableString.Invariant($"concurrent-read digest={reference:X16} {Summary(reads.Select(r => r.Time))} allocB={reads.Average(r => r.Metrics.AllocatedBytes):F0} candidates={reads.Sum(r => r.Metrics.CandidateRows)} reads={reads.Sum(r => r.Metrics.PhysicalReads)} readB={reads.Sum(r => r.Metrics.PhysicalReadBytes)}"));
        Console.WriteLine(FormattableString.Invariant($"concurrent-write {Summary(writes)} overlap={overlapping.Length}/{writes.Length} bothReaders={both} phaseMs={phase.Ms:F4}"));
        if (overlapping.Length > 0)
            Console.WriteLine($"overlap-write {Summary(overlapping)}");
        if (arrival)
        {
            Console.WriteLine($"arrival-read {Summary(reads.Select((r, i) => new Interval(deadlines[i % writes.Length], r.Time.End)))}");
            Console.WriteLine($"arrival-complete periodMs=4 {Summary(writes.Select((w, i) => new Interval(deadlines[i], w.End)))}");
            Console.WriteLine($"arrival-start {Summary(writes.Select((w, i) => new Interval(deadlines[i], w.Start)))}");
        }
        if (trace)
        {
            foreach (int i in Enumerable.Range(0, writes.Length).OrderByDescending(i => writes[i].Ms).Take(14))
            {
                token.ThrowIfCancellationRequested();
                var timing = profiles[i].Timing!;
                int completed;
                lock (events)
                    completed = events.Count(e => e.Tick >= writes[i].Start && e.Tick <= writes[i].End);
                static double Ms(long ticks) => Stopwatch.GetElapsedTime(0, ticks).TotalMilliseconds;
                Console.WriteLine(FormattableString.Invariant(
                    $"write-tail batch={i} write={writes[i].Ms:F4} pause={profiles[i].Pause:F4} entry={Ms(timing.WriteEntryTicks):F4} preLock={Ms(timing.PreflightEntryTicks):F4} pubLock={Ms(timing.PublicationEntryTicks):F4} wal={Ms(timing.WalAppendTicks):F4} flush={Ms(timing.WalFlushTicks):F4} pressure={Ms(timing.BackpressureTicks):F4} maintenanceCompletions={completed}"));
            }
        }

        // 极小试跑可能在第一次后台轮询前结束，另记收尾时观察到的完成数。
        for (int i = 0; maintenance && i < 80; i++)
        {
            lock (events)
            {
                if (events.Any(e => !e.Flush || !e.Ok))
                    break;
            }
            await Task.Delay(25, token);
        }

        for (int i = 0; i < Series; i++)
        {
            token.ThrowIfCancellationRequested();
            var result = (SelectExecutionResult)SqlExecutor.Execute(db, $"SELECT count(usage) FROM cpu WHERE host = 'device{i}'")!;
            if (result.Truncated || Convert.ToInt64(result.Rows.Single().Single(), CultureInfo.InvariantCulture) != points.Length / Series)
                throw new InvalidDataException($"写后读回序列 {i} 点数不匹配。");
        }
        lock (events)
        {
            int flushes = events.Count(e => e.Ok && e.Flush && e.Tick >= phase.Start && e.Tick < phase.End);
            int merges = events.Count(e => e.Ok && !e.Flush && e.Tick >= phase.Start && e.Tick < phase.End);
            int errors = events.Count(e => !e.Ok);
            int totalFlushes = events.Count(e => e.Ok && e.Flush);
            int totalMerges = events.Count(e => e.Ok && !e.Flush);
            Console.WriteLine($"maintenance phaseFlushes={flushes} phaseMerges={merges} observedFlushes={totalFlushes} observedMerges={totalMerges} errors={errors} readback={points.Length}");
            if (errors != 0 || (maintenance && (totalFlushes == 0 || totalMerges == 0))
                || (!maintenance && events.Count != 0))
                throw new InvalidDataException("后台维护结果与配置不符。");
        }
        if (!smoke && both == 0)
            throw new InvalidDataException("没有观察到同时覆盖两个读者的写入。");
    }

    private static async Task RunTogetherAsync(Action first, Action second, Action writer, Action setOrigin, CancellationToken token)
    {
        using var ready = new CountdownEvent(3);
        using var start = new ManualResetEventSlim(false);
        var workers = new List<Task>(3);
        try
        {
            foreach (var action in new[] { first, second, writer })
            {
                workers.Add(Task.Factory.StartNew(() =>
                {
                    ready.Signal();
                    start.Wait(token);
                    action();
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
            }
            ready.Wait(token);
            setOrigin();
        }
        finally
        {
            start.Set();
            await Task.WhenAll(workers);
        }
    }

    private static string Summary(IEnumerable<Interval> samples)
    {
        var times = samples.Select(t => t.Ms).Order().ToArray();
        double Percentile(double fraction) => times[(int)Math.Ceiling(fraction * times.Length) - 1];
        return FormattableString.Invariant($"n={times.Length} p50Ms={Percentile(0.5):F4} p95Ms={Percentile(0.95):F4}");
    }
}
