using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Prybar.Specification.Facts;

/// <summary>A copy that facts quote. It judges a quote when an agent adds it, and again in <c>spec check</c>.</summary>
internal sealed class CitedFile(EvidenceFile file, string text)
{
    public const int MaxQuote = 2000;
    private const string SaysNothing = "this proves nothing: it is only a comment, a using, a brace, a piece of a statement, or a key without its value. Quote the whole statement or setting; if that is not enough, add the condition or line before it.";

    private readonly QuotedText _lines = new(file, text, null);
    private readonly HashSet<int> _changed = [.. file.ChangedLines];
    private CSharpFile? _source;
    private QuotedText? _tokens;
    private string? _withoutComments;
    private Dictionary<string, List<AgentQuotes.Part>>? _members;

    /// <summary>The lines of a quote without the space around each, which is how quotes are compared.</summary>
    public static string[] LinesOf(string quote) => Array.ConvertAll(quote.ReplaceLineEndings("\n").Trim().Split('\n'), l => l.Trim());

    /// <summary>Whether the quote of a fact that Prybar found is in its line.</summary>
    public bool HasFound(SpecFact fact) => LinesOf(fact.Quote) is not [""] and var quote && _lines.HasAt(fact.Line, quote);

    /// <summary>Returns the fact of an agent with its place and hash, or what is wrong with its quote or subject.</summary>
    public (SpecFact? Fact, string Property, string Problem) Place(SpecFact fact)
    {
        var quote = LinesOf(fact.Quote);
        if (ProblemOf(quote) is { } weak)
            return (null, "quote", weak);
        var tokens = Tokens();
        var all = tokens.LinesWith(quote, 1, tokens.LineCount).ToList();
        if (all.Count == 0)
            return (null, "quote", $"this is not in {file.File}, compared by whole words and signs. Copy it from there exactly.");
        // The same words can also be in a comment. A hidden line is reported below.
        var places = all.Where(l => _changed.Contains(l) || Says(tokens, l, quote)).ToList();
        if (places.Count == 0)
            return (null, "quote", SaysNothing);
        if (places.Count > 1 && !places.Contains(fact.Line))
            return (null, "line", $"the quote is not at line {fact.Line} of {file.File}, but at lines {string.Join(", ", places.Take(10))}{(places.Count > 10 ? " and more" : "")}. Give the line that is meant.");
        var line = places.Count == 1 ? places[0] : fact.Line;
        var last = line + quote.Length - 1;
        if (Enumerable.Range(line, quote.Length).Any(_changed.Contains))
            return (null, "quote", $"a value in line {line}{(last > line ? $" to {last}" : "")} of {file.File} is hidden, so nobody can tell what stood there. Quote other lines.");
        if (IsSource && SubjectProblem(fact.Subject, line, last) is { } subject)
            return (null, "subject", subject);
        return (fact with { Quote = string.Join('\n', quote), Line = line, Sha256 = file.BinarySha256 }, "", "");
    }

    private bool IsSource => file.File.StartsWith(EvidenceCopies.SourceCopies, StringComparison.Ordinal);

    private QuotedText Tokens()
    {
        if (!IsSource)
            return _lines;
        _source ??= CSharpFile.Parse(file, text);
        return _tokens ??= new QuotedText(file, text, _source);
    }

    private static string? ProblemOf(string[] quote)
    {
        var all = string.Join('\n', quote);
        return FactList.HasMark(all) ? "a value in it is hidden. Quote other lines."
            : all.Length > MaxQuote ? $"it has more than {MaxQuote} characters. Quote only the lines that say it."
            : all.Length == 0 ? SaysNothing : null;
    }

    private bool Says(QuotedText tokens, int line, string[] quote) => tokens.SpansIn(line, quote).Any(span =>
    {
        if (IsSource)
            return tokens.TokensIn(span) is { } found ? QuoteContent.Says(found, span) : SaysAlone(quote);
        _withoutComments ??= QuoteContent.WithoutComments(file.File, text);
        return QuoteContent.HasValue(file.File, _withoutComments.Substring(span.Start, span.Length), Enumerable.Range(line, quote.Length).Select(tokens.LineText));
    });

    /// <summary>Whether the quote would say something as source, when its place is not known.</summary>
    private static bool SaysAlone(string[] quote)
    {
        var all = string.Join('\n', quote);
        return SourceDepth.IsTooDeep(all) || QuoteContent.SaysAlone([.. SyntaxFactory.ParseTokens(all).Where(t => t.Span.Length > 0)], new TextSpan(0, all.Length));
    }

    /// <summary>
    /// The subject names the smallest part that holds the quote: a member, or the type when the quote has several of its
    /// members. For every quote there is a subject that fits, and the message names it.
    /// </summary>
    private string? SubjectProblem(string subject, int first, int last)
    {
        _members ??= AgentQuotes.MembersIn(_source!, _tokens!);
        var holding = _members.Values.SelectMany(m => m).Where(p => p.First <= first && last <= p.Last).ToHashSet();
        var member = holding.Where(p => p.Kind == AgentQuotes.PartKind.Member).Select(p => p.Length).DefaultIfEmpty(int.MaxValue).Min();
        var type = holding.Where(IsType).Select(p => p.Length).DefaultIfEmpty(int.MaxValue).Min();
        // The members of an enum are only names, so its own name always fits too.
        holding.RemoveWhere(p => IsType(p) && (p.Length > type || p.Kind == AgentQuotes.PartKind.Type && p.Length > member));

        if (AgentQuotes.Named(_members, SubjectName.Read(subject)).Exists(holding.Contains))
            return null;
        var name = _members.SelectMany(m => m.Value.Where(p => holding.Contains(p) && p.Kind != AgentQuotes.PartKind.Head).Select(p => (Name: m.Key, p.Length)))
            .OrderBy(m => m.Length).ThenBy(m => m.Name.Length).ThenBy(m => m.Name, StringComparer.Ordinal).Select(m => m.Name)
            .FirstOrDefault(n => AgentQuotes.Named(_members, SubjectName.Read(n)).Exists(holding.Contains));
        if (name is null)
        {
            // Such as an attribute of the assembly, or two types.
            name = Path.GetFileNameWithoutExtension(file.File);
            // A file that cannot be parsed tells no members.
            if (subject.Trim() == name || _members.Count == 0 && subject.Contains('.', StringComparison.Ordinal))
                return null;
        }
        return $"it has to be the type and member that hold the quote, such as Program.Load, or the type for several members. Here that is {name}.";

        static bool IsType(AgentQuotes.Part part) => part.Kind is AgentQuotes.PartKind.Type or AgentQuotes.PartKind.Enum;
    }
}
