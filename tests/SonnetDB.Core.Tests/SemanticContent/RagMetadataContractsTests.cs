using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SonnetDB.Engine;
using SonnetDB.Engine.Compaction;
using SonnetDB.Generations;
using SonnetDB.Kv;
using SonnetDB.SemanticContent;

namespace SonnetDB.Core.Tests.SemanticContent;

public sealed class RagMetadataContractsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sonnetdb-rag-metadata-" + Guid.NewGuid().ToString("N"));
    private static readonly EmbeddingProfile Profile = new(
        "metadata-profile-v1",
        "fixture",
        "fixture",
        "1",
        3,
        supportedModalities: [SemanticContentModality.Text]);

    [Fact]
    public void Matches_LegacyMapAndTypedMetadata_ApplyEqualityTagsTimeAndValidity()
    {
        var legacy = new Dictionary<string, string>(StringComparer.Ordinal) { ["site"] = "north" };
        RagMetadataFilter legacyFilter = Assert.IsType<RagMetadataFilter>(
            RagMetadataContract.Normalize(null, legacy));

        Assert.True(RagMetadataContract.Matches(null, legacy, legacyFilter));
        Assert.False(RagMetadataContract.Matches(
            null,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["site"] = "south" },
            legacyFilter));

        DateTimeOffset observed = DateTimeOffset.Parse("2026-01-10T00:00:00Z");
        DateTimeOffset validFrom = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        DateTimeOffset validTo = DateTimeOffset.Parse("2026-02-01T00:00:00Z");
        var metadata = new RagSourceMetadata
        {
            Organization = "ops",
            Tags = ["north", "manual"],
            ObservedAtUtc = observed,
            ValidFromUtc = validFrom,
            ValidToUtc = validTo,
            Modality = SemanticContentModality.Text,
            Validity = RagContentValidity.Valid,
            DeletionState = RagDeletionState.Active,
        };
        RagMetadataFilter typedFilter = Assert.IsType<RagMetadataFilter>(RagMetadataContract.Normalize(
            new RagMetadataFilter
            {
                Organization = "ops",
                TagsAll = ["north"],
                TagsAny = ["manual", "alarm"],
                ObservedFromUtc = observed.AddDays(-1),
                ObservedToUtc = observed.AddDays(1),
                ValidAtUtc = observed,
                Modality = SemanticContentModality.Text,
                Validity = RagContentValidity.Valid,
                DeletionState = RagDeletionState.Active,
            }));

        Assert.True(RagMetadataContract.Matches(metadata, null, typedFilter));
        Assert.False(RagMetadataContract.Matches(
            metadata with { Validity = RagContentValidity.Invalid },
            null,
            typedFilter));
        Assert.False(RagMetadataContract.Matches(
            metadata with { Tags = ["south"] },
            null,
            typedFilter));
        Assert.False(RagMetadataContract.Matches(
            metadata with { ValidToUtc = observed },
            null,
            typedFilter));
    }

    [Fact]
    public void AuthorizationSnapshot_ReportsStableMissingAndGenerationConflictCodes()
    {
        RagAuthorizationException missing = Assert.Throws<RagAuthorizationException>(() =>
            RagAuthorizationSnapshot.Missing("db", "manuals").BindToGeneration(1));
        Assert.Equal(RagAuthorizationExceptionCodes.Missing, missing.Code);

        RagAuthorizationSnapshot empty = RagAuthorizationSnapshot.ForDocumentIds("db", "manuals", []);
        Assert.Equal(RagAuthorizationSnapshotMode.ExplicitAllowList, empty.Mode);
        Assert.Empty(empty.AllowedDocumentIdSet);
        RagAuthorizationSnapshot bound = empty.BindToGeneration(2);
        Assert.Equal(2, bound.GenerationRevision);
        Assert.StartsWith("auth_", bound.SnapshotId, StringComparison.Ordinal);

        RagAuthorizationException conflict = Assert.Throws<RagAuthorizationException>(() =>
            bound.BindToGeneration(3));
        Assert.Equal(RagAuthorizationExceptionCodes.GenerationConflict, conflict.Code);
    }

    [Fact]
    public async Task TypedMetadataFilter_IsAppliedBeforeVectorFullTextFusionParentContextAndCitations_AndSurvivesReopen()
    {
        DateTimeOffset validFrom = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        DateTimeOffset validTo = DateTimeOffset.Parse("2026-12-31T00:00:00Z");
        RagIngestionSnapshot snapshot = new(
        [
            CreateManifest("north", ["before", "alpha", "after"], "north", validFrom, validTo),
            CreateManifest("south", ["alpha"], "south", validFrom, validTo),
        ]);

        using (Tsdb database = Open())
        {
            await new RagIngestionWriter(database, "manuals", Profile).WriteAsync(snapshot, Embed);
            RagGenerationSearch reader = new(database, "manuals", Profile);
            RagMetadataFilter filter = Filter(DateTimeOffset.Parse("2026-06-01T00:00:00Z"));
            RagGenerationSearchResult result = await reader.SearchWithGenerationAsync(
                "alpha",
                new float[] { 1, 0, 0 },
                new SemanticSearchFusionOptions { TopK = 1, MaxParentContextCharacters = 128 },
                typedMetadataFilter: filter,
                authorizationSnapshot: RagAuthorizationSnapshot.ForUnrestrictedStream("db", "manuals"));

            SemanticSearchHit hit = Assert.Single(result.Hits);
            Assert.Equal("north", hit.ContentId);
            Assert.Equal("ops", hit.SourceMetadata!.Organization);
            Assert.Equal("before\nalpha\nafter", hit.ParentContext!.Text);
            Assert.All(hit.ParentContext.Citations, citation =>
                Assert.Equal("ops", citation.SourceMetadata!.Organization));
            Assert.Equal(hit.AuthorizationSnapshotId, hit.ParentContext.AuthorizationSnapshotId);
            Assert.Equal(RagSearchExecutionMode.ExactFiltered, result.Snapshot.ExecutionMode);
            Assert.Equal(
                RagSearchFallbackReason.AnnFilterUnsupportedExactFallback,
                result.Snapshot.FallbackReason);
        }

        using (Tsdb reopened = Open())
        {
            RagGenerationSearchResult result = await new RagGenerationSearch(reopened, "manuals", Profile)
                .SearchWithGenerationAsync(
                    "alpha",
                    new float[] { 1, 0, 0 },
                    new SemanticSearchFusionOptions { TopK = 1, MaxParentContextCharacters = 128 },
                    typedMetadataFilter: Filter(DateTimeOffset.Parse("2026-06-01T00:00:00Z")),
                    authorizationSnapshot: RagAuthorizationSnapshot.ForUnrestrictedStream("db", "manuals"));
            Assert.Equal("north", Assert.Single(result.Hits).ContentId);
        }
    }

    [Fact]
    public void OldManifestWithoutSourceMetadata_RemainsReadableAndKeepsLegacyMetadata()
    {
        SemanticContentManifest manifest = CreateManifest(
            "legacy",
            ["legacy text"],
            "north",
            DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
            DateTimeOffset.Parse("2026-12-31T00:00:00Z"));
        string json = JsonSerializer.Serialize(
            manifest,
            SemanticContentJsonContext.Default.SemanticContentManifest);
        JsonObject oldJson = JsonNode.Parse(json)!.AsObject();
        oldJson.Remove("sourceMetadata");

        SemanticContentManifest? roundTripped = JsonSerializer.Deserialize(
            oldJson.ToJsonString(),
            SemanticContentJsonContext.Default.SemanticContentManifest);

        Assert.NotNull(roundTripped);
        Assert.Null(roundTripped!.SourceMetadata);
        Assert.Equal("north", roundTripped.Metadata["site"]);
    }

    private static RagMetadataFilter Filter(DateTimeOffset validAt)
        => new()
        {
            Organization = "ops",
            TagsAll = ["north"],
            ObservedFromUtc = validAt.AddDays(-1),
            ObservedToUtc = validAt.AddDays(1),
            ValidAtUtc = validAt,
            Validity = RagContentValidity.Valid,
            DeletionState = RagDeletionState.Active,
        };

    private static SemanticContentManifest CreateManifest(
        string id,
        IReadOnlyList<string> texts,
        string site,
        DateTimeOffset validFrom,
        DateTimeOffset validTo)
    {
        string text = string.Join('\n', texts);
        RagTextSnapshot chunked = RagTextChunker.Chunk(id, text);
        var chunks = texts.Select((value, index) => new SemanticContentChunk(
            id + "-" + index,
            index,
            value)
        {
            ParentSectionNumber = 1,
            SourceLocation = new(
                SemanticContentSourceKind.Paragraph,
                id + ".md",
                paragraphNumber: index + 1),
            Section = "section-1",
        }).ToArray();
        var objectRef = new SemanticObjectReference("manuals", id + ".md", versionId: "v1");
        return new SemanticContentManifest(
            id,
            objectRef,
            chunked.ContentHash,
            "text/plain",
            SemanticContentModality.Text,
            Encoding.UTF8.GetByteCount(text),
            source: "tests")
        {
            Text = text,
            Chunks = chunks,
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["site"] = site },
            SourceMetadata = new RagSourceMetadata
            {
                Organization = "ops",
                Station = site,
                Tags = [site, "manual"],
                ObservedAtUtc = DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                ValidFromUtc = validFrom,
                ValidToUtc = validTo,
                ContentHash = chunked.ContentHash,
                Modality = SemanticContentModality.Text,
                Validity = RagContentValidity.Valid,
                DeletionState = RagDeletionState.Active,
                OriginalObjectRef = objectRef,
            },
        };
    }

    private Tsdb Open() => Tsdb.Open(new TsdbOptions
    {
        RootDirectory = _root,
        BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
        Compaction = new CompactionPolicy { Enabled = false },
        Kv = KvOptions.Default with { AutoCheckpointEnabled = false, ExpirerEnabled = false, CleanupEnabled = false },
    });

    private static ValueTask<float[]> Embed(SemanticContentChunk chunk, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new[] { 1f, 0f, 0f });
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
