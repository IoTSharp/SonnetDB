using System.Buffers;
using System.Text;
using System.Text.Json;
using SonnetDB.Documents.Vector;
using SonnetDB.FullText;
using SonnetDB.Kv;

namespace SonnetDB.Documents;

/// <summary>
/// 单个 JSON 文档集合的 KV-backed 主数据与 path 索引存储。
/// </summary>
public sealed partial class DocumentCollectionStore : IDisposable
{
    private static readonly TimeSpan ChangeFeedRetention = TimeSpan.FromDays(7);
    private static readonly byte[] _derivedIndexRepairKey = [(byte)'m', (byte)'r'];
    private const int MaxIndexEntriesPerDocument = 4096;
    private const int MaxIndexTraversalDepth = 64;
    private const int IndexReadPageSize = 256;
    private readonly object _sync = new();
    private readonly KvKeyspace _keyspace;
    private readonly Func<DocumentFullTextIndex, DocumentFullTextIndexStore> _fullTextIndexFactory;
    private readonly Dictionary<string, DocumentFullTextIndexStore> _fullTextStores = new(StringComparer.Ordinal);
    private readonly Func<DocumentVectorIndex, DocumentVectorIndexStore>? _vectorIndexFactory;
    private readonly Dictionary<string, DocumentVectorIndexStore> _vectorStores = new(StringComparer.Ordinal);
    private DocumentCollectionSchema _schema;
    private long _latestChangeSequence;

    internal DocumentCollectionStore(
        DocumentCollectionSchema schema,
        KvKeyspace keyspace,
        Func<DocumentFullTextIndex, DocumentFullTextIndexStore> fullTextIndexFactory,
        Func<DocumentVectorIndex, DocumentVectorIndexStore>? vectorIndexFactory = null,
        bool purgeExpiredDocuments = true)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(keyspace);
        ArgumentNullException.ThrowIfNull(fullTextIndexFactory);
        _schema = schema;
        _keyspace = keyspace;
        _fullTextIndexFactory = fullTextIndexFactory;
        _vectorIndexFactory = vectorIndexFactory;
        _latestChangeSequence = ReconcileLatestChangeSequenceLocked();
        RebuildIndexesLocked();
        ReconcileFullTextStoresLocked(schema, rebuildAll: false);
        ReconcileVectorStoresLocked(schema, rebuildAll: false);
        RepairDerivedIndexesIfNeededLocked();
        if (purgeExpiredDocuments)
            PurgeExpiredDocumentsLocked();
    }

    /// <summary>文档集合 schema。</summary>
    public DocumentCollectionSchema Schema
    {
        get
        {
            lock (_sync)
                return _schema;
        }
    }

    /// <summary>当前集合底层 KV 视图的最新版本。</summary>
    public long LastVersion => _keyspace.LastSequence;

    /// <summary>当前集合最后一条持久化变更的序号。</summary>
    public long LatestChangeSequence
    {
        get
        {
            lock (_sync)
                return ReadLatestChangeSequenceLocked();
        }
    }

    /// <summary>公开 <see cref="Scan(int?, int)"/> 全表扫描的累计调用次数，供惰性访问路径回归测试观测。</summary>
    internal long FullScanCount => Interlocked.Read(ref _fullScanCount);

    private long _fullScanCount;

    /// <summary>主 KV batch 提交后、派生索引更新前的测试注入点。</summary>
    internal Action? AfterPrimaryBatchCommitTestHook { get; set; }

    /// <summary>
    /// 按文档 ID 插入或覆盖 JSON 文档。
    /// </summary>
    /// <param name="id">文档 ID。</param>
    /// <param name="json">JSON 文本。</param>
    public void Upsert(string id, string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        string normalized = JsonPathEvaluator.NormalizeJson(json);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            var schema = _schema;
            byte[] documentKey = DocumentIndexCodec.EncodeDocumentKey(id);
            var old = TryGetByDocumentKeyLocked(documentKey);
            var newRow = new DocumentRow(id, normalized, Version: 0);
            var validation = ValidateDocumentForWrite(schema, newRow);
            if (!validation.IsValid && schema.Validator?.Action == DocumentValidationAction.Error)
                throw new InvalidOperationException(DocumentValidatorExecutor.FormatFailures(validation.Failures));
            ApplyMutationLocked(schema, old, newRow, documentKey);
        }
    }

    /// <summary>
    /// 按文档 ID 插入一条新 JSON 文档；ID 已存在时返回 duplicate_key。
    /// </summary>
    /// <param name="id">文档 ID。</param>
    /// <param name="json">JSON 文本文档。</param>
    /// <returns>文档写入结果。</returns>
    public DocumentWriteResult Insert(string id, string json)
        => InsertMany([new DocumentWriteRequest(id, json)], ordered: true);

    /// <summary>
    /// 批量插入 JSON 文档。
    /// </summary>
    /// <param name="documents">待插入文档列表。</param>
    /// <param name="ordered">为 true 时任一错误都会阻止本批提交；为 false 时跳过失败项并提交其余有效项。</param>
    /// <returns>文档写入结果，包含稳定错误码。</returns>
    public DocumentWriteResult InsertMany(IEnumerable<DocumentWriteRequest> documents, bool ordered = true)
    {
        ArgumentNullException.ThrowIfNull(documents);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            return ExecuteWriteBatchLocked(documents, ordered, DocumentWriteBatchMode.Insert);
        }
    }

    /// <summary>
    /// 按文档 ID 整体替换一条已存在 JSON 文档；文档不存在时不写入。
    /// </summary>
    /// <param name="id">文档 ID。</param>
    /// <param name="json">新的 JSON 文本文档。</param>
    /// <param name="expectedVersion">可选的预期文档版本；不匹配时返回 write_conflict。</param>
    /// <returns>文档写入结果。</returns>
    public DocumentWriteResult Replace(string id, string json, long? expectedVersion = null)
        => ReplaceMany([new DocumentWriteRequest(id, json, expectedVersion)], ordered: true);

    /// <summary>
    /// 批量整体替换已存在 JSON 文档；不存在的 ID 会按未匹配处理。
    /// </summary>
    /// <param name="documents">待替换文档列表。</param>
    /// <param name="ordered">为 true 时任一错误都会阻止本批提交；为 false 时跳过失败项并提交其余有效项。</param>
    /// <returns>文档写入结果，包含稳定错误码。</returns>
    public DocumentWriteResult ReplaceMany(IEnumerable<DocumentWriteRequest> documents, bool ordered = true)
    {
        ArgumentNullException.ThrowIfNull(documents);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            return ExecuteWriteBatchLocked(documents, ordered, DocumentWriteBatchMode.Replace);
        }
    }

    /// <summary>
    /// 按文档 ID 读取 JSON 文档。
    /// </summary>
    /// <param name="id">文档 ID。</param>
    /// <returns>找到时返回文档记录；否则返回 null。</returns>
    public DocumentRow? Get(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            return TryGetByDocumentKeyLocked(DocumentIndexCodec.EncodeDocumentKey(id));
        }
    }

    /// <summary>
    /// 按文档 ID 顺序批量读取 JSON 文档。
    /// </summary>
    /// <param name="ids">文档 ID 序列。</param>
    /// <returns>按请求 ID 顺序返回的已存在文档。</returns>
    public IReadOnlyList<DocumentRow> GetMany(IEnumerable<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            var rows = new List<DocumentRow>();
            foreach (string id in ids)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(id);
                var row = TryGetByDocumentKeyLocked(DocumentIndexCodec.EncodeDocumentKey(id));
                if (row is not null)
                    rows.Add(row);
            }

            return rows;
        }
    }

    /// <summary>
    /// 按文档 ID 删除 JSON 文档。
    /// </summary>
    /// <param name="id">文档 ID。</param>
    /// <returns>存在并删除时返回 true。</returns>
    public bool Delete(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        lock (_sync)
        {
            var schema = _schema;
            byte[] documentKey = DocumentIndexCodec.EncodeDocumentKey(id);
            var old = TryGetByDocumentKeyLocked(documentKey);
            if (old is null)
                return false;

            ApplyMutationLocked(schema, old, newRow: null, documentKey);
            return true;
        }
    }

    /// <summary>
    /// 对匹配到的第一条文档执行局部更新，可选在未匹配时插入新文档。
    /// </summary>
    /// <param name="filter">文档过滤条件；为 null 时匹配集合中的第一条文档。</param>
    /// <param name="update">局部更新操作符集合。</param>
    /// <param name="upsert">未匹配文档时是否插入新文档。</param>
    /// <param name="upsertId">upsert 新文档 ID；为 null 时尝试从 <paramref name="filter"/> 的 ID 等值条件推断。</param>
    /// <returns>更新执行结果。</returns>
    public DocumentUpdateResult UpdateOne(
        DocumentFilter? filter,
        DocumentUpdate update,
        bool upsert = false,
        string? upsertId = null)
    {
        var result = UpdateOneWrite(filter, update, upsert, upsertId);
        if (result.HasErrors)
            throw new InvalidOperationException(result.Errors.First(static error => error.Severity == DocumentWriteErrorSeverity.Error).Message);
        return result.ToUpdateResult();
    }

    /// <summary>
    /// 对匹配到的第一条文档执行局部更新，并以统一写入结果返回 validator 错误或警告。
    /// </summary>
    /// <param name="filter">文档过滤条件；为 null 时匹配集合中的第一条文档。</param>
    /// <param name="update">局部更新操作符集合。</param>
    /// <param name="upsert">未匹配文档时是否插入新文档。</param>
    /// <param name="upsertId">upsert 新文档 ID；为 null 时尝试从 <paramref name="filter"/> 的 ID 等值条件推断。</param>
    /// <returns>统一文档写入结果。</returns>
    public DocumentWriteResult UpdateOneWrite(
        DocumentFilter? filter,
        DocumentUpdate update,
        bool upsert = false,
        string? upsertId = null)
    {
        ArgumentNullException.ThrowIfNull(update);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            var matches = FindMatchingRowsLocked(filter, limit: 1);
            if (matches.Count == 0)
                return UpsertFromUpdateLocked(filter, update, upsert, upsertId);

            return ApplyUpdateRowsLocked(matches, update);
        }
    }

    /// <summary>
    /// 对所有匹配文档执行局部更新，可选在未匹配时插入新文档。
    /// </summary>
    /// <param name="filter">文档过滤条件；为 null 时匹配全部文档。</param>
    /// <param name="update">局部更新操作符集合。</param>
    /// <param name="upsert">未匹配文档时是否插入新文档。</param>
    /// <param name="upsertId">upsert 新文档 ID；为 null 时尝试从 <paramref name="filter"/> 的 ID 等值条件推断。</param>
    /// <returns>更新执行结果。</returns>
    public DocumentUpdateResult UpdateMany(
        DocumentFilter? filter,
        DocumentUpdate update,
        bool upsert = false,
        string? upsertId = null)
    {
        var result = UpdateManyWrite(filter, update, upsert, upsertId);
        if (result.HasErrors)
            throw new InvalidOperationException(result.Errors.First(static error => error.Severity == DocumentWriteErrorSeverity.Error).Message);
        return result.ToUpdateResult();
    }

    /// <summary>
    /// 对所有匹配文档执行局部更新，并以统一写入结果返回 validator 错误或警告。
    /// </summary>
    /// <param name="filter">文档过滤条件；为 null 时匹配全部文档。</param>
    /// <param name="update">局部更新操作符集合。</param>
    /// <param name="upsert">未匹配文档时是否插入新文档。</param>
    /// <param name="upsertId">upsert 新文档 ID；为 null 时尝试从 <paramref name="filter"/> 的 ID 等值条件推断。</param>
    /// <returns>统一文档写入结果。</returns>
    public DocumentWriteResult UpdateManyWrite(
        DocumentFilter? filter,
        DocumentUpdate update,
        bool upsert = false,
        string? upsertId = null)
    {
        ArgumentNullException.ThrowIfNull(update);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            var matches = FindMatchingRowsLocked(filter, limit: int.MaxValue);
            if (matches.Count == 0)
                return UpsertFromUpdateLocked(filter, update, upsert, upsertId);

            return ApplyUpdateRowsLocked(matches, update);
        }
    }

    /// <summary>
    /// 预览局部更新的前后文档，不写 WAL、不维护索引，也不改变集合版本。
    /// </summary>
    /// <param name="filter">待匹配的文档过滤条件。</param>
    /// <param name="update">局部更新操作符。</param>
    /// <param name="many">为 true 时预览多条匹配文档，否则只预览第一条。</param>
    /// <param name="limit">最多返回的预览数量。</param>
    /// <param name="upsert">未匹配时是否生成 upsert 预览。</param>
    /// <param name="upsertId">upsert 文档 ID。</param>
    /// <returns>按集合扫描顺序生成的更新预览。</returns>
    public IReadOnlyList<DocumentUpdatePreviewItem> PreviewUpdate(
        DocumentFilter? filter,
        DocumentUpdate update,
        bool many = false,
        int limit = 20,
        bool upsert = false,
        string? upsertId = null)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);

        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            var rows = FindMatchingRowsLocked(filter, many ? limit : 1);
            if (rows.Count == 0)
            {
                if (!upsert)
                    return [];

                string id = upsertId ?? DocumentUpdateExecutor.TryInferUpsertId(filter)
                    ?? throw new InvalidOperationException("document update upsert 需要提供 upsertId 或 _id/id 等值过滤条件。");
                string after = DocumentUpdateExecutor.Apply(DocumentUpdateExecutor.BuildUpsertSeed(filter), update);
                return [new DocumentUpdatePreviewItem(id, 0, null, after, IsUpsert: true, Changed: true)];
            }

            return rows.Select(row =>
            {
                string after = DocumentUpdateExecutor.Apply(row.Json, update);
                return new DocumentUpdatePreviewItem(
                    row.Id,
                    row.Version,
                    row.Json,
                    after,
                    IsUpsert: false,
                    Changed: !string.Equals(row.Json, after, StringComparison.Ordinal));
            }).ToArray();
        }
    }

    /// <summary>
    /// 从持久化变更日志读取一批 collection 级变更。
    /// </summary>
    /// <param name="afterSequence">仅返回该序号之后的记录；0 表示从保留窗口起点读取。</param>
    /// <param name="limit">最多返回的匹配记录数。</param>
    /// <param name="operations">可选操作类型过滤。</param>
    /// <param name="documentId">可选文档 ID 过滤。</param>
    /// <returns>变更记录以及可续传的扫描位置。</returns>
    public DocumentChangeFeedPage ReadChangeFeed(
        long afterSequence,
        int limit = 100,
        IReadOnlySet<string>? operations = null,
        string? documentId = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterSequence);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 1000);

        lock (_sync)
        {
            long latest = ReadLatestChangeSequenceLocked();
            var firstBatch = _keyspace.ScanPrefix(DocumentChangeFeedCodec.Prefix, 1);
            var first = firstBatch.Count == 0 ? null : firstBatch[0];
            long? oldest = first is null ? null : DocumentChangeFeedCodec.DecodeSequence(first.Key.Span);
            if (oldest is null)
            {
                if (afterSequence > 0 && afterSequence < latest)
                    throw new InvalidOperationException("document change feed resume token 已超出保留窗口。请从当前位置重新订阅。");

                return new DocumentChangeFeedPage([], latest, latest, null, HasMore: false);
            }
            if (afterSequence > 0
                && afterSequence < latest
                && afterSequence < oldest.Value - 1)
                throw new InvalidOperationException("document change feed resume token 已超出保留窗口。请从当前位置重新订阅。");

            var changes = new List<DocumentChangeFeedEntry>(limit);
            long cursor = afterSequence;
            int batchSize = Math.Clamp(limit * 2, 64, 1000);
            while (cursor < latest && changes.Count < limit)
            {
                var entries = _keyspace.ScanPrefixAfter(
                    DocumentChangeFeedCodec.Prefix,
                    cursor == 0 ? ReadOnlySpan<byte>.Empty : DocumentChangeFeedCodec.EncodeKey(cursor),
                    batchSize);
                if (entries.Count == 0)
                    break;

                foreach (var entry in entries)
                {
                    cursor = DocumentChangeFeedCodec.DecodeSequence(entry.Key.Span);
                    var change = DocumentChangeFeedCodec.Decode(entry.Value.Span);
                    if (operations is not null && !operations.Contains(change.Operation))
                        continue;
                    if (!string.IsNullOrWhiteSpace(documentId)
                        && !string.Equals(change.DocumentId, documentId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    changes.Add(change);
                    if (changes.Count >= limit)
                        break;
                }

                if (entries.Count < batchSize)
                    break;
            }

            return new DocumentChangeFeedPage(changes, cursor, latest, oldest, cursor < latest);
        }
    }

    /// <summary>
    /// 按文档 ID 批量删除 JSON 文档。
    /// </summary>
    /// <param name="ids">文档 ID 序列。</param>
    /// <returns>实际删除的文档数量。</returns>
    public int DeleteMany(IEnumerable<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return DeleteMany(ids, ordered: true).Deleted;
    }

    /// <summary>
    /// 按文档 ID 批量删除 JSON 文档。
    /// </summary>
    /// <param name="ids">文档 ID 序列。</param>
    /// <param name="ordered">为 true 时任一校验错误都会阻止本批提交；为 false 时跳过失败项并提交其余有效项。</param>
    /// <returns>文档写入结果，包含稳定错误码。</returns>
    public DocumentWriteResult DeleteMany(IEnumerable<string> ids, bool ordered)
    {
        ArgumentNullException.ThrowIfNull(ids);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            var errors = new List<DocumentWriteError>();
            var operations = new List<PendingDocumentMutation>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            int index = 0;
            foreach (string id in ids)
            {
                if (string.IsNullOrWhiteSpace(id))
                {
                    errors.Add(new DocumentWriteError(
                        index,
                        id,
                        DocumentWriteErrorCodes.ValidationFailed,
                        "document id 不能为空。"));
                    if (ordered)
                        return new DocumentWriteResult(errors: errors);
                    index++;
                    continue;
                }

                if (!seenIds.Add(id))
                {
                    errors.Add(new DocumentWriteError(
                        index,
                        id,
                        DocumentWriteErrorCodes.DuplicateKey,
                        $"批量删除中重复的 document id '{id}'。"));
                    if (ordered)
                        return new DocumentWriteResult(errors: errors);
                    index++;
                    continue;
                }

                byte[] documentKey = DocumentIndexCodec.EncodeDocumentKey(id);
                var old = TryGetByDocumentKeyLocked(documentKey);
                if (old is not null)
                    operations.Add(new PendingDocumentMutation(index, old, NewRow: null, documentKey));
                index++;
            }

            ApplyPlannedMutationsLocked(_schema, operations);

            return new DocumentWriteResult(deleted: operations.Count, errors: errors);
        }
    }

    /// <summary>
    /// 扫描当前集合的所有文档，按文档 ID 字节序升序返回。
    /// </summary>
    /// <param name="limit">最多返回行数。</param>
    /// <param name="skip">跳过的行数。</param>
    /// <returns>按文档 ID 字节序升序排列的文档列表。</returns>
    public IReadOnlyList<DocumentRow> Scan(int? limit = null, int skip = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        Interlocked.Increment(ref _fullScanCount);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            return ScanRowsLocked(limit ?? int.MaxValue, skip);
        }
    }

    /// <summary>
    /// 从指定文档 ID 之后继续扫描集合。
    /// </summary>
    /// <param name="afterId">上一页最后一个文档 ID；为 null 时从集合开头扫描。</param>
    /// <param name="limit">最多返回行数。</param>
    /// <returns>按文档 ID 字节序升序排列的文档列表。</returns>
    public IReadOnlyList<DocumentRow> ScanAfter(string? afterId, int? limit = null)
    {
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            if (string.IsNullOrEmpty(afterId))
                return ScanRowsLocked(limit ?? int.MaxValue);

            return ScanRowsAfterLocked(afterId, limit ?? int.MaxValue);
        }
    }

    /// <summary>显式 SQL 物化预算一次读取一个文档，锁内按查询时刻判断 TTL，不执行过期删除。</summary>
    internal IReadOnlyList<DocumentRow> ReadForSqlMaterialization(
        string? afterId, long visibleAtUnixMs, out bool expired, string? id = null)
    {
        lock (_sync)
        {
            IReadOnlyList<DocumentRow> rows;
            if (id is not null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(id);
                DocumentRow? row = TryGetByDocumentKeyLocked(DocumentIndexCodec.EncodeDocumentKey(id));
                rows = row is null ? Array.Empty<DocumentRow>() : [row];
            }
            else
            {
                rows = afterId is null ? ScanRowsLocked(1) : ScanRowsAfterLocked(afterId, 1);
            }
            // 使用锁内的最新 schema，预检之后新建的 TTL 索引也不能绕过可见性检查。
            expired = rows.Count != 0 && _schema.Indexes.Any(static index => index.IsTtl)
                && IsExpired(rows[0], _schema.Indexes, visibleAtUnixMs);
            return rows;
        }
    }

    /// <summary>
    /// 返回当前集合的文档数量。
    /// </summary>
    /// <returns>当前集合中的文档数量。</returns>
    public int Count()
    {
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            return _keyspace.CountPrefix(new byte[] { (byte)'d' });
        }
    }

    /// <summary>
    /// 校验二级索引与全文索引相对主数据的一致性。
    /// <para>
    /// 二级索引是主文档的纯函数：全表扫 <c>'d'</c> 前缀主文档、对每行用 <see cref="BuildIndexEntries"/>
    /// 重算期望条目 key 集合，与扫 <c>'i'</c> 前缀得到的已存条目 key 集合按索引名分组对比，得每个索引的
    /// 欠包含（Missing，会静默漏行）与过包含（Orphan，planner 复检兜住但浪费）。全文索引比对主数据文档数
    /// 与索引可见文档数。此方法为只读诊断，不修改任何状态；崩溃 / torn write 造成的不一致由 open 时的
    /// <see cref="RebuildIndexesLocked"/> 从主数据全量重建自愈。
    /// </para>
    /// </summary>
    /// <returns>一致性校验报告。</returns>
    public DocumentIndexConsistencyReport VerifyIndexConsistency()
    {
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            var schema = _schema;

            var expectedByIndex = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            foreach (var index in schema.Indexes)
                expectedByIndex[index.Name] = new Dictionary<string, string>(StringComparer.Ordinal);

            var vectorPaths = schema.VectorIndexes
                .Select(index => (index, path: JsonPath.Parse(index.Path)))
                .ToArray();
            var eligibleByVectorIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var index in schema.VectorIndexes)
                eligibleByVectorIndex[index.Name] = 0;

            int documentCount = 0;
            foreach (var rowEntry in _keyspace.ScanPrefix(new byte[] { (byte)'d' }, int.MaxValue))
            {
                documentCount++;
                string id = DocumentIndexCodec.DecodeIdFromDocumentKey(rowEntry.Key);
                var row = new DocumentRow(id, Encoding.UTF8.GetString(rowEntry.Value.Span), rowEntry.Version);
                foreach (var indexEntry in BuildIndexEntries(schema, row))
                {
                    expectedByIndex[indexEntry.Index.Name][Convert.ToBase64String(indexEntry.Key)] =
                        DocumentIndexCodec.DecodeIndexEntryValue(indexEntry.Value);
                }

                foreach (var (vectorIndex, path) in vectorPaths)
                {
                    try
                    {
                        if (DocumentVectorReader.TryReadVector(row.Json, path, out var vector)
                            && vector.Length == vectorIndex.Dimensions)
                        {
                            eligibleByVectorIndex[vectorIndex.Name]++;
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        // 坏向量字段（非 number array / 空数组）不计入应索引文档，索引侧同样跳过，保持对齐。
                    }
                }
            }

            var actualByIndex = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            foreach (var entry in _keyspace.ScanPrefix(new byte[] { (byte)'i' }, int.MaxValue))
            {
                string? indexName = DocumentIndexCodec.TryDecodeIndexNameFromEntryKey(entry.Key.Span);
                if (indexName is null)
                    continue;

                if (!actualByIndex.TryGetValue(indexName, out var set))
                    actualByIndex[indexName] = set = new Dictionary<string, string>(StringComparer.Ordinal);
                set[Convert.ToBase64String(entry.Key.Span)] =
                    DocumentIndexCodec.DecodeIndexEntryValue(entry.Value.Span);
            }

            var indexEntries = new List<DocumentIndexConsistencyEntry>(schema.Indexes.Count);
            bool isConsistent = true;
            foreach (var index in schema.Indexes)
            {
                var expected = expectedByIndex[index.Name];
                var actual = actualByIndex.TryGetValue(index.Name, out var set)
                    ? set
                    : new Dictionary<string, string>(StringComparer.Ordinal);

                int missing = expected.Count(pair =>
                    !actual.TryGetValue(pair.Key, out string? actualId)
                    || !string.Equals(actualId, pair.Value, StringComparison.Ordinal));
                int orphan = actual.Count(pair =>
                    !expected.TryGetValue(pair.Key, out string? expectedId)
                    || !string.Equals(expectedId, pair.Value, StringComparison.Ordinal));
                if (missing > 0 || orphan > 0)
                    isConsistent = false;

                indexEntries.Add(new DocumentIndexConsistencyEntry(
                    index.Name,
                    expected.Count,
                    actual.Count,
                    missing,
                    orphan));
            }

            var fullTextEntries = new List<DocumentFullTextConsistencyEntry>(schema.FullTextIndexes.Count);
            foreach (var index in schema.FullTextIndexes)
            {
                int indexedCount = OpenFullTextStoreLocked(index, rebuildIfMissing: true).DocumentCount;
                fullTextEntries.Add(new DocumentFullTextConsistencyEntry(index.Name, documentCount, indexedCount));
            }

            var vectorEntries = new List<DocumentVectorConsistencyEntry>(schema.VectorIndexes.Count);
            foreach (var index in schema.VectorIndexes)
            {
                int eligible = eligibleByVectorIndex[index.Name];
                int indexed = OpenVectorStoreLocked(index, rebuildIfMissing: true)?.Count ?? eligible;
                vectorEntries.Add(new DocumentVectorConsistencyEntry(index.Name, eligible, indexed));
            }

            return new DocumentIndexConsistencyReport(
                schema.Name,
                documentCount,
                isConsistent,
                indexEntries,
                fullTextEntries,
                vectorEntries);
        }
    }

    /// <summary>
    /// 直接删除第一条 <c>'i'</c> 前缀二级索引条目而不动主数据，模拟崩溃 / torn write 造成的索引欠包含。
    /// 仅供一致性校验回归测试观测「open 时全量重建自愈」用，返回是否删掉了一条条目。
    /// </summary>
    internal bool CorruptFirstIndexEntryForTest()
    {
        lock (_sync)
        {
            foreach (var entry in _keyspace.ScanPrefix(new byte[] { (byte)'i' }, 1))
            {
                _keyspace.Delete(entry.Key.Span);
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// 保留第一条二级索引 key，但把其 owner value 改成指定文档 ID，供一致性校验验证 wrong-owner 场景。
    /// </summary>
    internal bool CorruptFirstIndexEntryValueForTest(string documentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        lock (_sync)
        {
            foreach (var entry in _keyspace.ScanPrefix(new byte[] { (byte)'i' }, 1))
            {
                _keyspace.Put(entry.Key.Span, DocumentIndexCodec.EncodeIndexEntryValue(documentId));
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// 读取指定 JSON path 上的 distinct 标量值。
    /// </summary>
    /// <param name="path">JSON path 表达式。</param>
    /// <param name="limit">最多返回的 distinct 值数量。</param>
    /// <param name="ids">可选的文档 ID 限定；为空时扫描整个集合。</param>
    /// <returns>按扫描顺序去重后的 path 标量值列表。</returns>
    public IReadOnlyList<object?> Distinct(string path, int? limit = null, IEnumerable<string>? ids = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        int take = limit ?? int.MaxValue;
        if (take <= 0)
            return [];

        var parsedPath = JsonPath.Parse(path);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            var rows = ids is null
                ? ScanRowsLocked(int.MaxValue)
                : GetManyLocked(ids);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var values = new List<object?>();
            foreach (var row in rows)
            {
                object? value = JsonPathEvaluator.Evaluate(row.Json, parsedPath);
                string key = JsonPathEvaluator.ToIndexScalar(value) ?? "<null>";
                if (!seen.Add(key))
                    continue;

                values.Add(value);
                if (values.Count >= take)
                    break;
            }

            return values;
        }
    }

    /// <summary>
    /// 执行文档聚合管线。
    /// </summary>
    /// <param name="pipeline">聚合管线定义。</param>
    /// <returns>聚合输出文档。</returns>
    public DocumentAggregationResult Aggregate(DocumentAggregationPipeline pipeline)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            return DocumentAggregationExecutor.Execute(ScanRowsLocked(int.MaxValue), pipeline);
        }
    }

    /// <summary>
    /// 按 JSON path 索引读取候选文档。
    /// </summary>
    /// <param name="index">JSON path 索引声明。</param>
    /// <param name="value">path 等值过滤值。</param>
    /// <param name="limit">最多返回行数。</param>
    public IReadOnlyList<DocumentRow> GetByIndex(DocumentPathIndex index, object? value, int? limit = null)
        => GetByIndex(index, new[] { value }, limit);

    /// <summary>
    /// 按文档二级索引读取候选文档。
    /// </summary>
    /// <param name="index">文档二级索引声明。</param>
    /// <param name="values">与索引 path 数量一致的等值谓词值。</param>
    /// <param name="limit">最多返回行数。</param>
    public IReadOnlyList<DocumentRow> GetByIndex(DocumentPathIndex index, IReadOnlyList<object?> values, int? limit = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(values);
        EnsurePathIndex(index);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();

            var partSets = EncodeLookupPartSets(index, values);
            if (partSets.Count == 0)
                return [];

            int take = limit ?? int.MaxValue;
            var rows = new List<DocumentRow>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var parts in partSets)
            {
                byte[] prefix = DocumentIndexCodec.EncodeIndexPrefix(index, parts);
                var entries = _keyspace.ScanPrefix(prefix, take - rows.Count);
                foreach (var entry in entries)
                {
                    string id = DocumentIndexCodec.DecodeIndexEntryValue(entry.Value.Span);
                    if (!seen.Add(id))
                        continue;

                    var row = GetLocked(id);
                    if (row is not null)
                        rows.Add(row);
                    if (rows.Count >= take)
                        break;
                }

                if (rows.Count >= take)
                    break;
            }

            return rows;
        }
    }

    /// <summary>
    /// 按文档二级索引的等值前缀读取候选文档。
    /// </summary>
    /// <param name="index">文档二级索引声明。</param>
    /// <param name="values">从索引首列开始连续匹配的等值谓词值。</param>
    /// <param name="limit">最多返回行数。</param>
    public IReadOnlyList<DocumentRow> GetByIndexPrefix(DocumentPathIndex index, IReadOnlyList<object?> values, int? limit = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(values);
        EnsurePathIndex(index);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();

            var partSets = EncodeLookupPartSets(index, values, allowPrefix: true);
            if (partSets.Count == 0)
                return [];

            int take = limit ?? int.MaxValue;
            var rows = new List<DocumentRow>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var parts in partSets)
            {
                byte[] prefix = DocumentIndexCodec.EncodeIndexPrefix(index, parts);
                var entries = _keyspace.ScanPrefix(prefix, take - rows.Count);
                foreach (var entry in entries)
                {
                    string id = DocumentIndexCodec.DecodeIndexEntryValue(entry.Value.Span);
                    if (!seen.Add(id))
                        continue;

                    var row = GetLocked(id);
                    if (row is not null)
                        rows.Add(row);
                    if (rows.Count >= take)
                        break;
                }

                if (rows.Count >= take)
                    break;
            }

            return rows;
        }
    }

    /// <summary>
    /// 按 JSON path 索引从指定文档 ID 之后继续读取候选文档。
    /// </summary>
    /// <param name="index">JSON path 索引声明。</param>
    /// <param name="value">path 等值过滤值。</param>
    /// <param name="afterId">上一页最后一个文档 ID；为 null 时从索引前缀起点读取。</param>
    /// <param name="limit">最多返回行数。</param>
    public IReadOnlyList<DocumentRow> GetByIndexAfter(
        DocumentPathIndex index,
        object? value,
        string? afterId,
        int? limit = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        EnsurePathIndex(index);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            var partSets = EncodeLookupPartSets(index, new[] { value });
            if (partSets.Count == 0)
                return [];

            int take = limit ?? int.MaxValue;
            var rows = new List<DocumentRow>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var parts in partSets)
            {
                byte[] prefix = DocumentIndexCodec.EncodeIndexPrefix(index, parts);
                byte[]? continuationKey = string.IsNullOrEmpty(afterId)
                    ? null
                    : DocumentIndexCodec.EncodeIndexEntryKey(index, parts, afterId);
                while (rows.Count < take)
                {
                    int pageSize = Math.Min(IndexReadPageSize, take - rows.Count);
                    var entries = continuationKey is null
                        ? _keyspace.ScanPrefix(prefix, pageSize)
                        : _keyspace.ScanPrefixAfter(prefix, continuationKey, pageSize);
                    if (entries.Count == 0)
                        break;
                    continuationKey = entries[^1].Key.ToArray();
                    foreach (var entry in entries)
                    {
                        string id = DocumentIndexCodec.DecodeIndexEntryValue(entry.Value.Span);
                        if (!seen.Add(id))
                            continue;

                        var row = GetLocked(id);
                        if (row is not null)
                            rows.Add(row);
                        if (rows.Count >= take)
                            break;
                    }

                    if (entries.Count < pageSize)
                        break;
                }

                if (rows.Count >= take)
                    break;
            }

            return rows;
        }
    }

    /// <summary>
    /// 统计文档二级索引等值命中的索引条目数量，不物化文档。
    /// </summary>
    /// <param name="index">文档二级索引声明。</param>
    /// <param name="values">与索引 path 数量一致的等值谓词值。</param>
    /// <returns>命中的索引条目数量。</returns>
    public int CountByIndex(DocumentPathIndex index, IReadOnlyList<object?> values)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(values);
        EnsurePathIndex(index);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            return CountIndexEntriesLocked(index, values, allowPrefix: false);
        }
    }

    /// <summary>
    /// 统计文档二级索引等值前缀命中的索引条目数量，不物化文档。
    /// </summary>
    /// <param name="index">文档二级索引声明。</param>
    /// <param name="values">从索引首列开始连续匹配的等值谓词值。</param>
    /// <returns>命中的索引条目数量。</returns>
    public int CountByIndexPrefix(DocumentPathIndex index, IReadOnlyList<object?> values)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(values);
        EnsurePathIndex(index);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            return CountIndexEntriesLocked(index, values, allowPrefix: true);
        }
    }

    /// <summary>
    /// 按 wildcard 索引中的具体 JSON path 与等值读取候选文档；最终谓词仍由 planner 复检。
    /// </summary>
    internal IReadOnlyList<DocumentRow> GetByWildcardIndex(
        DocumentPathIndex index,
        string path,
        object? value)
        => GetByWildcardIndexAfter(index, path, value, afterId: null, limit: null);

    /// <summary>按 wildcard 索引从指定文档 ID 之后继续读取候选文档。</summary>
    internal IReadOnlyList<DocumentRow> GetByWildcardIndexAfter(
        DocumentPathIndex index,
        string path,
        object? value,
        string? afterId,
        int? limit)
    {
        ArgumentNullException.ThrowIfNull(index);
        if (index.Kind != DocumentIndexKind.Wildcard)
            throw new ArgumentException("指定索引不是 wildcard index。", nameof(index));

        string normalizedPath = JsonPath.Parse(path).Text;
        IReadOnlyList<DocumentIndexKeyPart> parts =
        [
            DocumentIndexKeyPart.FromString(normalizedPath),
            DocumentIndexKeyPart.FromValue(value),
        ];
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            byte[] prefix = DocumentIndexCodec.EncodeIndexPrefix(index, parts);
            byte[]? continuationKey = string.IsNullOrEmpty(afterId)
                ? null
                : DocumentIndexCodec.EncodeIndexEntryKey(index, parts, afterId);
            int take = limit ?? int.MaxValue;
            var rows = new List<DocumentRow>(Math.Min(take, IndexReadPageSize));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (rows.Count < take)
            {
                int pageSize = Math.Min(IndexReadPageSize, take - rows.Count);
                var entries = continuationKey is null
                    ? _keyspace.ScanPrefix(prefix, pageSize)
                    : _keyspace.ScanPrefixAfter(prefix, continuationKey, pageSize);
                if (entries.Count == 0)
                    break;
                continuationKey = entries[^1].Key.ToArray();
                foreach (var entry in entries)
                {
                    string id = DocumentIndexCodec.DecodeIndexEntryValue(entry.Value.Span);
                    if (!seen.Add(id))
                        continue;
                    if (GetLocked(id) is { } row)
                        rows.Add(row);
                    if (rows.Count >= take)
                        break;
                }

                if (entries.Count < pageSize)
                    break;
            }

            return rows;
        }
    }

    /// <summary>统计 wildcard 索引中具体 path 与等值对应的候选条目。</summary>
    internal int CountByWildcardIndex(DocumentPathIndex index, string path, object? value)
    {
        ArgumentNullException.ThrowIfNull(index);
        if (index.Kind != DocumentIndexKind.Wildcard)
            throw new ArgumentException("指定索引不是 wildcard index。", nameof(index));

        IReadOnlyList<DocumentIndexKeyPart> parts =
        [
            DocumentIndexKeyPart.FromString(JsonPath.Parse(path).Text),
            DocumentIndexKeyPart.FromValue(value),
        ];
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            return _keyspace.CountPrefix(DocumentIndexCodec.EncodeIndexPrefix(index, parts));
        }
    }

    /// <summary>
    /// 按全文索引读取候选文档 ID 和 BM25 分数。
    /// </summary>
    /// <param name="index">全文索引声明。</param>
    /// <param name="field">索引字段或 <c>*</c>。</param>
    /// <param name="queryText">查询文本。</param>
    /// <param name="topK">返回前 K 条。</param>
    public IReadOnlyList<DocumentFullTextSearchHit> SearchFullText(
        DocumentFullTextIndex index,
        string field,
        string queryText,
        int topK)
        => SearchFullText(index, field, queryText, topK, FullTextSearchMode.Exact);

    /// <summary>
    /// 按全文索引读取候选文档 ID 和 BM25 分数。
    /// </summary>
    /// <param name="index">全文索引声明。</param>
    /// <param name="field">索引字段或 <c>*</c>。</param>
    /// <param name="queryText">查询文本。</param>
    /// <param name="topK">返回前 K 条。</param>
    /// <param name="mode">检索模式。</param>
    public IReadOnlyList<DocumentFullTextSearchHit> SearchFullText(
        DocumentFullTextIndex index,
        string field,
        string queryText,
        int topK,
        FullTextSearchMode mode)
        => SearchFullText(index, field, queryText, topK, mode, FullTextQueryKind.All);

    /// <summary>
    /// 按全文索引读取候选文档 ID 和 BM25 分数，并允许管理端选择词项组合方式。
    /// </summary>
    /// <param name="index">全文索引声明。</param>
    /// <param name="field">索引字段或 <c>*</c>。</param>
    /// <param name="queryText">查询文本。</param>
    /// <param name="topK">返回前 K 条。</param>
    /// <param name="mode">检索模式。</param>
    /// <param name="queryKind">查询组合方式。</param>
    public IReadOnlyList<DocumentFullTextSearchHit> SearchFullText(
        DocumentFullTextIndex index,
        string field,
        string queryText,
        int topK,
        FullTextSearchMode mode,
        FullTextQueryKind queryKind)
    {
        ArgumentNullException.ThrowIfNull(index);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            var store = OpenFullTextStoreLocked(index, rebuildIfMissing: true);
            return store.Search(field, queryText, topK, mode, queryKind);
        }
    }

    /// <summary>
    /// 在 allowed document ID 集内执行精确全文检索，并以 posting 检查预算保证有界执行。
    /// </summary>
    /// <param name="index">全文索引声明。</param>
    /// <param name="field">索引字段或 <c>*</c>。</param>
    /// <param name="queryText">查询文本。</param>
    /// <param name="topK">返回前 K 条。</param>
    /// <param name="allowedDocumentIds">允许参与计分和返回的文档 ID 集。</param>
    /// <param name="maxPostingVisits">最多检查的 posting 次数；耗尽时不返回部分结果。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>过滤候选数、实际 posting 检查数、预算状态与稳定排序命中。</returns>
    public DocumentFullTextFilteredSearchResult SearchFullTextFiltered(
        DocumentFullTextIndex index,
        string field,
        string queryText,
        int topK,
        IReadOnlySet<string> allowedDocumentIds,
        long maxPostingVisits,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(allowedDocumentIds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPostingVisits);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            DocumentFullTextIndexStore store = OpenFullTextStoreLocked(index, rebuildIfMissing: true);
            return store.SearchFiltered(
                field,
                queryText,
                topK,
                allowedDocumentIds,
                maxPostingVisits,
                cancellationToken);
        }
    }

    /// <summary>
    /// 返回指定全文索引当前可见文档数。
    /// </summary>
    /// <param name="index">全文索引声明。</param>
    public int GetFullTextDocumentCount(DocumentFullTextIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            return OpenFullTextStoreLocked(index, rebuildIfMissing: true).DocumentCount;
        }
    }

    internal int? TryGetLoadedFullTextDocumentCount(string indexName)
    {
        lock (_sync)
        {
            return _fullTextStores.TryGetValue(indexName, out var store) ? store.DocumentCount : null;
        }
    }

    /// <summary>
    /// 返回指定全文索引当前可见字段词项数量。
    /// </summary>
    /// <param name="index">全文索引声明。</param>
    public int GetFullTextTermCount(DocumentFullTextIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            return OpenFullTextStoreLocked(index, rebuildIfMissing: true).TermCount;
        }
    }

    /// <summary>使用指定全文索引分析文本。</summary>
    /// <param name="index">全文索引声明。</param><param name="text">待分析文本。</param>
    /// <returns>经过索引设置处理的词元。</returns>
    public IReadOnlyList<SonnetDB.FullText.Tokenization.Token> AnalyzeFullText(DocumentFullTextIndex index, string text)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(text);
        lock (_sync)
            return OpenFullTextStoreLocked(index, rebuildIfMissing: true).Analyze(text);
    }

    /// <summary>解释指定全文索引对文档的相关性评分。</summary>
    /// <param name="index">全文索引声明。</param><param name="field">索引字段或 <c>*</c>。</param>
    /// <param name="queryText">查询文本。</param><param name="documentId">文档 ID。</param>
    /// <param name="mode">检索模式。</param><param name="queryKind">查询组合方式。</param>
    /// <returns>相关性解释。</returns>
    public SonnetDB.FullText.DocumentFullTextRelevanceExplanation ExplainFullText(
        DocumentFullTextIndex index,
        string field,
        string queryText,
        string documentId,
        SonnetDB.FullText.FullTextSearchMode mode,
        SonnetDB.FullText.FullTextQueryKind queryKind)
    {
        ArgumentNullException.ThrowIfNull(index);
        lock (_sync)
            return OpenFullTextStoreLocked(index, rebuildIfMissing: true).Explain(field, queryText, documentId, mode, queryKind);
    }

    /// <summary>读取指定全文索引的重建任务状态。</summary>
    /// <param name="index">全文索引声明。</param>
    /// <returns>最近一次重建状态。</returns>
    public SonnetDB.FullText.DocumentFullTextRebuildProgress GetFullTextRebuildProgress(DocumentFullTextIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        lock (_sync)
            return OpenFullTextStoreLocked(index, rebuildIfMissing: true).RebuildProgress;
    }

    internal int RebuildFullTextIndex(DocumentFullTextIndex index, string indexDirectory)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentException.ThrowIfNullOrWhiteSpace(indexDirectory);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            _fullTextStores.Remove(index.Name);
            if (Directory.Exists(indexDirectory))
                Directory.Delete(indexDirectory, recursive: true);

            var store = OpenFullTextStoreLocked(index, rebuildIfMissing: false);
            store.Rebuild(ScanRowsLocked(int.MaxValue));
            return store.DocumentCount;
        }
    }

    /// <summary>
    /// 用文档向量索引对查询向量做 ANN 近邻搜索。
    /// </summary>
    /// <param name="index">向量索引声明。</param>
    /// <param name="queryVector">查询向量。</param>
    /// <param name="k">返回结果上限。</param>
    /// <returns>按距离升序排列的 (文档 ID, 距离) 结果；无向量索引 store 工厂时返回空。</returns>
    public IReadOnlyList<(string Id, double Distance)> SearchVector(
        DocumentVectorIndex index,
        float[] queryVector,
        int k)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(queryVector);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            var store = OpenVectorStoreLocked(index, rebuildIfMissing: true);
            return store is null ? [] : store.Search(queryVector, k);
        }
    }

    internal DocumentVectorFilteredSearchResult SearchVectorFiltered(
        DocumentVectorIndex index,
        float[] queryVector,
        int k,
        IReadOnlySet<string> allowedIds,
        int maxAnnCandidates,
        int exactCompensationLimit)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(queryVector);
        ArgumentNullException.ThrowIfNull(allowedIds);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            var store = OpenVectorStoreLocked(index, rebuildIfMissing: true);
            return store is null
                ? DocumentVectorFilteredSearchResult.Empty
                : store.SearchFiltered(
                    queryVector,
                    k,
                    allowedIds,
                    maxAnnCandidates,
                    exactCompensationLimit);
        }
    }

    /// <summary>
    /// 返回指定向量索引当前的向量数量。
    /// </summary>
    /// <param name="index">向量索引声明。</param>
    public int GetVectorIndexedCount(DocumentVectorIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            return OpenVectorStoreLocked(index, rebuildIfMissing: true)?.Count ?? 0;
        }
    }

    /// <summary>读取已加载向量图状态；不会隐式打开、重建索引或清理过期文档。</summary>
    /// <param name="index">当前集合的索引声明。</param>
    /// <returns>已加载图状态；尚未加载时返回 not_loaded。</returns>
    public DocumentVectorIndexHealth GetVectorIndexHealth(DocumentVectorIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        lock (_sync)
        {
            DocumentVectorIndex current = _schema.TryGetVectorIndex(index.Name)
                ?? throw new InvalidOperationException($"向量索引 '{index.Name}' 不存在。");
            return _vectorStores.TryGetValue(index.Name, out var store)
                ? store.GetHealth() with { Definition = current }
                : new(current, "not_loaded", null);
        }
    }

    internal DocumentVectorGraphRebuildOperation StartVectorGraphRebuild(string indexName, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            if (!_vectorStores.TryGetValue(indexName, out var store))
                throw new InvalidOperationException("图重建要求向量索引已经加载，请先显式打开集合。");
            return store.StartGraphRebuild(token);
        }
    }

    internal int RebuildVectorIndex(DocumentVectorIndex index, string indexDirectory)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentException.ThrowIfNullOrWhiteSpace(indexDirectory);
        lock (_sync)
        {
            PurgeExpiredDocumentsLocked();
            if (_vectorStores.Remove(index.Name, out var cached))
                cached.Dispose();
            if (Directory.Exists(indexDirectory))
                Directory.Delete(indexDirectory, recursive: true);

            var store = OpenVectorStoreLocked(index, rebuildIfMissing: false);
            if (store is null)
                return 0;
            store.Rebuild(ScanRowsLocked(int.MaxValue));
            return store.Count;
        }
    }

    internal void ApplySchema(DocumentCollectionSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        lock (_sync)
        {
            var previous = _schema;
            _schema = schema;
            try
            {
                RebuildIndexesLocked();
                ReconcileFullTextStoresLocked(previous, rebuildAll: true);
                ReconcileVectorStoresLocked(previous, rebuildAll: true);
            }
            catch
            {
                _schema = previous;
                RebuildIndexesLocked();
                ReconcileFullTextStoresLocked(schema, rebuildAll: true);
                ReconcileVectorStoresLocked(schema, rebuildAll: true);
                throw;
            }
        }
    }

    internal long CreateSnapshot() => _keyspace.CreateSnapshot();

    internal long Compact() => _keyspace.Compact();

    /// <summary>
    /// 关闭底层 KV keyspace 与派生向量索引 store。
    /// </summary>
    public void Dispose()
    {
        lock (_sync)
        {
            foreach (var store in _vectorStores.Values)
                store.Dispose();
            _vectorStores.Clear();
        }

        _keyspace.Dispose();
    }

    private DocumentRow? GetLocked(string id)
        => TryGetByDocumentKeyLocked(DocumentIndexCodec.EncodeDocumentKey(id));

    private DocumentRow? TryGetByDocumentKeyLocked(ReadOnlySpan<byte> documentKey)
    {
        var entry = _keyspace.GetEntry(documentKey);
        if (entry is null)
            return null;

        string id = DocumentIndexCodec.DecodeIdFromDocumentKey(documentKey.ToArray());
        return new DocumentRow(id, Encoding.UTF8.GetString(entry.Value.Span), entry.Version);
    }

    private DocumentWriteResult ExecuteWriteBatchLocked(
        IEnumerable<DocumentWriteRequest> documents,
        bool ordered,
        DocumentWriteBatchMode mode)
    {
        var schema = _schema;
        var errors = new List<DocumentWriteError>();
        var warnings = new List<DocumentWriteError>();
        var operations = new List<PendingDocumentMutation>();
        var inputIds = new HashSet<string>(StringComparer.Ordinal);
        var plannedUniqueIdsByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        int matched = 0;
        int index = 0;

        foreach (var document in documents)
        {
            if (TryPrepareWriteRequestLocked(
                schema,
                document,
                index,
                mode,
                inputIds,
                plannedUniqueIdsByKey,
                out var operation,
                out bool itemMatched,
                out var error,
                out var warning))
            {
                if (itemMatched)
                    matched++;
                if (operation is not null)
                    operations.Add(operation);
                if (warning is not null)
                    warnings.Add(warning);
            }
            else
            {
                errors.Add(error!);
                if (ordered)
                    return new DocumentWriteResult(errors: errors);
            }

            index++;
        }

        ApplyPlannedMutationsLocked(schema, operations);

        return mode == DocumentWriteBatchMode.Insert
            ? new DocumentWriteResult(inserted: operations.Count, errors: Combine(errors, warnings))
            : new DocumentWriteResult(matched: matched, modified: operations.Count, errors: Combine(errors, warnings));
    }

    private bool TryPrepareWriteRequestLocked(
        DocumentCollectionSchema schema,
        DocumentWriteRequest request,
        int index,
        DocumentWriteBatchMode mode,
        ISet<string> inputIds,
        IDictionary<string, string> plannedUniqueIdsByKey,
        out PendingDocumentMutation? mutation,
        out bool matched,
        out DocumentWriteError? error,
        out DocumentWriteError? warning)
    {
        mutation = null;
        matched = false;
        error = null;
        warning = null;

        if (string.IsNullOrWhiteSpace(request.Id))
        {
            error = new DocumentWriteError(
                index,
                request.Id,
                DocumentWriteErrorCodes.ValidationFailed,
                "document id 不能为空。");
            return false;
        }

        if (string.IsNullOrWhiteSpace(request.Json))
        {
            error = new DocumentWriteError(
                index,
                request.Id,
                DocumentWriteErrorCodes.ValidationFailed,
                "document JSON 不能为空。");
            return false;
        }

        if (request.ExpectedVersion is < 0)
        {
            error = new DocumentWriteError(
                index,
                request.Id,
                DocumentWriteErrorCodes.ValidationFailed,
                "expectedVersion 不能为负数。");
            return false;
        }

        if (!inputIds.Add(request.Id))
        {
            error = new DocumentWriteError(
                index,
                request.Id,
                DocumentWriteErrorCodes.DuplicateKey,
                $"批量写中重复的 document id '{request.Id}'。");
            return false;
        }

        string normalized;
        try
        {
            normalized = JsonPathEvaluator.NormalizeJson(request.Json);
        }
        catch (JsonException ex)
        {
            error = new DocumentWriteError(
                index,
                request.Id,
                DocumentWriteErrorCodes.ValidationFailed,
                ex.Message);
            return false;
        }
        catch (ArgumentException ex)
        {
            error = new DocumentWriteError(
                index,
                request.Id,
                DocumentWriteErrorCodes.ValidationFailed,
                ex.Message);
            return false;
        }

        byte[] documentKey;
        try
        {
            documentKey = DocumentIndexCodec.EncodeDocumentKey(request.Id);
        }
        catch (ArgumentException ex)
        {
            error = new DocumentWriteError(
                index,
                request.Id,
                DocumentWriteErrorCodes.ValidationFailed,
                ex.Message);
            return false;
        }

        var old = TryGetByDocumentKeyLocked(documentKey);
        if (mode == DocumentWriteBatchMode.Insert && old is not null)
        {
            error = new DocumentWriteError(
                index,
                request.Id,
                DocumentWriteErrorCodes.DuplicateKey,
                $"document id '{request.Id}' 已存在。");
            return false;
        }

        if (request.ExpectedVersion.HasValue
            && (old?.Version ?? 0) != request.ExpectedVersion.Value)
        {
            error = new DocumentWriteError(
                index,
                request.Id,
                DocumentWriteErrorCodes.WriteConflict,
                $"document id '{request.Id}' version mismatch.");
            return false;
        }

        if (mode == DocumentWriteBatchMode.Replace && old is null)
            return true;

        matched = old is not null;
        var newRow = new DocumentRow(request.Id, normalized, Version: 0);
        var validation = ValidateDocumentForWrite(schema, newRow);
        if (!validation.IsValid)
        {
            string message = DocumentValidatorExecutor.FormatFailures(validation.Failures);
            if (schema.Validator?.Action == DocumentValidationAction.Warn)
            {
                warning = new DocumentWriteError(
                    index,
                    request.Id,
                    DocumentWriteErrorCodes.ValidationFailed,
                    message,
                    DocumentWriteErrorSeverity.Warning);
            }
            else
            {
                error = new DocumentWriteError(
                    index,
                    request.Id,
                    DocumentWriteErrorCodes.ValidationFailed,
                    message);
                return false;
            }
        }

        try
        {
            PrepareMutationLocked(schema, old, newRow, documentKey, plannedUniqueIdsByKey);
            TrackPlannedUniqueKeys(schema, newRow, plannedUniqueIdsByKey);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            error = new DocumentWriteError(
                index,
                request.Id,
                DocumentWriteErrorCodes.DocumentTooLarge,
                ex.Message);
            return false;
        }
        catch (ArgumentException ex)
        {
            error = new DocumentWriteError(
                index,
                request.Id,
                DocumentWriteErrorCodes.ValidationFailed,
                ex.Message);
            return false;
        }
        catch (InvalidOperationException ex)
        {
            error = new DocumentWriteError(
                index,
                request.Id,
                DocumentWriteErrorCodes.DuplicateKey,
                ex.Message);
            return false;
        }

        mutation = new PendingDocumentMutation(index, old, newRow, documentKey);
        return true;
    }

    private static void TrackPlannedUniqueKeys(
        DocumentCollectionSchema schema,
        DocumentRow row,
        IDictionary<string, string> plannedUniqueIdsByKey)
    {
        if (!schema.Indexes.Any(static i => i.IsUnique))
            return;

        using var document = JsonDocument.Parse(row.Json);
        foreach (var index in schema.Indexes.Where(static i => i.IsUnique))
        {
            if (!ShouldIndexDocument(index, document.RootElement))
                continue;

            foreach (var indexEntry in BuildIndexEntries(index, document.RootElement, row.Id))
                plannedUniqueIdsByKey[Convert.ToBase64String(indexEntry.Key)] = row.Id;
        }
    }

    private void ApplyMutationLocked(
        DocumentCollectionSchema schema,
        DocumentRow? oldRow,
        DocumentRow? newRow,
        byte[] documentKey)
    {
        PrepareMutationLocked(schema, oldRow, newRow, documentKey);
        ApplyPlannedMutationLocked(schema, new PendingDocumentMutation(-1, oldRow, newRow, documentKey));
    }

    private void PrepareMutationLocked(
        DocumentCollectionSchema schema,
        DocumentRow? oldRow,
        DocumentRow? newRow,
        byte[] documentKey,
        IDictionary<string, string>? pendingUniqueIdsByKey = null)
    {
        if (newRow is null)
            return;

        ValidateUniqueIndexesLocked(schema, oldRow, newRow, pendingUniqueIdsByKey);
        ValidateMutationSize(schema, newRow, documentKey);
    }

    private void ApplyPlannedMutationLocked(DocumentCollectionSchema schema, PendingDocumentMutation mutation)
        => ApplyPlannedMutationsLocked(schema, [mutation]);

    /// <summary>
    /// 批量应用变更：主文档、JSON path 索引、change feed 与元数据作为一个 KV batch 原子提交，
    /// 全文和向量派生索引在提交后整批维护，并由 repair marker 保证异常退出后的重开自愈。
    /// </summary>
    private void ApplyPlannedMutationsLocked(
        DocumentCollectionSchema schema,
        IReadOnlyList<PendingDocumentMutation> operations,
        IReadOnlyList<KvBatchMutation>? additionalMutations = null)
    {
        if (operations.Count == 0 && (additionalMutations is null || additionalMutations.Count == 0))
            return;

        bool hasDerivedIndexes = schema.FullTextIndexes.Count != 0 || schema.VectorIndexes.Count != 0;
        long initialChangeSequence = _latestChangeSequence;
        long committedChangeSequence = checked(initialChangeSequence + operations.Count);
        DateTimeOffset[] occurredAtUtc = operations
            .Select(static _ => DateTimeOffset.UtcNow)
            .ToArray();

        _keyspace.ApplyBatch(documentVersion =>
        {
            long changeSequence = initialChangeSequence;
            var kvMutations = new List<KvBatchMutation>(
                operations.Count * Math.Max(4, schema.Indexes.Count * 2 + 4)
                + (additionalMutations?.Count ?? 0));

            for (int operationIndex = 0; operationIndex < operations.Count; operationIndex++)
            {
                PendingDocumentMutation operation = operations[operationIndex];
                if (operation.OldRow is not null)
                {
                    foreach (var indexEntry in BuildIndexEntries(schema, operation.OldRow))
                        kvMutations.Add(KvBatchMutation.Delete(indexEntry.Key));
                }

                if (operation.NewRow is null)
                {
                    kvMutations.Add(KvBatchMutation.Delete(operation.DocumentKey));
                }
                else
                {
                    kvMutations.Add(KvBatchMutation.Put(
                        operation.DocumentKey,
                        Encoding.UTF8.GetBytes(operation.NewRow.Json)));
                    foreach (var indexEntry in BuildIndexEntries(schema, operation.NewRow))
                        kvMutations.Add(KvBatchMutation.Put(indexEntry.Key, indexEntry.Value));
                }

                changeSequence = checked(changeSequence + 1);
                DateTimeOffset changedAt = occurredAtUtc[operationIndex];
                string changeOperation = operation.NewRow is null
                    ? "delete"
                    : operation.OldRow is null ? "insert" : "update";
                kvMutations.Add(KvBatchMutation.Put(
                    DocumentChangeFeedCodec.EncodeKey(changeSequence),
                    DocumentChangeFeedCodec.Encode(
                        changeSequence,
                        changedAt,
                        changeOperation,
                        operation.NewRow?.Id ?? operation.OldRow!.Id,
                        documentVersion,
                        operation.OldRow?.Json,
                        operation.NewRow?.Json,
                        operation.Cause,
                        operation.RequestId,
                        operation.OperationIndex,
                        operation.PatchJson ?? (operation.OldRow is not null && operation.NewRow is not null
                            ? BuildPatchDescription(operation.OldRow.Json, operation.NewRow.Json)
                            : null)),
                    changedAt.Add(ChangeFeedRetention)));
            }

            if (operations.Count != 0)
            {
                kvMutations.Add(KvBatchMutation.Put(
                    DocumentChangeFeedCodec.SequenceKey.ToArray(),
                    Encoding.UTF8.GetBytes(committedChangeSequence.ToString(
                        System.Globalization.CultureInfo.InvariantCulture))));
                if (hasDerivedIndexes)
                    kvMutations.Add(KvBatchMutation.Put(_derivedIndexRepairKey, [1]));
            }

            if (additionalMutations is not null)
                kvMutations.AddRange(additionalMutations);
            return kvMutations;
        });
        _latestChangeSequence = committedChangeSequence;
        AfterPrimaryBatchCommitTestHook?.Invoke();

        if (!hasDerivedIndexes || operations.Count == 0)
            return;

        var finalRowsById = new Dictionary<string, DocumentRow?>(StringComparer.Ordinal);
        foreach (var operation in operations)
            finalRowsById[operation.NewRow?.Id ?? operation.OldRow!.Id] = operation.NewRow;
        string[] deletes = finalRowsById
            .Where(static pair => pair.Value is null)
            .Select(static pair => pair.Key)
            .ToArray();
        DocumentRow[] upserts = finalRowsById
            .Where(static pair => pair.Value is not null)
            .Select(static pair => pair.Value!)
            .ToArray();

        try
        {
            foreach (var index in schema.FullTextIndexes)
            {
                var store = OpenFullTextStoreLocked(index, rebuildIfMissing: false);
                if (deletes.Length != 0)
                    store.DeleteMany(deletes);
                if (upserts.Length != 0)
                    store.UpsertMany(upserts);
            }

            foreach (var index in schema.VectorIndexes)
            {
                var store = OpenVectorStoreLocked(index, rebuildIfMissing: false);
                if (store is null)
                    continue;
                if (deletes.Length != 0)
                    store.DeleteMany(deletes);
                if (upserts.Length != 0)
                    store.UpsertMany(upserts);
            }

            _keyspace.Delete(_derivedIndexRepairKey);
        }
        catch
        {
            // KV 已提交时不能让调用方因一次派生索引瞬时失败而误重试同一业务写入。
            // 全量重建成功即完成本次提交；重建仍失败时 marker 保留，供重开集合继续修复。
            RepairDerivedIndexesIfNeededLocked();
        }
    }

    private long ReadLatestChangeSequenceLocked()
        => _latestChangeSequence;

    private long ReconcileLatestChangeSequenceLocked()
    {
        long storedSequence = 0;
        byte[]? metadata = _keyspace.Get(DocumentChangeFeedCodec.SequenceKey);
        if (metadata is not null
            && long.TryParse(
                Encoding.UTF8.GetString(metadata),
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out long stored))
        {
            storedSequence = stored;
        }

        long latestEntrySequence = 0;
        byte[]? cursor = null;
        while (true)
        {
            var entries = _keyspace.ScanPrefixAfter(
                DocumentChangeFeedCodec.Prefix,
                cursor is null ? ReadOnlySpan<byte>.Empty : cursor,
                limit: 1024);
            if (entries.Count == 0)
                break;

            cursor = entries[^1].Key.ToArray();
            latestEntrySequence = DocumentChangeFeedCodec.DecodeSequence(cursor);
            if (entries.Count < 1024)
                break;
        }

        // 仍有保留事件时，以事件键为准，可修复“序号已推进但事件未落盘”的旧异常窗口；
        // 保留窗口为空时继续使用元数据，保证全局序号不会因 TTL 清理而回退。
        return latestEntrySequence > 0 ? latestEntrySequence : storedSequence;
    }

    private static IReadOnlyList<IndexEntry> BuildIndexEntries(DocumentCollectionSchema schema, DocumentRow row)
    {
        if (schema.Indexes.Count == 0)
            return [];

        using var document = JsonDocument.Parse(row.Json);
        var entries = new List<IndexEntry>(schema.Indexes.Count);
        foreach (var index in schema.Indexes)
        {
            if (!ShouldIndexDocument(index, document.RootElement))
                continue;
            entries.AddRange(BuildIndexEntries(index, document.RootElement, row.Id));
        }

        return entries;
    }

    private static IReadOnlyList<IndexEntry> BuildIndexEntries(
        DocumentPathIndex index,
        JsonElement root,
        string documentId)
        => index.Kind switch
        {
            DocumentIndexKind.Path => BuildPathIndexEntries(index, root, documentId),
            DocumentIndexKind.Wildcard => BuildWildcardIndexEntries(index, root, documentId),
            _ => throw new InvalidOperationException($"不支持的文档索引类型 '{index.Kind}'。"),
        };

    private void ValidateUniqueIndexesLocked(
        DocumentCollectionSchema schema,
        DocumentRow? oldRow,
        DocumentRow newRow,
        IDictionary<string, string>? pendingUniqueIdsByKey = null)
    {
        if (!schema.Indexes.Any(static i => i.IsUnique))
            return;

        using var document = JsonDocument.Parse(newRow.Json);
        foreach (var index in schema.Indexes.Where(static i => i.IsUnique))
        {
            if (!ShouldIndexDocument(index, document.RootElement))
                continue;

            foreach (var indexEntry in BuildIndexEntries(index, document.RootElement, newRow.Id))
            {
                string keyText = Convert.ToBase64String(indexEntry.Key);
                if (pendingUniqueIdsByKey is not null
                    && pendingUniqueIdsByKey.TryGetValue(keyText, out string? pendingId)
                    && !string.Equals(pendingId, newRow.Id, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"document collection '{schema.Name}' unique index '{index.Name}' duplicate key.");
                }

                byte[]? existing = _keyspace.Get(indexEntry.Key);
                if (existing is null)
                    continue;

                string existingId = DocumentIndexCodec.DecodeIndexEntryValue(existing);
                if (oldRow is not null && string.Equals(existingId, oldRow.Id, StringComparison.Ordinal))
                    continue;

                throw new InvalidOperationException($"文档集合 '{schema.Name}' 的唯一索引 '{index.Name}' 冲突。");
            }
        }
    }

    private void ValidateMutationSize(DocumentCollectionSchema schema, DocumentRow row, byte[] documentKey)
    {
        _keyspace.ValidateWrite(documentKey, Encoding.UTF8.GetBytes(row.Json));
        foreach (var indexEntry in BuildIndexEntries(schema, row))
            _keyspace.ValidateWrite(indexEntry.Key, indexEntry.Value);
    }

    private static IReadOnlyList<IndexEntry> BuildPathIndexEntries(
        DocumentPathIndex index,
        JsonElement root,
        string documentId)
    {
        var valuesByPath = new List<IReadOnlyList<DocumentIndexKeyPart>>(index.Paths.Count);
        int expandedPaths = 0;
        for (int i = 0; i < index.Paths.Count; i++)
        {
            var path = JsonPath.Parse(index.Paths[i]);
            var values = new List<DocumentIndexKeyPart>();
            bool expanded = false;
            ResolvePathIndexValues(root, path.Segments, segmentIndex: 0, depth: 0, values, ref expanded);
            values = values
                .DistinctBy(static value => ((int)value.Kind, value.Scalar))
                .Where(value => !index.IsSparse
                    || value.Kind is not (DocumentIndexKeyPartKind.Missing or DocumentIndexKeyPartKind.Null))
                .ToList();
            if (values.Count == 0)
                return [];
            if (expanded)
                expandedPaths++;
            valuesByPath.Add(values);
        }

        if (expandedPaths > 1)
        {
            throw new InvalidOperationException(
                $"Document compound index '{index.Name}' 不支持 parallel arrays；一个文档最多只能展开一个 path。");
        }

        var combinations = new List<DocumentIndexKeyPart[]> { new DocumentIndexKeyPart[index.Paths.Count] };
        for (int pathIndex = 0; pathIndex < valuesByPath.Count; pathIndex++)
        {
            var next = new List<DocumentIndexKeyPart[]>();
            foreach (var combination in combinations)
            {
                foreach (var value in valuesByPath[pathIndex])
                {
                    var copy = (DocumentIndexKeyPart[])combination.Clone();
                    copy[pathIndex] = value;
                    next.Add(copy);
                    EnsureIndexEntryLimit(index, next.Count);
                }
            }

            combinations = next;
        }

        return EncodeDistinctIndexEntries(index, documentId, combinations);
    }

    private static IReadOnlyList<IndexEntry> BuildWildcardIndexEntries(
        DocumentPathIndex index,
        JsonElement root,
        string documentId)
    {
        var subtreeRoots = new List<JsonElement>();
        ResolvePathElements(
            root,
            JsonPath.Parse(index.Path).Segments,
            segmentIndex: 0,
            depth: 0,
            subtreeRoots);
        if (subtreeRoots.Count == 0)
            return [];

        var parts = new List<IReadOnlyList<DocumentIndexKeyPart>>();
        var seen = new HashSet<(string Path, DocumentIndexKeyPartKind Kind, string? Scalar)>();
        foreach (var subtreeRoot in subtreeRoots)
            EnumerateWildcardValues(index, subtreeRoot, index.Path, depth: 0, parts, seen);
        return EncodeDistinctIndexEntries(index, documentId, parts);
    }

    private static IReadOnlyList<IndexEntry> EncodeDistinctIndexEntries(
        DocumentPathIndex index,
        string documentId,
        IEnumerable<IReadOnlyList<DocumentIndexKeyPart>> values)
    {
        byte[] encodedId = DocumentIndexCodec.EncodeIndexEntryValue(documentId);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<IndexEntry>();
        foreach (var value in values)
        {
            byte[] key = DocumentIndexCodec.EncodeIndexEntryKey(index, value, documentId);
            if (!seen.Add(Convert.ToBase64String(key)))
                continue;
            entries.Add(new IndexEntry(index, key, encodedId));
            EnsureIndexEntryLimit(index, entries.Count);
        }

        return entries;
    }

    private static void ResolvePathIndexValues(
        JsonElement current,
        IReadOnlyList<JsonPathSegment> segments,
        int segmentIndex,
        int depth,
        ICollection<DocumentIndexKeyPart> output,
        ref bool expanded)
    {
        EnsureIndexTraversalDepth(depth);
        if (segmentIndex == segments.Count)
        {
            AddTerminalIndexValues(current, depth, output, ref expanded);
            return;
        }

        JsonPathSegment segment = segments[segmentIndex];
        if (current.ValueKind == JsonValueKind.Array && segment.Kind == JsonPathSegmentKind.Property)
        {
            expanded = true;
            if (current.GetArrayLength() == 0)
            {
                output.Add(DocumentIndexKeyPart.Missing);
                return;
            }

            foreach (var item in current.EnumerateArray())
                ResolvePathIndexValues(item, segments, segmentIndex, depth + 1, output, ref expanded);
            return;
        }

        if (segment.Kind == JsonPathSegmentKind.Property)
        {
            if (current.ValueKind == JsonValueKind.Object
                && current.TryGetProperty(segment.PropertyName!, out var property))
            {
                ResolvePathIndexValues(property, segments, segmentIndex + 1, depth + 1, output, ref expanded);
            }
            else
            {
                output.Add(DocumentIndexKeyPart.Missing);
            }
            return;
        }

        if (current.ValueKind == JsonValueKind.Array && segment.ArrayIndex < current.GetArrayLength())
        {
            ResolvePathIndexValues(
                current[segment.ArrayIndex],
                segments,
                segmentIndex + 1,
                depth + 1,
                output,
                ref expanded);
        }
        else
        {
            output.Add(DocumentIndexKeyPart.Missing);
        }
    }

    private static void AddTerminalIndexValues(
        JsonElement element,
        int depth,
        ICollection<DocumentIndexKeyPart> output,
        ref bool expanded)
    {
        EnsureIndexTraversalDepth(depth);
        if (element.ValueKind != JsonValueKind.Array)
        {
            output.Add(IndexPartFromElement(element));
            return;
        }

        expanded = true;
        if (element.GetArrayLength() == 0)
        {
            output.Add(DocumentIndexKeyPart.FromArray(element.GetRawText()));
            return;
        }

        foreach (var item in element.EnumerateArray())
            AddTerminalIndexValues(item, depth + 1, output, ref expanded);
    }

    private static void ResolvePathElements(
        JsonElement current,
        IReadOnlyList<JsonPathSegment> segments,
        int segmentIndex,
        int depth,
        ICollection<JsonElement> output)
    {
        EnsureIndexTraversalDepth(depth);
        if (segmentIndex == segments.Count)
        {
            output.Add(current);
            return;
        }

        JsonPathSegment segment = segments[segmentIndex];
        if (current.ValueKind == JsonValueKind.Array && segment.Kind == JsonPathSegmentKind.Property)
        {
            foreach (var item in current.EnumerateArray())
                ResolvePathElements(item, segments, segmentIndex, depth + 1, output);
            return;
        }

        if (segment.Kind == JsonPathSegmentKind.Property)
        {
            if (current.ValueKind == JsonValueKind.Object
                && current.TryGetProperty(segment.PropertyName!, out var property))
            {
                ResolvePathElements(property, segments, segmentIndex + 1, depth + 1, output);
            }
            return;
        }

        if (current.ValueKind == JsonValueKind.Array && segment.ArrayIndex < current.GetArrayLength())
            ResolvePathElements(current[segment.ArrayIndex], segments, segmentIndex + 1, depth + 1, output);
    }

    private static void EnumerateWildcardValues(
        DocumentPathIndex index,
        JsonElement current,
        string concretePath,
        int depth,
        ICollection<IReadOnlyList<DocumentIndexKeyPart>> output,
        ISet<(string Path, DocumentIndexKeyPartKind Kind, string? Scalar)> seen)
    {
        EnsureIndexTraversalDepth(depth);
        if (current.ValueKind == JsonValueKind.Object && current.EnumerateObject().Any())
        {
            foreach (var property in current.EnumerateObject())
            {
                string childPath = JsonPath.Parse(
                    concretePath + "['" + property.Name.Replace("'", "''", StringComparison.Ordinal) + "']").Text;
                EnumerateWildcardValues(index, property.Value, childPath, depth + 1, output, seen);
            }
            return;
        }

        if (current.ValueKind == JsonValueKind.Array && current.GetArrayLength() != 0)
        {
            foreach (var item in current.EnumerateArray())
                EnumerateWildcardValues(index, item, concretePath, depth + 1, output, seen);
            return;
        }

        DocumentIndexKeyPart value = IndexPartFromElement(current);
        if (index.IsSparse && value.Kind == DocumentIndexKeyPartKind.Null)
            return;

        if (!seen.Add((concretePath, value.Kind, value.Scalar)))
            return;
        output.Add([DocumentIndexKeyPart.FromString(concretePath), value]);
        EnsureIndexEntryLimit(index, output.Count);
    }

    private static DocumentIndexKeyPart IndexPartFromElement(JsonElement element)
        => element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => DocumentIndexKeyPart.Null,
            JsonValueKind.True => DocumentIndexKeyPart.FromBoolean(true),
            JsonValueKind.False => DocumentIndexKeyPart.FromBoolean(false),
            JsonValueKind.Number => DocumentIndexKeyPart.FromNumber(element.GetRawText()),
            JsonValueKind.String => DocumentIndexKeyPart.FromString(element.GetString() ?? string.Empty),
            JsonValueKind.Object => DocumentIndexKeyPart.FromObject(element.GetRawText()),
            JsonValueKind.Array => DocumentIndexKeyPart.FromArray(element.GetRawText()),
            _ => DocumentIndexKeyPart.Null,
        };

    private static void EnsureIndexEntryLimit(DocumentPathIndex index, int count)
    {
        if (count > MaxIndexEntriesPerDocument)
        {
            throw new InvalidOperationException(
                $"Document index '{index.Name}' 单文档条目数超过上限 {MaxIndexEntriesPerDocument}。");
        }
    }

    private static void EnsureIndexTraversalDepth(int depth)
    {
        if (depth > MaxIndexTraversalDepth)
        {
            throw new InvalidOperationException(
                $"Document index traversal depth 超过上限 {MaxIndexTraversalDepth}。");
        }
    }

    private static bool ShouldIndexDocument(DocumentPathIndex index, JsonElement root)
    {
        if (index.PartialFilter is null)
            return true;

        return MatchesPartialFilter(root, index.PartialFilter);
    }

    private static bool MatchesPartialFilter(JsonElement root, DocumentIndexPartialFilter filter)
    {
        bool exists = JsonPathEvaluator.TryResolve(root, JsonPath.Parse(filter.Path), out var element);
        if (filter.Operator == DocumentIndexPartialFilterOperator.Exists)
            return filter.ValueScalar is null or "true" ? exists : !exists;
        if (!exists)
            return false;

        string? actual = JsonPathEvaluator.ToIndexScalar(JsonPathEvaluator.ConvertElement(element));
        string? expected = filter.ValueScalar;
        int comparison = string.Compare(actual, expected, StringComparison.Ordinal);
        return filter.Operator switch
        {
            DocumentIndexPartialFilterOperator.Equal => string.Equals(actual, expected, StringComparison.Ordinal),
            DocumentIndexPartialFilterOperator.NotEqual => !string.Equals(actual, expected, StringComparison.Ordinal),
            DocumentIndexPartialFilterOperator.GreaterThan => comparison > 0,
            DocumentIndexPartialFilterOperator.GreaterThanOrEqual => comparison >= 0,
            DocumentIndexPartialFilterOperator.LessThan => comparison < 0,
            DocumentIndexPartialFilterOperator.LessThanOrEqual => comparison <= 0,
            _ => false,
        };
    }

    private static IReadOnlyList<IReadOnlyList<DocumentIndexKeyPart>> EncodeLookupPartSets(
        DocumentPathIndex index,
        IReadOnlyList<object?> values,
        bool allowPrefix = false)
    {
        if (allowPrefix ? values.Count > index.Paths.Count : values.Count != index.Paths.Count)
            throw new ArgumentException("索引值数量与索引 path 数量不一致。", nameof(values));

        var partSets = new List<DocumentIndexKeyPart[]> { new DocumentIndexKeyPart[values.Count] };
        for (int i = 0; i < values.Count; i++)
        {
            var variants = EncodeLookupPartVariants(index, values[i]);
            if (variants.Count == 0)
                return [];

            int existingCount = partSets.Count;
            for (int variantIndex = 1; variantIndex < variants.Count; variantIndex++)
            {
                for (int setIndex = 0; setIndex < existingCount; setIndex++)
                    partSets.Add((DocumentIndexKeyPart[])partSets[setIndex].Clone());
            }

            for (int setIndex = 0; setIndex < partSets.Count; setIndex++)
                partSets[setIndex][i] = variants[setIndex / existingCount];
        }

        return partSets;
    }

    private static IReadOnlyList<DocumentIndexKeyPart> EncodeLookupPartVariants(DocumentPathIndex index, object? value)
    {
        if (value is null && index.IsSparse)
            return [];
        return value is null
            ? [DocumentIndexKeyPart.Null]
            : [DocumentIndexKeyPart.FromValue(value)];
    }

    private static void EnsurePathIndex(DocumentPathIndex index)
    {
        if (index.Kind != DocumentIndexKind.Path)
        {
            throw new ArgumentException(
                "Wildcard index 必须通过具体 JSON path 访问。",
                nameof(index));
        }
    }

    private void RebuildIndexesLocked()
    {
        var expected = new Dictionary<string, IndexEntry>(StringComparer.Ordinal);
        foreach (var rowEntry in _keyspace.ScanPrefix(new byte[] { (byte)'d' }, int.MaxValue))
        {
            string id = DocumentIndexCodec.DecodeIdFromDocumentKey(rowEntry.Key);
            var row = new DocumentRow(id, Encoding.UTF8.GetString(rowEntry.Value.Span), rowEntry.Version);
            foreach (var indexEntry in BuildIndexEntries(_schema, row))
            {
                string key = Convert.ToBase64String(indexEntry.Key);
                if (indexEntry.Index.IsUnique
                    && expected.TryGetValue(key, out var duplicate)
                    && !duplicate.Value.AsSpan().SequenceEqual(indexEntry.Value))
                {
                    throw new InvalidOperationException($"文档集合 '{_schema.Name}' 的唯一索引 '{indexEntry.Index.Name}' 冲突，无法重建索引。");
                }

                expected[key] = indexEntry;
            }
        }

        var actualEntries = _keyspace.ScanPrefix(new byte[] { (byte)'i' }, int.MaxValue);
        var actual = actualEntries.ToDictionary(
            static entry => Convert.ToBase64String(entry.Key.Span),
            static entry => entry,
            StringComparer.Ordinal);
        bool unchanged = actual.Count == expected.Count
            && expected.All(pair =>
                actual.TryGetValue(pair.Key, out var entry)
                && entry.Value.Span.SequenceEqual(pair.Value.Value));
        if (unchanged)
            return;

        var mutations = new List<KvBatchMutation>(actual.Count + expected.Count);
        foreach (var entry in actualEntries)
            mutations.Add(KvBatchMutation.Delete(entry.Key.ToArray()));
        foreach (var entry in expected.Values)
            mutations.Add(KvBatchMutation.Put(entry.Key, entry.Value));
        if (mutations.Count != 0)
            _keyspace.ApplyBatch(mutations);
    }

    private void PurgeExpiredDocumentsLocked()
    {
        var ttlIndexes = _schema.Indexes.Where(static i => i.IsTtl).ToArray();
        if (ttlIndexes.Length == 0)
            return;

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var expired = new List<DocumentRow>();
        foreach (var row in ScanRowsLocked(int.MaxValue))
        {
            if (IsExpired(row, ttlIndexes, nowMs))
                expired.Add(row);
        }

        var expiredOperations = new List<PendingDocumentMutation>(expired.Count);
        foreach (var row in expired)
            expiredOperations.Add(new PendingDocumentMutation(-1, row, NewRow: null, DocumentIndexCodec.EncodeDocumentKey(row.Id), Cause: DocumentChangeCauses.Ttl));
        ApplyPlannedMutationsLocked(_schema, expiredOperations);
    }

    private static bool IsExpired(DocumentRow row, IReadOnlyList<DocumentPathIndex> ttlIndexes, long nowMs)
    {
        using var document = JsonDocument.Parse(row.Json);
        foreach (var index in ttlIndexes)
        {
            if (!index.IsTtl)
                continue;
            string ttlPath = index.TtlPath ?? index.Path;
            if (!JsonPathEvaluator.TryResolve(document.RootElement, JsonPath.Parse(ttlPath), out var element))
                continue;
            if (!TryReadUnixMilliseconds(element, out long timestampMs))
                continue;

            long ttlMs = checked(index.TtlSeconds!.Value * 1000L);
            if ((Int128)timestampMs + ttlMs <= nowMs)
                return true;
        }

        return false;
    }

    private static bool TryReadUnixMilliseconds(JsonElement element, out long timestampMs)
    {
        timestampMs = 0;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out timestampMs))
            return true;
        if (element.ValueKind != JsonValueKind.String)
            return false;

        string? text = element.GetString();
        if (string.IsNullOrWhiteSpace(text))
            return false;
        if (long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out timestampMs))
            return true;
        if (DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var dto))
        {
            timestampMs = dto.ToUnixTimeMilliseconds();
            return true;
        }

        return false;
    }

    private void ReconcileFullTextStoresLocked(DocumentCollectionSchema previousSchema, bool rebuildAll)
    {
        var active = new HashSet<string>(_schema.FullTextIndexes.Select(static i => i.Name), StringComparer.Ordinal);
        foreach (var stale in _fullTextStores.Keys.Where(name => !active.Contains(name)).ToArray())
            _fullTextStores.Remove(stale);

        foreach (var index in _schema.FullTextIndexes)
        {
            bool existed = previousSchema.TryGetFullTextIndex(index.Name) is not null;
            var store = OpenFullTextStoreLocked(index, rebuildIfMissing: !rebuildAll);
            if (rebuildAll && !existed)
                store.Rebuild(ScanRowsLocked(int.MaxValue));
        }
    }

    private DocumentFullTextIndexStore OpenFullTextStoreLocked(DocumentFullTextIndex index, bool rebuildIfMissing)
    {
        if (_fullTextStores.TryGetValue(index.Name, out var existing))
            return existing;

        var store = _fullTextIndexFactory(index);
        _fullTextStores[index.Name] = store;
        if (rebuildIfMissing && store.DocumentCount == 0 && ScanRowsLocked(1).Count > 0)
            store.Rebuild(ScanRowsLocked(int.MaxValue));
        return store;
    }

    private void ReconcileVectorStoresLocked(DocumentCollectionSchema previousSchema, bool rebuildAll)
    {
        if (_vectorIndexFactory is null)
            return;

        var active = new HashSet<string>(_schema.VectorIndexes.Select(static i => i.Name), StringComparer.Ordinal);
        foreach (var stale in _vectorStores.Keys.Where(name => !active.Contains(name)).ToArray())
        {
            if (_vectorStores.Remove(stale, out var store))
                store.Dispose();
        }

        foreach (var index in _schema.VectorIndexes)
        {
            bool existed = previousSchema.TryGetVectorIndex(index.Name) is not null;
            var opened = OpenVectorStoreLocked(index, rebuildIfMissing: !rebuildAll);
            if (rebuildAll && !existed)
                opened?.Rebuild(ScanRowsLocked(int.MaxValue));
        }
    }

    /// <summary>
    /// 主 KV batch 在派生索引更新前会持久化 repair marker。若进程在两阶段之间退出，
    /// 重开集合时从主文档全量重建全文与向量索引，再清除 marker。
    /// </summary>
    private void RepairDerivedIndexesIfNeededLocked()
    {
        if (_keyspace.Get(_derivedIndexRepairKey) is null)
            return;

        var rows = ScanRowsLocked(int.MaxValue);
        foreach (var index in _schema.FullTextIndexes)
            OpenFullTextStoreLocked(index, rebuildIfMissing: false).Rebuild(rows);
        foreach (var index in _schema.VectorIndexes)
            OpenVectorStoreLocked(index, rebuildIfMissing: false)?.Rebuild(rows);

        _keyspace.Delete(_derivedIndexRepairKey);
    }

    private DocumentVectorIndexStore? OpenVectorStoreLocked(DocumentVectorIndex index, bool rebuildIfMissing)
    {
        if (_vectorIndexFactory is null)
            return null;
        if (_vectorStores.TryGetValue(index.Name, out var existing))
            return existing;

        var store = _vectorIndexFactory(index);
        _vectorStores[index.Name] = store;
        if (rebuildIfMissing && store.Count == 0 && ScanRowsLocked(1).Count > 0)
            store.Rebuild(ScanRowsLocked(int.MaxValue));
        return store;
    }

    private IReadOnlyList<DocumentRow> GetManyLocked(IEnumerable<string> ids)
    {
        var rows = new List<DocumentRow>();
        foreach (string id in ids)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            var row = TryGetByDocumentKeyLocked(DocumentIndexCodec.EncodeDocumentKey(id));
            if (row is not null)
                rows.Add(row);
        }

        return rows;
    }

    private int CountIndexEntriesLocked(DocumentPathIndex index, IReadOnlyList<object?> values, bool allowPrefix)
    {
        var partSets = EncodeLookupPartSets(index, values, allowPrefix);
        int count = 0;
        foreach (var parts in partSets)
            count += _keyspace.CountPrefix(DocumentIndexCodec.EncodeIndexPrefix(index, parts));

        return count;
    }

    private IReadOnlyList<DocumentRow> FindMatchingRowsLocked(DocumentFilter? filter, int limit)
    {
        DocumentQueryPlanner.ValidateFilter(filter);
        var rows = new List<DocumentRow>();
        foreach (var row in ScanRowsLocked(int.MaxValue))
        {
            if (!DocumentQueryPlanner.MatchesValidated(filter, row))
                continue;

            rows.Add(row);
            if (rows.Count >= limit)
                break;
        }

        return rows;
    }

    private DocumentWriteResult ApplyUpdateRowsLocked(IReadOnlyList<DocumentRow> rows, DocumentUpdate update)
    {
        var schema = _schema;
        var operations = new List<PendingDocumentMutation>(rows.Count);
        var warnings = new List<DocumentWriteError>();
        int itemIndex = 0;
        foreach (var row in rows)
        {
            string updated = DocumentUpdateExecutor.Apply(row.Json, update);
            if (string.Equals(row.Json, updated, StringComparison.Ordinal))
            {
                itemIndex++;
                continue;
            }

            var documentKey = DocumentIndexCodec.EncodeDocumentKey(row.Id);
            var newRow = new DocumentRow(row.Id, updated, Version: 0);
            var validation = ValidateDocumentForWrite(schema, newRow);
            if (!validation.IsValid)
            {
                var writeError = new DocumentWriteError(
                    itemIndex,
                    row.Id,
                    DocumentWriteErrorCodes.ValidationFailed,
                    DocumentValidatorExecutor.FormatFailures(validation.Failures),
                    schema.Validator?.Action == DocumentValidationAction.Warn
                        ? DocumentWriteErrorSeverity.Warning
                        : DocumentWriteErrorSeverity.Error);
                if (writeError.Severity == DocumentWriteErrorSeverity.Error)
                    return new DocumentWriteResult(matched: itemIndex + 1, modified: 0, errors: [writeError]);
                warnings.Add(writeError);
            }

            PrepareMutationLocked(schema, row, newRow, documentKey);
            operations.Add(new PendingDocumentMutation(
                -1,
                row,
                newRow,
                documentKey,
                PatchJson: BuildPatchDescription(row.Json, updated)));
            itemIndex++;
        }

        ApplyPlannedMutationsLocked(schema, operations);

        return new DocumentWriteResult(matched: rows.Count, modified: operations.Count, errors: warnings);
    }

    private DocumentWriteResult UpsertFromUpdateLocked(
        DocumentFilter? filter,
        DocumentUpdate update,
        bool upsert,
        string? upsertId)
    {
        if (!upsert)
            return new DocumentWriteResult(matched: 0, modified: 0, inserted: 0);

        string id = upsertId ?? DocumentUpdateExecutor.TryInferUpsertId(filter)
            ?? throw new InvalidOperationException("document update upsert 需要提供 upsertId 或 _id/id 等值过滤条件。");
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        byte[] documentKey = DocumentIndexCodec.EncodeDocumentKey(id);
        if (TryGetByDocumentKeyLocked(documentKey) is not null)
            throw new InvalidOperationException($"document update upsertId '{id}' 已存在，但过滤条件未匹配该文档。");

        string seed = DocumentUpdateExecutor.BuildUpsertSeed(filter);
        string updated = DocumentUpdateExecutor.Apply(seed, update);
        var newRow = new DocumentRow(id, updated, Version: 0);
        var validation = ValidateDocumentForWrite(_schema, newRow);
        DocumentWriteError? warning = null;
        if (!validation.IsValid)
        {
            var writeError = new DocumentWriteError(
                0,
                id,
                DocumentWriteErrorCodes.ValidationFailed,
                DocumentValidatorExecutor.FormatFailures(validation.Failures),
                _schema.Validator?.Action == DocumentValidationAction.Warn
                    ? DocumentWriteErrorSeverity.Warning
                    : DocumentWriteErrorSeverity.Error);
            if (writeError.Severity == DocumentWriteErrorSeverity.Error)
                return new DocumentWriteResult(errors: [writeError]);
            warning = writeError;
        }

        PrepareMutationLocked(
            _schema,
            oldRow: null,
            newRow,
            documentKey);
        ApplyPlannedMutationLocked(_schema, new PendingDocumentMutation(-1, OldRow: null, newRow, documentKey));
        return new DocumentWriteResult(inserted: 1, errors: warning is null ? null : [warning]);
    }

    private static DocumentValidationResult ValidateDocumentForWrite(DocumentCollectionSchema schema, DocumentRow row)
        => DocumentValidatorExecutor.Validate(schema.Validator, row.Json);

    private static string? BuildPatchDescription(string beforeJson, string afterJson)
    {
        const int maxBytes = 8 * 1024;
        try
        {
            using var before = JsonDocument.Parse(beforeJson);
            using var after = JsonDocument.Parse(afterJson);
            if (before.RootElement.ValueKind != JsonValueKind.Object || after.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var names = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var property in before.RootElement.EnumerateObject()) names.Add(property.Name);
            foreach (var property in after.RootElement.EnumerateObject()) names.Add(property.Name);
            var changed = names.Where(name =>
            {
                bool hasBefore = before.RootElement.TryGetProperty(name, out var oldValue);
                bool hasAfter = after.RootElement.TryGetProperty(name, out var newValue);
                return hasBefore != hasAfter || !hasBefore
                    || !string.Equals(oldValue.GetRawText(), newValue.GetRawText(), StringComparison.Ordinal);
            }).Take(128).ToArray();
            if (changed.Length == 0) return null;

            var buffer = new System.Buffers.ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WritePropertyName("changedPaths");
                writer.WriteStartArray();
                foreach (string name in changed) writer.WriteStringValue("$." + name);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            return buffer.WrittenCount <= maxBytes ? Encoding.UTF8.GetString(buffer.WrittenSpan) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<DocumentWriteError> Combine(
        IReadOnlyList<DocumentWriteError> errors,
        IReadOnlyList<DocumentWriteError> warnings)
    {
        if (errors.Count == 0)
            return warnings;
        if (warnings.Count == 0)
            return errors;

        return errors.Concat(warnings).ToArray();
    }

    private IReadOnlyList<DocumentRow> ScanRowsLocked(int limit, int skip = 0)
    {
        int take = limit == int.MaxValue ? int.MaxValue : checked(skip + limit);
        var entries = _keyspace.ScanPrefix(new byte[] { (byte)'d' }, take);
        var rows = new List<DocumentRow>(entries.Count);
        foreach (var entry in entries.Skip(skip))
        {
            string id = DocumentIndexCodec.DecodeIdFromDocumentKey(entry.Key);
            rows.Add(new DocumentRow(id, Encoding.UTF8.GetString(entry.Value.Span), entry.Version));
        }

        return rows;
    }

    private IReadOnlyList<DocumentRow> ScanRowsAfterLocked(string afterId, int limit)
    {
        byte[] afterKey = DocumentIndexCodec.EncodeDocumentKey(afterId);
        var entries = _keyspace.ScanPrefixAfter(new byte[] { (byte)'d' }, afterKey, limit);
        var rows = new List<DocumentRow>(entries.Count);
        foreach (var entry in entries)
        {
            string id = DocumentIndexCodec.DecodeIdFromDocumentKey(entry.Key);
            rows.Add(new DocumentRow(id, Encoding.UTF8.GetString(entry.Value.Span), entry.Version));
        }

        return rows;
    }

    private sealed record PendingDocumentMutation(
        int Index,
        DocumentRow? OldRow,
        DocumentRow? NewRow,
        byte[] DocumentKey,
        string Cause = DocumentChangeCauses.User,
        string? RequestId = null,
        int? OperationIndex = null,
        string? PatchJson = null);

    private sealed record IndexEntry(DocumentPathIndex Index, byte[] Key, byte[] Value);

    private enum DocumentWriteBatchMode
    {
        Insert,
        Replace,
    }
}
