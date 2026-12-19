using System.Runtime.InteropServices;
using SonnetDB.Engine;
using SonnetDB.Engine.Compaction;
using SonnetDB.Memory;
using SonnetDB.Model;
using SonnetDB.Query;
using SonnetDB.Storage.Format;
using SonnetDB.Storage.Segments;
using SonnetDB.Wal;
using Xunit;

namespace SonnetDB.Core.Tests.Engine;

/// <summary>
/// <see cref="SegmentReplacementManifest"/> 的修剪与抑制快照测试（S7 / #210）。
/// </summary>
public sealed class SegmentReplacementManifestTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SegmentWriter _writer = new(new SegmentWriterOptions { FsyncOnCommit = false });

    public SegmentReplacementManifestTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(_tempDir);
        Directory.CreateDirectory(Path.Combine(_tempDir, TsdbPaths.SegmentsDirName));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private string SegPath(long segId) => TsdbPaths.SegmentPath(_tempDir, segId);

    private void WriteSegment(long segId, ulong seriesId = 1UL)
    {
        var mt = new MemTable();
        mt.Append(seriesId, 1000L, "v", FieldValue.FromDouble(1.0), 1L);
        _writer.WriteFrom(mt, segId, SegPath(segId));
    }

    [Fact]
    public void Commit_WithSourcesStillOnDisk_KeepsRecord()
    {
        // 源段仍在盘上时，committed 记录必须保留（用于抑制其在启动时被重新加载）。
        WriteSegment(1);
        WriteSegment(2);
        WriteSegment(100); // replacement

        SegmentReplacementManifest.CommitReplacement(_tempDir, 100, new long[] { 1, 2 });

        var manifest = SegmentReplacementManifest.LoadForRoot(_tempDir);
        Assert.Single(manifest.Records);

        var suppressed = manifest.GetSegmentIdsToSuppress(_tempDir);
        Assert.Contains(1L, suppressed); // 源段被抑制
        Assert.Contains(2L, suppressed);
        Assert.DoesNotContain(100L, suppressed); // replacement 可读，不抑制
    }

    [Fact]
    public void StartupReusesOnlyValidatedLiveReplacementsAndReleasesSuppressedReaders()
    {
        WriteSegment(1);
        WriteSegment(2);
        WriteSegment(3);
        SegmentReplacementManifest.CommitReplacement(_tempDir, 2, [1]);
        SegmentReplacementManifest.CommitReplacement(_tempDir, 3, [2]);
        using (var manager = SegmentManager.Open(_tempDir, new SegmentReaderOptions { MemoryMappedFileThresholdBytes = 1 }))
        {
            var reader = Assert.Single(manager.Readers);
            Assert.Equal(3, reader.Header.SegmentId);
            Assert.Equal(1, manager.ReusedOnOpen);
            Assert.Same(reader, manager.VerifiedOnOpen(3, SegPath(3)));
            Assert.Null(manager.VerifiedOnOpen(3, SegPath(2)));
            Assert.Null(manager.VerifiedOnOpen(2, SegPath(2)));
            Assert.False(File.Exists(SegPath(2)));
        }
        using var exclusive = File.Open(SegPath(3), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(exclusive.Length > 0);
    }

    [Fact]
    public void StartupReportsPerStageTimesWithoutSkippingRecovery()
    {
        var stages = new List<string>();
        using var database = Tsdb.Open(new TsdbOptions
        {
            RootDirectory = _tempDir,
            OpenStage = (stage, elapsed, _, _) =>
            {
                Assert.True(elapsed >= 0);
                stages.Add(stage);
            }
        });
        Assert.Equal(new[] { "begin", "catalog-publications", "segments", "checkpoint", "wal-replay", "finish" }, stages);
    }

    [Fact]
    public void Commit_ThenSourceAndReplacementDeleted_PrunesObsoleteRecordOnNextMutate()
    {
        // committed 后源段与 replacement 段都被物理删除（replacement 在后续轮次又被并入更新的段）：
        // 下次 Mutate 时该记录应被修剪，避免 committed 记录无限累积（S7）。
        WriteSegment(1);
        WriteSegment(2);
        WriteSegment(100); // replacement

        SegmentReplacementManifest.CommitReplacement(_tempDir, 100, new long[] { 1, 2 });
        Assert.Single(SegmentReplacementManifest.LoadForRoot(_tempDir).Records);

        // 源段与 replacement 都删除（模拟 100 在下一轮又被并入 200 并清理）。
        File.Delete(SegPath(1));
        File.Delete(SegPath(2));
        File.Delete(SegPath(100));

        // 触发一次新的 Mutate（无关的 pending 记录），修剪应发生。
        WriteSegment(3);
        WriteSegment(200);
        SegmentReplacementManifest.RecordPendingReplacement(_tempDir, 200, new long[] { 3 });

        var records = SegmentReplacementManifest.LoadForRoot(_tempDir).Records;
        // 旧的 (100←1,2) committed 记录已被修剪；仅剩新的 pending 记录。
        Assert.DoesNotContain(records, r => r.ReplacementSegmentId == 100);
        Assert.Contains(records, r => r.ReplacementSegmentId == 200);
    }

    [Fact]
    public void Commit_ReplacementAliveSourcesDeleted_KeepsRecord()
    {
        // committed 后源段删除但 replacement 仍在盘上（作为活段）：记录保留，符合"source 与
        // replacement 都不存在才修剪"的语义——replacement 仍是活段，尚未被下一轮并入。
        WriteSegment(1);
        WriteSegment(100);
        SegmentReplacementManifest.CommitReplacement(_tempDir, 100, new long[] { 1 });
        File.Delete(SegPath(1));

        WriteSegment(2);
        SegmentReplacementManifest.RecordPendingReplacement(_tempDir, 2, new long[] { 99 });

        var records = SegmentReplacementManifest.LoadForRoot(_tempDir).Records;
        Assert.Contains(records, r => r.ReplacementSegmentId == 100); // replacement 100 仍活，记录保留
    }

    [Fact]
    public void Commit_ReplacementMissing_SuppressesReplacementNotSources()
    {
        // committed 但 replacement 段不在盘上（崩溃在 rename 前）：抑制 replacement，保留源段可加载。
        WriteSegment(1);
        WriteSegment(2);
        // 不写 replacement 段 100。

        SegmentReplacementManifest.CommitReplacement(_tempDir, 100, new long[] { 1, 2 });

        var manifest = SegmentReplacementManifest.LoadForRoot(_tempDir);
        var suppressed = manifest.GetSegmentIdsToSuppress(_tempDir);
        Assert.Contains(100L, suppressed);      // 不可读的 replacement 被抑制
        Assert.DoesNotContain(1L, suppressed);  // 源段保留可加载（数据不丢）
        Assert.DoesNotContain(2L, suppressed);
    }

    [Fact]
    public void ChainedCompactions_PruneKeepsManifestBounded()
    {
        // 链式 compaction：每轮 replacement 成为下一轮的 source 并被清理。稳态记录数应保持有界，
        // 而非随轮数线性增长（S7）。
        long liveId = 1;
        WriteSegment(liveId);
        for (int round = 0; round < 30; round++)
        {
            long src = liveId;
            long repl = src + 1;
            WriteSegment(repl);
            SegmentReplacementManifest.CommitReplacement(_tempDir, repl, new long[] { src });
            File.Delete(SegPath(src)); // 旧活段被并入后删除
            liveId = repl;
        }

        var records = SegmentReplacementManifest.LoadForRoot(_tempDir).Records;
        // 每轮上一条 committed 的 source+replacement 都在下一轮清理后被修剪；稳态仅保留最近一条。
        Assert.True(records.Count <= 2,
            $"manifest 记录数应被修剪保持有界，实际 {records.Count}。");
    }

    [Fact]
    public void Open_DeletesSuppressedOrphanSegmentFiles()
    {
        // S12：committed replacement 的源段文件在上次删除失败后残留（崩溃 / 文件锁），
        // 且被 manifest 抑制不再加载。SegmentManager.Open 应在启动时清理这些孤儿文件。
        WriteSegment(1);
        WriteSegment(2);
        WriteSegment(100); // replacement 可读

        SegmentReplacementManifest.CommitReplacement(_tempDir, 100, new long[] { 1, 2 });

        // 源段文件仍在盘上（模拟删除失败残留的孤儿）。
        Assert.True(File.Exists(SegPath(1)));
        Assert.True(File.Exists(SegPath(2)));

        using var mgr = SegmentManager.Open(_tempDir, SegmentReaderOptions.Default);

        // 只加载 replacement；被抑制的源段孤儿文件应被清理删除。
        Assert.Equal(1, mgr.SegmentCount);
        Assert.False(File.Exists(SegPath(1)), "被抑制的孤儿源段 1 应被清理");
        Assert.False(File.Exists(SegPath(2)), "被抑制的孤儿源段 2 应被清理");
        Assert.True(File.Exists(SegPath(100)), "活的 replacement 段 100 应保留");
    }

    [Fact]
    public void Open_DeletesUnreadableSuppressedReplacementFile()
    {
        // committed 但 replacement 段损坏/不完整（被抑制）：其残留文件也应被清理，源段保留可加载。
        WriteSegment(1);
        WriteSegment(2);
        // 写一个"损坏"的 replacement 文件（非法内容，SegmentReader.Open 会失败）。
        File.WriteAllBytes(SegPath(100), new byte[] { 0, 1, 2, 3, 4 });

        SegmentReplacementManifest.CommitReplacement(_tempDir, 100, new long[] { 1, 2 });

        using var mgr = SegmentManager.Open(_tempDir, SegmentReaderOptions.Default);

        // replacement 不可读 → 抑制并清理；源段保留加载（数据不丢）。
        Assert.False(File.Exists(SegPath(100)), "不可读的被抑制 replacement 应被清理");
        Assert.Equal(2, mgr.SegmentCount);
    }

    [Fact]
    public void GetSegmentIdsToSuppress_UsesConfiguredReaderOptions()
    {
        // The replacement is valid except for its index CRC. A relaxed reader can still
        // open it, so suppression must use the same options as the main recovery path.
        WriteSegment(1);
        WriteSegment(100);
        CorruptIndexReservedByte(SegPath(100));

        SegmentReplacementManifest.CommitReplacement(_tempDir, 100, new long[] { 1 });
        var manifest = SegmentReplacementManifest.LoadForRoot(_tempDir);

        var strict = manifest.GetSegmentIdsToSuppress(
            _tempDir,
            new SegmentReaderOptions { VerifyIndexCrc = true });
        Assert.Contains(100L, strict);
        Assert.DoesNotContain(1L, strict);

        var relaxed = manifest.GetSegmentIdsToSuppress(
            _tempDir,
            new SegmentReaderOptions { VerifyIndexCrc = false });
        Assert.DoesNotContain(100L, relaxed);
        Assert.Contains(1L, relaxed);
    }

    [Fact]
    public void ConsecutiveCompactions_PreserveDurableCheckpointAcrossPruneAndWalReplay()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var options = new TsdbOptions
        {
            RootDirectory = _tempDir,
            BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
            Compaction = new CompactionPolicy { Enabled = false },
        };
        string checkpointPath = WalSegmentLayout.CheckpointPath(TsdbPaths.WalDir(_tempDir));
        WalCheckpointState anchor;
        long lastId;
        using (var db = Tsdb.Open(options, deadline.Token))
        {
            Append(db, 1);
            Append(db, 2);
            Append(db, 3);
            Append(db, 4);
            anchor = Assert.IsType<WalCheckpointState>(WalCheckpointFile.TryLoad(checkpointPath));
            Assert.Equal(4, anchor.SegmentId);
            using var worker = new CompactionWorker(db, new CompactionPolicy { MinTierSize = 2 });
            worker.RunOnce();
            Assert.Null(worker.LastError);
            Assert.Equal(2, db.Segments.SegmentCount);
            long intermediate = db.Segments.Readers.Max(r => r.Header.SegmentId);
            worker.RunOnce();
            Assert.Null(worker.LastError);
            Assert.Equal(3, worker.ExecutedCount);
            lastId = Assert.Single(db.Segments.Readers).Header.SegmentId;
            Assert.False(File.Exists(SegPath(anchor.SegmentId)));
            Assert.False(File.Exists(SegPath(intermediate)));
            Assert.True(File.Exists(SegPath(lastId)));
            Assert.Equal(anchor, WalCheckpointFile.TryLoad(checkpointPath));
        }

        using (var reopened = Tsdb.Open(options, deadline.Token))
        {
            Assert.Equal(lastId, Assert.Single(reopened.Segments.Readers).Header.SegmentId);
            Assert.Equal([1L, 2L, 3L, 4L], Read(reopened));
            // 后续无关的清单变更会触发修剪，不能丢掉尚被 checkpoint 引用的第一跳。
            SegmentReplacementManifest.RecordPendingReplacement(_tempDir, lastId + 1, [lastId]);
            Assert.True(SegmentReplacementManifest.LoadForRoot(_tempDir)
                .CoversCheckpointSegment(_tempDir, anchor.SegmentId, opened: reopened.Segments));
            Assert.Equal(anchor, WalCheckpointFile.TryLoad(checkpointPath));
            reopened.Write(MakePoint(5), deadline.Token);
            reopened.CrashSimulationCloseWal();
        }
        using var afterPrune = Tsdb.Open(options, deadline.Token);
        Assert.Equal(lastId, Assert.Single(afterPrune.Segments.Readers).Header.SegmentId);
        Assert.Equal([1L, 2L, 3L, 4L, 5L], Read(afterPrune));

        void Append(Tsdb db, long time)
        {
            db.Write(MakePoint(time), deadline.Token);
            Assert.NotNull(db.FlushNow());
        }

        static Point MakePoint(long time) => Point.Create("sample", time, fields:
            new Dictionary<string, FieldValue> { ["v"] = FieldValue.FromLong(time) });

        static long[] Read(Tsdb db)
            => db.Query.Execute(new PointQuery(Assert.Single(db.Catalog.Snapshot()).Id, "v", TimeRange.All, 6))
                .Select(static p => p.Value.AsLong()).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThreeCommittedHops_OnlyTerminalSegmentIsVisible(bool keepSource)
    {
        WriteSegment(1);
        WriteSegment(2);
        WriteSegment(3);
        WriteSegment(4);
        SaveAnchor(1);
        SegmentReplacementManifest.CommitReplacement(_tempDir, 2, [1]);
        SegmentReplacementManifest.CommitReplacement(_tempDir, 3, [2]);
        SegmentReplacementManifest.CommitReplacement(_tempDir, 4, [3]);
        if (!keepSource)
            File.Delete(SegPath(1));
        File.Delete(SegPath(2));
        File.Delete(SegPath(3));
        SegmentReplacementManifest.RecordPendingReplacement(_tempDir, 9, [4]);
        var manifest = SegmentReplacementManifest.LoadForRoot(_tempDir);
        Assert.True(manifest.CoversCheckpointSegment(_tempDir, 1));
        Assert.False(manifest.CoversCheckpointSegment(_tempDir, 99));
        if (keepSource)
            Assert.Contains(1L, manifest.GetSegmentIdsToSuppress(_tempDir));
        using var manager = SegmentManager.Open(_tempDir);
        Assert.Equal(4, Assert.Single(manager.Readers).Header.SegmentId);
        Assert.True(manifest.CoversCheckpointSegment(_tempDir, 1, opened: manager));
        Assert.False(File.Exists(SegPath(1)));
        Assert.True(File.Exists(SegPath(4)));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("crc")]
    [InlineData("wrong-id")]
    [InlineData("disconnected")]
    [InlineData("pending-first")]
    [InlineData("pending-last")]
    public void UnprovenReplacementChain_CannotAdvanceCheckpoint(string fault)
    {
        WriteSegment(1);
        WriteSegment(2);
        WriteSegment(3);
        SaveAnchor(1);
        if (fault == "pending-first")
            SegmentReplacementManifest.RecordPendingReplacement(_tempDir, 2, [1]);
        else
            SegmentReplacementManifest.CommitReplacement(_tempDir, 2, [1]);
        if (fault == "pending-last")
            SegmentReplacementManifest.RecordPendingReplacement(_tempDir, 3, [2]);
        else
            SegmentReplacementManifest.CommitReplacement(_tempDir, 3, fault == "disconnected" ? [8] : [2]);
        File.Delete(SegPath(1));
        File.Delete(SegPath(2));
        switch (fault)
        {
            case "missing": File.Delete(SegPath(3)); break;
            case "crc": CorruptIndexReservedByte(SegPath(3)); break;
            case "wrong-id":
                WriteSegment(7);
                File.Copy(SegPath(7), SegPath(3), overwrite: true);
                break;
        }
        var manifest = SegmentReplacementManifest.LoadForRoot(_tempDir);
        Assert.False(manifest.CoversCheckpointSegment(_tempDir, 1));
        if (fault == "crc")
            Assert.True(manifest.CoversCheckpointSegment(_tempDir, 1, new SegmentReaderOptions { VerifyIndexCrc = false }));
    }

    [Fact]
    public void CommittedCycle_WithoutLiveTerminalCannotCoverCheckpoint()
    {
        WriteSegment(1);
        WriteSegment(2);
        WriteSegment(3);
        SaveAnchor(1);
        SegmentReplacementManifest.CommitReplacement(_tempDir, 2, [1, 3]);
        SegmentReplacementManifest.CommitReplacement(_tempDir, 3, [2]);
        File.Delete(SegPath(1));
        File.Delete(SegPath(2));
        File.Delete(SegPath(3));
        var manifest = SegmentReplacementManifest.LoadForRoot(_tempDir);
        Assert.False(manifest.CoversCheckpointSegment(_tempDir, 1));
        Assert.False(manifest.CoversCheckpointSegment(_tempDir, 2));
    }

    [Fact]
    public void CommittedCycle_WithLiveFiles_RejectsOpenBeforeDeletingAnySource()
    {
        WriteSegment(1);
        WriteSegment(2);
        WriteSegment(3);
        SaveAnchor(1);
        SegmentReplacementManifest.CommitReplacement(_tempDir, 2, [1, 3]);
        SegmentReplacementManifest.CommitReplacement(_tempDir, 3, [2]);
        var manifest = SegmentReplacementManifest.LoadForRoot(_tempDir);
        Assert.False(manifest.CoversCheckpointSegment(_tempDir, 1));
        Assert.Throws<InvalidDataException>(() => SegmentManager.Open(_tempDir,
            new SegmentReaderOptions { MemoryMappedFileThresholdBytes = 0 }));
        Assert.True(File.Exists(SegPath(1)));
        Assert.True(File.Exists(SegPath(2)));
        using var exclusive = File.Open(SegPath(3), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(exclusive.Length > 0);
    }

    [Fact]
    public void UnreadableFinalReplacement_StillUsesValidCommittedIntermediate()
    {
        WriteSegment(1);
        WriteSegment(2);
        WriteSegment(3);
        SaveAnchor(1);
        SegmentReplacementManifest.CommitReplacement(_tempDir, 2, [1]);
        SegmentReplacementManifest.CommitReplacement(_tempDir, 3, [2]);
        File.Delete(SegPath(1));
        CorruptIndexReservedByte(SegPath(3));
        var manifest = SegmentReplacementManifest.LoadForRoot(_tempDir);
        using var manager = SegmentManager.Open(_tempDir);
        Assert.Equal(2, Assert.Single(manager.Readers).Header.SegmentId);
        Assert.True(manifest.CoversCheckpointSegment(_tempDir, 1, opened: manager));
        Assert.False(File.Exists(SegPath(3)));
    }

    [Fact]
    public void CorruptCheckpoint_ConservativePruneKeepsProofUntilAnchorIsKnown()
    {
        WriteSegment(1);
        WriteSegment(2);
        WriteSegment(3);
        SaveAnchor(1);
        SegmentReplacementManifest.CommitReplacement(_tempDir, 2, [1]);
        SegmentReplacementManifest.CommitReplacement(_tempDir, 3, [2]);
        File.Delete(SegPath(1));
        File.Delete(SegPath(2));
        string path = WalSegmentLayout.CheckpointPath(TsdbPaths.WalDir(_tempDir));
        byte[] bytes = File.ReadAllBytes(path);
        bytes[48] ^= 1;
        File.WriteAllBytes(path, bytes);
        Assert.Null(WalCheckpointFile.TryLoad(path));
        SegmentReplacementManifest.RecordPendingReplacement(_tempDir, 9, [3]);
        var manifest = SegmentReplacementManifest.LoadForRoot(_tempDir);
        Assert.True(manifest.CoversCheckpointSegment(_tempDir, 1));
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void CommittedChainEndingInExplicitDrop_CoversCheckpointAfterPrune()
    {
        WriteSegment(1);
        WriteSegment(2);
        SaveAnchor(1);
        SegmentReplacementManifest.CommitReplacement(_tempDir, 2, [1]);
        SegmentReplacementManifest.CommitDroppedSegments(_tempDir, [2]);
        File.Delete(SegPath(1));
        File.Delete(SegPath(2));
        SegmentReplacementManifest.RecordPendingReplacement(_tempDir, 8, [7]);
        var manifest = SegmentReplacementManifest.LoadForRoot(_tempDir);
        Assert.True(manifest.CoversCheckpointSegment(_tempDir, 1));
        Assert.False(manifest.CoversCheckpointSegment(_tempDir, 7));
        using var manager = SegmentManager.Open(_tempDir);
        Assert.Empty(manager.Readers);
    }

    private void SaveAnchor(long id)
        => WalCheckpointFile.Save(WalSegmentLayout.CheckpointPath(TsdbPaths.WalDir(_tempDir)),
            new WalCheckpointState(1, id, new FileInfo(SegPath(id)).Length, DateTime.UtcNow.Ticks));

    private static void CorruptIndexReservedByte(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        var footer = MemoryMarshal.Read<SegmentFooter>(
            bytes.AsSpan(bytes.Length - FormatSizes.SegmentFooterSize));
        bytes[checked((int)footer.IndexOffset + 40)] ^= 0x01;
        File.WriteAllBytes(path, bytes);
    }
}
