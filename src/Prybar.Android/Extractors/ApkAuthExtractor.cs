using System.Text.RegularExpressions;
using Prybar.Core.Models;

namespace Prybar.Android.Extractors;

public static partial class ApkAuthExtractor
{
    /// <summary>Finds credentials and auth headers in one Java source file.</summary>
    public static IReadOnlyList<AuthEntry> Extract(string javaSource, string sourceFile) =>
        Analyze(javaSource, sourceFile).Entries;

    /// <summary>Like <see cref="Extract"/>, and counts what was left out.</summary>
    public static AuthExtractionResult Analyze(string javaSource, string sourceFile)
    {
        if (string.IsNullOrEmpty(javaSource))
            return new AuthExtractionResult([], 0);

        var lookupKeys = 0;
        var results = new List<AuthEntry>();
        var lines = javaSource.Split('\n');

        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var line = lines[lineIdx];

            // API key constants: static final String KEY_NAME = "value"
            foreach (Match match in ApiKeyConstantPattern().Matches(line))
            {
                if (Rate(match.Groups[1].Value, match.Groups[2].Value) is not { } confidence)
                {
                    lookupKeys++;
                    continue;
                }

                results.Add(new AuthEntry
                {
                    Key = match.Groups[1].Value,
                    Value = match.Groups[2].Value,
                    SourceFile = sourceFile,
                    LineNumber = lineIdx + 1,
                    PatternType = "constant",
                    Confidence = confidence,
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

        return new AuthExtractionResult(results, lookupKeys);
    }

    /// <summary>
    /// Rates a constant as a credential. Returns <see langword="null"/> only for a clear lookup key, which names
    /// something, such as <c>KEY_MESSAGES = "messages"</c>. What stays unclear is kept with low confidence.
    /// </summary>
    private static ConfidenceLevel? Rate(string name, string value)
    {
        if (KnownFormatPattern().IsMatch(value))
            return ConfidenceLevel.High;

        // The value repeats words of the name, or is a dotted identifier
        var words = ToWords(name);
        if (words.Contains(ToWords(value), StringComparison.Ordinal) || DottedIdentifierPattern().IsMatch(value))
            return null;

        var isNamePrefix = LookupPrefixPattern().IsMatch(words);
        var isIdentifier = IdentifierPattern().IsMatch(value);
        if (CredentialNamePattern().IsMatch(words))
            return isNamePrefix && isIdentifier ? ConfidenceLevel.Low : ConfidenceLevel.Medium;

        // A long unbroken mix of letters and digits is key material whatever it is called
        if (KeyMaterialPattern().IsMatch(value) && !isIdentifier)
            return ConfidenceLevel.Medium;

        // KEY_THEME = "ui_theme", or a name with KEY or API inside another word, as in TOKENIZER_NAME = "porter"
        var isAboutKeys = KeyWordPattern().IsMatch(words);
        if (isIdentifier && (isNamePrefix || !isAboutKeys))
            return null;

        // API_URL and API_VERSION describe an API, they do not open it
        return isAboutKeys || (value.Length >= 8 && value.Any(char.IsDigit) && !value.Contains("://", StringComparison.Ordinal))
            ? ConfidenceLevel.Low
            : null;
    }

    /// <summary>Writes a name as <c>_API_KEY_2_</c>, whatever its style, so that whole words can be compared.</summary>
    private static string ToWords(string name) =>
        $"_{WordBoundaryPattern().Replace(name, "_").Trim('_').ToUpperInvariant()}_";

    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Za-z])(?=[0-9])|[^A-Za-z0-9]+")]
    private static partial Regex WordBoundaryPattern();

    // JWT, Google, AWS, SendGrid, Firebase, Stripe, GitHub, Slack
    [GeneratedRegex("""
        ^(?:eyJ[\w-]+\.[\w-]+\.[\w-]* | AIza[\w-]{33,} | A[KS]IA[A-Z0-9]{16} | SG\.[\w-]+\.[\w-]+ | [\w-]+:APA91b[\w-]+
        | [spr]k_(?:live|test)_\w+ | gh[opsu]_\w{20,} | xox[abprs]-[\w-]+)$
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex KnownFormatPattern();

    [GeneratedRegex(@"^(?=.*[0-9])(?=.*[A-Za-z])[A-Za-z0-9+/=_-]{20,}$")]
    private static partial Regex KeyMaterialPattern();

    // Words joined as in code: messages, ui_theme, auto-play, sortOrder2
    [GeneratedRegex("^[A-Za-z]+(?:[_.:-][A-Za-z]+)*[0-9]?$")]
    private static partial Regex IdentifierPattern();

    // Joined words count too: AUTHTOKEN, clientsecret, SECRETKEY
    [GeneratedRegex("""
        (?: (?: API|APP|ACCESS|ADMIN|AES|AUTH|CIPHER|CLIENT|CONSUMER|CRYPTO?|DES|ENC|ENCRYPT(?:ION)?|HASH|HMAC|JWT|LICENSE|MAPS?
              |MASTER|PRIVATE|PUBLISHABLE|RSA|SECRET|SECURE|SECURITY|SERVER|SERVICE|SHARED|SIGN(?:ING|ATURE)?|SUBSCRIPTION)_?KEY
          | SECRET | TOKEN | CLIENT_?ID | PASSWORD | PASSPHRASE )S?_
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex CredentialNamePattern();

    [GeneratedRegex("^_(?:KEY|EXTRA|ARG|PREFS?|PREFERENCE|PARAM|FIELD|COLUMN|TAG|ACTION|EVENT|BUNDLE)_")]
    private static partial Regex LookupPrefixPattern();

    [GeneratedRegex("(?:KEY|SECRET|TOKEN)S?_")]
    private static partial Regex KeyWordPattern();

    [GeneratedRegex(@"^(?:android|androidx|com|org|net|io|java|kotlin)(?:\.[A-Za-z_]\w*)+$")]
    private static partial Regex DottedIdentifierPattern();

    [GeneratedRegex(@"(?:static\s+)?(?:final\s+)?String\s+(\w*(?:KEY|SECRET|TOKEN|CLIENT_?ID|API)\w*)\s*=\s*""([^""]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ApiKeyConstantPattern();

    [GeneratedRegex(@"""(AIza[A-Za-z0-9_-]{33,39})")]
    private static partial Regex GoogleApiKeyPattern();

    [GeneratedRegex(@"(?:addHeader|header)\(""([^""]+)")]
    private static partial Regex HeaderPattern();
}
