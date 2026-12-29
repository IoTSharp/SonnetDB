using System.Globalization;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DotnetPoi.HSLF.UserModel;
using DotnetPoi.HWPF.UserModel;
using OfficeIMO.OpenDocument;
using OfficeIMO.Rtf;
using SonnetDB.SemanticContent;
using XLibur.Excel;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using S = DocumentFormat.OpenXml.Spreadsheet;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace SonnetDB.DocumentParsing;

internal static class OfficeTextParser
{
    private static OpenSettings Settings(DocumentText output) => new()
    {
        AutoSave = false,
        MaxCharactersInPart = output.Limits.MaxDecompressedBytes,
    };

    internal static void Word(Stream input, DocumentText output, bool layoutAware)
    {
        using var document = WordprocessingDocument.Open(input, false, Settings(output));
        var main = document.MainDocumentPart ?? throw new InvalidDataException();
        int paragraph = 0, table = 0;
        ReadPart(main);
        if (!layoutAware)
        {
            foreach (var part in main.HeaderParts.Cast<OpenXmlPart>().Concat(main.FooterParts)
                .OrderBy(p => p.Uri.OriginalString, StringComparer.Ordinal))
                ReadPart(part);
        }
        if (main.FootnotesPart is { } footnotes) ReadPart(footnotes);
        if (main.EndnotesPart is { } endnotes) ReadPart(endnotes);

        void ReadPart(OpenXmlPart part)
        {
            string path = part.Uri.OriginalString.TrimStart('/');
            var layout = layoutAware && part == main ? new LayoutText(path, output) : null;
            int heading = 0;
            using var reader = OpenXmlReader.Create(part);
            var tables = new Stack<Table>();
            var text = new StringBuilder();
            bool body = false;
            int depth = 0;
            while (reader.Read())
            {
                output.Token.ThrowIfCancellationRequested();
                if (reader.Depth > 128) throw new InvalidDataException();
                var type = reader.ElementType;
                if (reader.IsStartElement)
                {
                    if (type == typeof(W.Body)) body = true;
                    if (type == typeof(W.AltChunk)) throw new InvalidDataException();
                    if (type == typeof(W.Table)) tables.Push(new(++table));
                    if (type == typeof(W.TableRow) && tables.TryPeek(out var row))
                    {
                        row.Row++;
                        row.Column = 0;
                    }
                    if (type == typeof(W.TableCell) && tables.TryPeek(out var cell)) cell.Column++;
                    if (type == typeof(W.Paragraph))
                    {
                        depth++;
                        if (depth == 1) heading = 0;
                    }
                    if (depth == 0) continue;
                    if (layout is not null && (type == typeof(W.ParagraphStyleId) || type == typeof(W.OutlineLevel)))
                    {
                        string? value = reader.Attributes.FirstOrDefault(a => a.LocalName == "val").Value;
                        if (type == typeof(W.OutlineLevel) && value is [>= '0' and <= '5'])
                            heading = value[0] - '0' + 1;
                        else if (type == typeof(W.ParagraphStyleId) && value is { Length: 8 }
                            && value.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) && value[7] is >= '1' and <= '6')
                            heading = value[7] - '0';
                    }
                    if (type == typeof(W.Text)) text.Append(reader.GetText());
                    if (type == typeof(W.TabChar)) text.Append('\t');
                    if (type == typeof(W.Break) || type == typeof(W.CarriageReturn)) text.Append('\n');
                    if (text.Length > output.Remaining && text.Length > 0) throw new InvalidDataException();
                }
                else if (reader.IsEndElement)
                {
                    if (type == typeof(W.Table)) tables.Pop();
                    if (type != typeof(W.Paragraph) || --depth != 0) continue;
                    paragraph++;
                    var location = tables.TryPeek(out var current)
                        ? new SemanticContentSourceLocation(SemanticContentSourceKind.TableCell, path,
                            paragraphNumber: paragraph, tableNumber: current.Number, rowNumber: current.Row, columnNumber: current.Column)
                        : new SemanticContentSourceLocation(SemanticContentSourceKind.Paragraph, path, paragraphNumber: paragraph);
                    if (paragraph > output.Limits.MaxParagraphs) throw new InvalidDataException();
                    if (layout is null)
                        output.Add(text.ToString(), location, FormattableString.Invariant($"{path}:paragraph:{paragraph}"));
                    else
                    {
                        layout.NextBlock(location);
                        string content = text.ToString();
                        if (heading > 0 && tables.Count == 0 && !string.IsNullOrWhiteSpace(content))
                            layout.Heading(heading, content);
                        else
                            layout.Append(content, standalone: tables.Count != 0);
                    }
                    text.Clear();
                }
            }
            if ((part == main && !body) || tables.Count != 0 || depth != 0) throw new InvalidDataException();
            layout?.Finish();
        }
    }

    private sealed class Table(int number)
    {
        internal int Number => number;
        internal int Row;
        internal int Column;
    }

    internal static void Slides(Stream input, DocumentText output)
    {
        using var document = PresentationDocument.Open(input, false, Settings(output));
        var part = document.PresentationPart ?? throw new InvalidDataException();
        var ids = part.Presentation?.SlideIdList ?? throw new InvalidDataException();
        foreach (var id in ids.Elements<P.SlideId>())
        {
            int number = output.NextPart();
            string rel = id.RelationshipId?.Value ?? throw new InvalidDataException();
            var slide = part.GetPartById(rel) as SlidePart ?? throw new InvalidDataException();
            var text = new StringBuilder();
            using var reader = OpenXmlReader.Create(slide);
            while (reader.Read())
            {
                output.Token.ThrowIfCancellationRequested();
                if (reader.Depth > 128) throw new InvalidDataException();
                if (!reader.IsStartElement) continue;
                if (reader.ElementType == typeof(A.Text)) text.Append(reader.GetText());
                if (text.Length > 0 && (reader.ElementType == typeof(A.Paragraph) || reader.ElementType == typeof(A.Break)))
                    text.Append('\n');
                if (text.Length > Math.Max(output.Remaining, 0)) throw new InvalidDataException();
            }
            output.Add(text.ToString(), new(SemanticContentSourceKind.Slide, slide.Uri.OriginalString) { PartNumber = number });
        }
    }

    internal static void Legacy(Stream input, bool word, DocumentText output)
    {
        // 旧 Office 只读取主文本，不加载宏、对象或外部链接。
        if (word)
        {
            using var doc = new HWPFDocument(input);
            foreach (var line in doc.getText().Replace('\a', '\t').ReplaceLineEndings("\n").Split('\n'))
                output.Paragraph(line, "WordDocument");
            return;
        }
        using var ppt = new HSLFSlideShow(input);
        foreach (var slide in ppt.getSlides())
        {
            int number = output.NextPart();
            output.Add(string.Join('\n', slide.getTextParagraphs()),
                new(SemanticContentSourceKind.Slide, "PowerPoint Document") { PartNumber = number });
        }
    }

    internal static void RichText(Stream input, DocumentText output)
    {
        var settings = RtfLoadOptions.UntrustedDefaults;
        settings.MaxInputBytes = output.Limits.MaxBytes;
        settings.Limits.MaxTextCharacters = output.Limits.MaxCharacters;
        settings.Limits.MaxSemanticBlocks = output.Limits.MaxParagraphs;
        using var document = RtfDocument.Load(input, settings, output.Token);
        foreach (var paragraph in document.Paragraphs)
            output.Paragraph(paragraph.ToPlainText(), "RTF");
    }

    internal static void Sheets(Stream stream, string mime, DocumentText output, bool layout)
    {
        if (mime.StartsWith("text/", StringComparison.Ordinal))
        {
            ReadDelimited(stream, mime == "text/csv" ? ',' : '\t', output, layout);
            return;
        }

        if (mime == "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")
        {
            ReadXlsxWithXLibur(stream, output, layout);
            return;
        }

        using var workbook = SpreadsheetDocument.Open(stream, false);
        WorkbookPart workbookPart = workbook.WorkbookPart
            ?? throw new InvalidDataException("XLSX 缺少工作簿部件。");
        S.SharedStringTable? sharedTable = workbookPart.SharedStringTablePart?.SharedStringTable;
        string[] shared = sharedTable is null
            ? []
            : sharedTable.Elements<S.SharedStringItem>().Select(static item => item.InnerText).ToArray();
        if (shared.Sum(static item => item.Length) > output.Limits.MaxCharacters)
            throw new InvalidDataException("XLSX 共享字符串超过正文预算。");
        S.Workbook workbookRoot = workbookPart.Workbook
            ?? throw new InvalidDataException("XLSX 工作簿 XML 缺失。");
        var sheets = workbookRoot.Sheets?.Elements<S.Sheet>().ToArray()
            ?? throw new InvalidDataException("XLSX 缺少工作表。");
        long cells = 0;
        int sheetIndex = 0;
        foreach (S.Sheet sheet in sheets)
        {
            output.Token.ThrowIfCancellationRequested();
            WorksheetPart worksheet = (WorksheetPart)workbookPart.GetPartById(
                sheet.Id?.Value ?? throw new InvalidDataException("XLSX 工作表关系缺失。"));
            S.Worksheet worksheetRoot = worksheet.Worksheet
                ?? throw new InvalidDataException("XLSX 工作表 XML 缺失。");
            S.SheetData? data = worksheetRoot.GetFirstChild<S.SheetData>();
            if (data is null)
                continue;
            int rowNumber = 0;
            foreach (S.Row row in data.Elements<S.Row>())
            {
                output.Token.ThrowIfCancellationRequested();
                var values = new List<string>();
                foreach (S.Cell cell in row.Elements<S.Cell>())
                {
                    if (++cells > 2_000_000)
                        throw new InvalidDataException("表格超过单元格预算。");
                    values.Add(ReadCell(cell, shared));
                }
                if (values.Count > 16_384)
                    throw new InvalidDataException("表格列数超过预算。");
                output.Add(string.Join('\t', values), new(
                    SemanticContentSourceKind.SheetRow,
                    sheet.Name?.Value ?? $"Sheet{sheetIndex + 1}",
                    rowNumber: ++rowNumber)
                { PartNumber = sheetIndex + 1 });
            }
            sheetIndex++;
        }
    }

    private static void ReadXlsxWithXLibur(Stream stream, DocumentText output, bool layout)
    {
        using var workbook = new XLWorkbook(stream);
        foreach (IXLWorksheet sheet in workbook.Worksheets)
        {
            output.Token.ThrowIfCancellationRequested();
            int sheetNumber = output.NextPart();
            var rows = new SpreadsheetRows(output, sheet.Name, sheetNumber, layout);
            foreach (IXLRow row in sheet.Rows())
            {
                output.Token.ThrowIfCancellationRequested();
                IXLCell? lastCell = row.LastCellUsed();
                if (lastCell is null)
                    continue;
                int lastColumn = lastCell.Address.ColumnNumber;
                if (lastColumn > 16_384)
                    throw new InvalidDataException("表格列数超过预算。");
                var values = new string[lastColumn];
                for (int column = 1; column <= lastColumn; column++)
                {
                    output.Token.ThrowIfCancellationRequested();
                    values[column - 1] = row.Cell(column).GetString();
                    if (values[column - 1].Length > output.Remaining)
                        throw new InvalidDataException("表格正文超过预算。");
                }
                rows.Add(values, row.RowNumber());
            }
            rows.Finish();
        }
    }

    private static string ReadCell(S.Cell cell, IReadOnlyList<string> shared)
    {
        string value = cell.CellValue?.Text ?? cell.InlineString?.InnerText ?? string.Empty;
        if (cell.DataType?.Value == S.CellValues.SharedString
            && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
            value = index >= 0 && index < shared.Count ? shared[index] : throw new InvalidDataException("XLSX 共享字符串索引无效。");
        return value.Replace('\0', ' ');
    }

    private static void ReadDelimited(Stream stream, char separator, DocumentText output, bool layout)
    {
        using var reader = new StreamReader(stream, RagDocumentContractHelpers.StrictUtf8,
            detectEncodingFromByteOrderMarks: true, bufferSize: 32 * 1024, leaveOpen: true);
        var rows = new SpreadsheetRows(output, "data", 1, layout);
        for (int rowNumber = 1; rowNumber <= output.Limits.MaxParagraphs + 1; rowNumber++)
        {
            output.Token.ThrowIfCancellationRequested();
            string? line = reader.ReadLine();
            if (line is null) break;
            if (rowNumber > output.Limits.MaxParagraphs) throw new InvalidDataException("分隔文本行数超过预算。");
            rows.Add(ParseDelimitedLine(line, separator, output), rowNumber);
        }
        rows.Finish();
    }

    private static string[] ParseDelimitedLine(string line, char separator, DocumentText output)
    {
        var values = new List<string>();
        var value = new StringBuilder();
        bool quoted = false;
        for (int index = 0; index < line.Length; index++)
        {
            if ((index & 1023) == 0) output.Token.ThrowIfCancellationRequested();
            char current = line[index];
            if (current == '"')
            {
                if (quoted && index + 1 < line.Length && line[index + 1] == '"')
                    value.Append(line[++index]);
                else
                    quoted = !quoted;
            }
            else if (current == separator && !quoted)
            {
                if (values.Count == 16_383) throw new InvalidDataException("表格列数超过预算。");
                values.Add(value.ToString());
                value.Clear();
            }
            else
                value.Append(current);
        }
        if (quoted)
            throw new InvalidDataException("分隔文本引号未闭合。");
        values.Add(value.ToString());
        return values.ToArray();
    }

    internal static void OpenDocument(Stream input, string kind, DocumentText output)
    {
        var options = new OdfLoadOptions
        {
            MaxInputBytes = output.Limits.MaxBytes,
            MaxEntries = output.Limits.MaxZipEntries,
            MaxEntryUncompressedBytes = output.Limits.MaxDecompressedBytes,
            MaxTotalUncompressedBytes = output.Limits.MaxDecompressedBytes,
            MaxXmlCharacters = output.Limits.MaxDecompressedBytes,
            MaxXmlDepth = 128,
        };
        if (kind == "presentation")
        {
            using var presentation = OdpDocument.Load(input, options, output.Token);
            foreach (var slide in presentation.Slides)
            {
                int index = output.NextPart();
                var paragraphs = slide.Shapes.OfType<OdpTextBox>().SelectMany(box => box.Paragraphs);
                output.Add(string.Join('\n', paragraphs.Select(p => p.Text)),
                    new(SemanticContentSourceKind.Slide, slide.Name) { PartNumber = index });
            }
        }
        else if (kind == "spreadsheet")
        {
            using var workbook = OdsDocument.Load(input, options, output.Token);
            foreach (var sheet in workbook.Sheets)
            {
                int index = output.NextPart();
                foreach (var row in sheet.RowRuns)
                {
                    output.Token.ThrowIfCancellationRequested();
                    var cells = row.CellRuns.Where(cell => !string.IsNullOrWhiteSpace(cell.Text));
                    string value = string.Join('\t', cells.Select(cell => cell.Text));
                    if (value.Length == 0) continue;
                    output.Add(
                        value,
                        new(SemanticContentSourceKind.SheetRow, sheet.Name,
                            rowNumber: checked((int)row.StartRow))
                        { PartNumber = index });
                }
            }
        }
        else
        {
            using var word = OdtDocument.Load(input, options, output.Token);
            foreach (var block in word.ContentBlocks)
            {
                output.Token.ThrowIfCancellationRequested();
                if (block.Paragraph is { } p) output.Paragraph(p.Text, "content.xml");
                if (block.Table is { } table)
                    foreach (var row in table.Rows)
                        output.Paragraph(string.Join('\t', row.Cells.Select(cell => cell.Text)), "content.xml");
            }
        }
    }
}
