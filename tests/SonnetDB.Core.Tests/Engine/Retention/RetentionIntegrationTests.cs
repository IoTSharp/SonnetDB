using SonnetDB.Engine;
using SonnetDB.Engine.Compaction;
using SonnetDB.Engine.Retention;
using SonnetDB.Memory;
using SonnetDB.Model;
using SonnetDB.Query;
using SonnetDB.Storage.Segments;
using Xunit;

namespace SonnetDB.Core.Tests.Engine.Retention;

/// <summary>
/// Retention 端到端集成测试：虚拟时钟驱动，验证全过期段 drop、部分过期墓碑注入、数据完整性及重启恢复。
/// </summary>
public sealed class RetentionIntegrationTests : IDisposable
{
    private readonly string _tempDir;

    public RetentionIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private TsdbOptions MakeOptions(RetentionPolicy retention, int maxPoints = 4) =>
        new TsdbOptions
        {
            RootDirectory = _tempDir,
            WalBufferSize = 64 * 1024,
            FlushPolicy = new MemTableFlushPolicy
            {
                MaxPoints = maxPoints,
                MaxBytes = 1024L * 1024 * 1024,
                MaxAge = TimeSpan.FromHours(24),
            },
            SegmentWriterOptions = new SegmentWriterOptions { FsyncOnCommit = false },
            SyncWalOnEveryWrite = false,
            BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
            Compaction = new CompactionPolicy { Enabled = false },
            Retention = retention,
        };

    private static Point MakePoint(long ts, double value, string field = "usage") =>
        Point.Create("cpu", ts,
            new Dictionary<string, string> { ["host"] = "srv1" },
            new Dictionary<string, FieldValue> { [field] = FieldValue.FromDouble(value) });

    private static IReadOnlyList<DataPoint> QueryAll(Tsdb db, ulong seriesId, string field) =>
        db.Query.Execute(new PointQuery(seriesId, field, new TimeRange(long.MinValue, long.MaxValue))).ToList();

    // ── 端到端：全过期段被 drop，磁盘文件不存在 ──────────────────────────────

    [Fact]
    public void Integration_ExpiredSegmentDropped_FileDeleted()
    {
        long nowValue = 1000L;
        var policy = new RetentionPolicy
        {
            Enabled = true,
            TtlInTimestampUnits = 1000,
            NowFn = () => Volatile.Read(ref nowValue),
            PollInterval = TimeSpan.FromHours(24),
        };

        using var db = Tsdb.Open(MakeOptions(policy, maxPoints: 4));

        // 获取 seriesId
        db.Write(MakePoint(100L, 1.0));
        db.Write(MakePoint(200L, 2.0));
        db.Write(MakePoint(300L, 3.0));
        db.Write(MakePoint(400L, 4.0));
        db.FlushNow();

        // 记录段文件路径
        var segments = db.ListSegments();
        Assert.NotEmpty(segments);
        var segPaths = segments.Select(s => s.Path).ToList();

        // 推进时钟：所有段过期
        Volatile.Write(ref nowValue, 10000L);
        db.Retention!.RunOnce();

        // 段已从 SegmentManager 移除
        Assert.Equal(0, db.Segments.SegmentCount);

        // 磁盘文件已删除
        foreach (var path in segPaths)
            Assert.False(File.Exists(path), $"过期段文件应已删除：{path}");
    }

    // ── 端到端：部分过期段注入墓碑，查询时过期点被过滤 ─────────────────────

    [Fact]
    public void Integration_PartiallyExpiredSegment_OldPointsFiltered()
    {
        long nowValue = 1000L;
        var policy = new RetentionPolicy
        {
            Enabled = true,
            TtlInTimestampUnits = 1000,
            NowFn = () => Volatile.Read(ref nowValue),
            PollInterval = TimeSpan.FromHours(24),
        };

        using var db = Tsdb.Open(MakeOptions(policy, maxPoints: 4));

        db.Write(MakePoint(8000L, 1.0));
        db.Write(MakePoint(8500L, 2.0));
        db.Write(MakePoint(9000L, 3.0));
        db.Write(MakePoint(9500L, 4.0));
        db.FlushNow();

        var entry = db.Catalog.Snapshot().First(e => e.Measurement == "cpu");
        ulong seriesId = entry.Id;

        // 推进时钟：cutoff = 9000，点 8000/8500 过期，9000/9500 不过期
        Volatile.Write(ref nowValue, 10000L);
        var stats = db.Retention!.RunOnce();

        Assert.Equal(1, stats.InjectedTombstones);

        // 查询：过期点应被过滤
        var points = QueryAll(db, seriesId, "usage");
        Assert.True(points.All(p => p.Timestamp >= 9000L), "过期点应被墓碑过滤");
        Assert.True(points.Count >= 2, "9000 和 9500 的点应保留");
    }

    [Fact]
    public void Integration_BackfillAfterPartialDelete_ExpiresOnceAndPreservesCutoffOnReopen()
    {
        var policy = new RetentionPolicy
        {
            Enabled = true,
            TtlInTimestampUnits = 1000L,
            NowFn = () => 10000L,
            PollInterval = TimeSpan.FromHours(24),
            MaxTombstonesPerRound = 1,
        };

        ulong seriesId;
        using (var db = Tsdb.Open(MakeOptions(policy)))
        {
            db.Write(MakePoint(8000L, 1.0));
            db.Write(MakePoint(9500L, 2.0));
            db.FlushNow();
            seriesId = Assert.Single(db.Catalog.Find("cpu", new Dictionary<string, string> { ["host"] = "srv1" })).Id;
            db.Delete(seriesId, "usage", 8000L, 8999L);

            // 后写入的段包含早于局部删除区间的补录点和恰好位于保留边界的点。
            db.Write(MakePoint(7000L, 3.0));
            db.Write(MakePoint(9000L, 4.0));
            db.FlushNow();
            Assert.Equal(2, db.Segments.SegmentCount);
            Assert.Equal(new long[] { 7000L, 9000L, 9500L }, QueryAll(db, seriesId, "usage").Select(p => p.Timestamp));

            var retention = db.Retention!;
            Assert.Equal(1, retention.RunOnce().InjectedTombstones);
            Assert.Equal(0, retention.RunOnce().InjectedTombstones);
            Assert.Equal(new long[] { 9000L, 9500L }, QueryAll(db, seriesId, "usage").Select(p => p.Timestamp));
        }

        using var reopened = Tsdb.Open(MakeOptions(policy));
        Assert.Equal(0, reopened.Retention!.RunOnce().InjectedTombstones);
        var points = QueryAll(reopened, seriesId, "usage");
        Assert.Equal(new long[] { 9000L, 9500L }, points.Select(p => p.Timestamp));
        Assert.Equal(new double[] { 4d, 2d }, points.Select(p => p.Value.AsDouble()));
    }

    private static ulong PrepareCompaction(Tsdb db)
    {
        db.Write(MakePoint(8000L, 1.0));
        db.Write(MakePoint(9000L, 2.0));
        db.FlushNow();
        db.Write(MakePoint(9500L, 3.0));
        db.FlushNow();
        var seriesId = Assert.Single(db.Catalog.Find("cpu", new Dictionary<string, string> { ["host"] = "srv1" })).Id;
        Assert.Equal(1, db.Retention!.RunOnce().InjectedTombstones);
        return seriesId;
    }

    private static void CompactPair(Tsdb db, Action? beforePublish = null)
    {
        using var worker = new CompactionWorker(db, new CompactionPolicy { MinTierSize = 2 })
        {
            BeforeTombstonePublicationTestHook = beforePublish,
        };
        worker.RunOnce();
        Assert.Null(worker.LastError);
        Assert.Equal(1L, worker.ExecutedCount);
    }

    private static RetentionPolicy FixedCutoff => new()
    {
        Enabled = true,
        TtlInTimestampUnits = 1000L,
        NowFn = () => 10000L,
        PollInterval = TimeSpan.FromHours(24),
    };

    [Fact]
    public void PreviewRetention_MatchesOneRoundAndLeavesSegmentsAndTombstonesUntouched()
    {
        int reads = 0;
        using var db = Tsdb.Open(MakeOptions(FixedCutoff with
        {
            NowFn = () => { reads++; return 10000L; },
            MaxTombstonesPerRound = 1,
        }));
        db.Write(MakePoint(8000L, 1.0));
        db.Write(MakePoint(9000L, 2.0));
        db.FlushNow();
        db.Write(MakePoint(7500L, 3.0, "load"));
        db.Write(MakePoint(9200L, 4.0, "load"));
        db.FlushNow();
        db.Write(MakePoint(5000L, 5.0));
        db.FlushNow();

        var retention = db.Retention!;
        var segments = db.ListSegments().Select(s => s.Path).ToArray();
        var checkpoint = db.CheckpointLsn;
        var plan = db.PreviewRetention();

        Assert.Equal(1, reads);
        Assert.Equal(9000L, plan.Cutoff);
        Assert.Single(plan.SegmentsToDrop);
        var tomb = Assert.Single(plan.TombstonesToInject);
        Assert.Equal("usage", tomb.FieldName);
        Assert.Equal(8999L, tomb.ToTimestamp);
        Assert.Empty(db.Tombstones.All);
        Assert.Equal(segments, db.ListSegments().Select(s => s.Path));
        Assert.Equal(checkpoint, db.CheckpointLsn);
        Assert.Equal(0L, retention.InjectedTombstoneCount);
        Assert.Equal(0L, retention.DroppedSegmentCount);
        Assert.Equal(new long[] { 5000L, 8000L, 9000L }, QueryAll(db, tomb.SeriesId, "usage").Select(p => p.Timestamp));

        var stats = retention.RunOnce();
        Assert.Equal(2, reads);
        Assert.Equal(plan.Cutoff, stats.Cutoff);
        Assert.Equal(plan.SegmentsToDrop.Count, stats.DroppedSegments);
        Assert.Equal(plan.TombstonesToInject.Count, stats.InjectedTombstones);
        Assert.Equal(9000L, Assert.Single(QueryAll(db, tomb.SeriesId, "usage")).Timestamp);
        var next = db.PreviewRetention();
        Assert.Empty(next.SegmentsToDrop);
        Assert.Equal("load", Assert.Single(next.TombstonesToInject).FieldName);
    }

    [Fact]
    public void PreviewRetention_DisabledWorkerAllowsCandidateAndDoesNotFlushMemory()
    {
        var disabled = RetentionPolicy.Default with { NowFn = () => throw new InvalidOperationException() };
        using var db = Tsdb.Open(MakeOptions(disabled));
        var noClock = FixedCutoff with { NowFn = () => throw new InvalidOperationException() };
        Assert.Empty(db.PreviewRetention(noClock).SegmentsToDrop);
        db.Write(MakePoint(100L, 1.0));
        Assert.Empty(db.PreviewRetention(noClock).SegmentsToDrop);
        Assert.Equal(0, db.Segments.SegmentCount);
        db.FlushNow();
        db.Write(MakePoint(200L, 2.0));

        Assert.Equal(0L, db.PreviewRetention().Cutoff);
        var plan = db.PreviewRetention(FixedCutoff);
        Assert.Single(plan.SegmentsToDrop);
        Assert.Empty(plan.TombstonesToInject);
        Assert.Equal(1L, db.MemTable.PointCount);
        Assert.Equal(1, db.Segments.SegmentCount);
        Assert.Null(db.Retention);
        Assert.Empty(db.PreviewRetention().SegmentsToDrop);
    }

    [Fact]
    public void PreviewRetention_CancellationInvalidClockOverflowAndCloseNeverExecutePlan()
    {
        using var db = Tsdb.Open(MakeOptions(RetentionPolicy.Default));
        db.Write(MakePoint(100L, 1.0));
        db.FlushNow();
        using var canceled = new CancellationTokenSource();
        var cancelOnce = FixedCutoff with { NowFn = () => { canceled.Cancel(); return 10000L; } };
        Assert.ThrowsAny<OperationCanceledException>(() => db.PreviewRetention(cancelOnce, canceled.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => db.PreviewRetention(cancellationToken: canceled.Token));
        Assert.Throws<ArgumentNullException>(() => db.PreviewRetention(FixedCutoff with { NowFn = null! }));
        Assert.Throws<OverflowException>(() => db.PreviewRetention(FixedCutoff with { NowFn = () => long.MinValue }));
        Assert.Single(db.PreviewRetention(FixedCutoff).SegmentsToDrop);
        Assert.Equal(1, db.Segments.SegmentCount);
        Assert.Empty(db.Tombstones.All);
        db.Dispose();
        Assert.Throws<ObjectDisposedException>(() => db.PreviewRetention());
    }

    /// <summary>压缩遇到活动表或密封表中的过期补录点时保留墓碑，补录点被物理清除后允许回收。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Compaction_PreservesBackfillDeletionUntilPhysicallyConsumed(bool sealBackfill)
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int pauseNextFlush = 0;
        var options = MakeOptions(FixedCutoff) with
        {
            SegmentWriterOptions = new SegmentWriterOptions
            {
                FsyncOnCommit = false,
                FailAt = _ =>
                {
                    if (Interlocked.Exchange(ref pauseNextFlush, 0) == 0)
                        return;
                    started.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(15)))
                        throw new TimeoutException("等待密封表刷盘恢复超时。");
                },
            },
        };
        ulong seriesId;
        using (var db = Tsdb.Open(options))
        {
            seriesId = PrepareCompaction(db);
            db.Write(MakePoint(7000L, 4.0));
            try
            {
                if (sealBackfill)
                {
                    Volatile.Write(ref pauseNextFlush, 1);
                    db.InternalFlushFromBackground();
                    Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
                    using var lease = db.AcquireReadSnapshot();
                    Assert.Single(lease.SealingMemTables);
                }

                CompactPair(db);
                Assert.True(db.Tombstones.IsCovered(seriesId, "usage", 7000L));
                Assert.Equal(new long[] { 9000L, 9500L }, QueryAll(db, seriesId, "usage").Select(p => p.Timestamp));
            }
            finally
            {
                release.Set();
            }
            db.FlushNow();
        }

        using var reopened = Tsdb.Open(MakeOptions(FixedCutoff));
        Assert.Equal(new long[] { 9000L, 9500L }, QueryAll(reopened, seriesId, "usage").Select(p => p.Timestamp));
        reopened.Write(MakePoint(9900L, 5.0));
        CompactPair(reopened);
        Assert.Empty(reopened.Tombstones.All);
        Assert.Equal(new long[] { 9000L, 9500L, 9900L }, QueryAll(reopened, seriesId, "usage").Select(p => p.Timestamp));
    }

    /// <summary>回收候选生成后发生写入、刷盘或新删除时，旧计划不能覆盖新的可见性规则。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Compaction_DiscardsStaleTombstonePlan(bool flush, bool delete)
    {
        using var db = Tsdb.Open(MakeOptions(FixedCutoff));
        var seriesId = PrepareCompaction(db);
        bool invoked = false;
        CompactPair(db, () =>
        {
            invoked = true;
            if (delete)
                db.Delete(seriesId, "usage", 9500L, 9500L);
            else
                db.Write(MakePoint(7000L, 4.0));
            if (flush)
                db.FlushNow();
        });

        Assert.True(invoked);
        Assert.True(db.Tombstones.IsCovered(seriesId, "usage", 7000L));
        Assert.Equal(delete, db.Tombstones.IsCovered(seriesId, "usage", 9500L));
        Assert.Equal(delete ? new long[] { 9000L } : new long[] { 9000L, 9500L },
            QueryAll(db, seriesId, "usage").Select(p => p.Timestamp));
    }

    // ── 端到端：新鲜数据不受影响 ─────────────────────────────────────────────

    [Fact]
    public void Integration_FreshData_Unaffected()
    {
        long nowValue = 1000L;
        var policy = new RetentionPolicy
        {
            Enabled = true,
            TtlInTimestampUnits = 1000,
            NowFn = () => Volatile.Read(ref nowValue),
            PollInterval = TimeSpan.FromHours(24),
        };

        using var db = Tsdb.Open(MakeOptions(policy, maxPoints: 4));

        // 写入新鲜数据（时间戳 >= 9000 时不会过期）
        db.Write(MakePoint(9500L, 1.0));
        db.Write(MakePoint(9600L, 2.0));
        db.Write(MakePoint(9700L, 3.0));
        db.Write(MakePoint(9800L, 4.0));
        db.FlushNow();

        int segBefore = db.Segments.SegmentCount;

        // 推进时钟：cutoff = 9000，以上所有点 >= 9000 → 不过期
        Volatile.Write(ref nowValue, 10000L);
        var stats = db.Retention!.RunOnce();

        Assert.Equal(0, stats.DroppedSegments);
        Assert.Equal(0, stats.InjectedTombstones);
        Assert.Equal(segBefore, db.Segments.SegmentCount);
    }

    // ── 端到端：Dispose + 重启 → 墓碑持久化，状态一致 ──────────────────────

    [Fact]
    public void Integration_Restart_TombstonesRestored()
    {
        long nowValue = 1000L;
        var policy = new RetentionPolicy
        {
            Enabled = true,
            TtlInTimestampUnits = 1000,
            NowFn = () => Volatile.Read(ref nowValue),
            PollInterval = TimeSpan.FromHours(24),
        };

        ulong seriesId;

        {
            using var db = Tsdb.Open(MakeOptions(policy, maxPoints: 4));

            db.Write(MakePoint(8000L, 1.0));
            db.Write(MakePoint(8500L, 2.0));
            db.Write(MakePoint(9000L, 3.0));
            db.Write(MakePoint(9500L, 4.0));
            db.FlushNow();

            seriesId = db.Catalog.Snapshot().First(e => e.Measurement == "cpu").Id;

            // 推进时钟：注入墓碑
            Volatile.Write(ref nowValue, 10000L);
            db.Retention!.RunOnce();

            Assert.True(db.Tombstones.Count > 0);
        }

        // 重启：墓碑应从 manifest 或 WAL 恢复
        var policy2 = new RetentionPolicy
        {
            Enabled = true,
            TtlInTimestampUnits = 1000,
            NowFn = () => 10000L,
            PollInterval = TimeSpan.FromHours(24),
        };

        using var db2 = Tsdb.Open(MakeOptions(policy2, maxPoints: 4));
        Assert.True(db2.Tombstones.Count > 0, "重启后墓碑应从持久化存储恢复");

        // 过期点仍被过滤
        var points = QueryAll(db2, seriesId, "usage");
        Assert.True(points.All(p => p.Timestamp >= 9000L), "重启后过期点仍应被过滤");
    }

    // ── 端到端：[cutoff, +∞) 的新数据完整 ────────────────────────────────────

    [Fact]
    public void Integration_FreshDataAfterCutoff_CompletelyIntact()
    {
        long nowValue = 1000L;
        var policy = new RetentionPolicy
        {
            Enabled = true,
            TtlInTimestampUnits = 1000,
            NowFn = () => Volatile.Read(ref nowValue),
            PollInterval = TimeSpan.FromHours(24),
        };

        using var db = Tsdb.Open(MakeOptions(policy, maxPoints: 8));

        // 写入混合段（部分过期 + 部分新鲜）
        db.Write(MakePoint(7000L, 1.0));
        db.Write(MakePoint(8000L, 2.0));
        db.Write(MakePoint(9000L, 3.0)); // cutoff
        db.Write(MakePoint(9100L, 4.0));
        db.Write(MakePoint(9200L, 5.0));
        db.Write(MakePoint(9300L, 6.0));
        db.Write(MakePoint(9400L, 7.0));
        db.Write(MakePoint(9500L, 8.0));
        db.FlushNow();

        var entry = db.Catalog.Snapshot().First(e => e.Measurement == "cpu");
        ulong seriesId = entry.Id;

        // 推进时钟
        Volatile.Write(ref nowValue, 10000L);
        db.Retention!.RunOnce();

        // 查询 [9000, +∞) 应完整
        var fresh = db.Query.Execute(new PointQuery(seriesId, "usage", new TimeRange(9000L, long.MaxValue))).ToList();
        // 应含 9000, 9100, 9200, 9300, 9400, 9500 共 6 个点（cutoff=9000 点不过期）
        Assert.Equal(6, fresh.Count);
        Assert.All(fresh, p => Assert.True(p.Timestamp >= 9000L));
        var expectedTimestamps = new long[] { 9000L, 9100L, 9200L, 9300L, 9400L, 9500L };
        Assert.Equal(expectedTimestamps, fresh.Select(p => p.Timestamp).OrderBy(t => t).ToArray());
    }
}
