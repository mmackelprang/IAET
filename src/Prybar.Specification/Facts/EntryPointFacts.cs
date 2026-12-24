using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Prybar.Specification.Facts;

/// <summary>Reads the order of work and the arguments from the method with which a program starts.</summary>
internal static class EntryPointFacts
{
    /// <summary>Between two steps in the value of a fact.</summary>
    internal const string Then = " → ";

    private static string StepLimit(string caller) => $"This is about the steps that {caller} calls, not about {caller} itself. A step with (conditional) is not reached in every run. "
        + "A step with (repeated) is in a loop, so it can run any number of times or not at all. An exception, or a called method that ends the program, can also end the order early.";

    public static void Extract(SourceTypes types, FactList facts, List<EntryPoint> entries)
    {
        if (entries is [var entry])
        {
            AddSteps(types, facts, entry);
            AddReturns(types, facts, entry);
            new ProgramArguments(types, facts, entry).Add();
        }
        else if (entries.Count == 0)
        {
            facts.Note("No entry point was found, so nothing is known about the order of steps and the arguments.");
        }
        else
        {
            facts.Note($"There are {entries.Count} possible entry points ({string.Join(", ", entries.Select(e => $"{e.Subject} in {e.File.Evidence.File}"))}), so nothing is stated about the order of steps and the arguments.");
        }
    }

    public static List<EntryPoint> Find(SourceTypes types, string? entryType, string? entryAssembly)
    {
        var entries = new List<EntryPoint>();
        foreach (var file in types.Files)
        {
            // A part of a damaged file can look like such statements.
            var statements = file.Root.Members.OfType<GlobalStatementSyntax>().ToList();
            if (statements.Count > 0 && !file.Root.ContainsDiagnostics && entryType is null or "Program")
                entries.Add(new EntryPoint(file, "Program.Main", null, statements));
        }
        foreach (var type in types.All.Where(t => t.Arity == 0 && (entryType is null || t.FullName == entryType || t.Name == entryType)))
        {
            foreach (var (file, node) in type.Parts)
            {
                foreach (var method in (node as TypeDeclarationSyntax)?.Members.OfType<MethodDeclarationSyntax>().Where(IsMain) ?? [])
                    entries.Add(new EntryPoint(file, types.MemberOf(method), method, [(SyntaxNode?)method.Body ?? method.ExpressionBody!]));
            }
        }
        if (entryAssembly is not null)
            entries.RemoveAll(e => e.File.Evidence.Assembly != entryAssembly);
        return entries;
    }

    private static bool IsMain(MethodDeclarationSyntax method) => (method.Identifier.ValueText == "Main" || SourceTypes.IsTopLevelMain(method))
        && method.Modifiers.Any(SyntaxKind.StaticKeyword) && method.Arity == 0 && (method.Body is not null || method.ExpressionBody is not null)
        && method.ParameterList.Parameters is var parameters && (parameters.Count == 0 || (parameters.Count == 1 && ProgramArguments.IsTexts(parameters[0].Type)))
        && method.ReturnType.ToString() is "void" or "int" or "Task" or "Task<int>" or "System.Threading.Tasks.Task" or "System.Threading.Tasks.Task<int>";

    /// <summary>Code that does not run where it stands.</summary>
    internal static bool IsLater(SyntaxNode node) => node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or QueryBodySyntax;

    private static void AddSteps(SourceTypes types, FactList facts, EntryPoint entry)
    {
        if (entry.HasGaps)
        {
            facts.Note($"The steps of {entry.Subject} were left out: a part of it is hidden or cannot be parsed.");
            return;
        }
        var nodes = entry.Body.SelectMany(b => b.DescendantNodesAndSelf(n => !IsLater(n))).ToList();
        if (nodes.Exists(n => n.IsKind(SyntaxKind.GotoStatement)))
        {
            facts.Note($"The steps of {entry.Subject} were left out: it has jumps (goto), so the order of its lines is not the order of work.");
            return;
        }

        var ways = entry.Body.ToDictionary(b => b, _ => default(Way));
        var exits = nodes.Where(n => n is ReturnStatementSyntax or ThrowStatementSyntax or ThrowExpressionSyntax || (n is InvocationExpressionSyntax call && ProgramFacts.IsExit(types, call)))
            .Select(e => new Exit(e, ReachOf(e), WayTo(e, ways) is { IsConditional: false, IsRepeated: false } ? CertainReachOf(e) : null, e is not InvocationExpressionSyntax)).ToList();
        nodes = WithoutUnreachable(nodes, exits);

        var home = entry.Method is null ? null : types.TypeAround(entry.Method);
        var steps = new List<(int Order, int End, string Name)>();
        var unknown = new List<string>();
        var isHidden = false;
        foreach (var call in nodes.OfType<InvocationExpressionSyntax>())
        {
            var info = types.CallOf(call);
            if (info.Target == CallTarget.Unknown)
                unknown.Add(info.Name);
            if (info.Target != CallTarget.Own)
                continue;
            isHidden |= entry.File.IsChanged(call.Expression.Span);
            var name = info.Type is null || info.Type == home ? info.Name : $"{info.Type.Name}.{info.Name}";
            var way = WayTo(call, ways);
            var mark = way.IsRepeated ? " (repeated)" : way.IsConditional || exits.Exists(e => e.IsBefore(call, e.Reach)) ? " (conditional)" : "";
            // A call that is an argument of another one runs first, so the end of a call counts.
            steps.Add((way.After > 0 ? way.After : call.Span.End, call.Span.End, name + mark));
        }

        if (unknown.Count > 0)
            facts.Note($"{entry.Subject} also has calls that the syntax does not connect to a method for certain, so they are not in its steps: {string.Join(", ", unknown.Distinct())}.");
        if (nodes.Where(IsLater).SelectMany(n => n.DescendantNodes()).OfType<InvocationExpressionSyntax>().Any(c => types.CallOf(c).Target == CallTarget.Own))
            facts.Note($"{entry.Subject} has functions inside it that call methods of the program. When they run is not known, so these calls are not in its steps.");
        NoteOtherWork(types, facts, entry, nodes);
        if (steps.Count == 0)
        {
            facts.NoteLine(entry.File, $"no steps of {entry.Subject} were found, because it calls no method of the program directly", entry.Head.Start);
            return;
        }
        var value = string.Join(Then, steps.OrderBy(s => s.Order).ThenBy(s => s.End).Select(s => s.Name));
        if (isHidden || FactList.HasMark(value))
            facts.Note($"The steps of {entry.Subject} were left out: a value in its lines is hidden.");
        else
            facts.AddKnown(entry.File, FactKind.Step, entry.Subject, value, entry.Head, [StepLimit(entry.Subject)]);
    }

    /// <summary>Leaves out the code after an exit that is always reached.</summary>
    private static List<SyntaxNode> WithoutUnreachable(List<SyntaxNode> nodes, List<Exit> exits)
    {
        var starts = nodes.ConvertAll(n => n.SpanStart);
        var gone = new HashSet<SyntaxNode>();
        foreach (var exit in exits)
        {
            // An exit after another one adds nothing, and there can be thousands of them.
            if (exit.CertainReach is not { } reach || gone.Contains(exit.Node))
                continue;
            var first = starts.BinarySearch(exit.End);
            first = first < 0 ? ~first : first;
            while (first > 0 && starts[first - 1] == exit.End)
                first--;
            for (var i = first; i < nodes.Count && starts[i] <= reach.End; i++)
            {
                // A function that is declared there can be called from above.
                if (nodes[i] is not LocalFunctionStatementSyntax && exit.IsBefore(nodes[i], reach))
                    gone.Add(nodes[i]);
            }
        }
        return [.. nodes.Where(n => !gone.Contains(n))];
    }

    /// <summary>The number that the entry point returns is the exit code of the program.</summary>
    private static void AddReturns(SourceTypes types, FactList facts, EntryPoint entry)
    {
        foreach (var node in entry.Body.SelectMany(b => b.DescendantNodesAndSelf(n => !IsLater(n))))
        {
            var code = node switch
            {
                ReturnStatementSyntax statement => statement.Expression,
                ArrowExpressionClauseSyntax arrow when arrow.Parent == entry.Method && entry.CanReturnNumber => arrow.Expression,
                _ => null,
            };
            if (code is not (null or ThrowExpressionSyntax))
                ProgramFacts.AddExitCode(types, facts, entry.File, node, code, hasZero: false);
        }
    }

    /// <summary>Methods can also run without a call here: from a thread, a task or an event, or in a constructor.</summary>
    private static void NoteOtherWork(SourceTypes types, FactList facts, EntryPoint entry, List<SyntaxNode> nodes)
    {
        var given = nodes.OfType<SimpleNameSyntax>().Where(n => IsGivenMethod(types, n)).Select(n => (Name: n.Identifier.ValueText, n.SpanStart)).ToList();
        Note($"{entry.Subject} gives methods of the program to other code. When they run is not known, so they are not in its steps", given);

        var working = new Dictionary<SourceType, bool>();
        var made = new List<(string Name, int SpanStart)>();
        foreach (var creation in nodes.OfType<BaseObjectCreationExpressionSyntax>())
        {
            if (types.TypeOf(creation)?.Own is not { } type)
                continue;
            if (!working.TryGetValue(type, out var isWorking))
                working[type] = isWorking = types.WithBases(type).SelectMany(ConstructorsOf).Any(c => c.DescendantNodes().Any(n => n is InvocationExpressionSyntax || n.IsKind(SyntaxKind.AddAssignmentExpression) || (n is BaseObjectCreationExpressionSyntax inner && types.TypeOf(inner)?.Own is not null)));
            if (isWorking)
                made.Add((type.Name, creation.SpanStart));
        }
        Note($"{entry.Subject} makes objects of the program whose constructors do work, which is not in its steps", made);

        void Note(string what, List<(string Name, int SpanStart)> found)
        {
            if (found.Count > 0)
                facts.Note($"{entry.File.Evidence.File}: {what}: {string.Join(", ", found.Select(f => f.Name).Distinct())} (line {string.Join(", ", found.Select(f => entry.File.LineOf(f.SpanStart)).Distinct())}).");
        }
    }

    private static IEnumerable<ConstructorDeclarationSyntax> ConstructorsOf(SourceType type) =>
        type.Parts.SelectMany(p => (p.Node as TypeDeclarationSyntax)?.Members.OfType<ConstructorDeclarationSyntax>() ?? []).Where(c => !c.Modifiers.Any(SyntaxKind.StaticKeyword));

    /// <summary>Whether the name stands for a method of the program without a call of it.</summary>
    private static bool IsGivenMethod(SourceTypes types, SimpleNameSyntax name)
    {
        ExpressionSyntax value = name.Parent is MemberAccessExpressionSyntax member && member.Name == name ? member : name;
        if (value.Parent is not (ArgumentSyntax or AssignmentExpressionSyntax or EqualsValueClauseSyntax or ParenthesizedExpressionSyntax or CastExpressionSyntax or ConditionalExpressionSyntax or InitializerExpressionSyntax or BinaryExpressionSyntax)
            || (value.Parent is CastExpressionSyntax cast && cast.Type == value)
            || value.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } } })
            return false;
        var thing = value == name ? types.Find(name.Identifier.ValueText, name)
            : types.TypeOf(((MemberAccessExpressionSyntax)value).Expression)?.Own is { } own ? types.FindMember(own, name.Identifier.ValueText) : null;
        return thing is { Local.Node: LocalFunctionStatementSyntax } || (thing is { Local: null, Members: var members } && members.Any(m => m is MethodDeclarationSyntax));
    }

    /// <summary>A place where the program can end.</summary>
    /// <param name="Node">The code that ends it.</param>
    /// <param name="Reach">The code that it can keep from running.</param>
    /// <param name="CertainReach">The code that never runs because of it; null when it is not always reached.</param>
    /// <param name="RunsFinally">Whether finally blocks still run.</param>
    private readonly record struct Exit(SyntaxNode Node, TextSpan Reach, TextSpan? CertainReach, bool RunsFinally)
    {
        public int End => Node.Span.End;

        public bool IsBefore(SyntaxNode node, TextSpan reach) => End <= node.SpanStart && reach.Contains(node.Span) && !(RunsFinally && IsInFinallyAfter(node, End));
    }

    /// <summary>How the code reaches a node.</summary>
    /// <param name="IsConditional">It is in a branch.</param>
    /// <param name="IsRepeated">It is in a loop.</param>
    /// <param name="After">The end of the statement after whose body it runs; 0 when it runs where it stands.</param>
    private readonly record struct Way(bool IsConditional, bool IsRepeated, int After);

    /// <param name="node">The node.</param>
    /// <param name="ways">What is known already. A chain of thousands of <c>else if</c> is then walked through only once.</param>
    private static Way WayTo(SyntaxNode node, Dictionary<SyntaxNode, Way> ways)
    {
        var open = new Stack<SyntaxNode>();
        Way way;
        while (!ways.TryGetValue(node, out way))
        {
            open.Push(node);
            node = node.Parent!;
        }
        while (open.TryPop(out var child))
        {
            way = Enter(node, child, way);
            ways[child] = way;
            node = child;
        }
        return way;
    }

    private static Way Enter(SyntaxNode parent, SyntaxNode node, Way way)
    {
        switch (parent)
        {
            case WhileStatementSyntax or DoStatementSyntax:
                return way with { IsRepeated = true };
            case CommonForEachStatementSyntax each when node == each.Statement:
                return way with { IsRepeated = true };
            case ForStatementSyntax loop when node == loop.Statement || node == loop.Condition:
                return way with { IsRepeated = true };
            case ForStatementSyntax loop when node is ExpressionSyntax last && loop.Incrementors.Contains(last):
                return way with { IsRepeated = true, After = loop.Span.End };
            case IfStatementSyntax choice when node != choice.Condition:
            case ConditionalExpressionSyntax either when node != either.Condition:
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalAndExpression or (int)SyntaxKind.LogicalOrExpression or (int)SyntaxKind.CoalesceExpression } binary when node == binary.Right:
            case AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceAssignmentExpression } assignment when node == assignment.Right:
            case ConditionalAccessExpressionSyntax access when node == access.WhenNotNull:
            case SwitchSectionSyntax or SwitchExpressionArmSyntax or CatchClauseSyntax:
                return way with { IsConditional = true };
            default:
                return way;
        }
    }

    /// <summary>The code that an exit can keep from running. An exception that is caught ends the try block only.</summary>
    private static TextSpan ReachOf(SyntaxNode exit) =>
        (exit is ThrowStatementSyntax or ThrowExpressionSyntax ? CaughtBlockAround(exit) : null) ?? exit.SyntaxTree.GetRoot().FullSpan;

    /// <summary>The code that never runs. An earlier line in a try block can throw, and then the code after the block runs.</summary>
    private static TextSpan CertainReachOf(SyntaxNode exit) => CaughtBlockAround(exit) ?? exit.SyntaxTree.GetRoot().FullSpan;

    private static TextSpan? CaughtBlockAround(SyntaxNode exit)
    {
        for (var node = exit; node.Parent is { } parent; node = parent)
        {
            if (parent is TryStatementSyntax { Catches.Count: > 0 } attempt && node == attempt.Block)
                return node.Span;
        }
        return null;
    }

    /// <summary>Whether the call is in the finally block of a try statement that has the exit: then it runs anyway.</summary>
    private static bool IsInFinallyAfter(SyntaxNode call, int exitEnd) =>
        call.Ancestors().OfType<FinallyClauseSyntax>().Any(f => f.Parent!.SpanStart < exitEnd && exitEnd <= f.SpanStart);
}

/// <summary>The method with which a program starts.</summary>
/// <param name="File">Its file.</param>
/// <param name="Subject">Its name.</param>
/// <param name="Method">The method; null for statements outside of a type.</param>
/// <param name="Body">The code.</param>
internal sealed record EntryPoint(CSharpFile File, string Subject, MethodDeclarationSyntax? Method, IReadOnlyList<SyntaxNode> Body)
{
    private TextSpan Span => Method?.Span ?? TextSpan.FromBounds(Body[0].SpanStart, Body[^1].Span.End);

    /// <summary>What to quote: the declaration without the attributes in front of it.</summary>
    public TextSpan Head => Method?.Modifiers.Span ?? Body[0].Span;

    /// <summary>Whether it can end the program with a number. Statements outside of a type have no return type to tell it.</summary>
    public bool CanReturnNumber => Method is not null ? Method.ReturnType.ToString().Contains("int", StringComparison.Ordinal)
        : HasGaps || Body.SelectMany(b => b.DescendantNodes(n => !EntryPointFacts.IsLater(n))).Any(n => n is ReturnStatementSyntax { Expression: not null });

    public bool HasGaps => (Method?.ContainsDiagnostics ?? File.Root.ContainsDiagnostics) || File.HasHiddenLines(Span);
}
