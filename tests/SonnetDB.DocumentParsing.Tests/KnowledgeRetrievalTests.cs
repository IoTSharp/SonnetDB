using System.Text;
using SonnetDB.Engine;
using SonnetDB.Engine.Compaction;
using SonnetDB.Kv;
using SonnetDB.SemanticContent;
using Xunit;
using Xunit.Abstractions;

namespace SonnetDB.DocumentParsing.Tests;

/// <summary>用固定工程资料验证混合检索的首条引用，不评估真实模型的语义能力。</summary>
/// <param name="output">记录两条摄取路径的查询结果和计数。</param>
public sealed class KnowledgeRetrievalTests(ITestOutputHelper output)
{
    // 两种设备共用故障码，处置不同。单故障手册作为两种路径都应精确命中的对照。
    private static readonly (string Id, string Markdown)[] Manuals =
    [
        ("pump", """
            # PX100 供水泵
            ## E101 进水压力低
            清理入口滤网。
            ## E202 轴承过热
            核对润滑油位。
            """),
        ("fan", """
            # VF200 排风机
            ## E101 皮带打滑
            检查皮带张力。
            ## E202 风道堵塞
            清理排风管道。
            """),
        ("gateway", """
            # GT300 通信网关
            ## E303 链路中断
            核对上联光功率。
            """),
    ];

    private sealed record Question(string Model, string Code, string Document, string Fault, string Action, int Paragraph);

    // 手工标注原文的正文块序号，标题也占一个块。期望值不从解析结果生成。
    private static readonly Question[] Questions =
    [
        new("PX100", "E101", "pump", "进水压力低", "清理入口滤网。", 3),
        new("PX100", "E202", "pump", "轴承过热", "核对润滑油位。", 5),
        new("VF200", "E101", "fan", "皮带打滑", "检查皮带张力。", 3),
        new("VF200", "E202", "fan", "风道堵塞", "清理排风管道。", 5),
        new("GT300", "E303", "gateway", "链路中断", "核对上联光功率。", 3),
    ];

    // 只用未解析原文建词表。查询和所有分块统一按空白分词、等权计数，不读取文档 ID 或答案。
    private static readonly string[] Vocabulary = Manuals.SelectMany(m => Words(m.Markdown))
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    private static readonly EmbeddingProfile Profile = new("fixture-v1", "fixture", "word-count", "1", Vocabulary.Length,
        supportedModalities: [SemanticContentModality.Text]);

    private static IEnumerable<string> Words(string text)
        => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(word => char.IsLetterOrDigit(word[0]));

    private static float[] Embed(string text, CancellationToken token, string[]? vocabulary = null)
    {
        vocabulary ??= Vocabulary;
        var counts = new float[vocabulary.Length];
        foreach (string word in Words(text))
        {
            token.ThrowIfCancellationRequested();
            int index = Array.IndexOf(vocabulary, word);
            if (index >= 0) counts[index]++;
        }
        return counts;
    }

    /// <summary>在相同库的独立流发布原文和版面快照，重开后逐题复核来源、章节与处置。</summary>
    [Fact]
    public async Task Markdown_LayoutIsolatesFaultProceduresAndPreservesCitationsAfterReopen()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken token = deadline.Token;
        DirectoryInfo root = Directory.CreateTempSubdirectory("sonnetdb-knowledge-");
        try
        {
            SemanticSearchHit[] plain;
            SemanticSearchHit[] layout;
            using (Tsdb database = Open(root.FullName, token))
            {
                Assert.Equal(3, (await PublishAsync(database, "plain", null, token)).Vectors);
                Assert.Equal(5, (await PublishAsync(database, "layout", "layout", token)).Vectors);
                plain = await SearchAsync(database, "plain", token);
                layout = await SearchAsync(database, "layout", token);
            }

            using Tsdb reopened = Open(root.FullName, token);
            Assert.Equal(plain, await SearchAsync(reopened, "plain", token));
            Assert.Equal(layout, await SearchAsync(reopened, "layout", token));
            Counts baseline = Evaluate("plain", plain, token);
            Counts structured = Evaluate("layout", layout, token);
            Assert.Equal(new Counts(Questions.Length, IsolatedSections: 1, WrongCitations: 0, MixedCitations: 4), baseline);
            Assert.Equal(new Counts(Questions.Length, IsolatedSections: Questions.Length, WrongCitations: 0, MixedCitations: 0), structured);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>用同一个小块索引比较仅返回命中和附加父节。故障标题和操作步骤分别成为两个向量。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task ParentContext_RestoresProcedureWithoutChangingRankOrGeneratingMoreVectors(int overlap)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken token = deadline.Token;
        DirectoryInfo root = Directory.CreateTempSubdirectory("sonnetdb-parent-");
        try
        {
            using (Tsdb database = Open(root.FullName, token))
            {
                var cost = await PublishAsync(database, "children", "layout", token,
                    new RagTextChunkingOptions { MaxCharacters = 24, OverlapCharacters = overlap });
                Assert.Equal(10, cost.Vectors);
                Assert.Equal(Questions.Sum(q => q.Action.Length) + 107 + (overlap == 0 ? 0 : 15), cost.Characters);
            }
            using Tsdb reopened = Open(root.FullName, token);
            var children = await SearchAsync(reopened, "children", token);
            var expanded = await SearchAsync(reopened, "children", token, contextCharacters: 64);
            Assert.Equal(children, expanded.Select(hit => hit with { ParentContext = null }));
            Assert.Equal(107, children.Sum(hit => hit.Text.Length));
            for (int i = 0; i < Questions.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var hit = children[i];
                var q = Questions[i];
                Assert.Equal(q.Document, hit.ContentId);
                Assert.Equal(q.Paragraph, hit.SourceLocation!.ParagraphNumber);
                Assert.Contains(q.Code + " " + q.Fault, hit.Text, StringComparison.Ordinal);
                Assert.DoesNotContain(Questions, other => hit.Text.Contains(other.Action, StringComparison.Ordinal));
                var parent = Assert.IsType<RagParentContext>(expanded[i].ParentContext);
                Assert.Equal(hit.Text + "\n" + q.Action, parent.Text);
                Assert.Equal(q.Paragraph - 1, parent.SectionNumber);
                Assert.Equal(2, parent.Citations.Count);
                Assert.Equal(hit.Id, parent.Citations[0].Id);
                Assert.All(parent.Citations, c => Assert.Equal(hit.SourceLocation, c.SourceLocation));
            }
            var contexts = expanded.Select(hit => hit with { Text = hit.ParentContext!.Text }).ToArray();
            Assert.Equal(new Counts(5, 5, 0, 0), Evaluate("parent", contexts, token));
            output.WriteLine($"overlap={overlap}, childChars={children.Sum(h => h.Text.Length)}, parentChars={contexts.Sum(h => h.Text.Length)}");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>两种设备的压力值在同页同列。比较整页和单元格的引用粒度与首次建库输入。</summary>
    [Fact]
    public async Task Pdf_RatingsKeepModelAndPressureTogetherAfterReopen()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken token = deadline.Token;
        byte[] bytes = PdfTableLayoutTests.BuildRatings();
        var source = new RagDocumentSource("ratings", "ratings.pdf", "application/pdf", new("manuals", "ratings.pdf", "v1"));
        var plain = RagDocumentParser.Parse(source, bytes, cancellationToken: token);
        var layout = RagDocumentParser.Parse(source with { Preprocessing = "layout" }, bytes, cancellationToken: token);
        string[] vocabulary = Words(plain.Text).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var profile = new EmbeddingProfile("pdf-fixture", "fixture", "word-count", "1", vocabulary.Length,
            supportedModalities: [SemanticContentModality.Document]);
        DirectoryInfo root = Directory.CreateTempSubdirectory("sonnetdb-pdf-knowledge-");
        try
        {
            using (Tsdb database = Open(root.FullName, token))
            {
                foreach (var snapshot in new[] { plain, layout })
                {
                    var manifest = RagDocumentParser.CreateManifest(snapshot, profile, cancellationToken: token).Manifest;
                    var writer = new RagIngestionWriter(database, snapshot.ParserId, profile);
                    var result = await writer.WriteAsync(new RagIngestionSnapshot([manifest]),
                        (chunk, ct) => ValueTask.FromResult(Embed(chunk.Text, ct, vocabulary)), token);
                    Assert.Equal(snapshot == plain ? 1 : 9, result.EmbeddedChunks);
                    output.WriteLine($"{snapshot.ParserId} vectors={result.EmbeddedChunks}, inputChars={manifest.Chunks.Sum(c => c.Text.Length)}");
                }
            }
            using var reopened = Open(root.FullName, token);
            var options = new SemanticSearchFusionOptions { TopK = 1, MaxDuration = TimeSpan.FromSeconds(5) };
            var pages = new RagGenerationSearch(reopened, plain.ParserId, profile);
            var cells = new RagGenerationSearch(reopened, layout.ParserId, profile);
            foreach (var (model, value, other, row) in new[] { ("A17", "12.5", "37.0", 2), ("B25", "37.0", "12.5", 3) })
            {
                string query = model + " Pressure";
                var vector = Embed(query, token, vocabulary);
                var page = Assert.Single(await pages.SearchAsync(query, vector, options, cancellationToken: token));
                var cell = Assert.Single(await cells.SearchAsync(query, vector, options, cancellationToken: token));
                Assert.Equal(1, page.SourceLocation!.PageNumber);
                Assert.Contains(value, page.Text, StringComparison.Ordinal);
                Assert.Contains(other, page.Text, StringComparison.Ordinal);
                Assert.Equal("ratings", cell.ContentId);
                Assert.Equal($"ratings.pdf page 1 table 1 row {row} column 2", cell.Section);
                Assert.Equal($"Pump model: {model}\tPressure (kPa): {value}", cell.Text);
                Assert.DoesNotContain(other, cell.Text, StringComparison.Ordinal);
                output.WriteLine($"{query} -> {cell.Section} {cell.Text}");
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static Tsdb Open(string root, CancellationToken token) => Tsdb.Open(new TsdbOptions
    {
        RootDirectory = root,
        BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
        Compaction = new CompactionPolicy { Enabled = false },
        Kv = KvOptions.Default with { AutoCheckpointEnabled = false, ExpirerEnabled = false, CleanupEnabled = false },
    }, token);

    private async Task<(int Vectors, int Characters)> PublishAsync(Tsdb database, string stream, string? preprocessing,
        CancellationToken token, RagTextChunkingOptions? chunking = null)
    {
        var manifests = new List<SemanticContentManifest>();
        foreach (var (id, markdown) in Manuals)
        {
            token.ThrowIfCancellationRequested();
            string file = id + ".md";
            var source = new RagDocumentSource(id, file, "text/markdown", new("manuals", file, versionId: "v1"))
            {
                Preprocessing = preprocessing,
            };
            var snapshot = await RagDocumentParser.ParseAsync(source, Encoding.UTF8.GetBytes(markdown), cancellationToken: token);
            manifests.Add(RagDocumentParser.CreateManifest(snapshot, Profile, chunking, token).Manifest);
        }

        var writer = new RagIngestionWriter(database, stream, Profile);
        int characters = 0;
        var result = await writer.WriteAsync(new RagIngestionSnapshot(manifests), (chunk, ct) =>
        {
            characters += chunk.Text.Length;
            return ValueTask.FromResult(Embed(chunk.Text, ct));
        }, token);
        output.WriteLine($"{stream}: documents={result.AddedContents}, embeddedChunks={result.EmbeddedChunks}, inputChars={characters}");
        return (result.EmbeddedChunks, characters);
    }

    private static async Task<SemanticSearchHit[]> SearchAsync(Tsdb database, string stream, CancellationToken token,
        int contextCharacters = 0)
    {
        var reader = new RagGenerationSearch(database, stream, Profile);
        var options = new SemanticSearchFusionOptions
        {
            TopK = 1,
            MaxDuration = TimeSpan.FromSeconds(5),
            MaxParentContextCharacters = contextCharacters,
        };
        var hits = new SemanticSearchHit[Questions.Length];
        for (int i = 0; i < Questions.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            string query = $"{Questions[i].Model} {Questions[i].Code}";
            hits[i] = Assert.Single(await reader.SearchAsync(query, Embed(query, token), options, cancellationToken: token));
        }
        return hits;
    }

    private sealed record Counts(int SourceHits, int IsolatedSections, int WrongCitations, int MixedCitations);

    private Counts Evaluate(string stream, SemanticSearchHit[] hits, CancellationToken token)
    {
        int sources = 0, isolated = 0, wrong = 0, mixed = 0;
        for (int i = 0; i < Questions.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Question q = Questions[i];
            SemanticSearchHit hit = hits[i];
            var location = new SemanticContentSourceLocation(SemanticContentSourceKind.Paragraph, q.Document + ".md",
                paragraphNumber: stream == "plain" ? 1 : q.Paragraph);
            bool source = hit.ContentId == q.Document && hit.Source == q.Document && hit.SourceLocation?.Part == location.Part;
            if (source) sources++;
            bool correct = source && hit.SourceLocation == location && hit.Section == location.ToDisplayString()
                && hit.Text.Contains(q.Model, StringComparison.Ordinal)
                && hit.Text.Contains($"{q.Code} {q.Fault}", StringComparison.Ordinal)
                && hit.Text.Contains(q.Action, StringComparison.Ordinal);
            // 命中正确处置但夹带其他故障步骤，单独记为混引，避免误报为引错资料。
            if (!correct) wrong++;
            else if (Questions.Any(other => other != q && hit.Text.Contains(other.Action, StringComparison.Ordinal))) mixed++;
            else isolated++;
            output.WriteLine($"{stream} {q.Model} {q.Code} -> {hit.ContentId} / {hit.Section}, correct={correct}");
        }
        var counts = new Counts(sources, isolated, wrong, mixed);
        output.WriteLine($"{stream} top1 n={Questions.Length} {counts}");
        return counts;
    }
}
