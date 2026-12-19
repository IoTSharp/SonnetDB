using System.Text;
using SonnetDB.Storage;
using SonnetMQ;
using Xunit;

namespace SonnetDB.Core.Tests.Mq;

public sealed class SonnetMqRecoveryCacheTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("smq-recovery-").FullName;
    private const string Topic = "db.telemetry";

    private SonnetMqOptions Options => new()
    {
        Path = Path.Combine(_root, "data"),
        RecoveryCacheRoot = Path.Combine(_root, "cache"),
        TrimAcknowledgedMessages = false,
        SegmentMaxBytes = 256,
        OffsetIndexStride = 3,
        RetentionInterval = TimeSpan.Zero,
    };

    private string[] Sources => Directory.GetFiles(Path.Combine(Options.Path,
        Convert.ToHexString(Encoding.UTF8.GetBytes(Topic))), "*.smqseg").Order(StringComparer.Ordinal).ToArray();

    private string Cache => Path.Combine(Options.RecoveryCacheRoot!, "mq");

    private static async Task<bool> HasIdentity(string first)
    {
        if (OperatingSystem.IsLinux())
            await Task.Delay(2100);
        using var handle = File.OpenHandle(first);
        return ImmutableFileIdentity.TryGetFingerprint(handle, new byte[32]);
    }

    [Fact]
    public async Task Warmup_DoesNotOpenOwnerOrRepairActiveSegment()
    {
        using var owner = SonnetMqStore.Open(Options);
        owner.Publish(Topic, new byte[128]);
        owner.Publish(Topic, new byte[128]);
        var paths = Sources;
        Assert.Equal(2, paths.Length);
        bool supported = await HasIdentity(paths[0]);
        Assert.Equal(supported ? 1 : 0, SonnetMqStore.WarmRecoveryCache(Options));
        Assert.Equal(2, owner.Publish(Topic, new byte[128]));
        Assert.Equal(3, owner.GetStats(Topic).NextOffset);
        owner.Dispose();
        using var reopened = SonnetMqStore.Open(Options);
        Assert.Equal(supported ? 1 : 0, reopened.RecoveryCacheHits);
        Assert.Equal([0L, 1L, 2L], reopened.Pull(Topic, 0, 3).Select(x => x.Offset));
    }

    [Fact]
    public async Task CachedRanges_PreserveAnchorsGroupsDedupAndDeadLetters()
    {
        var options = Options with { SegmentMaxBytes = 512, MaxDeliveryAttempts = 2 };
        var publish = new SonnetMqPublishOptions(new Dictionary<string, string> { ["message-id"] = "设备-1" });
        using (var store = SonnetMqStore.Open(options))
        {
            store.PublishMany(Topic, Enumerable.Range(0, 7).Select(i => new SonnetMqPublishEntry(new byte[] { (byte)i })).ToArray());
            Assert.Equal(7, store.Publish(Topic, "id"u8, publish));
            Assert.Equal(1, store.TombstoneBefore(Topic, 1));
            store.Ack(Topic, "confirmed", 5);
            store.ResetConsumerOffset(Topic, "confirmed", SonnetMqOffsetResetMode.Explicit, 3);
            store.Nack(Topic, "failed", 1, "retry");
            store.PublishMany(Topic, Enumerable.Range(8, 11).Select(i => new SonnetMqPublishEntry(new byte[] { (byte)i })).ToArray());
            Assert.True(store.Nack(Topic, "failed", 1, "无效").DeadLettered);
            store.Nack(Topic, "pending", 1, "pending");
            store.PublishMany(Topic, Enumerable.Range(19, 14).Select(i => new SonnetMqPublishEntry(new byte[] { (byte)i })).ToArray());
        }
        bool supported = await HasIdentity(Sources[0]);
        int ready = SonnetMqStore.WarmRecoveryCache(options with { MessageIdDeduplicationWindow = 0 });
        if (supported)
            Assert.True(ready > 1);
        using var restored = SonnetMqStore.Open(options);
        Assert.Equal(ready, restored.RecoveryCacheHits);
        Assert.Equal(7, restored.Publish(Topic, "other"u8, publish));
        Assert.Equal(3, restored.GetStats(Topic).ConsumerOffsets["confirmed"]);
        Assert.Equal(2, restored.GetStats(Topic).ConsumerOffsets["failed"]);
        var diagnostics = restored.GetDiagnostics(Topic);
        Assert.Equal(1, diagnostics.PendingRedeliveryCount);
        Assert.Equal(1, diagnostics.DeadLetterCount);
        Assert.Equal("无效", diagnostics.LastDiscardReason);
        Assert.Equal(1, diagnostics.EarliestOffset);
        Assert.Equal(Enumerable.Range(1, 32).Select(i => (long)i), restored.Pull(Topic, 0, 40).Select(m => m.Offset));
        Assert.Equal([20, 21, 22, 23], restored.Pull(Topic, 20, 4).Select(m => (int)m.Payload[0]));
        Assert.True(restored.Nack(Topic, "pending", 1, "done").DeadLettered);
    }

    private async Task<bool> WriteFixture()
    {
        using (var owner = SonnetMqStore.Open(Options))
        {
            owner.Publish(Topic, new byte[128]);
            owner.Publish(Topic, new byte[128]);
        }
        bool supported = await HasIdentity(Sources[0]);
        Assert.Equal(supported ? 1 : 0, SonnetMqStore.WarmRecoveryCache(Options));
        return supported;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedSource_SameLengthAndMtime_DoesNotHideDamage(bool replace)
    {
        await WriteFixture();
        string first = Sources[0];
        var modified = File.GetLastWriteTimeUtc(first);
        var bytes = File.ReadAllBytes(first);
        bytes[0] ^= 0xff;
        if (replace)
            File.Move(first, first + ".old");
        await Task.Delay(30);
        File.WriteAllBytes(first, bytes);
        File.SetLastWriteTimeUtc(first, modified);
        Assert.Throws<InvalidDataException>(() => SonnetMqStore.Open(Options));
    }

    [Theory]
    [InlineData("checksum")]
    [InlineData("truncate")]
    [InlineData("stride")]
    [InlineData("missing")]
    public async Task UnusableSummary_ReplaysAndRebuilds(string mode)
    {
        var options = Options;
        if (await WriteFixture())
        {
            string file = Assert.Single(Directory.GetFiles(Cache, "*.smqidx"));
            byte[] bytes = File.ReadAllBytes(file);
            switch (mode)
            {
                case "checksum":
                    bytes[^1] ^= 1;
                    File.WriteAllBytes(file, bytes);
                    break;
                case "truncate":
                    File.WriteAllBytes(file, bytes[..10]);
                    break;
                case "stride":
                    options = options with { OffsetIndexStride = 1 };
                    break;
                default:
                    File.Delete(file);
                    break;
            }
            using var recovered = SonnetMqStore.Open(options);
            Assert.Equal(0, recovered.RecoveryCacheHits);
            Assert.Equal(1, recovered.RecoveryCacheWrites);
            Assert.Equal(1, recovered.RecoveryCacheMisses);
            Assert.Equal(2, recovered.GetStats(Topic).NextOffset);
        }
        using var second = SonnetMqStore.Open(options);
        Assert.Equal(2, second.Pull(Topic, 0, 8).Count);
        Assert.Equal(1, second.RecoveryCacheHits + second.RecoveryCacheMisses);
    }

    [Fact]
    public async Task PrewarmAndReplay_LeaveActiveTailRepairToOwner()
    {
        await WriteFixture();
        string last = Sources[^1];
        long length = new FileInfo(last).Length;
        using (var tail = File.Open(last, FileMode.Append, FileAccess.Write))
            tail.Write([1, 2, 3]);
        SonnetMqStore.WarmRecoveryCache(Options);
        Assert.Equal(length + 3, new FileInfo(last).Length);
        using var owner = SonnetMqStore.Open(Options);
        Assert.Equal(length, new FileInfo(last).Length);
        Assert.Equal(2, owner.GetStats(Topic).NextOffset);
    }

    [Fact]
    public async Task CacheUnavailableOrOverlapping_SourceStillWorks()
    {
        await WriteFixture();
        var overlapping = Options with { RecoveryCacheRoot = Path.Combine(Options.Path, "cache") };
        Assert.Throws<ArgumentException>(() => SonnetMqStore.WarmRecoveryCache(overlapping));
        using (var uncached = SonnetMqStore.Open(overlapping))
        {
            Assert.Equal(0, uncached.RecoveryCacheHits + uncached.RecoveryCacheMisses);
            Assert.Equal(2, uncached.GetStats(Topic).NextOffset);
        }
        string unavailable = Path.Combine(_root, "a-file");
        File.WriteAllBytes(unavailable, []);
        using var owner = SonnetMqStore.Open(Options with { RecoveryCacheRoot = unavailable });
        Assert.Equal(0, owner.RecoveryCacheHits + owner.RecoveryCacheWrites);
        Assert.Equal(1, owner.RecoveryCacheMisses);
        Assert.Equal(2, owner.GetStats(Topic).NextOffset);
    }

    [Fact]
    public async Task Prewarm_CancelsAndRetiredSummaryIsRemoved()
    {
        bool supported = await WriteFixture();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => SonnetMqStore.WarmRecoveryCache(Options, cancelled.Token));
        using var owner = SonnetMqStore.Open(Options);
        Assert.Equal(1, owner.TombstoneBefore(Topic, 1));
        if (supported)
            Assert.Empty(Directory.GetFiles(Cache, "*.smqidx"));
    }

    public void Dispose()
    {
        if (Path.GetDirectoryName(_root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath())
            && Path.GetFileName(_root).StartsWith("smq-recovery-", StringComparison.Ordinal))
            Directory.Delete(_root, recursive: true);
    }
}
