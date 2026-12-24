using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Prybar.Core.Models;

namespace Prybar.Specification;

/// <summary>What an agent wrote: new facts, and all entries that the specification is to have.</summary>
internal sealed record SpecDraft(IReadOnlyList<SpecFact> Facts, IReadOnlyList<SpecEntry> Entries);

/// <param name="Place">Where it is in the draft, such as <c>entries[3]</c>.</param>
/// <param name="Value">What is there.</param>
internal sealed record DraftItem<T>(string Place, T Value)
{
    /// <summary>The properties that the draft has a value for; null when that is not known.</summary>
    public IReadOnlySet<string>? Written { get; init; }

    public static IReadOnlyList<DraftItem<T>> Of(string list, IEnumerable<T> values) =>
        [.. values.Select((v, i) => new DraftItem<T>(string.Create(CultureInfo.InvariantCulture, $"{list}[{i}]"), v))];
}

/// <param name="Spec">The new specification; null when there is a problem.</param>
/// <param name="Problems">What is wrong with the draft, each with its place.</param>
internal sealed record DraftChanges(AppSpec? Spec, IReadOnlyList<string> Problems)
{
    /// <summary>The real ids of the new items, in the order of the draft.</summary>
    public IReadOnlyList<(string Draft, string Id)> NewIds { get; init; } = [];

    /// <summary>Facts of an agent and entries whose ids are retired, with their subject or title.</summary>
    public IReadOnlyList<(string Id, string Title)> Retired { get; init; } = [];

    /// <summary>Entries that the draft leaves out and that stay, because the owner said something about them.</summary>
    public IReadOnlyList<string> KeptForOwner { get; init; } = [];

    /// <summary>Facts of an agent that nothing in the draft names and that stay, because words of the owner rest on them, with the ids of those.</summary>
    public IReadOnlyList<(string Id, IReadOnlyList<string> For)> KeptFacts { get; init; } = [];

    /// <inheritdoc cref="DraftResult.Changed"/>
    public IReadOnlyList<(string Id, IReadOnlyList<ChangedProperty> Properties)> Changed { get; init; } = [];

    /// <inheritdoc cref="DraftResult.IsOnlyReordered"/>
    public bool IsOnlyReordered { get; init; }

    /// <inheritdoc cref="DraftResult.StillNamed"/>
    public IReadOnlyList<(string Id, IReadOnlyList<string> Properties, IReadOnlyList<string> Retired)> StillNamed { get; init; } = [];

    /// <summary>Entries about which the owner said something, with the properties that the draft changed.</summary>
    public IReadOnlyList<(string Id, IReadOnlyList<string> Properties)> ChangedAfterOwner { get; init; } = [];

    /// <summary>Entries whose statement the draft changed and that rest on words of the owner about another entry, with the ids of those.</summary>
    public IReadOnlyList<(string Id, IReadOnlyList<string> Properties, IReadOnlyList<string> On)> ChangedOnAnswer { get; init; } = [];

    /// <summary>Questions with an answer that has to be given again, because this draft puts them on other facts.</summary>
    public IReadOnlyList<string> OpenAgain { get; init; } = [];

    /// <inheritdoc cref="DraftResult.Doubts"/>
    public IReadOnlyList<OwnerDoubt> Doubts { get; init; } = [];
}

/// <summary>
/// Puts the draft of an agent into a specification. An agent can say what it read, but nothing in the name of Prybar or
/// of the owner.
/// </summary>
internal static partial class DraftMerger
{
    /// <summary>What the owner read before they answered, corrected or decided.</summary>
    private static readonly (string Name, Func<SpecEntry, object?> Get)[] Statement =
    [
        ("title", e => e.Title), ("text", e => e.Text), ("design", e => e.Design), ("looksLikeDefect", e => e.LooksLikeDefect),
        ("given", e => e.Given), ("when", e => e.When), ("then", e => e.Then),
        ("whyItMatters", e => e.WhyItMatters), ("proposedAnswer", e => e.ProposedAnswer),
    ];

    private static readonly (string Name, Func<SpecEntry, object?> Get)[] Support =
    [
        ("certainty", e => e.Certainty), ("basedOn", e => string.Join(", ", e.BasedOn)), ("reason", e => e.Reason), ("feature", e => e.Feature), ("noTestReason", e => e.NoTestReason),
        ("covers", e => string.Join(", ", e.Covers)), ("expectedFrom", e => e.ExpectedFrom), ("affects", e => string.Join(", ", e.Affects)), ("importance", e => e.Importance), ("topic", e => e.Topic),
    ];

    /// <summary>What can change in a fact without making it another one.</summary>
    private static readonly (string Name, Func<SpecFact, object?> Get)[] OfFact =
        [("quote", f => f.Quote), ("file", f => f.File), ("line", f => f.Line), ("limitations", f => string.Join('\n', f.Limitations))];

    private static readonly (string Name, Func<SpecEntry, string?> Get)[] Texts =
    [
        ("title", e => e.Title), ("text", e => e.Text), ("reason", e => e.Reason), ("noTestReason", e => e.NoTestReason), ("given", e => e.Given), ("when", e => e.When), ("then", e => e.Then),
        ("whyItMatters", e => e.WhyItMatters), ("proposedAnswer", e => e.ProposedAnswer),
    ];

    /// <summary>Returns the new specification, or null and everything that is wrong with the draft.</summary>
    /// <param name="current">The specification so far.</param>
    /// <param name="draft">The draft. Its facts become facts of an agent, whatever they say about their kind and evidence.</param>
    /// <param name="answers">What the owner said.</param>
    /// <param name="evidenceFiles">The names in the index of the copies. Whether a quote is in its file is checked by <see cref="DraftRun"/>, which has the text.</param>
    /// <exception cref="InvalidDataException">The ids of the current specification are damaged.</exception>
    internal static (AppSpec? Spec, IReadOnlyList<string> Problems) Merge(AppSpec current, SpecDraft draft, OwnerAnswers answers, IReadOnlyList<string> evidenceFiles)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var changes = Merge(current, DraftItem<SpecFact>.Of("facts", draft.Facts), DraftItem<SpecEntry>.Of("entries", draft.Entries), answers, evidenceFiles, new Dictionary<string, string>());
        return (changes.Spec, changes.Problems);
    }

    /// <param name="current">The specification so far.</param>
    /// <param name="facts">The facts of the draft.</param>
    /// <param name="entries">Its entries.</param>
    /// <param name="answers">What the owner said.</param>
    /// <param name="evidenceFiles">The names in the index of the copies.</param>
    /// <param name="unreadable">The ids of items that could not be read, with their places. The caller reports them, and references to them are not judged.</param>
    /// <param name="hasList">False when the entries of the draft could not be read, so that none does not mean that it has none.</param>
    /// <param name="remove">The ids that an update retires; null when the draft holds everything that is to stay.</param>
    internal static DraftChanges Merge(AppSpec current, IReadOnlyList<DraftItem<SpecFact>> facts, IReadOnlyList<DraftItem<SpecEntry>> entries, OwnerAnswers answers,
        IReadOnlyList<string> evidenceFiles, IReadOnlyDictionary<string, string> unreadable, bool hasList = true, IReadOnlyList<DraftItem<string>>? remove = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(answers);
        ArgumentNullException.ThrowIfNull(evidenceFiles);
        FactMerger.CheckIds(current);

        var problems = new List<string>();
        var twice = CheckTwice([.. facts.Select(f => (f.Place, f.Value.Id)), .. entries.Select(e => (e.Place, e.Value.Id))], unreadable, problems);
        // What was answered to a question that is retired stays readable, and holds nothing else.
        var whole = answers;
        answers = Without(answers, current.EarlierQuestions.Select(q => q.Id));
        var old = EntryReviews.OldQuestions(current, answers);
        var said = answers.Answers.Concat(answers.Corrections).Select(a => a.Id).Concat(answers.Decisions.Select(d => d.Id)).ToHashSet(StringComparer.Ordinal);
        var same = CheckFacts(current, facts, evidenceFiles, BehindOwner(current, answers, said), problems);
        if (remove is null && hasList && entries.Count == 0 && unreadable.Count == 0 && current.Entries.Count > 0)
            problems.Add($"entries: the list is empty, which would retire all {current.Entries.Count} entries. A draft holds every entry that is to stay.");

        // References are judged with the ids of the draft, so that a message names what the agent wrote.
        var drafted = entries.Select(e => e with { Value = Rename(e.Value, same) }).ToList();
        var given = drafted.Select(e => e.Value.Id).Concat(unreadable.Keys).ToHashSet(StringComparer.Ordinal);
        CheckEntries(current, drafted, given, said, answers, old, problems);

        var removed = CheckRemoved(current, remove ?? [], facts, drafted, unreadable, same, said, old, problems);
        var goes = removed.Select(r => r.Value).ToHashSet(StringComparer.Ordinal);
        var kept = current.Entries.Where(e => !given.Contains(e.Id) && (remove is null ? said.Contains(e.Id) : !goes.Contains(e.Id))).ToList();
        List<SpecEntry> all = remove is null ? [.. drafted.Select(e => e.Value), .. kept] : InStoredOrder(current, [.. drafted.Select(e => e.Value)], kept);
        var (allFacts, goneFacts, keptFacts) = FactsAfter(current, facts, same, all, Without(answers, goes), remove is null ? null : removed, problems);
        var gone = goneFacts.Select(f => (f.Id, Title: f.Subject))
            .Concat(current.Entries.Where(e => remove is null ? !given.Contains(e.Id) && !said.Contains(e.Id) : goes.Contains(e.Id)).Select(e => (e.Id, e.Title))).ToList();
        var merged = current with { Facts = allFacts, Entries = all, Retired = [.. current.Retired.Concat(gone.Select(g => g.Id)).Distinct(StringComparer.Ordinal)],
            GoneWithoutChange = FactMerger.WithReason(current, goneFacts.Select(f => f.Id), GoneReason.LeftOut),
            EarlierQuestions = [.. current.EarlierQuestions, .. current.Entries.Where(e => goes.Contains(e.Id) && answers.Answers.Any(a => a.Id == e.Id))] };

        // What was wrong before in an entry that the owner spoke about does not stop an update, as it does not stop another draft.
        var judged = remove is null ? drafted : [.. drafted, .. current.Entries.Index().Where(e => !given.Contains(e.Item.Id) && !goes.Contains(e.Item.Id) && (!said.Contains(e.Item.Id) || NamedBy(e.Item).Any(goes.Contains))).Select(e => new DraftItem<SpecEntry>($"spec.json entries[{e.Index}]", e.Item))];
        CheckReferences(merged, judged, new EntryRules(merged, answers, [.. unreadable.Keys, .. twice]), problems);
        if (problems.Count > 0)
            return new DraftChanges(null, problems);

        var ids = new SpecIds(current, whole);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var fact in allFacts.Where(f => IsNew(f.Id)))
            names[fact.Id] = ids.Next("F");
        foreach (var entry in all.Where(e => IsNew(e.Id)))
            names[entry.Id] = ids.Next(EntryRules.PrefixOf(entry.Kind));
        var spec = merged with
        {
            Facts = [.. FactMerger.InOrder(allFacts.Select(f => f with { Id = names.GetValueOrDefault(f.Id, f.Id) })).ThenBy(f => f.Id, StringComparer.Ordinal)],
            Entries = [.. all.Select(e => given.Contains(e.Id) ? Rename(e, names) : e)],
            LastIds = ids.LastIds,
        };
        var sent = drafted.Select(e => e.Value.Id).ToHashSet(StringComparer.Ordinal);
        spec = spec with
        {
            Review = EntryReviews.AfterDraft(spec, sent, answers),
            LastBuild = spec.LastBuild is { } build ? build with { Perhaps = [.. build.Perhaps.Where(p => !sent.Contains(p.Id) && spec.Entries.Any(e => e.Id == p.Id))] } : null,
        };
        IReadOnlyList<(string, IReadOnlyList<ChangedProperty>)> changed =
        [
            .. Changed(current.Facts, spec.Facts, f => f.Id, OfFact, facts.Select(f => (same.GetValueOrDefault(f.Value.Id, f.Value.Id), f.Written))),
            .. Changed(current.Entries, spec.Entries, e => e.Id, [.. Statement, .. Support], drafted.Select(e => (e.Value.Id, e.Written))),
        ];
        return new DraftChanges(spec, [])
        {
            NewIds = [.. same.Select(s => (s.Key, s.Value)), .. names.Select(n => (n.Key, n.Value))],
            Retired = gone,
            KeptForOwner = remove is null ? [.. kept.Select(e => e.Id)] : [],
            Changed = changed,
            IsOnlyReordered = names.Count == 0 && gone.Count == 0 && changed.Count == 0 && !current.Entries.Select(e => e.Id).SequenceEqual(spec.Entries.Select(e => e.Id)),
            StillNamed = StillNamed(spec, gone.Select(g => g.Id).ToHashSet(StringComparer.Ordinal)),
            ChangedAfterOwner = ChangedAfterOwner(current, spec, said),
            ChangedOnAnswer = ChangedOnAnswer(current, spec, answers),
            KeptFacts = keptFacts,
            OpenAgain = EntryRules.OpenedBy(current, spec, answers),
            Doubts = EntryReviews.Doubts(spec, answers),
        };
    }

    private static OwnerAnswers Without(OwnerAnswers answers, IEnumerable<string> questions) => answers with { Answers = [.. answers.Answers.ExceptBy(questions, a => a.Id, StringComparer.Ordinal)] };

    internal static string At(string place, string property, string id) => $"{place}.{property} ({(id.Length <= 60 ? id : id[..60] + "...")})";

    // ── Checks ───────────────────────────────────────────────────────────────

    /// <summary>Returns the ids that several items have. What refers to one of them is not judged: it could mean each of them.</summary>
    private static HashSet<string> CheckTwice(IEnumerable<(string Place, string Id)> items, IReadOnlyDictionary<string, string> unreadable, List<string> problems)
    {
        var used = new Dictionary<string, string>(unreadable, StringComparer.Ordinal);
        var twice = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (place, id) in items)
        {
            if (!used.TryAdd(id, place))
            {
                twice.Add(id);
                problems.Add($"{At(place, "id", id)}: {used[id]} has this id too. Facts and entries share one set of ids. Give every item an id of its own.");
            }
            else if (id.StartsWith(NewPrefix, StringComparison.Ordinal) && !NewId().IsMatch(id))
                problems.Add($"{At(place, "id", id)}: a new id is \"new:\" and then letters, digits, - or _, such as new:orders.");
        }
        return twice;
    }

    /// <summary>Returns what an update can retire. Whether something needs a fact is judged with the result.</summary>
    private static List<DraftItem<string>> CheckRemoved(AppSpec current, IReadOnlyList<DraftItem<string>> remove, IReadOnlyList<DraftItem<SpecFact>> facts, List<DraftItem<SpecEntry>> entries,
        IReadOnlyDictionary<string, string> unreadable, Dictionary<string, string> same, HashSet<string> said, HashSet<string> old, List<string> problems)
    {
        var named = new Dictionary<string, string>(unreadable, StringComparer.Ordinal);
        foreach (var (place, id) in facts.Select(f => (f.Place, f.Value.Id)).Concat(entries.Select(e => (e.Place, e.Value.Id))))
            named.TryAdd(id, place);
        var stated = facts.Where(f => same.ContainsKey(f.Value.Id)).GroupBy(f => same[f.Value.Id]).ToDictionary(g => g.Key, g => g.First().Place);
        var found = current.Facts.ToDictionary(f => f.Id, StringComparer.Ordinal);
        var known = current.Entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var removed = new List<DraftItem<string>>();
        foreach (var item in remove)
        {
            var id = item.Value;
            var problem = named.TryGetValue(id, out var other) ? $"{other} has it too. Keep the item in one of the two places."
                : stated.TryGetValue(id, out other) ? $"{other} says the same as this fact. Keep one of the two."
                : found.TryGetValue(id, out var fact) && !fact.ByAgent ? "Prybar found this fact, and a draft cannot remove it."
                : said.Contains(id) && known.Contains(id) && !old.Contains(id) ? $"the owner answered, corrected or decided it, so it stays.{(id.StartsWith(EntryRules.PrefixOf(EntryKind.Question), StringComparison.Ordinal) ? " Nothing behind it changed since a new build." : " If it is not true any more, make it \"unknown\" and add a question that affects it.")}"
                : fact is not null || known.Contains(id) ? null
                : current.Retired.Contains(id, StringComparer.Ordinal) ? "it is retired already. Leave it out of the list."
                : "there is no such fact or entry. Name an id from spec/spec.json.";
            named.TryAdd(id, item.Place);
            if (problem is null)
                removed.Add(item);
            else
                problems.Add($"{InRemove(item)}: {problem}");
        }
        return removed;
    }

    private static IEnumerable<string> NamedBy(SpecEntry entry) => [.. entry.BasedOn, .. entry.Covers, .. entry.Affects, .. EntryRules.IdsIn(entry.ExpectedFrom), entry.Feature ?? ""];

    private static string InRemove(DraftItem<string> item) => $"{item.Place} ({(item.Value.Length <= 60 ? item.Value : item.Value[..60] + "...")})";

    /// <summary>Returns the ids that facts already have which the draft gives as new ones. The same finding keeps its id.</summary>
    private static Dictionary<string, string> CheckFacts(AppSpec current, IReadOnlyList<DraftItem<SpecFact>> facts, IReadOnlyList<string> evidenceFiles, HashSet<string> behindOwner, List<string> problems)
    {
        var known = current.Facts.ToDictionary(f => f.Id, StringComparer.Ordinal);
        var stated = current.Facts.Where(f => f.ByAgent).GroupBy(f => (f.Subject, f.Value)).ToDictionary(g => g.Key, g => g.First().Id);
        var files = evidenceFiles.ToHashSet(StringComparer.Ordinal);
        var drafted = new Dictionary<(string, string), (string Place, string Id)>();
        var same = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (place, fact) in facts)
        {
            // With one id, that is the problem.
            if (!drafted.TryAdd((fact.Subject, fact.Value), (place, fact.Id)) && drafted[(fact.Subject, fact.Value)] is var first && first.Id != fact.Id)
                problems.Add($"{At(place, "value", fact.Id)}: {first.Place} says the same. Keep one of them.");
            if (!files.Contains(fact.File))
                problems.Add($"{At(place, "file", fact.Id)}: this is not a file of spec/evidence. Write the name exactly as in spec/evidence/index.json.");
            problems.AddRange(EntryRules.TextProblems(fact).Select(p => $"{At(place, p.Property, fact.Id)}: {p.Message}"));

            if (IsNew(fact.Id))
            {
                if (stated.TryGetValue((fact.Subject, fact.Value), out var id))
                    same[fact.Id] = id;
            }
            else if (!known.TryGetValue(fact.Id, out var earlier))
                problems.Add($"{At(place, "id", fact.Id)}: {NoSuchItem(current, fact.Id, "fact")}");
            else if (!earlier.ByAgent)
                problems.Add($"{At(place, "id", fact.Id)}: Prybar found this fact, and a draft cannot change it. Leave it out; entries can name it all the same.");
            else if ((earlier.Subject, earlier.Value) != (fact.Subject, fact.Value))
                problems.Add($"{At(place, "id", fact.Id)}: the subject or value is not that of {fact.Id}, so it is another fact. Give it a new id, such as new:limit.");

            // The owner spoke about what this quote shows.
            var stored = same.GetValueOrDefault(fact.Id, fact.Id);
            if (behindOwner.Contains(stored) && known.GetValueOrDefault(stored) is { ByAgent: true } relied && (relied.Subject, relied.Value) == (fact.Subject, fact.Value) && Difference(relied, fact) is { } changed)
                problems.Add($"{At(place, changed, fact.Id)}: {stored} is behind words of the owner, so its {changed} cannot change. Leave the fact out to keep it. If the quote is wrong, write a new fact with another subject or value and name that one instead. A question that rests on the new fact and no longer on {stored} is then asked again.");
        }
        return same;
    }

    /// <summary>The facts on which the owner relied: those of an answer, and those of an entry that they answered, corrected or decided.</summary>
    private static HashSet<string> BehindOwner(AppSpec current, OwnerAnswers answers, HashSet<string> said) =>
    [
        .. answers.Answers.Concat(answers.Corrections).SelectMany(a => a.Facts), .. answers.Decisions.SelectMany(d => d.Facts),
        .. current.Entries.Where(e => said.Contains(e.Id)).SelectMany(e => e.BasedOn.Concat(EntryRules.IdsIn(e.ExpectedFrom))),
    ];

    private static string? Difference(SpecFact a, SpecFact b) => a.Quote != b.Quote ? "quote" : a.File != b.File ? "file" : a.Line != b.Line ? "line" : !a.Limitations.SequenceEqual(b.Limitations) ? "limitations" : null;

    private static void CheckEntries(AppSpec current, List<DraftItem<SpecEntry>> entries, HashSet<string> given, HashSet<string> said, OwnerAnswers answers, HashSet<string> old, List<string> problems)
    {
        var left = current.Entries.Where(e => !given.Contains(e.Id)).GroupBy(e => (e.Kind, e.Title, e.Text)).ToDictionary(g => g.Key, g => g.First().Id);
        var answered = answers.Answers.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        var corrected = answers.Corrections.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var freed = FreedDecisions(current, answers);
        var known = current.Entries.ToDictionary(e => e.Id, StringComparer.Ordinal);

        string Help(string id) => answered.Contains(id) ? old.Contains(id) ? $"What is behind it changed. If the question does not fit any more, run `prybar spec apply --update` with {id} in \"remove\", and with a new question where one is needed. The old one stays readable with its answer."
            : "For something else, add a new question."
            : corrected.Contains(id) ? $"If it is not true any more, make it \"unknown\" and add a question that affects it. The owner replaces the correction with `prybar spec correct {id}`."
            : $"Nothing behind it changed since the decision. If it is not true all the same, make it \"unknown\" and add a question that affects it, or the owner takes the decision back with `prybar spec decide {id} undecided`.";

        foreach (var (place, entry) in entries)
        {
            void Add(string property, string message) => problems.Add($"{At(place, property, entry.Id)}: {message}");

            if (entry.Certainty == Certainty.Confirmed)
                Add("certainty", "only the owner confirms something, with `prybar spec answer` or `prybar spec correct`. Allowed: observed, fromCode, inferred, unknown. What rests on an answer is \"inferred\", with the question in basedOn and a reason.");
            if (entry.Importance is < 1 or > 3)
                Add("importance", $"{entry.Importance} is not allowed. Use 1 (most important), 2 or 3.");

            foreach (var (property, message) in EntryRules.TextProblems(entry))
                Add(property, message);

            if (IsNew(entry.Id))
            {
                if (left.TryGetValue((entry.Kind, entry.Title, entry.Text), out var same))
                    Add("id", $"this is {same}, with the same title and text. Use that id, because answers and decisions belong to it.");
            }
            else if (!known.TryGetValue(entry.Id, out var earlier))
                Add("id", NoSuchItem(current, entry.Id, "entry"));
            else if (earlier.Kind != entry.Kind)
                Add("kind", $"{entry.Id} is a {EntryRules.NameOf(earlier.Kind)} and stays one. Give an entry of another kind a new id.");
            else if (said.Contains(entry.Id) && Differences(Statement, earlier, entry) is { Count: > 0 } changed && (corrected.Contains(entry.Id) || answered.Contains(entry.Id) || !freed.Contains(entry.Id)))
                Add(changed[0], $"the owner {(answered.Contains(entry.Id) ? "answered" : corrected.Contains(entry.Id) ? "corrected" : "decided")} {entry.Id} as it is, so its {string.Join(", ", changed)} cannot change. Write them as they are now, or leave the entry out to keep it. Its other properties, such as basedOn, can change. {Help(entry.Id)}");
        }
    }

    /// <summary>
    /// Entries with a decision whose text a draft can change, because something behind them is gone or changed and nobody
    /// compared the text with it since then: an old text that is false now would do more harm. The decision stays, and the owner is asked again with the text that they
    /// decided about, so that text has to be stored.
    /// </summary>
    private static HashSet<string> FreedDecisions(AppSpec current, OwnerAnswers answers)
    {
        var retired = current.Retired.ToHashSet(StringComparer.Ordinal);
        var inDoubt = EntryReviews.Doubts(current, answers).Where(d => d.Said == EntryReviews.Decision).Select(d => d.Entry.Id).ToHashSet(StringComparer.Ordinal);
        inDoubt.UnionWith(EntryReviews.Open(current).Select(r => r.Id));
        var stored = answers.Decisions.GroupBy(d => d.Id, StringComparer.Ordinal).Where(g => g.Last().Text is not null).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        return [.. current.Entries.Where(e => stored.Contains(e.Id) && (inDoubt.Contains(e.Id) || e.BasedOn.Any(retired.Contains))).Select(e => e.Id)];
    }

    private static void CheckReferences(AppSpec merged, List<DraftItem<SpecEntry>> entries, EntryRules rules, List<string> problems)
    {
        var places = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (place, entry) in entries)
        {
            places.TryAdd(entry.Id, place);
            var wrong = rules.References(entry).ToList();
            problems.AddRange(wrong.Select(w => $"{At(place, w.Property, entry.Id)}: {w.Message}"));
            if (wrong.Count == 0 && rules.ObservedProblem(entry) is { } observed)
                problems.Add($"{At(place, "certainty", entry.Id)}: {observed}");
        }
        foreach (var circle in rules.Circles())
        {
            if (circle.FirstOrDefault(places.ContainsKey) is { } id)
                problems.Add($"{At(places[id], "basedOn", id)}: {CircleProblem(circle)}");
        }
    }

    private const int ShownInCircle = 10;

    internal static string CircleProblem(IReadOnlyList<string> circle) => $"{string.Join(" → ", circle.Count <= ShownInCircle ? circle : [.. circle.Take(ShownInCircle), $"{circle.Count - ShownInCircle} more"])} → {circle[0]} rest on each other. Remove one of these references.";

    private static string NoSuchItem(AppSpec current, string id, string wanted) =>
        current.Retired.Contains(id, StringComparer.Ordinal) ? $"{id} is retired and is not used again. Give the {wanted} a new id, such as new:orders."
        : current.Facts.Any(f => f.Id == id) || current.Entries.Any(e => e.Id == id) ? $"{id} is not {(wanted == "fact" ? "a fact" : "an entry")}. Use a new id, such as new:orders."
        : $"{id} was never given out by Prybar. A new {wanted} has an id such as new:orders.";

    // ── Result ───────────────────────────────────────────────────────────────

    /// <summary>Entries that an update changes stay in their place, and new ones follow.</summary>
    private static List<SpecEntry> InStoredOrder(AppSpec current, List<SpecEntry> drafted, List<SpecEntry> kept)
    {
        var now = drafted.Concat(kept).ToLookup(e => e.Id, StringComparer.Ordinal);
        var known = current.Entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        return [.. current.Entries.SelectMany(e => now[e.Id]), .. drafted.Where(e => !known.Contains(e.Id))];
    }

    /// <summary>A fact of an agent stays while the draft or an entry names it, and while words of the owner rest on it: what an agent forgets must not make the owner answer again. An update gives up only the facts in <paramref name="removed"/>.</summary>
    private static (List<SpecFact> Facts, List<SpecFact> Gone, List<(string, IReadOnlyList<string>)> Kept) FactsAfter(AppSpec current, IReadOnlyList<DraftItem<SpecFact>> drafted, Dictionary<string, string> same, List<SpecEntry> entries, OwnerAnswers answers,
        List<DraftItem<string>>? removed, List<string> problems)
    {
        var byId = new Dictionary<string, SpecFact>(StringComparer.Ordinal);
        foreach (var fact in drafted.Select(d => d.Value))
        {
            var id = same.GetValueOrDefault(fact.Id, fact.Id);
            byId.TryAdd(id, fact with { Id = id, Kind = FactKind.Code, ByAgent = true, Evidence = EvidenceKind.Derivation });
        }
        var named = entries.SelectMany(e => e.BasedOn.Concat(EntryRules.IdsIn(e.ExpectedFrom))).ToHashSet(StringComparer.Ordinal);
        // An answer that does not count any more holds nothing. That is judged with all facts, before any is given up.
        var next = current with { Facts = [.. current.Facts, .. byId.Values], Entries = entries };
        var open = new EntryRules(next, answers).OpenAgain().Select(q => q.Id).ToHashSet(StringComparer.Ordinal);
        var inDoubt = EntryReviews.Doubts(next, answers).Where(d => d.Said == EntryReviews.Decision).Select(d => d.Entry.Id).ToHashSet(StringComparer.Ordinal);
        var held = answers.Answers.Where(a => !open.Contains(a.Id)).Concat(answers.Corrections).Select(a => (a.Id, a.Facts)).Concat(answers.Decisions.Where(d => !inDoubt.Contains(d.Id)).Select(d => (d.Id, d.Facts)))
            .SelectMany(a => a.Facts.Select(f => (Fact: f, a.Id))).ToLookup(h => h.Fact, h => h.Id, StringComparer.Ordinal);
        var facts = new List<SpecFact>();
        var gone = new List<SpecFact>();
        var kept = new List<(string, IReadOnlyList<string>)>();
        foreach (var fact in current.Facts)
        {
            if (!fact.ByAgent)
                facts.Add(fact);
            else if (byId.Remove(fact.Id, out var now))
                facts.Add(now);
            else if (removed is not null)
            {
                if (removed.Find(r => r.Value == fact.Id) is not { } item)
                    facts.Add(fact);
                else if (Needs(fact.Id) is { } problem)
                {
                    facts.Add(fact);
                    problems.Add($"{InRemove(item)}: {problem}");
                }
                else
                    gone.Add(fact);
            }
            else if (named.Contains(fact.Id))
                facts.Add(fact);
            else if (held.Contains(fact.Id))
            {
                facts.Add(fact);
                kept.Add((fact.Id, [.. held[fact.Id].Distinct(StringComparer.Ordinal)]));
            }
            else
                gone.Add(fact);
        }
        // Those that are left are new, or have an id that is reported as wrong.
        facts.AddRange(drafted.Select(d => d.Value.Id).Distinct(StringComparer.Ordinal).Where(byId.ContainsKey).Select(id => byId[id]));
        return (facts, gone, kept);

        string? Needs(string id) =>
            named.Contains(id) ? $"these entries rest on it: {string.Join(", ", entries.Where(e => e.BasedOn.Contains(id, StringComparer.Ordinal) || EntryRules.IdsIn(e.ExpectedFrom).Contains(id, StringComparer.Ordinal)).Select(e => e.Id))}. Change them in the same draft, or keep the fact."
            : held.Contains(id) ? $"words of the owner rest on it: {string.Join(", ", held[id].Distinct(StringComparer.Ordinal))}. Keep it."
            : null;
    }

    private static IEnumerable<(string, IReadOnlyList<ChangedProperty>)> Changed<T>(IReadOnlyList<T> before, IReadOnlyList<T> after, Func<T, string> idOf, (string Name, Func<T, object?> Get)[] properties,
        IEnumerable<(string Id, IReadOnlySet<string>? Written)> drafted)
    {
        var earlier = before.ToDictionary(idOf, StringComparer.Ordinal);
        var written = drafted.ToDictionary(d => d.Id, d => d.Written, StringComparer.Ordinal);
        foreach (var item in after.Where(i => written.ContainsKey(idOf(i)) && earlier.ContainsKey(idOf(i))))
        {
            var changed = properties.Select(p => (p.Name, Before: ValueOf(p.Get(earlier[idOf(item)])), After: ValueOf(p.Get(item)))).Where(p => p.Before != p.After)
                // What is not written gets the value that a new item has without it, such as false.
                .Select(p => new ChangedProperty(p.Name, p.Before, p.After, p.Before is not null && (p.After is null || written[idOf(item)]?.Contains(p.Name) == false))).ToList();
            if (changed.Count > 0)
                yield return (idOf(item), changed);
        }
    }

    /// <summary>A value as it stands in a draft; null when there is none.</summary>
    private static string? ValueOf(object? value) => value switch
    {
        null or "" => null,
        bool or Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString()!),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    /// <summary>In a text, an id is no reference that has to exist, but whoever reads it looks for what is gone.</summary>
    private static List<(string, IReadOnlyList<string>, IReadOnlyList<string>)> StillNamed(AppSpec spec, HashSet<string> gone)
    {
        var named = new List<(string, IReadOnlyList<string>, IReadOnlyList<string>)>();
        foreach (var entry in spec.Entries)
        {
            var found = Texts.Select(t => (t.Name, Ids: EntryRules.IdsIn(t.Get(entry)).Where(gone.Contains).ToList())).Where(t => t.Ids.Count > 0).ToList();
            if (found.Count > 0)
                named.Add((entry.Id, [.. found.Select(f => f.Name)], [.. found.SelectMany(f => f.Ids).Distinct(StringComparer.Ordinal)]));
        }
        return named;
    }

    private static List<(string, IReadOnlyList<string>)> ChangedAfterOwner(AppSpec before, AppSpec after, HashSet<string> said)
    {
        var earlier = before.Entries.ToDictionary(e => e.Id, StringComparer.Ordinal);
        return [.. after.Entries.Where(e => said.Contains(e.Id) && earlier.ContainsKey(e.Id)).Select(e => (e.Id, (IReadOnlyList<string>)Differences(Support, earlier[e.Id], e))).Where(c => c.Item2.Count > 0)];
    }

    private static List<(string, IReadOnlyList<string>, IReadOnlyList<string>)> ChangedOnAnswer(AppSpec before, AppSpec after, OwnerAnswers answers)
    {
        var said = answers.Answers.Concat(answers.Corrections).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        var earlier = before.Entries.ToDictionary(e => e.Id, StringComparer.Ordinal);
        return
        [
            .. after.Entries.Where(e => earlier.ContainsKey(e.Id))
                // A draft can also take the answer away while it changes the text.
                .Select(e => (e.Id, Changed: (IReadOnlyList<string>)Differences(Statement, earlier[e.Id], e), On: (IReadOnlyList<string>)[.. Under(earlier[e.Id]).Concat(Under(e)).Where(said.Contains).Distinct(StringComparer.Ordinal)]))
                .Where(c => c.Changed.Count > 0 && c.On.Count > 0),
        ];

        static IEnumerable<string> Under(SpecEntry entry) => entry.BasedOn.Concat(EntryRules.IdsIn(entry.ExpectedFrom));
    }

    private static List<string> Differences((string Name, Func<SpecEntry, object?> Get)[] properties, SpecEntry a, SpecEntry b) =>
        [.. properties.Where(p => !Equals(p.Get(a), p.Get(b))).Select(p => p.Name)];

    /// <summary>Replaces ids in every reference, and in texts, where an agent also names what it just added.</summary>
    private static SpecEntry Rename(SpecEntry entry, Dictionary<string, string> names)
    {
        return names.Count == 0 ? entry : entry with
        {
            Id = names.GetValueOrDefault(entry.Id, entry.Id),
            Title = InText(entry.Title)!,
            Text = InText(entry.Text)!,
            BasedOn = InList(entry.BasedOn),
            Reason = InText(entry.Reason),
            Feature = entry.Feature is null ? null : names.GetValueOrDefault(entry.Feature, entry.Feature),
            NoTestReason = InText(entry.NoTestReason),
            Given = InText(entry.Given),
            When = InText(entry.When),
            Then = InText(entry.Then),
            Covers = InList(entry.Covers),
            ExpectedFrom = InText(entry.ExpectedFrom),
            WhyItMatters = InText(entry.WhyItMatters),
            ProposedAnswer = InText(entry.ProposedAnswer),
            Affects = InList(entry.Affects),
        };

        IReadOnlyList<string> InList(IReadOnlyList<string> ids) => [.. ids.Select(id => names.GetValueOrDefault(id, id))];
        string? InText(string? text) => text is null ? null : NewIdInText().Replace(text, m => names.GetValueOrDefault(m.Value, m.Value));
    }

    private const string NewPrefix = "new:";

    private static bool IsNew(string id) => id.StartsWith(NewPrefix, StringComparison.Ordinal);

    [GeneratedRegex(@"\Anew:[A-Za-z0-9][A-Za-z0-9_-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex NewId();

    [GeneratedRegex("(?<![A-Za-z0-9_-])new:[A-Za-z0-9][A-Za-z0-9_-]*", RegexOptions.CultureInvariant)]
    private static partial Regex NewIdInText();
}
