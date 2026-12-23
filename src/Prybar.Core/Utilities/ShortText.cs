namespace Prybar.Core.Utilities;

/// <summary>Shortens a text that can hold credentials.</summary>
public static class ShortText
{
    /// <summary>
    /// The start of the text without white space around it. It ends between two words: a part of a key or password
    /// would no longer be recognized and hidden later.
    /// </summary>
    public static string Of(ReadOnlySpan<char> text, int maxLength)
    {
        var trimmed = text.Trim();
        if (trimmed.Length <= maxLength)
            return trimmed.ToString();
        // The character behind the cut decides whether the last word is complete.
        var end = maxLength;
        while (end > 0 && !IsBoundary(trimmed[end]))
            end--;
        return string.Concat(trimmed[..end].TrimEnd(), "...");
    }

    private static bool IsBoundary(char c) => char.IsWhiteSpace(c) || c is '"' or '\'' or '`' or '(' or ')' or '<' or '>' or '{' or '}' or '[' or ']' or ',' or ';';
}
