using System.Text;
using SonnetDB.SemanticContent;

namespace SonnetDB.DocumentParsing;

/// <summary>按阅读顺序合并同节短段。标题上下文属于快照正文，偏移、hash 和向量输入始终一致。</summary>
internal sealed class LayoutText(string part, DocumentText output)
{
    private static readonly int TargetLength = new RagTextChunkingOptions().MaxCharacters;
    private readonly string?[] _titles = new string?[6];
    private readonly StringBuilder _body = new();
    private int _block;
    private SemanticContentSourceLocation? _first;
    private SemanticContentSourceLocation? _current;
    private SemanticContentSourceLocation? _pendingTitle;
    private int? _parentSectionNumber;
    private int _level;
    private bool _emitted;
    private string _context = string.Empty;

    internal void NextBlock(SemanticContentSourceLocation? location = null)
    {
        output.Token.ThrowIfCancellationRequested();
        if (++_block > output.Limits.MaxParagraphs)
            throw new InvalidDataException("版面块数量超过预算。");
        _current = location ?? new(SemanticContentSourceKind.Paragraph, part, paragraphNumber: _block);
    }

    internal void Heading(int level, string title)
    {
        if (level is < 1 or > 6 || string.IsNullOrWhiteSpace(title))
            throw new InvalidDataException("标题层级或内容无效。");
        FlushBody();
        if (level <= _level) FlushTitle();
        _level = level;
        Array.Clear(_titles, level - 1, _titles.Length - level + 1);
        _titles[level - 1] = title.Trim();
        _context = string.Join(" / ", _titles.Where(t => t is not null));
        _pendingTitle = _current;
        _parentSectionNumber = _current!.ParagraphNumber;
        // 异常长的标题只收录一次，避免长前缀在后续每个块中放大。
        if (_context.Length > TargetLength / 3)
        {
            FlushTitle();
            Array.Clear(_titles);
            _context = string.Empty;
        }
    }

    internal void Append(string text, bool standalone)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        if (standalone || _body.Length + 1 + text.Length > TargetLength) FlushBody();
        if (_body.Length == 0)
        {
            _first = _current;
            if (_context.Length > 0) _body.Append(_context).Append('\n');
            _pendingTitle = null;
        }
        else
        {
            _body.Append('\n');
        }
        if (text.Length > output.Remaining - _body.Length) throw new InvalidDataException("版面正文超过预算。");
        _body.Append(text);
        if (standalone) FlushBody();
    }

    internal void Finish()
    {
        FlushBody();
        FlushTitle();
        if (!_emitted) throw new InvalidDataException("文档没有可索引的正文。");
    }

    private void FlushTitle()
    {
        if (_pendingTitle is null) return;
        Emit(_context, _pendingTitle);
        _pendingTitle = null;
    }

    private void FlushBody()
    {
        if (_body.Length == 0) return;
        Emit(_body.ToString(), _first!);
        _body.Clear();
    }

    private void Emit(string text, SemanticContentSourceLocation location)
    {
        output.Add(text, location, FormattableString.Invariant($"{location.Kind}:paragraph:{location.ParagraphNumber}"),
            _parentSectionNumber);
        _emitted = true;
    }
}
