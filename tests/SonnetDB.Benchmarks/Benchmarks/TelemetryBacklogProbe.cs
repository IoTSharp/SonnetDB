using System.Diagnostics;
using System.Runtime.InteropServices;
using SonnetDB.Data;
using SonnetDB.Data.Mq;
using SonnetMQ;

namespace SonnetDB.Benchmarks.Benchmarks;

/// <summary>合成历史队列。只在本进程的临时库执行拉取、按设备写入和累计确认。</summary>
internal static class TelemetryBacklogProbe
{
    private const string Prefix = "sndb-telemetry-";
    private const string Topic = "events";
    private const string Group = "lanes";
    private const int PayloadBytes = 768;

    internal static async Task RunAsync(string[] args)
    {
        bool grouped = args is [_, _, _, "--by-device", ..];
        int devices = 16;
        if (args.Length != (grouped ? 4 : 3) &&
            (args.Length != (grouped ? 5 : 4) || !int.TryParse(args[^1], out devices) || devices is < 1 or > 640)
            || !int.TryParse(args[1], out int rounds) || rounds is < 1 or > 96
            || !int.TryParse(args[2], out int batch) || batch is < 1 or > 640)
            throw new ArgumentException("--telemetry-backlog <rounds 1..96> <batch 1..640> [--by-device] [devices 1..640]");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        ConsoleCancelEventHandler cancel = (_, signal) => { signal.Cancel = true; deadline.Cancel(); };
        string parent = Path.GetFullPath(Path.GetTempPath());
        string id = Guid.NewGuid().ToString("N");
        string root = Path.Combine(parent, Prefix + id);
        string owner = Path.Combine(root, ".owner");
        if (Path.Exists(root))
            throw new IOException("探针目录已存在。");
        Directory.CreateDirectory(root);
        Console.CancelKeyPress += cancel;
        try
        {
            File.WriteAllText(owner, id);
            Console.WriteLine($"telemetry utc={DateTimeOffset.UtcNow:O} pid={Environment.ProcessId} machine={Environment.MachineName} runtime={RuntimeInformation.FrameworkDescription} core={typeof(SonnetMqStore).Module.ModuleVersionId} data={typeof(SndbConnection).Module.ModuleVersionId} root={root}");
            Console.WriteLine($"byDevice={grouped} rounds={rounds} batch={batch} devices={devices}");
            await new TelemetrySqlProbe(devices).RunAsync(root, rounds, batch, grouped, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
            if (!GraphEvidenceOwnedDirectoryCleanup.TryValidateRoot(root, parent, Prefix, out bool exists, out string reason)
                || !exists || File.ReadAllText(owner) != id
                || !GraphEvidenceOwnedDirectoryCleanup.TryDelete(root, parent, Prefix, out reason))
                throw new IOException($"探针目录归属或清理失败 {root} {reason}");
            Console.WriteLine("cleanup=PASS");
        }
    }

    internal static async Task MeasureMqAsync(SonnetMqStore store, string connectionString, TelemetrySqlProbe probe, SndbConnection sql,
        int rounds, int batch, bool grouped, CancellationToken token)
    {
        using var client = new SndbMqClient(connectionString);
        string scoped = client.Database + "." + Topic;
        int rows = rounds * batch;
        // 满批始终落在 64 MiB 热尾和 10 万去重窗口之前。极小试跑只核对合同。
        int seeds = rows + (batch == 640 ? 100_000 : 1);
        var data = new byte[PayloadBytes];
        for (int start = 0; start < seeds; start += 640)
        {
            token.ThrowIfCancellationRequested();
            var entries = new SonnetMqPublishEntry[Math.Min(640, seeds - start)];
            for (int i = 0; i < entries.Length; i++)
                entries[i] = new(data, new Dictionary<string, string> { ["message-id"] = $"event-{start + i}" });
            if (store.PublishMany(scoped, entries)[^1] != start + entries.Length - 1)
                throw new InvalidDataException("预置消息位点不连续。");
            if (start % 32000 == 0)
                Console.WriteLine($"seed={start + entries.Length}/{seeds}");
        }

        if (await client.EnsureConsumerGroupAsync(Topic, Group, token) != 0
            || (await client.PullAsync(Topic, Group, batch, token)).Count != batch)
            throw new InvalidDataException("首次拉取未从零开始。");

        var totals = new double[rounds];
        double pulls = 0, writes = 0, acks = 0;
        long allocated = GC.GetTotalAllocatedBytes(true);
        for (int round = 0; round < rounds; round++)
        {
            token.ThrowIfCancellationRequested();
            int first = round * batch;
            long begin = Stopwatch.GetTimestamp();
            var messages = await client.PullAsync(Topic, Group, batch, token);
            if (messages.Count != batch)
                throw new InvalidDataException("拉取数量不符。");
            for (int i = 0; i < batch; i++)
            {
                var message = messages[i];
                if (message.Offset != first + i || message.Headers["message-id"] != $"event-{first + i}"
                    || !message.Payload.AsSpan().SequenceEqual(data))
                    throw new InvalidDataException("消息位点、标识或正文不符。");
            }
            long pulled = Stopwatch.GetTimestamp();
            await probe.WriteAsync(sql, first, batch, grouped, token);
            long written = Stopwatch.GetTimestamp();
            if (await client.AckAsync(Topic, Group, messages[^1].Offset, token) != first + batch)
                throw new InvalidDataException("下一条消费位点不符。");
            long end = Stopwatch.GetTimestamp();
            double pull = Stopwatch.GetElapsedTime(begin, pulled).TotalMilliseconds;
            double write = Stopwatch.GetElapsedTime(pulled, written).TotalMilliseconds;
            double ack = Stopwatch.GetElapsedTime(written, end).TotalMilliseconds;
            pulls += pull;
            writes += write;
            acks += ack;
            totals[round] = pull + write + ack;
            Console.WriteLine($"round={round + 1}/{rounds} batch={batch} pull={pull:F3} sql={write:F3} ack={ack:F3} ms={totals[round]:F3}");
        }
        allocated = GC.GetTotalAllocatedBytes(true) - allocated;
        if (store.GetStats(scoped).ConsumerOffsets[Group] != rows)
            throw new InvalidDataException("最终位点不符。");
        Array.Sort(totals);
        Console.WriteLine($"rows={rows} pullMs={pulls / rounds:F3} sqlMs={writes / rounds:F3} ackMs={acks / rounds:F3} p95Ms={totals[(int)Math.Ceiling(rounds * .95) - 1]:F3} rowsPerSec={rows * 1000 / totals.Sum():F1} allocatedPerBatch={allocated / rounds}");
    }
}
