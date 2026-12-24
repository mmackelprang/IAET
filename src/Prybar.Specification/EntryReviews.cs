using System.Text.Json;

namespace Prybar.Specification;

/// <summary>Something that the owner said about an entry whose text or evidence is another one now, so they have to be asked again.</summary>
/// <param name="Entry">The entry as the specification has it.</param>
/// <param name="Said">What they gave: a decision or a correction.</param>
public sealed record OwnerDoubt(SpecEntry Entry, string Said)
{
    /// <summary>The text of the correction, or the decision with its reason.</summary>
    public string Words { get; init; } = string.Empty;

    /// <summary>The text that the owner decided about, when the entry has another one now.</summary>
    public string? EarlierText { get; init; }

    /// <summary>Facts behind it that the specification does not have any more.</summary>
    public IReadOnlyList<string> GoneFacts { get; init; } = [];

    /// <summary>What a new build changed behind it since then; null when nothing is known to be changed.</summary>
    public EntryReview? Review { get; init; }

    /// <summary>Nobody compared the text of the entry with the changed code yet, so it can be false. An agent has to do that before the owner is asked.</summary>
    public bool IsNotCompared { get; init; }

    /// <summary>What happened, in sentences for the owner.</summary>
    /// <param name="spec">The specification.</param>
    /// <param name="show">Writes an id, or the name of a member, for the reader.</param>
    /// <param name="quote">Writes the earlier text for the reader.</param>
    internal string Describe(AppSpec spec, Func<string, string> show, Func<string, string> quote)
    {
        var sentences = new List<string>();
        if (EarlierText is not null)
            sentences.Add($"You decided this about an earlier text: \"{quote(EarlierText)}\"");
        if (GoneFacts.Count > 0)
            sentences.Add(OwnerRun.ChangeOf(spec, GoneFacts, Said, show));
        if (Review is not null)
            sentences.Add(EntryReviews.Describe(Review, $"since your {Said}", show));
        return string.Join(" ", sentences);
    }
}

/// <summary>What a new build changed behind the entries, and what the owner has to look at again because of it.</summary>
public static class EntryReviews
{
    internal const string Correction = "correction";
    internal const string Decision = "decision";
    private const int ShownMembers = 10;

    /// <summary>
    /// The entries that nobody compared with the code since it changed. Only a draft that sends an entry again ends this. The
    /// owner says what they want or know, and not that the entry fits the changed code.
    /// </summary>
    public static IReadOnlyList<EntryReview> Open(AppSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return [.. spec.Review.Where(r => !r.IsSentAgain)];
    }

    /// <summary>The questions, and the entries that the owner decided or corrected, whose text nobody compared with the changed code yet.</summary>
    internal static IReadOnlyList<string> NotCompared(AppSpec spec, OwnerAnswers answers)
    {
        var shown = answers.Decisions.Select(d => d.Id).Concat(answers.Corrections.Select(c => c.Id)).Concat(spec.Entries.Where(e => e.Kind == EntryKind.Question).Select(e => e.Id)).ToHashSet(StringComparer.Ordinal);
        return [.. Open(spec).Select(r => r.Id).Where(shown.Contains)];
    }

    /// <summary>The decisions and corrections about which the owner has to be asked again.</summary>
    public static IReadOnlyList<OwnerDoubt> Doubts(AppSpec spec, OwnerAnswers answers)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(answers);
        var facts = spec.Facts.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var decisions = answers.Decisions.ToLookup(d => d.Id, StringComparer.Ordinal);
        var corrections = answers.Corrections.ToLookup(c => c.Id, StringComparer.Ordinal);
        var reviews = spec.Review.ToLookup(r => r.Id, StringComparer.Ordinal);
        var open = Open(spec).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        var doubts = new List<OwnerDoubt>();
        foreach (var entry in spec.Entries)
        {
            var correction = corrections[entry.Id].LastOrDefault();
            if (correction is not null && Doubt(entry, Correction, correction.At, correction.Facts, null, correction.Text) is { } wrong)
                doubts.Add(wrong);
            if (entry.Kind == EntryKind.Requirement && decisions[entry.Id].LastOrDefault() is { Decision: not RebuildDecision.Undecided } decision)
            {
                // The owner replaced the text themselves with a later correction.
                var earlier = correction is null || correction.At < decision.At ? EarlierText(decision, correction?.Text ?? entry.Text, entry.Title) : null;
                if (Doubt(entry, Decision, decision.At, decision.Facts, earlier, $"{JsonNamingPolicy.CamelCase.ConvertName(decision.Decision.ToString())}{(decision.Why is null ? "" : $", because: {decision.Why}")}") is { } old)
                    doubts.Add(old);
            }
        }
        return doubts;

        OwnerDoubt? Doubt(SpecEntry entry, string said, DateTimeOffset at, IReadOnlyList<string> behind, string? earlier, string words)
        {
            var gone = behind.Where(f => !facts.Contains(f)).ToList();
            var review = reviews[entry.Id].LastOrDefault(r => r.Since > at);
            return earlier is null && gone.Count == 0 && review is null ? null : new OwnerDoubt(entry, said) { Words = words, EarlierText = earlier, GoneFacts = gone, Review = review?.After(at), IsNotCompared = open.Contains(entry.Id) };
        }
    }

    private static string? EarlierText(OwnerDecision decision, string text, string title) =>
        decision.Text is { } earlier && earlier != text ? earlier : decision.Title is { } name && name != title ? name : null;

    /// <summary>What changed behind an entry, in one sentence.</summary>
    /// <param name="review">What is known about it.</param>
    /// <param name="since">Since when, such as "since your decision"; empty when it is not said.</param>
    /// <param name="show">Writes the name of a member for the reader.</param>
    internal static string Describe(EntryReview review, string since, Func<string, string> show)
    {
        var when = since.Length == 0 ? "" : " " + since;
        if (review.Members.Count == 0)
            return $"The program changed{when}, and the earlier code is not there any more to compare it.";
        var more = review.Members.Count > ShownMembers ? $" and {review.Members.Count - ShownMembers} more" : "";
        return $"The code behind it changed{when}: {string.Join(", ", review.Members.Take(ShownMembers).Select(show))}{more}.";
    }

    /// <summary>The list for a new specification: what this build changed, and what was not looked at since an earlier one.</summary>
    internal static IReadOnlyList<EntryReview> After(AppSpec earlier, AppSpec now, CodeChanges changes, DateTimeOffset at)
    {
        var before = earlier.Review.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var found = changes.Entries.ToDictionary(e => e.Id, e => e.Members, StringComparer.Ordinal);
        return
        [
            .. now.Entries.Select(e => !found.TryGetValue(e.Id, out var members) ? before.GetValueOrDefault(e.Id)
                // With code that could not be compared, a list of the rest would say too little.
                : before.GetValueOrDefault(e.Id) is not { IsSentAgain: false } old ? new EntryReview(e.Id, members, at)
                : new EntryReview(e.Id, members.Count == 0 || old.Members.Count == 0 ? [] : [.. old.Members.Union(members, StringComparer.Ordinal)], at) { Earlier = EarlierOf(old, members) }).OfType<EntryReview>(),
        ];
    }

    private static Dictionary<string, DateTimeOffset>? EarlierOf(EntryReview old, IReadOnlyList<string> members) =>
        members.Count > 0 && old.Members.Except(members, StringComparer.Ordinal).ToDictionary(m => m, m => old.Earlier?.TryGetValue(m, out var at) == true ? at : old.Since, StringComparer.Ordinal) is { Count: > 0 } earlier ? earlier : null;

    /// <summary>
    /// The questions with an answer that a draft may retire, because the program behind them, or behind the entries that they
    /// are about, is another one since then: a question about something that is not so any more helps nobody.
    /// </summary>
    internal static HashSet<string> OldQuestions(AppSpec spec, OwnerAnswers answers)
    {
        var retired = spec.Retired.ToHashSet(StringComparer.Ordinal);
        var changed = spec.Review.Select(r => r.Id).Concat(new EntryRules(spec, answers).OpenAgain().Select(q => q.Id))
            .Concat(spec.Entries.Where(e => e.BasedOn.Any(retired.Contains)).Select(e => e.Id)).ToHashSet(StringComparer.Ordinal);
        return [.. spec.Entries.Where(e => e.Kind == EntryKind.Question && (changed.Contains(e.Id) || e.Affects.Any(changed.Contains))).Select(e => e.Id)];
    }

    /// <summary>The list after a draft. What an agent sent again was looked at, but the owner did not see it.</summary>
    internal static IReadOnlyList<EntryReview> AfterDraft(AppSpec spec, IReadOnlySet<string> sent, OwnerAnswers answers)
    {
        var entries = spec.Entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var answered = answers.Answers.Join(spec.Entries, a => a.Id, e => e.Id, (a, e) => (Question: e, a.At), StringComparer.Ordinal).ToList();
        var said = answers.Corrections.Select(c => (c.Id, c.At)).Concat(answers.Decisions.Select(d => (d.Id, d.At)))
            .Concat(answered.SelectMany(a => a.Question.Affects.Append(a.Question.Id).Select(id => (Id: id, a.At)))).ToLookup(s => s.Id, s => s.At, StringComparer.Ordinal);
        return
        [
            .. spec.Review.Where(r => entries.Contains(r.Id) && (!sent.Contains(r.Id) || said[r.Id].Any(at => at < r.Since)))
                .Select(r => sent.Contains(r.Id) ? r with { IsSentAgain = true } : r),
        ];
    }
}
