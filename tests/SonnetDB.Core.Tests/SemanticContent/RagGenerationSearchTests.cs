using System.Text;
using SonnetDB.Engine;
using SonnetDB.Engine.Compaction;
using SonnetDB.Generations;
using SonnetDB.Kv;
using SonnetDB.SemanticContent;

namespace SonnetDB.Core.Tests.SemanticContent;

public sealed class RagGenerationSearchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sonnetdb-rag-search-" + Guid.NewGuid().ToString("N"));
    private static readonly EmbeddingProfile Profile = new("fixture-v1", "fixture", "fixture", "1", 3,
        supportedModalities: [SemanticContentModality.Text]);
    private static readonly SemanticSearchFusionOptions Options = new() { TopK = 2, MaxDuration = TimeSpan.FromSeconds(10) };

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task SearchAsync_UnnormalizedInnerProduct_PreservesNearestBeforeWindowAndFusion(int candidateCount, bool alphaIsNearest)
    {
        using Tsdb database = Open();
        var profile = Profile with { Metric = SonnetDB.Vector.Primitives.KnnMetric.InnerProduct };
        var writer = new RagIngestionWriter(database, "manuals", profile);
        await writer.WriteAsync(Snapshot(("a", "alpha"), ("b", "bravo")), (chunk, token) =>
        {
            token.ThrowIfCancellationRequested();
            bool nearest = (chunk.Text == "alpha") == alphaIsNearest;
            return ValueTask.FromResult(new[] { nearest ? 200f : 100f, 0f, 0f });
        });
        var result = await new RagGenerationSearch(database, "manuals", profile).SearchAsync(
            "unmatched", new float[] { 1, 0, 0 }, Options with
            {
                TopK = 1,
                MaxCandidatesPerSource = candidateCount,
                Mode = SemanticSearchFusionMode.NormalizedScore,
            });
        // 无全文命中，原始距离为 -200/-100；交换向量确保不能依赖文档 Id 的并列顺序。
        Assert.Equal(alphaIsNearest ? "a" : "b", Assert.Single(result).ContentId);
        Assert.Equal(1d, result[0].Score);
    }

    [Fact]
    public async Task SearchAsync_RealPublishedIndexes_ReopenAndReplacementRemainConsistent()
    {
        using (Tsdb database = Open())
        {
            await Writer(database).WriteAsync(Snapshot(("a", "alpha"), ("b", "bravo")), Embed);
            var result = await new RagGenerationSearch(database, "manuals", Profile).SearchAsync("bravo", new float[] { 1, 0, 0 }, Options);
            Assert.Equal("b", result[0].ContentId); // lexical + vector beats vector only
            Assert.Equal("a", result[1].ContentId);
        }
        using (Tsdb database = Open())
        {
            var reader = new RagGenerationSearch(database, "manuals", Profile);
            Assert.Equal("b", (await reader.SearchAsync("bravo", new float[] { 1, 0, 0 }, Options))[0].ContentId);
            await Writer(database).WriteAsync(Snapshot(("c", "charlie")), Embed);
            Assert.Equal("c", Assert.Single(await reader.SearchAsync("charlie", new float[] { 0, 0, 1 }, Options)).ContentId);
        }
    }

    [Fact]
    public async Task SearchAsync_AuthorizedIds_RestrictsBothRetrievalAndReranker()
    {
        using Tsdb database = Open();
        await Writer(database).WriteAsync(Snapshot(("a", "alpha"), ("b", "bravo")), Embed);
        var reader = new RagGenerationSearch(database, "manuals", Profile);
        var initial = await reader.SearchAsync("alpha", new float[] { 1, 0, 0 }, Options);
        string allowedId = initial.Single(hit => hit.ContentId == "b").Id;
        var reranker = new SemanticSearchFusionTests.Reranker((_, candidates, _) =>
        {
            Assert.Equal("bravo", Assert.Single(candidates).Text);
            return ValueTask.FromResult<IReadOnlyList<SemanticSearchRerankScore>>([new(allowedId, 1)]);
        });
        var result = await reader.SearchAsync("alpha", new float[] { 1, 0, 0 }, Options, reranker,
            new HashSet<string>(StringComparer.Ordinal) { allowedId });
        Assert.Equal(allowedId, Assert.Single(result).Id);
    }

    [Fact]
    public async Task SearchWithGenerationAsync_MetadataFilterUsesPublishedSnapshot()
    {
        using Tsdb database = Open();
        SemanticContentManifest north = Snapshot(("a", "alpha")).Manifests.Single() with
        {
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["site"] = "north",
                ["kind"] = "manual",
            },
        };
        SemanticContentManifest south = Snapshot(("b", "bravo")).Manifests.Single() with
        {
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["site"] = "south",
                ["kind"] = "manual",
            },
        };
        await Writer(database).WriteAsync(new RagIngestionSnapshot([north, south]), Embed);
        var reader = new RagGenerationSearch(database, "manuals", Profile);
        var result = await reader.SearchWithGenerationAsync(
            "manual",
            new float[] { 1, 0, 0 },
            Options,
            metadataFilter: new Dictionary<string, string>(StringComparer.Ordinal) { ["site"] = "north" });
        var hit = Assert.Single(result.Hits);
        Assert.Equal("a", hit.ContentId);
        Assert.Equal("north", hit.Metadata!["site"]);

        var unmatched = await reader.SearchWithGenerationAsync(
            "manual",
            new float[] { 1, 0, 0 },
            Options,
            metadataFilter: new Dictionary<string, string>(StringComparer.Ordinal) { ["site"] = "west" });
        Assert.Empty(unmatched.Hits);
    }

    [Fact]
    public async Task SearchAsync_GenerationChangesDuringRerank_HoldsOldLeaseUntilCompletion()
    {
        using Tsdb database = Open();
        var writer = Writer(database);
        await writer.WriteAsync(Snapshot(("a", "alpha")), Embed);
        var reranker = new SemanticSearchFusionTests.Reranker(async (_, candidates, token) =>
        {
            await writer.WriteAsync(Snapshot(("b", "bravo")), Embed, token);
            Assert.Equal([1L], database.Generations.CleanupRetired("manuals").DeferredRevisions);
            return [new(Assert.Single(candidates).Id, 1)];
        });
        var result = await new RagGenerationSearch(database, "manuals", Profile).SearchAsync("alpha", new float[] { 1, 0, 0 }, Options, reranker);
        Assert.Equal("alpha", Assert.Single(result).Text);
        Assert.Equal([1L], database.Generations.CleanupRetired("manuals").RemovedRevisions);
    }

    [Theory]
    [InlineData("model")]
    [InlineData("revision")]
    [InlineData("id")]
    [InlineData("normalization")]
    public async Task SearchAsync_ProfileMismatch_RejectsEvenEmptyGeneration(string mismatch)
    {
        using Tsdb database = Open();
        await Writer(database).WriteAsync(RagIngestionSnapshot.Empty, Embed);
        var other = mismatch switch
        {
            "model" => Profile with { Model = "other" },
            "revision" => Profile with { Revision = "2" },
            "id" => Profile with { Id = "other" },
            _ => Profile with { Normalization = EmbeddingNormalization.L2 },
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => new RagGenerationSearch(database, "manuals", other)
            .SearchAsync("q", new float[] { 1, 0, 0 }, Options).AsTask());
    }

    [Fact]
    public async Task SearchAsync_BudgetsAndCancellation_RejectAndReleaseLease()
    {
        using Tsdb database = Open();
        await Writer(database).WriteAsync(Snapshot(("a", "alpha"), ("b", "alpha")), Embed);
        var reader = new RagGenerationSearch(database, "manuals", Profile);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.SearchAsync("alpha", new float[] { 1, 0, 0 }, Options with { MaxScannedDocuments = 1 }).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.SearchAsync("alpha", new float[] { 1, 0, 0 }, Options with { MaxSnapshotBytes = 1 }).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.SearchAsync("alpha", new float[] { 1, 0, 0 }, Options with { MaxScannedJsonCharacters = 1 }).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.SearchAsync("alpha", new float[] { 1, 0, 0 }, Options with { MaxPostingVisits = 1 }).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.SearchAsync("alpha", new float[] { 1, 0, 0 }, Options, cancellationToken: new CancellationToken(true)).AsTask());
        await Writer(database).WriteAsync(Snapshot(("c", "charlie")), Embed);
        Assert.Empty(database.Generations.CleanupRetired("manuals").DeferredRevisions);
    }

    [Fact]
    public async Task SearchAsync_InvalidVector_RejectsBeforeOpeningGeneration()
    {
        using Tsdb database = Open();
        var reader = new RagGenerationSearch(database, "manuals", Profile);
        await Assert.ThrowsAsync<ArgumentException>(() => reader.SearchAsync("q", new float[] { float.NaN, 0, 0 }, Options).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => reader.SearchAsync("q", new float[] { 0, 0, 0 }, Options).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => reader.SearchAsync("q", new float[] { 1 }, Options).AsTask());
    }

    private static readonly SemanticSearchFusionOptions Context = Options with
    {
        TopK = 1,
        MaxParentContextCharacters = 128,
    };

    private static SemanticContentManifest Manual(string id, params SemanticContentChunk[] chunks)
    {
        string text = string.Join('\n', chunks.Select(c => c.Text));
        var manifest = Snapshot((id, text)).Manifests.Single();
        return manifest with { Chunks = chunks };
    }

    private static SemanticContentChunk Child(int index, string text, int? section = 1, string part = "body")
        => new("c" + index, index, text)
        {
            ParentSectionNumber = section,
            SourceLocation = new(SemanticContentSourceKind.Paragraph, part, paragraphNumber: index + 1),
            Section = "paragraph " + (index + 1),
        };

    [Fact]
    public async Task ParentContext_UsesOnlyContiguousAuthorizedChildrenOfOneSectionAndSource()
    {
        using Tsdb database = Open();
        await Writer(database).WriteAsync(new RagIngestionSnapshot([
            Manual("a", Child(0, "other chapter", 2), Child(1, "bravo"), Child(2, "alpha"), Child(3, "hidden"),
                Child(4, "later"), Child(5, "notes", part: "footnotes")),
            Manual("b", Child(0, "other document")),
        ]), Embed);
        var reader = new RagGenerationSearch(database, "manuals", Profile);
        float[] vector = [1, 0, 0];
        var original = await reader.SearchAsync("alpha", vector, Options with { TopK = 7 });
        Assert.All(original, h => Assert.Null(h.ParentContext));
        var hit = Assert.Single(await reader.SearchAsync("alpha", vector, Context));
        SemanticSearchHit withoutContext = hit with { ParentContext = null };
        Assert.Equal(original[0].Id, withoutContext.Id);
        Assert.Equal(original[0].ContentId, withoutContext.ContentId);
        Assert.Equal(original[0].Text, withoutContext.Text);
        Assert.Equal(original[0].Score, withoutContext.Score);
        Assert.Equal(original[0].ChunkId, withoutContext.ChunkId);
        Assert.Empty(withoutContext.Metadata!);
        Assert.Equal("alpha", hit.Text);
        Assert.Equal("bravo\nalpha\nhidden\nlater", hit.ParentContext!.Text);
        Assert.Equal(1, hit.ParentContext.SectionNumber);
        Assert.Equal([2, 3, 4, 5], hit.ParentContext.Citations.Select(c => c.SourceLocation!.ParagraphNumber!.Value));
        Assert.Equal(new RagContextCitation(hit.Id, hit.Section, hit.SourceLocation), hit.ParentContext.Citations[1]);

        var allowed = original.Where(h => h.Text != "hidden").Select(h => h.Id).ToHashSet(StringComparer.Ordinal);
        var restricted = Assert.Single(await reader.SearchAsync("alpha", vector, Context, allowedDocumentIds: allowed));
        Assert.Equal("bravo\nalpha", restricted.ParentContext!.Text);
        Assert.All(restricted.ParentContext.Citations, c => Assert.Contains(c.Id, allowed));
        allowed.IntersectWith([hit.Id]);
        Assert.Null(Assert.Single(await reader.SearchAsync("alpha", vector, Context, allowedDocumentIds: allowed)).ParentContext);
        allowed.Clear();
        Assert.Empty(await reader.SearchAsync("alpha", vector, Context, allowedDocumentIds: allowed));
    }

    [Fact]
    public async Task ParentContext_RerankerSeesOnlyHits_AndExpansionUsesLeasedGeneration()
    {
        using Tsdb database = Open();
        var writer = Writer(database);
        await writer.WriteAsync(new RagIngestionSnapshot([Manual("a", Child(0, "alpha"), Child(1, "old"))]), Embed);
        var reader = new RagGenerationSearch(database, "manuals", Profile);
        var reranker = new SemanticSearchFusionTests.Reranker(async (_, candidates, token) =>
        {
            Assert.Null(Assert.Single(candidates).ParentContext);
            await writer.WriteAsync(new RagIngestionSnapshot([Manual("a", Child(0, "alpha"), Child(1, "new"))]), Embed, token);
            Assert.Equal([1L], database.Generations.CleanupRetired("manuals").DeferredRevisions);
            return [new(candidates[0].Id, 7)];
        });
        float[] vector = [1, 0, 0];
        var options = Context with { MaxCandidatesPerSource = 1, MaxRerankCandidates = 1 };
        var hit = Assert.Single(await reader.SearchAsync("alpha", vector, options, reranker));
        Assert.Equal(7, hit.Score);
        Assert.Equal("alpha\nold", hit.ParentContext!.Text);
        Assert.Equal([1L], database.Generations.CleanupRetired("manuals").RemovedRevisions);
        Assert.Equal("alpha\nnew", Assert.Single(await reader.SearchAsync("alpha", vector, options)).ParentContext!.Text);
    }

    [Fact]
    public async Task ParentContext_EnforcesWholeChunkTotalCharacterAndCountLimits()
    {
        using Tsdb database = Open();
        await Writer(database).WriteAsync(new RagIngestionSnapshot([
            Manual("a", Child(0, "bravo"), Child(1, "alpha"), Child(2, "other")),
        ]), Embed);
        var reader = new RagGenerationSearch(database, "manuals", Profile);
        float[] vector = [1, 0, 0];
        var bounded = Context with { TopK = 3, MaxParentContextCharacters = 21, MaxParentContextChunks = 2 };
        var hits = await reader.SearchAsync("alpha", vector, bounded);
        Assert.Equal("bravo\nalpha", hits[0].ParentContext!.Text);
        Assert.Null(hits[1].ParentContext);
        Assert.Null(hits[2].ParentContext);
        Assert.Null(Assert.Single(await reader.SearchAsync("alpha", vector, Context with { MaxParentContextCharacters = 10 })).ParentContext);
        foreach (var invalid in new[]
        {
            Context with { MaxParentContextCharacters = -1 }, Context with { MaxParentContextCharacters = 65_537 },
            Context with { MaxParentContextChunks = 1 }, Context with { MaxParentContextChunks = 65 },
        })
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.SearchAsync("alpha", vector, invalid).AsTask());
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.SearchAsync("alpha", vector, Context, cancellationToken: new(true)).AsTask());
    }

    [Fact]
    public async Task ParentContext_MissingMetadataAndDuplicateOrdinalsDoNotGuess()
    {
        using Tsdb database = Open();
        var writer = Writer(database);
        var reader = new RagGenerationSearch(database, "manuals", Profile);
        float[] vector = [1, 0, 0];
        await writer.WriteAsync(new RagIngestionSnapshot([
            Manual("a", Child(0, "alpha", null), Child(1, "old", null)),
        ]), Embed);
        Assert.Null(Assert.Single(await reader.SearchAsync("alpha", vector, Context)).ParentContext);
        await writer.WriteAsync(new RagIngestionSnapshot([
            Manual("a", Child(0, "alpha"), Child(1, "one"), Child(2, "two") with { Ordinal = 1 }),
        ]), Embed);
        Assert.Null(Assert.Single(await reader.SearchAsync("alpha", vector, Context)).ParentContext);
    }

    private Tsdb Open() => Tsdb.Open(new TsdbOptions
    {
        RootDirectory = _root,
        BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
        Compaction = new CompactionPolicy { Enabled = false },
        Kv = KvOptions.Default with { AutoCheckpointEnabled = false, ExpirerEnabled = false, CleanupEnabled = false },
    });
    private static RagIngestionWriter Writer(Tsdb database) => new(database, "manuals", Profile);
    private static RagIngestionSnapshot Snapshot(params (string Id, string Text)[] contents)
        => new(contents.Select(item =>
        {
            RagTextSnapshot chunked = RagTextChunker.Chunk(item.Id, item.Text);
            return new SemanticContentManifest(item.Id, new("manuals", item.Id, chunked.ContentHash), chunked.ContentHash,
                "text/plain", SemanticContentModality.Text, Encoding.UTF8.GetByteCount(item.Text))
            { Text = item.Text, Chunks = chunked.Chunks };
        }).ToArray());
    private static ValueTask<float[]> Embed(SemanticContentChunk chunk, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return ValueTask.FromResult(chunk.Text switch
        {
            "alpha" => new[] { 1f, 0f, 0f },
            "bravo" => new[] { 0f, 1f, 0f },
            _ => new[] { 0f, 0f, 1f },
        });
    }
    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
