using SonnetDB.Exceptions;

namespace SonnetDB.Engine;

/// <summary>按 Unix 时间零点对齐的固定宽度候选窗口，边界裁剪到可表示的时间戳范围。</summary>
/// <param name="Index">时间戳除以窗口宽度后向下取整得到的窗口号。</param>
/// <param name="FromInclusive">窗口起点，包含该时间戳。</param>
/// <param name="ToInclusive">窗口终点，包含该时间戳。</param>
public readonly record struct TimePartitionWindow(long Index, long FromInclusive, long ToInclusive)
{
    internal static TimePartitionWindow Locate(long timestamp, long width)
    {
        long index = timestamp / width;
        long offset = timestamp % width;
        if (offset < 0)
        {
            // 负数整除向零截断。余数为负时，实际所在窗口要往前移一个。
            index--;
            offset += width;
        }

        // 避免 index * width 和下一窗口起点在 Int64 两端溢出。
        long remaining = width - 1 - offset;
        long from = timestamp < long.MinValue + offset ? long.MinValue : timestamp - offset;
        long to = timestamp > long.MaxValue - remaining ? long.MaxValue : timestamp + remaining;
        return new TimePartitionWindow(index, from, to);
    }
}

/// <summary>一个已发布段的时间范围和首末窗口。两个窗口之间可能存在没有数据的时间段。</summary>
/// <param name="SegmentId">已发布段编号。</param>
/// <param name="MinTimestamp">段索引中的最小时间戳，空段为 null。</param>
/// <param name="MaxTimestamp">段索引中的最大时间戳，空段为 null。</param>
/// <param name="FirstWindow">最早时间戳所属的窗口，空段为 null。</param>
/// <param name="LastWindow">最晚时间戳所属的窗口，空段为 null。</param>
public sealed record SegmentTimePartition(
    long SegmentId,
    long? MinTimestamp,
    long? MaxTimestamp,
    TimePartitionWindow? FirstWindow,
    TimePartitionWindow? LastWindow)
{
    /// <summary>段内没有数据块时为 true。</summary>
    public bool IsEmpty => FirstWindow is null;

    /// <summary>段内最早与最晚时间戳属于不同窗口时为 true。</summary>
    public bool SpansWindows => FirstWindow?.Index != LastWindow?.Index;
}

/// <summary>已发布时序段的只读分区预览，不会据此路由写入或迁移段。</summary>
/// <param name="WindowWidth">以当前时间戳单位表示的固定窗口宽度。</param>
/// <param name="Segments">同一读快照中的段，每段一项。</param>
/// <param name="PublishedMaxTimestamp">全部非空段的最大时间戳，没有非空段时为 null。</param>
/// <param name="CandidateTimestamp">调用方提供的候选时间戳，未提供时为 null。</param>
/// <param name="CandidateWindow">候选时间戳所属的窗口，未提供时为 null。</param>
public sealed record TimePartitionPreview(
    long WindowWidth,
    IReadOnlyList<SegmentTimePartition> Segments,
    long? PublishedMaxTimestamp,
    long? CandidateTimestamp,
    TimePartitionWindow? CandidateWindow)
{
    /// <summary>候选时间戳是否严格早于已发布段的全库最大时间戳。缺少任一时间戳时为 null。</summary>
    public bool? CandidatePrecedesPublishedMax =>
        CandidateTimestamp is long candidate && PublishedMaxTimestamp is long maximum ? candidate < maximum : null;
}

public sealed partial class Tsdb
{
    /// <summary>
    /// 读取一份已发布段快照，按调用方指定的固定窗口宽度预览各段和候选补录点的归属。
    /// 只检查段索引的时间范围，不展开中间窗口，不解码块或扣除墓碑覆盖的点。
    /// 活动内存表和正在刷盘但尚未发布的段不参与预览。此操作不会刷盘、改变保留策略或重写数据。
    /// </summary>
    /// <param name="windowWidth">正整数窗口宽度，单位与库时间戳一致，当前为毫秒。以 Unix 时间零点对齐。</param>
    /// <param name="candidateTimestamp">可选的候选点时间戳，允许早于已有数据。</param>
    /// <param name="maxSegments">最多读取的段数，范围 1～4096，默认 256。</param>
    /// <param name="cancellationToken">用于取消取得快照和逐段扫描，取消时不返回部分结果。</param>
    /// <returns>每个已发布段的首末窗口和候选点归属。空库也可计算候选窗口。</returns>
    /// <exception cref="ArgumentOutOfRangeException">窗口宽度或段数预算无效。</exception>
    /// <exception cref="InvalidOperationException">已发布段数超过预算。</exception>
    /// <exception cref="ObjectDisposedException">数据库正在关闭或已经关闭。</exception>
    /// <exception cref="OperationCanceledException">调用方取消预览。</exception>
    /// <exception cref="TimeoutException">预览超过五秒的协作式时间预算。</exception>
    public TimePartitionPreview PreviewTimePartitions(
        long windowWidth,
        long? candidateTimestamp = null,
        int maxSegments = 256,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(windowWidth);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSegments, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxSegments, 4096);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfWriteLifecycleClosing();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var lease = Segments.AcquireSnapshot(maxSegments, deadline.Token);
            var segments = new List<SegmentTimePartition>(lease.Readers.Count);
            long? maximum = null;
            foreach (var reader in lease.Readers)
            {
                deadline.Token.ThrowIfCancellationRequested();
                long id = reader.Header.SegmentId;
                if (reader.BlockCount == 0)
                {
                    segments.Add(new SegmentTimePartition(id, null, null, null, null));
                    continue;
                }

                long min = reader.MinTimestamp;
                long max = reader.MaxTimestamp;
                segments.Add(new SegmentTimePartition(id, min, max,
                    TimePartitionWindow.Locate(min, windowWidth), TimePartitionWindow.Locate(max, windowWidth)));
                maximum = maximum.HasValue ? Math.Max(maximum.Value, max) : max;
            }

            deadline.Token.ThrowIfCancellationRequested();
            return new TimePartitionPreview(windowWidth, segments.AsReadOnly(), maximum, candidateTimestamp,
                candidateTimestamp.HasValue ? TimePartitionWindow.Locate(candidateTimestamp.Value, windowWidth) : null);
        }
        catch (TimeSeriesPreflightBudgetException ex)
        {
            throw new InvalidOperationException($"已发布的时序段数量超过预览上限 {maxSegments}。", ex);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("时序分区预览超过五秒。", ex);
        }
    }
}
