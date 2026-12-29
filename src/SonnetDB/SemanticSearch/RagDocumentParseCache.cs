using System.Runtime.CompilerServices;
using System.Text;
using SonnetDB.DocumentParsing;
using SonnetDB.Engine;
using SonnetDB.Exceptions;
using SonnetDB.Generations;
using SonnetDB.Kv;
using SonnetDB.SemanticContent;

namespace SonnetDB.SemanticSearch;

/// <summary>每库只保留最近一次成功对象摄取的快照。磁盘索引复用不可变 generation 的正文和来源。</summary>
internal sealed class RagDocumentParseCache(ILogger? logger = null)
{
    // 已受 REST、Frame 和 SQL 保护。writer 的任务键为 64 位十六进制，不会与该固定键冲突。
    internal const string KeyspaceName = RagIngestionWriter.JobsKeyspaceName;
    internal const string CacheKey = "parse:latest";
    private static readonly byte[] Key = Encoding.UTF8.GetBytes(CacheKey);
    private readonly ConditionalWeakTable<Tsdb, Slot> _databases = new();

    private sealed class Slot
    {
        internal Published? Latest;
    }

    private sealed record Published(DatabaseGeneration Generation, RagDocumentParseOptions Options, Batch Documents);

    internal Batch? Read(Tsdb database, string stream, long revision, RagDocumentParseOptions options,
        RagIngestionWriterOptions writerOptions, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (revision == 0) return null;
        try
        {
            using var lease = database.Generations.AcquireActive(stream);
            if (lease.Generation.Revision != revision) return null;
            if (_databases.TryGetValue(database, out var slot)
                && Volatile.Read(ref slot.Latest) is { } last && last.Options == options
                && last.Generation.Stream == stream && last.Generation.Revision == revision
                && last.Generation.GenerationId == lease.Generation.GenerationId)
                return last.Documents;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            if (!Directory.Exists(Path.Combine(database.Keyspaces.KeyspacesDirectory, KeyspaceName))) return null;
            var entry = database.Keyspaces.Open(KeyspaceName).GetEntryBounded(
                Key, RagDocumentParseIndex.MaxBytes, deadline.Token);
            return entry is null ? null : RagDocumentParseIndex.Restore(
                database, lease, options, writerOptions, entry.Value.Span, deadline.Token);
        }
        catch (DatabaseGenerationException ex) when (ex.Code is DatabaseGenerationErrorCodes.NoActiveGeneration
            or DatabaseGenerationErrorCodes.CursorMismatch or DatabaseGenerationErrorCodes.CursorStale)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            token.ThrowIfCancellationRequested();
            logger?.LogWarning("RAG 解析缓存读取失败，重新解析对象。错误类型 {ErrorType}", ex.GetType().Name);
            return null;
        }
    }

    internal async Task PublishAsync(Tsdb database, DatabaseGeneration generation, RagDocumentParseOptions options,
        Batch documents, CancellationToken token)
    {
        // writer 已成功。缓存超时、取消或存储故障都不能把已发布操作和终态审计改为失败。
        if (token.IsCancellationRequested) return;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            var gate = RagIngestionWriter.ManagementGate(database);
            await gate.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                // 发布者可能乱序离开 writer。再次持有同一写门并核对 active，禁止旧任务覆盖新批次。
                using var lease = database.Generations.AcquireActive(generation.Stream);
                if (lease.Generation.Revision != generation.Revision
                    || lease.Generation.GenerationId != generation.GenerationId) return;
                var slot = _databases.GetValue(database, static _ => new());
                Volatile.Write(ref slot.Latest, new Published(generation, options, documents));
                var jobs = database.Keyspaces.Open(KeyspaceName);
                var bytes = RagDocumentParseIndex.Encode(lease, options, documents, deadline.Token);
                try
                {
                    var current = jobs.GetEntryBounded(Key, RagDocumentParseIndex.MaxBytes, deadline.Token);
                    if (current is null ? bytes is null : bytes is not null && current.Value.Span.SequenceEqual(bytes))
                        return;
                }
                catch (PayloadLimitExceededException)
                {
                    // 超限旧值不再读入内存。用新成功批次覆盖或删除。
                }
                var mutation = bytes is null ? KvBatchMutation.Delete(Key) : KvBatchMutation.Put(Key, bytes);
                _ = jobs.ApplyConditionalBatch([mutation], [], deadline.Token);
                jobs.SyncWalForMaintenance(deadline.Token);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger?.LogWarning("RAG 已发布，解析缓存保存失败。错误类型 {ErrorType}", ex.GetType().Name);
        }
    }

    internal sealed class Batch
    {
        internal const int MaxCharacters = 2 * 1024 * 1024;
        internal const int MaxBlocks = 4096;
        private readonly Dictionary<RagDocumentSource, RagDocumentTextSnapshot> _items = [];
        private int _charactersLeft = MaxCharacters;
        private int _blocksLeft = MaxBlocks;

        internal IReadOnlyDictionary<RagDocumentSource, RagDocumentTextSnapshot> Items => _items;

        internal RagDocumentTextSnapshot? Find(RagDocumentSource source)
            => _items.TryGetValue(source, out var snapshot)
                && snapshot.ParserVersion == RagDocumentParser.GetParserVersion(snapshot.ParserId)
                ? snapshot : null;

        internal void Remember(RagDocumentSource source, RagDocumentTextSnapshot snapshot)
        {
            if (_items.Count >= RagDocumentBatch.MaxDocuments || source.MimeType?.Length > 4096
                || snapshot.Text.Length > _charactersLeft
                || snapshot.Blocks.Count > _blocksLeft) return;
            if (_items.TryAdd(source, snapshot))
            {
                _charactersLeft -= snapshot.Text.Length;
                _blocksLeft -= snapshot.Blocks.Count;
            }
        }
    }
}
