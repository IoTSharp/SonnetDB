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
    [InlineData(nameof(ServerOptions.MaxRealtimeReceiptBytesPerDatabase))]
    [InlineData(nameof(ServerOptions.MaxBackfillReceiptBytesPerDatabase))]
    public void NegativeLimitsAreRejected(string property)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        configuration["SonnetDBServer:" + property] = "-1";
        var options = ServerOptionsBinder.Bind(configuration);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReceiptAdmission(options));
    }

    /// <summary>超额不读包，未声明长度按单批上限预留，独立类别、GET 和原批重试仍可工作。</summary>
    [Fact]
    public async Task ByteBudgetRejectsBeforeBodyAndReleasesOnParseFailureAndCancellation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var root = Directory.CreateTempSubdirectory("sndb-receipt-bytes-");
        try
        {
            using var db = Tsdb.Open(new TsdbOptions { RootDirectory = root.FullName });
            var metrics = new ServerMetrics();
            string id = Guid.NewGuid().ToString("D");
            byte[] body = """{"points":[{"t":1,"fields":{"value":7}}]}"""u8.ToArray();
            var admission = new ReceiptAdmission(new ServerOptions
            {
                MaxRealtimeReceiptBytesPerDatabase = body.Length,
                MaxBackfillReceiptBytesPerDatabase = 1024 * 1024,
            });

            async Task<int> Request(string method, byte[] data, bool backfill = false, bool chunked = false,
                bool unread = false, bool canceled = false)
            {
                using var input = new MemoryStream(data);
                using var output = new MemoryStream();
                var context = new DefaultHttpContext
                {
                    RequestAborted = canceled ? new CancellationToken(canceled: true) : timeout.Token,
                };
                context.Request.Method = method;
                context.Request.Body = input;
                context.Request.ContentLength = chunked ? null : data.Length;
                context.Response.Body = output;
                if (backfill)
                    context.Request.Headers["X-SonnetDB-Workload"] = "backfill";
                await MeasurementReceiptHandler.HandleAsync(context, db, "cpu", id, metrics, admission);
                if (unread)
                    Assert.Equal(0, input.Position);
                return context.Response.StatusCode;
            }

            Assert.Equal(429, await Request("POST", body, chunked: true, unread: true));
            Assert.True(admission.TryEnter(db, false, 1, out var reserved));
            using (reserved)
            {
                Assert.Equal(429, await Request("POST", body, unread: true));
                Assert.Equal(new ReceiptLaneSnapshot(1, 1, 2, 0, body.Length), admission.Snapshot(db, false));
                Assert.Equal(200, await Request("POST", body, backfill: true, chunked: true));
                Assert.Equal(200, await Request("GET", [], unread: true));
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Request("POST", body, canceled: true));
            id = Guid.NewGuid().ToString("D");
            Assert.Equal(400, await Request("POST", "{}"u8.ToArray()));
            Assert.Equal(200, await Request("POST", body));
            Assert.Equal(200, await Request("POST", body));
            Assert.Equal(2, metrics.RowsInserted);
            Assert.Equal(new ReceiptLaneSnapshot(0, 0, 2, 0, body.Length), admission.Snapshot(db, false));
            Assert.Equal(new ReceiptLaneSnapshot(0, 0, 0, 0, 1024 * 1024), admission.Snapshot(db, true));
        }
        finally
        {
            Assert.StartsWith("sndb-receipt-bytes-", root.Name, StringComparison.Ordinal);
            Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), root.Parent!.FullName);
            root.Delete(recursive: true);
        }
    }

    /// <summary>并行竞争同一份字节额度仅允许一个进入，同时补算仍能进入。</summary>
    [Fact]
    public async Task ParallelWritersCannotOverbookBytesAndOtherLaneRemainsAvailable()
    {
        var root = Directory.CreateTempSubdirectory("sndb-receipt-parallel-");
        try
        {
            using var db = Tsdb.Open(new TsdbOptions { RootDirectory = root.FullName });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var admission = new ReceiptAdmission(new ServerOptions
            {
                MaxRealtimeReceiptBytesPerDatabase = 10,
                MaxBackfillReceiptBytesPerDatabase = 10,
            });
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<IDisposable?> EnterAsync(bool backfill)
            {
                await start.Task.WaitAsync(timeout.Token);
                bool entered = admission.TryEnter(db, backfill, 6, out var lease);
                Assert.Equal(entered, lease is not null);
                return lease;
            }

            var writers = Task.WhenAll(EnterAsync(false), EnterAsync(false), EnterAsync(true));
            start.SetResult();
            var leases = await writers.WaitAsync(timeout.Token);
            using (leases[0])
            using (leases[1])
            using (leases[2])
            {
                Assert.True((leases[0] is null) != (leases[1] is null));
                Assert.NotNull(leases[2]);
                Assert.Equal(new ReceiptLaneSnapshot(1, 6, 1, 0, 10), admission.Snapshot(db, false));
                Assert.Equal(new ReceiptLaneSnapshot(1, 6, 0, 0, 10), admission.Snapshot(db, true));
            }
            Assert.Equal(new ReceiptLaneSnapshot(0, 0, 1, 0, 10), admission.Snapshot(db, false));
            Assert.Equal(new ReceiptLaneSnapshot(0, 0, 0, 0, 10), admission.Snapshot(db, true));
        }
        finally
        {
            Assert.StartsWith("sndb-receipt-parallel-", root.Name, StringComparison.Ordinal);
            Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), root.Parent!.FullName);
            root.Delete(recursive: true);
        }
    }

    /// <summary>两个上限原子准入，重复释放不影响并存租约。不限额的 HTTP 请求仍统计预留。</summary>
    [Fact]
    public void SnapshotSeparatesInstancesAndTracksBoundariesWithoutDoubleReleaseOrOverflow()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        configuration["SonnetDBServer:MaxRealtimeReceiptBytesPerDatabase"] = "10";
        configuration["SonnetDBServer:MaxRealtimeReceiptRequestsPerDatabase"] = "2";
        configuration["SonnetDBServer:MaxBackfillReceiptBytesPerDatabase"] = "1048576";
        var admission = new ReceiptAdmission(ServerOptionsBinder.Bind(configuration));
        var root = Directory.CreateTempSubdirectory("sndb-receipt-counters-");
        try
        {
            using var db = Tsdb.Open(new TsdbOptions { RootDirectory = Path.Combine(root.FullName, "a") });
            using var other = Tsdb.Open(new TsdbOptions { RootDirectory = Path.Combine(root.FullName, "b") });
            Assert.Equal(new ReceiptLaneSnapshot(0, 0, 0, 2, 10), admission.Snapshot(db, false));
            Assert.Throws<ArgumentOutOfRangeException>(() => admission.TryEnter(db, false, -1, out _));
            Assert.True(admission.TryEnter(db, false, 3, out var first));
            Assert.False(admission.TryEnter(db, false, 8, out var rejected));
            Assert.Null(rejected);
            Assert.True(admission.TryEnter(db, false, 7, out var second));
            Assert.False(admission.TryEnter(db, false, 0, out _));
            Assert.True(admission.TryEnter(other, false, 10, out var independent));
            Assert.True(admission.TryEnter(db, true, null, out var unknown));
            Assert.False(admission.TryEnter(db, true, 1, out _));
            Assert.Equal(new ReceiptLaneSnapshot(1, 1048576, 1, 0, 1048576), admission.Snapshot(db, true));
            Assert.Equal(new ReceiptLaneSnapshot(2, 10, 2, 2, 10), admission.Snapshot(db, false));
            Assert.Equal(new ReceiptLaneSnapshot(1, 10, 0, 2, 10), admission.Snapshot(other, false));
            first!.Dispose();
            first.Dispose();
            Assert.Equal(new ReceiptLaneSnapshot(1, 7, 2, 2, 10), admission.Snapshot(db, false));
            second!.Dispose();
            independent!.Dispose();
            unknown!.Dispose();
            Assert.Equal(new ReceiptLaneSnapshot(0, 0, 2, 2, 10), admission.Snapshot(db, false));

            var unlimited = new ReceiptAdmission(new ServerOptions());
            Assert.True(unlimited.TryEnter(db, false, null, out var tracked));
            Assert.Equal(new ReceiptLaneSnapshot(1, 1048576, 0, 0, 0), unlimited.Snapshot(db, false));
            Assert.False(unlimited.TryEnter(db, false, long.MaxValue, out _));
            tracked!.Dispose();
            Assert.Equal(new ReceiptLaneSnapshot(0, 0, 1, 0, 0), unlimited.Snapshot(db, false));
        }
        finally
        {
            Assert.StartsWith("sndb-receipt-counters-", root.Name, StringComparison.Ordinal);
            Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), root.Parent!.FullName);
            root.Delete(recursive: true);
        }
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
