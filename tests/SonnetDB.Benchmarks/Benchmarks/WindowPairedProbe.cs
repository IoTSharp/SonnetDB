using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using SonnetDB.Diagnostics;
using SonnetDB.Engine;
using SonnetDB.Model;
using SonnetDB.Sql.Execution;

namespace SonnetDB.Benchmarks.Benchmarks;

/// <summary>同一进程、同一数据库的配对比较。同步读写起点，保留未重叠的轮次。</summary>
internal sealed class WindowPairedProbe(bool reverse, bool irregular, bool control, bool paced, bool trace)
{
    internal bool Irregular => irregular;
    private readonly record struct Write(long Start, long End, double PauseMs, long Bytes,
        TimeSeriesOperationTiming? Timing, ulong Cycles, double IntervalMs);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentThread();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int QueryThreadCycleTime(nint thread, out ulong cycles);

    private static ulong ReadCycles()
        => OperatingSystem.IsWindows() && QueryThreadCycleTime(GetCurrentThread(), out ulong cycles) != 0 ? cycles : 0;
    private readonly record struct Sample(bool Stream, long Start, long End, long Bytes, Write Write);

    internal void Run(Tsdb db, string sql, Func<int, Point> create, int count, int rounds, int batch, CancellationToken token)
    {
        if (rounds is not (4 or 192) || batch != 64)
            throw new ArgumentOutOfRangeException(nameof(rounds));

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var gate = new Barrier(2);
        int warmups = rounds == 4 ? 8 : 32;
        int n = warmups + 2 * rounds;
        var writes = new Write[n];
        var samples = new Sample[rounds * 2];
        var input = new Point[n * batch];
        for (int i = 0; i < input.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            input[i] = create(count + i);
        }

        void Sync()
        {
            if (!gate.SignalAndWait(TimeSpan.FromSeconds(10), stop.Token))
                throw new TimeoutException("等待另一侧就绪超时。");
        }

        void WriteAll()
        {
            try
            {
                for (int i = 0; i < n; i++)
                {
                    var data = input.AsSpan(i * batch, batch);
                    using var timing = trace ? new TimeSeriesOperationTiming() : null;
                    Sync();
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    TimeSpan pause = GC.GetTotalPauseDuration();
                    ulong before = trace ? ReadCycles() : 0;
                    long start = Stopwatch.GetTimestamp();
                    int written = db.WriteMany(data, stop.Token);
                    long end = Stopwatch.GetTimestamp();
                    ulong after = trace ? ReadCycles() : 0;
                    writes[i] = new(start, end, (GC.GetTotalPauseDuration() - pause).TotalMilliseconds,
                        GC.GetAllocatedBytesForCurrentThread() - bytes, timing,
                        before != 0 && after >= before ? after - before : 0,
                        i == 0 ? 0 : Stopwatch.GetElapsedTime(writes[i - 1].Start, start).TotalMilliseconds);
                    if (written != batch)
                        throw new InvalidDataException("写入点数不符。");
                    Sync();
                }
            }
            catch
            {
                stop.Cancel();
                throw;
            }
        }

        ulong? reference = null;
        long lastStart = 0;
        (long Count, long Reads, long ReadBytes)? cost = null;
        var writer = Task.Factory.StartNew(WriteAll, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            for (int i = 0; i < n; i++)
            {
                bool stream = ("ABBABAAB"[i % 8] == 'B') != reverse;
                var metrics = new SqlExecutionMetrics();
                var options = new SqlExecutionOptions
                {
                    EnableSingleFieldWindowStreaming = stream && !control,
                    CancellationToken = stop.Token,
                    Metrics = metrics,
                };
                if (paced && lastStart != 0)
                {
                    var delay = TimeSpan.FromMilliseconds(20) - Stopwatch.GetElapsedTime(lastStart);
                    if (delay > TimeSpan.Zero && stop.Token.WaitHandle.WaitOne(delay))
                        stop.Token.ThrowIfCancellationRequested();
                }
                Sync();
                long start = Stopwatch.GetTimestamp();
                lastStart = start;
                var result = (SelectExecutionResult)SqlExecutor.Execute(db, null, sql, null, null, options)!;
                long end = Stopwatch.GetTimestamp();
                var snapshot = metrics.Complete();
                Sync();
                ulong digest = WindowWorkloadProbe.Digest(result, token);
                reference ??= digest;
                var actual = (snapshot.CandidateRows, snapshot.PhysicalReads, snapshot.PhysicalReadBytes);
                // 首次访问可填充解码缓存。预热仍逐次验证摘要和候选点数。
                if (i == warmups)
                    cost = actual;
                if (digest != reference || result.Truncated || result.Rows.Count != count || !snapshot.PhysicalReadSnapshotComplete
                    || (cost.HasValue && actual != cost.Value) || snapshot.CandidateRows != count || snapshot.AllocatedBytes < 0)
                    throw new InvalidDataException($"第 {i} 轮结果、候选点或读取量不一致。{digest:X16} {actual} / {cost}");
                if (i >= warmups)
                    samples[i - warmups] = new(stream, start, end, snapshot.AllocatedBytes, writes[i]);
                if ((i + 1) % 128 == 0)
                    Console.WriteLine($"paired-progress completed={i + 1}/{n}");
            }
        }
        finally
        {
            bool interrupted = samples[^1].End == 0;
            if (interrupted)
                stop.Cancel();
            try
            {
                writer.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (interrupted && stop.IsCancellationRequested)
            {
                // 写侧因读侧失败退出。保留原始读侧异常。
            }
        }

        var check = (SelectExecutionResult)SqlExecutor.Execute(db, "SELECT count(usage) FROM cpu")!;
        if (Convert.ToInt64(check.Rows.Single().Single(), CultureInfo.InvariantCulture) != count + n * batch)
            throw new InvalidDataException("配对写入读回不完整。");
        Console.WriteLine($"paired-check digest={reference:X16} points={count + n * batch} warmups={warmups} reads={cost?.Reads} readB={cost?.ReadBytes}");
        foreach (bool stream in new[] { false, true })
        {
            var group = samples.Where(s => s.Stream == stream).ToArray();
            int overlap = group.Count(s => s.Start < s.Write.End && s.End > s.Write.Start);
            static double Ms(long start, long end) => Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
            double P95(Func<Sample, double> select) => group.Select(select).Order().ElementAt((int)Math.Ceiling(rounds * 0.95) - 1);
            Console.WriteLine(FormattableString.Invariant(
                $"paired side={(stream ? 'B' : 'A')} stream={stream && !control} overlap={overlap}/{rounds} readP95Ms={P95(s => Ms(s.Start, s.End)):F4} writeP95Ms={P95(s => Ms(s.Write.Start, s.Write.End)):F4} skewP95Ms={P95(s => Math.Abs(Ms(s.Start, s.Write.Start))):F4} pauseP95Ms={P95(s => s.Write.PauseMs):F4} readB={group.Average(s => s.Bytes):F0} writeB={group.Average(s => s.Write.Bytes):F0}"));
            var ordered = group.OrderBy(s => s.Write.End - s.Write.Start).ToArray();
            string side = stream ? "B" : "A";
            double Quantile(double fraction)
            {
                var w = ordered[(int)Math.Ceiling(rounds * fraction) - 1].Write;
                return Ms(w.Start, w.End);
            }
            Console.WriteLine(FormattableString.Invariant(
                $"distribution side={side} writeP50Ms={Quantile(0.50):F4} writeP99Ms={Quantile(0.99):F4} intervalMs={group.Average(s => s.Write.IntervalMs):F4} pauseCount={group.Count(s => s.Write.PauseMs > 0)}"));
            if (!trace)
                continue;
            Console.WriteLine(FormattableString.Invariant(
                $"profile side={side} cycles={group.Average(s => (double)s.Write.Cycles):F0} preLockP95Ms={P95(s => Ms(0, s.Write.Timing!.PreflightEntryTicks)):F4} pubLockP95Ms={P95(s => Ms(0, s.Write.Timing!.PublicationEntryTicks)):F4} flushP95Ms={P95(s => Ms(0, s.Write.Timing!.WalFlushTicks)):F4} rolls={group.Sum(s => s.Write.Timing!.Rolls)}"));
            foreach (var sample in ordered.Skip((int)Math.Ceiling(rounds * 0.95) - 1))
            {
                var w = sample.Write;
                var t = w.Timing!;
                Console.WriteLine(FormattableString.Invariant(
                    $"tail side={side} write={Ms(w.Start, w.End):F4} interval={w.IntervalMs:F4} cycles={w.Cycles} pause={w.PauseMs:F4} entry={Ms(0, t.WriteEntryTicks):F4} capture={Ms(0, t.CaptureTicks):F4} schema={Ms(0, t.SchemaTicks):F4} catalog={Ms(0, t.CatalogTicks):F4} pre={Ms(0, t.PreflightTicks):F4} preLock={Ms(0, t.PreflightEntryTicks):F4} wal={Ms(0, t.WalAppendTicks):F4} publish={Ms(0, t.PublishTicks):F4} pubLock={Ms(0, t.PublicationEntryTicks):F4} flush={Ms(0, t.WalFlushTicks):F4} wait={Ms(0, t.WalWaitTicks):F4} pressure={Ms(0, t.BackpressureTicks):F4}"));
            }
        }
    }
}
