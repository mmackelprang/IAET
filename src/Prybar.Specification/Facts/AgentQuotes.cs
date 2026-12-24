using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Prybar.Specification.Facts;

/// <summary>Looks in new copies for the quotes of facts that an agent added.</summary>
/// <param name="copies">The new copies with their text.</param>
/// <param name="source">Those of them that are C# source.</param>
/// <param name="earlier">The text of the copies from which the facts were taken, by their path. Those that are not there any more or were changed are missing.</param>
internal sealed partial class AgentQuotes(IReadOnlyList<(EvidenceFile File, string Text)> copies, IReadOnlyList<CSharpFile> source, IReadOnlyDictionary<string, string> earlier)
{
    /// <summary>A type or member with the lines that it has, counted from 1.</summary>
    /// <param name="Text">The file.</param>
    /// <param name="First">Its first line.</param>
    /// <param name="Last">Its last line.</param>
    /// <param name="Identity">Its names with the namespace, type parameters and parameters. Only parts of one type have the same.</param>
    /// <param name="Arity">The number of its type parameters.</param>
    /// <param name="Parameters">The types of its parameters; null when it can have none.</param>
    /// <param name="Kind">What it is.</param>
    internal sealed record Part(QuotedText Text, int First, int Last, string Identity, int Arity, string? Parameters, PartKind Kind)
    {
        public int Length => Last - First;
    }

    internal enum PartKind
    {
        Member,

        /// <summary>A type with all of its members.</summary>
        Type,

        /// <summary>The same for an enum, whose members are only names.</summary>
        Enum,

        /// <summary>A type up to its first brace.</summary>
        Head,
    }

    private readonly Dictionary<string, QuotedText> _files = TextsOf(copies, source);
    private readonly Dictionary<string, Dictionary<string, List<Part>>> _earlierMembers = new(StringComparer.Ordinal);
    private Dictionary<string, List<Part>>? _members;

    /// <summary>Returns the fact with its new place, or null when its quote is not in the same member any more.</summary>
    public SpecFact? FindAgain(SpecFact fact)
    {
        var quote = CitedFile.LinesOf(fact.Quote);
        if (quote is [""])
            return null;
        var same = _files.GetValueOrDefault(fact.File);
        var before = earlier.GetValueOrDefault(fact.File);
        var isSource = fact.File.StartsWith(EvidenceCopies.SourceCopies, StringComparison.Ordinal);
        // Settings change without the program file, so its hash says nothing about them.
        var isSameProgram = isSource && same is not null && fact.Sha256 == same.File.BinarySha256;
        if (same is not null && (before == same.Text || before is null && isSameProgram))
        {
            // The program did not change here, so the fact did not either, whatever its subject means.
            if (same.HasAt(fact.Line, quote))
                return At(fact, same, fact.Line);
            return same.LinesWith(quote, 1, same.LineCount).ToList() switch
            {
                [] => null,
                [var only] => At(fact, same, only),
                _ => InMember(fact, quote, before).Found ?? At(fact, same, fact.Line),
            };
        }
        if (!isSource)
            return same is null ? null : Nearest(fact, same.LinesWith(quote, 1, same.LineCount).Select(l => (same, l)));

        var (found, hasMember) = InMember(fact, quote, before);
        if (found is not null)
            return found;
        // Only the way in which the source is written changed, such as with another version of the decompiler.
        if (isSameProgram)
            return Nearest(fact, same!.LinesWith(quote, 1, same.LineCount).Select(l => (same, l)));
        // What is outside of all types, such as an attribute of the assembly, has the name of the file as its subject. A type can
        // have this name too, and then the quote must not be in another one.
        if (same is not null && fact.Subject.Trim() == Path.GetFileNameWithoutExtension(fact.File) && same.LinesWith(quote, 1, same.LineCount).Take(2).ToList() is [var place]
            && (!hasMember || !IsInOneMember(same, place, place + quote.Length - 1)))
            return At(fact, same, place);
        if (hasMember || same is null || before is not null)
            return null;
        // The subject names no member, and nothing tells whether the code changed.
        var lines = same.LinesWith(quote, 1, same.LineCount).ToList();
        return lines.Contains(fact.Line) ? At(fact, same, fact.Line) : lines is [var one] ? At(fact, same, one) : null;
    }

    private bool IsInOneMember(QuotedText text, int first, int last) => _members!.Values.Any(parts => parts.Exists(p => p.Text == text && p.First <= first && last <= p.Last));

    private static SpecFact At(SpecFact fact, QuotedText text, int line) => fact with { File = text.File.File, Line = line, Sha256 = text.File.BinarySha256 };

    private static SpecFact? Nearest(SpecFact fact, IEnumerable<(QuotedText Text, int Line)> places)
    {
        foreach (var (text, line) in places.OrderBy(p => p.Text.File.File != fact.File).ThenBy(p => p.Text.File.File, StringComparer.Ordinal).ThenBy(p => Math.Abs((long)p.Line - fact.Line)).ThenBy(p => p.Line))
            return At(fact, text, line);
        return null;
    }

    private (SpecFact? Found, bool HasMember) InMember(SpecFact fact, string[] quote, string? before)
    {
        _members ??= SourceDepth.WithLargeStack(() => MembersOf(source, _files));
        // A type can move to another file, but not to another assembly.
        var assembly = fact.File[..(fact.File.IndexOf('/', EvidenceCopies.SourceCopies.Length) + 1)];
        var subject = SubjectName.Read(fact.Subject);
        var parts = Named(_members, subject).Where(p => p.Text.File.File.StartsWith(assembly, StringComparison.Ordinal)).ToList();
        if (parts.Count == 0)
            return (null, false);

        // Among methods with one name, the same one counts, as far as it is known and still there.
        parts = Narrow(parts, p => (subject.Arity is null || p.Arity == subject.Arity) && (subject.Parameters is null || p.Parameters == subject.Parameters));
        if (before is not null && EarlierIdentity(fact, subject, before) is { } identity)
            parts = Narrow(parts, p => p.Identity == identity);
        var places = parts.SelectMany(p => p.Text.LinesWith(quote, p.First, p.Last).Select(l => (p.Text, Line: l, p.Identity))).ToList();
        return (places.Select(p => p.Identity).Distinct(StringComparer.Ordinal).Count() > 1 ? null : Nearest(fact, places.Select(p => (p.Text, p.Line))), true);
    }

    private static List<Part> Narrow(List<Part> parts, Predicate<Part> isSame) => parts.FindAll(isSame) is { Count: > 0 } same ? same : parts;

    private string? EarlierIdentity(SpecFact fact, SubjectName subject, string before)
    {
        if (!_earlierMembers.TryGetValue(fact.File, out var members))
        {
            var file = CSharpFile.Parse(new EvidenceFile(fact.File, "", "", "", "", []), before);
            _earlierMembers[fact.File] = members = SourceDepth.WithLargeStack(() => MembersOf([file], TextsOf([(file.Evidence, before)], [file])));
        }
        return Named(members, subject).Where(p => p.First <= fact.Line && fact.Line <= p.Last).MinBy(p => p.Last - p.First)?.Identity;
    }

    /// <summary>The types and members of one file.</summary>
    internal static Dictionary<string, List<Part>> MembersIn(CSharpFile file, QuotedText text) =>
        SourceDepth.WithLargeStack(() => MembersOf([file], new Dictionary<string, QuotedText>(StringComparer.Ordinal) { [file.Evidence.File] = text }));

    internal static List<Part> Named(Dictionary<string, List<Part>> members, SubjectName subject) =>
        subject.Names.Select(n => members.GetValueOrDefault(n)).FirstOrDefault(p => p is not null) ?? [];

    private static Dictionary<string, QuotedText> TextsOf(IReadOnlyList<(EvidenceFile File, string Text)> copies, IReadOnlyList<CSharpFile> source)
    {
        var parsed = source.ToDictionary(f => f.Evidence.File, StringComparer.Ordinal);
        return copies.ToDictionary(c => c.File.File, c => new QuotedText(c.File, c.Text, parsed.GetValueOrDefault(c.File.File)), StringComparer.Ordinal);
    }

    // ── Members ──────────────────────────────────────────────────────────────

    /// <summary>All types and members, by their names with and without the namespace.</summary>
    private static Dictionary<string, List<Part>> MembersOf(IReadOnlyList<CSharpFile> files, Dictionary<string, QuotedText> texts)
    {
        var types = new SourceTypes(files);
        var members = new Dictionary<string, List<Part>>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            foreach (var node in file.Root.DescendantNodes())
            {
                switch (node)
                {
                    case BaseTypeDeclarationSyntax type:
                        var name = types.MemberOf(type);
                        Add(file, type.Span, type, type is EnumDeclarationSyntax ? PartKind.Enum : PartKind.Type, "", name[..name.LastIndexOf('.')]);
                        // A constructor has this name too, so only the head of the type has it.
                        Add(file, type.OpenBraceToken is { IsMissing: false, Span: { Length: > 0 } brace } ? TextSpan.FromBounds(type.SpanStart, brace.End) : type.Span, type, PartKind.Head, "head", name);
                        break;
                    case BaseFieldDeclarationSyntax field:
                        foreach (var variable in field.Declaration.Variables)
                            Add(file, field.Span, field, PartKind.Member, variable.Identifier.ValueText, types.MemberOf(variable));
                        break;
                    case DelegateDeclarationSyntax @delegate:
                        var around = @delegate.Parent is BaseTypeDeclarationSyntax outer ? types.MemberOf(outer) : ".";
                        Add(file, @delegate.Span, @delegate, PartKind.Member, "", (around[..around.LastIndexOf('.')] + "." + @delegate.Identifier.ValueText).TrimStart('.'));
                        break;
                    case LocalFunctionStatementSyntax function:
                        var member = types.MemberOf(function);
                        Add(file, function.Span, function, PartKind.Member, "", $"{member}.{function.Identifier.ValueText}", $"{member[..member.LastIndexOf('.')]}.{function.Identifier.ValueText}");
                        break;
                    case GlobalStatementSyntax or BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or EnumMemberDeclarationSyntax:
                        Add(file, node.Span, node, PartKind.Member, "", types.MemberOf(node));
                        break;
                }
            }
        }
        return members;

        void Add(CSharpFile file, TextSpan span, SyntaxNode node, PartKind kind, string detail, params string[] names)
        {
            var part = new Part(texts[file.Evidence.File], file.LineOf(span.Start), file.LineOf(span.End), $"{IdentityOf(node)} {detail}", ArityOf(node), ParametersOf(node), kind);
            var space = string.Join('.', node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString()));
            foreach (var known in space.Length == 0 ? names : [.. names, .. names.Select(n => $"{space}.{n}")])
            {
                if (!members.TryGetValue(known, out var parts))
                    members[known] = parts = [];
                parts.Add(part);
            }
        }
    }

    internal static string IdentityOf(SyntaxNode node) => string.Join('/', node.AncestorsAndSelf().Reverse().Select(n => n switch
    {
        BaseNamespaceDeclarationSyntax space => space.Name.ToString().Replace('.', '/'),
        BaseTypeDeclarationSyntax type => $"{type.Identifier.ValueText}`{ArityOf(type)}",
        MethodDeclarationSyntax method => $"{method.ExplicitInterfaceSpecifier}{method.Identifier.ValueText}`{ArityOf(method)}({ParametersOf(method)})",
        LocalFunctionStatementSyntax function => $"{function.Identifier.ValueText}`{ArityOf(function)}({ParametersOf(function)})",
        DelegateDeclarationSyntax @delegate => $"delegate {@delegate.Identifier.ValueText}`{ArityOf(@delegate)}({ParametersOf(@delegate)})",
        OperatorDeclarationSyntax @operator => $"operator {@operator.OperatorToken.ValueText}({ParametersOf(@operator)})",
        ConversionOperatorDeclarationSyntax conversion => $"operator {conversion.Type}({ParametersOf(conversion)})",
        ConstructorDeclarationSyntax constructor => $"{(constructor.Modifiers.Any(SyntaxKind.StaticKeyword) ? "static " : "")}new({ParametersOf(constructor)})",
        DestructorDeclarationSyntax => "~",
        PropertyDeclarationSyntax property => $"{property.ExplicitInterfaceSpecifier}{property.Identifier.ValueText}",
        EventDeclarationSyntax @event => $"{@event.ExplicitInterfaceSpecifier}{@event.Identifier.ValueText}",
        IndexerDeclarationSyntax indexer => $"{indexer.ExplicitInterfaceSpecifier}this[{ParametersOf(indexer)}]",
        EnumMemberDeclarationSyntax value => value.Identifier.ValueText,
        _ => null,
    }).OfType<string>());

    private static int ArityOf(SyntaxNode node) => node switch
    {
        TypeDeclarationSyntax type => type.Arity,
        MethodDeclarationSyntax method => method.Arity,
        LocalFunctionStatementSyntax function => function.TypeParameterList?.Parameters.Count ?? 0,
        DelegateDeclarationSyntax @delegate => @delegate.Arity,
        _ => 0,
    };

    private static string? ParametersOf(SyntaxNode node)
    {
        BaseParameterListSyntax? list = node switch
        {
            BaseMethodDeclarationSyntax method => method.ParameterList,
            LocalFunctionStatementSyntax function => function.ParameterList,
            DelegateDeclarationSyntax @delegate => @delegate.ParameterList,
            IndexerDeclarationSyntax indexer => indexer.ParameterList,
            _ => null,
        };
        return list is null ? null : string.Join(',', list.Parameters.Select(p =>
            string.Concat(p.Modifiers.Where(m => SubjectName.Passing.Contains(m.ValueText)).Select(m => m.ValueText + " ")) + Spaces().Replace(p.Type?.ToString() ?? "", "")));
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();
}
