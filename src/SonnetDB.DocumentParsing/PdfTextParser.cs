using System.IO.Compression;
using SonnetDB.SemanticContent;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Tokens;

namespace SonnetDB.DocumentParsing;

internal static class PdfTextParser
{
    internal static void Read(ReadOnlyMemory<byte> bytes, string part, DocumentText output, bool layoutAware = false)
    {
        if (!bytes.Span.StartsWith("%PDF-"u8) || bytes.Span.LastIndexOf("%%EOF"u8) < Math.Max(0, bytes.Length - 1024))
            throw new InvalidDataException("PDF 头或尾部无效。");
        using var pdf = PdfDocument.Open(bytes, new ParsingOptions
        {
            UseLenientParsing = false,
            SkipMissingFonts = false,
            UseActualText = true,
            MaxStackDepth = 100,
            FilterProvider = new BoundedFilters(output),
        });
        if (pdf.IsEncrypted || pdf.NumberOfPages > output.Limits.MaxPages)
            throw new InvalidDataException("PDF 已加密或页数超限。");
        var layout = layoutAware && pdf.NumberOfPages >= PdfPageLayout.MinimumPages
            ? new PdfPageLayout(output) : null;
        for (int i = 1; i <= pdf.NumberOfPages; i++)
        {
            output.NextPart();
            var page = pdf.GetPage(i);
            output.Token.ThrowIfCancellationRequested();
            if (page.Letters.Count > output.Limits.MaxCharacters)
                throw new InvalidDataException("PDF 页文本超限。");
            string text = ContentOrderTextExtractor.GetText(page);
            if (string.IsNullOrWhiteSpace(text) && page.NumberOfImages != 0)
                throw new InvalidDataException("PDF 包含未识别的扫描页。请先对扫描页做 OCR。");
            if (layout is null)
                AddPage(i, text);
            else
                layout.Collect(page, text);
        }
        if (layout is not null)
        {
            for (int i = 1; i <= pdf.NumberOfPages; i++)
            {
                output.Token.ThrowIfCancellationRequested();
                AddPage(i, layout.GetText(i));
            }
        }

        void AddPage(int number, string text)
            => output.Add(text, new(SemanticContentSourceKind.Page, part, pageNumber: number),
                FormattableString.Invariant($"page:{number}"));
    }

    // PdfPig 负责字体、页面树和解码参数。累计每层过滤器输出，对 Flate 在分配完整输出前检查解压量。
    private sealed class BoundedFilters(DocumentText output) : IFilterProvider
    {
        private readonly IFilterProvider _defaults = DefaultFilterProvider.Instance;
        private long _remaining = output.Limits.MaxDecompressedBytes;

        public IReadOnlyList<IFilter> GetFilters(DictionaryToken dictionary)
            => Wrap(_defaults.GetFilters(dictionary));

        public IReadOnlyList<IFilter> GetNamedFilters(IReadOnlyList<NameToken> names)
            => Wrap(_defaults.GetNamedFilters(names));

        public IReadOnlyList<IFilter> GetAllFilters() => Wrap(_defaults.GetAllFilters());

        private IFilter[] Wrap(IReadOnlyList<IFilter> filters)
        {
            if (filters.Count > 16) throw new InvalidDataException();
            return filters.Select(filter => (IFilter)new Limited(filter, this)).ToArray();
        }

        private Memory<byte> Decode(IFilter filter, Memory<byte> input, DictionaryToken dictionary, int index)
        {
            output.Token.ThrowIfCancellationRequested();
            if (filter is FlateFilter)
            {
                using var compressed = new MemoryStream(input.ToArray(), writable: false);
                using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
                Span<byte> buffer = stackalloc byte[8192];
                for (long total = 0; total <= _remaining;)
                {
                    output.Token.ThrowIfCancellationRequested();
                    int count = zlib.Read(buffer);
                    if (count == 0) break;
                    total += count;
                    if (total > _remaining) throw new InvalidDataException("PDF 解压超限。");
                }
            }
            else if (filter is not (Ascii85Filter or AsciiHexDecodeFilter))
            {
                throw new InvalidDataException("PDF 内容流过滤器不受支持。");
            }
            Memory<byte> result = filter.Decode(input, dictionary, this, index);
            if ((_remaining -= result.Length) < 0) throw new InvalidDataException("PDF 解码总量超限。");
            return result;
        }

        private sealed class Limited(IFilter filter, BoundedFilters owner) : IFilter
        {
            public bool IsSupported => filter.IsSupported;

            public Memory<byte> Decode(Memory<byte> input, DictionaryToken dictionary, IFilterProvider provider, int index)
                => owner.Decode(filter, input, dictionary, index);
        }
    }
}
