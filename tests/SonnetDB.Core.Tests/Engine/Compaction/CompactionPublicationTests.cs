using SonnetDB.Engine;
using SonnetDB.Engine.Compaction;
using SonnetDB.Model;
using SonnetDB.Query;
using SonnetDB.Storage.Segments;
using Xunit;

namespace SonnetDB.Core.Tests.Engine.Compaction;

public sealed class CompactionPublicationTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("sonnetdb-compact-publish-");

    private TsdbOptions Options => new()
    {
        RootDirectory = _temp.FullName,
        BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
        Compaction = new CompactionPolicy { Enabled = false },
        SegmentReaderOptions = new SegmentReaderOptions { MemoryMappedFileThresholdBytes = 0 },
        SegmentWriterOptions = new SegmentWriterOptions { FsyncOnCommit = false },
    };

    public void Dispose()
    {
        if (_temp.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
            && _temp.Name.StartsWith("sonnetdb-compact-publish-", StringComparison.Ordinal))
            _temp.Delete(recursive: true);
    }

    private static void AppendAndFlush(Tsdb db, long timestamp)
    {
        db.Write(Point.Create("metrics", timestamp, new Dictionary<string, string>(),
            new Dictionary<string, FieldValue> { ["value"] = FieldValue.FromDouble(timestamp) }));
        Assert.NotNull(db.FlushNow());
    }

    private static long[] ReadTimes(Tsdb db)
    {
        var series = Assert.Single(db.Catalog.Snapshot());
        return db.Query.Execute(new PointQuery(series.Id, "value", TimeRange.All))
            .Select(static point => point.Timestamp).ToArray();
    }

    [Fact]
    public async Task SlowCompactionPreparation_ConcurrentFlushSurvivesPublicationAndReopen()
    {
        using (var db = Tsdb.Open(Options))
        {
            AppendAndFlush(db, 1);
            AppendAndFlush(db, 2);
            using var old = db.Segments.AcquireSnapshot();
            var first = old.Readers[0];
            long replacement = db.NextSegmentId;
            using var worker = new CompactionWorker(db, new CompactionPolicy { MinTierSize = 2 });
            using var release = new ManualResetEventSlim();
            var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            int builds = 0;
            db.Segments.BeforeSegmentIndexBuildTestHook = (_, id) =>
            {
                if (id != replacement)
                    return;
                Interlocked.Increment(ref builds);
                preparing.TrySetResult();
                release.Wait(deadline.Token);
            };

            Task compact = Task.Run(worker.RunOnce, deadline.Token);
            Task flush = Task.CompletedTask;
            try
            {
                await preparing.Task.WaitAsync(deadline.Token);
                Assert.Equal(SegmentReplacementState.Pending,
                    Assert.Single(SegmentReplacementManifest.LoadForRoot(_temp.FullName).Records).State);
                flush = Task.Run(() => AppendAndFlush(db, 3), deadline.Token);
                await flush.WaitAsync(TimeSpan.FromSeconds(5), deadline.Token);
                Assert.Equal([1L, 2L, 3L], ReadTimes(db));
                Assert.Equal(3, db.Segments.SegmentCount);
                Assert.DoesNotContain(db.Segments.Readers, reader => reader.Header.SegmentId == replacement);
            }
            finally
            {
                release.Set();
                await Task.WhenAll(compact, flush).WaitAsync(TimeSpan.FromSeconds(10));
                db.Segments.BeforeSegmentIndexBuildTestHook = null;
            }

            Assert.Null(worker.LastError);
            Assert.Equal(1, worker.ExecutedCount);
            Assert.Equal(1, builds);
            Assert.Equal(2, db.Segments.SegmentCount);
            Assert.Equal(2, db.Segments.CachedIndexCount);
            Assert.Equal(0, db.Segments.SealingCount);
            Assert.Equal(SegmentReplacementState.Committed,
                Assert.Single(SegmentReplacementManifest.LoadForRoot(_temp.FullName).Records).State);
            Assert.Equal(1L, Assert.Single(first.DecodeBlock(Assert.Single(first.Blocks))).Timestamp);
            Assert.Equal([1L, 2L, 3L], ReadTimes(db));
        }
        using var reopened = Tsdb.Open(Options);
        Assert.Equal([1L, 2L, 3L], ReadTimes(reopened));
    }

    [Theory]
    [InlineData("index")]
    [InlineData("cancel")]
    [InlineData("source")]
    [InlineData("manifest")]
    public void FailedPreparation_KeepsSourcesAndReleasesUnpublishedMapping(string fault)
    {
        using (var db = Tsdb.Open(Options))
        {
            AppendAndFlush(db, 1);
            AppendAndFlush(db, 2);
            using var lease = db.Segments.AcquireSnapshot();
            var readers = lease.Readers.ToDictionary(static r => r.Header.SegmentId);
            var plan = new CompactionPlan(0, readers.Keys.ToArray());
            long next = db.NextSegmentId;
            string target = TsdbPaths.SegmentPath(_temp.FullName, next);
            string manifestTemp = TsdbPaths.SegmentReplacementManifestPath(_temp.FullName) + ".tmp";
            SegmentReplacementManifest.RecordPendingReplacement(_temp.FullName, next, plan.SourceSegmentIds);
            var result = new SegmentCompactor(Options.SegmentWriterOptions).Execute(plan, readers, next, target);
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            SegmentReader? candidate = null;
            db.Segments.BeforeSegmentIndexBuildTestHook = (reader, id) =>
            {
                if (id != next)
                    return;
                candidate = reader;
                switch (fault)
                {
                    case "index": throw new InvalidOperationException("injected index failure");
                    case "cancel": cancel.Cancel(); break;
                    case "source": readers.Clear(); break;
                    case "manifest": Directory.CreateDirectory(manifestTemp); break;
                }
            };

            try
            {
                var error = Record.Exception(() => db.RunUnderMaintenanceLock(() =>
                    db.Segments.PublishCompaction(_temp.FullName, result, readers, cancel.Token)));
                if (fault == "cancel")
                    Assert.IsType<OperationCanceledException>(error);
                else if (fault == "manifest")
                    Assert.True(error is UnauthorizedAccessException or IOException);
                else
                    Assert.IsType<InvalidOperationException>(error);
            }
            finally
            {
                db.Segments.BeforeSegmentIndexBuildTestHook = null;
                if (fault == "manifest" && Directory.Exists(manifestTemp))
                    Directory.Delete(manifestTemp);
            }

            Assert.NotNull(candidate);
            Assert.Throws<ObjectDisposedException>(() => candidate.DecodeBlock(candidate.Blocks[0]));
            Assert.Equal(SegmentReplacementState.Pending,
                Assert.Single(SegmentReplacementManifest.LoadForRoot(_temp.FullName).Records).State);
            Assert.Equal(2, db.Segments.SegmentCount);
            Assert.Equal([1L, 2L], ReadTimes(db));
        }
        using var reopened = Tsdb.Open(Options);
        Assert.Equal([1L, 2L], ReadTimes(reopened));
        Assert.Equal(2, reopened.Segments.SegmentCount);
    }
}
