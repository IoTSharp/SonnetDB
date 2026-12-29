using System.Text;
using SonnetDB.SemanticContent;
using Xunit;

namespace SonnetDB.DocumentParsing.Tests;

/// <summary>验证原生 Markdown 版面解析的表头继承、来源定位及整表回退。</summary>
public sealed class MarkdownTableTests
{
    private static readonly RagDocumentSource Source = new("manual", "manual.md", null,
        new SemanticObjectReference("fixtures", "manual.md", versionId: "v1"))
    {
        Preprocessing = "layout",
    };

    /// <summary>短段、标题与两张独立表格分别定位，清单和二次解析保留相同来源。</summary>
    [Fact]
    public void Layout_PreservesContextAndRowLocationsAcrossTables()
    {
        const string markdown = """
            # 泵站
            ## 规格
            正文

            说明
            | 型号 | 电压 | 备注 |
            | :--- | ---: | :---: |
            | AB7 | 24V | 室内 |
            | AB8 | 48V | |
            注意
            部件 | 数量
            --- | ---
            阀门 | 2
            结束
            """;
        var doc = Parse(markdown);
        Assert.Equal(6, doc.Blocks.Count);
        Assert.Equal("泵站 / 规格\n正文\n说明", doc.Blocks[0].Text);
        Assert.Equal("泵站 / 规格\n型号: AB7\t电压: 24V\t备注: 室内", doc.Blocks[1].Text);
        Assert.Equal("泵站 / 规格\n型号: AB8\t电压: 48V\t备注:", doc.Blocks[2].Text);
        Assert.Equal("泵站 / 规格\n注意", doc.Blocks[3].Text);
        Assert.Equal("泵站 / 规格\n部件: 阀门\t数量: 2", doc.Blocks[4].Text);
        Assert.Equal("泵站 / 规格\n结束", doc.Blocks[5].Text);
        Assert.Equal(new SemanticContentSourceLocation(SemanticContentSourceKind.Paragraph, "manual.md",
            paragraphNumber: 5, tableNumber: 1, rowNumber: 2), doc.Blocks[1].Location);
        Assert.Equal(6, doc.Blocks[2].Location.ParagraphNumber);
        Assert.Equal(3, doc.Blocks[2].Location.RowNumber);
        Assert.Equal(7, doc.Blocks[3].Location.ParagraphNumber);
        Assert.Equal(new SemanticContentSourceLocation(SemanticContentSourceKind.Paragraph, "manual.md",
            paragraphNumber: 8, tableNumber: 2, rowNumber: 2), doc.Blocks[4].Location);
        Assert.Equal(9, doc.Blocks[5].Location.ParagraphNumber);
        Assert.Equal(doc.Blocks.Count, doc.Blocks.Select(b => b.Id).Distinct().Count());
        Assert.Equal(doc.Blocks, Parse(markdown).Blocks);

        var profile = new EmbeddingProfile("markdown-v1", "fixture", "fixture", "1", 2,
            supportedModalities: [SemanticContentModality.Text]);
        var chunks = RagDocumentParser.CreateManifest(doc, profile).Manifest.Chunks;
        Assert.Equal(doc.Blocks.Select(b => b.Location), chunks.Select(c => c.SourceLocation));

        var plain = RagDocumentParser.Parse(Source with { Preprocessing = null }, Encoding.UTF8.GetBytes(markdown));
        Assert.Equal(markdown.ReplaceLineEndings("\n"), Assert.Single(plain.Blocks).Text);
        Assert.Equal(plain.SourceHash, doc.SourceHash);
    }

    /// <summary>转义管线符和空列均保持后续列的位置。</summary>
    [Fact]
    public void Layout_KeepsEscapedPipesAndEmptyColumns()
    {
        const string markdown = """
            | 型号\|编号 | 备注 | 电压 |
            | --- | --- | --- |
            | A\|7 || 24V |
            || B\|C | 48V |
            | D\\| test | 12V |
            """;
        var doc = Parse(markdown);
        Assert.Equal("型号|编号: A|7\t备注:\t电压: 24V", doc.Blocks[0].Text);
        Assert.Equal("型号|编号:\t备注: B|C\t电压: 48V", doc.Blocks[1].Text);
        Assert.Equal("型号|编号: D\\\\\t备注: test\t电压: 12V", doc.Blocks[2].Text);
    }

    /// <summary>缺列、多列、重复或空表头、复杂内容均完整保留，前面已检查的行也不会部分展开。</summary>
    [Theory]
    [InlineData("| A | B |\n| --- | --- |")]
    [InlineData("| A | B |\n| --- | :---:: |\n| a | b |")]
    [InlineData("| A | B |\n| --- |\n| a | b |")]
    [InlineData("| A | B |\n| a | b |")]
    [InlineData("| A | a |\n| --- | --- |\n| a | b |")]
    [InlineData("| A | |\n| --- | --- |\n| a | b |")]
    [InlineData("| A | B |\n| --- | --- |\n| a | b |\n| c |")]
    [InlineData("| A | B |\n| --- | --- |\n| a | b |\n| c | d | e |")]
    [InlineData("| A | B |\n| --- | --- |\n| a | b |\n| --- | --- |")]
    [InlineData("| A | B |\n| --- | --- |\n| a | b |\n| | |")]
    [InlineData("| A | B |\n| --- | --- |\n| <br> | b |")]
    [InlineData("| A | B |\n| --- | --- |\n| `a|b` |")]
    [InlineData("| A | B |\n| --- | --- |\n| [a](b) | c |")]
    [InlineData("| A |\n| --- |\na\\|b")]
    public void Layout_FallsBackAsOneStandaloneBlock(string table)
    {
        var doc = Parse("前\n" + table + "\n后");
        Assert.Equal(3, doc.Blocks.Count);
        Assert.Equal("前", doc.Blocks[0].Text);
        Assert.Equal(table, doc.Blocks[1].Text);
        Assert.Null(doc.Blocks[1].Location.RowNumber);
        Assert.Equal("后", doc.Blocks[2].Text);
        Assert.Equal(3, doc.Blocks[2].Location.ParagraphNumber);
    }

    /// <summary>超长表头保持原文，后续表格自身的块号与表号仍可追溯。</summary>
    [Fact]
    public void Layout_PreservesNumberingAfterFallback()
    {
        string raw = "|" + new string('A', 4097) + "|\n|---|\n|1|";
        var doc = Parse(raw + "\n\n|B|\n|---|\n|2|");
        Assert.Equal(2, doc.Blocks.Count);
        Assert.Equal(raw, doc.Blocks[0].Text);
        Assert.Equal("B: 2", doc.Blocks[1].Text);
        Assert.Equal(2, doc.Blocks[1].Location.ParagraphNumber);
        Assert.Equal(2, doc.Blocks[1].Location.TableNumber);
        Assert.Equal(2, doc.Blocks[1].Location.RowNumber);
    }

    /// <summary>短围栏不能提前终止代码块，围栏内的表格不占用表号。</summary>
    [Fact]
    public void Layout_OnlyExpandsTablesOutsideFences()
    {
        const string table = "| 型号 |\n| --- |\n| AB7 |";
        const string code = "~~~~md\n~~~ \n" + table + "\n~~~~";
        var doc = Parse(code + "\n" + table);
        Assert.Equal(2, doc.Blocks.Count);
        Assert.Equal(code, doc.Blocks[0].Text);
        Assert.Equal("型号: AB7", doc.Blocks[1].Text);
        Assert.Equal(1, doc.Blocks[1].Location.TableNumber);
        Assert.Equal(2, doc.Blocks[1].Location.ParagraphNumber);
    }

    /// <summary>重复表头计入字符预算，数据行计入块预算，取消时不返回部分结果。</summary>
    [Fact]
    public void Layout_EnforcesExpansionAndBlockLimits()
    {
        const string table = "| EquipmentModel | Voltage |\n| --- | --- |\n| A | 1 |\n| B | 2 |\n| C | 3 |";
        var doc = Parse(table);
        Assert.True(doc.Text.Length > table.Length);
        var exact = new RagDocumentParseOptions { MaxCharacters = doc.Text.Length, MaxParagraphs = 3 };
        Assert.Equal(doc.Text, Parse(table, exact).Text);
        Assert.Throws<InvalidDataException>(() => Parse(table, exact with { MaxCharacters = doc.Text.Length - 1 }));
        Assert.Throws<InvalidDataException>(() => Parse(table, exact with { MaxParagraphs = 2 }));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            RagDocumentParser.Parse(Source, Encoding.UTF8.GetBytes(table), cancellationToken: new CancellationToken(true)));
    }

    private static RagDocumentTextSnapshot Parse(string markdown, RagDocumentParseOptions? options = null)
        => RagDocumentParser.Parse(Source, Encoding.UTF8.GetBytes(markdown), options);
}
