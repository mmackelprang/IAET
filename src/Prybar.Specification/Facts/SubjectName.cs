using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Prybar.Specification.Facts;

/// <summary>What an agent wrote as the subject of a fact, such as <c>Shop.Orders.Load&lt;T&gt;(int, string)</c>. It is not parsed as code, because it can be anything.</summary>
/// <param name="Names">The names that it can mean, the likeliest first.</param>
/// <param name="Arity">The number of type parameters; null when it does not say.</param>
/// <param name="Parameters">The types of the parameters; null when it does not say.</param>
internal sealed partial record SubjectName(IReadOnlyList<string> Names, int? Arity, string? Parameters)
{
    /// <summary>The words before the type of a parameter that make another method.</summary>
    public static IReadOnlyList<string> Passing { get; } = ["ref", "out", "in"];

    private const int MaxLength = 1000;

    public static SubjectName Read(string subject)
    {
        var name = subject.Trim();
        if (name.Length > MaxLength)
            return new([name], null, null);
        string? parameters = null;
        if (name.IndexOf('(', StringComparison.Ordinal) is > 0 and var open)
        {
            var end = name.LastIndexOf(')');
            parameters = string.Join(',', Split(name[(open + 1)..(end > open ? end : name.Length)], ',').Select(TypeOf).Where(t => t.Length > 0));
            name = name[..open].TrimEnd();
        }
        int? arity = null;
        if (name.EndsWith('>') && !name.Contains("operator", StringComparison.Ordinal) && name.LastIndexOf('.') is var dot && name.IndexOf('<', dot + 1) is > 0 and var generic)
            arity = Split(name[(generic + 1)..^1], ',').Count;
        else if (MetadataArity().Match(name) is { Success: true } number)
            arity = int.Parse(number.Groups[1].Value, CultureInfo.InvariantCulture);
        name = name.Replace("global::", "", StringComparison.Ordinal);
        for (var shorter = TypeParameters().Replace(name, ""); shorter != name; shorter = TypeParameters().Replace(name, ""))
            name = shorter;
        name = NestedType().Replace(name, ".");
        if (Constructor().Match(name) is { Success: true } constructor)
            name = $"{constructor.Groups[1].Value}.{constructor.Groups[2].Value}";

        // The methods that a property or event consists of in the metadata.
        var last = name.LastIndexOf('.') + 1;
        List<string> names = [name];
        if (name[last..] is "get_Item" or "set_Item")
            names.Add(name[..last] + "this[]");
        if (Accessor().Match(name[last..]) is { Success: true } accessor)
            names.Add(name[..last] + name[(last + accessor.Length)..]);
        else if (last > 1 && name[last..] is "get" or "set" or "init" or "add" or "remove")
            names.Add(name[..(last - 1)]);
        return new(names, arity, names.Count > 1 ? null : parameters);
    }

    /// <summary>The type in <c>ref int count</c>, with <c>ref</c>.</summary>
    private static string TypeOf(string parameter)
    {
        var words = Split(parameter.Trim(), ' ').Where(w => w.Length > 0 && w is not ("this" or "params" or "scoped")).ToList();
        var passing = words.TakeWhile(w => Passing.Contains(w)).ToList();
        return string.Concat(passing.Select(p => p + " ")) + words.Skip(passing.Count).FirstOrDefault();
    }

    /// <summary>Splits only outside of brackets. Inside of them, spaces are left out.</summary>
    private static List<string> Split(string text, char separator)
    {
        var parts = new List<string>();
        var part = new StringBuilder();
        var depth = 0;
        foreach (var c in text)
        {
            depth += c is '<' or '[' or '(' ? 1 : c is '>' or ']' or ')' ? -1 : 0;
            if (c == separator && depth == 0)
            {
                parts.Add(part.ToString());
                part.Clear();
            }
            else if (c != ' ' || depth == 0)
            {
                part.Append(c);
            }
        }
        parts.Add(part.ToString());
        return parts;
    }

    [GeneratedRegex(@"(?<=\w)(<[^<>]*>|`[0-9]+)", RegexOptions.CultureInvariant)]
    private static partial Regex TypeParameters();

    [GeneratedRegex("`([0-9]{1,3})$", RegexOptions.CultureInvariant)]
    private static partial Regex MetadataArity();

    [GeneratedRegex(@"(?<=\w)[+/](?=\w)", RegexOptions.CultureInvariant)]
    private static partial Regex NestedType();

    [GeneratedRegex(@"^((?:.*\.)?(\w+))\.\.c?ctor$", RegexOptions.CultureInvariant)]
    private static partial Regex Constructor();

    [GeneratedRegex("^(get|set|init|add|remove)_(?=.)", RegexOptions.CultureInvariant)]
    private static partial Regex Accessor();
}
