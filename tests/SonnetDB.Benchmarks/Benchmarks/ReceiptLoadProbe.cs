using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SonnetDB.Auth;
using SonnetDB.Configuration;
using SonnetDB.Endpoints;
using SonnetDB.Engine;
using SonnetDB.Hosting;
using SonnetDB.Json;
using SonnetDB.Query;
using SonnetDB.Sql.Execution;

namespace SonnetDB.Benchmarks.Benchmarks;

/// <summary>仅本机同进程 Kestrel。用同一库和 measurement 比较实时单独写入与同时补算。</summary>
internal static class ReceiptLoadProbe
{
    private const string Prefix = "sndb-receipt-load-";
    private const int TimeoutSeconds = 60;
    private sealed record Batch(Guid Id, string Lane, byte[] Body, string Digest, int Points);
    private sealed record Sample(Batch Batch, long Start, long End);
    private sealed record Settings(int Rounds, int Points, int Parallel);

    internal static async Task<int> RunAsync(string[] args)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(TimeoutSeconds));
        ConsoleCancelEventHandler cancel = (_, signal) => { signal.Cancel = true; deadline.Cancel(); };
        Console.CancelKeyPress += cancel;
        string parent = Path.GetFullPath(Path.GetTempPath());
        string run = Guid.NewGuid().ToString("N");
        string root = Path.Combine(parent, Prefix + run);
        string owner = Path.Combine(root, ".owner");
        bool created = false;
        string status = "UNKNOWN";
        try
        {
            Settings options = Parse(args, deadline.Token);
            if (Path.Exists(root))
                throw new IOException("临时数据库目录已存在。");
            Directory.CreateDirectory(root);
            created = true;
            File.WriteAllText(owner, run);
            Console.WriteLine($"receipt-load-v1 utc={DateTimeOffset.UtcNow:O} pid={Environment.ProcessId} root={root}");
            Console.WriteLine($"machine={Environment.MachineName} os={RuntimeInformation.OSDescription} runtime={RuntimeInformation.FrameworkDescription} cpu={Environment.ProcessorCount}");
            Console.WriteLine($"args=--receipt-load --rounds {options.Rounds} --points {options.Points} --parallel {options.Parallel} timeoutSeconds={TimeoutSeconds}");
            Console.WriteLine($"probe={Identify(typeof(ReceiptLoadProbe))} server={Identify(typeof(SonnetDB.Program))} core={Identify(typeof(Tsdb))}");
            await RunHostAsync(root, options, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            status = "PASS";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            status = ex is OperationCanceledException or HttpRequestException or TimeoutException ? "UNKNOWN" : "FAIL";
            Console.Error.WriteLine(ex);
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
            if (created)
            {
                string reason = "owner mismatch";
                try
                {
                    if (!GraphEvidenceOwnedDirectoryCleanup.TryValidateRoot(root, parent, Prefix, out bool exists, out reason)
                        || !exists || File.ReadAllText(owner) != run
                        || !GraphEvidenceOwnedDirectoryCleanup.TryDelete(root, parent, Prefix, out reason))
                        throw new IOException($"临时目录归属或清理检查失败 {root} {reason}");
                    Console.WriteLine("cleanup=PASS");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    status = "FAIL";
                    Console.Error.WriteLine($"cleanup=FAIL root={root} {ex.Message}");
                }
            }
        }
        Console.WriteLine($"receipt-load={status}");
        return status == "PASS" ? 0 : 1;
    }

    private static Settings Parse(string[] args, CancellationToken token)
    {
        if (args.Length is not (1 or 3 or 5 or 7))
            throw new ArgumentException("用法 --receipt-load [--rounds 1..64] [--points 1..512] [--parallel 1..4]");
        var values = new Dictionary<string, int>();
        for (int i = 1; i < args.Length; i += 2)
        {
            token.ThrowIfCancellationRequested();
            int max = args[i] switch { "--rounds" => 64, "--points" => 512, "--parallel" => 4, _ => 0 };
            if (!int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int n)
                || n < 1 || n > max || !values.TryAdd(args[i], n))
                throw new ArgumentException($"重复、未知或越界参数 {args[i]}。");
        }
        return new(values.GetValueOrDefault("--rounds", 4), values.GetValueOrDefault("--points", 32),
            values.GetValueOrDefault("--parallel", 2));
    }

    private static string Identify(Type type)
    {
        var assembly = type.Assembly;
        using var stream = File.OpenRead(assembly.Location);
        string? version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return $"{version}@{Convert.ToHexStringLower(SHA256.HashData(stream))}";
    }

    private static async Task RunHostAsync(string root, Settings options, CancellationToken token)
    {
        string bearer = ApiToken.Generate();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = root,
            EnvironmentName = Environments.Production,
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
            k.Listen(IPAddress.Loopback, 0, endpoint => endpoint.Protocols = HttpProtocols.Http1));
        var server = new ServerOptions
        {
            DataRoot = root,
            AutoLoadExistingDatabases = false,
            Tokens = new Dictionary<string, string> { [bearer] = "readwrite" },
            Copilot = new CopilotOptions { Enabled = false },
            MaxRealtimeReceiptRequestsPerDatabase = options.Parallel,
            MaxBackfillReceiptRequestsPerDatabase = options.Parallel,
        };
        ServerOptionsBinder.ApplyDefaults(server);
        builder.Services.AddSingleton<IOptions<ServerOptions>>(Options.Create(server));
        SonnetDbServiceRegistration.Configure(builder, server);
        await using var app = builder.Build();
        SonnetDbRequestPipeline.Configure(app, server);
        app.MapSonnetDbEndpoints(server);
        await app.StartAsync(token);
        try
        {
            string address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var uri = new Uri(address);
            if (uri.Host != "127.0.0.1")
                throw new InvalidOperationException("只允许本进程回环地址。");
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = uri,
                Timeout = TimeSpan.FromSeconds(15),
            };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (!app.Services.GetRequiredService<TsdbRegistry>().TryCreate("probe", out Tsdb db))
                throw new InvalidOperationException("无法创建隔离数据库。");
            SqlExecutor.Execute(db, "CREATE MEASUREMENT readings (device TAG, value FIELD FLOAT)");
            await MeasureAsync(client, db, "warmup", new Settings(1, 1, 1), mixed: true, token);
            await MeasureAsync(client, db, "solo", options, mixed: false, token);
            await MeasureAsync(client, db, "mixed", options, mixed: true, token);
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StopAsync(stop.Token);
        }
    }

    private static async Task MeasureAsync(HttpClient client, Tsdb db, string scene, Settings options, bool mixed,
        CancellationToken token)
    {
        string[] lanes = mixed ? ["realtime", "backfill"] : ["realtime"];
        int count = lanes.Length * options.Parallel;
        var samples = new List<Sample>(count * options.Rounds);
        double seconds = 0;
        int overlapped = 0;
        for (int round = 0; round < options.Rounds; round++)
        {
            token.ThrowIfCancellationRequested();
            var batches = new Batch[count];
            for (int i = 0; i < count; i++)
            {
                string lane = lanes[(i + round) % lanes.Length];
                int sequence = round * options.Parallel + i / lanes.Length;
                batches[i] = CreateBatch(scene, lane, sequence * options.Points, options.Points, token);
            }
            // 交替谁先发，避免总让实时或补算占先。吞吐分母仅累计各轮从首个发出到最后一个收完的时间。
            Sample[] wave = await Task.WhenAll(batches.Select(b => SendAsync(client, b, b.Body, token)));
            seconds += Stopwatch.GetElapsedTime(wave.Min(x => x.Start), wave.Max(x => x.End)).TotalSeconds;
            if (mixed && wave.Any(a => a.Batch.Lane == "realtime" && wave.Any(b =>
                    b.Batch.Lane == "backfill" && a.Start < b.End && b.Start < a.End)))
                overlapped++;
            samples.AddRange(wave);
            if ((round + 1) % 8 == 0)
                Console.WriteLine($"scene={scene} writeRounds={round + 1}/{options.Rounds}");
        }

        // 所有批次先独立查询，再以同 ID 同字节重放。异常和未知结果立即停止，绝不自动补写。
        for (int i = 0; i < samples.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            Batch batch = samples[i].Batch;
            await SendAsync(client, batch, null, token);
            await SendAsync(client, batch, batch.Body, token);
            if ((i + 1) % 64 == 0)
                Console.WriteLine($"scene={scene} reconciled={i + 1}/{samples.Count}");
        }
        foreach (string lane in lanes)
        {
            token.ThrowIfCancellationRequested();
            var group = samples.Where(s => s.Batch.Lane == lane).ToArray();
            Batch first = group[0].Batch;
            await SendAsync(client, first, [.. first.Body, (byte)' '], token, expectConflict: true);
            await SendAsync(client, first, null, token);
            int expected = group.Length * options.Points;
            VerifyStoredPoints(db, scene, lane, expected, token);
            var ms = group.Select(x => Stopwatch.GetElapsedTime(x.Start, x.End).TotalMilliseconds).Order().ToArray();
            double Percentile(double p) => ms[(int)Math.Ceiling(ms.Length * p) - 1];
            Console.WriteLine(FormattableString.Invariant(
                $"scene={scene} lane={lane} writes={group.Length} replayed={group.Length} gets={group.Length + 1} conflicts=1 physical={expected} pointsPerSec={expected / seconds:F2} p50ms={Percentile(.5):F3} p95ms={Percentile(.95):F3} p99ms={Percentile(.99):F3} maxMs={ms[^1]:F3}"));
        }
        Console.WriteLine(FormattableString.Invariant(
            $"scene={scene} clients={count} rounds={options.Rounds} overlappingRounds={overlapped} writeSeconds={seconds:F6} totalPointsPerSec={samples.Count * options.Points / seconds:F2}"));
        if (scene == "mixed" && overlapped == 0)
            throw new InvalidDataException("未观测到两类 HTTP 请求在途时间重叠。");
    }

    private static long BaseTime(string lane) => lane == "realtime" ? 1_800_000_000_000 : 1_700_000_000_000;

    private static Batch CreateBatch(string scene, string lane, int offset, int count, CancellationToken token)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("points");
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                writer.WriteStartObject();
                writer.WriteNumber("t", BaseTime(lane) + offset + i);
                writer.WriteStartObject("tags");
                writer.WriteString("device", $"{scene}_{lane}");
                writer.WriteEndObject();
                writer.WriteStartObject("fields");
                writer.WriteNumber("value", offset + i + 0.5);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        byte[] body = stream.ToArray();
        byte[] hash = SHA256.HashData(body);
        return new Batch(new Guid(hash.AsSpan(0, 16)), lane, body, Convert.ToHexStringLower(hash), count);
    }

    private static async Task<Sample> SendAsync(HttpClient client, Batch batch, byte[]? body, CancellationToken token,
        bool expectConflict = false)
    {
        string path = $"/v1/db/probe/measurements/readings/json/receipts/{batch.Id:D}";
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Add("X-SonnetDB-Workload", batch.Lane);
        }
        long start = Stopwatch.GetTimestamp();
        using var response = await client.SendAsync(request, token);
        long end = Stopwatch.GetTimestamp();
        byte[] result = await response.Content.ReadAsByteArrayAsync(token);
        if (expectConflict)
        {
            if (response.StatusCode != HttpStatusCode.Conflict
                || JsonSerializer.Deserialize(result, ServerJsonContext.Default.ErrorResponse)?.Error != "batch_conflict")
                throw new InvalidDataException($"未拒绝异字节回放 {batch.Id}，HTTP {(int)response.StatusCode}。");
        }
        else
        {
            if (response.StatusCode != HttpStatusCode.OK)
                throw new InvalidDataException($"{batch.Lane} {request.Method} {batch.Id} HTTP {(int)response.StatusCode} {Encoding.UTF8.GetString(result)}");
            var receipt = JsonSerializer.Deserialize(result, ServerJsonContext.Default.MeasurementReceiptResponse);
            if (receipt is null || receipt.BatchId != batch.Id || receipt.PayloadSha256 != batch.Digest
                || receipt.Items?.Length != batch.Points)
                throw new InvalidDataException($"回执标识、摘要或长度错误 {batch.Id}。");
            for (int i = 0; i < batch.Points; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = receipt.Items[i];
                if (item.Index != i || item.Status != "confirmed" || item.ErrorCode is not null)
                    throw new InvalidDataException($"回执错误 {batch.Id} #{i} {item.Status} {item.ErrorCode}。");
            }
        }
        return new(batch, start, end);
    }

    private static void VerifyStoredPoints(Tsdb db, string scene, string lane, int expected, CancellationToken token)
    {
        var tags = new Dictionary<string, string> { ["device"] = $"{scene}_{lane}" };
        var series = db.Catalog.Find("readings", tags).Take(2).Single();
        int seen = 0;
        var query = new PointQuery(series.Id, "value", TimeRange.All, expected + 1);
        foreach (var point in db.Query.Execute(query).Take(expected + 1))
        {
            token.ThrowIfCancellationRequested();
            if (seen >= expected || point.Timestamp != BaseTime(lane) + seen || point.Value.AsDouble() != seen + 0.5)
                throw new InvalidDataException($"物理点重复、缺失或值错误 {scene}/{lane} #{seen}。");
            seen++;
        }
        if (seen != expected)
            throw new InvalidDataException($"物理点数错误 {scene}/{lane} {seen}/{expected}。");
    }
}
