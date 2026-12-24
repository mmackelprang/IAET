using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Prybar.Specification.Facts;

/// <summary>Finds the SQL that a program gives to a database command.</summary>
internal static partial class SqlTexts
{
    internal static readonly HashSet<string> Words = new(StringComparer.OrdinalIgnoreCase) { "INSERT", "UPDATE", "DELETE", "MERGE", "TRUNCATE", "INTO", "DROP", "ALTER", "CREATE", "EXEC", "EXECUTE", "BULK", "SELECT", "FROM", "JOIN" };

    private const string NotRead = "the SQL text of a command is made at another place and was not read";

    public static void Extract(SourceTypes types, FactList facts)
    {
        foreach (var file in types.Files)
        {
            foreach (var node in file.Root.DescendantNodes(n => n is not AttributeListSyntax))
            {
                if (Find(types, node) is not var (text, isSure, isCommand) || text.ContainsDiagnostics)
                    continue;
                if (CodeText.Read(types, text) is { } sql)
                {
                    if (isSure || LooksLikeSql().IsMatch(sql))
                        facts.Add(file, FactKind.SqlText, types.MemberOf(node), sql, text.Span);
                }
                else if (isCommand)
                {
                    facts.NoteLine(file, NotRead, text.SpanStart);
                }
            }
        }
    }

    /// <summary>The expression that becomes a SQL text, whether it is one for certain, and whether to say so when it cannot be read.</summary>
    private static (ExpressionSyntax Text, bool IsSure, bool IsCommand)? Find(SourceTypes types, SyntaxNode node)
    {
        switch (node)
        {
            case ObjectCreationExpressionSyntax { ArgumentList.Arguments: [{ NameColon: null } first, ..] } creation when IsCommand(types.Resolve(creation.Type)):
                return Made(types.Resolve(creation.Type)!, creation, first.Expression);
            case ImplicitObjectCreationExpressionSyntax { ArgumentList.Arguments: [{ NameColon: null } first, ..] } creation when IsCommand(types.TypeOf(creation)):
                return Made(types.TypeOf(creation)!, creation, first.Expression);

            case AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "CommandText" } member } assignment:
                var type = types.TypeOf(member.Expression);
                return type is null ? (assignment.Right, false, true) : IsCommand(type) ? (assignment.Right, IsDatabase(type), IsDatabase(type)) : null;
            case AssignmentExpressionSyntax { Left: IdentifierNameSyntax { Identifier.ValueText: "CommandText" }, Parent: InitializerExpressionSyntax { Parent: BaseObjectCreationExpressionSyntax created } } assignment:
                return types.TypeOf(created) is { } made && IsCommand(made) ? (assignment.Right, IsDatabase(made), IsDatabase(made)) : null;

            case InvocationExpressionSyntax { ArgumentList.Arguments: [var first, ..] arguments } call when NameOf(call) is { Identifier.ValueText: "ExecuteQuery" or "ExecuteCommand" } name:
                var text = first.Expression is TypeOfExpressionSyntax && arguments.Count > 1 ? arguments[1] : first;
                if (text.NameColon is not null || types.CallOf(call).Target == CallTarget.Own)
                    return null;
                var context = SourceTypes.ReceiverOf(call.Expression) is var (receiver, _) ? types.TypeOf(receiver) : types.TypeAround(name) is { } around ? new KnownType(null, around) : null;
                return context is null ? (text.Expression, false, true) : IsContext(types, context) ? (text.Expression, true, true) : null;
            default:
                return null;
        }
    }

    private static SimpleNameSyntax? NameOf(InvocationExpressionSyntax call) => SourceTypes.ReceiverOf(call.Expression)?.Member ?? call.Expression as SimpleNameSyntax;

    private static bool IsContext(SourceTypes types, KnownType type) => type.Own is { } own ? types.DerivesFrom(own, "DataContext") : type.Name == "DataContext";

    /// <summary>An adapter that gets one value is made from a command, and one that gets more is made from a text.</summary>
    private static (ExpressionSyntax Text, bool IsSure, bool IsCommand) Made(KnownType type, BaseObjectCreationExpressionSyntax creation, ExpressionSyntax text) =>
        (text, IsDatabase(type), IsDatabase(type) && (type.Name.EndsWith("Command", StringComparison.Ordinal) || creation.ArgumentList!.Arguments.Count > 1));

    /// <summary>A command of the program itself can be anything, for example one of its command line.</summary>
    private static bool IsCommand(KnownType? type) => type is { Own: null } && (type.Name.EndsWith("Command", StringComparison.Ordinal) || type.Name.EndsWith("DataAdapter", StringComparison.Ordinal));

    /// <summary>Other libraries have commands too, such as System.CommandLine. For those the text must look like SQL.</summary>
    private static bool IsDatabase(KnownType type) => DatabaseCommand().IsMatch(type.Name);

    [GeneratedRegex("^(?:Sql|SqlCe|OleDb|Odbc|Oracle|MySql|Npgsql|SQLite|Sqlite|I?Db|Fb|DB2|Ase|Ifx|Hana)(?:Command|DataAdapter)$", RegexOptions.CultureInvariant)]
    private static partial Regex DatabaseCommand();

    [GeneratedRegex(@"^\s*(?:SELECT\s.*\sFROM\s|INSERT\s+(?:INTO\s)?|UPDATE\s.*\sSET\s|DELETE\s+(?:FROM\s)?|MERGE\s+INTO\s|EXEC(?:UTE)?\s|TRUNCATE\s+TABLE\s|CREATE\s+(?:TABLE|VIEW|INDEX|PROC)|ALTER\s+TABLE\s|DROP\s+TABLE\s)", RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking)]
    private static partial Regex LooksLikeSql();
}
