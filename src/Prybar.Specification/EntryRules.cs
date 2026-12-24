using System.Text.RegularExpressions;
using Prybar.Core.Models;
using Prybar.Specification.Facts;

namespace Prybar.Specification;

/// <summary>What an entry may refer to and rest on. A draft and a stored specification are judged by the same rules.</summary>
internal sealed partial class EntryRules
{
    private readonly Dictionary<string, SpecFact> _facts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SpecEntry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OwnerAnswer> _answers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _corrected;
    private readonly HashSet<string> _retired;
    private readonly HashSet<string> _unreadable;

    /// <param name="spec">The specification. Its ids can be damaged; of two items with one id the first counts.</param>
    /// <param name="answers">What the owner said.</param>
    /// <param name="unreadable">Ids that exist, but whose items could not be read, or that several items have. References to them are not judged.</param>
    public EntryRules(AppSpec spec, OwnerAnswers answers, IReadOnlyCollection<string>? unreadable = null)
    {
        foreach (var fact in spec.Facts)
            _facts.TryAdd(fact.Id, fact);
        foreach (var entry in spec.Entries.Where(e => !_facts.ContainsKey(e.Id)))
            _entries.TryAdd(entry.Id, entry);
        foreach (var answer in answers.Answers)
            _answers[answer.Id] = answer;
        _corrected = answers.Corrections.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        _retired = spec.Retired.ToHashSet(StringComparer.Ordinal);
        _unreadable = unreadable?.ToHashSet(StringComparer.Ordinal) ?? [];
    }

    public static string PrefixOf(EntryKind kind) => kind switch
    {
        EntryKind.Feature => "FEA",
        EntryKind.Requirement => "REQ",
        EntryKind.Design => "DES",
        EntryKind.Test => "TST",
        EntryKind.Question => "QUE",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The ids in a text, also those that a draft gives to its new items.</summary>
    public static IEnumerable<string> IdsIn(string? text) => text is null ? [] : Ids().Matches(text).Select(m => m.Value);

    /// <summary>Every reference that leads nowhere or to the wrong kind, with the property that has it.</summary>
    public IEnumerable<(string Property, string Message)> References(SpecEntry entry)
    {
        foreach (var id in entry.BasedOn)
        {
            if (NoEvidence(entry, id) is { } problem)
                yield return ("basedOn", problem);
        }
        if (entry.Feature is { } feature && Wrong(entry, feature, "a feature", EntryKind.Feature) is { } notFeature)
            yield return ("feature", notFeature);
        foreach (var id in entry.Covers)
        {
            if (Wrong(entry, id, "a requirement", EntryKind.Requirement) is { } wrong)
                yield return ("covers", wrong);
        }
        foreach (var id in entry.Affects)
        {
            if (Wrong(entry, id, "a feature, requirement, design entry or test", EntryKind.Feature, EntryKind.Requirement, EntryKind.Design, EntryKind.Test) is { } wrong)
                yield return ("affects", wrong);
        }
        if (string.IsNullOrWhiteSpace(entry.ExpectedFrom))
            yield break;
        var origins = IdsIn(entry.ExpectedFrom).Distinct(StringComparer.Ordinal).ToList();
        if (origins.Count == 0)
            yield return ("expectedFrom", "it names no fact. Name the fact that shows this result, a question that the owner answered, or a requirement that the owner corrected.");
        // What the owner said in a correction is a statement of theirs, although the entry itself is none.
        foreach (var id in origins.Where(id => !(_corrected.Contains(id) && _entries.TryGetValue(id, out var target) && target.Kind == EntryKind.Requirement)))
        {
            if (NoEvidence(entry, id) is { } problem)
                yield return ("expectedFrom", problem);
        }
    }

    /// <summary>Why nothing can rest on this id; null for a fact and for a question with an answer.</summary>
    private string? NoEvidence(SpecEntry entry, string id)
    {
        if (_unreadable.Contains(id))
            return null;
        if (Missing(entry, id) is { } missing)
            return missing;
        if (!_entries.TryGetValue(id, out var target))
            return null;
        if (target.Kind != EntryKind.Question)
            return $"{id} is a {NameOf(target.Kind)}, which is no evidence. Name the facts behind it, or a question that the owner answered.";
        if (!_answers.ContainsKey(id))
            return $"{id} has no answer of the owner yet, so nothing can rest on it. Remove it until it is answered.";
        return OpenReason(id) is { } reason ? $"{id} is open again, because {reason}. Ask the owner again, or name other evidence." : null;
    }

    /// <summary>
    /// Why the answer to this question does not count any more; null when it does, or when there is none. Facts that are only
    /// left out of the question change nothing: it has to rest on others now.
    /// </summary>
    private string? OpenReason(string id)
    {
        if (!_answers.TryGetValue(id, out var answer) || !_entries.TryGetValue(id, out var question))
            return null;
        var left = answer.Facts.Except(question.BasedOn, StringComparer.Ordinal).ToList();
        if (left.Count > 0 && question.BasedOn.Any(b => _facts.ContainsKey(b) && !answer.Facts.Contains(b, StringComparer.Ordinal)))
            return $"it rests on other facts now, and no longer on {string.Join(", ", left)} as when the owner answered";
        return answer.Facts.Where(f => !_facts.ContainsKey(f)).ToList() is { Count: > 0 } gone ? $"facts behind its answer are gone ({string.Join(", ", gone)})" : null;
    }

    /// <summary>The questions whose answer does not count any more, with the reason.</summary>
    public IEnumerable<(string Id, string Reason)> OpenAgain() => _answers.Keys.Select(id => (Id: id, Reason: OpenReason(id))).Where(q => q.Reason is not null).Select(q => (q.Id, q.Reason!));

    /// <summary>The questions that a change opened again.</summary>
    public static IReadOnlyList<string> OpenedBy(AppSpec before, AppSpec after, OwnerAnswers answers) =>
        [.. new EntryRules(after, answers).OpenAgain().Select(q => q.Id).Except(new EntryRules(before, answers).OpenAgain().Select(q => q.Id), StringComparer.Ordinal)];

    /// <summary>The texts that say nothing, with their property. Empty ones are reported as missing.</summary>
    public static IEnumerable<(string Property, string Message)> TextProblems(SpecEntry entry)
    {
        foreach (var (property, text) in new[]
        {
            ("text", entry.Text), ("reason", entry.Reason), ("noTestReason", entry.NoTestReason), ("whyItMatters", entry.WhyItMatters),
        })
        {
            if (!string.IsNullOrWhiteSpace(text) && !Wording.IsSentence(Ids().Replace(text, " ")))
                yield return (property, "this says nothing. Write a sentence with words, in any language; ids alone are not enough.");
        }
        foreach (var (property, text) in new[] { ("given", entry.Given), ("when", entry.When), ("then", entry.Then) })
        {
            if (!string.IsNullOrWhiteSpace(text) && !Wording.HasWord(Ids().Replace(text, " ")))
                yield return (property, "this says nothing. Write it in words, in any language; ids or numbers alone are not enough.");
        }
        if (!string.IsNullOrWhiteSpace(entry.Title) && !Wording.HasWord(Ids().Replace(entry.Title, " ")))
            yield return ("title", "this says nothing. Write a title with words, in any language.");
        if (!string.IsNullOrWhiteSpace(entry.ProposedAnswer) && !entry.ProposedAnswer.Any(char.IsLetterOrDigit))
            yield return ("proposedAnswer", "this says nothing. Write the answer in words or numbers, or leave it out.");
    }

    /// <summary>The same for a fact of an agent.</summary>
    public static IEnumerable<(string Property, string Message)> TextProblems(SpecFact fact)
    {
        if (!fact.Subject.Any(char.IsLetter))
            yield return ("subject", "this names nothing. Write what the fact is about, in words.");
        if (!Wording.HasWord(Ids().Replace(fact.Value, " ")))
            yield return ("value", "this says nothing. Write in words what the quote shows.");
    }

    private string? Wrong(SpecEntry entry, string id, string expected, params EntryKind[] kinds)
    {
        if (_unreadable.Contains(id))
            return null;
        if (Missing(entry, id) is { } missing)
            return missing;
        if (_entries.TryGetValue(id, out var target) && kinds.Contains(target.Kind))
            return null;
        return $"{id} is {(_entries.TryGetValue(id, out target) ? $"a {NameOf(target.Kind)}" : "a fact")}. Name {expected} here.";
    }

    private string? Missing(SpecEntry entry, string id) =>
        id == entry.Id ? $"{id} names itself. Remove it, or name what was meant."
        : _facts.ContainsKey(id) || _entries.ContainsKey(id) ? null
        : _retired.Contains(id) ? $"{id} is retired: it was not found again, or a draft left it out or removed it. Name what replaces it, or remove it."
        : $"{id} does not exist. Name an id from spec/spec.json, or remove it.";

    /// <summary>
    /// Entries that rest on each other. Of those that all reach each other, one circle is given: when it is broken, the next
    /// one shows. Each reference is followed once, whatever a draft holds.
    /// </summary>
    public IEnumerable<IReadOnlyList<string>> Circles()
    {
        // Tarjan's algorithm with a stack of its own, because a chain can be longer than the one of the thread.
        var order = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowest = new Dictionary<string, int>(StringComparer.Ordinal);
        var open = new Stack<string>();
        var isOpen = new HashSet<string>(StringComparer.Ordinal);
        var path = new Stack<(string Id, IEnumerator<string> Next)>();
        foreach (var start in _entries.Keys.Where(id => !order.ContainsKey(id)))
        {
            Enter(start);
            while (path.TryPeek(out var at))
            {
                if (at.Next.MoveNext())
                {
                    if (!order.TryGetValue(at.Next.Current, out var seen))
                        Enter(at.Next.Current);
                    else if (isOpen.Contains(at.Next.Current))
                        lowest[at.Id] = Math.Min(lowest[at.Id], seen);
                    continue;
                }
                path.Pop();
                if (path.TryPeek(out var before))
                    lowest[before.Id] = Math.Min(lowest[before.Id], lowest[at.Id]);
                if (lowest[at.Id] != order[at.Id])
                    continue;
                var group = new HashSet<string>(StringComparer.Ordinal);
                do
                {
                    group.Add(open.Peek());
                    isOpen.Remove(open.Peek());
                }
                while (open.Pop() != at.Id);
                if (group.Count > 1)
                    yield return CircleIn(group);
            }
        }

        void Enter(string id)
        {
            order[id] = lowest[id] = order.Count;
            open.Push(id);
            isOpen.Add(id);
            path.Push((id, NextOf(id).GetEnumerator()));
        }
    }

    private IEnumerable<string> NextOf(string id) => _entries[id].BasedOn.Where(next => next != id && _entries.ContainsKey(next) && !_unreadable.Contains(next));

    /// <summary>The shortest circle through the first of these entries, which all reach each other.</summary>
    private List<string> CircleIn(HashSet<string> group)
    {
        var start = group.Min(StringComparer.Ordinal)!;
        var from = new Dictionary<string, string>(StringComparer.Ordinal);
        var next = new Queue<string>([start]);
        while (!from.ContainsKey(start))
        {
            var at = next.Dequeue();
            foreach (var id in NextOf(at).Where(id => group.Contains(id) && from.TryAdd(id, at)))
                next.Enqueue(id);
        }
        List<string> circle = [];
        for (var id = from[start]; id != start; id = from[id])
            circle.Add(id);
        circle.Add(start);
        circle.Reverse();
        return circle;
    }

    public IEnumerable<SpecFact> FactsOf(SpecEntry entry) => entry.BasedOn.Select(id => _facts.GetValueOrDefault(id)).OfType<SpecFact>();

    /// <summary>A test rests on the requirements that it covers.</summary>
    public IReadOnlyList<SpecEntry> CoveredBy(SpecEntry entry) =>
        entry.Kind == EntryKind.Test ? [.. entry.Covers.Select(id => _entries.GetValueOrDefault(id)).OfType<SpecEntry>()] : [];

    public bool RestsOnAnswer(SpecEntry entry) => entry.BasedOn.Any(_answers.ContainsKey) || entry.Kind == EntryKind.Question && _answers.ContainsKey(entry.Id);

    /// <summary>Whether "observed" is claimed without an observation; decompiled code is none.</summary>
    public string? ObservedProblem(SpecEntry entry)
    {
        if (entry.Certainty != Certainty.Observed || FactsOf(entry).Any(IsObservation) || entry.BasedOn.Any(_unreadable.Contains))
            return null;
        if (CoveredBy(entry) is { Count: > 0 } covered && covered.All(r => r.Certainty == Certainty.Observed && FactsOf(r).Any(IsObservation)))
            return null;
        return "It is \"observed\", but no fact in basedOn is an observation. Reading code is none: use \"fromCode\", or \"inferred\" with a reason.";
    }

    private static bool IsObservation(SpecFact fact) => !fact.ByAgent
        && (fact.Kind == FactKind.Message || fact.Evidence == EvidenceKind.Observation && !fact.File.StartsWith(EvidenceCopies.SourceCopies, StringComparison.Ordinal));

    public static string NameOf(EntryKind kind) => kind switch
    {
        EntryKind.Feature => "feature",
        EntryKind.Requirement => "requirement",
        EntryKind.Design => "design entry",
        EntryKind.Test => "test",
        _ => "question",
    };

    [GeneratedRegex("(?<![A-Za-z0-9_-])(?:(?:F|FEA|REQ|DES|TST|QUE)-[0-9]+(?![A-Za-z0-9_-])|new:[A-Za-z0-9][A-Za-z0-9_-]*)", RegexOptions.CultureInvariant)]
    private static partial Regex Ids();
}
