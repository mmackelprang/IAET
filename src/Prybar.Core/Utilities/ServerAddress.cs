using System.Buffers;

namespace Prybar.Core.Utilities;

/// <summary>Finds the user and password in a URL or connection string such as <c>postgres://ann:p#ss@db.test/shop</c>.</summary>
public static class ServerAddress
{
    private static readonly SearchValues<char> HostCharacters = SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789.-_[]:,");

    /// <summary>
    /// The position of the "@" after the user and password, or -1 when there are none. Passwords in connection strings are
    /// often not encoded, so they can have a "/", "?" or "#". A server has only digits after its ":", which tells
    /// <c>u:p/x@db</c> from <c>db:80/x@y</c>.
    /// </summary>
    /// <param name="text">The URL.</param>
    /// <param name="start">The position after <c>://</c>.</param>
    public static int FindUserEnd(string text, int start)
    {
        ArgumentNullException.ThrowIfNull(text);
        var rest = text.AsSpan(start);
        var end = rest.IndexOfAny('/', '?', '#');
        if (end < 0)
            end = rest.Length;
        if (rest[..end].LastIndexOf('@') is var last and >= 0)
            return start + last;

        var colon = rest[..end].IndexOf(':');
        if (colon < 0 || rest[0] is '[' or '{' || rest[(colon + 1)..end].IndexOfAnyExceptInRange('0', '9') < 0 && end > colon + 1)
            return -1;
        for (var at = end; at < rest.Length; at++)
        {
            if (rest[at] is '@' && IsServer(rest[(at + 1)..]))
                return start + at;
            if (char.IsWhiteSpace(rest[at]))
                break;
        }
        return -1;
    }

    private static bool IsServer(ReadOnlySpan<char> text)
    {
        text = text[..Math.Min(260, text.Length)];
        var length = text.IndexOfAnyExcept(HostCharacters);
        return length < 0 ? text.Length is > 0 and < 260 : length > 0 && text[length] is '/' or '?' or '#' or ';';
    }
}
