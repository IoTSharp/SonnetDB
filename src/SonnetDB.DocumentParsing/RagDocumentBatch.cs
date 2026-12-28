using SonnetDB.SemanticContent;

namespace SonnetDB.DocumentParsing;

/// <summary>顺序构建一份完整的文件快照。任何源失败均由调用方放弃整批，禁止把已完成的前缀交给 writer。</summary>
public sealed class RagDocumentBatch
{
    /// <summary>一次摄取接受的最大文档数。</summary>
    public const int MaxDocuments = 32;
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly List<SemanticContentManifest> _manifests = [];
    private readonly EmbeddingProfile _profile;
    private int _textLeft = 4 * 1024 * 1024;
    private int _chunksLeft = 10_000;
    private int _bytesLeft = 64 * 1024 * 1024;
    private bool _failed;

    /// <summary>绑定本次完整摄取使用的模型合同。</summary>
    public RagDocumentBatch(EmbeddingProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        _profile = profile;
    }

    /// <summary>在打开下一个源之前可用的最大单文件字节数。</summary>
    public int NextFileBytes => Math.Min(_bytesLeft, 16 * 1024 * 1024);

    /// <summary>校验并冻结一个文档，返回不含正文的解析摘要。</summary>
    public async Task<RagDocumentAuditSource> AddAsync(RagDocumentSource source, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        if (_failed) throw new InvalidOperationException("必须重新构建失败的文档批次。");
        _failed = true;
        token.ThrowIfCancellationRequested();
        if (_manifests.Count >= MaxDocuments || bytes.Length > NextFileBytes || _chunksLeft <= 0
            || _textLeft <= 0 || !_ids.Add(source.DocumentId))
            throw new InvalidDataException("文档批次超限或内容标识重复。");
        var snapshot = await RagDocumentParser.ParseAsync(source, bytes, new()
        {
            MaxBytes = NextFileBytes,
            MaxCharacters = _textLeft,
        }, token).ConfigureAwait(false);
        var parsed = RagDocumentParser.CreateManifest(snapshot, _profile, new() { MaxChunks = _chunksLeft }, token);
        _bytesLeft -= bytes.Length;
        _textLeft -= snapshot.Text.Length;
        foreach (var chunk in parsed.Manifest.Chunks)
        {
            token.ThrowIfCancellationRequested();
            _textLeft -= chunk.Text.Length;
            if (_textLeft < 0) throw new InvalidDataException("正文与分块合计超限。");
        }
        _chunksLeft -= parsed.Manifest.Chunks.Count;
        _manifests.Add(parsed.Manifest);
        _failed = false;
        return new(snapshot.ParserId, snapshot.ParserVersion, snapshot.SourceHash, snapshot.MimeType,
            snapshot.ObjectVersion, snapshot.PageCount, snapshot.ParagraphCount);
    }

    /// <summary>仅当预期的文档全部完成且非空时生成快照。</summary>
    public RagIngestionSnapshot Complete(int expectedCount)
    {
        if (_failed || expectedCount < 1 || _manifests.Count != expectedCount)
            throw new InvalidOperationException("文档批次未完成。");
        return new(_manifests);
    }
}
