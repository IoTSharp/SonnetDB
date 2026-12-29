using System.Text;
using System.Text.Json;
using SonnetDB.Cli;
using SonnetDB.SemanticContent;
using XLibur.Excel;
using Xunit;

namespace SonnetDB.DocumentParsing.Tests;

public sealed class SpreadsheetLayoutTests
{
    private static readonly RagDocumentSource Source = new("specs", "specs.csv", null,
        new("manuals", "specs.csv", versionId: "v1"))
    {
        Preprocessing = "layout",
    };

    [Fact]
    public void Csv_LinksColumnsToValuesAndRetainsPhysicalRows()
    {
        var bytes = "型号,额定电压,备注\nAB7,24V,\"单相,室内\"\nAB8,48V,\n"u8.ToArray();
        var plain = RagDocumentParser.Parse(Source with { Preprocessing = null }, bytes);
        var layout = RagDocumentParser.Parse(Source, bytes);
        Assert.Equal(plain.SourceHash, layout.SourceHash);
        Assert.Equal("sonnetdb.spreadsheet", plain.ParserId);
        Assert.Equal(3, plain.Blocks.Count);
        Assert.Equal("sonnetdb.spreadsheet-layout", layout.ParserId);
        Assert.Equal(3, layout.ParagraphCount);
        Assert.Equal(2, layout.Blocks.Count);
        Assert.Equal("型号: AB7\t额定电压: 24V\t备注: 单相,室内", layout.Blocks[0].Text);
        Assert.Equal("型号: AB8\t额定电压: 48V\t备注:", layout.Blocks[1].Text);
        Assert.Equal(plain.Blocks[2].Location, layout.Blocks[1].Location);
        var profile = new EmbeddingProfile("fixture", "fixture", "fixture", "1", 2,
            supportedModalities: [SemanticContentModality.Document]);
        var manifest = RagDocumentParser.CreateManifest(layout, profile).Manifest;
        Assert.Equal(3, manifest.Chunks[1].SourceLocation!.RowNumber);
        Assert.Equal("data row 3", manifest.Chunks[1].Section);
        Assert.All(manifest.Chunks, chunk => Assert.Equal(chunk.Text,
            layout.Text[checked((int)chunk.StartOffset!.Value)..checked((int)chunk.EndOffset!.Value)]));
    }

    [Theory]
    [InlineData("Model,model\nA,1", "Model\tmodel\nA\t1")]
    [InlineData("id,,volt\nA,1,2", "id\t\tvolt\nA\t1\t2")]
    [InlineData("1,2\nA,1", "1\t2\nA\t1")]
    [InlineData("Model,V", "Model\tV")]
    [InlineData("Model,V\nA\nB,48", "Model\tV\nA\nB\t48")]
    [InlineData("Model,V\nA,24\nSummary\nB,48", "Model: A\tV: 24\nSummary\nB\t48")]
    public void Csv_ConservativeFallbackKeepsMismatchesUnlabelled(string csv, string expected)
        => Assert.Equal(expected, RagDocumentParser.Parse(Source, Encoding.UTF8.GetBytes(csv)).Text);

    [Fact]
    public void Tsv_AccountsForHeaderAndExpandedTextBeforeReturning()
    {
        var tsv = new RagDocumentSource("specs", "specs.tsv", null, Source.ObjectReference) { Preprocessing = "layout" };
        var bytes = "Part\tPower\nA\t20W\nB\t30W"u8.ToArray();
        var parsed = RagDocumentParser.Parse(tsv, bytes);
        Assert.Equal("Part: A\tPower: 20W\nPart: B\tPower: 30W", parsed.Text);
        Assert.Throws<InvalidDataException>(() => RagDocumentParser.Parse(tsv, bytes, new() { MaxParagraphs = 2 }));
        Assert.Throws<InvalidDataException>(() => RagDocumentParser.Parse(tsv, bytes, new() { MaxCharacters = parsed.Text.Length - 1 }));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => RagDocumentParser.Parse(tsv, bytes, cancellationToken: cancelled.Token));
    }

    [Fact]
    public void Xlsx_DoesNotCarryHeadersAcrossWorksheets()
    {
        using var workbook = new XLWorkbook();
        var motor = workbook.Worksheets.Add("motor");
        motor.Cell("A1").Value = "Model";
        motor.Cell("B1").Value = "Voltage";
        motor.Cell("A3").Value = "X";
        motor.Cell("B3").Value = "24V";
        var valve = workbook.Worksheets.Add("valve");
        valve.Cell("A1").Value = "Part";
        valve.Cell("B1").Value = "Pressure";
        valve.Cell("A2").Value = "Y";
        valve.Cell("B2").Value = "10bar";
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        var source = new RagDocumentSource("specs", "specs.xlsx", null, Source.ObjectReference) { Preprocessing = "layout" };
        var snapshot = RagDocumentParser.Parse(source, stream.ToArray());
        Assert.Equal(2, snapshot.PageCount);
        Assert.Equal("Model: X\tVoltage: 24V\nPart: Y\tPressure: 10bar", snapshot.Text);
        Assert.Equal(3, snapshot.Blocks[0].Location.RowNumber);
        Assert.Equal("valve", snapshot.Blocks[1].Location.Part);
        Assert.Equal(2, snapshot.Blocks[1].Location.PartNumber);
    }

    [Fact]
    public void Json_HasNoSpecializedIngestionPath()
    {
        const string text = """{"pages":[{"blocks":[{"text":"hello"}]}]}""";
        var json = new RagDocumentSource("doc", "specs.json", null, Source.ObjectReference);
        var bytes = Encoding.UTF8.GetBytes(text);
        Assert.Equal(text, RagDocumentParser.Parse(json, bytes).Text);
        Assert.Throws<InvalidDataException>(() => RagDocumentParser.Parse(json with { Preprocessing = "layout" }, bytes));
    }

    [Fact]
    public void CliDryRun_ReportsLayoutParserWithoutBodyOrDatabase()
    {
        var root = Directory.CreateTempSubdirectory("sndb-sheet-layout-");
        try
        {
            string path = Path.Combine(root.FullName, "specs.csv");
            File.WriteAllText(path, "Model,V\nPRIVATE_PART,48");
            var bundle = new RagCliBundle
            {
                Profile = new("model", "fixture", "fixture", "1", 2, supportedModalities: [SemanticContentModality.Document]),
                Documents = [new RagCliDocumentReference(path, Preprocessing: "layout")],
            };
            string input = Path.Combine(root.FullName, "bundle.json");
            string db = Path.Combine(root.FullName, "db");
            File.WriteAllText(input, JsonSerializer.Serialize(bundle, RagCliJsonContext.Default.RagCliBundle));
            var output = new StringWriter();
            Assert.Equal(0, new RagCommandRunner(output).Run([
                "rag", "ingest", "--input", input, "--path", db, "--stream", "docs", "--dry-run",
            ]));
            Assert.Contains("sonnetdb.spreadsheet-layout", output.ToString());
            Assert.DoesNotContain("PRIVATE_PART", output.ToString());
            Assert.False(Directory.Exists(db));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
