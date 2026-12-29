using System.Text;
using SonnetDB.DocumentParsing;
using SonnetDB.Engine;
using SonnetDB.Generations;
using SonnetDB.SemanticContent;

namespace SonnetDB.SemanticSearch;

/// <summary>只补充 writer 清单缺少的解析信息。用 generation 游标校验完整性、流、代际和解析参数。</summary>
internal static class RagDocumentParseIndex
{
    internal const int MaxBytes = 512 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static string Fingerprint(RagDocumentParseOptions options)
        => FormattableString.Invariant($"rag.parse.v1:{options.MaxBytes}:{options.MaxPages}:{options.MaxParagraphs}:{options.MaxCharacters}:{options.MaxZipEntries}:{options.MaxDecompressedBytes}:{options.MaxDuration.Ticks}:{options.MaxImagePixels}");

    internal static byte[]? Encode(DatabaseGenerationQueryLease lease, RagDocumentParseOptions options,
        RagDocumentParseCache.Batch documents, CancellationToken token)
    {
        if (documents.Items.Count == 0) return null;
        using var state = new MemoryStream();
        using var writer = new BinaryWriter(state, StrictUtf8, leaveOpen: true);
        writer.Write(documents.Items.Count);
        foreach (var (source, snapshot) in documents.Items)
        {
            token.ThrowIfCancellationRequested();
            if (source.FileName != source.ObjectReference.Key || source.DocumentId.Length > 4096
                || source.Preprocessing is not (null or "layout")) return null;
            writer.Write(source.DocumentId);
            writer.Write(source.MimeType is not null);
            if (source.MimeType is not null) writer.Write(source.MimeType);
            writer.Write(source.Preprocessing == "layout");
            writer.Write(snapshot.PageCount);
            writer.Write(snapshot.ParagraphCount);
            writer.Write(snapshot.Blocks.Count);
            foreach (var block in snapshot.Blocks)
            {
                token.ThrowIfCancellationRequested();
                if (block.Id.Length > 4096) return null;
                writer.Write(block.Id);
                writer.Write(block.Text.Length);
                if (state.Length > MaxBytes) return null;
            }
        }
        string cursor = lease.CreateCursor(Fingerprint(options), state.ToArray());
        return cursor.Length <= MaxBytes ? StrictUtf8.GetBytes(cursor) : null;
    }

    internal static RagDocumentParseCache.Batch Restore(Tsdb database, DatabaseGenerationQueryLease lease,
        RagDocumentParseOptions options, RagIngestionWriterOptions writerOptions, ReadOnlySpan<byte> bytes,
        CancellationToken token)
    {
        var state = lease.ReadCursor(StrictUtf8.GetString(bytes), Fingerprint(options));
        using var stream = new MemoryStream(state, writable: false);
        using var reader = new BinaryReader(stream, StrictUtf8);
        int count = reader.ReadInt32();
        if (count is < 1 or > RagDocumentBatch.MaxDocuments) throw InvalidIndex();
        var published = RagIngestionWriter.ReadManagementPublished(
            database, lease.Generation.Stream, lease, writerOptions, token) ?? throw InvalidIndex();
        var manifests = published.Snapshot.Manifests.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var result = new RagDocumentParseCache.Batch();
        int charactersLeft = RagDocumentParseCache.Batch.MaxCharacters;
        int blocksLeft = RagDocumentParseCache.Batch.MaxBlocks;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!manifests.Remove(reader.ReadString(), out var manifest)
                || manifest.ObjectRef is not { } reference || manifest.Text is not { Length: > 0 } text
                || text.Length > charactersLeft || text.Length > options.MaxCharacters
                || manifest.SizeBytes <= 0 || manifest.SizeBytes > options.MaxBytes
                || string.IsNullOrWhiteSpace(manifest.ParserId) || string.IsNullOrWhiteSpace(manifest.ParserVersion))
                throw InvalidIndex();
            string? mime = reader.ReadBoolean() ? reader.ReadString() : null;
            var source = new RagDocumentSource(manifest.Id, reference.Key, mime, reference, manifest.ContentHash)
            {
                Preprocessing = reader.ReadBoolean() ? "layout" : null,
            };
            int pages = reader.ReadInt32();
            int paragraphs = reader.ReadInt32();
            int blocks = reader.ReadInt32();
            if (mime?.Length > 4096 || pages < 0 || pages > options.MaxPages
                || paragraphs < blocks || paragraphs > options.MaxParagraphs
                || blocks < 1 || blocks > blocksLeft || blocks > manifest.Chunks.Count) throw InvalidIndex();
            charactersLeft -= text.Length;
            blocksLeft -= blocks;
            var snapshot = new RagDocumentTextSnapshot
            {
                DocumentId = manifest.Id,
                ParserId = manifest.ParserId,
                ParserVersion = manifest.ParserVersion,
                SourceHash = manifest.ContentHash,
                MimeType = manifest.MimeType,
                Modality = manifest.Modality,
                ObjectReference = reference,
                ObjectVersion = string.IsNullOrWhiteSpace(reference.VersionId) ? reference.ETag! : reference.VersionId,
                SizeBytes = manifest.SizeBytes,
                PageCount = pages,
                ParagraphCount = paragraphs,
                Text = text,
                Blocks = ReadBlocks(reader, text, manifest.Chunks, blocks, token),
            };
            result.Remember(source, snapshot);
        }
        if (stream.Position != stream.Length) throw InvalidIndex();
        return result;
    }

    private static RagDocumentTextBlock[] ReadBlocks(BinaryReader reader, string text,
        IReadOnlyList<SemanticContentChunk> chunks, int count, CancellationToken token)
    {
        var blocks = new RagDocumentTextBlock[count];
        int start = 0;
        int chunk = 0;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            string id = reader.ReadString();
            int length = reader.ReadInt32();
            if (string.IsNullOrWhiteSpace(id) || id.Length > 4096 || length <= 0 || length > text.Length - start
                || chunk >= chunks.Count || chunks[chunk].StartOffset != start
                || chunks[chunk].SourceLocation is not { } location) throw InvalidIndex();
            int end = start + length;
            int? parent = chunks[chunk].ParentSectionNumber;
            // 一个原块可能被切成多个重叠 chunk。只依据已发布的来源和父章节，不能跨块拼接。
            for (; chunk < chunks.Count && chunks[chunk].StartOffset < end; chunk++)
            {
                token.ThrowIfCancellationRequested();
                var part = chunks[chunk];
                if (part.StartOffset is not long from || from < start || part.EndOffset is not long to || to > end
                    || to <= from || to - from != part.Text.Length
                    || !text.AsSpan((int)from, part.Text.Length).SequenceEqual(part.Text)
                    || part.SourceLocation != location
                    || part.ParentSectionNumber != parent) throw InvalidIndex();
            }
            if (chunks[chunk - 1].EndOffset != end || (end < text.Length && text[end] != '\n')) throw InvalidIndex();
            blocks[i] = new(id, text.Substring(start, length), location) { ParentSectionNumber = parent };
            start = end + 1;
        }
        if (start != text.Length + 1 || chunk != chunks.Count) throw InvalidIndex();
        return blocks;
    }

    private static InvalidDataException InvalidIndex() => new("RAG 解析缓存与已发布清单不一致。");
}
