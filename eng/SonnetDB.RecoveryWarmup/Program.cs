using System.Diagnostics;
using SonnetDB.Storage.Segments;
using SonnetMQ;

string? cache = Environment.GetEnvironmentVariable("SONNETDB_RECOVERY_CACHE_ROOT");
if (args.Length != 3 || args[0] is not ("segments" or "mq")
    || !int.TryParse(args[2], out int seconds) || seconds is < 1 or > 14400
    || !Path.IsPathFullyQualified(args[1]) || !Directory.Exists(args[1])
    || string.IsNullOrWhiteSpace(cache) || !Path.IsPathFullyQualified(cache))
{
    Console.Error.WriteLine("请设置 SONNETDB_RECOVERY_CACHE_ROOT，传入 segments|mq 现存源绝对目录 超时秒数(1..14400)。");
    return 2;
}

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; deadline.Cancel(); };
var timer = Stopwatch.StartNew();
long last = 0;
int processed = 0, ready = 0;
void Report(int count, int available)
{
    processed = count;
    ready = available;
    if (count == 1 || count % 128 == 0 || timer.ElapsedMilliseconds - last >= 15000)
    {
        last = timer.ElapsedMilliseconds;
        Console.WriteLine($"mode={args[0]} processed={processed} available={ready} elapsed_ms={last}");
    }
}

try
{
    Console.WriteLine($"mode={args[0]} pid={Environment.ProcessId} start_utc={DateTimeOffset.UtcNow:O} deadline_s={seconds}");
    int count = args[0] == "segments"
        ? SegmentReader.WarmRecoveryCache(args[1], deadline.Token, Report)
        : SonnetMqStore.WarmRecoveryCache(new SonnetMqOptions { Path = args[1], RecoveryCacheRoot = cache }, deadline.Token, Report);
    Console.WriteLine($"mode={args[0]} completed=true processed={processed} available={count} elapsed_ms={timer.ElapsedMilliseconds}");
    return count == processed ? 0 : 3;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine($"mode={args[0]} cancelled=true processed={processed} available={ready} elapsed_ms={timer.ElapsedMilliseconds}");
    return 124;
}
catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or FormatException)
{
    Console.Error.WriteLine($"mode={args[0]} error={e.GetType().Name} processed={processed} available={ready} elapsed_ms={timer.ElapsedMilliseconds}");
    return 1;
}
