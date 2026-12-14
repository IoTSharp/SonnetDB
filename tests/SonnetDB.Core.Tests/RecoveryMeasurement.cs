using System.Diagnostics;
using Xunit.Abstractions;

namespace SonnetDB.Core.Tests;

/// <summary>只在 G1 明确要求计量时读取当前用例的独占目录，计时从目录快照完成后开始。</summary>
internal sealed class RecoveryMeasurement
{
    private readonly long _walBytes;
    private readonly long _temporaryBytes;
    private readonly long _start;

    private RecoveryMeasurement(string root)
    {
        long scanStart = Stopwatch.GetTimestamp();
        var pending = new Stack<(DirectoryInfo Directory, int Depth)>();
        pending.Push((new DirectoryInfo(root), 0));
        int entries = 0;
        while (pending.TryPop(out var next))
        {
            if (next.Depth > 16 || next.Directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Unexpected recovery fixture directory.");

            foreach (FileSystemInfo entry in next.Directory.EnumerateFileSystemInfos())
            {
                if (++entries > 4096 || Stopwatch.GetElapsedTime(scanStart) > TimeSpan.FromSeconds(5))
                    throw new InvalidDataException("Recovery fixture inventory exceeded its budget.");
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Unexpected link in recovery fixture.");
                if (entry is DirectoryInfo subdirectory)
                {
                    pending.Push((subdirectory, next.Depth + 1));
                    continue;
                }

                var file = (FileInfo)entry;
                if (file.Extension.Equals(".SDBWAL", StringComparison.OrdinalIgnoreCase)
                    || file.Extension.Equals(".SDBKVWAL", StringComparison.OrdinalIgnoreCase))
                    _walBytes = checked(_walBytes + file.Length);
                if (file.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase))
                    _temporaryBytes = checked(_temporaryBytes + file.Length);
            }
        }
        _start = Stopwatch.GetTimestamp();
    }

    internal static RecoveryMeasurement? Begin(string root) =>
        Environment.GetEnvironmentVariable("SONNETDB_G1_MEASURE") == "1" ? new(root) : null;

    internal void Report(ITestOutputHelper output)
    {
        long ticks = Stopwatch.GetElapsedTime(_start).Ticks;
        using var process = Process.GetCurrentProcess();
        // 由 TRX 的测试身份关联模型，进程高水位在整批只取最大值。
        output.WriteLine(FormattableString.Invariant(
            $"G1-METRICS-v1 {ticks} {_walBytes} {_temporaryBytes} {process.PeakWorkingSet64}"));
    }
}
