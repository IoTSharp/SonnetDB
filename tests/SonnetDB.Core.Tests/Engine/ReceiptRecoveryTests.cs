using System.Text;
using SonnetDB.Engine;
using SonnetDB.Engine.Compaction;
using SonnetDB.Ingest;
using SonnetDB.Kv;
using SonnetDB.Model;
using SonnetDB.Query;
using Xunit;

namespace SonnetDB.Core.Tests.Engine;

public sealed class ReceiptRecoveryTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("sonnetdb-offline-receipt-");
    private readonly Guid _id = Guid.NewGuid();
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(45));
    private static readonly byte[] Body = """
        {"precision":"ms","points":[
          {"measurement":"A","t":100,"tags":{},"fields":{"k":"src:40","value":1.5,"status":"ok"}},
          {"measurement":"B","t":200,"tags":{},"fields":{"k":"src:41","flag":true}},
          {"measurement":"A","t":100,"tags":{},"fields":{"k":"src:42","n":13}},
          {"measurement":"A","t":100,"tags":{},"fields":{"k":"src:43","value":2.5}},
          {"measurement":"B","t":201,"tags":{},"fields":{"k":"src:44","flag":false}}
        ]}
        """u8.ToArray();

    private TsdbOptions Options => new()
    {
        RootDirectory = _directory.FullName,
        BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
        Compaction = new CompactionPolicy { Enabled = false },
        Kv = new KvOptions { ExpirerEnabled = false, CleanupEnabled = false },
    };

    public void Dispose()
    {
        _deadline.Dispose();
        if (_directory.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
            && _directory.Name.StartsWith("sonnetdb-offline-receipt-", StringComparison.Ordinal))
            _directory.Delete(recursive: true);
    }

    private Tsdb Seed()
    {
        var db = Tsdb.Open(Options, _deadline.Token);
        db.Write(Point.Create("A", 1, fields: new Dictionary<string, FieldValue>
        {
            ["k"] = FieldValue.FromString("seed:A"),
            ["value"] = FieldValue.FromDouble(0),
            ["n"] = FieldValue.FromLong(0),
            ["status"] = FieldValue.FromString("started"),
        }));
        db.Write(Point.Create("B", 1, fields: new Dictionary<string, FieldValue>
        {
            ["k"] = FieldValue.FromString("seed:B"),
            ["flag"] = FieldValue.FromBool(false),
        }));
        return db;
    }

    private async Task Interrupt(Tsdb db, int prefix, byte[]? payload = null)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_deadline.Token);
        int attempts = 0;
        db.BeforeAtomicPointAppendTestHook = () =>
        {
            if (++attempts == prefix + 1)
                request.Cancel();
        };
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                db.WriteReceiptAsync(_id, null, payload ?? Body, request.Token));
        }
        finally
        {
            db.BeforeAtomicPointAppendTestHook = null;
        }
        Assert.Equal(prefix + 1, attempts);
    }

    private ReceiptRecoveryResult Recover(Tsdb db, int prefix = -1, bool apply = false)
        => db.RecoverSingleMultiReceipt(_id, Body, MeasurementReceipt.Hash(Body), "k", 40, "src:",
            5, prefix, apply, _deadline.Token);

    [Fact]
    public async Task InterruptedOriginal_OnlyAddsVerifiedSuffix_ThenReopensAndReplaysWithoutDuplicates()
    {
        using (var db = Seed())
        {
            await Interrupt(db, 2);
            var receipt = db.FindReceipt(_id, null);
            Assert.Equal("UUUUU", receipt?.States);
            Assert.Equal(new ReceiptRecoveryResult(2, 0, 5, false), Recover(db));
            Assert.Equal(receipt, db.FindReceipt(_id, null));
            Assert.Throws<ArgumentException>(() => Recover(db, -1, true));
            Assert.Throws<InvalidDataException>(() => Recover(db, 3, true));
            Assert.Equal(2, Recover(db).VerifiedPrefix);
        }

        using (var db = Tsdb.Open(Options))
        {
            Assert.Throws<IOException>(() => Tsdb.Open(Options));
            Assert.Equal(new ReceiptRecoveryResult(2, 3, 5, true), Recover(db, 2, true));
            Assert.Equal("CCCCC", db.FindReceipt(_id, null)?.States);
            Assert.True(db.WalSyncCount > 0);
        }
        using var reopened = Tsdb.Open(Options);
        Assert.Equal(new ReceiptRecoveryResult(5, 0, 5, true), Recover(reopened));
        Assert.Throws<InvalidDataException>(() => Recover(reopened, 5, true));
        var replay = await reopened.WriteReceiptAsync(_id, null, Body, _deadline.Token);
        Assert.Equal(0, replay.Inserted);
        Assert.Equal("CCCCC", replay.Receipt?.States);
        var series = reopened.Catalog.TryGet(new SeriesKey("A"))!;
        Assert.Equal(["src:40", "src:42", "src:43"], reopened.Query.Execute(
            new PointQuery(series.Id, "k", new TimeRange(100, 100))).Select(p => p.Value.AsString()));
    }

    [Fact]
    public async Task InterruptedRepair_RetainsUnknownAndRequiresNewPrefix()
    {
        using (var db = Seed())
        {
            await Interrupt(db, 1);
            int attempts = 0;
            db.BeforeAtomicPointAppendTestHook = () =>
            {
                if (++attempts == 3)
                    throw new IOException("injected failure");
            };
            Assert.Throws<IOException>(() => Recover(db, 1, true));
            db.BeforeAtomicPointAppendTestHook = null;
            Assert.Equal("UUUUU", db.FindReceipt(_id, null)?.States);
            Assert.Equal(3, Recover(db).VerifiedPrefix);
        }
        using var reopened = Tsdb.Open(Options);
        Assert.Throws<InvalidDataException>(() => Recover(reopened, 1, true));
        Assert.Equal(new ReceiptRecoveryResult(3, 2, 5, true), Recover(reopened, 3, true));
    }

    [Fact]
    public async Task FullPrefix_RepublishesOnlyTheReceipt()
    {
        using var db = Seed();
        await Interrupt(db, 4);
        db.FlushNow();
        using var reader = new JsonPointsReader(Body);
        db.Write(reader.ReadReceiptPoints(_deadline.Token, multi: true)[4]!);
        db.BeforeAtomicPointAppendTestHook = static () => throw new IOException("unexpected append");
        Assert.Equal(new ReceiptRecoveryResult(5, 0, 5, true), Recover(db, 5, true));
        Assert.Equal("CCCCC", db.FindReceipt(_id, null)?.States);
    }

    [Theory]
    [InlineData("gap")]
    [InlineData("foreign")]
    [InlineData("duplicate")]
    [InlineData("missing")]
    [InlineData("orphan")]
    [InlineData("value")]
    [InlineData("deleted")]
    public async Task AmbiguousOrMissingEvidence_FailsBeforeAnyAppend(string fault)
    {
        using var db = Seed();
        await Interrupt(db, 1);
        using var reader = new JsonPointsReader(Body);
        var points = reader.ReadReceiptPoints(_deadline.Token, multi: true);
        switch (fault)
        {
            case "gap": db.Write(points[2]!); break;
            case "foreign":
                db.Write(Point.Create("A", 100, fields: new Dictionary<string, FieldValue>
                {
                    ["k"] = FieldValue.FromString("foreign"),
                }));
                break;
            case "duplicate": db.Write(points[0]!); break;
            case "missing":
                db.Write(Point.Create("B", 200, fields: new Dictionary<string, FieldValue>
                {
                    ["k"] = FieldValue.FromString("src:41"),
                }));
                break;
            case "orphan":
                db.Write(Point.Create("B", 200, fields: new Dictionary<string, FieldValue>
                {
                    ["flag"] = FieldValue.FromBool(true),
                }));
                break;
            case "value":
                db.Write(Point.Create("B", 200, fields: new Dictionary<string, FieldValue>
                {
                    ["flag"] = FieldValue.FromBool(false),
                    ["k"] = FieldValue.FromString("src:41"),
                }));
                break;
            case "deleted": db.Delete(db.Catalog.TryGet(new SeriesKey("A"))!.Id, "value", 100, 100); break;
        }
        db.BeforeAtomicPointAppendTestHook = static () => throw new IOException("unexpected append");
        Assert.Throws<InvalidDataException>(() => Recover(db, 1, true));
        Assert.Equal("UUUUU", db.FindReceipt(_id, null)?.States);
    }

    [Fact]
    public async Task WrongPayloadIdentityAndCancellation_NeverReplaceIntent()
    {
        using var db = Seed();
        await Interrupt(db, 0);
        var original = db.FindReceipt(_id, null);
        string hash = MeasurementReceipt.Hash(Body);
        Assert.Throws<InvalidDataException>(() => db.RecoverSingleMultiReceipt(_id, Body, hash, "k", 41, "src:", 5, 0, true));
        Assert.Throws<InvalidDataException>(() => db.RecoverSingleMultiReceipt(_id, Body, hash, "k", 40, "src:", 4, 0, true));
        Assert.Throws<InvalidDataException>(() => db.RecoverSingleMultiReceipt(_id, Body, new string('0', 64), "k", 40, "src:", 5, 0, true));
        Assert.Throws<InvalidDataException>(() => db.RecoverSingleMultiReceipt(Guid.NewGuid(), Body, hash, "k", 40, "src:", 5, 0, true));
        Assert.Throws<OperationCanceledException>(() => db.RecoverSingleMultiReceipt(_id, Body, hash, "k", 40,
            "src:", 5, 0, true, new CancellationToken(true)));
        Assert.Equal(original, db.FindReceipt(_id, null));
        Assert.Equal(new ReceiptRecoveryResult(0, 5, 5, true), Recover(db, 0, true));
    }

    [Fact]
    public async Task RejectsOnlineWorkerConfiguration()
    {
        using (var db = Seed())
            await Interrupt(db, 1);
        using var online = Tsdb.Open(Options with { Compaction = CompactionPolicy.Default });
        Assert.Throws<InvalidOperationException>(() => Recover(online, 1, true));
        Assert.Equal("UUUUU", online.FindReceipt(_id, null)?.States);
    }

    [Fact]
    public async Task ConflictingIdentity_IsNeverRepaired()
    {
        using var db = Seed();
        await Interrupt(db, 2);
        Assert.Null((await db.WriteReceiptAsync(_id, "A", Body, _deadline.Token)).Receipt);
        Assert.True(db.FindReceipt(_id, null)?.Conflict);
        Assert.Throws<InvalidDataException>(() => Recover(db, 2, true));
        Assert.Equal("UUUUU", db.FindReceipt(_id, null)?.States);
    }

    [Fact]
    public async Task MissingTailColumn_IsRejectedBeforeAnyPartialRepair()
    {
        using var db = Seed();
        byte[] body = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Body).Replace(
            "\"flag\":false", "\"new_field\":false", StringComparison.Ordinal));
        await Interrupt(db, 1, body);
        db.BeforeAtomicPointAppendTestHook = static () => throw new IOException("unexpected append");
        Assert.Throws<InvalidDataException>(() => db.RecoverSingleMultiReceipt(_id, body, MeasurementReceipt.Hash(body),
            "k", 40, "src:", 5, 1, true, _deadline.Token));
        Assert.Null(db.Measurements.TryGet("B")!.TryGetColumn("new_field"));
        Assert.Equal("UUUUU", db.FindReceipt(_id, null)?.States);
    }

    [Fact]
    public async Task MaximumBatch_RecoversOnlyAfterReplayingUnacknowledgedWal()
    {
        string[] items = Enumerable.Range(0, 640).Select(i => FormattableString.Invariant(
            $$"""{"measurement":"B","t":{{2000 + i}},"fields":{"k":"src:{{40 + i}}","flag":true} }""")).ToArray();
        byte[] payload = Encoding.UTF8.GetBytes("{\"precision\":\"ms\",\"points\":[" + string.Join(",", items) + "]}");
        using (var db = Seed())
        {
            await Interrupt(db, 139, payload);
            db.FlushNow();
            db.AfterAtomicPointWalWriteTestHook = () =>
            {
                db.FlushUnacknowledgedPointBytesToOsForTest();
                throw new IOException("after WAL, before MemTable");
            };
            using var parsed = new JsonPointsReader(payload);
            Assert.Throws<IOException>(() => db.Write(parsed.ReadReceiptPoints(_deadline.Token, multi: true)[139]!));
            Assert.Equal(0, db.MemTable.PointCount);
            db.CrashSimulationCloseWal();
        }
        string hash = MeasurementReceipt.Hash(payload);
        using (var db = Tsdb.Open(Options))
        {
            Assert.Throws<InvalidDataException>(() => db.RecoverSingleMultiReceipt(_id, payload, hash, "k", 40,
                "src:", 640, 139, true, _deadline.Token));
            var result = db.RecoverSingleMultiReceipt(_id, payload, hash, "k", 40, "src:", 640, 140, true, _deadline.Token);
            Assert.Equal(new ReceiptRecoveryResult(140, 500, 640, true), result);
            Assert.Equal(new string('C', 640), db.FindReceipt(_id, null)?.States);
            db.CrashSimulationCloseWal();
        }
        using var reopened = Tsdb.Open(Options);
        Assert.Equal(new ReceiptRecoveryResult(640, 0, 640, true), reopened.RecoverSingleMultiReceipt(
            _id, payload, hash, "k", 40, "src:", 640, 640, cancellationToken: _deadline.Token));
    }
}
