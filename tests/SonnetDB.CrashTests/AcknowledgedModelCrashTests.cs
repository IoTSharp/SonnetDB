using System.Diagnostics;
using SonnetDB.Engine;
using SonnetDB.FullText.Index;
using SonnetDB.FullText.Query;
using SonnetDB.FullText.Storage;
using SonnetDB.FullText.Tokenizers.Unicode;
using SonnetDB.ObjectStorage;
using Xunit;

namespace SonnetDB.CrashTests;

public sealed partial class CrashReliabilityTests
{
    /// <summary>KV 混合批次确认后强杀，重开保留新增和删除，并允许再次写入。</summary>
    [Fact]
    public void crash_kill9_afterKvAck_ReopenAndWriteAgain()
    {
        string root = KillAfterModelAck("ack_kv");
        using (var db = Tsdb.Open(MakeOptions(root)))
        {
            var keys = db.Keyspaces.Open("devices");
            Assert.Equal([1, 2, 3], keys.Get("first"));
            Assert.Null(keys.Get("removed"));
            keys.Put("next", [4, 5]);
        }

        using var reopened = Tsdb.Open(MakeOptions(root));
        var recovered = reopened.Keyspaces.Open("devices");
        Assert.Equal([1, 2, 3], recovered.Get("first"));
        Assert.Null(recovered.Get("removed"));
        Assert.Equal([4, 5], recovered.Get("next"));
    }

    /// <summary>默认对象目录写入确认后强杀，重开读取元数据和正文，再写入第二个对象。</summary>
    [Fact]
    public async Task crash_kill9_afterObjectAck_ReopenAndWriteAgain()
    {
        string root = KillAfterModelAck("ack_object");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using (var db = Tsdb.Open(MakeOptions(root)))
        {
            var store = new SndbObjectStore(db);
            await VerifyObjectAsync(store, "first", "confirmed"u8.ToArray());
            using var body = new MemoryStream("written again"u8.ToArray(), writable: false);
            await store.PutObjectAsync("media", "next", body, cancellationToken: deadline.Token);
        }

        using var reopened = Tsdb.Open(MakeOptions(root));
        var recovered = new SndbObjectStore(reopened);
        await VerifyObjectAsync(recovered, "first", "confirmed"u8.ToArray());
        await VerifyObjectAsync(recovered, "next", "written again"u8.ToArray());

        async Task VerifyObjectAsync(SndbObjectStore store, string key, byte[] expected)
        {
            Assert.NotNull(store.HeadObject("media", key));
            var read = Assert.IsType<SndbObjectReadResult>(store.OpenRead("media", key));
            await using var content = read.Content;
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, deadline.Token);
            Assert.Equal(expected, buffer.ToArray());
        }
    }

    /// <summary>文档向量写入确认后强杀，检查重建索引的最近邻，再插入新的方向。</summary>
    [Fact]
    public void crash_kill9_afterVectorAck_ReopenAndWriteAgain()
    {
        string root = KillAfterModelAck("ack_vector");
        using (var db = Tsdb.Open(MakeOptions(root)))
        {
            var docs = db.Documents.Open("docs");
            var index = Assert.Single(docs.Schema.VectorIndexes);
            Assert.Equal(2, docs.GetVectorIndexedCount(index));
            Assert.Equal("first", Assert.Single(docs.SearchVector(index, [1f, 0f, 0f], 1)).Id);
            Assert.Equal("second", Assert.Single(docs.SearchVector(index, [0f, 1f, 0f], 1)).Id);
            docs.Insert("next", """{"embedding":[0,0,1]}""");
        }

        using var reopened = Tsdb.Open(MakeOptions(root));
        var recovered = reopened.Documents.Open("docs");
        var rebuilt = Assert.Single(recovered.Schema.VectorIndexes);
        Assert.Equal(3, recovered.GetVectorIndexedCount(rebuilt));
        Assert.Equal("next", Assert.Single(recovered.SearchVector(rebuilt, [0f, 0f, 1f], 1)).Id);
        Assert.Equal("first", Assert.Single(recovered.SearchVector(rebuilt, [1f, 0f, 0f], 1)).Id);
    }

    /// <summary>独立全文索引删除确认后强杀，检查持久段、删除标记和后续增量写入。</summary>
    [Fact]
    public void crash_kill9_afterFullTextAck_ReopenAndWriteAgain()
    {
        string root = KillAfterModelAck("ack_fulltext");
        var index = PersistentFullTextIndex.Open(root, new UnicodeTokenizer());
        Assert.Equal(1, index.DocumentCount);
        Assert.Empty(index.Search(new TermQuery("body", "obsolete"), topK: 2));
        Assert.Equal("first", Assert.Single(index.Search(new TermQuery("body", "alpha"), topK: 2)).DocumentId.Value);
        index.Index(new Document(new DocumentId("next")).Set("body", "beta"));

        var reopened = PersistentFullTextIndex.Open(root, new UnicodeTokenizer());
        Assert.Equal(2, reopened.DocumentCount);
        Assert.Empty(reopened.Search(new TermQuery("body", "obsolete"), topK: 2));
        Assert.Equal("first", Assert.Single(reopened.Search(new TermQuery("body", "alpha"), topK: 2)).DocumentId.Value);
        Assert.Equal("next", Assert.Single(reopened.Search(new TermQuery("body", "beta"), topK: 2)).DocumentId.Value);
    }

    private string KillAfterModelAck(string scenario)
    {
        string root = NewScenarioRoot();
        string ready = Path.Combine(root, scenario + ".ready");
        using Process child = StartChild(scenario, root, ready);
        try
        {
            WaitForReady(child, ready, TimeSpan.FromSeconds(15));
            Assert.Equal(scenario, File.ReadAllText(ready));
            Console.WriteLine(File.ReadAllText(Path.Combine(root, "child-process.txt")));
            Assert.False(child.HasExited);
        }
        finally
        {
            TerminateAndWait(child, TimeSpan.FromSeconds(10));
        }
        Assert.NotEqual(0, child.ExitCode);
        return root;
    }
}
