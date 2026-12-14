using System.Text;
using SonnetDB.Kv;
using SonnetDB.Kv.Lsm;
using Xunit;

namespace SonnetDB.Core.Tests.Kv.Lsm;

public sealed class KvLsmCompactionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sndb-kv-compact-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    /// <summary>使用临时路径核对本机文件系统查询，目录可含非 ASCII 字符。</summary>
    [Fact]
    public void CompactionFreeSpace_UsesActualDirectoryAndReportsMissingPath()
    {
        string directory = Directory.CreateDirectory(Path.Combine(_root, "独立卷", "sst")).FullName;
        Assert.True(KvSstFreeSpace.GetAvailableBytes(directory) >= 0);
        Assert.ThrowsAny<IOException>(() => KvSstFreeSpace.GetAvailableBytes(Path.Combine(directory, "missing")));
    }

    /// <summary>尚未刷出的内容仍扣减额度，正好用到保留线合法，超出一个字节就拒绝。</summary>
    [Fact]
    public void CompactionFreeSpace_ChargesBufferedWritesAndChecksFreshReadings()
    {
        var options = SmallOptions(background: true);
        Assert.Throws<ArgumentOutOfRangeException>(() => (options with { MinBackgroundCompactionFreeBytes = -1 }).Validate());
        long free = 110;
        var budget = new KvCompactionOutputBudget(0, 100, _ => free);
        budget.BeforeCreate(_root);
        budget.Reserve(7);
        budget.Reserve(3);
        Assert.Throws<InvalidOperationException>(() => budget.Reserve(1));
        Assert.True(budget.SpaceRejected);
        var changing = new KvCompactionOutputBudget(0, 100, _ => free);
        changing.BeforeCreate(_root);
        changing.Reserve(1);
        free = 101;
        Assert.Throws<InvalidOperationException>(() => changing.Reserve(2));
        var disabled = new KvCompactionOutputBudget(10, 0, _ => throw new IOException());
        disabled.BeforeCreate(_root);
        disabled.Reserve(10);
    }

    /// <summary>首次拒绝不创建输出，空间恢复后同一输入可以通过延迟调度自行完成。</summary>
    [Fact]
    public void CompactionFreeSpace_RetriesAfterLowSpaceWithoutNewWrites()
    {
        using var scheduler = new KvLsmBackgroundScheduler(1, 1);
        using var published = new ManualResetEventSlim();
        string? target = null;
        int probes = 0;
        var options = SmallOptions(background: true) with
        {
            Scheduler = scheduler,
            Compaction = new KvCompactionOptions { Level0CompactionTrigger = 2 },
            MinBackgroundCompactionFreeBytes = 8192,
            CompactionAvailableBytesTestHook = directory =>
            {
                target = directory;
                return Interlocked.Increment(ref probes) == 1 ? 8191 : long.MaxValue;
            },
            TestHook = phase =>
            {
                if (phase == KvLsmEnginePhase.CompactionAfterManifestCommit)
                    published.Set();
            },
        };
        using var engine = KvLsmEngine.Open(_root, options);
        engine.Apply([Put("a", "old")]);
        engine.Flush();
        engine.Apply([Put("a", "new")]);
        engine.Flush();
        Assert.True(published.Wait(TimeSpan.FromSeconds(8)));
        DrainScheduler(scheduler);
        Assert.Equal(KvLsmPaths.SstDirectory(_root), target);
        Assert.Equal(1, engine.BackgroundCompactionSpaceRejections);
        Assert.Equal(0, engine.BackgroundCompactionOutputRejections);
        Assert.Equal(1, engine.GetStats().CompactionCount);
        Assert.False(engine.IsFaulted);
        Assert.Equal("new", Text(engine.Get("a"u8)!.Value));
    }

    /// <summary>L0 停写后只在写入仍有需求且冷却到期时重试，先回收退避期间解锁的旧文件。</summary>
    [Fact]
    public void CompactionFreeSpace_StalledWriteRearmsExhaustedRetriesAndReapsReleasedSnapshot()
    {
        using var scheduler = new KvLsmBackgroundScheduler(1, 1);
        long ticks = 0;
        string? pinnedFile = null;
        var options = SmallOptions(background: true) with
        {
            Scheduler = scheduler,
            Level0StopWritesTrigger = 2,
            Compaction = new KvCompactionOptions { Level0CompactionTrigger = 2 },
            MinBackgroundCompactionFreeBytes = 1024,
            CompactionTickCount = () => Volatile.Read(ref ticks),
            CompactionAvailableBytesTestHook = _ => File.Exists(pinnedFile) ? 0 : long.MaxValue,
            WriteBackpressureTimeout = TimeSpan.FromSeconds(2),
        };
        using (var engine = KvLsmEngine.Open(_root, options))
        {
            engine.Apply([Put("a", "pinned")]);
            engine.Flush();
            pinnedFile = Assert.Single(SstFiles());
            using var snapshot = engine.AcquireSnapshot();
            engine.CompactAll();
            engine.Apply([Put("a", "old")]);
            engine.Flush();
            engine.Apply([Put("a", "new")]);
            engine.Flush();
            DrainScheduler(scheduler);
            Assert.Equal(1, engine.BackgroundCompactionSpaceRejections);

            // 维护门释放时重排后台作业，由测试时钟依次推进三次自动退避。
            void ResumeAt(long time)
            {
                using (engine.EnterMaintenancePause())
                    Volatile.Write(ref ticks, time);
                DrainScheduler(scheduler);
            }
            ResumeAt(1000);
            ResumeAt(3000);
            ResumeAt(7000);
            Assert.Equal(4, engine.BackgroundCompactionSpaceRejections);
            Assert.Equal("pinned", Text(snapshot.Get("a"u8)!.Value));
            Assert.True(File.Exists(pinnedFile));

            ResumeAt(15000);
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            Assert.Throws<OperationCanceledException>(() => engine.Apply([Put("b", "canceled")], canceled.Token));
            DrainScheduler(scheduler);
            Assert.Equal(4, engine.BackgroundCompactionSpaceRejections);
            var timeout = Assert.Throws<IOException>(() => engine.Apply([Put("b", "timeout")]));
            Assert.True(KvAtomicBatchErrors.IsRetryableCheckpointPressure(timeout));
            DrainScheduler(scheduler);
            Assert.Equal(5, engine.BackgroundCompactionSpaceRejections);
            Assert.Null(engine.Get("b"u8));
            Assert.True(File.Exists(pinnedFile));
            snapshot.Dispose();
            Volatile.Write(ref ticks, 23000);
            engine.Apply([Put("c", "resumed")]);
            Assert.False(File.Exists(pinnedFile));
            Assert.Equal(5, engine.BackgroundCompactionSpaceRejections);
            Assert.Equal("new", Text(engine.Get("a"u8)!.Value));
            Assert.False(engine.IsFaulted);
        }
        using var reopened = KvLsmEngine.Open(_root, SmallOptions(background: false));
        Assert.Equal("resumed", Text(reopened.Get("c"u8)!.Value));
        Assert.Null(reopened.Get("b"u8));
        Assert.Equal("new", Text(reopened.Get("a"u8)!.Value));
    }

    /// <summary>磁盘空间充足但作业输出额度不足时，L0 停写也不能唤醒同一版本反复写出。</summary>
    [Fact]
    public void CompactionFreeSpace_StalledWriteDoesNotRearmOutputBudgetRejection()
    {
        using var scheduler = new KvLsmBackgroundScheduler(1, 1);
        long ticks = 0;
        using var engine = KvLsmEngine.Open(_root, SmallOptions(background: true) with
        {
            Scheduler = scheduler,
            Level0StopWritesTrigger = 2,
            Compaction = new KvCompactionOptions { Level0CompactionTrigger = 2 },
            MinBackgroundCompactionFreeBytes = 1024,
            MaxBackgroundCompactionOutputBytes = 1,
            CompactionTickCount = () => Volatile.Read(ref ticks),
            CompactionAvailableBytesTestHook = _ => long.MaxValue,
            WriteBackpressureTimeout = TimeSpan.FromMilliseconds(200),
        });
        engine.Apply([Put("a", "old")]);
        engine.Flush();
        engine.Apply([Put("a", "new")]);
        engine.Flush();
        DrainScheduler(scheduler);
        Assert.Equal(1, engine.BackgroundCompactionOutputRejections);
        Volatile.Write(ref ticks, 60_000);
        var timeout = Assert.Throws<IOException>(() => engine.Apply([Put("b", "timeout")]));
        Assert.True(KvAtomicBatchErrors.IsRetryableCheckpointPressure(timeout));
        DrainScheduler(scheduler);
        Assert.Equal(1, engine.BackgroundCompactionOutputRejections);
        Assert.Equal(0, engine.BackgroundCompactionSpaceRejections);
        engine.CompactAll();
        engine.Apply([Put("b", "resumed")]);
        Assert.Equal("new", Text(engine.Get("a"u8)!.Value));
        Assert.Equal("resumed", Text(engine.Get("b"u8)!.Value));
    }

    /// <summary>首个输出文件改名后，第二个输出写入时可用空间骤降；本作业全部输出回收。</summary>
    [Fact]
    public void CompactionFreeSpace_MidJobRejectionPreservesInputsAndReturnsPool()
    {
        using var scheduler = new KvLsmBackgroundScheduler(1, 1);
        var pool = new KvSharedCompactionOutputPool(64 * 1024);
        int renamed = 0;
        int secondaryProbes = 0;
        var options = SmallOptions(background: true) with
        {
            Scheduler = scheduler,
            SharedCompactionPool = pool,
            Compaction = new KvCompactionOptions { Level0CompactionTrigger = 2, TargetFileSizeBytes = 1024 },
            MinBackgroundCompactionFreeBytes = 1024,
            CompactionAvailableBytesTestHook = _ => Volatile.Read(ref renamed) >= 3
                && Interlocked.Increment(ref secondaryProbes) > 2 ? 1024 : long.MaxValue,
            SstWriterOptions = new KvSstWriterOptions
            {
                BlockSize = 1024,
                IoTestHook = (phase, _, _, _) =>
                {
                    if (phase == KvMigrationIoPhase.AfterReplace)
                        Interlocked.Increment(ref renamed);
                },
            },
        };
        string value = new('v', 4096);
        using var engine = KvLsmEngine.Open(_root, options);
        engine.Apply([Put("a", value)]);
        engine.Flush();
        engine.Apply([Put("b", value)]);
        engine.Flush();
        DrainScheduler(scheduler);
        Assert.Equal(3, Volatile.Read(ref renamed));
        Assert.Equal(2, SstFiles().Length);
        Assert.Empty(Directory.GetFiles(KvLsmPaths.SstDirectory(_root), "*.tmp"));
        Assert.Equal(0, pool.ReservedBytes);
        Assert.True(engine.BackgroundCompactionSpaceRejections >= 1);
        Assert.Equal(0, engine.GetStats().CompactionCount);
        Assert.Equal(value, Text(engine.Get("a"u8)!.Value));
        Assert.Equal(value, Text(engine.Get("b"u8)!.Value));
        engine.Apply([Put("c", "still writable")]);
        Assert.False(engine.IsFaulted);
    }

    /// <summary>无法探测磁盘时保留真实 I/O 故障，不转换为可重试的余额不足。</summary>
    [Fact]
    public void CompactionFreeSpace_ProbeFailureRetainsOriginalFault()
    {
        using (var initial = KvLsmEngine.Open(_root, SmallOptions(background: false)))
        {
            initial.Apply([Put("a", "v1")]);
            initial.Flush();
            initial.Apply([Put("a", "v2")]);
            initial.Flush();
        }
        using var scheduler = new KvLsmBackgroundScheduler(1, 1);
        var error = new IOException("space probe unavailable");
        using var engine = KvLsmEngine.Open(_root, SmallOptions(background: true) with
        {
            Scheduler = scheduler,
            MinBackgroundCompactionFreeBytes = long.MaxValue,
            CompactionAvailableBytesTestHook = _ => throw error,
            Compaction = new KvCompactionOptions { Level0CompactionTrigger = 2 },
        });
        DrainScheduler(scheduler);
        Assert.Same(error, engine.Fault);
        Assert.Equal(0, engine.BackgroundCompactionSpaceRejections);
    }

    /// <summary>同一组配置的副本复用额度，独立配置按值相等且各自隔离。</summary>
    [Fact]
    public void SharedCompaction_OptionsPreserveValueEqualityAndPoolOwnership()
    {
        Assert.Null(KvOptions.Default.SharedCompactionPool);
        Assert.Throws<ArgumentOutOfRangeException>(() => new KvOptions { MaxSharedBackgroundCompactionOutputBytes = -1 });
        var first = new KvOptions { MaxSharedBackgroundCompactionOutputBytes = 8192 };
        var second = new KvOptions { MaxSharedBackgroundCompactionOutputBytes = 8192 };
        var copy = first with { MaxSharedBackgroundCompactionOutputBytes = 8192, MaxBackgroundCompactionOutputBytes = 4096 };
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.NotSame(first.SharedCompactionPool, second.SharedCompactionPool);
        Assert.Same(first.SharedCompactionPool, copy.SharedCompactionPool);
        Assert.NotSame(first.SharedCompactionPool, (first with { MaxSharedBackgroundCompactionOutputBytes = 16384 }).SharedCompactionPool);
        Assert.Null((first with { MaxSharedBackgroundCompactionOutputBytes = 0 }).SharedCompactionPool);
        using var budget = new KvDiskReadBudget(copy);
        var engineOptions = KvLsmKeyspaceBackend.CreateEngineOptions(copy, budget);
        Assert.Same(first.SharedCompactionPool, engineOptions.SharedCompactionPool);
        var request = new KvSharedCompactionOutputPool.Request(engineOptions.SharedCompactionPool!, 4096, () => { });
        Assert.True(request.TryReserve());
        Assert.Equal(4096, first.SharedCompactionPool!.ReservedBytes);
        Assert.Equal(0, second.SharedCompactionPool!.ReservedBytes);
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        request.Finish();
    }

    /// <summary>原子预留、队首优先、重复排队、排队撤销和关闭中作业的延迟释放。</summary>
    [Fact]
    public void SharedCompaction_FifoCancellationAndCloseReleaseExactlyOnce()
    {
        var pool = new KvSharedCompactionOutputPool(10);
        int signals = 0;
        var active = new KvSharedCompactionOutputPool.Request(pool, 6, () => { });
        var head = new KvSharedCompactionOutputPool.Request(pool, 0, () => { });
        var tail = new KvSharedCompactionOutputPool.Request(pool, 4, () => signals++);
        Assert.True(active.TryReserve());
        Assert.False(head.TryReserve());
        Assert.False(head.TryReserve());
        Assert.False(tail.TryReserve());
        Assert.Equal(2, pool.Waiters);
        Assert.Equal(1, head.Deferrals);
        Assert.Equal(10, head.Bytes);
        head.Close();
        Assert.Equal(1, signals);
        Assert.True(tail.TryReserve());
        Assert.Equal(10, pool.ReservedBytes);
        Assert.Equal(0, pool.Waiters);
        active.Close();
        Assert.Equal(10, pool.ReservedBytes);
        active.Finish();
        active.Finish();
        Assert.Equal(4, pool.ReservedBytes);
        Assert.False(active.TryReserve());
        tail.Finish();
        Assert.Equal(0, pool.ReservedBytes);
    }

    /// <summary>一个引擎持有全部额度时其他引擎可以刷盘并返回。排队方关闭撤回，剩余作业由释放通知唤醒。</summary>
    [Fact]
    public void SharedCompaction_EnginesWithdrawOnDisposeAndResumeAfterPublication()
    {
        using var firstLane = new KvLsmBackgroundScheduler(1, 1);
        using var otherLane = new KvLsmBackgroundScheduler(1, 1);
        using var ready = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var pool = new KvSharedCompactionOutputPool(8192);
        var options = SmallOptions(background: true) with
        {
            Scheduler = otherLane,
            SharedCompactionPool = pool,
            Compaction = new KvCompactionOptions { Level0CompactionTrigger = 2 },
        };
        using var first = KvLsmEngine.Open(Path.Combine(_root, "first"), options with
        {
            Scheduler = firstLane,
            TestHook = phase =>
            {
                if (phase == KvLsmEnginePhase.CompactionAfterOutputsWritten)
                {
                    ready.Set();
                    if (!finish.Wait(TimeSpan.FromSeconds(15)))
                        throw new TimeoutException("等待首个合并发布超时。");
                }
            },
        });
        using var canceled = KvLsmEngine.Open(Path.Combine(_root, "cancel"), options);
        using var other = KvLsmEngine.Open(Path.Combine(_root, "other"), options);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        void Trigger(KvLsmEngine engine)
        {
            engine.Apply([Put("a", "old")], deadline.Token);
            engine.Flush(deadline.Token);
            engine.Apply([Put("a", "new")], deadline.Token);
            engine.Flush(deadline.Token);
        }
        try
        {
            Trigger(first);
            Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
            Trigger(canceled);
            DrainScheduler(otherLane);
            Trigger(other);
            DrainScheduler(otherLane);
            Assert.Equal(8192, other.SharedCompactionReservedBytes);
            Assert.Equal(2, other.SharedCompactionWaiters);
            Assert.Equal(1, other.SharedCompactionDeferrals);
            Assert.Equal(0, other.GetStats().CompactionCount);
            Assert.Equal("new", Text(other.Get("a"u8)!.Value));
            canceled.Dispose();
            Assert.Equal(1, pool.Waiters);
        }
        finally
        {
            finish.Set();
        }
        DrainScheduler(firstLane);
        DrainScheduler(otherLane);
        Assert.Equal(0, pool.Waiters);
        Assert.Equal(0, pool.ReservedBytes);
        Assert.Equal(1, first.GetStats().CompactionCount);
        Assert.Equal(1, other.GetStats().CompactionCount);
        Assert.Equal(0, other.BackgroundCompactionOutputRejections);
        Assert.Equal("new", Text(other.Get("a"u8)!.Value));
    }

    /// <summary>共享总额小于单作业上限时以总额为准，输出超额后不占用额度。</summary>
    [Fact]
    public void SharedCompaction_SmallerPoolCapsOutputAndReleasesAfterRejection()
    {
        using var scheduler = new KvLsmBackgroundScheduler(1, 1);
        var pool = new KvSharedCompactionOutputPool(1);
        var options = SmallOptions(background: true) with
        {
            Scheduler = scheduler,
            MaxBackgroundCompactionOutputBytes = 4096,
            SharedCompactionPool = pool,
            Compaction = new KvCompactionOptions { Level0CompactionTrigger = 2 },
        };
        using var engine = KvLsmEngine.Open(_root, options);
        engine.Apply([Put("a", "old")]);
        engine.Flush();
        engine.Apply([Put("a", "new")]);
        engine.Flush();
        DrainScheduler(scheduler);
        Assert.Equal(1, engine.BackgroundCompactionOutputRejections);
        Assert.Equal(0, pool.ReservedBytes);
        Assert.Equal(0, pool.Waiters);
        Assert.Equal("new", Text(engine.Get("a"u8)!.Value));
        engine.CompactAll();
        Assert.Equal(1, engine.GetStats().CompactionCount);
    }

    /// <summary>同一作业的第二个 SST 超额时清理全部未发布文件。同版本不重复写，输入改变后重新调度。</summary>
    [Fact]
    public void BackgroundOutputBudget_RejectsAcrossFiles_CleansAndRetriesOnNewVersion()
    {
        using var scheduler = new KvLsmBackgroundScheduler(1, 1);
        int renamed = 0;
        var options = SmallOptions(background: true) with
        {
            Scheduler = scheduler,
            MaxBackgroundCompactionOutputBytes = 6144,
            Compaction = new KvCompactionOptions { Level0CompactionTrigger = 2, TargetFileSizeBytes = 1024 },
            SstWriterOptions = new KvSstWriterOptions
            {
                BlockSize = 1024,
                SyncDirectory = false,
                IoTestHook = (phase, _, _, _) =>
                {
                    if (phase == KvMigrationIoPhase.AfterReplace)
                        Interlocked.Increment(ref renamed);
                },
            },
        };
        string large = new('x', 4096);
        using (var engine = KvLsmEngine.Open(_root, options))
        {
            engine.Apply([Put("a", large)]);
            engine.Flush();
            engine.Apply([Put("b", large)]);
            engine.Flush();
            DrainScheduler(scheduler);
            Assert.False(engine.IsFaulted);
            Assert.Equal(1, engine.BackgroundCompactionOutputRejections);
            Assert.Equal(3, Volatile.Read(ref renamed)); // 两次刷盘及本作业首个已改名的输出。
            Assert.Equal(2, SstFiles().Length);
            Assert.Empty(Directory.GetFiles(KvLsmPaths.SstDirectory(_root), "*.tmp"));
            Assert.Equal(2, engine.GetStats().FileCountByLevel[0]);
            Assert.Equal(0, engine.GetStats().CompletedCompactionOutputBytes);
            Assert.Equal(large, Text(engine.Get("a"u8)!.Value));
            Assert.Equal(large, Text(engine.Get("b"u8)!.Value));

            engine.EnterMaintenancePause().Dispose(); // 显式重复调度同一版输入。
            DrainScheduler(scheduler);
            Assert.Equal(1, engine.BackgroundCompactionOutputRejections);
            Assert.Equal(3, Volatile.Read(ref renamed));

            using var snapshot = engine.AcquireSnapshot();
            engine.Apply([Put("b", "small")]);
            engine.Flush();
            DrainScheduler(scheduler);
            Assert.Equal(0, engine.GetStats().FileCountByLevel[0]);
            Assert.InRange(engine.GetStats().CompletedCompactionOutputBytes, 4096L, options.MaxBackgroundCompactionOutputBytes);
            Assert.Equal(large, Text(snapshot.Get("b"u8)!.Value));
        }
        using var reopened = KvLsmEngine.Open(_root, options);
        Assert.Equal(0, reopened.BackgroundCompactionOutputRejections);
        Assert.Equal(large, Text(reopened.Get("a"u8)!.Value));
        Assert.Equal("small", Text(reopened.Get("b"u8)!.Value));
    }

    /// <summary>限制只作用于后台输出，已有 SST 仍可重开，手动全量合并可恢复推进。</summary>
    [Fact]
    public void BackgroundOutputBudget_ReopenAndManualCompactionRemainAvailable()
    {
        using var scheduler = new KvLsmBackgroundScheduler(1, 1);
        var options = SmallOptions(background: true) with
        {
            Scheduler = scheduler,
            MaxBackgroundCompactionOutputBytes = 1,
            Compaction = new KvCompactionOptions { Level0CompactionTrigger = 2 },
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => (options with { MaxBackgroundCompactionOutputBytes = -1 }).Validate());
        using (var engine = KvLsmEngine.Open(_root, options))
        {
            engine.Apply([Put("a", "v1")]);
            engine.Flush();
            engine.Apply([Put("a", "v2")]);
            engine.Flush();
            DrainScheduler(scheduler);
            Assert.Equal(1, engine.BackgroundCompactionOutputRejections);
            Assert.Equal(0, engine.GetStats().CompactionCount);
        }
        using var reopened = KvLsmEngine.Open(_root, options);
        DrainScheduler(scheduler);
        Assert.Equal(1, reopened.BackgroundCompactionOutputRejections);
        Assert.Equal("v2", Text(reopened.Get("a"u8)!.Value));
        reopened.CompactAll();
        Assert.True(reopened.GetStats().CompletedCompactionOutputBytes > 1);
        Assert.Equal("v2", Text(reopened.Get("a"u8)!.Value));
    }

    /// <summary>配置额度不能把真实写 I/O 故障误报为超限。</summary>
    [Fact]
    public void BackgroundOutputBudget_RealWriteFailureStillFaultsEngine()
    {
        // 先用高水位写出两个输入，重开后才触发合并，避免注入点与刷盘返回路径竞争。
        using (var initial = KvLsmEngine.Open(_root, SmallOptions(background: false)))
        {
            initial.Apply([Put("a", "v1")]);
            initial.Flush();
            initial.Apply([Put("a", "v2")]);
            initial.Flush();
        }
        using var scheduler = new KvLsmBackgroundScheduler(1, 1);
        var fault = new IOException("injected compaction failure");
        var options = SmallOptions(background: true) with
        {
            Scheduler = scheduler,
            MaxBackgroundCompactionOutputBytes = 1024 * 1024,
            Compaction = new KvCompactionOptions { Level0CompactionTrigger = 2 },
            SstWriterOptions = new KvSstWriterOptions
            {
                IoTestHook = (phase, _, _, _) =>
                {
                    if (phase == KvMigrationIoPhase.BeforeWrite)
                        throw fault;
                },
            },
        };
        using var engine = KvLsmEngine.Open(_root, options);
        DrainScheduler(scheduler);
        Assert.Same(fault, engine.Fault);
        Assert.Equal(0, engine.BackgroundCompactionOutputRejections);
        Assert.Throws<InvalidOperationException>(() => engine.Apply([Put("b", "bad")]));
    }

    private static void DrainScheduler(KvLsmBackgroundScheduler scheduler)
    {
        // 单工作线程的两条队列各追加一个屏障，确保已完成的刷盘排出的合并也已退出。
        using var flushed = new ManualResetEventSlim();
        scheduler.ScheduleFlush(flushed.Set);
        Assert.True(flushed.Wait(TimeSpan.FromSeconds(5)));
        using var compacted = new ManualResetEventSlim();
        scheduler.ScheduleCompaction(compacted.Set);
        Assert.True(compacted.Wait(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticCompaction_BoundsLevel0_KeepsLevelInvariants_AndPreservesData(bool background)
    {
        var options = SmallOptions(background);
        var expected = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var random = new Random(3);
        using (KvLsmEngine engine = KvLsmEngine.Open(_root, options))
        {
            for (int i = 0; i < 25_000; i++)
            {
                string key = $"k{random.Next(0, 6_000):D5}";
                if (random.Next(8) == 0)
                {
                    engine.Apply([KvBatchMutation.Delete(Bytes(key))]);
                    expected.Remove(key);
                }
                else
                {
                    string value = $"v{i}" + new string('x', 60);
                    engine.Apply([Put(key, value)]);
                    expected[key] = value;
                }
            }
            engine.Flush();
            WaitForCompactionIdle(engine, options);

            KvLsmEngineStats stats = engine.GetStats();
            Assert.True(stats.CompactionCount > 0);
            Assert.True(stats.FileCountByLevel[0] < options.Compaction.Level0CompactionTrigger, $"L0={stats.FileCountByLevel[0]}");
            Assert.True(stats.FileCountByLevel.Skip(1).Sum() > 1, "expected multiple files below L0");
            AssertLevelInvariants(engine);
            AssertMatches(engine, expected);
        }

        using KvLsmEngine reopened = KvLsmEngine.Open(_root, options);
        AssertLevelInvariants(reopened);
        AssertMatches(reopened, expected);
    }

    /// <summary>
    /// 请求读取预算占满且没有排队名额时，flush 后的新表打开与 compaction 输入读取都走维护通道：
    /// 请求过载不能让后台维护失败并把引擎置为 faulted（只读）。
    /// </summary>
    [Fact]
    public void CompactAll_WhileRequestReadBudgetSaturated_UsesMaintenanceLane()
    {
        using var budget = new KvDiskReadBudget(maxConcurrentReads: 1, maxQueuedReads: 0, readWaitTimeout: TimeSpan.Zero);
        using KvLsmEngine engine = KvLsmEngine.Open(_root, SmallOptions(background: false) with { ReadBudget = budget });
        for (int round = 0; round < 3; round++)
        {
            for (int i = 0; i < 500; i++)
                engine.Apply([Put($"k{i:D4}", $"r{round}")]);
            engine.Flush();
        }

        using (budget.Acquire(CancellationToken.None))
        {
            Assert.Throws<SonnetDB.Exceptions.KvReadOverloadedException>(() => budget.Acquire(CancellationToken.None).Dispose());
            for (int i = 0; i < 500; i++)
                engine.Apply([Put($"k{i:D4}", "r3")]);
            engine.Flush();
            engine.CompactAll();
            Assert.Null(engine.Fault);
            Assert.Equal(0, budget.MaintenanceActiveReads);
        }

        Assert.Equal(0, engine.GetStats().FileCountByLevel.Take(KvVersion.LevelCount - 1).Sum());
        Assert.Equal("r3", Text(engine.Get(Bytes("k0499"))!.Value));
    }

    [Fact]
    public void CompactAll_KeepsOnlyNewestLiveVersions_AndDropsTombstones()
    {
        using KvLsmEngine engine = KvLsmEngine.Open(_root, SmallOptions(background: false));
        for (int round = 0; round < 3; round++)
        {
            for (int i = 0; i < 2_000; i++)
                engine.Apply([Put($"k{i:D4}", $"r{round}")]);
            engine.Flush();
        }
        for (int i = 0; i < 2_000; i += 2)
            engine.Apply([KvBatchMutation.Delete(Bytes($"k{i:D4}"))]);

        engine.CompactAll();

        (long entries, long deletions) = CountEntries(engine);
        Assert.Equal(1_000, entries);
        Assert.Equal(0, deletions);
        KvLsmEngineStats stats = engine.GetStats();
        Assert.Equal(0, stats.FileCountByLevel.Take(KvVersion.LevelCount - 1).Sum());
        Assert.Null(engine.Get(Bytes("k0000")));
        Assert.Equal("r2", Text(engine.Get(Bytes("k0001"))!.Value));
    }

    [Fact]
    public void TombstoneAboveOlderData_IsKeptUntilItReachesTheBaseLevel()
    {
        var options = SmallOptions(background: false);
        using KvLsmEngine engine = KvLsmEngine.Open(_root, options);
        engine.Apply([Put("victim", "old"), Put("other", "x")]);
        engine.CompactAll(); // 数据进入 L6

        engine.Apply([KvBatchMutation.Delete(Bytes("victim"))]);
        for (int i = 0; i < options.Compaction.Level0CompactionTrigger; i++)
        {
            engine.Apply([Put($"filler{i}", "f")]);
            engine.Flush(); // 触发 L0→L1：victim 仍在 L6，墓碑必须保留
        }

        Assert.Null(engine.Get(Bytes("victim")));
        Assert.True(CountEntries(engine).Deletions >= 1);

        engine.CompactAll();
        Assert.Null(engine.Get(Bytes("victim")));
        Assert.Equal(0, CountEntries(engine).Deletions);
    }

    [Fact]
    public void ExpiredEntries_AreDroppedOnlyAfterTheirDeadline_AndPinnedSnapshotsStillSeeThem()
    {
        long clock = 50;
        var options = SmallOptions(background: false) with { UtcNowTicks = () => Volatile.Read(ref clock) };
        using KvLsmEngine engine = KvLsmEngine.Open(_root, options);
        engine.Apply([Put("ttl", "soon", expires: 100), Put("forever", "x")]);

        engine.CompactAll();
        Assert.Equal(2, CountEntries(engine).Entries);

        using KvLsmSnapshot pinned = engine.AcquireSnapshot(new DateTimeOffset(60, TimeSpan.Zero));
        Volatile.Write(ref clock, 200);
        engine.CompactAll();
        Assert.Equal(1, CountEntries(engine).Entries);

        Assert.Equal("soon", Text(pinned.Get(Bytes("ttl"))!.Value));
        using KvLsmSnapshot later = engine.AcquireSnapshot(new DateTimeOffset(200, TimeSpan.Zero));
        Assert.Null(later.Get(Bytes("ttl")));
    }

    [Fact]
    public void SnapshotPinsInputFiles_UntilReleased()
    {
        using KvLsmEngine engine = KvLsmEngine.Open(_root, SmallOptions(background: false));
        for (int i = 0; i < 500; i++)
            engine.Apply([Put($"k{i:D3}", "before")]);
        engine.Flush();
        string[] before = SstFiles();

        KvLsmSnapshot snapshot = engine.AcquireSnapshot();
        for (int i = 0; i < 500; i++)
            engine.Apply([Put($"k{i:D3}", "after")]);
        engine.CompactAll();

        Assert.All(before, file => Assert.True(File.Exists(file), file));
        Assert.Equal("before", Text(snapshot.Get(Bytes("k123"))!.Value));
        using (KvSnapshotIterator iterator = snapshot.CreateIterator())
        {
            snapshot.Dispose();
            iterator.SeekToFirst();
            Assert.Equal("before", Text(iterator.Value));
        }

        engine.Apply([Put("trigger", "x")]);
        engine.Flush();
        Assert.All(before, file => Assert.False(File.Exists(file), file));
        Assert.Equal("after", Text(engine.Get(Bytes("k123"))!.Value));
    }

    [Theory]
    [InlineData((int)KvLsmEnginePhase.CompactionAfterOutputsWritten)]
    [InlineData((int)KvLsmEnginePhase.CompactionAfterManifestCommit)]
    public void CrashDuringCompaction_ReopenKeepsDataAndRemovesLeftovers(int phaseValue)
    {
        var phase = (KvLsmEnginePhase)phaseValue;
        bool armed = false;
        var options = SmallOptions(background: false) with
        {
            TestHook = p => { if (armed && p == phase) throw new IOException("injected crash"); },
        };
        var expected = new SortedDictionary<string, string>(StringComparer.Ordinal);
        using (KvLsmEngine engine = KvLsmEngine.Open(_root, options))
        {
            for (int round = 0; round < 3; round++)
            {
                for (int i = 0; i < 800; i++)
                {
                    engine.Apply([Put($"k{i:D3}", $"r{round}")]);
                    expected[$"k{i:D3}"] = $"r{round}";
                }
                engine.Flush();
            }
            armed = true;
            Assert.Throws<IOException>(() => engine.CompactAll());
            Assert.True(engine.IsFaulted);
        }

        using KvLsmEngine reopened = KvLsmEngine.Open(_root, SmallOptions(background: false));
        AssertMatches(reopened, expected);
        using var lease = new VersionLease(reopened);
        var live = lease.Version.AllFiles.Select(static f => f.FileNumber).ToHashSet();
        Assert.All(SstFiles(), file =>
        {
            Assert.True(KvLsmPaths.TryParseSstFileName(Path.GetFileName(file), out long number));
            Assert.Contains(number, live);
        });
    }

    [Fact]
    public void BlockCache_ServesRepeatedReadsAndRespectsCapacity()
    {
        var cache = new KvBlockCache(64 * 1024);
        using (KvLsmEngine engine = KvLsmEngine.Open(_root, SmallOptions(background: false) with { BlockCache = cache }))
        {
            for (int i = 0; i < 3_000; i++)
                engine.Apply([Put($"k{i:D4}", new string('v', 100))]);
            engine.CompactAll();

            long missesBefore = cache.Misses;
            for (int i = 0; i < 50; i++)
                Assert.NotNull(engine.Get(Bytes("k1500")));
            Assert.True(cache.Hits >= 49, $"hits={cache.Hits}");
            Assert.True(cache.Misses - missesBefore <= 1);

            using KvLsmSnapshot snapshot = engine.AcquireSnapshot();
            using KvSnapshotIterator iterator = snapshot.CreateIterator();
            int count = 0;
            for (iterator.SeekToFirst(); iterator.Valid; iterator.MoveNext())
                count++;
            Assert.Equal(3_000, count);
        }

        Assert.True(cache.UsageBytes <= cache.CapacityBytes);
        Assert.True(cache.Evictions > 0);
    }

    [Fact]
    public void LevelIterator_TraversesManyFilesInBothDirections()
    {
        var options = SmallOptions(background: false) with
        {
            Compaction = SmallOptions(false).Compaction with { TargetFileSizeBytes = 4 * 1024 },
        };
        using KvLsmEngine engine = KvLsmEngine.Open(_root, options);
        var keys = Enumerable.Range(0, 2_000).Select(static i => $"k{i:D4}").ToList();
        foreach (string key in keys)
            engine.Apply([Put(key, key)]);
        engine.CompactAll();
        Assert.True(engine.GetStats().FileCountByLevel[KvVersion.LevelCount - 1] > 5);

        using KvLsmSnapshot snapshot = engine.AcquireSnapshot();
        using KvSnapshotIterator iterator = snapshot.CreateIterator();
        var forward = new List<string>();
        for (iterator.SeekToFirst(); iterator.Valid; iterator.MoveNext())
            forward.Add(Text(iterator.Key));
        Assert.Equal(keys, forward);
        var backward = new List<string>();
        for (iterator.SeekToLast(); iterator.Valid; iterator.MovePrev())
            backward.Add(Text(iterator.Key));
        backward.Reverse();
        Assert.Equal(keys, backward);

        iterator.SeekForPrev(Bytes("k1000~"));
        Assert.Equal("k1000", Text(iterator.Key));
        iterator.MoveNext();
        Assert.Equal("k1001", Text(iterator.Key));
        iterator.Seek(Bytes("k0999~"));
        Assert.Equal("k1000", Text(iterator.Key));
        iterator.MovePrev();
        Assert.Equal("k0999", Text(iterator.Key));
    }

    private static KvLsmEngineOptions SmallOptions(bool background)
        => new()
        {
            BackgroundFlush = background,
            WriteBufferBytes = 64 * 1024,
            SyncWalOnEveryWrite = false,
            MaxImmutableMemTables = 4,
            Level0StopWritesTrigger = 12,
            SstWriterOptions = new KvSstWriterOptions { BlockSize = 1024, SyncDirectory = false },
            Compaction = new KvCompactionOptions
            {
                Level0CompactionTrigger = 4,
                MaxBytesForLevelBase = 256 * 1024,
                LevelSizeMultiplier = 4,
                TargetFileSizeBytes = 64 * 1024,
            },
        };

    private static void WaitForCompactionIdle(KvLsmEngine engine, KvLsmEngineOptions options)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            KvLsmEngineStats stats = engine.GetStats();
            bool levelsOk = Enumerable.Range(1, KvVersion.LevelCount - 2)
                .All(level => stats.BytesByLevel[level] <= options.Compaction.TargetBytes(level));
            if (stats.ImmutableMemTables == 0 && stats.FileCountByLevel[0] < options.Compaction.Level0CompactionTrigger && levelsOk)
                return;
            Thread.Sleep(20);
        }
        Assert.Fail("background compaction did not settle in time");
    }

    private static void AssertLevelInvariants(KvLsmEngine engine)
    {
        KvVersion version = engine.AcquireCurrentVersion();
        try
        {
            for (int level = 1; level < KvVersion.LevelCount; level++)
            {
                IReadOnlyList<KvLsmFileMetadata> files = version.Files(level);
                for (int i = 1; i < files.Count; i++)
                {
                    Assert.True(
                        KvInternalKey.UserKey(files[i - 1].LargestKey).SequenceCompareTo(KvInternalKey.UserKey(files[i].SmallestKey)) < 0,
                        $"L{level} files #{files[i - 1].FileNumber} and #{files[i].FileNumber} share or overlap user keys");
                }
            }
        }
        finally
        {
            version.Release();
        }
    }

    private static void AssertMatches(KvLsmEngine engine, SortedDictionary<string, string> expected)
    {
        using KvLsmSnapshot snapshot = engine.AcquireSnapshot();
        var actual = new List<string>();
        using (KvSnapshotIterator iterator = snapshot.CreateIterator())
        {
            for (iterator.SeekToFirst(); iterator.Valid; iterator.MoveNext())
                actual.Add(Text(iterator.Key) + "=" + Text(iterator.Value));
        }
        Assert.Equal(expected.Select(static p => p.Key + "=" + p.Value), actual);
        foreach ((string key, string value) in expected.Take(300))
            Assert.Equal(value, Text(snapshot.Get(Bytes(key))!.Value));
    }

    private (long Entries, long Deletions) CountEntries(KvLsmEngine engine)
    {
        KvVersion version = engine.AcquireCurrentVersion();
        try
        {
            long entries = 0;
            long deletions = 0;
            foreach (KvLsmFileMetadata file in version.AllFiles)
            {
                using KvSstReader reader = KvSstReader.Open(KvLsmPaths.SstPath(_root, file.FileNumber));
                entries += reader.Properties.EntryCount;
                deletions += reader.Properties.DeletionCount;
            }
            return (entries, deletions);
        }
        finally
        {
            version.Release();
        }
    }

    private string[] SstFiles() => Directory.GetFiles(KvLsmPaths.SstDirectory(_root), "*" + KvSstFormat.FileExtension);

    private static KvBatchMutation Put(string key, string value, long? expires = null)
        => new(Bytes(key), Bytes(value), expires is null ? null : new DateTimeOffset(expires.Value, TimeSpan.Zero));

    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);

    private static string Text(ReadOnlySpan<byte> value) => Encoding.UTF8.GetString(value);

    private static string Text(ReadOnlyMemory<byte> value) => Encoding.UTF8.GetString(value.Span);

    private sealed class VersionLease(KvLsmEngine engine) : IDisposable
    {
        internal KvVersion Version { get; } = engine.AcquireCurrentVersion();

        public void Dispose() => Version.Release();
    }
}
