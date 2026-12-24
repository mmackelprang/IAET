using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Prybar.Export;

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

    /// <summary>The value describes a secret, but can also be one: <c>passwordReset</c>. It is a secret only when it looks random.</summary>
    Described,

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
        + "authorization authentication assertion mnemonic jsessionid phpsessid sessid pass passwords secrets pincode "
        + "pswd psw passwrd paswd pword privkey");

    /// <summary>Secrets that people choose, so they can have several words.</summary>
    private static readonly HashSet<string> Phrases = Words(
        "password passwords passwd pwd pw passphrase passcode secret secrets phrase mnemonic answer authorization pin pswd psw passwrd paswd pword");

    /// <summary>A name that begins with one of these can ask for yes or no: <c>ShowPassword</c>.</summary>
    private static readonly HashSet<string> Questions = Words("show hide use encrypt enable disable allow require remember save store is has");

    /// <summary>With one of these at the end, a number counts something: <c>"tokens": 512</c>.</summary>
    private static readonly HashSet<string> Counts = Words("tokens pass passes passed keys codes secrets credentials");

    /// <summary>
    /// A name that ends with one of these describes the secret: <c>token_type</c>, <c>passwordLength</c>. Only words that
    /// cannot stand for the value itself belong here.
    /// </summary>
    private static readonly HashSet<string> Descriptions = Words(
        "type kind name names count length size limit min max in at exp expiry expires expiration ttl lifetime duration age date time "
        + "timestamp version status enabled required supported policy strength format valid method methods mode scheme schemes algorithm "
        + "alg label title description location scope scopes provider issuer audience url uri urls endpoint endpoints domain path "
        + "purpose role category reason evidence confidence summary flow flows remaining usage budget quota symbol decimals address "
        + "supply price balance contract standard consent banner notice preferences placeholder autocomplete allowed attempts");

    /// <summary>A name that ends with one of these mostly describes the secret, but a page can also call its value like this.</summary>
    private static readonly HashSet<string> PossibleDescriptions = Words(
        "source site note notes comment message ref used present seen index class settings error help toggle reset changed updated created window expression through");

    /// <summary>What a page adds to the name of the value that it holds: <c>passwordInput</c>, <c>txtPasswordField</c>.</summary>
    private static readonly HashSet<string> Holders = Words("input inputs field fields form box textbox param parameter header headers visible");

    /// <summary>Before "token", these mostly count something. A value that is not a number is a secret when it looks random.</summary>
    private static readonly HashSet<string> CountedTokens = Words(
        "max min total prompt completion output design reasoning cached remaining special stop pad eos bos unexpected public resume");

    /// <summary>What a token is when it is no credential: the word before it.</summary>
    private static readonly HashSet<string> HarmlessTokens = Words(
        "page paging pagination next prev previous sync continuation continue cursor start end ratelimit");

    private static readonly HashSet<string> SecretKeys = Words(
        "api access private secret shared account auth client encryption signing license master session hmac aes des rsa subscription "
        + "function functions wifi wep wpa service webhook stream storage consumer admin host pairing security decryption root");

    private static readonly HashSet<string> HarmlessKeys = Words("public primary foreign sort partition cache object row issue socket i18n translation message");

    private static readonly HashSet<string> SecretCodes = Words(
        "mfa sms login access security pairing auth authorization authentication device verification verify confirmation confirm "
        + "activation reset recovery backup invite invitation oob pin otp unlock email tfa fa factor authenticator signin user");

    private static readonly HashSet<string> SecretPhrases = Words("seed recovery secret backup pass security");

    private static readonly HashSet<string> UnsureWords = Words("auth session sess sid sig signature hmac ticket verifier");

    /// <summary>The words that a name without capitals or separators can be made of, such as <c>clientsecret</c>.</summary>
    private static readonly HashSet<string> Parts = [.. Secrets, .. SecretKeys, .. SecretCodes, .. HarmlessTokens, .. CountedTokens, .. UnsureWords,
        .. Words("token tokens key keys code hash id db database my new old current confirm user app web oauth refresh bot cookie cookies response saml x type")];

    /// <summary>The part of a path after one of these is a secret even when it is short.</summary>
    private static readonly HashSet<string> SecretParents = Words("token reset verify verification confirm confirmation invite invitation activate activation magic unsubscribe password otp");

    /// <summary>The part of a path after one of these is a secret when it is long and random.</summary>
    private static readonly HashSet<string> PossibleParents = Words("tokens key keys apikey apikeys secret secrets hook hooks webhook webhooks session sessions invites invitations");

    /// <summary>What a constant adds to the name that it holds.</summary>
    private static readonly string[] NameEndings = ["Key", "Name", "String", "ID"];

    private static readonly string[] Endings = ["token", "password", "passwd", "secret"];

    private sealed record Name(NameKind Kind, NameKind InParameter, List<string> Words);

    private static readonly ConcurrentDictionary<string, Name> Known = new(StringComparer.Ordinal);

    /// <param name="name">The name.</param>
    /// <param name="isParameter">Whether it belongs to a URL, a form or a script, where <c>code</c>, <c>key</c> and <c>state</c> are used for sign-in.</param>
    public static NameKind Of(string name, bool isParameter = false) => isParameter ? Read(name).InParameter : Read(name).Kind;

    /// <summary>Whether a field describes the object that it is in, so its value is no secret even inside <c>credentials</c>.</summary>
    public static bool IsDescription(string name) => Read(name).Words is [.., var last] && Descriptions.Contains(last);

    /// <summary>Whether a field mostly describes the object that it is in, but can also hold its secret.</summary>
    public static bool IsPossibleDescription(string name) => Read(name).Words is [.., var last] && PossibleDescriptions.Contains(last);

    /// <summary>Whether a field holds the name of something that another field gives the value of.</summary>
    public static bool IsNameField(string name) =>
        Read(name).Words is [.., "name" or "key" or "field" or "header" or "param" or "parameter" or "id" or "type" or "kind" or "label" or "property" or "attribute"];

    public static bool IsValueField(string name) =>
        Read(name).Words is [.., "value" or "values" or "val" or "example" or "sample" or "default" or "content" or "text" or "data"];

    /// <summary>Whether a number with this name is a count, and no secret.</summary>
    private static bool IsCount(string name) =>
        WithoutHolder(Read(name).Words) is [.. var before, var last] && (Counts.Contains(last) || (last == "token" && before is [.., var kind] && (kind == "input" || CountedTokens.Contains(kind))));

    /// <summary>Whether a value is a number that is no secret under this name: a count, yes or no, or the number of a pin on a board.</summary>
    public static bool IsHarmlessNumber(string name, string value) =>
        (value is "0" or "1" or "Y" or "N" or "y" or "n" && Read(name).Words is [var first, _, ..] && Questions.Contains(first))
        || (value.All(char.IsAsciiDigit) && (IsCount(name) || (value.Length < 4 && Read(name).Words is [.., "pin"])));

    /// <summary>Whether a JSON number with this name is a secret, such as a PIN of 4 digits or more, or a card code of 3.</summary>
    public static bool IsSecretNumber(string name, string value) =>
        Of(name) == NameKind.Secret && !IsCount(name) && !Holders.Contains(Read(name).Words[^1])
        && value.All(char.IsAsciiDigit) && value.Length >= (Read(name).Words.Exists(w => w is "cvv" or "cvc") ? 3 : 4);

    /// <summary>Whether a value is only the name of a header or parameter that holds a secret: <c>"csrfHeader": "X-CSRF-Token"</c>.</summary>
    public static bool IsNameOfHolder(string name, string value) =>
        Read(name).Words is [.., "header" or "param" or "parameter"] && value.Length <= 60 && value.All(c => char.IsAsciiLetter(c) || c is '-' or '_') && Of(value) != NameKind.Ordinary;

    /// <summary>Whether a field identifies the object that it is in.</summary>
    public static bool IsId(string name) => Read(name).Words is ["id" or "uuid" or "guid" or "key"];

    /// <summary>Whether an object with this name is a session, so its id is a secret: <c>"userSession": {"id": "x"}</c>.</summary>
    public static bool IsSession(string name) => Read(name).Words is [.., "session" or "sessions" or "sess"];

    /// <summary>Whether the value is a scheme and a credential, as in <c>Authorization: Bearer x</c>.</summary>
    public static bool HasScheme(string name) => Read(name).Words is [.., "authorization"];

    /// <summary>Whether the value is a connection string, which holds more than a secret.</summary>
    public static bool IsConnection(string name) => Read(name).Words is [.., "connection", "string" or "strings"];

    /// <summary>Whether the secret can have several words.</summary>
    public static bool IsPhrase(string name) => Read(name).Words.Exists(Phrases.Contains);

    /// <summary>The words of a name in small letters. Never empty.</summary>
    public static List<string> WordsOf(string name) => Read(name).Words is { Count: > 0 } words ? words : [""];

    /// <summary>
    /// Whether a text only repeats or varies the name that it is given to, as constants do: <c>ApiKey = "X-Api-Key"</c>,
    /// <c>PasswordOption = "--password"</c>. A text such as "supersecret" or "adminpassword" can be the secret itself.
    /// </summary>
    public static bool IsNameFor(string name, string value)
    {
        if (value.Length > 100 || value.Any(c => !char.IsAsciiLetter(c) && c is not ('-' or '_' or '.' or ':' or '/' or ' ')))
            return false;
        var letters = string.Concat(value.Where(char.IsAsciiLetter));
        var nameLetters = string.Concat(name.Where(char.IsAsciiLetter));
        if (letters.Equals(nameLetters, StringComparison.OrdinalIgnoreCase))
            return true;
        // SessionStateKey = "ShopSessionState"
        var ending = NameEndings.FirstOrDefault(e => nameLetters.EndsWith(e, StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
        if (WordsOf(name).Count > (ending.Length > 0 ? 2 : 1) && letters.Contains(nameLetters[..^ending.Length], StringComparison.OrdinalIgnoreCase))
            return true;
        if (value.Contains(' ', StringComparison.Ordinal) && !char.IsUpper(value[0]))
            return false;
        var count = Word().Count(value);
        var words = WordsOf(value);
        return words.TrueForAll(IsKnown) && (count > 1 ? Of(value) != NameKind.Ordinary || Descriptions.Contains(words[^1]) : words.Count == 1 && (Secrets.Contains(words[0]) || words[0] is "token" or "tokens"));

        static bool IsKnown(string word) => Parts.Contains(word) || Descriptions.Contains(word) || PossibleDescriptions.Contains(word) || Holders.Contains(word);
    }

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
        if (PossibleDescriptions.Contains(words[^1]))
            return Classify(words[..^1], isParameter: false) == NameKind.Secret ? NameKind.Described : NameKind.Ordinary;
        if (WithoutHolder(words) is var held && held.Count < words.Count)
            return words is ["auth", "header" or "headers"] ? NameKind.Secret : Classify(held, isParameter: false);
        var last = words[^1];
        var before = words.Count > 1 ? words[^2] : "";

        if (words.Contains("cookie") || words.Contains("cookies"))
            return NameKind.Cookie;
        if (words.Exists(Secrets.Contains))
            return words is [.., "boarding", "pass" or "passes"] ? NameKind.Ordinary : NameKind.Secret;
        // As in privateKeyPem. An accessKeyId is not secret.
        for (var i = 1; i < words.Count - 1 && last != "id"; i++)
        {
            if (words[i] == "key" && SecretKeys.Contains(words[i - 1]))
                return NameKind.Secret;
        }
        switch (last)
        {
            case "token" or "tokens" when CountedTokens.Contains(before):
                return NameKind.Unsure;
            case "token" or "tokens":
                return HarmlessTokens.Contains(before) || words is [.., "public", "key", _] || words.Contains("ratelimit") ? NameKind.Ordinary : NameKind.Secret;
            case "key" or "keys" when words.Count > 1:
                return SecretKeys.Contains(before) ? NameKind.Secret : HarmlessKeys.Contains(before) ? NameKind.Ordinary : NameKind.Unsure;
            case "code" or "codes" when words is [.., "one", "time", _]:
                return NameKind.Secret;
            case "code" or "codes" when words.Count > 1:
                return SecretCodes.Contains(before) ? NameKind.Secret : NameKind.Ordinary;
            case "phrase" or "answer" when SecretPhrases.Contains(before):
                return NameKind.Secret;
            case "id" or "uuid" or "guid" when before is "session" or "sess":
                return NameKind.Secret;
            case "id" when before is "token" or "key":
                return NameKind.Ordinary;
            case "string" or "strings" when before == "connection":
            case "response" when before == "saml":
                return NameKind.Secret;
            case "access" or "refresh" when words.Count == 1:
                return NameKind.Described;
            case "code" or "key" or "state" when words.Count == 1:
                return isParameter ? NameKind.Unsure : NameKind.Unlikely;
        }
        if (words is ["code", "verifier"])
            return NameKind.Secret;
        return words.Contains("token") || UnsureWords.Contains(last) ? NameKind.Unsure : NameKind.Ordinary;
    }

    private static List<string> WithoutHolder(List<string> words)
    {
        var count = words.Count;
        while (count > 0 && Holders.Contains(words[count - 1]))
            count--;
        return count == words.Count ? words : words[..count];
    }

    private static List<string> Split(string name)
    {
        var words = new List<string>();
        foreach (var match in Word().EnumerateMatches(name))
        {
#pragma warning disable CA1308 // Compared with lower-case words, not used to normalize for security.
            var word = name.Substring(match.Index, match.Length).ToLowerInvariant();
#pragma warning restore CA1308
            if (Parts.Contains(word) || Descriptions.Contains(word) || PossibleDescriptions.Contains(word) || Holders.Contains(word) || Take(word, words) is not { } parts)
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
