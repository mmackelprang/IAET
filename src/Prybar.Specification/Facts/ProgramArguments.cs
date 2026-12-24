using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Prybar.Specification.Facts;

/// <summary>Finds where a program reads its arguments, in the entry point and in the methods that get them unchanged.</summary>
internal sealed class ProgramArguments(SourceTypes types, FactList facts, EntryPoint entry)
{
    private const string OtherUse = "the arguments are also used in a way that was not followed";

    private readonly ArgumentChanges _changes = new(types);

    /// <summary>A parameter with the arguments, and what its method does with them.</summary>
    /// <param name="file">The file of the method.</param>
    /// <param name="parameter">Null for statements outside of a type, where the arguments have no declaration.</param>
    /// <param name="name">Its name.</param>
    private sealed class Holder(CSharpFile file, ParameterSyntax? parameter, string name)
    {
        public CSharpFile File { get; } = file;
        public ParameterSyntax? Parameter { get; } = parameter;
        public string Name { get; } = name;
        public SyntaxNode? Method => Parameter?.Parent!.Parent;
        public bool IsAssigned { get; set; }
        public List<(ElementAccessExpressionSyntax Node, int Index)> Reads { get; } = [];
        public List<ParameterSyntax> PassedTo { get; } = [];
        public List<int> OtherLines { get; } = [];
    }

    public void Add()
    {
        if (Start() is not { } first)
            return;
        var holders = new List<Holder> { first };
        for (var i = 0; i < holders.Count; i++)
        {
            Read(holders[i]);
            foreach (var parameter in holders[i].IsAssigned ? [] : holders[i].PassedTo)
            {
                if (!holders.Exists(h => h.Parameter == parameter))
                    holders.Add(new Holder(types.Files.First(f => f.Tree == parameter.SyntaxTree), parameter, parameter.Identifier.ValueText));
            }
        }

        if (_changes.Any)
        {
            facts.Note($"The arguments of {entry.Subject} were left out: the program changes them.");
            return;
        }
        var unchanged = KeepUnchanged(holders);
        foreach (var holder in holders)
        {
            if (!unchanged.Contains(holder))
            {
                if (holder.Reads.Count > 0)
                    facts.Note($"The arguments that {types.MemberOf(holder.Reads[0].Node)} reads were left out: the syntax does not show for certain that they are those of {entry.Subject}.");
                continue;
            }
            foreach (var (node, index) in holder.Reads)
                facts.Add(holder.File, FactKind.Argument, types.MemberOf(node), string.Create(CultureInfo.InvariantCulture, $"argument {index + 1L}"), node.Span);
            holder.OtherLines.ForEach(at => facts.NoteLine(holder.File, OtherUse, at));
        }
    }

    public static bool IsTexts(TypeSyntax? type) => (type is NullableTypeSyntax nullable ? nullable.ElementType : type) is ArrayTypeSyntax { RankSpecifiers: [{ Rank: 1 }] } array && array.ElementType.ToString().TrimEnd('?') is "string" or "String";

    private Holder? Start() => entry.Method switch
    {
        null => new Holder(entry.File, null, "args"),
        { ParameterList.Parameters: [var parameter] } => new Holder(entry.File, parameter, parameter.Identifier.ValueText),
        _ => null,
    };

    private void Read(Holder holder)
    {
        var code = holder.Method is { } method ? method.DescendantNodes() : entry.Body.SelectMany(b => b.DescendantNodes());
        foreach (var name in code.OfType<IdentifierNameSyntax>())
        {
            if (name.Identifier.ValueText != holder.Name || !IsValue(name) || !IsHeldBy(name, holder))
                continue;
            ExpressionSyntax value = name;
            while (value.Parent is ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression })
                value = (ExpressionSyntax)value.Parent;
            _changes.Follow(value);
            switch (value.Parent)
            {
                case ElementAccessExpressionSyntax item when item.Expression == value:
                    if (item.ArgumentList.Arguments is [{ Expression: LiteralExpressionSyntax { Token.Value: int index } }] && !item.ContainsDiagnostics)
                        holder.Reads.Add((item, index));
                    else
                        NoteLine();
                    break;
                case MemberAccessExpressionSyntax member when member.Expression == value:
                    if (!IsCount(member))
                        NoteLine();
                    break;
                case ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax call } list } argument when !IsWritten(value):
                    if (!PassOn(holder, call, list, argument))
                        NoteLine();
                    break;
                default:
                    holder.IsAssigned |= IsWritten(value);
                    NoteLine();
                    break;
            }

            void NoteLine() => holder.OtherLines.Add(name.SpanStart);
        }
    }

    private bool PassOn(Holder holder, InvocationExpressionSyntax call, ArgumentListSyntax list, ArgumentSyntax argument)
    {
        var info = types.CallOf(call);
        if (info.Target == CallTarget.Own && SourceTypes.ParameterOf(info.Methods, list, argument) is { } parameter && IsTexts(parameter.Type)
            && !types.CanBeReplaced(parameter.Parent!.Parent!))
        {
            holder.PassedTo.Add(parameter);
            return true;
        }
        return false;
    }

    /// <summary>How many arguments there are says nothing about one of them.</summary>
    private bool IsCount(MemberAccessExpressionSyntax member)
    {
        var name = member.Name.Identifier.ValueText;
        return name is "Length" or "LongLength"
            || (name is "Count" or "LongCount" or "Any" && !types.IsExtension(name) && member.Parent is InvocationExpressionSyntax { ArgumentList.Arguments.Count: 0 });
    }

    /// <summary>
    /// The methods whose every caller passes on the arguments of the program. One that can get anything else is left out,
    /// with those that it passes them to.
    /// </summary>
    private HashSet<Holder> KeepUnchanged(List<Holder> holders)
    {
        var kept = holders.Where(h => !h.IsAssigned).ToHashSet();
        // A call can also be in code that cannot be read.
        if (types.Files.Any(f => f.HasGaps))
            kept.IntersectWith([holders[0]]);
        var names = holders.Select(h => h.Method).OfType<SyntaxNode>().Select(NameOf).ToHashSet(StringComparer.Ordinal);
        var uses = types.Files.SelectMany(f => f.Root.DescendantNodes()).OfType<SimpleNameSyntax>()
            .Where(n => names.Contains(n.Identifier.ValueText)).ToLookup(n => n.Identifier.ValueText, StringComparer.Ordinal);
        while (kept.RemoveWhere(h => h.Method is { } method && uses[NameOf(method)].Any(u => !IsAboutElse(u, method) && !PassesOn(u, h, kept))) > 0)
        {
            // Each one that goes can take others with it.
        }
        return kept;
    }

    private static string NameOf(SyntaxNode method) => method is LocalFunctionStatementSyntax function ? function.Identifier.ValueText : ((MethodDeclarationSyntax)method).Identifier.ValueText;

    /// <summary>Whether a name that is the same as that of the method certainly stands for something else.</summary>
    private bool IsAboutElse(SimpleNameSyntax use, SyntaxNode method)
    {
        if (CallWith(use) is { } call)
        {
            var info = types.CallOf(call);
            if (info.Target != CallTarget.Own)
                return info.Target == CallTarget.Library;
            // The method that runs can be another one with this name.
            if (SourceTypes.CanReplace(method) && info.Methods.Any(types.CanBeReplaced))
                return false;
            var fitting = info.Methods.Where(m => SourceTypes.ParametersOf(m)?.Parameters.Count == call.ArgumentList.Arguments.Count).ToList();
            return !(fitting.Count > 0 ? fitting : info.Methods).Contains(method);
        }
        // Without a call it can be the method as a delegate.
        if (use.Parent is MemberAccessExpressionSyntax member && member.Name == use)
        {
            return types.TypeOf(member.Expression) is { } type
                && (type.Own is null || types.FindMember(type.Own, use.Identifier.ValueText) is not { } found || !found.Members.Contains(method));
        }
        return types.Find(use.Identifier.ValueText, use) is not { } thing || !(thing.Members.Contains(method) || thing.Local?.Node == method);
    }

    private bool PassesOn(SimpleNameSyntax use, Holder holder, HashSet<Holder> kept) =>
        CallWith(use) is { } call && types.CallOf(call) is { Target: CallTarget.Own } info
        && call.ArgumentList.Arguments.FirstOrDefault(a => SourceTypes.ParameterOf(info.Methods, call.ArgumentList, a) == holder.Parameter) is { } argument
        && CodeText.Bare(argument.Expression) is IdentifierNameSyntax passed && kept.Any(h => passed.Identifier.ValueText == h.Name && IsHeldBy(passed, h));

    /// <summary>The call of the method with this name; null when the name is used in another way.</summary>
    private static InvocationExpressionSyntax? CallWith(SimpleNameSyntax name)
    {
        ExpressionSyntax expression = name.Parent is MemberAccessExpressionSyntax member && member.Name == name ? member : name.Parent as MemberBindingExpressionSyntax ?? (ExpressionSyntax)name;
        return expression.Parent is InvocationExpressionSyntax call && call.Expression == expression ? call : null;
    }

    private bool IsHeldBy(IdentifierNameSyntax name, Holder holder) => types.Find(name.Identifier.ValueText, name) switch
    {
        null => holder.Parameter is null && name.SyntaxTree == holder.File.Tree && types.TypeAround(name) is null,
        { Local: { } local } => local.Node == holder.Parameter,
        _ => false,
    };

    private static bool IsValue(IdentifierNameSyntax name) =>
        name.Parent is not (NameColonSyntax or NameEqualsSyntax) && !(name.Parent is MemberAccessExpressionSyntax member && member.Name == name);

    internal static bool IsWritten(ExpressionSyntax expression) => expression.Parent switch
    {
        AssignmentExpressionSyntax assignment => assignment.Left == expression,
        PostfixUnaryExpressionSyntax unary => !unary.IsKind(SyntaxKind.SuppressNullableWarningExpression),
        PrefixUnaryExpressionSyntax unary => unary.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression or SyntaxKind.AddressOfExpression,
        ArgumentSyntax argument => !argument.RefKindKeyword.IsKind(SyntaxKind.None),
        RefExpressionSyntax => true,
        _ => false,
    };
}
