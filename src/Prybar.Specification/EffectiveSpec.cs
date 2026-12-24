namespace Prybar.Specification;

/// <param name="Entry">The entry as it counts now. A corrected one has the owner's text and is confirmed; its title stays.</param>
/// <param name="Decision">What the owner wants of it in a rebuild.</param>
/// <param name="DecisionReason">Why, in the owner's words.</param>
/// <param name="OwnerText">The correction of the entry, or the answer to the question.</param>
/// <param name="IsReopened">The answer was given on other facts than the question has now, so the owner has to be asked again.</param>
public sealed record EffectiveEntry(SpecEntry Entry, RebuildDecision Decision, string? DecisionReason, string? OwnerText, bool IsReopened)
{
    /// <summary>What the entry said before the owner corrected it; null when it was not corrected.</summary>
    public string? OriginalText { get; init; }

    /// <summary>How the entry was known before the correction, for the agent. No document says it; null when the entry was not corrected.</summary>
    public Certainty? OriginalCertainty { get; init; }

    /// <summary>
    /// Of a corrected entry, the properties that the owner did not word, such as <c>given</c>, <c>when</c> and <c>then</c> of
    /// a test. Only the text is the owner's, so a document must not call these confirmed.
    /// </summary>
    public IReadOnlyList<string> AsDrafted { get; init; } = [];

    /// <summary>When the owner said <see cref="OwnerText"/>.</summary>
    public DateTimeOffset? SaidAt { get; init; }

    /// <summary>
    /// The facts behind a correction, or behind an answer that does not count any more, that are gone from the program. An
    /// answer can also not count because the question itself was put on other facts; then this is empty.
    /// </summary>
    public IReadOnlyList<string> GoneFacts { get; init; } = [];

    /// <summary>What a new build changed behind the entry, when nobody compared the entry with it yet.</summary>
    public EntryReview? Review { get; init; }

    /// <summary>Why the owner has to be asked again about their correction; null when it holds.</summary>
    public OwnerDoubt? CorrectionDoubt { get; init; }

    /// <summary>The same for their decision.</summary>
    public OwnerDoubt? DecisionDoubt { get; init; }

    /// <summary>When the owner decided.</summary>
    public DateTimeOffset? DecidedAt { get; init; }
}

/// <summary>The specification together with what its owner said about it. This is what documents are written from.</summary>
public static class EffectiveSpec
{
    /// <summary>Returns every entry, in the order of the specification.</summary>
    public static IReadOnlyList<EffectiveEntry> Build(AppSpec spec, OwnerAnswers answers)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(answers);

        // A file that was edited by hand can hold two for one id. The later one counts, as in EntryRules.
        var said = answers.Answers.ToLookup(a => a.Id, StringComparer.Ordinal);
        var corrections = answers.Corrections.ToLookup(c => c.Id, StringComparer.Ordinal);
        var decisions = answers.Decisions.ToLookup(d => d.Id, StringComparer.Ordinal);
        var open = new EntryRules(spec, answers).OpenAgain().Select(q => q.Id).ToHashSet(StringComparer.Ordinal);
        var facts = spec.Facts.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var reviews = EntryReviews.Open(spec).ToLookup(r => r.Id, StringComparer.Ordinal);
        var doubts = EntryReviews.Doubts(spec, answers).ToLookup(d => (d.Entry.Id, d.Said));
        return
        [
            .. spec.Entries.Select(Effective).Select(e => e with
            {
                Review = reviews[e.Entry.Id].FirstOrDefault(),
                CorrectionDoubt = doubts[(e.Entry.Id, EntryReviews.Correction)].FirstOrDefault(),
                DecisionDoubt = doubts[(e.Entry.Id, EntryReviews.Decision)].FirstOrDefault(),
            }),
        ];

        EffectiveEntry Effective(SpecEntry entry)
        {
            if (entry.Kind == EntryKind.Question)
            {
                var answer = said[entry.Id].LastOrDefault();
                var isOpenAgain = open.Contains(entry.Id);
                return new EffectiveEntry(entry, RebuildDecision.Undecided, null, answer?.Text, isOpenAgain) { SaidAt = answer?.At, GoneFacts = isOpenAgain ? [.. answer!.Facts.Except(facts, StringComparer.Ordinal)] : [] };
            }

            var decision = entry.Kind == EntryKind.Requirement ? decisions[entry.Id].LastOrDefault() : null;
            var correction = corrections[entry.Id].LastOrDefault();
            return new EffectiveEntry(correction is null ? entry : entry with { Text = correction.Text, Certainty = Certainty.Confirmed },
                decision?.Decision ?? RebuildDecision.Undecided, decision?.Why, correction?.Text, false)
            {
                SaidAt = correction?.At,
                DecidedAt = decision?.At,
                GoneFacts = correction is null ? [] : [.. correction.Facts.Except(facts, StringComparer.Ordinal)],
                OriginalText = correction is null ? null : entry.Text,
                OriginalCertainty = correction is null ? null : entry.Certainty,
                AsDrafted = correction is null ? [] : NotCorrected(entry),
            };
        }
    }

    /// <summary>The questions that were retired after the owner had answered them, with the answers.</summary>
    public static IReadOnlyList<EffectiveEntry> EarlierQuestions(AppSpec spec, OwnerAnswers answers)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(answers);
        var said = answers.Answers.ToLookup(a => a.Id, StringComparer.Ordinal);
        return [.. spec.EarlierQuestions.Where(q => said[q.Id].Any()).Select(q => new EffectiveEntry(q, RebuildDecision.Undecided, null, said[q.Id].Last().Text, false) { SaidAt = said[q.Id].Last().At })];
    }

    private static IReadOnlyList<string> NotCorrected(SpecEntry entry) =>
    [
        .. new[]
        {
            ("title", entry.Title), ("reason", entry.Reason), ("given", entry.Given), ("when", entry.When), ("then", entry.Then), ("expectedFrom", entry.ExpectedFrom),
            ("noTestReason", entry.NoTestReason),
        }.Where(p => !string.IsNullOrWhiteSpace(p.Item2)).Select(p => p.Item1),
    ];
}
