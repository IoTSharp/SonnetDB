using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SonnetDB.Diagnostics;
using SonnetDB.Kv;

namespace SonnetMQ;

/// <summary>格式 3 中首次登记后不再随结果和决定重写的批次内容。</summary>
internal sealed record InboxImmutableBatch(Guid BatchId, byte[] Payload, SonnetMqInboxSource[] Sources);

public sealed partial class SonnetMqStore
{
    /// <summary>当前锁内已核验的不可变块版本，供条件删除和总量限制使用。</summary>
    private readonly record struct InboxBlock(long Version, int RawSize, int StoredSize, string Digest);

    private static string InboxBlockKey(string key, Guid batchId) => $"{key}:data:{batchId:N}";

    /// <summary>先验证引用闭包、大小、原文摘要和批次 UUID，再向业务处理层提供完整批次。</summary>
    private static Dictionary<Guid, InboxBlock> LoadImmutableBatches(KvKeyspace store, string key,
        InboxWindow state, CancellationToken token)
    {
        using var timing = new InboxTiming("load_immutable");
        var digests = state.ImmutableDigests!;
        if (state.Batches.Count > InboxMaxPoints || state.Batches.Count != digests.Count
            || state.Batches.Count != state.MessageDigests.Count)
            throw new InvalidDataException("收件箱批次索引不完整。");
        var blocks = new Dictionary<Guid, InboxBlock>(digests.Count);
        int available = InboxMaxBytes;
        int pointBudget = InboxMaxPoints;
        for (int i = 0; i < state.Batches.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var batch = state.Batches[i];
            var id = batch.BatchId;
            if (id == Guid.Empty || blocks.ContainsKey(id) || !state.MessageDigests.ContainsKey(id)
                || !digests.TryGetValue(id, out string? digest) || batch.Payload.Length != 0 || batch.Sources.Length != 0)
                throw new InvalidDataException("收件箱批次引用无效。");
            var row = store.GetEntry(InboxBlockKey(key, id), token)
                ?? throw new InvalidDataException("不可变批次缺失，拒绝恢复或确认。");
            ReadOnlySpan<byte> block = row.Value.Span;
            if (block.Length <= 36 || BinaryPrimitives.ReadInt32LittleEndian(block) > available
                || !string.Equals(Convert.ToHexString(block.Slice(4, 32)), digest, StringComparison.Ordinal))
                throw new InvalidDataException("不可变批次长度或摘要与活动窗口不一致。");
            var raw = DecodeInboxBlock(block);
            var saved = JsonSerializer.Deserialize(raw, InboxJsonContext.Default.InboxImmutableBatch);
            if (saved == null || saved.BatchId != id || saved.Payload is not { Length: > 0 and <= 2 * 1024 * 1024 }
                || saved.Sources is not { Length: > 0 } || saved.Sources.Length > pointBudget
                || saved.Sources.Length != batch.Results.Length)
                throw new InvalidDataException("不可变批次内容和活动窗口不匹配。");
            available -= raw.Length;
            pointBudget -= saved.Sources.Length;
            blocks.Add(id, new(row.Version, raw.Length, block.Length, digest));
            state.Batches[i] = batch with { Payload = saved.Payload, Sources = saved.Sources };
        }
        return blocks;
    }

    /// <summary>同一 WAL 记录提交新登记的正文和索引，或同时删除已归档的正文并发布新窗口。</summary>
    private sealed class InboxBatchChanges
    {
        internal List<KvBatchMutation> Mutations { get; } = [];
        internal List<KvBatchPrecondition> Conditions { get; } = [];
        internal int RawSize { get; set; }
        internal int StoredSize { get; set; }
        internal int NewBytes { get; set; }

        internal long Commit(KvKeyspace store, string key, long version, byte[] window, CancellationToken token)
        {
            byte[] windowKey = Encoding.UTF8.GetBytes(key);
            Conditions.Add(KvBatchPrecondition.KeyVersion(windowKey, version));
            Mutations.Add(KvBatchMutation.Put(windowKey, window));
            var result = store.ApplyConditionalBatch(Mutations, Conditions, token);
            if (!result.Applied)
                throw new InvalidOperationException("窗口或不可变批次版本冲突。");
            SonnetDbMeter.InboxWindowBytes.Add(window.Length);
            if (NewBytes > 0)
                SonnetDbMeter.InboxImmutableBytes.Add(NewBytes);
            return result.Sequence;
        }
    }

    /// <summary>只有首次登记会压缩不可变批次。窗口中的 SHA-256 引用与块的原文字节校验和一致。</summary>
    private static InboxBlock PrepareImmutableBatch(string key, SonnetMqInboxBatch batch, InboxBatchChanges changes)
    {
        var raw = JsonSerializer.SerializeToUtf8Bytes(new InboxImmutableBatch(batch.BatchId, batch.Payload, batch.Sources),
            InboxJsonContext.Default.InboxImmutableBatch);
        if (raw.Length > InboxMaxBytes - changes.RawSize)
            throw new InvalidOperationException("登记后活动窗口超过上限。");
        int capacity = Math.Min(InboxMaxBytes, 36 + BrotliEncoder.GetMaxCompressedLength(raw.Length));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            int length = CompressInboxBlock(raw, buffer.AsSpan(0, capacity));
            var blockKey = Encoding.UTF8.GetBytes(InboxBlockKey(key, batch.BatchId));
            changes.Conditions.Add(KvBatchPrecondition.KeyVersion(blockKey, 0));
            changes.Mutations.Add(KvBatchMutation.Put(blockKey, buffer[..length]));
            changes.NewBytes += length;
            return new InboxBlock(0, raw.Length, length, Convert.ToHexString(buffer.AsSpan(4, 32)));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    /// <summary>只把轻量状态交给窗口编码器。未完整覆盖的批次保留全部原文和原下标。</summary>
    private static long SaveIncrementalInbox(KvKeyspace store, string key, long version, InboxWindow state,
        Dictionary<Guid, InboxBlock> persisted, CancellationToken token)
    {
        var changes = new InboxBatchChanges();
        var digests = new Dictionary<Guid, string>(state.Batches.Count);
        var compact = new InboxWindow
        {
            Topic = state.Topic,
            Group = state.Group,
            Next = state.Next,
            Format = 3,
            ReceiptDatabase = state.ReceiptDatabase,
            LastProof = state.LastProof,
            MessageDigests = state.MessageDigests,
            ImmutableDigests = digests
        };
        foreach (var batch in state.Batches)
        {
            token.ThrowIfCancellationRequested();
            if (!persisted.TryGetValue(batch.BatchId, out var block))
            {
                block = PrepareImmutableBatch(key, batch, changes);
                persisted.Add(batch.BatchId, block);
            }
            changes.RawSize += block.RawSize;
            changes.StoredSize += block.StoredSize;
            digests.Add(batch.BatchId, block.Digest);
            compact.Batches.Add(batch with { Payload = [], Sources = [] });
        }

        // 只有 ArchiveInbox 已同步写入证明并从内存活动集合移除整个批次后才会进入删除分支。
        foreach (var id in persisted.Keys.Where(id => !digests.ContainsKey(id)).ToArray())
        {
            token.ThrowIfCancellationRequested();
            var oldKey = Encoding.UTF8.GetBytes(InboxBlockKey(key, id));
            changes.Conditions.Add(KvBatchPrecondition.KeyVersion(oldKey, persisted[id].Version));
            changes.Mutations.Add(KvBatchMutation.Delete(oldKey));
            persisted.Remove(id);
        }
        var sequence = SaveInbox(store, key, version, compact, token, changes);
        if (changes.NewBytes != 0)
        {
            foreach (var id in persisted.Keys.Where(id => persisted[id].Version == 0).ToArray())
                persisted[id] = persisted[id] with { Version = sequence };
        }
        return sequence;
    }
}
