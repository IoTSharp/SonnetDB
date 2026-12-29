using SonnetDB.SemanticContent;
using UglyToad.PdfPig.Content;

namespace SonnetDB.DocumentParsing;

/// <summary>按页暂存有界的正文、表格和页边证据，待重复页边确认后按原文顺序输出。</summary>
internal sealed class PdfPageLayout(DocumentText output, int pageCount)
{
    private const int MinimumPages = 3;
    private const int MaxLineLength = 80;
    private readonly List<(string Text, Evidence? Header, Evidence? Footer, List<PdfTableLayout>? Tables)> _pages = [];
    private readonly Dictionary<Margin, Evidence> _margins = [];
    private int _remainingCells = output.Limits.MaxParagraphs;
    private int _characters;
    private int _nonEmptyPages;

    internal void Collect(Page page, string text)
    {
        output.Token.ThrowIfCancellationRequested();
        // 与 DocumentText.Add 一样，先检查本页未裁剪长度。去重不能腾出后续页的输入预算。
        int separator = _characters == 0 ? 0 : 1;
        if (_pages.Count >= output.Limits.MaxParagraphs
            || text.Length > Math.Max(0, output.Limits.MaxCharacters - _characters - separator))
            throw new InvalidDataException("PDF 页文本总量或段落数超过预算。");
        text = text.ReplaceLineEndings("\n").Trim();
        if (text.Length == 0)
        {
            _pages.Add((text, null, null, null));
            return;
        }

        _characters += separator + text.Length;
        _nonEmptyPages++;
        var tables = PdfTableLayout.Find(page, text, output.Token, ref _remainingCells);
        Margin? header = pageCount >= MinimumPages && tables?[0].Start != 0
            ? Identify(page, text, header: true) : null;
        Margin? footer = pageCount >= MinimumPages && tables?[^1].End != text.Length
            ? Identify(page, text, header: false) : null;
        int start = header?.Text.Length + 1 ?? 0;
        int end = text.Length - (footer?.Text.Length + 1 ?? 0);
        if (start >= end || text.AsSpan(start, end - start).IsWhiteSpace())
        {
            _pages.Add((text, null, null, tables));
            return;
        }

        ReadOnlyMemory<char> body = text.AsMemory(start, end - start);
        _pages.Add((text, Observe(header, body), Observe(footer, body), tables));
    }

    internal void Write(string part)
    {
        int paragraph = 0;
        int tableNumber = 0;
        for (int number = 1; number <= _pages.Count; number++)
        {
            output.Token.ThrowIfCancellationRequested();
            var (text, header, footer, tables) = _pages[number - 1];
            int start = RepeatedLength(header);
            int end = text.Length - RepeatedLength(footer);
            var location = new SemanticContentSourceLocation(SemanticContentSourceKind.Page, part, pageNumber: number);
            if (tables is null)
            {
                output.Add(text[start..end], location, FormattableString.Invariant($"page:{number}"));
                paragraph++;
                continue;
            }

            int fragment = 0;
            foreach (var table in tables)
            {
                AddProse(start, table.Start);
                table.Write(output, part, number, ++tableNumber, ref paragraph);
                start = table.End;
            }
            AddProse(start, end);

            void AddProse(int from, int to)
            {
                if (text.AsSpan(from, to - from).IsWhiteSpace()) return;
                output.Add(text[from..to], location, FormattableString.Invariant($"page:{number}:text:{++fragment}"));
                paragraph++;
            }
        }
    }

    private Evidence? Observe(Margin? candidate, ReadOnlyMemory<char> body)
    {
        if (candidate is not { } margin) return null;
        if (!_margins.TryGetValue(margin, out Evidence? evidence))
        {
            _margins.Add(margin, new Evidence(margin.Text.Length + 1, body));
            return null; // 第一次出现始终保留在原页。
        }
        evidence.Count++;
        evidence.DifferentBodies |= !body.Span.SequenceEqual(evidence.FirstBody.Span);
        return evidence;
    }

    private int RepeatedLength(Evidence? evidence)
        => evidence is { Count: >= MinimumPages, DifferentBodies: true }
            && evidence.Count * 4 >= _nonEmptyPages * 3 ? evidence.Length : 0;

    private Margin? Identify(Page page, string text, bool header)
    {
        if (page.Rotation.Value != 0 || page.Letters.Count == 0) return null;
        int split = header ? text.IndexOf('\n') : text.LastIndexOf('\n');
        if (split < 0) return null;
        ReadOnlySpan<char> line = header ? text.AsSpan(0, split) : text.AsSpan(split + 1);
        if (line.Length is < 2 or > MaxLineLength || line.ContainsAny('\0', '\uFFFD')) return null;
        // 句子、操作提示和数值可能是有意重复的正文，即使位于页边也保留。
        bool containsLetter = false;
        foreach (char c in line)
        {
            if (!char.IsLetter(c)) continue;
            containsLetter = true;
            break;
        }
        if (!containsLetter || line.TrimEnd()[^1] is '.' or '。' or '!' or '！' or '?' or '？' or ':' or '：' or ';' or '；')
            return null;

        var anchor = header ? page.Letters[0] : page.Letters[^1];
        double y = anchor.StartBaseLine.Y;
        double edge = header ? page.Height - y : y;
        double size = anchor.PointSize;
        if (!(edge >= 0 && edge <= Math.Min(48, page.Height * 0.06) && size is > 0 and <= 12))
            return null;

        // 必须与内容流首行或末行逐字吻合，且与正文留有明显间隔。相同字号的正文不裁剪。
        int matched = 0;
        int bodyLetters = 0;
        int largerLetters = 0;
        foreach (var letter in page.Letters)
        {
            output.Token.ThrowIfCancellationRequested();
            double baseline = letter.StartBaseLine.Y;
            double distance = header ? y - baseline : baseline - y;
            if (letter.TextOrientation != TextOrientation.Horizontal || !double.IsFinite(distance)) return null;
            if (Math.Abs(distance) <= 0.25)
            {
                if (letter.PointSize != size || !line[matched..].StartsWith(letter.Value, StringComparison.Ordinal))
                    return null;
                matched += letter.Value.Length;
                continue;
            }
            if (distance < Math.Max(24, 2.5 * size) || (header ? matched < line.Length : matched != 0))
                return null;
            if (baseline < page.Height * 0.1 || baseline > page.Height * 0.9 || string.IsNullOrWhiteSpace(letter.Value))
                continue;
            bodyLetters++;
            if (letter.PointSize >= size + 1) largerLetters++;
        }
        if (matched != line.Length || bodyLetters < 8 || largerLetters * 2 <= bodyLetters) return null;
        return new Margin(header, line.ToString(), page.Width, page.Height, anchor.StartBaseLine.X, y, size);
    }

    private readonly record struct Margin(bool Header, string Text, double Width, double Height,
        double X, double Y, double PointSize);

    private sealed class Evidence(int length, ReadOnlyMemory<char> firstBody)
    {
        internal int Length { get; } = length;
        internal ReadOnlyMemory<char> FirstBody { get; } = firstBody;
        internal int Count { get; set; } = 1;
        internal bool DifferentBodies { get; set; }
    }
}
