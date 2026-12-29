using System.Text;

namespace SonnetDB.DocumentParsing;

/// <summary>识别 ATX 标题、围栏代码和连续管线表格行。保留 Markdown 正文，不读取链接目标。</summary>
internal static class MarkdownLayoutReader
{
    internal static void Read(string markdown, string part, DocumentText output)
    {
        var layout = new LayoutText(part, output);
        var block = new StringBuilder();
        int blockNumber = 0, tableNumber = 0;
        bool table = false;
        char fence = default;
        int fenceLength = 0;
        var lines = markdown.AsSpan().EnumerateLines();
        while (lines.MoveNext())
        {
            output.Token.ThrowIfCancellationRequested();
            var line = lines.Current;
            var trimmed = line.TrimStart(' ');
            bool indented = line.Length - trimmed.Length >= 4 || trimmed.StartsWith("\t");
            if (fenceLength != 0)
            {
                block.Append('\n').Append(line);
                var suffix = trimmed.TrimStart(fence);
                if (!indented && trimmed.Length - suffix.Length >= fenceLength && suffix.Trim().IsEmpty)
                {
                    Flush(standalone: true);
                    fenceLength = 0;
                }
                continue;
            }

            if (!indented && (trimmed.StartsWith("```") || trimmed.StartsWith("~~~")))
            {
                Flush(table);
                fence = trimmed[0];
                fenceLength = trimmed.Length - trimmed.TrimStart(fence).Length;
                block.Append(line);
                continue;
            }

            int level = trimmed.Length - trimmed.TrimStart('#').Length;
            if (!indented && level is >= 1 and <= 6 && trimmed.Length > level
                && char.IsWhiteSpace(trimmed[level]) && !trimmed[level..].Trim().IsEmpty)
            {
                Flush(table);
                blockNumber++;
                layout.NextBlock();
                layout.Heading(level, trimmed[level..].ToString());
                continue;
            }
            // 无外框的表格需要看下一行，避免把普通正文中的管线符当成表头。
            var next = lines;
            bool row = trimmed.Contains('|') && (table || trimmed.StartsWith("|")
                || (next.MoveNext() && MarkdownTable.LooksLikeDivider(next.Current)));
            if (row != table || trimmed.IsWhiteSpace()) Flush(table);
            if (trimmed.IsWhiteSpace()) continue;
            table = row;
            if (block.Length > 0) block.Append('\n');
            block.Append(line);
        }
        Flush(table || fenceLength != 0);
        layout.Finish();

        void Flush(bool standalone)
        {
            if (block.Length == 0) return;
            string content = block.ToString();
            block.Clear();
            int rows = table && content.Contains('\n')
                ? MarkdownTable.AppendRows(content, part, ++tableNumber, blockNumber + 1, layout, output.Token)
                : 0;
            table = false;
            if (rows > 0)
            {
                blockNumber += rows;
                return;
            }
            blockNumber++;
            layout.NextBlock();
            layout.Append(content, standalone);
        }
    }
}
