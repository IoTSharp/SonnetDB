using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SonnetDB.Engine;
using SonnetDB.Kv;
using SonnetMQ;
using Xunit;

namespace SonnetDB.Core.Tests.Mq;

/// <summary>覆盖收件箱合并决定的连续位点校验、取消、重开和跨页核验。</summary>
public sealed class SonnetMqInboxTests : IDisposable
{
    private const string Topic = "events.measurement";
    private const string Group = "receiver";
    private static readonly SonnetMqInboxRequest Read = new() { Action = "read", ConsumerGroup = Group };
    private readonly string _root = Directory.CreateTempSubdirectory("smq-inbox-test-").FullName;

    private SonnetMqOptions Options => new()
    {
        Path = Path.Combine(_root, "store"),
        OpenMode = SonnetMqOpenMode.Directory,
        RetentionInterval = TimeSpan.Zero,
        HotTailMaxBytes = 1,
        TrimAcknowledgedMessages = false
    };

    private static SonnetMqInboxDecision Skip(int offset) => new()
    {
        Offset = offset,
        Fingerprint = $"business-{offset}",
        Status = "skipped"
    };

    private static SonnetMqInboxRequest Register(int count) => Read with
    {
        Action = "register",
        BatchId = Guid.NewGuid(),
        Payload = [3, 4],
        Sources = Enumerable.Range(0, count)
            .Select(i => new SonnetMqInboxSource { Offset = i, Identity = $"source-{i}" }).ToArray()
    };

    /// <summary>单条与 640 条、跨冷热及大正文分页，确认后重开与重复请求不会再次推进。</summary>
    [Theory]
    [InlineData(1, 2, 0)]
    [InlineData(640, 2, 3)]
    [InlineData(6, 1048576, 3)]
    public void DecideAck_RecoversProofAndUsesBoundedSourcePages(int count, int size, int expectedPages)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var request = Register(count);
        var complete = Read with
        {
            Action = "decide_ack",
            Offset = count - 1,
            Decisions = Enumerable.Range(0, count).Select(Skip).ToArray()
        };
        string proof;
        using (var store = SonnetMqStore.Open(Options))
        {
            store.EnsureConsumerGroup(Topic, Group);
            store.PublishMany(Topic, Enumerable.Range(0, count).Select(_ => new SonnetMqPublishEntry(new byte[size])).ToArray());
            store.ProcessInbox(Topic, Read with { Action = "enable" }, token);
            var status = store.ProcessInbox(Topic, Read, token);
            Assert.True(status.SupportsDecideAck);
            Assert.False(status.HasPendingBatches);
            int pages = 0;
            store.AfterColdHandleAcquireTestHook = _ => pages++;
            Assert.True(store.ProcessInbox(Topic, request, token).Acquired);
            Assert.Equal(expectedPages, pages);
            Assert.True(store.ProcessInbox(Topic, Read, token).HasPendingBatches);
            var result = Read with { Action = "result", BatchId = request.BatchId, Results = Enumerable.Repeat((byte)1, count).ToArray() };
            store.ProcessInbox(Topic, result, token);
            store.ProcessInbox(Topic, result, token);
            store.ProcessInbox(Topic, result with { Results = new byte[count] }, token);
            var reply = store.ProcessInbox(Topic, complete, token);
            Assert.Equal(count, reply.NextOffset);
            Assert.False(reply.HasPendingBatches);
            proof = reply.LastProof;
            Assert.NotEmpty(proof);
        }

        using var reopened = SonnetMqStore.Open(Options);
        Assert.Equal(count, reopened.GetStats(Topic).ConsumerOffsets[Group]);
        Assert.Equal(proof, reopened.ProcessInbox(Topic, complete, token).LastProof);
        Assert.Empty(reopened.ProcessInbox(Topic, Read, token).Batches);
    }

    /// <summary>禁止越过缺口、覆盖已认领状态或将未完成的后缀计入成功。</summary>
    [Fact]
    public void DecideAck_ValidatesAllBeforeSavingAndPreservesSuffix()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var store = SonnetMqStore.Open(Options);
        store.EnsureConsumerGroup(Topic, Group);
        store.PublishMany(Topic, [new(new byte[] { 1 }), new(new byte[] { 2 }), new(new byte[] { 3 })]);
        store.ProcessInbox(Topic, Read with { Action = "enable" }, token);
        var request = Register(3);
        store.ProcessInbox(Topic, request, token);
        var complete = Read with { Action = "decide_ack", Offset = 1, Decisions = [Skip(0), Skip(1)] };
        var result = Read with { Action = "result", BatchId = request.BatchId, Results = [1, 0, 1] };
        store.ProcessInbox(Topic, result, token);
        Assert.Throws<InvalidOperationException>(() => store.ProcessInbox(Topic, complete, token));
        store.ProcessInbox(Topic, result with { Results = [0, 1, 0] }, token);
        Assert.Throws<OperationCanceledException>(() => store.ProcessInbox(Topic, complete, new CancellationToken(true)));
        Assert.Throws<ArgumentException>(() => store.ProcessInbox(Topic, complete with { Decisions = [] }, token));
        Assert.Throws<ArgumentException>(() => store.ProcessInbox(Topic, complete with { Decisions = [Skip(2)] }, token));
        Assert.Throws<ArgumentException>(() => store.ProcessInbox(Topic, complete with { Decisions = [Skip(1) with { ClaimId = Guid.NewGuid() }] }, token));
        Assert.Throws<InvalidOperationException>(() => store.ProcessInbox(Topic, complete with { Decisions = [Skip(0)] }, token));
        Assert.Throws<InvalidOperationException>(() => store.ProcessInbox(Topic, complete with { Decisions = [Skip(0), Skip(0)] }, token));
        Assert.Empty(Assert.Single(store.ProcessInbox(Topic, Read, token).Batches).Decisions);
        Assert.Equal(0, store.GetStats(Topic).ConsumerOffsets[Group]);
        var first = store.ProcessInbox(Topic, complete, token);
        Assert.Equal(2, first.NextOffset);
        Assert.True(first.HasPendingBatches);

        var started = Skip(2) with { Status = "started", ClaimId = Guid.NewGuid() };
        store.ProcessInbox(Topic, Read with { Action = "decide", Decisions = [started] }, token);
        var last = complete with { Offset = 2, Decisions = [Skip(2)] };
        Assert.Throws<InvalidOperationException>(() => store.ProcessInbox(Topic, last, token));
        Assert.Throws<ArgumentException>(() => store.ProcessInbox(Topic, last with { Decisions = [started] }, token));
        Assert.Equal(2, store.GetStats(Topic).ConsumerOffsets[Group]);
        store.ProcessInbox(Topic, Read with { Action = "decide", Decisions = [started with { Status = "completed" }] }, token);
        var ack = store.ProcessInbox(Topic, Read with { Action = "ack", Offset = 2 }, token);
        Assert.Equal(3, ack.NextOffset);
        Assert.False(ack.HasPendingBatches);
    }

    private static string WindowKey => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Topic.Length}:{Topic}{Group}")));

    private KvKeyspace OpenPrivateStore() => KvKeyspace.Open("mq_inbox_v1", Path.Combine(Options.Path, ".inbox-v1"),
        new KvOptions { SyncWalOnEveryWrite = true });

    private static int StoredFormat(KvKeyspace kv)
    {
        var data = Assert.IsType<KvEntry>(kv.GetEntry(WindowKey)).Value.Span;
        var raw = new byte[BinaryPrimitives.ReadInt32LittleEndian(data)];
        Assert.True(BrotliDecoder.TryDecompress(data[36..], raw, out int count));
        Assert.Equal(raw.Length, count);
        using var json = JsonDocument.Parse(raw);
        return json.RootElement.GetProperty("Format").GetInt32();
    }

    /// <summary>模拟决定、控制记录及归档三个提交边界的中断，按真实原组恢复并检查清理。</summary>
    [Theory]
    [InlineData("decided")]
    [InlineData("acked")]
    [InlineData("archived")]
    public async Task Incremental_RecoversCommitBoundaryWithoutLosingOriginalRequest(string stage)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var db = Tsdb.Open(new TsdbOptions { RootDirectory = Path.Combine(_root, "receipts") });
        var register = Register(2) with
        {
            Payload = """
                {"precision":"ms","points":[
                  {"measurement":"cpu","t":10,"fields":{"value":1}},
                  {"measurement":"cpu","t":11,"fields":{"value":2}}]}
                """u8.ToArray()
        };
        string dataKey = $"{WindowKey}:data:{register.BatchId:N}";
        var enable = Read with { Action = "enable", ReceiptDatabase = "telemetry" };
        var incremental = enable with { Action = "enable_incremental" };
        var complete = Read with { Action = "decide_ack", Offset = 1, Decisions = [Skip(1)] };
        SonnetMqInboxResponse Apply(SonnetMqStore mq, SonnetMqInboxRequest request) =>
            mq.ProcessInbox(Topic, request, _ => db, token);
        string snapshot = Path.Combine(_root, "snapshot");
        using (var mq = SonnetMqStore.Open(Options, token))
        {
            mq.EnsureConsumerGroup(Topic, Group);
            mq.PublishMany(Topic, [new(new byte[] { 1 }), new(new byte[] { 2 })]);
            Assert.False(Apply(mq, enable).Incremental);
            Assert.Throws<InvalidOperationException>(() => Apply(mq, incremental with { Offset = 1 }));
            Assert.Throws<InvalidOperationException>(() => Apply(mq, incremental with { ReceiptDatabase = "other" }));
            Assert.True(Apply(mq, incremental).Incremental);
            Assert.True(Apply(mq, register).Acquired);
            Assert.Throws<InvalidOperationException>(() => Apply(mq, incremental with { Action = "disable_incremental" }));
        }
        long originalVersion;
        using (var kv = OpenPrivateStore())
        {
            // 旧服务端只接受绑定库格式 2，格式 3 在相同信封的 Format 字段明确拒读。
            Assert.Equal(3, StoredFormat(kv));
            originalVersion = Assert.IsType<KvEntry>(kv.GetEntry(dataKey)).Version;
            Assert.Equal(originalVersion, Assert.IsType<KvEntry>(kv.GetEntry(WindowKey)).Version);
        }
        using (var mq = SonnetMqStore.Open(Options, token))
        {
            var restored = Assert.Single(Apply(mq, Read).Batches);
            Assert.Equal(register.Payload, restored.Payload);
            Assert.Equal(register.Sources, restored.Sources);
            Assert.Equal(2, (await db.WriteReceiptAsync(register.BatchId, null, register.Payload, token)).Inserted);
            Apply(mq, Read with { Action = "result", BatchId = register.BatchId, Results = [1, 1] });
            var partial = Apply(mq, complete with { Offset = 0, Decisions = [Skip(0)] });
            Assert.Equal(1, partial.NextOffset);
            Assert.True(partial.HasPendingBatches);
            mq.CreateSnapshot(snapshot);
            mq.InboxCommitTestHook = current =>
            {
                if (current == stage)
                    throw new IOException("受控中断");
            };
            Assert.Throws<IOException>(() => Apply(mq, complete));
            Assert.Equal(stage == "decided" ? 1 : 2, mq.GetStats(Topic).ConsumerOffsets[Group]);
        }
        using (var kv = OpenPrivateStore())
        {
            Assert.Equal(originalVersion, Assert.IsType<KvEntry>(kv.GetEntry(dataKey)).Version);
            Assert.True(Assert.IsType<KvEntry>(kv.GetEntry(WindowKey)).Version > originalVersion);
        }
        string proof;
        using (var reopened = SonnetMqStore.Open(Options, token))
        {
            var active = Apply(reopened, Read);
            if (stage == "decided")
                Assert.Equal(2, Assert.Single(active.Batches).Decisions.Length);
            var reply = Apply(reopened, complete);
            Assert.False(reply.HasPendingBatches);
            Assert.Equal(2, reply.NextOffset);
            Assert.NotEmpty(reply.LastProof);
            proof = reply.LastProof;
            Assert.False(Apply(reopened, incremental with { Action = "disable_incremental", Offset = 2 }).Incremental);
        }
        using (var kv = OpenPrivateStore())
        {
            Assert.Equal(2, StoredFormat(kv));
            Assert.Null(kv.GetEntry(dataKey));
            Assert.NotNull(kv.GetEntry(WindowKey + ":1"));
        }

        string copyPath = Path.Combine(_root, "copy");
        SonnetMqStore.RestoreSnapshot(snapshot, copyPath);
        using var copy = SonnetMqStore.Open(Options with { Path = copyPath }, token);
        var batch = Assert.Single(Apply(copy, Read).Batches);
        Assert.Equal(register.Payload, batch.Payload);
        Assert.Equal(2, batch.Sources.Length);
        Assert.Equal(proof, Apply(copy, complete).LastProof);
    }

    /// <summary>不可变正文丢失或损坏时不重建窗口，不推进任何消息。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Incremental_MissingOrDamagedBlockFailsClosed(bool missing)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var db = Tsdb.Open(new TsdbOptions { RootDirectory = Path.Combine(_root, "receipts") });
        var register = Register(1);
        var enable = Read with { Action = "enable", ReceiptDatabase = "telemetry" };
        using (var mq = SonnetMqStore.Open(Options, token))
        {
            mq.EnsureConsumerGroup(Topic, Group);
            mq.Publish(Topic, [1]);
            mq.ProcessInbox(Topic, enable, _ => db, token);
            mq.ProcessInbox(Topic, enable with { Action = "enable_incremental" }, _ => db, token);
            mq.ProcessInbox(Topic, register, _ => db, token);
        }
        using (var kv = OpenPrivateStore())
        {
            string dataKey = $"{WindowKey}:data:{register.BatchId:N}";
            var entry = Assert.IsType<KvEntry>(kv.GetEntry(dataKey));
            if (missing)
                Assert.True(kv.Delete(dataKey));
            else
            {
                byte[] corrupted = entry.Value.ToArray();
                corrupted[8] ^= 1;
                Assert.True(kv.CompareAndSet(dataKey, entry.Version, corrupted).Succeeded);
            }
        }
        using var reopened = SonnetMqStore.Open(Options, token);
        Assert.Throws<InvalidDataException>(() => reopened.ProcessInbox(Topic, Read, _ => db, token));
        Assert.Throws<InvalidDataException>(() => reopened.ProcessInbox(Topic, Read with { Action = "ack" }, _ => db, token));
        Assert.Equal(0, reopened.GetStats(Topic).ConsumerOffsets[Group]);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        var directory = new DirectoryInfo(_root);
        if (directory.Exists && directory.Name.StartsWith("smq-inbox-test-", StringComparison.Ordinal)
            && directory.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
            directory.Delete(recursive: true);
    }
}
