using System.Text;
using SonnetDB.SemanticContent;

namespace SonnetDB.DocumentParsing;

/// <summary>每个工作表独立判定首个非空行。只有清晰且等宽的列才可建立字段和值的对应关系。</summary>
internal sealed class SpreadsheetRows(DocumentText output, string sheet, int number, bool layout)
{
    private bool _first = true;
    private string[]? _headers;
    private SemanticContentSourceLocation? _pending;

    internal void Add(string[] values, int row)
    {
        output.Token.ThrowIfCancellationRequested();
        var location = new SemanticContentSourceLocation(SemanticContentSourceKind.SheetRow, sheet,
            rowNumber: row)
        { PartNumber = number };
        if (layout && _first && values.Any(static value => !string.IsNullOrWhiteSpace(value)))
        {
            _first = false;
            if (IsHeader(values))
            {
                _headers = values;
                _pending = location;
                return;
            }
        }
        if (_headers is not null)
        {
            if (values.Length != _headers.Length)
            {
                // 列数变化可能表示第二张表。保留原文，后续行不再套用旧表头。
                Finish();
                _headers = null;
            }
            else if (values.Any(static value => !string.IsNullOrWhiteSpace(value)))
            {
                if (_pending is not null)
                {
                    output.Add(string.Empty, _pending);
                    _pending = null;
                }
                var text = new StringBuilder();
                for (int i = 0; i < values.Length; i++)
                {
                    output.Token.ThrowIfCancellationRequested();
                    if (i > 0) text.Append('\t');
                    text.Append(_headers[i].Trim()).Append(": ");
                    if (values[i].Length > output.Remaining - text.Length)
                        throw new InvalidDataException("含表头的行超过正文预算。");
                    text.Append(values[i]);
                }
                output.Add(text.ToString(), location);
                return;
            }
        }
        output.Add(string.Join('\t', values), location);
    }

    // 单行工作表也必须能作为普通行读取。
    internal void Finish()
    {
        if (_pending is null) return;
        output.Add(string.Join('\t', _headers!), _pending);
        _pending = null;
    }

    private static bool IsHeader(string[] values)
    {
        if (values.Length is < 2 or > 256) return false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in values)
        {
            if (raw.Length > 128 || raw.Any(char.IsControl) || !raw.Any(char.IsLetter) || !seen.Add(raw.Trim()))
                return false;
        }
        return true;
    }
}
