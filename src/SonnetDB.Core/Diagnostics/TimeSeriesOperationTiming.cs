using System.Diagnostics;

namespace SonnetDB.Diagnostics;

/// <summary>仅供同步探针使用。计时范围不能跨 await，后台线程和并行分区不共享样本。</summary>
internal sealed class TimeSeriesOperationTiming : IDisposable
{
    [ThreadStatic]
    private static TimeSeriesOperationTiming? _current;

    private readonly TimeSeriesOperationTiming? _previous;

    internal TimeSeriesOperationTiming()
    {
        _previous = _current;
        _current = this;
    }

    internal static TimeSeriesOperationTiming? Current => _current;
    internal long WriteEntryTicks;
    internal long CaptureTicks;
    internal long SchemaTicks;
    internal long CatalogTicks;
    internal long PreflightTicks;
    internal long PreflightEntryTicks;
    internal long WalAppendTicks;
    internal long PublishTicks;
    internal long WalFlushTicks;
    internal long WalWaitTicks;
    internal long BackpressureTicks;
    internal int Rolls;
    internal long PublicationEntryTicks;
    internal long LeaseTicks;
    internal int LeaseCount;

    internal static long Start(TimeSeriesOperationTiming? timing)
        => timing is null ? 0 : Stopwatch.GetTimestamp();

    internal void Mark(ref long total, ref long start)
    {
        long now = Stopwatch.GetTimestamp();
        total += now - start;
        start = now;
    }

    internal readonly struct PointLeaseScope(TimeSeriesOperationTiming? timing) : IDisposable
    {
        private readonly long _start = Start(timing);

        public void Dispose()
        {
            if (timing is null)
                return;
            timing.LeaseTicks += Stopwatch.GetTimestamp() - _start;
            timing.LeaseCount++;
        }
    }

    public void Dispose() => _current = _previous;
}
