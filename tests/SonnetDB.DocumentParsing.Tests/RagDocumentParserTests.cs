using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SonnetDB.Cli;
using SonnetDB.DocumentParsing;
using SonnetDB.SemanticContent;
using XLibur.Excel;
using Xunit;

namespace SonnetDB.DocumentParsing.Tests;

public sealed class RagDocumentParserTests
{
    private static readonly SemanticObjectReference SourceReference
        = new("fixtures", "manuals/example", versionId: "version-1", eTag: "etag-1");

    [Fact]
    public void ParsePdf_ExtractsPageTextAndSourceLocation()
    {
        byte[] bytes = CreatePdf("first page", "second page");

        RagDocumentTextSnapshot snapshot = Parse("manual.pdf", "application/pdf", bytes);

        Assert.Equal("sonnetdb.pdf-text", snapshot.ParserId);
        Assert.Equal(2, snapshot.PageCount);
        Assert.Equal(2, snapshot.Blocks.Count);
        Assert.Equal("first page", snapshot.Blocks[0].Text);
        Assert.Equal(1, snapshot.Blocks[0].Location.PageNumber);
        Assert.Equal("second page", snapshot.Blocks[1].Text);
        Assert.Equal(2, snapshot.Blocks[1].Location.PageNumber);
        Assert.Contains("first page\nsecond page", snapshot.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseDocx_ExtractsParagraphsAndTableCells()
    {
        byte[] bytes = CreateDocx("""
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
              <w:body>
                <w:p><w:r><w:t>intro paragraph</w:t></w:r></w:p>
                <w:tbl>
                  <w:tr>
                    <w:tc><w:p><w:r><w:t>left cell</w:t></w:r></w:p></w:tc>
                    <w:tc><w:p><w:r><w:t>right cell</w:t></w:r></w:p></w:tc>
                  </w:tr>
                </w:tbl>
              </w:body>
            </w:document>
            """);

        RagDocumentTextSnapshot snapshot = Parse(
            "manual.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            bytes);

        Assert.Equal("sonnetdb.docx-text", snapshot.ParserId);
        Assert.Equal(3, snapshot.ParagraphCount);
        Assert.Equal(3, snapshot.Blocks.Count);
        Assert.Equal(SemanticContentSourceKind.Paragraph, snapshot.Blocks[0].Location.Kind);
        Assert.Equal(1, snapshot.Blocks[0].Location.ParagraphNumber);
        Assert.Equal(SemanticContentSourceKind.TableCell, snapshot.Blocks[1].Location.Kind);
        Assert.Equal(1, snapshot.Blocks[1].Location.TableNumber);
        Assert.Equal(1, snapshot.Blocks[1].Location.RowNumber);
        Assert.Equal(1, snapshot.Blocks[1].Location.ColumnNumber);
        Assert.Equal("left cell", snapshot.Blocks[1].Text);
        Assert.Equal(2, snapshot.Blocks[2].Location.ColumnNumber);
        Assert.Contains("right cell", snapshot.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("guide.adoc", "= Field guide\n\n== Repair\n\nUse 24 V.")]
    [InlineData("guide.tex", "\\section{Repair}\nUse 24 V.")]
    public void Parse_UsesOfficeIMOReaderForAdditionalTextFormats(string fileName, string text)
    {
        RagDocumentTextSnapshot snapshot = Parse(fileName, "text/plain", Encoding.UTF8.GetBytes(text));

        Assert.Equal("sonnetdb.officeimo-reader", snapshot.ParserId);
        Assert.Equal("4.1.0", snapshot.ParserVersion);
        Assert.Contains("Repair", snapshot.Text, StringComparison.Ordinal);
        Assert.Contains("24 V", snapshot.Text, StringComparison.Ordinal);
        Assert.All(snapshot.Blocks, block => Assert.Equal(SemanticContentSourceKind.Paragraph, block.Location.Kind));
    }

    [Fact]
    public void Parse_UsesOfficeIMOReaderForJupyterNotebook()
    {
        const string notebook = """
            {
              "cells": [
                { "cell_type": "markdown", "metadata": {}, "source": ["# Pump\n", "Use 24 V."] },
                { "cell_type": "code", "execution_count": null, "metadata": {}, "outputs": [], "source": ["print('ok')"] }
              ],
              "metadata": {},
              "nbformat": 4,
              "nbformat_minor": 5
            }
            """;

        RagDocumentTextSnapshot snapshot = Parse("guide.ipynb", "application/octet-stream",
            Encoding.UTF8.GetBytes(notebook));

        Assert.Equal("sonnetdb.officeimo-reader", snapshot.ParserId);
        Assert.Contains("Pump", snapshot.Text, StringComparison.Ordinal);
        Assert.Contains("Use 24 V", snapshot.Text, StringComparison.Ordinal);
        Assert.Contains("print('ok')", snapshot.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void LayoutDocx_GroupsProcedureUnderHeadingsAndKeepsCellsAddressable()
    {
        byte[] bytes = CreateDocx("""
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
              <w:body>
                <w:p><w:pPr><w:pStyle w:val="Heading1"/></w:pPr><w:r><w:t>Pump</w:t></w:r></w:p>
                <w:p><w:pPr><w:outlineLvl w:val="1"/></w:pPr><w:r><w:t>Repair</w:t></w:r></w:p>
                <w:p><w:r><w:t>Lock</w:t></w:r></w:p>
                <w:p><w:r><w:t>Drain</w:t></w:r></w:p>
                <w:tbl><w:tr><w:tc><w:p><w:r><w:t>24 V</w:t></w:r></w:p></w:tc></w:tr></w:tbl>
              </w:body>
            </w:document>
            """);
        var source = new RagDocumentSource("manual", "guide.docx", null, SourceReference);
        var plain = RagDocumentParser.Parse(source, bytes);
        var doc = RagDocumentParser.Parse(source with { Preprocessing = "layout" }, bytes);
        Assert.Equal("sonnetdb.docx-layout", doc.ParserId);
        Assert.Equal("3", doc.ParserVersion);
        Assert.All(doc.Blocks, block => Assert.Equal(2, block.ParentSectionNumber));
        Assert.All(plain.Blocks, block => Assert.Null(block.ParentSectionNumber));
        Assert.Equal(plain.SourceHash, doc.SourceHash);
        Assert.Equal(plain.MimeType, doc.MimeType);
        Assert.Equal(5, plain.Blocks.Count);
        Assert.Equal(2, doc.Blocks.Count);
        Assert.Equal("Pump / Repair\nLock\nDrain", doc.Blocks[0].Text);
        Assert.Equal(3, doc.Blocks[0].Location.ParagraphNumber);
        Assert.Equal("Pump / Repair\n24 V", doc.Blocks[1].Text);
        Assert.Equal(plain.Blocks[4].Location, doc.Blocks[1].Location);
        Assert.Throws<InvalidDataException>(() => RagDocumentParser.Parse(source with { Preprocessing = "unknown" }, bytes));
    }

    [Fact]
    public void LayoutMarkdown_IsolatesCodeAndTableAndKeepsTextModality()
    {
        const string text = """
            # Motor
            ## Repair
            Stop.

            Drain.

            ~~~sh
            # comment
            exit
            ~~~
            | Model | V |
            | --- | --- |
            | A | 24 |
            ## Start
            Go.
            """;
        var source = new RagDocumentSource("manual", "guide.md", null, SourceReference);
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        Assert.Single(RagDocumentParser.Parse(source, bytes).Blocks);
        var doc = RagDocumentParser.Parse(source with { Preprocessing = "layout" }, bytes);
        Assert.Equal("sonnetdb.markdown-layout", doc.ParserId);
        Assert.Equal("3", doc.ParserVersion);
        Assert.Equal([2, 2, 2, 7], doc.Blocks.Select(b => b.ParentSectionNumber!.Value));
        Assert.Equal(SemanticContentModality.Text, doc.Modality);
        Assert.Equal(4, doc.Blocks.Count);
        Assert.Equal("Motor / Repair\nStop.\nDrain.", doc.Blocks[0].Text);
        Assert.Equal(3, doc.Blocks[0].Location.ParagraphNumber);
        Assert.Equal("Motor / Repair\n~~~sh\n# comment\nexit\n~~~", doc.Blocks[1].Text);
        Assert.Equal("Motor / Repair\nModel: A\tV: 24", doc.Blocks[2].Text);
        Assert.Equal(6, doc.Blocks[2].Location.ParagraphNumber);
        Assert.Equal(1, doc.Blocks[2].Location.TableNumber);
        Assert.Equal(2, doc.Blocks[2].Location.RowNumber);
        Assert.Equal("Motor / Start\nGo.", doc.Blocks[3].Text);
        Assert.Throws<InvalidDataException>(() => RagDocumentParser.Parse(source with { Preprocessing = "unknown" }, bytes));
    }

    [Fact]
    public void LayoutMarkdown_RepeatedHeadingsAreDistinctAndPreambleIsUnmarked()
    {
        var source = new RagDocumentSource("manual", "guide.md", null, SourceReference) { Preprocessing = "layout" };
        var snapshot = RagDocumentParser.Parse(source, "intro\n# Same\nbody\n# Same\nbody"u8.ToArray());
        Assert.Equal(new int?[] { null, 2, 4 }, snapshot.Blocks.Select(b => b.ParentSectionNumber));
        var profile = new EmbeddingProfile("fixture", "fixture", "fixture", "1", 2,
            supportedModalities: [SemanticContentModality.Text]);
        var manifest = RagDocumentParser.CreateManifest(snapshot, profile).Manifest;
        Assert.Equal(new int?[] { null, 2, 4 }, manifest.Chunks.Select(c => c.ParentSectionNumber));
    }

    [Fact]
    public void ParseXlsx_UsesXLiburAndPreservesWorksheetRowSource()
    {
        byte[] bytes;
        using (var workbook = new XLWorkbook())
        {
            var sheet = workbook.Worksheets.Add("Measurements");
            sheet.Cell("A1").Value = "device";
            sheet.Cell("B1").Value = 42;
            sheet.Cell("A2").Value = "sensor-01";
            sheet.Cell("B2").FormulaA1 = "=SUM(40,2)";
            using var output = new MemoryStream();
            workbook.SaveAs(output);
            bytes = output.ToArray();
        }

        RagDocumentTextSnapshot snapshot = Parse(
            "measurements.xlsx",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            bytes);

        Assert.Equal("sonnetdb.spreadsheet", snapshot.ParserId);
        Assert.Equal(1, snapshot.PageCount);
        Assert.Contains("device\t42", snapshot.Text, StringComparison.Ordinal);
        Assert.Contains("sensor-01", snapshot.Text, StringComparison.Ordinal);
        Assert.Equal(SemanticContentSourceKind.SheetRow, snapshot.Blocks[0].Location.Kind);
        Assert.Equal("Measurements", snapshot.Blocks[0].Location.Part);
        Assert.Equal(1, snapshot.Blocks[0].Location.PartNumber);
    }

    [Fact]
    public void CreateManifest_PreservesParserMetadataAndChunkSourceLocation()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("one paragraph");
        RagDocumentTextSnapshot snapshot = Parse("manual.txt", "text/plain", bytes);
        var profile = new EmbeddingProfile(
            "fixture-document-v1", "fixture", "fixture", "1", 2,
            supportedModalities: [SemanticContentModality.Text]);

        RagDocumentManifestResult result = RagDocumentParser.CreateManifest(snapshot, profile);

        Assert.Equal(snapshot.SourceHash, result.Manifest.ContentHash);
        Assert.Equal("sonnetdb.plain-text", result.Manifest.ParserId);
        Assert.Equal("2", result.Manifest.ParserVersion);
        Assert.Single(result.Manifest.Chunks);
        Assert.Equal(SemanticContentSourceKind.Paragraph, result.Manifest.Chunks[0].SourceLocation!.Kind);
        Assert.Equal("manual.txt paragraph 1", result.Manifest.Chunks[0].Section);
    }

    [Fact]
    public void Parse_RejectsCorruptDocxAndSizeLimitBeforeReturningPartialSnapshot()
    {
        var source = new RagDocumentSource("manual", "manual.docx", null, SourceReference);
        Assert.Throws<InvalidDataException>(() => RagDocumentParser.Parse(
            source, Encoding.ASCII.GetBytes("not a zip")));
        Assert.Throws<InvalidDataException>(() => RagDocumentParser.Parse(
            source, new byte[32], new RagDocumentParseOptions { MaxBytes = 16 }));
    }

    [Fact]
    public void CliDryRun_DocumentBundleParsesWithoutOpeningDatabaseAndReportsAuditMetadata()
    {
        string root = Path.Combine(Path.GetTempPath(), "sndb-document-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string documentPath = Path.Combine(root, "manual.docx");
            File.WriteAllBytes(documentPath, CreateDocx("""
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:body><w:p><w:r><w:t>CLI document</w:t></w:r></w:p></w:body>
                </w:document>
                """));
            string bundlePath = Path.Combine(root, "bundle.json");
            var profile = new EmbeddingProfile("cli-document-v1", "openai", "fixture", "1", 2,
                supportedModalities: [SemanticContentModality.Document],
                dataEgressPolicy: new(SemanticDataEgressMode.ConfiguredProvider, "https://embedding.example/v1/"));
            var bundle = new RagCliBundle
            {
                Profile = profile,
                Documents = [new RagCliDocumentReference(documentPath)],
            };
            File.WriteAllText(bundlePath, JsonSerializer.Serialize(bundle, RagCliJsonContext.Default.RagCliBundle));
            var output = new StringWriter();
            int code = new RagCommandRunner(output).Run([
                "rag", "ingest", "--input", bundlePath, "--path", Path.Combine(root, "db"),
                "--stream", "docs", "--dry-run", "--endpoint", "https://embedding.example/v1/",
                "--api-key-env", "SNDB_DOCUMENT_TEST_KEY", "--allow-egress", "--audit", Path.Combine(root, "audit.jsonl"),
            ]);

            Assert.Equal(0, code);
            using JsonDocument report = JsonDocument.Parse(output.ToString());
            Assert.Equal("validated", report.RootElement.GetProperty("status").GetString());
            Assert.Equal("sonnetdb.docx-text", report.RootElement.GetProperty("documents")[0].GetProperty("parserId").GetString());
            Assert.False(Directory.Exists(Path.Combine(root, "db")));
            Assert.False(File.Exists(Path.Combine(root, "audit.jsonl")));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static RagDocumentTextSnapshot Parse(string fileName, string mimeType, byte[] bytes)
    {
        var source = new RagDocumentSource("manual", fileName, mimeType, SourceReference);
        return RagDocumentParser.Parse(source, bytes);
    }

    private static byte[] CreateDocx(string xml)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(archive, "[Content_Types].xml", """
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml" />
                  <Default Extension="xml" ContentType="application/xml" />
                  <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml" />
                </Types>
                """);
            AddEntry(archive, "_rels/.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml" />
                </Relationships>
                """);
            AddEntry(archive, "word/document.xml", xml);
        }
        return output.ToArray();
    }

    private static void AddEntry(ZipArchive archive, string name, string text)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name);
        using Stream stream = entry.Open();
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static byte[] CreatePdf(params string[] pages)
    {
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [{string.Join(' ', pages.Select((_, index) => $"{index + 3} 0 R"))}] /Count {pages.Length} >>",
        };
        int firstContentObject = pages.Length + 3;
        for (int index = 0; index < pages.Length; index++)
        {
            objects.Add($"<< /Type /Page /Parent 2 0 R /Resources << /Font << /F1 {firstContentObject + pages.Length} 0 R >> >> /MediaBox [0 0 612 792] /Contents {firstContentObject + index} 0 R >>");
        }
        foreach (string page in pages)
        {
            string content = $"BT /F1 12 Tf 72 720 Td ({page}) Tj ET\n";
            int length = Encoding.ASCII.GetByteCount(content);
            objects.Add($"<< /Length {length} >>\nstream\n{content}endstream");
        }
        objects.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");

        var builder = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int> { 0 };
        for (int index = 0; index < objects.Count; index++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(builder.ToString()));
            builder.Append(index + 1).Append(" 0 obj\n").Append(objects[index]).Append("\nendobj\n");
        }
        int xref = Encoding.ASCII.GetByteCount(builder.ToString());
        builder.Append("xref\n0 ").Append(objects.Count + 1).Append("\n");
        builder.Append("0000000000 65535 f \n");
        for (int index = 1; index < offsets.Count; index++)
            builder.Append(offsets[index].ToString("D10", System.Globalization.CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        builder.Append("trailer\n<< /Size ").Append(objects.Count + 1).Append(" /Root 1 0 R >>\nstartxref\n")
            .Append(xref).Append("\n%%EOF\n");
        return Encoding.ASCII.GetBytes(builder.ToString());
    }
}
