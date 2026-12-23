using System.Collections.Concurrent;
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

    /// <summary>The value is a secret when it looks random. It can also be a word, as in <c>"auth": "cookie"</c>.</summary>
    Unsure,

    /// <summary>The value is seldom a secret, as with <c>"code": "NOT_FOUND"</c>.</summary>
    Unlikely,
}

/// <summary>
/// Knows which names stand for credentials. It is the only place that decides this, for headers, JSON, forms, URLs,
/// markup, scripts and text. A name is split into words (<c>adminToken</c>, <c>admin_token</c>, <c>X-Admin-Token</c>),
/// and only whole words are compared: "secretary" is not a secret, and "hockey" is not a key.
/// </summary>
internal static partial class SecretNames
{
    private static HashSet<string> Words(string words) => new(words.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    /// <summary>These name a secret wherever they are in the name, unless its last word describes the secret.</summary>
    private static readonly HashSet<string> Secrets = Words(
        "password passwd pwd pw passphrase passcode secret credential credentials jwt csrf xsrf bearer otp totp pin cvv cvc psk ltk "
        + "authorization authentication assertion mnemonic jsessionid phpsessid sessid pass passwords secrets pincode");

    /// <summary>Secrets that people choose, so they can have several words.</summary>
    private static readonly HashSet<string> Phrases = Words(
        "password passwords passwd pwd pw passphrase passcode secret secrets phrase mnemonic answer authorization pin");

    /// <summary>With one of these at the end, a number counts something: <c>"tokens": 512</c>.</summary>
    private static readonly HashSet<string> Counts = Words("tokens pass passes passed keys codes secrets credentials");

    /// <summary>A name that ends with one of these describes the secret: <c>token_type</c>, <c>passwordLength</c>.</summary>
    private static readonly HashSet<string> Descriptions = Words(
        "type kind name names count length size limit min max in at exp expiry expires expiration ttl lifetime duration age date time "
        + "timestamp version status enabled required supported policy strength format valid method methods mode scheme schemes algorithm "
        + "alg label title description location source scope scopes provider issuer audience url uri urls endpoint endpoints header "
        + "headers field fields param parameter domain path site purpose role category note notes comment message reason evidence "
        + "confidence summary ref used present seen flow flows remaining usage budget quota symbol decimals address supply price "
        + "balance contract standard index class consent banner notice preferences settings form input error help toggle reset "
        + "changed updated created visible placeholder autocomplete allowed attempts");

    /// <summary>What a token is when it is no credential: the word before it.</summary>
    private static readonly HashSet<string> HarmlessTokens = Words(
        "page paging pagination next prev previous sync continuation continue cursor start end resume public max min total prompt "
        + "completion input output design reasoning cached remaining special stop pad eos bos unexpected ratelimit");

    private static readonly HashSet<string> SecretKeys = Words(
        "api access private secret shared account auth client encryption signing license master session hmac aes des rsa subscription "
        + "function functions wifi wep wpa service webhook stream storage consumer admin host pairing security decryption root");

    private static readonly HashSet<string> HarmlessKeys = Words("public primary foreign sort partition cache object row issue project socket i18n translation message");

    private static readonly HashSet<string> SecretCodes = Words(
        "mfa sms login access security pairing auth authorization authentication device verification verify confirmation confirm "
        + "activation reset recovery backup invite invitation oob pin otp unlock email tfa fa signin user");

    private static readonly HashSet<string> SecretPhrases = Words("seed recovery secret backup pass security");

    private static readonly HashSet<string> UnsureWords = Words("auth session sess sid sig signature hmac ticket verifier");

    /// <summary>The words that a name without capitals or separators can be made of, such as <c>clientsecret</c>.</summary>
    private static readonly HashSet<string> Parts = [.. Secrets, .. SecretKeys, .. SecretCodes, .. HarmlessTokens, .. UnsureWords,
        .. Words("token tokens key keys code id db database my new old current confirm user app web oauth refresh bot cookie cookies response saml x type")];

    /// <summary>The part of a path after one of these is a secret even when it is short.</summary>
    private static readonly HashSet<string> SecretParents = Words("token reset verify verification confirm confirmation invite invitation activate activation magic unsubscribe password otp");

    /// <summary>The part of a path after one of these is a secret when it is long and random.</summary>
    private static readonly HashSet<string> PossibleParents = Words("tokens key keys apikey apikeys secret secrets hook hooks webhook webhooks session sessions invites invitations");

    private static readonly string[] Endings = ["token", "password", "passwd", "secret"];

    private sealed record Name(NameKind Kind, NameKind InParameter, List<string> Words);

    private static readonly ConcurrentDictionary<string, Name> Known = new(StringComparer.Ordinal);

    /// <param name="name">The name.</param>
    /// <param name="isParameter">Whether it belongs to a URL, a form or a script, where <c>code</c>, <c>key</c> and <c>state</c> are used for sign-in.</param>
    public static NameKind Of(string name, bool isParameter = false) => isParameter ? Read(name).InParameter : Read(name).Kind;

    /// <summary>Whether a field describes the object that it is in, so its value is no secret even inside <c>credentials</c>.</summary>
    public static bool IsDescription(string name) => Read(name).Words is [.., var last] && Descriptions.Contains(last);

    /// <summary>Whether a field holds the name of something that another field gives the value of.</summary>
    public static bool IsNameField(string name) =>
        Read(name).Words is [.., "name" or "key" or "field" or "header" or "param" or "parameter" or "id" or "type" or "kind" or "label" or "property" or "attribute"];

    public static bool IsValueField(string name) =>
        Read(name).Words is [.., "value" or "values" or "val" or "example" or "sample" or "default" or "content" or "text" or "data"];

    /// <summary>Whether a number with this name is a count, and no secret.</summary>
    public static bool IsCount(string name) => Read(name).Words is [.., var last] && Counts.Contains(last);

    /// <summary>Whether a number with this name is a secret, such as a PIN.</summary>
    public static bool CanBeNumber(string name) => Of(name) == NameKind.Secret && !IsCount(name);

    /// <summary>Whether the value is a scheme and a credential, as in <c>Authorization: Bearer x</c>.</summary>
    public static bool HasScheme(string name) => Read(name).Words is [.., "authorization"];

    /// <summary>Whether the secret can have several words.</summary>
    public static bool IsPhrase(string name) => Read(name).Words.Exists(Phrases.Contains);

    public static bool IsSecretParent(string segment) => Read(segment).Words is { Count: <= 4 } words && words.Exists(SecretParents.Contains);

    public static bool IsPossibleParent(string segment) => Read(segment).Words is { Count: <= 4 } words && words.Exists(PossibleParents.Contains);

    private static Name Read(string name)
    {
        if (Known.TryGetValue(name, out var known))
            return known;
        // A longer text is not a name, and only its end could say something.
        var words = Split(name.Length > 200 ? name[^200..] : name);
        var kind = Classify(words, isParameter: false);
        var read = new Name(kind, Classify(words, isParameter: true), words);
        // Captured names can be data, so there is no end to them.
        if (name.Length <= 100 && Known.Count < 20_000)
            Known.TryAdd(name, read);
        return read;
    }

    private static NameKind Classify(List<string> words, bool isParameter)
    {
        if (words.Count == 0 || Descriptions.Contains(words[^1]))
            return NameKind.Ordinary;
        var last = words[^1];
        var before = words.Count > 1 ? words[^2] : "";

        if (words.Contains("cookie") || words.Contains("cookies"))
            return NameKind.Cookie;
        if (words.Exists(Secrets.Contains))
            return words.Contains("boarding") ? NameKind.Ordinary : NameKind.Secret;
        // As in privateKeyPem. An accessKeyId is not secret.
        for (var i = 1; i < words.Count - 1 && last != "id"; i++)
        {
            if (words[i] == "key" && SecretKeys.Contains(words[i - 1]))
                return NameKind.Secret;
        }
        switch (last)
        {
            case "token" or "tokens":
                return HarmlessTokens.Contains(before) || words is [.., "public", "key", _] || words.Contains("ratelimit") ? NameKind.Ordinary : NameKind.Secret;
            case "key" or "keys" when words.Count > 1:
                return SecretKeys.Contains(before) ? NameKind.Secret : HarmlessKeys.Contains(before) ? NameKind.Ordinary : NameKind.Unsure;
            case "code" or "codes" when words.Count > 1:
                return SecretCodes.Contains(before) ? NameKind.Secret : NameKind.Ordinary;
            case "phrase" or "answer" when SecretPhrases.Contains(before):
                return NameKind.Secret;
            case "id" when before is "session" or "sess":
                return NameKind.Secret;
            case "id" when before is "token" or "key":
                return NameKind.Ordinary;
            case "response" when before == "saml":
                return NameKind.Secret;
            case "code" or "key" or "state" when words.Count == 1:
                return isParameter ? NameKind.Unsure : NameKind.Unlikely;
        }
        if (words is ["code", "verifier"])
            return NameKind.Secret;
        return words.Contains("token") || UnsureWords.Contains(last) ? NameKind.Unsure : NameKind.Ordinary;
    }

    private static List<string> Split(string name)
    {
        var words = new List<string>();
        foreach (var match in Word().EnumerateMatches(name))
        {
#pragma warning disable CA1308 // Compared with lower-case words, not used to normalize for security.
            var word = name.Substring(match.Index, match.Length).ToLowerInvariant();
#pragma warning restore CA1308
            if (Parts.Contains(word) || Descriptions.Contains(word) || Take(word, words) is not { } parts)
                words.Add(word);
            else
                words.AddRange(parts);
        }
        return words;
    }

    /// <summary>Splits <c>useraccesstoken</c> into known words. Returns null when a part is left over.</summary>
    private static List<string>? Take(string word, List<string> before)
    {
        if (word.Length is < 5 or > 40)
            return null;
        // last[i] is the start of a known word that ends at i, when everything before it is known too.
        var last = new int[word.Length + 1];
        Array.Fill(last, -1, 1, word.Length);
        var lookup = Parts.GetAlternateLookup<ReadOnlySpan<char>>();
        for (var end = 1; end <= word.Length; end++)
        {
            for (var start = 0; start < end && last[end] < 0; start++)
            {
                if ((start == 0 || last[start] >= 0) && lookup.Contains(word.AsSpan(start, end - start)))
                    last[end] = start;
            }
        }
        if (last[^1] < 0)
        {
            // No other words end like this: csrfmiddlewaretoken
            return Endings.FirstOrDefault(e => word.EndsWith(e, StringComparison.Ordinal)) is { } ending ? [word[..^ending.Length], ending] : null;
        }
        var parts = new List<string>();
        for (var end = word.Length; end > 0; end = last[end])
            parts.Insert(0, word[last[end]..end]);
        return parts;
    }

    [GeneratedRegex("[A-Z]+(?![a-z])|[A-Z]?[a-z]+")]
    private static partial Regex Word();
}
