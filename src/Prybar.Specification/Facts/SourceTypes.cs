using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Prybar.Specification.Facts;

/// <summary>A type that the source declares, with all its parts.</summary>
internal sealed class SourceType(string fullName, int arity, string assembly)
{
    /// <summary>With the namespace and the types around it.</summary>
    public string FullName { get; } = fullName;
    public int Arity { get; } = arity;
    public string Assembly { get; } = assembly;
    public string Name { get; } = fullName[(fullName.LastIndexOf('.') + 1)..];
    public List<(CSharpFile File, BaseTypeDeclarationSyntax Node)> Parts { get; } = [];

    /// <summary>Methods, properties, fields (their declarators) and parameters of the type itself.</summary>
    public Dictionary<string, List<SyntaxNode>> Members { get; } = new(StringComparer.Ordinal);
    public bool IsInterface => Parts[0].Node is InterfaceDeclarationSyntax;
}

/// <summary>A local variable, parameter, local function or type parameter.</summary>
/// <param name="Node">Where it is declared.</param>
/// <param name="Type">Its type as written; null when it is not.</param>
/// <param name="Value">The first value of a variable.</param>
internal sealed record LocalName(SyntaxNode Node, TypeSyntax? Type, ExpressionSyntax? Value);

/// <summary>What a name stands for: a <see cref="LocalName"/>, or members of a type.</summary>
internal readonly record struct NamedThing(LocalName? Local, SourceType? Owner, IReadOnlyList<SyntaxNode> Members);

/// <param name="Syntax">The type as written; null for the type around the code.</param>
/// <param name="Own">The type when the source declares it; else it is from a library.</param>
internal sealed record KnownType(TypeSyntax? Syntax, SourceType? Own)
{
    /// <summary>The name without namespace and type arguments.</summary>
    public string Name => Own?.Name ?? (Syntax is null ? string.Empty : SourceTypes.PartsOf(Syntax) is [.., var last] ? last : Syntax.ToString());
}

internal enum CallTarget
{
    /// <summary>A method that the source declares.</summary>
    Own,
    Library,

    /// <summary>The syntax does not show which method it is, and a method of the program has this name.</summary>
    Unknown,
}

/// <param name="Target">Where the method is declared.</param>
/// <param name="Name">Its name.</param>
/// <param name="Type">The type of the program that declares it; null for a local function.</param>
/// <param name="Methods">The methods of the program with this name.</param>
internal sealed record CallInfo(CallTarget Target, string Name, SourceType? Type, IReadOnlyList<SyntaxNode> Methods);

/// <summary>
/// Finds out from the syntax alone what the names in the source stand for. Where that is not certain it says so, and does not guess.
/// </summary>
internal sealed class SourceTypes
{
    private const int MaxDepth = 40;

    private readonly Dictionary<string, List<SourceType>> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<SyntaxNode, SourceType> _byNode = [];
    private readonly Dictionary<SyntaxTree, FileNames> _files = [];
    private readonly HashSet<string> _methods = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<MethodDeclarationSyntax>> _overrides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(SourceType Type, MethodDeclarationSyntax Method)>> _extensions = new(StringComparer.Ordinal);
    private readonly Dictionary<SyntaxNode, KnownType?> _typeOf = [];
    private readonly Dictionary<TypeSyntax, KnownType?> _resolved = [];
    private readonly Dictionary<SourceType, bool> _hasLibraryBase = [];
    private readonly Dictionary<ExpressionSyntax, string?> _constants = [];

    public SourceTypes(IReadOnlyList<CSharpFile> files)
    {
        Files = files;
        foreach (var file in files)
        {
            _files[file.Tree] = new FileNames(file);
            foreach (var node in file.Root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or BaseTypeDeclarationSyntax).OfType<BaseTypeDeclarationSyntax>())
                AddType(file, node);
        }
    }

    public IReadOnlyList<CSharpFile> Files { get; }
    public IEnumerable<SourceType> All => _byNode.Values.Distinct();

    // ── Names ────────────────────────────────────────────────────────────────

    /// <summary>What a name stands for at this place, or null when the source does not declare it.</summary>
    public NamedThing? Find(string name, SyntaxNode at)
    {
        var names = _files[at.SyntaxTree];
        for (var scope = names.ScopeOf(at); scope is not null; scope = names.ScopeOf(scope))
        {
            if (names.In(scope, name) is { } local)
                return new NamedThing(local, null, []);
            if (_byNode.TryGetValue(scope, out var type) && FindMember(type, name) is { } member)
                return member;
        }
        return null;
    }

    /// <summary>The members with this name in the type or the types of the program that it derives from.</summary>
    public NamedThing? FindMember(SourceType type, string name)
    {
        foreach (var next in WithBases(type))
        {
            // The members of an interface that a class implements are in the class too.
            if ((type.IsInterface || !next.IsInterface) && next.Members.TryGetValue(name, out var members))
                return new NamedThing(null, next, members);
        }
        return null;
    }

    public IEnumerable<KnownType> BasesOf(SourceType type) =>
        type.Parts.SelectMany(p => p.Node.BaseList?.Types.AsEnumerable() ?? []).Select(b => Resolve(b.Type) ?? new KnownType(b.Type, null));

    /// <summary>The type around the code.</summary>
    public SourceType? TypeAround(SyntaxNode at)
    {
        var names = _files[at.SyntaxTree];
        for (var scope = names.ScopeOf(at); scope is not null; scope = names.ScopeOf(scope))
        {
            if (_byNode.TryGetValue(scope, out var type))
                return type;
        }
        return null;
    }

    /// <summary>
    /// Whether an expression, type or attribute names this type of a library: with its namespace, or with a <c>using</c> for
    /// it and no declaration of the program with the same name.
    /// </summary>
    public bool IsLibraryType(SyntaxNode name, string type, params ReadOnlySpan<string> namespaces)
    {
        var file = _files[name.SyntaxTree];
        if (PartsOf(name) is not { Length: > 0 } parts || parts[^1] != type)
            return false;
        parts = file.Expand(parts);
        if (parts.Length > 1)
            return namespaces.Contains(string.Join('.', parts[..^1]));
        var isImported = false;
        foreach (var space in namespaces)
            isImported |= file.Usings.Contains(space);
        return isImported && Find(type, name) is null && FindType([type], null, name).Count == 0;
    }

    /// <summary>The same for the name of an attribute, which can be written without its ending.</summary>
    public bool IsLibraryAttribute(NameSyntax name, string attribute, string space) =>
        IsLibraryType(name, attribute + "Attribute", space)
        || (IsLibraryType(name, attribute, space) && (name is not IdentifierNameSyntax || FindType([attribute + "Attribute"], null, name).Count == 0));

    /// <summary>The parts of a dotted name, without <c>global::</c> and type arguments; empty for anything else.</summary>
    public static string[] PartsOf(SyntaxNode name)
    {
        var parts = new List<string>();
        for (var at = name; ;)
        {
            switch (at)
            {
                case SimpleNameSyntax simple:
                    parts.Add(simple.Identifier.ValueText);
                    parts.Reverse();
                    return [.. parts];
                case QualifiedNameSyntax qualified:
                    parts.Add(qualified.Right.Identifier.ValueText);
                    at = qualified.Left;
                    break;
                case AliasQualifiedNameSyntax alias:
                    parts.Add(alias.Name.Identifier.ValueText);
                    if (!alias.Alias.Identifier.IsKind(SyntaxKind.GlobalKeyword))
                        parts.Add(alias.Alias.Identifier.ValueText);
                    parts.Reverse();
                    return [.. parts];
                case MemberAccessExpressionSyntax member when member.IsKind(SyntaxKind.SimpleMemberAccessExpression) && parts.Count < MaxDepth:
                    parts.Add(member.Name.Identifier.ValueText);
                    at = member.Expression;
                    break;
                default:
                    return [];
            }
        }
    }

    /// <summary>The value that the source gives to a constant of the program; null for anything else, or when its line is hidden.</summary>
    public ExpressionSyntax? ConstantOf(ExpressionSyntax expression)
    {
        var thing = CodeText.Bare(expression) switch
        {
            IdentifierNameSyntax name => Find(name.Identifier.ValueText, name),
            MemberAccessExpressionSyntax member when TypeOf(member.Expression)?.Own is { } own => FindMember(own, member.Name.Identifier.ValueText),
            _ => null,
        };
        var node = thing?.Local is { } local ? (local.Value is null ? null : local.Node) : thing?.Members is [var one] ? one : null;
        return node is VariableDeclaratorSyntax { Initializer.Value: { ContainsDiagnostics: false } value, Parent.Parent: { } declaration }
            && (declaration is FieldDeclarationSyntax field ? field.Modifiers : (declaration as LocalDeclarationStatementSyntax)?.Modifiers ?? default).Any(SyntaxKind.ConstKeyword)
            && !_files[node.SyntaxTree].Source.IsChanged(node.Span) ? value : null;
    }

    /// <summary>The text of a constant, read once. One that is made of itself has none.</summary>
    public string? TextOf(ExpressionSyntax constant, Func<string?> read)
    {
        if (_constants.TryGetValue(constant, out var text))
            return text;
        _constants[constant] = null;
        return _constants[constant] = read();
    }

    // ── Types ────────────────────────────────────────────────────────────────

    /// <summary>Null when it is a type parameter or <c>dynamic</c>, or two types of the program have the name.</summary>
    public KnownType? Resolve(TypeSyntax type)
    {
        while (type is NullableTypeSyntax or RefTypeSyntax)
            type = type is NullableTypeSyntax nullable ? nullable.ElementType : ((RefTypeSyntax)type).Type;
        if (_resolved.TryGetValue(type, out var known))
            return known;
        return _resolved[type] = Resolve(type, PartsOf(type));
    }

    private KnownType? Resolve(TypeSyntax type, string[] parts)
    {
        if (parts.Length == 0)
            return new KnownType(type, null);
        if (parts.Length == 1 && IsTypeParameter(parts[0], type))
            return null;
        var last = type is QualifiedNameSyntax q ? q.Right : type is AliasQualifiedNameSyntax a ? a.Name : type;
        return FindType(parts, last is GenericNameSyntax generic ? generic.Arity : 0, type) switch
        {
            [] => parts is ["dynamic"] ? null : new KnownType(type, null),
            [var one] => new KnownType(type, one),
            _ => null,
        };
    }

    public bool IsTypeParameter(string name, SyntaxNode at)
    {
        var names = _files[at.SyntaxTree];
        for (var scope = names.ScopeOf(at); scope is not null; scope = names.ScopeOf(scope))
        {
            if (names.In(scope, name) is { Node: TypeParameterSyntax })
                return true;
        }
        return false;
    }

    /// <summary>The types of the program that a name can mean. C# looks in the types and namespaces around the code first, then in the imported ones.</summary>
    private List<SourceType> FindType(string[] parts, int? arity, SyntaxNode at)
    {
        var file = _files[at.SyntaxTree];
        parts = file.Expand(parts);
        if (!_byName.TryGetValue(parts[^1], out var named))
            return [];
        var name = string.Join('.', parts);
        var around = TypeAround(at)?.FullName ?? FileNames.NamespaceOf(at);
        while (true)
        {
            if (Matches([around.Length == 0 ? name : $"{around}.{name}"]) is { Count: > 0 } found)
                return found;
            if (around.Length == 0)
                break;
            around = around.LastIndexOf('.') is > 0 and var dot ? around[..dot] : string.Empty;
        }
        return Matches([.. file.Usings.Select(u => $"{u}.{name}")]);

        List<SourceType> Matches(HashSet<string> fullNames)
        {
            var matches = named.FindAll(t => (arity is null || t.Arity == arity) && fullNames.Contains(t.FullName));
            // Two assemblies of a program can both have a type with this name.
            return matches.Count > 1 && matches.FindAll(t => t.Assembly == file.Assembly) is { Count: > 0 } near ? near : matches;
        }
    }

    // ── Expressions ──────────────────────────────────────────────────────────

    /// <summary>The type of a value, or the type that a name stands for; null when the syntax does not show it.</summary>
    public KnownType? TypeOf(ExpressionSyntax expression) => TypeOf(expression, 0);

    private KnownType? TypeOf(ExpressionSyntax expression, int depth)
    {
        expression = CodeText.Bare(expression);
        if (depth > MaxDepth)
            return null;
        if (_typeOf.TryGetValue(expression, out var known))
            return known;
        return _typeOf[expression] = Read();

        KnownType? Read()
        {
            switch (expression)
            {
                case CastExpressionSyntax cast:
                    return Resolve(cast.Type);
                case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AsExpression):
                    return Resolve((TypeSyntax)binary.Right);
                case ObjectCreationExpressionSyntax creation:
                    return Resolve(creation.Type);
                case ImplicitObjectCreationExpressionSyntax { Parent: EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax variable } } }:
                    return Resolve(variable.Type);
                case ThisExpressionSyntax:
                    return TypeAround(expression) is { } around ? new KnownType(null, around) : null;
                case BaseExpressionSyntax:
                    return TypeAround(expression) is { } derived ? BasesOf(derived).FirstOrDefault() : null;
                case AwaitExpressionSyntax wait:
                    return TypeOf(wait.Expression, depth + 1) is { Own: null, Name: "Task" or "ValueTask", Syntax: { } task } && LastPart(task) is GenericNameSyntax { Arity: 1 } generic ? Resolve(generic.TypeArgumentList.Arguments[0]) : null;
                case InvocationExpressionSyntax call:
                    return CallOf(call, depth + 1) is { Target: CallTarget.Own } own ? OneType(own.Methods) : null;
                case TypeSyntax name and (SimpleNameSyntax or AliasQualifiedNameSyntax):
                    return name is SimpleNameSyntax simple && Find(simple.Identifier.ValueText, name) is { } thing ? TypeOf(thing, depth + 1) : NamedType(name);
                case PredefinedTypeSyntax predefined:
                    return new KnownType(predefined, null);
                case ConditionalAccessExpressionSyntax access:
                    return TypeOf(access.WhenNotNull, depth + 1);
                case MemberAccessExpressionSyntax or MemberBindingExpressionSyntax when ReceiverOf(expression) is var (receiver, named) && TypeOf(receiver, depth + 1) is { Own: { } owner }:
                    return FindMember(owner, named.Identifier.ValueText) is { } inner ? TypeOf(inner, depth + 1) : null;
                case MemberAccessExpressionSyntax member:
                    return PartsOf(member) is { Length: > 1 } parts && Find(parts[0], member) is null && FindType(parts, (member.Name as GenericNameSyntax)?.Arity ?? 0, member) is [var type]
                        ? new KnownType(null, type) : null;
                default:
                    return null;
            }
        }
    }

    private KnownType? TypeOf(NamedThing thing, int depth) => thing.Local switch
    {
        null => OneType(thing.Members),
        { Node: LocalFunctionStatementSyntax } => null,
        { Type: { IsVar: false } type } => Resolve(type),
        { Value: { } value } => TypeOf(value, depth),
        _ => null,
    };

    /// <summary>The type of a name that no variable or member of the source has.</summary>
    private KnownType? NamedType(TypeSyntax name) =>
        Resolve(name) is not { } type || (type.Own is null && !CanBeType(name)) ? null : type;

    /// <summary>A class that derives from one of a library can have members that the source does not show.</summary>
    private bool CanBeType(SyntaxNode at)
    {
        for (var type = TypeAround(at); type is not null; type = Outer(type))
        {
            if (HasLibraryBase(type))
                return false;
        }
        return true;
    }

    private SourceType? Outer(SourceType type) => type.Parts[0].Node.Parent is BaseTypeDeclarationSyntax outer ? _byNode[outer] : null;

    /// <summary>Whether a class of a library is among the types that it derives from. Interfaces are told by their name.</summary>
    public bool HasLibraryBase(SourceType type)
    {
        if (!_hasLibraryBase.TryGetValue(type, out var has))
            _hasLibraryBase[type] = has = WithBases(type).Where(t => !t.IsInterface).SelectMany(BasesOf).Any(b => b.Own is null && b.Name is not ['I', >= 'A' and <= 'Z', ..]);
        return has;
    }

    public bool DerivesFrom(SourceType type, string libraryType) => WithBases(type).SelectMany(BasesOf).Any(b => b.Own is null && b.Name == libraryType);

    /// <summary>The type, and all types of the program that it derives from.</summary>
    public IEnumerable<SourceType> WithBases(SourceType type)
    {
        var seen = new HashSet<SourceType> { type };
        var open = new Queue<SourceType>(seen);
        while (open.TryDequeue(out var next))
        {
            yield return next;
            foreach (var own in BasesOf(next).Select(b => b.Own).OfType<SourceType>().Where(seen.Add))
                open.Enqueue(own);
        }
    }

    private KnownType? OneType(IReadOnlyList<SyntaxNode> declarations)
    {
        var types = declarations.Select(d => DeclaredType(d)).ToList();
        return types is [{ } first, ..] && types.TrueForAll(t => t is not null && t.ToString() == first.ToString()) ? Resolve(first) : null;
    }

    public static TypeSyntax? DeclaredType(SyntaxNode declaration) => declaration switch
    {
        MethodDeclarationSyntax method => method.ReturnType,
        LocalFunctionStatementSyntax function => function.ReturnType,
        BasePropertyDeclarationSyntax property => property.Type,
        ParameterSyntax parameter => parameter.Type,
        VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax variable } => variable.Type,
        _ => null,
    };

    public static SimpleNameSyntax? LastPart(TypeSyntax type) => type switch
    {
        NullableTypeSyntax nullable => LastPart(nullable.ElementType),
        SimpleNameSyntax simple => simple,
        QualifiedNameSyntax qualified => qualified.Right,
        AliasQualifiedNameSyntax alias => alias.Name,
        _ => null,
    };

    // ── Calls ────────────────────────────────────────────────────────────────

    public CallInfo CallOf(InvocationExpressionSyntax call) => CallOf(call, 0);

    private CallInfo CallOf(InvocationExpressionSyntax call, int depth)
    {
        if (CodeText.Bare(call.Expression) is SimpleNameSyntax simple)
        {
            var name = simple.Identifier.ValueText;
            return Find(name, simple) switch
            {
                { Local.Node: LocalFunctionStatementSyntax function } => new CallInfo(CallTarget.Own, name, null, [function]),
                { Owner: { } owner, Members: var members } when members.Any(m => m is MethodDeclarationSyntax) => new CallInfo(CallTarget.Own, name, owner, members),
                { } => new CallInfo(CallTarget.Library, name, null, []), // A delegate in a variable.
                null => new CallInfo(_files[call.SyntaxTree].HasStaticUsing && _methods.Contains(name) ? CallTarget.Unknown : CallTarget.Library, name, null, []),
            };
        }
        if (ReceiverOf(call.Expression) is not var (receiver, member))
            return new CallInfo(CallTarget.Library, string.Empty, null, []);

        var called = member.Identifier.ValueText;
        var type = TypeOf(receiver, depth);
        if (type?.Own is { } own && FindMember(own, called) is { } found)
            return found.Members.Any(m => m is MethodDeclarationSyntax) ? new CallInfo(CallTarget.Own, called, found.Owner, found.Members) : new CallInfo(CallTarget.Library, called, null, []);
        if (type is null)
            return new CallInfo(_methods.Contains(called) ? CallTarget.Unknown : CallTarget.Library, called, null, []);
        if (!_extensions.TryGetValue(called, out var extensions))
            return new CallInfo(CallTarget.Library, called, null, []);
        return extensions.FindAll(e => IsSame(type, e.Method.ParameterList.Parameters[0].Type!)) is [var extension]
            ? new CallInfo(CallTarget.Own, called, extension.Type, [extension.Method])
            : new CallInfo(CallTarget.Unknown, called, null, []);
    }

    private bool IsSame(KnownType type, TypeSyntax other) =>
        type.Own is { } own ? Resolve(other)?.Own == own : type.Syntax!.ToString().TrimEnd('?') == other.ToString().TrimEnd('?');

    /// <summary>The value or type in front of a member, also with <c>?.</c>, and the member; null when there is none.</summary>
    public static (ExpressionSyntax Receiver, SimpleNameSyntax Member)? ReceiverOf(ExpressionSyntax expression) => CodeText.Bare(expression) switch
    {
        MemberAccessExpressionSyntax member => (member.Expression, member.Name),
        MemberBindingExpressionSyntax binding when binding.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault(c => c.WhenNotNull.Span.Contains(binding.Span)) is { } access => (access.Expression, binding.Name),
        _ => null,
    };

    /// <summary>Whether a call of the method can run another one: that of a class which implements or overrides it.</summary>
    public bool CanBeReplaced(SyntaxNode method) => method is MethodDeclarationSyntax declared
        && (declared.Parent is InterfaceDeclarationSyntax || declared.Modifiers.Any(SyntaxKind.AbstractKeyword)
            || (declared.Modifiers.Any(m => m.Kind() is SyntaxKind.VirtualKeyword or SyntaxKind.OverrideKeyword) && _overrides.TryGetValue(declared.Identifier.ValueText, out var overrides)
                && overrides.Exists(o => o != declared && o.ParameterList.Parameters.Count == declared.ParameterList.Parameters.Count)));

    /// <summary>Whether the method can run in the place of one of an interface or base class: not a static or private one.</summary>
    public static bool CanReplace(SyntaxNode method) => method is MethodDeclarationSyntax declared && !declared.Modifiers.Any(SyntaxKind.StaticKeyword)
        && (declared.ExplicitInterfaceSpecifier is not null || declared.Parent is InterfaceDeclarationSyntax || declared.Modifiers.Any(m => m.Kind() is SyntaxKind.PublicKeyword or SyntaxKind.ProtectedKeyword or SyntaxKind.InternalKeyword));

    public bool IsExtension(string name) => _extensions.ContainsKey(name);

    /// <summary>The parameter that gets an argument; null when that is not certain.</summary>
    public static ParameterSyntax? ParameterOf(IReadOnlyList<SyntaxNode> methods, ArgumentListSyntax list, ArgumentSyntax argument)
    {
        if (list.Arguments.Any(a => a.NameColon is not null))
            return null;
        var fitting = methods.Select(ParametersOf).OfType<ParameterListSyntax>().Where(p => p.Parameters.Count == list.Arguments.Count).ToList();
        return fitting is [var one] ? one.Parameters[list.Arguments.IndexOf(argument)] : null;
    }

    public static ParameterListSyntax? ParametersOf(SyntaxNode method) => method switch
    {
        BaseMethodDeclarationSyntax declared => declared.ParameterList,
        LocalFunctionStatementSyntax function => function.ParameterList,
        _ => null,
    };

    // ── Members ──────────────────────────────────────────────────────────────

    /// <summary><c>Type.Member</c> of the code, without the namespace. A constructor has the name of its type.</summary>
    public string MemberOf(SyntaxNode at)
    {
        string? member = null;
        BaseTypeDeclarationSyntax? type = null;
        foreach (var node in at.AncestorsAndSelf())
        {
            if (node is BaseTypeDeclarationSyntax around)
            {
                type = around;
                break;
            }
            member = node switch
            {
                MethodDeclarationSyntax method => NameOf(method),
                PropertyDeclarationSyntax property => property.Identifier.ValueText,
                EventDeclarationSyntax @event => @event.Identifier.ValueText,
                EnumMemberDeclarationSyntax value => value.Identifier.ValueText,
                VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax } field => field.Identifier.ValueText,
                IndexerDeclarationSyntax => "this[]",
                OperatorDeclarationSyntax @operator => $"operator {@operator.OperatorToken.ValueText}",
                ConversionOperatorDeclarationSyntax conversion => $"operator {conversion.Type}",
                DestructorDeclarationSyntax destructor => $"~{destructor.Identifier.ValueText}",
                _ => member,
            };
        }
        if (type is null)
            return "Program.Main"; // Statements outside of a type.
        var path = _byNode[type].FullName;
        var space = FileNames.NamespaceOf(type);
        path = space.Length == 0 ? path : path[(space.Length + 1)..];
        return $"{path}.{member ?? type.Identifier.ValueText}";
    }

    /// <summary>ILSpy writes the method that the compiler makes of statements outside of a type as a normal one.</summary>
    public static bool IsTopLevelMain(MethodDeclarationSyntax method) => method.Identifier.ValueText is "_003CMain_003E_0024";

    public static string NameOf(MethodDeclarationSyntax method) => IsTopLevelMain(method) ? "Main" : method.Identifier.ValueText;

    private void AddType(CSharpFile file, BaseTypeDeclarationSyntax node)
    {
        var name = node.Identifier.ValueText;
        var around = node.Parent is BaseTypeDeclarationSyntax outer ? _byNode[outer].FullName : FileNames.NamespaceOf(node);
        var fullName = around.Length == 0 ? name : $"{around}.{name}";
        var arity = (node as TypeDeclarationSyntax)?.Arity ?? 0;
        if (!_byName.TryGetValue(name, out var named))
            _byName[name] = named = [];
        var type = named.Find(t => t.FullName == fullName && t.Arity == arity && t.Assembly == file.Evidence.Assembly);
        if (type is null)
            named.Add(type = new SourceType(fullName, arity, file.Evidence.Assembly));
        type.Parts.Add((file, node));
        _byNode[node] = type;
        if (node is not TypeDeclarationSyntax declaration)
            return;

        foreach (var parameter in declaration.ParameterList?.Parameters ?? [])
            AddMember(parameter.Identifier.ValueText, parameter);
        foreach (var member in declaration.Members)
        {
            switch (member)
            {
                case MethodDeclarationSyntax method:
                    AddMember(method.Identifier.ValueText, method);
                    _methods.Add(method.Identifier.ValueText);
                    if (method.Modifiers.Any(SyntaxKind.OverrideKeyword))
                    {
                        if (!_overrides.TryGetValue(method.Identifier.ValueText, out var overrides))
                            _overrides[method.Identifier.ValueText] = overrides = [];
                        overrides.Add(method);
                    }
                    if (method.ParameterList.Parameters is [{ Type: not null } first, ..] && first.Modifiers.Any(SyntaxKind.ThisKeyword))
                    {
                        if (!_extensions.TryGetValue(method.Identifier.ValueText, out var types))
                            _extensions[method.Identifier.ValueText] = types = [];
                        types.Add((type, method));
                    }
                    break;
                case PropertyDeclarationSyntax property:
                    AddMember(property.Identifier.ValueText, property);
                    break;
                case BaseFieldDeclarationSyntax field:
                    foreach (var variable in field.Declaration.Variables)
                        AddMember(variable.Identifier.ValueText, variable);
                    break;
            }
        }

        void AddMember(string member, SyntaxNode declared)
        {
            if (!type.Members.TryGetValue(member, out var members))
                type.Members[member] = members = [];
            members.Add(declared);
        }
    }

    /// <summary>What one file imports, and the variables in it.</summary>
    private sealed class FileNames
    {
        private readonly Dictionary<string, string[]> _aliases = new(StringComparer.Ordinal);
        private readonly Lazy<Dictionary<SyntaxNode, Dictionary<string, LocalName>>> _locals;
        private readonly Dictionary<SyntaxNode, SyntaxNode?> _scopes = [];

        public FileNames(CSharpFile file)
        {
            Source = file;
            Assembly = file.Evidence.Assembly;
            _locals = new(() => FindLocals(file.Root));
            foreach (var directive in file.Root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>())
            {
                if (directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword))
                    HasStaticUsing = true;
                else if (directive.NamespaceOrType is { } space && PartsOf(space) is { Length: > 0 } parts)
                {
                    if (directive.Alias is { } alias)
                        _aliases[alias.Name.Identifier.ValueText] = parts;
                    else
                        Usings.Add(string.Join('.', parts));
                }
            }
        }

        public CSharpFile Source { get; }
        public string Assembly { get; }
        public HashSet<string> Usings { get; } = new(StringComparer.Ordinal);
        public bool HasStaticUsing { get; }

        public string[] Expand(string[] parts) => _aliases.TryGetValue(parts[0], out var target) ? [.. target, .. parts[1..]] : parts;

        public static string NamespaceOf(SyntaxNode node) =>
            string.Join('.', node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().SelectMany(n => PartsOf(n.Name)));

        public LocalName? In(SyntaxNode scope, string name) => _locals.Value.TryGetValue(scope, out var names) ? names.GetValueOrDefault(name) : null;

        /// <summary>The nearest node around this one that can have names of its own.</summary>
        public SyntaxNode? ScopeOf(SyntaxNode node)
        {
            // The way is kept, so that thousands of names inside each other are not walked through again for each one.
            var way = new List<SyntaxNode>();
            SyntaxNode? scope = null;
            for (var at = node; ; at = at.Parent)
            {
                if (_scopes.TryGetValue(at, out scope))
                    break;
                way.Add(at);
                if (at.Parent is null || IsScope(at.Parent))
                {
                    scope = at.Parent;
                    break;
                }
            }
            foreach (var passed in way)
                _scopes[passed] = scope;
            return scope;
        }

        private static bool IsScope(SyntaxNode node) => node is BlockSyntax or BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax
            or BaseTypeDeclarationSyntax or BasePropertyDeclarationSyntax or DelegateDeclarationSyntax or ForStatementSyntax or CommonForEachStatementSyntax or UsingStatementSyntax or FixedStatementSyntax
            or CatchClauseSyntax or SwitchStatementSyntax or SwitchExpressionArmSyntax or QueryExpressionSyntax or CompilationUnitSyntax;

        private Dictionary<SyntaxNode, Dictionary<string, LocalName>> FindLocals(CompilationUnitSyntax root)
        {
            var found = new Dictionary<SyntaxNode, Dictionary<string, LocalName>>();
            foreach (var node in root.DescendantNodes())
            {
                switch (node)
                {
                    case ParameterSyntax { Parent.Parent: not TypeDeclarationSyntax } parameter:
                        Add(ScopeOf(parameter), parameter.Identifier, new LocalName(parameter, parameter.Type, null));
                        break;
                    case TypeParameterSyntax parameter:
                        Add(ScopeOf(parameter), parameter.Identifier, new LocalName(parameter, null, null));
                        break;
                    case VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: not BaseFieldDeclarationSyntax } variable } declarator:
                        Add(ScopeOf(declarator), declarator.Identifier, new LocalName(declarator, variable.Type, declarator.Initializer?.Value));
                        break;
                    case ForEachStatementSyntax each:
                        Add(each, each.Identifier, new LocalName(each, each.Type, null));
                        break;
                    case CatchDeclarationSyntax caught:
                        Add(ScopeOf(caught), caught.Identifier, new LocalName(caught, caught.Type, null));
                        break;
                    case SingleVariableDesignationSyntax designation:
                        Add(ScopeOf(designation), designation.Identifier, new LocalName(designation, designation.Parent switch
                        {
                            DeclarationPatternSyntax pattern => pattern.Type,
                            DeclarationExpressionSyntax declaration => declaration.Type,
                            RecursivePatternSyntax pattern => pattern.Type,
                            _ => null,
                        }, null));
                        break;
                    case LocalFunctionStatementSyntax function:
                        Add(ScopeOf(function), function.Identifier, new LocalName(function, null, null));
                        break;
                    case FromClauseSyntax from:
                        Add(ScopeOf(from), from.Identifier, new LocalName(from, from.Type, null));
                        break;
                    case JoinClauseSyntax join:
                        Add(ScopeOf(join), join.Identifier, new LocalName(join, join.Type, null));
                        break;
                    case JoinIntoClauseSyntax or LetClauseSyntax or QueryContinuationSyntax:
                        Add(ScopeOf(node), node.ChildTokens().First(t => t.IsKind(SyntaxKind.IdentifierToken)), new LocalName(node, null, null));
                        break;
                }
            }
            return found;

            void Add(SyntaxNode? scope, SyntaxToken name, LocalName local)
            {
                if (scope is null || name.ValueText.Length == 0)
                    return;
                if (!found.TryGetValue(scope, out var names))
                    found[scope] = names = new(StringComparer.Ordinal);
                // The same name twice is possible in damaged code, or in two patterns; then its type is not known.
                if (!names.TryAdd(name.ValueText, local))
                    names[name.ValueText] = new LocalName(local.Node, null, null);
            }
        }
    }
}
