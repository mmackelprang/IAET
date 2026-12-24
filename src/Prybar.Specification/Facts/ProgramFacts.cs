using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Prybar.Specification.Facts;

/// <summary>Reads what a program tells its user, how it fails, which arguments it takes and in which order it works.</summary>
internal static class ProgramFacts
{
    internal const string RethrowLimit = "The exception is thrown again.";
    internal const string FilterLimit = "Only when the condition of the catch is true.";

    /// <summary>The subject of all errors in code that a tool made. Such a tool writes the same error into many classes.</summary>
    internal const string GeneratedCode = "generated code";
    internal const string GeneratedLimit = "A tool made this code, so it says little about what the program is for.";

    internal const string MessageNote = "some messages were not read, because they are made at another place or while the program runs";
    internal const string ExitNote = "some exit codes were not read, because they are only known when the program runs";

    internal const string ReplacedNote = "Environment.ExitCode is set, but the program can end with the number that its entry point returns, so it is not used as the exit code";

    /// <param name="files">The source.</param>
    /// <param name="entryType">The type with the entry point, with or without its namespace; null when it is not known.</param>
    /// <param name="entryAssembly">The assembly of the program: no other one has its entry point. Null when it is not known.</param>
    public static FoundFacts Extract(IReadOnlyList<CSharpFile> files, string? entryType, string? entryAssembly = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        return SourceDepth.WithLargeStack(() => Read(files, entryType, entryAssembly));
    }

    private static FoundFacts Read(IReadOnlyList<CSharpFile> files, string? entryType, string? entryAssembly)
    {
        var facts = new FactList();
        var types = new SourceTypes(files);
        facts.NoteDamage(files);
        var entries = EntryPointFacts.Find(types, entryType, entryAssembly);
        var isReplaced = entries.Count == 0 || entries.Exists(e => e.CanReturnNumber);
        foreach (var file in files)
        {
            foreach (var node in file.Root.DescendantNodes(n => n is not AttributeListSyntax && !IsGenerated(n)))
            {
                switch (node)
                {
                    case InvocationExpressionSyntax call:
                        AddMessage(types, facts, file, call);
                        AddExit(types, facts, file, call);
                        break;
                    case AssignmentExpressionSyntax assignment:
                        AddExitCode(types, facts, file, assignment, isReplaced);
                        break;
                    case ThrowStatementSyntax { Expression: { } thrown }:
                        AddThrow(types, facts, file, node, thrown);
                        break;
                    case ThrowExpressionSyntax { Expression: var thrown }:
                        AddThrow(types, facts, file, node, thrown);
                        break;
                    case CatchClauseSyntax caught:
                        AddCatch(types, facts, file, caught);
                        break;
                }
            }
        }
        EntryPointFacts.Extract(types, facts, entries);
        return facts.ToFacts();
    }

    /// <summary>ILSpy writes the types that the compiler adds, whose names C# does not allow, in this way.</summary>
    private static bool IsGenerated(SyntaxNode node) => node is BaseTypeDeclarationSyntax type && type.Identifier.ValueText.StartsWith("_003C", StringComparison.Ordinal);

    private static void AddMessage(SourceTypes types, FactList facts, CSharpFile file, InvocationExpressionSyntax call)
    {
        if (call.Expression is not MemberAccessExpressionSyntax member || call.ArgumentList.Arguments is not { Count: > 0 } arguments)
            return;
        string? text;
        bool? endsLine = null;
        var name = member.Name.Identifier.ValueText;
        if (name is "Write" or "WriteLine" or "WriteAsync" or "WriteLineAsync")
        {
            var console = member.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Error" or "Out" } stream ? stream.Expression : member.Expression;
            if (!types.IsLibraryType(console, "Console", "System"))
                return;
            text = CodeText.Formatted(types, arguments);
            endsLine = name is "WriteLine" or "WriteLineAsync";
        }
        else if (name == "Show" && types.IsLibraryType(member.Expression, "MessageBox", "System.Windows.Forms", "System.Windows"))
        {
            // The first argument can be the window that the message belongs to.
            var first = arguments[0].Expression is ThisExpressionSyntax && arguments.Count > 1 ? arguments[1] : arguments[0];
            text = first.NameColon is null ? CodeText.Read(types, first.Expression) : null;
        }
        else
        {
            return;
        }

        if (text is not null)
            facts.AddMessage(file, types.MemberOf(call), text, call.Span, endsLine);
        else if (arguments.Count > 1 || !HasNoText(arguments[0].Expression))
            facts.NoteLine(file, MessageNote, call.SpanStart);
    }

    /// <summary>Whether it certainly gives nothing to read, such as a number or an empty line.</summary>
    private static bool HasNoText(ExpressionSyntax expression) =>
        CodeText.Bare(expression) is LiteralExpressionSyntax or MemberAccessExpressionSyntax { Name.Identifier.ValueText: "NewLine" };

    private static void AddExit(SourceTypes types, FactList facts, CSharpFile file, InvocationExpressionSyntax call)
    {
        if (IsExit(types, call) && call.ArgumentList.Arguments is [var argument])
            AddExitCode(types, facts, file, call, argument.Expression, hasZero: true);
    }

    private static void AddExitCode(SourceTypes types, FactList facts, CSharpFile file, AssignmentExpressionSyntax assignment, bool isReplaced)
    {
        if (assignment.Left is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ExitCode" } member || !types.IsLibraryType(member.Expression, "Environment", "System"))
            return;
        var isPlain = assignment.IsKind(SyntaxKind.SimpleAssignmentExpression);
        if (isReplaced && !(isPlain && NumberOf(types, assignment.Right) == 0))
            facts.NoteLine(file, ReplacedNote, assignment.SpanStart);
        else if (isPlain)
            AddExitCode(types, facts, file, assignment, assignment.Right, hasZero: false);
        else
            facts.NoteLine(file, ExitNote, assignment.SpanStart);
    }

    /// <summary>Adds the number with which the program ends, or a note when it is not a plain one.</summary>
    internal static void AddExitCode(SourceTypes types, FactList facts, CSharpFile file, SyntaxNode node, ExpressionSyntax code, bool hasZero)
    {
        if (node.ContainsDiagnostics)
            return;
        if (NumberOf(types, code) is not { } number)
            facts.NoteLine(file, ExitNote, node.SpanStart);
        else if (number != 0 || hasZero)
            facts.Add(file, FactKind.Failure, types.MemberOf(node), string.Create(CultureInfo.InvariantCulture, $"exit code {number}"), node.Span);
    }

    private static int? NumberOf(SourceTypes types, ExpressionSyntax code)
    {
        var isNegative = false;
        for (var depth = 0; depth < 20; depth++)
        {
            switch (CodeText.Bare(code))
            {
                case LiteralExpressionSyntax { Token.Value: int number }:
                    return isNegative ? -number : number;
                case PrefixUnaryExpressionSyntax minus when minus.IsKind(SyntaxKind.UnaryMinusExpression):
                    isNegative = !isNegative;
                    code = minus.Operand;
                    break;
                case var other when types.ConstantOf(other) is { } constant:
                    code = constant;
                    break;
                default:
                    return null;
            }
        }
        return null;
    }

    internal static bool IsExit(SourceTypes types, InvocationExpressionSyntax call) =>
        call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Exit" } member && types.IsLibraryType(member.Expression, "Environment", "System");

    /// <summary>
    /// Whether a tool certainly wrote this code: the member says so, or it is the check that LINQ to SQL writes into the
    /// columns of a foreign key. A class that says so can have members of a person too, because a decompiler makes one class of
    /// its parts, and the compiler also marks lambdas that a person wrote.
    /// </summary>
    private static bool IsOfTool(SourceTypes types, SyntaxNode node, ObjectCreationExpressionSyntax? thrown)
    {
        var member = node.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault();
        if (member is null or BaseTypeDeclarationSyntax)
            return false;
        bool Has(string name, string space) => member.AttributeLists.Where(l => l.Target is null).SelectMany(l => l.Attributes).Any(a => types.IsLibraryAttribute(a.Name, name, space));
        return Has("GeneratedCode", "System.CodeDom.Compiler")
            || (thrown is { ArgumentList: null or { Arguments.Count: 0 } } && types.IsLibraryType(thrown.Type, "ForeignKeyReferenceAlreadyHasValueException", DataFacts.Linq)
                && node.Ancestors().OfType<IfStatementSyntax>().FirstOrDefault()?.Condition is { } condition && IsLoadedCheck(condition)
                && Has("Column", DataFacts.Mapping));
    }

    /// <summary>Whether a condition only asks if rows of other tables are loaded. For a column of several foreign keys, it asks for each.</summary>
    private static bool IsLoadedCheck(ExpressionSyntax condition)
    {
        // Not with a call for each part: a condition can have very many.
        var parts = new Stack<ExpressionSyntax>([condition]);
        while (parts.TryPop(out var part))
        {
            switch (CodeText.Bare(part))
            {
                case BinaryExpressionSyntax either when either.IsKind(SyntaxKind.LogicalOrExpression):
                    parts.Push(either.Left);
                    parts.Push(either.Right);
                    break;
                case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "HasLoadedOrAssignedValue" }:
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    private static void AddThrow(SourceTypes types, FactList facts, CSharpFile file, SyntaxNode node, ExpressionSyntax thrown)
    {
        if (CodeText.Bare(thrown) is not ObjectCreationExpressionSyntax creation || creation.ContainsDiagnostics || SourceTypes.LastPart(creation.Type) is not { } name)
            return;
        var message = ExceptionTexts.MessageOf(types, creation);
        var text = CodeText.Read(types, message);
        if ((message is not null && text is null && !HasNoText(message)) || ExceptionTexts.HasOtherText(types, creation, message))
            facts.NoteLine(file, MessageNote, node.SpanStart);
        if (IsOfTool(types, node, creation))
            facts.Add(file, FactKind.Failure, GeneratedCode, $"throws {name}", node.Span, GeneratedLimit);
        else
            facts.Add(file, FactKind.Failure, types.MemberOf(node), $"throws {name}{(text is null ? "" : $": {text}")}", node.Span);
    }

    private static void AddCatch(SourceTypes types, FactList facts, CSharpFile file, CatchClauseSyntax caught)
    {
        if (caught.Declaration is { ContainsDiagnostics: true } || caught.CatchKeyword.IsMissing)
            return;
        var limitations = new List<string>();
        if (caught.Filter is not null)
            limitations.Add(FilterLimit);
        if (caught.Block.DescendantNodes(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or CatchClauseSyntax)).OfType<ThrowStatementSyntax>().Any(t => t.Expression is null))
            limitations.Add(RethrowLimit);
        var head = TextSpan.FromBounds(caught.SpanStart, (caught.Filter?.Span ?? caught.Declaration?.Span ?? caught.CatchKeyword.Span).End);
        var isOfTool = IsOfTool(types, caught, null);
        if (isOfTool)
            limitations.Add(GeneratedLimit);
        facts.Add(file, FactKind.Failure, isOfTool ? GeneratedCode : types.MemberOf(caught), $"catches {caught.Declaration?.Type.ToString() ?? "every exception"}", head, limitations);
    }
}
