using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using SonnetDB.Auth;
using SonnetDB.Contracts;
using SonnetDB.Copilot;
using SonnetDB.DocumentParsing;
using SonnetDB.Engine;
using SonnetDB.Exceptions;
using SonnetDB.Generations;
using SonnetDB.ObjectStorage;
using SonnetDB.SemanticContent;

namespace SonnetDB.SemanticSearch;

internal sealed class RagManagementService(CopilotRagKnowledgeStore configuredProvider, IHttpContextAccessor httpContext,
    ILogger<RagManagementService> logger)
{
    private readonly RagDocumentParseCache _parseCache = new(logger);

    internal RagManagementProfiles Profiles()
    {
        EmbeddingProfile profile = configuredProvider.GetManagedProfile();
        return new([new(profile.Id, profile.Provider, profile.Model, profile.Revision, profile.Dimensions,
            profile.Normalization.ToString(), profile.Metric.ToString())]);
    }

    internal async Task<RagManagementStatus> StatusAsync(Tsdb database, string stream, CancellationToken token)
    {
        ValidateStream(stream);
        var status = await new RagIngestionManager(database, stream).GetStatusAsync(token).ConfigureAwait(false);
        return new(stream, status.Active?.Revision ?? 0, status.Active?.Profile.Id,
            status.Active?.ManifestCount ?? 0, status.Active?.ChunkCount ?? 0,
            status.Pending is not { } pending ? null : new(pending.GenerationId, pending.Profile.Id,
                pending.ExpectedRevision, pending.ManifestCount, pending.ChunkCount));
    }

    internal async Task<RagManagementResult> ExecuteAsync(Tsdb database, string operation,
        RagManagementRequest request, CancellationToken cancellationToken)
    {
        ValidateStream(request.Stream);
        if (request.ExpectedRevision is null or < 0) throw new ArgumentException("必须提供非负 expectedRevision。");
        if (request.MaxGenerations is < 1 or > 100) throw new ArgumentException("maxGenerations 必须为 1 至 100。");
        if (operation is "resume" or "discard" && !Guid.TryParseExact(request.PendingGenerationId, "N", out _))
            throw new ArgumentException("resume/discard 必须提供有效 pendingGenerationId。");
        if (operation == "ingest" && request.Sources is not { Count: > 0 and <= 32 })
            throw new ArgumentException("ingest 必须提供 1 至 32 个对象源引用。");
        if (operation == "cleanup" && request.RetiredBeforeUtc is null)
            throw new ArgumentException("cleanup 必须显式提供 retiredBeforeUtc。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(120));
        CancellationToken token = deadline.Token;
        var audit = new RagManagementAuditStore(database);
        HttpContext? context = httpContext.HttpContext;
        string principal = context is null ? "background" : BearerAuthMiddleware.GetUser(context)?.UserName
            ?? "role:" + (BearerAuthMiddleware.GetRole(context) ?? "unknown");
        var entry = new RagManagementAuditEntry(Guid.NewGuid(), DateTimeOffset.UtcNow,
            principal.Length <= 256 ? principal : principal[..256], operation,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Stream))), "started",
            request.ExpectedRevision.Value, null, null);
        IReadOnlyList<RagManagementAuditSource> auditSources = Array.Empty<RagManagementAuditSource>();
        audit.Write(entry, token);
        try
        {
            token.ThrowIfCancellationRequested();
            var manager = new RagIngestionManager(database, request.Stream,
                new RagIngestionWriterOptions { MaxDuration = TimeSpan.FromSeconds(120), ReuseMovedText = true });
            RagManagementResult result;
            if (operation is "rebuild" or "resume")
            {
                EmbeddingProfile profile = configuredProvider.GetManagedProfile();
                if (request.ProfileId != profile.Id) throw new RagManagementProfileException();
                RagIngestionWriteResult? written = operation == "rebuild"
                    ? await manager.RebuildAsync(profile, request.ExpectedRevision.Value, Embed, token).ConfigureAwait(false)
                    : await manager.ResumeAsync(request.PendingGenerationId!, request.ExpectedRevision.Value, profile, Embed, token).ConfigureAwait(false);
                result = new(operation, request.Stream, written is null ? "no_pending_task" : "completed",
                    written?.Generation.Revision ?? request.ExpectedRevision.Value, [], []);
                async ValueTask<float[]> Embed(SemanticContentChunk chunk, CancellationToken ct)
                {
                    try { return await configuredProvider.EmbedManagedAsync(database, profile, chunk.Text, ct).ConfigureAwait(false); }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    { throw new RagManagementEmbeddingException(exception); }
                }
            }
            else if (operation == "ingest")
            {
                (RagIngestionWriteResult written, IReadOnlyList<RagManagementAuditSource> sources) =
                    await IngestDocumentsAsync(database, request, token).ConfigureAwait(false);
                auditSources = sources;
                entry = entry with { Sources = auditSources };
                result = new(operation, request.Stream, "completed", written.Generation.Revision, [], [])
                {
                    Ingestion = new(sources.Count, written.AddedContents, written.UpdatedContents,
                        written.DeletedContents, written.EmbeddedChunks, written.ReusedChunks, sources),
                };
            }
            else if (operation == "discard")
            {
                bool removed = await manager.DiscardPendingAsync(request.PendingGenerationId!, request.ExpectedRevision.Value, token).ConfigureAwait(false);
                result = new(operation, request.Stream, removed ? "completed" : "no_pending_task", request.ExpectedRevision.Value, [], []);
            }
            else if (operation == "cleanup")
            {
                var cleaned = await manager.CleanupRetiredAsync(request.ExpectedRevision.Value, request.MaxGenerations,
                    request.RetiredBeforeUtc, token).ConfigureAwait(false);
                result = new(operation, request.Stream, "completed", request.ExpectedRevision.Value,
                    cleaned.RemovedRevisions, cleaned.DeferredRevisions.Concat(cleaned.RetentionDeferredRevisions).ToArray());
            }
            else throw new ArgumentException("不支持的 RAG 管理操作。");
            WriteTerminal("succeeded", result.Revision, null);
            return result;
        }
        catch (RagManagementAuditCompletionException) { throw; }
        catch (OperationCanceledException)
        {
            WriteTerminal("cancelled", null, cancellationToken.IsCancellationRequested ? "rag_cancelled" : "rag_timeout");
            if (!cancellationToken.IsCancellationRequested) throw new TimeoutException("RAG 管理操作超时。");
            throw;
        }
        catch (Exception exception)
        {
            WriteTerminal("failed", null, exception is DatabaseGenerationException generation ? generation.Code
                : exception is RagManagementProfileException ? "profile_mismatch" : "rag_operation_failed");
            throw;
        }
        void WriteTerminal(string status, long? revision, string? code)
        {
            using var auditDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { audit.Write(entry with { Status = status, Revision = revision, ErrorCode = code }, auditDeadline.Token); }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException or UnauthorizedAccessException)
            {
                // 已提交的 mutation 不能因完成审计失败而反写为 failed；持久 started 记录提示调用方核对状态。
                throw new RagManagementAuditCompletionException(exception);
            }
        }
    }

    private async Task<(RagIngestionWriteResult Result, IReadOnlyList<RagManagementAuditSource> Sources)> IngestDocumentsAsync(
        Tsdb database,
        RagManagementRequest request,
        CancellationToken token)
    {
        EmbeddingProfile profile = configuredProvider.GetManagedProfile();
        if (request.ProfileId != profile.Id)
            throw new RagManagementProfileException();
        var parseOptions = new RagDocumentParseOptions();
        var manifests = new List<SemanticContentManifest>(request.Sources!.Count);
        var sources = new List<RagManagementAuditSource>(request.Sources.Count);
        var writerOptions = new RagIngestionWriterOptions
        {
            ReuseMovedText = true,
            MaxDuration = TimeSpan.FromSeconds(120),
            MaxManifests = 32,
            MaxChunks = 100_000,
            MaxTextCharacters = 64 * 1024 * 1024,
        };
        RagDocumentParseCache.Batch? previous = null;
        var next = new RagDocumentParseCache.Batch();
        var store = new SndbObjectStore(database);
        long totalBytes = 0;
        foreach (RagDocumentSourceRequest requestSource in request.Sources)
        {
            token.ThrowIfCancellationRequested();
            bool hasUrl = !string.IsNullOrWhiteSpace(requestSource.Url);
            bool hasObject = !string.IsNullOrWhiteSpace(requestSource.Bucket)
                || !string.IsNullOrWhiteSpace(requestSource.Key);
            if (hasUrl == hasObject)
                throw new ArgumentException("文档源必须且只能提供 url 或 bucket/key。");

            byte[] bytes;
            string sourceName;
            string mimeType;
            string documentId;
            SemanticObjectReference objectReference;
            string hash;
            if (hasUrl)
            {
                if (requestSource.Preprocessing is not null)
                    throw new ArgumentException("网页源不支持所选预处理方式。");
                RagWebFetchResult fetched = await RagWebSource.ReadAsync(
                    requestSource.Url!, checked((int)parseOptions.MaxBytes), token).ConfigureAwait(false);
                bytes = fetched.Bytes;
                sourceName = fetched.Source;
                mimeType = fetched.MimeType;
                hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                documentId = string.IsNullOrWhiteSpace(requestSource.DocumentId)
                    ? fetched.DocumentId : requestSource.DocumentId;
                objectReference = new("web", fetched.Source, versionId: hash, eTag: hash);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(requestSource.Bucket)
                    || string.IsNullOrWhiteSpace(requestSource.Key))
                    throw new ArgumentException("文档源必须提供 bucket 和 key。");
                if (string.IsNullOrWhiteSpace(requestSource.VersionId)
                    && string.IsNullOrWhiteSpace(requestSource.ETag))
                    throw new ArgumentException("文档源必须固定到 versionId 或 ETag。");
                SndbObjectInfo info = store.HeadObject(requestSource.Bucket, requestSource.Key, requestSource.VersionId)
                    ?? throw new InvalidDataException("文档源对象不存在。");
                if (requestSource.VersionId is not null
                    && !string.Equals(requestSource.VersionId, info.VersionId, StringComparison.Ordinal))
                    throw new RagDocumentVersionException("对象版本已变化。");
                if (requestSource.ETag is not null
                    && !string.Equals(requestSource.ETag, info.ETag, StringComparison.Ordinal))
                    throw new RagDocumentVersionException("对象 ETag 已变化。");
                if (info.SizeBytes <= 0 || info.SizeBytes > parseOptions.MaxBytes || info.SizeBytes > int.MaxValue)
                    throw new InvalidDataException("文档源为空或超过 16 MiB 大小预算。");
                SndbObjectReadResult read = store.OpenRead(requestSource.Bucket, requestSource.Key,
                    range: null, versionId: info.VersionId)
                    ?? throw new InvalidDataException("文档源无法读取。");
                await using (read.Content.ConfigureAwait(false))
                {
                    if (read.Info.VersionId != info.VersionId || read.Info.ETag != info.ETag
                        || read.Length != info.SizeBytes)
                        throw new RagDocumentVersionException("对象读取版本与预检版本不一致。");
                    bytes = new byte[checked((int)info.SizeBytes)];
                    await read.Content.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                }
                sourceName = requestSource.Key;
                mimeType = requestSource.MimeType ?? info.ContentType;
                documentId = string.IsNullOrWhiteSpace(requestSource.DocumentId)
                    ? $"object:{requestSource.Bucket}/{requestSource.Key}" : requestSource.DocumentId;
                objectReference = new(requestSource.Bucket, requestSource.Key, info.VersionId, info.ETag);
                hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (!string.IsNullOrWhiteSpace(info.Sha256)
                    && !string.Equals(info.Sha256, hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("对象 SHA-256 与对象元数据不一致。");
            }

            totalBytes = checked(totalBytes + bytes.Length);
            if (totalBytes > 64L * 1024 * 1024)
                throw new InvalidOperationException("本次 RAG 文档总字节数超过 64 MiB 预算。");
            if (requestSource.ExpectedSha256 is { } expected && !string.Equals(expected, hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("文档 SHA-256 与期望摘要不一致。");
            // 使用实际读到的字节摘要构造键。对象身份、版本、文件名、MIME、预处理参数也参与相等比较。
            var source = new RagDocumentSource(documentId, sourceName, mimeType, objectReference, hash)
            {
                Preprocessing = requestSource.Preprocessing,
            };
            // 首个对象完成读取及摘要校验后才读缓存。缺失或损坏也只尝试恢复一次，URL 不参与。
            RagDocumentTextSnapshot? cached = null;
            if (!hasUrl)
            {
                previous ??= _parseCache.Read(database, request.Stream, request.ExpectedRevision!.Value,
                    parseOptions, writerOptions, token) ?? new();
                cached = previous.Find(source);
            }
            var snapshot = cached ?? await RagDocumentParser.ParseAsync(source, bytes, parseOptions, token).ConfigureAwait(false);
            RagDocumentManifestResult manifest;
            try
            {
                manifest = RagDocumentParser.CreateManifest(snapshot, profile, cancellationToken: token);
            }
            catch (Exception exception) when ((exception is ArgumentException or InvalidDataException or InvalidOperationException)
                && exception is not RagDocumentVersionException)
            {
                throw new RagDocumentInputException(exception);
            }
            manifests.Add(manifest.Manifest);
            if (!hasUrl) next.Remember(source, snapshot);
            sources.Add(new(snapshot.ParserId, snapshot.ParserVersion, snapshot.SourceHash,
                snapshot.MimeType, snapshot.ObjectVersion, snapshot.PageCount, snapshot.ParagraphCount)
            {
                ParseCacheHit = cached is not null,
            });
        }

        var writer = new RagIngestionWriter(database, request.Stream, profile, writerOptions);
        RagIngestionWriteResult result = await writer.WriteAtRevisionAsync(
            new(manifests), request.ExpectedRevision!.Value, Embed, token).ConfigureAwait(false);
        await _parseCache.PublishAsync(database, result.Generation, parseOptions, next, token).ConfigureAwait(false);
        return (result, sources);

        async ValueTask<float[]> Embed(SemanticContentChunk chunk, CancellationToken cancellationToken)
        {
            try { return await configuredProvider.EmbedManagedAsync(database, profile, chunk.Text, cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            { throw new RagManagementEmbeddingException(exception); }
        }
    }

    private static void ValidateStream(string stream)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stream);
        if (stream.Length > 1024 || Encoding.UTF8.GetByteCount(stream) > 4096)
            throw new ArgumentException("stream 超过预算。");
    }
}
