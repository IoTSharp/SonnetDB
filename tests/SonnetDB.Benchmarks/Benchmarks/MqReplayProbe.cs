using System.Diagnostics;
using System.Text;
using SonnetMQ;

namespace SonnetDB.Benchmarks.Benchmarks;

/// <summary>在进程独占临时目录中生成真实消息段，仅计量关闭后重开，不驱逐操作系统文件缓存。</summary>
internal static class MqReplayProbe
{
    private const string Topic = "probe.telemetry.events";
    private const string Group = "consumer";

    /// <summary>极小模式先验证恢复及清理。标准模式只运行一次预热和五次测量。</summary>
    internal static void Run(string[] args)
    {
        bool smoke = args is ["--mq-replay", "--smoke"];
        if (!smoke && args is not ["--mq-replay"])
            throw new ArgumentException("用法：--mq-replay [--smoke]");
        int batch = smoke ? 2 : 640;
        int rounds = smoke ? 1 : 800;
        int count = batch * rounds;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        var root = Directory.CreateTempSubdirectory("sonnetmq-replay-");
        Console.CancelKeyPress += cancel;
        try
        {
            var options = new SonnetMqOptions
            {
                Path = root.FullName,
                TrimAcknowledgedMessages = false,
                RetentionInterval = TimeSpan.Zero
            };
            var payload = Enumerable.Repeat((byte)0x5a, 256).ToArray();
            var entries = Enumerable.Repeat(new SonnetMqPublishEntry(payload), batch).ToArray();
            using (var writer = SonnetMqStore.Open(options))
            {
                for (int i = 1; i <= rounds; i++)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    if (writer.PublishMany(Topic, entries)[^1] != i * batch - 1
                        || writer.Ack(Topic, Group, i * batch / 2 - 1) != i * batch / 2)
                        throw new InvalidDataException("发布或确认位点错误。");
                    if (i % 200 == 0 || i == rounds)
                        Console.WriteLine($"prepared={i * batch}");
                }
            }

            var path = Path.Combine(root.FullName, Convert.ToHexString(Encoding.UTF8.GetBytes(Topic)));
            var segments = Directory.EnumerateFiles(path, "*.smqseg").Take(5).Select(p => new FileInfo(p)).ToArray();
            if (segments.Length != (smoke ? 1 : 3))
                throw new InvalidDataException("预置段数量错误。");
            Console.WriteLine($"messages={count} segments={segments.Length} bytes={segments.Sum(f => f.Length)}");
            var times = new double[smoke ? 1 : 5];
            for (int i = 0; i <= times.Length; i++)
            {
                stop.Token.ThrowIfCancellationRequested();
                var started = Stopwatch.GetTimestamp();
                using var store = SonnetMqStore.Open(options);
                double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var stats = store.GetStats(Topic);
                if (stats.NextOffset != count || stats.MessageCount != count || stats.ConsumerOffsets[Group] != count / 2
                    || store.Pull(Topic, Group, 1).Single().Offset != count / 2
                    || !store.Pull(Topic, count - 1, 1).Single().Payload.AsSpan().SequenceEqual(payload))
                    throw new InvalidDataException("重开后位点或消息体不一致。");
                if (i > 0)
                    times[i - 1] = elapsed;
                Console.WriteLine(FormattableString.Invariant($"round={i} openMs={elapsed:F2}"));
            }
            Array.Sort(times);
            Console.WriteLine(FormattableString.Invariant($"medianMs={times[times.Length / 2]:F2}"));
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
            root.Refresh();
            if (root.Exists && root.LinkTarget is null && root.Name.StartsWith("sonnetmq-replay-", StringComparison.Ordinal)
                && root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
                root.Delete(recursive: true);
        }
    }
}
