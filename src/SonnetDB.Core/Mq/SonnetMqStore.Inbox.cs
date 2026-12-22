using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SonnetDB.Diagnostics;
using SonnetDB.Engine;
using SonnetDB.Kv;

namespace SonnetMQ;

internal sealed class InboxWindow
{
    public required string Topic { get; init; }
    public required string Group { get; init; }
    public required long Next { get; set; }
    public required int Format { get; set; }
    public string ReceiptDatabase { get; set; } = string.Empty;
    public string LastProof { get; set; } = "";
    public List<SonnetMqInboxBatch> Batches { get; init; } = [];
    public Dictionary<Guid, string> MessageDigests { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<Guid, string>? ImmutableDigests { get; set; }
}

[JsonSerializable(typeof(InboxImmutableBatch))]
[JsonSerializable(typeof(InboxWindow))]
[JsonSerializable(typeof(SonnetMqInboxBatch[]))]
internal sealed partial class InboxJsonContext : JsonSerializerContext;

public sealed partial class SonnetMqStore
{
    private const int InboxMaxPoints = 2048;
    private const int InboxMaxBytes = 16 * 1024 * 1024;
    private readonly object _inboxSync = new();
    private readonly object[] _inboxLocks = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();
    private KvKeyspace? _inbox;
    internal Action<string>? InboxCommitTestHook { get; set; }

    /// <summary>仅在有监听器时计时。调用点只使用固定阶段名。</summary>
    private readonly struct InboxTiming(string stage) : IDisposable
    {
        private readonly long _started = SonnetDbMeter.InboxDuration.Enabled ? Stopwatch.GetTimestamp() : 0;

        public void Dispose()
        {
            if (_started != 0)
                SonnetDbMeter.InboxDuration.Record(Stopwatch.GetElapsedTime(_started).TotalMilliseconds,
                    new KeyValuePair<string, object?>("stage", stage));
        }
    }

    /// <summary>快照与关闭均已独占快照锁。先排空私有 KV 后台压实，再复制目录。</summary>
    private void CloseInbox()
    {
        _inbox?.Dispose();
        _inbox = null;
    }

    /// <summary>
    /// 对目录模式的精确主题和已注册消费组执行可靠消费操作。持久状态由 MQ 独占，
    /// 普通数据库的 KV 权限不能读写。写入回执与处理决定由获授权的消费者分别上报。
    /// </summary>
    /// <param name="topic">含数据库前缀的队列主题。</param>
    /// <param name="request">版本一的收件箱请求，enable 只能由管理入口调用。</param>
    /// <param name="token">取消后调用者须按原消费组查询结果。</param>
    /// <returns>消费组的真实下一位点、执行权或活动批次。</returns>
    public SonnetMqInboxResponse ProcessInbox(string topic, SonnetMqInboxRequest request, CancellationToken token = default)
        => ProcessInbox(topic, request, null, token);

    /// <summary>由服务端在当前请求权限内解析已持久化的回执库。无解析器的调用不能访问绑定组。</summary>
    internal SonnetMqInboxResponse ProcessInbox(string topic, SonnetMqInboxRequest request,
        Func<string, Tsdb>? resolveReceiptDatabase, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateTopic(topic);
        ValidateConsumerGroup(request.ConsumerGroup);
        if (_options.OpenMode == SonnetMqOpenMode.SingleFile)
            throw new InvalidOperationException("收件箱需要目录模式。");
        token.ThrowIfCancellationRequested();
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{topic.Length}:{topic}{request.ConsumerGroup}")));
        _snapshotGate.EnterReadLock();
        try
        {
            EnsureNotDisposed();
            KvKeyspace store;
            lock (_inboxSync)
                store = _inbox ??= KvKeyspace.Open("mq_inbox_v1", Path.Combine(RootDirectory, ".inbox-v1"),
                    new KvOptions { SyncWalOnEveryWrite = true });
            lock (_inboxLocks[(uint)key.GetHashCode(StringComparison.Ordinal) % _inboxLocks.Length])
            {
                token.ThrowIfCancellationRequested();
                return ProcessInboxLocked(store, key, topic, request, resolveReceiptDatabase, token);
            }
        }
        finally
        {
            _snapshotGate.ExitReadLock();
        }
    }

    private SonnetMqInboxResponse ProcessInboxLocked(KvKeyspace store, string key, string topic,
        SonnetMqInboxRequest request, Func<string, Tsdb>? resolveReceiptDatabase, CancellationToken token)
    {
        var group = request.ConsumerGroup;
        var stats = GetStats(topic);
        if (!stats.ConsumerOffsets.TryGetValue(group, out long next)
            || next < stats.NextOffset - stats.MessageCount || next > stats.NextOffset)
            throw new InvalidOperationException("原消费组未注册或已越过保留区间。");
        bool enabled = IsReliableConsumer(topic, group);
        if (request.Action == "enable" && request.Offset != next || !enabled && request.Action != "enable")
            throw new InvalidOperationException("组未启用可靠消费或切换位点不一致。");

        var row = store.GetEntry(key, token);
        long version = row?.Version ?? 0;
        var requestedDatabase = request.ReceiptDatabase ?? string.Empty;
        var state = row == null
            ? new InboxWindow
            {
                Topic = topic,
                Group = group,
                Next = next,
                ReceiptDatabase = requestedDatabase,
                Format = requestedDatabase.Length == 0 ? 1 : 2
            }
            : DecodeInbox(row.Value.Span);
        // 绑定回执库的组使用独立格式版本，旧实现必须拒绝，不能按普通上报结果放行。
        if (state.Topic != topic || state.Group != group || state.Next > next
            || state.ReceiptDatabase == null || (state.ReceiptDatabase.Length == 0 ? state.Format != 1 : state.Format is not (2 or 3))
            || (state.Format == 3) != (state.ImmutableDigests != null)
            || enabled && row == null || !enabled && (state.Next != next || state.Batches.Count != 0))
            throw new InvalidDataException("收件箱缺失或与原组不一致，禁止重建。");
        if ((request.Action == "enable" || requestedDatabase.Length != 0)
            && state.ReceiptDatabase != requestedDatabase)
            throw new InvalidOperationException("不能改变已登记的回执库。");
        Tsdb? receiptDb = state.ReceiptDatabase.Length == 0 ? null
            : resolveReceiptDatabase?.Invoke(state.ReceiptDatabase)
                ?? throw new InvalidOperationException("绑定的回执库不可用。");
        var immutable = state.Format == 3 ? LoadImmutableBatches(store, key, state, token) : null;

        void Save()
        {
            version = state.Format == 3
                ? SaveIncrementalInbox(store, key, version, state, immutable ??= [], token)
                : SaveInbox(store, key, version, state, token);
        }
        if (!enabled)
        {
            // 只有持久化空窗口成功后才能封闭普通 ACK 路径。操作中断时必须再次核实同一队首。
            if (row == null)
                Save();
            EnableReliableConsumer(topic, group, next);
        }
        if (state.Next != next)
        {
            // 已经持久化 MQ ACK，但尚未压缩活动窗口。按已确认位点补记，不能重做业务。
            ArchiveInbox(store, key, state, next - 1, token);
            Save();
        }
        bool acquired = false;
        switch (request.Action)
        {
            case "enable":
            case "read":
                break;
            case "enable_incremental":
            case "disable_incremental":
                if (receiptDb == null || requestedDatabase != state.ReceiptDatabase || request.Offset != state.Next
                    || state.Batches.Count != 0 || state.MessageDigests.Count != 0 || immutable?.Count > 0)
                    throw new InvalidOperationException("变更窗口格式需要精确绑定、空活动窗口与当前消费位点。");
                int desired = request.Action == "enable_incremental" ? 3 : 2;
                if (state.Format != desired)
                {
                    state.Format = desired;
                    state.ImmutableDigests = null;
                    Save();
                }
                break;
            case "register":
                using (new InboxTiming("register_sources"))
                    RegisterInbox(state, request, stats.NextOffset, token);
                Save();
                acquired = true;
                break;
            case "result":
                // 重放仍重新核对物理回执。全未知或相同结果不会改写已登记窗口。
                using (new InboxTiming("result"))
                {
                    if (RecordInboxResults(state, request, receiptDb, token))
                        Save();
                }
                break;
            case "decide":
                acquired = DecideInbox(state, request.Decisions);
                if (acquired)
                    Save();
                break;
            case "verify":
                VerifyInboxPrefix(state, request.Offset);
                VerifyReceiptPrefix(receiptDb, state, request.Offset, token);
                break;
            case "decide_ack":
            case "ack":
                bool combined = request.Action == "decide_ack";
                if (combined && (request.Decisions is not { Length: > 0 and <= InboxMaxPoints }
                    || request.Decisions.Any(d => d == null || d.Status != "skipped" || d.ClaimId != Guid.Empty
                        || d.Offset < 0 || d.Offset > request.Offset)))
                    throw new ArgumentException("合并确认只接受前缀内的无执行决定。", nameof(request));
                if (request.Offset >= 0 && request.Offset == state.Next - 1)
                    break;
                bool changed = combined && DecideInbox(state, request.Decisions);
                VerifyInboxPrefix(state, request.Offset);
                // 先使全部决定可恢复，再重新核对回执。此后即使 ACK 的响应丢失，也能按原位点补记归档。
                if (changed)
                    Save();
                InboxCommitTestHook?.Invoke("decided");
                using (new InboxTiming("verify_receipts"))
                    VerifyReceiptPrefix(receiptDb, state, request.Offset, token);
                token.ThrowIfCancellationRequested();
                using (new InboxTiming("ack_control"))
                    AckReliable(topic, group, state.Next, request.Offset);
                SonnetDbMeter.InboxAcknowledged.Add(request.Offset - state.Next + 1);
                InboxCommitTestHook?.Invoke("acked");
                using (new InboxTiming("archive"))
                    ArchiveInbox(store, key, state, request.Offset, token);
                InboxCommitTestHook?.Invoke("archived");
                Save();
                break;
            default:
                throw new ArgumentException("未知收件箱操作。", nameof(request));
        }

        return new SonnetMqInboxResponse
        {
            SupportsDecideAck = true,
            Incremental = state.Format == 3,
            HasPendingBatches = request.Action is "read" or "ack" or "decide_ack" ? state.Batches.Count != 0 : null,
            NextOffset = state.Next,
            LastProof = state.LastProof,
            Acquired = acquired,
            ReceiptDatabase = state.ReceiptDatabase,
            Batches = request.Action == "read" ? state.Batches.ToArray() : []
        };
    }

    /// <summary>保持原窗口字节格式。KV 在返回前接管副本，压缩缓冲区可在本次 CAS 后立即归还。</summary>
    private static long SaveInbox(KvKeyspace store, string key, long version, InboxWindow state, CancellationToken token,
        InboxBatchChanges? changes = null)
    {
        byte[]? output = null;
        try
        {
            int size;
            using (new InboxTiming("encode"))
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(state, InboxJsonContext.Default.InboxWindow);
                if (bytes.Length > InboxMaxBytes - (changes?.RawSize ?? 0))
                    throw new InvalidOperationException("活动窗口超过上限。");
                int capacity = Math.Min(InboxMaxBytes, 36 + BrotliEncoder.GetMaxCompressedLength(bytes.Length));
                output = ArrayPool<byte>.Shared.Rent(capacity);
                size = CompressInboxBlock(bytes, output.AsSpan(0, capacity));
                if (size > InboxMaxBytes - (changes?.StoredSize ?? 0))
                    throw new InvalidOperationException("压缩活动窗口超过上限。");
            }
            using var timing = new InboxTiming("save");
            if (changes is { Mutations.Count: > 0 })
                return changes.Commit(store, key, version, output[..size], token);
            var updated = store.CompareAndSet(key, version, output.AsSpan(0, size), null, token);
            if (!updated.Succeeded || updated.NewVersion is not long newVersion)
                throw new InvalidOperationException("收件箱版本冲突。");
            SonnetDbMeter.InboxWindowBytes.Add(size);
            return newVersion;
        }
        finally
        {
            if (output != null)
                ArrayPool<byte>.Shared.Return(output, clearArray: true);
        }
    }

    private static int CompressInboxBlock(ReadOnlySpan<byte> bytes, Span<byte> output)
    {
        BinaryPrimitives.WriteInt32LittleEndian(output, bytes.Length);
        SHA256.HashData(bytes, output.Slice(4, 32));
        if (!BrotliEncoder.TryCompress(bytes, output[36..], out var size, 1, 22))
            throw new InvalidOperationException("收件箱压缩失败或超过上限。");
        return 36 + size;
    }

    private static byte[] DecodeInboxBlock(ReadOnlySpan<byte> value)
    {
        using var timing = new InboxTiming("decode");
        if (value.Length is <= 36 or > InboxMaxBytes || BinaryPrimitives.ReadInt32LittleEndian(value) is not (> 0 and <= InboxMaxBytes))
            throw new InvalidDataException("收件箱长度无效。");
        var bytes = new byte[BinaryPrimitives.ReadInt32LittleEndian(value)];
        if (!BrotliDecoder.TryDecompress(value[36..], bytes, out var count) || count != bytes.Length
            || !SHA256.HashData(bytes).AsSpan().SequenceEqual(value.Slice(4, 32)))
            throw new InvalidDataException("收件箱摘要不一致。");
        return bytes;
    }

    private static InboxWindow DecodeInbox(ReadOnlySpan<byte> value)
    {
        return JsonSerializer.Deserialize(DecodeInboxBlock(value), InboxJsonContext.Default.InboxWindow)
            ?? throw new InvalidDataException("收件箱为空。");
    }

    /// <summary>连续小消息每页最多读取 256 条，累计正文达到 2 MiB 即停，末条允许超出预算。</summary>
    private IReadOnlyList<SonnetMqMessage> ReadInboxPage(string topic, long first, long last)
    {
        const int budget = 2 * 1024 * 1024;
        int count = (int)Math.Min(256, last - first + 1);
        if (!_topics.TryGetValue(topic, out var state))
            return [];
        lock (state.SyncRoot)
        {
            if (first < state.TrimmedBeforeOffset || first >= state.NextOffset)
                return [];
            return state.IsHot(first) ? PullHot(state, first, count, budget)
                : PullColdThenHot(state, first, count, budget);
        }
    }

    private void RegisterInbox(InboxWindow state, SonnetMqInboxRequest request, long produced, CancellationToken token)
    {
        if (request.BatchId == Guid.Empty || request.Sources is not { Length: > 0 and <= InboxMaxPoints }
            || request.Payload is not { Length: > 0 and <= 2 * 1024 * 1024 }
            || state.MessageDigests.ContainsKey(request.BatchId))
            throw new ArgumentException("收件箱批次标识、大小或点数无效。", nameof(request));
        var seen = state.Batches.SelectMany(b => b.Sources).Select(s => s.Offset).ToHashSet();
        long previous = state.Next - 1;
        foreach (var source in request.Sources)
        {
            if (source == null || string.IsNullOrWhiteSpace(source.Identity) || source.Identity.Length > 512
                || source.Offset <= previous || source.Offset >= produced || source.Offset - state.Next >= InboxMaxPoints
                || !seen.Add(source.Offset) || seen.Count > InboxMaxPoints)
                throw new InvalidOperationException("批次包含已登记、越界或乱序的原消息。");
            previous = source.Offset;
        }
        // 按实际队列正文核对来源，跨冷、热边界保持消息顺序。
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int cursor = 0;
        Span<byte> ordinal = stackalloc byte[8];
        Span<byte> payloadDigest = stackalloc byte[SHA256.HashSizeInBytes];
        for (int page = 0; page < InboxMaxPoints && cursor < request.Sources.Length; page++)
        {
            token.ThrowIfCancellationRequested();
            long first = request.Sources[cursor].Offset;
            var messages = ReadInboxPage(state.Topic, first, previous);
            if (messages.Count == 0 || messages[0].Offset != first)
                throw new InvalidOperationException("原队列消息已丢失。");
            foreach (var message in messages)
            {
                if (cursor == request.Sources.Length || message.Offset != request.Sources[cursor].Offset)
                    continue;
                BinaryPrimitives.WriteInt64LittleEndian(ordinal, message.Offset);
                digest.AppendData(ordinal);
                SHA256.HashData(message.Payload, payloadDigest);
                digest.AppendData(payloadDigest);
                cursor++;
            }
        }
        if (cursor != request.Sources.Length)
            throw new InvalidOperationException("未能核实全部来源。");
        state.MessageDigests.Add(request.BatchId, Convert.ToHexString(digest.GetHashAndReset()));
        state.Batches.Add(new SonnetMqInboxBatch
        {
            BatchId = request.BatchId,
            Payload = request.Payload,
            Sources = request.Sources,
            Results = new byte[request.Sources.Length]
        });
    }

    /// <summary>只读核对同实例多表回执。未知项不产生新证明，不能以未查询到回执推断未写入。</summary>
    private static void VerifyReceipt(Tsdb db, SonnetMqInboxBatch batch, byte[] results, CancellationToken token)
    {
        var receipt = db.InspectReceipt(batch.BatchId, token);
        if (receipt == null || receipt.Expired || receipt.Conflict || receipt.BatchId != batch.BatchId
            || receipt.TargetHash != MeasurementReceipt.Target(null)
            || receipt.PayloadSha256 != MeasurementReceipt.Hash(batch.Payload)
            || receipt.States.Length != batch.Sources.Length || receipt.States.Length != results.Length)
            throw new InvalidDataException("多表回执或原始请求不匹配。");
        for (int i = 0; i < results.Length; i++)
        {
            int actual = receipt.States[i] switch
            {
                MeasurementReceipt.Confirmed => 1,
                MeasurementReceipt.Invalid => 2,
                MeasurementReceipt.Rejected => 3,
                _ => 0
            };
            if (results[i] != 0 && results[i] != actual)
                throw new InvalidDataException("上报结果与逐点回执不匹配。");
        }
    }

    /// <summary>确认前再读一次受影响的批次，防止上报后出现的冲突或过期被忽略。</summary>
    private static void VerifyReceiptPrefix(Tsdb? db, InboxWindow state, long end, CancellationToken token)
    {
        if (db == null)
            return;
        foreach (var batch in state.Batches)
        {
            if (batch.Sources.Any(source => source.Offset >= state.Next && source.Offset <= end))
                VerifyReceipt(db, batch, batch.Results, token);
        }
    }

    /// <summary>核实实际逐点回执，仅在至少一项从未知转为已知时要求落盘。</summary>
    private static bool RecordInboxResults(InboxWindow state, SonnetMqInboxRequest request, Tsdb? db, CancellationToken token)
    {
        var batch = state.Batches.SingleOrDefault(b => b.BatchId == request.BatchId)
            ?? throw new InvalidOperationException("没有对应的原始批次。");
        if (request.Results == null || request.Results.Length != batch.Results.Length)
            throw new ArgumentException("结果数量不符。", nameof(request));
        if (db != null && request.Results.Any(static result => result != 0))
            VerifyReceipt(db, batch, request.Results, token);
        bool changed = false;
        for (int i = 0; i < request.Results.Length; i++)
        {
            var result = request.Results[i];
            if (result > 4 || result != 0 && batch.Results[i] != 0 && batch.Results[i] != result)
                throw new InvalidOperationException("消费结果无效或与既有结果不一致。");
            if (result != 0 && batch.Results[i] == 0)
            {
                batch.Results[i] = result;
                changed = true;
            }
        }
        return changed;
    }

    private static bool DecideInbox(InboxWindow state, SonnetMqInboxDecision[] decisions)
    {
        if (decisions is not { Length: > 0 and <= InboxMaxPoints })
            throw new ArgumentException("缺少业务决定。", nameof(decisions));
        var pending = state.Batches.SelectMany((b, batch) => b.Sources.Select((s, i) => (s.Offset, batch, i)))
            .ToDictionary(x => x.Offset);
        var existing = state.Batches.SelectMany(b => b.Decisions).ToDictionary(d => d.Offset);
        var seen = new HashSet<long>();
        bool changed = false;
        foreach (var decision in decisions)
        {
            if (decision == null || decision.Offset < state.Next || !seen.Add(decision.Offset)
                || string.IsNullOrWhiteSpace(decision.Fingerprint) || decision.Fingerprint.Length > 256
                || !pending.TryGetValue(decision.Offset, out var pos) || state.Batches[pos.batch].Results[pos.i] != 1)
                throw new InvalidOperationException("处理决定缺少已确认的来源。");
            existing.TryGetValue(decision.Offset, out var old);
            if (old != null && old.Fingerprint != decision.Fingerprint)
                throw new InvalidDataException("原消息处理指纹不匹配。");
            if (old?.Status is "skipped" or "completed")
            {
                if (decision.Status is "started" or "skipped" || decision == old)
                    continue;
                throw new InvalidOperationException("已完成的处理不能修改。");
            }
            switch (decision.Status)
            {
                case "skipped" when old == null && decision.ClaimId == Guid.Empty:
                case "started" when decisions.Length == 1 && old == null && decision.ClaimId != Guid.Empty:
                case "completed" when old?.Status == "started" && old.ClaimId == decision.ClaimId:
                    existing[decision.Offset] = decision;
                    changed = true;
                    break;
                default:
                    throw new InvalidOperationException("存在未决动作或没有相符的执行凭据。");
            }
        }
        if (changed)
        {
            for (int i = 0; i < state.Batches.Count; i++)
            {
                var batch = state.Batches[i];
                state.Batches[i] = batch with
                {
                    Decisions = batch.Sources.Where(s => existing.ContainsKey(s.Offset))
                        .Select(s => existing[s.Offset]).ToArray()
                };
            }
        }
        return changed;
    }

    private static void VerifyInboxPrefix(InboxWindow state, long offset)
    {
        if (offset < state.Next || offset - state.Next >= InboxMaxPoints || offset == long.MaxValue)
            throw new InvalidOperationException("确认位点超出活动窗口。");
        var finished = state.Batches.SelectMany(b => b.Decisions)
            .Where(d => d.Status is "completed" or "skipped").Select(d => d.Offset).ToHashSet();
        int count = 0;
        foreach (var batch in state.Batches)
        {
            for (int i = 0; i < batch.Sources.Length; i++)
            {
                var position = batch.Sources[i].Offset;
                if (position >= state.Next && position <= offset && batch.Results[i] == 1 && finished.Contains(position))
                    count++;
            }
        }
        if (count != offset - state.Next + 1)
            throw new InvalidOperationException("消费前缀未完整处理，禁止确认。");
    }

    private static void ArchiveInbox(KvKeyspace store, string key, InboxWindow state, long offset, CancellationToken token)
    {
        VerifyInboxPrefix(state, offset);
        var covered = state.Batches.Where(b => b.Sources.Any(s => s.Offset >= state.Next && s.Offset <= offset)).ToArray();
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("first", state.Next);
            writer.WriteNumber("through", offset);
            if (state.ReceiptDatabase.Length != 0)
                writer.WriteString("receiptDatabase", state.ReceiptDatabase);
            writer.WriteString("previous", state.LastProof);
            writer.WriteString("digest", Convert.ToHexString(SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(covered, InboxJsonContext.Default.SonnetMqInboxBatchArray))));
            writer.WriteStartArray("batches");
            foreach (var batch in covered)
            {
                writer.WriteStartObject();
                writer.WriteString("id", batch.BatchId);
                writer.WriteString("source", state.MessageDigests[batch.BatchId]);
                writer.WriteString("request", Convert.ToHexString(SHA256.HashData(batch.Payload)));
                writer.WriteNumber("skipped", batch.Decisions.Count(d => d.Status == "skipped"
                    && d.Offset >= state.Next && d.Offset <= offset));
                writer.WriteStartArray("completed");
                foreach (var decision in batch.Decisions)
                {
                    if (decision.Status != "completed" || decision.Offset < state.Next || decision.Offset > offset)
                        continue;
                    writer.WriteStartObject();
                    writer.WriteNumber("offset", decision.Offset);
                    writer.WriteString("fingerprint", decision.Fingerprint);
                    writer.WriteString("claim", decision.ClaimId);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        var proof = buffer.ToArray();
        var proofKey = key + ":" + offset.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!store.CompareAndSet(proofKey, 0, proof, null, token).Succeeded
            && (store.GetEntry(proofKey, token) is not { } prior || !prior.Value.Span.SequenceEqual(proof)))
            throw new InvalidDataException("同一水位已有不同的消费证明。");
        state.LastProof = Convert.ToHexString(SHA256.HashData(proof));
        state.Next = checked(offset + 1);
        foreach (var batch in covered.Where(b => b.Sources[^1].Offset <= offset))
        {
            state.MessageDigests.Remove(batch.BatchId);
            state.Batches.Remove(batch);
        }
    }
}
