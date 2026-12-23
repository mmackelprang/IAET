using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Prybar.Core.Models;
using Prybar.Core.Utilities;

namespace Prybar.JsAnalysis;

/// <summary>
/// Finds <c>fetch</c> and <c>XMLHttpRequest.open</c> calls with a written address. The method is null when the call takes
/// it from somewhere else. A placeholder in an address stands for a part that the code adds.
/// </summary>
public static partial class FetchCallExtractor
{
    /// <summary>Limits the work per call. The method of a call with longer options is unknown.</summary>
    private const int MaxCallLength = 2_000;

    /// <summary>
    /// The search ends after this many calls, which is far more than a real script has. Calls can lie inside each other, so
    /// without a limit a large hostile file takes minutes.
    /// </summary>
    public const int MaxCalls = 20_000;

    /// <summary>A text with one of these has an escape or a space, or is more than one text.</summary>
    private static readonly SearchValues<char> NoPlainText = SearchValues.Create("\\\"'` \r\n");

    private static readonly string[] Methods = ["GET", "POST", "PUT", "DELETE", "PATCH", "HEAD", "OPTIONS"];

    /// <summary>Returns the calls in the order of the script, at most <see cref="MaxCalls"/>.</summary>
    public static IReadOnlyList<ExtractedUrl> Extract(string jsContent, string sourceFile)
    {
        if (string.IsNullOrEmpty(jsContent))
            return [];

        var results = new List<ExtractedUrl>();
        var line = 1;
        var counted = 0;
        foreach (Match match in CallPattern().Matches(jsContent))
        {
            line += jsContent.AsSpan(counted, match.Index - counted).Count('\n');
            counted = match.Index;

            var isFetch = match.Groups["fetch"].Success;
            var method = isFetch ? null : Method(match.Groups["method"].Value);
            if (!isFetch && method is null)
                continue; // Databases, windows and files are opened too.
            var end = match.Index + match.Length;
            var call = new Call(jsContent.AsSpan(end, Math.Min(MaxCallLength, jsContent.Length - end)));
            var rest = call.ReadRestOfAddress();
            results.Add(new ExtractedUrl
            {
                Url = match.Groups["url"].Value + rest,
                HttpMethod = isFetch ? call.ReadFetchMethod() : method,
                SourceFile = sourceFile,
                LineNumber = line,
                Confidence = ConfidenceLevel.High,
            });
            if (results.Count == MaxCalls)
                break;
        }
        return results;
    }

    private static string? Method(string name) => Array.Find(Methods, m => m.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Reads the arguments behind the address. Whatever it does not understand makes the method unknown.</summary>
    private ref struct Call(ReadOnlySpan<char> text)
    {
        private readonly ReadOnlySpan<char> _text = text;
        private int _at;

        /// <summary>
        /// Goes to the comma or bracket that ends the first argument, and returns what the code adds to the address: its
        /// texts, and a placeholder for everything else.
        /// </summary>
        public string ReadRestOfAddress()
        {
            var added = new StringBuilder();
            SkipSpace();
            while (Current == '+')
            {
                _at++;
                SkipSpace();
                var start = _at;
                SkipValue(untilPlus: true);
                var part = _text[start.._at].Trim();
                if (part is ['"' or '\'', .., var last] && last == part[0] && part[1..^1].IndexOfAny(NoPlainText) < 0)
                    added.Append(part[1..^1]);
                else if (!added.ToString().EndsWith(AddressText.Placeholder, StringComparison.Ordinal))
                    added.Append(AddressText.Placeholder);
            }
            if (Current is ',' or ')')
                return added.ToString();
            // Something like "/a".concat(b), or a call longer than the limit.
            SkipValue();
            return added.Append(AddressText.EndNotRead).ToString();
        }

        public string? ReadFetchMethod()
        {
            if (Current == ')')
                return "GET";
            if (Current != ',')
                return null;
            _at++;
            SkipSpace();
            if (Current == ')')
                return "GET";
            if (Current != '{')
                return null;
            _at++;

            string? method = "GET";
            while (true)
            {
                SkipSpace();
                if (Current == '}')
                {
                    _at++;
                    SkipSpace();
                    // Something like {...}.x or {...} || y is not the options themselves.
                    return Current is ')' or ',' ? method : null;
                }
                // A spread or a computed name can set the method.
                if (ReadName() is not { } name)
                    return null;
                SkipSpace();
                if (Current == ':')
                {
                    _at++;
                    SkipSpace();
                    var start = _at;
                    SkipValue();
                    if (name == "method")
                        method = Literal(_text[start.._at].Trim());
                }
                else if (name == "method" || Current is not (',' or '}'))
                {
                    return null;
                }
                if (Current == ',')
                    _at++;
                else if (Current != '}')
                    return null;
            }
        }

        private readonly char Current => _at < _text.Length ? _text[_at] : '\0';

        private static string? Literal(ReadOnlySpan<char> value) =>
            value.Length > 2 && value[0] is '"' or '\'' or '`' && value[^1] == value[0] ? Method(value[1..^1].ToString()) : null;

        private string? ReadName()
        {
            var start = _at;
            if (Current is '"' or '\'')
            {
                SkipString();
                return _at <= _text.Length && _at - start >= 2 ? _text[(start + 1)..(_at - 1)].ToString() : null;
            }
            while (char.IsLetterOrDigit(Current) || Current is '_' or '$')
                _at++;
            return _at > start ? _text[start.._at].ToString() : null;
        }

        /// <summary>Goes to the comma or closing bracket behind a value, or to the end of the text.</summary>
        private void SkipValue(bool untilPlus = false)
        {
            var depth = 0;
            while (_at < _text.Length)
            {
                switch (Current)
                {
                    case '"' or '\'' or '`':
                        SkipString();
                        continue;
                    case '/' when _at + 1 < _text.Length && _text[_at + 1] is '/' or '*':
                        SkipComment();
                        continue;
                    case '(' or '[' or '{':
                        depth++;
                        break;
                    case ')' or ']' or '}' when depth-- == 0:
                    case ',' when depth == 0:
                    case '+' when depth == 0 && untilPlus:
                        return;
                }
                _at++;
            }
        }

        private void SkipString()
        {
            var quote = Current;
            for (_at++; _at < _text.Length && Current != quote; _at++)
            {
                if (Current == '\\')
                    _at++;
            }
            _at = Math.Min(_at + 1, _text.Length);
        }

        private void SkipSpace()
        {
            while (_at < _text.Length)
            {
                if (char.IsWhiteSpace(Current))
                    _at++;
                else if (Current == '/' && _at + 1 < _text.Length && _text[_at + 1] is '/' or '*')
                    SkipComment();
                else
                    return;
            }
        }

        private void SkipComment()
        {
            var isLine = _text[_at + 1] == '/';
            var end = _text[(_at + 2)..].IndexOf(isLine ? "\n" : "*/");
            _at = end < 0 ? _text.Length : _at + 2 + end + (isLine ? 1 : 2);
        }
    }

    /// <summary>
    /// The global <c>fetch</c>, not a method of the same name on another object, and <c>open</c> with two texts. The text
    /// behind the address belongs to the call and is read separately.
    /// </summary>
    [GeneratedRegex("""(?:(?<fetch>(?:(?<![\w$.])|(?<=\b(?:window|self|globalThis)\.))fetch\(\s{0,20})|\.open\(\s{0,20}(?<q>["'`])(?<method>\w{1,20})\k<q>\s{0,20},\s{0,20})(?<u>["'`])(?<url>(?:/|https?://)[^"'`\r\n]{1,4000})\k<u>""", RegexOptions.ExplicitCapture)]
    private static partial Regex CallPattern();
}
