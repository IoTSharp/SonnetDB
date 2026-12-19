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

    /// <summary>多表写入中断后重开，未知项不能被重写或清理，单表路径也不能查询。</summary>
    [Fact]
    public async Task MultiReceipt_InterruptedAfterPrefixKeepsIntentAcrossReopen()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        byte[] body = """
            {"precision":"ms","points":[
              {"measurement":"cpu","t":10,"tags":{"host":"a"},"fields":{"value":1.5}},
              {"t":10,"fields":{"value":3.5}},
              {"measurement":"other","t":10,"fields":{"value":2.5}}
            ]}
            """u8.ToArray();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using (var db = Open())
        {
            int attempts = 0;
            db.BeforeAtomicPointAppendTestHook = () =>
            {
                if (++attempts == 2)
                    request.Cancel();
            };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.WriteReceiptAsync(_id, null, body, request.Token));
            Assert.Equal(2, attempts);
            Assert.Equal("UIU", db.FindReceipt(_id, null)?.States);
            AssertValues(db, 1.5);
        }
        using var reopened = Open();
        Assert.Null(reopened.FindReceipt(_id, "cpu"));
        var replay = await reopened.WriteReceiptAsync(_id, null, body, deadline.Token);
        Assert.Equal(0, replay.Inserted);
        Assert.Equal("UIU", replay.Receipt?.States);
        Assert.Equal(ReceiptDecision.NotEligible, reopened.AcknowledgeReceiptCore(_id, null, MeasurementReceipt.Hash(body), deadline.Token));
        Assert.Equal(ReceiptDecision.NotEligible, reopened.ExpireReceipt(_id, TimeSpan.Zero, true, deadline.Token));
        AssertValues(reopened, 1.5);
    }

    /// <summary>逻辑字节已满时仍可确认，归档后按实际占用重新计算可用余额。</summary>
    [Fact]
    public async Task ReceiptCapacity_ByteLimitStillAllowsReconciliationAndArchive()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        const int bytes = 234 + 3;
        var policy = new MeasurementReceiptPolicy { MaxBytes = bytes };
        using (var db = Open(receiptPolicy: policy))
        {
            Assert.Equal(2, (await db.WriteReceiptAsync(_id, "cpu", Body, token)).Inserted);
            Assert.Equal(bytes, db.GetReceiptCapacity().Bytes);
            Assert.Equal(ReceiptDecision.Acknowledged, db.AcknowledgeReceipt(_id, "cpu", MeasurementReceipt.Hash(Body), token));
            Assert.Equal(bytes + 21, db.GetReceiptCapacity().Bytes);
            await Assert.ThrowsAsync<ReceiptCapacityExceededException>(() => db.WriteReceiptAsync(Guid.NewGuid(), "cpu", Body, token));
            Assert.Equal(0, (await db.WriteReceiptAsync(_id, "cpu", Body, token)).Inserted);
        }
        using var reopened = Open(receiptPolicy: policy);
        Assert.Equal(1, reopened.PruneAcknowledgedReceipts(TimeSpan.Zero, 1, token));
        Assert.Equal(new ReceiptCapacitySnapshot(118, 0, 1, true), reopened.GetReceiptCapacity());
        await Assert.ThrowsAsync<ReceiptExpiredException>(() => reopened.WriteReceiptAsync(_id, "cpu", Body, token));
        await Assert.ThrowsAsync<ReceiptCapacityExceededException>(() => reopened.WriteReceiptAsync(Guid.NewGuid(), "cpu", Body, token));
        AssertValues(reopened, 1.5, 2.5);
    }

    /// <summary>重开后扫描不完整时禁止新批次，仍可对账。合并同桶后扫描和准入恢复。</summary>
    [Fact]
    public async Task ReceiptCapacity_IncompleteScanProtectsOldIdsUntilCleanup()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var first = Guid.Parse("00000000-0000-0000-0000-000000000112");
        var second = Guid.Parse("00000000-0000-0000-0000-0000000001d5");
        using (var db = Open())
        {
            await db.WriteReceiptAsync(first, "cpu", Body, token);
            await db.WriteReceiptAsync(second, "cpu", Body, token);
        }
        using var reopened = Open(receiptPolicy: new MeasurementReceiptPolicy { MaxLiveBatches = 3, MaxScanEntries = 1 });
        Assert.False(reopened.GetReceiptCapacity().Complete);
        await Assert.ThrowsAsync<ReceiptCapacityExceededException>(() => reopened.WriteReceiptAsync(_id, "cpu", Body, token));
        Assert.Null(reopened.FindReceipt(_id, "cpu"));
        Assert.Equal(0, (await reopened.WriteReceiptAsync(first, "cpu", Body, token)).Inserted);
        string digest = MeasurementReceipt.Hash(Body);
        Assert.Equal(ReceiptDecision.Acknowledged, reopened.AcknowledgeReceipt(first, "cpu", digest, token));
        Assert.Equal(ReceiptDecision.Acknowledged, reopened.AcknowledgeReceipt(second, "cpu", digest, token));
        Assert.Equal(ReceiptDecision.Expired, reopened.ExpireReceipt(first, TimeSpan.Zero, true, token));
        Assert.Equal(ReceiptDecision.Expired, reopened.ExpireReceipt(second, TimeSpan.Zero, true, token));
        Assert.Equal(new ReceiptCapacitySnapshot(198, 0, 2, true), reopened.GetReceiptCapacity());
        Assert.Equal(2, (await reopened.WriteReceiptAsync(_id, "cpu", Body, token)).Inserted);
    }

    /// <summary>达到活动批次上限时拒绝新 ID，确认并过期后保留不可重写身份。</summary>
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
