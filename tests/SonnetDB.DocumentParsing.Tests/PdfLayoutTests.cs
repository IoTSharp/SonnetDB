using SonnetDB.SemanticContent;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace SonnetDB.DocumentParsing.Tests;

public sealed class PdfLayoutTests
{
    private static readonly RagDocumentSource Source = new("pump", "pump.pdf", "application/pdf",
        new SemanticObjectReference("fixtures", "pump.pdf", versionId: "v1", eTag: "etag-1"));
    private static readonly RagDocumentSource Layout = Source with { Preprocessing = "layout" };

    [Fact]
    public void Layout_KeepsFirstMarginsAndPhysicalPageNumbersAcrossBlankPages()
    {
        byte[] bytes = Build([], Manual("Inspect pump A"), [], Manual("Inspect pump B"), Manual("Inspect pump C"));
        var original = RagDocumentParser.Parse(Source, bytes);
        var snapshot = RagDocumentParser.Parse(Layout, bytes);

        Assert.Equal("sonnetdb.pdf-text", original.ParserId);
        Assert.Equal("sonnetdb.pdf-layout", snapshot.ParserId);
        Assert.Equal(original.SourceHash, snapshot.SourceHash);
        Assert.Equal(5, snapshot.PageCount);
        Assert.Equal(5, snapshot.ParagraphCount);
        Assert.Equal(3, snapshot.Blocks.Count);
        Assert.All(original.Blocks, block =>
        {
            Assert.StartsWith("Runbook", block.Text);
            Assert.EndsWith("Confidential", block.Text);
        });
        Assert.Equal(original.Blocks[0].Text, snapshot.Blocks[0].Text);
        Assert.Equal(2, snapshot.Blocks[0].Location.PageNumber);
        Assert.Equal("page:4", snapshot.Blocks[1].Id);
        Assert.Equal(4, snapshot.Blocks[1].Location.PageNumber);
        Assert.Equal("Inspect pump B", snapshot.Blocks[1].Text);
        Assert.Equal(5, snapshot.Blocks[2].Location.PageNumber);
        Assert.Equal("Inspect pump C", snapshot.Blocks[2].Text);
        Assert.Equal(snapshot.Blocks[0].Text + "\nInspect pump B\nInspect pump C", snapshot.Text);
    }

    [Fact]
    public void Layout_DoesNotRemoveMatchingBodyTextOrChangingFooters()
    {
        byte[] bytes = Build(
            [(770, 9, "Runbook"), (650, 12, "Runbook"), (620, 12, "Inspect pump A"), (25, 9, "Part 1")],
            [(770, 9, "Runbook"), (650, 12, "Runbook"), (620, 12, "Inspect pump B"), (25, 9, "Part 2")],
            [(770, 9, "Runbook"), (650, 12, "Runbook"), (620, 12, "Inspect pump C"), (25, 9, "Part 3")]);
        var snapshot = RagDocumentParser.Parse(Layout, bytes);

        Assert.Equal(new[] { "Runbook", "Inspect pump B", "Part 2" },
            snapshot.Blocks[1].Text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(new[] { "Runbook", "Inspect pump C", "Part 3" },
            snapshot.Blocks[2].Text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void Layout_PreservesMovingLabelsWarningsAndMeasurements()
    {
        AssertUnchanged(Build(
            [(770, 9, "Runbook"), (650, 12, "Inspect pump A"), (25, 9, "Isolate power!")],
            [(772, 9, "Runbook"), (650, 12, "Inspect pump B"), (25, 9, "Isolate power!")],
            [(774, 9, "Runbook"), (650, 12, "Inspect pump C"), (25, 9, "Isolate power!")]));
        AssertUnchanged(Build(
            [(650, 12, "Inspect pump A"), (25, 9, "24.65")],
            [(650, 12, "Inspect pump B"), (25, 9, "24.65")],
            [(650, 12, "Inspect pump C"), (25, 9, "24.65")]));
    }

    [Fact]
    public void Layout_PreservesRepeatedPagesSparseEvidenceAndPagesWithoutBody()
    {
        AssertUnchanged(Build(Manual("Inspect pump A"), Manual("Inspect pump B")));
        AssertUnchanged(Build(Manual("Inspect pump A"), Manual("Inspect pump A"), Manual("Inspect pump A")));
        AssertUnchanged(Build(Manual("Inspect pump A"), Manual("Inspect pump B"), Manual("Inspect pump C"),
            [(650, 12, "Ordinary section")], [(650, 12, "Another section")]));
        AssertUnchanged(Build([(770, 9, "Runbook")], [(770, 9, "Runbook")], [(770, 9, "Runbook")]));
    }

    [Theory]
    [InlineData(650, 9, 610)]
    [InlineData(770, 12, 650)]
    [InlineData(756, 9, 740)]
    public void Layout_PreservesInteriorSameSizeOrCloselySpacedLines(int y, int size, int next)
    {
        AssertUnchanged(Build(
            [(y, size, "Safety notice"), (next, 12, "Stop the pump"), (600, 12, "Inspect pump A")],
            [(y, size, "Safety notice"), (next, 12, "Stop the pump"), (600, 12, "Inspect pump B")],
            [(y, size, "Safety notice"), (next, 12, "Stop the pump"), (600, 12, "Inspect pump C")]));
    }

    [Fact]
    public void Layout_ChargesUnfilteredTextAndHonorsLimitsAndCancellation()
    {
        byte[] bytes = Build(Manual("Inspect pump A"), Manual("Inspect pump B"), Manual("Inspect pump C"));
        int filteredLength = RagDocumentParser.Parse(Layout, bytes).Text.Length;

        Assert.Throws<InvalidDataException>(() => RagDocumentParser.Parse(Layout, bytes, new() { MaxCharacters = filteredLength }));
        Assert.Throws<InvalidDataException>(() => RagDocumentParser.Parse(Layout, bytes, new() { MaxPages = 2 }));
        Assert.Throws<InvalidDataException>(() => RagDocumentParser.Parse(Layout, bytes, new() { MaxParagraphs = 2 }));
        Assert.Throws<InvalidDataException>(() => RagDocumentParser.Parse(Layout, bytes, new() { MaxBytes = bytes.Length - 1 }));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            RagDocumentParser.Parse(Layout, bytes, cancellationToken: new CancellationToken(true)));
    }

    [Fact]
    public void Layout_RejectsImageOnlyPageEvenAfterValidPages()
    {
        using var pdf = new PdfDocumentBuilder();
        var font = pdf.AddStandard14Font(Standard14Font.Helvetica);
        pdf.AddPage(600, 800).AddText("Inspect pump A", 12, new PdfPoint(72, 650), font);
        pdf.AddPage(600, 800).AddText("Inspect pump B", 12, new PdfPoint(72, 650), font);
        byte[] pixel = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAAD0lEQVR4AQEEAPv/AAAAAAAEAAFlScNgAAAAAElFTkSuQmCC");
        pdf.AddPage(600, 800).AddPng(pixel, new PdfRectangle(0, 0, 600, 800));
        byte[] bytes = pdf.Build();
        var error = Assert.Throws<InvalidDataException>(() => RagDocumentParser.Parse(Layout, bytes));
        Assert.Contains("扫描页", Assert.IsType<InvalidDataException>(error.InnerException).Message, StringComparison.Ordinal);
    }

    private static void AssertUnchanged(byte[] bytes)
    {
        var original = RagDocumentParser.Parse(Source, bytes);
        var snapshot = RagDocumentParser.Parse(Layout, bytes);
        Assert.Equal(original.Text, snapshot.Text);
        Assert.Equal(original.Blocks.Count, snapshot.Blocks.Count);
    }

    private static (int Y, int Size, string Text)[] Manual(string body)
        => [(770, 9, "Runbook"), (650, 12, body), (25, 9, "Confidential")];

    private static byte[] Build(params (int Y, int Size, string Text)[][] pages)
    {
        using var pdf = new PdfDocumentBuilder();
        var font = pdf.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var lines in pages)
        {
            var page = pdf.AddPage(600, 800);
            foreach (var (y, size, text) in lines)
                page.AddText(text, size, new PdfPoint(72, y), font);
        }
        return pdf.Build();
    }
}
