using System.Runtime.CompilerServices;
using SonnetDB.DocumentParsing;
using SonnetDB.Engine;

namespace SonnetDB.SemanticSearch;

/// <summary>每个打开的库仅保留最近一次成功对象摄取的有界文本快照。缓存不持有库、原始字节或向量。</summary>
internal sealed class RagDocumentParseCache
{
    private readonly ConditionalWeakTable<Tsdb, Slot> _databases = new();

    private sealed class Slot
    {
        internal Published? Latest;
    }

    private sealed record Published(string Stream, long Revision, Batch Documents);

    internal Batch? Read(Tsdb database, string stream, long revision)
    {
        if (!_databases.TryGetValue(database, out var slot)) return null;
        var last = Volatile.Read(ref slot.Latest);
        return last?.Stream == stream && last.Revision == revision ? last.Documents : null;
    }

    internal void Publish(Tsdb database, string stream, long revision, Batch documents)
    {
        var slot = _databases.GetValue(database, static _ => new());
        lock (slot)
        {
            // 并发操作可能按相反顺序离开 writer。旧 revision 不能替换同一 stream 的新缓存。
            if (slot.Latest is { } last && last.Stream == stream && last.Revision > revision) return;
            Volatile.Write(ref slot.Latest, new Published(stream, revision, documents));
        }
    }

    internal sealed class Batch
    {
        private readonly Dictionary<RagDocumentSource, RagDocumentTextSnapshot> _items = [];
        private int _charactersLeft = 2 * 1024 * 1024;
        private int _blocksLeft = 4096;

        internal RagDocumentTextSnapshot? Find(RagDocumentSource source)
            => _items.TryGetValue(source, out var snapshot) && snapshot.ParserVersion == RagDocumentParser.ParserVersion
                ? snapshot : null;

        internal void Remember(RagDocumentSource source, RagDocumentTextSnapshot snapshot)
        {
            if (_items.Count >= RagDocumentBatch.MaxDocuments || snapshot.Text.Length > _charactersLeft
                || snapshot.Blocks.Count > _blocksLeft) return;
            if (_items.TryAdd(source, snapshot))
            {
                _charactersLeft -= snapshot.Text.Length;
                _blocksLeft -= snapshot.Blocks.Count;
            }
        }
    }
}
