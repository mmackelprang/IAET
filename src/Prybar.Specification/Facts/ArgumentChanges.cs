using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Prybar.Specification.Facts;

/// <summary>
/// Finds whether the program changes the array with its arguments, also through another name for it. In doubt it does:
/// then nothing is said about the arguments.
/// </summary>
internal sealed class ArgumentChanges(SourceTypes types)
{
    /// <summary>Methods of <see cref="Array"/> that change what is in it. A copy only changes its target.</summary>
    private static readonly HashSet<string> Changing = ["Sort", "Reverse", "Clear", "Resize", "Fill", "Copy", "ConstrainedCopy"];

    /// <summary>The other names that were followed: variables, parameters, fields and properties.</summary>
    private readonly HashSet<SyntaxNode> _names = [];
    private readonly Dictionary<string, ILookup<SyntaxNode, ExpressionSyntax>> _usesByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<SyntaxNode>> _membersByName = new(StringComparer.Ordinal);
    private readonly Lazy<ILookup<string, IdentifierNameSyntax>> _identifiers =
        new(() => types.Files.SelectMany(f => f.Root.DescendantNodes()).OfType<IdentifierNameSyntax>().ToLookup(n => n.Identifier.ValueText, StringComparer.Ordinal));
    private readonly Lazy<ILookup<string, MethodDeclarationSyntax>> _methods =
        new(() => types.Files.SelectMany(f => f.Root.DescendantNodes()).OfType<MethodDeclarationSyntax>().ToLookup(m => m.Identifier.ValueText, StringComparer.Ordinal));

    public bool Any { get; private set; }

    /// <summary>Follows the array from a place where the code uses it.</summary>
    public void Follow(ExpressionSyntax value)
    {
        var open = new Queue<ExpressionSyntax>([value]);
        while (!Any && open.TryDequeue(out var next))
        {
            foreach (var name in NamesFrom(Outermost(next)).Where(_names.Add))
            {
                foreach (var use in UsesOf(name))
                    open.Enqueue(use);
            }
        }
    }

    /// <summary>The expression that still gives the same array.</summary>
    private static ExpressionSyntax Outermost(ExpressionSyntax value)
    {
        while (value.Parent is ParenthesizedExpressionSyntax or CastExpressionSyntax or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression }
            or BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AsExpression or (int)SyntaxKind.CoalesceExpression }
            || (value.Parent is ConditionalExpressionSyntax either && either.Condition != value))
            value = (ExpressionSyntax)value.Parent;
        return value;
    }

    /// <summary>The names that the array gets at this place. Also notices a change.</summary>
    private IEnumerable<SyntaxNode> NamesFrom(ExpressionSyntax value)
    {
        switch (value.Parent)
        {
            case ElementAccessExpressionSyntax item when item.Expression == value:
                Any |= ProgramArguments.IsWritten(item);
                return [];
            case MemberAccessExpressionSyntax member when member.Expression == value:
                var called = member.Name.Identifier.ValueText;
                Any |= called is "SetValue" or "Initialize";
                return types.IsExtension(called) ? _methods.Value[called].Select(m => m.ParameterList.Parameters.FirstOrDefault()).OfType<SyntaxNode>() : [];
            case EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax variable }:
                // The same name twice stands for the first one.
                return [types.Find(variable.Identifier.ValueText, variable)?.Local?.Node ?? variable];
            case AssignmentExpressionSyntax assignment when assignment.Right == value:
                return DeclarationsOf(assignment.Left);
            case ArgumentSyntax { Parent: ArgumentListSyntax list } argument:
                return ParametersFor(list, argument);
            default:
                return [];
        }
    }

    private IEnumerable<SyntaxNode> DeclarationsOf(ExpressionSyntax target)
    {
        target = CodeText.Bare(target);
        if (target is IdentifierNameSyntax { Parent: AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax { Parent: BaseObjectCreationExpressionSyntax created } } } set)
            return types.TypeOf(created)?.Own is { } made ? NodesOf(types.FindMember(made, set.Identifier.ValueText)) : [];
        if (target is IdentifierNameSyntax name)
            return NodesOf(types.Find(name.Identifier.ValueText, name));
        if (SourceTypes.ReceiverOf(target) is not var (receiver, member))
            return [];
        var text = member.Identifier.ValueText;
        if (types.TypeOf(receiver) is { } type)
            return type.Own is { } owner ? NodesOf(types.FindMember(owner, text)) : [];
        // When the type in front of it is not known, it can be each member with this name.
        if (!_membersByName.TryGetValue(text, out var members))
            _membersByName[text] = members = [.. types.All.SelectMany(t => t.Members.GetValueOrDefault(text) ?? [])];
        return members;
    }

    private static IEnumerable<SyntaxNode> NodesOf(NamedThing? thing) => thing switch
    {
        null => [],
        { Local: { } local } => [local.Node],
        { Members: var members } => members,
    };

    private IEnumerable<SyntaxNode> ParametersFor(ArgumentListSyntax list, ArgumentSyntax argument)
    {
        IEnumerable<ParameterListSyntax?> called = [];
        switch (list.Parent)
        {
            case InvocationExpressionSyntax call:
                var info = types.CallOf(call);
                if (info.Target == CallTarget.Library)
                {
                    Any |= info.Name == "CopyTo" || (Changing.Contains(info.Name) && !IsSource(info.Name, list, argument) && SourceTypes.ReceiverOf(call.Expression)?.Receiver is { } receiver && types.IsLibraryType(receiver, "Array", "System"));
                    return [];
                }
                var isCertain = info.Target == CallTarget.Own && !info.Methods.Any(types.CanBeReplaced);
                called = (isCertain ? (IEnumerable<SyntaxNode>)info.Methods : _methods.Value[info.Name]).Select(SourceTypes.ParametersOf);
                break;
            case BaseObjectCreationExpressionSyntax creation:
                called = ConstructorsOf(types.TypeOf(creation)?.Own);
                break;
            case ConstructorInitializerSyntax initializer when types.TypeAround(initializer) is { } around:
                called = initializer.IsKind(SyntaxKind.ThisConstructorInitializer) ? ConstructorsOf(around) : types.BasesOf(around).SelectMany(b => ConstructorsOf(b.Own));
                break;
        }
        var index = list.Arguments.IndexOf(argument);
        var name = argument.NameColon?.Name.Identifier.ValueText;
        return called.OfType<ParameterListSyntax>().SelectMany(p => p.Parameters.Where((parameter, i) =>
            // An extension method has the value in front of it as its first parameter.
            name is null ? i == index || (i == index + 1 && p.Parameters[0].Modifiers.Any(SyntaxKind.ThisKeyword)) : parameter.Identifier.ValueText == name));
    }

    /// <summary>Whether the argument is the first one of <c>Array.Copy</c>, from which it reads.</summary>
    private static bool IsSource(string method, ArgumentListSyntax list, ArgumentSyntax argument) =>
        method is "Copy" or "ConstrainedCopy" && list.Arguments[0] == argument && list.Arguments.All(a => a.NameColon is null);

    private static IEnumerable<ParameterListSyntax?> ConstructorsOf(SourceType? type) =>
        type?.Parts.Select(p => p.Node).OfType<TypeDeclarationSyntax>().SelectMany(t => t.Members.OfType<ConstructorDeclarationSyntax>().Select(c => (ParameterListSyntax?)c.ParameterList).Append(t.ParameterList)) ?? [];

    private IEnumerable<ExpressionSyntax> UsesOf(SyntaxNode declaration)
    {
        var name = declaration switch
        {
            VariableDeclaratorSyntax variable => variable.Identifier.ValueText,
            ParameterSyntax parameter => parameter.Identifier.ValueText,
            PropertyDeclarationSyntax property => property.Identifier.ValueText,
            _ => null,
        };
        if (name is null)
            return [];
        // Each name is looked up once, also when a thousand variables have it.
        if (!_usesByName.TryGetValue(name, out var uses))
        {
            _usesByName[name] = uses = _identifiers.Value[name].Select(ValueOf).OfType<ExpressionSyntax>()
                .SelectMany(v => DeclarationsOf(v).Select(d => (Declaration: d, Use: v))).ToLookup(u => u.Declaration, u => u.Use);
        }
        return uses[declaration];
    }

    /// <summary>The name with what stands in front of it; null when it is no value.</summary>
    private static ExpressionSyntax? ValueOf(IdentifierNameSyntax name) => name.Parent switch
    {
        NameColonSyntax or NameEqualsSyntax => null,
        MemberAccessExpressionSyntax member when member.Name == name => member,
        MemberBindingExpressionSyntax binding => binding,
        _ => name,
    };
}
