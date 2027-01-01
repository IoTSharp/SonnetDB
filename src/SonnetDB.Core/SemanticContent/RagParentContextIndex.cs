using System.Text;

namespace SonnetDB.SemanticContent;

/// <summary>只索引本次授权扫描得到的分块引用。绝不从快照全文切片，也不在重排后重开 active。</summary>
internal sealed class RagParentContextIndex
{
    private sealed record Entry(SemanticSearchCandidate Chunk, int SectionNumber, long? Start);
    private readonly Dictionary<(string ContentId, int Ordinal), Entry?> _byPosition = [];
    private readonly Dictionary<string, int> _ordinals = new(StringComparer.Ordinal);

    internal void Add(SemanticSearchCandidate chunk, RagIngestionChunkDocument document)
    {
        var key = (chunk.ContentId, document.Ordinal);
        // 自定义清单的序号可能稀疏或重复。遇到歧义时该位置两侧都不可跨越。
        if (document.ParentSectionNumber is not > 0 || _byPosition.ContainsKey(key))
        {
            _byPosition[key] = null;
            return;
        }
        _byPosition.Add(key, new(chunk, document.ParentSectionNumber.Value, document.StartOffset));
        _ordinals.Add(chunk.Id, document.Ordinal);
    }

    internal IReadOnlyList<SemanticSearchHit> Expand(IReadOnlyList<SemanticSearchHit> hits,
        SemanticSearchFusionOptions options, CancellationToken token)
    {
        int remaining = options.MaxParentContextCharacters;
        var results = hits.ToArray();
        for (int i = 0; i < results.Length && remaining > 0; i++)
        {
            token.ThrowIfCancellationRequested();
            var hit = results[i];
            if (hit.Text.Length >= remaining || !_ordinals.TryGetValue(hit.Id, out int ordinal)
                || _byPosition[(hit.ContentId, ordinal)] is not { } center)
                continue;
            var context = Build(center, ordinal, remaining, options.MaxParentContextChunks, token);
            if (context is null) continue;
            results[i] = hit with { ParentContext = context };
            remaining -= context.Text.Length;
        }
        token.ThrowIfCancellationRequested();
        return Array.AsReadOnly(results);
    }

    private RagParentContext? Build(Entry center, int ordinal, int budget, int limit, CancellationToken token)
    {
        int left = ordinal, right = ordinal, length = center.Chunk.Text.Length;
        bool before = true, after = true;
        // 先近后远，同距先取前文。任一侧遇到空洞、越界或超预算即封闭该侧。
        for (int distance = 1; distance < limit && (before || after); distance++)
        {
            token.ThrowIfCancellationRequested();
            if (before)
            {
                before = left > 0 && TryExtend(left - 1, left);
                if (before) left--;
            }
            if (right - left + 1 >= limit) break;
            if (after)
            {
                after = right < int.MaxValue && TryExtend(right, right + 1);
                if (after) right++;
            }
            if (right - left + 1 >= limit) break;
        }
        if (left == right) return null;

        var text = new StringBuilder(length);
        var citations = new RagContextCitation[right - left + 1];
        Entry? previous = null;
        for (int i = 0; i < citations.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Entry current = At(left + i)!;
            int overlap = previous is null ? 0 : Overlap(previous, current);
            if (overlap < 0) text.Append('\n');
            var chunk = current.Chunk;
            text.Append(chunk.Text.AsSpan(Math.Max(0, overlap)));
            citations[i] = new(chunk.Id, chunk.Section, chunk.SourceLocation)
            {
                SourceMetadata = chunk.SourceMetadata,
                AuthorizationSnapshotId = chunk.AuthorizationSnapshotId,
            };
            previous = current;
        }
        return new(center.SectionNumber, text.ToString(), Array.AsReadOnly(citations))
        {
            AuthorizationSnapshotId = center.Chunk.AuthorizationSnapshotId,
        };

        Entry? At(int index) => _byPosition.GetValueOrDefault((center.Chunk.ContentId, index));

        bool TryExtend(int first, int second)
        {
            Entry? next = At(first < left ? first : second);
            if (next is null || next.SectionNumber != center.SectionNumber || next.Chunk.Source != center.Chunk.Source
                || next.Chunk.SourceLocation?.Part != center.Chunk.SourceLocation?.Part || next.Chunk.Text.Length > budget)
                return false;
            Entry a = At(first)!, b = At(second)!;
            int overlap = Overlap(a, b);
            if (overlap >= Math.Min(a.Chunk.Text.Length, b.Chunk.Text.Length)
                || (overlap > 0 && !a.Chunk.Text.AsSpan(^overlap..).SequenceEqual(b.Chunk.Text.AsSpan(0, overlap))))
                return false;
            int added = next.Chunk.Text.Length - overlap;
            if (added > budget - length) return false;
            length += added;
            return true;
        }
    }

    // -1 表示缺少精确连续偏移，使用一个换行符隔开，绝不读取间隙中的文字。
    private static int Overlap(Entry a, Entry b)
    {
        if (a.Start is not { } start || b.Start is not { } next) return -1;
        if (start < 0 || next <= start) return int.MaxValue;
        long delta = next - start;
        return delta > a.Chunk.Text.Length ? -1 : a.Chunk.Text.Length - (int)delta;
    }
}
