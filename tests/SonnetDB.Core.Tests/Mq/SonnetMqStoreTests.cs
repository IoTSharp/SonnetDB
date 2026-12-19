using System.Buffers.Binary;
using System.Text;
using SonnetMQ;
using Xunit;

namespace SonnetDB.Core.Tests.Mq;

public sealed class SonnetMqStoreTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sonnetmq-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Publish_ThenPull_ReturnsMessagesInOffsetOrder()
    {
        using var store = Open();

        long first = store.Publish("iot.telemetry", Encoding.UTF8.GetBytes("a"));
        long second = store.Publish("iot.telemetry", Encoding.UTF8.GetBytes("b"));

        var messages = store.Pull("iot.telemetry", "iotsharp", 10);

        Assert.Equal(0, first);
        Assert.Equal(1, second);
        Assert.Equal(["a", "b"], messages.Select(m => Encoding.UTF8.GetString(m.Payload)).ToArray());
    }

    [Fact]
    public void Ack_WithOffset_SkipsAcknowledgedMessages()
    {
        using var store = Open();
        store.Publish("iot.events", Encoding.UTF8.GetBytes("a"));
        store.Publish("iot.events", Encoding.UTF8.GetBytes("b"));

        long next = store.Ack("iot.events", "rules", 0);
        var messages = store.Pull("iot.events", "rules", 10);

        Assert.Equal(1, next);
        Assert.Single(messages);
        Assert.Equal(1, messages[0].Offset);
    }

    [Fact]
    public void PublishMany_ReturnsContiguousOffsetsAndPreservesOrder()
    {
        using var store = Open();

        var offsets = store.PublishMany(
            "iot.telemetry",
            [
                new SonnetMqPublishEntry(Encoding.UTF8.GetBytes("a")),
                new SonnetMqPublishEntry(Encoding.UTF8.GetBytes("b")),
                new SonnetMqPublishEntry(Encoding.UTF8.GetBytes("c"))
            ]);

        var messages = store.Pull("iot.telemetry", "iotsharp", 10);

        Assert.Equal([0L, 1L, 2L], offsets);
        Assert.Equal(["a", "b", "c"], messages.Select(m => Encoding.UTF8.GetString(m.Payload)).ToArray());
    }

    [Fact]
    public void Publish_WithDuplicateMessageId_ReturnsOriginalOffsetWithoutAppending()
    {
        using var store = SonnetMqStore.Open(new SonnetMqOptions
        {
            Path = _root,
            MessageIdDeduplicationWindow = 8,
            RetentionInterval = TimeSpan.Zero,
        });

        var headers = new Dictionary<string, string> { ["message-id"] = "evt-1" };
        Assert.Equal(0, store.Publish("events", "first"u8, new SonnetMqPublishOptions(headers)));
        Assert.Equal(0, store.Publish("events", "duplicate"u8, new SonnetMqPublishOptions(headers)));

        var message = Assert.Single(store.Pull("events", 0, 10));
        Assert.Equal("first", Encoding.UTF8.GetString(message.Payload));
        Assert.Equal(1, store.GetStats("events").NextOffset);
    }

    [Fact]
    public void Publish_DuplicateMessageId_ReusesOffsetAfterReopen()
    {
        var options = new SonnetMqOptions
        {
            Path = _root,
            MessageIdDeduplicationWindow = 8,
            RetentionInterval = TimeSpan.Zero,
        };
        var headers = new Dictionary<string, string> { ["message-id"] = "evt-1" };
        using (var store = SonnetMqStore.Open(options))
            Assert.Equal(0, store.Publish("events", "first"u8, new SonnetMqPublishOptions(headers)));

        var measurement = RecoveryMeasurement.Begin(_root);
        using var reopened = SonnetMqStore.Open(options);
        Assert.Equal(0, reopened.Publish("events", "duplicate"u8, new SonnetMqPublishOptions(headers)));
        Assert.Equal(1, reopened.GetStats("events").NextOffset);
        measurement?.Report(output);
    }

    [Fact]
    public void Publish_MessageIdOutsideWindow_AppendsNewMessage()
    {
        using var store = SonnetMqStore.Open(new SonnetMqOptions
        {
            Path = _root,
            MessageIdDeduplicationWindow = 1,
            RetentionInterval = TimeSpan.Zero,
        });

        Assert.Equal(0, store.Publish("events", "first"u8, new SonnetMqPublishOptions(
            new Dictionary<string, string> { ["message-id"] = "evt-1" })));
        Assert.Equal(1, store.Publish("events", "second"u8, new SonnetMqPublishOptions(
            new Dictionary<string, string> { ["message-id"] = "evt-2" })));
        Assert.Equal(2, store.Publish("events", "reused"u8, new SonnetMqPublishOptions(
            new Dictionary<string, string> { ["message-id"] = "evt-1" })));

        Assert.Equal(3, store.GetStats("events").NextOffset);
    }

    [Fact]
    public void Pull_FromOffset_ReturnsMessagesAtOrAfterOffset()
    {
        using var store = Open(offsetIndexStride: 2);
        store.PublishMany(
            "iot.telemetry",
            Enumerable.Range(0, 8)
                .Select(i => new SonnetMqPublishEntry(Encoding.UTF8.GetBytes(i.ToString())))
                .ToArray());

        var messages = store.Pull("iot.telemetry", 5, 10);

        Assert.Equal([5L, 6L, 7L], messages.Select(m => m.Offset).ToArray());
        Assert.Equal(["5", "6", "7"], messages.Select(m => Encoding.UTF8.GetString(m.Payload)).ToArray());
    }

    [Fact]
    public void Pull_AfterAck_UsesSparseOffsetIndexForLargeOffsets()
    {
        using var store = Open(offsetIndexStride: 4);
        store.PublishMany(
            "iot.telemetry",
            Enumerable.Range(0, 16)
                .Select(i => new SonnetMqPublishEntry(Encoding.UTF8.GetBytes(i.ToString())))
                .ToArray());

        store.Ack("iot.telemetry", "iotsharp", 10);
        var messages = store.Pull("iot.telemetry", "iotsharp", 3);

        Assert.Equal([11L, 12L, 13L], messages.Select(m => m.Offset).ToArray());
    }

    [Fact]
    public void Open_WithExistingLog_ReplaysMessagesAndAcks()
    {
        using (var store = Open())
        {
            store.Publish("iot.commands", Encoding.UTF8.GetBytes("a"));
            store.Publish("iot.commands", Encoding.UTF8.GetBytes("b"));
            store.Ack("iot.commands", "device-agent", 0);
        }

        using var reopened = Open();
        var messages = reopened.Pull("iot.commands", "device-agent", 10);
        var stats = reopened.GetStats("iot.commands");

        Assert.Single(messages);
        Assert.Equal("b", Encoding.UTF8.GetString(messages[0].Payload));
        Assert.Equal(1, stats.MessageCount);
        Assert.Equal(2, stats.NextOffset);
        Assert.Equal(1, stats.ConsumerOffsets["device-agent"]);
    }

    /// <summary>非 Topic 子目录不能阻止空队列打开，也不能被注册为 Topic 或写入文件。</summary>
    [Theory]
    [InlineData("wal")]
    [InlineData("documents")]
    [InlineData("data")]
    [InlineData("ABC")]
    [InlineData("GG")]
    [InlineData("DEAD")]
    [InlineData("20")]
    [InlineData("2F")]
    [InlineData("00")]
    public void Open_WithNonTopicDirectory_IgnoresDirectory(string directoryName)
    {
        string directory = Path.Combine(_root, directoryName);
        Directory.CreateDirectory(directory);

        using var store = Open();

        Assert.Empty(store.ListTopicStats());
        Assert.True(Directory.Exists(directory));
        Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
    }

    /// <summary>混合目录下仍恢复真实 Topic 的消息和消费进度，并保持其它目录中的文件不变。</summary>
    [Fact]
    public void Open_WithNonTopicDirectories_ReplaysMessagesAndAcks()
    {
        var options = new SonnetMqOptions { Path = _root, RetentionInterval = TimeSpan.Zero };
        using (var store = SonnetMqStore.Open(options))
        {
            store.Publish("iot.commands", "a"u8);
            store.Publish("iot.commands", "b"u8);
            store.Ack("iot.commands", "device-agent", 0);
            store.Publish("iot.audit", "created"u8);
        }

        string walDirectory = Path.Combine(_root, "wal");
        Directory.CreateDirectory(walDirectory);
        Directory.CreateDirectory(Path.Combine(_root, "documents"));
        string unrelatedFile = Path.Combine(walDirectory, "00000000000000000000.smqseg");
        File.WriteAllText(unrelatedFile, "unrelated data");

        using (var reopened = SonnetMqStore.Open(options))
        {
            Assert.Equal(["iot.audit", "iot.commands"], reopened.ListTopicStats().Select(stats => stats.Topic).ToArray());
            var message = Assert.Single(reopened.Pull("iot.commands", "device-agent", 10));
            Assert.Equal(1, message.Offset);
            Assert.Equal("b", Encoding.UTF8.GetString(message.Payload));
            Assert.Equal(1, reopened.GetStats("iot.commands").ConsumerOffsets["device-agent"]);
            Assert.Equal(2, reopened.Publish("iot.commands", "c"u8));
        }

        using var verified = SonnetMqStore.Open(options);
        Assert.Equal(["b", "c"], verified.Pull("iot.commands", "device-agent", 10)
            .Select(message => Encoding.UTF8.GetString(message.Payload)).ToArray());
        Assert.Equal("created", Encoding.UTF8.GetString(Assert.Single(verified.Pull("iot.audit", 0, 10)).Payload));
        Assert.Equal("unrelated data", File.ReadAllText(unrelatedFile));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "documents")));
    }

    [Fact]
    public void Open_WithSingleFileMode_PersistsInOneFile()
    {
        string file = Path.Combine(_root, "queue.smq");
        using (var store = SonnetMqStore.Open(new SonnetMqOptions { Path = file, OpenMode = SonnetMqOpenMode.SingleFile }))
        {
            store.Publish("iot.audit", Encoding.UTF8.GetBytes("created"));
        }

        Assert.True(File.Exists(file));
        using var reopened = SonnetMqStore.Open(new SonnetMqOptions { Path = file, OpenMode = SonnetMqOpenMode.SingleFile });
        Assert.Single(reopened.Pull("iot.audit", "audit-sink", 10));
    }

    [Fact]
    public void Options_DefaultsFlushOnPublish()
    {
        var options = new SonnetMqOptions { Path = _root };

        Assert.True(options.FlushOnPublish);
    }

    [Fact]
    public void Publish_WithSmallSegmentMaxBytes_RollsSegmentsAndReplays()
    {
        var options = new SonnetMqOptions
        {
            Path = _root,
            SegmentMaxBytes = 128,
            RetentionInterval = TimeSpan.Zero,
        };

        using (var store = SonnetMqStore.Open(options))
        {
            store.PublishMany(
                "iot.telemetry",
                Enumerable.Range(0, 12)
                    .Select(i => new SonnetMqPublishEntry(Encoding.UTF8.GetBytes("payload-" + i)))
                    .ToArray());
        }

        string[] segments = Directory.GetFiles(_root, "*.smqseg", SearchOption.AllDirectories);
        Assert.True(segments.Length > 1);

        using var reopened = SonnetMqStore.Open(options);
        var messages = reopened.Pull("iot.telemetry", 0, 20);

        Assert.Equal(12, messages.Count);
        Assert.Equal(Enumerable.Range(0, 12).Select(i => (long)i).ToArray(), messages.Select(m => m.Offset).ToArray());
    }

    /// <summary>验证最后活跃段追加全零撕裂尾部后会截回完整边界，并可继续发布和再次重开。</summary>
    [Fact]
    public void Open_WithZeroFilledActiveSegmentTail_TruncatesAndContinues()
    {
        var options = new SonnetMqOptions { Path = _root, RetentionInterval = TimeSpan.Zero };
        using (var store = SonnetMqStore.Open(options))
        {
            store.Publish("iot.telemetry", Encoding.UTF8.GetBytes("before"));
        }

        string segment = Assert.Single(Directory.GetFiles(_root, "*.smqseg", SearchOption.AllDirectories));
        long validLength = new FileInfo(segment).Length;
        using (var stream = File.Open(segment, FileMode.Append, FileAccess.Write, FileShare.None))
            stream.Write(new byte[8194]);

        using (var reopened = SonnetMqStore.Open(options))
        {
            Assert.Equal(validLength, new FileInfo(segment).Length);
            Assert.Equal("before", Encoding.UTF8.GetString(Assert.Single(reopened.Pull("iot.telemetry", 0, 10)).Payload));
            reopened.Publish("iot.telemetry", Encoding.UTF8.GetBytes("after"));
        }

        using var verified = SonnetMqStore.Open(options);
        Assert.Equal(["before", "after"], verified.Pull("iot.telemetry", 0, 10)
            .Select(static message => Encoding.UTF8.GetString(message.Payload)).ToArray());
    }

    /// <summary>验证最后记录正文发生物理尾部撕裂时只丢弃该记录，前序消息和 offset 继续保持一致。</summary>
    [Fact]
    public void Open_WithTruncatedActiveRecord_DropsOnlyIncompleteRecord()
    {
        var options = new SonnetMqOptions { Path = _root, RetentionInterval = TimeSpan.Zero };
        using (var store = SonnetMqStore.Open(options))
        {
            store.Publish("iot.telemetry", Encoding.UTF8.GetBytes("complete"));
            store.Publish("iot.telemetry", Encoding.UTF8.GetBytes("torn-record"));
        }

        string segment = Assert.Single(Directory.GetFiles(_root, "*.smqseg", SearchOption.AllDirectories));
        using (var stream = File.Open(segment, FileMode.Open, FileAccess.Write, FileShare.None))
            stream.SetLength(stream.Length - 5);

        using var reopened = SonnetMqStore.Open(options);
        var message = Assert.Single(reopened.Pull("iot.telemetry", 0, 10));
        Assert.Equal("complete", Encoding.UTF8.GetString(message.Payload));
        Assert.Equal(1, reopened.GetStats("iot.telemetry").NextOffset);
    }

    /// <summary>验证已封存历史段仍执行严格校验，不能把历史损坏当作活跃段尾部自动丢弃。</summary>
    [Fact]
    public void Open_WithZeroFilledSealedSegmentTail_ThrowsInvalidData()
    {
        var options = new SonnetMqOptions
        {
            Path = _root,
            SegmentMaxBytes = 128,
            RetentionInterval = TimeSpan.Zero,
        };
        using (var store = SonnetMqStore.Open(options))
        {
            store.PublishMany(
                "iot.telemetry",
                Enumerable.Range(0, 12)
                    .Select(i => new SonnetMqPublishEntry(Encoding.UTF8.GetBytes("payload-" + i)))
                    .ToArray());
        }

        string[] segments = Directory.GetFiles(_root, "*.smqseg", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.True(segments.Length > 1);
        using (var stream = File.Open(segments[0], FileMode.Append, FileAccess.Write, FileShare.None))
            stream.Write(new byte[64]);

        Assert.Throws<InvalidDataException>(() => SonnetMqStore.Open(options));
    }

    [Fact]
    public void TombstoneBefore_TrimsMessagesAndSurvivesRestart()
    {
        var options = new SonnetMqOptions
        {
            Path = _root,
            SegmentMaxBytes = 256,
            RetentionInterval = TimeSpan.Zero,
        };

        using (var store = SonnetMqStore.Open(options))
        {
            store.PublishMany(
                "iot.telemetry",
                Enumerable.Range(0, 8)
                    .Select(i => new SonnetMqPublishEntry(Encoding.UTF8.GetBytes(i.ToString())))
                    .ToArray());

            long firstKept = store.TombstoneBefore("iot.telemetry", 5);
            var messages = store.Pull("iot.telemetry", 0, 20);

            Assert.Equal(5, firstKept);
            Assert.Equal([5L, 6L, 7L], messages.Select(m => m.Offset).ToArray());
        }

        using var reopened = SonnetMqStore.Open(options);
        var replayed = reopened.Pull("iot.telemetry", 0, 20);

        Assert.Equal([5L, 6L, 7L], replayed.Select(m => m.Offset).ToArray());
    }

    [Fact]
    public void AckRetention_TrimsMessagesAcknowledgedByAllConsumers()
    {
        var options = new SonnetMqOptions
        {
            Path = _root,
            AckRetentionMinOffsetDelta = 1,
            RetentionInterval = TimeSpan.Zero,
        };

        using var store = SonnetMqStore.Open(options);
        store.PublishMany(
            "iot.telemetry",
            Enumerable.Range(0, 3)
                .Select(i => new SonnetMqPublishEntry(Encoding.UTF8.GetBytes(i.ToString())))
                .ToArray());

        store.Ack("iot.telemetry", "iotsharp", 1);
        var remaining = store.Pull("iot.telemetry", 0, 10);
        var stats = store.GetStats("iot.telemetry");

        Assert.Equal([2L], remaining.Select(m => m.Offset).ToArray());
        Assert.Equal(1, stats.MessageCount);
        Assert.Equal(3, stats.NextOffset);
    }

    [Fact]
    public void AckRetention_DoesNotTrimPastSlowestConsumer()
    {
        var options = new SonnetMqOptions
        {
            Path = _root,
            AckRetentionMinOffsetDelta = 1,
            RetentionInterval = TimeSpan.Zero,
        };

        using var store = SonnetMqStore.Open(options);
        store.PublishMany(
            "iot.telemetry",
            Enumerable.Range(0, 3)
                .Select(i => new SonnetMqPublishEntry(Encoding.UTF8.GetBytes(i.ToString())))
                .ToArray());

        store.Ack("iot.telemetry", "slow", 0);
        store.Ack("iot.telemetry", "fast", 2);
        var remaining = store.Pull("iot.telemetry", 0, 10);

        Assert.Equal([1L, 2L], remaining.Select(m => m.Offset).ToArray());
    }

    [Fact]
    public void TrimRetention_WithMaxBytes_RemovesOldSegments()
    {
        var options = new SonnetMqOptions
        {
            Path = _root,
            SegmentMaxBytes = 160,
            RetentionMaxBytes = 260,
            RetentionInterval = TimeSpan.Zero,
        };

        using var store = SonnetMqStore.Open(options);
        store.PublishMany(
            "iot.telemetry",
            Enumerable.Range(0, 20)
                .Select(i => new SonnetMqPublishEntry(Encoding.UTF8.GetBytes("payload-" + i)))
                .ToArray());

        int before = Directory.GetFiles(_root, "*.smqseg", SearchOption.AllDirectories).Length;
        store.TrimRetention();
        int after = Directory.GetFiles(_root, "*.smqseg", SearchOption.AllDirectories).Length;
        var remaining = store.Pull("iot.telemetry", 0, 50);

        Assert.True(before > after);
        Assert.NotEmpty(remaining);
        Assert.True(remaining[0].Offset > 0);
    }

    [Fact]
    public void ListTopicStats_ReturnsAllTopicsInNameOrder()
    {
        using var store = Open();
        Assert.Empty(store.ListTopicStats());

        store.Publish("iot.telemetry", Encoding.UTF8.GetBytes("a"));
        store.Publish("iot.telemetry", Encoding.UTF8.GetBytes("b"));
        store.Publish("iot.commands", Encoding.UTF8.GetBytes("c"));
        store.Ack("iot.commands", "rules", 0);

        var stats = store.ListTopicStats();

        Assert.Equal(["iot.commands", "iot.telemetry"], stats.Select(s => s.Topic).ToArray());
        var telemetry = stats.Single(s => s.Topic == "iot.telemetry");
        Assert.Equal(2, telemetry.MessageCount);
        Assert.Equal(2, telemetry.NextOffset);
        var commands = stats.Single(s => s.Topic == "iot.commands");
        Assert.Equal(1, commands.ConsumerOffsets["rules"]);
    }

    [Fact]
    public void ConcurrentPublish_SameTopic_ProducesContiguousUniqueOffsets()
    {
        using var store = Open();
        const int writers = 8;
        const int perWriter = 500;

        var offsets = new System.Collections.Concurrent.ConcurrentBag<long>();
        Parallel.For(0, writers, _ =>
        {
            for (int i = 0; i < perWriter; i++)
                offsets.Add(store.Publish("iot.telemetry", Encoding.UTF8.GetBytes("x")));
        });

        var ordered = offsets.OrderBy(o => o).ToArray();
        Assert.Equal(writers * perWriter, ordered.Length);
        Assert.Equal(Enumerable.Range(0, writers * perWriter).Select(i => (long)i).ToArray(), ordered);
        Assert.Equal(writers * perWriter, store.GetStats("iot.telemetry").NextOffset);
    }

    [Fact]
    public void ConcurrentPublish_DistinctTopics_KeepsPerTopicOffsetsIndependent()
    {
        using var store = Open();
        const int topics = 6;
        const int perTopic = 400;

        Parallel.For(0, topics, t =>
        {
            string topic = "iot.topic-" + t;
            for (int i = 0; i < perTopic; i++)
                store.Publish(topic, Encoding.UTF8.GetBytes(i.ToString()));
        });

        var stats = store.ListTopicStats();
        Assert.Equal(topics, stats.Count);
        foreach (var s in stats)
        {
            Assert.Equal(perTopic, s.MessageCount);
            Assert.Equal(perTopic, s.NextOffset);
            var messages = store.Pull(s.Topic, 0, perTopic + 10);
            Assert.Equal(Enumerable.Range(0, perTopic).Select(i => (long)i).ToArray(), messages.Select(m => m.Offset).ToArray());
        }
    }

    [Fact]
    public void Publish_WithHeaders_RoundTripsThroughEncodeAndReplay()
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["z-last"] = "值 with 空格 & =符号",
            ["a-first"] = "plain",
            ["b-empty"] = "",
        };

        using (var store = Open())
        {
            store.Publish("iot.telemetry", Encoding.UTF8.GetBytes("body"), new SonnetMqPublishOptions(headers));

            var live = store.Pull("iot.telemetry", 0, 1);
            Assert.Equal(headers, live[0].Headers);
        }

        using var reopened = Open();
        var replayed = reopened.Pull("iot.telemetry", 0, 1);
        Assert.Equal("body", Encoding.UTF8.GetString(replayed[0].Payload));
        Assert.Equal(headers, replayed[0].Headers);
    }

    [Fact]
    public void ConcurrentDurablePublish_WithGroupCommit_PersistsEveryMessageAcrossRestart()
    {
        var options = new SonnetMqOptions
        {
            Path = _root,
            SyncOnPublish = true,
            GroupCommitPublish = true,
            RetentionInterval = TimeSpan.Zero,
        };

        const int writers = 8;
        const int perWriter = 250;
        using (var store = SonnetMqStore.Open(options))
        {
            Parallel.For(0, writers, _ =>
            {
                for (int i = 0; i < perWriter; i++)
                    store.Publish("iot.telemetry", Encoding.UTF8.GetBytes("x"));
            });

            Assert.Equal(writers * perWriter, store.GetStats("iot.telemetry").NextOffset);
        }

        // 组提交 leader-flush 后，所有已返回的 publish 必须在重开后可见（fsync 覆盖不丢消息）。
        using var reopened = SonnetMqStore.Open(options);
        var replayed = reopened.Pull("iot.telemetry", 0, writers * perWriter + 10);
        Assert.Equal(writers * perWriter, replayed.Count);
        Assert.Equal(
            Enumerable.Range(0, writers * perWriter).Select(i => (long)i).ToArray(),
            replayed.Select(m => m.Offset).ToArray());
    }

    [Fact]
    public void Publish_WithGroupCommitDisabled_StillPersistsAndReplays()
    {
        var options = new SonnetMqOptions
        {
            Path = _root,
            SyncOnPublish = true,
            GroupCommitPublish = false,
            RetentionInterval = TimeSpan.Zero,
        };

        using (var store = SonnetMqStore.Open(options))
        {
            store.Publish("iot.telemetry", Encoding.UTF8.GetBytes("a"));
            store.Publish("iot.telemetry", Encoding.UTF8.GetBytes("b"));
        }

        using var reopened = SonnetMqStore.Open(options);
        var replayed = reopened.Pull("iot.telemetry", 0, 10);
        Assert.Equal(["a", "b"], replayed.Select(m => Encoding.UTF8.GetString(m.Payload)).ToArray());
    }

    [Fact]
    public void ConcurrentDurablePublish_WithSegmentRolling_PersistsEveryMessageAcrossRestart()
    {
        var options = new SonnetMqOptions
        {
            Path = _root,
            SyncOnPublish = true,
            GroupCommitPublish = true,
            SegmentMaxBytes = 256,
            RetentionInterval = TimeSpan.Zero,
        };

        const int writers = 6;
        const int perWriter = 200;
        using (var store = SonnetMqStore.Open(options))
        {
            Parallel.For(0, writers, _ =>
            {
                for (int i = 0; i < perWriter; i++)
                    store.Publish("iot.telemetry", Encoding.UTF8.GetBytes("payload"));
            });
        }

        // 跨段滚动 + 组提交：旧段在滚动前 fsync，重开后不丢任何消息。
        using var reopened = SonnetMqStore.Open(options);
        Assert.Equal(writers * perWriter, reopened.Pull("iot.telemetry", 0, writers * perWriter + 10).Count);
    }

    [Fact]
    public void ColdPull_AfterEviction_ReturnsCorrectPayloadsFromSegments()
    {
        // 小 HotTailMaxBytes 强制驱逐后，冷 offset 经位置索引 + 有界句柄 LRU 从段文件读回，
        // payload / offset / headers 与热尾时期完全一致。
        var options = new SonnetMqOptions
        {
            Path = _root,
            HotTailMaxBytes = 128, // 极小热尾 → 大量驱逐
            OffsetIndexStride = 4,
            RetentionInterval = TimeSpan.Zero,
        };

        using var store = SonnetMqStore.Open(options);
        var payloads = Enumerable.Range(0, 40)
            .Select(i => Encoding.UTF8.GetBytes("cold-payload-" + i))
            .ToArray();

        store.PublishMany(
            "iot.telemetry",
            payloads.Select(p => new SonnetMqPublishEntry(p)).ToArray());

        // 从最早 offset 读回：全部命中冷 offset（含 offset 0）。
        var cold = store.Pull("iot.telemetry", 0, 40);
        Assert.Equal(40, cold.Count);
        for (int i = 0; i < 40; i++)
        {
            Assert.Equal(i, cold[i].Offset);
            Assert.Equal(payloads[i], cold[i].Payload);
        }
    }

    [Fact]
    public void ColdBatch_ContinuesWithoutRescanning_AndKeepsGroupAndReopenBoundaries()
    {
        var options = new SonnetMqOptions
        {
            Path = _root,
            HotTailMaxBytes = 1,
            OffsetIndexStride = 1024,
            MessageIdDeduplicationWindow = 7,
            AckRetentionMinOffsetDelta = 1,
            RetentionInterval = TimeSpan.Zero,
            SyncOnPublish = true,
        };
        var entries = Enumerable.Range(0, 25).Select(i => new SonnetMqPublishEntry(
            new byte[] { (byte)i }, new Dictionary<string, string> { ["message-id"] = $"m{i}" })).ToArray();
        using (var store = SonnetMqStore.Open(options))
        {
            store.PublishMany("events", entries);
            store.EnsureConsumerGroup("events", "slow");
            var batch = store.Pull("events", "fast", 8);
            Assert.Equal(8, batch.Count);
            batch[0].Payload[0] = 99;
            Assert.Equal(8, store.Ack("events", "fast", 7));
            long skipped = store.ColdPayloadBytesSkipped;
            Assert.Equal(8, store.Pull("events", "fast", 8)[0].Offset);
            Assert.Equal(skipped, store.ColdPayloadBytesSkipped);
            Assert.Equal(0, store.Pull("events", "slow", 8)[0].Payload[0]);
            Assert.Equal(16, store.Ack("events", "fast", 15));
            Assert.Equal(16, store.Ack("events", "slow", 15));
            Assert.Equal(18, store.GetPublishReceipt("events", "m18").Offset);
            Assert.Equal(20, store.Ack("events", "fast", 19));
            Assert.Equal(20, store.Ack("events", "slow", 19));
            Assert.Null(store.GetPublishReceipt("events", "m19").Offset);
            Assert.Equal(20, store.GetPublishReceipt("events", "m20").Offset);
        }
        using var reopened = SonnetMqStore.Open(options);
        Assert.Equal([20L, 21L, 22L, 23L, 24L], reopened.Pull("events", "fast", 8).Select(m => m.Offset));
        Assert.Equal(20, reopened.PublishMany("events", [entries[20]])[0]);
        Assert.Equal(25, reopened.PublishMany("events", [entries[19]])[0]);
    }

    [Fact]
    public void ColdBatch_ReadWindowHandlesLargeBodiesAndRetiredSegments()
    {
        var options = new SonnetMqOptions
        {
            Path = _root,
            HotTailMaxBytes = 1,
            SegmentMaxBytes = 96 * 1024,
            AckRetentionMinOffsetDelta = 1,
            RetentionInterval = TimeSpan.Zero,
        };
        var entries = Enumerable.Range(0, 24).Select(i => new SonnetMqPublishEntry(
            Enumerable.Repeat((byte)i, i == 10 ? 70000 : i == 14 ? 0 : 11000).ToArray(),
            i % 2 == 0 ? new Dictionary<string, string> { ["sequence"] = i.ToString() } : null)).ToArray();
        using var store = SonnetMqStore.Open(options);
        store.PublishMany("events", entries);
        Assert.Equal(8, store.Pull("events", "g", 8).Count);
        Assert.Equal(8, store.Ack("events", "g", 7));
        var tail = store.Pull("events", "g", 16);
        Assert.Equal(16, tail.Count);
        for (int i = 0; i < 16; i++)
        {
            Assert.Equal(8 + i, tail[i].Offset);
            Assert.Equal(entries[8 + i].Payload.ToArray(), tail[i].Payload);
            Assert.Equal(i % 2 == 0 ? (8 + i).ToString() : null, tail[i].Headers.GetValueOrDefault("sequence"));
        }
    }

    [Fact]
    public void ColdPull_FromSparseAnchor_SkipsEarlierLargePayloadBodies()
    {
        const int payloadBytes = 256 * 1024;
        const int targetOffset = 15;
        var options = new SonnetMqOptions
        {
            Path = _root,
            HotTailMaxBytes = 128,
            OffsetIndexStride = 1024,
            RetentionInterval = TimeSpan.Zero,
        };

        using var store = SonnetMqStore.Open(options);
        var entries = Enumerable.Range(0, 20)
            .Select(index =>
            {
                var payload = new byte[payloadBytes];
                BitConverter.TryWriteBytes(payload, index);
                return new SonnetMqPublishEntry(payload);
            })
            .ToArray();
        store.PublishMany("iot.large-images", entries);

        long readBefore = store.ColdPayloadBytesRead;
        long skippedBefore = store.ColdPayloadBytesSkipped;
        var messages = store.Pull("iot.large-images", targetOffset, 1);

        Assert.Single(messages);
        Assert.Equal(targetOffset, messages[0].Offset);
        Assert.Equal(targetOffset, BitConverter.ToInt32(messages[0].Payload));
        Assert.Equal(payloadBytes, store.ColdPayloadBytesRead - readBefore);
        Assert.Equal((long)targetOffset * payloadBytes, store.ColdPayloadBytesSkipped - skippedBefore);
    }

    [Fact]
    public void ColdPull_CrossesColdHotBoundary_InSingleCall()
    {
        // 小 HotTailMaxBytes + 小 SegmentMaxBytes → 冷段 + 热尾同存；从被驱逐的 offset 连续拉 maxCount 条
        // 跨越冷/热边界，内容与 offset 连续、无重复无遗漏。
        var options = new SonnetMqOptions
        {
            Path = _root,
            HotTailMaxBytes = 256,
            SegmentMaxBytes = 512,
            OffsetIndexStride = 4,
            RetentionInterval = TimeSpan.Zero,
        };

        using var store = SonnetMqStore.Open(options);
        var payloads = Enumerable.Range(0, 60)
            .Select(i => Encoding.UTF8.GetBytes("mix-" + i.ToString("D3")))
            .ToArray();

        store.PublishMany(
            "iot.telemetry",
            payloads.Select(p => new SonnetMqPublishEntry(p)).ToArray());

        var mixed = store.Pull("iot.telemetry", 0, 60);
        Assert.Equal(60, mixed.Count);
        Assert.Equal(
            Enumerable.Range(0, 60).Select(i => (long)i).ToArray(),
            mixed.Select(m => m.Offset).ToArray());
        for (int i = 0; i < 60; i++)
            Assert.Equal(payloads[i], mixed[i].Payload);
    }

    [Fact]
    public void ColdPull_AfterRestartWithMissingPrefix_ReadsFirstAvailableMessageWithoutMovingGroup()
    {
        const string topic = "recover.gap";
        const string group = "group";
        var options = new SonnetMqOptions
        {
            Path = _root,
            SegmentMaxBytes = 160,
            RetentionInterval = TimeSpan.Zero,
            TrimAcknowledgedMessages = false,
        };
        using (var store = SonnetMqStore.Open(options))
        {
            byte[] payload = new byte[100];
            for (int i = 0; i < 4; i++)
                Assert.Equal(i, store.Publish(topic, payload));
            Assert.Equal(0, store.EnsureConsumerGroup(topic, group));
            Assert.Equal(1, store.TombstoneBefore(topic, 1));
        }

        RemoveFixtureSegment(topic, 1);

        using var reopened = SonnetMqStore.Open(options);
        Assert.Equal(1, reopened.GetDiagnostics(topic).EarliestOffset);
        Assert.Equal(1, reopened.EnsureConsumerGroup(topic, group));
        Assert.Equal([2L, 3L], reopened.Pull(topic, group, 10).Select(static item => item.Offset));
        Assert.Equal([2L, 3L], reopened.Pull(topic, 0, 10).Select(static item => item.Offset));
        Assert.Equal(1, reopened.GetStats(topic).ConsumerOffsets[group]);
    }

    [Fact]
    public void ColdPull_AfterRestartWithGapBeforeHotTail_ReadsBothSidesWithoutMovingGroup()
    {
        const string topic = "recover.gap";
        const string group = "group";
        byte[] payload = new byte[100];
        using (var legacy = SonnetMqStore.Open(new SonnetMqOptions
        {
            Path = Path.Combine(_root, "sonnetmq.log"),
            OpenMode = SonnetMqOpenMode.SingleFile,
            RetentionInterval = TimeSpan.Zero,
        }))
        {
            Assert.Equal(0, legacy.Publish(topic, payload));
            Assert.Equal(0, legacy.EnsureConsumerGroup(topic, group));
        }

        var options = new SonnetMqOptions
        {
            Path = _root,
            SegmentMaxBytes = 160,
            HotTailMaxBytes = 200,
            RetentionInterval = TimeSpan.Zero,
            TrimAcknowledgedMessages = false,
        };
        using (var store = SonnetMqStore.Open(options))
        {
            for (int i = 1; i < 4; i++)
                Assert.Equal(i, store.Publish(topic, payload));
            Assert.Equal(1, store.TombstoneBefore(topic, 1));
        }

        RemoveFixtureSegment(topic, 2);

        using var reopened = SonnetMqStore.Open(options);
        Assert.Equal(4, reopened.Publish(topic, payload));
        Assert.Equal([1L, 3L, 4L], reopened.Pull(topic, group, 10).Select(static item => item.Offset));
        Assert.True(reopened.ColdPayloadBytesRead > 0);
        Assert.Equal(1, reopened.GetStats(topic).ConsumerOffsets[group]);
    }

    private void RemoveFixtureSegment(string topic, long baseOffset)
    {
        string topicFolder = Convert.ToHexString(Encoding.UTF8.GetBytes(topic));
        string segmentName = baseOffset.ToString("D20", System.Globalization.CultureInfo.InvariantCulture) + ".smqseg";
        string path = Path.Combine(_root, topicFolder, segmentName);
        Assert.True(File.Exists(path));
        File.Delete(path);
    }

    /// <summary>跨主题交错读取不能淘汰另一主题尚在使用的只读句柄。</summary>
    [Fact]
    public void ColdPull_AnotherTopicCannotCloseBorrowedHandle()
    {
        var options = new SonnetMqOptions { Path = _root, SegmentCacheSize = 1, RetentionInterval = TimeSpan.Zero };
        using (var store = SonnetMqStore.Open(options))
        {
            store.Publish("a", "first"u8);
            store.Publish("b", "second"u8);
        }
        using var reopened = SonnetMqStore.Open(options);
        bool interleaved = false;
        reopened.AfterColdHandleAcquireTestHook = topic =>
        {
            if (topic != "a")
                return;
            Assert.Equal("second"u8.ToArray(), Assert.Single(reopened.Pull("b", 0, 1)).Payload);
            interleaved = true;
        };
        Assert.Equal("first"u8.ToArray(), Assert.Single(reopened.Pull("a", 0, 1)).Payload);
        Assert.True(interleaved);
        reopened.AfterColdHandleAcquireTestHook = null;
        Assert.Equal("second"u8.ToArray(), Assert.Single(reopened.Pull("b", 0, 1)).Payload);
    }

    /// <summary>时间重置应看到未刷新的冷记录，且返回值与重开后的保留起点一致。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TimeReset_SeeksRetainedColdRecordsAndReturnsDurableOffset(bool flush)
    {
        var options = new SonnetMqOptions
        {
            Path = _root,
            HotTailMaxBytes = 1,
            FlushOnPublish = flush,
            RetentionInterval = TimeSpan.Zero,
        };
        using (var store = SonnetMqStore.Open(options))
        {
            store.Publish("t", [1]);
            store.Publish("t", [2]);
            store.Publish("t", [3]);
            Assert.Equal(0, store.ResetConsumerOffset("t", "g", SonnetMqOffsetResetMode.Time, 0));
            Assert.Equal(1, store.TombstoneBefore("t", 1));
            Assert.Equal(1, store.ResetConsumerOffset("t", "g", SonnetMqOffsetResetMode.Time, 0));
            Assert.Equal(1, store.GetStats("t").ConsumerOffsets["g"]);
        }
        using var reopened = SonnetMqStore.Open(options);
        Assert.Equal(1, reopened.GetStats("t").ConsumerOffsets["g"]);
        Assert.Equal(1, reopened.ResetConsumerOffset("t", "g", SonnetMqOffsetResetMode.Time, 0));
        Assert.Equal(1, Assert.Single(reopened.Pull("t", "g", 1)).Offset);
        Assert.Equal(3, reopened.ResetConsumerOffset("t", "g", SonnetMqOffsetResetMode.Time, DateTimeOffset.MaxValue.UtcTicks));
    }

    /// <summary>模拟时钟回拨，段内仍有新消息时不得按最后一条的时间误删整段。</summary>
    [Fact]
    public void TimeRetention_UsesNewestTimestampInSegmentAfterClockRollback()
    {
        // 36 字节定长头、单字节主题和单字节正文，每段恰放两条。
        const int recordSize = 38;
        var options = new SonnetMqOptions { Path = _root, SegmentMaxBytes = 2 * recordSize, RetentionInterval = TimeSpan.Zero };
        using (var store = SonnetMqStore.Open(options))
        {
            store.Publish("t", [1]);
            store.Publish("t", [2]);
            store.Publish("t", [3]);
        }
        string first = Path.Combine(_root, Convert.ToHexString("t"u8), "00000000000000000000.smqseg");
        using (var stream = File.Open(first, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            Assert.Equal(2 * recordSize, stream.Length);
            stream.Position = recordSize + 28;
            Span<byte> ticks = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(ticks, DateTimeOffset.UnixEpoch.UtcTicks);
            stream.Write(ticks);
        }

        using var reopened = SonnetMqStore.Open(options with { RetentionMaxAge = TimeSpan.FromDays(1) });
        Assert.Equal(0, reopened.GetDiagnostics("t").EarliestOffset);
        Assert.Equal([0L, 1L, 2L], reopened.Pull("t", 0, 3).Select(m => m.Offset).ToArray());
    }

    [Fact]
    public void ColdPull_SpansManySegments_RespectsSegmentCacheBound()
    {
        // 段数 ≫ SegmentCacheSize 时冷读跨全部段仍然正确返回，句柄 LRU 按容量关闭最久未用。
        var options = new SonnetMqOptions
        {
            Path = _root,
            HotTailMaxBytes = 64, // 极小热尾
            SegmentMaxBytes = 200, // 每段仅容几条
            SegmentCacheSize = 2, // 极小 LRU 容量
            OffsetIndexStride = 2,
            RetentionInterval = TimeSpan.Zero,
        };

        using var store = SonnetMqStore.Open(options);
        var payloads = Enumerable.Range(0, 32)
            .Select(i => Encoding.UTF8.GetBytes("seg-" + i))
            .ToArray();

        store.PublishMany(
            "iot.telemetry",
            payloads.Select(p => new SonnetMqPublishEntry(p)).ToArray());

        string[] segments = Directory.GetFiles(_root, "*.smqseg", SearchOption.AllDirectories);
        Assert.True(segments.Length > options.SegmentCacheSize, "测试前提：段数应 > SegmentCacheSize 才能真正压 LRU");

        var all = store.Pull("iot.telemetry", 0, 40);
        Assert.Equal(32, all.Count);
        for (int i = 0; i < 32; i++)
        {
            Assert.Equal(i, all[i].Offset);
            Assert.Equal(payloads[i], all[i].Payload);
        }
    }

    [Fact]
    public void ColdPull_AfterRestart_ReplaysBoundedAndReadsColdFromDisk()
    {
        // 驱逐后重启，replay 依然填充位置索引且 payload 不丢：pull 冷 offset 仍然返回原 payload。
        var options = new SonnetMqOptions
        {
            Path = _root,
            HotTailMaxBytes = 128,
            SegmentMaxBytes = 256,
            OffsetIndexStride = 4,
            RetentionInterval = TimeSpan.Zero,
        };

        var payloads = Enumerable.Range(0, 24)
            .Select(i => Encoding.UTF8.GetBytes("restart-" + i))
            .ToArray();

        using (var store = SonnetMqStore.Open(options))
        {
            store.PublishMany(
                "iot.telemetry",
                payloads.Select(p => new SonnetMqPublishEntry(p)).ToArray());
            Assert.Equal(24, store.GetStats("iot.telemetry").NextOffset);
        }

        using var reopened = SonnetMqStore.Open(options);
        Assert.Equal(24L, reopened.Publish("iot.telemetry", "published-after-restart"u8));
        var replayed = reopened.Pull("iot.telemetry", 0, 30);
        Assert.Equal(25, replayed.Count);
        for (int i = 0; i < 24; i++)
        {
            Assert.Equal(i, replayed[i].Offset);
            Assert.Equal(payloads[i], replayed[i].Payload);
        }
        Assert.Equal("published-after-restart"u8.ToArray(), replayed[^1].Payload);
    }

    /// <summary>使第二条记录的固定头或元数据恰好跨越段首 4 KiB 窗口，后续大正文不能改变控制记录位置。</summary>
    [Theory]
    [InlineData(12)]
    [InlineData(48)]
    public void Open_ReplaysHeadersAcrossWindowAndResetsBetweenSegments(int remaining)
    {
        const string topic = "window";
        var options = new SonnetMqOptions
        {
            Path = _root,
            SegmentMaxBytes = 300 * 1024,
            TrimAcknowledgedMessages = false,
            MessageIdDeduplicationWindow = 16,
            RetentionInterval = TimeSpan.Zero
        };
        var id = new SonnetMqPublishOptions(new Dictionary<string, string>
        {
            ["message-id"] = "cross-window",
            ["tag"] = new string('x', 8192)
        });
        var large = new byte[280 * 1024];
        large[^1] = 77;
        using (var writer = SonnetMqStore.Open(options))
        {
            writer.Publish(topic, new byte[4096 - remaining - 36 - topic.Length]);
            writer.Publish(topic, large, id);
            writer.Ack(topic, "group", 0);
            writer.Publish(topic, new byte[16 * 1024]);
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var store = SonnetMqStore.Open(options, deadline.Token);
        Assert.Equal(2, store.ReplayedSegments);
        Assert.True(store.ReplaySegmentBytes > 300 * 1024);
        Assert.Equal(0, store.ColdPayloadBytesRead);
        Assert.Equal(1, store.Publish(topic, "duplicate"u8, id));
        var messages = store.Pull(topic, "group", 2);
        Assert.Equal([1L, 2L], messages.Select(m => m.Offset));
        Assert.Equal(large, messages[0].Payload);
        Assert.Equal(new string('x', 8192), messages[0].Headers["tag"]);
        Assert.Equal(16 * 1024, messages[1].Payload.Length);
    }

    /// <summary>已取消的打开不截短未处理的活跃尾部，下次正常打开仍能恢复。</summary>
    [Fact]
    public void Open_CancelledBeforeReplayLeavesTailUntouched()
    {
        var options = new SonnetMqOptions { Path = _root, RetentionInterval = TimeSpan.Zero };
        using (var writer = SonnetMqStore.Open(options))
            writer.Publish("a", "record"u8);
        string path = Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, "61"), "*.smqseg").Take(2));
        var length = new FileInfo(path).Length;
        using (var stream = File.Open(path, FileMode.Append, FileAccess.Write, FileShare.None))
            stream.Write(new byte[4097]);
        Assert.Throws<OperationCanceledException>(() => SonnetMqStore.Open(options, new CancellationToken(true)));
        Assert.Equal(length + 4097, new FileInfo(path).Length);
        using var reopened = SonnetMqStore.Open(options);
        Assert.Equal(length, new FileInfo(path).Length);
        Assert.Equal(1, reopened.GetStats("a").NextOffset);
    }

    [Fact]
    public void Open_WithLargeNativeHistory_DefersPayloadsAndRestoresHeaderDeduplication()
    {
        const string topic = "bounded-replay";
        const int recordCount = 128;
        var payload = new byte[128 * 1024];
        var options = new SonnetMqOptions
        {
            Path = _root,
            TrimAcknowledgedMessages = false,
            RetentionInterval = TimeSpan.Zero,
        };
        using (var store = SonnetMqStore.Open(options))
        {
            for (var i = 0; i < recordCount; i++)
            {
                payload[0] = (byte)i;
                Assert.Equal(i, store.Publish(topic, payload, new SonnetMqPublishOptions(
                    new Dictionary<string, string> { ["message-id"] = $"evt-{i}", ["label"] = "恢复😀" })));
            }
            Assert.Equal(64L, store.Ack(topic, "group", 63));
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        using var reopened = SonnetMqStore.Open(options);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.InRange(allocated, 0, 4L * 1024 * 1024);
        Assert.Equal(64L, reopened.GetStats(topic).ConsumerOffsets["group"]);
        Assert.Equal(100L, reopened.Publish(topic, "duplicate"u8, new SonnetMqPublishOptions(
            new Dictionary<string, string> { ["message-id"] = "evt-100" })));
        SonnetMqMessage message = Assert.Single(reopened.Pull(topic, "group", 1));
        Assert.Equal(64L, message.Offset);
        Assert.Equal(64, message.Payload[0]);
        Assert.Equal(payload.Length, message.Payload.Length);
        Assert.Equal("evt-64", message.Headers["message-id"]);
        Assert.Equal("恢复😀", message.Headers["label"]);
        Assert.Equal(payload.Length, reopened.ColdPayloadBytesRead);
    }

    [Fact]
    public void HotTailCompaction_PreservesAckBoundaryAndRestartsAfterEmptying()
    {
        const string topic = "iot.telemetry";
        var options = new SonnetMqOptions
        {
            Path = _root,
            HotTailMaxBytes = 4 * sizeof(int),
            SegmentMaxBytes = 256,
            OffsetIndexStride = 3,
            AckRetentionMinOffsetDelta = 1,
            RetentionInterval = TimeSpan.Zero,
        };

        using (var store = SonnetMqStore.Open(options))
        {
            store.PublishMany(topic, Enumerable.Range(0, 24)
                .Select(i => new SonnetMqPublishEntry(BitConverter.GetBytes(i))).ToArray());
            store.Ack(topic, "iotsharp", 21);
            store.PublishMany(topic, Enumerable.Range(24, 7)
                .Select(i => new SonnetMqPublishEntry(BitConverter.GetBytes(i))).ToArray());
            var retained = store.Pull(topic, "iotsharp", 20);
            Assert.Equal(Enumerable.Range(22, 9), retained.Select(message => BitConverter.ToInt32(message.Payload)));
            Assert.True(store.ColdPayloadBytesRead > 0);
        }

        using var reopened = SonnetMqStore.Open(options);
        var replayed = reopened.Pull(topic, "iotsharp", 20);
        Assert.Equal(Enumerable.Range(22, 9).Select(i => (long)i), replayed.Select(message => message.Offset));
        Assert.Equal(Enumerable.Range(22, 9), replayed.Select(message => BitConverter.ToInt32(message.Payload)));
        Assert.True(reopened.ColdPayloadBytesRead > 0);
        Assert.Equal(31L, reopened.TombstoneBefore(topic, 31));
        Assert.Empty(reopened.Pull(topic, "iotsharp", 20));
        Assert.Equal(31L, reopened.Publish(topic, BitConverter.GetBytes(31)));
        var next = Assert.Single(reopened.Pull(topic, "iotsharp", 20));
        Assert.Equal(31L, next.Offset);
        Assert.Equal(31, BitConverter.ToInt32(next.Payload));
    }

    [Fact]
    public void HotTailCompaction_RetainsLegacyPrefixUntilTombstoned()
    {
        const string topic = "iot.telemetry";
        using (var legacy = SonnetMqStore.Open(new SonnetMqOptions
        {
            Path = Path.Combine(_root, "sonnetmq.log"),
            OpenMode = SonnetMqOpenMode.SingleFile,
            RetentionInterval = TimeSpan.Zero,
        }))
        {
            Assert.Equal(0L, legacy.Publish(topic, "legacy-payload"u8));
        }

        var options = new SonnetMqOptions
        {
            Path = _root,
            HotTailMaxBytes = sizeof(int),
            RetentionInterval = TimeSpan.Zero,
        };
        using (var store = SonnetMqStore.Open(options))
        {
            for (int i = 1; i <= 3; i++)
                Assert.Equal(i, store.Publish(topic, BitConverter.GetBytes(i)));
        }

        using var reopened = SonnetMqStore.Open(options);
        var pinned = reopened.Pull(topic, 0, 10);
        Assert.Equal([0L, 1L, 2L, 3L], pinned.Select(message => message.Offset));
        Assert.Equal("legacy-payload"u8.ToArray(), pinned[0].Payload);
        Assert.Equal(0L, reopened.ColdPayloadBytesRead);
        Assert.Equal(1L, reopened.TombstoneBefore(topic, 1));
        Assert.Equal(4L, reopened.Publish(topic, BitConverter.GetBytes(4)));
        var retained = reopened.Pull(topic, 0, 10);
        Assert.Equal([1L, 2L, 3L, 4L], retained.Select(message => message.Offset));
        Assert.Equal([1, 2, 3, 4], retained.Select(message => BitConverter.ToInt32(message.Payload)));
        Assert.True(reopened.ColdPayloadBytesRead > 0);
    }

    [Fact]
    public void TrimRetention_ByAge_DiscardsFullyExpiredSegmentsAndKeepsActive()
    {
        // 按段粒度：Sleep 使旧段整段超龄 → cutoff 推进至该段之后 baseOffset；活跃段永不裁剪。
        var options = new SonnetMqOptions
        {
            Path = _root,
            SegmentMaxBytes = 200,
            RetentionMaxAge = TimeSpan.FromMilliseconds(150),
            RetentionInterval = TimeSpan.Zero,
        };

        using var store = SonnetMqStore.Open(options);
        store.PublishMany(
            "iot.telemetry",
            Enumerable.Range(0, 12)
                .Select(i => new SonnetMqPublishEntry(Encoding.UTF8.GetBytes("old-" + i)))
                .ToArray());

        string[] segmentsBefore = Directory.GetFiles(_root, "*.smqseg", SearchOption.AllDirectories);
        Assert.True(segmentsBefore.Length >= 2, "测试前提：应产生多个段");

        Thread.Sleep(400);
        // 追加一批新记录 → 落在新活跃段（活跃段的最新记录必然新鲜、不裁）。
        store.PublishMany(
            "iot.telemetry",
            Enumerable.Range(0, 3)
                .Select(i => new SonnetMqPublishEntry(Encoding.UTF8.GetBytes("fresh-" + i)))
                .ToArray());

        store.TrimRetention();

        var stats = store.GetStats("iot.telemetry");
        Assert.True(stats.NextOffset - stats.MessageCount > 0, "按段粒度裁剪后应有 TrimmedBeforeOffset 推进");

        // 活跃段仍在，剩余消息可读、offset 单调、payload 正确。
        string[] segmentsAfter = Directory.GetFiles(_root, "*.smqseg", SearchOption.AllDirectories);
        Assert.True(segmentsAfter.Length >= 1);
        var remaining = store.Pull("iot.telemetry", 0, 50);
        Assert.NotEmpty(remaining);
        for (int i = 1; i < remaining.Count; i++)
            Assert.Equal(remaining[i - 1].Offset + 1, remaining[i].Offset);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    // ────────────────────────────── WaitForMessagesAsync (#236) ──────────────────────────────

    [Fact]
    public async Task WaitForMessages_DataAlreadyPresent_ReturnsImmediately()
    {
        using var store = Open();
        store.Publish("iot.telemetry", Encoding.UTF8.GetBytes("a"));

        long start = await store.WaitForMessagesAsync("iot.telemetry", 0, CancellationToken.None).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(0, start);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WaitForMessages_WakesOnPublish(bool groupCommit)
    {
        var options = new SonnetMqOptions
        {
            Path = _root,
            GroupCommitPublish = groupCommit,
        };
        using var store = SonnetMqStore.Open(options);

        // 订阅先于任何消息：应挂起。
        ValueTask<long> waitTask = store.WaitForMessagesAsync("iot.telemetry", 0, CancellationToken.None);
        Assert.False(waitTask.IsCompleted);

        store.Publish("iot.telemetry", Encoding.UTF8.GetBytes("hello"));

        long start = await waitTask.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, start);
        Assert.Single(store.Pull("iot.telemetry", start, 10));
    }

    [Fact]
    public async Task WaitForMessages_AfterTrimGap_ReturnsAdvancedOffset()
    {
        var options = new SonnetMqOptions { Path = _root, OffsetIndexStride = 1 };
        using var store = SonnetMqStore.Open(options);
        store.PublishMany(
            "iot.telemetry",
            Enumerable.Range(0, 6)
                .Select(i => new SonnetMqPublishEntry(Encoding.UTF8.GetBytes(i.ToString())))
                .ToArray());

        // 裁掉 offset < 4，请求方仍从 0 起 → 有效起点应前移到 4，不空转。
        store.TombstoneBefore("iot.telemetry", 4);

        long start = await store.WaitForMessagesAsync("iot.telemetry", 0, CancellationToken.None).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(4, start);
    }

    [Fact]
    public async Task WaitForMessages_Cancellation_Throws()
    {
        using var store = Open();
        using var cts = new CancellationTokenSource();

        ValueTask<long> waitTask = store.WaitForMessagesAsync("iot.telemetry", 0, cts.Token);
        Assert.False(waitTask.IsCompleted);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waitTask);
    }

    [Fact]
    public async Task WaitForMessages_StoreDisposed_FaultsWaiter()
    {
        var store = Open();
        ValueTask<long> waitTask = store.WaitForMessagesAsync("iot.telemetry", 0, CancellationToken.None);
        Assert.False(waitTask.IsCompleted);

        store.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await waitTask);
    }

    private SonnetMqStore Open(int offsetIndexStride = 1024)
        => SonnetMqStore.Open(new SonnetMqOptions { Path = _root, OffsetIndexStride = offsetIndexStride });
}
