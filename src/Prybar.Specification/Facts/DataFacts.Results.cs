using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Prybar.Specification.Facts;

/// <summary>What a mapped procedure gives back, as far as the code describes it.</summary>
internal static partial class DataFacts
{
    internal const string NumberLimit = "The number is what the procedure gives back at its end. When it gives back rows too, the code does not describe them.";
    internal const string ResultsLimit = "The code lists which results there can be, but not which of them come and in which order.";

    internal const string OneResultLimit = "The code names only this result, but not whether it always comes, or how often.";

    private const string GivesBack = "gives back ";
    private const string HiddenReason = "a value in its lines is hidden";

    /// <summary>The first part that says what a procedure gives back; the parts after it are columns or further results.</summary>
    private static int ResultsStart(IReadOnlyList<string> parts) => parts.TakeWhile(p => !p.StartsWith(GivesBack, StringComparison.Ordinal)).Count();

    /// <summary>Separates the parameters of a procedure from what it gives back.</summary>
    internal static (IReadOnlyList<string> Parameters, IReadOnlyList<string> Results) SplitResults(IReadOnlyList<string> parts)
    {
        var start = ResultsStart(parts);
        return ([.. parts.Take(start)], [.. parts.Skip(start)]);
    }

    /// <summary>Whether a part of what a procedure gives back is a column, and not the words before columns.</summary>
    internal static bool IsColumn(string part) => !part.StartsWith(GivesBack, StringComparison.Ordinal) && !ResultNumber().IsMatch(part);

    [GeneratedRegex("^result [0-9]+ of [0-9]+: ", RegexOptions.CultureInvariant)]
    private static partial Regex ResultNumber();

    /// <summary>What stands in the place of the name of a column that has none, with the name of its member in the code.</summary>
    private static string NoName(string member) => $"without a name ({member} in the code)";

    /// <summary>The name in the code and the type of a column without a name; null for another part.</summary>
    internal static (string Member, string Type)? Unnamed(string part) => WithoutName().Match(part) is { Success: true } match ? (match.Groups[1].Value, match.Groups[2].Value) : null;

    [GeneratedRegex(@"^without a name \(([^ ()]+) in the code\) (.+)\z", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex WithoutName();

    private sealed partial class Run
    {
        /// <param name="Text">What comes back, such as "a number (C# int)".</param>
        /// <param name="Columns">Of rows, their columns.</param>
        private sealed record Result(string Text, IReadOnlyList<string> Columns);

        /// <summary>The parts of the value of a procedure that say what it gives back, and what they do not say.</summary>
        private (IReadOnlyList<string> Parts, string? Limitation) ResultsOf(CSharpFile file, MethodDeclarationSyntax method, bool isFunction)
        {
            if (types.IsLibraryType(method.ReturnType, "IMultipleResults", Linq))
            {
                var kinds = method.AttributeLists.Where(l => l.Target is null).SelectMany(l => l.Attributes).Where(a => types.IsLibraryAttribute(a.Name, "ResultType", Mapping)).ToList();
                if (kinds.Count > 0)
                {
                    var results = kinds.Select(k => file.IsChanged(k.Span) ? new Result($"something that was not read, because {HiddenReason}", [])
                        : k.ArgumentList?.Arguments.FirstOrDefault()?.Expression is TypeOfExpressionSyntax of ? RowsOrValue(of.Type, null) : NotDescribed(null)).ToList();
                    if (results is [var only])
                        return ([GivesBack + only.Text, .. only.Columns], OneResultLimit);
                    return ([$"{GivesBack}one or more of {results.Count} results", .. results.Index().SelectMany(r => (string[])[$"result {r.Index + 1} of {results.Count}: {r.Item.Text}", .. r.Item.Columns])], ResultsLimit);
                }
            }
            var result = ReturnedBy(file, method);
            return ([GivesBack + result.Text, .. result.Columns], !isFunction && IsNumber(method.ReturnType) ? NumberLimit : null);
        }

        private Result ReturnedBy(CSharpFile file, MethodDeclarationSyntax method)
        {
            var type = method.ReturnType;
            if (type is PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.VoidKeyword })
                return new Result("nothing that the code describes", []);
            if ((types.IsLibraryType(type, "ISingleResult", Linq) || types.IsLibraryType(type, "IQueryable", "System.Linq")) && SourceTypes.LastPart(type) is GenericNameSyntax { Arity: 1 } rows)
                return RowsOf(rows.TypeArgumentList.Arguments[0]);
            var stated = method.AttributeLists.Where(l => l.Target?.Identifier.IsKind(SyntaxKind.ReturnKeyword) == true).SelectMany(l => l.Attributes).FirstOrDefault(a => types.IsLibraryAttribute(a.Name, "Parameter", Mapping));
            // A type that is not a plain text is not read, and the C# type says enough.
            var dbType = stated is null || file.IsChanged(stated.Span) || Argument(stated, "DbType") is not { } argument ? null : CodeText.Literal(argument);
            return ValueOf(type, dbType) ?? NotDescribed(type);
        }

        private Result RowsOrValue(TypeSyntax type, string? dbType) => ValueOf(type, dbType) ?? RowsOf(type);

        private static Result NotDescribed(TypeSyntax? type) => new($"something that the code does not describe{(type is null ? "" : $" (C# {type})")}", []);

        /// <summary>Null for a type that is no single value.</summary>
        private Result? ValueOf(TypeSyntax type, string? dbType)
        {
            var name = string.IsNullOrEmpty(dbType) ? $"(C# {type})" : $"({dbType})";
            if (IsNumber(type))
                return new Result($"a number {name}", []);
            var bare = type is NullableTypeSyntax nullable ? nullable.ElementType : type;
            return bare is PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.StringKeyword or (int)SyntaxKind.BoolKeyword or (int)SyntaxKind.CharKeyword }
                || types.IsLibraryType(bare, "DateTime", "System") || types.IsLibraryType(bare, "DateTimeOffset", "System") || types.IsLibraryType(bare, "TimeSpan", "System") || types.IsLibraryType(bare, "Guid", "System")
                ? new Result($"a value {name}", []) : null;
        }

        private static bool IsNumber(TypeSyntax type) => (type is NullableTypeSyntax nullable ? nullable.ElementType : type) is PredefinedTypeSyntax predefined
            && predefined.Keyword.Kind() is SyntaxKind.IntKeyword or SyntaxKind.LongKeyword or SyntaxKind.ShortKeyword or SyntaxKind.ByteKeyword or SyntaxKind.SByteKeyword or SyntaxKind.UIntKeyword
                or SyntaxKind.ULongKeyword or SyntaxKind.UShortKeyword or SyntaxKind.DecimalKeyword or SyntaxKind.DoubleKeyword or SyntaxKind.FloatKeyword;

        /// <summary>
        /// The columns of the class of the rows. What is wrong with them does not lose what is known about the procedure, so the
        /// value says it.
        /// </summary>
        private Result RowsOf(TypeSyntax type)
        {
            if (types.Resolve(type)?.Own is not { } row)
                return new Result("rows, and the code does not describe their columns", []);
            try
            {
                CheckIsWhole(row);
                var places = new List<Place>();
                var columns = new List<string>();
                foreach (var member in MembersOf(row))
                {
                    if (member.Attributes.ContainsDiagnostics())
                        throw new InvalidDataException("a part of it cannot be parsed");
                    if (ColumnOf(member, places, isResult: true) is var (_, column))
                        columns.Add(column);
                }
                // The name of the class is not in the value. In a line of its declaration, it is not sure that this is the right one.
                if (row.Parts.Exists(p => p.File.IsChanged(p.Node.Identifier.Span)) || places.Exists(p => p.File.IsChanged(p.Span)) || columns.Exists(FactList.HasMark))
                    throw new InvalidDataException(HiddenReason);
                return columns.Count == 0 ? new Result("rows, and the code does not describe their columns", []) : new Result("rows with these columns", columns);
            }
            catch (InvalidDataException ex)
            {
                return new Result($"rows, and their columns were not read: {ex.Message}", []);
            }
        }
    }
}
