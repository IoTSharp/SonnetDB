using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB.Auth;
using SonnetDB.Configuration;
using SonnetDB.Endpoints;
using SonnetDB.Engine;
using SonnetDB.Hosting;
using SonnetDB.Model;
using Xunit;

namespace SonnetDB.Tests;

/// <summary>本机 Kestrel 验证最新值协议、数据库授权和资源预算。</summary>
public sealed class LatestPointsEndpointTests : IAsyncLifetime
{
    private const string Path = "/v1/db/metrics/measurements/cpu/latest";
    private const string Request = """{"tags":{},"fields":["x"],"from":0,"to":9223372036854775807}""";
    private const string ReadToken = "latest-read-only";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sndb-latest-http-");
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(30));
    private readonly HttpClient _client = new();
    private WebApplication _app = null!;
    private Tsdb _db = null!;

    /// <summary>启动独占临时库和仅允许一个查询的 HTTP 宿主。</summary>
    public async Task InitializeAsync()
    {
        var options = new ServerOptions
        {
            DataRoot = _root.FullName,
            Tokens = new() { [ReadToken] = ServerRoles.ReadOnly },
        };
        options.SqlHttpAdmission.PermitLimit = 1;
        options.SqlHttpAdmission.QueueLimit = 0;
        _app = TestServerHost.Build(options);
        await _app.StartAsync(_deadline.Token);
        _client.BaseAddress = new Uri(_app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First());
        Assert.True(_app.Services.GetRequiredService<TsdbRegistry>().TryCreate("metrics", out _db));
    }

    /// <summary>关闭本测试的宿主后回收其独占临时目录。</summary>
    public async Task DisposeAsync()
    {
        _client.Dispose();
        _deadline.Dispose();
        if (_app is not null)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await _app.StopAsync(stop.Token); }
            finally { await _app.DisposeAsync(); }
        }
        Assert.StartsWith("sndb-latest-http-", _root.Name, StringComparison.Ordinal);
        Assert.Equal(System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath())), _root.Parent!.FullName);
        _root.Delete(recursive: true);
    }

    private async Task<JsonElement> PostAsync(string body, HttpStatusCode expected = HttpStatusCode.OK,
        string? token = ReadToken, string path = Path, bool chunked = false)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (token is not null)
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (chunked)
            message.Headers.TransferEncodingChunked = true;
        using var response = await _client.SendAsync(message, _deadline.Token);
        string json = await response.Content.ReadAsStringAsync(_deadline.Token);
        Assert.True(response.StatusCode == expected, $"Expected {expected}, received {response.StatusCode}: {json[..Math.Min(json.Length, 300)]}");
        if (expected == HttpStatusCode.Unauthorized)
            return default;
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var payload = JsonDocument.Parse(json);
        return payload.RootElement.Clone();
    }

    /// <summary>校验匿名、数据库级授权、撤销和按库查询准入。过载解除后可安全重试。</summary>
    [Fact]
    public async Task RequiresDatabaseReadAndSharesSqlAdmissionBeforeReadingBody()
    {
        await PostAsync(Request, HttpStatusCode.Unauthorized, token: null);
        var users = _app.Services.GetRequiredService<UserStore>();
        users.CreateUser("latest-reader", "local-test-password", false);
        string token = users.IssueToken("latest-reader").Token;
        var grants = _app.Services.GetRequiredService<GrantsStore>();
        grants.Grant("latest-reader", "other", DatabasePermission.Read);
        await PostAsync("invalid", HttpStatusCode.Forbidden, token);
        grants.Grant("latest-reader", "metrics", DatabasePermission.Read);
        var admission = _app.Services.GetRequiredService<SqlHttpRequestAdmission>();
        using (var active = await admission.AcquireAsync("metrics", _deadline.Token))
        {
            Assert.True(active.IsAcquired);
            var rejected = await PostAsync("invalid", HttpStatusCode.ServiceUnavailable, token);
            Assert.Equal("sql_overloaded", rejected.GetProperty("error").GetString());
        }
        Assert.Equal(0, (await PostAsync(Request, token: token)).GetProperty("items").GetArrayLength());
        Assert.True(grants.Revoke("latest-reader", "metrics"));
        await PostAsync(Request, HttpStatusCode.Forbidden, token);
        Assert.Equal(0, _db.Catalog.Count);
    }

    /// <summary>同序列稀疏字段独立取时间，精确标签与字段名，重复字段和可见点并列规则与 Core 一致。</summary>
    [Fact]
    public async Task FullTagsReadOnlyOneSeriesAndHonorIndependentTimestampsTiesAndDeletes()
    {
        void Write(string tenant, long t, string field, long number)
        {
            _db.Write(Point.Create("cpu", t, new Dictionary<string, string> { ["device"] = "d", ["tenant"] = tenant },
                new Dictionary<string, FieldValue> { [field] = FieldValue.FromLong(number) }));
        }

        Write("A", 10, "x", 1);
        Write("A", 20, "y", 2);
        Write("B", 25, "x", 99);
        _db.FlushNow();
        Write("A", 30, "x", 3);
        Write("A", 20, "y", 4);
        Write("A", 20, "y", 5);
        const string body = """{"tags":{"tenant":"A","device":"d"},"fields":["y","x","X","x","missing"],"from":10,"to":30}""";
        var items = (await PostAsync(body)).GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal("y", items[0].GetProperty("field").GetString());
        Assert.Equal("Int64", items[0].GetProperty("type").GetString());
        Assert.Equal(20L, items[0].GetProperty("t").GetInt64());
        Assert.Equal(5L, items[0].GetProperty("value").GetInt64());
        Assert.Equal("x", items[1].GetProperty("field").GetString());
        Assert.Equal(30L, items[1].GetProperty("t").GetInt64());
        Assert.Equal(3L, items[1].GetProperty("value").GetInt64());

        var series = _db.Catalog.TryGet(new SeriesKey("cpu", new Dictionary<string, string> { ["tenant"] = "A", ["device"] = "d" }));
        Assert.NotNull(series);
        _db.Delete(series.Id, "x", 30, 30);
        var retry = (await PostAsync(body)).GetProperty("items");
        Assert.Equal(10L, retry[1].GetProperty("t").GetInt64());
        Assert.Equal(1L, retry[1].GetProperty("value").GetInt64());
        var partial = await PostAsync("""{"tags":{"device":"d"},"fields":["x"],"from":10,"to":30}""");
        Assert.Equal(0, partial.GetProperty("items").GetArrayLength());
        Assert.Equal(0, (await PostAsync(body, path: "/v1/db/metrics/measurements/CPU/latest")).GetProperty("items").GetArrayLength());
        Assert.Equal(2, _db.Catalog.Count);
    }

    /// <summary>无标签序列的单毫秒时间窗覆盖六种字段值，不通过双精度数中转 Int64。</summary>
    [Fact]
    public async Task PreservesTypesAndExactIntegerValueAtZero()
    {
        _db.Write(Point.Create("cpu", 0, fields: new Dictionary<string, FieldValue>
        {
            ["x"] = FieldValue.FromLong(long.MinValue),
            ["y"] = FieldValue.FromDouble(1.5),
            ["b"] = FieldValue.FromBool(false),
            ["s"] = FieldValue.FromString("零\0新疆"),
            ["v"] = FieldValue.FromVector(new[] { 1f, -2f }),
            ["g"] = FieldValue.FromGeoPoint(43.8, 87.6),
        }));
        var result = await PostAsync("""{"tags":{},"fields":["x","y","b","s","v","g"],"from":0,"to":0}""");
        var items = result.GetProperty("items");
        Assert.Equal(6, items.GetArrayLength());
        Assert.Equal(long.MinValue, items[0].GetProperty("value").GetInt64());
        Assert.Equal(1.5, items[1].GetProperty("value").GetDouble());
        Assert.False(items[2].GetProperty("value").GetBoolean());
        Assert.Equal("零\0新疆", items[3].GetProperty("value").GetString());
        Assert.Equal(-2f, items[4].GetProperty("value")[1].GetSingle());
        Assert.Equal(43.8, items[5].GetProperty("value").GetProperty("lat").GetDouble());
        Assert.Equal(87.6, items[5].GetProperty("value").GetProperty("lon").GetDouble());
    }

    /// <summary>约束原始字段条数、标签数和编码字节，分块请求同样检查上限。</summary>
    [Fact]
    public async Task RejectsMalformedOrAmbiguousInputAndChecksLimitsBeforeDeduplication()
    {
        await PostAsync("", HttpStatusCode.BadRequest);
        await PostAsync("{}", HttpStatusCode.BadRequest);
        await PostAsync(Request, HttpStatusCode.BadRequest, path: Path + "?from=0");
        await PostAsync("""{"tags":{},"fields":[],"from":0,"to":0}""", HttpStatusCode.BadRequest);
        await PostAsync("""{"tags":{},"fields":[null],"from":0,"to":0}""", HttpStatusCode.BadRequest);
        await PostAsync("""{"tags":{},"fields":[" "],"from":0,"to":0}""", HttpStatusCode.BadRequest);
        await PostAsync("""{"tags":{},"fields":["x"],"from":1,"to":0}""", HttpStatusCode.BadRequest);
        await PostAsync("""{"tags":{},"fields":["x"],"from":-1,"to":1}""", HttpStatusCode.BadRequest);
        await PostAsync("""{"tags":{},"fields":["x"],"from":0,"to":1,"to":2}""", HttpStatusCode.BadRequest);
        await PostAsync("""{"tags":{"x":"1","x":"2"},"fields":["x"],"from":0,"to":1}""", HttpStatusCode.BadRequest);
        await PostAsync("""{"tags":{"x":"1,y=2"},"fields":["x"],"from":0,"to":1}""", HttpStatusCode.BadRequest);
        await PostAsync("""{"tags":{},"fields":["x"],"from":0,"to":1,"seriesId":2}""", HttpStatusCode.BadRequest);
        static string WithFields(int count) => Request.Replace("[\"x\"]", "[" + string.Join(',', Enumerable.Repeat("\"x\"", count)) + "]", StringComparison.Ordinal);
        static string WithTags(int count) => Request.Replace("{}", "{" + string.Join(',', Enumerable.Range(0, count).Select(i => $"\"t{i}\":\"v\"")) + "}", StringComparison.Ordinal);
        await PostAsync(WithFields(32));
        await PostAsync(WithFields(33), HttpStatusCode.BadRequest);
        await PostAsync(WithTags(32));
        await PostAsync(WithTags(33), HttpStatusCode.BadRequest);
        await PostAsync(Request.PadRight(65_536), chunked: true);
        await PostAsync(Request.PadRight(65_537), HttpStatusCode.RequestEntityTooLarge);
        await PostAsync(Request.PadRight(65_537), HttpStatusCode.RequestEntityTooLarge, chunked: true);
    }

    /// <summary>取消不读请求体，超大转义结果不发布前缀，缩减字段可恢复。</summary>
    [Fact]
    public async Task CancellationAndResponseLimitNeverPublishPartialItems()
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(Request));
        using var output = new MemoryStream();
        var context = new DefaultHttpContext { RequestAborted = new CancellationToken(canceled: true) };
        context.Request.Body = input;
        context.Response.Body = output;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LatestPointsEndpointHandler.HandleAsync(context, _db, "cpu"));
        Assert.Equal(0, input.Position);
        Assert.Equal(0, output.Length);

        _db.Write(Point.Create("cpu", 0, fields: new Dictionary<string, FieldValue>
        {
            ["x"] = FieldValue.FromLong(123),
            ["large"] = FieldValue.FromString(new string('\u0001', 400_000)),
        }));
        var rejected = await PostAsync("""{"tags":{},"fields":["x","large"],"from":0,"to":0}""", HttpStatusCode.UnprocessableEntity);
        Assert.Equal("latest_result_too_large", rejected.GetProperty("error").GetString());
        Assert.False(rejected.TryGetProperty("items", out _));
        Assert.Equal(123, (await PostAsync(Request)).GetProperty("items")[0].GetProperty("value").GetInt32());
    }
}
