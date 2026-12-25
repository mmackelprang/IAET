using System.Text;
using Prybar.Core.Utilities;

namespace Prybar.Export.Generators;

internal static partial class SecretRedactor
{
    /// <summary>
    /// The texts, comments and regular expressions of a script, in their order. A search by names needs them, because
    /// in <c>"Password = "+x</c> the quote after the name ends a text, and does not begin a value.
    /// </summary>
    internal sealed class ScriptParts
    {
        private readonly List<(int Start, int End)> _parts = [];

        /// <summary>The part that a position is in. Its end is the closing quote or sign, or the end of the text.</summary>
        public (int Start, int End)? At(int position)
        {
            var (low, high) = (0, _parts.Count - 1);
            while (low <= high)
            {
                var middle = (low + high) / 2;
                if (_parts[middle].End <= position)
                    low = middle + 1;
                else if (_parts[middle].Start > position)
                    high = middle - 1;
                else
                    return _parts[middle];
            }
            return null;
        }

        /// <summary>
        /// Whether a quote ends a text. A letter after it speaks against that, and then the script was misread. Two
        /// quotes are one in SQL.
        /// </summary>
        public bool IsClosing(string script, int quote) =>
            quote > 0 && quote < script.Length && (script[quote] is '"' or '\'' or '`')
            && (quote + 1 == script.Length || !(char.IsLetterOrDigit(script[quote + 1]) || script[quote + 1] is '_' or '$' || script[quote + 1] == script[quote]))
            && At(quote - 1) is { } part && part.End == quote;

        public IReadOnlyList<(int Start, int End)> All => _parts;

        /// <summary>The texts, without comments and regular expressions.</summary>
        public List<(int Start, int End)> Texts { get; } = [];

        public void Add(int start, int end, bool isText = false)
        {
            _parts.Add((start, end));
            if (isText)
                Texts.Add((start, end));
        }
    }

    /// <summary>Hides the texts of a script that the names around them show to be secrets.</summary>
    /// <param name="found">Gets the hidden texts.</param>
    public static string RedactScript(string script, ISet<string> found)
    {
        var secrets = new List<(int Start, int End)>();
        var names = new CodeNames(secrets, found, isTraffic: true);
        ReadScript(script, names);
        names.End();
        return Hide(script, secrets);
    }

    /// <summary>As <see cref="Redact"/>, but a quote that ends a text does not begin a value.</summary>
    public static string RedactInScript(string script) => HideInScript(script, Find);

    /// <summary>As <see cref="RedactSql"/>, for the SQL in a script.</summary>
    public static string RedactSqlInScript(string script) => HideInScript(script, text =>
    {
        var secrets = new List<(int Start, int End)>();
        FindSql(text, secrets);
        return secrets;
    });

    private static string HideInScript(string script, Func<string, List<(int Start, int End)>> find) => OrHide(() =>
    {
        var secrets = find(script);
        if (secrets.Count == 0)
            return script;
        var parts = ReadScript(script);
        // In token = {type: 1}, an object follows.
        var kept = secrets.Where(s => !parts.IsClosing(script, s.Start - 1) && !parts.IsClosing(script, s.Start)
            && !(script[s.Start] == '{' && parts.At(s.Start) is null)).ToList();
        // The search goes on after what it found. So behind something wrong, each text and comment is searched on its own.
        if (kept.Count < secrets.Count)
            kept.AddRange(parts.All.SelectMany(p => find(script[p.Start..p.End]).Select(s => (p.Start + s.Start, p.Start + s.End))));
        return Hide(script, kept);
    });

    /// <summary>
    /// Reads JavaScript in one pass. It is not a parser: whether <c>/</c> divides or begins a regular expression is
    /// decided by the sign before it.
    /// </summary>
    private static ScriptParts ReadScript(string script, CodeNames? names = null)
    {
        var parts = new ScriptParts();
        // For each open ${ in a template, the number of { in it.
        var holes = new Stack<int>();
        // For each open bracket, whether a statement such as if (x) begins with it.
        var conditions = new Stack<bool>();
        var text = new StringBuilder();
        var before = ';';
        var word = "";
        for (var i = 0; i < script.Length;)
        {
            var c = script[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c is '"' or '\'' or '`')
            {
                i = ReadText(i + 1, c);
            }
            else if (c == '}' && holes.TryPeek(out var open) && open == 0)
            {
                holes.Pop();
                names?.Symbol(")", 0);
                names?.Symbol("+", 0);
                i = ReadText(i + 1, '`');
            }
            else if (c == '/' && i + 1 < script.Length && script[i + 1] is '/' or '*')
            {
                var close = script[i + 1] == '/' ? script.AsSpan(i).IndexOfAny('\r', '\n') : script.AsSpan(i + 2).IndexOf("*/") is var at and >= 0 ? at + 2 : -1;
                var end = close < 0 ? script.Length : i + close;
                parts.Add(i, end);
                i = script[i + 1] == '*' ? Math.Min(script.Length, end + 2) : end;
            }
            else if (c == '/' && (before is not ('a' or '"' or ')' or ']') || WordsBeforeExpression.Contains(word)) && ExpressionEnd(script, i) is > 0 and var end)
            {
                parts.Add(i, end);
                names?.Symbol("0", 0);
                (i, before, word) = (end + 1, '"', "");
            }
            else if (char.IsLetterOrDigit(c) || c is '_' or '$')
            {
                var start = i;
                while (i < script.Length && (char.IsLetterOrDigit(script[i]) || script[i] is '_' or '$'))
                    i++;
                (before, word) = ('a', script[start..Math.Min(i, start + 200)]);
                if (char.IsAsciiDigit(c))
                    names?.Symbol("0", 0);
                else if (word.Trim('$') is { Length: > 0 } name)
                    names?.Word(name);
            }
            else
            {
                if (holes.Count > 0 && c is '{' or '}')
                    holes.Push(holes.Pop() + (c == '{' ? 1 : -1));
                if (c == '(')
                    conditions.Push(word is "if" or "while" or "for" or "with");
                // What follows if (x) begins a statement, so a / there does not divide.
                (before, word) = (c == ')' && conditions.TryPop(out var isCondition) && isCondition ? ';' : c, "");
                i += names?.Symbol(script, i) ?? 1;
            }
        }
        return parts;

        int ReadText(int start, char quote)
        {
            var end = start;
            while (end < script.Length && script[end] != quote && (quote == '`' ? !IsHole(end) : script[end] is not ('\r' or '\n')))
                end += script[end] == '\\' && end + 1 < script.Length ? 2 : 1;
            end = Math.Min(end, script.Length);
            parts.Add(start, end, isText: true);
            if (names is not null)
            {
                text.Clear();
                CStringEscapes.Decode(script, start, end, text, null);
                names.Text(new Literal(start, end, text.ToString(), false));
            }
            (before, word) = ('"', "");
            if (quote == '`' && end < script.Length && IsHole(end))
            {
                holes.Push(0);
                names?.Symbol("+", 0);
                names?.Symbol("(", 0);
                before = '(';
                return end + 2;
            }
            return end < script.Length && script[end] == quote ? end + 1 : end;
        }

        bool IsHole(int at) => script[at] == '$' && at + 1 < script.Length && script[at + 1] == '{';
    }

    /// <summary>The parts of a script, for a search in it.</summary>
    internal static ScriptParts PartsOf(string script) => ReadScript(script);

    /// <summary>The position of the sign that ends a regular expression, or -1 when the line has none.</summary>
    private static int ExpressionEnd(string script, int start)
    {
        var isInClass = false;
        for (var i = start + 1; i < Math.Min(script.Length, start + MaxExpression) && script[i] is not ('\r' or '\n'); i++)
        {
            switch (script[i])
            {
                case '\\':
                    i++;
                    break;
                case '[':
                    isInClass = true;
                    break;
                case ']':
                    isInClass = false;
                    break;
                case '/' when !isInClass:
                    return i;
            }
        }
        return -1;
    }

    /// <summary>Limits how often the same signs are read when many of them could begin an expression.</summary>
    private const int MaxExpression = 2000;

    private static readonly HashSet<string> WordsBeforeExpression = Set("return typeof case in of do else void delete throw new instanceof yield await");
}
