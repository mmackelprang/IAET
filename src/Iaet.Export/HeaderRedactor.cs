namespace Iaet.Export;

/// <summary>
/// Shared utility for redacting sensitive HTTP header values before export.
/// </summary>
public static class HeaderRedactor
{
    /// <summary>
    /// Returns <c>&lt;REDACTED&gt;</c> when the header name or value indicates a credential,
    /// or when the value already contains the sentinel. All other values are returned unchanged.
    /// </summary>
    /// <param name="key">The header name (case-insensitive).</param>
    /// <param name="value">The header value.</param>
    /// <returns>The original value, or <c>&lt;REDACTED&gt;</c>.</returns>
    public static string RedactHeaderValue(string key, string value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);

        if (value.Contains("<REDACTED>", StringComparison.OrdinalIgnoreCase))
            return "<REDACTED>";

        if (value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return "<REDACTED>";

        if (value.Contains("session=", StringComparison.OrdinalIgnoreCase))
            return "<REDACTED>";

        // X-CSRF-Token, X-Api-Key and Set-Cookie are known by their words, like any other X-Auth-Token
        if (SecretNames.IsSecretHeader(key) && value.Length > 0)
            return "<REDACTED>";

        return value;
    }
}
