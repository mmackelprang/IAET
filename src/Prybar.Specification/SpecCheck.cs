using System.Text.Json;
using Prybar.Core.Models;
using Prybar.Native;
using Prybar.Specification.Facts;

namespace Prybar.Specification;

/// <param name="Id">The fact, entry or file of <c>spec/</c> that has the problem. For unused facts it is their kind.</param>
/// <param name="Message">What is wrong, and what to do.</param>
/// <param name="IsError">False for what may be right, but has to be looked at.</param>
public sealed record CheckProblem(string Id, string Message, bool IsError);

/// <summary>
/// Compares a specification with its evidence. It proves that a quote exists and that a statement names its evidence. It
/// does not judge what a quote means.
/// </summary>
public static class SpecCheck
{
    private const int ShownIds = 10;

    /// <summary>A quote on so many lines is code that every program has, or that says nothing about one place.</summary>
    private const int ManyLines = 5;
    private const int ManyEntries = 5;
    private const string Write = "Correct it in a draft for `prybar spec apply`.";
    private const string ByHand = "Correct spec/spec.json by hand, or put back an earlier version of it.";

    /// <summary>Returns all problems, errors first. It only reads; call it under <see cref="SpecStore.LockAsync"/>, so that the files fit each other.</summary>
    /// <param name="spec">The specification.</param>
    /// <param name="answers">What the owner said.</param>
    /// <param name="specFolder">The folder <c>spec</c> of the project. The results of the analysis are next to it.</param>
    /// <param name="ct">Cancels the check.</param>
    public static Task<IReadOnlyList<CheckProblem>> RunAsync(AppSpec spec, OwnerAnswers answers, string specFolder, CancellationToken ct = default) =>
        RunAsync(spec, answers, specFolder, false, ct);

    /// <inheritdoc cref="RunAsync(AppSpec, OwnerAnswers, string, CancellationToken)"/>
    /// <param name="listAll">Names every fact that no entry uses, and not only the first ones.</param>
    public static async Task<IReadOnlyList<CheckProblem>> RunAsync(AppSpec spec, OwnerAnswers answers, string specFolder, bool listAll, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(answers);
        ArgumentNullException.ThrowIfNull(specFolder);

        var problems = new List<CheckProblem>();
        problems.AddRange(FactMerger.IdProblems(spec).Select(p => Error(p.Id, $"{p.Problem}. {ByHand}")));
        problems.AddRange(await CheckEvidenceAsync(spec, specFolder, ct).ConfigureAwait(false));
        problems.AddRange(CheckEntries(spec, answers, listAll));
        return [.. problems.OrderBy(p => !p.IsError)];
    }

    /// <summary>The entries that rest on something that is gone, or that take an expected result from it, with the ids of that.</summary>
    public static IReadOnlyList<(string Id, IReadOnlyList<string> Gone)> LostEvidence(AppSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var retired = spec.Retired.ToHashSet(StringComparer.Ordinal);
        return [.. spec.Entries.Select(e => (e.Id, Gone: (IReadOnlyList<string>)[.. e.BasedOn.Concat(EntryRules.IdsIn(e.ExpectedFrom)).Where(retired.Contains).Distinct(StringComparer.Ordinal)])).Where(e => e.Gone.Count > 0)];
    }

    /// <summary>The ids of facts and entries in a text, such as where an expected result comes from.</summary>
    public static IEnumerable<string> IdsIn(string? text) => EntryRules.IdsIn(text);

    private static CheckProblem Error(string id, string message) => new(id, message, true);

    private static CheckProblem Warning(string id, string message) => new(id, message, false);

    private static string List(IEnumerable<string> ids)
    {
        var all = ids.ToList();
        return string.Join(", ", all.Take(ShownIds)) + (all.Count > ShownIds ? $" and {all.Count - ShownIds} more" : "");
    }

    // ── Evidence ─────────────────────────────────────────────────────────────

    private static async Task<IReadOnlyList<CheckProblem>> CheckEvidenceAsync(AppSpec spec, string specFolder, CancellationToken ct)
    {
        var problems = new List<CheckProblem>();
        var (index, damage) = await EvidenceReader.ReadIndexAsync(specFolder, spec.EvidenceSha256, ct).ConfigureAwait(false);
        if (damage is not null)
            problems.Add(Error(EvidenceReader.IndexName, damage));
        else if (index.Count == 0)
            problems.Add(Error(EvidenceReader.IndexName, $"it names no copies. {EvidenceReader.MakeAgain}"));
        if (index.Count == 0)
            return problems; // Without copies, every fact would have the same problem.
        problems.AddRange(await CheckProgramAsync(index, specFolder, ct).ConfigureAwait(false));

        var facts = spec.Facts.ToLookup(f => f.File, StringComparer.Ordinal);
        var quotes = new QuoteCount(spec.Facts.Where(f => f.ByAgent));
        foreach (var file in index)
        {
            ct.ThrowIfCancellationRequested();
            var (text, unread) = await EvidenceReader.ReadAsync(specFolder, file, ct).ConfigureAwait(false);
            if (text is null)
            {
                problems.Add(Error($"evidence/{file.File}", unread + (facts[file.File].Any() ? $" These facts quote it: {List(facts[file.File].Select(f => f.Id))}." : "")));
            }
            else
            {
                quotes.Add(file, text);
                if (!facts[file.File].Any())
                    continue;
                var cited = new CitedFile(file, text);
                problems.AddRange(facts[file.File].Select(f => (f.Id, Problem: ProblemOf(f, file, cited))).Where(p => p.Problem is not null).Select(p => Error(p.Id, p.Problem!)));
            }
        }
        var known = index.Select(f => f.File).ToHashSet(StringComparer.Ordinal);
        problems.AddRange(spec.Facts.Where(f => !known.Contains(f.File)).Select(f => Error(f.Id, $"its file {f.File} is not in the evidence. {Again(f)}")));
        problems.AddRange(quotes.Warnings());
        return problems;
    }

    /// <summary>The project can hold a later build than the one that the copies were made from.</summary>
    private static async Task<IReadOnlyList<CheckProblem>> CheckProgramAsync(IReadOnlyList<EvidenceFile> index, string specFolder, CancellationToken ct)
    {
        var knowledge = await NativeKnowledge.LoadAsync(Path.Combine(specFolder, "..", "knowledge"), ct).ConfigureAwait(false);
        var damage = knowledge is null ? "the project has no results of an analysis" : knowledge.Problems.FirstOrDefault(p => !p.Contains(NativeKnowledge.UnknownsFile, StringComparison.Ordinal))?.TrimEnd('.');
        if (damage is not null)
            return [Error(EvidenceReader.IndexName, $"{damage}, so nothing tells whether the copies are from the analyzed program. Run `prybar native analyze --program` and `prybar spec facts` again.")];

        var analyzed = knowledge!.Binaries.Where(b => !knowledge.IsOutsideApp(b)).Select(b => b.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var settings = knowledge.Inventory?.SettingsSha256;
        return
        [
            .. index.Where(f => !analyzed.Contains(f.BinarySha256)).GroupBy(f => f.BinarySha256, StringComparer.OrdinalIgnoreCase)
                .Select(g => Error($"evidence/{g.First().File}", $"it is from another file than the {g.First().Assembly} that was analyzed last. {EvidenceReader.MakeAgain}")),
            .. index.Where(f => settings is not null && f.File.StartsWith(EvidenceCopies.SettingsCopies, StringComparison.Ordinal) && !settings.Equals(f.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                .Select(f => Error($"evidence/{f.File}", $"the settings file changed since this copy was made. {EvidenceReader.MakeAgain}")),
        ];
    }

    /// <summary>Counts where the quotes of an agent stand. A quote that is everywhere, or stands for everything, proves little.</summary>
    private sealed class QuoteCount(IEnumerable<SpecFact> facts)
    {
        private readonly List<Quote> _quotes = [.. facts.GroupBy(f => string.Join('\n', CitedFile.LinesOf(f.Quote))).Where(g => g.Key.Length > 0).Select(g => new Quote(g.Key.Split('\n'), [.. g.Select(f => f.Id).OrderBy(id => id.Length).ThenBy(id => id, StringComparer.Ordinal)]))];

        private sealed record Quote(string[] Lines, IReadOnlyList<string> Facts)
        {
            public string Longest { get; } = Lines.MaxBy(l => l.Length)!;
            public int Count { get; set; }
        }

        public void Add(EvidenceFile file, string text)
        {
            QuotedText? lines = null;
            // Most quotes are not in a file, which is quick to see.
            foreach (var quote in _quotes.Where(q => q.Count < ManyLines && text.Contains(q.Longest, StringComparison.Ordinal)))
            {
                lines ??= new QuotedText(file, text, null);
                quote.Count += lines.LinesWith(quote.Lines, 1, lines.LineCount).Take(ManyLines - quote.Count).Count();
            }
        }

        public IEnumerable<CheckProblem> Warnings()
        {
            foreach (var quote in _quotes)
            {
                if (quote.Facts.Count > 1)
                    yield return Warning(quote.Facts[0], $"{List(quote.Facts)} rest on one quote. Look whether it shows each of them, and quote for each the code that says it.");
                if (quote.Count >= ManyLines)
                    yield return Warning(quote.Facts[0], $"its quote stands on {ManyLines} or more lines of the evidence, so it says little about this place. Quote more of the code around it.");
            }
        }
    }

    private static string? ProblemOf(SpecFact fact, EvidenceFile file, CitedFile cited)
    {
        if (!fact.Sha256.Equals(file.BinarySha256, StringComparison.OrdinalIgnoreCase))
            return $"it was read from another program file than its copy {file.File}. {Again(fact)}";
        if (fact.ByAgent != (fact.Kind == FactKind.Code) || fact.ByAgent && fact.Evidence != EvidenceKind.Derivation)
            return $"its kind or evidence was changed: a fact of an agent has the kind \"code\" and the evidence \"derivation\", and no other fact has this kind. {ByHand}";
        if (!fact.ByAgent)
            return cited.HasFound(fact) ? null : $"its quote is not at line {fact.Line} of {file.File}. {Again(fact)}";
        if (EntryRules.TextProblems(fact).FirstOrDefault() is { Property: not null } wording)
            return $"{wording.Property}: {wording.Message} {Write}";
        var (found, property, problem) = cited.Place(fact);
        return found is null ? $"{property}: {problem} {Write}"
            : found.Line != fact.Line ? $"its quote is not at line {fact.Line} of {file.File}, but at line {found.Line}. {Write}" : null;
    }

    private static string Again(SpecFact fact) => fact.ByAgent ? Write : EvidenceReader.MakeAgain;

    // ── Entries ──────────────────────────────────────────────────────────────

    private static List<CheckProblem> CheckEntries(AppSpec spec, OwnerAnswers answers, bool listAll)
    {
        var problems = new List<CheckProblem>();
        if (spec.Entries.Count == 0)
            problems.Add(Error("entries", "there are no entries yet, so there is nothing to check. Write them in a draft for `prybar spec apply`."));

        var rules = new EntryRules(spec, answers);
        var corrected = answers.Corrections.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var covered = spec.Entries.Where(e => e.Kind == EntryKind.Test).SelectMany(e => e.Covers).ToHashSet(StringComparer.Ordinal);
        var asked = spec.Entries.Where(e => e.Kind == EntryKind.Question).SelectMany(e => e.Affects).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in spec.Entries)
        {
            void Add(string message) => problems.Add(Error(entry.Id, message));

            var wrong = rules.References(entry).ToList();
            wrong.ForEach(w => Add($"{w.Property}: {w.Message}"));
            if (!entry.Id.StartsWith(EntryRules.PrefixOf(entry.Kind) + "-", StringComparison.Ordinal))
                Add($"the id of a {EntryRules.NameOf(entry.Kind)} starts with {EntryRules.PrefixOf(entry.Kind)}-. {ByHand}");
            if (string.IsNullOrWhiteSpace(entry.Title) || string.IsNullOrWhiteSpace(entry.Text))
                Add("it has no title or no text. Write both.");
            foreach (var (property, message) in EntryRules.TextProblems(entry))
                Add($"{property}: {message}");
            if (entry.Importance is < 1 or > 3)
                Add($"its importance is {entry.Importance}. Use 1 (most important), 2 or 3.");
            // With a wrong reference, what is missing is already said.
            if (!wrong.Exists(w => w.Property is "basedOn" or "covers") && !corrected.Contains(entry.Id) && CertaintyProblem(entry, rules, asked) is { } certainty)
                Add(certainty);
            foreach (var missing in MissingParts(entry, covered))
                Add(missing);
            if (entry.Kind == EntryKind.Test && entry.Covers.Distinct(StringComparer.Ordinal).Count() is > ManyEntries and var many)
                problems.Add(Warning(entry.Id, $"it covers {many} requirements. One result hardly shows all of them: write a test for each."));
            if (entry.LooksLikeDefect && !asked.Contains(entry.Id))
                problems.Add(Warning(entry.Id, "it looks like a defect, and no question names it in affects. Ask the owner whether it is wanted."));
        }
        problems.AddRange(rules.Circles().Select(c => Error(c[0], $"basedOn: {DraftMerger.CircleProblem(c)}")));
        problems.AddRange(rules.OpenAgain().Select(q => Warning(q.Id, $"it is open again, because {q.Reason}. Ask the owner again.")));
        problems.AddRange(EntryReviews.Open(spec).Select(r => Warning(r.Id, $"it may no longer be true. {EntryReviews.Describe(r, "", m => m)} Compare it with the code, and send it again in a draft for `prybar spec apply`, also when it did not change.")));
        problems.AddRange(EntryReviews.Doubts(spec, answers).Select(d => Warning(d.Entry.Id, $"the owner's {d.Said} has to be asked again. {d.Describe(spec, id => id, text => text)} {OwnerRun.HowToConfirm(d)}")));
        problems.AddRange(OnlyEvidence(spec));
        // Without entries, none uses a fact.
        if (spec.Entries.Count > 0)
            problems.AddRange(UnusedFacts(spec, listAll));

        var entries = spec.Entries.Concat(spec.EarlierQuestions).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        problems.AddRange(answers.Answers.Concat(answers.Corrections).Select(a => a.Id).Concat(answers.Decisions.Select(d => d.Id)).Distinct(StringComparer.Ordinal).Where(id => !entries.Contains(id))
            .Select(id => Warning(id, "spec/answers.json has words of the owner about it, but there is no such entry. Find the entry that they belong to now, and ask the owner to say it again there.")));
        return problems;
    }

    private static string? CertaintyProblem(SpecEntry entry, EntryRules rules, HashSet<string> asked)
    {
        var restsOnFacts = entry.Kind is EntryKind.Feature or EntryKind.Requirement or EntryKind.Design;
        if (restsOnFacts && entry.BasedOn.Count == 0 && entry.Certainty is not (Certainty.Unknown or Certainty.Confirmed))
            return "it has no evidence. Name facts or answered questions in basedOn, or make it \"unknown\" with a question that affects it.";
        return entry.Certainty switch
        {
            Certainty.Observed => rules.ObservedProblem(entry),
            Certainty.FromCode when !rules.FactsOf(entry).Any() && !rules.CoveredBy(entry).Any(r => rules.FactsOf(r).Any()) =>
                "it is \"fromCode\", but basedOn names no fact. Name the fact with the code, or use \"inferred\" with a reason.",
            Certainty.Inferred when string.IsNullOrWhiteSpace(entry.Reason) => "it is \"inferred\" without a reason. Say in reason how it follows from its evidence.",
            Certainty.Confirmed when !rules.RestsOnAnswer(entry) => "it is \"confirmed\", but the owner neither corrected it nor answered a question in its basedOn. Use another certainty, or ask the owner.",
            Certainty.Unknown when entry.Kind != EntryKind.Question && !asked.Contains(entry.Id) => "it is \"unknown\", and no question names it in affects. Add the question.",
            _ => null,
        };
    }

    private static IEnumerable<string> MissingParts(SpecEntry entry, HashSet<string> covered)
    {
        switch (entry.Kind)
        {
            case EntryKind.Requirement:
                if (string.IsNullOrWhiteSpace(entry.Feature))
                    yield return "it belongs to no feature. Name one in feature.";
                if (string.IsNullOrWhiteSpace(entry.NoTestReason) && !covered.Contains(entry.Id))
                    yield return "no test covers it. Add a test with it in covers, or say in noTestReason why there is none.";
                break;
            case EntryKind.Test:
                var missing = new[] { ("given", entry.Given), ("when", entry.When), ("then", entry.Then), ("expectedFrom", entry.ExpectedFrom) }.Where(p => string.IsNullOrWhiteSpace(p.Item2)).Select(p => p.Item1).ToList();
                if (missing.Count > 0)
                    yield return $"the test has no {string.Join(", ", missing)}. Write what is missing.";
                if (entry.Covers.Count == 0)
                    yield return "the test covers no requirement. Name one in covers.";
                break;
            case EntryKind.Question when entry.Affects.Count == 0 && entry.BasedOn.Count == 0 && entry.Topic is null:
                yield return "the question names neither entries in affects nor facts in basedOn. Name what its answer can change.";
                break;
            default:
                break;
        }
    }

    /// <summary>One fact seldom shows many different things.</summary>
    private static IEnumerable<CheckProblem> OnlyEvidence(AppSpec spec)
    {
        var facts = spec.Facts.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        return spec.Entries.Where(e => e.Kind != EntryKind.Question).Select(e => (e.Id, Facts: e.BasedOn.Distinct(StringComparer.Ordinal).ToList())).Where(e => e.Facts is [var only] && facts.Contains(only))
            .GroupBy(e => e.Facts[0], e => e.Id).Where(g => g.Count() > ManyEntries)
            .Select(g => Warning(g.Key, $"it is the only evidence of {g.Count()} entries: {List(g)}. Look whether it shows each of them."));
    }

    private static IEnumerable<CheckProblem> UnusedFacts(AppSpec spec, bool listAll)
    {
        var used = spec.Entries.SelectMany(e => e.BasedOn.Concat(EntryRules.IdsIn(e.ExpectedFrom))).ToHashSet(StringComparer.Ordinal);
        return spec.Facts.Where(f => !used.Contains(f.Id)).GroupBy(f => f.Kind).OrderBy(g => g.Key).Select(g => Warning(JsonNamingPolicy.CamelCase.ConvertName(g.Key.ToString()),
            $"no entry uses {(g.Count() == 1 ? "1 fact" : $"{g.Count()} facts")} of this kind: {(listAll ? string.Join(", ", g.Select(f => f.Id)) : List(g.Select(f => f.Id)))}. {(g.Key is FactKind.Metadata or FactKind.Reference ? "That is usual." : "Look whether something is missing.")}"));
    }
}
