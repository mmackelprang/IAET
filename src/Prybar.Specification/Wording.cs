using System.Globalization;
using System.Text.RegularExpressions;

namespace Prybar.Specification;

/// <summary>Whether a text says something. The language does not matter.</summary>
internal static partial class Wording
{
    /// <summary>A word of this length is mostly a compound, which other languages write as several words: "Fehlermeldungstext".</summary>
    private const int LongWord = 12;

    /// <summary>Whether there is a word: two letters, or one character of a script such as Chinese.</summary>
    public static bool HasWord(string text) => Words().Matches(text).Any(m => IsWord(m.Value));

    /// <summary>Whether it can be a sentence: two words, or one long word.</summary>
    public static bool IsSentence(string text) => HasTwoWords(text) || Words().Matches(text).Any(m => m.Value.Count(char.IsLetter) >= LongWord);

    /// <summary>Whether there are two different words, one of which can be a number, or a text in a script that has no spaces between words.</summary>
    public static bool HasTwoWords(string text)
    {
        var words = Words().Matches(text).Select(m => m.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return words.Any(IsWord) && words.Count(w => IsWord(w) || char.IsDigit(w[0])) > 1 || WithoutSpaces().IsMatch(text);
    }

    private static bool IsWord(string run) => run.Count(char.IsLetter) > 1 || run.Any(c => char.GetUnicodeCategory(c) == UnicodeCategory.OtherLetter);

    [GeneratedRegex(@"[\p{L}\p{M}\p{Nd}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    // Thai, Lao, Myanmar, Khmer, Japanese and Chinese. Korean has spaces.
    [GeneratedRegex(@"[\u0E00-\u0EFF\u1000-\u109F\u1780-\u17FF\u3040-\u30FF\u3400-\u4DBF\u4E00-\u9FFF]{2}", RegexOptions.CultureInvariant)]
    private static partial Regex WithoutSpaces();
}
