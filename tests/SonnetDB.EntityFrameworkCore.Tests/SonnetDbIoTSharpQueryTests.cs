using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB.Configuration;
using SonnetDB.Data;
using SonnetDB.EntityFrameworkCore.Extensions;
using Xunit;

namespace SonnetDB.EntityFrameworkCore.Tests;

/// <summary>在同一真实服务上验证设备属性的复合主键查询和稀疏测点的时间轴。</summary>
public sealed class SonnetDbIoTSharpQueryTests
{
    /// <summary>执行 EF 生成的查询，检查计划、设备隔离及只投影 time 和 TAG 的单毫秒窗口。</summary>
    [Theory]
    [InlineData("rest")]
    [InlineData("frame-http2")]
    public async Task DeviceAttributesAndSparseTimeline_UseRemoteQueryPaths(string protocol)
    {
        const string admin = "iot-query-test";
        string root = Directory.CreateTempSubdirectory("sndb-iot-query-").FullName;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        try
        {
            await using var app = EfTestServerHost.Build(new ServerOptions
            {
                DataRoot = root,
                Tokens = new Dictionary<string, string> { [admin] = ServerRoles.Admin },
            }, extraArgs: protocol == "frame-http2" ? ["--Kestrel:Endpoints:Http:Protocols=Http2"] : null);
            await app.StartAsync(token);
            try
            {
                var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
                var address = new Uri(Assert.Single(addresses!.Addresses));
                string connection = $"Data Source=sonnetdb+http://{address.Authority}/iot_queries;Token={admin};Timeout=10;Protocol={protocol}";
                var options = new DbContextOptionsBuilder<AttributeContext>().UseSonnetDB(connection).Options;
                await using var context = new AttributeContext(options);
                await context.Database.EnsureCreatedAsync(token);
                context.AddRange(new DeviceAttribute(1, "a", "x", 10), new DeviceAttribute(1, "a", "y", 20),
                    new DeviceAttribute(1, "a", "other", 30), new DeviceAttribute(1, "b", "x", 40),
                    new DeviceAttribute(2, "a", "y", 50));
                await context.SaveChangesAsync(token);
                await context.Database.OpenConnectionAsync(token);
                long tenant = 1;
                string device = "a";
                string[] names = ["y", "x", "x", "missing"];
                var query = context.Set<DeviceAttribute>().AsNoTracking()
                    .Where(row => row.Tenant == tenant && row.Device == device && names.Contains(row.Attr))
                    .OrderBy(row => row.Attr).Select(row => row.Score);
                Assert.Equal(new long[] { 10, 20 }, await query.ToArrayAsync(token));
                await using (var plan = query.CreateDbCommand())
                {
                    Assert.True(plan.Parameters.Count >= 2);
                    plan.CommandText = "EXPLAIN " + plan.CommandText;
                    await using var rows = await plan.ExecuteReaderAsync(token);
                    bool primaryKeyIn = false;
                    for (int i = 0; i < 128 && await rows.ReadAsync(token); i++)
                    {
                        if (Equals(rows.GetValue(0), "access_path") && Equals(rows.GetValue(1), "primary_key_in"))
                            primaryKeyIn = true;
                    }
                    Assert.True(primaryKeyIn, plan.CommandText);
                }

                await using var command = context.Database.GetDbConnection().CreateCommand();
                command.CommandText = "CREATE MEASUREMENT sparse_cpu (host TAG, usage FIELD FLOAT, temp FIELD INT)";
                await command.ExecuteNonQueryAsync(token);
                command.CommandText = "INSERT INTO sparse_cpu (time,host,usage) VALUES (100,'a',1.0)";
                await command.ExecuteNonQueryAsync(token);
                command.CommandText = "INSERT INTO sparse_cpu (time,host,temp) VALUES (200,'a',20)";
                await command.ExecuteNonQueryAsync(token);
                command.Parameters.Add(new SndbParameter("start", 200L));
                command.Parameters.Add(new SndbParameter("end", 201L));
                const string range = " FROM sparse_cpu WHERE time >= @start AND time < @end";
                command.CommandText = "SELECT count(*)" + range;
                Assert.Equal(1L, await command.ExecuteScalarAsync(token));
                command.CommandText = "SELECT time, host" + range + " ORDER BY time DESC";
                await using var points = await command.ExecuteReaderAsync(token);
                Assert.True(await points.ReadAsync(token));
                Assert.Equal(200L, points.GetInt64(0));
                Assert.Equal("a", points.GetString(1));
                Assert.False(await points.ReadAsync(token));
            }
            finally
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await app.StopAsync(shutdown.Token);
            }
        }
        finally
        {
            if (Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
                && Path.GetFileName(root).StartsWith("sndb-iot-query-", StringComparison.Ordinal))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed record DeviceAttribute(long Tenant, string Device, string Attr, long Score);

    private sealed class AttributeContext(DbContextOptions<AttributeContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<DeviceAttribute>().HasKey(row => new { row.Tenant, row.Device, row.Attr });
    }
}
