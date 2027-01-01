using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using SonnetDB.Configuration;
using SonnetDB.Contracts;
using SonnetDB.Engine;
using SonnetDB.Generations;
using SonnetDB.Hosting;
using SonnetDB.ObjectStorage;
using SonnetDB.SemanticContent;
using SonnetDB.SemanticSearch;

namespace SonnetDB.Copilot;

internal sealed record RagKnowledgeSearchResult(
    string Database,
    string Stream,
    string GenerationId,
    long GenerationRevision,
    string ProfileId,
    IReadOnlyList<DocsSearchResult> Hits);

internal sealed record RagKnowledgeChunkResult(
    string Database,
    string Stream,
    string GenerationId,
    long GenerationRevision,
    string ProfileId,
    string ContentId,
    string DocumentId,
    string ChunkId,
    string ContentHash,
    IReadOnlyDictionary<string, string> Metadata,
    string Text,
    string? Source,
    string? Section,
    int Ordinal,
    long? StartOffset,
    long? EndOffset,
    SemanticContentSourceLocation? SourceLocation);

internal sealed record RagKnowledgeDocumentChunk(
    string DocumentId,
    string ChunkId,
    string Text,
    string? Section,
    int Ordinal,
    long? StartOffset,
    long? EndOffset,
    SemanticContentSourceLocation? SourceLocation);

internal sealed record RagKnowledgeDocumentResult(
    string Database,
    string Stream,
    string GenerationId,
    long GenerationRevision,
    string ProfileId,
    string ContentId,
    string ContentHash,
    string? Source,
    string MimeType,
    long SizeBytes,
    IReadOnlyDictionary<string, string> Metadata,
    IReadOnlyList<RagKnowledgeDocumentChunk> Chunks);

/// <summary>显式启用的 RAG 知识库；旧 measurement 保持可回滚，失败不暴露 staging。</summary>
internal sealed class CopilotRagKnowledgeStore(
    TsdbRegistry registry, DocsSourceScanner scanner, IEmbeddingProvider provider, IOptions<ServerOptions> options)
{
    private const string SourceBucket = "copilot-rag-sources";
    private readonly CopilotDocsOptions _docs = options.Value.Copilot.Docs;
    private readonly CopilotEmbeddingOptions _embedding = options.Value.Copilot.Embedding;

    internal EmbeddingProfile GetManagedProfile() => ValidateProfile();

    internal ValueTask<float[]> EmbedManagedAsync(Tsdb database, EmbeddingProfile profile, string text, CancellationToken token)
        => EmbedAsync(database, profile, text, token);

    internal bool Enabled => _docs.StorageMode switch
    {
        "legacy" => false,
        "rag" => true,
        _ => throw new InvalidOperationException("Copilot Docs.StorageMode 必须为 legacy 或 rag。"),
    };

    internal string DefaultStream => _docs.RagStream;

    internal async Task<RagKnowledgeSearchResult> SearchKnowledgeAsync(
        string databaseName,
        Tsdb database,
        string stream,
        string query,
        int k,
        long? generationRevision,
        IReadOnlySet<string>? allowedDocumentIds,
        IReadOnlyDictionary<string, string>? metadataFilter,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        if (query.Length > 8192 || k is < 1 or > 50)
            throw new ArgumentOutOfRangeException(nameof(k));
        if (generationRevision is <= 0)
            throw new ArgumentOutOfRangeException(nameof(generationRevision));

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(1));
        CancellationToken token = deadline.Token;
        EmbeddingProfile profile = ValidateProfile();
        float[] vector = await EmbedAsync(database, profile, query, token).ConfigureAwait(false);
        int candidateLimit = Math.Max(k, 32);
        var search = new RagGenerationSearch(database, stream, profile);
        RagGenerationSearchResult result = await search.SearchWithGenerationAsync(
            query,
            vector,
            new SemanticSearchFusionOptions
            {
                TopK = k,
                MaxCandidatesPerSource = candidateLimit,
                MaxTotalCandidates = checked(candidateLimit * 2),
                MaxRerankCandidates = candidateLimit,
                MaxDuration = TimeSpan.FromMinutes(1),
            },
            allowedDocumentIds: allowedDocumentIds,
            cancellationToken: token,
            generationRevision: generationRevision,
            metadataFilter: metadataFilter).ConfigureAwait(false);

        long observedAt = result.Generation.PublishedAtUtc.ToUnixTimeMilliseconds();
        var hits = result.Hits.Select(hit => new DocsSearchResult(
            hit.Source ?? string.Empty,
            hit.Section ?? string.Empty,
            hit.Section ?? string.Empty,
            hit.Text,
            hit.Score,
            observedAt)
        {
            DocumentId = hit.Id,
            ChunkId = hit.ChunkId,
            ContentId = hit.ContentId,
            Metadata = hit.Metadata,
            ProfileId = profile.Id,
            GenerationId = result.Generation.GenerationId,
            GenerationRevision = result.Generation.Revision,
            SourceLocation = hit.SourceLocation,
        }).ToArray();

        return new RagKnowledgeSearchResult(
            databaseName,
            stream,
            result.Generation.GenerationId,
            result.Generation.Revision,
            profile.Id,
            hits);
    }

    internal async Task<RagKnowledgeChunkResult?> GetKnowledgeChunkAsync(
        string databaseName,
        Tsdb database,
        string stream,
        string contentId,
        string chunkId,
        long? generationRevision,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? allowedDocumentIds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(chunkId);
        if (contentId.Length > 4096 || chunkId.Length > 4096)
            throw new ArgumentOutOfRangeException(nameof(contentId));
        if (generationRevision is <= 0)
            throw new ArgumentOutOfRangeException(nameof(generationRevision));
        ValidateAllowedDocumentIds(allowedDocumentIds);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(1));
        CancellationToken token = deadline.Token;
        EmbeddingProfile profile = ValidateProfile();
        using DatabaseGenerationQueryLease lease = generationRevision is { } revision
            ? database.Generations.Acquire(stream, revision)
            : database.Generations.AcquireActive(stream);
        using JsonDocument checkpoint = ReadCheckpoint(database, lease, token);
        var publishedProfile = checkpoint.RootElement.GetProperty("profile")
            .Deserialize(RagIngestionWriterJsonContext.Default.EmbeddingProfile);
        if (publishedProfile is null || JsonSerializer.Serialize(
                publishedProfile,
                RagIngestionWriterJsonContext.Default.EmbeddingProfile)
            != JsonSerializer.Serialize(profile, RagIngestionWriterJsonContext.Default.EmbeddingProfile))
            throw new InvalidOperationException("查询 profile 与已发布 profile 不完全一致。");

        string collectionName = lease.GetRequiredResource(
            RagIngestionWriter.ChunksResourceRole,
            DatabaseGenerationResourceKind.DocumentCollection).Name;
        var collection = database.Documents.Open(collectionName);
        string documentId = RagIngestionWriter.GetChunkDocumentId(contentId, chunkId);
        if (allowedDocumentIds is not null && !allowedDocumentIds.Contains(documentId))
            return null;
        var row = collection.Get(documentId);
        if (row is null)
            return null;
        RagIngestionChunkDocument document = JsonSerializer.Deserialize(
            row.Json,
            RagIngestionWriterJsonContext.Default.RagIngestionChunkDocument)
            ?? throw new InvalidDataException("RAG 分块文档无效。");
        if (document.ContentId != contentId || document.ChunkId != chunkId || document.ProfileId != profile.Id)
            throw new InvalidDataException("RAG 分块身份或 profile 不一致。");

        RagIngestionSnapshot snapshot = checkpoint.RootElement.GetProperty("snapshot")
            .Deserialize(SemanticContentJsonContext.Default.RagIngestionSnapshot)
            ?? throw new InvalidDataException("RAG generation 快照无效。");
        SemanticContentManifest manifest = snapshot.Manifests.SingleOrDefault(item => item.Id == contentId)
            ?? throw new InvalidDataException("RAG 分块所属内容清单缺失。");
        SemanticContentChunk chunk = manifest.Chunks.SingleOrDefault(item => item.Id == chunkId)
            ?? throw new InvalidDataException("RAG 分块在内容清单中缺失。");
        if (!string.Equals(document.Text, chunk.Text, StringComparison.Ordinal))
            throw new InvalidDataException("RAG 分块正文与已发布 generation 快照不一致。");

        return new RagKnowledgeChunkResult(
            databaseName,
            stream,
            lease.Generation.GenerationId,
            lease.Generation.Revision,
            profile.Id,
            contentId,
            documentId,
            chunkId,
            manifest.ContentHash,
            document.Metadata,
            document.Text,
            document.Source,
            document.Section,
            document.Ordinal,
            chunk.StartOffset,
            chunk.EndOffset,
            document.SourceLocation);
    }

    internal async Task<RagKnowledgeDocumentResult?> GetKnowledgeDocumentAsync(
        string databaseName,
        Tsdb database,
        string stream,
        string contentId,
        long? generationRevision,
        int maxChunks,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? allowedDocumentIds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentId);
        if (contentId.Length > 4096)
            throw new ArgumentOutOfRangeException(nameof(contentId));
        if (generationRevision is <= 0)
            throw new ArgumentOutOfRangeException(nameof(generationRevision));
        if (maxChunks is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(maxChunks));
        ValidateAllowedDocumentIds(allowedDocumentIds);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(1));
        CancellationToken token = deadline.Token;
        EmbeddingProfile profile = ValidateProfile();
        using DatabaseGenerationQueryLease lease = generationRevision is { } revision
            ? database.Generations.Acquire(stream, revision)
            : database.Generations.AcquireActive(stream);
        using JsonDocument checkpoint = ReadCheckpoint(database, lease, token);
        var publishedProfile = checkpoint.RootElement.GetProperty("profile")
            .Deserialize(RagIngestionWriterJsonContext.Default.EmbeddingProfile);
        if (publishedProfile is null || JsonSerializer.Serialize(
                publishedProfile,
                RagIngestionWriterJsonContext.Default.EmbeddingProfile)
            != JsonSerializer.Serialize(profile, RagIngestionWriterJsonContext.Default.EmbeddingProfile))
            throw new InvalidOperationException("查询 profile 与已发布 profile 不完全一致。");

        RagIngestionSnapshot snapshot = checkpoint.RootElement.GetProperty("snapshot")
            .Deserialize(SemanticContentJsonContext.Default.RagIngestionSnapshot)
            ?? throw new InvalidDataException("RAG generation 快照无效。");
        SemanticContentManifest? manifest = snapshot.Manifests.SingleOrDefault(item => item.Id == contentId);
        if (manifest is null)
            return null;
        if (manifest.Chunks.Count > maxChunks)
            throw new InvalidOperationException("知识文档分块数超过回读预算。");

        string collectionName = lease.GetRequiredResource(
            RagIngestionWriter.ChunksResourceRole,
            DatabaseGenerationResourceKind.DocumentCollection).Name;
        var collection = database.Documents.Open(collectionName);
        var chunks = new List<RagKnowledgeDocumentChunk>(manifest.Chunks.Count);
        foreach (SemanticContentChunk chunk in manifest.Chunks)
        {
            token.ThrowIfCancellationRequested();
            string documentId = RagIngestionWriter.GetChunkDocumentId(contentId, chunk.Id);
            if (allowedDocumentIds is not null && !allowedDocumentIds.Contains(documentId))
                return null;
            var row = collection.Get(documentId)
                ?? throw new InvalidDataException("RAG 文档包含缺失的 chunk 文档。");
            RagIngestionChunkDocument document = JsonSerializer.Deserialize(
                row.Json,
                RagIngestionWriterJsonContext.Default.RagIngestionChunkDocument)
                ?? throw new InvalidDataException("RAG chunk 文档无效。");
            if (document.ContentId != contentId || document.ChunkId != chunk.Id || document.ProfileId != profile.Id)
                throw new InvalidDataException("RAG 文档 chunk 身份或 profile 不一致。");
            if (!string.Equals(document.Text, chunk.Text, StringComparison.Ordinal))
                throw new InvalidDataException("RAG 文档 chunk 正文与已发布 generation 快照不一致。");
            chunks.Add(new(
                documentId,
                document.ChunkId,
                document.Text,
                document.Section,
                document.Ordinal,
                chunk.StartOffset,
                chunk.EndOffset,
                document.SourceLocation));
        }

        return new RagKnowledgeDocumentResult(
            databaseName,
            stream,
            lease.Generation.GenerationId,
            lease.Generation.Revision,
            profile.Id,
            manifest.Id,
            manifest.ContentHash,
            manifest.Source,
            manifest.MimeType,
            manifest.SizeBytes,
            manifest.Metadata,
            chunks);
    }

    internal async Task<DocsIngestStats> IngestAsync(IReadOnlyList<string> roots, bool dryRun, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        CancellationToken token = deadline.Token;
        EmbeddingProfile profile = ValidateProfile();
        if (roots.Count is < 1 or > 32 || roots.Any(static root => !Path.IsPathFullyQualified(root) || !Directory.Exists(root)
            || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0))
            throw new InvalidOperationException("RAG 摄取需要 1 至 32 个存在的绝对文档根目录；根目录缺失时不会发布删除。");
        var files = scanner.Scan(roots, token);
        var sources = new List<(SemanticContentManifest Manifest, byte[] Bytes)>();
        long totalBytes = 0;
        int totalChunks = 0;
        foreach (DocsSourceFile file in files)
        {
            token.ThrowIfCancellationRequested();
            await using var input = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            totalBytes += input.Length;
            if (totalBytes > 4 * 1024 * 1024) throw new InvalidOperationException("RAG 文档快照超过 4 MiB 预算。");
            byte[] bytes = new byte[checked((int)input.Length)];
            await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            if (input.ReadByte() != -1) throw new IOException("文档在摄取期间发生变化。");
            string text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
            var chunked = RagTextChunker.Chunk(file.Source, text, new RagTextChunkingOptions
            {
                MaxCharacters = _docs.ChunkSize,
                OverlapCharacters = _docs.ChunkOverlap,
            }, token);
            totalChunks += chunked.Chunks.Count;
            if (totalChunks > 100_000) throw new InvalidOperationException("RAG 文档超过 100000 个分块。");
            string hash = Convert.ToHexString(SHA256.HashData(bytes));
            var manifest = new SemanticContentManifest(file.Source,
                new(SourceBucket, hash, eTag: hash), hash, "text/plain", SemanticContentModality.Document,
                bytes.Length, file.Source, profile.Id)
            {
                Chunks = chunked.Chunks.Select(chunk => chunk with { Section = file.Title }).ToArray(),
            };
            sources.Add((manifest, bytes));
        }
        // 在打开数据库和写原始对象前校验完整快照预算。
        _ = RagIngestionPlanner.CreatePlan(null, new(sources.Select(static source => source.Manifest).ToArray()),
            cancellationToken: token);
        if (dryRun) return new(files.Count, files.Count, 0, 0, totalChunks, true);

        Tsdb database = Database;
        var writer = new RagIngestionWriter(database, _docs.RagStream, profile,
            new RagIngestionWriterOptions { MaxDuration = TimeSpan.FromMinutes(2) });
        // 如果前次失败，先完成冻结任务，再处理本次完整快照；不丢弃原任务。
        await writer.ResumeAsync((chunk, ct) => EmbedAsync(database, profile, chunk.Text, ct), token).ConfigureAwait(false);
        var objects = new SndbObjectStore(database);
        objects.CreateBucket(SourceBucket, "Copilot RAG 原始内容快照");
        var manifests = new List<SemanticContentManifest>(sources.Count);
        foreach (var source in sources)
        {
            token.ThrowIfCancellationRequested();
            string key = source.Manifest.ContentHash;
            SndbObjectInfo? stored = objects.HeadObject(SourceBucket, key);
            if (stored is null)
            {
                using var input = new MemoryStream(source.Bytes, writable: false);
                stored = await objects.PutObjectAsync(SourceBucket, key, input, "text/plain", cancellationToken: token).ConfigureAwait(false);
            }
            manifests.Add(source.Manifest with { ObjectRef = new(SourceBucket, key, stored.VersionId, stored.ETag) });
        }
        RagIngestionWriteResult result = await writer.WriteAsync(new(manifests),
            (chunk, ct) => EmbedAsync(database, profile, chunk.Text, ct), token).ConfigureAwait(false);
        return new(files.Count, result.AddedContents + result.UpdatedContents,
            files.Count - result.AddedContents - result.UpdatedContents, result.DeletedContents, result.EmbeddedChunks, false);
    }

    internal async Task<IReadOnlyList<DocsSearchResult>> SearchAsync(string query, int k, CancellationToken cancellationToken)
    {
        if (query.Length > 16_384 || k is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(k));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(1));
        CancellationToken token = deadline.Token;
        EmbeddingProfile profile = ValidateProfile();
        Tsdb database = Database;
        using DatabaseGenerationQueryLease lease = database.Generations.AcquireActive(_docs.RagStream);
        using JsonDocument checkpoint = ReadCheckpoint(database, lease, token);
        var publishedProfile = checkpoint.RootElement.GetProperty("profile").Deserialize(CopilotRagJsonContext.Default.EmbeddingProfile);
        if (publishedProfile is null || JsonSerializer.Serialize(profile, CopilotRagJsonContext.Default.EmbeddingProfile)
            != JsonSerializer.Serialize(publishedProfile, CopilotRagJsonContext.Default.EmbeddingProfile))
            throw new InvalidOperationException("当前 RAG generation 与查询 provider profile 不匹配；请先完成新 stream 摄取。");
        float[] vector = await EmbedAsync(database, profile, query, token).ConfigureAwait(false);
        var collection = database.Documents.Open(lease.GetRequiredResource(RagIngestionWriter.ChunksResourceRole,
            DatabaseGenerationResourceKind.DocumentCollection).Name);
        var hits = collection.SearchVector(collection.Schema.TryGetVectorIndex(RagIngestionWriter.VectorIndexName)!, vector, k);
        var results = new List<DocsSearchResult>(hits.Count);
        foreach (var hit in hits)
        {
            token.ThrowIfCancellationRequested();
            var row = collection.Get(hit.Id) ?? throw new InvalidDataException("RAG generation 分块缺失。");
            RagIngestionChunkDocument chunk = JsonSerializer.Deserialize(
                row.Json,
                RagIngestionWriterJsonContext.Default.RagIngestionChunkDocument)
                ?? throw new InvalidDataException("RAG generation 分块正文无效。");
            results.Add(new(
                chunk.Source ?? string.Empty,
                chunk.Section ?? string.Empty,
                chunk.Section ?? string.Empty,
                chunk.Text,
                hit.Distance,
                lease.Generation.PublishedAtUtc.ToUnixTimeMilliseconds())
            {
                ChunkId = chunk.ChunkId,
                ContentId = chunk.ContentId,
                ProfileId = chunk.ProfileId,
                GenerationId = lease.Generation.GenerationId,
                GenerationRevision = lease.Generation.Revision,
                SourceLocation = chunk.SourceLocation,
            });
        }
        CopilotDiagnostics.RecordKnowledgeRecall(results.Count > 0);
        return results;
    }

    internal DocsIngestor.DocsIndexState GetIndexState(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Tsdb database = Database;
        try
        {
            using var lease = database.Generations.AcquireActive(_docs.RagStream);
            using JsonDocument checkpoint = ReadCheckpoint(database, lease, token);
            JsonElement manifests = checkpoint.RootElement.GetProperty("snapshot").GetProperty("manifests");
            if (manifests.GetArrayLength() > 10_000) throw new InvalidDataException("RAG 快照超过清单预算。");
            int chunks = 0;
            foreach (JsonElement manifest in manifests.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                chunks = checked(chunks + manifest.GetProperty("chunks").GetArrayLength());
                if (chunks > 100_000) throw new InvalidDataException("RAG 快照超过分块预算。");
            }
            return new(manifests.GetArrayLength(), chunks, lease.Generation.PublishedAtUtc.ToString("O"));
        }
        catch (DatabaseGenerationException exception) when (exception.Code == DatabaseGenerationErrorCodes.NoActiveGeneration)
        {
            return new(0, 0, null);
        }
    }

    private static void ValidateAllowedDocumentIds(IReadOnlySet<string>? allowedDocumentIds)
    {
        if (allowedDocumentIds is null)
            return;
        if (allowedDocumentIds.Count > 10_000)
            throw new ArgumentOutOfRangeException(nameof(allowedDocumentIds), "allowedDocumentIds 不能超过 10000 项。");
        foreach (string documentId in allowedDocumentIds)
        {
            if (string.IsNullOrWhiteSpace(documentId) || documentId.Length > 4096)
                throw new ArgumentException("allowedDocumentIds 必须包含非空且不超过 4096 个字符的 ID。", nameof(allowedDocumentIds));
        }
    }

    private Tsdb Database { get { registry.TryCreate(DocsIngestor.CopilotDatabaseName, out var database); return database; } }

    private static JsonDocument ReadCheckpoint(Tsdb database, DatabaseGenerationQueryLease lease, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string name = lease.GetRequiredResource(RagIngestionWriter.SnapshotResourceRole, DatabaseGenerationResourceKind.KvKeyspace).Name;
        byte[]? bytes = database.Keyspaces.Open(name).Get("snapshot");
        if (bytes is null || bytes.Length > 8 * 1024 * 1024) throw new InvalidDataException("RAG generation 快照缺失或超过预算。");
        return JsonDocument.Parse(bytes);
    }

    private EmbeddingProfile ValidateProfile()
    {
        var configured = _docs.RagProfile ?? throw new InvalidOperationException("RAG 模式必须配置 Docs.RagProfile。");
        if (configured.SupportedModalities is null || configured.DataEgressPolicy is null)
            throw new InvalidOperationException("RAG profile 必须提供模态和外发策略。");
        var profile = configured.ToProfile();
        if (profile.SupportedModalities is null || profile.DataEgressPolicy is null
            || SemanticContentValidator.ValidateProfile(profile).Count != 0 || !profile.Supports(SemanticContentModality.Document)
            || !profile.Supports(SemanticContentModality.Text) || profile.Dimensions > 32_768
            || string.IsNullOrWhiteSpace(_docs.RagStream)
            || !string.Equals(profile.Provider, _embedding.Provider, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("RAG profile、模态或 stream 无效，或与 Copilot embedding provider 不匹配。");
        if (_embedding.Provider == "builtin")
        {
            if (profile.Model != "builtin-hash" || profile.Revision != "1" || profile.Dimensions != 384)
                throw new InvalidOperationException("builtin 仅可使用 builtin-hash revision 1 / 384 维合同，不能标记为真实语义模型。");
        }
        else if (profile.Model != _embedding.Model || _embedding.Provider is not ("openai" or "local"))
            throw new InvalidOperationException("RAG profile 模型与配置的 provider 模型不匹配。");
        if (_embedding.Provider == "local"
            && (_embedding.ModelProfile is not { } local || local.ModelId != profile.Model || local.Revision != profile.Revision
                || local.Dimensions != profile.Dimensions
                || local.Normalize != (profile.Normalization == EmbeddingNormalization.L2)))
            throw new InvalidOperationException("本地 ONNX 的显式模型身份、版本、维度与归一化必须与 RAG profile 一致。");
        if (_embedding.Provider == "openai"
            && (profile.DataEgressPolicy.Mode == SemanticDataEgressMode.LocalOnly
                || !Uri.TryCreate(_embedding.Endpoint, UriKind.Absolute, out var endpoint)
                || endpoint.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(endpoint.UserInfo)
                || !string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment)
                || !endpoint.AbsolutePath.EndsWith("/", StringComparison.Ordinal)
                || profile.DataEgressPolicy.Target != endpoint.AbsoluteUri))
            throw new InvalidOperationException("RAG 外发策略必须显式匹配 HTTPS embedding 基地址。");
        return profile with { SupportedModalities = profile.SupportedModalities.ToArray() };
    }

    private async ValueTask<float[]> EmbedAsync(Tsdb database, EmbeddingProfile profile, string text, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        var audit = profile.DataEgressPolicy.AuditRequired ? new SemanticEmbeddingAuditStore(database) : null;
        var entry = new SemanticEmbeddingAuditEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, "background", profile.Provider,
            profile.Id, "text", Encoding.UTF8.GetByteCount(text), null, profile.DataEgressPolicy.Mode,
            _embedding.Provider != "openai", "started", 0, null);
        audit?.Write(entry, token);
        try
        {
            float[] vector = provider is OpenAICompatibleEmbeddingProvider online
                ? await online.EmbedGovernedAsync(text, token).ConfigureAwait(false)
                : await provider.EmbedAsync(text, token).ConfigureAwait(false);
            if (provider is LocalOnnxEmbeddingProvider { IsFallback: true } or BuiltinHashEmbeddingProvider { IsFallback: true })
                throw new InvalidOperationException("RAG 不允许把 hash fallback 写入配置的语义模型空间。");
            if (vector.Length != profile.Dimensions || vector.Any(static value => !float.IsFinite(value))
                || profile.Normalization == EmbeddingNormalization.L2
                    && Math.Abs(vector.Sum(static value => (double)value * value) - 1) > 0.001)
                throw new InvalidOperationException("RAG provider 输出与 profile 不匹配。");
            audit?.Write(entry with { Status = "succeeded", DurationMilliseconds = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds }, token);
            return vector;
        }
        catch
        {
            using var auditDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            audit?.Write(entry with { Status = token.IsCancellationRequested ? "cancelled" : "failed", ErrorCode = "rag_embedding_failed" }, auditDeadline.Token);
            throw;
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(EmbeddingProfile))]
internal sealed partial class CopilotRagJsonContext : JsonSerializerContext;
