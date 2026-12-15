using System.Text;
using SonnetMQ;

namespace SonnetDB.Core.Tests.Mq;

public sealed class SonnetMqNackTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sonnetmq-nack-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Nack_BeforeLimit_RedeliversAndExposesAttemptHeader()
    {
        using var store = Open(maxAttempts: 3);
        store.Publish("events", "payload"u8);

        SonnetMqMessage first = Assert.Single(store.Pull("events", "workers", 1));
        SonnetMqNackResult nack = store.Nack("events", "workers", first.Offset, "temporary");

        Assert.False(nack.DeadLettered);
        Assert.Equal(1, nack.DeliveryAttempt);
        SonnetMqMessage redelivery = Assert.Single(store.Pull("events", "workers", 1));
        Assert.Equal(first.Offset, redelivery.Offset);
        Assert.Equal("1", redelivery.Headers["x-delivery-attempt"]);
    }

    [Fact]
    public void Nack_AtLimit_PublishesDeadLetterAndAdvancesGroup()
    {
        using var store = Open(maxAttempts: 2);
        store.Publish("events", "payload"u8, new SonnetMqPublishOptions(new Dictionary<string, string> { ["kind"] = "test" }));

        var first = Assert.Single(store.Pull("events", "workers", 1));
        store.Nack("events", "workers", first.Offset, "temporary");
        var retry = Assert.Single(store.Pull("events", "workers", 1));
        SonnetMqNackResult dead = store.Nack("events", "workers", retry.Offset, "permanent");

        Assert.True(dead.DeadLettered);
        Assert.Equal(1, dead.NextOffset);
        var dlq = Assert.Single(store.Pull("events.dlq", 0, 1));
        Assert.Equal("payload", Encoding.UTF8.GetString(dlq.Payload));
        Assert.Equal("events", dlq.Headers["x-original-topic"]);
        Assert.Equal("permanent", dlq.Headers["x-dead-letter-reason"]);
        Assert.Empty(store.Pull("events", "workers", 1));
        Assert.Equal(1, store.GetDiagnostics("events").DeadLetterCount);
    }

    [Fact]
    public void Nack_Record_ReplaysAcrossReopen()
    {
        var options = Options(maxAttempts: 2);
        using (var store = SonnetMqStore.Open(options))
        {
            store.Publish("events", "payload"u8);
            var message = Assert.Single(store.Pull("events", "workers", 1));
            store.Nack("events", "workers", message.Offset, "retry");
        }

        using var reopened = SonnetMqStore.Open(options);
        var redelivery = Assert.Single(reopened.Pull("events", "workers", 1));
        Assert.Equal("1", redelivery.Headers["x-delivery-attempt"]);
        SonnetMqNackResult dead = reopened.Nack("events", "workers", redelivery.Offset, "final");
        Assert.True(dead.DeadLettered);
    }

    [Fact]
    public void DeliveryAttempts_BackwardResetsAndCumulativeAckPreservePendingSuffixAcrossReopen()
    {
        const string topic = "reset-retries";
        const string group = "workers";
        var options = Options(maxAttempts: 0) with { TrimAcknowledgedMessages = false };
        using (var store = SonnetMqStore.Open(options))
        {
            for (int i = 0; i < 4; i++)
                store.Publish(topic, "payload"u8);

            store.Ack(topic, group, 2);
            store.Nack(topic, group, 3, "latest");
            store.ResetConsumerOffset(topic, group, SonnetMqOffsetResetMode.Explicit, 1);
            store.Nack(topic, group, 1, "first retry");
            store.Nack(topic, group, 1, "second retry");
            store.ResetConsumerOffset(topic, group, SonnetMqOffsetResetMode.Earliest);
            store.Nack(topic, group, 0, "oldest");
            Assert.Equal(3, store.GetDiagnostics(topic).PendingRedeliveryCount);
            Assert.Equal(1, store.Ack(topic, group, 0));
        }

        using (var reopened = SonnetMqStore.Open(options))
        {
            Assert.Equal(2, reopened.GetDiagnostics(topic).PendingRedeliveryCount);
            var messages = reopened.Pull(topic, group, 4);
            Assert.Equal([1L, 2L, 3L], messages.Select(message => message.Offset));
            Assert.Equal("2", messages[0].Headers["x-delivery-attempt"]);
            Assert.False(messages[1].Headers.ContainsKey("x-delivery-attempt"));
            Assert.Equal("1", messages[2].Headers["x-delivery-attempt"]);
            Assert.Equal(3, reopened.ResetConsumerOffset(topic, group, SonnetMqOffsetResetMode.Explicit, 3));
            Assert.Equal(1, reopened.GetDiagnostics(topic).PendingRedeliveryCount);
            Assert.Equal(4, reopened.Ack(topic, group, 3));
            Assert.Equal(0, reopened.GetDiagnostics(topic).PendingRedeliveryCount);
        }
    }

    [Fact]
    public void ResetConsumerOffset_SupportsEarliestLatestExplicitAndTime()
    {
        var options = Options(maxAttempts: 2);
        long second;
        using (var store = SonnetMqStore.Open(options))
        {
            long first = store.Publish("reset", "first"u8);
            second = store.Publish("reset", "second"u8);
            Assert.Equal(2, store.ResetConsumerOffset("reset", "workers", SonnetMqOffsetResetMode.Latest));
            Assert.Empty(store.Pull("reset", "workers", 1));
            Assert.Equal(0, store.ResetConsumerOffset("reset", "workers", SonnetMqOffsetResetMode.Earliest));
            Assert.Equal(first, store.Pull("reset", "workers", 1)[0].Offset);
            Assert.Equal(second, store.ResetConsumerOffset("reset", "workers", SonnetMqOffsetResetMode.Explicit, second));
            Assert.Equal(second, store.Pull("reset", "workers", 1)[0].Offset);
            long threshold = store.Pull("reset", 0, 2)[1].TimestampUtc.UtcTicks;
            Assert.Equal(second, store.ResetConsumerOffset("reset", "workers", SonnetMqOffsetResetMode.Time, threshold));
            Assert.Equal(second, store.Pull("reset", "workers", 1)[0].Offset);
        }

        using var reopened = SonnetMqStore.Open(options);
        Assert.Equal(second, reopened.Pull("reset", "workers", 1)[0].Offset);
    }

    private SonnetMqStore Open(int maxAttempts)
        => SonnetMqStore.Open(Options(maxAttempts));

    /// <summary>转入死信与原组 ACK 之间发生中断，重开后不得丢失原件或在窗口内重复发布死信。</summary>
    [Theory]
    [InlineData(SonnetMqOpenMode.Directory)]
    [InlineData(SonnetMqOpenMode.SingleFile)]
    public void DeadLetterSurvivesInterruptedAckWithoutDuplicate(SonnetMqOpenMode mode)
    {
        Directory.CreateDirectory(_root);
        var options = Options(1) with
        {
            OpenMode = mode,
            Path = mode == SonnetMqOpenMode.SingleFile ? Path.Combine(_root, "queue.smq") : _root,
            SyncOnPublish = true,
            TrimAcknowledgedMessages = false,
        };
        using (var store = SonnetMqStore.Open(options))
        {
            store.Publish("events", "original"u8);
            store.BeforeDeadLetterAckTestHook = () => throw new IOException("ACK interrupted");
            Assert.Throws<IOException>(() => store.Nack("events", "g", 0, "failed"));
            Assert.Single(store.Pull("events.dlq", 0, 2));
        }
        using (var reopened = SonnetMqStore.Open(options))
        {
            Assert.Equal(0, Assert.Single(reopened.Pull("events", "g", 2)).Offset);
            Assert.Equal(0, reopened.Nack("events", "g", 0, "again").DeadLetterOffset);
            Assert.Single(reopened.Pull("events.dlq", 0, 2));
        }
        using var final = SonnetMqStore.Open(options);
        Assert.Empty(final.Pull("events", "g", 2));
        Assert.Single(final.Pull("events.dlq", 0, 2));
    }

    /// <summary>同一原消息被不同消费组拒绝时，两个死信身份独立，重开后保留来源。</summary>
    [Fact]
    public void DeadLettersDoNotCollapseAcrossGroups()
    {
        using (var store = Open(1))
        {
            store.Publish("events", "original"u8, new SonnetMqPublishOptions(
                new Dictionary<string, string> { ["message-id"] = "evt-1" }));
            Assert.Equal(0, store.Nack("events", "g1", 0, "bad1").DeadLetterOffset);
            Assert.Equal(1, store.Nack("events", "g2", 0, "bad2").DeadLetterOffset);
        }
        using var restored = Open(1);
        var dlq = restored.Pull("events.dlq", 0, 3);
        Assert.Equal(2, dlq.Count);
        Assert.Equal("evt-1", dlq[0].Headers["x-original-message-id"]);
        Assert.Equal("g1", dlq[0].Headers["x-original-consumer-group"]);
        Assert.Equal("g2", dlq[1].Headers["x-original-consumer-group"]);
        Assert.NotEqual(dlq[0].Headers["message-id"], dlq[1].Headers["message-id"]);
    }

    /// <summary>NACK 本身要登记消费组，其他组的 ACK 不能回收仍待重投的记录。</summary>
    [Fact]
    public void PendingNackPinsUnacknowledgedMessageAcrossRestart()
    {
        var options = Options(3) with { AckRetentionMinOffsetDelta = 1 };
        using (var store = SonnetMqStore.Open(options))
        {
            store.Publish("events", "first"u8);
            store.Nack("events", "slow", 0, "retry");
            store.Ack("events", "fast", 0);
        }
        using var reopened = SonnetMqStore.Open(options);
        var message = Assert.Single(reopened.Pull("events", "slow", 1));
        Assert.Equal("1", message.Headers["x-delivery-attempt"]);
        Assert.Empty(reopened.Pull("events", "fast", 1));
        reopened.TombstoneBefore("events", 1);
        Assert.Equal(0, reopened.GetDiagnostics("events").PendingRedeliveryCount);
    }

    private SonnetMqOptions Options(int maxAttempts)
        => new()
        {
            Path = _root,
            MaxDeliveryAttempts = maxAttempts,
            RetentionInterval = TimeSpan.Zero,
        };

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
