using System.Diagnostics;
using System.Globalization;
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

    internal static async Task RunAsync(string[] args)
    {
        bool smoke = args.Contains("--smoke");
        bool uncached = args.Contains("--no-block-cache");
        bool streaming = args.Contains("--stream");
        if (args.Length > 4 || args.Distinct().Count() != args.Length
            || args.Skip(1).Any(a => a is not ("--smoke" or "--no-block-cache" or "--stream")))
            throw new ArgumentException("用法 --window-workload [--smoke] [--no-block-cache] [--stream]");
        int count = smoke ? 16 : 8192;
        int rounds = smoke ? 1 : 48;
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
            Console.WriteLine($"decodeCache={!uncached} streaming={streaming}");
            Console.WriteLine($"window-v2 utc={DateTimeOffset.UtcNow:O} pid={Environment.ProcessId} machine={Environment.MachineName} runtime={Environment.Version} cpu={Environment.ProcessorCount} core={typeof(Tsdb).Module.ModuleVersionId} points={count} rounds={rounds} root={root}");
            using var db = Tsdb.Open(new TsdbOptions
            {
                RootDirectory = root,
                BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
                Compaction = new CompactionPolicy { Enabled = false },
                SegmentReaderOptions = uncached
                    ? new SegmentReaderOptions { DecodeBlockCacheMaxBytes = 0 }
                    : SegmentReaderOptions.Default,
            });
            await MeasureAsync(db, count, rounds, streaming, timeout.Token);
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

    private static async Task MeasureAsync(Tsdb db, int count, int rounds, bool streaming, CancellationToken token)
    {
        var tags = new Dictionary<string, string> { ["host"] = "device" };
        SqlExecutor.Execute(db, "CREATE MEASUREMENT cpu (host TAG, usage FIELD FLOAT, extra FIELD FLOAT)");
        Point Create(int i)
        {
            var fields = new Dictionary<string, FieldValue> { ["usage"] = FieldValue.FromDouble(i % 101) };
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
            var writes = new List<double>(rounds);
            int overlaps = 0;
            int writeCollections = 0;
            long lastStart = 0;
            ulong? reference = null;
            int warmups = rounds == 1 ? 1 : 6;
            for (int i = -warmups; i < rounds; i++)
            {
                token.ThrowIfCancellationRequested();
                Task<(long Start, long End, bool Collected)>? writer = null;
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
                        int collections = GC.CollectionCount(0);
                        long first = Stopwatch.GetTimestamp();
                        if (db.WriteMany(batch) != Batch)
                            throw new InvalidDataException("并发写入不完整。");
                        return (first, Stopwatch.GetTimestamp(), GC.CollectionCount(0) != collections);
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
                    result = (SelectExecutionResult)SqlExecutor.Execute(db, null, sql, null, null, options)!;
                    end = Stopwatch.GetTimestamp();
                    snapshot = metrics.Complete();
                }
                finally
                {
                    if (writer is not null)
                    {
                        var write = await writer;
                        writes.Add(Stopwatch.GetElapsedTime(write.Start, write.End).TotalMilliseconds);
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
                writes.Sort();
                Console.WriteLine(FormattableString.Invariant(
                    $"{name}-write batch={Batch} overlap={overlaps}/{rounds} gc={writeCollections} p50Ms={Percentile(writes, 0.50):F4} p95Ms={Percentile(writes, 0.95):F4}"));
            }
        }
        var check = (SelectExecutionResult)SqlExecutor.Execute(db, "SELECT count(usage) FROM cpu")!;
        if (Convert.ToInt64(check.Rows.Single().Single(), CultureInfo.InvariantCulture) != count + 2 * rounds * Batch)
            throw new InvalidDataException("写后读回点数不匹配。");
    }

    private static double Percentile(IReadOnlyList<double> sorted, double fraction)
        => sorted[(int)Math.Ceiling(fraction * sorted.Count) - 1];

    // 固定列型的数值结果，逐行比较摘要。计算在查询计时范围之外。
    private static ulong Digest(SelectExecutionResult result, CancellationToken token)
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
