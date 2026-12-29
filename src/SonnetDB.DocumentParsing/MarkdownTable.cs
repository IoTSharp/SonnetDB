using System.Text;
using SonnetDB.SemanticContent;

namespace SonnetDB.DocumentParsing;

/// <summary>仅展开有明确表头和固定列数的 Markdown 管线表。无法确认结构时由调用方保留整块原文。</summary>
internal static class MarkdownTable
{
    private const int MaxColumns = 128;
    private const int MaxHeaderLength = 4096;

    internal static bool LooksLikeDivider(ReadOnlySpan<char> line)
    {
        var start = line.TrimStart();
        if (start.StartsWith("|")) start = start[1..].TrimStart();
        return !start.IsEmpty && (start[0] is '-' or ':') && line.Contains('|');
    }

    internal static int AppendRows(string table, string part, int tableNumber, int firstBlock,
        LayoutText layout, CancellationToken token)
    {
        Span<Range> cells = stackalloc Range[MaxColumns];
        var lines = table.AsSpan().EnumerateLines();
        if (!lines.MoveNext() || lines.Current.Length > MaxHeaderLength) return 0;
        int columns = Split(lines.Current, cells, token);
        if (columns == 0) return 0;
        var headers = new string[columns];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < columns; i++)
        {
            string name = Value(lines.Current[cells[i]]);
            if (!name.Any(char.IsLetterOrDigit) || !names.Add(name)) return 0;
            headers[i] = name;
        }

        if (!lines.MoveNext() || Split(lines.Current, cells, token) != columns) return 0;
        for (int i = 0; i < columns; i++)
            if (!IsDivider(lines.Current[cells[i]])) return 0;

        // 先用枚举器副本检查全部数据行，避免遇到末行缺列时已经输出了部分表格。
        var check = lines;
        while (check.MoveNext())
        {
            if (Split(check.Current, cells, token) != columns) return 0;
            bool hasData = false;
            for (int i = 0; i < columns; i++)
            {
                var cell = check.Current[cells[i]].Trim();
                if (!cell.IsEmpty && !IsDivider(cell)) hasData = true;
            }
            if (!hasData) return 0;
        }

        int rows = 0;
        var text = new StringBuilder();
        while (lines.MoveNext())
        {
            // 表头是第 1 行，分隔行不占行号。沿用表格起始段号，每个数据行占一个块。
            layout.NextBlock(new SemanticContentSourceLocation(SemanticContentSourceKind.Paragraph, part,
                paragraphNumber: firstBlock + rows, tableNumber: tableNumber, rowNumber: rows + 2));
            Split(lines.Current, cells, token);
            text.Clear();
            for (int i = 0; i < columns; i++)
            {
                if (i != 0) text.Append('\t');
                text.Append(headers[i]).Append(':');
                string value = Value(lines.Current[cells[i]]);
                if (value.Length != 0) text.Append(' ').Append(value);
            }
            layout.Append(text.ToString(), standalone: true);
            rows++;
        }
        return rows;
    }

    private static string Value(ReadOnlySpan<char> cell)
        => cell.Trim().ToString().Replace(@"\|", "|", StringComparison.Ordinal);

    private static bool IsDivider(ReadOnlySpan<char> cell)
    {
        cell = cell.Trim();
        if (cell.StartsWith(":")) cell = cell[1..];
        if (cell.EndsWith(":")) cell = cell[..^1];
        return cell.Length >= 3 && cell.Trim('-').IsEmpty;
    }

    private static int Split(ReadOnlySpan<char> line, Span<Range> cells, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (line.StartsWith("    ") || line.TrimStart(' ').StartsWith("\t")) return 0;
        line = line.TrimEnd();
        int start = line.Length - line.TrimStart(' ').Length;
        bool framed = start < line.Length && line[start] == '|';
        if (framed) start++;
        int count = 0;
        for (int i = start; i < line.Length; i++)
        {
            // 转义对每次消耗两个字符，也要经过取消检查。
            if ((i & 4095) < 2) token.ThrowIfCancellationRequested();
            // 代码、链接、HTML 或单元格内嵌制表符可能改变列边界，保留原文。
            if (line[i] is '`' or '[' or ']' or '<' or '>' or '\t') return 0;
            if (line[i] == '\\' && i + 1 < line.Length && (line[i + 1] is '\\' or '|'))
            {
                i++;
                continue;
            }
            if (line[i] != '|') continue;
            if (count == cells.Length) return 0;
            cells[count++] = start..i;
            start = i + 1;
        }
        if (!framed && count == 0) return 0;
        if (start < line.Length)
        {
            if (count == cells.Length) return 0;
            cells[count++] = start..line.Length;
        }
        return count;
    }
}
