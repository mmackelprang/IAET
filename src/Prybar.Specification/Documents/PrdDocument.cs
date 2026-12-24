using Prybar.Specification.Facts;

namespace Prybar.Specification.Documents;

/// <summary>What the program does, for the person who uses it and decides about a new one.</summary>
public static class PrdDocument
{
    private const int ShownNames = 50;

    public static string Generate(DocumentInput input)
    {
        var parts = new DocumentParts(input);
        parts.Start("what it does", $"This document says what {parts.Program} does today, as its files show it, and what you decided for a new version. `design.md` says how it is built, `test-plan.md` how to prove that a new version does the same, and `questions.md` asks what only you can answer.");
        WhatItDoes(parts);
        WhoUsesIt(parts);
        Features(parts);
        Data(parts);
        Defects(parts);
        Decisions(parts);
        parts.NotKnown();
        parts.Coverage();
        parts.Evidence();
        return parts.ToString();
    }

    private static void WhatItDoes(DocumentParts parts)
    {
        parts.Section("What it does");
        var features = parts.Of(EntryKind.Feature).ToList();
        if (features.Count == 0)
            parts.Paragraph("No feature is written yet.");
        foreach (var feature in features)
            parts.Statement(feature);
    }

    /// <summary>No file of a program says this, so only a question that asks for it is shown.</summary>
    private static void WhoUsesIt(DocumentParts parts)
    {
        parts.Section("Who uses it");
        var questions = parts.Questions.Where(AsksWhoUsesIt).ToList();
        parts.Paragraph(questions.Count == 0 ? "The files do not tell who uses it." : "The files do not tell who uses it, so you were asked:");
        foreach (var question in questions)
        {
            parts.Paragraph($"**{DocumentParts.Id(question.Entry.Id)}**: {parts.Text(question.Entry.Text)}");
            parts.MayBeOld(question);
            parts.Paragraph(question.OwnerText is null ? $"{DocumentParts.Unknown}, not answered yet."
                : question.IsReopened ? $"{DocumentParts.Unknown}. {parts.EarlierAnswer(question, " Is your answer still right?")}"
                : parts.Quoted($"Your answer of {DocumentParts.Date(question.SaidAt)}, {DocumentParts.AnswerLabel(question)}:", question.OwnerText));
        }
    }

    private static bool AsksWhoUsesIt(EffectiveEntry question) => question.Entry.Topic == QuestionTopic.Users;

    private static void Features(DocumentParts parts)
    {
        parts.Section("Features with their requirements");
        var requirements = parts.Of(EntryKind.Requirement).ToLookup(r => parts.Find(r.Entry.Feature) is { Entry.Kind: EntryKind.Feature } feature ? feature.Entry.Id : "", StringComparer.Ordinal);
        parts.Paragraph(requirements.Count == 0 ? "No requirement is written yet." : "A requirement is one rule that the program follows and that a test can show.");
        foreach (var feature in parts.Of(EntryKind.Feature))
        {
            parts.Paragraph($"### {DocumentParts.Id(feature.Entry.Id)}: {parts.Text(feature.Entry.Title)}{DocumentParts.Mark(feature)}");
            if (!requirements[feature.Entry.Id].Any())
                parts.Paragraph("No requirement is written for this feature.");
            foreach (var requirement in requirements[feature.Entry.Id])
                Requirement(parts, requirement);
        }
        if (!requirements[""].Any())
            return;
        parts.Paragraph("### Without a feature");
        foreach (var requirement in requirements[""])
            Requirement(parts, requirement);
    }

    private static void Requirement(DocumentParts parts, EffectiveEntry requirement)
    {
        parts.Statement(requirement, requirement.DecisionDoubt is not null ? " (your decision is asked for again)" : requirement.Decision switch
        {
            RebuildDecision.Drop => " (DROPPED: not wanted in a new version)",
            RebuildDecision.Change => " (to be changed in a new version)",
            _ => "",
        });
        var why = requirement.DecisionReason;
        if (requirement.Decision == RebuildDecision.Drop)
            parts.Paragraph(why is null ? "**You dropped this**, without a reason." : parts.Quoted("**You dropped this**:", why));
        else if (requirement.Decision == RebuildDecision.Change)
            parts.Paragraph(why is null ? "**What you want instead**: you did not say it yet." : parts.Quoted("**What you want instead**:", why));
        else if (requirement.Decision == RebuildDecision.Keep && why is not null)
            parts.Paragraph(parts.Quoted("**You keep this**:", why));
        else if (requirement.Decision == RebuildDecision.Keep && requirement.DecisionDoubt is not null)
            parts.Paragraph("**You keep this**, without a reason.");
        parts.AskAgain(requirement.DecisionDoubt);
    }

    private static void Data(DocumentParts parts)
    {
        parts.Section("Data it needs");
        var entries = parts.Designs(DesignKind.Data).ToList();
        foreach (var entry in entries)
            parts.Statement(entry);
        var tables = parts.Facts(FactKind.Table).Where(DocumentParts.IsUsed).ToList();
        var procedures = parts.Facts(FactKind.Procedure).Where(DocumentParts.IsUsed).ToList();
        var commands = parts.Facts(FactKind.SqlText).Count;
        if (tables.Count + procedures.Count == 0)
        {
            parts.Paragraph(entries.Count + commands == 0 ? "Nothing about its data was found." : "No mapped table was found that its code certainly uses." + Commands());
            return;
        }
        parts.Paragraph($"What its code uses in a database, {DocumentParts.FromCode}. A mapped table is one that the code describes. `design.md` has the details.");
        parts.List(new (string Title, List<SpecFact> Facts)[]
        {
            ("Mapped tables that the code only reads", tables.FindAll(t => DocumentParts.PartsOf(t).Use == "read")),
            ("Mapped tables that the code has statements to change", tables.FindAll(t => DocumentParts.PartsOf(t).Use is not "read" and not DataFacts.NamedInText)),
            ("Mapped tables that are only named in a text, which can be a database command or a message", tables.FindAll(t => DocumentParts.PartsOf(t).Use == DataFacts.NamedInText)),
            ("Procedures that the code calls, which are small programs inside the database", procedures.FindAll(p => DocumentParts.PartsOf(p).Use != DataFacts.NamedInText)),
            ("Procedures that are only named in a text", procedures.FindAll(p => DocumentParts.PartsOf(p).Use == DataFacts.NamedInText)),
        }.Where(g => g.Facts.Count > 0).Select(g => $"{g.Title}: {parts.Mapped(g.Facts)}"));
        var limited = tables.Concat(procedures).Select(f => (Fact: f, Limit: DocumentParts.ReachOf(f))).Where(f => f.Limit is not null).ToList();
        if (limited.Count > 0)
        {
            parts.Paragraph("Whether the program gets to this code is not certain for:");
            parts.List(limited.Select(f => $"{parts.Mapped([f.Fact])}. {DocumentParts.Prose(f.Limit!)}"));
        }
        if (commands > 0)
            parts.Paragraph(Commands().TrimStart());

        string Commands() => commands == 0 ? "" : $" The code also has {DocumentParts.Many(commands, "database command")} as text, which can read and change other tables and start other procedures. `design.md` lists them.";
    }

    private static void Defects(DocumentParts parts)
    {
        parts.Section("Behaviour that looks like a defect");
        var defects = parts.Of(EntryKind.Requirement).Where(r => r.Entry.LooksLikeDefect).ToList();
        parts.Paragraph(defects.Count == 0 ? "None was noticed. That does not show that there is none." : "The program does this today, but perhaps nobody wanted it. What it does is above, under its feature.");
        parts.List(DefectItems(parts, defects));
    }

    /// <summary>One item for each question, with all the defects that it asks about, and one for each defect without a question.</summary>
    private static IEnumerable<string> DefectItems(DocumentParts parts, List<EffectiveEntry> defects)
    {
        var shown = new HashSet<string>(StringComparer.Ordinal);
        foreach (var defect in defects)
        {
            var asked = parts.AskedIn(defect).ToList();
            if (asked.Count == 0)
                yield return $"{Titles([defect])}. No question asks whether it is wanted.";
            foreach (var question in asked.Where(q => shown.Add(q.Entry.Id)))
                yield return $"{Titles(defects.Where(d => question.Entry.Affects.Contains(d.Entry.Id, StringComparer.Ordinal)))}. {Asked(parts, question)}";
        }

        string Titles(IEnumerable<EffectiveEntry> of) => string.Join(", ", of.Select(d => $"**{DocumentParts.Id(d.Entry.Id)}: {parts.Text(d.Entry.Title)}**{DocumentParts.Mark(d)}"));
    }

    private static string Asked(DocumentParts parts, EffectiveEntry question) =>
        AsksWhoUsesIt(question) ? $"It is asked in {parts.Name(question)}, under \"Who uses it\"."
        : $"{DocumentParts.Id(question.Entry.Id)}: {parts.Text(question.Entry.Text)} {(DocumentParts.OldBecause(question) is { } old ? old + " " : "")}" + (question.OwnerText is null ? "Not answered yet."
            : question.IsReopened ? parts.EarlierAnswer(question, isInList: true)
            : parts.Quoted($"You answered on {DocumentParts.Date(question.SaidAt)}:", question.OwnerText, isInList: true));

    private static void Decisions(DocumentParts parts)
    {
        parts.Section("Decisions for a rebuild");
        var requirements = parts.Of(EntryKind.Requirement).ToList();
        if (requirements.Count == 0)
        {
            parts.Paragraph("There is nothing to decide yet, because no requirement is written.");
            return;
        }
        parts.List(new[] { RebuildDecision.Keep, RebuildDecision.Change, RebuildDecision.Drop }
            .Select(d => (Name: d, Of: requirements.FindAll(r => r.Decision == d && r.DecisionDoubt is null))).Where(d => d.Of.Count > 0)
            .Select(d => $"**{d.Name}**: {Shortened(parts, d.Of)}"), requirements.Exists(r => r.DecisionDoubt is not null) ? null : "You have not decided anything yet.");
        var again = requirements.FindAll(r => r.DecisionDoubt is not null);
        if (again.Count > 0)
            parts.Paragraph($"**Asked again**, because the text or the code changed since you decided. What you said stands at each one: {Shortened(parts, again)}.");
        var undecided = requirements.FindAll(r => r.Decision == RebuildDecision.Undecided);
        if (undecided.Count == 0)
        {
            parts.Paragraph(again.Count > 0 ? "You decided about every other requirement." : "You decided about every requirement.");
            return;
        }
        parts.Paragraph($"**Not decided**, {undecided.Count} of {DocumentParts.Many(requirements.Count, "requirement")}: {string.Join(", ", undecided.Select(r => DocumentParts.Id(r.Entry.Id)))}.");
        var id = DocumentParts.IdForCommand(undecided[0]);
        parts.Paragraph("To decide, use the id of the requirement. For example, one of these:");
        parts.Commands($"spec decide {id} keep", $"spec decide {id} change \"<what you want instead>\"", $"spec decide {id} drop \"<why>\"");
    }

    private static string Shortened(DocumentParts parts, List<EffectiveEntry> entries) =>
        string.Join(", ", entries.Take(ShownNames).Select(parts.Name)) + (entries.Count > ShownNames ? $" and {entries.Count - ShownNames} more, all of them above under their features" : "");
}
