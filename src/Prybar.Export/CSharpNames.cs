using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Prybar.Export;

/// <summary>Turns captured names into C# identifiers.</summary>
internal static partial class CSharpNames
{
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "await", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const",
        "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern",
        "false", "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface",
        "internal", "is", "lock", "long", "namespace", "new", "null", "object", "operator", "out", "override",
        "params", "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof",
        "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
    };

    /// <summary>Captured paths can be longer than the names compilers and YAML keys allow.</summary>
    private const int MaxLength = 120;

    /// <summary>Joins the letter and digit runs of <paramref name="value"/>, each starting with a capital.</summary>
    public static string ToPascalCase(string value)
    {
        var sb = new StringBuilder();
        var capitalizeNext = true;
        // A hidden secret in a path is a parameter like any other id
        foreach (var ch in value.Replace(TrafficRedactor.UrlMark, "id", StringComparison.Ordinal))
        {
            if (!char.IsLetterOrDigit(ch))
            {
                capitalizeNext = true;
                continue;
            }

            sb.Append(capitalizeNext ? char.ToUpperInvariant(ch) : ch);
            capitalizeNext = false;
        }

        return sb.ToString();
    }

    /// <summary>Converts a captured parameter name to a camelCase identifier.</summary>
    public static string ToCamelCase(string value)
    {
        var pascal = ToPascalCase(value);
        return pascal.Length == 0 ? "value" : Escape(char.ToLowerInvariant(pascal[0]) + pascal[1..]);
    }

    /// <summary>Makes letters and digits a valid identifier: no leading digit, no bare keyword.</summary>
    public static string Escape(string name)
    {
        if (char.IsDigit(name[0]))
            return "_" + name;
        return Keywords.Contains(name) ? "@" + name : name;
    }

    /// <summary>Makes captured text safe for a <c>//</c> comment, which ends at any of these line breaks.</summary>
    public static string ToComment(string text) => LineBreakPattern().Replace(text, " ");

    [GeneratedRegex(@"[\r\n\u0085\u2028\u2029]+")]
    private static partial Regex LineBreakPattern();

    /// <summary>
    /// Returns <paramref name="name"/>, shortened if it is very long, with a number added when it is taken.
    /// </summary>
    public static string Reserve(HashSet<string> used, string name, IReadOnlyList<string>? alsoTaken = null)
    {
        if (name.Length > MaxLength)
            name = name[..MaxLength];

        var candidate = name;
        for (var suffix = 2; alsoTaken?.Contains(candidate) == true || !used.Add(candidate); suffix++)
            candidate = string.Create(CultureInfo.InvariantCulture, $"{name}{suffix}");
        return candidate;
    }
}
