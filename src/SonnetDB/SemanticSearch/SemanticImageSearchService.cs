using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SonnetDB.Configuration;
using SonnetDB.Contracts;
using SonnetDB.Documents;
using SonnetDB.Engine;
using SonnetDB.Exceptions;
using SonnetDB.Json;
using SonnetDB.ObjectStorage;
using SonnetDB.Query;
using SonnetDB.Vector.Compute;

namespace SonnetDB.SemanticSearch;

/// <summary>
/// 编排图片对象存储、元数据文档、embedding 和 ANN 查询。
/// </summary>
internal sealed class SemanticImageSearchService : IDisposable
{
    private const string ObjectBucket = "sonnetdb-semantic-images";
    private const string VectorIndexName = "embedding";
    private const string SourceBucketIndexName = "semantic_source_bucket";
    private const string MetadataIndexName = "semantic_metadata";
    private const string TagsIndexName = "semantic_tags";
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _databaseGates = new(StringComparer.Ordinal);
    private readonly SemanticSearchOptions _options;
    private readonly SemanticSearchQueryOptions _queryOptions;
    private readonly IMultimodalEmbeddingProvider _provider;
    private readonly SemanticEmbeddingService _embeddings;
    private readonly USearchSemanticIndexRegistry _usearch;
    private readonly ILogger<SemanticImageSearchService> _logger;

    /// <summary>实际 provider 的向量兼容标识，包含本地图片预处理版本。</summary>
    internal string EmbeddingProfile => _provider.Info.Profile;

    public SemanticImageSearchService(
        IOptions<ServerOptions> options,
        IMultimodalEmbeddingProvider provider,
        USearchSemanticIndexRegistry usearch,
        ILogger<SemanticImageSearchService> logger,
        SemanticEmbeddingService? embeddings = null)
    {
        _options = options.Value.SemanticSearch;
        _queryOptions = _options.Query.BoundedCopy();
        _provider = provider;
        _embeddings = embeddings ?? new SemanticEmbeddingService(provider,
            new MultimodalObjectEmbeddingProvider(provider), options);
        _usearch = usearch;
        _logger = logger;
    }

    public SemanticSearchStatusResponse GetStatus()
    {
        string configuredBackend = NormalizeBackend(_options.Backend);
        string effectiveBackend = ShouldUseUSearch() ? "usearch" : "managed";
        string? reason = _provider.Info.Reason;
        bool ready = _options.Enabled && _provider.Info.Ready;

        if (effectiveBackend == "usearch")
        {
            string? usearchReason = _usearch.RuntimeFailure;
            if (!USearchSemanticIndexRegistry.IsSupportedPlatform)
                usearchReason ??= "USearch NuGet 未提供当前 OS/CPU 的原生资产。";
            if (usearchReason is not null)
            {
                if (_options.FallbackToManaged || configuredBackend == "auto")
                    effectiveBackend = "managed";
                else
                    ready = false;
                reason = JoinReasons(reason, usearchReason);
            }
        }

        if (!_options.Enabled)
        {
            ready = false;
            reason = JoinReasons(reason, "语义图片检索未启用。");
        }

        return new SemanticSearchStatusResponse(
            _options.Enabled,
            ready,
            _provider.Info.Name,
            _provider.Info.Profile,
            _provider.Info.Dimensions,
            configuredBackend,
            effectiveBackend,
            ["text-embedding", "image-embedding", "object-embedding", "text-to-image", "image-to-image"],
            reason)
        {
            ObjectContentTypes = _embeddings.ObjectProvider.ContentTypes,
            ObjectProvider = _embeddings.ObjectProvider.Info,
            DataEgressMode = _options.DataEgressPolicy.Mode,
            ProviderIsLocal = _provider.Info.IsLocal,
        };
    }

    public async Task<ImageIngestResponse> IngestAsync(
        string database,
        Tsdb tsdb,
        string id,
        ReadOnlyMemory<byte> image,
        string contentType,
        string? fileName,
        string? sourceUri,
        CancellationToken cancellationToken)
    {
        EnsureReady();
        ValidateId(id);
        ValidateContentType(contentType);
        if (image.IsEmpty || image.Length > _options.MaxImageBytes)
            throw new ArgumentOutOfRangeException(nameof(image), $"图片大小必须在 1 到 {_options.MaxImageBytes} 字节之间。");

        float[] embedding = await _embeddings.EmbedImageAsync(tsdb, image, cancellationToken).ConfigureAwait(false);
        ValidateEmbedding(embedding);
        string sha256 = Convert.ToHexString(SHA256.HashData(image.Span)).ToLowerInvariant();
        string profileKey = ProfileKey();
        // 只保存派生索引的部署以空键表示无托管正文，原图仍由业务存储提供。
        string objectKey = _options.StoreIngestedImageContent ? $"profiles/{profileKey}/{HashText(id)}/{sha256}" : string.Empty;
        var gate = _databaseGates.GetOrAdd(database, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var store = EnsureCollection(tsdb);
            SemanticImageDocument? previous = ReadDocument(store.Get(id));
            var objectStore = new SndbObjectStore(tsdb);
            SndbObjectInfo? storedObject = null;
            bool objectCreated = false;
            if (objectKey.Length != 0)
            {
                objectStore.CreateBucket(ObjectBucket, "semantic-image-source");
                storedObject = objectStore.HeadObject(ObjectBucket, objectKey);
                if (storedObject is null)
                {
                    using var content = new MemoryStream(image.ToArray(), writable: false);
                    storedObject = await objectStore.PutObjectAsync(
                        ObjectBucket,
                        objectKey,
                        content,
                        contentType,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    objectCreated = true;
                }
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            var document = new SemanticImageDocument(
                id,
                objectKey,
                NormalizeOptional(fileName),
                contentType,
                image.Length,
                sha256,
                NormalizeOptional(sourceUri),
                _provider.Info.Profile,
                _provider.Info.Dimensions,
                embedding,
                previous?.CreatedUtc ?? now,
                now,
                ObjectBucket,
                storedObject?.VersionId);

            try
            {
                store.Upsert(id, JsonSerializer.Serialize(document, ServerJsonContext.Default.SemanticImageDocument));
            }
            catch
            {
                if (objectCreated)
                    objectStore.DeleteObject(ObjectBucket, objectKey);
                throw;
            }

            try
            {
                UpdateUSearch(database, store, id, embedding);
            }
            catch
            {
                // 显式 usearch 且禁止回退时，原生写失败必须把权威文档恢复到请求前状态。
                if (previous is null)
                {
                    store.Delete(id);
                    CompensateUSearchRemove(database, store, id);
                }
                else
                {
                    store.Upsert(previous.Id, JsonSerializer.Serialize(previous, ServerJsonContext.Default.SemanticImageDocument));
                    CompensateUSearchUpsert(database, store, previous.Id, previous.Embedding);
                }
                if (objectCreated)
                    objectStore.DeleteObject(ObjectBucket, objectKey);
                throw;
            }
            if (previous is not null && OwnsImageContent(previous) && !string.Equals(previous.ObjectKey, objectKey, StringComparison.Ordinal))
            {
                try
                {
                    objectStore.DeleteObject(ObjectBucket, previous.ObjectKey);
                }
                catch (Exception ex) when (ex is IOException or SndbObjectStorageException)
                {
                    _logger.LogWarning(ex, "Failed to delete superseded semantic image object {ObjectKey}.", previous.ObjectKey);
                }
            }

            return new ImageIngestResponse(
                document.Id,
                document.FileName,
                document.ContentType,
                document.SizeBytes,
                document.Sha256,
                document.Profile,
                document.Dimensions,
                document.CreatedUtc,
                document.UpdatedUtc);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ImageSearchResponse> SearchTextAsync(
        string database,
        Tsdb tsdb,
        string text,
        int? topK,
        double? minScore,
        ImageSearchFilter? filter,
        bool explain,
        CancellationToken cancellationToken)
    {
        EnsureReady();
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ValidateMinScore(minScore);
        float[] query = await _embeddings.EmbedTextAsync(tsdb, text, cancellationToken).ConfigureAwait(false);
        ValidateEmbedding(query);
        return Search(
            database,
            tsdb,
            "text",
            query,
            NormalizeTopK(topK),
            minScore,
            filter,
            explain,
            excludedId: null,
            cancellationToken);
    }

    public async Task<ImageIngestResponse> IndexStoredObjectAsync(
        string database,
        Tsdb tsdb,
        string id,
        SndbObjectInfo source,
        ReadOnlyMemory<byte> image,
        string? thumbnailBucket,
        string? thumbnailKey,
        CancellationToken cancellationToken)
    {
        EnsureReady();
        ValidateId(id);
        ArgumentNullException.ThrowIfNull(source);
        ValidateContentType(source.ContentType);
        if (image.IsEmpty || image.Length > _options.MaxImageBytes)
            throw new ArgumentOutOfRangeException(nameof(image), $"图片大小必须在 1 到 {_options.MaxImageBytes} 字节之间。");

        float[] embedding = await _embeddings.EmbedStoredObjectAsync(tsdb, source, image, cancellationToken).ConfigureAwait(false);
        ValidateEmbedding(embedding);
        var gate = _databaseGates.GetOrAdd(database, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var store = EnsureCollection(tsdb);
            SemanticImageDocument? previous = ReadDocument(store.Get(id));
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var document = new SemanticImageDocument(
                id,
                source.Key,
                Path.GetFileName(source.Key),
                source.ContentType,
                source.SizeBytes,
                source.Sha256,
                $"s3://{source.Bucket}/{source.Key}",
                _provider.Info.Profile,
                _provider.Info.Dimensions,
                embedding,
                previous?.CreatedUtc ?? now,
                now,
                source.Bucket,
                source.VersionId,
                thumbnailBucket,
                thumbnailKey,
                CopyMap(source.Metadata),
                CopyMap(source.Tags));

            store.Upsert(id, JsonSerializer.Serialize(document, ServerJsonContext.Default.SemanticImageDocument));
            try
            {
                UpdateUSearch(database, store, id, embedding);
            }
            catch
            {
                if (previous is null)
                {
                    store.Delete(id);
                    CompensateUSearchRemove(database, store, id);
                }
                else
                {
                    store.Upsert(previous.Id, JsonSerializer.Serialize(previous, ServerJsonContext.Default.SemanticImageDocument));
                    CompensateUSearchUpsert(database, store, previous.Id, previous.Embedding);
                }
                throw;
            }

            if (previous?.ThumbnailKey is not null
                && !string.Equals(previous.ThumbnailKey, thumbnailKey, StringComparison.Ordinal))
            {
                try
                {
                    var objectStore = new SndbObjectStore(tsdb);
                    if (previous.ThumbnailBucket is not null
                        && objectStore.GetBucket(previous.ThumbnailBucket) is not null
                        && objectStore.HeadObject(previous.ThumbnailBucket, previous.ThumbnailKey) is not null)
                    {
                        objectStore.DeleteObject(previous.ThumbnailBucket, previous.ThumbnailKey);
                    }
                }
                catch (Exception ex) when (ex is IOException or SndbObjectStorageException)
                {
                    _logger.LogWarning(ex, "Failed to delete superseded semantic thumbnail {ThumbnailKey}.", previous.ThumbnailKey);
                }
            }

            return new ImageIngestResponse(
                document.Id,
                document.FileName,
                document.ContentType,
                document.SizeBytes,
                document.Sha256,
                document.Profile,
                document.Dimensions,
                document.CreatedUtc,
                document.UpdatedUtc);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ImageSearchResponse> SearchImageAsync(
        string database,
        Tsdb tsdb,
        ReadOnlyMemory<byte> image,
        int? topK,
        double? minScore,
        ImageSearchFilter? filter,
        bool explain,
        CancellationToken cancellationToken)
    {
        EnsureReady();
        ValidateMinScore(minScore);
        if (image.IsEmpty || image.Length > _options.MaxImageBytes)
            throw new ArgumentOutOfRangeException(nameof(image), $"图片大小必须在 1 到 {_options.MaxImageBytes} 字节之间。");
        float[] query = await _embeddings.EmbedImageAsync(tsdb, image, cancellationToken).ConfigureAwait(false);
        ValidateEmbedding(query);
        return Search(
            database,
            tsdb,
            "image",
            query,
            NormalizeTopK(topK),
            minScore,
            filter,
            explain,
            excludedId: null,
            cancellationToken);
    }

    public ValueTask<ImageSearchResponse?> SearchSimilarAsync(
        string database,
        Tsdb tsdb,
        string id,
        int? topK,
        double? minScore,
        ImageSearchFilter? filter,
        bool explain,
        CancellationToken cancellationToken)
    {
        EnsureReady();
        ValidateId(id);
        ValidateMinScore(minScore);
        var schema = tsdb.Documents.Catalog.TryGet(CollectionName());
        if (schema is null)
            return ValueTask.FromResult<ImageSearchResponse?>(null);

        var document = ReadDocument(tsdb.Documents.Open(schema.Name).Get(id));
        if (document is null
            || !string.Equals(document.Profile, _provider.Info.Profile, StringComparison.Ordinal))
        {
            return ValueTask.FromResult<ImageSearchResponse?>(null);
        }

        ValidateEmbedding(document.Embedding);
        return ValueTask.FromResult<ImageSearchResponse?>(Search(
            database,
            tsdb,
            "image",
            document.Embedding,
            NormalizeTopK(topK),
            minScore,
            filter,
            explain,
            document.Id,
            cancellationToken));
    }

    public ImageInfoResponse? GetInfo(string database, DocumentCollectionManager manager, string id)
    {
        _ = database;
        ValidateId(id);
        var schema = manager.Catalog.TryGet(CollectionName());
        if (schema is null)
            return null;
        var document = ReadDocument(manager.Open(schema.Name).Get(id));
        return document is null ? null : ToInfo(database, document);
    }

    public SndbObjectReadResult? OpenContent(Tsdb tsdb, string id)
    {
        ValidateId(id);
        var schema = tsdb.Documents.Catalog.TryGet(CollectionName());
        if (schema is null)
            return null;
        var document = ReadDocument(tsdb.Documents.Open(schema.Name).Get(id));
        return document is null || document.ObjectKey.Length == 0
            ? null
            : new SndbObjectStore(tsdb).OpenRead(
                document.ObjectBucket ?? ObjectBucket,
                document.ObjectKey,
                range: null,
                versionId: document.ObjectVersionId);
    }

    public SndbObjectReadResult? OpenThumbnail(Tsdb tsdb, string id)
    {
        ValidateId(id);
        var schema = tsdb.Documents.Catalog.TryGet(CollectionName());
        if (schema is null)
            return null;
        var document = ReadDocument(tsdb.Documents.Open(schema.Name).Get(id));
        if (document?.ThumbnailBucket is null || document.ThumbnailKey is null)
            return null;
        return new SndbObjectStore(tsdb).OpenRead(document.ThumbnailBucket, document.ThumbnailKey);
    }

    public async Task<bool> DeleteAsync(string database, Tsdb tsdb, string id, CancellationToken cancellationToken)
        => await DeleteCoreAsync(
            database,
            tsdb,
            id,
            expectedSource: null,
            cancellationToken).ConfigureAwait(false);

    public async Task<bool> DeleteStoredObjectVersionAsync(
        string database,
        Tsdb tsdb,
        string id,
        string bucket,
        string key,
        string versionId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(versionId);
        return await DeleteCoreAsync(
            database,
            tsdb,
            id,
            new StoredObjectIdentity(bucket, key, versionId),
            cancellationToken).ConfigureAwait(false);
    }

    public bool IsStoredObjectIndexed(Tsdb tsdb, string id, SndbObjectInfo source)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(source);
        return IsStoredObjectVersionIndexed(
            tsdb,
            id,
            source.Bucket,
            source.Key,
            source.VersionId);
    }

    public bool IsStoredObjectVersionIndexed(
        Tsdb tsdb,
        string id,
        string bucket,
        string key,
        string versionId)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ValidateId(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(versionId);
        var schema = tsdb.Documents.Catalog.TryGet(CollectionName());
        if (schema is null)
            return false;
        var document = ReadDocument(tsdb.Documents.Open(schema.Name).Get(id));
        return document is not null
            && MatchesSource(document, new StoredObjectIdentity(
                bucket,
                key,
                versionId));
    }

    private async Task<bool> DeleteCoreAsync(
        string database,
        Tsdb tsdb,
        string id,
        StoredObjectIdentity? expectedSource,
        CancellationToken cancellationToken)
    {
        ValidateId(id);
        var gate = _databaseGates.GetOrAdd(database, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var schema = tsdb.Documents.Catalog.TryGet(CollectionName());
            if (schema is null)
                return false;
            var store = tsdb.Documents.Open(schema.Name);
            var document = ReadDocument(store.Get(id));
            if (document is null
                || expectedSource is not null && !MatchesSource(document, expectedSource.Value)
                || !store.Delete(id))
                return false;

            try
            {
                RemoveFromUSearch(database, store, id);
                if (OwnsImageContent(document))
                {
                    new SndbObjectStore(tsdb).DeleteObject(ObjectBucket, document.ObjectKey);
                }
                return true;
            }
            catch
            {
                // legal hold、retention 或显式 USearch 失败时恢复目录记录，避免半删除。
                store.Upsert(id, JsonSerializer.Serialize(document, ServerJsonContext.Default.SemanticImageDocument));
                CompensateUSearchUpsert(database, store, id, document.Embedding);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>仅清理本服务实际存储的正文，外部桶和只含向量的文档不做对象删除。</summary>
    private static bool OwnsImageContent(SemanticImageDocument document)
        => document.ObjectKey.Length != 0
            && (document.ObjectBucket is null || string.Equals(document.ObjectBucket, ObjectBucket, StringComparison.Ordinal));

    public void Dispose()
    {
        foreach (var gate in _databaseGates.Values)
            gate.Dispose();
        _databaseGates.Clear();
    }

    private ImageSearchResponse Search(
        string database,
        Tsdb tsdb,
        string queryKind,
        float[] query,
        int topK,
        double? minScore,
        ImageSearchFilter? filter,
        bool explain,
        string? excludedId,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_queryOptions.TimeoutMilliseconds);
        try
        {
            ImageSearchResponse result = SearchWithinBudget(database, tsdb, queryKind, query, topK, minScore, filter, explain,
                excludedId, new QueryBudget(_queryOptions.MaxScannedCandidates), timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new SemanticSearchBudgetExceededException("语义检索超过查询时间预算。");
        }
    }

    private ImageSearchResponse SearchWithinBudget(
        string database,
        Tsdb tsdb,
        string queryKind,
        float[] query,
        int topK,
        double? minScore,
        ImageSearchFilter? filter,
        bool explain,
        string? excludedId,
        QueryBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var store = EnsureCollection(tsdb);
        var vectorIndex = store.Schema.TryGetVectorIndex(VectorIndexName)
            ?? throw new InvalidOperationException("语义图片集合缺少向量索引。");

        if (HasFilter(filter))
        {
            return SearchFiltered(
                database,
                store,
                vectorIndex,
                queryKind,
                query,
                topK,
                minScore,
                filter!,
                explain,
                excludedId,
                budget,
                cancellationToken);
        }

        string backend = "managed";
        IReadOnlyList<(string Id, double Distance)> candidates;
        int candidateCount = Math.Min(Math.Max(topK * 4, topK), _options.MaxTopK * 4);
        if (ShouldUseUSearch())
        {
            if (_usearch.TrySearch(
                    database,
                    store,
                    _provider.Info.Dimensions,
                    query,
                    candidateCount,
                    out candidates,
                    out string? error,
                    cancellationToken,
                    budget.VisitCandidate))
            {
                backend = "usearch";
            }
            else if (_options.FallbackToManaged || NormalizeBackend(_options.Backend) == "auto")
            {
                // 日志参数仍需编码换行；结构化模板本身不保证纯文本日志只有一行。
                _logger.LogDebug("USearch unavailable for database {Database}: {Reason}",
                    database.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal),
                    error?.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal));
                candidates = store.SearchVector(vectorIndex, query, candidateCount);
            }
            else
            {
                throw new InvalidOperationException(error ?? "USearch 后端不可用。");
            }
        }
        else
        {
            candidates = store.SearchVector(vectorIndex, query, candidateCount);
        }

        var hits = new List<ImageSearchHit>(topK);
        cancellationToken.ThrowIfCancellationRequested();
        int filteredCandidateCount = 0;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var document = ReadDocument(store.Get(candidate.Id));
            if (document is null
                || !string.Equals(document.Profile, _provider.Info.Profile, StringComparison.Ordinal)
                || string.Equals(document.Id, excludedId, StringComparison.Ordinal))
            {
                continue;
            }

            filteredCandidateCount++;
            double score = Math.Clamp(1d - candidate.Distance, -1d, 1d);
            if (minScore is not null && score < minScore.Value)
                continue;
            if (hits.Count < topK)
                hits.Add(ToHit(database, document, score, candidate.Distance));
            if (!explain && hits.Count == topK)
                break;
        }

        return new ImageSearchResponse(queryKind, _provider.Info.Profile, backend, hits)
        {
            SearchMode = explain ? "ann" : null,
            CandidateCount = explain ? candidates.Count : null,
            FilteredCandidateCount = explain ? filteredCandidateCount : null,
        };
    }

    private ImageSearchResponse SearchFiltered(
        string database,
        DocumentCollectionStore store,
        DocumentVectorIndex vectorIndex,
        string queryKind,
        float[] query,
        int topK,
        double? minScore,
        ImageSearchFilter filter,
        bool explain,
        string? excludedId,
        QueryBudget budget,
        CancellationToken cancellationToken)
    {
        FilteredCandidateSelection? selection = TryResolveIndexedCandidates(
            store,
            filter,
            excludedId,
            budget,
            cancellationToken);
        if (selection is null)
        {
            return SearchFilteredExact(
                database,
                store,
                queryKind,
                query,
                topK,
                minScore,
                filter,
                explain,
                excludedId,
                budget,
                cancellationToken,
                candidateIds: null,
                candidateCount: null,
                searchMode: "exact-filtered-fallback") with
            {
                FallbackReason = explain ? "过滤条件没有可用的候选索引。" : null,
            };
        }

        if (selection.AllowedIds is null)
        {
            return SearchFilteredExact(
                database,
                store,
                queryKind,
                query,
                topK,
                minScore,
                filter,
                explain,
                excludedId,
                budget,
                cancellationToken,
                candidateIds: null,
                selection.CandidateCount,
                "exact-filtered-fallback",
                selection.Driver) with
            {
                FallbackReason = explain ? "过滤 ID 数量超过精确补偿物化预算，改用分页精确扫描。" : null,
            };
        }

        IReadOnlySet<string> allowedIds = selection.AllowedIds;
        string backend = "managed";
        IReadOnlyList<(string Id, double Distance)> candidates = [];
        bool requiresExactFallback = false;
        bool exactCompensated = false;
        bool usedUSearch = false;
        string? fallbackReason = null;
        if (ShouldUseUSearch())
        {
            usedUSearch = _usearch.TrySearchFiltered(
                database, store, _provider.Info.Dimensions, query, topK, allowedIds,
                _queryOptions.AnnCandidateLimit, cancellationToken, out candidates,
                out requiresExactFallback, out string? error, budget.VisitCandidate);
            if (usedUSearch)
                backend = "usearch";
            else if (!_options.FallbackToManaged && NormalizeBackend(_options.Backend) == "usearch")
                throw new InvalidOperationException(error ?? "USearch 后端不可用。");
            else
                fallbackReason = error;
        }
        if (!usedUSearch)
        {
            var filtered = store.SearchVectorFiltered(
                vectorIndex, query, topK, allowedIds,
                _queryOptions.AnnCandidateLimit, _queryOptions.ExactCompensationLimit);
            candidates = filtered.Hits;
            requiresExactFallback = filtered.RequiresExactFallback;
            exactCompensated = filtered.ExactCompensated;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (requiresExactFallback)
        {
            return SearchFilteredExact(
                database,
                store,
                queryKind,
                query,
                topK,
                minScore,
                filter,
                explain,
                excludedId,
                budget,
                cancellationToken,
                allowedIds,
                selection.CandidateCount,
                usedUSearch ? "prefiltered-ann-exact-compensation" : "exact-filtered-fallback",
                indexedDriver: null) with
            {
                FallbackReason = explain ? "ANN 候选预算不足、结果不足或派生索引缺少允许的 ID。" : null,
            };
        }

        var hits = new List<ImageSearchHit>(topK);
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SemanticImageDocument? document = ReadDocument(store.Get(candidate.Id));
            if (document is null
                || !string.Equals(document.Profile, _provider.Info.Profile, StringComparison.Ordinal)
                || string.Equals(document.Id, excludedId, StringComparison.Ordinal)
                || !MatchesFilter(document, filter))
            {
                continue;
            }

            double score = Math.Clamp(1d - candidate.Distance, -1d, 1d);
            if (minScore is not null && score < minScore.Value)
                continue;
            hits.Add(ToHit(database, document, score, candidate.Distance));
        }

        return new ImageSearchResponse(queryKind, _provider.Info.Profile, backend, hits)
        {
            SearchMode = explain
                ? exactCompensated
                    ? "prefiltered-ann-exact-compensation"
                    : "prefiltered-ann"
                : null,
            CandidateCount = explain ? selection.CandidateCount : null,
            FilteredCandidateCount = explain ? selection.AllowedIds.Count : null,
            FallbackReason = explain ? fallbackReason : null,
        };
    }

    private ImageSearchResponse SearchFilteredExact(
        string database,
        DocumentCollectionStore store,
        string queryKind,
        float[] query,
        int topK,
        double? minScore,
        ImageSearchFilter filter,
        bool explain,
        string? excludedId,
        QueryBudget budget,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? candidateIds,
        int? candidateCount,
        string searchMode,
        IndexedFilterDriver? indexedDriver = null)
    {
        var matches = new PriorityQueue<(SemanticImageDocument Document, double Distance), double>(topK);
        int scannedCandidateCount = 0;
        int filteredCandidateCount = 0;
        foreach (var row in EnumerateExactCandidateRows(
                     store,
                     candidateIds,
                     indexedDriver,
                     budget,
                     cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            scannedCandidateCount++;
            var document = ReadDocument(row);
            if (document is null
                || !string.Equals(document.Profile, _provider.Info.Profile, StringComparison.Ordinal)
                || string.Equals(document.Id, excludedId, StringComparison.Ordinal)
                || document.Embedding.Length != query.Length
                || !MatchesFilter(document, filter))
            {
                continue;
            }

            filteredCandidateCount++;
            double distance = Distance.Cosine(query, document.Embedding);
            double score = Math.Clamp(1d - distance, -1d, 1d);
            if (minScore is not null && score < minScore.Value)
                continue;

            double priority = -distance;
            if (matches.Count < topK)
            {
                matches.Enqueue((document, distance), priority);
            }
            else if (matches.TryPeek(out _, out double worstPriority) && priority > worstPriority)
            {
                _ = matches.Dequeue();
                matches.Enqueue((document, distance), priority);
            }
        }

        var orderedMatches = new List<(SemanticImageDocument Document, double Distance)>(matches.Count);
        while (matches.TryDequeue(out var match, out _))
            orderedMatches.Add(match);
        orderedMatches.Sort(static (left, right) =>
        {
            int distanceComparison = left.Distance.CompareTo(right.Distance);
            return distanceComparison != 0
                ? distanceComparison
                : string.CompareOrdinal(left.Document.Id, right.Document.Id);
        });

        int hitCount = orderedMatches.Count;
        var hits = new List<ImageSearchHit>(hitCount);
        for (int i = 0; i < hitCount; i++)
        {
            var match = orderedMatches[i];
            hits.Add(ToHit(
                database,
                match.Document,
                Math.Clamp(1d - match.Distance, -1d, 1d),
                match.Distance));
        }

        return new ImageSearchResponse(queryKind, _provider.Info.Profile, "exact-filtered", hits)
        {
            SearchMode = explain ? searchMode : null,
            CandidateCount = explain ? candidateCount ?? scannedCandidateCount : null,
            FilteredCandidateCount = explain ? filteredCandidateCount : null,
        };
    }

    private FilteredCandidateSelection? TryResolveIndexedCandidates(
        DocumentCollectionStore store,
        ImageSearchFilter filter,
        string? excludedId,
        QueryBudget budget,
        CancellationToken cancellationToken)
    {
        DocumentFilter? indexedFilter = BuildIndexedFilter(filter);
        if (indexedFilter is null)
            return null;
        IndexedFilterDriver? driver = TrySelectIndexedFilterDriver(store, filter);
        if (driver is null)
            return null;

        var allowedIds = new HashSet<string>(StringComparer.Ordinal);
        bool exceededCompensationLimit = false;
        int candidateCount = 0;
        foreach (DocumentRow row in EnumerateIndexedDriverRows(store, driver, budget, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!DocumentQueryPlanner.MatchesValidated(indexedFilter, row))
                continue;

            candidateCount++;
            SemanticImageFilterCandidate? candidate = JsonSerializer.Deserialize(
                row.Json,
                ServerJsonContext.Default.SemanticImageFilterCandidate);
            if (candidate is null
                || !string.Equals(candidate.Profile, _provider.Info.Profile, StringComparison.Ordinal)
                || string.Equals(row.Id, excludedId, StringComparison.Ordinal)
                || !MatchesFilter(candidate, filter))
            {
                continue;
            }

            if (exceededCompensationLimit)
                continue;
            allowedIds.Add(row.Id);
            if (allowedIds.Count > _queryOptions.ExactCompensationLimit)
            {
                allowedIds.Clear();
                exceededCompensationLimit = true;
            }
        }

        return new FilteredCandidateSelection(
            candidateCount,
            exceededCompensationLimit ? null : allowedIds,
            driver);
    }

    private static IndexedFilterDriver? TrySelectIndexedFilterDriver(
        DocumentCollectionStore store,
        ImageSearchFilter filter)
    {
        var drivers = new List<IndexedFilterDriver>();
        if (!string.IsNullOrWhiteSpace(filter.SourceBucket)
            && store.Schema.TryGetIndex(SourceBucketIndexName) is { } sourceBucketIndex)
        {
            string value = filter.SourceBucket.Trim();
            drivers.Add(new IndexedFilterDriver(
                sourceBucketIndex,
                Path: null,
                value,
                store.CountByIndex(sourceBucketIndex, [value])));
        }

        AddMapDrivers(store, drivers, MetadataIndexName, "$.metadata", filter.Metadata);
        AddMapDrivers(store, drivers, TagsIndexName, "$.tags", filter.Tags);
        return drivers
            .OrderBy(static driver => driver.CandidateCount)
            .ThenBy(static driver => driver.Index.Name, StringComparer.Ordinal)
            .ThenBy(static driver => driver.Path, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static void AddMapDrivers(
        DocumentCollectionStore store,
        List<IndexedFilterDriver> drivers,
        string indexName,
        string rootPath,
        IReadOnlyDictionary<string, string>? values)
    {
        if (values is null || store.Schema.TryGetIndex(indexName) is not { } index)
            return;

        foreach (var pair in values.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrEmpty(pair.Key))
                continue;
            string path = BuildMapFilterPath(rootPath, pair.Key);
            drivers.Add(new IndexedFilterDriver(
                index,
                path,
                pair.Value,
                store.CountByWildcardIndex(index, path, pair.Value)));
        }
    }

    private IEnumerable<DocumentRow> EnumerateExactCandidateRows(
        DocumentCollectionStore store,
        IReadOnlySet<string>? candidateIds,
        IndexedFilterDriver? indexedDriver,
        QueryBudget budget,
        CancellationToken cancellationToken)
    {
        if (candidateIds is not null)
        {
            foreach (string id in candidateIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.VisitCandidate();
                if (store.Get(id) is { } row)
                    yield return row;
            }
            yield break;
        }

        if (indexedDriver is not null)
        {
            foreach (DocumentRow row in EnumerateIndexedDriverRows(store, indexedDriver, budget, cancellationToken))
                yield return row;
            yield break;
        }

        string? afterId = null;
        for (int pageNumber = 0; pageNumber <= _queryOptions.MaxScannedCandidates; pageNumber++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<DocumentRow> page = store.ScanAfter(afterId, _queryOptions.CandidatePageSize);
            if (page.Count == 0)
                yield break;
            foreach (DocumentRow row in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.VisitCandidate();
                yield return row;
            }

            afterId = page[^1].Id;
            if (page.Count < _queryOptions.CandidatePageSize)
                yield break;
        }
        throw new SemanticSearchBudgetExceededException("语义检索超过候选扫描分页预算。");
    }

    private IEnumerable<DocumentRow> EnumerateIndexedDriverRows(
        DocumentCollectionStore store,
        IndexedFilterDriver driver,
        QueryBudget budget,
        CancellationToken cancellationToken)
    {
        string? afterId = null;
        for (int pageNumber = 0; pageNumber <= _queryOptions.MaxScannedCandidates; pageNumber++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<DocumentRow> page = driver.Path is null
                ? store.GetByIndexAfter(
                    driver.Index,
                    driver.Value,
                    afterId,
                    _queryOptions.CandidatePageSize)
                : store.GetByWildcardIndexAfter(
                    driver.Index,
                    driver.Path,
                    driver.Value,
                    afterId,
                    _queryOptions.CandidatePageSize);
            if (page.Count == 0)
                yield break;
            foreach (DocumentRow row in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.VisitCandidate();
                yield return row;
            }

            afterId = page[^1].Id;
            if (page.Count < _queryOptions.CandidatePageSize)
                yield break;
        }
        throw new SemanticSearchBudgetExceededException("语义检索超过候选索引分页预算。");
    }

    private static DocumentFilter? BuildIndexedFilter(ImageSearchFilter filter)
    {
        var filters = new List<DocumentFilter>();
        if (!string.IsNullOrWhiteSpace(filter.SourceBucket))
        {
            filters.Add(new DocumentFieldFilter(
                DocumentFieldRef.JsonPath("$.objectBucket"),
                DocumentFilterOperator.Equal,
                filter.SourceBucket.Trim()));
        }

        AddMapFilters(filters, "$.metadata", filter.Metadata);
        AddMapFilters(filters, "$.tags", filter.Tags);
        return filters.Count switch
        {
            0 => null,
            1 => filters[0],
            _ => new DocumentAndFilter(filters),
        };
    }

    private static void AddMapFilters(
        List<DocumentFilter> filters,
        string rootPath,
        IReadOnlyDictionary<string, string>? values)
    {
        if (values is null)
            return;

        foreach (var pair in values)
        {
            if (string.IsNullOrEmpty(pair.Key))
                continue;
            string path = BuildMapFilterPath(rootPath, pair.Key);
            filters.Add(new DocumentFieldFilter(
                DocumentFieldRef.JsonPath(path),
                DocumentFilterOperator.Equal,
                pair.Value));
        }
    }

    private static string BuildMapFilterPath(string rootPath, string key)
    {
        string escapedKey = key.Replace("'", "''", StringComparison.Ordinal);
        return JsonPath.Parse($"{rootPath}['{escapedKey}']").Text;
    }

    private DocumentCollectionStore EnsureCollection(Tsdb tsdb)
    {
        string collectionName = CollectionName();
        var schema = tsdb.Documents.Catalog.TryGet(collectionName);
        if (schema is null)
        {
            try
            {
                tsdb.Documents.Create(DocumentCollectionSchema.Create(
                    collectionName,
                    indexes: FilterIndexDefinitions(),
                    vectorIndexes:
                    [
                        new DocumentVectorIndexDefinition(
                            VectorIndexName,
                            "$.embedding",
                            _provider.Info.Dimensions,
                            KnnMetric.Cosine),
                    ]));
            }
            catch (InvalidOperationException) when (tsdb.Documents.Catalog.TryGet(collectionName) is not null)
            {
                // 并发首写时另一请求已完成创建，继续打开既有集合。
            }
            schema = tsdb.Documents.Catalog.TryGet(collectionName);
        }

        if (schema is null)
            throw new InvalidOperationException("无法创建语义图片集合。");
        EnsureFilterIndexes(tsdb.Documents, collectionName);
        schema = tsdb.Documents.Catalog.TryGet(collectionName)
            ?? throw new InvalidOperationException("无法读取语义图片集合。");
        var index = schema.TryGetVectorIndex(VectorIndexName)
            ?? throw new InvalidOperationException("既有语义图片集合缺少 embedding 向量索引。");
        if (index.Dimensions != _provider.Info.Dimensions)
        {
            throw new InvalidOperationException(
                $"语义图片集合维度为 {index.Dimensions}，provider 输出维度为 {_provider.Info.Dimensions}。");
        }
        return tsdb.Documents.Open(collectionName);
    }

    private static IReadOnlyList<DocumentPathIndexDefinition> FilterIndexDefinitions()
        =>
        [
            new DocumentPathIndexDefinition(SourceBucketIndexName, "$.objectBucket", IsSparse: true),
            new DocumentPathIndexDefinition(
                MetadataIndexName,
                "$.metadata",
                IsSparse: true,
                Kind: DocumentIndexKind.Wildcard),
            new DocumentPathIndexDefinition(
                TagsIndexName,
                "$.tags",
                IsSparse: true,
                Kind: DocumentIndexKind.Wildcard),
        ];

    private static void EnsureFilterIndexes(DocumentCollectionManager manager, string collectionName)
        => manager.EnsureIndexes(collectionName, FilterIndexDefinitions());

    private void UpdateUSearch(string database, DocumentCollectionStore store, string id, float[] embedding)
    {
        if (!ShouldUseUSearch())
            return;
        if (!_usearch.TryUpsert(database, store, _provider.Info.Dimensions, id, embedding, out string? error)
            && !_options.FallbackToManaged
            && NormalizeBackend(_options.Backend) != "auto")
        {
            throw new InvalidOperationException(error ?? "USearch 后端不可用。");
        }
    }

    private void RemoveFromUSearch(string database, DocumentCollectionStore store, string id)
    {
        if (!ShouldUseUSearch())
            return;
        if (!_usearch.TryRemove(database, store, _provider.Info.Dimensions, id, out string? error)
            && !_options.FallbackToManaged
            && NormalizeBackend(_options.Backend) != "auto")
        {
            throw new InvalidOperationException(error ?? "USearch 后端不可用。");
        }
    }

    private void CompensateUSearchUpsert(
        string database,
        DocumentCollectionStore store,
        string id,
        float[] embedding)
    {
        if (ShouldUseUSearch())
            _ = _usearch.TryUpsert(database, store, _provider.Info.Dimensions, id, embedding, out _);
    }

    private void CompensateUSearchRemove(string database, DocumentCollectionStore store, string id)
    {
        if (ShouldUseUSearch())
            _ = _usearch.TryRemove(database, store, _provider.Info.Dimensions, id, out _);
    }

    private void EnsureReady()
    {
        var status = GetStatus();
        if (!status.Ready)
            throw new InvalidOperationException(status.Reason ?? "语义图片检索未就绪。");
    }

    private void ValidateEmbedding(float[] embedding)
    {
        if (embedding.Length != _provider.Info.Dimensions)
        {
            throw new InvalidDataException(
                $"Provider 返回 {embedding.Length} 维向量，profile 声明 {_provider.Info.Dimensions} 维。");
        }
    }

    private int NormalizeTopK(int? topK)
    {
        int value = topK ?? _options.DefaultTopK;
        if (value <= 0 || value > _options.MaxTopK)
            throw new ArgumentOutOfRangeException(nameof(topK), $"topK 必须在 1 到 {_options.MaxTopK} 之间。");
        return value;
    }

    private static void ValidateMinScore(double? minScore)
    {
        if (minScore is < -1d or > 1d || double.IsNaN(minScore ?? 0d))
            throw new ArgumentOutOfRangeException(nameof(minScore), "minScore 必须在 -1 到 1 之间。");
    }

    private static void ValidateId(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (id.Length > 256)
            throw new ArgumentOutOfRangeException(nameof(id), "图片 id 不能超过 256 个字符。");
        if (id.IndexOfAny(['/', '\\']) >= 0)
            throw new ArgumentException("图片 id 不能包含路径分隔符。", nameof(id));
    }

    private static void ValidateContentType(string contentType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        if (!SemanticImageCodec.IsSupportedContentType(contentType))
            throw new ArgumentException("Content-Type 必须是受支持的 PNG、JPEG、WebP、GIF、BMP、ICO 或 TIFF 图片媒体类型。", nameof(contentType));
    }

    private static string NormalizeBackend(string? backend)
        => backend?.Trim().ToLowerInvariant() switch
        {
            "usearch" => "usearch",
            "managed" => "managed",
            _ => "auto",
        };

    private bool ShouldUseUSearch()
    {
        string backend = NormalizeBackend(_options.Backend);
        return backend == "usearch"
            || backend == "auto" && USearchSemanticIndexRegistry.IsSupportedPlatform;
    }

    private string CollectionName() => "__semantic_images_" + ProfileKey();

    private string ProfileKey() => HashText(_provider.Info.Profile)[..16];

    private static string HashText(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static SemanticImageDocument? ReadDocument(DocumentRow? row)
        => row is null
            ? null
            : JsonSerializer.Deserialize(row.Json, ServerJsonContext.Default.SemanticImageDocument);

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string JoinReasons(string? left, string right)
        => string.IsNullOrWhiteSpace(left) ? right : left + " " + right;

    private static Dictionary<string, string>? CopyMap(IReadOnlyDictionary<string, string> values)
    {
        if (values.Count == 0)
            return null;

        var result = new Dictionary<string, string>(values.Count, StringComparer.Ordinal);
        foreach (var pair in values)
            result[pair.Key] = pair.Value;
        return result;
    }

    private static bool HasFilter(ImageSearchFilter? filter)
        => filter is not null
            && (!string.IsNullOrWhiteSpace(filter.SourceBucket)
                || !string.IsNullOrWhiteSpace(filter.SourceKeyPrefix)
                || !string.IsNullOrWhiteSpace(filter.ContentType)
                || filter.Metadata is { Count: > 0 }
                || filter.Tags is { Count: > 0 });

    private static bool MatchesFilter(SemanticImageDocument document, ImageSearchFilter filter)
        => MatchesFilter(
            document.ObjectBucket,
            document.ObjectKey,
            document.ContentType,
            document.Metadata,
            document.Tags,
            filter);

    private static bool MatchesFilter(SemanticImageFilterCandidate candidate, ImageSearchFilter filter)
        => MatchesFilter(
            candidate.ObjectBucket,
            candidate.ObjectKey,
            candidate.ContentType,
            candidate.Metadata,
            candidate.Tags,
            filter);

    private static bool MatchesFilter(
        string? objectBucket,
        string? objectKey,
        string? contentType,
        IReadOnlyDictionary<string, string>? metadata,
        IReadOnlyDictionary<string, string>? tags,
        ImageSearchFilter filter)
    {
        string? sourceBucket = ExternalSourceBucket(objectBucket);
        if (!string.IsNullOrWhiteSpace(filter.SourceBucket)
            && !string.Equals(sourceBucket, filter.SourceBucket.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filter.SourceKeyPrefix)
            && (sourceBucket is null
                || objectKey is null
                || !objectKey.StartsWith(filter.SourceKeyPrefix.Trim(), StringComparison.Ordinal)))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filter.ContentType)
            && !string.Equals(contentType, filter.ContentType.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return MatchesMap(metadata, filter.Metadata)
            && MatchesMap(tags, filter.Tags);
    }

    private static bool MatchesMap(
        IReadOnlyDictionary<string, string>? actual,
        IReadOnlyDictionary<string, string>? expected)
    {
        if (expected is null || expected.Count == 0)
            return true;
        if (actual is null || actual.Count < expected.Count)
            return false;

        foreach (var pair in expected)
        {
            if (!actual.TryGetValue(pair.Key, out string? value)
                || !string.Equals(value, pair.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string ContentUrl(string database, string id)
        => $"/v1/db/{Uri.EscapeDataString(database)}/images/{Uri.EscapeDataString(id)}/content";

    private static ImageSearchHit ToHit(
        string database,
        SemanticImageDocument document,
        double score,
        double distance)
        => new(
            document.Id,
            score,
            distance,
            document.FileName,
            document.ContentType,
            document.SizeBytes,
            document.Sha256,
            document.SourceUri,
            ContentUrl(database, document.Id),
            document.UpdatedUtc)
        {
            SourceBucket = ExternalSourceBucket(document),
            SourceKey = ExternalSourceBucket(document) is null ? null : document.ObjectKey,
            SourceVersionId = document.ObjectVersionId,
            ThumbnailUrl = ThumbnailUrl(database, document),
            Metadata = document.Metadata,
            Tags = document.Tags,
        };

    private static ImageInfoResponse ToInfo(string database, SemanticImageDocument document)
        => new(
            document.Id,
            document.FileName,
            document.ContentType,
            document.SizeBytes,
            document.Sha256,
            document.SourceUri,
            document.Profile,
            document.Dimensions,
            ContentUrl(database, document.Id),
            document.CreatedUtc,
            document.UpdatedUtc)
        {
            SourceBucket = ExternalSourceBucket(document),
            SourceKey = ExternalSourceBucket(document) is null ? null : document.ObjectKey,
            SourceVersionId = document.ObjectVersionId,
            ThumbnailUrl = ThumbnailUrl(database, document),
            Metadata = document.Metadata,
            Tags = document.Tags,
        };

    private static string? ExternalSourceBucket(SemanticImageDocument document)
        => ExternalSourceBucket(document.ObjectBucket);

    private static string? ExternalSourceBucket(string? objectBucket)
        => string.Equals(objectBucket, ObjectBucket, StringComparison.Ordinal)
            ? null
            : objectBucket;

    private static string? ThumbnailUrl(string database, SemanticImageDocument document)
        => document.ThumbnailKey is null
            ? null
            : $"/v1/db/{Uri.EscapeDataString(database)}/images/{Uri.EscapeDataString(document.Id)}/thumbnail";

    private static bool MatchesSource(
        SemanticImageDocument document,
        StoredObjectIdentity source)
        => string.Equals(document.ObjectBucket, source.Bucket, StringComparison.Ordinal)
            && string.Equals(document.ObjectKey, source.Key, StringComparison.Ordinal)
            && string.Equals(document.ObjectVersionId, source.VersionId, StringComparison.Ordinal);

    private readonly record struct StoredObjectIdentity(string Bucket, string Key, string VersionId);

    private sealed record FilteredCandidateSelection(
        int CandidateCount,
        IReadOnlySet<string>? AllowedIds,
        IndexedFilterDriver Driver);

    private sealed class QueryBudget(int limit)
    {
        private int _visited;

        internal void VisitCandidate()
        {
            if (++_visited > limit)
                throw new SemanticSearchBudgetExceededException($"语义检索超过候选扫描预算（{limit} 行）。");
        }
    }

    private sealed record IndexedFilterDriver(
        DocumentPathIndex Index,
        string? Path,
        object? Value,
        int CandidateCount);
}
