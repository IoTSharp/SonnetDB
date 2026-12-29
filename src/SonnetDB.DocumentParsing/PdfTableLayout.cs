using SonnetDB.SemanticContent;
using UglyToad.PdfPig.Content;

namespace SonnetDB.DocumentParsing;

/// <summary>仅识别内容流与视觉顺序一致、列起点稳定的单页水平表格。所有切片均来自原抽取文本。</summary>
internal sealed record PdfTableLayout(int Start, int End, string[][] Rows)
{
    private const int MaxPageCharacters = 32_768;
    private const int MaxLines = 1_024;
    private const int MaxColumns = 32;
    private const int MaxCellCharacters = 128;
    private const double ColumnTolerance = 2;

    internal static List<PdfTableLayout>? Find(Page page, string text, CancellationToken token, ref int remainingCells)
    {
        if (page.Rotation.Value != 0 || text.Length > MaxPageCharacters
            || page.Letters.Count is < 6 or > MaxPageCharacters)
            return null;

        var lines = MapLines(page, text, token);
        if (lines is null) return null;
        List<PdfTableLayout>? tables = null;
        for (int first = 0; first < lines.Count; first++)
        {
            token.ThrowIfCancellationRequested();
            if (lines[first].Cells.Count < 2) continue;
            // 连续的宽间距多列行须作为整体校验。不能从错位、缺列的一组中截出貌似规则的前缀。
            int last = first;
            for (int next = first + 1; next < lines.Count; next++)
            {
                token.ThrowIfCancellationRequested();
                if (lines[next].Cells.Count < 2 || lines[last].Y - lines[next].Y > 3.5 * lines[last].Size)
                    break;
                last = next;
            }
            if (last - first >= 2 && Validate(lines, first, last, text, token))
            {
                int columns = lines[first].Cells.Count;
                int count = (last - first + 1) * columns;
                if (count > remainingCells) throw new InvalidDataException("PDF 表格单元格数超过段落预算。");
                remainingCells -= count;
                var rows = new string[last - first + 1][];
                for (int i = first; i <= last; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var row = new string[columns];
                    for (int column = 0; column < columns; column++)
                    {
                        var cell = lines[i].Cells[column];
                        row[column] = text[cell.Start..cell.End];
                    }
                    rows[i - first] = row;
                }
                (tables ??= []).Add(new(lines[first].Cells[0].Start, lines[last].Cells[^1].End, rows));
            }
            first = last;
        }
        return tables;
    }

    internal void Write(DocumentText output, string part, int page, int table, ref int paragraph)
    {
        for (int row = 0; row < Rows.Length; row++)
        {
            for (int column = 0; column < Rows[row].Length; column++)
            {
                output.Token.ThrowIfCancellationRequested();
                // 表头单独定位。数据单元格同时带上首列，避免不同设备的同一指标失去行语境。
                string value = Rows[row][column];
                if (row > 0)
                {
                    value = $"{Rows[0][column]}: {value}";
                    if (column > 0) value = $"{Rows[0][0]}: {Rows[row][0]}\t{value}";
                }
                output.Add(value, new(SemanticContentSourceKind.TableCell, part, pageNumber: page,
                    paragraphNumber: ++paragraph, tableNumber: table, rowNumber: row + 1, columnNumber: column + 1),
                    FormattableString.Invariant($"page:{page}:table:{table}:row:{row + 1}:column:{column + 1}"));
            }
        }
    }

    private static List<Line>? MapLines(Page page, string text, CancellationToken token)
    {
        var lines = new List<Line>();
        Line? line = null;
        int end = 0;
        double right = 0;
        foreach (var letter in page.Letters)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(letter.Value)) continue;
            double x = letter.StartBaseLine.X;
            double y = letter.StartBaseLine.Y;
            double size = letter.PointSize;
            double advance = letter.EndBaseLine.X;
            if (letter.TextOrientation != TextOrientation.Horizontal || size is not (>= 3 and <= 72)
                || !(x >= 0 && advance > x && advance <= page.Width && y >= 0 && y <= page.Height))
                return null;

            // PdfPig 可补空格和换行。非空白字形须逐字匹配，且上下换行必须与基线变化对应。
            int start = text.Length - text.AsSpan(end).TrimStart().Length;
            if (!text.AsSpan(start).StartsWith(letter.Value, StringComparison.Ordinal)) return null;
            bool newLine = line is null || Math.Abs(y - line.Y) > 0.5;
            if (end != 0 && newLine != text.AsSpan(end, start - end).Contains('\n')) return null;
            end = start + letter.Value.Length;
            if (line is null || newLine)
            {
                if (lines.Count >= MaxLines || (line is not null && y >= line.Y)) return null;
                line = new(y, size);
                lines.Add(line);
            }
            else if (x < right - 1 || Math.Abs(size - line.Size) > 0.5)
            {
                return null;
            }

            if (newLine || x - right >= Math.Max(14, 1.5 * size))
            {
                if (line.Cells.Count >= MaxColumns) return null;
                line.Cells.Add(new(x, start, end));
            }
            else
            {
                line.Cells[^1] = line.Cells[^1] with { End = end };
            }
            right = advance;
        }
        return end == text.Length ? lines : null;
    }

    private static bool Validate(List<Line> lines, int first, int last, string text, CancellationToken token)
    {
        var header = lines[first];
        var data = lines[first + 1];
        double pitch = header.Y - data.Y;
        if (pitch < data.Size || pitch > 3.5 * data.Size) return false;
        // 紧挨表格、间距与数据行相同的单列可能是缺项或折行，不能据此假定表格已结束。
        if ((first > 0 && header.Y + pitch * 1.25 >= lines[first - 1].Y)
            || (last + 1 < lines.Count && lines[last].Y - pitch * 1.25 <= lines[last + 1].Y))
            return false;
        for (int i = first + 1; i <= last; i++)
        {
            token.ThrowIfCancellationRequested();
            if (lines[i].Cells.Count != header.Cells.Count || Math.Abs(lines[i].Size - data.Size) > 0.5
                || Math.Abs(lines[i - 1].Y - lines[i].Y - pitch) > pitch * 0.2)
                return false;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool distinctHeader = header.Size >= data.Size + 1;
        for (int index = 0; index < header.Cells.Count; index++)
        {
            var label = header.Cells[index];
            string name = text[label.Start..label.End];
            if (name.Length > 64 || !name.Any(char.IsLetter) || char.IsDigit(name[0]) || !names.Add(name))
                return false;
            bool dataColumn = !name.Any(char.IsDigit);
            for (int i = first; i <= last; i++)
            {
                token.ThrowIfCancellationRequested();
                var cell = lines[i].Cells[index];
                if (Math.Abs(cell.X - label.X) > ColumnTolerance || cell.End - cell.Start > MaxCellCharacters)
                    return false;
                var value = text.AsSpan(cell.Start, cell.End - cell.Start);
                if (value[^1] is '.' or '。' or '!' or '！' or '?' or '？' or ';' or '；'
                    || value.ContainsAny('\t', '\n', '\r'))
                    return false;
                if (i > first && !IsMeasurementOrCode(value)) dataColumn = false;
            }
            distinctHeader |= dataColumn;
        }
        // 等字号、无数值证据的多栏短文无法可靠区分首行标题和正文。
        return distinctHeader;
    }

    // 允许紧凑的设备编号和带单位的测量值。正文中的步骤编号不足以证明一列是数据。
    private static bool IsMeasurementOrCode(ReadOnlySpan<char> value)
    {
        if (value.Length > 32 || !value.ContainsAnyInRange('0', '9')) return false;
        if (value[0] is '+' or '-') value = value[1..];
        int space = value.IndexOf(' ');
        if (space >= 0) return char.IsDigit(value[0]) && !value[(space + 1)..].Contains(' ');
        return char.IsAsciiLetterOrDigit(value[0]);
    }

    private sealed class Line(double y, double size)
    {
        internal double Y { get; } = y;
        internal double Size { get; } = size;
        internal List<Cell> Cells { get; } = [];
    }

    private readonly record struct Cell(double X, int Start, int End);
}
