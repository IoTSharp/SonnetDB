using SonnetDB.Kv;
using Xunit;

namespace SonnetDB.Core.Tests.Kv;

/// <summary>验证后台过期扫描的页边界、续扫回绕及管理器读锁隔离。</summary>
public sealed class KvExpirationMaintenanceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sonnetdb-expiration-maintenance-" + Guid.NewGuid().ToString("N"));
    private static KvOptions Options => KvOptions.Default with
    {
        AutoCheckpointEnabled = false,
        SyncWalOnEveryWrite = false,
        ExpirerEnabled = false,
        CleanupEnabled = false
    };

    private static KvOptions LsmOptions => Options with { StorageEngine = KvStorageEngine.Lsm };

    /// <summary>LSM 点查、统计、手动和后台清理都只检查过期元数据，不复制内存表中的大值。</summary>
    [Fact]
    public void LsmExpirationMetadataDoesNotCopyLargeValues()
    {
        using var kv = KvKeyspace.Open("large", _root, LsmOptions);
        var expiry = DateTimeOffset.UtcNow.AddDays(1);
        byte[] payload = new byte[2 * 1024 * 1024];
        kv.Put("blob", payload, expiry);
        long sequence = kv.LastSequence;
        long before = GC.GetAllocatedBytesForCurrentThread();
        KvTtlResult ttl = kv.GetTimeToLive("blob", expiry.AddTicks(-1));
        KvExpirationStats stats = kv.GetExpirationStats(expiry);
        int manual = kv.CleanExpired(expiry.AddTicks(-1));
        int background = kv.CleanExpiredMaintenance(expiry.AddTicks(-1), 1, CancellationToken.None);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < payload.Length, $"过期元数据读取分配了 {allocated} 字节。");
        Assert.Equal(new KvTtlResult(1, expiry), ttl);
        Assert.Equal(new KvExpirationStats(1, 0, 1, 1, null), stats);
        Assert.Equal(0, manual);
        Assert.Equal(0, background);
        Assert.Equal(sequence, kv.LastSequence);
    }

    /// <summary>后台扫描与提交之间允许并发写入，不能删除已续期或以相同到期时间重写的新版本。</summary>
    [Theory(Timeout = 15000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LsmMaintenanceRechecksConcurrentReplacement(bool renew)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var kv = KvKeyspace.Open("renew", _root, LsmOptions);
        var expiry = DateTimeOffset.UtcNow.AddDays(1);
        kv.Put("key", [1], expiry);
        kv.Compact();
        using var snapshot = kv.AcquireReadSnapshot();
        using var scanned = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        kv.LsmExpirationScannedTestHook = () =>
        {
            scanned.Set();
            resume.Wait(deadline.Token);
        };
        var cleanup = Task.Run(() => kv.CleanExpiredMaintenance(expiry, 1, deadline.Token), deadline.Token);
        try
        {
            Assert.True(scanned.Wait(TimeSpan.FromSeconds(5), deadline.Token));
            if (renew)
                Assert.True(kv.ExpireAt("key", expiry.AddDays(1), deadline.Token));
            else
                Assert.True(kv.Set("key"u8, [2], KvSetCondition.Always, expiry, deadline.Token).Applied);
        }
        finally
        {
            resume.Set();
            await cleanup.WaitAsync(TimeSpan.FromSeconds(5));
            kv.LsmExpirationScannedTestHook = null;
        }
        Assert.Equal(0, await cleanup);
        Assert.Equal(new byte[] { 1 }, snapshot.GetEntry("key"u8)!.Value.ToArray());
        Assert.Equal(new byte[] { renew ? (byte)1 : (byte)2 }, kv.Get("key"));
        Assert.Equal(renew ? expiry.AddDays(1) : expiry, kv.GetEntry("key")!.ExpiresAtUtc);
    }

    /// <summary>清空后写入的同名记录不属于旧扫描页，也不能沿用该页末尾位置。</summary>
    [Fact]
    public void LsmMaintenanceDiscardsStalePageAfterClear()
    {
        using var kv = KvKeyspace.Open("clear", _root, LsmOptions);
        var expiry = DateTimeOffset.UtcNow.AddDays(1);
        kv.Put("z", [1], expiry);
        kv.LsmExpirationScannedTestHook = () =>
        {
            kv.Clear();
            kv.Put("a", [2], expiry);
            kv.Put("z", [3], expiry);
        };
        Assert.Equal(0, kv.CleanExpiredMaintenance(expiry, 1, CancellationToken.None));
        kv.LsmExpirationScannedTestHook = null;
        Assert.Equal(1, kv.CleanExpiredMaintenance(expiry, 1, CancellationToken.None));
        Assert.Null(kv.Get("a"));
        Assert.Equal(new byte[] { 3 }, kv.Get("z"));
    }

    /// <summary>清空前已提交的非空游标不能推迟新代前缀的过期清理。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LsmMaintenanceStartsAtFirstKeyOfNewGenerationAfterClear(bool shared)
    {
        using var budget = new KvDiskReadBudget(4);
        using var store = shared ? KvLsmStore.Open(Path.Combine(_root, "store"), LsmOptions, budget) : null;
        using var kv = store is null
            ? KvKeyspace.Open("cursor", _root, LsmOptions)
            : KvKeyspace.OpenShared("cursor", Path.Combine(_root, "cursor"), store, store.Create("cursor"), LsmOptions, budget);
        var expiry = DateTimeOffset.UtcNow.AddDays(1);
        kv.Put("z", [1], expiry);
        kv.Put("zz", [2], expiry);
        Assert.Equal(1, kv.CleanExpiredMaintenance(expiry, 1, CancellationToken.None));
        Assert.Null(kv.Get("z"));
        Assert.Equal(new byte[] { 2 }, kv.Get("zz"));

        kv.Clear();
        kv.Put("a", [3], expiry);
        kv.Put("zz", [4], expiry);
        Assert.Equal(1, kv.CleanExpiredMaintenance(expiry, 1, CancellationToken.None));
        Assert.Null(kv.Get("a"));
        Assert.Equal(new byte[] { 4 }, kv.Get("zz"));
        Assert.Equal(1, kv.CleanExpiredMaintenance(expiry, 1, CancellationToken.None));
        Assert.Null(kv.Get("zz"));
    }

    /// <summary>扫描完成后取消不得删除或推进游标，重试仍从原位置开始，尾部清理后可回绕。</summary>
    [Fact]
    public void LsmMaintenanceCancellationPreservesCursorAndReopenState()
    {
        var expiry = DateTimeOffset.UtcNow.AddDays(1);
        using (var kv = KvKeyspace.Open("retry", _root, LsmOptions))
        {
            kv.Put("b", [1], expiry);
            kv.Put("c", [2], expiry);
            kv.Compact();
            long sequence = kv.LastSequence;
            using var canceled = new CancellationTokenSource();
            kv.LsmExpirationScannedTestHook = canceled.Cancel;
            Assert.ThrowsAny<OperationCanceledException>(() => kv.CleanExpiredMaintenance(expiry, 1, canceled.Token));
            kv.LsmExpirationScannedTestHook = null;
            Assert.Equal(sequence, kv.LastSequence);
            Assert.Equal(2, kv.Count);
            Assert.Equal(1, kv.CleanExpiredMaintenance(expiry, 1, CancellationToken.None));
            Assert.Null(kv.Get("b"));
            kv.Put("a", [3], expiry);
            Assert.Equal(1, kv.CleanExpiredMaintenance(expiry, 1, CancellationToken.None));
            Assert.Null(kv.Get("c"));
            Assert.Equal(0, kv.CleanExpiredMaintenance(expiry, 1, CancellationToken.None));
            Assert.Equal(1, kv.CleanExpiredMaintenance(expiry, 1, CancellationToken.None));
        }
        using var reopened = KvKeyspace.Open("retry", _root, LsmOptions);
        Assert.Equal(0, reopened.Count);
    }

    /// <summary>共享实例中扫描和复核均须使用逻辑前缀，保留其他库的同名记录。</summary>
    [Fact]
    public void LsmMaintenanceRechecksOnlyItsLogicalKeyspace()
    {
        using var budget = new KvDiskReadBudget(4);
        using var store = KvLsmStore.Open(Path.Combine(_root, "store"), LsmOptions, budget);
        using var a = KvKeyspace.OpenShared("a", Path.Combine(_root, "a"), store, store.Create("a"), LsmOptions, budget);
        using var b = KvKeyspace.OpenShared("b", Path.Combine(_root, "b"), store, store.Create("b"), LsmOptions, budget);
        var expiry = DateTimeOffset.UtcNow.AddDays(1);
        a.Put("key", [1], expiry);
        b.Put("key", [2], expiry);
        long sequence = b.LastSequence;
        a.LsmExpirationScannedTestHook = () => a.Put("live", [3], expiry.AddDays(1));
        Assert.Equal(1, a.CleanExpiredMaintenance(expiry, 1, CancellationToken.None));
        Assert.Null(a.Get("key"));
        Assert.Equal(new KvExpirationStats(1, 1, 0, 1, expiry.AddDays(1)), a.GetExpirationStats(expiry));
        Assert.Equal(new byte[] { 2 }, b.Get("key"));
        Assert.Equal(sequence, b.LastSequence);
        Assert.Equal(1, b.CleanExpired(expiry));
        Assert.Equal(1, a.Count);
    }

    /// <summary>大量无 TTL 磁盘条目不能把一次后台清理变为全表扫描，后续页仍能清除尾部和回绕项。</summary>
    [Fact]
    [Trait("KvEngine", "LegacyOnly")]
    public void MaintenanceBoundsScanAndEventuallyReachesExpiredTailAndWraparound()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var kv = KvKeyspace.Open("objects", _root, Options);
        var expiry = DateTimeOffset.UtcNow.AddDays(1);
        for (int index = 0; index < 9000; index++)
        {
            deadline.Token.ThrowIfCancellationRequested();
            kv.Put($"item:{index:D6}", [1]);
        }
        kv.Put("z-expired", [2], expiry);
        kv.Compact();
        int visited = 0;
        kv.ConfigureSnapshotDiskScanTestHooks(null, _ => visited++);
        Assert.Equal(0, kv.CleanExpiredMaintenance(expiry.AddSeconds(1), 1024, deadline.Token));
        Assert.InRange(visited, 1, 4097);
        int removed = 0;
        for (int round = 0; round < 16 && removed == 0; round++)
        {
            deadline.Token.ThrowIfCancellationRequested();
            removed += kv.CleanExpiredMaintenance(expiry.AddSeconds(1), 1024, deadline.Token);
        }
        Assert.Equal(1, removed);
        Assert.Null(kv.Get("z-expired"));
        kv.Put("a-wrapped", [3], expiry);
        removed = 0;
        for (int round = 0; round < 16 && removed == 0; round++)
        {
            deadline.Token.ThrowIfCancellationRequested();
            removed += kv.CleanExpiredMaintenance(expiry.AddSeconds(1), 1024, deadline.Token);
        }
        Assert.Equal(1, removed);
        Assert.NotNull(kv.Get("item:000000"));
    }

    /// <summary>清理一个库时其它已打开库可立即取得，管理器不会覆盖整个维护周期持锁。</summary>
    [Fact(Timeout = 15000)]
    [Trait("KvEngine", "LegacyOnly")]
    public async Task MaintenanceDoesNotHoldManagerLockAcrossKeyspaceScan()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var manager = new KvKeyspaceManager(_root, Options);
        var first = manager.Open("first");
        first.Put("key", [1]);
        first.Compact();
        var second = manager.Open("second");
        second.Put("live", [2]);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        first.ConfigureSnapshotDiskScanTestHooks(() =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("test scan release");
        }, null);
        var maintenance = Task.Run(() => manager.CleanExpiredOpenedMaintenance(DateTimeOffset.UtcNow, 1024, deadline.Token));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));
            var reopened = await Task.Run(() => manager.Open("second")).WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Same(second, reopened);
            Assert.Equal(new byte[] { 2 }, reopened.Get("live"));
        }
        finally
        {
            release.Set();
            await maintenance.WaitAsync(TimeSpan.FromSeconds(5));
            first.ConfigureSnapshotDiskScanTestHooks(null, null);
        }
    }

    /// <summary>调用方取消时不推进清理或删除条目，公开手动清理合同保持有效。</summary>
    [Fact]
    public void CancellationDoesNotDeleteAndManualCleanupKeepsItsContract()
    {
        using var kv = KvKeyspace.Open("cancel", _root, Options);
        var expiry = DateTimeOffset.UtcNow.AddDays(1);
        kv.Put("expired", [1], expiry);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => kv.CleanExpiredMaintenance(expiry.AddSeconds(1), 1, canceled.Token));
        Assert.NotNull(kv.Get("expired"));
        Assert.Equal(1, kv.CleanExpired(expiry.AddSeconds(1), 1));
    }

    /// <summary>只回收本测试创建且已关闭的独占目录。</summary>
    public void Dispose()
    {
        var root = Path.GetFullPath(_root);
        if (Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
            && Path.GetFileName(root).StartsWith("sonnetdb-expiration-maintenance-", StringComparison.Ordinal)
            && Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }
}
