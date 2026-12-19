using System.Security.Cryptography;
using System.Text;
using SonnetDB.Engine;
using SonnetDB.Model;
using Xunit;

namespace SonnetDB.ReceiptRecovery.Tests;

public sealed class ReceiptRecoveryCommandTests : IDisposable
{
    private const string Field = "__iotsharp_ingestion_key";
    private const string KeyPrefix = "sonnetmq:telemetry:iotsharp.services.datastream.telemetrydata:";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sonnetdb-receipt-cli-");
    private readonly Guid _id = Guid.NewGuid();
    private string Database => Path.Combine(_root.FullName, "db");
    private string Payload => Path.Combine(_root.FullName, "original.json");
    private string Receipt => Path.Combine(Database, "measurement-receipts", _id.ToString("N")[..2], $"{_id:N}.receipt");

    private static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private string[] Fixture()
    {
        using (var db = Tsdb.Open(new TsdbOptions { RootDirectory = Database }))
        {
            db.Write(Point.Create("a", 100, fields: new Dictionary<string, FieldValue>
            {
                ["v"] = FieldValue.FromLong(44),
                [Field] = FieldValue.FromString(KeyPrefix + "50"),
            }));
            db.Write(Point.Create("b", 90, fields: new Dictionary<string, FieldValue>
            {
                ["v"] = FieldValue.FromLong(11),
                [Field] = FieldValue.FromString("seed"),
            }));
        }
        byte[] bytes = """
            {"precision":"ms","points":[{"measurement":"a","t":100,"tags":{},"fields":{"v":44,"__iotsharp_ingestion_key":"sonnetmq:telemetry:iotsharp.services.datastream.telemetrydata:50"}},{"measurement":"b","t":101,"tags":{},"fields":{"v":45,"__iotsharp_ingestion_key":"sonnetmq:telemetry:iotsharp.services.datastream.telemetrydata:51"}}]}
            """u8.ToArray();
        File.WriteAllBytes(Payload, bytes);
        Directory.CreateDirectory(Path.GetDirectoryName(Receipt)!);
        string prefix = $"SDBR3\n{_id:N}\n{Hash([0xff, 1])}\n{Hash(bytes)}\nUU\n";
        File.WriteAllText(Receipt, prefix + Hash(Encoding.ASCII.GetBytes(prefix)));
        return ["--offline-copy", Database, Payload, _id.ToString("D"), Hash(bytes), Field, "50", "2", "-1", "30",
            "--server-defaults", "--kv-overlay-entries", "300000"];
    }

    [Fact]
    public void DefaultPreview_ThenExactApply_ThenIndependentReopen()
    {
        var args = Fixture();
        byte[] before = File.ReadAllBytes(Receipt);
        Assert.Equal(0, ReceiptRecoveryCommand.Main(args));
        Assert.Equal(before, File.ReadAllBytes(Receipt));
        args[0] = "--offline";
        args[8] = "0";
        Assert.Equal(1, ReceiptRecoveryCommand.Main([.. args, "--apply"]));
        Assert.Equal(before, File.ReadAllBytes(Receipt));
        args[8] = "1";
        Assert.Equal(0, ReceiptRecoveryCommand.Main([.. args, "--apply"]));
        Assert.Equal("CC", File.ReadAllLines(Receipt)[4]);
        Assert.Equal(1, ReceiptRecoveryCommand.Main([.. args, "--apply"]));
        args[0] = "--offline-copy";
        args[8] = "2";
        Assert.Equal(0, ReceiptRecoveryCommand.Main(args));
    }

    [Theory]
    [InlineData(0, "--offline", 2)]
    [InlineData(1, "relative", 2)]
    [InlineData(3, "00000000-0000-0000-0000-000000000000", 2)]
    [InlineData(3, "1b864647eade47a99904d518c6e90370", 1)]
    [InlineData(4, "INVALID", 2)]
    [InlineData(4, "0000000000000000000000000000000000000000000000000000000000000000", 1)]
    [InlineData(5, "wrong_field", 2)]
    [InlineData(6, "49", 1)]
    [InlineData(6, "9223372036854775807", 2)]
    [InlineData(7, "1", 1)]
    [InlineData(7, "641", 2)]
    [InlineData(8, "3", 2)]
    [InlineData(9, "0", 2)]
    [InlineData(10, "--other", 2)]
    [InlineData(12, "0", 2)]
    public void BadRequest_DoesNotTouchReceipt(int index, string bad, int expected)
    {
        var args = Fixture();
        byte[] before = File.ReadAllBytes(Receipt);
        args[index] = bad;
        Assert.Equal(expected, ReceiptRecoveryCommand.Main(args));
        Assert.Equal(before, File.ReadAllBytes(Receipt));
    }

    [Fact]
    public void RejectsOnlineOwnerAndImplicitWriteOrUnknownPrefix()
    {
        var args = Fixture();
        byte[] before = File.ReadAllBytes(Receipt);
        using var owner = Tsdb.Open(new TsdbOptions { RootDirectory = Database });
        Assert.Equal(1, ReceiptRecoveryCommand.Main(args));
        Assert.Equal(2, ReceiptRecoveryCommand.Main([.. args, "--apply"]));
        args[0] = "--offline";
        Assert.Equal(2, ReceiptRecoveryCommand.Main([.. args, "--apply"]));
        args[8] = "1";
        Assert.Equal(1, ReceiptRecoveryCommand.Main([.. args, "--apply"]));
        Assert.Equal(before, File.ReadAllBytes(Receipt));
    }

    [Fact]
    public void DoesNotCreateOrUpgradeDatabase()
    {
        var args = Fixture();
        args[1] = Path.Combine(_root.FullName, "absent");
        Assert.Equal(1, ReceiptRecoveryCommand.Main(args));
        Assert.False(Directory.Exists(args[1]));
        args[1] = Database;
        string legacy = Path.Combine(Database, "wal", "active.SDBWAL");
        File.WriteAllBytes(legacy, [1, 2, 3]);
        Assert.Equal(1, ReceiptRecoveryCommand.Main(args));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(legacy));
    }

    public void Dispose()
    {
        if (_root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
            && _root.Name.StartsWith("sonnetdb-receipt-cli-", StringComparison.Ordinal))
            _root.Delete(recursive: true);
    }
}
