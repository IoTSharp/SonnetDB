using System.Net;
using System.Text;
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
using SonnetDB.Data;
using SonnetDB.Endpoints;
using SonnetDB.Engine;
using SonnetDB.Hosting;
using SonnetDB.Sql.Execution;
using SonnetMQ;

namespace SonnetDB.Benchmarks.Benchmarks;

/// <summary>用回环 REST 和 ADO 实测多语句批次，按设备校验写入和冲突后的停止位置。</summary>
internal sealed class TelemetrySqlProbe(int devices)
{
    private const int ScriptLimit = 128;
    private const long Epoch = 1_790_000_000_000;

    internal async Task RunAsync(string root, int rounds, int batch, bool grouped, CancellationToken token)
    {
        if (rounds is < 1 or > 96)
            throw new ArgumentOutOfRangeException(nameof(rounds));
        if (batch is < 1 or > 640)
            throw new ArgumentOutOfRangeException(nameof(batch));
        token.ThrowIfCancellationRequested();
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
            Tokens = new Dictionary<string, string> { [bearer] = "admin" },
            MqSyncOnPublish = true,
            Copilot = new CopilotOptions { Enabled = false },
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
            var uri = new Uri(app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            if (uri.Host != "127.0.0.1")
                throw new InvalidOperationException("探针只允许本进程的回环地址。");
            if (!app.Services.GetRequiredService<TsdbRegistry>().TryCreate("telemetry_probe", out Tsdb db))
                throw new InvalidOperationException("无法创建探针数据库。");
            string connectionString = $"Data Source=sonnetdb+http://{uri.Authority}/telemetry_probe;Token={bearer};Timeout=15;Protocol=rest";
            await using var connection = new SndbConnection(connectionString);
            await connection.OpenAsync(token);
            await PrepareAsync(db, connection, token);
            await TelemetryBacklogProbe.MeasureMqAsync(app.Services.GetRequiredService<SonnetMqStore>(), connectionString, this, connection, rounds, batch, grouped, token);
            await VerifyRowsAsync(connection, rounds * batch, token);
            await VerifyConflictAsync(db, connection, grouped, token);
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StopAsync(stop.Token);
        }
    }

    private async Task PrepareAsync(Tsdb db, SndbConnection connection, CancellationToken token)
    {
        for (int i = 0; i < devices; i++)
        {
            token.ThrowIfCancellationRequested();
            SqlExecutor.Execute(db, $"CREATE MEASUREMENT lane_{i} (readerStatus FIELD INT, speed FIELD FLOAT, axleCount FIELD INT, voltage FIELD FLOAT)");
        }

        // 每台设备在计时之外先写一个点，预热 schema、连接和脚本。读回时另计。
        await WriteAsync(connection, -devices, devices, false, token);
    }

    private async Task VerifyRowsAsync(SndbConnection connection, int total, CancellationToken token)
    {
        long actual = 0;
        for (int device = 0; device < devices; device++)
        {
            token.ThrowIfCancellationRequested();
            await using var query = connection.CreateCommand();
            query.CommandText = $"SELECT count(*) FROM lane_{device}";
            long expected = 1 + (total + devices - 1 - device) / devices;
            if (await query.ExecuteScalarAsync(token) is not long count || count != expected)
                throw new InvalidDataException($"设备 {device} 入库条数不符，预期含预热点 {expected}。");
            actual += count - 1;
        }
        Console.WriteLine($"sqlRows={actual} warmup={devices} verified=PASS");
    }

    internal async Task WriteAsync(SndbConnection connection, int first, int rows, bool grouped, CancellationToken token)
    {
        // 仅限相互独立的合成设备。生产客户端不可静默重排一般 SQL。
        int statements = grouped ? Math.Min(devices, rows) : rows;
        for (int offset = 0; offset < statements; offset += ScriptLimit)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(ScriptLimit, statements - offset);
            var script = new StringBuilder(grouped ? rows * 48 + count * 96 : count * 128);
            int lastAffected = 0;
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                int point = first + offset + i;
                int device = (point + devices) % devices;
                script.Append("INSERT INTO lane_").Append(device)
                    .Append(" (time,readerStatus,speed,axleCount,voltage) VALUES ");
                lastAffected = grouped ? (first + rows - 1 - point) / devices + 1 : 1;
                for (int j = 0; j < lastAffected; j++)
                {
                    if (j > 0)
                        script.Append(',');
                    script.Append('(').Append(Epoch + point + j * devices).Append(",1,63.5,2,12.8)");
                }
                script.Append(';');
            }
            await using var command = connection.CreateCommand();
            command.CommandText = script.ToString();
            // ADO 返回最后一条语句的影响行数，整批实际行数通过逐设备查询核验。
            if (await command.ExecuteNonQueryAsync(token) != lastAffected)
                throw new InvalidDataException("最后一条 INSERT 影响行数错误。");
        }
    }

    private static async Task VerifyConflictAsync(Tsdb db, SndbConnection connection, bool grouped, CancellationToken token)
    {
        SqlExecutor.Execute(db, "CREATE MEASUREMENT lane_conflict (readerStatus FIELD INT)");
        await using var command = connection.CreateCommand();
        command.CommandText = grouped
            ? "INSERT INTO lane_conflict (time,readerStatus) VALUES (101,1),(102,'bad'),(103,3)"
            : "INSERT INTO lane_conflict (time,readerStatus) VALUES (101,1);"
                + "INSERT INTO lane_conflict (time,readerStatus) VALUES (102,'bad');"
                + "INSERT INTO lane_conflict (time,readerStatus) VALUES (103,3)";
        try
        {
            await command.ExecuteNonQueryAsync(token);
            throw new InvalidDataException("readerStatus 类型冲突未被拒绝。");
        }
        catch (SndbServerException ex) when (ex.Error == "sql_error"
            && ex.ServerMessage.Contains("readerStatus", StringComparison.OrdinalIgnoreCase))
        {
            // 此错误只能确认后续语句没有继续，已经写入的前缀需另行核对。
        }
        command.CommandText = "SELECT time,readerStatus FROM lane_conflict";
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token) || reader.GetInt64(0) != 101 || reader.GetInt64(1) != 1
            || await reader.ReadAsync(token))
            throw new InvalidDataException("冲突批次没有严格保留首行。");
        Console.WriteLine("sqlConflict=PASS prefix=1 rejected=1 suffixNotExecuted=1");
    }
}
