using System.Text;
using SonnetDB.Kv;
using Xunit;

namespace SonnetDB.Core.Tests.Kv;

/// <summary>回归独立有序 KV 快照的发布、校验、重开和失败清理合同。</summary>
public sealed class KvSortedSnapshotTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "sonnetdb-kv-sorted-snapshot-tests", Guid.NewGuid().ToString("N"));

    public KvSortedSnapshotTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Create_OrderedUniqueInput_PublishesAndReopensSnapshot()
    {
        KvEntry[] source =
        [
            Entry("issuer:001", "first"),
            Entry("issuer:002", "second"),
            Entry("issuer:010", "tenth"),
        ];

        long rows = KvSortedSnapshot.Create(Path.Combine(_root, "keyspaces"), "cards", source, source.Length);

        Assert.Equal(source.Length, rows);
        IReadOnlyList<KvEntry> reopened = ReadAll("cards");
        Assert.Equal(source.Length, reopened.Count);
        for (var index = 0; index < source.Length; index++)
        {
            Assert.Equal(source[index].Key.ToArray(), reopened[index].Key.ToArray());
            Assert.Equal(source[index].Value.ToArray(), reopened[index].Value.ToArray());
        }
    }

    [Fact]
    public void Create_RejectsDuplicateAndUnsortedKeys_WithoutPublishingDestination()
    {
        string keyspaces = Path.Combine(_root, "keyspaces");
        KvEntry duplicate = Entry("issuer:001", "first");

        Assert.Throws<InvalidDataException>(() => KvSortedSnapshot.Create(
            keyspaces, "duplicate", [duplicate, Entry("issuer:001", "again")], 2));
        Assert.False(Directory.Exists(Path.Combine(keyspaces, "duplicate")));

        Assert.Throws<InvalidDataException>(() => KvSortedSnapshot.Create(
            keyspaces, "unsorted", [Entry("issuer:002", "second"), Entry("issuer:001", "first")], 2));
        Assert.False(Directory.Exists(Path.Combine(keyspaces, "unsorted")));
    }

    [Fact]
    public void Create_RejectsRowCountEmptyKeyInvalidNameAndCancellation()
    {
        string keyspaces = Path.Combine(_root, "keyspaces");

        Assert.Throws<InvalidDataException>(() => KvSortedSnapshot.Create(
            keyspaces, "short", [Entry("issuer:001", "first")], 2));
        Assert.False(Directory.Exists(Path.Combine(keyspaces, "short")));

        Assert.Throws<InvalidDataException>(() => KvSortedSnapshot.Create(
            keyspaces, "empty-key", [new KvEntry(ReadOnlyMemory<byte>.Empty, "value"u8.ToArray(), 1)], 1));
        Assert.False(Directory.Exists(Path.Combine(keyspaces, "empty-key")));

        Assert.Throws<ArgumentException>(() => KvSortedSnapshot.Create(
            keyspaces, "bad/name", [Entry("issuer:001", "first")], 1));

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => KvSortedSnapshot.Create(
            keyspaces, "canceled", [Entry("issuer:001", "first")], 1, canceled.Token));
        Assert.False(Directory.Exists(Path.Combine(keyspaces, "canceled")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private IReadOnlyList<KvEntry> ReadAll(string name)
    {
        using var manager = new KvKeyspaceManager(_root);
        using KvReadSnapshot snapshot = manager.Open(name).AcquireReadSnapshot();
        using KvRangeCursor cursor = snapshot.OpenRangeCursor(new KvRangeScanOptions { PageSize = 2 });
        var entries = new List<KvEntry>();
        for (IReadOnlyList<KvEntry> page = cursor.ReadNextPage(); page.Count > 0; page = cursor.ReadNextPage())
            entries.AddRange(page);
        return entries;
    }

    private static KvEntry Entry(string key, string value)
        => new(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(value), 1);
}
