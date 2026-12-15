using System.Text;
using SonnetDB.Data.Mq;
using Xunit;

namespace SonnetDB.Core.Tests.Mq;

/// <summary>
/// 高层 MQ builder、预取、确认和 drain 回归。
/// </summary>
public sealed class SndbMqHighLevelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sndb-mq-high-level-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Consumer_ManualAck_UsesBoundedPrefetchAndResumesAfterAck()
    {
        using var client = new SndbMqClient($"Data Source={_root};Mode=Embedded");
        await client.PublishManyAsync("events.high", [
            new SndbMqPublishEntry(Encoding.UTF8.GetBytes("a")),
            new SndbMqPublishEntry(Encoding.UTF8.GetBytes("b")),
            new SndbMqPublishEntry(Encoding.UTF8.GetBytes("c")),
        ]);

        await using var consumer = client.Consumer("events.high", "workers")
            .Prefetch(2)
            .ManualAck()
            .PollInterval(TimeSpan.Zero)
            .Build();
        await using var enumerator = consumer.PullAsync().GetAsyncEnumerator();

        Assert.True(await enumerator.MoveNextAsync());
        SndbMqDelivery first = enumerator.Current;
        Assert.Equal("a", Encoding.UTF8.GetString(first.Payload));
        Assert.True(await enumerator.MoveNextAsync());
        SndbMqDelivery second = enumerator.Current;
        Assert.Equal("b", Encoding.UTF8.GetString(second.Payload));

        await first.AckAsync();
        await second.AckAsync();
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal("c", Encoding.UTF8.GetString(enumerator.Current.Payload));
        await enumerator.Current.AckAsync();
    }

    /// <summary>首条消息尚未确认时退出，登记过的消费组在其它组确认并重开后仍能回放。</summary>
    [Fact]
    public async Task RegisteredGroupProtectsFirstUnacknowledgedDelivery()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        string connection = $"Data Source={_root};Mode=Embedded";
        using (var client = new SndbMqClient(connection))
        {
            await client.PublishAsync("events", [42], cancellationToken: token);
            using var consumer = client.Consumer("events", "slow").EnsureGroup().ManualAck().Build();
            await using var reader = consumer.PullAsync(token).GetAsyncEnumerator();
            Assert.True(await reader.MoveNextAsync());
            Assert.Equal(0, (await client.GetStatsAsync("events", token)).ConsumerOffsets["slow"]);
            Assert.Equal(1, await client.AckAsync("events", "fast", 0, token));
        }
        using var reopened = new SndbMqClient(connection);
        Assert.Equal(0, Assert.Single(await reopened.PullAsync("events", "slow", 2, token)).Offset);
        Assert.Empty(await reopened.PullAsync("events", "fast", 2, token));
        Assert.Equal(1, await reopened.AckAsync("events", "slow", 0, token));
        Assert.Equal(1, await reopened.EnsureConsumerGroupAsync("events", "slow", token));
    }

    [Fact]
    public async Task Consumer_AutoAck_AdvancesGroupBeforeYield()
    {
        using var client = new SndbMqClient($"Data Source={_root};Mode=Embedded");
        await client.PublishAsync("events.auto", [1]);

        await using var consumer = client.Consumer("events.auto", "workers")
            .AutoAck()
            .PollInterval(TimeSpan.Zero)
            .Build();
        await using var enumerator = consumer.PushAsync().GetAsyncEnumerator();

        Assert.True(await enumerator.MoveNextAsync());
        Assert.True(enumerator.Current.IsAcknowledged);
        Assert.False((await client.GetStatsAsync("events.auto")).ConsumerOffsets.TryGetValue("workers", out var next) && next == 0);
        await consumer.DrainAsync();
        Assert.False(await enumerator.MoveNextAsync());
    }

    [Fact]
    public async Task Consumer_ManualNack_RedeliversSameMessage()
    {
        using var client = new SndbMqClient($"Data Source={_root};Mode=Embedded");
        await client.PublishAsync("events.nack", [1]);

        await using var consumer = client.Consumer("events.nack", "workers")
            .ManualAck()
            .PollInterval(TimeSpan.Zero)
            .Build();
        await using var enumerator = consumer.PullAsync().GetAsyncEnumerator();

        Assert.True(await enumerator.MoveNextAsync());
        SndbMqDelivery first = enumerator.Current;
        SndbMqNackResult nack = await first.NackAsync("retry");
        Assert.False(nack.DeadLettered);
        Assert.True(first.IsAcknowledged);
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(first.Offset, enumerator.Current.Offset);
        await enumerator.Current.AckAsync();
    }

    /// <summary>拒绝预取首条后，后续旧投递不能跨过待重投的消息。</summary>
    [Fact]
    public async Task NackInvalidatesPrefetchedSuffixAndStaleDelivery()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var client = new SndbMqClient($"Data Source={_root};Mode=Embedded");
        await client.PublishManyAsync("events", [new(new byte[] { 1 }), new(new byte[] { 2 }), new(new byte[] { 3 })], token);
        using var consumer = client.Consumer("events", "g").Prefetch(3).ManualAck().Build();
        await using var reader = consumer.PullAsync(token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        var head = reader.Current;
        Assert.True(await reader.MoveNextAsync());
        var later = reader.Current;
        Assert.False((await head.NackAsync("retry", token)).DeadLettered);
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(0, reader.Current.Offset);
        Assert.Equal("1", reader.Current.Headers["x-delivery-attempt"]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => later.AckAsync(token));
        Assert.Equal(1, await reader.Current.AckAsync(token));
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(1, reader.Current.Offset);
    }

    /// <summary>取消及提前退出均丢弃本地预取，下次从服务端已确认位置重新拉取。</summary>
    [Fact]
    public async Task AbandonedEnumerationResumesFromLastConfirmedOffset()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var client = new SndbMqClient($"Data Source={_root};Mode=Embedded");
        await client.PublishManyAsync("events", [new(new byte[] { 1 }), new(new byte[] { 2 }), new(new byte[] { 3 })], deadline.Token);
        using var consumer = client.Consumer("events", "g").Prefetch(3).Build();
        SndbMqDelivery abandoned;
        await using (var reader = consumer.PullAsync(cancel.Token).GetAsyncEnumerator())
        {
            Assert.True(await reader.MoveNextAsync());
            await reader.Current.AckAsync(cancel.Token);
            Assert.True(await reader.MoveNextAsync());
            abandoned = reader.Current;
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.MoveNextAsync());
        }
        await using (var second = consumer.PullAsync(deadline.Token).GetAsyncEnumerator())
        {
            Assert.True(await second.MoveNextAsync());
            Assert.Equal(1, second.Current.Offset);
            await Assert.ThrowsAsync<InvalidOperationException>(() => abandoned.AckAsync(deadline.Token));
        }
        await using var third = consumer.PullAsync(deadline.Token).GetAsyncEnumerator();
        Assert.True(await third.MoveNextAsync());
        Assert.Equal(1, third.Current.Offset);
        Assert.Equal(2, await third.Current.AckAsync(deadline.Token));
    }

    [Fact]
    public async Task Producer_Drain_RejectsNewPublishAndWaitsForCurrentOperations()
    {
        using var client = new SndbMqClient($"Data Source={_root};Mode=Embedded");
        await using var producer = client.Producer("events.producer").MaxInFlight(1).Build();

        Assert.Equal(0, await producer.PublishAsync(new byte[] { 1 }));
        await producer.DrainAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => producer.PublishAsync(new byte[] { 2 }));
    }

    [Fact]
    public async Task Consumer_PreCanceled_DoesNotPull()
    {
        using var client = new SndbMqClient($"Data Source={_root};Mode=Embedded");
        await client.PublishAsync("events.cancel", [1]);

        await using var consumer = client.Consumer("events.cancel", "workers").Build();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await using var enumerator = consumer.PullAsync(canceled.Token).GetAsyncEnumerator();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await enumerator.MoveNextAsync());
    }

    [Fact]
    public async Task Consumer_Dispose_CancelsPendingEnumeration()
    {
        using var client = new SndbMqClient($"Data Source={_root};Mode=Embedded");
        await using var consumer = client.Consumer("events.dispose", "workers")
            .PollInterval(TimeSpan.FromSeconds(5))
            .Build();
        await using var enumerator = consumer.PullAsync().GetAsyncEnumerator();

        ValueTask<bool> pending = enumerator.MoveNextAsync();
        await Task.Delay(20);
        consumer.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
