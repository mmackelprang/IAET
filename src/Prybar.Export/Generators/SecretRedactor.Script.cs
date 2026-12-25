using System.Text;
using System.Text.RegularExpressions;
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
        private readonly HashSet<int> _expressions = [];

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
        /// Whether a quote surely ends a text. A script can be misread, and other text can look like one. So what follows
        /// must be possible behind a text, and must not look like a secret itself, as in <c>password="+x9Tk2..."</c>.
        /// </summary>
        public bool IsClosing(string script, int quote)
        {
            if (quote <= 0 || quote >= script.Length || script[quote] is not ('"' or '\'' or '`') || At(quote - 1) is not { } part || part.End != quote)
                return false;
            var rest = script.AsSpan(quote + 1, Math.Min(200, script.Length - quote - 1));
            if (!AfterText().IsMatch(rest))
                return false;
            var next = rest.IndexOfAny(script[quote], '\r', '\n');
            return !SecretValues.LooksRandom((next < 0 ? rest : rest[..next]).Trim().ToString());
        }

        public IReadOnlyList<(int Start, int End)> All => _parts;

        /// <summary>The texts, without comments and regular expressions.</summary>
        public List<(int Start, int End)> Texts { get; } = [];

        /// <summary>Where a value that begins in a text or comment must end. A regular expression can be a misread division.</summary>
        public int LimitAt(int position) => At(position) is { } part && !_expressions.Contains(part.Start) ? part.End : int.MaxValue;

        public void Add(int start, int end, bool isText = false, bool isExpression = false)
        {
            _parts.Add((start, end));
            if (isExpression)
                _expressions.Add(start);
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
        var kept = new List<(int Start, int End)>();
        var isComplete = true;
        foreach (var secret in secrets)
        {
            if (parts.IsClosing(script, secret.Start - 1) || parts.IsClosing(script, secret.Start))
                isComplete = false;
            else if (script[secret.Start] != '{' || parts.At(secret.Start) is not null || TextsOfObject(script, secret.Start, parts) is not { } texts)
                kept.Add(secret);
            else
            {
                kept.AddRange(texts);
                isComplete = false;
            }
        }
        // The search goes on after what it found. So behind something wrong, each text and comment is searched on its own.
        if (!isComplete)
            kept.AddRange(parts.All.SelectMany(p => find(script[p.Start..p.End]).Select(s => (p.Start + s.Start, p.Start + s.End))));
        return Hide(script, kept);
    });

    /// <summary>
    /// The texts in the object that a secret name gets, as in <c>token = {live: "x", test: "y"}</c>. The object itself can
    /// stay, so that the code can be read.
    /// </summary>
    /// <returns>Null when it is no object, has a longer number in it, or does not end soon. Then all of it is hidden.</returns>
    private static List<(int Start, int End)>? TextsOfObject(string script, int start, ScriptParts parts)
    {
        var limit = Math.Min(script.Length, start + MaxExpression);
        if (!ObjectStart().IsMatch(script.AsSpan(start, Math.Min(limit - start, 200))))
            return null;
        var texts = new List<(int Start, int End)>();
        var depth = 0;
        var digits = 0;
        for (var i = start; i < limit; i++)
        {
            if (script[i] is '"' or '\'' or '`' && parts.At(i + 1) is { } text && text.Start == i + 1)
            {
                // A name between { or , and a colon is no value. In a ? "x" : "y", both are.
                var before = i - 1;
                while (before > start && char.IsWhiteSpace(script[before]))
                    before--;
                var next = text.End + 1;
                while (next < limit && char.IsWhiteSpace(script[next]))
                    next++;
                if (next >= limit || script[next] != ':' || script[before] is not ('{' or ','))
                    texts.Add(text);
                i = text.End;
                digits = 0;
                continue;
            }
            digits = char.IsAsciiDigit(script[i]) ? digits + 1 : 0;
            if (digits >= 4)
                return null;
            depth += script[i] == '{' ? 1 : script[i] == '}' ? -1 : 0;
            if (depth == 0)
                return texts;
        }
        return null;
    }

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
            else if ((c is '"' or '\'' && i > 0 && char.IsLetterOrDigit(script[i - 1]) && !WordsBeforeExpression.Contains(word))
                || (c == '\'' && Decade().IsMatch(script.AsSpan(i, Math.Min(5, script.Length - i)))))
            {
                // Can't, 5" of something, or the '90s.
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
                parts.Add(i, end, isExpression: true);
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
                // What follows if (x) begins a statement, so a / there does not divide. Behind a++ it does.
                (before, word) = (c == ')' && conditions.TryPop(out var isCondition) && isCondition ? ';' : c is '+' or '-' && i > 0 && script[i - 1] == c ? ')' : c, "");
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

    /// <summary>What can stand behind a text in a script.</summary>
    [GeneratedRegex(@"^(?:$|[\s,;)\]}:?[]|\+|\.[A-Za-z]|[!=]=|&&|\|\|)", Options, TimeLimit)]
    private static partial Regex AfterText();

    [GeneratedRegex(@"^\{\s{0,100}(?:$|\}|\.\.\.|[""'\[]|[\w$]{1,80}\s{0,5}[,:(])", Options, TimeLimit)]
    private static partial Regex ObjectStart();

    [GeneratedRegex(@"^'[0-9]0s\b", Options, TimeLimit)]
    private static partial Regex Decade();

    [GeneratedRegex("""^\{\s{0,5}(?:"[^"\r\n]*"|'[^'\r\n]*'|`[^`]*`)\s{0,5}\}""", Options, TimeLimit)]
    private static partial Regex TextInBraces();

    /// <summary>Limits how often the same signs are read when many of them could begin an expression.</summary>
    private const int MaxExpression = 2000;

    private static readonly HashSet<string> WordsBeforeExpression = Set("import from return typeof case in of do else void delete throw new instanceof yield await");
}
