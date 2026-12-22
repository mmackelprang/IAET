using System.Text.RegularExpressions;

namespace Iaet.Android.Extractors;

public static partial class ApkAuthExtractor
{
    public static IReadOnlyList<AuthEntry> Extract(string javaSource, string sourceFile)
    {
        if (string.IsNullOrEmpty(javaSource))
            return [];

        var results = new List<AuthEntry>();
        var lines = javaSource.Split('\n');

        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var line = lines[lineIdx];

            // API key constants: static final String KEY_NAME = "value"
            foreach (Match match in ApiKeyConstantPattern().Matches(line))
            {
                if (!IsLikelyCredential(match.Groups[1].Value, match.Groups[2].Value))
                    continue;

                results.Add(new AuthEntry
                {
                    Key = match.Groups[1].Value,
                    Value = match.Groups[2].Value,
                    SourceFile = sourceFile,
                    LineNumber = lineIdx + 1,
                    PatternType = "constant",
                });
            }

            // Google API keys (AIza...) even in obfuscated code
            foreach (Match match in GoogleApiKeyPattern().Matches(line))
            {
                var keyValue = match.Groups[1].Value;
                if (!results.Any(r => r.Value == keyValue))
                {
                    results.Add(new AuthEntry
                    {
                        Key = "GOOGLE_API_KEY",
                        Value = keyValue,
                        SourceFile = sourceFile,
                        LineNumber = lineIdx + 1,
                        PatternType = "google-api-key",
                    });
                }
            }

            // Header construction: addHeader("Name", ...)
            foreach (Match match in HeaderPattern().Matches(line))
            {
                var headerName = match.Groups[1].Value;
                if (headerName.Contains("auth", StringComparison.OrdinalIgnoreCase)
                    || headerName.Contains("api-key", StringComparison.OrdinalIgnoreCase)
                    || headerName.Contains("token", StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(new AuthEntry
                    {
                        Key = headerName,
                        Value = "[dynamic]",
                        SourceFile = sourceFile,
                        LineNumber = lineIdx + 1,
                        PatternType = "header",
                    });
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Tells a credential from the many constants that only name something, such as
    /// <c>KEY_MESSAGES = "messages"</c> or <c>KEY_ACCESS_TOKEN = "access_token"</c>.
    /// </summary>
    private static bool IsLikelyCredential(string name, string value)
    {
        // A long unbroken mix of letters and digits is key material whatever it is called
        if (KeyMaterialPattern().IsMatch(value))
            return true;

        var words = CamelBoundaryPattern().Replace(name, "_");
        if (!CredentialNamePattern().IsMatch(words))
            return false;

        // The value repeats the name, or is a dotted identifier: it is a lookup key, not a secret
        return !Letters(name).Contains(Letters(value), StringComparison.OrdinalIgnoreCase)
            && !DottedIdentifierPattern().IsMatch(value);
    }

    private static string Letters(string text) => string.Concat(text.Where(char.IsLetterOrDigit));

    [GeneratedRegex(@"^(?=.*[0-9])(?=.*[A-Za-z])[A-Za-z0-9+/=_-]{20,}$")]
    private static partial Regex KeyMaterialPattern();

    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])")]
    private static partial Regex CamelBoundaryPattern();

    [GeneratedRegex("(?:^|_)(?:(?:API|APP|ACCESS|AUTH|CLIENT|CONSUMER|ENCRYPTION|MAPS|PRIVATE|SIGNING|SUBSCRIPTION)_?KEY|SECRET|TOKEN|CLIENT_?ID)(?:_|$)", RegexOptions.IgnoreCase)]
    private static partial Regex CredentialNamePattern();

    [GeneratedRegex(@"^(?:android|androidx|com|org|net|io|java|kotlin)(?:\.[A-Za-z_]\w*)+$")]
    private static partial Regex DottedIdentifierPattern();

    [GeneratedRegex(@"(?:static\s+)?(?:final\s+)?String\s+(\w*(?:KEY|SECRET|TOKEN|CLIENT_?ID|API)\w*)\s*=\s*""([^""]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ApiKeyConstantPattern();

    [GeneratedRegex(@"""(AIza[A-Za-z0-9_-]{33,39})")]
    private static partial Regex GoogleApiKeyPattern();

    [GeneratedRegex(@"(?:addHeader|header)\(""([^""]+)")]
    private static partial Regex HeaderPattern();
}
