using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SonnetDB.Configuration;
using SonnetDB.Hosting;
using Xunit;

namespace SonnetDB.Tests;

/// <summary>覆盖 SQL 准入排空期限、排队撤回、活动租约和宿主关闭的边界。</summary>
public sealed class SqlHttpAdmissionDrainTests
{
    /// <summary>每行等待者配额必须显式开启，拒绝负数及超出管理器总容量的值。</summary>
    [Fact]
    public void MaxWaitersPerRow_BindsAndRejectsOutOfRangeValues()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        const string key = "SonnetDBServer:SqlExecution:MaxWaitersPerRow";
        Assert.Equal(0, ServerOptionsBinder.Bind(config).SqlExecution.MaxWaitersPerRow);
        config[key] = "1";
        Assert.Equal(1, ServerOptionsBinder.Bind(config).SqlExecution.MaxWaitersPerRow);
        config[key] = "1024";
        Assert.Equal(1_024, ServerOptionsBinder.Bind(config).SqlExecution.MaxWaitersPerRow);
        config[key] = "-1";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
        config[key] = "1025";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
    }

    /// <summary>默认关闭，允许配置最短和最长期限，拒绝越界配置。</summary>
    [Fact]
    public void DrainTimeout_BindsAndRejectsOutOfRangeValues()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        const string key = "SonnetDBServer:SqlHttpAdmission:DrainTimeoutMilliseconds";
        Assert.Equal(0, ServerOptionsBinder.Bind(config).SqlHttpAdmission.DrainTimeoutMilliseconds);
        config[key] = "1";
        Assert.Equal(1, ServerOptionsBinder.Bind(config).SqlHttpAdmission.DrainTimeoutMilliseconds);
        config[key] = "300000";
        Assert.Equal(300_000, ServerOptionsBinder.Bind(config).SqlHttpAdmission.DrainTimeoutMilliseconds);
        config[key] = "-1";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
        config[key] = "300001";
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerOptionsBinder.Bind(config));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateAdmission(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateAdmission(300_001));
    }

    /// <summary>关闭选项时保留原先的队列与租约行为。</summary>
    [Fact]
    public async Task DrainDisabled_DoesNotRejectOrEvictWaiters()
    {
        using var admission = CreateAdmission(0);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var active = await admission.AcquireAsync("orders", deadline.Token, 1);
        var waiting = admission.AcquireAsync("orders", deadline.Token, 4).AsTask();
        await admission.DrainAsync(deadline.Token);
        Assert.False(waiting.IsCompleted);
        active.Dispose();
        using var resumed = await waiting.WaitAsync(deadline.Token);
        Assert.True(resumed.IsAcquired);
    }

    /// <summary>停机立即拒绝新请求、撤回等待者，所有数据库的活动租约各归还一次才完成。</summary>
    [Fact]
    public async Task Stopping_RejectsWaitersAndNewRequestsAndDrainsAcrossDatabases()
    {
        using var admission = CreateAdmission(30_000);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var first = await admission.AcquireAsync("orders", deadline.Token, 1);
        using var second = await admission.AcquireAsync("sales", deadline.Token, 1);
        var pending = admission.AcquireAsync("ORDERS", deadline.Token, 10).AsTask();
        Assert.Equal(10, admission.GlobalQueuedBytes);
        Assert.Equal(1, admission.GlobalQueuedCount);

        var hook = new SqlHttpAdmissionShutdownHook(admission, NullLogger<SqlHttpAdmissionShutdownHook>.Instance);
        Task stopping = hook.StoppingAsync(deadline.Token);
        using var rejected = await pending.WaitAsync(deadline.Token);
        Assert.False(rejected.IsAcquired);
        Assert.False(SqlHttpRequestAdmission.IsQueueTimeout(rejected));
        Assert.Equal(0, admission.GlobalQueuedBytes);
        Assert.Equal(0, admission.GlobalQueuedCount);
        Assert.Equal(0, admission.GetQueuedBytes("orders"));
        using var newcomer = await admission.AcquireAsync("inventory", deadline.Token);
        Assert.False(newcomer.IsAcquired);
        Assert.False(SqlHttpRequestAdmission.IsQueueTimeout(newcomer));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await admission.AcquireAsync("orders", new CancellationToken(canceled: true)));
        Assert.False(stopping.IsCompleted);
        first.Dispose();
        first.Dispose();
        Assert.False(stopping.IsCompleted);
        second.Dispose();
        await stopping.WaitAsync(deadline.Token);
        await admission.DrainAsync(deadline.Token);
        using var closed = await admission.AcquireAsync("orders", deadline.Token);
        Assert.False(closed.IsAcquired);
    }

    /// <summary>超时和宿主取消只结束等待，保持活动许可，禁止重新开放准入。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DrainDeadline_DoesNotRevokeAnActiveLeaseOrReopenAdmission(bool cancel)
    {
        using var admission = CreateAdmission(cancel ? 30_000 : 50);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var active = await admission.AcquireAsync("orders", deadline.Token, 1);
        using var host = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        Task stopping = admission.DrainAsync(host.Token);
        if (cancel)
        {
            host.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopping);
        }
        else
        {
            await Assert.ThrowsAsync<TimeoutException>(() => stopping);
        }

        Assert.Equal(0, admission.GetStatistics("orders")?.CurrentAvailablePermits);
        using var rejected = await admission.AcquireAsync("inventory", deadline.Token);
        Assert.False(rejected.IsAcquired);
        active.Dispose();
        Assert.Equal(1, admission.GetStatistics("orders")?.CurrentAvailablePermits);
        await admission.DrainAsync(deadline.Token);
    }

    private static SqlHttpRequestAdmission CreateAdmission(int drainTimeoutMilliseconds)
        => new(Options.Create(new ServerOptions
        {
            SqlHttpAdmission = new SqlHttpAdmissionOptions
            {
                PermitLimit = 1,
                QueueLimit = 1,
                QueueByteLimit = 10,
                GlobalQueueLimit = 2,
                GlobalQueueByteLimit = 20,
                DrainTimeoutMilliseconds = drainTimeoutMilliseconds,
            },
        }));
}
