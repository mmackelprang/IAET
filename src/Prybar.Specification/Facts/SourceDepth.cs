using System.Runtime.ExceptionServices;

namespace Prybar.Specification.Facts;

/// <summary>
/// Protects the process from source that is nested so deeply that Roslyn, which reads it with recursion, uses up the
/// stack. No code can catch that. The texts and comments are told from the code here, without recursion, because a
/// bracket in a text closes nothing.
/// </summary>
internal static class SourceDepth
{
    /// <summary>Far more brackets inside each other than a program has. Roslyn also needs very long for more of them.</summary>
    private const int MaxBrackets = 400;

    /// <summary>
    /// The names, numbers and signs of one statement. Each can be inside the one before it without a bracket, as in
    /// <c>a = b = c</c>. A statement with a long text in parts has thousands of them.
    /// </summary>
    private const int MaxParts = 50_000;

    private const int StackSize = 256 * 1024 * 1024;

    /// <summary>These words go on with the statement before them, also after a semicolon or a closing brace.</summary>
    private static readonly HashSet<string> Continuing = ["else", "switch", "with", "is", "as", "and", "or", "when", "from", "where", "select", "join", "let", "orderby", "group", "into", "in", "on", "equals"];

    /// <summary>Works on a thread with a large stack; what is thrown there is thrown here.</summary>
    public static T WithLargeStack<T>(Func<T> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        T result = default!;
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = work();
            }
#pragma warning disable CA1031 // It is thrown again on the thread of the caller.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                error = ExceptionDispatchInfo.Capture(ex);
            }
        }, StackSize) { IsBackground = true };
        thread.Start();
        thread.Join();
        error?.Throw();
        return result;
    }

    public static bool IsTooDeep(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new Scan(text).IsTooDeep();
    }

    /// <summary>What is open: a bracket, or a text in which <c>{</c> starts code.</summary>
    /// <param name="Close">The sign that ends it.</param>
    /// <param name="IsHole">Code in a text, which can end with a format.</param>
    /// <param name="Quotes">How many quotes end the text; 0 for a bracket.</param>
    /// <param name="Braces">How many braces start code in the text.</param>
    /// <param name="IsVerbatim">Whether a backslash is a normal sign in the text.</param>
    private readonly record struct Open(char Close, bool IsHole = false, int Quotes = 0, int Braces = 0, bool IsVerbatim = false);

    private sealed class Scan(string text)
    {
        /// <summary>What is open, with the parts of the statement around it so far.</summary>
        private readonly Stack<(Open Open, int Parts, int Choices)> _open = new();
        private int _at;

        /// <summary>In the statement that is read now. Choices are <c>&lt;</c> and <c>?</c>: Roslyn tries each one in more than one way.</summary>
        private int _parts;
        private int _choices;

        /// <summary>In the statements around it.</summary>
        private int _outerParts;
        private int _outerChoices;

        public bool IsTooDeep()
        {
            while (_at < text.Length)
            {
                if (_open.TryPeek(out var top) && top.Open.Quotes > 0)
                    ReadText(top.Open);
                else
                    ReadCode();
                if (_open.Count + _outerChoices + _choices > MaxBrackets || _outerParts + _parts > MaxParts)
                    return true;
            }
            return false;
        }

        private void ReadCode()
        {
            var c = text[_at];
            switch (c)
            {
                case '/' when Next() == '/':
                    SkipTo('\n');
                    return;
                case '/' when Next() == '*':
                    var end = text.IndexOf("*/", _at + 2, StringComparison.Ordinal);
                    _at = end < 0 ? text.Length : end + 2;
                    return;
                case '#' when IsFirstInLine():
                    SkipTo('\n');
                    return;
                case '\'':
                    _parts++;
                    SkipQuoted('\'');
                    return;
                case '"' or '$' or '@':
                    _parts++;
                    StartText();
                    return;
                case '(' or '[' or '{':
                    _parts++;
                    _at++;
                    Push(new Open(c == '(' ? ')' : c == '[' ? ']' : '}'));
                    return;
                case ')' or ']' or '}':
                    _at++;
                    // One that does not fit closes nothing: the count is then too high, never too low.
                    if (_open.TryPeek(out var top) && top.Open.Close == c)
                        Pop();
                    if (c == '}')
                        EndStatement();
                    return;
                case ';' or ',':
                    _at++;
                    EndStatement();
                    _choices = 0;
                    return;
                case ':' when Next() != ':' && text[_at - (_at > 0 ? 1 : 0)] != ':' && _open.TryPeek(out var hole) && hole.Open.IsHole:
                    SkipTo('}');
                    return;
                case '<' or '?':
                    _choices++;
                    _parts++;
                    _at++;
                    return;
                case '>':
                    _choices = Math.Max(_choices - 1, 0);
                    _at++;
                    return;
            }
            if (char.IsWhiteSpace(c))
            {
                _at++;
                return;
            }
            _parts++;
            if (!IsWord(c))
            {
                _at++;
                return;
            }
            var word = WordAt(_at);
            _at += word.Length;
            // The cases of a switch stand side by side.
            if (word is "case")
                _parts = 0;
        }

        private void ReadText(Open open)
        {
            var c = text[_at];
            if (open.Quotes >= 3)
            {
                if (c == '"' && CountOf('"') is var quotes)
                {
                    _at += quotes;
                    if (quotes >= open.Quotes)
                        Pop();
                }
                else if (c == '{' && CountOf('{') is var braces)
                {
                    _at += braces;
                    if (braces >= open.Braces)
                        Push(new Open('}', IsHole: true));
                }
                else
                {
                    _at++;
                }
                return;
            }
            switch (c)
            {
                case '\\' when !open.IsVerbatim:
                case '{' when Next() == '{':
                case '"' when open.IsVerbatim && Next() == '"':
                    _at += 2;
                    break;
                case '{':
                    _at++;
                    Push(new Open('}', IsHole: true));
                    break;
                case '"':
                case '\n' when !open.IsVerbatim:
                    _at++;
                    Pop();
                    break;
                default:
                    _at++;
                    break;
            }
        }

        /// <summary>Reads a text without code in it to its end, and only the start of one with code.</summary>
        private void StartText()
        {
            var (dollars, isVerbatim) = (0, false);
            for (; _at < text.Length && text[_at] is '$' or '@'; _at++)
            {
                if (text[_at] == '$')
                    dollars++;
                else
                    isVerbatim = true;
            }
            if (_at >= text.Length || text[_at] != '"')
                return; // A name such as @class.
            var quotes = CountOf('"');
            if (quotes >= 3 && !isVerbatim)
            {
                _at += quotes;
                if (dollars > 0)
                {
                    Push(new Open('"', Quotes: quotes, Braces: dollars));
                    return;
                }
                while (_at < text.Length)
                {
                    SkipTo('"');
                    var found = CountOf('"');
                    _at += found;
                    if (found >= quotes)
                        return;
                }
            }
            else if (dollars > 0)
            {
                _at++;
                Push(new Open('"', Quotes: 1, Braces: 1, IsVerbatim: isVerbatim));
            }
            else if (isVerbatim)
            {
                _at++;
                while (_at < text.Length)
                {
                    SkipTo('"');
                    _at++;
                    if (_at >= text.Length || text[_at] != '"')
                        return;
                    _at++;
                }
            }
            else
            {
                SkipQuoted('"');
            }
        }

        private void SkipQuoted(char quote)
        {
            for (_at++; _at < text.Length && text[_at] != '\n'; _at++)
            {
                if (text[_at] == '\\')
                    _at++;
                else if (text[_at] == quote)
                    break;
            }
            _at++;
        }

        private void EndStatement()
        {
            var next = _at;
            while (next < text.Length && char.IsWhiteSpace(text[next]))
                next++;
            if (next < text.Length && Continuing.Contains(WordAt(next)))
                return;
            _parts = 0;
            _choices = 0;
        }

        private void Push(Open open)
        {
            _open.Push((open, _parts, _choices));
            _outerParts += _parts;
            _outerChoices += _choices;
            _parts = 0;
            _choices = 0;
        }

        private void Pop()
        {
            (_, _parts, _choices) = _open.Pop();
            _outerParts -= _parts;
            _outerChoices -= _choices;
        }

        private char Next() => _at + 1 < text.Length ? text[_at + 1] : '\0';

        private void SkipTo(char end)
        {
            var found = text.IndexOf(end, _at);
            _at = found < 0 ? text.Length : found;
        }

        private int CountOf(char c)
        {
            var end = _at;
            while (end < text.Length && text[end] == c)
                end++;
            return end - _at;
        }

        private bool IsFirstInLine()
        {
            var before = _at - 1;
            while (before >= 0 && text[before] is ' ' or '\t')
                before--;
            return before < 0 || text[before] == '\n';
        }

        private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';

        private string WordAt(int start)
        {
            var end = start;
            while (end < text.Length && IsWord(text[end]))
                end++;
            return text[start..end];
        }
    }
}
