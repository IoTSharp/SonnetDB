using System.Buffers.Binary;
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using OfficeIMO.Chm;
using OfficeIMO.Epub;
using OfficeIMO.Fb2;
using OfficeIMO.Mobi;
using SonnetDB.SemanticContent;

namespace SonnetDB.DocumentParsing;

internal static class BookTextParser
{
    internal static void Read(Stream stream, string mime, DocumentText output)
    {
        var options = new EpubLoadOptions
        {
            MaxInputBytes = output.Limits.MaxBytes,
            MaxArchiveEntries = output.Limits.MaxZipEntries,
            MaxTotalUncompressedBytes = output.Limits.MaxDecompressedBytes,
            MaxTotalTextCharacters = output.Limits.MaxCharacters,
            MaxChapters = output.Limits.MaxPages,
            PreferSpineOrder = true,
            FallbackToHtmlScan = false,
            IncludeResourceData = false,
        };
        var token = output.Token;
        using var book = mime == "application/epub+zip"
            ? EpubDocument.Load(stream, options, token)
            : ReadConverted();
        if (book.RequiresDecryption || !book.ReadSummary.IsComplete || book.ReadSummary.SkippedChapterCount != 0)
            throw new InvalidDataException("电子书章节不完整或需要解密。");
        foreach (var chapter in book.Chapters)
        {
            int number = output.NextPart();
            output.Add(chapter.Text, new(SemanticContentSourceKind.Chapter, chapter.Path) { PartNumber = number });
        }

        EpubDocument ReadConverted()
        {
            if (mime == "application/x-fictionbook+xml")
            {
                using var fb2 = Fb2Document.Load(stream, new() { MaxInputBytes = output.Limits.MaxBytes }, token);
                using var publication = fb2.ToEpub(new(), token);
                return publication.Read(options, token);
            }
            using var mobi = MobiDocument.Load(stream, new() { MaxInputBytes = output.Limits.MaxBytes }, token);
            using var epub = mobi.ToEpub(new(), token);
            return epub.Read(options, token);
        }
    }

    internal static async Task HelpAsync(ReadOnlyMemory<byte> bytes, DocumentText output)
    {
        var limits = output.Limits;
        using var help = ChmDocument.Load(DirectoryFirst(bytes), new ChmLoadOptions
        {
            MaxInputBytes = limits.MaxBytes + 136,
            MaxExpandedBytes = limits.MaxDecompressedBytes,
            MaxEntries = limits.MaxZipEntries,
            MaxEntryBytes = checked((int)limits.MaxDecompressedBytes),
            MaxNavigationCharacters = limits.MaxDecompressedBytes,
            MaxHtmlDepth = 128,
            MaxHtmlNodes = 200_000,
        }, output.Token);
        long remaining = limits.MaxDecompressedBytes;
        var parser = CreateParser(output);
        foreach (var topic in help.Topics)
        {
            int number = output.NextPart();
            remaining -= topic.Entry.Length;
            if (remaining < 0) throw new InvalidDataException("CHM 累计主题大小超限。");
            using var document = await parser.ParseDocumentAsync(topic.ReadHtml(output.Token), output.Token).ConfigureAwait(false);
            output.Add(VisibleText(document, output),
                new(SemanticContentSourceKind.HelpTopic, topic.Path) { PartNumber = number });
        }
    }

    // 部分 ITSF v3（如 7-Zip 帮助）把目录放在文件末尾，section 0 偏移相对于文件头。
    // 仅对目录恰好结束于 EOF 的布局重排内存视图，保留原始偏移基准和源文件哈希。
    private static ReadOnlyMemory<byte> DirectoryFirst(ReadOnlyMemory<byte> source)
    {
        var bytes = source.Span;
        const int prefix = 96 + 40;
        if (bytes.Length <= prefix || !bytes.StartsWith("ITSF"u8)
            || BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]) != 3
            || BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]) != 96
            || BinaryPrimitives.ReadInt64LittleEndian(bytes[88..]) != 0)
            return source;
        int offset = checked((int)BinaryPrimitives.ReadInt64LittleEndian(bytes[72..]));
        int length = checked((int)BinaryPrimitives.ReadInt64LittleEndian(bytes[80..]));
        if (offset < prefix || length < 84 || length != bytes.Length - offset
            || !bytes[offset..].StartsWith("ITSP"u8)
            || BinaryPrimitives.ReadInt64LittleEndian(bytes[56..]) != 96
            || BinaryPrimitives.ReadInt64LittleEndian(bytes[64..]) != 40
            || BinaryPrimitives.ReadInt64LittleEndian(bytes[104..]) != bytes.Length)
            throw new InvalidDataException("CHM 目录布局无效。");

        byte[] copy = new byte[checked(bytes.Length + prefix)];
        bytes[..prefix].CopyTo(copy);
        bytes[offset..].CopyTo(copy.AsSpan(prefix));
        bytes[..offset].CopyTo(copy.AsSpan(prefix + length));
        BinaryPrimitives.WriteInt64LittleEndian(copy.AsSpan(72), prefix);
        BinaryPrimitives.WriteInt64LittleEndian(copy.AsSpan(88), prefix + length);
        BinaryPrimitives.WriteInt64LittleEndian(copy.AsSpan(104), copy.Length);
        return copy;
    }

    internal static async Task HtmlAsync(Stream stream, RagDocumentSource source, DocumentText output)
    {
        // 不创建浏览上下文、资源加载器或脚本引擎，DOM 中的链接不会触发网络请求。
        using var document = await CreateParser(output).ParseDocumentAsync(stream, HtmlStreamSourceMode.Buffered,
            Encoding.UTF8, output.Token).ConfigureAwait(false);
        output.Add(VisibleText(document, output), new(SemanticContentSourceKind.WebPage, source.FileName));
    }

    private static HtmlParser CreateParser(DocumentText output)
    {
        int remaining = 200_000;
        return new HtmlParser(new HtmlParserOptions
        {
            IsScripting = false,
            SkipComments = true,
            SkipScriptText = true,
            OnCreated = (_, _) =>
            {
                output.Token.ThrowIfCancellationRequested();
                if (--remaining < 0) throw new InvalidDataException("HTML 元素数量超限。");
            },
        });
    }

    private static string VisibleText(IDocument document, DocumentText output)
    {
        IElement? root = document.QuerySelector("main") ?? document.QuerySelector("article") ?? document.Body;
        if (root is null) return string.Empty;
        var builder = new StringBuilder();
        Visit(root, 0);
        return builder.ToString();

        void Visit(INode node, int depth)
        {
            output.Token.ThrowIfCancellationRequested();
            if (depth > 128) throw new InvalidDataException("HTML 层级过深。");
            if (node is IText text)
            {
                if (text.Data.Length > output.Remaining - builder.Length) throw new InvalidDataException();
                builder.Append(text.Data);
                return;
            }
            if (node is not IElement element
                || element.LocalName is "script" or "style" or "template" or "noscript" or "iframe" or "object"
                    or "embed" or "svg" or "nav" or "footer" or "form" or "canvas" or "aside"
                || element.HasAttribute("hidden") || element.GetAttribute("aria-hidden") == "true")
                return;
            bool block = element.LocalName is "br" or "p" or "div" or "section" or "article" or "h1" or "h2"
                or "h3" or "h4" or "h5" or "h6" or "pre" or "li" or "tr" or "td" or "th";
            if (block) Break();
            foreach (var child in node.ChildNodes) Visit(child, depth + 1);
            if (block) Break();
        }

        void Break()
        {
            if (builder.Length > 0 && builder[^1] != '\n') builder.Append('\n');
        }
    }
}
