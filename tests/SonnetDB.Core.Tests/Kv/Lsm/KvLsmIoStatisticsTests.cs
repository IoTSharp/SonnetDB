using SonnetDB.Kv;
using SonnetDB.Kv.Lsm;
using Xunit;

namespace SonnetDB.Core.Tests.Kv.Lsm;

/// <summary>验证 SST、WAL 和版本元数据的会话累计计量与存量、故障及重开的边界。</summary>
public sealed class KvLsmIoStatisticsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sndb-kv-io-stats-" + Guid.NewGuid().ToString("N"));

    /// <summary>累计 flush 与 compaction 大小独立于当前库存；重开只重置计量，不丢数据。</summary>
    [Fact]
    public void CompletedJobs_AccumulateAndResetOnReopen()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using (KvLsmEngine engine = KvLsmEngine.Open(_root, Options()))
        {
            engine.Flush(deadline.Token);
            engine.CompactAll(deadline.Token);
            AssertZero(engine.GetStats());

            engine.Apply([KvBatchMutation.Put("key"u8.ToArray(), "first"u8.ToArray())], deadline.Token);
            long walAfterFirstApply = engine.GetStats().CompletedWalRecordBytes;
            Assert.True(walAfterFirstApply > 0);
            engine.Flush(deadline.Token);
            long firstBytes = engine.GetStats().BytesByLevel.Sum();
            Assert.True(firstBytes > 0);
            Assert.Equal(firstBytes, engine.GetStats().CompletedFlushOutputBytes);

            engine.Apply([KvBatchMutation.Put("key"u8.ToArray(), "second"u8.ToArray())], deadline.Token);
            engine.Flush(deadline.Token);
            KvLsmEngineStats before = engine.GetStats();
            Assert.True(before.CompletedFlushOutputBytes > firstBytes);
            Assert.Equal(before.BytesByLevel.Sum(), before.CompletedFlushOutputBytes);
            engine.CompactAll(deadline.Token);
            KvLsmEngineStats after = engine.GetStats();
            Assert.Equal(before.CompletedFlushOutputBytes, after.CompletedFlushOutputBytes);
            Assert.Equal(before.BytesByLevel.Sum(), after.CompletedCompactionInputBytes);
            Assert.Equal(after.BytesByLevel.Sum(), after.CompletedCompactionOutputBytes);
            Assert.True(after.CompletedFlushOutputBytes + after.CompletedCompactionOutputBytes > after.BytesByLevel.Sum());
            Assert.Equal("second"u8.ToArray(), engine.Get("key"u8, deadline.Token)!.Value.ToArray());

            engine.Clear(deadline.Token);
            KvLsmEngineStats cleared = engine.GetStats();
            Assert.Equal(0, cleared.BytesByLevel.Sum());
            Assert.Equal(after.CompletedFlushOutputBytes, cleared.CompletedFlushOutputBytes);
            Assert.Equal(after.CompletedCompactionOutputBytes, cleared.CompletedCompactionOutputBytes);
            Assert.True(cleared.CompletedWalRecordBytes >= walAfterFirstApply);
            Assert.True(cleared.CompletedManifestBytes >= after.CompletedManifestBytes);
            Assert.True(cleared.CompletedCurrentBytes >= after.CompletedCurrentBytes);
            engine.Apply([KvBatchMutation.Put("retained"u8.ToArray(), "value"u8.ToArray())], deadline.Token);
            engine.Flush(deadline.Token);
        }

        using KvLsmEngine reopened = KvLsmEngine.Open(_root, Options());
        AssertZero(reopened.GetStats());
        Assert.Equal("value"u8.ToArray(), reopened.Get("retained"u8, deadline.Token)!.Value.ToArray());
        Assert.Equal(0, reopened.GetStats().CompletedWalRecordBytes);
    }

    /// <summary>普通 mutation batch 与范围删除 batch 都计入成功追加的 WAL 记录字节。</summary>
    [Fact]
    public void WalRecordBytes_CountsMutationAndRangeBatches()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using KvLsmEngine engine = KvLsmEngine.Open(_root, Options());

        engine.Apply([
            KvBatchMutation.Put("a"u8.ToArray(), "one"u8.ToArray()),
            KvBatchMutation.Put("b"u8.ToArray(), "two"u8.ToArray())], deadline.Token);
        long afterMutation = engine.GetStats().CompletedWalRecordBytes;
        Assert.True(afterMutation > 0);

        engine.DeleteRange("a"u8.ToArray(), "z"u8.ToArray(), deadline.Token);
        long afterRange = engine.GetStats().CompletedWalRecordBytes;
        Assert.True(afterRange > afterMutation);
    }

    /// <summary>正常编辑仅增加 manifest 记录字节，滚动编辑累计完整新 manifest 和新的 CURRENT。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VersionMetadataBytes_MatchCommittedAppendOrRoll(bool rollManifest)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        KvLsmEngineOptions options = Options() with
        {
            VersionSetOptions = rollManifest ? new KvVersionSetOptions { MaxManifestBytes = 1 } : KvVersionSetOptions.Default,
        };
        string currentPath = KvLsmPaths.CurrentPath(_root);
        long manifestBytes = 0;
        long currentBytes = 0;

        using (KvLsmEngine engine = KvLsmEngine.Open(_root, options))
        {
            AssertZero(engine.GetStats());
            for (int round = 0; round < 2; round++)
            {
                string previousManifest = Path.Combine(_root, File.ReadAllText(currentPath).TrimEnd('\n'));
                long previousLength = new FileInfo(previousManifest).Length;
                engine.Apply([KvBatchMutation.Put("key"u8.ToArray(), [(byte)round])], deadline.Token);
                Assert.Equal(manifestBytes, engine.GetStats().CompletedManifestBytes);
                Assert.Equal(currentBytes, engine.GetStats().CompletedCurrentBytes);

                engine.Flush(deadline.Token);
                string currentManifest = Path.Combine(_root, File.ReadAllText(currentPath).TrimEnd('\n'));
                long currentLength = new FileInfo(currentManifest).Length;
                if (rollManifest)
                {
                    Assert.NotEqual(previousManifest, currentManifest);
                    Assert.False(File.Exists(previousManifest));
                    manifestBytes += currentLength;
                    currentBytes += new FileInfo(currentPath).Length;
                }
                else
                {
                    Assert.Equal(previousManifest, currentManifest);
                    Assert.True(currentLength > previousLength);
                    manifestBytes += currentLength - previousLength;
                }

                KvLsmEngineStats stats = engine.GetStats();
                Assert.Equal(manifestBytes, stats.CompletedManifestBytes);
                Assert.Equal(currentBytes, stats.CompletedCurrentBytes);
            }
        }

        using KvLsmEngine reopened = KvLsmEngine.Open(_root, options);
        AssertZero(reopened.GetStats());
        Assert.Equal(new byte[] { 1 }, reopened.Get("key"u8, deadline.Token)!.Value.ToArray());
    }

    /// <summary>失败或返回未知结果的版本编辑不累计到已提交元数据，重开保留已确认的 WAL 写入。</summary>
    [Theory]
    [InlineData(false, (int)KvManifestPhase.AfterRecordWriteBeforeSync)]
    [InlineData(false, (int)KvManifestPhase.AfterRecordSync)]
    [InlineData(true, (int)KvManifestPhase.CurrentTempWritten)]
    [InlineData(true, (int)KvManifestPhase.AfterCurrentSwitch)]
    public void VersionMetadataBytes_ExcludeUnconfirmedVersionEdits(bool rollManifest, int failAt)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        bool faultEnabled = false;
        KvLsmEngineOptions options = Options();
        var versionOptions = options.VersionSetOptions with
        {
            MaxManifestBytes = rollManifest ? 1 : options.VersionSetOptions.MaxManifestBytes,
            TestHook = phase =>
            {
                if (faultEnabled && phase == (KvManifestPhase)failAt)
                    throw new IOException("injected version metadata failure");
            },
        };

        using (KvLsmEngine engine = KvLsmEngine.Open(_root, options with { VersionSetOptions = versionOptions }))
        {
            engine.Apply([KvBatchMutation.Put("key"u8.ToArray(), "value"u8.ToArray())], deadline.Token);
            faultEnabled = true;

            Assert.Throws<IOException>(() => engine.Flush(deadline.Token));
            KvLsmEngineStats stats = engine.GetStats();
            Assert.True(stats.CompletedWalRecordBytes > 0);
            Assert.Equal(0, stats.CompletedManifestBytes);
            Assert.Equal(0, stats.CompletedCurrentBytes);
        }

        using KvLsmEngine reopened = KvLsmEngine.Open(_root, options);
        AssertZero(reopened.GetStats());
        Assert.Equal("value"u8.ToArray(), reopened.Get("key"u8, deadline.Token)!.Value.ToArray());
    }

    /// <summary>
    /// 完整 compaction 释放其输入版本后立即回收旧 SST；重开时只保留当前版本引用的文件。
    /// 此断言只覆盖文件生命周期，不把会话计量解释为完整写放大。
    /// </summary>
    [Fact]
    public void CompactAll_ReleasesInputsAndReclaimsObsoleteSstImmediately()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string[] obsolete;
        using (KvLsmEngine engine = KvLsmEngine.Open(_root, Options()))
        {
            engine.Apply([KvBatchMutation.Put("key"u8.ToArray(), "first"u8.ToArray())], deadline.Token);
            engine.Flush(deadline.Token);
            engine.Apply([KvBatchMutation.Put("key"u8.ToArray(), "second"u8.ToArray())], deadline.Token);
            engine.Flush(deadline.Token);
            obsolete = Directory.GetFiles(Path.Combine(_root, "sst"), "*.SDBKVSST");
            Assert.Equal(2, obsolete.Length);
            engine.CompactAll(deadline.Token);

            Assert.All(obsolete, file => Assert.False(File.Exists(file), file));
            AssertOnlyActiveSstFiles(engine);
            Assert.Equal("second"u8.ToArray(), engine.Get("key"u8, deadline.Token)!.Value.ToArray());
        }

        using KvLsmEngine reopened = KvLsmEngine.Open(_root, Options());
        Assert.All(obsolete, file => Assert.False(File.Exists(file), file));
        AssertOnlyActiveSstFiles(reopened);
        Assert.Equal("second"u8.ToArray(), reopened.Get("key"u8, deadline.Token)!.Value.ToArray());
    }

    /// <summary>
    /// 快照合法固定旧版本时旧 SST 必须保留；释放快照后下一次维护清理才回收它。
    /// </summary>
    [Fact]
    public void CompactAll_RetainsPinnedInputsUntilSnapshotRelease()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string[] pinnedFiles;
        using (KvLsmEngine engine = KvLsmEngine.Open(_root, Options()))
        {
            engine.Apply([KvBatchMutation.Put("key"u8.ToArray(), "first"u8.ToArray())], deadline.Token);
            engine.Flush(deadline.Token);
            pinnedFiles = Directory.GetFiles(Path.Combine(_root, "sst"), "*.SDBKVSST");
            Assert.NotEmpty(pinnedFiles);

            using (KvLsmSnapshot snapshot = engine.AcquireSnapshot())
            {
                engine.Apply([KvBatchMutation.Put("key"u8.ToArray(), "second"u8.ToArray())], deadline.Token);
                engine.Flush(deadline.Token);
                engine.CompactAll(deadline.Token);

                Assert.All(pinnedFiles, file => Assert.True(File.Exists(file), file));
                Assert.Equal("first"u8.ToArray(), snapshot.Get("key"u8, deadline.Token)!.Value.ToArray());
            }

            engine.CompactAll(deadline.Token);
            Assert.All(pinnedFiles, file => Assert.False(File.Exists(file), file));
            AssertOnlyActiveSstFiles(engine);
            Assert.Equal("second"u8.ToArray(), engine.Get("key"u8, deadline.Token)!.Value.ToArray());
        }

        using KvLsmEngine reopened = KvLsmEngine.Open(_root, Options());
        Assert.All(pinnedFiles, file => Assert.False(File.Exists(file), file));
        AssertOnlyActiveSstFiles(reopened);
        Assert.Equal("second"u8.ToArray(), reopened.Get("key"u8, deadline.Token)!.Value.ToArray());
    }

    /// <summary>仅修改层号的 trivial move 仍增加作业次数，但不能重复累计输入或输出字节。</summary>
    [Fact]
    public void TrivialMoves_DoNotCountFileBytesAgain()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using KvLsmEngine engine = KvLsmEngine.Open(_root, Options() with
        {
            Compaction = new KvCompactionOptions { Level0CompactionTrigger = 2, MaxBytesForLevelBase = 1024 },
        });
        byte[] value = new byte[8192];
        new Random(42).NextBytes(value);
        for (int round = 0; round < 2; round++)
        {
            deadline.Token.ThrowIfCancellationRequested();
            engine.Apply([KvBatchMutation.Put("key"u8.ToArray(), value)], deadline.Token);
            engine.Flush(deadline.Token);
        }
        KvLsmEngineStats stats = engine.GetStats();
        Assert.True(stats.CompactionCount > 1, "Expected an L0 rewrite followed by a trivial move.");
        Assert.Equal(stats.CompletedFlushOutputBytes, stats.CompletedCompactionInputBytes);
        Assert.Equal(stats.BytesByLevel.Sum(), stats.CompletedCompactionOutputBytes);
        Assert.Equal(value, engine.Get("key"u8, deadline.Token)!.Value.ToArray());
    }

    /// <summary>输出已生成但作业失败的 SST 不计入成功指标；重开恢复仍保留确认写。</summary>
    [Theory]
    [InlineData((int)KvLsmEnginePhase.FlushAfterSstWritten)]
    [InlineData((int)KvLsmEnginePhase.FlushAfterManifestCommit)]
    [InlineData((int)KvLsmEnginePhase.CompactionAfterOutputsWritten)]
    [InlineData((int)KvLsmEnginePhase.CompactionAfterManifestCommit)]
    public void FailedJob_DoesNotCountAsCompleted(int failAtValue)
    {
        var failAt = (KvLsmEnginePhase)failAtValue;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        bool compaction = failAt is KvLsmEnginePhase.CompactionAfterOutputsWritten or KvLsmEnginePhase.CompactionAfterManifestCommit;
        using (KvLsmEngine engine = KvLsmEngine.Open(_root, Options() with
        {
            TestHook = phase => { if (phase == failAt) throw new IOException("injected job failure"); },
        }))
        {
            engine.Apply([KvBatchMutation.Put("key"u8.ToArray(), "value"u8.ToArray())], deadline.Token);
            if (compaction)
            {
                engine.Flush(deadline.Token);
                Assert.Throws<IOException>(() => engine.CompactAll(deadline.Token));
                Assert.True(engine.GetStats().CompletedFlushOutputBytes > 0);
            }
            else
            {
                Assert.Throws<IOException>(() => engine.Flush(deadline.Token));
                Assert.Equal(0, engine.GetStats().CompletedFlushOutputBytes);
            }
            Assert.Equal(0, engine.GetStats().CompletedCompactionInputBytes);
            Assert.Equal(0, engine.GetStats().CompletedCompactionOutputBytes);
        }
        using KvLsmEngine reopened = KvLsmEngine.Open(_root, Options());
        AssertZero(reopened.GetStats());
        Assert.Equal("value"u8.ToArray(), reopened.Get("key"u8, deadline.Token)!.Value.ToArray());
    }

    /// <summary>取消在取得 flush 许可前终止作业；已成功追加的 WAL 记录仍保留计量，之后仍可完整刷盘。</summary>
    [Fact]
    public void CancelledFlush_DoesNotCountUntilCompleted()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using KvLsmEngine engine = KvLsmEngine.Open(_root, Options());
        engine.Apply([KvBatchMutation.Put("key"u8.ToArray(), "value"u8.ToArray())], deadline.Token);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => engine.Flush(cancelled.Token));
        Assert.True(engine.GetStats().CompletedWalRecordBytes > 0);
        Assert.Equal(0, engine.GetStats().CompletedFlushOutputBytes);
        Assert.Equal(0, engine.GetStats().CompletedCompactionInputBytes);
        Assert.Equal(0, engine.GetStats().CompletedCompactionOutputBytes);
        engine.Flush(deadline.Token);
        Assert.True(engine.GetStats().CompletedFlushOutputBytes > 0);
    }

    private static KvLsmEngineOptions Options() => new()
    {
        BackgroundFlush = false,
        SyncWalOnEveryWrite = true,
        Compaction = new KvCompactionOptions { Level0CompactionTrigger = 20 },
    };

    private void AssertOnlyActiveSstFiles(KvLsmEngine engine)
    {
        KvVersion version = engine.AcquireCurrentVersion();
        try
        {
            string[] active = version.AllFiles
                .Select(file => KvLsmPaths.SstPath(_root, file.FileNumber)).Order(StringComparer.Ordinal).ToArray();
            string[] physical = Directory.GetFiles(Path.Combine(_root, "sst"), "*.SDBKVSST")
                .Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(active, physical);
        }
        finally
        {
            version.Release();
        }
    }

    private static void AssertZero(KvLsmEngineStats stats)
    {
        Assert.Equal(0, stats.CompletedFlushOutputBytes);
        Assert.Equal(0, stats.CompletedCompactionInputBytes);
        Assert.Equal(0, stats.CompletedCompactionOutputBytes);
        Assert.Equal(0, stats.CompletedWalRecordBytes);
        Assert.Equal(0, stats.CompletedManifestBytes);
        Assert.Equal(0, stats.CompletedCurrentBytes);
    }

    /// <summary>只删除本测试拥有的数据目录。</summary>
    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
