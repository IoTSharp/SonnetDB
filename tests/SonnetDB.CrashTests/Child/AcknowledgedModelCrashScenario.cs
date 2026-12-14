using SonnetDB.Documents;
using SonnetDB.Engine;
using SonnetDB.FullText.Index;
using SonnetDB.FullText.Storage;
using SonnetDB.FullText.Tokenizers.Unicode;
using SonnetDB.Kv;
using SonnetDB.ObjectStorage;

internal static class AcknowledgedModelCrashScenario
{
    internal static async Task RunAsync(string scenario, TsdbOptions options, Action signalReady)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        if (scenario == "ack_fulltext")
        {
            var index = PersistentFullTextIndex.Open(options.RootDirectory, new UnicodeTokenizer());
            index.IndexMany([
                new Document(new DocumentId("removed")).Set("body", "obsolete"),
                new Document(new DocumentId("first")).Set("body", "alpha"),
            ]);
            if (!index.Delete(new DocumentId("removed")))
                throw new InvalidOperationException("删除全文文档未得到成功确认。");
            await HoldAfterAckAsync();
            return;
        }

        using var db = Tsdb.Open(options);
        switch (scenario)
        {
            case "ack_kv":
                var keys = db.Keyspaces.Open("devices");
                keys.Put("removed", [9]);
                keys.ApplyBatch([
                    KvBatchMutation.Delete("removed"u8.ToArray()),
                    KvBatchMutation.Put("first"u8.ToArray(), [1, 2, 3]),
                ]);
                break;
            case "ack_object":
                var store = new SndbObjectStore(db);
                store.CreateBucket("media");
                using (var body = new MemoryStream("confirmed"u8.ToArray(), writable: false))
                    await store.PutObjectAsync("media", "first", body, cancellationToken: deadline.Token);
                break;
            case "ack_vector":
                db.Documents.Create(DocumentCollectionSchema.Create("docs"));
                db.Documents.CreateVectorIndex("docs", new DocumentVectorIndexDefinition("vec", "$.embedding", 3));
                var docs = db.Documents.Open("docs");
                docs.Insert("first", """{"embedding":[1,0,0]}""");
                docs.Insert("second", """{"embedding":[0,1,0]}""");
                break;
            default:
                throw new ArgumentException("未知的模型强杀场景。", nameof(scenario));
        }
        await HoldAfterAckAsync();

        async Task HoldAfterAckAsync()
        {
            // 每个写入 API 成功返回后才原子发布标记，保持写入进程存活供父进程终止。
            deadline.Token.ThrowIfCancellationRequested();
            signalReady();
            await Task.Delay(TimeSpan.FromSeconds(30), deadline.Token);
            throw new TimeoutException("父进程未在期限内终止已确认写入的子进程。");
        }
    }
}
