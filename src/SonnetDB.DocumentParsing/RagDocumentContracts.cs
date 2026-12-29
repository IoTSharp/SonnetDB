using System.Security.Cryptography;
using System.Text;
using SonnetDB.SemanticContent;

namespace SonnetDB.DocumentParsing;

/// <summary>文档解析的有界资源预算。</summary>
public sealed record RagDocumentParseOptions
{
    /// <summary>单个源文件允许读取的最大字节数。</summary>
    public long MaxBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>最大页、幻灯片、工作表、章节或帮助主题数。</summary>
    public int MaxPages { get; init; } = 4_096;

    /// <summary>段落、正文块或表格行的总数上限。</summary>
    public int MaxParagraphs { get; init; } = 100_000;

    /// <summary>抽取文本允许累计的最大 UTF-16 字符数。</summary>
    public int MaxCharacters { get; init; } = 4 * 1024 * 1024;

    /// <summary>压缩包的最大条目数。</summary>
    public int MaxZipEntries { get; init; } = 2_048;

    /// <summary>压缩包、CHM 展开数据及 PDF 解码流的字节预算。</summary>
    public long MaxDecompressedBytes { get; init; } = 32L * 1024 * 1024;

    /// <summary>单文件协作解析期限，外层取消或更短的期限优先。</summary>
    public TimeSpan MaxDuration { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>单张 OCR 图片允许的最大像素数。</summary>
    public int MaxImagePixels { get; init; } = 12_000_000;

    /// <summary>校验资源预算。</summary>
    internal void Validate()
    {
        if (MaxDuration <= TimeSpan.Zero || MaxDuration > TimeSpan.FromMinutes(10))
            throw new ArgumentOutOfRangeException(nameof(MaxDuration));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxImagePixels, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxImagePixels, 40_000_000);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxBytes, 256L * 1024 * 1024);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxPages, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxPages, 100_000);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxParagraphs, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxParagraphs, 1_000_000);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxCharacters, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxCharacters, 64 * 1024 * 1024);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxZipEntries, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxZipEntries, 100_000);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxDecompressedBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxDecompressedBytes, 512L * 1024 * 1024);
    }
}

/// <summary>待解析文档的稳定身份和已获授权的源对象引用。</summary>
public sealed record RagDocumentSource
{
    /// <summary>创建文档源。</summary>
    /// <param name="documentId">跨版本保持稳定的文档身份。</param>
    /// <param name="fileName">用于格式推断和结果展示的文件名或对象键。</param>
    /// <param name="mimeType">已知的 MIME 类型，可为空。</param>
    /// <param name="objectReference">原始对象引用，必须包含版本或 ETag。</param>
    /// <param name="expectedSha256">调用方期望的源文件 SHA-256，可为空。</param>
    public RagDocumentSource(
        string documentId,
        string fileName,
        string? mimeType,
        SemanticObjectReference objectReference,
        string? expectedSha256 = null)
    {
        DocumentId = documentId;
        FileName = fileName;
        MimeType = mimeType;
        ObjectReference = objectReference;
        ExpectedSha256 = expectedSha256;
    }

    /// <summary>跨版本保持稳定的文档身份。</summary>
    public string DocumentId { get; }

    /// <summary>文件名或对象键。</summary>
    public string FileName { get; }

    /// <summary>已知 MIME 类型。</summary>
    public string? MimeType { get; }

    /// <summary>可选预处理方式。layout 用于 PDF、DOCX、Markdown、XLSX、CSV 和 TSV。省略时沿用默认解析。</summary>
    public string? Preprocessing { get; init; }

    /// <summary>原始对象引用。</summary>
    public SemanticObjectReference ObjectReference { get; }

    /// <summary>可选的期望 SHA-256。</summary>
    public string? ExpectedSha256 { get; }
}

/// <summary>文档文本块在源文件中的可回读位置。</summary>
public sealed record RagDocumentTextBlock
{
    /// <summary>创建文本块。</summary>
    /// <param name="id">同一文档快照内稳定且唯一的块身份。</param>
    /// <param name="text">抽取后的文本。</param>
    /// <param name="location">页、段落或表格来源。</param>
    public RagDocumentTextBlock(string id, string text, SemanticContentSourceLocation location)
    {
        Id = id;
        Text = text;
        Location = location;
    }

    /// <summary>块身份。</summary>
    public string Id { get; }

    /// <summary>块文本。</summary>
    public string Text { get; }

    /// <summary>源位置。</summary>
    public SemanticContentSourceLocation Location { get; }

    /// <summary>所属最内层标题在源部件中的段号，从一开始。没有明确标题时为空。</summary>
    public int? ParentSectionNumber { get; init; }
}

/// <summary>解析完成的不可变文本快照，不包含 embedding 向量。</summary>
public sealed record RagDocumentTextSnapshot
{
    /// <summary>文档解析合同版本。</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>文档稳定身份。</summary>
    public string DocumentId { get; init; } = string.Empty;

    /// <summary>解析器身份。</summary>
    public string ParserId { get; init; } = string.Empty;

    /// <summary>解析器合同版本。</summary>
    public string ParserVersion { get; init; } = string.Empty;

    /// <summary>源对象内容 SHA-256。</summary>
    public string SourceHash { get; init; } = string.Empty;

    /// <summary>归一化的源 MIME 类型。</summary>
    public string MimeType { get; init; } = string.Empty;

    /// <summary>后续 embedding 使用的内容模态。</summary>
    public SemanticContentModality Modality { get; init; }

    /// <summary>源对象版本或 ETag。</summary>
    public string ObjectVersion { get; init; } = string.Empty;

    /// <summary>源对象字节数。</summary>
    public long SizeBytes { get; init; }

    /// <summary>PDF 页、幻灯片、工作表、章节、帮助主题或图片计数。</summary>
    public int PageCount { get; init; }

    /// <summary>抽取到的段落数。</summary>
    public int ParagraphCount { get; init; }

    /// <summary>按源顺序排列的非空文本块。</summary>
    public IReadOnlyList<RagDocumentTextBlock> Blocks { get; init; }
        = Array.Empty<RagDocumentTextBlock>();

    /// <summary>按源顺序拼接的完整文本。</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>源对象引用。</summary>
    public SemanticObjectReference ObjectReference { get; init; } = new();
}

/// <summary>将文本快照映射为 RAG 清单时返回的解析摘要。</summary>
public sealed record RagDocumentManifestResult(
    SemanticContentManifest Manifest,
    RagDocumentTextSnapshot Snapshot);

/// <summary>文档解析器的稳定元数据摘要，不包含正文。</summary>
public sealed record RagDocumentAuditSource(
    string ParserId,
    string ParserVersion,
    string SourceHash,
    string MimeType,
    string ObjectVersion,
    int PageCount,
    int ParagraphCount);

internal static class RagDocumentContractHelpers
{
    internal static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static string ComputeHash(ReadOnlySpan<byte> bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    internal static string NormalizeMimeType(string? mimeType)
    {
        if (string.IsNullOrWhiteSpace(mimeType))
            return "application/octet-stream";
        int separator = mimeType.IndexOf(';');
        string normalized = (separator < 0 ? mimeType : mimeType[..separator]).Trim().ToLowerInvariant();
        return normalized.Length == 0 ? "application/octet-stream" : normalized;
    }

    internal static void ValidateSource(RagDocumentSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(source.DocumentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(source.FileName);
        ArgumentNullException.ThrowIfNull(source.ObjectReference);
        ArgumentException.ThrowIfNullOrWhiteSpace(source.ObjectReference.Bucket);
        ArgumentException.ThrowIfNullOrWhiteSpace(source.ObjectReference.Key);
        if (source.DocumentId.Length > 4096 || source.FileName.Length > 4096)
            throw new ArgumentException("文档标识或文件名超过预算。", nameof(source));
        if (string.IsNullOrWhiteSpace(source.ObjectReference.VersionId)
            && string.IsNullOrWhiteSpace(source.ObjectReference.ETag))
            throw new ArgumentException("文档源必须提供对象版本或 ETag。", nameof(source));
        if (source.ExpectedSha256 is not null
            && (source.ExpectedSha256.Length != 64 || !source.ExpectedSha256.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("expectedSha256 必须是 64 位十六进制 SHA-256。", nameof(source));
    }

}
