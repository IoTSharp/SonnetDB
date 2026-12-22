using SonnetMQ;
using Xunit;

namespace SonnetDB.Core.Tests.Mq;

/// <summary>验证可靠组位点保护在普通消费、受信确认、日志恢复、裁剪和实例快照之间保持一致。</summary>
public sealed class SonnetMqReliableConsumerTests : IDisposable
{
    private const string Topic = "events.measurement";
    private const string Group = "receiver";
    private readonly string _root = Directory.CreateTempSubdirectory("smq-protected-").FullName;

    private SonnetMqOptions Options(SonnetMqOpenMode mode = SonnetMqOpenMode.Directory) => new()
    {
        Path = Path.Combine(_root, mode == SonnetMqOpenMode.SingleFile ? "events.log" : "store"),
        OpenMode = mode,
        RetentionInterval = TimeSpan.Zero,
        MaxDeliveryAttempts = 1,
        FlushOnPublish = false,
        SyncOnPublish = false,
        TrimAcknowledgedMessages = false
    };

    /// <summary>普通组不受影响，保护只在精确登记位置生效，原 ACK、NACK、重置和强制裁剪均不能越过可靠组。</summary>
    [Theory]
    [InlineData(SonnetMqOpenMode.Directory)]
    [InlineData(SonnetMqOpenMode.SingleFile)]
    public void ReliableConsumer_RejectsUnverifiedPositionChangesAcrossRestarts(SonnetMqOpenMode mode)
    {
        var options = Options(mode);
        using (var store = SonnetMqStore.Open(options))
        {
            Assert.False(store.IsReliableConsumer(Topic, Group));
            Assert.Throws<InvalidOperationException>(() => store.EnableReliableConsumer(Topic, Group, 0));
            store.PublishMany(Topic, [new(new byte[] { 1 }), new(new byte[] { 2 }), new(new byte[] { 3 })]);
            Assert.Throws<InvalidOperationException>(() => store.EnableReliableConsumer(Topic, Group, 0));
            Assert.Equal(0, store.EnsureConsumerGroup(Topic, Group));
            Assert.Throws<InvalidOperationException>(() => store.AckReliable(Topic, Group, 0, 0));
            Assert.Throws<InvalidOperationException>(() => store.EnableReliableConsumer(Topic, Group, 1));
            Assert.False(store.IsReliableConsumer(Topic, Group));
            Assert.Equal(0, store.EnableReliableConsumer(Topic, Group, 0));
            Assert.Equal(0, store.EnableReliableConsumer(Topic, Group, 0));
            AssertProtected(store, 0);
            Assert.Equal(3, store.Ack(Topic, "other", long.MaxValue));
            Assert.False(store.IsReliableConsumer(Topic, "other"));
            Assert.Equal(0, store.ResetConsumerOffset(Topic, "other", SonnetMqOffsetResetMode.Earliest));
        }

        using (var reopened = SonnetMqStore.Open(options))
        {
            AssertProtected(reopened, 0);
            Assert.Throws<ArgumentOutOfRangeException>(() => reopened.AckReliable(Topic, Group, 0, long.MaxValue));
            Assert.Throws<ArgumentOutOfRangeException>(() => reopened.AckReliable(Topic, Group, 0, 3));
            Assert.Equal(2, reopened.AckReliable(Topic, Group, 0, 1));
            Assert.Throws<InvalidOperationException>(() => reopened.AckReliable(Topic, Group, 0, 2));
            Assert.Throws<ArgumentOutOfRangeException>(() => reopened.AckReliable(Topic, Group, 2, 1));
            AssertProtected(reopened, 2);
        }

        using var restored = SonnetMqStore.Open(options);
        AssertProtected(restored, 2);
        Assert.Equal(3, restored.AckReliable(Topic, Group, 2, 2));
        Assert.Empty(restored.Pull(Topic, Group, 1));
        Assert.Equal(3, restored.Publish(Topic, [4]));
        AssertProtected(restored, 3);
    }

    private static void AssertProtected(SonnetMqStore store, long next)
    {
        Assert.True(store.IsReliableConsumer(Topic, Group));
        Assert.Equal(next, store.EnsureConsumerGroup(Topic, Group));
        Assert.Throws<ArgumentException>(() => store.Ack(Topic, Group, long.MaxValue));
        Assert.Throws<ArgumentException>(() => store.Nack(Topic, Group, next));
        Assert.Throws<ArgumentException>(() => store.ResetConsumerOffset(Topic, Group, SonnetMqOffsetResetMode.Latest));
        Assert.Throws<ArgumentException>(() => store.ResetConsumerOffset(Topic, Group, SonnetMqOffsetResetMode.Earliest));
        Assert.Throws<ArgumentException>(() => store.TombstoneBefore(Topic, next + 1));
        Assert.Equal(next, store.GetStats(Topic).ConsumerOffsets[Group]);
        Assert.Equal(next, Assert.Single(store.Pull(Topic, Group, 1)).Offset);
        Assert.Equal(0, store.GetStats(Topic + ".dlq").NextOffset);
    }

    /// <summary>移除包含原始标记的首段后，在快照和恢复缓存重放中仍保留组标记及最慢可靠组的未确认消息。</summary>
    [Fact]
    public void ReliableConsumer_RetentionCheckpointAndSnapshotProtectSlowestPendingGroup()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var options = Options() with
        {
            SegmentMaxBytes = 4096,
            RetentionMaxBytes = 0,
            RecoveryCacheRoot = Path.Combine(_root, "cache"),
            FlushOnPublish = true
        };
        var snapshot = Path.Combine(_root, "snapshot");
        var restored = Path.Combine(_root, "restored");
        using (var store = SonnetMqStore.Open(options))
        {
            store.Publish(Topic, [1]);
            store.EnsureConsumerGroup(Topic, Group);
            store.EnableReliableConsumer(Topic, Group, 0);
            store.AckReliable(Topic, Group, 0, 0);
            store.Publish(Topic, new byte[4096]);
            store.Publish(Topic, new byte[4096]);
            store.TrimRetention();
            Assert.Equal(2, store.GetStats(Topic).MessageCount);
            Assert.False(File.Exists(Path.Combine(options.Path, Convert.ToHexString("events.measurement"u8),
                "00000000000000000000.smqseg")));
            AssertProtected(store, 1);
            Assert.Equal(1, store.EnsureConsumerGroup(Topic, "second"));
            store.EnableReliableConsumer(Topic, "second", 1);
            Assert.Equal(3, store.AckReliable(Topic, "second", 1, 2));
            store.Publish(Topic, new byte[4096]);
            store.TrimRetention();
            Assert.Equal(3, store.GetStats(Topic).MessageCount);
            store.CreateSnapshot(snapshot);
        }
        SonnetMqStore.WarmRecoveryCache(options, timeout.Token);
        using (var reopened = SonnetMqStore.Open(options, timeout.Token))
        {
            AssertProtected(reopened, 1);
            Assert.True(reopened.IsReliableConsumer(Topic, "second"));
            Assert.Equal(3, reopened.GetStats(Topic).ConsumerOffsets["second"]);
        }
        SonnetMqStore.RestoreSnapshot(snapshot, restored);
        using var copy = SonnetMqStore.Open(options with { Path = restored, RecoveryCacheRoot = null }, timeout.Token);
        AssertProtected(copy, 1);
        Assert.True(copy.IsReliableConsumer(Topic, "second"));
        Assert.Equal(3, copy.GetStats(Topic).ConsumerOffsets["second"]);
    }

    /// <summary>可修复的撕裂尾只撤回最后一次未完整确认，仍由先前的启用记录保护原始队首。</summary>
    [Fact]
    public void ReliableConsumer_TornFinalAckDoesNotReleaseTheProtectedGroup()
    {
        var options = Options(SonnetMqOpenMode.SingleFile);
        using (var store = SonnetMqStore.Open(options))
        {
            store.Publish(Topic, [1]);
            store.EnsureConsumerGroup(Topic, Group);
            store.EnableReliableConsumer(Topic, Group, 0);
            store.AckReliable(Topic, Group, 0, 0);
        }
        using (var log = File.OpenWrite(options.Path))
            log.SetLength(log.Length - 1);
        using var restored = SonnetMqStore.Open(options);
        AssertProtected(restored, 0);
    }

    /// <summary>完整但未知的控制类型或损坏的控制摘要均须拒绝打开，不能当作撕裂尾截断。</summary>
    [Theory]
    [InlineData(127)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(0)]
    public void ReliableConsumer_UnknownOrCorruptControlCannotSilentlyBecomeOrdinary(int wrongType)
    {
        var options = Options(SonnetMqOpenMode.SingleFile);
        long start;
        using (var store = SonnetMqStore.Open(options))
        {
            store.Publish(Topic, [1]);
            store.EnsureConsumerGroup(Topic, Group);
            store.Flush(true);
            start = new FileInfo(options.Path).Length;
            store.EnableReliableConsumer(Topic, Group, 0);
        }
        byte[] log = File.ReadAllBytes(options.Path);
        if (wrongType != 0)
            log[start + 6] = checked((byte)wrongType);
        else
            log[^1] ^= 1;
        File.WriteAllBytes(options.Path, log);
        Assert.Throws<InvalidDataException>(() =>
        {
            using var invalid = SonnetMqStore.Open(options);
        });
        Assert.Equal(log, File.ReadAllBytes(options.Path));
    }

    /// <summary>相同队首的两个内部确认并发提交时仅允许一个生效，过时请求需重新核验。</summary>
    [Fact]
    public async Task ReliableConsumer_ConcurrentCommitsCompareAndAdvanceExactlyOnce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var store = SonnetMqStore.Open(Options());
        store.PublishMany(Topic, [new(new byte[] { 1 }), new(new byte[] { 2 }), new(new byte[] { 3 })]);
        store.EnsureConsumerGroup(Topic, Group);
        store.EnableReliableConsumer(Topic, Group, 0);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<long?> Commit(long last)
        {
            await start.Task.WaitAsync(timeout.Token);
            try
            {
                return store.AckReliable(Topic, Group, 0, last);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
        var pending = Task.WhenAll(Commit(0), Commit(1));
        start.SetResult();
        var outcomes = await pending.WaitAsync(timeout.Token);
        var committed = Assert.Single(outcomes, static result => result.HasValue);
        AssertProtected(store, committed!.Value);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        var directory = new DirectoryInfo(_root);
        if (directory.Exists && directory.Name.StartsWith("smq-protected-", StringComparison.Ordinal)
            && directory.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
            directory.Delete(recursive: true);
    }
}
