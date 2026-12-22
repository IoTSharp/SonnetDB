using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB.Configuration;
using SonnetDB.Data;
using SonnetDB.Data.Documents;
using SonnetDB.Data.Kv;
using SonnetDB.Data.Mq;
using SonnetDB.Json;
using SonnetMQ;
using Xunit;

namespace SonnetDB.Tests;

/// <summary>
/// M28 P5b #241 端到端等价测试：同一操作分别在 <c>Protocol=frame-http2</c> 与 <c>Protocol=rest</c>
/// 下经真实 Kestrel 执行，断言 MQ / KV / 文档结果字节一致；ADO SQL 因帧路径返回更富的 CLR 类型
/// （记录在案的差异，见 docs/frame-protocol.md）单独断言帧富类型。并验证帧不支持的操作在
/// <c>frame-http2</c> 下优雅回落 REST。
/// </summary>
public sealed class FrameTransportParityTests : IAsyncLifetime
{
    private WebApplication? _app;
    private string _baseUrl = string.Empty;
    private string _frameH2Url = string.Empty;
    private string? _dataRoot;
    private const string _adminToken = "parity-admin";
    private const string _dbName = "parity_e2e";

    public async Task InitializeAsync()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), "sndb-frame-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);

        var options = new ServerOptions
        {
            DataRoot = _dataRoot,
            AutoLoadExistingDatabases = true,
            AllowAnonymousProbes = true,
            Tokens = new Dictionary<string, string>
            {
                [_adminToken] = ServerRoles.Admin,
                ["reader-mq"] = ServerRoles.ReadOnly,
                ["writer-mq"] = ServerRoles.ReadWrite,
            },
            MqSyncOnPublish = true,
            MqMaxDeliveryAttempts = 2,
            MqMessageIdDeduplicationWindow = 16,
        };
        _app = TestServerHost.Build(options, extraArgs:
        [
            "--Kestrel:Endpoints:FrameH2:Url=http://127.0.0.1:0",
            "--Kestrel:Endpoints:FrameH2:Protocols=Http2",
        ]);
        await _app.StartAsync();
        var addresses = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()
            ?? throw new InvalidOperationException("Kestrel 未暴露监听地址。");
        foreach (string address in addresses.Addresses)
        {
            if (await ProbeIsHttp11Async(address))
                _baseUrl = address;
            else
                _frameH2Url = address;
        }
        Assert.NotEmpty(_baseUrl);
        Assert.NotEmpty(_frameH2Url);

        using var http = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        var resp = await http.PostAsync("/v1/db", new StringContent(
            $"{{\"name\":\"{_dbName}\"}}", Encoding.UTF8, "application/json"));
        resp.EnsureSuccessStatusCode();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        if (_dataRoot is not null && Directory.Exists(_dataRoot))
        {
            try { Directory.Delete(_dataRoot, recursive: true); } catch { /* best-effort */ }
        }
    }

    private string ExactTransportConnString(string protocol)
    {
        string baseUrl = protocol == "frame-http2" ? _frameH2Url : _baseUrl;
        return $"Data Source=sonnetdb+http://{new Uri(baseUrl).Authority}/{_dbName};Token={_adminToken};Timeout=30;Protocol={protocol}";
    }

    // ────────────────────────────── MQ ──────────────────────────────

    /// <summary>发布对账拒绝只读凭据、超限输入和重复属性，未命中不创建主题。</summary>
    [Fact]
    public async Task Mq_ReceiptPermissionAndLimits()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var http = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        var store = _app!.Services.GetRequiredService<SonnetMQ.SonnetMqStore>();
        Assert.True(store.Options.SyncOnPublish);
        Assert.Equal(2, store.Options.MaxDeliveryAttempts);
        Assert.Equal(16, store.Options.MessageIdDeduplicationWindow);
        async Task Query(string token, string body, HttpStatusCode expected)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/db/{_dbName}/mq/unseen/publish-receipt")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request, deadline.Token);
            Assert.Equal(expected, response.StatusCode);
        }
        await Query("reader-mq", "{}", HttpStatusCode.Forbidden);
        await Query(_adminToken, """{"messageId":"a","messageId":"a"}""", HttpStatusCode.BadRequest);
        await Query(_adminToken, new string(' ', 2049), HttpStatusCode.RequestEntityTooLarge);
        await Query(_adminToken, """{"messageId":"x"}""", HttpStatusCode.OK);
        Assert.DoesNotContain(store.ListTopicStats(), x => x.Topic == _dbName + ".unseen");
    }

    /// <summary>验证收件箱的权限与逐项处理证据。原 REST 和二进制帧确认都不能跳过受保护组的未决消息。</summary>
    [Fact]
    public async Task Mq_Inbox_EnforcesPermissionsAndCompletionAcrossTransports()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        const string topic = "inbox-orders";
        const string group = "workers";
        using var http = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        using var rest = new SndbMqClient(ExactTransportConnString("rest"));
        using var frame = new SndbMqClient(ExactTransportConnString("frame-http2"));
        Assert.Equal(0, await rest.EnsureConsumerGroupAsync(topic, group, token));
        Assert.Equal(0, await rest.PublishAsync(topic, [7], cancellationToken: token));
        Assert.Equal(1, await rest.PublishAsync(topic, [8], cancellationToken: token));

        async Task<SonnetMqInboxResponse> SendAsync(SonnetMqInboxRequest request, string credential = "writer-mq",
            HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var post = new HttpRequestMessage(HttpMethod.Post, $"/v1/db/{_dbName}/mq/{topic}/inbox")
            {
                Content = JsonContent.Create(request, ServerJsonContext.Default.SonnetMqInboxRequest),
            };
            post.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            using var response = await http.SendAsync(post, token);
            Assert.Equal(expected, response.StatusCode);
            if (expected != HttpStatusCode.OK)
            {
                Assert.DoesNotContain("private-identity", await response.Content.ReadAsStringAsync(token));
                return new SonnetMqInboxResponse();
            }
            Assert.True(response.Headers.CacheControl?.NoStore);
            var reply = await response.Content.ReadFromJsonAsync(ServerJsonContext.Default.SonnetMqInboxResponse, token);
            Assert.NotNull(reply);
            if (request.Action != "read")
                Assert.Empty(reply.Batches);
            return reply;
        }

        var read = new SonnetMqInboxRequest { Action = "read", ConsumerGroup = group };
        var enable = read with { Action = "enable", Offset = 0 };
        var ack = read with { Action = "ack", Offset = 1 };
        await SendAsync(read, "reader-mq", HttpStatusCode.Forbidden);
        await SendAsync(enable, expected: HttpStatusCode.Forbidden);
        await SendAsync(read with { Sources = [null!] }, expected: HttpStatusCode.BadRequest);
        await SendAsync(enable with { Offset = 1 }, _adminToken, HttpStatusCode.Conflict);
        Assert.Equal(0, (await SendAsync(enable, _adminToken)).NextOffset);
        await Assert.ThrowsAsync<SndbServerException>(() => rest.AckAsync(topic, group, 1, token));
        await Assert.ThrowsAsync<SndbServerException>(() => frame.AckAsync(topic, group, 1, token));
        Assert.Equal(0, await rest.EnsureConsumerGroupAsync(topic, "other", token));
        Assert.Equal(1, await frame.AckAsync(topic, "other", 0, token));
        Assert.Equal(0, (await rest.GetStatsAsync(topic, token)).ConsumerOffsets[group]);

        var register = read with
        {
            Action = "register",
            BatchId = Guid.NewGuid(),
            Payload = [1, 2, 3],
            Sources =
            [
                new SonnetMqInboxSource { Offset = 0, Identity = "private-identity-0" },
                new SonnetMqInboxSource { Offset = 1, Identity = "private-identity-1" },
            ],
        };
        await SendAsync(register with { Sources = [register.Sources[0] with { Offset = 2 }] },
            expected: HttpStatusCode.Conflict);
        await SendAsync(register);
        var batch = Assert.Single((await SendAsync(read)).Batches);
        Assert.Equal(register.BatchId, batch.BatchId);
        Assert.Equal(register.Payload, batch.Payload);
        Assert.Equal(register.Sources, batch.Sources);
        await SendAsync(read with { Action = "result", BatchId = batch.BatchId, Results = [1, 1] });
        var skipped = new SonnetMqInboxDecision { Offset = 0, Status = "skipped", Fingerprint = new string('A', 64) };
        var started = new SonnetMqInboxDecision
        {
            Offset = 1,
            Status = "started",
            ClaimId = Guid.NewGuid(),
            Fingerprint = new string('B', 64),
        };
        await SendAsync(read with { Action = "decide", Decisions = [skipped] });
        Assert.True((await SendAsync(read with { Action = "decide", Decisions = [started] })).Acquired);
        await SendAsync(read with
        {
            Action = "decide",
            Decisions = [started with { Status = "completed", ClaimId = Guid.NewGuid() }],
        }, expected: HttpStatusCode.Conflict);
        await SendAsync(ack, expected: HttpStatusCode.Conflict);
        Assert.Equal(0, (await rest.GetStatsAsync(topic, token)).ConsumerOffsets[group]);
        await SendAsync(read with { Action = "decide", Decisions = [started with { Status = "completed" }] });
        await SendAsync(ack with { Action = "verify" });
        Assert.Equal(2, (await SendAsync(ack)).NextOffset);
        Assert.Equal(2, (await rest.GetStatsAsync(topic, token)).ConsumerOffsets[group]);
        var completed = await SendAsync(read);
        Assert.Empty(completed.Batches);
        Assert.False(string.IsNullOrWhiteSpace(completed.LastProof));
    }

    /// <summary>绑定到另一数据库后，不接受缺失、跨库或伪造的回执，并在确认前复查是否发生冲突。</summary>
    [Fact]
    public async Task Mq_Inbox_BoundDatabaseRejectsForgedReceiptResults()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        const string topic = "bound-receipts";
        const string group = "workers";
        const string target = "receipt_target";
        using var http = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        using var create = await http.PostAsync("/v1/db",
            new StringContent("""{"name":"receipt_target"}""", Encoding.UTF8, "application/json"), token);
        create.EnsureSuccessStatusCode();
        using var mq = new SndbMqClient(ExactTransportConnString("rest"));
        Assert.Equal(0, await mq.EnsureConsumerGroupAsync(topic, group, token));
        Assert.Equal(0, await mq.PublishAsync(topic, [1], cancellationToken: token));

        async Task<SonnetMqInboxResponse> SendAsync(SonnetMqInboxRequest request, HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var content = JsonContent.Create(request, ServerJsonContext.Default.SonnetMqInboxRequest);
            using var response = await http.PostAsync($"/v1/db/{_dbName}/mq/{topic}/inbox", content, token);
            Assert.Equal(expected, response.StatusCode);
            if (expected != HttpStatusCode.OK)
                return new SonnetMqInboxResponse();
            return Assert.IsType<SonnetMqInboxResponse>(
                await response.Content.ReadFromJsonAsync(ServerJsonContext.Default.SonnetMqInboxResponse, token));
        }

        var read = new SonnetMqInboxRequest { Action = "read", ConsumerGroup = group };
        var enable = read with { Action = "enable", ReceiptDatabase = target };
        await SendAsync(enable);
        await SendAsync(enable with { ReceiptDatabase = _dbName }, HttpStatusCode.Conflict);
        await SendAsync(enable with { ReceiptDatabase = "" }, HttpStatusCode.Conflict);
        var capabilities = await SendAsync(read);
        Assert.Equal(target, capabilities.ReceiptDatabase);
        Assert.True(capabilities.SupportsDecideAck);
        Assert.False(capabilities.SupportsIngest);
        await SendAsync(read with { Action = "ingest", ReceiptDatabase = target }, HttpStatusCode.BadRequest);
        using var minimal = await http.PostAsync($"/v1/db/{_dbName}/mq/{topic}/inbox",
            new StringContent("""{"action":"read","consumerGroup":"workers"}""", Encoding.UTF8, "application/json"), token);
        minimal.EnsureSuccessStatusCode();

        const string body = """
            {"precision":"ms","points":[{"measurement":"cpu","t":10,"tags":{"host":"a"},"fields":{"value":1.5}}]}
            """;
        var id = Guid.NewGuid();
        await SendAsync(read with
        {
            Action = "register",
            BatchId = id,
            Payload = Encoding.UTF8.GetBytes(body),
            Sources = [new SonnetMqInboxSource { Offset = 0, Identity = "cpu-0" }],
        });
        var result = read with { Action = "result", BatchId = id, Results = [1] };
        await SendAsync(result with { Results = [0] });
        await SendAsync(result, HttpStatusCode.Conflict);
        using var wrongDb = await http.PostAsync($"/v1/db/{_dbName}/points/receipts/{id:D}",
            new StringContent(body, Encoding.UTF8, "application/json"), token);
        wrongDb.EnsureSuccessStatusCode();
        await SendAsync(result, HttpStatusCode.Conflict);
        var path = $"/v1/db/{target}/points/receipts/{id:D}";
        using var saved = await http.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"), token);
        saved.EnsureSuccessStatusCode();
        await SendAsync(result with { Results = [2] }, HttpStatusCode.Conflict);
        await SendAsync(result);
        await SendAsync(read with
        {
            Action = "decide",
            Decisions = [new SonnetMqInboxDecision { Offset = 0, Status = "skipped", Fingerprint = "ok" }],
        });
        await SendAsync(read with { Action = "verify", Offset = 0 });
        using var conflict = await http.PostAsync(path, new StringContent(body + " ", Encoding.UTF8, "application/json"), token);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        await SendAsync(read with { Action = "ack", Offset = 0 }, HttpStatusCode.Conflict);
        await SendAsync(read with
        {
            Action = "decide_ack",
            Decisions = [new SonnetMqInboxDecision { Offset = 0, Status = "skipped", Fingerprint = "ok" }],
        }, HttpStatusCode.Conflict);
        Assert.Equal(0, (await mq.GetStatsAsync(topic, token)).ConsumerOffsets[group]);
    }

    /// <summary>已发布和新消息混批时，重复位点合法。结果未知时可按 ID 查询原始正文摘要。</summary>
    [Theory]
    [InlineData("frame-http2")]
    [InlineData("rest")]
    public async Task Mq_ReconcileDuplicateBatchAndRedeliver(string protocol)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var mq = new SndbMqClient(ExactTransportConnString(protocol));
        const string topic = "receipts";
        var original = new SndbMqPublishEntry(new byte[] { 17 }, new Dictionary<string, string> { ["message-id"] = "evt-甲" });
        Assert.Null((await mq.GetPublishReceiptAsync(topic, "evt-甲", token)).Offset);
        Assert.Equal(0, await mq.PublishAsync(topic, [17], original.Headers, token));
        Assert.Equal(1, await mq.PublishAsync(topic, [18], cancellationToken: token));
        var offsets = await mq.PublishManyAsync(topic, [original, new(new byte[] { 19 }), original, new(new byte[] { 20 })], token);
        Assert.Equal([0L, 2L, 0L, 3L], offsets);
        var receipt = await mq.GetPublishReceiptAsync(topic, "evt-甲", token);
        Assert.Equal(0, receipt.Offset);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(original.Payload.Span)), receipt.PayloadSha256);
        Assert.Equal(4, (await mq.GetStatsAsync(topic, token)).NextOffset);
        using var consumer = mq.Consumer(topic, "workers").EnsureGroup().Prefetch(3).Build();
        await using var iter = consumer.PullAsync(token).GetAsyncEnumerator();
        Assert.True(await iter.MoveNextAsync());
        var rejected = iter.Current;
        Assert.Equal(0, (await mq.GetStatsAsync(topic, token)).ConsumerOffsets["workers"]);
        var nack = await rejected.NackAsync("retry", token);
        Assert.Equal(nack, await rejected.NackAsync("duplicate call", token));
        Assert.True(await iter.MoveNextAsync());
        Assert.Equal(0, iter.Current.Offset);
        Assert.Equal("1", iter.Current.Headers["x-delivery-attempt"]);
        Assert.Equal(1, await iter.Current.AckAsync(token));
    }

    [Theory]
    [InlineData("frame-http2")]
    [InlineData("rest")]
    public async Task Mq_Publish_Pull_Ack_Batch_Stats(string protocol)
    {
        using var mq = new SndbMqClient(ExactTransportConnString(protocol));
        string topic = "mq_" + protocol.Replace('-', '_');

        byte[] p1 = [0x00, 0x7F, 0x80, 0xFF];
        var headers = new Dictionary<string, string> { ["src"] = "设备-α" };
        long off1 = await mq.PublishAsync(topic, p1, headers);
        Assert.Equal(0, off1);

        var batch = new[]
        {
            new SndbMqPublishEntry(new byte[] { 1, 2, 3 }),
            new SndbMqPublishEntry(new byte[] { 4, 5, 6 }),
        };
        var offs = await mq.PublishManyAsync(topic, batch);
        Assert.Equal(new long[] { 1, 2 }, offs);

        var messages = await mq.PullAsync(topic, "g1", 10);
        Assert.Equal(3, messages.Count);
        Assert.Equal(p1, messages[0].Payload);
        Assert.Equal("设备-α", messages[0].Headers["src"]);
        Assert.Equal(new byte[] { 4, 5, 6 }, messages[2].Payload);

        long next = await mq.AckAsync(topic, "g1", messages[^1].Offset);
        Assert.Equal(3, next);

        // stats 恒走 REST，两模式都可用
        var stats = await mq.GetStatsAsync(topic);
        Assert.Equal(3, stats.NextOffset);
    }

    // ────────────────────────────── KV ──────────────────────────────

    [Theory]
    [InlineData("frame-http2")]
    [InlineData("rest")]
    public async Task Kv_Set_Get_Scan_WithNamespace(string protocol)
    {
        using var kv = new SndbKvClient(ExactTransportConnString(protocol));
        string keyspace = "ks_" + protocol.Replace('-', '_');
        const string ns = "dev";

        long v1 = await kv.SetAsync(keyspace, ns, "k1", [10, 20, 30]);
        Assert.True(v1 > 0);
        await kv.SetAsync(keyspace, ns, "k2", [40, 50]);

        var got = await kv.GetAsync(keyspace, ns, "k1");
        Assert.NotNull(got);
        Assert.Equal(new byte[] { 10, 20, 30 }, got!.Value);
        Assert.Equal("k1", got.Key); // 返回的是未限定 key

        var missing = await kv.GetAsync(keyspace, ns, "nope");
        Assert.Null(missing);

        var scanned = await kv.ScanPrefixAsync(keyspace, ns, "k");
        Assert.Equal(2, scanned.Count);
        Assert.All(scanned, e => Assert.DoesNotContain(":", e.Key)); // 前缀已剥离
        Assert.Contains(scanned, e => e.Key == "k1");
        Assert.Contains(scanned, e => e.Key == "k2");
    }

    [Fact]
    public async Task Kv_UnsupportedOp_FallsBackToRest_UnderFrameProtocol()
    {
        using var kv = new SndbKvClient(ExactTransportConnString("frame-http2"));
        // Increment 无帧 op → 无条件走 REST，即使 Protocol=frame-http2
        var (value, version) = await kv.IncrementAsync("ks_incr", "n", "counter", 5);
        Assert.Equal(5, value);
        Assert.True(version > 0);
    }

    // ────────────────────────────── 文档 ──────────────────────────────

    [Theory]
    [InlineData("frame-http2")]
    [InlineData("rest")]
    public async Task Document_Insert_FindOne_FindByIds(string protocol)
    {
        using var doc = new SndbDocumentClient(ExactTransportConnString(protocol));
        string coll = "coll_" + protocol.Replace('-', '_');
        await doc.CreateCollectionAsync(coll);

        var writeResult = await doc.InsertManyAsync(coll, new[]
        {
            new KeyValuePair<string, string>("d1", "{\"name\":\"甲\",\"n\":1}"),
            new KeyValuePair<string, string>("d2", "{\"name\":\"乙\",\"n\":2}"),
        });
        Assert.Equal(2, writeResult.Inserted);

        var one = await doc.FindOneAsync(coll, "d1");
        Assert.NotNull(one);
        Assert.Equal("d1", one!.Id);
        using (var parsed = System.Text.Json.JsonDocument.Parse(one.Json))
            Assert.Equal("甲", parsed.RootElement.GetProperty("name").GetString());

        var found = await doc.FindAsync(coll, new SndbDocumentFindOptions { Ids = ["d1", "d2"] });
        Assert.Equal(2, found.Count);
    }

    [Fact]
    public async Task Document_AdvancedFind_FallsBackToRest_UnderFrameProtocol()
    {
        using var doc = new SndbDocumentClient(ExactTransportConnString("frame-http2"));
        const string coll = "coll_adv";
        await doc.CreateCollectionAsync(coll);
        await doc.InsertManyAsync(coll, new[]
        {
            new KeyValuePair<string, string>("a", "{\"tag\":\"x\"}"),
            new KeyValuePair<string, string>("b", "{\"tag\":\"y\"}"),
        });

        // 带 filter 的 advanced find 无帧 op → 回落 REST
        var found = await doc.FindAsync(coll, new SndbDocumentFindOptions
        {
            Filter = new SndbDocumentFilter { Path = "$.tag", Op = "eq", Value = System.Text.Json.JsonSerializer.SerializeToElement("x") },
        });
        var single = Assert.Single(found);
        Assert.Equal("a", single.Id);
    }

    // ────────────────────────────── ADO SQL ──────────────────────────────

    [Theory]
    [InlineData("frame-http2")]
    [InlineData("rest")]
    public void AdoSql_Select_ColumnsAndRowsMatch(string protocol)
    {
        SeedCpuMeasurement();

        using var c = new SndbConnection(ExactTransportConnString(protocol));
        c.Open();
        using var sel = c.CreateCommand();
        sel.CommandText = "SELECT time, host, value FROM cpu ORDER BY time";
        using var r = sel.ExecuteReader();

        Assert.Equal(3, r.FieldCount);
        Assert.Equal(["time", "host", "value"], new[] { r.GetName(0), r.GetName(1), r.GetName(2) });
        Assert.True(r.Read());
        Assert.Equal(1000L, r.GetInt64(0));
        Assert.Equal("a", r.GetString(1));
        Assert.Equal(1.5, r.GetDouble(2));
        Assert.True(r.Read());
        Assert.Equal(2000L, r.GetInt64(0));
        Assert.False(r.Read());
    }

    [Fact]
    public void AdoSql_GraphTableShortestPath_StreamsRowsOverRest()
    {
        const string graphName = "pgq_rest";
        using (var setup = new SndbConnection(ExactTransportConnString("rest")))
        {
            setup.Open();
            using var command = setup.CreateCommand();
            command.CommandText = $"CREATE GRAPH {graphName}";
            command.ExecuteNonQuery();
            command.CommandText = $"""
                INSERT INTO GRAPH {graphName} VERTEX (id, labels)
                VALUES (1, 1), (2, 1), (3, 1)
                """;
            Assert.Equal(3, command.ExecuteNonQuery());
            command.CommandText = $"""
                INSERT INTO GRAPH {graphName} EDGE (id, source_id, target_id, label_id)
                VALUES (10, 1, 2, 2), (11, 2, 3, 2), (12, 1, 3, 2)
                """;
            Assert.Equal(3, command.ExecuteNonQuery());
        }

        using var connection = new SndbConnection(ExactTransportConnString("rest"));
        connection.Open();
        using var select = connection.CreateCommand();
        select.CommandText = $$"""
            SELECT end_id, hops, vertex_ids
            FROM GRAPH_TABLE (
                {{graphName}}
                MATCH p = ANY SHORTEST SIMPLE (a IS 1)-[e IS 2]->{2,4}(b IS 1)
                WHERE a.id = 1 AND b.id = 3
                COLUMNS (b.id AS end_id, p.length AS hops, p.vertex_ids AS vertex_ids)
            )
            """;
        using var reader = select.ExecuteReader();

        Assert.Equal(["end_id", "hops", "vertex_ids"],
            new[] { reader.GetName(0), reader.GetName(1), reader.GetName(2) });
        Assert.True(reader.Read());
        Assert.Equal(3L, reader.GetInt64(0));
        Assert.Equal(2L, reader.GetInt64(1));
        Assert.Equal("1,2,3", reader.GetString(2));
        Assert.False(reader.Read());
    }

    [Fact]
    public void AdoSql_Write_FallsBackToRest_UnderFrameProtocol()
    {
        using var c = new SndbConnection(ExactTransportConnString("frame-http2"));
        c.Open();
        using (var ddl = c.CreateCommand())
        {
            ddl.CommandText = "CREATE MEASUREMENT wr (host TAG, value FIELD FLOAT)";
            ddl.ExecuteNonQuery(); // 写语句 → 回落 REST，不抛
        }
        using var ins = c.CreateCommand();
        ins.CommandText = "INSERT INTO wr (time, host, value) VALUES (10, 'z', 9.5)";
        Assert.Equal(1, ins.ExecuteNonQuery());
    }

    [Fact]
    public void AdoSql_DateTimeColumn_RestAndFrameReturnDateTime()
    {
        // 写与建表走 REST，分别验证两种读取传输的关系列类型。
        using (var c = new SndbConnection(ExactTransportConnString("rest")))
        {
            c.Open();
            using var ddl = c.CreateCommand();
            ddl.CommandText = "CREATE TABLE evt (id INT, at DATETIME, PRIMARY KEY (id))";
            ddl.ExecuteNonQuery();
            using var ins = c.CreateCommand();
            ins.CommandText = "INSERT INTO evt (id, at) VALUES (1, '2026-07-06T10:20:30Z')";
            ins.ExecuteNonQuery();
        }

        using (var frameConn = new SndbConnection(ExactTransportConnString("frame-http2")))
        {
            frameConn.Open();
            using var sel = frameConn.CreateCommand();
            sel.CommandText = "SELECT at FROM evt WHERE id = 1";
            using var r = sel.ExecuteReader();
            Assert.True(r.Read());
            Assert.IsType<DateTime>(r.GetValue(0)); // 帧富类型
        }

        using (var restConn = new SndbConnection(ExactTransportConnString("rest")))
        {
            restConn.Open();
            using var sel = restConn.CreateCommand();
            sel.CommandText = "SELECT at FROM evt WHERE id = 1";
            using var r = sel.ExecuteReader();
            Assert.True(r.Read());
            Assert.IsType<DateTime>(r.GetValue(0));
        }
    }

    private void SeedCpuMeasurement()
    {
        using var c = new SndbConnection(ExactTransportConnString("rest"));
        c.Open();
        using var ddl = c.CreateCommand();
        ddl.CommandText = "CREATE MEASUREMENT cpu (host TAG, value FIELD FLOAT)";
        ddl.ExecuteNonQuery();
        using var ins = c.CreateCommand();
        ins.CommandText = "INSERT INTO cpu (time, host, value) VALUES (1000, 'a', 1.5), (2000, 'a', 2.5)";
        ins.ExecuteNonQuery();
    }

    private static async Task<bool> ProbeIsHttp11Async(string address)
    {
        using var client = new HttpClient();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address + "/healthz")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using var response = await client.SendAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }
}
