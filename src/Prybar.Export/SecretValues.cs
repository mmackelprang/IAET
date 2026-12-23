using System.Text.RegularExpressions;

namespace Prybar.Export;

/// <summary>What a value says about itself, without its name.</summary>
internal static partial class SecretValues
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture;

    private const int MaxLearned = 8192;

    public static bool IsSecret(NameKind kind, string value) => kind switch
    {
        NameKind.Secret => !IsNoValue(value),
        NameKind.Cookie => !IsNoValue(value) && (value.Contains('=', StringComparison.Ordinal) || LooksRandom(value)),
        NameKind.Unsure => LooksRandom(value) || Guid().IsMatch(value) || IsOneTimeCode(value),
        NameKind.Described => LooksRandom(value),
        NameKind.Unlikely => value.Length >= 16 && LooksRandom(value) && value.Any(char.IsUpper) && value.Any(char.IsLower),
        _ => false,
    };

    /// <summary>Nothing, a marker, or a word that says that there is a value.</summary>
    public static bool IsNoValue(string value) => string.IsNullOrWhiteSpace(value) || NoValue().IsMatch(value);

    /// <summary>
    /// Whether a value looks made by a program: a part of 8 characters or more has both letters and digits. Words, dates,
    /// versions and titles such as <c>release-2024.12.1</c> have them in separate parts. GUIDs, URLs, paths and file names
    /// are not secrets either.
    /// </summary>
    public static bool LooksRandom(string value)
    {
        if (value.Length < 8 || value[0] == '/' || value.Contains("://", StringComparison.Ordinal) || Guid().IsMatch(value) || FileName().IsMatch(value) || IsNoValue(value))
            return false;
        int length = 0, letters = 0, digits = 0;
        var random = false;
        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c) || c is '"' or '<' or '>')
                return false;
            if (!char.IsAsciiLetterOrDigit(c))
            {
                length = letters = digits = 0;
                continue;
            }
            length++;
            if (char.IsAsciiDigit(c))
                digits++;
            else
                letters++;
            random |= length >= 8 && letters > 0 && digits > 0;
        }
        return random;
    }

    /// <summary>Whether a hidden value may be removed from all other places of the session.</summary>
    public static bool CanBeLearned(string value) => value.Length is >= 12 and <= MaxLearned && LooksRandom(value);

    /// <summary>
    /// 32 characters or more that change between letters and digits many times. Hex text with the length of a common hash
    /// is an id of content.
    /// </summary>
    public static bool IsLongRandom(string value)
    {
        if (value.Length < 32 || !LooksRandom(value) || !TokenCharacters().IsMatch(value) || (Hex().IsMatch(value) && value.Length is 32 or 40 or 56 or 64 or 96 or 128))
            return false;
        var changes = 0;
        for (var i = 1; i < value.Length; i++)
        {
            if (char.IsAsciiLetterOrDigit(value[i]) && char.IsAsciiLetterOrDigit(value[i - 1]) && char.IsAsciiDigit(value[i]) != char.IsAsciiDigit(value[i - 1]))
                changes++;
        }
        return changes >= 5;
    }

    /// <summary>A part of a path after a word such as "reset" or "verify".</summary>
    public static bool IsPathCode(string value) =>
        Code().IsMatch(value) || Guid().IsMatch(value) || LooksRandom(value) || Groups().IsMatch(value)
        // XyzAbcQwErTyUi changes case more often than words do, as in emailAddress.
        || (value.Length >= 8 && value.All(char.IsAsciiLetter) && value.Count(char.IsAsciiLetterUpper) >= 3 && value.Any(char.IsAsciiLetterLower)
            && value.Zip(value.Skip(1)).Count(p => char.IsAsciiLetterUpper(p.First) != char.IsAsciiLetterUpper(p.Second)) * 3 >= value.Length);

    /// <summary>In text, a word that is not an ordinary one: it has a digit, or a capital after a small letter.</summary>
    public static bool IsUnusualWord(string word)
    {
        for (var i = 0; i < word.Length; i++)
        {
            if (char.IsDigit(word[i]) || (i > 0 && char.IsUpper(word[i]) && char.IsLower(word[i - 1])))
                return true;
        }
        return false;
    }

    private static bool IsOneTimeCode(string value) => value.Length is >= 6 and <= 8 && value.All(char.IsAsciiDigit);

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Guid();

    [GeneratedRegex("^[0-9a-f]+$", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Hex();

    [GeneratedRegex(@"^[A-Za-z0-9_\-.~+=:]+$", Options)]
    private static partial Regex TokenCharacters();

    [GeneratedRegex("^(?:[0-9]{4,8}|[A-Z0-9]{6,}|(?=[^0-9]*[0-9])(?=[^A-Za-z]*[A-Za-z])[A-Za-z0-9]{6,})$", Options)]
    private static partial Regex Code();

    /// <summary>Codes that people type, such as <c>WDJB-MJHT</c>. In small letters, one group needs both letters and digits.</summary>
    [GeneratedRegex("^(?![0-9]{4}-[0-9]{2}-[0-9]{2}$)(?:[A-Z0-9]{2,8}(?:-[A-Z0-9]{2,8})+|(?=(?:[a-z0-9]*-)*(?:[a-z]+[0-9]|[0-9]+[a-z]))[a-z0-9]{3,8}(?:-[a-z0-9]{3,8})+)$", Options)]
    private static partial Regex Groups();

    [GeneratedRegex(@"\.(?:js|mjs|css|map|json|xml|html?|php|aspx?|jpe?g|png|gif|svg|webp|avif|ico|pdf|txt|md|csv|zip|gz|mp[34]|m4[as]|ts|m3u8|mpd|webm|woff2?|ttf|exe|dll|so|apk)$", Options | RegexOptions.IgnoreCase)]
    private static partial Regex FileName();

    [GeneratedRegex(@"^(?:\[REDACTED[^\]]*\]|<REDACTED[^>]*>|(?:REDACTED_SECRET)+|null|nil|none|undefined|true|false|yes|no|required|optional|string|number|integer|boolean|object|\*+|\$\{[^{}]*\}|\{\{?[A-Za-z_. ]*\}?\})$", Options | RegexOptions.IgnoreCase)]
    private static partial Regex NoValue();
}
