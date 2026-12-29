using OfficeIMO.Reader;
using OfficeIMO.Reader.All;
using SonnetDB.SemanticContent;

namespace SonnetDB.DocumentParsing;

/// <summary>通过 OfficeIMO.Reader.All 读取当前解析层尚未专门实现的本地文档格式。</summary>
internal static class OfficeIMOReaderParser
{
    internal const string ParserId = "sonnetdb.officeimo-reader";
    internal const string ParserVersion = "4.1.0";

    private static readonly OfficeDocumentReader Reader = new OfficeDocumentReaderBuilder()
        .AddAllOfficeIMOHandlers(new ReaderAllOptions
        {
            IncludeLegacyWord = true,
            IncludeLegacySpreadsheet = true,
            IncludeProject = true,
        })
        .Build();

    internal static bool SupportsExtension(string extension)
        => extension is
            ".accdb" or ".ad" or ".adoc" or ".asciidoc" or ".ass" or ".bat" or ".bz2"
            or ".c" or ".cab" or ".cb7" or ".cbr" or ".cbt" or ".cbz" or ".cmd" or ".cpp"
            or ".cs" or ".csproj" or ".dbf" or ".deb" or ".djvu" or ".docbook" or ".docm"
            or ".dotm" or ".dotx" or ".eml" or ".emlx" or ".fs" or ".fsproj" or ".gz"
            or ".h" or ".hpp" or ".ipynb" or ".java" or ".js" or ".jsx" or ".key"
            or ".latex" or ".mbox" or ".mht" or ".mhtml" or ".mpp" or ".mpt" or ".mpx"
            or ".msi" or ".msg" or ".numbers" or ".oft" or ".olm" or ".oab" or ".one"
            or ".onepkg" or ".opml" or ".ost" or ".pages" or ".pkg" or ".potm" or ".potx"
            or ".pst" or ".ps1"
            or ".pub" or ".py" or ".rar" or ".rar5" or ".rs" or ".rpm" or ".srt" or ".ssa"
            or ".sh" or ".sub" or ".tar" or ".tex" or ".tgz" or ".tnef" or ".toml" or ".ts"
            or ".tsx" or ".vcard" or ".vcf" or ".vssm" or ".vssx" or ".vstm" or ".vstx"
            or ".vsd" or ".vsdm" or ".vsdx" or ".vtt" or ".wim" or ".xar" or ".xlsb"
            or ".xlam" or ".xlsm" or ".xltm" or ".xltx" or ".xps" or ".oxps" or ".xz"
            or ".7z" or ".zip" or ".zst";

    internal static void Read(ReadOnlyMemory<byte> bytes, string part, DocumentText output)
    {
        output.Token.ThrowIfCancellationRequested();
        var options = ReaderOptions.CreateSafeIngestion();
        options.MaxInputBytes = output.Limits.MaxBytes;
        options.MaxChars = output.Limits.MaxCharacters;
        options.MaxTableRows = output.Limits.MaxParagraphs;
        options.LayoutTimeout = output.Limits.MaxDuration;
        options.ThrowOnInvalidTextBytes = true;
        OfficeDocumentReadResult result = Reader.ReadDocument(bytes.ToArray(), part, options, output.Token);

        if (result.Pages is { Count: > 0 } pages)
        {
            for (int i = 0; i < pages.Count; i++)
                output.NextPart();
        }

        int emitted = 0;
        foreach (ReaderChunk chunk in result.Chunks)
        {
            output.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(chunk.Text))
                continue;
            emitted++;
            Add(chunk.Text, chunk.Location, emitted);
        }

        if (emitted == 0)
        {
            foreach (OfficeDocumentBlock block in result.Blocks)
            {
                output.Token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(block.Text))
                    continue;
                emitted++;
                Add(block.Text, block.Location, emitted);
            }
        }

        if (emitted == 0)
        {
            string text = result.GetText(output.Token);
            if (!string.IsNullOrWhiteSpace(text))
                Add(text, null, 1);
        }

        if (emitted == 0)
            throw new InvalidDataException("OfficeIMO 未提取到可索引正文。");

        void Add(string text, ReaderLocation? location, int ordinal)
        {
            SemanticContentSourceLocation source = ToSourceLocation(location, part, ordinal);
            output.Add(text, source, FormattableString.Invariant($"{ParserId}:{ordinal}"));
        }
    }

    private static SemanticContentSourceLocation ToSourceLocation(
        ReaderLocation? location, string part, int ordinal)
    {
        string source = string.IsNullOrWhiteSpace(location?.Path) ? part : location.Path!;
        if (location?.PageNumber is int page && page > 0)
            return new(SemanticContentSourceKind.Page, source, pageNumber: page);
        if (location?.Slide is int slide && slide > 0)
            return new(SemanticContentSourceKind.Slide, source) { PartNumber = slide };
        int paragraph = location?.SourceBlockIndex is int index && index >= 0 ? index + 1 : ordinal;
        return new(SemanticContentSourceKind.Paragraph, source, paragraphNumber: paragraph);
    }
}
