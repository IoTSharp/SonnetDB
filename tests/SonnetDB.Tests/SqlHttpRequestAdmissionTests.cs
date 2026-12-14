using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SonnetDB.Configuration;
using SonnetDB.Endpoints;
using SonnetDB.Hosting;
using SonnetDB.Protocol;
using Xunit;

namespace SonnetDB.Tests;

public sealed class SqlHttpRequestAdmissionTests
{
    /// <summary>按最终生效的数据库并发数计算锁等待上限，允许全部许可仅供不等待的更新使用。</summary>
    [Fact]
    public void ReservedNonWaitingPermits_BindsWithinPermitLimit()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        const string prefix = "SonnetDBServer:SqlHttpAdmission:";
        Assert.Null(ServerOptionsBinder.Bind(config).SqlHttpAdmission.GetUpdateLockWaiterLimit());
        config[prefix + "PermitLimit"] = "3";
        config[prefix + "ReservedNonWaitingPermits"] = "1";
        Assert.Equal(2, ServerOptionsBinder.Bind(config).SqlHttpAdmission.GetUpdateLockWaiterLimit());
        config[prefix + "ReservedNonWaitingPermits"] = "3";
        Assert.Equal(0, ServerOptionsBinder.Bind(config).SqlHttpAdmission.GetUpdateLockWaiterLimit());
        config[prefix + "ReservedNonWaitingPermits"] = "4";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
        config[prefix + "ReservedNonWaitingPermits"] = "-1";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
    }

    /// <summary>逻辑连接繁忙时也必须先经过 SQL 队列，避免跨协议同时持有对方所需的资源。</summary>
    [Theory]
    [InlineData("query")]
    [InlineData("execute")]
    [InlineData("procedure")]
    [InlineData("rest-procedure")]
    public async Task AdmissionPrecedesConnectionLease_WhenSessionIsBusy(string operation)
    {
        await using var server = await AdmissionTestServer.StartAsync(1, 1);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sessions = server.Services.GetRequiredService<SqlConnectionSessions>();
        Assert.True(server.Services.GetRequiredService<TsdbRegistry>().TryGet("admission", out var database));
        const string auth = "Bearer " + AdmissionTestServer.AdminToken;
        Assert.True(sessions.TryCreate(database, "admission", auth, out var session));
        using var occupied = await sessions.AcquireAsync(session!.Id, database, "admission", auth, deadline.Token);
        Assert.NotNull(occupied);
        using var active = await server.Admission.AcquireAsync("admission", deadline.Token);
        using var request = CreateSessionRequest(operation);
        request.Headers.Add(SqlConnectionSessions.HeaderName, session.Id);
        var client = operation == "rest-procedure" ? server.Client : server.FrameClient;
        var pending = client.SendAsync(request, deadline.Token);
        try
        {
            await WaitForQueueCountAsync(server.Admission, "admission", 1);
            Assert.False(pending.IsCompleted);
            occupied.Dispose();
            // 仍在准入队列中的请求不能先占住会话。
            using (var probe = await sessions.AcquireAsync(session.Id, database, "admission", auth, deadline.Token))
                Assert.NotNull(probe);
            active.Dispose();
            using var response = await pending.WaitAsync(deadline.Token);
            Assert.NotEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(0, server.Admission.GetStatistics("admission")?.CurrentQueuedCount);
            using var returned = await sessions.AcquireAsync(session.Id, database, "admission", auth, deadline.Token);
            Assert.NotNull(returned);
        }
        finally
        {
            deadline.Cancel();
            await ObserveCompletionAsync(pending);
        }
    }

    private static HttpRequestMessage CreateSessionRequest(string operation)
    {
        var writer = new ArrayBufferWriter<byte>();
        if (operation == "query")
            SqlFrameCodec.EncodeQueryRequest(writer, 1, "admission", "SELECT 1", parameters: null);
        else if (operation == "execute")
            SqlExecuteFrameCodec.EncodeRequest(writer, 1, "admission", "CREATE TABLE order_test (id INT)");
        else
        {
            byte[] payload = SqlProcedureFrameCodec.EncodeRequestPayload("admission", "missing_proc", "", []);
            if (operation == "rest-procedure")
            {
                string json = "{\"version\":1,\"payload\":\"" + Convert.ToBase64String(payload) + "\"}";
                return CreateRequest("/v1/db/admission/sql/procedure", new TrackingJsonContent(json));
            }
            writer.Write(SqlProcedureFrameCodec.WrapFrame(payload, response: false));
        }
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/frame")
        {
            Content = new ByteArrayContent(writer.WrittenMemory.ToArray()),
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(FrameEndpointHandler.ContentType);
        return request;
    }

    /// <summary>全局队列配置默认关闭，计数和字节数独立绑定且拒绝负数。</summary>
    [Fact]
    public void GlobalQueue_BindsLimitsAndRejectsInvalidValues()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        const string prefix = "SonnetDBServer:SqlHttpAdmission:";
        var defaults = ServerOptionsBinder.Bind(config).SqlHttpAdmission;
        Assert.Equal(0, defaults.GlobalQueueLimit);
        Assert.Equal(0, defaults.GlobalQueueByteLimit);
        config[prefix + "GlobalQueueLimit"] = "1";
        config[prefix + "GlobalQueueByteLimit"] = "4294967296";
        var limits = ServerOptionsBinder.Bind(config).SqlHttpAdmission;
        Assert.Equal(1, limits.GlobalQueueLimit);
        Assert.Equal(4_294_967_296L, limits.GlobalQueueByteLimit);
        config[prefix + "GlobalQueueLimit"] = "-1";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
        config[prefix + "GlobalQueueLimit"] = "0";
        config[prefix + "GlobalQueueByteLimit"] = "-1";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateAdmission(1, 1, globalQueueLimit: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateAdmission(1, 1, globalQueueByteLimit: -1));
    }

    /// <summary>请求数预算包括零字节和未知长度，队列满时其他库仍可直接执行。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    public async Task GlobalQueue_CountsEveryWaiterAndReleasesOnCancellation(long? bytes)
    {
        using var admission = CreateAdmission(1, 2, globalQueueLimit: 1);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var first = await admission.AcquireAsync("orders", deadline.Token);
        var pending = admission.AcquireAsync("ORDERS", cancel.Token, bytes).AsTask();
        Assert.Equal(1, admission.GlobalQueuedCount);
        using var second = await admission.AcquireAsync("sales", deadline.Token);
        Assert.True(second.IsAcquired);
        using var denied = await admission.AcquireAsync("sales", deadline.Token, 0);
        Assert.False(denied.IsAcquired);
        Assert.False(SqlHttpRequestAdmission.IsQueueTimeout(denied));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, admission.GlobalQueuedCount);
        var next = admission.AcquireAsync("sales", deadline.Token, long.MaxValue).AsTask();
        Assert.Equal(1, admission.GlobalQueuedCount);
        second.Dispose();
        using var acquired = await next.WaitAsync(deadline.Token);
        Assert.True(acquired.IsAcquired);
        Assert.Equal(0, admission.GlobalQueuedCount);
    }

    /// <summary>全局与按库字节预算取交集，额度只在实际排队期间占用。</summary>
    [Fact]
    public async Task GlobalQueue_CombinesByteLimitsAndDoesNotChargeRejectedRequests()
    {
        using var admission = CreateAdmission(1, 2, queueByteLimit: 7, globalQueueLimit: 3, globalQueueByteLimit: 10);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var first = await admission.AcquireAsync("a", deadline.Token, long.MaxValue);
        using var second = await admission.AcquireAsync("b", deadline.Token);
        var pendingA = admission.AcquireAsync("A", deadline.Token, 7).AsTask();
        using var local = await admission.AcquireAsync("a", deadline.Token, 1);
        Assert.False(local.IsAcquired);
        var pendingB = admission.AcquireAsync("b", deadline.Token, 3).AsTask();
        using var global = await admission.AcquireAsync("b", deadline.Token, 1);
        Assert.False(global.IsAcquired);
        Assert.Equal(10, admission.GlobalQueuedBytes);
        Assert.Equal(2, admission.GlobalQueuedCount);
        second.Dispose();
        using var leaseB = await pendingB.WaitAsync(deadline.Token);
        Assert.Equal(7, admission.GlobalQueuedBytes);
        Assert.Equal(1, admission.GlobalQueuedCount);
        Assert.Equal(7, admission.GetQueuedBytes("a"));
        Assert.Equal(0, admission.GetQueuedBytes("b"));
        first.Dispose();
        using var leaseA = await pendingA.WaitAsync(deadline.Token);
        Assert.True(leaseA.IsAcquired && leaseB.IsAcquired);
        Assert.Equal(0, admission.GlobalQueuedBytes);
        Assert.Equal(0, admission.GlobalQueuedCount);
    }

    /// <summary>只开全局字节限制时拒绝未知长度排队，避免相加溢出，超时归还额度。</summary>
    [Fact]
    public async Task GlobalQueue_ByteOnlyRejectsUnknownAndOverflowAndReleasesAfterTimeout()
    {
        using var admission = CreateAdmission(1, 3, queueTimeoutMilliseconds: 500, globalQueueByteLimit: long.MaxValue);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var active = await admission.AcquireAsync("a", deadline.Token);
        var pending = admission.AcquireAsync("a", deadline.Token, long.MaxValue).AsTask();
        Assert.Equal(long.MaxValue, admission.GlobalQueuedBytes);
        using var unknown = await admission.AcquireAsync("a", deadline.Token);
        using var overflow = await admission.AcquireAsync("a", deadline.Token, 1);
        Assert.False(unknown.IsAcquired);
        Assert.False(overflow.IsAcquired);
        Assert.False(SqlHttpRequestAdmission.IsQueueTimeout(unknown));
        Assert.False(SqlHttpRequestAdmission.IsQueueTimeout(overflow));
        using var expired = await pending.WaitAsync(deadline.Token);
        Assert.True(SqlHttpRequestAdmission.IsQueueTimeout(expired));
        Assert.Equal(0, admission.GlobalQueuedBytes);
    }

    /// <summary>校验默认关闭、长整型配置绑定和非法值启动失败。</summary>
    [Fact]
    public void QueueByteLimit_BindsLongValueAndRejectsNegativeConfiguration()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        const string key = "SonnetDBServer:SqlHttpAdmission:QueueByteLimit";
        Assert.Equal(0, ServerOptionsBinder.Bind(config).SqlHttpAdmission.QueueByteLimit);
        config[key] = "4294967296";
        Assert.Equal(4_294_967_296L, ServerOptionsBinder.Bind(config).SqlHttpAdmission.QueueByteLimit);
        config[key] = "-1";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
    }

    /// <summary>过程请求在准入时已解码，REST 按整个 JSON、Frame 按载荷精确记账。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueueByteLimit_ProcedureReservesActualPayloadBeforeExecution(bool frame)
    {
        byte[] payload = SqlProcedureFrameCodec.EncodeRequestPayload("admission", "unreachable", "", []);
        string json = "{\"version\":1,\"payload\":\"" + Convert.ToBase64String(payload) + "\"}";
        int size = frame ? payload.Length : Encoding.UTF8.GetByteCount(json);
        await using var server = await AdmissionTestServer.StartAsync(1, 2, queueByteLimit: size);
        using var active = await server.Admission.AcquireAsync("admission", CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = frame
            ? new HttpRequestMessage(HttpMethod.Post, "/v1/frame")
            {
                Content = new ByteArrayContent(SqlProcedureFrameCodec.WrapFrame(payload, response: false)),
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            }
            : CreateRequest("/v1/db/admission/sql/procedure", new TrackingJsonContent(json));
        if (frame)
            request.Content!.Headers.ContentType = new MediaTypeHeaderValue(FrameEndpointHandler.ContentType);
        var pending = (frame ? server.FrameClient : server.Client).SendAsync(request, deadline.Token);
        try
        {
            await WaitForQueueCountAsync(server.Admission, "admission", 1);
            Assert.Equal(size, server.Admission.GetQueuedBytes("admission"));
            using var excess = await server.Admission.AcquireAsync("admission", deadline.Token, 1);
            Assert.False(excess.IsAcquired);
            active.Dispose();
            using var response = await pending.WaitAsync(deadline.Token);
            Assert.Equal(0, server.Admission.GetQueuedBytes("admission"));
        }
        finally
        {
            deadline.Cancel();
            await ObserveCompletionAsync(pending);
        }
    }

    [Fact]
    public async Task QueueByteLimit_OnlyCountsWaiters_PreservesFifoAndIsolatesOtherDatabases()
    {
        using var admission = CreateAdmission(permitLimit: 1, queueLimit: 3, queueByteLimit: 10);
        using var active = await admission.AcquireAsync("orders", CancellationToken.None, long.MaxValue);
        Assert.True(active.IsAcquired);
        Assert.Equal(0, admission.GetQueuedBytes("orders"));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = admission.AcquireAsync("ORDERS", deadline.Token, 7).AsTask();
        var second = admission.AcquireAsync("orders", deadline.Token, 3).AsTask();
        Assert.Equal(10, admission.GetQueuedBytes("orders"));
        using var overflow = await admission.AcquireAsync("ORDERS", deadline.Token, long.MaxValue);
        using var unknown = await admission.AcquireAsync("orders", deadline.Token, null);
        Assert.False(overflow.IsAcquired);
        Assert.False(unknown.IsAcquired);
        Assert.Equal(2, admission.GetStatistics("orders")?.CurrentQueuedCount);

        using var cold = await admission.AcquireAsync("inventory", deadline.Token, null);
        Assert.True(cold.IsAcquired);
        var coldWait = admission.AcquireAsync("inventory", deadline.Token, 10).AsTask();
        Assert.Equal(10, admission.GetQueuedBytes("inventory"));
        cold.Dispose();
        using var coldNext = await coldWait.WaitAsync(deadline.Token);
        Assert.True(coldNext.IsAcquired);
        Assert.Equal(0, admission.GetQueuedBytes("inventory"));
        Assert.False(first.IsCompleted);
        active.Dispose();
        using var firstLease = await first.WaitAsync(deadline.Token);
        Assert.True(firstLease.IsAcquired);
        Assert.False(second.IsCompleted);
        Assert.Equal(3, admission.GetQueuedBytes("orders"));
        firstLease.Dispose();
        using var secondLease = await second.WaitAsync(deadline.Token);
        Assert.True(secondLease.IsAcquired);
        Assert.Equal(0, admission.GetQueuedBytes("orders"));
    }

    [Fact]
    public async Task QueueByteLimit_ReleasesOnCancellationTimeoutQueueFullAndShutdown()
    {
        using var admission = CreateAdmission(permitLimit: 1, queueLimit: 1, queueTimeoutMilliseconds: 300, queueByteLimit: 10);
        using var active = await admission.AcquireAsync("orders", CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var canceled = admission.AcquireAsync("orders", cancellation.Token, 6).AsTask();
        using var full = await admission.AcquireAsync("orders", CancellationToken.None, 4);
        Assert.False(full.IsAcquired);
        Assert.Equal(6, admission.GetQueuedBytes("orders"));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await canceled.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, admission.GetQueuedBytes("orders"));
        await WaitForQueueCountAsync(admission, "orders", expectedCount: 0);

        using var timeout = await admission.AcquireAsync("orders", CancellationToken.None, 10)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(SqlHttpRequestAdmission.IsQueueTimeout(timeout));
        Assert.Equal(0, admission.GetQueuedBytes("orders"));
        await WaitForQueueCountAsync(admission, "orders", expectedCount: 0);
        var shutdown = admission.AcquireAsync("orders", CancellationToken.None, 10).AsTask();
        Assert.Equal(10, admission.GetQueuedBytes("orders"));
        admission.Dispose();
        using var dropped = await shutdown.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(dropped.IsAcquired);
        Assert.Equal(0, admission.GetQueuedBytes("orders"));
    }

    [Fact]
    public async Task QueueByteLimit_RejectsNegativeSizesAndHonorsPreCancellation()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateAdmission(1, 1, queueByteLimit: -1));
        using var admission = CreateAdmission(1, 1, queueByteLimit: 1);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await admission.AcquireAsync("orders", CancellationToken.None, -1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await admission.AcquireAsync("orders", new CancellationToken(canceled: true), 2));
        using var active = await admission.AcquireAsync("orders", CancellationToken.None, 0);
        Assert.True(active.IsAcquired);
        Assert.Equal(0, admission.GetQueuedBytes("orders"));
    }

    [Theory]
    [InlineData("/v1/db/admission/sql")]
    [InlineData("/v1/db/admission/sql/batch")]
    public async Task QueueByteLimit_RejectsRestBeforeReadingOversizedOrChunkedBody(string path)
    {
        await using var server = await AdmissionTestServer.StartAsync(1, 2, queueByteLimit: 10);
        using var active = await server.Admission.AcquireAsync("admission", CancellationToken.None);
        string tooLarge = await SendHeadersWithoutBodyAsync(server.Client.BaseAddress!, path, 11);
        string chunked = await SendHeadersWithoutBodyAsync(server.Client.BaseAddress!, path, null);
        Assert.StartsWith("HTTP/1.1 503", tooLarge, StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 503", chunked, StringComparison.Ordinal);
        Assert.Equal(0, server.Admission.GetQueuedBytes("admission"));
    }

    [Fact]
    public async Task QueueByteLimit_RestAndFrameShareTheSamePayloadBudget()
    {
        const string sql = "SHOW MEASUREMENTS";
        const string body = "{\"sql\":\"SHOW MEASUREMENTS\"}";
        int bodyBytes = Encoding.UTF8.GetByteCount(body);
        await using var server = await AdmissionTestServer.StartAsync(1, 2, queueByteLimit: bodyBytes);
        using var active = await server.Admission.AcquireAsync("admission", CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = CreateRequest("/v1/db/admission/sql", new TrackingJsonContent(body));
        var pending = server.Client.SendAsync(request, deadline.Token);
        try
        {
            await WaitForQueueCountAsync(server.Admission, "admission", expectedCount: 1);
            Assert.Equal(bodyBytes, server.Admission.GetQueuedBytes("admission"));
            using var frame = await PostSqlFrameAsync(server.FrameClient, 75, "admission", sql, deadline.Token);
            var buffer = new ReadOnlySequence<byte>(await frame.Content.ReadAsByteArrayAsync(deadline.Token));
            Assert.True(FrameCodec.TryReadFrame(ref buffer, out FrameHeader header, out ReadOnlySequence<byte> payload));
            Assert.True(header.IsError);
            Assert.Equal("sql_overloaded", FrameCodec.ReadErrorPayload(payload.ToArray()).Item1);
            active.Dispose();
            using var response = await pending.WaitAsync(deadline.Token);
            Assert.NotEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(0, server.Admission.GetQueuedBytes("admission"));
        }
        finally
        {
            deadline.Cancel();
            await ObserveCompletionAsync(pending);
        }
    }

    [Fact]
    public async Task AcquireAsync_EnforcesHardPermitAndQueueLimitsPerDatabase()
    {
        using var admission = CreateAdmission(permitLimit: 2, queueLimit: 2);
        RateLimitLease? first = await admission.AcquireAsync("orders", CancellationToken.None);
        RateLimitLease? second = await admission.AcquireAsync("ORDERS", CancellationToken.None);
        RateLimitLease? third = null;
        RateLimitLease? fourth = null;

        try
        {
            Assert.True(first.IsAcquired);
            Assert.True(second.IsAcquired);

            Task<RateLimitLease> thirdTask = admission.AcquireAsync("orders", CancellationToken.None).AsTask();
            Task<RateLimitLease> fourthTask = admission.AcquireAsync("orders", CancellationToken.None).AsTask();
            Assert.False(thirdTask.IsCompleted);
            Assert.False(fourthTask.IsCompleted);

            using RateLimitLease rejected = await admission.AcquireAsync("orders", CancellationToken.None);
            Assert.False(rejected.IsAcquired);

            using RateLimitLease otherDatabase = await admission.AcquireAsync("inventory", CancellationToken.None);
            Assert.True(otherDatabase.IsAcquired);

            first.Dispose();
            first = null;
            third = await thirdTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(third.IsAcquired);
            Assert.False(fourthTask.IsCompleted);

            second.Dispose();
            second = null;
            fourth = await fourthTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(fourth.IsAcquired);
        }
        finally
        {
            first?.Dispose();
            second?.Dispose();
            third?.Dispose();
            fourth?.Dispose();
        }
    }

    [Fact]
    public async Task AcquireAsync_CanceledWaitLeavesQueueReusableAndCompletionReleasesPermit()
    {
        using var admission = CreateAdmission(permitLimit: 1, queueLimit: 1);
        RateLimitLease? active = await admission.AcquireAsync("orders", CancellationToken.None);
        RateLimitLease? replacement = null;

        try
        {
            using var cancellation = new CancellationTokenSource();
            Task<RateLimitLease> canceledWait = admission.AcquireAsync("orders", cancellation.Token).AsTask();
            Assert.False(canceledWait.IsCompleted);

            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await canceledWait);

            Task<RateLimitLease> replacementTask = admission.AcquireAsync("orders", CancellationToken.None).AsTask();
            Assert.False(replacementTask.IsCompleted);

            active.Dispose();
            active = null;
            replacement = await replacementTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(replacement.IsAcquired);
        }
        finally
        {
            active?.Dispose();
            replacement?.Dispose();
        }
    }

    [Fact]
    public async Task AcquireAsync_QueueTimeoutReturnsOverloadAndLeavesQueueReusable()
    {
        using var admission = CreateAdmission(permitLimit: 1, queueLimit: 1, queueTimeoutMilliseconds: 50);
        using RateLimitLease active = await admission.AcquireAsync("orders", CancellationToken.None);
        using RateLimitLease timedOut = await admission.AcquireAsync("orders", CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(timedOut.IsAcquired);
        // 限流器先完成取消的等待任务，再扣减队列计数。
        using var cleanupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        for (int attempt = 0; attempt < 100 && admission.GetStatistics("orders")?.CurrentQueuedCount != 0; attempt++)
            await Task.Delay(TimeSpan.FromMilliseconds(10), cleanupDeadline.Token);
        Assert.Equal(0, admission.GetStatistics("orders")?.CurrentQueuedCount);
        active.Dispose();
        using RateLimitLease replacement = await admission.AcquireAsync("orders", CancellationToken.None);
        Assert.True(replacement.IsAcquired);
    }

    [Fact]
    public async Task AcquireAsync_CancellationWinsOverQueueTimeout_AndRecordsBoundedOutcome()
    {
        using var admission = CreateAdmission(permitLimit: 1, queueLimit: 1, queueTimeoutMilliseconds: 500);
        using RateLimitLease active = await admission.AcquireAsync("orders", CancellationToken.None);
        var outcomes = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        ListenForAdmissionOutcomes(listener, outcomes);

        using var cancellation = new CancellationTokenSource();
        Task<RateLimitLease> waiting = admission.AcquireAsync("orders", cancellation.Token).AsTask();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, admission.GetStatistics("orders")?.CurrentQueuedCount);
        Assert.Contains("canceled", outcomes);
    }

    [Fact]
    public async Task AcquireAsync_DisposedLimiter_PropagatesFaultAndRecordsFaultedOutcome()
    {
        var admission = CreateAdmission(permitLimit: 1, queueLimit: 1);
        admission.Dispose();
        var outcomes = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        ListenForAdmissionOutcomes(listener, outcomes);

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await admission.AcquireAsync("orders", CancellationToken.None));
        Assert.Contains("faulted", outcomes);
    }

    private static void ListenForAdmissionOutcomes(MeterListener listener, ConcurrentBag<string> outcomes)
    {
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Name is "sonnetdb.sql.admission.outcomes")
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, state) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "outcome")
                    outcomes.Add(tag.Value?.ToString() ?? string.Empty);
        });
        listener.Start();
    }

    [Theory]
    [InlineData(0, "过程执行准入队列已满。")]
    [InlineData(1, "等待过程执行准入超时。")]
    public async Task ProcedureOverload_DistinguishesQueueFullFromTimeout(int queueLimit, string expectedMessage)
    {
        await using var server = await AdmissionTestServer.StartAsync(permitLimit: 1, queueLimit: queueLimit, queueTimeoutMilliseconds: 100);
        using RateLimitLease active = await server.Admission.AcquireAsync("admission", CancellationToken.None);
        Assert.True(active.IsAcquired);
        byte[] payload = SqlProcedureFrameCodec.EncodeRequestPayload("admission", "unreachable", "", []);
        using var request = CreateRequest("/v1/db/admission/sql/procedure",
            new TrackingJsonContent("{\"version\":1,\"payload\":\"" + Convert.ToBase64String(payload) + "\"}"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await server.Client.SendAsync(request, deadline.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(deadline.Token));
        Assert.Equal("sql_overloaded", json.RootElement.GetProperty("error").GetString());
        Assert.Equal(expectedMessage, json.RootElement.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("/v1/db/admission/sql", "{\"sql\":\"SHOW MEASUREMENTS\"}")]
    [InlineData("/v1/db/admission/sql/batch", "{\"statements\":[{\"sql\":\"SHOW MEASUREMENTS\"}]}")]
    public async Task Overload_IsRejectedBeforeRequestBodyIsRead(string path, string payload)
    {
        await using var server = await AdmissionTestServer.StartAsync(permitLimit: 1, queueLimit: 1);
        RateLimitLease? activeLease = await server.Admission.AcquireAsync("admission", CancellationToken.None);
        Task<RateLimitLease> queuedLeaseTask = server.Admission
            .AcquireAsync("admission", CancellationToken.None)
            .AsTask();
        RateLimitLease? queuedLease = null;

        try
        {
            Assert.True(activeLease.IsAcquired);
            Assert.False(queuedLeaseTask.IsCompleted);

            string responseHeaders = await SendHeadersWithoutBodyAsync(
                server.Client.BaseAddress!,
                path,
                Encoding.UTF8.GetByteCount(payload));

            Assert.StartsWith("HTTP/1.1 503", responseHeaders, StringComparison.Ordinal);
            Assert.Contains("Retry-After: 1\r\n", responseHeaders, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            activeLease.Dispose();
            activeLease = null;
            queuedLease = await queuedLeaseTask.WaitAsync(TimeSpan.FromSeconds(5));
            queuedLease.Dispose();
        }
    }

    [Fact]
    public async Task CompletedActiveRequest_ReleasesPermitForQueuedRequest()
    {
        const string path = "/v1/db/admission/sql";
        const string payload = "{\"sql\":\"SHOW MEASUREMENTS\"}";
        await using var server = await AdmissionTestServer.StartAsync(permitLimit: 1, queueLimit: 1);
        var activeBody = new GatedJsonContent(payload);
        var queuedBody = new TrackingJsonContent(payload);
        using var activeRequest = CreateRequest(path, activeBody);
        using var queuedRequest = CreateRequest(path, queuedBody);

        Task<HttpResponseMessage> activeTask = server.Client.SendAsync(
            activeRequest,
            HttpCompletionOption.ResponseHeadersRead);
        Task<HttpResponseMessage>? queuedTask = null;

        try
        {
            await activeBody.SerializationStarted.WaitAsync(TimeSpan.FromSeconds(10));
            queuedTask = server.Client.SendAsync(queuedRequest, HttpCompletionOption.ResponseHeadersRead);
            await Task.Delay(100);
            Assert.False(queuedBody.SerializeCalled);

            activeBody.Release();
            using HttpResponseMessage activeResponse = await activeTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotEqual(HttpStatusCode.ServiceUnavailable, activeResponse.StatusCode);

            await queuedBody.SerializationStarted.WaitAsync(TimeSpan.FromSeconds(10));
            using HttpResponseMessage queuedResponse = await queuedTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotEqual(HttpStatusCode.ServiceUnavailable, queuedResponse.StatusCode);
        }
        finally
        {
            activeBody.Release();
            await ObserveCompletionAsync(activeTask);
            if (queuedTask is not null)
                await ObserveCompletionAsync(queuedTask);
        }
    }

    [Fact]
    public async Task CanceledActiveRequest_ReleasesPermitForQueuedRequest()
    {
        const string path = "/v1/db/admission/sql";
        const string payload = "{\"sql\":\"SHOW MEASUREMENTS\"}";
        await using var server = await AdmissionTestServer.StartAsync(permitLimit: 1, queueLimit: 1);
        var activeBody = new GatedJsonContent(payload);
        var queuedBody = new TrackingJsonContent(payload);
        using var activeRequest = CreateRequest(path, activeBody);
        using var queuedRequest = CreateRequest(path, queuedBody);
        using var activeCancellation = new CancellationTokenSource();

        Task<HttpResponseMessage> activeTask = server.Client.SendAsync(
            activeRequest,
            HttpCompletionOption.ResponseHeadersRead,
            activeCancellation.Token);
        Task<HttpResponseMessage>? queuedTask = null;

        try
        {
            await activeBody.SerializationStarted.WaitAsync(TimeSpan.FromSeconds(10));
            queuedTask = server.Client.SendAsync(queuedRequest, HttpCompletionOption.ResponseHeadersRead);
            await Task.Delay(100);
            Assert.False(queuedBody.SerializeCalled);

            activeCancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await activeTask.WaitAsync(TimeSpan.FromSeconds(10)));

            await queuedBody.SerializationStarted.WaitAsync(TimeSpan.FromSeconds(10));
            using HttpResponseMessage queuedResponse = await queuedTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotEqual(HttpStatusCode.ServiceUnavailable, queuedResponse.StatusCode);
        }
        finally
        {
            activeBody.Release();
            await ObserveCompletionAsync(activeTask);
            if (queuedTask is not null)
                await ObserveCompletionAsync(queuedTask);
        }
    }

    [Fact]
    public async Task RestPermitAndQueue_AreSharedWithFrameSql_AndOverloadSkipsParsing()
    {
        const string restPath = "/v1/db/admission/sql";
        const string restPayload = "{\"sql\":\"SHOW MEASUREMENTS\"}";
        await using var server = await AdmissionTestServer.StartAsync(permitLimit: 1, queueLimit: 1);
        var activeBody = new GatedJsonContent(restPayload);
        var queuedBody = new TrackingJsonContent(restPayload);
        using var activeRequest = CreateRequest(restPath, activeBody);
        using var queuedRequest = CreateRequest(restPath, queuedBody);
        Task<HttpResponseMessage> activeTask = server.Client.SendAsync(
            activeRequest,
            HttpCompletionOption.ResponseHeadersRead);
        Task<HttpResponseMessage>? queuedTask = null;

        try
        {
            await activeBody.SerializationStarted.WaitAsync(TimeSpan.FromSeconds(10));
            queuedTask = server.Client.SendAsync(queuedRequest, HttpCompletionOption.ResponseHeadersRead);
            await WaitForQueueCountAsync(server.Admission, "admission", expectedCount: 1);

            const uint streamId = 73;
            using HttpResponseMessage frameResponse = await PostSqlFrameAsync(
                server.FrameClient,
                streamId,
                "admission",
                "THIS IS DELIBERATELY NOT VALID SQL");

            Assert.Equal(HttpStatusCode.OK, frameResponse.StatusCode);
            Assert.Equal(HttpVersion.Version20, frameResponse.Version);
            Assert.True(frameResponse.Headers.TryGetValues("Retry-After", out var retryAfterValues));
            Assert.Equal("1", Assert.Single(retryAfterValues));

            byte[] responseBody = await frameResponse.Content.ReadAsByteArrayAsync();
            var buffer = new ReadOnlySequence<byte>(responseBody);
            Assert.True(FrameCodec.TryReadFrame(ref buffer, out FrameHeader header, out ReadOnlySequence<byte> payload));
            Assert.Equal(0, buffer.Length);
            Assert.Equal((byte)FrameService.Sql, header.Service);
            Assert.Equal((byte)SqlFrameOp.Query, header.Op);
            Assert.Equal(streamId, header.StreamId);
            Assert.True(header.IsResponse);
            Assert.True(header.IsError);
            (string code, _) = FrameCodec.ReadErrorPayload(payload.ToArray());
            Assert.Equal("sql_overloaded", code);

            activeBody.Release();
            using HttpResponseMessage activeResponse = await activeTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotEqual(HttpStatusCode.ServiceUnavailable, activeResponse.StatusCode);
            using HttpResponseMessage queuedResponse = await queuedTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotEqual(HttpStatusCode.ServiceUnavailable, queuedResponse.StatusCode);
        }
        finally
        {
            activeBody.Release();
            await ObserveCompletionAsync(activeTask);
            if (queuedTask is not null)
                await ObserveCompletionAsync(queuedTask);
        }
    }

    [Fact]
    public async Task CanceledQueuedFrameSql_RemovesItsSharedQueueEntry()
    {
        await using var server = await AdmissionTestServer.StartAsync(permitLimit: 1, queueLimit: 1);
        RateLimitLease? activeLease = await server.Admission.AcquireAsync("admission", CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        Task<HttpResponseMessage> frameTask = PostSqlFrameAsync(
            server.FrameClient,
            streamId: 74,
            database: "admission",
            sql: "SHOW MEASUREMENTS",
            cancellation.Token);

        try
        {
            Assert.True(activeLease.IsAcquired);
            await WaitForQueueCountAsync(server.Admission, "admission", expectedCount: 1);

            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await frameTask.WaitAsync(TimeSpan.FromSeconds(10)));
            await WaitForQueueCountAsync(server.Admission, "admission", expectedCount: 0);

            activeLease.Dispose();
            activeLease = null;
            using RateLimitLease replacement = await server.Admission.AcquireAsync(
                "admission",
                CancellationToken.None);
            Assert.True(replacement.IsAcquired);
        }
        finally
        {
            cancellation.Cancel();
            activeLease?.Dispose();
            await ObserveCompletionAsync(frameTask);
        }
    }

    private static SqlHttpRequestAdmission CreateAdmission(
        int permitLimit,
        int queueLimit,
        int queueTimeoutMilliseconds = 30_000,
        long queueByteLimit = 0,
        int globalQueueLimit = 0,
        long globalQueueByteLimit = 0)
        => new(Options.Create(new ServerOptions
        {
            SqlHttpAdmission = new SqlHttpAdmissionOptions
            {
                PermitLimit = permitLimit,
                QueueLimit = queueLimit,
                QueueTimeoutMilliseconds = queueTimeoutMilliseconds,
                QueueByteLimit = queueByteLimit,
                GlobalQueueLimit = globalQueueLimit,
                GlobalQueueByteLimit = globalQueueByteLimit,
            },
        }));

    private static HttpRequestMessage CreateRequest(string path, HttpContent content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = content,
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.ExpectContinue = true;
        return request;
    }

    private static async Task<HttpResponseMessage> PostSqlFrameAsync(
        HttpClient client,
        uint streamId,
        string database,
        string sql,
        CancellationToken cancellationToken = default)
    {
        var writer = new ArrayBufferWriter<byte>();
        SqlFrameCodec.EncodeQueryRequest(writer, streamId, database, sql, parameters: null);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/frame")
        {
            Content = new ByteArrayContent(writer.WrittenMemory.ToArray()),
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(FrameEndpointHandler.ContentType);
        return await client.SendAsync(request, cancellationToken);
    }

    private static async Task WaitForQueueCountAsync(
        SqlHttpRequestAdmission admission,
        string database,
        long expectedCount)
    {
        for (int attempt = 0; attempt < 500; attempt++)
        {
            if (admission.GetStatistics(database)?.CurrentQueuedCount == expectedCount)
                return;
            await Task.Delay(10);
        }

        long? actual = admission.GetStatistics(database)?.CurrentQueuedCount;
        throw new TimeoutException($"等待 SQL 准入队列长度 {expectedCount} 超时，实际 {actual?.ToString() ?? "<null>"}。");
    }

    private static async Task<string> SendHeadersWithoutBodyAsync(Uri baseAddress, string path, int? contentLength)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(baseAddress.Host, baseAddress.Port).WaitAsync(TimeSpan.FromSeconds(5));
        await using NetworkStream stream = client.GetStream();
        string requestHeaders =
            $"POST {path} HTTP/1.1\r\n" +
            $"Host: {baseAddress.Host}:{baseAddress.Port}\r\n" +
            $"Authorization: Bearer {AdmissionTestServer.AdminToken}\r\n" +
            "Content-Type: application/json\r\n" +
            (contentLength.HasValue ? $"Content-Length: {contentLength}\r\n" : "Transfer-Encoding: chunked\r\n") +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(requestHeaders));
        await stream.FlushAsync();

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var response = new StringBuilder();
        byte[] buffer = new byte[1024];
        for (int attempt = 0; attempt < 64 && !response.ToString().Contains("\r\n\r\n", StringComparison.Ordinal); attempt++)
        {
            int read = await stream.ReadAsync(buffer, cancellation.Token);
            if (read == 0)
                break;
            response.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        return response.ToString();
    }

    private static async Task ObserveCompletionAsync(Task<HttpResponseMessage> responseTask)
    {
        try
        {
            using HttpResponseMessage response = await responseTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or TimeoutException)
        {
            // Cleanup path: the assertions above already cover the expected result.
        }
    }

    private sealed class AdmissionTestServer : IAsyncDisposable
    {
        internal const string AdminToken = "sql-admission-admin";
        private readonly WebApplication _app;
        private readonly string _dataRoot;

        private AdmissionTestServer(
            WebApplication app,
            string dataRoot,
            HttpClient client,
            HttpClient frameClient,
            SqlHttpRequestAdmission admission)
        {
            _app = app;
            _dataRoot = dataRoot;
            Client = client;
            FrameClient = frameClient;
            Admission = admission;
        }

        public HttpClient Client { get; }

        public HttpClient FrameClient { get; }

        public SqlHttpRequestAdmission Admission { get; }

        internal IServiceProvider Services => _app.Services;

        public static async Task<AdmissionTestServer> StartAsync(
            int permitLimit, int queueLimit, int queueTimeoutMilliseconds = 30_000, long queueByteLimit = 0)
        {
            string dataRoot = Path.Combine(Path.GetTempPath(), "sonnetdb-sql-admission-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dataRoot);
            var options = new ServerOptions
            {
                DataRoot = dataRoot,
                AutoLoadExistingDatabases = false,
                Tokens = new Dictionary<string, string>
                {
                    [AdminToken] = ServerRoles.Admin,
                },
                SqlHttpAdmission = new SqlHttpAdmissionOptions
                {
                    PermitLimit = permitLimit,
                    QueueLimit = queueLimit,
                    QueueTimeoutMilliseconds = queueTimeoutMilliseconds,
                    QueueByteLimit = queueByteLimit,
                },
            };

            WebApplication app = TestServerHost.Build(options, extraArgs:
            [
                "--Kestrel:Endpoints:FrameH2:Url=http://127.0.0.1:0",
                "--Kestrel:Endpoints:FrameH2:Protocols=Http2",
            ]);
            Assert.True(app.Services.GetRequiredService<TsdbRegistry>().TryCreate("admission", out _));
            await app.StartAsync();

            var addresses = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()
                ?? throw new InvalidOperationException("Kestrel 未暴露监听地址。");
            string? http11Address = null;
            string? frameHttp2Address = null;
            foreach (string address in addresses.Addresses)
            {
                if (await ProbeIsHttp11Async(address))
                    http11Address = address;
                else
                    frameHttp2Address = address;
            }
            if (http11Address is null || frameHttp2Address is null)
                throw new InvalidOperationException("未能区分 SQL admission 测试的 HTTP/1.1 与 h2c 端口。");

            var handler = new SocketsHttpHandler
            {
                Expect100ContinueTimeout = TimeSpan.FromSeconds(30),
            };
            var client = new HttpClient(handler)
            {
                BaseAddress = new Uri(http11Address),
                Timeout = Timeout.InfiniteTimeSpan,
            };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AdminToken);
            var frameClient = new HttpClient
            {
                BaseAddress = new Uri(frameHttp2Address),
                Timeout = Timeout.InfiniteTimeSpan,
            };
            frameClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AdminToken);
            return new AdmissionTestServer(
                app,
                dataRoot,
                client,
                frameClient,
                app.Services.GetRequiredService<SqlHttpRequestAdmission>());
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
                using HttpResponseMessage response = await client.SendAsync(request);
                return response.IsSuccessStatusCode;
            }
            catch (HttpRequestException)
            {
                return false;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            FrameClient.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            try
            {
                if (Directory.Exists(_dataRoot))
                    Directory.Delete(_dataRoot, recursive: true);
            }
            catch
            {
                // best effort cleanup for test data
            }
        }
    }

    private class TrackingJsonContent : HttpContent
    {
        private readonly byte[] _payload;
        private int _serializeCalled;

        public TrackingJsonContent(string payload)
        {
            _payload = Encoding.UTF8.GetBytes(payload);
            Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        public bool SerializeCalled => Volatile.Read(ref _serializeCalled) != 0;

        public Task SerializationStarted => _serializationStarted.Task;

        private readonly TaskCompletionSource _serializationStarted = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken)
        {
            Interlocked.Exchange(ref _serializeCalled, 1);
            _serializationStarted.TrySetResult();
            await WritePayloadAsync(stream, cancellationToken);
        }

        protected virtual ValueTask WritePayloadAsync(Stream stream, CancellationToken cancellationToken)
            => stream.WriteAsync(_payload, cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = _payload.Length;
            return true;
        }
    }

    private sealed class GatedJsonContent(string payload) : TrackingJsonContent(payload)
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        protected override async ValueTask WritePayloadAsync(Stream stream, CancellationToken cancellationToken)
        {
            await _release.Task.WaitAsync(cancellationToken);
            await base.WritePayloadAsync(stream, cancellationToken);
        }
    }

}
