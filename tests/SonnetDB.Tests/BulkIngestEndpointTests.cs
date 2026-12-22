using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB;
using SonnetDB.Configuration;
using SonnetDB.Contracts;
using SonnetDB.Engine;
using SonnetDB.Hosting;
using SonnetDB.Json;
using SonnetDB.Query;
using SonnetMQ;
using Xunit;

namespace SonnetDB.Tests;

/// <summary>
/// PR #44 端到端测试：批量入库三端点 (lp / json / bulk) + RBAC + 错误策略 + flush。
/// </summary>
public sealed class BulkIngestEndpointTests : IAsyncLifetime
{
    private WebApplication? _app;
    private string? _baseUrl;
    private string? _dataRoot;
    private const string _adminToken = "admin-bulk-token";
    private const string _readWriteToken = "rw-bulk-token";
    private const string _readOnlyToken = "ro-bulk-token";
    private const string _dbName = "bulkdb";
    private readonly ReceiptClock _clock = new();

    private sealed class ReceiptClock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UtcNow.UtcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        internal void Advance(TimeSpan duration) => Interlocked.Add(ref _ticks, duration.Ticks);
    }

    public async Task InitializeAsync()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), "sndb-bulk-server-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);
        var options = new ServerOptions
        {
            DataRoot = _dataRoot,
            AutoLoadExistingDatabases = true,
            AllowAnonymousProbes = true,
            MeasurementReceiptRetentionHours = 24,
            EnableMqInboxIngest = true,
            MaxMeasurementReceiptBatches = 10,
            MaxRealtimeReceiptRequestsPerDatabase = 2,
            MaxRealtimeReceiptBytesPerDatabase = 2 * 1024 * 1024,
            MaxBackfillReceiptRequestsPerDatabase = 1,
            MaxBackfillReceiptBytesPerDatabase = 128,
            MaxBackfillReceiptPointsPerSecondPerDatabase = 1,
            Tokens = new Dictionary<string, string>
            {
                [_adminToken] = ServerRoles.Admin,
                [_readWriteToken] = ServerRoles.ReadWrite,
                [_readOnlyToken] = ServerRoles.ReadOnly,
            },
        };
        _app = TestServerHost.Build(options, services => services.AddSingleton<TimeProvider>(_clock));
        await _app.StartAsync();
        var addresses = _app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()
            ?? throw new InvalidOperationException("Kestrel 未暴露监听地址。");
        _baseUrl = addresses.Addresses.First();

        // 准备数据库与 measurement
        using var admin = CreateClient(_adminToken);
        var create = await admin.PostAsync("/v1/db",
            JsonContent.Create(new CreateDatabaseRequest(_dbName), ServerJsonContext.Default.CreateDatabaseRequest));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var sql = await admin.PostAsync($"/v1/db/{_dbName}/sql",
            JsonContent.Create(new SqlRequest("CREATE MEASUREMENT cpu (host TAG, value FIELD FLOAT)"),
                ServerJsonContext.Default.SqlRequest));
        Assert.True(sql.IsSuccessStatusCode);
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

    /// <summary>合并摄取使用真实逐点回执与共同准入，拒绝错误目标、重复登记和提前推进。</summary>
    [Fact]
    public async Task Mq_Inbox_IngestSharesAdmissionAndPersistsPhysicalReceiptBeforeDecideAck()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        const string topic = "ingest";
        const string group = "workers";
        const string qualified = _dbName + "." + topic;
        var store = _app!.Services.GetRequiredService<SonnetMqStore>();
        store.EnsureConsumerGroup(qualified, group);
        store.PublishMany(qualified, [new(new byte[] { 1 }), new(new byte[] { 2 })]);
        using var admin = CreateClient(_adminToken);
        using var writer = CreateClient(_readWriteToken);
        using var reader = CreateClient(_readOnlyToken);
        var read = new SonnetMqInboxRequest { Action = "read", ConsumerGroup = group };
        Task<HttpResponseMessage> Post(HttpClient client, SonnetMqInboxRequest message)
            => client.PostAsync($"/v1/db/{_dbName}/mq/{topic}/inbox",
                JsonContent.Create(message, ServerJsonContext.Default.SonnetMqInboxRequest), token);
        async Task<SonnetMqInboxResponse> Read()
        {
            using var response = await Post(writer, read);
            response.EnsureSuccessStatusCode();
            return Assert.IsType<SonnetMqInboxResponse>(await response.Content.ReadFromJsonAsync(
                ServerJsonContext.Default.SonnetMqInboxResponse, token));
        }
        using var enabled = await Post(admin, read with { Action = "enable", ReceiptDatabase = _dbName });
        enabled.EnsureSuccessStatusCode();
        Assert.True((await Read()).SupportsIngest);
        var switchFormat = read with { Action = "enable_incremental", ReceiptDatabase = _dbName };
        using var forbidden = await Post(writer, switchFormat);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var incremental = await Post(admin, switchFormat);
        incremental.EnsureSuccessStatusCode();
        Assert.True((await Read()).Incremental);
        var submit = read with
        {
            Action = "ingest",
            ReceiptDatabase = _dbName,
            BatchId = Guid.NewGuid(),
            Sources = [new SonnetMqInboxSource { Offset = 0, Identity = "source-0" }],
            Payload = """{"precision":"ms","points":[{"measurement":"cpu","t":10,"tags":{"host":"a"},"fields":{"value":1.5}}]}"""u8.ToArray()
        };
        using var denied = await Post(reader, submit);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var noTarget = await Post(writer, submit with { ReceiptDatabase = "" });
        Assert.Equal(HttpStatusCode.BadRequest, noTarget.StatusCode);
        using var noPrecision = await Post(writer, submit with { Payload = """{"points":[{"t":10}]}"""u8.ToArray() });
        Assert.Equal(HttpStatusCode.BadRequest, noPrecision.StatusCode);
        using var wrongCount = await Post(writer, submit with { Sources = [submit.Sources[0], submit.Sources[0] with { Offset = 1 }] });
        Assert.Equal(HttpStatusCode.BadRequest, wrongCount.StatusCode);
        Assert.Empty((await Read()).Batches);
        writer.DefaultRequestHeaders.Add("X-SonnetDB-Workload", "backfill");
        using var success = await Post(writer, submit);
        success.EnsureSuccessStatusCode();
        using var receipt = await writer.GetAsync($"/v1/db/{_dbName}/points/receipts/{submit.BatchId:D}", token);
        receipt.EnsureSuccessStatusCode();
        Assert.Equal(await receipt.Content.ReadAsStringAsync(token), await success.Content.ReadAsStringAsync(token));
        var pending = await Read();
        Assert.Equal(0, pending.NextOffset);
        Assert.Equal(new byte[] { 1 }, Assert.Single(pending.Batches).Results);
        using var unsafeSwitch = await Post(admin, switchFormat with { Action = "disable_incremental" });
        Assert.Equal(HttpStatusCode.Conflict, unsafeSwitch.StatusCode);
        using var duplicate = await Post(writer, submit);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        // 同一时钟下普通回执与合并摄取共享每秒一个点的预算，不会登记未获准入的批次。
        using var ordinary = await writer.PostAsync($"/v1/db/{_dbName}/points/receipts/{Guid.NewGuid():D}",
            new ByteArrayContent(submit.Payload), token);
        Assert.Equal(HttpStatusCode.TooManyRequests, ordinary.StatusCode);
        var second = submit with
        {
            BatchId = Guid.NewGuid(),
            Sources = [new SonnetMqInboxSource { Offset = 1, Identity = "source-1" }]
        };
        using var limited = await Post(writer, second);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Single((await Read()).Batches);
        var complete = read with
        {
            Action = "decide_ack",
            Decisions = [new SonnetMqInboxDecision { Offset = 0, Status = "skipped", Fingerprint = "ok" }]
        };
        using var confirmed = await Post(writer, complete);
        confirmed.EnsureSuccessStatusCode();
        Assert.Equal(1, store.GetStats(qualified).ConsumerOffsets[group]);
        Assert.False((await Read()).HasPendingBatches);
        using var disabled = await Post(admin, switchFormat with { Action = "disable_incremental", Offset = 1 });
        disabled.EnsureSuccessStatusCode();
        Assert.False((await Read()).Incremental);
        _clock.Advance(TimeSpan.FromSeconds(1));
        using var retry = await Post(writer, second);
        retry.EnsureSuccessStatusCode();
        Assert.True((await Read()).HasPendingBatches);
    }

    private HttpClient CreateClient(string? token)
    {
        var c = new HttpClient { BaseAddress = new Uri(_baseUrl!) };
        if (token is not null)
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static StringContent Text(string body, string mediaType = "text/plain")
        => new(body, Encoding.UTF8, mediaType);

    private static async Task<BulkIngestResponse> ParseAsync(HttpResponseMessage resp)
    {
        Assert.True(resp.IsSuccessStatusCode, $"{(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
        var s = await resp.Content.ReadAsStreamAsync();
        return (await JsonSerializer.DeserializeAsync(s, ServerJsonContext.Default.BulkIngestResponse))!;
    }

    [Fact]
    public async Task LineProtocolEndpoint_WritesAllPoints()
    {
        using var c = CreateClient(_readWriteToken);
        var body = "cpu,host=a value=1 1\ncpu,host=a value=2 2\ncpu,host=b value=3 3";
        var resp = await c.PostAsync($"/v1/db/{_dbName}/measurements/cpu/lp", Text(body));
        var parsed = await ParseAsync(resp);
        Assert.Equal(3, parsed.WrittenRows);
        Assert.Equal(0, parsed.SkippedRows);
    }

    [Fact]
    public async Task JsonEndpoint_WritesAllPoints()
    {
        using var c = CreateClient(_readWriteToken);
        var body = """
        {"m":"ignored","points":[
          {"t":10,"tags":{"host":"a"},"fields":{"value":1.5}},
          {"t":20,"tags":{"host":"b"},"fields":{"value":2.5}}
        ]}
        """;
        var resp = await c.PostAsync($"/v1/db/{_dbName}/measurements/cpu/json", Text(body, "application/json"));
        var parsed = await ParseAsync(resp);
        Assert.Equal(2, parsed.WrittenRows);
    }

    private const string ReceiptBody = """
        {"points":[{"t":10,"tags":{"host":"a"},"fields":{"value":1.5}}]}
        """;

    private static string ReceiptPath(string batchId, string measurement = "cpu")
        => $"/v1/db/{_dbName}/measurements/{measurement}/json/receipts/{batchId}";

    private static string MultiReceiptPath(string batchId)
        => $"/v1/db/{_dbName}/points/receipts/{batchId}";

    private const string CapacityPath = $"/v1/db/{_dbName}/json/receipts/capacity";
    private const string CleanupPath = $"/v1/db/{_dbName}/json/receipts/cleanup";
    private const string ReviewPath = $"/v1/db/{_dbName}/json/receipts/review";
    private static string ReceiptDigest => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ReceiptBody)));

    private static async Task<string> AcknowledgeAsync(HttpClient client, string id, string? digest,
        HttpStatusCode expected, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ReceiptPath(id) + "/ack");
        if (digest is not null)
            request.Headers.Add("X-SonnetDB-Payload-SHA256", digest);
        using var response = await client.SendAsync(request, token);
        string body = await response.Content.ReadAsStringAsync(token);
        Assert.True(response.StatusCode == expected, $"Expected {expected}, got {response.StatusCode}: {body}");
        return body;
    }

    private static async Task<string> ReceiptRequestAsync(HttpClient client, string path, string? body,
        HttpStatusCode expected, CancellationToken cancellationToken)
    {
        using var content = body is null ? null : Text(body, "application/json");
        using var response = content is null
            ? await client.GetAsync(path, cancellationToken)
            : await client.PostAsync(path, content, cancellationToken);
        string result = await response.Content.ReadAsStringAsync(cancellationToken);
        Assert.True(response.StatusCode == expected, $"Expected {expected}, got {response.StatusCode}: {result}");
        return result;
    }

    // 直接读 KeepAll 物理点，避免时间轴去重掩盖重复提交。
    private void AssertReceiptValues(params double[] expected)
    {
        Assert.True(_app!.Services.GetRequiredService<TsdbRegistry>().TryGet(_dbName, out var db));
        var series = Assert.Single(db!.Catalog.Find("cpu", new Dictionary<string, string> { ["host"] = "a" }));
        var values = db.Query.Execute(new PointQuery(series.Id, "value", TimeRange.All))
            .Take(expected.Length + 1).Select(point => point.Value.AsDouble());
        Assert.Equal(expected, values);
    }

    /// <summary>同毫秒的两个原始摄取键及字段均保留，混合失败按原下标返回。重查和重复提交都不增加物理点。</summary>
    [Fact]
    public async Task MultiReceipts_PreserveMixedValuesOriginalOrderAndIdentity()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        using var writer = CreateClient(_readWriteToken);
        string id = Guid.NewGuid().ToString("D");
        string path = MultiReceiptPath(id);
        const string body = """
            {"precision":"ms","points":[
              {"measurement":"cpu","t":10,"tags":{"host":"a"},"fields":{"value":1.5}},
              {"measurement":"other","t":10,"fields":{"key":"a","n":9223372036854775807,"online":true}},
              {"t":10,"fields":{"value":2.5}},
              {"measurement":"cpu","t":10,"tags":{"host":"a"},"fields":{"value":"bad"}},
              {"measurement":"other","t":10,"fields":{"key":"b","message":"中文\"转义"}},
              {"measurement":"cpu","t":10,"tags":{"host":"a"},"fields":{"value":3.5}}
            ]}
            """;
        string saved = await ReceiptRequestAsync(writer, path, body, HttpStatusCode.OK, token);
        using var result = JsonDocument.Parse(saved);
        var root = result.RootElement;
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        Assert.Equal(id, root.GetProperty("batchId").GetString());
        Assert.Equal(digest, root.GetProperty("payloadSha256").GetString());
        var items = root.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(Enumerable.Range(0, 6), items.Select(item => item.GetProperty("index").GetInt32()));
        Assert.Equal(["confirmed", "confirmed", "failed", "failed", "confirmed", "confirmed"],
            items.Select(item => item.GetProperty("status").GetString()));
        Assert.Equal("invalid_point", items[2].GetProperty("errorCode").GetString());
        Assert.Equal("point_rejected", items[3].GetProperty("errorCode").GetString());
        Assert.Equal(saved, await ReceiptRequestAsync(writer, path, null, HttpStatusCode.OK, token));
        Assert.Equal(saved, await ReceiptRequestAsync(writer, path, body, HttpStatusCode.OK, token));
        await ReceiptRequestAsync(writer, ReceiptPath(id), null, HttpStatusCode.NotFound, token);
        using var ack = new HttpRequestMessage(HttpMethod.Post, path + "/ack");
        ack.Headers.Add("X-SonnetDB-Payload-SHA256", digest);
        using var response = await writer.SendAsync(ack, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertReceiptValues(1.5, 3.5);
        Assert.True(_app!.Services.GetRequiredService<TsdbRegistry>().TryGet(_dbName, out var db));
        var series = Assert.Single(db!.Catalog.Find("other", new Dictionary<string, string>()));
        var points = db.Query.Execute(new PointQuery(series.Id, "key", TimeRange.All, 3)).ToArray();
        Assert.Equal(["a", "b"], points.Select(p => p.Value.AsString()));
        Assert.All(points, p => Assert.Equal(10, p.Timestamp));
        Assert.Equal(long.MaxValue, Assert.Single(db.Query.Execute(new PointQuery(series.Id, "n", TimeRange.All, 2))).Value.AsLong());
        Assert.True(Assert.Single(db.Query.Execute(new PointQuery(series.Id, "online", TimeRange.All, 2))).Value.AsBool());
        Assert.Equal("中文\"转义", Assert.Single(db.Query.Execute(new PointQuery(series.Id, "message", TimeRange.All, 2))).Value.AsString());
    }

    /// <summary>跨路由复用 UUID 标记冲突，即使请求原文相同也不能错误确认。</summary>
    [Fact]
    public async Task MultiReceipts_BindsIdentityToTargetAndRefusesConflict()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        using var writer = CreateClient(_readWriteToken);
        string id = Guid.NewGuid().ToString("D");
        string path = MultiReceiptPath(id);
        const string body = """{"precision":"ms","points":[{"measurement":"cpu","t":10,"tags":{"host":"a"},"fields":{"value":1.5}}]}""";
        await ReceiptRequestAsync(writer, path, body, HttpStatusCode.OK, token);
        await ReceiptRequestAsync(writer, ReceiptPath(id), body, HttpStatusCode.Conflict, token);
        await ReceiptRequestAsync(writer, path, null, HttpStatusCode.Conflict, token);
        await ReceiptRequestAsync(writer, path, body, HttpStatusCode.Conflict, token);
        using var ack = new HttpRequestMessage(HttpMethod.Post, path + "/ack");
        ack.Headers.Add("X-SonnetDB-Payload-SHA256", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body))));
        using var response = await writer.SendAsync(ack, token);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        AssertReceiptValues(1.5);
    }

    /// <summary>多表和单表共用请求体预算，各自限制点数。错误信封不得先写入前缀。</summary>
    [Fact]
    public async Task MultiReceipts_EnforcesEnvelopeAndSeparateLimits()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var writer = CreateClient(_readWriteToken);
        string id = Guid.NewGuid().ToString("D");
        string path = MultiReceiptPath(id);
        const string point = """{"measurement":"cpu","t":10,"tags":{"host":"a"},"fields":{"value":1.5}}""";
        static string Batch(int count)
            => "{\"precision\":\"ms\",\"points\":[" + string.Join(',', Enumerable.Repeat(point, count)) + "]}";
        await ReceiptRequestAsync(writer, path, ReceiptBody, HttpStatusCode.BadRequest, token);
        await ReceiptRequestAsync(writer, path, """{"precision":"ms","points":[]}""", HttpStatusCode.BadRequest, token);
        await ReceiptRequestAsync(writer, path, Batch(1).Replace("\"ms\"", "\"ns\""), HttpStatusCode.BadRequest, token);
        await ReceiptRequestAsync(writer, path, Batch(1).Insert(1, "\"m\":\"cpu\","), HttpStatusCode.BadRequest, token);
        await ReceiptRequestAsync(writer, path, Batch(1).Insert(1, "\"precision\":\"ms\","), HttpStatusCode.BadRequest, token);
        await ReceiptRequestAsync(writer, path, Batch(641), HttpStatusCode.BadRequest, token);
        await ReceiptRequestAsync(writer, path, new string(' ', 1024 * 1024 + 1), HttpStatusCode.RequestEntityTooLarge, token);
        await ReceiptRequestAsync(writer, ReceiptPath(id), Batch(513), HttpStatusCode.BadRequest, token);
        await ReceiptRequestAsync(writer, path, null, HttpStatusCode.NotFound, token);
        using var result = JsonDocument.Parse(await ReceiptRequestAsync(writer, path, Batch(640), HttpStatusCode.OK, token));
        var items = result.RootElement.GetProperty("items");
        Assert.Equal(640, items.GetArrayLength());
        Assert.All(items.EnumerateArray(), item => Assert.Equal("confirmed", item.GetProperty("status").GetString()));
        AssertReceiptValues(Enumerable.Repeat(1.5, 640).ToArray());
    }

    /// <summary>同批次拒绝重复身份字段和超范围数值，后续合法点继续写入。</summary>
    [Fact]
    public async Task MultiReceipts_RejectsAmbiguousPointsWithoutChangingOtherItems()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var writer = CreateClient(_readWriteToken);
        string path = MultiReceiptPath(Guid.NewGuid().ToString("D"));
        const string body = """
            {"precision":"ms","points":[
              {"measurement":"cpu","measurement":"other","t":1,"fields":{"v":1.5}},
              {"m":"cpu","t":1,"fields":{"v":1.5}},
              {"measurement":"cpu","t":1,"t":2,"fields":{"v":1.5}},
              {"measurement":"cpu","t":1,"tags":{"host":"a","host":"b"},"fields":{"v":1.5}},
              {"measurement":"cpu","t":1,"fields":{"v":1.5,"v":2.5}},
              {"measurement":"cpu","t":1,"fields":{"v":9223372036854775808}},
              {"measurement":"cpu","t":1,"fields":{"v":1e309}},
              {"measurement":"cpu","t":10,"tags":{"host":"a"},"fields":{"value":1.5}}
            ]}
            """;
        using var result = JsonDocument.Parse(await ReceiptRequestAsync(writer, path, body, HttpStatusCode.OK, deadline.Token));
        var items = result.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(8, items.Length);
        Assert.All(items[..7], item => Assert.Equal("invalid_point", item.GetProperty("errorCode").GetString()));
        Assert.Equal("confirmed", items[7].GetProperty("status").GetString());
        AssertReceiptValues(1.5);
    }

    /// <summary>多表写入、回读和回执确认都要求目标库写权限。</summary>
    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData(_readOnlyToken, HttpStatusCode.Forbidden)]
    public async Task MultiReceipts_RequiresDatabaseWrite(string? credential, HttpStatusCode expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var client = CreateClient(credential);
        string path = MultiReceiptPath(Guid.NewGuid().ToString("D"));
        await ReceiptRequestAsync(client, path, null, expected, deadline.Token);
        await ReceiptRequestAsync(client, path, ReceiptBody, expected, deadline.Token);
        await ReceiptRequestAsync(client, path + "/ack", "", expected, deadline.Token);
    }

    /// <summary>混合批次按原下标记录结果，原字节重放和按批次查询均保持原回执。</summary>
    [Fact]
    public async Task JsonReceipts_MixedBatchPreservesIndexesDigestAndPhysicalPoints()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var client = CreateClient(_readWriteToken);
        string id = Guid.NewGuid().ToString("D");
        string path = ReceiptPath(id);
        const string body = """
            {"precision":"ms","points":[
              {"t":10,"tags":{"host":"a"},"fields":{"value":1.5}},
              {"t":11,"tags":{"host":"   "},"fields":{"value":2.5}},
              42,
              {"tags":{"host":"a"},"fields":{"value":3.5}},
              {"t":12,"tags":{"host":"a"},"fields":{"value":"bad"}},
              {"t":13,"tags":{"host":"a"},"fields":{"value":4.5}}
            ]}
            """;
        string saved = await ReceiptRequestAsync(client, path, body, HttpStatusCode.OK, deadline.Token);
        using var json = JsonDocument.Parse(saved);
        var root = json.RootElement;
        Assert.Equal(id, root.GetProperty("batchId").GetString());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body))),
            root.GetProperty("payloadSha256").GetString());
        var items = root.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(Enumerable.Range(0, 6), items.Select(item => item.GetProperty("index").GetInt32()));
        Assert.Equal(["confirmed", "failed", "failed", "failed", "failed", "confirmed"],
            items.Select(item => item.GetProperty("status").GetString()));
        Assert.Equal(saved, await ReceiptRequestAsync(client, path, null, HttpStatusCode.OK, deadline.Token));
        Assert.Equal(saved, await ReceiptRequestAsync(client, path, body, HttpStatusCode.OK, deadline.Token));
        AssertReceiptValues(1.5, 4.5);
    }

    /// <summary>两个请求同时提交同一批，返回同一回执并只写入一次。</summary>
    [Fact]
    public async Task JsonReceipts_ConcurrentRetriesShareOneWrite()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var client = CreateClient(_readWriteToken);
        string path = ReceiptPath(Guid.NewGuid().ToString("D"));
        var results = await Task.WhenAll(
            ReceiptRequestAsync(client, path, ReceiptBody, HttpStatusCode.OK, deadline.Token),
            ReceiptRequestAsync(client, path, ReceiptBody, HttpStatusCode.OK, deadline.Token));
        Assert.Equal(results[0], results[1]);
        AssertReceiptValues(1.5);
    }

    /// <summary>同库中批次绑定原 measurement 和原字节，错误目标查询不会暴露回执。</summary>
    [Fact]
    public async Task JsonReceipts_ConflictsDoNotReplaceOriginalReceipt()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var client = CreateClient(_adminToken);
        using var create = await client.PostAsync($"/v1/db/{_dbName}/sql", JsonContent.Create(
            new SqlRequest("CREATE MEASUREMENT other (host TAG, value FIELD FLOAT)"),
            ServerJsonContext.Default.SqlRequest), deadline.Token);
        create.EnsureSuccessStatusCode();
        string id = Guid.NewGuid().ToString("D");
        string path = ReceiptPath(id);
        await ReceiptRequestAsync(client, path, null, HttpStatusCode.NotFound, deadline.Token);
        string saved = await ReceiptRequestAsync(client, path, ReceiptBody, HttpStatusCode.OK, deadline.Token);
        await ReceiptRequestAsync(client, path, ReceiptBody + " ", HttpStatusCode.Conflict, deadline.Token);
        await ReceiptRequestAsync(client, ReceiptPath(id, "other"), ReceiptBody, HttpStatusCode.Conflict, deadline.Token);
        await ReceiptRequestAsync(client, ReceiptPath(id, "other"), null, HttpStatusCode.NotFound, deadline.Token);
        Assert.Equal(saved, await ReceiptRequestAsync(client, path, null, HttpStatusCode.OK, deadline.Token));
        AssertReceiptValues(1.5);
    }

    /// <summary>调用方核对摘要后可确认回执，管理员可读取有界容量快照。</summary>
    [Fact]
    public async Task JsonReceipts_AcknowledgeAndCapacityAreAuditable()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var writer = CreateClient(_readWriteToken);
        using var admin = CreateClient(_adminToken);
        string id = Guid.NewGuid().ToString("D");
        await AcknowledgeAsync(writer, id, ReceiptDigest, HttpStatusCode.NotFound, deadline.Token);
        await ReceiptRequestAsync(writer, ReceiptPath(id), ReceiptBody, HttpStatusCode.OK, deadline.Token);
        await AcknowledgeAsync(writer, id, null, HttpStatusCode.BadRequest, deadline.Token);
        await AcknowledgeAsync(writer, id, new string('g', 64), HttpStatusCode.BadRequest, deadline.Token);
        using var ack = JsonDocument.Parse(await AcknowledgeAsync(writer, id, ReceiptDigest, HttpStatusCode.OK, deadline.Token));
        Assert.Equal(id, ack.RootElement.GetProperty("batchId").GetString());
        Assert.Equal("acknowledged", ack.RootElement.GetProperty("status").GetString());
        using var retry = JsonDocument.Parse(await AcknowledgeAsync(writer, id, ReceiptDigest, HttpStatusCode.OK, deadline.Token));
        Assert.Equal(id, retry.RootElement.GetProperty("batchId").GetString());
        Assert.Equal("already_acknowledged", retry.RootElement.GetProperty("status").GetString());
        using var capacityJson = JsonDocument.Parse(await ReceiptRequestAsync(admin, CapacityPath, null, HttpStatusCode.OK, deadline.Token));
        Assert.Equal(1, capacityJson.RootElement.GetProperty("liveBatches").GetInt32());
        Assert.Equal(0, capacityJson.RootElement.GetProperty("expiredBatches").GetInt32());
        Assert.True(capacityJson.RootElement.GetProperty("complete").GetBoolean());
        Assert.True(capacityJson.RootElement.GetProperty("bytes").GetInt64() > 0);
        AssertReceiptValues(1.5);
    }

    /// <summary>摘要冲突和异字节重放均阻止后续确认，已经确认的冲突批次也不能清理。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JsonReceipts_ConflictProtectsOriginalEvenAfterAcknowledgement(bool acknowledgedFirst)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var writer = CreateClient(_readWriteToken);
        Guid batch = Guid.NewGuid();
        string id = batch.ToString("D");
        string path = ReceiptPath(id);
        string original = await ReceiptRequestAsync(writer, path, ReceiptBody, HttpStatusCode.OK, deadline.Token);
        if (acknowledgedFirst)
        {
            await AcknowledgeAsync(writer, id, ReceiptDigest, HttpStatusCode.OK, deadline.Token);
            await ReceiptRequestAsync(writer, path, ReceiptBody + " ", HttpStatusCode.Conflict, deadline.Token);
        }
        else
        {
            await AcknowledgeAsync(writer, id, new string('0', 64), HttpStatusCode.Conflict, deadline.Token);
        }
        await AcknowledgeAsync(writer, id, ReceiptDigest, HttpStatusCode.Conflict, deadline.Token);
        Assert.True(_app!.Services.GetRequiredService<TsdbRegistry>().TryGet(_dbName, out var db));
        Assert.Equal(ReceiptDecision.NotEligible, db!.ExpireReceipt(batch, TimeSpan.Zero, apply: true, deadline.Token));
        Assert.Equal(original, await ReceiptRequestAsync(writer, path, null, HttpStatusCode.OK, deadline.Token));
        Assert.Equal(original, await ReceiptRequestAsync(writer, path, ReceiptBody, HttpStatusCode.OK, deadline.Token));
        AssertReceiptValues(1.5);
    }

    /// <summary>默认预览和显式清理都遵守保留期，过期身份可查询但禁止重写。</summary>
    [Fact]
    public async Task JsonReceipts_CleanupRespectsRetentionAndExpiredIdsCannotBeReused()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var writer = CreateClient(_readWriteToken);
        using var admin = CreateClient(_adminToken);
        Guid batch = Guid.NewGuid();
        string id = batch.ToString("D");
        string missing = Guid.NewGuid().ToString("D");
        string body = $"[\"{id}\",\"{missing}\"]";
        string path = ReceiptPath(id);
        string original = await ReceiptRequestAsync(writer, path, ReceiptBody, HttpStatusCode.OK, deadline.Token);
        await AcknowledgeAsync(writer, id, ReceiptDigest, HttpStatusCode.OK, deadline.Token);
        await AssertCleanupAsync(CleanupPath, "not_eligible");
        await AssertCleanupAsync(CleanupPath + "?apply=true", "not_eligible");
        Assert.Equal(original, await ReceiptRequestAsync(writer, path, null, HttpStatusCode.OK, deadline.Token));

        _clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromTicks(1));
        await AcknowledgeAsync(writer, id, ReceiptDigest, HttpStatusCode.OK, deadline.Token);
        await AssertCleanupAsync(CleanupPath + "?apply=true", "not_eligible");
        _clock.Advance(TimeSpan.FromTicks(1));
        await AssertCleanupAsync(CleanupPath, "eligible");
        Assert.Equal(original, await ReceiptRequestAsync(writer, path, null, HttpStatusCode.OK, deadline.Token));
        await AssertCleanupAsync(CleanupPath + "?apply=true", "expired");
        await AssertCleanupAsync(CleanupPath + "?apply=true", "expired");
        await AssertCleanupAsync(CleanupPath, "expired");
        await ReceiptRequestAsync(writer, path, null, HttpStatusCode.Gone, deadline.Token);
        await ReceiptRequestAsync(writer, path, ReceiptBody, HttpStatusCode.Gone, deadline.Token);
        await ReceiptRequestAsync(writer, path, ReceiptBody + " ", HttpStatusCode.Conflict, deadline.Token);
        await ReceiptRequestAsync(writer, path, null, HttpStatusCode.Gone, deadline.Token);
        using var snapshot = JsonDocument.Parse(await ReceiptRequestAsync(admin, CapacityPath, null, HttpStatusCode.OK, deadline.Token));
        Assert.Equal(0, snapshot.RootElement.GetProperty("liveBatches").GetInt32());
        Assert.Equal(1, snapshot.RootElement.GetProperty("expiredBatches").GetInt32());
        AssertReceiptValues(1.5);

        async Task AssertCleanupAsync(string url, string status)
        {
            using var response = JsonDocument.Parse(await ReceiptRequestAsync(admin, url, body, HttpStatusCode.OK, deadline.Token));
            var items = response.RootElement.GetProperty("items");
            Assert.Equal(2, items.GetArrayLength());
            Assert.Equal(id, items[0].GetProperty("batchId").GetString());
            Assert.Equal(status, items[0].GetProperty("status").GetString());
            Assert.Equal(missing, items[1].GetProperty("batchId").GetString());
            Assert.Equal("missing", items[1].GetProperty("status").GetString());
        }
    }

    /// <summary>确认要求写权限，容量和清理要求数据库管理员权限。</summary>
    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData(_readOnlyToken, HttpStatusCode.Forbidden)]
    [InlineData(_readWriteToken, HttpStatusCode.Forbidden)]
    public async Task JsonReceipts_MaintenanceRequiresAdmin(string? token, HttpStatusCode expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var client = CreateClient(token);
        string id = Guid.NewGuid().ToString("D");
        if (token != _readWriteToken)
            await AcknowledgeAsync(client, id, ReceiptDigest, expected, deadline.Token);
        await ReceiptRequestAsync(client, CapacityPath, null, expected, deadline.Token);
        await ReceiptRequestAsync(client, ReviewPath, $"[\"{id}\"]", expected, deadline.Token);
        await ReceiptRequestAsync(client, CleanupPath, $"[\"{id}\"]", expected, deadline.Token);
        await ReceiptRequestAsync(client, CleanupPath + "?apply=true", $"[\"{id}\"]", expected, deadline.Token);
    }

    /// <summary>管理员可按来源批次检查未知和冲突下标，不能通过查看改变确认状态。</summary>
    [Fact]
    public async Task JsonReceipts_ReviewReportsUnknownIndexesAndNeverAcknowledges()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var admin = CreateClient(_adminToken);
        var token = deadline.Token;
        string id = Guid.NewGuid().ToString("D");
        string other = Guid.NewGuid().ToString("D");
        Guid pending = Guid.NewGuid();
        string ids = $"[\"{id}\",\"{pending:D}\",\"{other}\"]";
        await ReceiptRequestAsync(admin, ReceiptPath(id), ReceiptBody, HttpStatusCode.OK, token);
        Assert.True(_app!.Services.GetRequiredService<TsdbRegistry>().TryGet(_dbName, out var db));
        // 一次性数据库中构造写意图已落盘、最终回执未发布的 SDBR1 文件。
        static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        string prefix = $"SDBR1\n{pending:N}\n{Digest("cpu")}\n{ReceiptDigest}\nUIU\n";
        string dir = Path.Combine(db!.RootDirectory, "measurement-receipts", pending.ToString("N")[..2]);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"{pending:N}.receipt");
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await file.WriteAsync(Encoding.ASCII.GetBytes(prefix + Digest(prefix)), token);
        using var report = JsonDocument.Parse(await ReceiptRequestAsync(admin, ReviewPath, ids, HttpStatusCode.OK, token));
        var items = report.RootElement.GetProperty("items");
        Assert.Equal("unacknowledged", items[0].GetProperty("status").GetString());
        Assert.Equal("unknown", items[1].GetProperty("status").GetString());
        Assert.Equal([0, 2], items[1].GetProperty("unknownIndexes").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal("missing", items[2].GetProperty("status").GetString());
        await ReceiptRequestAsync(admin, ReviewPath + "?apply=true", ids, HttpStatusCode.BadRequest, token);
        await AcknowledgeAsync(admin, pending.ToString("D"), ReceiptDigest, HttpStatusCode.Conflict, token);
        await ReceiptRequestAsync(admin, ReceiptPath(id), ReceiptBody + " ", HttpStatusCode.Conflict, token);
        using var again = JsonDocument.Parse(await ReceiptRequestAsync(admin, ReviewPath, ids, HttpStatusCode.OK, token));
        Assert.True(again.RootElement.GetProperty("items")[0].GetProperty("conflict").GetBoolean());
        Assert.Equal(prefix + Digest(prefix), await File.ReadAllTextAsync(path, token));
        AssertReceiptValues(1.5);
    }

    /// <summary>补算按新点数限速，重放不收费，实时和 GET 可用，超限不会占用批次 ID。</summary>
    [Fact]
    public async Task JsonReceipts_NewBackfillRateDoesNotBlockReplayOrRealtime()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var admin = CreateClient(_adminToken);
        using var backfill = CreateClient(_readWriteToken);
        backfill.DefaultRequestHeaders.Add("X-SonnetDB-Workload", "backfill");
        var token = deadline.Token;
        string first = ReceiptPath(Guid.NewGuid().ToString("D"));
        string second = ReceiptPath(Guid.NewGuid().ToString("D"));
        string saved = await ReceiptRequestAsync(backfill, first, ReceiptBody, HttpStatusCode.OK, token);
        Assert.Equal(saved, await ReceiptRequestAsync(backfill, first, ReceiptBody, HttpStatusCode.OK, token));
        await ReceiptRequestAsync(backfill, second, """{"points":[{},{}]}""", HttpStatusCode.RequestEntityTooLarge, token);
        await ReceiptRequestAsync(backfill, second, ReceiptBody, HttpStatusCode.TooManyRequests, token);
        await ReceiptRequestAsync(admin, second, null, HttpStatusCode.NotFound, token);
        await ReceiptRequestAsync(admin, ReceiptPath(Guid.NewGuid().ToString("D")), ReceiptBody, HttpStatusCode.OK, token);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await ReceiptRequestAsync(backfill, second, ReceiptBody, HttpStatusCode.OK, token);
        using var capacity = JsonDocument.Parse(await ReceiptRequestAsync(admin, CapacityPath, null, HttpStatusCode.OK, token));
        Assert.Equal(2, capacity.RootElement.GetProperty("backfillRateRejected").GetInt32());
        AssertReceiptValues(1.5, 1.5, 1.5);
    }

    /// <summary>清理要求非空、无重复的 D 格式 UUID 数组，最多 128 项、8192 字节。</summary>
    [Fact]
    public async Task JsonReceipts_CleanupRejectsMalformedDuplicateAndOversizedInputs()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var admin = CreateClient(_adminToken);
        Guid id = Guid.NewGuid();
        string[] invalid = ["", "{}", "[]", "[null]", "[", $"[\"{Guid.Empty:D}\"]", $"[\"{id:N}\"]",
            $"[\"{id:D}\",\"{id:D}\"]"];
        foreach (string body in invalid)
            await ReceiptRequestAsync(admin, CleanupPath, body, HttpStatusCode.BadRequest, deadline.Token);

        string atLimit = "[" + string.Join(',', Enumerable.Range(1, 128).Select(i => $"\"00000000-0000-0000-0000-{i:D12}\"")) + "]";
        string overLimit = atLimit[..^1] + $",\"{id:D}\"]";
        await ReceiptRequestAsync(admin, CleanupPath, overLimit, HttpStatusCode.BadRequest, deadline.Token);
        await ReceiptRequestAsync(admin, CleanupPath, atLimit.PadRight(8193), HttpStatusCode.RequestEntityTooLarge, deadline.Token);
        using var response = JsonDocument.Parse(await ReceiptRequestAsync(admin, CleanupPath, atLimit.PadRight(8192), HttpStatusCode.OK, deadline.Token));
        var items = response.RootElement.GetProperty("items");
        Assert.Equal(128, items.GetArrayLength());
        Assert.All(items.EnumerateArray(), item => Assert.Equal("missing", item.GetProperty("status").GetString()));
    }

    /// <summary>并发写入竞争最后一个活动名额时只允许一个新批次，满额后仍可读取并重放原批次。</summary>
    [Fact]
    public async Task JsonReceipts_CapacityRejectsNewBatchWithoutBlockingExistingReplay()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var writer = CreateClient(_readWriteToken);
        using var admin = CreateClient(_adminToken);
        string path = ReceiptPath(Guid.NewGuid().ToString("D"));
        string first = await ReceiptRequestAsync(writer, path, ReceiptBody, HttpStatusCode.OK, deadline.Token);
        for (int i = 1; i < 9; i++)
        {
            deadline.Token.ThrowIfCancellationRequested();
            await ReceiptRequestAsync(writer, ReceiptPath(Guid.NewGuid().ToString("D")), ReceiptBody, HttpStatusCode.OK, deadline.Token);
        }
        var competing = await Task.WhenAll(CompeteAsync(), CompeteAsync());
        var accepted = Assert.Single(competing, r => r.Status == HttpStatusCode.OK);
        var rejected = Assert.Single(competing, r => r.Status == HttpStatusCode.InsufficientStorage);
        Assert.Contains("receipt_capacity_exceeded", rejected.Body);
        await ReceiptRequestAsync(writer, rejected.Path, null, HttpStatusCode.NotFound, deadline.Token);
        Assert.Equal(accepted.Body, await ReceiptRequestAsync(writer, accepted.Path, null, HttpStatusCode.OK, deadline.Token));
        Assert.Equal(first, await ReceiptRequestAsync(writer, path, ReceiptBody, HttpStatusCode.OK, deadline.Token));
        Assert.Equal(first, await ReceiptRequestAsync(writer, path, null, HttpStatusCode.OK, deadline.Token));
        using var snapshot = JsonDocument.Parse(await ReceiptRequestAsync(admin, CapacityPath, null, HttpStatusCode.OK, deadline.Token));
        Assert.Equal(10, snapshot.RootElement.GetProperty("liveBatches").GetInt32());
        AssertReceiptValues(Enumerable.Repeat(1.5, 10).ToArray());

        async Task<(string Path, HttpStatusCode Status, string Body)> CompeteAsync()
        {
            string candidate = ReceiptPath(Guid.NewGuid().ToString("D"));
            using var content = Text(ReceiptBody, "application/json");
            using var response = await writer.PostAsync(candidate, content, deadline.Token);
            return (candidate, response.StatusCode, await response.Content.ReadAsStringAsync(deadline.Token));
        }
    }

    /// <summary>补算字节预算拒绝不会占用实时许可，快照保留各自拒绝数并显示已释放预留。</summary>
    [Fact]
    public async Task JsonReceipts_BackfillByteLimitDoesNotConsumeRealtimeCapacity()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var writer = CreateClient(_readWriteToken);
        using var backfill = CreateClient(_readWriteToken);
        using var admin = CreateClient(_adminToken);
        backfill.DefaultRequestHeaders.Add("X-SonnetDB-Workload", "backfill");
        string path = ReceiptPath(Guid.NewGuid().ToString("D"));
        string body = ReceiptBody.PadRight(129);
        await ReceiptRequestAsync(backfill, path, body, HttpStatusCode.TooManyRequests, deadline.Token);
        await ReceiptRequestAsync(writer, path, null, HttpStatusCode.NotFound, deadline.Token);
        await ReceiptRequestAsync(writer, path, body, HttpStatusCode.OK, deadline.Token);
        await ReceiptRequestAsync(backfill, ReceiptPath(Guid.NewGuid().ToString("D")), ReceiptBody.PadRight(128), HttpStatusCode.OK, deadline.Token);
        using var snapshot = JsonDocument.Parse(await ReceiptRequestAsync(admin, CapacityPath, null, HttpStatusCode.OK, deadline.Token));
        AssertLane(snapshot.RootElement.GetProperty("realtime"), 2, 2 * 1024 * 1024, 0);
        AssertLane(snapshot.RootElement.GetProperty("backfill"), 1, 128, 1);
        AssertReceiptValues(1.5, 1.5);

        static void AssertLane(JsonElement lane, int requests, long bytes, long rejected)
        {
            Assert.Equal(requests, lane.GetProperty("requestLimit").GetInt32());
            Assert.Equal(bytes, lane.GetProperty("byteLimit").GetInt64());
            Assert.Equal(rejected, lane.GetProperty("rejected").GetInt64());
            Assert.Equal(0, lane.GetProperty("activeRequests").GetInt32());
            Assert.Equal(0L, lane.GetProperty("activeBytes").GetInt64());
        }
    }

    /// <summary>无令牌和只读令牌都不能写入或读取回执。</summary>
    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData(_readOnlyToken, HttpStatusCode.Forbidden)]
    public async Task JsonReceipts_BothMethodsRequireWrite(string? token, HttpStatusCode expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var client = CreateClient(token);
        using var writer = CreateClient(_readWriteToken);
        string path = ReceiptPath(Guid.NewGuid().ToString("D"));
        await ReceiptRequestAsync(client, path, ReceiptBody, expected, deadline.Token);
        await ReceiptRequestAsync(writer, path, null, HttpStatusCode.NotFound, deadline.Token);
        await ReceiptRequestAsync(writer, path, ReceiptBody, HttpStatusCode.OK, deadline.Token);
        await ReceiptRequestAsync(client, path, null, expected, deadline.Token);
    }

    /// <summary>整体错误不占用批次，合法的 512 项在同一 ID 下仍可提交。</summary>
    [Fact]
    public async Task JsonReceipts_RejectsInvalidEnvelopeBeforeReservingBatch()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var client = CreateClient(_readWriteToken);
        string path = ReceiptPath(Guid.NewGuid().ToString("D"));
        await ReceiptRequestAsync(client, path, "{", HttpStatusCode.BadRequest, deadline.Token);
        await ReceiptRequestAsync(client, path, "{}", HttpStatusCode.BadRequest, deadline.Token);
        await ReceiptRequestAsync(client, path, """{"points":[]}""", HttpStatusCode.BadRequest, deadline.Token);
        await ReceiptRequestAsync(client, path, ReceiptBody.Insert(1, "\"precision\":\"s\","), HttpStatusCode.BadRequest, deadline.Token);
        await ReceiptRequestAsync(client, path + "?precision=s", ReceiptBody, HttpStatusCode.BadRequest, deadline.Token);
        string atLimit = ReceiptBody.Insert(ReceiptBody.Length - 2, string.Concat(Enumerable.Repeat(",null", 511)));
        string overLimit = atLimit.Insert(atLimit.Length - 2, ",null");
        await ReceiptRequestAsync(client, path, overLimit, HttpStatusCode.BadRequest, deadline.Token);
        await ReceiptRequestAsync(client, path, null, HttpStatusCode.NotFound, deadline.Token);
        using var result = JsonDocument.Parse(await ReceiptRequestAsync(client, path, atLimit, HttpStatusCode.OK, deadline.Token));
        var items = result.RootElement.GetProperty("items");
        Assert.Equal(512, items.GetArrayLength());
        Assert.Equal("confirmed", items[0].GetProperty("status").GetString());
        Assert.Equal("failed", items[511].GetProperty("status").GetString());
        AssertReceiptValues(1.5);
    }

    /// <summary>请求体限制包含恰好一 MiB，超一字节不写入也不保留回执。</summary>
    [Fact]
    public async Task JsonReceipts_ByteLimitIsInclusive()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var client = CreateClient(_readWriteToken);
        string path = ReceiptPath(Guid.NewGuid().ToString("D"));
        string body = ReceiptBody.PadRight(1024 * 1024);
        await ReceiptRequestAsync(client, path, body + " ", HttpStatusCode.RequestEntityTooLarge, deadline.Token);
        await ReceiptRequestAsync(client, path, null, HttpStatusCode.NotFound, deadline.Token);
        await ReceiptRequestAsync(client, path, body, HttpStatusCode.OK, deadline.Token);
        AssertReceiptValues(1.5);
    }

    [Fact]
    public async Task BulkValuesEndpoint_WritesAllPoints()
    {
        using var c = CreateClient(_readWriteToken);
        var body = "INSERT INTO cpu(host, value, time) VALUES "
            + "('a', 1.0, 100),('b', 2.0, 200),('c', 3.0, 300)";
        var resp = await c.PostAsync($"/v1/db/{_dbName}/measurements/cpu/bulk", Text(body));
        var parsed = await ParseAsync(resp);
        Assert.Equal(3, parsed.WrittenRows);
    }

    [Fact]
    public async Task LineProtocolEndpoint_OnErrorSkip_SkipsBadLines()
    {
        using var c = CreateClient(_readWriteToken);
        var body = "cpu,host=a value=1 1\nbad-line-without-fields\ncpu,host=a value=3 3";
        var resp = await c.PostAsync($"/v1/db/{_dbName}/measurements/cpu/lp?onerror=skip", Text(body));
        var parsed = await ParseAsync(resp);
        Assert.Equal(2, parsed.WrittenRows);
        Assert.Equal(1, parsed.SkippedRows);
    }

    [Fact]
    public async Task LineProtocolEndpoint_FailFastOnBadLine_Returns400()
    {
        using var c = CreateClient(_readWriteToken);
        var body = "cpu,host=a value=1 1\nnotvalid";
        var resp = await c.PostAsync($"/v1/db/{_dbName}/measurements/cpu/lp", Text(body));
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task JsonEndpoint_OnErrorSkip_SkipsWhitespaceTagAndContinues()
    {
        using var c = CreateClient(_readWriteToken);
        const string body = "{\"m\":\"cpu\",\"points\":["
            + "{\"t\":1,\"tags\":{\"host\":\"   \"},\"fields\":{\"value\":1}},"
            + "{\"t\":2,\"tags\":{\"host\":\"json-ok\"},\"fields\":{\"value\":2}}]}";

        var resp = await c.PostAsync($"/v1/db/{_dbName}/measurements/cpu/json?onerror=skip",
            Text(body, "application/json"));

        string responseBody = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, $"{(int)resp.StatusCode} {responseBody}");
        var parsed = await ParseAsync(resp);
        Assert.Equal(1, parsed.WrittenRows);
        Assert.Equal(1, parsed.SkippedRows);
    }

    [Fact]
    public async Task JsonEndpoint_FailFastOnWhitespaceTag_Returns400()
    {
        using var c = CreateClient(_readWriteToken);
        const string body = "{\"m\":\"cpu\",\"points\":["
            + "{\"t\":1,\"tags\":{\"host\":\"\"},\"fields\":{\"value\":1}}]}";

        using var resp = await c.PostAsync($"/v1/db/{_dbName}/measurements/cpu/json",
            Text(body, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("bulk_ingest_error", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task LineProtocolEndpoint_FlushTrue_Succeeds()
    {
        using var c = CreateClient(_readWriteToken);
        var resp = await c.PostAsync($"/v1/db/{_dbName}/measurements/cpu/lp?flush=true",
            Text("cpu,host=a value=1 1\ncpu,host=a value=2 2"));
        var parsed = await ParseAsync(resp);
        Assert.Equal(2, parsed.WrittenRows);
    }

    [Fact]
    public async Task LineProtocolEndpoint_FlushAsync_Succeeds()
    {
        using var c = CreateClient(_readWriteToken);
        var resp = await c.PostAsync($"/v1/db/{_dbName}/measurements/cpu/lp?flush=async",
            Text("cpu,host=a value=10 100\ncpu,host=a value=20 200"));
        var parsed = await ParseAsync(resp);
        // PR #48：?flush=async 仅向后台 Flush 线程发信号，立即返回；写入计数与 sync/none 一致。
        Assert.Equal(2, parsed.WrittenRows);
    }

    [Fact]
    public async Task LineProtocolEndpoint_FlushFalse_Succeeds()
    {
        using var c = CreateClient(_readWriteToken);
        var resp = await c.PostAsync($"/v1/db/{_dbName}/measurements/cpu/lp?flush=false",
            Text("cpu,host=a value=11 110\ncpu,host=a value=22 220"));
        var parsed = await ParseAsync(resp);
        // PR #48：?flush=false（默认）仅入 MemTable + WAL，不触发 Flush。
        Assert.Equal(2, parsed.WrittenRows);
    }

    [Fact]
    public async Task BulkEndpoint_RequiresWriteRole()
    {
        using var c = CreateClient(_readOnlyToken);
        var resp = await c.PostAsync($"/v1/db/{_dbName}/measurements/cpu/lp",
            Text("cpu,host=a value=1 1"));
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact]
    public async Task BulkEndpoint_UnknownDatabase_Returns404()
    {
        using var c = CreateClient(_adminToken);
        var resp = await c.PostAsync($"/v1/db/nope/measurements/cpu/lp",
            Text("cpu,host=a value=1 1"));
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task BulkEndpoint_RequiresAuth()
    {
        using var c = CreateClient(token: null);
        var resp = await c.PostAsync($"/v1/db/{_dbName}/measurements/cpu/lp",
            Text("cpu,host=a value=1 1"));
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task BulkEndpoint_FollowedBySelect_ReturnsWrittenRows()
    {
        using var c = CreateClient(_adminToken);
        var resp = await c.PostAsync($"/v1/db/{_dbName}/measurements/cpu/lp",
            Text("cpu,host=verify value=10 1000\ncpu,host=verify value=20 2000"));
        await ParseAsync(resp);

        // 通过普通 SQL 端点回查
        var sel = await c.PostAsync($"/v1/db/{_dbName}/sql",
            JsonContent.Create(
                new SqlRequest("SELECT value FROM cpu WHERE host='verify' AND time >= 1000 AND time <= 2000"),
                ServerJsonContext.Default.SqlRequest));
        Assert.True(sel.IsSuccessStatusCode);
        var text = await sel.Content.ReadAsStringAsync();
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // meta + 2 行 + end
        Assert.Equal(4, lines.Length);
    }
}
