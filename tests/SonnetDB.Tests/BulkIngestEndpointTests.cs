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
using SonnetDB.Hosting;
using SonnetDB.Json;
using SonnetDB.Query;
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

    public async Task InitializeAsync()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), "sndb-bulk-server-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);
        var options = new ServerOptions
        {
            DataRoot = _dataRoot,
            AutoLoadExistingDatabases = true,
            AllowAnonymousProbes = true,
            Tokens = new Dictionary<string, string>
            {
                [_adminToken] = ServerRoles.Admin,
                [_readWriteToken] = ServerRoles.ReadWrite,
                [_readOnlyToken] = ServerRoles.ReadOnly,
            },
        };
        _app = TestServerHost.Build(options);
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
        string body = ReceiptBody;
        await ReceiptRequestAsync(writer, ReceiptPath(id), body, HttpStatusCode.OK, deadline.Token);
        string digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        using var ack = new HttpRequestMessage(HttpMethod.Post, ReceiptPath(id) + "/ack");
        ack.Headers.Add("X-SonnetDB-Payload-SHA256", digest);
        using var ackResponse = await writer.SendAsync(ack, deadline.Token);
        Assert.Equal(HttpStatusCode.OK, ackResponse.StatusCode);
        using var capacity = await admin.GetAsync($"/v1/db/{_dbName}/json/receipts/capacity", deadline.Token);
        Assert.Equal(HttpStatusCode.OK, capacity.StatusCode);
        using var capacityJson = JsonDocument.Parse(await capacity.Content.ReadAsStringAsync(deadline.Token));
        Assert.True(capacityJson.RootElement.GetProperty("liveBatches").GetInt32() >= 1);
        Assert.True(capacityJson.RootElement.GetProperty("complete").GetBoolean());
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
