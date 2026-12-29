using System.IO.Compression;
using System.Text;
using SonnetDB.SemanticContent;

namespace SonnetDB.DocumentParsing;

/// <summary>所有读取器共享一个按原文位置计数的预算。空页和空段落占用序号，不产生向量。</summary>
internal sealed class DocumentText(RagDocumentParseOptions limits, CancellationToken token)
{
    private readonly List<RagDocumentTextBlock> _blocks = [];
    private readonly StringBuilder _text = new();
    private int _parts;
    private int _paragraphs;
    internal RagDocumentParseOptions Limits => limits;
    internal CancellationToken Token => token;
    internal int Remaining => limits.MaxCharacters - _text.Length - (_blocks.Count == 0 ? 0 : 1);

    internal int NextPart()
    {
        token.ThrowIfCancellationRequested();
        if (_parts >= limits.MaxPages)
            throw new InvalidDataException("文档页、工作表或章节数超过预算。");
        return ++_parts;
    }

    internal void Add(string text, SemanticContentSourceLocation location, string? id = null, int? parentSectionNumber = null)
    {
        token.ThrowIfCancellationRequested();
        if (++_paragraphs > limits.MaxParagraphs)
            throw new InvalidDataException("文档段落或行数超过预算。");
        if (text.Length > Math.Max(0, Remaining) || location.Part?.Length > 4096)
            throw new InvalidDataException("文档正文或来源标识超过预算。");
        text = text.ReplaceLineEndings("\n").Trim();
        if (text.Length == 0) return;
        if (text.Contains('\0') || text.Contains('\uFFFD'))
            throw new InvalidDataException("文档含无法解析的字符。");
        if (_text.Length != 0) _text.Append('\n');
        _text.Append(text);
        _blocks.Add(new(id ?? FormattableString.Invariant($"{location.Kind}:{_parts}:{_paragraphs}"), text, location)
        {
            ParentSectionNumber = parentSectionNumber,
        });
    }

    internal void Paragraph(string text, string part)
        => Add(text, new(SemanticContentSourceKind.Paragraph, part, paragraphNumber: _paragraphs + 1),
            FormattableString.Invariant($"paragraph:{_paragraphs + 1}"));

    internal RagDocumentTextSnapshot Finish(RagDocumentSource source, string hash, int length, string mime, string parser)
    {
        token.ThrowIfCancellationRequested();
        return new()
        {
            DocumentId = source.DocumentId,
            ParserId = parser,
            ParserVersion = RagDocumentParser.GetParserVersion(parser),
            SourceHash = hash,
            MimeType = mime,
            Modality = parser is "sonnetdb.plain-text" or "sonnetdb.markdown-layout"
                ? SemanticContentModality.Text : SemanticContentModality.Document,
            ObjectVersion = string.IsNullOrWhiteSpace(source.ObjectReference.VersionId)
                ? source.ObjectReference.ETag! : source.ObjectReference.VersionId,
            SizeBytes = length,
            PageCount = _parts,
            ParagraphCount = _paragraphs,
            Blocks = _blocks.AsReadOnly(),
            Text = _text.ToString(),
            ObjectReference = source.ObjectReference,
        };
    }

    // 验证目录与实际解压长度，拒绝重复部件。所有流只在内存中读，不解包到文件系统。
    internal void CheckArchive(Stream stream)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count == 0 || zip.Entries.Count > limits.MaxZipEntries)
            throw new InvalidDataException("压缩包条目数无效。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long remaining = limits.MaxDecompressedBytes;
        byte[] buffer = new byte[32768];
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Length < 0 || entry.Length > remaining || !names.Add(entry.FullName)
                || entry.FullName.Contains('\\') || entry.FullName.Split('/').Contains(".."))
                throw new InvalidDataException("压缩包条目冲突或超过解压预算。");
            remaining -= entry.Length;
            using var input = entry.Open();
            for (long left = entry.Length; left > 0;)
            {
                token.ThrowIfCancellationRequested();
                int read = input.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
                if (read == 0) throw new InvalidDataException("压缩包条目被截断。");
                left -= read;
            }
            if (input.ReadByte() != -1) throw new InvalidDataException("压缩包条目长度不符。");
        }
        stream.Position = 0;
    }
}
