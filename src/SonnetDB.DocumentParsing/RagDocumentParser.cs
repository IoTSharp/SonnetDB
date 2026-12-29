using System.Text;
using SonnetDB.SemanticContent;

namespace SonnetDB.DocumentParsing;

/// <summary>从冻结的源字节生成有界文本快照。读取器不访问外部资源、不调用 embedding、不写数据库。</summary>
public static class RagDocumentParser
{
    /// <summary>默认解析、正文规范化和位置映射合同版本。具体解析器请使用 <see cref="GetParserVersion"/>。</summary>
    public const string ParserVersion = "2";

    /// <summary>返回指定解析器的当前快照版本。未改变的格式保留原版本，避免无关文档重新发布。</summary>
    public static string GetParserVersion(string parserId)
        => parserId == OfficeIMOReaderParser.ParserId
            ? OfficeIMOReaderParser.ParserVersion
            : parserId is "sonnetdb.markdown-layout" or "sonnetdb.docx-layout" or "sonnetdb.pdf-layout"
            ? "3" : ParserVersion;

    private const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    private const string Pptx = "application/vnd.openxmlformats-officedocument.presentationml.presentation";
    private const string Xlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const string Xlsb = "application/vnd.ms-excel.sheet.binary.macroenabled.12";
    private const string Chm = "application/vnd.ms-htmlhelp";
    private const string Mobi = "application/x-mobipocket-ebook";
    private const string Fb2 = "application/x-fictionbook+xml";
    private const string Odf = "application/vnd.oasis.opendocument.";
    private const string OfficeIMO = "application/x-sonnetdb-officeimo";

    /// <summary>解析固定版本的文档，失败时不返回部分结果。</summary>
    public static RagDocumentTextSnapshot Parse(RagDocumentSource source, ReadOnlyMemory<byte> bytes,
        RagDocumentParseOptions? options = null, CancellationToken cancellationToken = default)
        => ParseAsync(source, bytes, options, cancellationToken).GetAwaiter().GetResult();

    /// <summary>解析固定版本的文档，OCR 和 HTML 解析可异步取消。仅抽取文本，不执行文档内容。</summary>
    /// <param name="source">稳定文档身份、版本和可选的原文件摘要。</param>
    /// <param name="bytes">解析期间不变的完整源字节。</param>
    /// <param name="options">文件、内容和协作时限预算。</param>
    /// <param name="cancellationToken">调用方的取消令牌。</param>
    /// <returns>带版本、来源位置及有序正文块的快照。</returns>
    public static async Task<RagDocumentTextSnapshot> ParseAsync(RagDocumentSource source, ReadOnlyMemory<byte> bytes,
        RagDocumentParseOptions? options = null, CancellationToken cancellationToken = default)
    {
        RagDocumentContractHelpers.ValidateSource(source);
        options ??= new();
        options.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (bytes.Length == 0 || bytes.Length > options.MaxBytes)
            throw new InvalidDataException("文档为空或超过文件大小预算。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.MaxDuration);
        var output = new DocumentText(options, deadline.Token);
        string hash = RagDocumentContractHelpers.ComputeHash(bytes.Span);
        if (source.ExpectedSha256 is not null && !string.Equals(source.ExpectedSha256, hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("文档源 SHA-256 与期望的版本不一致。");

        string mime = ResolveMimeType(source, bytes.Span);
        bool layout = source.Preprocessing == "layout";
        if (source.Preprocessing is not null && (!layout || mime is not
            ("text/markdown" or Docx or "application/pdf" or Xlsx or "text/csv" or "text/tab-separated-values")))
            throw new InvalidDataException("预处理方式无效或与文档类型不匹配。");
        string part = Path.GetFileName(source.FileName);
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            using var stream = new MemoryStream(bytes.ToArray(), writable: false);
            if (mime is Docx or Pptx or Xlsx or Xlsb or "application/epub+zip"
                or Odf + "text" or Odf + "spreadsheet" or Odf + "presentation"
                || (mime == Fb2 && bytes.Span.StartsWith("PK"u8)))
                output.CheckArchive(stream);
            string parser;
            switch (mime)
            {
                case "text/markdown" when layout:
                    MarkdownLayoutReader.Read(DecodeText(bytes.Span, options.MaxCharacters), part, output);
                    parser = "sonnetdb.markdown-layout";
                    break;
                case "application/pdf":
                    PdfTextParser.Read(bytes, part, output, layout);
                    parser = layout ? "sonnetdb.pdf-layout" : "sonnetdb.pdf-text";
                    break;
                case Docx:
                    OfficeTextParser.Word(stream, output, layout);
                    parser = layout ? "sonnetdb.docx-layout" : "sonnetdb.docx-text";
                    break;
                case Pptx:
                    OfficeTextParser.Slides(stream, output);
                    parser = "sonnetdb.pptx";
                    break;
                case "application/msword":
                case "application/vnd.ms-powerpoint":
                    OfficeTextParser.Legacy(stream, mime == "application/msword", output);
                    parser = mime == "application/msword" ? "sonnetdb.doc" : "sonnetdb.ppt";
                    break;
                case "application/vnd.ms-excel":
                case Xlsx:
                case "text/csv":
                case "text/tab-separated-values":
                    OfficeTextParser.Sheets(stream, mime, output, layout);
                    parser = layout ? "sonnetdb.spreadsheet-layout" : "sonnetdb.spreadsheet";
                    break;
                case Xlsb:
                    OfficeIMOReaderParser.Read(bytes, part, output);
                    parser = OfficeIMOReaderParser.ParserId;
                    break;
                case "application/rtf":
                    OfficeTextParser.RichText(stream, output);
                    parser = "sonnetdb.rtf";
                    break;
                case Odf + "text":
                case Odf + "spreadsheet":
                case Odf + "presentation":
                    OfficeTextParser.OpenDocument(stream, mime[Odf.Length..], output);
                    parser = "sonnetdb.odf";
                    break;
                case "application/epub+zip":
                case Mobi:
                case Fb2:
                    BookTextParser.Read(stream, mime, output);
                    parser = mime == Mobi ? "sonnetdb.mobi" : mime == Fb2 ? "sonnetdb.fb2" : "sonnetdb.epub";
                    break;
                case Chm:
                    await BookTextParser.HelpAsync(bytes, output).ConfigureAwait(false);
                    parser = "sonnetdb.chm";
                    break;
                case "text/html":
                case "application/xhtml+xml":
                    await BookTextParser.HtmlAsync(stream, source, output).ConfigureAwait(false);
                    parser = "sonnetdb.html";
                    break;
                case "image/png":
                case "image/jpeg":
                case "image/bmp":
                case "image/webp":
                case "image/gif":
                    await ImageTextParser.ReadAsync(stream, part, output).ConfigureAwait(false);
                    parser = "sonnetdb.ocr";
                    break;
                case "text/plain":
                case "text/markdown":
                case "application/json":
                case "application/xml":
                case "text/xml":
                case "application/x-ndjson":
                    output.Paragraph(DecodeText(bytes.Span, options.MaxCharacters), part);
                    parser = "sonnetdb.plain-text";
                    break;
                case OfficeIMO:
                    OfficeIMOReaderParser.Read(bytes, part, output);
                    parser = OfficeIMOReaderParser.ParserId;
                    break;
                default:
                    throw new NotSupportedException("不支持该 RAG 文档类型。");
            }
            return output.Finish(source, hash, bytes.Length, mime, parser);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("文档解析超过期限。");
        }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException) { throw; }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or TypeLoadException or TypeInitializationException)
        {
            throw new InvalidOperationException("文档解析组件或本地 OCR 模型不可用。", ex);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 第三方库的消息可能含有 XML、文件名或正文。宿主只输出固定消息。
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidDataException("文档损坏、加密、格式不受支持或超出解析预算。", ex);
        }
    }

    /// <summary>以页、段落或主题为边界分块。偏移量相对于完整快照正文。</summary>
    public static RagDocumentManifestResult CreateManifest(RagDocumentTextSnapshot snapshot, EmbeddingProfile profile,
        RagTextChunkingOptions? chunkingOptions = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();
        if (snapshot.SchemaVersion != 1 || snapshot.Blocks.Count == 0 || string.IsNullOrWhiteSpace(snapshot.Text))
            throw new InvalidDataException("文档没有可索引的正文或快照版本无效。");
        if (profile.SupportedModalities is null || !profile.Supports(snapshot.Modality))
            throw new ArgumentException("embedding profile 未声明支持当前文档模态。", nameof(profile));
        chunkingOptions ??= new();
        if (snapshot.Text.Length > chunkingOptions.MaxInputCharacters || snapshot.Blocks.Count > chunkingOptions.MaxChunks)
            throw new InvalidDataException("文档超过分块预算。");
        var chunks = new List<SemanticContentChunk>();
        int offset = 0;
        foreach (var block in snapshot.Blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (block is null || string.IsNullOrWhiteSpace(block.Id) || string.IsNullOrWhiteSpace(block.Text)
                || offset > snapshot.Text.Length || !snapshot.Text.AsSpan(offset).StartsWith(block.Text, StringComparison.Ordinal)
                || chunks.Count >= chunkingOptions.MaxChunks)
                throw new InvalidDataException("快照正文、来源块不一致或超过分块预算。");
            var chunked = RagTextChunker.Chunk(snapshot.DocumentId + "\n" + block.Id, block.Text,
                chunkingOptions with { MaxChunks = chunkingOptions.MaxChunks - chunks.Count }, cancellationToken);
            string section = block.Location.ToDisplayString();
            foreach (var chunk in chunked.Chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                chunks.Add(chunk with
                {
                    Ordinal = chunks.Count,
                    StartOffset = offset + chunk.StartOffset,
                    EndOffset = offset + chunk.EndOffset,
                    Section = section,
                    SourceLocation = block.Location,
                    ParentSectionNumber = block.ParentSectionNumber,
                });
            }
            offset += block.Text.Length;
            if (offset < snapshot.Text.Length && snapshot.Text[offset] != '\n')
                throw new InvalidDataException("快照段落分隔符无效。");
            offset++;
        }
        if (offset != snapshot.Text.Length + 1)
            throw new InvalidDataException("快照正文长度与分块不一致。");
        var manifest = new SemanticContentManifest(snapshot.DocumentId, snapshot.ObjectReference, snapshot.SourceHash,
            snapshot.MimeType, snapshot.Modality, snapshot.SizeBytes, snapshot.DocumentId, profile.Id)
        {
            ParserId = snapshot.ParserId,
            ParserVersion = snapshot.ParserVersion,
            Text = snapshot.Text,
            Chunks = chunks.ToArray(),
        };
        SemanticContentValidator.ValidateOrThrow(manifest);
        return new(manifest, snapshot);
    }

    private static string DecodeText(ReadOnlySpan<byte> bytes, int maximum)
    {
        Encoding encoding = RagDocumentContractHelpers.StrictUtf8;
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[3..];
        else if (bytes.StartsWith(Encoding.Unicode.Preamble) || bytes.StartsWith(Encoding.BigEndianUnicode.Preamble))
        {
            encoding = new UnicodeEncoding(bytes[0] == 0xFE, false, true);
            bytes = bytes[2..];
        }
        if (encoding.GetCharCount(bytes) > maximum) throw new InvalidDataException("文本超限。");
        string text = encoding.GetString(bytes);
        if (text.Any(c => char.IsControl(c) && !char.IsWhiteSpace(c))) throw new InvalidDataException("二进制内容不能作为纯文本。");
        return text;
    }

    private static string ResolveMimeType(RagDocumentSource source, ReadOnlySpan<byte> bytes)
    {
        string requested = RagDocumentContractHelpers.NormalizeMimeType(source.MimeType) switch
        {
            "text/x-markdown" => "text/markdown",
            "application/x-chm" or "application/x-ms-chm" or "application/chm" => Chm,
            "application/x-mobi8-ebook" or "application/vnd.amazon.ebook" => Mobi,
            "application/fb2+xml" => Fb2,
            "text/rtf" => "application/rtf",
            "image/jpg" => "image/jpeg",
            var value => value,
        };
        string? inferred = Path.GetExtension(source.FileName).ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".docx" => Docx,
            ".doc" => "application/msword",
            ".pptx" or ".ppsx" => Pptx,
            ".ppt" or ".pps" => "application/vnd.ms-powerpoint",
            ".xls" => "application/vnd.ms-excel",
            ".xlsx" => Xlsx,
            ".xlsb" => OfficeIMO,
            ".csv" => "text/csv",
            ".tsv" => "text/tab-separated-values",
            ".rtf" => "application/rtf",
            ".odt" => Odf + "text",
            ".ods" => Odf + "spreadsheet",
            ".odp" => Odf + "presentation",
            ".epub" => "application/epub+zip",
            ".mobi" or ".azw" or ".azw3" or ".prc" => Mobi,
            ".fb2" => Fb2,
            ".zip" when source.FileName.EndsWith(".fb2.zip", StringComparison.OrdinalIgnoreCase) => Fb2,
            ".chm" => Chm,
            ".htm" or ".html" => "text/html",
            ".xhtml" => "application/xhtml+xml",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".bmp" => "image/bmp",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".md" or ".markdown" => "text/markdown",
            ".json" => "application/json",
            ".jsonl" or ".ndjson" => "application/x-ndjson",
            ".xml" => "application/xml",
            ".txt" or ".log" or ".ini" or ".yaml" or ".yml" or ".rst" or ".sql" => "text/plain",
            var extension when OfficeIMOReaderParser.SupportsExtension(extension) => OfficeIMO,
            _ when bytes.StartsWith("%PDF-"u8) => "application/pdf",
            _ when bytes.StartsWith("ITSF"u8) => Chm,
            _ => null,
        };
        if (requested == "application/octet-stream") return inferred ?? requested;
        if (inferred is not null && requested != inferred
            && !(requested == "text/plain" && inferred is "text/markdown" or "text/csv" or "text/tab-separated-values")
            && !(requested == "text/plain" && inferred == OfficeIMO
                && OfficeIMOReaderParser.SupportsExtension(Path.GetExtension(source.FileName).ToLowerInvariant()))
            && !(requested == OfficeIMO && inferred == OfficeIMO)
            && !(inferred == OfficeIMO && IsOfficeIMODeclaredMime(requested))
            && !(requested == "text/xml" && inferred == "application/xml"))
            throw new InvalidDataException("文档扩展名与 MIME 类型不匹配。");
        if ((requested.StartsWith("text/", StringComparison.Ordinal) || requested is "application/json" or "application/xml")
            && (bytes.StartsWith("%PDF-"u8) || bytes.StartsWith("ITSF"u8) || bytes.StartsWith("PK\u0003\u0004"u8)))
            throw new InvalidDataException("禁止把文档二进制作为文本摄取。");
        return inferred ?? requested;
    }

    private static bool IsOfficeIMODeclaredMime(string mime)
        => mime.StartsWith("message/", StringComparison.Ordinal)
            || mime.StartsWith("application/vnd.ms-word.", StringComparison.Ordinal)
            || mime.StartsWith("application/vnd.ms-excel.", StringComparison.Ordinal)
            || mime.StartsWith("application/vnd.ms-powerpoint.", StringComparison.Ordinal)
            || mime.StartsWith("application/vnd.openxmlformats-officedocument.wordprocessingml.", StringComparison.Ordinal)
            || mime.StartsWith("application/vnd.openxmlformats-officedocument.spreadsheetml.", StringComparison.Ordinal)
            || mime.StartsWith("application/vnd.openxmlformats-officedocument.presentationml.", StringComparison.Ordinal)
            || mime is "application/zip"
                or "application/x-7z-compressed"
                or "application/x-rar-compressed"
                or "application/vnd.ms-cab-compressed"
                or "application/x-msi"
                or "application/vnd.ms-outlook"
                or "application/vnd.ms-project"
                or "application/vnd.ms-publisher"
                or "application/vnd.visio"
                or "application/oxps"
                or "image/vnd.djvu";
}
