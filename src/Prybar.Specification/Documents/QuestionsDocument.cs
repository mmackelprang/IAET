namespace Prybar.Specification.Documents;

/// <summary>What only the owner can say, what they said, and what no analysis of the files can find.</summary>
public static class QuestionsDocument
{
    private const int ShownTests = 3;

    public static string Generate(DocumentInput input)
    {
        var parts = new DocumentParts(input);
        parts.Start("questions for you", $"The files of {parts.Program} do not answer these questions, but you may. Each answer makes the other documents more certain.", hasLegend: false);
        Open(parts);
        Answered(parts);
        Earlier(parts);
        NotInTheFiles(parts);
        parts.LabelsSection();
        parts.Evidence();
        return parts.ToString();
    }

    private static void Open(DocumentParts parts)
    {
        parts.Section("Open questions");
        var open = parts.OpenQuestions;
        if (open.Count == 0)
        {
            parts.Paragraph(parts.Questions.Count == 0 ? "The specification has no questions."
                : parts.Questions.Any(DocumentParts.IsNotKnown) ? "No question waits for an answer, but you do not know the answer to some of them. They are marked below." : "Every question is answered.");
            return;
        }
        parts.Paragraph($"{DocumentParts.Many(open.Count, "question")}, the most important first. To answer one, use its id, for example:");
        parts.Commands($"spec answer {DocumentParts.IdForCommand(open[0])} \"<your answer>\"");
        foreach (var question in open)
        {
            Question(parts, question);
            parts.List([
                .. question.IsReopened ? [$"**Asked again:** {parts.EarlierAnswer(question, " Is your answer still right?", isInList: true)}"] : (string[])[],
                $"**Why it matters:** {(string.IsNullOrWhiteSpace(question.Entry.WhyItMatters) ? "not written" : parts.Text(question.Entry.WhyItMatters))}",
                .. string.IsNullOrWhiteSpace(question.Entry.ProposedAnswer) ? (string[])[] : [$"**Proposed answer**, which is only a guess: {parts.Text(question.Entry.ProposedAnswer)}"],
                .. Affected(parts, question),
            ]);
        }
    }

    private static void Answered(DocumentParts parts)
    {
        parts.Section("Answered questions");
        var answered = parts.Questions.Where(q => !DocumentParts.IsOpen(q)).ToList();
        parts.Paragraph(answered.Count == 0 ? "None yet." : "To change an answer, answer the question again.");
        foreach (var question in answered)
        {
            Question(parts, question);
            parts.List([parts.Quoted($"**Your answer** of {DocumentParts.Date(question.SaidAt)}, {DocumentParts.AnswerLabel(question)}:", question.OwnerText, isInList: true), .. Affected(parts, question)]);
        }
    }

    private static void Earlier(DocumentParts parts)
    {
        if (parts.Input.EarlierQuestions.Count == 0)
            return;
        parts.Section("Earlier questions");
        parts.Paragraph("Something behind these questions changed, and an AI agent took them back. They can say something that is not so any more, and no statement rests on your answers to them. Your words are kept:");
        foreach (var question in parts.Input.EarlierQuestions)
        {
            parts.Paragraph($"### {DocumentParts.Id(question.Entry.Id)}: {parts.Text(question.Entry.Title)}");
            parts.Paragraph($"As it was asked: {parts.Text(question.Entry.Text)}");
            parts.List([parts.Quoted($"**Your answer** of {DocumentParts.Date(question.SaidAt)}:", question.OwnerText, isInList: true)]);
        }
    }

    private static void Question(DocumentParts parts, EffectiveEntry question)
    {
        parts.Paragraph($"### {DocumentParts.Id(question.Entry.Id)}: {parts.Text(question.Entry.Title)}");
        parts.Paragraph($"**{Importance(question.Entry.Importance)}**: {parts.Text(question.Entry.Text)}{(DocumentParts.IsOpen(question) || DocumentParts.IsNotKnown(question) ? $" {DocumentParts.Unknown}" : "")}{parts.Basis(question)}");
        parts.MayBeOld(question);
    }

    private static string Importance(int importance) => importance switch
    {
        1 => "Very important",
        2 => "Important",
        _ => "Less important",
    };

    private static IEnumerable<string> Affected(DocumentParts parts, EffectiveEntry question) => question.Entry.Affects.Count == 0 ? [] : [$"**What it is about:** {About(parts, question.Entry.Affects)}"];

    /// <summary>A question can be about many tests, and their names say little to the owner. The statements that they test are named.</summary>
    private static string About(DocumentParts parts, IReadOnlyList<string> ids)
    {
        var tests = ids.Distinct(StringComparer.Ordinal).Where(id => parts.Find(id)?.Entry.Kind == EntryKind.Test).ToList();
        if (tests.Count <= ShownTests)
            return parts.Names(ids);
        var others = ids.Except(tests, StringComparer.Ordinal).ToList();
        return (others.Count == 0 ? "" : parts.Names(others) + ", and ") + $"{DocumentParts.Many(tests.Count, "test")} in `test-plan.md`";
    }

    private static void NotInTheFiles(DocumentParts parts)
    {
        parts.Section("What is not in the program's files");
        parts.Paragraph("No analysis of the files can find this. If you have some of it, it makes a new version and its tests safer:");
        var tables = parts.Facts(FactKind.Table).Where(DocumentParts.IsUsed).ToList();
        var procedures = parts.Facts(FactKind.Procedure).Where(DocumentParts.IsUsed).ToList();
        var hasDatabase = tables.Count + procedures.Count + parts.Facts(FactKind.SqlText).Count > 0;
        parts.List([
            .. procedures.Count > 0 ? [$"the code of the database procedures that it calls: {parts.Mapped(procedures)}"] : (string[])[],
            .. parts.Facts(FactKind.SqlText).Count > 0 ? ["the code of other procedures that the database commands in `design.md` name, if there are any"] : (string[])[],
            .. hasDatabase ? ["the real structure of the database. The program only shows the part that it expects"] : (string[])[],
            "sample data: files that you give to the program" + (hasDatabase ? ", and rows of the database" : ""),
            "example runs: what you typed or clicked, what the program showed, and what it changed",
        ]);
        parts.Paragraph("`prd.md` says under Coverage which files were read and which were not.");
    }
}
