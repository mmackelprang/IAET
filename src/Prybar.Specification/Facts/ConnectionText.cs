using System.Text;

namespace Prybar.Specification.Facts;

/// <summary>
/// Reads a connection string such as <c>Server=.;Database=Shop;Password=[REDACTED]</c>. The parts that are not hidden
/// say what a rebuild has to connect to.
/// </summary>
internal static class ConnectionText
{
    /// <summary>Of Entity Framework: a connection string inside another one.</summary>
    private const string Inner = "provider connection string";

    /// <summary>The names that the provider for SQL Server treats as the same.</summary>
    private static readonly Dictionary<string, string> SqlNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["data source"] = "Data Source", ["server"] = "Data Source", ["address"] = "Data Source", ["addr"] = "Data Source", ["network address"] = "Data Source",
        ["initial catalog"] = "Initial Catalog", ["database"] = "Initial Catalog",
        ["integrated security"] = "Integrated Security", ["trusted_connection"] = "Integrated Security",
    };

    /// <summary>
    /// All names of the provider for SQL Server:
    /// https://learn.microsoft.com/dotnet/api/microsoft.data.sqlclient.sqlconnection.connectionstring, and the ones that
    /// only System.Data.SqlClient has.
    /// </summary>
    private static readonly HashSet<string> SqlKeywords = new(SqlNames.Keys, StringComparer.OrdinalIgnoreCase)
    {
        "app", "application intent", "applicationintent", "application name", "attachdbfilename", "extended properties", "initial file name", "attestation protocol", "authentication",
        "column encryption setting", "command timeout", "connect retry count", "connectretrycount", "connect retry interval", "connectretryinterval",
        "connect timeout", "connection timeout", "timeout", "current language", "language", "enclave attestation url", "encrypt", "enlist",
        "failover partner", "failover partner spn", "failoverpartnerspn", "host name in certificate", "hostnameincertificate", "server certificate", "servercertificate",
        "ip address preference", "ipaddresspreference", "load balance timeout", "connection lifetime", "max pool size", "min pool size",
        "multiple active result sets", "multipleactiveresultsets", "multi subnet failover", "multisubnetfailover", "network library", "network", "net", "packet size", "password", "pwd",
        "persist security info", "persistsecurityinfo", "pool blocking period", "poolblockingperiod", "pooling", "replication", "server spn", "serverspn", "transaction binding",
        "transparent network ip resolution", "transparentnetworkipresolution", "trust server certificate", "trustservercertificate", "type system version",
        "user id", "uid", "user", "user instance", "workstation id", "wsid",
        "asynchronous processing", "async", "connection reset", "context connection",
    };

    /// <summary>Whether it names what it connects to, so that it is a connection string whatever its setting is called.</summary>
    public static bool IsOne(string text) => Read(text, null).Parts is { } parts
        && parts.Exists(p => p.Name?.ToUpperInvariant() is "DATA SOURCE" or "SERVER" or "NETWORK ADDRESS" or "INITIAL CATALOG" or "DATABASE");

    /// <summary>
    /// The parts with their names, and <see cref="SettingsFacts.Hidden"/> for each value that was hidden; null when the
    /// text does not have the form of a connection string.
    /// </summary>
    /// <param name="text">The connection string.</param>
    /// <param name="provider">The provider that the settings name; null when they name none.</param>
    /// <param name="isInner">Whether it is part of another one.</param>
    public static string? Describe(string text, string? provider, bool isInner = false)
    {
        var (parts, isSql) = Read(text, provider);
        if (parts is null)
            return null;
        var innerProvider = parts.Find(p => "provider".Equals(p.Name, StringComparison.OrdinalIgnoreCase)).Value?.Trim('"', '\'');
        var result = new StringBuilder(text.Length);
        foreach (var (name, value) in parts)
        {
            if (result.Length > 0)
                result.Append("; ");
            if (name is null || FactList.HasMark(name))
            {
                result.Append(SettingsFacts.Hidden);
                continue;
            }
            result.Append(isSql && SqlNames.TryGetValue(name, out var known) ? known : name).Append('=');
            if (!isInner && name.Equals(Inner, StringComparison.OrdinalIgnoreCase) && value is ['"' or '\'', .., '"' or '\''] && Describe(value[1..^1], innerProvider, isInner: true) is { } inner)
                result.Append('(').Append(inner).Append(')');
            else
                result.Append(FactList.HasMark(value) ? SettingsFacts.Hidden : value);
        }
        return result.ToString();
    }

    /// <summary>The parts, and whether they are for SQL Server. Another provider can mean something else by the same names.</summary>
    private static (List<(string? Name, string Value)>? Parts, bool IsSql) Read(string text, string? provider)
    {
        if (provider is "System.Data.SqlClient" or "Microsoft.Data.SqlClient")
            return (Split(text, hasBraces: false), true);
        var isKnown = !string.IsNullOrEmpty(provider);
        // Only ODBC knows "{" as a quote.
        if (!isKnown || provider == "System.Data.Odbc")
        {
            var parts = Split(text, hasBraces: true);
            if (isKnown || (parts is not null && parts.Exists(p => p.Name?.ToUpperInvariant() is "DRIVER" or "DSN")))
                return (parts, false);
        }
        var plain = Split(text, hasBraces: false);
        // A database that is a file is one of Firebird or Access.
        var isSql = !isKnown && plain is not null && plain.TrueForAll(p => p.Name is null
            || (SqlKeywords.Contains(p.Name) && !(p.Name.Equals("database", StringComparison.OrdinalIgnoreCase) && p.Value.AsSpan().IndexOfAny('\\', '/', ':') >= 0)));
        return (plain, isSql);
    }

    /// <summary>The parts, with the quotes around their values. A part without a name is only allowed when it is hidden.</summary>
    private static List<(string? Name, string Value)>? Split(string text, bool hasBraces)
    {
        var parts = new List<(string?, string)>();
        for (var at = 0; at < text.Length; at++)
        {
            var end = text.AsSpan(at).IndexOfAny('=', ';') is var found and >= 0 ? at + found : text.Length;
            var name = text[at..end].Trim();
            if (end == text.Length || text[end] == ';')
            {
                if (FactList.HasMark(name))
                    parts.Add((null, name));
                else if (name.Length > 0)
                    return null;
                at = end;
                continue;
            }
            if (name.Length == 0)
                return null;
            at = end + 1;
            while (at < text.Length && char.IsWhiteSpace(text[at]))
                at++;
            var start = at;
            if (at < text.Length && (text[at] is '"' or '\'' || (hasBraces && text[at] == '{')))
            {
                var close = text[at] == '{' ? '}' : text[at];
                for (at++; ; at++)
                {
                    if (at >= text.Length)
                        return null; // The quote has no end, so nobody knows where the parts end.
                    if (text[at] != close)
                        continue;
                    if (at + 1 >= text.Length || text[at + 1] != close)
                        break;
                    at++;
                }
            }
            at = at < text.Length && text.IndexOf(';', at) is var next and >= 0 ? next : text.Length;
            parts.Add((name, text[start..at].Trim()));
        }
        return parts.Exists(p => p.Item1 is not null) ? parts : null;
    }
}
