using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using SonnetDB.Configuration;
using SonnetDB.Endpoints;
using SonnetDB.Engine;
using SonnetDB.Hosting;
using Xunit;

namespace SonnetDB.Tests;

public sealed class ReceiptAdmissionTests
{
    /// <summary>实时满额先拒绝读包，补算和原批 GET 仍能完成，重放不重复计量。</summary>
    [Fact]
    public async Task BusyRealtime_DoesNotReadBodyOrBlockBackfillAndLookup()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var root = Directory.CreateTempSubdirectory("sndb-receipt-request-");
        try
        {
            using var db = Tsdb.Open(new TsdbOptions { RootDirectory = root.FullName });
            var metrics = new ServerMetrics();
            var admission = new ReceiptAdmission(new ServerOptions
            {
                MaxRealtimeReceiptRequestsPerDatabase = 1,
                MaxBackfillReceiptRequestsPerDatabase = 1,
            });
            string id = Guid.NewGuid().ToString("D");
            byte[] body = """{"points":[{"t":1,"fields":{"value":7}}]}"""u8.ToArray();
            async Task<int> Request(string method, string? workload, bool unread = false)
            {
                using var input = new MemoryStream(body);
                using var output = new MemoryStream();
                var context = new DefaultHttpContext { RequestAborted = timeout.Token };
                context.Request.Method = method;
                context.Request.Body = input;
                context.Response.Body = output;
                if (workload is not null)
                    context.Request.Headers["X-SonnetDB-Workload"] = workload;
                await MeasurementReceiptHandler.HandleAsync(context, db, "cpu", id, metrics, admission);
                if (unread)
                    Assert.Equal(0, input.Position);
                return context.Response.StatusCode;
            }

            Assert.True(admission.TryEnter(db, false, out var active));
            using (active)
            {
                Assert.Equal(429, await Request("POST", null, unread: true));
                Assert.Equal(400, await Request("POST", "unknown", unread: true));
                Assert.Equal(404, await Request("GET", null, unread: true));
                Assert.Equal(200, await Request("POST", "backfill"));
                Assert.Equal(200, await Request("GET", null, unread: true));
            }
            Assert.Equal(200, await Request("POST", "realtime"));
            Assert.Equal(1, metrics.RowsInserted);
        }
        finally
        {
            Assert.StartsWith("sndb-receipt-request-", root.Name, StringComparison.Ordinal);
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(nameof(ServerOptions.MaxRealtimeReceiptRequestsPerDatabase))]
    [InlineData(nameof(ServerOptions.MaxBackfillReceiptRequestsPerDatabase))]
    public void NegativeLimitsAreRejected(string property)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        configuration["SonnetDBServer:" + property] = "-1";
        var options = ServerOptionsBinder.Bind(configuration);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReceiptAdmission(options));
    }

    [Fact]
    public void LimitsAreIndependentByInstanceAndCategoryAndLeaseReturnsOnlyOnce()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        configuration["SonnetDBServer:MaxRealtimeReceiptRequestsPerDatabase"] = "1";
        configuration["SonnetDBServer:MaxBackfillReceiptRequestsPerDatabase"] = "2";
        var admission = new ReceiptAdmission(ServerOptionsBinder.Bind(configuration));
        var root = Directory.CreateTempSubdirectory("sndb-receipt-admission-");
        try
        {
            using var first = Tsdb.Open(new TsdbOptions { RootDirectory = Path.Combine(root.FullName, "a") });
            using var second = Tsdb.Open(new TsdbOptions { RootDirectory = Path.Combine(root.FullName, "b") });
            Assert.True(admission.TryEnter(first, false, out var active));
            Assert.False(admission.TryEnter(first, false, out var rejected));
            Assert.Null(rejected);
            Assert.True(admission.TryEnter(first, true, out var backfill));
            Assert.True(admission.TryEnter(first, true, out var another));
            Assert.False(admission.TryEnter(first, true, out _));
            Assert.True(admission.TryEnter(second, false, out var otherDatabase));
            active!.Dispose();
            Assert.True(admission.TryEnter(first, false, out var replacement));
            active.Dispose();
            Assert.False(admission.TryEnter(first, false, out _));
            backfill!.Dispose();
            Assert.True(admission.TryEnter(first, true, out var next));
            Assert.False(admission.TryEnter(first, true, out _));
            replacement!.Dispose();
            another!.Dispose();
            next!.Dispose();
            otherDatabase!.Dispose();

            var unlimited = new ReceiptAdmission(new ServerOptions());
            Assert.True(unlimited.TryEnter(first, false, out var realtimeLease));
            Assert.True(unlimited.TryEnter(first, true, out var backfillLease));
            Assert.Null(realtimeLease);
            Assert.Null(backfillLease);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
