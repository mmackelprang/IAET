using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Prybar.Export.Generators;

namespace Prybar.Export;

public sealed partial class TrafficRedactor
{
    /// <summary>
    /// What a part of a connection string can be called when it is no secret. A user name is none without its password.
    /// The value of every other part is hidden, also of one that no driver knows, because it can be the rest of a
    /// password with a ";" in it.
    /// </summary>
    private static readonly HashSet<string> HarmlessParts = new(StringComparer.OrdinalIgnoreCase)
    {
        "data source", "datasource", "server", "address", "addr", "network address", "host", "port", "initial catalog", "database", "dbq", "driver", "dsn", "provider", "metadata",
        "failover partner", "attachdbfilename", "initial file name", "service name", "sid", "protocol", "network", "network library",
        "user id", "userid", "user", "uid", "username", "user name", "integrated security", "trusted_connection", "trusted connection", "persist security info",
        "encrypt", "trustservercertificate", "trust server certificate", "sslmode", "ssl mode", "authentication", "applicationintent", "application intent", "multisubnetfailover",
        "connect timeout", "connection timeout", "timeout", "command timeout", "commandtimeout", "connection lifetime", "load balance timeout",
        "pooling", "min pool size", "max pool size", "minimum pool size", "maximum pool size", "multipleactiveresultsets", "multiple active result sets", "enlist", "packet size",
        "application name", "app", "workstation id", "wsid", "current language", "charset", "asynchronous processing", "async", "user instance", "context connection", "type system version",
        "mode", "cache", "version", "read only", "foreign keys", "journal mode", "defaultendpointsprotocol", "accountname", "endpointsuffix", "endpoint", "sharedaccesskeyname", "entitypath",
        "extended properties", "use procedure for prepare", "auto translate", "ole db services", "xpoprovider", "defaultdir", "driverid", "fil", "maxbuffersize", "pagetimeout",
        "busytimeout", "busy timeout", "default timeout", "compress", "synchronous", "filename", "file name", "uri", "tcpip", "usr", "srvr", "ssl", "search path",
        "allow user variables", "convert zero datetime", "connection reset", "replication", "hdr", "imex", "fmt", "maxscanrows",
    };

    internal static bool IsConnectionPart(string name) => HarmlessParts.Contains(name);

    /// <summary>What Redis calls its options. In <c>;</c> strings, such a name can be the rest of a password.</summary>
    private static readonly HashSet<string> HarmlessOptions = new(HarmlessParts, StringComparer.OrdinalIgnoreCase)
    {
        "abortconnect", "allowadmin", "asynctimeout", "synctimeout", "responsetimeout", "connecttimeout", "connectretry", "keepalive", "defaultdatabase", "channelprefix", "servicename", "sslhost", "sslprotocols", "name",
    };

    /// <summary>What a connection string can begin with. That does not free the value.</summary>
    private static readonly HashSet<string> FirstParts = new(HarmlessOptions, StringComparer.OrdinalIgnoreCase) { "new", "schema" };

    /// <summary>A text is a connection string only when one of its parts says what it connects to.</summary>
    private static readonly HashSet<string> Targets = new(StringComparer.OrdinalIgnoreCase)
    {
        "data source", "datasource", "server", "address", "addr", "network address", "host", "initial catalog", "database", "dbq", "driver", "dsn", "metadata", "accountname", "endpoint",
    };

    /// <summary>These say it too, when the name of the setting says that it is a connection string.</summary>
    private static readonly HashSet<string> OtherTargets = new(StringComparer.OrdinalIgnoreCase) { "filename", "file name", "uri", "tcpip", "srvr" };

    private const string InnerConnection = "provider connection string";
    private const string InnerProperties = "extended properties";

    /// <param name="Name">Its name without spaces around it; empty when the part has no "=".</param>
    /// <param name="Start">Where the part begins.</param>
    /// <param name="ValueStart">Where its value begins, with the quote.</param>
    /// <param name="End">Where its value ends.</param>
    /// <param name="Quote">The quote around the value, or none.</param>
    /// <param name="IsClosed">Whether the quote has an end.</param>
    private readonly record struct ConnectionPart(string Name, int Start, int ValueStart, int End, char Quote, bool IsClosed);

    /// <summary>
    /// Redacts the settings file of a program, which is XML or JSON. Other than in traffic, a connection string keeps
    /// the parts that name the server and the database, because they are what the reader looks for.
    /// </summary>
    private string RedactSettings(string text)
    {
        var isMarkup = text.AsSpan().TrimStart("\uFEFF \t\r\n").StartsWith("<", StringComparison.Ordinal);
        var redacted = isMarkup ? RedactMarkup(text, isXml: true, 0) : RedactAny(text, null, 0);
        return ReplaceKnown(redacted); // Also in the names of elements.
    }

    /// <summary>
    /// The value of a setting whose name says that it is a connection string. Returns null when it has none of the known
    /// forms, because it can be a password.
    /// </summary>
    private string? RedactConnectionValue(string text)
    {
        var redacted = RedactConnection(text, isNamed: true) ?? RedactServers(text);
        if (redacted is not null)
            return redacted;
        return Address().IsMatch(text) ? Finish(RedactUrl(text, 0)) : DatabaseFile().IsMatch(text) || SqlServer().IsMatch(text) ? Finish(ReplaceKnown(text)) : null;
    }

    private static string Finish(string text) => SecretRedactor.Redact(KnownForms.Replace(text, Mark));

    /// <summary>Hides the secrets in a connection string. Returns null for any other text.</summary>
    /// <param name="text">The text.</param>
    /// <param name="isNamed">Whether its name says that it is one. Then its first part can have any name.</param>
    /// <param name="depth">How many connection strings are around it.</param>
    private string? RedactConnection(string text, bool isNamed = false, int depth = 0)
    {
        if (!text.Contains('=', StringComparison.Ordinal) || IsDocument(text))
            return null;
        text = ReplaceKnown(text);
        var parts = ReadConnection(text, ';');
        if (parts is not [{ Name.Length: > 0 } first, ..] || !parts.Exists(p => Targets.Contains(p.Name) || (isNamed && OtherTargets.Contains(p.Name)))
            || !(isNamed || FirstParts.Contains(first.Name) || SecretNames.Of(first.Name) == NameKind.Secret))
        {
            return null;
        }
        return Finish(RedactConnectionParts(text, parts, HarmlessParts, _ => false, depth));
    }

    /// <summary>
    /// Whether a text is JSON or XML, also when it is damaged. Read as a connection string, the names in it would be
    /// parts, so that a secret after them stays.
    /// </summary>
    private static bool IsDocument(string text)
    {
        var start = text.AsSpan().TrimStart("\uFEFF \t\r\n");
        return start is ['{' or '[' or '"' or '<', ..] || IsComment(start)
            // A name has none of these. They are also in what is left of a file whose start is missing.
            || start[..(start.IndexOf('=') is var end and >= 0 ? end : 0)].IndexOfAny(NotInNames) >= 0;
    }

    private static readonly SearchValues<char> NotInNames = SearchValues.Create("\"<>{}\n");

    /// <summary>Hides the secrets in <c>cache.test:6379,password=x</c>. Returns null for any other text, also for <c>ann:12345</c>.</summary>
    private string? RedactServers(string text)
    {
        text = ReplaceKnown(text);
        var parts = ReadConnection(text, ',');
        if (parts is not [{ Name: "" } first, ..] || Server().Match(text[first.Start..first.End]) is not { Success: true } server)
            return null;
        var hasOption = parts.Exists(p => p.Name.Length > 0 && (HarmlessOptions.Contains(p.Name) || SecretNames.Of(p.Name) == NameKind.Secret));
        if (server.Groups["full"].Success ? !hasOption && !server.Groups["port"].Success : !hasOption || !server.Groups["port"].Success)
            return null;
        return Finish(RedactConnectionParts(text, parts, HarmlessOptions, value => Server().Match(value) is { Success: true } other && (other.Groups["full"].Success || other.Groups["port"].Success), 0));
    }

    /// <param name="text">The text that the parts are in.</param>
    /// <param name="parts">Its parts.</param>
    /// <param name="harmless">The names whose values are no secret.</param>
    /// <param name="isKnown">Whether a part without a name is harmless.</param>
    /// <param name="depth">How many connection strings are around it.</param>
    private string RedactConnectionParts(string text, List<ConnectionPart> parts, HashSet<string> harmless, Predicate<string> isKnown, int depth)
    {
        var result = new StringBuilder(text.Length);
        var copied = 0;
        var isAfterSecret = false;
        var isInQuotes = false; // The ";" can be inside a quoted secret that began in the value of another part.
        foreach (var part in parts)
        {
            // Without quotes, a ";" ends a password too early, and then its rest looks like the next part. It can also
            // stand before a name, as "b},Pwd" in "Pwd={a;b},Pwd=x".
            var isOrdinary = !harmless.Contains(part.Name) && SecretNames.Of(part.Name) == NameKind.Ordinary;
            var isRest = isAfterSecret && !harmless.Contains(part.Name) && (SecretNames.Of(part.Name) is NameKind.Ordinary or NameKind.Described || isInQuotes || !ValueEnds.IsWholeName(part.Name));
            isInQuotes &= !harmless.Contains(part.Name);
            var start = part.Name.Length == 0 || isRest ? part.Start : part.ValueStart;
            var value = text[start..part.End];
            if (SecretValues.IsNoValue(value)
                || (part.Name.Length == 0 ? !isAfterSecret && isKnown(value)
                    : isOrdinary ? !isAfterSecret && ShortValue().IsMatch(value)
                    : harmless.Contains(part.Name) && part.IsClosed && !IsUnsure(part.Quote, value) && !part.Name.Equals(InnerProperties, StringComparison.OrdinalIgnoreCase) && (!NumberName().IsMatch(part.Name) || NumberValue().IsMatch(value))))
            {
                isAfterSecret &= isOrdinary || isRest;
                // In "Server=db,Password=x", the value of the server has another name in it.
                if (part.Quote == '\0' && value.AsSpan().ContainsAny('=', ':') && RedactPlain(value, depth) is var searched && searched != value)
                {
                    result.Append(text, copied, start - copied).Append(searched);
                    copied = part.End;
                    isAfterSecret = true;
                    isInQuotes = value.AsSpan().ContainsAny('"', '\'', '`');
                }
                continue;
            }
            isAfterSecret |= SecretNames.Of(part.Name) == NameKind.Secret;
            result.Append(text, copied, start - copied).Append(RedactInner(text, part, depth) ?? SecretRedactor.MarkLines(value, Mark));
            copied = part.End;
        }
        return result.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>Only ODBC knows "{" as a quote. For others, <c>{a;Password=x}</c> is two parts.</summary>
    private static bool IsUnsure(char quote, string value) => quote == '{' && value.Contains(';', StringComparison.Ordinal);

    /// <summary>A value that has parts of its own; null when it is not one.</summary>
    private string? RedactInner(string text, ConnectionPart part, int depth)
    {
        var isProperties = part.Name.Equals(InnerProperties, StringComparison.OrdinalIgnoreCase);
        if (!part.IsClosed || depth >= MaxDepth || !(isProperties || part.Name.Equals(InnerConnection, StringComparison.OrdinalIgnoreCase)))
            return null;
        if (part.Quote == '\0')
            return isProperties && FileFormat().IsMatch(text[part.ValueStart..part.End]) ? text[part.ValueStart..part.End] : null;
        var inner = text[(part.ValueStart + 1)..(part.End - 1)];
        var redacted = isProperties ? RedactConnectionParts(inner, ReadConnection(inner, ';'), HarmlessParts, FileFormat().IsMatch, depth + 1) : RedactConnection(inner, isNamed: true, depth + 1);
        return redacted is null ? null : $"{text[part.ValueStart]}{redacted}{text[part.End - 1]}";
    }

    [GeneratedRegex(@"^(?:jdbc:)?[A-Za-z][A-Za-z0-9+.\-]{0,20}://[^\s""'<>]+$", Options)]
    private static partial Regex Address();

    [GeneratedRegex(@"^(?:file:)?(?:[A-Za-z]:)?[^""'<>*?=;,@:\r\n]{1,260}\.(?:db3?|sqlite3?|s3db|sdf|mdf|mdb|accdb|fdb|gdb|udl|dsn)$", Options | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex DatabaseFile();

    /// <summary>What a data source of SQL Server is when it stands alone. Without the protocol, or with a short name, it could be a password.</summary>
    [GeneratedRegex(@"^tcp:[A-Za-z0-9-]{1,63}(?:\.[A-Za-z0-9-]{1,63}){1,10},[0-9]{1,5}$", Options | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex SqlServer();

    /// <summary>A server, whose name is "full" when it could not be that of a user, and its port.</summary>
    [GeneratedRegex(@"^(?:(?<full>localhost|[A-Za-z0-9-]{1,63}(?:\.[A-Za-z0-9-]{1,63}){1,10}|\[[0-9A-Fa-f:.]{2,45}\])|[A-Za-z0-9-]{1,63})(?<port>:[0-9]{1,5})?$", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Server();

    [GeneratedRegex("^(?:[0-9]{1,4}|on|off|y|n)$", Options | RegexOptions.IgnoreCase)]
    private static partial Regex ShortValue();

    /// <summary>The name of a part that has only numbers. Another value is the rest of a password.</summary>
    [GeneratedRegex("^port$|(?:timeout|size|lifetime|keepalive|retry|driverid|imex|maxscanrows)$", Options | RegexOptions.IgnoreCase)]
    private static partial Regex NumberName();

    [GeneratedRegex("^[0-9:.-]{1,12}$", Options)]
    private static partial Regex NumberValue();

    /// <summary>What the Jet and ACE providers read besides their own files.</summary>
    [GeneratedRegex("^(?:text|html import|excel [0-9.]{1,5}(?: xml| macro)?|dbase [0-9iv.]{1,4}|paradox [0-9.x]{1,4})$", Options | RegexOptions.IgnoreCase)]
    private static partial Regex FileFormat();

    /// <summary>The parts of <c>name=value;name='a;b';name={a;b}</c>. A quote inside a value is written twice.</summary>
    private static List<ConnectionPart> ReadConnection(string text, char separator)
    {
        var parts = new List<ConnectionPart>();
        for (var i = 0; i < text.Length; i++)
        {
            while (i < text.Length && (char.IsWhiteSpace(text[i]) || text[i] == separator))
                i++;
            if (i == text.Length)
                break;
            var start = i;
            while (i < text.Length && text[i] != '=' && text[i] != separator)
                i++;
            if (i == text.Length || text[i] == separator)
            {
                parts.Add(new ConnectionPart("", start, start, WithoutSpace(text, start, i), '\0', IsClosed: true));
                continue;
            }
            var name = text[start..i++].Trim();
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;
            var valueStart = i;
            var quote = i < text.Length && text[i] is '"' or '\'' or '{' ? text[i] : '\0';
            var isClosed = quote == '\0';
            if (!isClosed)
            {
                var close = quote == '{' ? '}' : quote;
                for (i++; i < text.Length && !isClosed; i++)
                {
                    if (text[i] != close)
                        continue;
                    if (i + 1 < text.Length && text[i + 1] == close)
                        i++;
                    else
                        isClosed = true;
                }
            }
            // What follows a closed quote belongs to the value too.
            var afterQuote = i;
            while (i < text.Length && text[i] != separator)
                i++;
            var end = WithoutSpace(text, valueStart, i);
            parts.Add(new ConnectionPart(name, start, valueStart, end, end > afterQuote ? '\0' : quote, isClosed));
        }
        return parts;
    }

    private static int WithoutSpace(string text, int start, int end)
    {
        while (end > start && char.IsWhiteSpace(text[end - 1]))
            end--;
        return end;
    }
}
