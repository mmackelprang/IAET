using Prybar.Export;

namespace Prybar.Specification.Documents;

/// <summary>Writes the four documents of a specification with credentials hidden. The same input gives the same documents.</summary>
public static class SpecDocuments
{
    /// <returns>The name of each file, and what is in it.</returns>
    public static IReadOnlyList<(string Name, string Content)> Generate(DocumentInput input, TrafficRedactor redactor)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(redactor);
        var safe = input with
        {
            Title = Words(input.Title),
            Spec = input.Spec with { Program = Words(input.Spec.Program), Facts = [.. input.Spec.Facts.Select(Fact)], Entries = [.. input.Spec.Entries.Select(Entry)], Notes = [.. input.Spec.Notes.Select(Words)] },
            Entries = [.. input.Entries.Select(e => e with { Entry = Entry(e.Entry), DecisionReason = Maybe(e.DecisionReason), OwnerText = Maybe(e.OwnerText), OriginalText = Maybe(e.OriginalText), CorrectionDoubt = Doubt(e.CorrectionDoubt), DecisionDoubt = Doubt(e.DecisionDoubt) })],
            EarlierQuestions = [.. input.EarlierQuestions.Select(e => e with { Entry = Entry(e.Entry), OwnerText = Maybe(e.OwnerText) })],
            Knowledge = redactor.Redact(input.Knowledge),
        };
        // Once more over the whole document: a stored secret can also be put together from two texts.
        return [.. new (string Name, Func<DocumentInput, string> Generate)[]
        {
            ("prd.md", PrdDocument.Generate), ("design.md", DesignDocument.Generate), ("test-plan.md", TestPlanDocument.Generate), ("questions.md", QuestionsDocument.Generate),
        }.Select(d => (d.Name, redactor.RemoveKnown(d.Generate(safe))))];

        // Each kind knows forms that the other one does not.
        string Words(string text) => redactor.RedactFound("name", redactor.RedactFound("note", text));
        string? Maybe(string? text) => text is null ? null : Words(text);

        OwnerDoubt? Doubt(OwnerDoubt? doubt) => doubt is null ? null : doubt with { Entry = Entry(doubt.Entry), Words = Words(doubt.Words), EarlierText = Maybe(doubt.EarlierText) };

        // These are from copies in which credentials are hidden, except for secrets that were stored since then.
        string Found(string text) => redactor.RedactFound("string", text);
        SpecFact Fact(SpecFact fact) => fact with
        {
            Subject = Found(fact.Subject), Value = Found(fact.Value), Quote = Found(fact.Quote), File = Found(fact.File), Limitations = [.. fact.Limitations.Select(Found)],
        };

        SpecEntry Entry(SpecEntry entry) => entry with
        {
            Title = Words(entry.Title), Text = Words(entry.Text), Reason = Maybe(entry.Reason), NoTestReason = Maybe(entry.NoTestReason),
            Given = Maybe(entry.Given), When = Maybe(entry.When), Then = Maybe(entry.Then), ExpectedFrom = Maybe(entry.ExpectedFrom),
            WhyItMatters = Maybe(entry.WhyItMatters), ProposedAnswer = Maybe(entry.ProposedAnswer),
        };
    }
}
