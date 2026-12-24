using System.Text.RegularExpressions;

namespace Prybar.Export.Generators;

internal static partial class SecretRedactor
{
    /// <summary>Hides the passwords that only the grammar of SQL shows, for a reader that knows only names and values.</summary>
    internal static string RedactSql(string text) => OrHide(() =>
    {
        var secrets = new List<(int Start, int End)>();
        FindSql(text, secrets);
        return Hide(text, secrets);
    });

    private static void FindSql(string text, List<(int Start, int End)> secrets)
    {
        for (var name = BracketedName().Match(text); name.Success; name = name.NextMatch())
        {
            if (SqlTextAt(text, name.Index + name.Length) is { } value)
                AddWhenSecret(text, name.Groups["name"].Value, value, secrets);
        }
        for (var match = NamedValue().Match(text); match.Success; match = match.NextMatch())
        {
            // The name says which text is one, or the statement does.
            if (SqlTextAt(text, match.Index + match.Length) is not var (start, end))
                continue;
            if (match.Groups["name"] is { Success: true } named)
                AddWhenSecret(text, named.Value, (start, end), secrets);
            else if (!IsPlaceholder(text[start..Math.Min(end, start + DecisionLength + 1)]))
                secrets.Add((start, end));
        }
        for (var list = NamedList().Match(text); list.Success;)
        {
            var at = list.Index + list.Length;
            var isSecret = SecretNames.Of(list.Groups["name"].Value) == NameKind.Secret;
            while (isSecret && SqlTextAt(text, at) is { } value)
            {
                AddWhenSecret(text, list.Groups["name"].Value, value, secrets);
                at = EndOfItem(text, at);
                if (at >= text.Length || text[at] != ',')
                    break;
                at = AfterSpace(text, at + 1);
            }
            list = NamedList().Match(text, at);
        }
        FindIdentified(text, secrets);
        for (var call = LoginProcedure().Match(text); call.Success;)
        {
            var next = ReadProcedure(text, call, secrets);
            call = LoginProcedure().Match(text, next);
        }
        for (var insert = Insert().Match(text); insert.Success;)
        {
            var next = ReadRows(text, insert, secrets);
            insert = Insert().Match(text, next);
        }
    }

    private static void AddWhenSecret(string text, string name, (int Start, int End) value, List<(int Start, int End)> secrets)
    {
        var (start, end) = value;
        if (IsSecretInCode(name, new Literal(start, end, text[start..Math.Min(end, start + DecisionLength + 1)], IsFormat: false)))
            secrets.Add(value);
    }

    /// <summary>
    /// The text of SQL that begins at a position, without its quotes: <c>'x'</c>, <c>N'x'</c>, or <c>''x''</c> inside another
    /// text. A quote in it is written twice. The quotes can be written as entities, as in a settings file.
    /// </summary>
    /// <returns>Null when there is none, or when it is empty.</returns>
    internal static (int Start, int End)? SqlTextAt(string text, int at, int limit = int.MaxValue)
    {
        if (at < text.Length && text[at] is 'N' or 'n')
            at++;
        if (QuoteAt(text, at) is not { } quote)
            return null;
        var level = 0;
        var start = at;
        while (level < 8 && IsAt(text, start, quote))
        {
            level++;
            start += quote.Length;
        }
        // Two quotes with nothing after them are an empty text.
        if (start >= text.Length || (level > 1 && (char.IsWhiteSpace(text[start]) || text[start] is ',' or ';' or ')' or '|' or '+' or '&' or '\'')))
            return null;
        // In '''x', the first two quotes inside are one that belongs to the value.
        if (level is not (1 or 2 or 4))
            (level, start) = (1, at + quote.Length);
        limit = Math.Min(text.Length, limit == int.MaxValue ? limit : start + limit);
        for (var i = start; i < limit;)
        {
            if (text[i] is '\r' or '\n')
                return (start, i);
            // Other languages write a backslash before a quote in the value.
            if (text[i] == '\\' && i + 1 < limit && text[i + 1] is '\\' or '\'')
            {
                i += 2;
                continue;
            }
            if (!IsAt(text, i, quote))
            {
                i++;
                continue;
            }
            var run = 0;
            while (IsAt(text, i + (run * quote.Length), quote))
                run++;
            if (run < level || run / level % 2 == 1)
                return (start, i + (Math.Max(0, (run / level) - 1) * level * quote.Length));
            i += run * quote.Length;
        }
        return (start, limit);
    }

    private static string? QuoteAt(string text, int at) =>
        at >= text.Length ? null
        : text[at] == '\'' ? "'"
        : text[at] == '&' ? EntityQuotes.FirstOrDefault(q => IsAt(text, at, q))
        : null;

    private static readonly string[] EntityQuotes = ["&#39;", "&apos;", "&quot;", "&#34;", "&#x27;", "&#x22;"];

    private static bool IsAt(string text, int at, string part) => string.CompareOrdinal(text, at, part, 0, part.Length) == 0;

    /// <summary>
    /// <c>CREATE USER a IDENTIFIED BY 'x'</c>. "The order is identified by 'number'" is a sentence, so either the statement
    /// or capitals must show that it is SQL.
    /// </summary>
    private static void FindIdentified(string text, List<(int Start, int End)> secrets)
    {
        var isAfterUser = false;
        for (var match = Identified().Match(text); match.Success;)
        {
            var next = match.Index + match.Length;
            if (!match.Groups["by"].Success)
            {
                isAfterUser = match.Value != ";";
            }
            else
            {
                var isUpper = match.Groups["by"].ValueSpan.IndexOfAnyInRange('a', 'z') < 0;
                if ((isUpper || isAfterUser) && PasswordAt(text, next, isAfterUser, isUpper) is var (start, end))
                {
                    secrets.Add((start, end));
                    next = end;
                }
            }
            match = Identified().Match(text, next);
        }
    }

    private static (int Start, int End)? PasswordAt(string text, int at, bool canBeBare, bool isUpper)
    {
        var value = SqlTextAt(text, at);
        if (value is null && at < text.Length && text[at] == '"')
            value = (at + 1, QuotedEnd(text, at + 1, 0, text.Length));
        if (value is null && canBeBare && BarePassword().Match(text, at) is { Success: true } bare && (isUpper || SecretValues.IsUnusualWord(bare.Value)))
            value = (at, at + bare.Length);
        return value is var (start, end) && end > start && !IsPlaceholder(text[start..Math.Min(end, start + DecisionLength + 1)]) ? value : null;
    }

    /// <summary>The arguments of a procedure of SQL Server that gets passwords.</summary>
    private static int ReadProcedure(string text, Match call, List<(int Start, int End)> secrets)
    {
        int[] places = call.Groups["name"].Value.ToUpperInvariant() switch
        {
            "SP_PASSWORD" => [0, 1],
            "SP_ADDLINKEDSRVLOGIN" => [4],
            _ => [1],
        };
        var at = call.Index + call.Length;
        for (var place = 0; place <= places[^1]; place++)
        {
            if (ArgumentName().Match(text, at) is { Success: true } name)
            {
                at += name.Length;
                // The other names say what they are: @passwd.
                if (name.Groups["change"].Success && SqlTextAt(text, at) is var (from, to) && !IsPlaceholder(text[from..Math.Min(to, from + DecisionLength + 1)]))
                    secrets.Add((from, to));
                at = EndOfItem(text, at);
            }
            else
            {
                if (places.Contains(place) && SqlTextAt(text, at) is var (start, end) && !IsPlaceholder(text[start..Math.Min(end, start + DecisionLength + 1)]))
                    secrets.Add((start, end));
                at = EndOfItem(text, at);
            }
            if (at >= text.Length || text[at] != ',')
                break;
            at = AfterSpace(text, at + 1);
        }
        return at;
    }

    /// <summary>The rows of <c>INSERT INTO t (Name, Password) VALUES ('a', 'x'), ('b', 'y')</c>.</summary>
    private static int ReadRows(string text, Match insert, List<(int Start, int End)> secrets)
    {
        var at = insert.Index + insert.Length;
        var columns = insert.Groups["columns"].Value.Split(',').Select(c => c.Trim(' ', '\t', '\r', '\n', '[', ']', '`', '"')).ToList();
        if (!columns.Exists(c => SecretNames.Of(c) == NameKind.Secret))
            return at;
        while (at < text.Length && text[at] == '(')
        {
            at = AfterSpace(text, at + 1);
            for (var column = 0; ; column++)
            {
                if (column < columns.Count && SqlTextAt(text, at) is { } value)
                    AddWhenSecret(text, columns[column], value, secrets);
                at = EndOfItem(text, at);
                if (at >= text.Length || text[at] != ',')
                    break;
                at = AfterSpace(text, at + 1);
            }
            if (at >= text.Length || text[at] != ')')
                break;
            at = AfterSpace(text, at + 1);
            if (at < text.Length && text[at] == ',')
                at = AfterSpace(text, at + 1);
        }
        return at;
    }

    /// <summary>The position of the comma or bracket after an item of a list, or where the statement ends.</summary>
    private static int EndOfItem(string text, int at)
    {
        for (var depth = 0; at < text.Length;)
        {
            if (QuoteAt(text, at) is { } quote)
            {
                var end = SqlTextAt(text, at) is { } value ? value.End : at + quote.Length;
                // The end is before the closing quotes. A text with nothing in it has only the second one left.
                at = end;
                while (IsAt(text, at, quote))
                    at += quote.Length;
                continue;
            }
            if (text[at] == ';' || (depth == 0 && text[at] is ',' or ')'))
                return at;
            depth += text[at] == '(' ? 1 : text[at] == ')' ? -1 : 0;
            at++;
        }
        return at;
    }

    private static int AfterSpace(string text, int at)
    {
        while (at < text.Length && char.IsWhiteSpace(text[at]))
            at++;
        return at;
    }

    [GeneratedRegex(@"[\[`](?<name>[A-Za-z_][A-Za-z0-9_ ]{0,60})[\]`]\s{0,20}=\s{0,20}(?=[Nn]?['&])", Options | RegexOptions.ExplicitCapture, TimeLimit)]
    private static partial Regex BracketedName();

    /// <summary>
    /// What stands before a text that is a password: <c>DECLARE @pwd nvarchar(50) = </c>, <c>PASSWORD=(</c>, <c>ALTER USER a
    /// PASSWORD </c>, <c>PASSWORD(</c> in capitals, or the server and the user of <c>OPENROWSET</c>.
    /// </summary>
    [GeneratedRegex("""
        (?:
          @(?<name>[A-Za-z0-9_]{1,60})\s{1,20}(?:as\s{1,20})?(?:n?(?:var)?char|n?text|sysname|varbinary|sql_variant)\s{0,20}(?:\(\s{0,20}[a-z0-9]{1,10}\s{0,20}\)\s{0,20})?=\s{0,20}
          | \b(?<name>[A-Za-z_][A-Za-z0-9_]{0,60})[\]`"]?\s{0,20}=\s{0,20}\(\s{0,20}
          | \b(?:create|alter)\s{1,20}(?:user|role|group|login)\s{1,20}[^\s'"&;]{0,100}[^\s'"&;.,:](?:\s{1,20}(?!password\b)[a-z0-9_]{1,30}){0,8}\s{1,20}password\s{1,20}
          | \b(?-i:PASSWORD|OLD_PASSWORD)\(\s{0,20}
          | \bopenrowset\s{0,20}\(\s{0,20}(?:n?'[^']{0,200}'\s{0,20}[,;]\s{0,20}){3}
        )
        (?=n?['&])
        """, Options | RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace | RegexOptions.ExplicitCapture, TimeLimit)]
    private static partial Regex NamedValue();

    [GeneratedRegex(@"\b(?:where|and|or|on|when)[\s(]{1,20}(?:[\[`""]?[A-Za-z0-9_]{1,60}[\]`""]?\.){0,3}[\[`""]?(?<name>[A-Za-z_][A-Za-z0-9_]{0,60})[\]`""]?\s{1,20}(?:not\s{1,20})?in\s{0,20}\(\s{0,20}(?=n?['&])", Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, TimeLimit)]
    private static partial Regex NamedList();

    [GeneratedRegex("""
        ;
        | \b(?:create|alter)\s{1,20}(?:user|role|(?:public\s{1,20})?database\s{1,20}link)\b
        | \bgrant\s[^;'"]{1,200}?\sto\b
        | \b(?<by>identified(?:\s{1,20}with\s{1,20}['"]?[a-z0-9_]{1,60}['"]?)?\s{1,20}(?:by|as))\s{1,20}(?:password\s{1,20}(?='))?
        """, Options | RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace | RegexOptions.ExplicitCapture, TimeLimit)]
    private static partial Regex Identified();

    [GeneratedRegex(@"\G(?!values\b)[A-Za-z0-9_][^\s;,'""()]{0,255}", Options | RegexOptions.IgnoreCase, TimeLimit)]
    private static partial Regex BarePassword();

    [GeneratedRegex(@"\b(?<name>sp_addlogin|sp_password|sp_addlinkedsrvlogin|sp_addapprole|sp_setapprole|sp_approlepassword)\b[\]""]?\s{0,20}\(?\s{0,20}", Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, TimeLimit)]
    private static partial Regex LoginProcedure();

    [GeneratedRegex(@"\G@(?:(?<change>old|new)|[A-Za-z0-9_]{1,60})\s{0,20}=\s{0,20}", Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, TimeLimit)]
    private static partial Regex ArgumentName();

    [GeneratedRegex(@"\binsert\s{1,20}(?:into\s{1,20})?[A-Za-z0-9_.\[\]`""#@$]{1,150}\s{0,20}\((?<columns>[^()]{1,4000})\)\s{0,20}(?:output\s[^;'""()]{1,300}(?:\([^()]{0,300}\)\s{0,20})?)?values\s{0,20}(?=\()", Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, TimeLimit)]
    private static partial Regex Insert();
}
