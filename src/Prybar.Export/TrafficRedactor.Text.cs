using System.Text;
using System.Text.RegularExpressions;
using Prybar.Export.Generators;

namespace Prybar.Export;

public sealed partial class TrafficRedactor
{
    /// <summary>Whether a field holds a secret, by its name and its value.</summary>
    private static bool IsSecretField(string name, string value, bool isParameter = false) =>
        SecretValues.IsSecret(SecretNames.Of(name, isParameter), value) && !SecretNames.IsHarmlessNumber(name, value) && !SecretNames.IsNameOfHolder(name, value);

    // ── Server-sent events, HTTP and SIP messages, multipart ─────────────────

    /// <summary>The <c>data:</c> lines of one event are one document.</summary>
    private string RedactEvents(string text, int depth)
    {
        var result = new StringBuilder(text.Length);
        var data = new List<string>();
        var dataStart = 0;
        var lineEnd = "";

        void EndData(int position)
        {
            if (data.Count == 0)
                return;
            var content = string.Join('\n', data);
            var redacted = RedactAny(content, null, depth + 1);
            // The last line of the text can have no end.
            var isOpen = text[position - 1] is not ('\r' or '\n');
            if (redacted == content)
                result.Append(text, dataStart, position - dataStart);
            else
                result.AppendJoin(lineEnd.Length == 0 ? "\n" : lineEnd, redacted.Split('\n').Select(line => "data: " + line)).Append(isOpen ? "" : lineEnd);
            data.Clear();
        }

        var start = text.StartsWith('\uFEFF') ? 1 : 0;
        result.Append(text, 0, start);
        while (start < text.Length)
        {
            // Each of the three line ends is allowed.
            var end = text.AsSpan(start).IndexOfAny('\r', '\n') is var at and >= 0 ? start + at : text.Length;
            var next = end == text.Length ? end : end + (Starts(text, end, "\r\n") ? 2 : 1);
            if (Starts(text, start, "data:"))
            {
                if (data.Count == 0)
                    dataStart = start;
                if (next > end)
                    lineEnd = text[end..next];
                var valueAt = start + (Starts(text, start, "data: ") ? 6 : 5);
                data.Add(text[valueAt..end]);
            }
            else
            {
                EndData(start);
                result.Append(end == start ? "" : RedactPlain(text[start..end], depth)).Append(text, end, next - end);
            }
            start = next;
        }
        EndData(text.Length);
        return result.ToString();
    }

    private string RedactMessage(string text, int depth)
    {
        var lineEnd = text.IndexOf('\n', StringComparison.Ordinal);
        var first = lineEnd < 0 ? text : text[..lineEnd];
        var words = first.Split(' ');
        // The first line of a request is its method, its address and the protocol.
        if (words.Length > 2 && !first.StartsWith("HTTP/", StringComparison.Ordinal) && !first.StartsWith("SIP/", StringComparison.Ordinal))
            words[1] = RedactUrl(words[1], depth + 1);
        first = string.Join(' ', words);
        return lineEnd < 0 ? first : first + "\n" + RedactHeadersAndBody(text[(lineEnd + 1)..], depth, out _);
    }

    /// <summary>Header lines, an empty line, and a body.</summary>
    private string RedactHeadersAndBody(string text, int depth, out string? fieldName)
    {
        var result = new StringBuilder(text.Length);
        string? contentType = null;
        fieldName = null;
        var isHidden = false;
        var position = 0;
        while (position < text.Length)
        {
            var end = text.IndexOf('\n', position) is var at and >= 0 ? at + 1 : text.Length;
            var full = text[position..end];
            var line = full.TrimEnd('\r', '\n');
            position = end;
            if (line.Length == 0)
            {
                result.Append(full);
                break;
            }
            if (line[0] is ' ' or '\t') // The value of the header goes on.
            {
                result.Append(isHidden ? " " + Mark : RedactPlain(line, depth)).Append(full, line.Length, full.Length - line.Length);
                continue;
            }
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            var name = colon < 0 ? "" : line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                contentType = value;
            if (name.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase) && PartName().Match(value) is { Success: true } part)
                fieldName = part.Groups["name"].Value;
            var redacted = colon < 0 ? RedactPlain(line, depth) : RedactHeader(name, value).Replace(HeaderMark, Mark, StringComparison.Ordinal);
            isHidden = redacted == Mark;
            result.Append(colon < 0 || redacted == value ? (colon < 0 ? redacted : line) : $"{line[..colon]}: {redacted}").Append(full, line.Length, full.Length - line.Length);
        }

        if (position >= text.Length)
            return result.ToString();
        var body = text[position..];
        var content = body.TrimEnd('\r', '\n');
        return result
            .Append(fieldName is not null && IsSecretField(fieldName, content, isParameter: true) ? Hide(content, Mark) : content.Length == 0 ? "" : RedactAny(content, contentType, depth + 1))
            .Append(body, content.Length, body.Length - content.Length).ToString();
    }

    /// <summary>The line between the parts of a body: by its content type, or else the first line when headers follow it.</summary>
    private static string? PartLineOf(string text, string contentType)
    {
        if (contentType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) && Boundary().Match(contentType) is { Success: true } boundary)
        {
            var line = "--" + boundary.Groups["value"].Value;
            if (text.StartsWith(line, StringComparison.Ordinal) || text.Contains("\n" + line, StringComparison.Ordinal))
                return line;
        }
        return PartStart().Match(text) is { Success: true } start ? start.Groups["line"].Value : null;
    }

    private string RedactParts(string text, string partLine, int depth)
    {
        // Before the first line, there can be a text for old mail programs.
        var parts = ("\n" + text).Split("\n" + partLine);
        var before = parts[0].Length == 0 ? "" : parts[0][0] + RedactPlain(parts[0][1..], depth);
        return string.Join("\n" + partLine, parts.Skip(1).Select(part =>
        {
            var lineEnd = part.IndexOf('\n', StringComparison.Ordinal);
            return lineEnd < 0 || part.StartsWith("--", StringComparison.Ordinal)
                ? RedactPlain(part, depth)
                : part[..(lineEnd + 1)] + RedactHeadersAndBody(part[(lineEnd + 1)..], depth, out _);
        }).Prepend(before))[1..];
    }

    // ── Markup ───────────────────────────────────────────────────────────────

    /// <summary>The elements that have no text of their own under their <c>name</c>, or whose text is a label.</summary>
    private static readonly HashSet<string> WithoutValue = new(StringComparer.OrdinalIgnoreCase)
    {
        "input", "meta", "a", "form", "select", "button", "iframe", "fieldset", "map", "slot", "object", "img", "param", "label",
    };

    /// <summary>An element whose complete content belongs to a name: its own, that of an attribute, or that of the element before it.</summary>
    private sealed record Region(string Name, NameKind Kind, string Element, int Level);

    private sealed record MarkupAttribute(string Name, int Start, int End, char Quote, string Value);

    /// <summary>
    /// Reads HTML or XML tag by tag. In XML, a name counts for the elements inside, because
    /// <c>&lt;setting name="Password"&gt;&lt;value&gt;x</c> and <c>&lt;key&gt;password&lt;/key&gt;&lt;string&gt;x</c> are
    /// usual there. In HTML, tags can stay open and names belong to fields. An unfinished tag, comment or quote goes on until the end of the text, so every
    /// character is read once.
    /// </summary>
    private string RedactMarkup(string text, bool isXml, int depth)
    {
        var result = new StringBuilder(text.Length);
        var element = ""; // The element that the next text belongs to
        var elementName = ""; // Its name attribute
        isXml = isXml || !HtmlTag().IsMatch(text);
        var open = new List<string>(); // The elements around the position, for XML
        var regions = new Stack<Region>();
        (string Name, string Element, int Level)? before = null; // The text of a name element, for the value after it
        var position = 0;

        void Enter(string name, NameKind kind)
        {
            if (kind != NameKind.Ordinary && !(regions.TryPeek(out var outer) && outer.Kind == NameKind.Secret))
                regions.Push(new Region(name, kind, element, open.Count));
        }

        bool IsHidden(string value)
        {
            if (IsSecretField(element, value) || IsSecretField(elementName, value))
                return true;
            if (isXml && open.Count > 1 && SecretNames.IsId(element) && SecretNames.IsSession(open[^2]) && SecretValues.IsSecret(NameKind.Unsure, value))
                return true;
            if (!regions.TryPeek(out var region) || SecretNames.IsDescription(element))
                return false;
            if (region.Element == element)
                return IsSecretField(region.Name, value, isParameter: true);
            if (region.Kind == NameKind.Cookie)
                return !SecretNames.IsNameField(element) && !SecretValues.IsNoValue(value);
            return SecretValues.IsSecret(SecretNames.IsPossibleDescription(element) ? NameKind.Described : region.Kind, value);
        }

        void AppendText(string raw, bool isCharacterData)
        {
            var content = raw.Trim();
            if (content.Length == 0)
            {
                result.Append(raw);
                return;
            }
            var start = raw.IndexOf(content, StringComparison.Ordinal);
            var value = isCharacterData || !content.Contains('&', StringComparison.Ordinal) ? content : System.Net.WebUtility.HtmlDecode(content);
            string redacted;
            if (isXml && SecretNames.IsNameField(element))
            {
                if (value.Length <= 100 && SecretNames.Of(value, isParameter: true) != NameKind.Ordinary)
                    before = (value, element, open.Count);
                else if (before?.Element == element)
                    before = null;
            }
            if (IsHidden(value))
            {
                var name = IsSecretField(element, value) ? element : IsSecretField(elementName, value) ? elementName : regions.TryPeek(out var region) ? region.Name : "";
                redacted = Hide(value, Mark, SecretNames.IsConnection(name));
            }
            else
            {
                redacted = RedactAny(value, null, depth + 1);
            }
            result.Append(raw, 0, start)
                .Append(redacted == value ? content : isCharacterData ? redacted : Encode(redacted, content, value))
                .Append(raw, start + content.Length, raw.Length - start - content.Length);
        }

        while (position < text.Length)
        {
            var tag = FindTag(text, position);
            if (tag > position)
                AppendText(text[position..tag], isCharacterData: false);
            position = tag;
            if (tag == text.Length)
                break;

            if (Starts(text, tag, "<![CDATA["))
            {
                position = EndOf(text, tag + 9, "]]>", out var dataEnd);
                result.Append("<![CDATA[");
                AppendText(text[(tag + 9)..dataEnd], isCharacterData: true);
                result.Append(text, dataEnd, position - dataEnd);
            }
            else if (Starts(text, tag, "<!--"))
            {
                position = EndOf(text, tag + 4, "-->", out var commentEnd);
                result.Append("<!--").Append(RedactAny(text[(tag + 4)..commentEnd], null, depth + 1)).Append(text, commentEnd, position - commentEnd);
            }
            else if (text[tag + 1] is '!' or '?')
            {
                position = EndOf(text, tag + 2, ">", out _);
                result.Append(RedactPlain(text[tag..position], depth));
            }
            else if (text[tag + 1] == '/')
            {
                position = EndOf(text, tag + 2, ">", out var nameEnd);
                result.Append(text, tag, position - tag);
                if (isXml)
                {
                    if (open.Count > 0)
                        open.RemoveAt(open.Count - 1);
                    while (regions.TryPeek(out var region) && region.Level > open.Count)
                        regions.Pop();
                    if (before?.Level > open.Count + 1)
                        before = null;
                }
                else if (regions.TryPeek(out var region) && LocalName(text[(tag + 2)..nameEnd].Trim()).Equals(region.Element, StringComparison.Ordinal))
                {
                    regions.Pop();
                }
                element = elementName = "";
            }
            else
            {
                var attributes = ReadTag(text, tag, out var name, out position);
                RedactTag(text, tag, position, LocalName(name), attributes, result, depth);
                element = LocalName(name);
                elementName = WithoutValue.Contains(element) ? "" : attributes.Find(a => a.Name.Equals("name", StringComparison.OrdinalIgnoreCase))?.Value ?? "";
                if (position >= 2 && text[position - 2] == '/' && text[position - 1] == '>')
                {
                    element = elementName = "";
                }
                else if (!isXml && element.ToUpperInvariant() is "SCRIPT" or "STYLE")
                {
                    var close = text.IndexOf("</" + element, position, StringComparison.OrdinalIgnoreCase) is var at and >= 0 ? at : text.Length;
                    if (close > position)
                        result.Append(element.Equals("style", StringComparison.OrdinalIgnoreCase) ? RedactPlain(text[position..close], depth, isScript: true) : RedactAny(text[position..close], "text/javascript", depth + 1));
                    position = close;
                }
                else if (isXml)
                {
                    open.Add(element);
                    var around = regions.Count;
                    if (SecretNames.Of(element) is NameKind.Secret or NameKind.Cookie)
                    {
                        Enter(element, SecretNames.Of(element));
                    }
                    else if (attributes.Find(a => a.Name.ToUpperInvariant() is "NAME" or "KEY" or "ID" or "PROPERTY" or "FIELD" or "SETTING") is { } named && !IsSchema(name))
                    {
                        Enter(named.Value, SecretNames.Of(named.Value, isParameter: true));
                    }
                    else if (before is var (valueName, nameElement, level) && level == open.Count
                        && (nameElement.Equals("key", StringComparison.OrdinalIgnoreCase) ? !SecretNames.IsNameField(element) : SecretNames.IsValueField(element)))
                    {
                        Enter(valueName, SecretNames.Of(valueName, isParameter: true));
                        before = null;
                    }
                    if (regions.Count == around)
                        Enter(element, SecretNames.Of(element) == NameKind.Described ? NameKind.Described : NameKind.Ordinary);
                }
                else if (SecretNames.Of(element) == NameKind.Secret)
                {
                    Enter(element, NameKind.Secret);
                }
            }
        }
        return result.ToString();
    }

    private void RedactTag(string text, int start, int end, string element, List<MarkupAttribute> attributes, StringBuilder result, int depth)
    {
        string? Named(params string[] names) => attributes.Find(a => names.Contains(a.Name, StringComparer.OrdinalIgnoreCase) && SecretNames.Of(a.Value, isParameter: true) != NameKind.Ordinary)?.Value;

        var field = attributes.Exists(a => a.Name.Equals("type", StringComparison.OrdinalIgnoreCase) && a.Value.Equals("password", StringComparison.OrdinalIgnoreCase))
            ? "password"
            : Named("name", "id", "property", "key", "setting", "http-equiv", "itemprop");
        var copied = start;
        foreach (var attribute in attributes)
        {
            var isOfField = field is not null && SecretNames.IsValueField(attribute.Name) && IsSecretField(field, attribute.Value, isParameter: true);
            var redacted = isOfField || IsSecretField(LocalName(attribute.Name), attribute.Value)
                || (SecretNames.IsSession(element) && SecretNames.IsId(attribute.Name) && SecretValues.IsSecret(NameKind.Unsure, attribute.Value))
                ? Hide(attribute.Value, Mark, SecretNames.IsConnection(isOfField ? field! : LocalName(attribute.Name)))
                : RedactAny(attribute.Value, attribute.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase) ? "text/javascript" : null, depth + 1);
            if (redacted == attribute.Value)
                continue;
            result.Append(text, copied, attribute.Start - copied).Append(attribute.Quote == '\0' ? "\"" : "")
                .Append(Encode(redacted, text[attribute.Start..attribute.End], attribute.Value)).Append(attribute.Quote == '\0' ? "\"" : "");
            copied = attribute.End;
        }
        result.Append(text, copied, end - copied);
    }

    /// <summary>The next "&lt;" that begins a tag, or the end of the text.</summary>
    private static int FindTag(string text, int position)
    {
        while (text.IndexOf('<', position) is var at and >= 0)
        {
            if (at + 1 < text.Length && (char.IsAsciiLetter(text[at + 1]) || text[at + 1] is '/' or '!' or '?'))
                return at;
            position = at + 1;
        }
        return text.Length;
    }

    private static List<MarkupAttribute> ReadTag(string text, int tag, out string name, out int end)
    {
        static bool IsSpace(char c) => char.IsWhiteSpace(c) || c == '/';

        var i = tag + 1;
        while (i < text.Length && !IsSpace(text[i]) && text[i] != '>')
            i++;
        name = text[(tag + 1)..i];
        var attributes = new List<MarkupAttribute>();
        while (true)
        {
            while (i < text.Length && IsSpace(text[i]))
                i++;
            if (i >= text.Length || text[i] == '>')
                break;

            var nameStart = i++;
            while (i < text.Length && !IsSpace(text[i]) && text[i] is not ('=' or '>'))
                i++;
            var attribute = text[nameStart..i];
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;
            if (i >= text.Length || text[i] != '=')
                continue;
            i++;
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;
            if (i >= text.Length)
                break;

            var quote = text[i] is '"' or '\'' ? text[i++] : '\0';
            var start = i;
            if (quote != '\0')
                i = text.IndexOf(quote, i) is var close and >= 0 ? close : text.Length;
            else
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] != '>')
                    i++;
            if (i > start)
                attributes.Add(new MarkupAttribute(attribute, start, i, quote, System.Net.WebUtility.HtmlDecode(text[start..i])));
            if (quote != '\0' && i < text.Length)
                i++;
        }
        end = Math.Min(i + 1, text.Length);
        return attributes;
    }

    private static bool Starts(string text, int at, string start) => string.CompareOrdinal(text, at, start, 0, start.Length) == 0;

    /// <summary>The position after <paramref name="mark"/>, or the end of the text.</summary>
    private static int EndOf(string text, int start, string mark, out int contentEnd)
    {
        start = Math.Min(start, text.Length);
        var at = text.IndexOf(mark, start, StringComparison.Ordinal);
        contentEnd = at < 0 ? text.Length : at;
        return at < 0 ? text.Length : at + mark.Length;
    }

    /// <summary>In an XML schema, the elements inside describe the field.</summary>
    private static bool IsSchema(string name) => name.StartsWith("xs:", StringComparison.Ordinal) || name.StartsWith("xsd:", StringComparison.Ordinal);

    private static string LocalName(string name) => name[(name.LastIndexOf(':') + 1)..];

    /// <summary>Writes a changed text for the place that it was read from. A line break that was written as <c>&amp;#xA;</c> does not become a real one.</summary>
    /// <param name="redacted">The changed text.</param>
    /// <param name="raw">What was in the document.</param>
    /// <param name="value">The text that <paramref name="raw"/> stands for.</param>
    private string Encode(string redacted, string raw, string value)
    {
        var isOneLine = !raw.AsSpan().ContainsAny('\r', '\n');
        // With both kinds of line breaks, nothing says which are left.
        if (_isForSettings && !isOneLine && (raw.AsSpan().Count('\n') != value.AsSpan().Count('\n') || raw.AsSpan().Count('\r') != value.AsSpan().Count('\r')))
            return SecretRedactor.MarkLines(raw, Mark);
        var result = new StringBuilder(isOneLine ? InOneLine(redacted) : redacted)
            .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&#39;");
        return (isOneLine ? result.Replace("\r", "&#xD;").Replace("\n", "&#xA;") : result).ToString();
    }

    /// <summary>For a place where line breaks are written as escapes: one mark is enough for a secret with several lines.</summary>
    private string InOneLine(string redacted) => _isForSettings ? MarksInLines().Replace(redacted, Mark) : redacted;

    [GeneratedRegex(@"\[REDACTED\](?>\n\[REDACTED\])+", Options)]
    private static partial Regex MarksInLines();

    // ── Plain text and scripts ───────────────────────────────────────────────

    /// <summary>
    /// Finds URLs and names with a value next to them: <c>name = value</c>, <c>"name": "value"</c>, a cell of a Markdown
    /// table, <c>set("name", "value")</c>. This is best effort: text has no rules.
    /// </summary>
    private string RedactPlain(string text, int depth, bool isScript = false)
    {
        text = ReplaceKnown(text);
        SecretRedactor.ScriptParts? parts = null;
        if (!isScript && !Script().IsMatch(text))
        {
            text = SecretRedactor.RedactSql(text);
        }
        else
        {
            text = SecretRedactor.RedactSqlInScript(HideNamed(text));
            parts = SecretRedactor.PartsOf(text);
            if (isScript && LooksLikeMarkup().IsMatch(text))
            {
                // Tags can also stand in the code itself.
                var (script, read) = (text, parts);
                text = FieldTag().Replace(text, tag => read.At(tag.Index) is { } part && part.End < tag.Index + tag.Length && read.IsClosing(script, part.End)
                    ? tag.Value : RedactMarkup(tag.Value, isXml: false, depth + 1));
                parts = SecretRedactor.PartsOf(text);
                text = RedactMarkupIn(text, parts, depth);
                parts = SecretRedactor.PartsOf(text);
            }
        }
        var result = new StringBuilder(text.Length);
        var copied = 0;
        (string Name, int Until) pair = ("", 0);
        var scan = new Scan();
        var quotes = new ValueEnds.Quotes();

        for (var match = Candidate().Match(text); match.Success;)
        {
            var next = match.Index + match.Length;
            if (match.Groups["url"] is { Success: true } url)
            {
                var redacted = RedactUrl(HiddenInUrl().Replace(url.Value, UrlMark), depth + 1);
                result.Append(text, copied, url.Index - copied).Append(redacted == UrlMark ? Mark : redacted);
                copied = next;
            }
            else if (match.Groups["literal"].Success)
            {
                if (parts?.IsClosing(text, match.Index) != true)
                {
                    var end = QuotedEnd(text, next, 0);
                    end = Math.Min(end, parts?.LimitAt(match.Index) ?? end);
                    next = RedactLiteral(text, next, end, ref copied, result, depth);
                }
            }
            else
            {
                var name = match.Groups["name"].Value;
                var isPart = match.Groups["cell"].Success && IsTableHead(text, next, scan);
                if (!isPart && FindValue(text, match, name, isScript, scan, parts) is var (start, end))
                {
                    // Names that follow each other without a space are all in the value of the first.
                    var value = text[start..Math.Min(end, start + MaxJudged)];
                    var isQuoted = start > 0 && (text[start - 1] is '"' or '\'' or '`' || (start > 5 && text[start - 1] is '2' or '7' && Starts(text, start - 6, "\\u002")));
                    if (isQuoted && SecretNames.IsNameField(name) && SecretNames.Of(value, isParameter: true) != NameKind.Ordinary)
                        pair = (value, end + 200);
                    var isHidden = IsHiddenInText(text, match, name, value, end, isQuoted, isScript)
                        || (isQuoted && start < pair.Until && SecretNames.IsValueField(name) && IsSecretField(pair.Name, value, isParameter: true));
                    if (isHidden)
                    {
                        if (!isQuoted && !match.Groups["cell"].Success)
                            end = ValueEnds.WithNextSecret(text, start, end, quotes);
                        Learn(text[start..end]);
                        // The number of a script stays a number, and "name": 1 in a text can be a part of JSON.
                        result.Append(text, copied, start - copied).Append(isQuoted ? Mark : isScript ? $"0/*{Mark}*/" : match.Groups["close"].Success && value.All(char.IsAsciiDigit) ? $"\"{Mark}\"" : Mark);
                        copied = next = end;
                    }
                    else if (isQuoted && text[start - 2] != '\\')
                    {
                        next = RedactLiteral(text, start, end, ref copied, result, depth);
                    }
                }
            }
            match = Candidate().Match(text, next);
        }
        text = copied == 0 ? text : result.Append(text, copied, text.Length - copied).ToString();
        text = KnownForms.Replace(text, Mark);
        return parts is null ? SecretRedactor.Redact(text) : SecretRedactor.RedactInScript(text);
    }

    /// <summary>Hides the texts of a script that the names around them show to be secrets.</summary>
    private string HideNamed(string script)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var redacted = SecretRedactor.RedactScript(script, found);
        foreach (var secret in found)
            Learn(secret);
        return redacted;
    }

    /// <summary>A script without a type that has HTML in its texts is read as HTML, so its own names are looked at first.</summary>
    private string HideInScript(string text) =>
        !text.AsSpan().TrimStart().StartsWith("<") && Script().IsMatch(text) ? HideNamed(text) : text;

    /// <summary>Reads the HTML in the texts of a script. Texts with escapes are read later, when they are decoded.</summary>
    private string RedactMarkupIn(string script, SecretRedactor.ScriptParts parts, int depth)
    {
        var result = new StringBuilder(script.Length);
        var copied = 0;
        foreach (var (start, end) in parts.Texts)
        {
            var text = script[start..end];
            if (text.Contains('\\', StringComparison.Ordinal) || !LooksLikeMarkup().IsMatch(text))
                continue;
            result.Append(script, copied, start - copied).Append(RedactAny(text, "text/html", depth + 1));
            copied = end;
        }
        return result.Append(script, copied, script.Length - copied).ToString();
    }

    /// <summary>
    /// A string with escapes in it can be a document, as in <c>JSON.parse("{\"token\":\"x\"}")</c>.
    /// </summary>
    /// <returns>Where to go on: after the string, or at its start when it has no escapes.</returns>
    private int RedactLiteral(string text, int start, int end, ref int copied, StringBuilder result, int depth)
    {
        if (text.IndexOf('\\', start, end - start) < 0)
            return start;
        var value = Escape().Replace(text[start..end], m => m.Value[1] switch
        {
            'n' => "\n",
            'r' => "\r",
            't' => "\t",
            'u' or 'x' => ((char)Convert.ToUInt16(m.Value[2..], 16)).ToString(),
            _ => m.Value[1..],
        });
        var redacted = RedactAny(value, null, depth + 1);
        if (redacted != value)
        {
            result.Append(text, copied, start - copied).Append(redacted
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace(text[start - 1].ToString(), "\\" + text[start - 1], StringComparison.Ordinal)
                .Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal));
            copied = end;
        }
        return end;
    }

    private static bool IsHiddenInText(string text, Match match, string name, string value, int end, bool isQuoted, bool isScript)
    {
        var separator = match.Groups["separator"].Value.Trim();
        if (!IsSecretField(name, value, isParameter: separator == "=" || isQuoted))
            return false;
        if (separator == ",")
            return SecretValues.IsUnusualWord(value);
        if (isQuoted || match.Groups["cell"].Success || (separator == ":" && !isScript && SecretNames.HasScheme(name)))
            return true;
        var isNumber = value.All(char.IsAsciiDigit);
        // In a script, a word without quotes is a variable.
        if (isScript)
            return isNumber && SecretNames.IsSecretNumber(name, value);
        if (separator == "=")
            return !Call().IsMatch(value);
        // The rest is prose, where a word such as "wrong" can follow. A secret has a digit, or is alone on its line.
        return SecretValues.IsUnusualWord(value)
            || (separator == ":" && SecretNames.Of(name) == NameKind.Secret && ValueEnds.IsBeforeName(text, end))
            || (separator.StartsWith(':') && ((end == text.Length || text[end] is '\r' or '\n') && (SecretNames.IsPhrase(name) || SecretNames.Of(name) == NameKind.Cookie || !value.Contains(' ', StringComparison.Ordinal))));
    }

    /// <summary>How much of a long value decides whether it is a secret.</summary>
    private const int MaxJudged = 1024;

    /// <summary>
    /// What was already found by reading ahead. In <c>a=a=a=</c>, the value of each name ends at the same place, and
    /// looking for it every time would take quadratic time.
    /// </summary>
    private sealed class Scan
    {
        public int ValueStart { get; set; }
        public int ValueEnd { get; set; }
        public int LineEnd { get; set; } = -1;
    }

    /// <summary>Where the value after a name begins and ends.</summary>
    private static (int Start, int End)? FindValue(string text, Match match, string name, bool isScript, Scan scan, SecretRedactor.ScriptParts? parts)
    {
        var start = match.Index + match.Length;
        if (match.Groups["cell"].Success)
        {
            while (start < text.Length && text[start] is ' ' or '\t' or '`' or '*')
                start++;
            var cellEnd = text.AsSpan(start).IndexOfAny('|', '\r', '\n') is var at and >= 0 ? start + at : text.Length;
            while (cellEnd > start && text[cellEnd - 1] is ' ' or '\t' or '`' or '*')
                cellEnd--;
            return cellEnd > start ? (start, cellEnd) : null;
        }

        if (parts?.IsClosing(text, start) == true)
            return null;
        if (SecretRedactor.SqlTextAt(text, start) is { } sql)
            return sql.End > sql.Start ? sql : null;

        var slashes = 0;
        while (start + slashes < text.Length && text[start + slashes] == '\\')
            slashes++;
        if (slashes > 0 && (Starts(text, start + slashes, "u0022") || Starts(text, start + slashes, "u0027")))
        {
            start += slashes + 5;
            var escapedEnd = text.AsSpan(start).IndexOfAny('\\', '\r', '\n') is var at and >= 0 ? start + at : text.Length;
            return escapedEnd > start ? (start, escapedEnd) : null;
        }
        if (start + slashes < text.Length && text[start + slashes] is '"' or '\'' or '`')
        {
            start += slashes + 1;
            if (slashes == 0 && parts?.IsClosing(text, start - 1) == true)
                return null;
            var quotedEnd = QuotedEnd(text, start, slashes);
            if (parts?.LimitAt(match.Index) is { } limit && start <= limit)
                quotedEnd = Math.Min(quotedEnd, limit);
            return quotedEnd > start ? (start, quotedEnd) : null;
        }
        if (match.Groups["separator"].ValueSpan.Trim() is ",")
            return null;

        // "Authorization: Bearer x" and "**password**: two words" take the whole line, when the name begins it.
        if (!isScript && match.Groups["line"].Success && match.Groups["separator"].Value.TrimStart().StartsWith(':')
            && (SecretNames.IsPhrase(name) || SecretNames.Of(name) == NameKind.Cookie))
        {
            var lineEnd = text.AsSpan(start).IndexOfAny('\r', '\n') is var at and >= 0 ? start + at : text.Length;
            while (lineEnd > start && text[lineEnd - 1] is ' ' or '\t' or '`' or '*')
                lineEnd--;
            return lineEnd > start ? (start, lineEnd) : null;
        }

        // curl -H "Authorization: Bearer x" https://...
        if (!isScript && SecretNames.HasScheme(name) && match.Groups["separator"].Value.StartsWith(':'))
        {
            var quote = match.Index > 0 && text[match.Index - 1] is '"' or '\'' ? text[match.Index - 1] : '\n';
            var headerEnd = text.AsSpan(start).IndexOfAny('\r', '\n', quote) is var at and >= 0 ? start + at : text.Length;
            return headerEnd > start ? (start, headerEnd) : null;
        }

        var end = start;
        if (HiddenInUrl().Match(text, start, Math.Min(200, text.Length - start)) is { Success: true } hidden && hidden.Index == start)
            return (start, start + hidden.Length);
        if (start >= scan.ValueStart && start < scan.ValueEnd)
            end = scan.ValueEnd;
        while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] is not ('"' or '\'' or '`' or '<' or '>')
            && !(text[end] is '&' or ',' or ';' or ')' or '}' or ']' && EndsValue(text, end)))
        {
            end++;
        }
        (scan.ValueStart, scan.ValueEnd) = (start, end);
        while (end > start && text[end - 1] is '.' or '\\')
            end--;
        return end > start ? (start, end) : null;
    }

    /// <summary>Whether a sign ends a value, and is not a part of a password.</summary>
    private static bool EndsValue(string text, int at) =>
        at + 1 == text.Length || char.IsWhiteSpace(text[at + 1]) || text[at + 1] is ',' or ';' or ')' or '}' or ']'
        || ValueEnds.IsBeforeName(text, at);

    /// <summary>
    /// The end of a value after a quote with a number of backslashes in front. A quote inside the value has more:
    /// <c>\"</c> inside <c>"</c>, and <c>\\\"</c> inside <c>\"</c>.
    /// </summary>
    private static int QuotedEnd(string text, int start, int slashes)
    {
        var quote = text[start - 1];
        var run = 0;
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] is '\r' or '\n' && quote != '`')
                return i;
            if (text[i] == quote && (run < slashes || run % (2 * (slashes + 1)) == slashes))
                return i - Math.Min(run, slashes);
            run = text[i] == '\\' ? run + 1 : 0;
        }
        return text.Length;
    }

    /// <summary>Whether a row of a table is followed by the line that separates the head.</summary>
    private static bool IsTableHead(string text, int position, Scan scan)
    {
        if (position > scan.LineEnd)
            scan.LineEnd = text.IndexOf('\n', position) is var at and >= 0 ? at : text.Length;
        var line = scan.LineEnd;
        return line < text.Length && TableLine().IsMatch(text.AsSpan(line + 1, Math.Min(40, text.Length - line - 1)));
    }

    /// <summary>A URL, or a name and what separates it from its value.</summary>
    [GeneratedRegex("""
        (?<![A-Za-z0-9+.\-])(?<url>[A-Za-z][A-Za-z0-9+.\-]{0,20}://(?:\[REDACTED[^\]\s]{0,200}\]|[^\s"'<>\\`|)\]])+)
        | (?<cell>\|[ \t]{0,20}[*`]{0,3}(?<name>[A-Za-z][A-Za-z0-9_.\- ]{0,60}?)[*`]{0,3}[ \t]{0,20}(?=\|))\|
        | (?<!\\)(?<literal>["'`])(?=[^"'`\\\r\n]{0,200}\\)
        | (?<line>^[ \t>*`+\-]{0,40})?(?<![\w$\-])(?<name>[A-Za-z_$][\w.\-$]{0,80}(?:\[[\w\-]{0,40}\])?)
          (?: \\{0,8}["'`][ \t]{0,3}(?<separator>,)[ \t]{0,3}(?=\\{0,8}["'`])
            | \\{0,8}(?:(?<close>")|["'`*]{0,3}|u002[27])(?<separator>\s{0,5}[ \t]{0,40}(?:=>|:=|:|=(?!=))\s{0,5}[ \t]{0,40}|[ ](?:is|was)[ ])[*`]{0,3} )
        """, Options | RegexOptions.IgnorePatternWhitespace | RegexOptions.Multiline)]
    private static partial Regex Candidate();

    [GeneratedRegex(@"<(?:!doctype\s+html|html|head|body|div|span|input|p|br|a|script|style|table|tr|td|form|meta|link|button|select|textarea|ul|li|img|h[1-6])\b", Options | RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTag();

    [GeneratedRegex(@"\[REDACTED[^\]]*\]", Options)]
    private static partial Regex HiddenInUrl();

    [GeneratedRegex(@"<(?:input|meta)\s[^<>]{1,2000}>", Options | RegexOptions.IgnoreCase)]
    private static partial Regex FieldTag();

    /// <summary>What a script has and other text seldom has. The type of a script is often missing or wrong.</summary>
    [GeneratedRegex("""["'`)\]}];|["'`][ \t]{0,3}[+?]|[+?(=][ \t]{0,3}["'`]|=>|\bfunction\b""", Options)]
    private static partial Regex Script();

    [GeneratedRegex(@"\\(?:u[0-9A-Fa-f]{4}|x[0-9A-Fa-f]{2}|[nrt\\/""'`])", Options)]
    private static partial Regex Escape();

    [GeneratedRegex(@"^[ \t]*\|?[ \t]*:?-{2,}", Options)]
    private static partial Regex TableLine();

    [GeneratedRegex(@";\s{0,20}boundary=""?(?<value>[^"";\s]{1,200})", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Boundary();

    [GeneratedRegex(@"^[\w.$]+\(", Options)]
    private static partial Regex Call();

    [GeneratedRegex(@"(?:^|[;\s])name\s{0,3}=\s{0,3}(?:""(?<name>[^""]{1,200})""|(?<name>[^\s"";]{1,200}))", Options | RegexOptions.IgnoreCase)]
    private static partial Regex PartName();
}
