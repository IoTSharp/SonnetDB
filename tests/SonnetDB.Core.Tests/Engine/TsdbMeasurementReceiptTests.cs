using SonnetDB.Engine;
using SonnetDB.Engine.Compaction;
using SonnetDB.Exceptions;
using SonnetDB.Query;
using Xunit;

namespace SonnetDB.Core.Tests.Engine;

/// <summary>验证回执与真实时序写入在异常、取消和目录重开后的对账行为。</summary>
public sealed class TsdbMeasurementReceiptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sndb-receipt-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _id = Guid.NewGuid();
    private static readonly byte[] Body = """
        {"points":[
          {"t":10,"tags":{"host":"a"},"fields":{"value":1.5}},
          {"tags":{"host":"a"},"fields":{"value":3.5}},
          {"t":20,"tags":{"host":"a"},"fields":{"value":2.5}}
        ]}
        """u8.ToArray();

    private Tsdb Open(bool sync = true, MeasurementReceiptPolicy? receiptPolicy = null) => Tsdb.Open(new TsdbOptions
    {
        RootDirectory = _root,
        SyncWalOnEveryWrite = sync,
        BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
        Compaction = new CompactionPolicy { Enabled = false },
        ReceiptPolicy = receiptPolicy ?? MeasurementReceiptPolicy.Default,
    });

    /// <summary>容量准入达到有界扫描上限时拒绝新 ID，确认并过期后保留不可重写身份。</summary>
    [Fact]
    public async Task ReceiptCapacity_RejectsNewBatchUntilAcknowledgedAndExpired()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var policy = new MeasurementReceiptPolicy { MaxLiveBatches = 1, MaxScanEntries = 32 };
        using var db = Open(receiptPolicy: policy);
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();
        byte[] body = "{\"points\":[{\"t\":1,\"fields\":{\"v\":1}}]}"u8.ToArray();
        Assert.Equal(1, (await db.WriteReceiptAsync(first, "cpu", body, deadline.Token)).Inserted);
        await Assert.ThrowsAsync<ReceiptCapacityExceededException>(() => db.WriteReceiptAsync(second, "cpu", body, deadline.Token));
        string digest = MeasurementReceipt.Hash(body);
        Assert.Equal(ReceiptDecision.Acknowledged, db.AcknowledgeReceipt(first, "cpu", digest, deadline.Token));
        db.ReceiptUtcNow = static () => DateTimeOffset.UtcNow.AddDays(2);
        Assert.Equal(ReceiptDecision.Expired, db.ExpireReceipt(first, TimeSpan.FromDays(1), apply: true, deadline.Token));
        Assert.True(db.FindReceipt(first, "cpu")?.Expired);
        await Assert.ThrowsAsync<ReceiptExpiredException>(() => db.WriteReceiptAsync(first, "cpu", body, deadline.Token));
        Assert.Equal(1, (await db.WriteReceiptAsync(second, "cpu", body, deadline.Token)).Inserted);
    }

    /// <summary>第二个有效点写入前失败或取消，重开后即使已看见前缀也不能自动补写。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedAfterPrefix_ReplayKeepsUnknownAndNeverAppends(bool cancel)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var request = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using (var db = Open())
        {
            int attempts = 0;
            db.BeforeAtomicPointAppendTestHook = () =>
            {
                if (++attempts != 2)
                    return;
                if (cancel)
                    request.Cancel();
                else
                    throw new IOException("Injected append failure");
            };
            if (cancel)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.WriteReceiptAsync(_id, "cpu", Body, request.Token));
            else
                await Assert.ThrowsAsync<IOException>(() => db.WriteReceiptAsync(_id, "cpu", Body, request.Token));
            Assert.Equal(2, attempts);
            Assert.Equal("UIU", db.FindReceipt(_id, "cpu")?.States);
            AssertValues(db, 1.5);
        }

        using var reopened = Open();
        AssertValues(reopened, 1.5);
        reopened.BeforeAtomicPointAppendTestHook = () => throw new InvalidOperationException("禁止重放未知批次。");
        var replay = await reopened.WriteReceiptAsync(_id, "cpu", Body, deadline.Token);
        Assert.Equal(0, replay.Inserted);
        Assert.Equal("UIU", replay.Receipt?.States);
        Assert.Equal(ReceiptDecision.NotEligible, reopened.AcknowledgeReceipt(_id, "cpu", MeasurementReceipt.Hash(Body), deadline.Token));
        Assert.Equal(ReceiptDecision.NotEligible, reopened.ExpireReceipt(_id, TimeSpan.Zero, true, deadline.Token));
        Assert.Equal(0, reopened.PruneAcknowledgedReceipts(TimeSpan.Zero, 1, deadline.Token));
        Assert.Equal(reopened.FindReceipt(_id, "cpu"), replay.Receipt);
        AssertValues(reopened, 1.5);
    }

    /// <summary>取得写入许可前取消不占用 ID，正常写入后两种 WAL 同步配置均可重开对账。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelledBeforeAdmission_CanSubmitAndReopen(bool sync)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        MeasurementReceipt receipt;
        using (var db = Open(sync))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                db.WriteReceiptAsync(_id, "cpu", Body, new CancellationToken(canceled: true)));
            Assert.Null(db.FindReceipt(_id, "cpu"));
            Assert.Equal(0, db.Catalog.Count);
            var result = await db.WriteReceiptAsync(_id, "cpu", Body, deadline.Token);
            Assert.Equal(2, result.Inserted);
            receipt = Assert.IsType<MeasurementReceipt>(result.Receipt);
            Assert.Equal("CIC", receipt.States);
            AssertValues(db, 1.5, 2.5);
        }

        using var reopened = Open(sync);
        Assert.Equal(receipt, reopened.FindReceipt(_id, "cpu"));
        Assert.Null(reopened.FindReceipt(_id, "other"));
        var replay = await reopened.WriteReceiptAsync(_id, "cpu", Body, deadline.Token);
        Assert.Equal(0, replay.Inserted);
        Assert.Equal(receipt, replay.Receipt);
        AssertValues(reopened, 1.5, 2.5);
    }

    /// <summary>校验和损坏或文件截断时，查询与重新提交都必须拒绝，保留原损坏文件供核查。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorruptReceipt_FailsClosedWithoutReplacingFile(bool truncate)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using (var db = Open())
            Assert.Equal(2, (await db.WriteReceiptAsync(_id, "cpu", Body, deadline.Token)).Inserted);
        string path = MeasurementReceipt.PathFor(_root, _id);
        byte[] damaged = File.ReadAllBytes(path);
        if (truncate)
            damaged = [];
        else
            damaged[^1] = damaged[^1] == (byte)'0' ? (byte)'1' : (byte)'0';
        File.WriteAllBytes(path, damaged);

        using var reopened = Open();
        Assert.Throws<InvalidDataException>(() => reopened.FindReceipt(_id, "cpu"));
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.WriteReceiptAsync(_id, "cpu", Body, deadline.Token));
        Assert.Equal(damaged, File.ReadAllBytes(path));
        AssertValues(reopened, 1.5, 2.5);
    }

    private static void AssertValues(Tsdb db, params double[] expected)
    {
        var series = Assert.Single(db.Catalog.Find("cpu", new Dictionary<string, string> { ["host"] = "a" }));
        var points = db.Query.Execute(new PointQuery(series.Id, "value", TimeRange.All, expected.Length + 1));
        Assert.Equal(expected, points.Select(static point => point.Value.AsDouble()));
    }

    /// <summary>只回收当前测试的独占数据库目录。</summary>
    public void Dispose()
    {
        string full = Path.GetFullPath(_root);
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), full, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("sndb-receipt-", Path.GetFileName(full), StringComparison.Ordinal);
        if (Directory.Exists(full))
            Directory.Delete(full, recursive: true);
    }
}
