using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Prybar.Specification.Facts;

namespace Prybar.Specification;

/// <summary>
/// The types and members in which the code of a new build differs from the build before. Comments and white space do not
/// count. A type that is new or gone is named without its members.
/// </summary>
public sealed record CodeChanges(IReadOnlyList<string> Changed, IReadOnlyList<string> Added, IReadOnlyList<string> Removed)
{
    internal static readonly CodeChanges None = new([], [], []);

    /// <summary>The program is another one, but the copies of the earlier one are missing or were changed.</summary>
    public bool IsNotCompared { get; init; }

    public bool Any => Changed.Count + Added.Count + Removed.Count > 0 || IsNotCompared;

    /// <summary>The entries with facts in code that changed or is gone, with the names of these types and members; none when it could not be compared.</summary>
    internal IReadOnlyList<(string Id, IReadOnlyList<string> Members)> Entries { get; init; } = [];

    /// <summary>The other entries with facts in members that call a changed method, with the names of these methods.</summary>
    internal IReadOnlyList<(string Id, IReadOnlyList<string> Members)> Perhaps { get; init; } = [];

    /// <summary>Whether a program file with C# source is another one now.</summary>
    internal static bool IsNewBuild(IReadOnlyList<EvidenceFile> earlier, IReadOnlyList<EvidenceFile> now) =>
        Programs(now) is var after && earlier.Any(f => IsSource(f.File) && !after.Contains(f.BinarySha256));

    /// <summary>A type up to its members, or a member, with the lines that it has.</summary>
    private sealed record Part(string Key, string Type, string TypeName, string Name, string? Parameters, string Text, CSharpFile File, int First, int Last)
    {
        public SyntaxNode? Node { get; init; }
    }

    /// <param name="spec">The specification of the earlier build.</param>
    /// <param name="earlier">Its index of the copies; empty when it cannot be used.</param>
    /// <param name="texts">The text of these copies. Those that were changed are missing.</param>
    /// <param name="now">The new index.</param>
    /// <param name="source">The new C# source.</param>
    internal static CodeChanges Between(AppSpec spec, IReadOnlyList<EvidenceFile> earlier, IReadOnlyDictionary<string, string> texts, IReadOnlyList<EvidenceFile> now, IReadOnlyList<CSharpFile> source)
    {
        var (before, after) = (Programs(earlier), Programs(now));
        // Of the same program file, only the way in which its source is written can differ.
        var isMissing = earlier.Any(f => IsSource(f.File) && !after.Contains(f.BinarySha256) && !texts.ContainsKey(f.File));
        var lost = spec.Facts.Where(f => IsSource(f.File) && !after.Contains(f.Sha256) && !texts.ContainsKey(f.File)).Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var old = earlier.Where(f => IsSource(f.File) && !after.Contains(f.BinarySha256) && texts.ContainsKey(f.File)).ToList();
        if (old.Count == 0 && lost.Count == 0 && !isMissing)
            return None;

        // A file with the same text holds the same code, and most of them do.
        var same = source.Where(f => texts.TryGetValue(f.Evidence.File, out var text) && text == f.Tree.GetText().ToString()).Select(f => f.Evidence.File).ToHashSet(StringComparer.Ordinal);
        var oldFiles = old.ConvertAll(f => CSharpFile.Parse(f, texts[f.File]));
        var oldParts = PartsOf([.. oldFiles.Where(f => !same.Contains(f.Evidence.File))]);
        var newParts = PartsOf([.. source.Where(f => !before.Contains(f.Evidence.BinarySha256) && !same.Contains(f.Evidence.File))]);
        var (left, right) = (TextsOf(oldParts), TextsOf(newParts));
        var (oldTypes, newTypes) = (oldParts.Select(p => p.Type).ToHashSet(StringComparer.Ordinal), newParts.Select(p => p.Type).ToHashSet(StringComparer.Ordinal));

        // The names of methods with other parameters are the same, so these are shown where it matters.
        var overloaded = oldParts.Concat(newParts).GroupBy(p => (p.Type, p.Name)).Where(g => g.Select(p => p.Key).Distinct(StringComparer.Ordinal).Skip(1).Any()).Select(g => g.Key).ToHashSet();
        string NameOf(Part part, HashSet<string> others) => !others.Contains(part.Type) ? part.TypeName : overloaded.Contains((part.Type, part.Name)) && part.Parameters is { } parameters ? $"{part.Name}({parameters})" : part.Name;

        var gone = oldParts.Where(p => !right.TryGetValue(p.Key, out var text) || text != left[p.Key]).ToList();
        var entries = EntriesOn(spec, gone.ToLookup(p => p.File.Evidence.File, p => (p, NameOf(p, newTypes)), StringComparer.Ordinal), lost);
        var named = entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var callers = CallersOf(gone.Where(p => p.Node is MethodDeclarationSyntax).Select(p => (p.Node!, NameOf(p, newTypes))), oldFiles);
        return new CodeChanges(
            Sorted(gone.Where(p => right.ContainsKey(p.Key)).Select(p => NameOf(p, newTypes))),
            // What is only missing in the earlier copies would look new.
            isMissing || lost.Count > 0 ? [] : Sorted(newParts.Where(p => !left.ContainsKey(p.Key)).Select(p => NameOf(p, oldTypes))),
            Sorted(gone.Where(p => !right.ContainsKey(p.Key)).Select(p => NameOf(p, newTypes))))
        {
            IsNotCompared = lost.Count > 0 || isMissing,
            Entries = entries,
            Perhaps = [.. EntriesOn(spec, callers.ToLookup(c => c.Caller.File.Evidence.File, StringComparer.Ordinal), []).Where(e => !named.Contains(e.Id))],
        };
    }

    /// <summary>The members that call one of these methods themselves. In doubt which method is called, one with the same name counts.</summary>
    private static List<(Part Caller, string Called)> CallersOf(IEnumerable<(SyntaxNode Node, string Name)> methods, List<CSharpFile> files)
    {
        var changed = methods.ToDictionary(m => m.Node, m => m.Name);
        var byName = changed.ToLookup(m => ((MethodDeclarationSyntax)m.Key).Identifier.ValueText, m => m.Value, StringComparer.Ordinal);
        return changed.Count == 0 ? [] : SourceDepth.WithLargeStack(() =>
        {
            var types = new SourceTypes(files);
            var callers = new List<(Part, string)>();
            foreach (var file in files)
            {
                foreach (var call in file.Root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var name = (SourceTypes.ReceiverOf(call.Expression)?.Member ?? CodeText.Bare(call.Expression) as SimpleNameSyntax)?.Identifier.ValueText;
                    if (name is null || !byName.Contains(name))
                        continue;
                    var target = types.CallOf(call);
                    var called = target.Target == CallTarget.Unknown || target.Methods.Any(types.CanBeReplaced) ? byName[name] : target.Methods.Where(changed.ContainsKey).Select(m => changed[m]);
                    var unit = Reach.UnitOf(call);
                    callers.AddRange(called.Select(c => (new Part("", "", "", "", null, "", file, file.LineOf(unit.SpanStart), file.LineOf(unit.Span.End)), c)));
                }
            }
            return callers;
        });
    }

    private static bool IsSource(string file) => file.StartsWith(EvidenceCopies.SourceCopies, StringComparison.Ordinal);

    private static HashSet<string> Programs(IEnumerable<EvidenceFile> files) => files.Select(f => f.BinarySha256).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static List<string> Sorted(IEnumerable<string> names) => [.. names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    private static Dictionary<string, string> TextsOf(List<Part> parts) =>
        parts.GroupBy(p => p.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => string.Join('\n', g.Select(p => p.Text)), StringComparer.Ordinal);

    private static List<(string Id, IReadOnlyList<string> Members)> EntriesOn(AppSpec spec, ILookup<string, (Part Part, string Name)> changed, HashSet<string> lost)
    {
        var quoted = new Dictionary<CSharpFile, QuotedText>();
        var members = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var fact in spec.Facts.Where(f => IsSource(f.File)))
        {
            var last = fact.Line + CitedFile.LinesOf(fact.Quote).Length - 1;
            var found = changed[fact.File].Where(p => p.Part.First <= last && fact.Line <= p.Part.Last).Select(p => p.Name);
            // Only the first of its lines is stored, and the fact is about all of them.
            if (FactMerger.LinesOf(fact) > 1)
                found = found.Concat(changed.SelectMany(g => g).Where(p => HasQuote(p.Part, CitedFile.LinesOf(fact.Quote))).Select(p => p.Name));
            if (Sorted(found) is { Count: > 0 } names)
                members[fact.Id] = names;
        }
        return
        [
            .. spec.Entries.Select(e => (e.Id, Facts: e.BasedOn.Concat(EntryRules.IdsIn(e.ExpectedFrom)).ToList())).Where(e => e.Facts.Exists(f => members.ContainsKey(f) || lost.Contains(f)))
                // With code that could not be compared, a list of the rest would say too little.
                .Select(e => (e.Id, e.Facts.Exists(lost.Contains) ? [] : (IReadOnlyList<string>)Sorted(e.Facts.SelectMany(f => members.GetValueOrDefault(f) ?? [])))),
        ];

        bool HasQuote(Part part, string[] quote)
        {
            if (!quoted.TryGetValue(part.File, out var text))
                quoted[part.File] = text = new QuotedText(part.File.Evidence, part.File.Tree.GetText().ToString(), part.File);
            return text.LinesWith(quote, part.First, part.Last).Any();
        }
    }

    private static List<Part> PartsOf(IReadOnlyList<CSharpFile> files) => SourceDepth.WithLargeStack(() =>
    {
        var types = new SourceTypes(files);
        var parts = new List<Part>();
        foreach (var file in files)
        {
            foreach (var node in file.Root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or BaseTypeDeclarationSyntax))
            {
                switch (node)
                {
                    case EnumDeclarationSyntax or DelegateDeclarationSyntax or GlobalStatementSyntax:
                        Add(file, node, node.Span, "", node is EnumDeclarationSyntax @enum ? TypeOf(@enum) : node is DelegateDeclarationSyntax { Identifier.ValueText: var name } ? name : types.MemberOf(node));
                        break;
                    case BaseTypeDeclarationSyntax type:
                        var end = type.OpenBraceToken is { IsMissing: false, Span: { Length: > 0 } brace } ? brace.End : type.Span.End;
                        Add(file, type, TextSpan.FromBounds(type.SpanStart, end), "head", TypeOf(type));
                        break;
                    case BaseFieldDeclarationSyntax field:
                        foreach (var variable in field.Declaration.Variables)
                            Add(file, field, field.Span, variable.Identifier.ValueText, types.MemberOf(variable));
                        break;
                    case MemberDeclarationSyntax and not BaseNamespaceDeclarationSyntax and not EnumMemberDeclarationSyntax:
                        Add(file, node, node.Span, "", types.MemberOf(node));
                        break;
                }
            }
        }
        return parts;

        string TypeOf(BaseTypeDeclarationSyntax type) => types.MemberOf(type) is var name ? name[..name.LastIndexOf('.')] : "";

        void Add(CSharpFile file, SyntaxNode node, TextSpan span, string detail, string name)
        {
            var around = node as BaseTypeDeclarationSyntax ?? node.Parent as BaseTypeDeclarationSyntax;
            var assembly = file.Evidence.File[..(file.Evidence.File.IndexOf('/', EvidenceCopies.SourceCopies.Length) + 1)];
            var typeKey = assembly + AgentQuotes.IdentityOf(around ?? node);
            var text = string.Join(' ', node.DescendantTokens(span).Where(t => span.Contains(t.Span)).Select(t => t.Text));
            parts.Add(new Part($"{assembly}{AgentQuotes.IdentityOf(node)} {detail}", typeKey, around is null ? name : TypeOf(around), name,
                node is BaseMethodDeclarationSyntax method ? string.Join(", ", method.ParameterList.Parameters.Select(p => p.Type?.ToString())) : null, text, file, file.LineOf(span.Start), file.LineOf(span.End)) { Node = node });
        }
    });
}
