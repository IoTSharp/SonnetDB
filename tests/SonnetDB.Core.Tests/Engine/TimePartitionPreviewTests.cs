using SonnetDB.Engine;
using SonnetDB.Engine.Compaction;
using SonnetDB.Model;
using SonnetDB.Storage.Segments;
using Xunit;

namespace SonnetDB.Core.Tests.Engine;

/// <summary>固定窗口预览的时间边界、段归属及只读合同。</summary>
public sealed class TimePartitionPreviewTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sonnetdb-window-" + Guid.NewGuid().ToString("N"));

    private Tsdb Open() => Tsdb.Open(new TsdbOptions
    {
        RootDirectory = _root,
        BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
        Compaction = new CompactionPolicy { Enabled = false },
        SegmentWriterOptions = new SegmentWriterOptions { FsyncOnCommit = false },
    });

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static Point Sample(long timestamp) =>
        Point.Create("cpu", timestamp, fields: new Dictionary<string, FieldValue> { ["usage"] = FieldValue.FromDouble(1) });

    [Theory]
    [InlineData(-11L, 10L, -2L, -20L, -11L)]
    [InlineData(-10L, 10L, -1L, -10L, -1L)]
    [InlineData(-1L, 10L, -1L, -10L, -1L)]
    [InlineData(0L, 10L, 0L, 0L, 9L)]
    [InlineData(9L, 10L, 0L, 0L, 9L)]
    [InlineData(10L, 10L, 1L, 10L, 19L)]
    [InlineData(long.MinValue, 1L, long.MinValue, long.MinValue, long.MinValue)]
    [InlineData(long.MaxValue, 1L, long.MaxValue, long.MaxValue, long.MaxValue)]
    [InlineData(long.MinValue, long.MaxValue, -2L, long.MinValue, long.MinValue)]
    [InlineData(long.MaxValue, long.MaxValue, 1L, long.MaxValue, long.MaxValue)]
    [InlineData(long.MinValue, 10L, -922337203685477581L, long.MinValue, -9223372036854775801L)]
    [InlineData(long.MaxValue, 10L, 922337203685477580L, 9223372036854775800L, long.MaxValue)]
    public void Locate_UsesFloorDivisionAndClipsOnlyAtInt64Limits(long timestamp, long width, long index, long start, long end)
    {
        Assert.Equal(new TimePartitionWindow(index, start, end), TimePartitionWindow.Locate(timestamp, width));
    }

    [Fact]
    public void Preview_EmptyDatabaseStillLocatesCandidateAndExcludesUnpublishedWrites()
    {
        using var db = Open();
        db.Write(Sample(100L));
        var preview = db.PreviewTimePartitions(10L, -1L);
        Assert.Empty(preview.Segments);
        Assert.Null(preview.PublishedMaxTimestamp);
        Assert.Null(preview.CandidatePrecedesPublishedMax);
        Assert.Equal(new TimePartitionWindow(-1L, -10L, -1L), preview.CandidateWindow);
        Assert.Equal(1L, db.MemTable.PointCount);
        Assert.Empty(db.ListSegments());
    }

    [Fact]
    public void Preview_ReportsRawSegmentWindowsAndLateCandidateWithoutExpandingGaps()
    {
        TimePartitionPreview before;
        using (var db = Open())
        {
            db.Write(Sample(10L));
            db.Write(Sample(19L));
            db.FlushNow();
            db.Write(Sample(0L));
            db.Write(Sample(1_000_000_000_000L));
            db.FlushNow();
            ulong id = Assert.Single(db.Catalog.Snapshot()).Id;
            db.Delete(id, "usage", 1_000_000_000_000L, 1_000_000_000_000L);
            var checkpoint = db.CheckpointLsn;

            before = db.PreviewTimePartitions(10L, -20L, maxSegments: 2);
            Assert.Equal(2, before.Segments.Count);
            var single = Assert.Single(before.Segments, s => !s.SpansWindows);
            Assert.False(single.IsEmpty);
            Assert.Equal(10L, single.MinTimestamp);
            Assert.Equal(19L, single.MaxTimestamp);
            Assert.Equal(new TimePartitionWindow(1L, 10L, 19L), single.FirstWindow);
            Assert.Equal(single.FirstWindow, single.LastWindow);
            var spanning = Assert.Single(before.Segments, s => s.SpansWindows);
            Assert.Equal(0L, spanning.FirstWindow?.Index);
            Assert.Equal(100_000_000_000L, spanning.LastWindow?.Index);
            Assert.Equal(1_000_000_000_000L, before.PublishedMaxTimestamp);
            Assert.True(before.CandidatePrecedesPublishedMax);
            Assert.Equal(-2L, before.CandidateWindow?.Index);
            Assert.False(db.PreviewTimePartitions(10L, before.PublishedMaxTimestamp).CandidatePrecedesPublishedMax);
            Assert.Equal(checkpoint, db.CheckpointLsn);
            Assert.Single(db.Tombstones.All);
        }

        using var reopened = Open();
        var after = reopened.PreviewTimePartitions(10L);
        Assert.Null(after.CandidateTimestamp);
        Assert.Null(after.CandidateWindow);
        Assert.Null(after.CandidatePrecedesPublishedMax);
        Assert.Equal(before.Segments, after.Segments);
        Assert.Equal(before.PublishedMaxTimestamp, after.PublishedMaxTimestamp);
    }

    [Fact]
    public void Preview_RejectsInvalidLimitsCancellationAndClosedDatabaseWithoutPartialResults()
    {
        using var db = Open();
        Assert.Throws<ArgumentOutOfRangeException>(() => db.PreviewTimePartitions(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => db.PreviewTimePartitions(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => db.PreviewTimePartitions(1, maxSegments: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => db.PreviewTimePartitions(1, maxSegments: 4097));
        db.Write(Sample(1));
        db.FlushNow();
        db.Write(Sample(2));
        db.FlushNow();
        Assert.Throws<InvalidOperationException>(() => db.PreviewTimePartitions(1, maxSegments: 1));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => db.PreviewTimePartitions(1, cancellationToken: canceled.Token));
        Assert.Equal(2, db.PreviewTimePartitions(1, maxSegments: 4096).Segments.Count);
        db.Dispose();
        Assert.Throws<ObjectDisposedException>(() => db.PreviewTimePartitions(1));
    }
}
