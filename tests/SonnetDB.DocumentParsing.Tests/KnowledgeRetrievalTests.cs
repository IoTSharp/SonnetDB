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

    private static float[] Embed(string text, CancellationToken token)
    {
        var counts = new float[Vocabulary.Length];
        foreach (string word in Words(text))
        {
            token.ThrowIfCancellationRequested();
            int index = Array.IndexOf(Vocabulary, word);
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
                await PublishAsync(database, "plain", null, token);
                await PublishAsync(database, "layout", "layout", token);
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

    private static Tsdb Open(string root, CancellationToken token) => Tsdb.Open(new TsdbOptions
    {
        RootDirectory = root,
        BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
        Compaction = new CompactionPolicy { Enabled = false },
        Kv = KvOptions.Default with { AutoCheckpointEnabled = false, ExpirerEnabled = false, CleanupEnabled = false },
    }, token);

    private async Task PublishAsync(Tsdb database, string stream, string? preprocessing, CancellationToken token)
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
            manifests.Add(RagDocumentParser.CreateManifest(snapshot, Profile, cancellationToken: token).Manifest);
        }

        var writer = new RagIngestionWriter(database, stream, Profile);
        var result = await writer.WriteAsync(new RagIngestionSnapshot(manifests),
            (chunk, ct) => ValueTask.FromResult(Embed(chunk.Text, ct)), token);
        output.WriteLine($"{stream}: documents={result.AddedContents}, embeddedChunks={result.EmbeddedChunks}");
    }

    private static async Task<SemanticSearchHit[]> SearchAsync(Tsdb database, string stream, CancellationToken token)
    {
        var reader = new RagGenerationSearch(database, stream, Profile);
        var options = new SemanticSearchFusionOptions { TopK = 1, MaxDuration = TimeSpan.FromSeconds(5) };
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
