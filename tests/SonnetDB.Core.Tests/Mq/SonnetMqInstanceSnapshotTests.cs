using System.Text;
using SonnetMQ;

namespace SonnetDB.Core.Tests.Mq;

public sealed class SonnetMqInstanceSnapshotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sonnetmq-snapshot-" + Guid.NewGuid().ToString("N"));
    private readonly string _snapshot = Path.Combine(Path.GetTempPath(), "sonnetmq-snapshot-copy-" + Guid.NewGuid().ToString("N"));
    private readonly string _restored = Path.Combine(Path.GetTempPath(), "sonnetmq-snapshot-restored-" + Guid.NewGuid().ToString("N"));

    /// <summary>恢复后保留未确认首条、独立消费组、已发生的重试和有限窗口内的发布证据。</summary>
    [Fact]
    public void RestoreWithPendingNackPreservesReceiptAndReplaysOnlyPendingSuffix()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var options = new SonnetMqOptions
        {
            Path = _root,
            RetentionInterval = TimeSpan.Zero,
            TrimAcknowledgedMessages = false,
            MessageIdDeduplicationWindow = 2,
            HotTailMaxBytes = 1,
            SyncOnPublish = true,
        };
        static SonnetMqPublishOptions Id(string id) => new(new Dictionary<string, string> { ["message-id"] = id });
        using (var store = SonnetMqStore.Open(options))
        {
            store.Publish("t", "first"u8, Id("first"));
            store.Publish("t", "second"u8, Id("second"));
            store.Publish("t", "third"u8, Id("third"));
            store.Ack("t", "slow", 0);
            store.Nack("t", "slow", 1, "pending");
            store.Ack("t", "fast", 2);
            store.CreateSnapshot(_snapshot);
        }
        SonnetMqStore.RestoreSnapshot(_snapshot, _restored);
        using var reopened = SonnetMqStore.Open(options with { Path = _restored });
        Assert.Null(reopened.GetPublishReceipt("t", "first", token).Offset);
        Assert.Null(reopened.GetPublishReceipt("other", "second", token).Offset);
        Assert.Single(reopened.ListTopicStats());
        var receipt = reopened.GetPublishReceipt("t", "second", token);
        Assert.Equal(1, receipt.Offset);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("second"u8)), receipt.PayloadSha256);
        Assert.Throws<ArgumentOutOfRangeException>(() => reopened.GetPublishReceipt("t", new string('中', 86), token));
        Assert.ThrowsAny<OperationCanceledException>(() => reopened.GetPublishReceipt("t", "second", new CancellationToken(true)));
        Assert.Equal(1, reopened.Publish("t", "duplicate"u8, Id("second")));
        Assert.Equal(receipt, reopened.GetPublishReceipt("t", "second", token));
        Assert.Empty(reopened.Pull("t", "fast", 4));
        var suffix = reopened.Pull("t", "slow", 4);
        Assert.Equal([1L, 2L], suffix.Select(m => m.Offset));
        Assert.Equal("1", suffix[0].Headers["x-delivery-attempt"]);
        Assert.Equal(2, reopened.Ack("t", "slow", 1));
        Assert.Equal(2, Assert.Single(reopened.Pull("t", "slow", 4)).Offset);
        reopened.TombstoneBefore("t", 2);
        Assert.Null(reopened.GetPublishReceipt("t", "second", token).Offset);
    }

    /// <summary>冷读重放期间发现错放的段，拒绝加载而不修改磁盘内容。</summary>
    [Fact]
    public void ReopenRejectsSegmentWhoseTopicDoesNotMatchDirectory()
    {
        var options = new SonnetMqOptions { Path = _root, RetentionInterval = TimeSpan.Zero };
        using (var store = SonnetMqStore.Open(options))
            store.Publish("topic", [42]);
        string directory = Path.Combine(_root, Convert.ToHexString("topic"u8));
        string path = Assert.Single(Directory.EnumerateFiles(directory, "*.smqseg").Take(2));
        byte[] wrong = File.ReadAllBytes(path);
        wrong[36] = (byte)'X';
        File.WriteAllBytes(path, wrong);
        Assert.Throws<InvalidDataException>(() => SonnetMqStore.Open(options));
        Assert.Equal(wrong, File.ReadAllBytes(path));
    }

    [Fact]
    public void CreateAndRestoreSnapshot_PreservesMessagesHeadersAndConsumerOffsets()
    {
        var options = new SonnetMqOptions
        {
            Path = _root,
            RetentionInterval = TimeSpan.Zero,
            TrimAcknowledgedMessages = false,
            MessageIdDeduplicationWindow = 16,
        };
        using (var store = SonnetMqStore.Open(options))
        {
            store.Publish("events", "first"u8, new SonnetMqPublishOptions(
                new Dictionary<string, string>
                {
                    ["message-id"] = "evt-1",
                    ["kind"] = "snapshot",
                }));
            store.Publish("events", "second"u8);
            store.Ack("events", "workers", 0);

            SonnetMqInstanceSnapshotResult result = store.CreateSnapshot(_snapshot);
            Assert.True(result.FileCount > 0);
            Assert.True(File.Exists(result.ManifestPath));
        }

        SonnetMqInstanceSnapshotManifest manifest = SonnetMqStore.RestoreSnapshot(_snapshot, _restored);
        Assert.Equal(SonnetMqInstanceSnapshotManifest.CurrentFormatVersion, manifest.FormatVersion);

        using var restored = SonnetMqStore.Open(options with { Path = _restored });
        var message = Assert.Single(restored.Pull("events", "workers", 10));
        Assert.Equal("second", Encoding.UTF8.GetString(message.Payload));
        Assert.Equal(1, message.Offset);
        Assert.Equal("snapshot", (Assert.Single(restored.Pull("events", 0, 1))).Headers["kind"]);
        Assert.Equal(2, restored.Publish("events", "third"u8));
    }

    [Fact]
    public void CreateAndRestoreSnapshot_SingleFileMode_PreservesLog()
    {
        string sourceFile = Path.Combine(_root, "queue.smq");
        var options = new SonnetMqOptions
        {
            Path = sourceFile,
            OpenMode = SonnetMqOpenMode.SingleFile,
            RetentionInterval = TimeSpan.Zero,
            TrimAcknowledgedMessages = false,
        };

        using (var store = SonnetMqStore.Open(options))
        {
            Assert.Equal(0, store.Publish("events", "single-file"u8));
            SonnetMqInstanceSnapshotResult result = store.CreateSnapshot(_snapshot);
            Assert.Equal(1, result.FileCount);
        }

        SonnetMqInstanceSnapshotManifest manifest = SonnetMqStore.RestoreSnapshot(_snapshot, _restored);
        string restoredFile = Path.Combine(_restored, Path.GetFileName(sourceFile));
        Assert.Contains(manifest.Files, file => file.Path == Path.GetFileName(sourceFile));

        using var restored = SonnetMqStore.Open(options with { Path = restoredFile });
        SonnetMqMessage message = Assert.Single(restored.Pull("events", 0, 1));
        Assert.Equal("single-file", Encoding.UTF8.GetString(message.Payload));
        Assert.Equal(1, restored.Publish("events", "after"u8));
    }

    public void Dispose()
    {
        TryDelete(_root);
        TryDelete(_snapshot);
        TryDelete(_restored);
    }

    /// <summary>所有正文分段都被裁剪后，快照仍需保存消费组和严格递增的发布位置。</summary>
    [Fact]
    public void FullyTrimmedSegmentSnapshotDoesNotReuseOffsetOrLoseGroups()
    {
        var options = new SonnetMqOptions
        {
            Path = _root,
            SegmentMaxBytes = 64,
            RetentionInterval = TimeSpan.Zero,
            TrimAcknowledgedMessages = false,
        };
        using (var store = SonnetMqStore.Open(options))
        {
            store.EnsureConsumerGroup("events", "registered");
            store.Publish("events", new byte[80]);
            store.Ack("events", "active", 0);
            store.TombstoneBefore("events", 1);
            store.CreateSnapshot(_snapshot);
        }
        SonnetMqStore.RestoreSnapshot(_snapshot, _restored);
        using var reopened = SonnetMqStore.Open(options with { Path = _restored });
        var stats = reopened.GetStats("events");
        Assert.Equal(1, stats.NextOffset);
        Assert.Equal(0, stats.MessageCount);
        Assert.Equal(1, stats.ConsumerOffsets["registered"]);
        Assert.Equal(1, stats.ConsumerOffsets["active"]);
        Assert.Equal(1, reopened.Publish("events", "after"u8));
        Assert.Equal(1, Assert.Single(reopened.Pull("events", "registered", 2)).Offset);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            else if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
    }
}
