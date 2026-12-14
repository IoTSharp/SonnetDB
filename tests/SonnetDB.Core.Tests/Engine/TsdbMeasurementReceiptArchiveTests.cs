using System.Security.Cryptography;
using SonnetDB.Engine;
using Xunit;

namespace SonnetDB.Core.Tests.Engine;

/// <summary>在独占临时目录验证过期批次分桶格式和身份不可覆盖性。</summary>
public sealed class TsdbMeasurementReceiptArchiveTests : IDisposable
{
    // 两个固定 UUID 的 SHA256(Guid.ToByteArray()) 前两个字节均为 d9 60。
    private static readonly MeasurementReceipt First = new(Guid.Parse("00000000-0000-0000-0000-000000000112"),
        MeasurementReceipt.Hash("cpu"u8), MeasurementReceipt.Hash("first"u8), "C");
    private static readonly MeasurementReceipt Second = new(Guid.Parse("00000000-0000-0000-0000-0000000001d5"),
        MeasurementReceipt.Hash("disk"u8), MeasurementReceipt.Hash("second"u8), "CI");
    private const string RelativePath = "measurement-receipts/d9/d960.expired";
    private readonly string _root = Directory.CreateTempSubdirectory("sndb-archive-").FullName;
    private string ArchivePath => Path.Combine(_root, RelativePath);

    /// <summary>同桶逆序追加、缺席查询和原批次重入都必须保持完整身份和逻辑容量。</summary>
    [Fact]
    public void Add_TwoBatchesInOneBucket_OnlyChargesGrowthAndKeepsBothIdentities()
    {
        Assert.Equal(Path.GetFullPath(ArchivePath), MeasurementReceiptArchive.PathFor(_root, First.BatchId));
        Assert.Null(MeasurementReceiptArchive.Find(_root, First.BatchId));
        Assert.Equal(118L, MeasurementReceiptArchive.Add(_root, Second));
        Assert.Null(MeasurementReceiptArchive.Find(_root, First.BatchId));
        Assert.Equal(80L, MeasurementReceiptArchive.Add(_root, First));
        Assert.Equal(0L, MeasurementReceiptArchive.Add(_root, Second));
        Assert.Equal(198L, new FileInfo(ArchivePath).Length);
        Assert.Equal(2, MeasurementReceiptArchive.Validate(ArchivePath, RelativePath));
        Assert.Equal(First with { States = "", Expired = true }, MeasurementReceiptArchive.Find(_root, First.BatchId));
        Assert.Equal(Second with { States = "", Expired = true }, MeasurementReceiptArchive.Find(_root, Second.BatchId));
    }

    /// <summary>摘要、目标、空 ID 和已取消的添加均不得改变原归档。</summary>
    [Fact]
    public void Add_ConflictInvalidOrCancelled_DoesNotOverwriteExistingArchive()
    {
        MeasurementReceiptArchive.Add(_root, First);
        byte[] original = File.ReadAllBytes(ArchivePath);
        Assert.Throws<InvalidDataException>(() =>
            MeasurementReceiptArchive.Add(_root, First with { PayloadSha256 = Second.PayloadSha256 }));
        Assert.Throws<InvalidDataException>(() =>
            MeasurementReceiptArchive.Add(_root, First with { TargetHash = Second.TargetHash }));
        Assert.Throws<InvalidDataException>(() =>
            MeasurementReceiptArchive.Add(_root, First with { BatchId = Guid.Empty }));
        Assert.Throws<InvalidDataException>(() =>
            MeasurementReceiptArchive.Add(_root, First with { PayloadSha256 = "X" }));
        Assert.Throws<InvalidDataException>(() =>
            MeasurementReceiptArchive.Add(_root, Second with { States = "CU" }));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            MeasurementReceiptArchive.Add(_root, Second, new CancellationToken(canceled: true)));
        Assert.Equal(original, File.ReadAllBytes(ArchivePath));
    }

    /// <summary>即使外层摘要一致，归档也必须绑定正确的目录和分桶。</summary>
    [Theory]
    [InlineData("measurement-receipts/00/d960.expired")]
    [InlineData("measurement-receipts/d9/d961.expired")]
    [InlineData("measurement-receipts/d9/D960.expired")]
    [InlineData("measurement-receipts/d9/d960.receipt")]
    public void Validate_RejectsWrongBucketOrNoncanonicalPath(string relativePath)
    {
        MeasurementReceiptArchive.Add(_root, First);
        Assert.Throws<InvalidDataException>(() => MeasurementReceiptArchive.Validate(ArchivePath, relativePath));
    }

    /// <summary>拒绝截断、超过 4096 条、损坏的摘要，以及重新计算校验和后的重复记录。</summary>
    [Theory]
    [InlineData("truncated")]
    [InlineData("oversized")]
    [InlineData("checksum")]
    [InlineData("duplicate")]
    [InlineData("invalid-version")]
    public void CorruptArchive_EvenAnEarlyMatchCannotBypassWholeBucketValidation(string fault)
    {
        MeasurementReceiptArchive.Add(_root, First);
        MeasurementReceiptArchive.Add(_root, Second);
        byte[] bytes = File.ReadAllBytes(ArchivePath);
        switch (fault)
        {
            case "truncated":
                bytes = bytes[..^1];
                break;
            case "oversized":
                bytes = new byte[6 + 4097 * 80 + 32];
                break;
            case "checksum":
                bytes[^1] ^= 1;
                break;
            case "duplicate":
            case "invalid-version":
                if (fault == "duplicate")
                    bytes.AsSpan(6, 80).CopyTo(bytes.AsSpan(86, 80));
                else
                    bytes[4] = (byte)'2';
                SHA256.HashData(bytes.AsSpan(0, bytes.Length - 32), bytes.AsSpan(bytes.Length - 32));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(fault));
        }
        File.WriteAllBytes(ArchivePath, bytes);
        Assert.Throws<InvalidDataException>(() => MeasurementReceiptArchive.Validate(ArchivePath, RelativePath));
        Assert.Throws<InvalidDataException>(() => MeasurementReceiptArchive.Find(_root, First.BatchId));
        Assert.Throws<InvalidDataException>(() => MeasurementReceiptArchive.Add(_root, First));
        Assert.Equal(bytes, File.ReadAllBytes(ArchivePath));
    }

    /// <summary>仅删除由当前测试创建的临时目录。</summary>
    public void Dispose()
    {
        string full = Path.GetFullPath(_root);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), Path.GetDirectoryName(full));
        Assert.StartsWith("sndb-archive-", Path.GetFileName(full), StringComparison.Ordinal);
        Directory.Delete(full, recursive: true);
    }
}
