using SonnetDB.SemanticContent;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace SonnetDB.DocumentParsing.Tests;

/// <summary>用 PdfPig 写入真实坐标和内容流，验证文本表格的识别、回退及来源合同。</summary>
public sealed class PdfTableLayoutTests
{
    private static readonly RagDocumentSource Source = new("ratings", "ratings.pdf", "application/pdf",
        new SemanticObjectReference("fixtures", "ratings.pdf", versionId: "v1"));
    private static readonly RagDocumentSource Layout = Source with { Preprocessing = "layout" };

    /// <summary>单页中的正文、表头和各数据单元格按原序定位，默认模式仍只产生一个页块。</summary>
    [Fact]
    public void Layout_PreservesCellCoordinatesRowContextAndManifestOffsets()
    {
        byte[] bytes = Build([new("Pump specifications", 72, 710), .. Grid(), new("Check inlet.", 72, 540)]);
        var plain = RagDocumentParser.Parse(Source, bytes);
        var snapshot = RagDocumentParser.Parse(Layout, bytes);

        Assert.Equal("2", plain.ParserVersion);
        Assert.Equal("page:1", Assert.Single(plain.Blocks).Id);
        Assert.Equal(SemanticContentSourceKind.Page, plain.Blocks[0].Location.Kind);
        Assert.Equal("sonnetdb.pdf-layout", snapshot.ParserId);
        Assert.Equal("3", snapshot.ParserVersion);
        Assert.Equal(plain.SourceHash, snapshot.SourceHash);
        Assert.Equal(1, snapshot.PageCount);
        Assert.Equal(11, snapshot.ParagraphCount);
        Assert.Equal(new[]
        {
            "Pump specifications", "Pump model", "Pressure (kPa)", "Mode",
            "Pump model: A17", "Pump model: A17\tPressure (kPa): 12.5", "Pump model: A17\tMode: Ready",
            "Pump model: B25", "Pump model: B25\tPressure (kPa): 37.0", "Pump model: B25\tMode: Off",
            "Check inlet.",
        }, snapshot.Blocks.Select(block => block.Text));
        Assert.Equal(SemanticContentSourceKind.Page, snapshot.Blocks[0].Location.Kind);
        Assert.Equal(SemanticContentSourceKind.Page, snapshot.Blocks[^1].Location.Kind);
        Assert.Equal(1, snapshot.Blocks[1].Location.RowNumber);
        Assert.Equal(new SemanticContentSourceLocation(SemanticContentSourceKind.TableCell, "ratings.pdf",
            pageNumber: 1, paragraphNumber: 6, tableNumber: 1, rowNumber: 2, columnNumber: 2),
            snapshot.Blocks[5].Location);
        Assert.Equal("page:1:table:1:row:3:column:3", snapshot.Blocks[9].Id);
        Assert.Equal(snapshot.Blocks.Count, snapshot.Blocks.Select(block => block.Id).Distinct().Count());
        Assert.Equal(snapshot.Blocks, RagDocumentParser.Parse(Layout, bytes).Blocks);

        var profile = new EmbeddingProfile("pdf-document-v1", "fixture", "fixture", "1", 2,
            supportedModalities: [SemanticContentModality.Document]);
        var chunks = RagDocumentParser.CreateManifest(snapshot, profile).Manifest.Chunks;
        Assert.Equal(snapshot.Blocks.Select(block => block.Location), chunks.Select(chunk => chunk.SourceLocation));
        Assert.Equal("ratings.pdf page 1 table 1 row 2 column 2", chunks[5].Section);
        Assert.All(chunks, chunk =>
        {
            int start = checked((int)chunk.StartOffset!.Value);
            int end = checked((int)chunk.EndOffset!.Value);
            Assert.Equal(chunk.Text, snapshot.Text[start..end]);
        });
    }

    /// <summary>空白页占物理页序，固定页边只留首次，表头不能随页边一起删除。</summary>
    [Fact]
    public void Layout_KeepsEachTableAcrossBlankPagesAndRepeatedMargins()
    {
        static Label[] Manual(string body) =>
        [
            new("Runbook", 72, 770, 9), new(body, 72, 710), .. Grid(), new("Restricted", 72, 25, 9),
        ];

        byte[] bytes = Build(Manual("Unit A"), [], Manual("Unit B"), Manual("Unit C"));
        var snapshot = RagDocumentParser.Parse(Layout, bytes);
        Assert.Equal(4, snapshot.PageCount);
        Assert.Equal(snapshot.Blocks.Count + 1, snapshot.ParagraphCount);
        Assert.Equal(new[] { "Runbook", "Unit A", "Restricted", "Unit B", "Unit C" },
            snapshot.Blocks.Where(b => b.Location.Kind == SemanticContentSourceKind.Page)
                .SelectMany(b => b.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries)));
        var headers = snapshot.Blocks.Where(b => b.Text == "Pressure (kPa)").ToArray();
        Assert.Equal(new int?[] { 1, 3, 4 }, headers.Select(b => b.Location.PageNumber));
        Assert.Equal(new int?[] { 1, 2, 3 }, headers.Select(b => b.Location.TableNumber));
        Assert.All(headers, b => Assert.Equal(1, b.Location.RowNumber));
    }

    /// <summary>一页可有两张表，明显较大的表头可标识纯文本表，下一页无表头的数据保持原文。</summary>
    [Fact]
    public void Layout_DoesNotCarryLabelsToTheNextTableOrPage()
    {
        byte[] bytes = Build(
            [
                .. Grid(), new("Operating states", 72, 520),
                new("Valve", 72, 460, 14), new("State", 270, 460, 14),
                new("Left", 72, 440), new("Closed", 270, 440),
                new("Right", 72, 420), new("Open", 270, 420),
            ],
            Grid()[3..]);
        var snapshot = RagDocumentParser.Parse(Layout, bytes);
        Assert.Equal("Operating states", snapshot.Blocks[9].Text);
        Assert.Equal("Valve: Right\tState: Open", snapshot.Blocks[^2].Text);
        Assert.Equal(2, snapshot.Blocks[^2].Location.TableNumber);
        Assert.Equal(3, snapshot.Blocks[^2].Location.RowNumber);
        Assert.Equal(RagDocumentParser.Parse(Source, bytes).Blocks[1], snapshot.Blocks[^1]);
    }

    /// <summary>不等宽、错位、缺项、稀疏或乱序的内容流不能只展开看似规则的前几行。</summary>
    [Fact]
    public void Layout_PreservesWholeAmbiguousTable()
    {
        var grid = Grid();
        AssertUnchanged(grid[..6]);
        AssertUnchanged([.. grid, new("C42", 72, 580)]);
        AssertUnchanged([.. grid, new("C42", 72, 580), new("43", 258, 580)]);
        AssertUnchanged([.. grid[..7], new("37.0", 278, 600), grid[8]]);
        AssertUnchanged([.. grid[..6], grid[8], grid[7], grid[6]]);
        AssertUnchanged([grid[0], new("pump MODEL", 258, 640), .. grid[2..]]);
        AssertUnchanged([grid[0], new("123", 258, 640), .. grid[2..]]);
        AssertUnchanged([
            new(new string('i', 65), 32, 640), grid[1], grid[2],
            grid[3] with { X = 32 }, grid[4], grid[5],
            grid[6] with { X = 32 }, grid[7], grid[8],
        ]);
    }

    /// <summary>同字号两栏短文、句子和单列正文无需推测表头或重新排版。</summary>
    [Fact]
    public void Layout_PreservesProseAndParallelColumns()
    {
        AssertUnchanged([
            new("Before work", 72, 640), new("After work", 270, 640),
            new("Check inlet", 72, 620), new("Check outlet", 270, 620),
            new("Close valve", 72, 600), new("Open valve", 270, 600),
        ]);
        AssertUnchanged([
            new("Inspection", 72, 640), new("Notes", 270, 640),
            new("Check area 1.", 72, 620), new("Report to staff.", 270, 620),
            new("Check area 2.", 72, 600), new("Inspect drains.", 270, 600),
        ]);
        AssertUnchanged([
            new("Inspection", 72, 640), new("Notes", 270, 640),
            new("Check area 1", 72, 620), new("Report to staff", 270, 620),
            new("Check area 2", 72, 600), new("Inspect drains", 270, 600),
        ]);
        AssertUnchanged([
            new("Pressure and flow", 72, 640), new("A17 takes 12.5 kPa", 72, 620), new("B25 takes 37 kPa", 72, 600),
        ]);
    }

    /// <summary>单元格数和继承表头后的字符数都要计量，超限或取消不返回部分结果。</summary>
    [Fact]
    public void Layout_ChargesExpandedTextAndCellCountAndHonorsCancellation()
    {
        byte[] bytes = Build(Grid());
        var snapshot = RagDocumentParser.Parse(Layout, bytes);
        Assert.Equal(9, snapshot.ParagraphCount);
        Assert.True(snapshot.Text.Length > RagDocumentParser.Parse(Source, bytes).Text.Length);
        var exact = new RagDocumentParseOptions { MaxCharacters = snapshot.Text.Length, MaxParagraphs = 9 };
        Assert.Equal(snapshot.Text, RagDocumentParser.Parse(Layout, bytes, exact).Text);
        Assert.Throws<InvalidDataException>(() => RagDocumentParser.Parse(Layout, bytes,
            exact with { MaxCharacters = snapshot.Text.Length - 1 }));
        Assert.Throws<InvalidDataException>(() => RagDocumentParser.Parse(Layout, bytes, exact with { MaxParagraphs = 8 }));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            RagDocumentParser.Parse(Layout, bytes, cancellationToken: new CancellationToken(true)));
    }

    internal static byte[] BuildRatings() => Build(Grid());

    private static Label[] Grid() =>
    [
        new("Pump model", 72, 640), new("Pressure (kPa)", 258, 640), new("Mode", 430, 640),
        new("A17", 72, 620), new("12.5", 258, 620), new("Ready", 430, 620),
        new("B25", 72, 600), new("37.0", 258, 600), new("Off", 430, 600),
    ];

    private static void AssertUnchanged(Label[] labels)
    {
        byte[] bytes = Build(labels);
        var plain = RagDocumentParser.Parse(Source, bytes);
        var snapshot = RagDocumentParser.Parse(Layout, bytes);
        Assert.Equal(plain.Text, snapshot.Text);
        Assert.Equal(plain.Blocks, snapshot.Blocks);
    }

    private static byte[] Build(params Label[][] pages)
    {
        using var pdf = new PdfDocumentBuilder();
        var font = pdf.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var labels in pages)
        {
            var page = pdf.AddPage(600, 800);
            foreach (var label in labels)
                page.AddText(label.Text, label.Size, new PdfPoint(label.X, label.Y), font);
        }
        return pdf.Build();
    }

    private readonly record struct Label(string Text, int X, int Y, int Size = 12);
}
