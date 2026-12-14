using SonnetDB.FullText.Index;
using SonnetDB.FullText.Query;
using SonnetDB.FullText.Storage;
using SonnetDB.FullText.Tokenizers.Unicode;
using Xunit;
using FullTextQuery = SonnetDB.FullText.Query.Query;

namespace SonnetDB.Core.Tests.FullText;

public sealed class PersistentFullTextIndexTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sonnetdb-fulltext-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Index_persists_documents_and_restores_after_reopen()
    {
        PersistentFullTextIndex index = Open();
        index.Index(new Document(new DocumentId("1")).Set("body", "hello sonnetdb"));
        index.Index(new Document(new DocumentId("2")).Set("body", "hello vector"));

        Assert.True(File.Exists(Path.Combine(_directory, "manifest.json")));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_directory, "segments"), "*.seg").Length);

        PersistentFullTextIndex reopened = Open();
        IReadOnlyList<SearchHit> hits = reopened.Search(new TermQuery("body", "sonnetdb"), topK: 10);

        Assert.Single(hits);
        Assert.Equal("1", hits[0].DocumentId.Value);
        Assert.Equal(2, reopened.DocumentCount);
    }

    [Fact]
    public void Reindexing_same_id_tombstones_previous_segment()
    {
        PersistentFullTextIndex index = Open();
        index.Index(new Document(new DocumentId("1")).Set("body", "old"));
        index.Index(new Document(new DocumentId("1")).Set("body", "new"));

        PersistentFullTextIndex reopened = Open();

        Assert.Empty(reopened.Search(new TermQuery("body", "old"), topK: 10));
        Assert.Single(reopened.Search(new TermQuery("body", "new"), topK: 10));
        Assert.Equal(1, reopened.DocumentCount);
    }

    [Fact]
    public void Delete_tombstone_survives_reopen()
    {
        PersistentFullTextIndex index = Open();
        index.Index(new Document(new DocumentId("1")).Set("body", "alpha"));
        index.Index(new Document(new DocumentId("2")).Set("body", "alpha beta"));

        Assert.True(index.Delete(new DocumentId("1")));

        var measurement = RecoveryMeasurement.Begin(_directory);
        PersistentFullTextIndex reopened = Open();
        IReadOnlyList<SearchHit> hits = reopened.Search(new TermQuery("body", "alpha"), topK: 10);

        Assert.Single(hits);
        Assert.Equal("2", hits[0].DocumentId.Value);
        Assert.Equal(1, reopened.DocumentCount);
        measurement?.Report(output);
    }

    [Fact]
    public void Merge_segments_rewrites_live_documents_and_removes_deleted_content()
    {
        PersistentFullTextIndex index = Open();
        index.Index(new Document(new DocumentId("1")).Set("body", "alpha old"));
        index.Index(new Document(new DocumentId("2")).Set("body", "beta"));
        index.Index(new Document(new DocumentId("1")).Set("body", "alpha new"));
        Assert.True(index.Delete(new DocumentId("2")));

        Assert.True(index.MergeSegments());

        Assert.Single(Directory.GetFiles(Path.Combine(_directory, "segments"), "*.seg"));

        PersistentFullTextIndex reopened = Open();
        Assert.Empty(reopened.Search(new TermQuery("body", "old"), topK: 10));
        Assert.Empty(reopened.Search(new TermQuery("body", "beta"), topK: 10));
        Assert.Single(reopened.Search(new TermQuery("body", "new"), topK: 10));
        Assert.Equal(1, reopened.DocumentCount);
    }

    [Fact]
    public void Background_merge_compacts_segments_after_threshold()
    {
        PersistentFullTextIndex index = PersistentFullTextIndex.Open(
            _directory,
            new UnicodeTokenizer(),
            options: new PersistentIndexOptions
            {
                EnableBackgroundMerge = true,
                BackgroundMergeSegmentThreshold = 2,
            });
        index.Index(new Document(new DocumentId("1")).Set("body", "alpha"));
        index.Index(new Document(new DocumentId("2")).Set("body", "beta"));

        Assert.True(index.WaitForBackgroundMerge(TimeSpan.FromSeconds(10)));
        Assert.Single(Directory.GetFiles(Path.Combine(_directory, "segments"), "*.seg"));

        PersistentFullTextIndex reopened = Open();
        Assert.Single(reopened.Search(new TermQuery("body", "alpha"), topK: 10));
        Assert.Single(reopened.Search(new TermQuery("body", "beta"), topK: 10));
        Assert.Equal(2, reopened.DocumentCount);
    }

    [Fact]
    public void And_or_queries_work_across_segments()
    {
        PersistentFullTextIndex index = Open();
        index.Index(new Document(new DocumentId("a")).Set("body", "alpha beta"));
        index.Index(new Document(new DocumentId("b")).Set("body", "alpha"));
        index.Index(new Document(new DocumentId("c")).Set("body", "gamma"));

        AndQuery and = new(new FullTextQuery[]
        {
            new TermQuery("body", "alpha"),
            new TermQuery("body", "beta"),
        });
        OrQuery or = new(new FullTextQuery[]
        {
            new TermQuery("body", "beta"),
            new TermQuery("body", "gamma"),
        });

        Assert.Single(index.Search(and, topK: 10));
        Assert.Equal(2, index.Search(or, topK: 10).Count);
    }

    [Fact]
    public void Disjunction_wand_matches_full_scoring_top_k_order()
    {
        Document[] documents =
        [
            new Document(new DocumentId("a")).Set("body", "alpha beta"),
            new Document(new DocumentId("b")).Set("body", "alpha alpha beta"),
            new Document(new DocumentId("c")).Set("body", "alpha"),
            new Document(new DocumentId("d")).Set("body", "beta"),
            new Document(new DocumentId("e")).Set("body", "gamma"),
        ];
        OrQuery query = new(
        [
            new TermQuery("body", "alpha"),
            new TermQuery("body", "beta"),
        ]);

        PersistentFullTextIndex persistent = Open();
        persistent.IndexMany(documents);
        IReadOnlyList<SearchHit> persistentHits = persistent.Search(query, topK: 3);

        var memory = new InMemoryFullTextIndex(new UnicodeTokenizer());
        foreach (Document document in documents)
            memory.Index(document);
        IReadOnlyList<SearchHit> memoryHits = memory.Search(query, topK: 3);

        Assert.Equal(memoryHits.Select(static hit => hit.DocumentId.Value), persistentHits.Select(static hit => hit.DocumentId.Value));
        for (int i = 0; i < memoryHits.Count; i++)
            Assert.Equal(memoryHits[i].Score, persistentHits[i].Score, precision: 12);
    }

    [Fact]
    public void Disjunction_wand_skips_tombstones_across_segments()
    {
        PersistentFullTextIndex index = Open();
        index.Index(new Document(new DocumentId("old")).Set("body", "alpha"));
        index.Index(new Document(new DocumentId("live")).Set("body", "alpha beta"));
        Assert.True(index.Delete(new DocumentId("old")));

        IReadOnlyList<SearchHit> hits = index.Search(
            new OrQuery([new TermQuery("body", "alpha"), new TermQuery("body", "beta")]),
            topK: 10);

        Assert.Single(hits);
        Assert.Equal("live", hits[0].DocumentId.Value);
    }

    [Fact]
    public void Block_wand_after_reopen_matches_reference_top_k()
    {
        var documents = new List<Document>(260);
        for (int index = 0; index < 260; index++)
        {
            string body = index % 5 == 0
                ? "alpha beta beta"
                : index % 2 == 0
                    ? "alpha"
                    : "beta";
            documents.Add(new Document(new DocumentId($"doc-{index:D4}")).Set("body", body));
        }

        OrQuery query = new([new TermQuery("body", "alpha"), new TermQuery("body", "beta")]);
        PersistentFullTextIndex persistent = Open();
        persistent.IndexMany(documents);
        PersistentFullTextIndex reopened = Open();
        IReadOnlyList<SearchHit> actual = reopened.Search(query, topK: 7);

        var reference = new InMemoryFullTextIndex(new UnicodeTokenizer());
        foreach (Document document in documents)
            reference.Index(document);
        IReadOnlyList<SearchHit> expected = reference.Search(query, topK: 7);

        Assert.Equal(expected.Select(static hit => hit.DocumentId.Value), actual.Select(static hit => hit.DocumentId.Value));
        for (int index = 0; index < expected.Count; index++)
            Assert.Equal(expected[index].Score, actual[index].Score, precision: 12);
    }

    [Fact]
    public void Block_wand_cold_read_then_hot_read_reuses_persistent_block_cache()
    {
        var documents = new List<Document>(260);
        for (int index = 0; index < 260; index++)
        {
            documents.Add(new Document(new DocumentId($"doc-{index:D4}"))
                .Set("body", index % 2 == 0 ? "alpha beta" : "alpha"));
        }

        PersistentFullTextIndex persistent = Open();
        persistent.IndexMany(documents);
        PersistentFullTextIndex reopened = Open();
        OrQuery query = new([new TermQuery("body", "alpha"), new TermQuery("body", "beta")]);

        FullTextBlockReadStatistics before = reopened.GetBlockReadStatistics();
        IReadOnlyList<SearchHit> coldHits = reopened.Search(query, topK: 7);
        FullTextBlockReadStatistics afterCold = reopened.GetBlockReadStatistics();
        IReadOnlyList<SearchHit> hotHits = reopened.Search(query, topK: 7);
        FullTextBlockReadStatistics afterHot = reopened.GetBlockReadStatistics();

        Assert.Equal(coldHits.Select(static hit => hit.DocumentId.Value), hotHits.Select(static hit => hit.DocumentId.Value));
        Assert.Equal(coldHits.Select(static hit => hit.Score), hotHits.Select(static hit => hit.Score));
        Assert.True(afterCold.PhysicalReadCount > before.PhysicalReadCount);
        Assert.True(afterCold.PhysicalReadBytes > before.PhysicalReadBytes);
        Assert.Equal(afterCold.PhysicalReadCount - before.PhysicalReadCount, afterCold.CacheMissCount - before.CacheMissCount);
        Assert.Equal(0, afterHot.PhysicalReadBytes - afterCold.PhysicalReadBytes);
        Assert.Equal(afterCold.PhysicalReadCount, afterHot.PhysicalReadCount);
        Assert.True(afterHot.CacheHitCount > afterCold.CacheHitCount);
    }

    [Fact]
    public async Task Concurrent_reopen_and_search_returns_consistent_results()
    {
        PersistentFullTextIndex seed = Open();
        var documents = new List<Document>(260);
        for (int ordinal = 0; ordinal < 260; ordinal++)
        {
            documents.Add(new Document(new DocumentId($"doc-{ordinal:D4}"))
                .Set("body", ordinal % 3 == 0 ? "alpha beta" : "alpha"));
        }

        seed.IndexMany(documents);
        OrQuery query = new([new TermQuery("body", "alpha"), new TermQuery("body", "beta")]);
        var expected = seed.Search(query, topK: 11).ToArray();

        Task[] tasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() =>
            {
                PersistentFullTextIndex reopened = Open();
                IReadOnlyList<SearchHit> actual = reopened.Search(query, topK: 11);
                Assert.Equal(expected.Select(static hit => hit.DocumentId.Value), actual.Select(static hit => hit.DocumentId.Value));
                Assert.Equal(expected.Select(static hit => hit.Score), actual.Select(static hit => hit.Score));
            }))
            .ToArray();

        await Task.WhenAll(tasks);
    }

    [Fact]
    public void Phrase_and_near_queries_survive_reopen()
    {
        PersistentFullTextIndex index = Open();
        index.Index(new Document(new DocumentId("phrase")).Set("body", "alpha beta gamma"));
        index.Index(new Document(new DocumentId("near")).Set("body", "alpha x beta"));
        index.Index(new Document(new DocumentId("miss")).Set("body", "alpha x y beta"));

        PersistentFullTextIndex reopened = Open();

        IReadOnlyList<SearchHit> phraseHits = reopened.Search(new PhraseQuery("body", ["alpha", "beta"]), topK: 10);
        IReadOnlyList<SearchHit> nearHits = reopened.Search(new NearQuery("body", ["alpha", "beta"], maxDistance: 2), topK: 10);

        Assert.Single(phraseHits);
        Assert.Equal("phrase", phraseHits[0].DocumentId.Value);
        Assert.Equal(2, nearHits.Count);
        Assert.Contains(nearHits, hit => hit.DocumentId.Value == "phrase");
        Assert.Contains(nearHits, hit => hit.DocumentId.Value == "near");
    }

    // ── #192：manifest 崩溃后从段文件重建（原子写 + 缺失重建）────────────────────

    [Fact]
    public void Manifest_missing_but_segments_exist_rebuilds_index_not_empty()
    {
        // 建立 3 个文档（各成一段），确认 manifest 与段文件均存在。
        PersistentFullTextIndex index = Open();
        index.Index(new Document(new DocumentId("1")).Set("body", "alpha sonnetdb"));
        index.Index(new Document(new DocumentId("2")).Set("body", "beta sonnetdb"));
        index.Index(new Document(new DocumentId("3")).Set("body", "gamma sonnetdb"));

        string manifestPath = Path.Combine(_directory, "manifest.json");
        string segmentsDir = Path.Combine(_directory, "segments");
        Assert.True(File.Exists(manifestPath));
        Assert.Equal(3, Directory.GetFiles(segmentsDir, "*.seg").Length);

        // 模拟旧实现 delete-then-move 在 delete 之后崩溃：manifest 消失，但段文件仍在。
        File.Delete(manifestPath);
        Assert.False(File.Exists(manifestPath));

        // 重开：不再静默建空 manifest，而是从段文件重建——索引内容完整可查（#192）。
        PersistentFullTextIndex reopened = Open();
        Assert.Equal(3, reopened.DocumentCount);
        Assert.Single(reopened.Search(new TermQuery("body", "alpha"), topK: 10));
        Assert.Single(reopened.Search(new TermQuery("body", "beta"), topK: 10));
        Assert.Single(reopened.Search(new TermQuery("body", "gamma"), topK: 10));
        Assert.Equal(3, reopened.Search(new TermQuery("body", "sonnetdb"), topK: 10).Count);

        // 重建后 manifest 已重新落盘，且 next segment id 大于已有最大段 id（新写入不复用 id）。
        Assert.True(File.Exists(manifestPath));
        reopened.Index(new Document(new DocumentId("4")).Set("body", "delta sonnetdb"));
        PersistentFullTextIndex reopened2 = Open();
        Assert.Equal(4, reopened2.DocumentCount);
    }

    [Fact]
    public void Manifest_missing_and_no_segments_creates_empty_index()
    {
        // 边界：目录全空（从未写过）时，重建退化为空 manifest，行为与旧实现一致。
        PersistentFullTextIndex index = Open();
        Assert.Equal(0, index.DocumentCount);
        Assert.True(File.Exists(Path.Combine(_directory, "manifest.json")));
    }

    // ── #222：批量成段 + 增量语料统计 ────────────────────────────────────────────

    [Fact]
    public void IndexMany_writes_single_segment_and_survives_reopen()
    {
        PersistentFullTextIndex index = Open();
        index.IndexMany(
        [
            new Document(new DocumentId("1")).Set("body", "alpha sonnetdb"),
            new Document(new DocumentId("2")).Set("body", "beta sonnetdb"),
            new Document(new DocumentId("3")).Set("body", "gamma sonnetdb"),
        ]);

        // 整批一个段，而非每文档一段。
        Assert.Single(Directory.GetFiles(Path.Combine(_directory, "segments"), "*.seg"));
        Assert.Equal(3, index.DocumentCount);

        PersistentFullTextIndex reopened = Open();
        Assert.Equal(3, reopened.DocumentCount);
        Assert.Equal(3, reopened.Search(new TermQuery("body", "sonnetdb"), topK: 10).Count);
        Assert.Single(reopened.Search(new TermQuery("body", "beta"), topK: 10));
    }

    [Fact]
    public void IndexMany_duplicate_ids_in_batch_last_wins()
    {
        PersistentFullTextIndex index = Open();
        index.IndexMany(
        [
            new Document(new DocumentId("1")).Set("body", "old"),
            new Document(new DocumentId("2")).Set("body", "other"),
            new Document(new DocumentId("1")).Set("body", "new"),
        ]);

        Assert.Equal(2, index.DocumentCount);
        Assert.Empty(index.Search(new TermQuery("body", "old"), topK: 10));
        Assert.Single(index.Search(new TermQuery("body", "new"), topK: 10));

        PersistentFullTextIndex reopened = Open();
        Assert.Equal(2, reopened.DocumentCount);
        Assert.Empty(reopened.Search(new TermQuery("body", "old"), topK: 10));
        Assert.Single(reopened.Search(new TermQuery("body", "new"), topK: 10));
    }

    [Fact]
    public void IndexMany_reindexing_existing_ids_tombstones_previous()
    {
        PersistentFullTextIndex index = Open();
        index.IndexMany(
        [
            new Document(new DocumentId("1")).Set("body", "old alpha"),
            new Document(new DocumentId("2")).Set("body", "old beta"),
        ]);
        index.IndexMany(
        [
            new Document(new DocumentId("1")).Set("body", "new alpha"),
            new Document(new DocumentId("3")).Set("body", "new gamma"),
        ]);

        Assert.Equal(3, index.DocumentCount);
        IReadOnlyList<SearchHit> oldHits = index.Search(new TermQuery("body", "old"), topK: 10);
        Assert.Single(oldHits);
        Assert.Equal("2", oldHits[0].DocumentId.Value);

        PersistentFullTextIndex reopened = Open();
        Assert.Equal(3, reopened.DocumentCount);
        Assert.Single(reopened.Search(new TermQuery("body", "old"), topK: 10));
        Assert.Equal(2, reopened.Search(new TermQuery("body", "new"), topK: 10).Count);
    }

    [Fact]
    public void DeleteMany_removes_documents_and_survives_reopen()
    {
        PersistentFullTextIndex index = Open();
        index.IndexMany(
        [
            new Document(new DocumentId("1")).Set("body", "alpha"),
            new Document(new DocumentId("2")).Set("body", "alpha"),
            new Document(new DocumentId("3")).Set("body", "alpha"),
        ]);

        int deleted = index.DeleteMany([new DocumentId("1"), new DocumentId("3"), new DocumentId("missing")]);

        Assert.Equal(2, deleted);
        Assert.Equal(1, index.DocumentCount);

        PersistentFullTextIndex reopened = Open();
        IReadOnlyList<SearchHit> hits = reopened.Search(new TermQuery("body", "alpha"), topK: 10);
        Assert.Single(hits);
        Assert.Equal("2", hits[0].DocumentId.Value);
    }

    [Fact]
    public void Incremental_field_stats_match_reopen_rebuilt_stats()
    {
        // 增量维护的 docCount/totalLength 直接决定 BM25 分数；
        // 重开索引会从段文件全量重建统计——两侧分数必须完全一致。
        PersistentFullTextIndex index = Open();
        index.IndexMany(
        [
            new Document(new DocumentId("1")).Set("body", "alpha beta gamma delta"),
            new Document(new DocumentId("2")).Set("body", "alpha beta"),
            new Document(new DocumentId("3")).Set("body", "alpha"),
        ]);
        index.Index(new Document(new DocumentId("4")).Set("body", "alpha epsilon zeta"));
        index.Delete(new DocumentId("2"));
        index.IndexMany(
        [
            new Document(new DocumentId("1")).Set("body", "alpha rewritten"),
            new Document(new DocumentId("5")).Set("body", "alpha beta gamma"),
        ]);

        IReadOnlyList<SearchHit> live = index.Search(new TermQuery("body", "alpha"), topK: 10);

        PersistentFullTextIndex reopened = Open();
        IReadOnlyList<SearchHit> rebuilt = reopened.Search(new TermQuery("body", "alpha"), topK: 10);

        Assert.Equal(rebuilt.Count, live.Count);
        for (int i = 0; i < live.Count; i++)
        {
            Assert.Equal(rebuilt[i].DocumentId.Value, live[i].DocumentId.Value);
            Assert.Equal(rebuilt[i].Score, live[i].Score, precision: 12);
        }
    }

    [Fact]
    public void Incremental_field_stats_match_after_merge()
    {
        PersistentFullTextIndex index = Open();
        index.IndexMany(
        [
            new Document(new DocumentId("1")).Set("body", "alpha beta"),
            new Document(new DocumentId("2")).Set("body", "alpha"),
        ]);
        index.Index(new Document(new DocumentId("3")).Set("body", "alpha gamma delta"));
        index.Delete(new DocumentId("1"));

        Assert.True(index.MergeSegments());

        IReadOnlyList<SearchHit> merged = index.Search(new TermQuery("body", "alpha"), topK: 10);
        PersistentFullTextIndex reopened = Open();
        IReadOnlyList<SearchHit> rebuilt = reopened.Search(new TermQuery("body", "alpha"), topK: 10);

        Assert.Equal(rebuilt.Count, merged.Count);
        for (int i = 0; i < merged.Count; i++)
        {
            Assert.Equal(rebuilt[i].DocumentId.Value, merged[i].DocumentId.Value);
            Assert.Equal(rebuilt[i].Score, merged[i].Score, precision: 12);
        }
    }

    [Fact]
    public void IndexMany_empty_batch_is_noop()
    {
        PersistentFullTextIndex index = Open();
        index.IndexMany([]);

        Assert.Equal(0, index.DocumentCount);
        Assert.Empty(Directory.GetFiles(Path.Combine(_directory, "segments"), "*.seg"));
    }

    [Fact]
    public void EnumerateTerms_TombstonedOnlyTermsAreExcludedAndSnapshotInvalidatesByGeneration()
    {
        PersistentFullTextIndex index = Open();
        index.IndexMany(
        [
            new Document(new DocumentId("old")).Set("body", "obsolete shared"),
            new Document(new DocumentId("live")).Set("body", "active shared"),
        ]);
        Assert.True(index.Delete(new DocumentId("old")));

        IReadOnlyCollection<string> first = index.EnumerateTerms("body");
        IReadOnlyCollection<string> cached = index.EnumerateTerms("body");

        Assert.DoesNotContain("obsolete", first);
        Assert.Contains("active", first);
        Assert.Contains("shared", first);
        Assert.Same(first, cached);
        Assert.Equal(1, index.ActiveTermSnapshotBuildCount);

        index.Index(new Document(new DocumentId("new")).Set("body", "fresh"));
        IReadOnlyCollection<string> afterWrite = index.EnumerateTerms("body");

        Assert.Contains("fresh", afterWrite);
        Assert.Equal(2, index.ActiveTermSnapshotBuildCount);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private PersistentFullTextIndex Open()
    {
        return PersistentFullTextIndex.Open(
            _directory,
            new UnicodeTokenizer(),
            options: new PersistentIndexOptions { EnableBackgroundMerge = false });
    }

}
