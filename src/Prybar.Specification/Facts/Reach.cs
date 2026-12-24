using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Prybar.Specification.Facts;

/// <summary>
/// Which members the program can get to from its entry point. In doubt a member counts as reached, so that nothing is
/// called unused that may be used. What only an event, a timer or a library calls is told apart, because nothing shows
/// whether they do.
/// </summary>
internal sealed class Reach
{
    /// <summary>The first words of each limitation, by which a document finds it.</summary>
    private const string NotReached = "Nothing was found that leads from ";
    private const string StartedByOthers = "Only code that something else starts, such as an event, a timer or a library, ";
    private const string NotEstablished = "Whether the program gets to the code that ";

    private const int ShownMembers = 5;

    private enum Level
    {
        None,
        Later,
        Now,
    }

    /// <summary>With these, a program can call a method whose name is a value.</summary>
    private static readonly HashSet<string> Reflecting =
        ["Activator", "InvokeMember", "GetMethod", "GetMethods", "GetRuntimeMethod", "GetRuntimeMethods", "GetDeclaredMethod", "CreateInstance", "CreateInstanceFrom", "CreateDelegate", "DynamicInvoke", "MakeGenericMethod"];

    /// <summary>What C# itself calls, or nearly every library.</summary>
    private static readonly HashSet<string> CalledByTheLanguage =
        ["Dispose", "DisposeAsync", "GetEnumerator", "GetAsyncEnumerator", "MoveNext", "MoveNextAsync", "Current", "Add", "Deconstruct", "GetAwaiter", "ToString", "Equals", "GetHashCode", "CompareTo", "Compare"];

    private readonly SourceTypes _types;
    private readonly Dictionary<SyntaxNode, Level> _members = [];
    private readonly Dictionary<SourceType, Level> _reachedTypes = [];
    private readonly Queue<(SyntaxNode Member, Level Level)> _open = new();
    private readonly ILookup<string, SyntaxNode> _byName;
    private readonly string _entry = "";
    private string? _undecided;

    public Reach(SourceTypes types, string? entryType, string? entryAssembly)
    {
        _types = types;
        _byName = types.All.SelectMany(t => t.Members.SelectMany(m => m.Value.Select(n => (Name: m.Key, Node: n)))).ToLookup(m => m.Name, m => m.Node, StringComparer.Ordinal);
        var entries = EntryPointFacts.Find(types, entryType, entryAssembly);
        if (entries is not [var entry])
        {
            _undecided = entries.Count == 0 ? "no entry point was found" : "there are several possible entry points";
            HasEntry = false;
            return;
        }
        HasEntry = true;
        _entry = entry.Subject;
        if (types.Files.Any(f => f.HasGaps))
            _undecided = "a part of the source is hidden or cannot be parsed";
        foreach (var start in entry.Method is null ? entry.Body : [entry.Method])
            AddMember(start, Level.Now);
        while (_open.TryDequeue(out var next))
        {
            if (_members[next.Member] == next.Level)
                Follow(next.Member, next.Level);
        }
    }

    public bool HasEntry { get; }

    /// <summary>What has to be known about the places that use something; null when the program gets to one of them.</summary>
    /// <param name="places">The code that uses it.</param>
    /// <param name="does">What this code does, such as "uses it".</param>
    public string? LimitOf(IReadOnlyList<SyntaxNode> places, string does)
    {
        if (!HasEntry || places.Count == 0)
            return null;
        var levels = places.Select(p => _members.GetValueOrDefault(UnitOf(p))).ToList();
        if (levels.Contains(Level.Now))
            return null;
        var names = places.Select(_types.MemberOf).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var members = string.Join(", ", names.Take(ShownMembers)) + (names.Count > ShownMembers ? $" and {names.Count - ShownMembers} more" : "");
        return levels.Contains(Level.Later) ? $"{StartedByOthers}{does}: {members}. Whether that happens was not established."
            : _undecided is null ? $"{NotReached}{_entry} to the code that {does}: {members}."
            : $"{NotEstablished}{does} was not established, because {_undecided}: {members}.";
    }

    /// <summary>Whether a limitation is about code that the program may never get to.</summary>
    public static bool IsLimit(string limitation) => limitation.StartsWith(NotReached, StringComparison.Ordinal) || limitation.StartsWith(StartedByOthers, StringComparison.Ordinal) || limitation.StartsWith(NotEstablished, StringComparison.Ordinal);

    /// <summary>Whether a limitation says that no way to the code was found. That is less than a proof that there is none.</summary>
    public static bool IsNotReached(string limitation) => limitation.StartsWith(NotReached, StringComparison.Ordinal);

    /// <summary>The member of a type around the code, or the statements outside of a type.</summary>
    internal static SyntaxNode UnitOf(SyntaxNode at) => at.AncestorsAndSelf().First(n => n is CompilationUnitSyntax || n is MemberDeclarationSyntax && n.Parent is BaseTypeDeclarationSyntax or CompilationUnitSyntax or BaseNamespaceDeclarationSyntax);

    private void AddMember(SyntaxNode node, Level level)
    {
        var member = UnitOf(node);
        if (_members.GetValueOrDefault(member) >= level)
            return;
        _members[member] = level;
        _open.Enqueue((member, level));
        if (_types.TypeAround(member) is { } type)
            AddType(type, level);
    }

    private void AddType(SourceType type, Level level)
    {
        if (_reachedTypes.GetValueOrDefault(type) >= level)
            return;
        _reachedTypes[type] = level;
        var hasLibraryBase = _types.WithBases(type).SelectMany(_types.BasesOf).Any(b => b.Own is null);
        foreach (var member in type.Parts.SelectMany(p => (p.Node as TypeDeclarationSyntax)?.Members ?? []))
        {
            var runsWithType = member switch
            {
                ConstructorDeclarationSyntax or DestructorDeclarationSyntax or OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax or IndexerDeclarationSyntax or BaseFieldDeclarationSyntax => true,
                PropertyDeclarationSyntax { Initializer: not null } => true,
                _ => CalledByTheLanguage.Contains(NameOf(member)),
            };
            if (runsWithType)
                AddMember(member, level);
            else if (hasLibraryBase && (member.Modifiers.Any(SyntaxKind.OverrideKeyword) || SourceTypes.CanReplace(member)))
                AddMember(member, Level.Later);
        }
        foreach (var other in _types.BasesOf(type).Select(b => b.Own).OfType<SourceType>())
            AddType(other, level);
    }

    private void Follow(SyntaxNode member, Level level)
    {
        foreach (var name in member.DescendantNodes(n => n is not AttributeListSyntax).OfType<SimpleNameSyntax>())
        {
            var text = name.Identifier.ValueText;
            if (Reflecting.Contains(text) || text == "dynamic")
                _undecided ??= "the program can also call code by a name that is a value (reflection)";
            var here = level == Level.Now && !IsStartedLater(name, member) ? Level.Now : Level.Later;
            ExpressionSyntax whole = name.Parent is MemberAccessExpressionSyntax access && access.Name == name ? access : name.Parent is MemberBindingExpressionSyntax binding ? binding : name;
            if (whole.Parent is InvocationExpressionSyntax call && call.Expression == whole)
            {
                var info = _types.CallOf(call);
                if (info.Target == CallTarget.Own)
                    AddAll(info.Methods, here);
                else if (info.Target == CallTarget.Unknown || HasMemberWithValue(whole, text))
                    AddAll(_byName[text], here);
                continue;
            }
            if (whole is TypeSyntax or MemberAccessExpressionSyntax && _types.Find(text, name) is not { Local: not null })
                AddNamedType(name, here);

            // A method that is named and not called is passed on, and is called later or by a library.
            foreach (var known in MembersNamed(whole, text))
                AddAll([known], known is MethodDeclarationSyntax && !IsCalledAtOnce(whole) ? Level.Later : here);
        }
    }

    /// <summary>A property or field with this name can hold what is called.</summary>
    private bool HasMemberWithValue(ExpressionSyntax whole, string name) => MembersNamed(whole, name).Any(m => m is not MethodDeclarationSyntax);

    private IEnumerable<SyntaxNode> MembersNamed(ExpressionSyntax whole, string name)
    {
        if (!_byName.Contains(name))
            return [];
        if (SourceTypes.ReceiverOf(whole) is var (receiver, _))
        {
            var type = _types.TypeOf(receiver);
            return type is null ? _byName[name] : type.Own is { } own ? _types.FindMember(own, name)?.Members ?? [] : [];
        }
        // In an initializer the name belongs to the new object, whose type the syntax does not always show.
        if (whole.Parent is AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } set && set.Left == whole || whole.Parent is NameColonSyntax or NameEqualsSyntax)
            return _byName[name];
        return _types.Find(name, whole) is { } thing ? thing.Members : [];
    }

    private void AddNamedType(SimpleNameSyntax name, Level level)
    {
        // The name with everything before it, such as Shop.Data.Order.
        SyntaxNode whole = name;
        while (whole.Parent is QualifiedNameSyntax qualified && qualified.Right == whole || whole.Parent is AliasQualifiedNameSyntax alias && alias.Name == whole)
            whole = whole.Parent;
        if (whole is TypeSyntax type && _types.Resolve(type)?.Own is { } own)
            AddType(own, level);
        else if (name.Parent is MemberAccessExpressionSyntax member && member.Name == name && _types.TypeOf(member)?.Own is { } inner)
            AddType(inner, level);
    }

    private void AddAll(IEnumerable<SyntaxNode> members, Level level)
    {
        foreach (var member in members)
        {
            if (member is ParameterSyntax || UnitOf(member) is CompilationUnitSyntax)
                continue;
            AddMember(member, level);
            if (!_types.CanBeReplaced(member) && member.Parent is not InterfaceDeclarationSyntax && (member as MemberDeclarationSyntax)?.Modifiers.Any(SyntaxKind.AbstractKeyword) != true)
                continue;
            foreach (var other in _byName[NameOf(member)])
                AddMember(other, level);
        }
    }

    private static string NameOf(SyntaxNode member) => member switch
    {
        MethodDeclarationSyntax method => method.Identifier.ValueText,
        PropertyDeclarationSyntax property => property.Identifier.ValueText,
        _ => "",
    };

    /// <summary>Whether the code stands in a function without a name that is stored or given to something that can call it at any time.</summary>
    private static bool IsStartedLater(SyntaxNode at, SyntaxNode member) =>
        at.Ancestors().TakeWhile(a => a != member).OfType<AnonymousFunctionExpressionSyntax>().Any(f => !IsCalledAtOnce(f));

    /// <summary>Whether a function is given to a method that calls it before it comes back, such as those of LINQ.</summary>
    private static bool IsCalledAtOnce(ExpressionSyntax function)
    {
        SyntaxNode value = function;
        while (value.Parent is ParenthesizedExpressionSyntax or CastExpressionSyntax)
            value = value.Parent;
        return value.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax call } }
            && (SourceTypes.ReceiverOf(call.Expression)?.Member ?? call.Expression) is SimpleNameSyntax { Identifier.ValueText: var name } && (DataFacts.Reading.Contains(name) || name is "ForEach" or "ConvertAll" or "FindAll" or "Exists" or "Find" or "RemoveAll" or "Sort");
    }
}
