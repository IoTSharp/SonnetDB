using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SonnetDB.Engine;
using SonnetDB.Memory;
using SonnetDB.Model;
using SonnetDB.Storage;
using SonnetDB.Storage.Format;
using SonnetDB.Storage.Segments;
using Xunit;

namespace SonnetDB.Core.Tests.Storage.Segments;

public sealed class SegmentOpenIndexTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("sonnetdb-hdx-");
    private string Database => Path.Combine(_temp.FullName, "data");
    private string Cache => Path.Combine(_temp.FullName, "cache");
    private string Segment => TsdbPaths.SegmentPath(Database, 1);
    private SegmentReaderOptions Options => new() { RecoveryCacheRoot = Cache, MemoryMappedFileThresholdBytes = 0 };

    public SegmentOpenIndexTests()
    {
        var table = new MemTable();
        table.Append(11, 1000, "温度", FieldValue.FromDouble(18.75), 1);
        table.Append(11, 1001, "温度", FieldValue.FromDouble(19.5), 2);
        table.Append(12, 2000, "Status", FieldValue.FromString("值班"), 3);
        Directory.CreateDirectory(Path.GetDirectoryName(Segment)!);
        new SegmentWriter(new SegmentWriterOptions { FsyncOnCommit = false }).WriteFrom(table, 1, Segment);
    }

    public void Dispose()
    {
        if (_temp.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
            && _temp.Name.StartsWith("sonnetdb-hdx-", StringComparison.Ordinal))
            _temp.Delete(recursive: true);
    }

    [Fact]
    public async Task Warm_ReadOnlySource_ProducesSameDescriptorsAndPayload()
    {
        if (!await HasIdentity())
            return;
        byte[] before = File.ReadAllBytes(Segment);
        var progress = new List<(int, int)>();
        Assert.Equal(1, SegmentReader.WarmRecoveryCacheCore(Database, Options, (done, ready) => progress.Add((done, ready))));
        Assert.Equal((1, 1), Assert.Single(progress));
        Assert.Equal(before, File.ReadAllBytes(Segment));
        Assert.Single(Directory.GetFiles(Path.Combine(Cache, "segments"), "*.sdbhdx"));
        Assert.Empty(Directory.GetFiles(Path.Combine(Cache, "segments"), "*.tmp"));
        Assert.Equal(1, SegmentReader.WarmRecoveryCacheCore(Database, Options, null));
        using var plain = SegmentReader.Open(Segment);
        using var loaded = SegmentReader.Open(Segment, Options);
        Assert.True(loaded.RecoveryCacheHit);
        Assert.False(loaded.RecoveryCacheWritten);
        Assert.Equal(plain.Blocks.ToArray(), loaded.Blocks.ToArray());
        Assert.Equal(plain.GetStats().TotalPointCount, loaded.GetStats().TotalPointCount);
        Assert.Equal("值班", Assert.Single(loaded.DecodeBlock(Assert.Single(loaded.FindBySeriesAndField(12, "Status")))).Value.AsString());
        var points = loaded.DecodeBlock(Assert.Single(loaded.FindBySeriesAndField(11, "温度")));
        Assert.Equal([18.75, 19.5], points.Select(p => p.Value.AsDouble()).ToArray());
        using var opened = SegmentManager.Open(Database, Options);
        Assert.True(Assert.Single(opened.Readers).RecoveryCacheHit);
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("digest")]
    [InlineData("trailing")]
    [InlineData("header")]
    [InlineData("field")]
    public async Task UnusableIndex_FallsBackAndReplaces(string fault)
    {
        if (!await HasIdentity())
            return;
        using (var first = SegmentReader.Open(Segment, Options))
            Assert.True(first.RecoveryCacheWritten);

        string file = Assert.Single(Directory.GetFiles(Path.Combine(Cache, "segments"), "*.sdbhdx"));
        byte[] good = File.ReadAllBytes(file);
        byte[] bad = good.ToArray();
        switch (fault)
        {
            case "truncated": bad = bad[..8]; break;
            case "digest": bad[^1] ^= 1; break;
            case "trailing": bad = [.. bad, 0]; break;
            case "header": bad[8 + SHA256.HashSizeInBytes] ^= 1; break;
            case "field": bad[8 + SHA256.HashSizeInBytes + FormatSizes.BlockHeaderSize] ^= 1; break;
        }
        File.WriteAllBytes(file, bad);
        using (var reopened = SegmentReader.Open(Segment, Options))
        {
            Assert.False(reopened.RecoveryCacheHit);
            Assert.True(reopened.RecoveryCacheWritten);
            Assert.Single(reopened.FindBySeriesAndField(11, "温度"));
        }
        Assert.Equal(good, File.ReadAllBytes(file));
        using var verified = SegmentReader.Open(Segment, Options);
        Assert.True(verified.RecoveryCacheHit);
    }

    [Theory]
    [InlineData("block")]
    [InlineData("index")]
    [InlineData("payload")]
    public async Task SameLengthMutation_WithRestoredMtime_DoesNotHideCorruption(string fault)
    {
        if (!await HasIdentity())
            return;
        int offset;
        using (var loaded = SegmentReader.Open(Segment, Options))
        {
            Assert.True(loaded.RecoveryCacheWritten);
            var block = loaded.Blocks[0];
            offset = fault switch
            {
                "index" => (int)loaded.Footer.IndexOffset,
                "payload" => (int)block.FileOffset + block.HeaderSize + block.FieldNameUtf8Length,
                _ => (int)block.FileOffset,
            };
        }
        DateTime mtime = File.GetLastWriteTimeUtc(Segment);
        byte[] bytes = File.ReadAllBytes(Segment);
        bytes[offset] ^= 1;
        File.WriteAllBytes(Segment, bytes);
        File.SetLastWriteTimeUtc(Segment, mtime);
        if (fault != "payload")
        {
            Assert.Throws<SegmentCorruptedException>(() => SegmentReader.Open(Segment, Options));
            return;
        }
        using var opened = SegmentReader.Open(Segment, Options);
        Assert.False(opened.RecoveryCacheHit);
        Assert.Throws<SegmentCorruptedException>(() => opened.DecodeBlock(opened.Blocks[0]));
    }

    [Fact]
    public async Task ImmutableIdentity_BindsObjectEvenWithSameContentAndMtime()
    {
        string copy = Path.Combine(Database, "copy");
        File.Copy(Segment, copy);
        File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(Segment));
        if (!await HasIdentity())
            return;
        using var source = File.OpenHandle(Segment);
        using var other = File.OpenHandle(copy);
        byte[] first = new byte[SHA256.HashSizeInBytes];
        byte[] second = new byte[SHA256.HashSizeInBytes];
        Assert.False(ImmutableFileIdentity.TryGetFingerprint(source, new byte[1]));
        Assert.True(ImmutableFileIdentity.TryGetFingerprint(source, first));
        Assert.True(ImmutableFileIdentity.TryGetFingerprint(source, second));
        Assert.Equal(first, second);
        Assert.True(ImmutableFileIdentity.TryGetFingerprint(other, second));
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Disabled_Empty_Small_AndOverlappingInputs_AreSafe()
    {
        using var small = SegmentReader.Open(Segment, Options with { MemoryMappedFileThresholdBytes = long.MaxValue });
        using var disabled = SegmentReader.Open(Segment, Options with { RecoveryCacheRoot = null });
        using var uncheckedReader = SegmentReader.Open(Segment, Options with { VerifyIndexCrc = false });
        Assert.False(Directory.Exists(Cache));
        Assert.Equal(0, SegmentReader.WarmRecoveryCacheCore(Database, Options with { MemoryMappedFileThresholdBytes = long.MaxValue }, null));
        Assert.Null(SegmentOpenIndex.ResolveRoot(Database, Database));
        Assert.Null(SegmentOpenIndex.ResolveRoot(_temp.FullName, Database));
        Assert.Null(SegmentOpenIndex.ResolveRoot(Path.Combine(Database, "child"), Database));
        Assert.Null(SegmentOpenIndex.ResolveRoot("relative", Database));
        Assert.Equal(Cache, SegmentOpenIndex.ResolveRoot(Cache, Database));
        Assert.Throws<ArgumentException>(() => SegmentReader.WarmRecoveryCacheCore(Database, Options with { RecoveryCacheRoot = Database }, null));
        Assert.Throws<OperationCanceledException>(() => SegmentReader.WarmRecoveryCache(Database, new CancellationToken(true)));
        string empty = Directory.CreateDirectory(Path.Combine(_temp.FullName, "empty")).FullName;
        Assert.Equal(0, SegmentReader.WarmRecoveryCacheCore(empty, Options, null));
    }

    [Fact]
    public async Task UnwritableCache_DoesNotPreventSourceVerification()
    {
        if (!await HasIdentity())
            return;
        File.WriteAllText(Cache, "not a directory");
        using var reader = SegmentReader.Open(Segment, Options);
        Assert.False(reader.RecoveryCacheHit);
        Assert.False(reader.RecoveryCacheWritten);
        Assert.Equal(2, reader.BlockCount);
        Assert.Equal("not a directory", File.ReadAllText(Cache));
    }

    private async Task<bool> HasIdentity()
    {
        if (OperatingSystem.IsLinux())
            await Task.Delay(2100);
        using var handle = File.OpenHandle(Segment);
        bool available = ImmutableFileIdentity.TryGetFingerprint(handle, new byte[SHA256.HashSizeInBytes]);
        if (OperatingSystem.IsWindows() || (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64))
            Assert.True(available);
        return available;
    }
}
