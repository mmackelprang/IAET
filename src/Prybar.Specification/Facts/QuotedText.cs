using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Prybar.Specification.Facts;

/// <summary>A copy in which quotes are looked for. A quote holds whole words: <c>max = 100</c> is not in <c>max = 1000</c>.</summary>
internal sealed class QuotedText
{
    private readonly string[] _lines;
    private readonly int[] _starts;
    private readonly SyntaxNode? _root;

    /// <param name="file">The copy.</param>
    /// <param name="text">Its text.</param>
    /// <param name="source">The same file when it is C# source.</param>
    public QuotedText(EvidenceFile file, string text, CSharpFile? source)
    {
        (File, Text) = (file, text);
        _lines = text.Split('\n');
        _starts = new int[_lines.Length];
        for (var i = 1; i < _lines.Length; i++)
            _starts[i] = _starts[i - 1] + _lines[i - 1].Length + 1;
        // Source that is nested too deep was not parsed.
        _root = source?.Root is { } root && root.FullSpan.Length == text.Length ? root : null;
    }

    public EvidenceFile File { get; }
    public string Text { get; }
    public int LineCount => _lines.Length;

    /// <summary>Whether the quote starts in this line, also when it ends inside a word.</summary>
    public bool HasAt(int line, string[] quote) => line >= 1 && line <= LineCount && PlacesIn(line, quote).Any();

    /// <summary>The lines in which the quote starts and does not go beyond the last one.</summary>
    /// <param name="quote">Its lines, without the space around each.</param>
    /// <param name="first">The first line to look at, counted from 1.</param>
    /// <param name="last">The last one.</param>
    public IEnumerable<int> LinesWith(string[] quote, int first, int last)
    {
        // Looking at each line by itself would take long for many quotes in a long file.
        for (var line = NextWith(quote[0], first); line > 0 && line + quote.Length - 1 <= last; line = NextWith(quote[0], line + 1))
        {
            if (SpansIn(line, quote).Any())
                yield return line;
        }
    }

    /// <summary>The next line with this part of a line, from this one on; 0 when there is none.</summary>
    private int NextWith(string part, int line)
    {
        if (line > LineCount)
            return 0;
        var at = Text.IndexOf(part, _starts[line - 1], StringComparison.Ordinal);
        if (at < 0)
            return 0;
        var index = Array.BinarySearch(_starts, at);
        return index >= 0 ? index + 1 : ~index;
    }

    /// <summary>The places in which the quote starts in this line and holds whole words.</summary>
    public IEnumerable<TextSpan> SpansIn(int line, string[] quote) => PlacesIn(line, quote).Where(p => IsEdge(p.Start) && IsEdge(p.End)).Select(p => TextSpan.FromBounds(p.Start, p.End));

    /// <summary>The tokens that have a part in this place; null when the file is not parsed.</summary>
    public IReadOnlyList<SyntaxToken>? TokensIn(TextSpan span) => _root is null ? null : [.. _root.DescendantTokens(span).Where(t => t.Span.OverlapsWith(span))];

    public string LineText(int line) => _lines[line - 1];

    /// <summary>The quote can be a part of a line, and it can go on in the next ones.</summary>
    private IEnumerable<(int Start, int End)> PlacesIn(int line, string[] quote)
    {
        var text = _lines[line - 1];
        var start = _starts[line - 1];
        if (quote is [var only])
        {
            for (var at = text.IndexOf(only, StringComparison.Ordinal); at >= 0; at = text.IndexOf(only, at + 1, StringComparison.Ordinal))
                yield return (start + at, start + at + only.Length);
            yield break;
        }
        var last = line + quote.Length - 2;
        if (last >= _lines.Length || !text.AsSpan().TrimEnd().EndsWith(quote[0], StringComparison.Ordinal) || !_lines[last].AsSpan().TrimStart().StartsWith(quote[^1], StringComparison.Ordinal))
            yield break;
        for (var i = 1; i < quote.Length - 1; i++)
        {
            if (!_lines[line - 1 + i].AsSpan().Trim().SequenceEqual(quote[i]))
                yield break;
        }
        yield return (start + text.AsSpan().TrimEnd().Length - quote[0].Length, _starts[last] + _lines[last].Length - _lines[last].AsSpan().TrimStart().Length + quote[^1].Length);
    }

    /// <summary>Whether a word, number or sign can start or end here.</summary>
    private bool IsEdge(int at)
    {
        if (at == 0 || at == Text.Length)
            return true;
        if (_root is null)
            return IsEdgeOfWord(at);
        var token = _root.FindToken(at);
        if (token.SpanStart < at && at < token.Span.End)
        {
            return token.Kind() is SyntaxKind.StringLiteralToken or SyntaxKind.Utf8StringLiteralToken or SyntaxKind.InterpolatedStringTextToken or SyntaxKind.SingleLineRawStringLiteralToken
                or SyntaxKind.MultiLineRawStringLiteralToken or SyntaxKind.Utf8SingleLineRawStringLiteralToken or SyntaxKind.Utf8MultiLineRawStringLiteralToken && IsEdgeOfWord(at);
        }
        var trivia = _root.FindTrivia(at);
        return !(trivia.SpanStart < at && at < trivia.Span.End) || IsEdgeOfWord(at);
    }

    /// <summary>In a text. A number such as 1.5 and a name such as Shop.Core are one word.</summary>
    private bool IsEdgeOfWord(int at)
    {
        var (before, after) = (Text[at - 1], Text[at]);
        if (IsWord(before) && IsWord(after))
            return false;
        return !(IsWord(before) && at + 1 < Text.Length && Joins(before, after, Text[at + 1])) && !(IsWord(after) && at > 1 && Joins(Text[at - 2], before, after));
    }

    private static bool Joins(char left, char sign, char right) => sign switch
    {
        '.' or '-' => IsWord(left) && IsWord(right),
        ',' => char.IsDigit(left) && char.IsDigit(right),
        _ => false,
    };

    private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';
}
