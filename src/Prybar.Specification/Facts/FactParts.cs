using System.Text;
using System.Text.RegularExpressions;

namespace Prybar.Specification.Facts;

/// <summary>
/// The parts of the value of a table or procedure, with "; " between them. The name of a column can hold the same: there a
/// backslash is before it, and one more before each backslash that it could be mistaken for.
/// </summary>
internal static partial class FactParts
{
    private const string Separator = "; ";

    public static string Join(IEnumerable<string> parts) => string.Join(Separator, parts.Select(Escaped));

    private static string Escaped(string part) => AtEnd().Replace(InPart().Replace(part, @"$1$1\; "), "$0$0");

    public static IReadOnlyList<string> Split(string value)
    {
        var parts = new List<string>();
        var part = new StringBuilder();
        var from = 0;
        for (int at; (at = value.IndexOf(Separator, from, StringComparison.Ordinal)) >= 0; from = at + Separator.Length)
        {
            var isInPart = Append(at) % 2 == 1;
            if (isInPart)
            {
                part.Append(Separator);
                continue;
            }
            parts.Add(part.ToString());
            part.Clear();
        }
        Append(value.Length);
        parts.Add(part.ToString());
        return parts;

        // Adds the text up to a separator or the end, and gives the number of backslashes before that.
        int Append(int end)
        {
            var text = value.AsSpan(from, end - from);
            var backslashes = text.Length - text.TrimEnd('\\').Length;
            part.Append(text[..^(backslashes - backslashes / 2)]);
            return backslashes;
        }
    }

    [GeneratedRegex(@"(?<!\\)(\\*); ", RegexOptions.CultureInvariant)]
    private static partial Regex InPart();

    [GeneratedRegex(@"(?<!\\)\\+\z", RegexOptions.CultureInvariant)]
    private static partial Regex AtEnd();
}
