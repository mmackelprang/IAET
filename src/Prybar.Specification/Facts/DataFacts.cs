using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Prybar.Specification.Facts;

/// <summary>
/// Reads which tables, procedures and SQL texts a program has, and whether it uses them, from the attributes of LINQ to SQL
/// and the calls in the source.
/// </summary>
internal static partial class DataFacts
{
    /// <summary>The last part of the value of a table or procedure for which no use was found.</summary>
    internal const string OnlyMapped = "only mapped";

    /// <summary>The same, when a text of the program has its name. It can be SQL that uses it, or only a message.</summary>
    internal const string NamedInText = "mapped, and named in a text";
    internal const string TextLimit = "A text of the program, such as SQL or a message, has its name too, so there can be another use.";
    internal const string NoParameters = "no parameters";

    internal const string ReadLimit = "Changes to rows that were read are not recognized.";
    internal const string GapLimit = "A part of the source is hidden or cannot be parsed, so another use can be missing.";
    internal const string FunctionLimit = "It is a function of the database, not a procedure.";
    internal const string SyntaxNote = "Whether the program uses a table or procedure was read from the syntax of its source only. Uses through reflection, and what a procedure does to a table, are not seen.";

    internal const string Mapping = "System.Data.Linq.Mapping";
    internal const string Linq = "System.Data.Linq";

    /// <summary>What LINQ does with rows. Another method of a library can also change them.</summary>
    internal static readonly HashSet<string> Reading =
    [
        "Aggregate", "All", "Any", "AsEnumerable", "AsQueryable", "Average", "Cast", "Concat", "Contains", "Count", "DefaultIfEmpty", "Distinct", "ElementAt", "ElementAtOrDefault",
        "Except", "First", "FirstOrDefault", "GetEnumerator", "GroupBy", "GroupJoin", "Intersect", "Join", "Last", "LastOrDefault", "LongCount", "Max", "Min", "OfType", "OrderBy", "OrderByDescending",
        "Reverse", "Select", "SelectMany", "SequenceEqual", "Single", "SingleOrDefault", "Skip", "SkipWhile", "Sum", "Take", "TakeWhile", "ToArray", "ToDictionary", "ToHashSet", "ToList", "ToLookup",
        "Union", "Where", "Zip",
    ];

    /// <param name="files">The source of all assemblies of the program.</param>
    /// <param name="entryType">The type with the entry point, as in the source; null when it is not known.</param>
    /// <param name="entryAssembly">The assembly of the program itself; null when it is not known.</param>
    public static FoundFacts Extract(IReadOnlyList<CSharpFile> files, string? entryType = null, string? entryAssembly = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        return SourceDepth.WithLargeStack(() => Read(files, entryType, entryAssembly));
    }

    private static FoundFacts Read(IReadOnlyList<CSharpFile> files, string? entryType, string? entryAssembly)
    {
        var facts = new FactList();
        var types = new SourceTypes(files);
        facts.NoteDamage(files);
        new Run(types, facts, new Lazy<Reach>(() => new Reach(types, entryType, entryAssembly))).Extract();
        SqlTexts.Extract(types, facts);
        return facts.ToFacts();
    }

    /// <summary>What the program does with a table or procedure. "Maybe" is a use that the syntax does not show for certain.</summary>
    [Flags]
    private enum Use
    {
        None = 0,
        Read = 1,
        Written = 2,
        MaybeRead = 4,
        MaybeWritten = 8,
        Maybe = MaybeRead | MaybeWritten,
    }

    /// <summary>A place whose text is a part of a value.</summary>
    private readonly record struct Place(CSharpFile File, TextSpan Span);

    /// <summary>A class or method with an attribute that maps it.</summary>
    private sealed record Mapped(string Name, SourceType Type, CSharpFile File, AttributeSyntax Attribute, bool NameIsGiven);

    private sealed partial class Run(SourceTypes types, FactList facts, Lazy<Reach> reach)
    {
        private readonly Dictionary<SourceType, Mapped> _tables = [];
        private readonly List<(Mapped Mapped, MethodDeclarationSyntax Method)> _procedures = [];
        private readonly Dictionary<string, Use> _uses = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Where the code uses it for certain.</summary>
        private readonly Dictionary<string, List<(SyntaxNode At, Use Use)>> _places = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _inTexts = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The members that give a table, by their names, with the class of its rows.</summary>
        private readonly Dictionary<string, List<TypeSyntax>> _tableMembers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<SourceType>> _associations = new(StringComparer.Ordinal);
        private ILookup<string, (Mapped Mapped, MethodDeclarationSyntax Method)> _procedureMethods = null!;
        private ILookup<string, (FactKind Kind, string Name)> _byBareName = null!;
        private bool _hasGaps;

        /// <summary>For every table, because the code does not say which one it uses.</summary>
        private Use _useOfAny;

        public void Extract()
        {
            foreach (var type in types.All)
                FindMapped(type);
            if (_tables.Count == 0 && _procedures.Count == 0)
                return;

            _hasGaps = types.Files.Any(f => f.HasGaps);
            _procedureMethods = _procedures.ToLookup(p => p.Method.Identifier.ValueText, StringComparer.Ordinal);
            _byBareName = _tables.Values.Select(t => (Kind: FactKind.Table, t.Name)).Concat(_procedures.Select(p => (Kind: FactKind.Procedure, p.Mapped.Name))).ToLookup(m => BareName(m.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var type in types.All)
                FindMembers(type);
            foreach (var file in types.Files)
                FindUses(file);

            foreach (var table in _tables.Values)
                AddTable(table);
            foreach (var (procedure, method) in _procedures)
                AddProcedure(procedure, method);
            facts.Note(SyntaxNote);
            if (!reach.Value.HasEntry)
                facts.Note("Whether the program gets to the code that uses a table or procedure was not established, because it has no single entry point.");
        }

        // ── Mapping ──────────────────────────────────────────────────────────

        private void FindMapped(SourceType type)
        {
            foreach (var (file, node) in type.Parts)
            {
                if (node is not TypeDeclarationSyntax declaration)
                    continue;
                if (Find(declaration.AttributeLists, "Table") is { } attribute)
                {
                    var (name, isGiven) = NameOf(attribute, node.Identifier.ValueText);
                    if (name is null)
                        facts.Note($"The table of the class {type.Name} was left out: its name cannot be read.");
                    else
                        _tables[type] = new Mapped(name, type, file, attribute, isGiven);
                }
                foreach (var method in declaration.Members.OfType<MethodDeclarationSyntax>())
                {
                    if (Find(method.AttributeLists, "Function") is not { } function)
                        continue;
                    var (name, isGiven) = NameOf(function, method.Identifier.ValueText);
                    if (name is null)
                        facts.Note($"The procedure of the method {type.Name}.{method.Identifier.ValueText} was left out: its name cannot be read.");
                    else
                        _procedures.Add((new Mapped(name, type, file, function, isGiven), method));
                }
            }
        }

        private AttributeSyntax? Find(SyntaxList<AttributeListSyntax> lists, string name) =>
            lists.Where(l => l.Target is null).SelectMany(l => l.Attributes).FirstOrDefault(a => types.IsLibraryAttribute(a.Name, name, Mapping));

        /// <summary>Null when the name is there and is not a plain text.</summary>
        private static (string? Name, bool IsGiven) NameOf(AttributeSyntax attribute, string otherwise)
        {
            if (Argument(attribute, "Name") is not { } argument)
                return attribute.ContainsDiagnostics ? (null, false) : (otherwise, false);
            return (CodeText.Literal(argument) is { Length: > 0 } name ? name : null, true);
        }

        private static ExpressionSyntax? Argument(AttributeSyntax attribute, string name) =>
            attribute.ArgumentList?.Arguments.FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == name)?.Expression;

        private static string? TextOf(AttributeSyntax attribute, string name)
        {
            if (Argument(attribute, name) is not { } argument)
                return null;
            return CodeText.Literal(argument) ?? throw new InvalidDataException($"{name} in one of its attributes is not a plain text");
        }

        private static bool? FlagOf(AttributeSyntax attribute, string name) => Argument(attribute, name) switch
        {
            null => null,
            LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.TrueLiteralExpression) => true,
            LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.FalseLiteralExpression) => false,
            _ => throw new InvalidDataException($"{name} in one of its attributes is not true or false"),
        };

        // ── Values ───────────────────────────────────────────────────────────

        private void AddTable(Mapped table)
        {
            Add(FactKind.Table, "table", table, () =>
            {
                var places = new List<Place> { new(table.File, table.Attribute.Span) };
                CheckIsWhole(table.Type);
                if (!table.NameIsGiven)
                    places.AddRange(table.Type.Parts.Select(p => new Place(p.File, p.Node.Identifier.Span)));
                var columns = new List<string>();
                var names = new Dictionary<string, string>(StringComparer.Ordinal);
                var keys = new List<AttributeSyntax>();
                foreach (var mapped in MembersOf(table.Type))
                {
                    var (file, member, attributes, _, name) = mapped;
                    if (attributes.ContainsDiagnostics())
                        throw new InvalidDataException("a part of it cannot be parsed");
                    if (Find(attributes, "Association") is { } association && FlagOf(association, "IsForeignKey") == true)
                    {
                        keys.Add(association);
                        places.Add(PlaceOf(file, association, member, name));
                    }
                    if (ColumnOf(mapped, places, isResult: false) is not var (columnName, column))
                        continue;
                    names[name.ValueText] = columnName;
                    columns.Add(column);
                }
                if (columns.Count == 0)
                    throw new InvalidDataException("no columns were found");

                foreach (var association in keys)
                {
                    var member = association.Parent!.Parent!;
                    var target = TargetOf(member) is { } type ? _tables.GetValueOrDefault(type) : null;
                    if (target is null || TextOf(association, "ThisKey") is not { Length: > 0 } thisKey)
                        throw new InvalidDataException("one of its foreign keys cannot be followed");
                    places.Add(new Place(target.File, target.Attribute.Span));
                    var by = thisKey.Split(',', StringSplitOptions.TrimEntries).Select(k => names.GetValueOrDefault(k) ?? throw new InvalidDataException("one of its foreign keys names a member that is not a column"));
                    columns.Add($"-> {target.Name} by {string.Join(", ", by)}");
                }
                return (columns, places);
            }, use => use switch
            {
                Use.None => OnlyMapped,
                Use.Read => "read",
                Use.Written => "written",
                _ => "read, written",
            }, []);
        }

        /// <summary>The name of a column and all that its attribute says; null when the member is none.</summary>
        /// <param name="mapped">The member.</param>
        /// <param name="places">Receives the lines that were read.</param>
        /// <param name="isResult">Of rows that a procedure gives back. A computed column has no name there, and one of a table always has one.</param>
        private (string Name, string Text)? ColumnOf(MappedMember mapped, List<Place> places, bool isResult)
        {
            var (file, member, attributes, declared, name) = mapped;
            if (Find(attributes, "Column") is not { } column)
                return null;
            places.Add(PlaceOf(file, column, member, name));
            var stated = TextOf(column, "Name");
            var columnName = stated is { Length: > 0 } ? stated : stated is not null && isResult ? NoName(name.ValueText) : name.ValueText;
            var type = TextOf(column, "DbType") is { Length: > 0 } dbType ? dbType : $"(C# {declared})";
            if (FlagOf(column, "CanBeNull") == false && !type.Contains("NOT NULL", StringComparison.OrdinalIgnoreCase))
                type += " (CanBeNull = false)";
            return (columnName, $"{columnName} {type}{(FlagOf(column, "IsPrimaryKey") == true ? " key" : "")}");
        }

        private void AddProcedure(Mapped procedure, MethodDeclarationSyntax method)
        {
            var isFunction = IsFunction(procedure.Attribute);
            var (results, limit) = ResultsOf(procedure.File, method, isFunction);
            Add(FactKind.Procedure, "procedure", procedure, () =>
            {
                var places = new List<Place> { new(procedure.File, TextSpan.FromBounds(procedure.Attribute.SpanStart, method.ParameterList.Span.End)) };
                if (method.AttributeLists.ContainsDiagnostics() || method.ParameterList.ContainsDiagnostics)
                    throw new InvalidDataException("a part of it cannot be parsed");
                var parameters = method.ParameterList.Parameters.Select(p =>
                {
                    var attribute = Find(p.AttributeLists, "Parameter");
                    var name = attribute is null ? null : TextOf(attribute, "Name");
                    var type = attribute is null ? null : TextOf(attribute, "DbType");
                    var direction = p.Modifiers.Any(SyntaxKind.OutKeyword) ? "out" : p.Modifiers.Any(SyntaxKind.RefKeyword) ? "in/out" : "in";
                    return $"{(name is { Length: > 0 } ? name : p.Identifier.ValueText)} {(type is { Length: > 0 } ? type : $"(C# {p.Type})")} {direction}";
                }).ToList();
                return ([.. parameters.Count > 0 ? parameters : [NoParameters], .. results], places);
            }, use => use == Use.None ? OnlyMapped : "called", [.. isFunction ? [FunctionLimit] : (string[])[], .. limit is null ? [] : (string[])[limit]]);
        }

        private static bool IsFunction(AttributeSyntax attribute) => Argument(attribute, "IsComposable") is { } value && !value.IsKind(SyntaxKind.FalseLiteralExpression);

        private void Add(FactKind kind, string what, Mapped mapped, Func<(List<string> Parts, List<Place> Places)> read, Func<Use, string> name, IReadOnlyList<string> limitations)
        {
            string? reason;
            try
            {
                var (parts, places) = read();
                var use = _uses.GetValueOrDefault(Key(kind, mapped.Name)) | (kind == FactKind.Table ? _useOfAny : Use.None);
                var certain = use & (Use.Read | Use.Written);
                var possible = certain | (use.HasFlag(Use.MaybeRead) ? Use.Read : 0) | (use.HasFlag(Use.MaybeWritten) ? Use.Written : 0);
                var key = Key(kind, mapped.Name);
                var isInText = _inTexts.Contains(key);
                parts.Add(certain == Use.None && isInText ? NamedInText : name(certain));
                var value = FactParts.Join(parts);

                reason = places.Exists(p => p.File.IsChanged(p.Span)) || FactList.HasMark(value) || FactList.HasMark(mapped.Name) ? "a value in its lines is hidden"
                    : name(possible) != name(certain) ? "the syntax does not show for certain whether the program uses it, or how"
                    : certain == Use.None && _hasGaps ? "no use was found, but a part of the source is hidden or cannot be parsed"
                    : null;
                if (reason is null)
                {
                    IEnumerable<string> limits = [.. limitations, .. certain == Use.Read && kind == FactKind.Table ? [ReadLimit] : (string[])[], .. isInText ? [TextLimit] : (string[])[], .. _hasGaps ? [GapLimit] : (string[])[], .. ReachOf(_places.GetValueOrDefault(key) ?? [])];
                    facts.AddKnown(mapped.File, kind, mapped.Name, value, mapped.Attribute.Span, [.. limits]);
                    return;
                }
            }
            catch (InvalidDataException ex)
            {
                reason = ex.Message;
            }
            facts.Note($"The {what} {mapped.Name} was left out: {reason}.");
        }

        /// <summary>What is said about code that the program may never get to. A table that is read for certain can be changed only in such code.</summary>
        private IEnumerable<string> ReachOf(List<(SyntaxNode At, Use Use)> places)
        {
            if (reach.Value.LimitOf([.. places.Select(p => p.At)], "uses it") is { } none)
                return [none];
            return reach.Value.LimitOf([.. places.Where(p => p.Use.HasFlag(Use.Written)).Select(p => p.At)], "changes it") is { } noChange ? [noChange] : [];
        }

        /// <summary>Throws when a column could be somewhere else or be hidden.</summary>
        private void CheckIsWhole(SourceType type)
        {
            foreach (var (file, node) in type.Parts)
            {
                if (node.ContainsDiagnostics)
                    throw new InvalidDataException("a part of it cannot be parsed");
                if (file.HasHiddenLines(node.Span))
                    throw new InvalidDataException("a value in its lines is hidden");
                if (Find(node.AttributeLists, "InheritanceMapping") is not null)
                    throw new InvalidDataException("it is mapped to several classes");
            }
            if (types.HasLibraryBase(type) || types.BasesOf(type).Any(b => b.Own is { IsInterface: false }))
                throw new InvalidDataException("its class derives from another one, which can have columns too");
        }

        private static Place PlaceOf(CSharpFile file, AttributeSyntax attribute, MemberDeclarationSyntax member, SyntaxToken name) =>
            new(file, TextSpan.FromBounds(Math.Min(attribute.SpanStart, member.SpanStart), name.Span.End));

        /// <summary>A property or field, which can be mapped to a column.</summary>
        private readonly record struct MappedMember(CSharpFile File, MemberDeclarationSyntax Member, SyntaxList<AttributeListSyntax> Attributes, TypeSyntax Type, SyntaxToken Name);

        private static IEnumerable<MappedMember> MembersOf(SourceType type)
        {
            foreach (var (file, node) in type.Parts)
            {
                foreach (var member in (node as TypeDeclarationSyntax)?.Members ?? [])
                {
                    if (member is PropertyDeclarationSyntax property)
                        yield return new(file, member, property.AttributeLists, property.Type, property.Identifier);
                    else if (member is FieldDeclarationSyntax { Declaration: { Variables: [var variable] } declaration })
                        yield return new(file, member, member.AttributeLists, declaration.Type, variable.Identifier);
                }
            }
        }

        /// <summary>The class at the other end of an association.</summary>
        private SourceType? TargetOf(SyntaxNode member)
        {
            var type = member switch
            {
                PropertyDeclarationSyntax property => property.Type,
                FieldDeclarationSyntax field => field.Declaration.Type,
                _ => null,
            };
            if (type is null || types.Resolve(type) is not { } known)
                return null;
            return known.Own ?? (known.Name is "EntityRef" or "EntitySet" && SourceTypes.LastPart(type) is GenericNameSyntax { Arity: 1 } generic ? types.Resolve(generic.TypeArgumentList.Arguments[0])?.Own : null);
        }

        // ── Uses ─────────────────────────────────────────────────────────────

        private void FindMembers(SourceType type)
        {
            foreach (var (name, members) in type.Members)
            {
                foreach (var member in members)
                {
                    if (SourceTypes.DeclaredType(member) is not { } declared || !IsTable(declared, out var row))
                        continue;
                    if (!_tableMembers.TryGetValue(name, out var rows))
                        _tableMembers[name] = rows = [];
                    rows.Add(row!);
                }
            }
            if (!_tables.ContainsKey(type))
                return;
            foreach (var (_, member, attributes, _, name) in MembersOf(type))
            {
                if (Find(attributes, "Association") is null || TargetOf(member) is not { } target)
                    continue;
                if (!_associations.TryGetValue(name.ValueText, out var targets))
                    _associations[name.ValueText] = targets = [];
                targets.Add(target);
            }
        }

        private void FindUses(CSharpFile file)
        {
            foreach (var node in file.Root.DescendantNodes(n => n is not AttributeListSyntax and not BaseListSyntax and not UsingDirectiveSyntax))
            {
                switch (node)
                {
                    case SimpleNameSyntax name:
                        FindTableUse(file, name);
                        FindAssociationUse(name);
                        FindCall(file, name);
                        break;
                    case CastExpressionSyntax cast:
                        FindCast(cast.Type, cast.Expression);
                        break;
                    case BinaryExpressionSyntax { Right: TypeSyntax type } binary when binary.IsKind(SyntaxKind.AsExpression):
                        FindCast(type, binary.Left);
                        break;
                    case DeclarationPatternSyntax { Type: var type } when IsUntypedTable(type):
                        AddUse(row: (TypeSyntax?)null, Use.MaybeWritten, node);
                        break;
                    case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression):
                        FindInText(literal, literal.Token.ValueText);
                        break;
                    case InterpolatedStringTextSyntax text:
                        FindInText(text, text.TextToken.ValueText);
                        break;
                }
            }
        }

        /// <summary>A cast is how a table that was passed on as something else is changed.</summary>
        private void FindCast(TypeSyntax type, ExpressionSyntax value)
        {
            if (IsTable(type, out var row))
                AddUse(row, Use.MaybeWritten, value);
            else if (IsUntypedTable(type) && !IsTableValue(value, out _))
                AddUse(row: (TypeSyntax?)null, Use.MaybeWritten, value);
        }

        private bool IsUntypedTable(TypeSyntax type) => types.IsLibraryType(type is NullableTypeSyntax nullable ? nullable.ElementType : type, "ITable", Linq);

        private void FindTableUse(CSharpFile file, SimpleNameSyntax name)
        {
            if (ExpressionOf(name) is not { } expression)
                return;
            var text = name.Identifier.ValueText;
            var isGetTable = text == "GetTable" && expression is InvocationExpressionSyntax;
            TypeSyntax? row = null;
            if (isGetTable)
            {
                if (types.CallOf((InvocationExpressionSyntax)expression).Target == CallTarget.Own)
                {
                    isGetTable = false;
                }
                else if (name is GenericNameSyntax { Arity: 1 } generic)
                {
                    row = generic.TypeArgumentList.Arguments[0];
                }
                else
                {
                    // GetTable(typeof(Order)) gives a table without a type.
                    AddUse(((InvocationExpressionSyntax)expression).ArgumentList.Arguments is [{ Expression: TypeOfExpressionSyntax of }] ? of.Type : null, Use.Maybe, name);
                    return;
                }
            }
            if (!isGetTable)
            {
                var receiver = SourceTypes.ReceiverOf((expression as InvocationExpressionSyntax)?.Expression ?? expression);
                if (receiver is null && types.Find(text, name) is { Local: { } local })
                {
                    // Also a variable declared with var.
                    if (local.Type is not { IsVar: false } ? local.Value is null || !IsTableValue(local.Value, out row) : !IsTable(local.Type, out row))
                        return;
                }
                else if (!_tableMembers.TryGetValue(text, out var rows))
                {
                    return;
                }
                else if (types.TypeOf(expression) is { } type)
                {
                    if (type.Syntax is null || !IsTable(type.Syntax, out row))
                        return;
                }
                else
                {
                    // Without a known type in front of it, it can be the table or something else with this name.
                    if (receiver is not null && types.TypeOf(receiver.Value.Receiver) is null)
                        rows.ForEach(possible => AddUse(possible, Use.Maybe, name));
                    return;
                }
            }

            var use = UseOf(expression);
            var place = name.FirstAncestorOrSelf<MemberDeclarationSyntax>();
            var isGenerated = isGetTable && place is PropertyDeclarationSyntax property && IsTable(property.Type);
            if (isGenerated)
                return;
            // In the classes of the mapping a use can belong to what the tool of LINQ to SQL generates.
            if ((use & Use.Read) != 0 && types.TypeAround(name) is { } around && (_tables.ContainsKey(around) || types.DerivesFrom(around, "DataContext")))
                use = (use & ~Use.Read) | Use.MaybeRead;
            if (file.IsChanged(expression.Span))
                use = Uncertain(use);
            AddUse(row, use, name);
        }

        private bool IsTable(TypeSyntax type) => IsTable(type, out _);

        private bool IsTable(TypeSyntax type, out TypeSyntax? row)
        {
            row = SourceTypes.LastPart(type) is GenericNameSyntax { Arity: 1 } generic ? generic.TypeArgumentList.Arguments[0] : null;
            if (type is NullableTypeSyntax nullable)
                type = nullable.ElementType;
            return row is not null && types.IsLibraryType(type, "Table", Linq);
        }

        private bool IsTableValue(ExpressionSyntax value, out TypeSyntax? row)
        {
            row = null;
            value = CodeText.Bare(value);
            if (value is InvocationExpressionSyntax call && (SourceTypes.ReceiverOf(call.Expression)?.Member ?? call.Expression) is GenericNameSyntax { Identifier.ValueText: "GetTable", Arity: 1 } generic)
            {
                row = generic.TypeArgumentList.Arguments[0];
                return true;
            }
            return types.TypeOf(value) is { Syntax: { } type } && IsTable(type, out row);
        }

        /// <summary>The whole expression that a name is the last part of, with the call; null when the name is no value.</summary>
        private static ExpressionSyntax? ExpressionOf(SimpleNameSyntax name)
        {
            ExpressionSyntax expression = name;
            if (name.Parent is MemberAccessExpressionSyntax member && member.Name == name)
                expression = member;
            else if (name.Parent is MemberBindingExpressionSyntax binding)
                expression = binding;
            else if (name.Parent is QualifiedNameSyntax or TypeArgumentListSyntax or NameColonSyntax or NameEqualsSyntax or VariableDeclarationSyntax or ParameterSyntax or ObjectCreationExpressionSyntax or TypeOfExpressionSyntax or BaseTypeSyntax
                || (name.Parent is CastExpressionSyntax cast && cast.Type == name))
                return null;
            return expression.Parent is InvocationExpressionSyntax call && call.Expression == expression ? call : expression;
        }

        private Use UseOf(ExpressionSyntax table)
        {
            SyntaxNode value = table;
            while (value.Parent is ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression })
                value = value.Parent;
            // a?.shop_Orders.InsertOnSubmit(b) and shop_Orders?.InsertOnSubmit(b)
            var member = value.Parent switch
            {
                MemberAccessExpressionSyntax access when access.Expression == value => (ExpressionSyntax)access,
                ConditionalAccessExpressionSyntax conditional when conditional.Expression == value => conditional.WhenNotNull.DescendantNodesAndSelf().OfType<MemberBindingExpressionSyntax>().FirstOrDefault(),
                _ => null,
            };
            if (member is not null)
            {
                var name = ((member as MemberAccessExpressionSyntax)?.Name ?? ((MemberBindingExpressionSyntax)member).Name).Identifier.ValueText;
                var isCalled = member.Parent is InvocationExpressionSyntax call && call.Expression == member;
                return name switch
                {
                    "InsertOnSubmit" or "InsertAllOnSubmit" or "DeleteOnSubmit" or "DeleteAllOnSubmit" => isCalled ? Use.Written : Use.MaybeWritten,
                    "Attach" or "AttachAll" => Use.MaybeWritten,
                    "Context" or "IsReadOnly" or "ToString" or "GetType" or "GetHashCode" or "Equals" or "GetOriginalEntityState" or "GetModifiedMembers" => Use.None,
                    _ => Reading.Contains(name) && !types.IsExtension(name) ? Use.Read : Use.Maybe,
                };
            }
            return UseAt(value);
        }

        /// <summary>
        /// The use of a table that is stored or passed on. When its new place has the type of a table, the uses of that place
        /// are found by themselves. In a place that is not known here, anything can happen to it.
        /// </summary>
        private Use UseAt(SyntaxNode value)
        {
            switch (value.Parent)
            {
                case EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax variable } } initializer:
                    return !variable.Type.IsVar ? UseAs(variable.Type) : IsTableValue(initializer.Value, out _) ? Use.None : Use.Maybe;
                case ForEachStatementSyntax each when each.Expression == value:
                case FromClauseSyntax from when from.Expression == value:
                case JoinClauseSyntax join when join.InExpression == value:
                    return Use.Read;
                case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression }:
                case IsPatternExpressionSyntax { Pattern: ConstantPatternSyntax or UnaryPatternSyntax { Pattern: ConstantPatternSyntax } }:
                    return Use.None;
                case BinaryExpressionSyntax { Right: TypeSyntax type } binary when binary.IsKind(SyntaxKind.AsExpression):
                    return UseAs(type);
                case AssignmentExpressionSyntax assignment:
                    return assignment.Left == value ? Use.None : UseAs(types.TypeOf(assignment.Left)?.Syntax);
                case CastExpressionSyntax cast:
                    return UseAs(cast.Type);
                case ReturnStatementSyntax or ArrowExpressionClauseSyntax:
                    var member = value.Ancestors().First(a => a is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or MemberDeclarationSyntax);
                    return UseAs(SourceTypes.DeclaredType(member));
                case ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax call } list } argument:
                    var info = types.CallOf(call);
                    return info.Target == CallTarget.Library ? (Reading.Contains(info.Name) && SourceTypes.ReceiverOf(call.Expression) is not null ? Use.Read : Use.Maybe) : UseAs(info.Target == CallTarget.Own ? SourceTypes.ParameterOf(info.Methods, list, argument)?.Type : null);
                case ArgumentSyntax { Parent: ArgumentListSyntax { Parent: ObjectCreationExpressionSyntax creation } }:
                    return types.IsLibraryType(creation.Type, "List", "System.Collections.Generic") || types.IsLibraryType(creation.Type, "HashSet", "System.Collections.Generic") ? Use.Read : Use.Maybe;
                default:
                    return Use.Maybe;
            }
        }

        private Use UseAs(TypeSyntax? type) => type is null ? Use.Maybe
            : IsTable(type) ? Use.None
            : SourceTypes.LastPart(type)?.Identifier.ValueText is "IQueryable" or "IOrderedQueryable" or "IEnumerable" && types.Resolve(type) is { Own: null } ? Use.Read
            : Use.Maybe;

        private void FindAssociationUse(SimpleNameSyntax name)
        {
            if (!_associations.TryGetValue(name.Identifier.ValueText, out var targets) || ExpressionOf(name) is not { } expression || expression is InvocationExpressionSyntax)
                return;
            var isInitializer = name.Parent is AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } set && set.Left == name;
            var around = types.TypeAround(name);
            if (around is not null && _tables.ContainsKey(around))
            {
                // The generated code of the class keeps both ends of an association equal.
                var member = name.Ancestors().OfType<MemberDeclarationSyntax>().First();
                if ((member is MethodDeclarationSyntax method && (method.Identifier.ValueText.StartsWith("attach_", StringComparison.Ordinal) || method.Identifier.ValueText.StartsWith("detach_", StringComparison.Ordinal)))
                    || (member is PropertyDeclarationSyntax property && Find(property.AttributeLists, "Association") is not null))
                    return;
                if (expression == name && !isInitializer && types.Find(name.Identifier.ValueText, name) is { Owner: null })
                    return;
            }
            else if (expression == name && !isInitializer)
                return;
            if (expression != name && SourceTypes.ReceiverOf(expression) is var (receiver, _) && types.TypeOf(receiver) is { } type && (type.Own is null || !_tables.ContainsKey(type.Own)))
                return;

            var isChanged = expression.Parent is AssignmentExpressionSyntax assignment && assignment.Left == expression
                || expression.Parent is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Add" or "AddRange" or "Insert" or "Remove" or "RemoveAt" or "Clear" or "Assign" };
            foreach (var target in targets)
                AddUse(target, isChanged ? Use.Maybe : Use.MaybeRead, name);
        }

        private void FindCall(CSharpFile file, SimpleNameSyntax name)
        {
            if (!_procedureMethods.Contains(name.Identifier.ValueText) || ExpressionOf(name) is not { } expression)
                return;
            foreach (var (procedure, method) in _procedureMethods[name.Identifier.ValueText])
            {
                var use = Use.Maybe;
                if (expression is InvocationExpressionSyntax call)
                {
                    var info = types.CallOf(call);
                    if (info.Target == CallTarget.Library || (info.Target == CallTarget.Own && !info.Methods.Contains(method)))
                        continue;
                    if (info.Target == CallTarget.Own && info.Methods.Count == 1 && !file.IsChanged(expression.Span))
                        use = Use.Read;
                }
                else if (types.Find(name.Identifier.ValueText, name) is { Local: not null })
                {
                    continue;
                }
                Add(FactKind.Procedure, procedure.Name, use, name);
            }
        }

        /// <summary>
        /// A table can also be used in a text with SQL, which is not read further. A message can have its name as a word, so a
        /// text alone shows no use, and it takes nothing away from what the code shows.
        /// </summary>
        private void FindInText(SyntaxNode node, string text)
        {
            if (text.Length < 2 || (types.TypeAround(node) is { } around && _tables.ContainsKey(around)))
                return;
            var words = Word().Matches(text).Select(m => m.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (kind, name) in words.SelectMany(w => _byBareName[w]))
            {
                if (kind == FactKind.Procedure || words.Overlaps(SqlTexts.Words) || BareName(text).Equals(BareName(name), StringComparison.OrdinalIgnoreCase))
                    _inTexts.Add(Key(kind, name));
            }
        }

        private static string Clean(string name) => name.Trim().Replace("[", string.Empty, StringComparison.Ordinal).Replace("]", string.Empty, StringComparison.Ordinal);

        private static string BareName(string name) => Clean(name) is var clean ? clean[(clean.LastIndexOf('.') + 1)..] : name;

        private static Use Uncertain(Use use) => (use.HasFlag(Use.Read) ? Use.MaybeRead : 0) | (use.HasFlag(Use.Written) ? Use.MaybeWritten : 0) | (use & Use.Maybe);

        private void AddUse(TypeSyntax? row, Use use, SyntaxNode at)
        {
            if (row is null || types.Resolve(row) is not { } known)
                _useOfAny |= Uncertain(use);
            else if (known.Own is not null)
                AddUse(known.Own, use, at);
        }

        private void AddUse(SourceType row, Use use, SyntaxNode at)
        {
            if (_tables.TryGetValue(row, out var table))
                Add(FactKind.Table, table.Name, use, at);
        }

        // By the name in the database: two classes can be mapped to one table.
        private void Add(FactKind kind, string name, Use use, SyntaxNode at)
        {
            var key = Key(kind, name);
            _uses[key] = _uses.GetValueOrDefault(key) | use;
            if ((use & (Use.Read | Use.Written)) == 0)
                return;
            if (!_places.TryGetValue(key, out var places))
                _places[key] = places = [];
            places.Add((at, use));
        }

        private static string Key(FactKind kind, string name) => $"{kind} {Clean(name)}";
    }

    private static bool ContainsDiagnostics(this SyntaxList<AttributeListSyntax> lists) => lists.Any(l => l.ContainsDiagnostics);

    [GeneratedRegex(@"[\w$#@]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();
}
