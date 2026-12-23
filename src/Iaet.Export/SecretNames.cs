using System.Text.RegularExpressions;

namespace Iaet.Export;

/// <summary>What the name of a field, header or parameter says about its value.</summary>
internal enum NameKind
{
    /// <summary>Nothing, or that it is harmless.</summary>
    Ordinary,

    /// <summary>The value is a secret.</summary>
    Secret,

    /// <summary>The value is one or more cookies, or only the name of one.</summary>
    Cookie,

    /// <summary>The value can be a secret or an ordinary word, as in <c>"auth": "cookie"</c>.</summary>
    Unsure,

    /// <summary>The value is seldom a secret, as with <c>"code": "NOT_FOUND"</c>.</summary>
    Unlikely,
}

/// <summary>Knows which names stand for credentials in captured traffic and in knowledge files.</summary>
internal static partial class SecretNames
{
    /// <summary>These name a secret wherever they are in the name, so <c>dbPassword</c> and <c>clientsecret</c> count too.</summary>
    private static readonly string[] Parts =
    [
        "password", "passwd", "passphrase", "passcode", "pwd", "secret", "credential", "bearer", "jwt", "csrf", "xsrf",
        "apikey", "accesskey", "privatekey", "sharedkey", "accountkey", "authkey", "clientkey", "encryptionkey",
        "signingkey", "licensekey", "masterkey", "sessionkey", "hmackey", "aeskey",
        "sessionid", "sessid", "authorization", "assertion", "samlresponse", "codeverifier",
        "authcode", "authorizationcode", "devicecode", "verificationcode", "confirmationcode", "activationcode",
        "resetcode", "recoverycode", "backupcode", "invitecode", "oobcode", "pincode", "otpcode",
    ];

    private static readonly HashSet<string> SecretWords = new(["pass", "otp", "totp", "pin", "cvv", "cvc", "psk"], StringComparer.Ordinal);

    private static readonly HashSet<string> UnsureWords = new(["auth", "session", "sid", "sig", "signature", "hmac", "ticket"], StringComparer.Ordinal);

    /// <summary>Tokens that only say where to continue, or that are counted, or public.</summary>
    private static readonly string[] HarmlessTokens =
    [
        "page", "paging", "pagination", "next", "prev", "previous", "sync", "continuation", "continue", "cursor", "start",
        "end", "resume", "publickey", "max", "min", "total", "prompt", "completion", "input", "output", "design",
    ];

    /// <summary>A name that ends with one of these describes the secret: <c>token_type</c>, <c>passwordLength</c>.</summary>
    private static readonly HashSet<string> Descriptions = new(
        [
            "type", "kind", "name", "names", "count", "length", "size", "limit", "min", "max", "in", "at", "exp", "expiry",
            "expires", "expiration", "ttl", "lifetime", "duration", "age", "date", "time", "timestamp", "version", "status",
            "enabled", "required", "supported", "policy", "strength", "format", "valid", "method", "methods", "mode",
            "scheme", "schemes", "algorithm", "alg", "label", "title", "description", "location", "source", "scope", "scopes",
            "provider", "issuer", "audience", "url", "uri", "endpoint", "endpoints", "header", "headers", "field", "fields",
            "param", "parameter", "domain", "path", "site", "purpose", "role", "category", "note", "notes", "comment",
            "message", "reason", "evidence", "confidence", "summary", "ref", "used", "present", "seen", "flow", "flows",
        ],
        StringComparer.Ordinal);

    /// <param name="name">The name.</param>
    /// <param name="isParameter">Whether it belongs to a URL or a form, where <c>code</c>, <c>key</c> and <c>state</c> are used for sign-in.</param>
    public static NameKind Of(string name, bool isParameter = false)
    {
        var words = WordsOf(name);
        if (words.Count == 0 || IsDescription(words))
            return NameKind.Ordinary;

        var joined = string.Concat(words);
        if (words.Contains("cookie") || words.Contains("cookies"))
            return NameKind.Cookie;
        if (Array.Exists(Parts, p => joined.Contains(p, StringComparison.Ordinal)) || SecretWords.Contains(words[^1]))
            return NameKind.Secret;
        if (IsToken(words, joined))
            return NameKind.Secret;
        if (UnsureWords.Contains(words[^1]))
            return NameKind.Unsure;
        if (joined is "code" or "key" or "state")
            return isParameter ? NameKind.Unsure : NameKind.Unlikely;
        return NameKind.Ordinary;
    }

    /// <summary>Whether a header holds credentials. <c>WWW-Authenticate</c> does not: it asks for them.</summary>
    public static bool IsSecretHeader(string name) => Of(name) is NameKind.Secret or NameKind.Cookie;

    /// <summary>Whether a field describes the object that it is in, so its value is no secret even inside <c>credentials</c>.</summary>
    public static bool IsDescription(string name) => WordsOf(name) is { Count: > 0 } words && IsDescription(words);

    /// <summary>Whether a field holds the name of something that another field gives the value of.</summary>
    public static bool IsNameField(string name) => WordsOf(name) is [.., "name" or "key" or "field" or "header" or "param" or "parameter" or "id"];

    public static bool IsValueField(string name) => WordsOf(name) is [.., "value" or "values" or "example" or "sample" or "default"];

    /// <summary>Whether a number with this name counts something, as in <c>"tokens": 512</c>.</summary>
    public static bool IsPlural(string name) => WordsOf(name) is [.., "tokens" or "cookies" or "secrets" or "passwords" or "credentials" or "keys"];

    private static bool IsDescription(List<string> words) =>
        Descriptions.Contains(words[^1]) || words is [.., "token" or "key", "id"];

    private static bool IsToken(List<string> words, string joined)
    {
        if (!words.Exists(w => w.EndsWith("token", StringComparison.Ordinal) || w.EndsWith("tokens", StringComparison.Ordinal)))
            return false;
        var before = joined[..joined.LastIndexOf("token", StringComparison.Ordinal)];
        return !Array.Exists(HarmlessTokens, h => before.EndsWith(h, StringComparison.Ordinal));
    }

    private static List<string> WordsOf(string name)
    {
        var words = new List<string>();
        foreach (var match in Word().EnumerateMatches(name))
#pragma warning disable CA1308 // Compared with lower-case words, not used to normalize for security.
            words.Add(name.Substring(match.Index, match.Length).ToLowerInvariant());
#pragma warning restore CA1308
        return words;
    }

    [GeneratedRegex("[A-Z]+(?![a-z])|[A-Z]?[a-z]+")]
    private static partial Regex Word();
}
