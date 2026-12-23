using System.Text.RegularExpressions;

namespace Prybar.Export;

/// <summary>
/// Shared utility for redacting sensitive HTTP header values before export.
/// </summary>
public static partial class HeaderRedactor
{
    /// <summary>
    /// Returns <c>&lt;REDACTED&gt;</c> when the header name or value indicates a credential,
    /// or when the value already contains the sentinel. All other values are returned unchanged.
    /// </summary>
    /// <param name="key">The header name (case-insensitive).</param>
    /// <param name="value">The header value.</param>
    /// <returns>The original value, or <c>&lt;REDACTED&gt;</c>.</returns>
    public static string RedactHeaderValue(string key, string value) => IsSecret(key, value) ? "<REDACTED>" : value;

    internal static bool IsSecret(string key, string value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);

        if (value.Contains("<REDACTED>", StringComparison.OrdinalIgnoreCase) || BearerToken().IsMatch(value) || value.StartsWith("session=", StringComparison.OrdinalIgnoreCase))
            return true;
        // X-CSRF-Token, X-Api-Key and Set-Cookie are known by their words, like any other X-Auth-Token
        var kind = SecretNames.Of(key);
        return kind == NameKind.Cookie
            ? !SecretValues.IsNoValue(value)
            : SecretValues.IsSecret(kind, value) && !SecretNames.IsHarmlessNumber(key, value) && !SecretNames.IsNameOfHolder(key, value);
    }

    /// <summary>A token after the scheme. <c>Bearer realm="shop"</c> only asks for one.</summary>
    [GeneratedRegex(@"^Bearer\s+[^\s,=""]+=*\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerToken();
}
