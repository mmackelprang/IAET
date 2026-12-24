using System.Text.RegularExpressions;
using Prybar.Specification.Facts;

namespace Prybar.Specification.Documents;

/// <summary>How to prove that a new version does the same. The tests do not depend on how it is built.</summary>
public static partial class TestPlanDocument
{
    public static string Generate(DocumentInput input)
    {
        var parts = new DocumentParts(input);
        parts.Start("how to test it", $"These tests show what {parts.Program} does today. Prybar has not run them. Run them with the old program first, to see whether this description is right, and then with a new version.");
        Needed(parts);
        var states = StartingStates.Of(parts.Of(EntryKind.Test).Select(t => t.Entry));
        States(parts, states);
        Tests(parts, states);
        WithoutTest(parts);
        parts.Coverage();
        parts.Evidence();
        return parts.ToString();
    }

    private static void Needed(DocumentParts parts)
    {
        parts.Section("What is needed to run the tests");
        var tables = parts.Facts(FactKind.Table).Where(DocumentParts.IsUsed).ToList();
        var procedures = parts.Facts(FactKind.Procedure).Where(DocumentParts.IsUsed).ToList();
        var hasDatabase = parts.Facts(FactKind.Table).Count + parts.Facts(FactKind.Procedure).Count + parts.Facts(FactKind.SqlText).Count > 0;
        var changes = Changes(parts);
        var tested = parts.Of(EntryKind.Test).SelectMany(t => t.Entry.Covers.Append(t.Entry.Id)).ToHashSet(StringComparer.Ordinal);
        var open = parts.OpenQuestions.Where(q => q.Entry.Affects.Any(tested.Contains)).ToList();
        parts.List([
            $"The program {parts.Program}{(parts.Facts(FactKind.Setting).Count > 0 ? " with its settings file" : "")}, and later the new version.",
            .. tables.Count > 0 ? [$"A database with these tables: {parts.Mapped(tables)}. `design.md` lists their columns under Data, with types, lengths and keys as far as the code shows them."] : (string[])[],
            .. procedures.Count > 0 ? [$"In that database, these procedures: {parts.Mapped(procedures)}. Their code is not in the files of the program, so take them from the real database."] : (string[])[],
            .. tables.Concat(procedures).Where(f => DocumentParts.ReachOf(f) is { } limit && Reach.IsNotReached(limit)).Select(f => $"Perhaps the tests do not need {parts.Mapped([f])}. {DocumentParts.Prose(DocumentParts.ReachOf(f)!)}"),
            .. parts.Facts(FactKind.SqlText).Count > 0 ? ["The tables and procedures in the database commands that `design.md` lists under Data. The program can stop without them."] : (string[])[],
            "What each test names under \"Given\".",
            .. hasDatabase ? ["Use a copy of the database, never the real one, because the program can change it."] : (string[])[],
            $"Use a computer on which the program can do no harm. It can also change files, the registry or other systems.{(changes.Count > 0 ? $" The evidence has signs of: {string.Join(", ", changes)}." : "")}",
            .. open.Count > 0 ? [$"Answers to {string.Join(", ", open.Select(q => DocumentParts.Id(q.Entry.Id)))} in `questions.md`. They can change what a test expects."] : (string[])[],
        ]);
    }

    /// <summary>What a run can change besides a database, as far as the facts show it. A fact with such a name is a sign and no proof.</summary>
    private static List<string> Changes(DocumentParts parts)
    {
        var facts = parts.Facts(FactKind.Code).Concat(parts.Facts(FactKind.NativeCall)).ToList();
        return [.. new (string What, List<SpecFact> Facts)[]
        {
            ("files", facts.FindAll(f => Files().IsMatch(f.Quote))),
            ("the registry", facts.FindAll(f => Registry().IsMatch(f.Quote))),
            ("other programs", facts.FindAll(f => Programs().IsMatch(f.Quote))),
            ("other computers", [.. facts.Where(f => Network().IsMatch(f.Quote)), .. parts.Facts(FactKind.Address)]),
        }.Where(c => c.Facts.Count > 0).Select(c => $"{c.What} ({parts.Cite(c.Facts)})")];
    }

    [GeneratedRegex(@"\b(File|Directory)\.(Delete|Write|Append|Move|Copy|Create|Replace)|\bStreamWriter\b|\b(DeleteFile|WriteFile|MoveFile|CopyFile|CreateDirectory|RemoveDirectory)", RegexOptions.CultureInvariant)]
    private static partial Regex Files();

    [GeneratedRegex(@"\bRegistry(Key)?\b|\bReg(Set|Create|Delete)[A-Z]", RegexOptions.CultureInvariant)]
    private static partial Regex Registry();

    [GeneratedRegex(@"\bProcess\.Start\b|\b(CreateProcess|ShellExecute)", RegexOptions.CultureInvariant)]
    private static partial Regex Programs();

    [GeneratedRegex(@"\b(HttpClient|WebClient|SmtpClient|TcpClient|WebRequest)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Network();

    private static void States(DocumentParts parts, StartingStates states)
    {
        if (states.All.Count == 0)
            return;
        parts.Section("Starting states");
        parts.Paragraph("Several tests begin with the same state. It stands here once, and the tests name it.");
        parts.List(states.All.Select(s => parts.Exact($"**{s.Name}**, for {string.Join(", ", s.Tests.Select(id => DocumentParts.Id(id) + (parts.Find(id) is { } test ? DocumentParts.Mark(test) : "")))}:", s.Text)));
    }

    /// <summary>What a test needs before it starts: a state from the top of the document and what differs, or its own text.</summary>
    private static string Given(DocumentParts parts, StartingStates states, SpecEntry test) => states.Find(test.Id) is not { } state ? Part(parts, "**Given:**", test.Given)
        : StartingStates.RestOf(test, state) is { Length: > 0 } rest ? parts.Exact($"**Given:** {state.Name} (under Starting states), and:", rest)
        : $"**Given:** {state.Name} (under Starting states).";

    private static void Tests(DocumentParts parts, StartingStates states)
    {
        parts.Section("Tests by feature");
        var tests = parts.Of(EntryKind.Test).Select(t => (Test: t, Features: FeaturesOf(parts, t))).ToList();
        if (tests.Count == 0)
            parts.Paragraph("No test is written yet.");
        foreach (var feature in parts.Of(EntryKind.Feature))
        {
            parts.Paragraph($"### {DocumentParts.Id(feature.Entry.Id)}: {parts.Text(feature.Entry.Title)}{DocumentParts.Mark(feature)}");
            var ofFeature = tests.FindAll(t => t.Features.Contains(feature.Entry.Id));
            if (ofFeature.Count == 0)
                parts.Paragraph("No test is written for this feature.");
            // A test stands in the document once, under the first feature that it covers.
            foreach (var (test, features) in ofFeature)
            {
                if (features[0] == feature.Entry.Id)
                    Test(parts, states, test);
                else
                    parts.Paragraph($"{parts.Name(test)} covers this feature too. It is described under {DocumentParts.Id(features[0])}.");
            }
        }
        var others = tests.FindAll(t => t.Features.Count == 0);
        if (others.Count == 0)
            return;
        parts.Paragraph("### Without a feature");
        foreach (var (test, _) in others)
            Test(parts, states, test);
    }

    /// <summary>The features of the covered requirements, in the order in which the document has the features.</summary>
    private static List<string> FeaturesOf(DocumentParts parts, EffectiveEntry test)
    {
        var covered = test.Entry.Covers.Select(id => parts.Find(id)?.Entry.Feature).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return [.. parts.Of(EntryKind.Feature).Select(f => f.Entry.Id).Where(covered.Contains)];
    }

    private static void Test(DocumentParts parts, StartingStates states, EffectiveEntry test)
    {
        parts.Paragraph($"#### {DocumentParts.Id(test.Entry.Id)}: {parts.Text(test.Entry.Title)}");
        if (test.OwnerText is not null)
        {
            parts.Paragraph(parts.Quoted($"**Your correction** of {DocumentParts.Date(test.SaidAt)}, {DocumentParts.ConfirmedByYou}:", test.OwnerText));
            parts.MayBeOld(test);
            parts.AskAgain(test.CorrectionDoubt);
            parts.Paragraph($"As drafted, before your correction (the title still is). Where it differs from your words, your words count. {parts.BeforeCorrection(test)}".TrimEnd());
        }
        else
        {
            parts.Paragraph(parts.Drafted(test));
        }
        parts.List([
            $"**What it shows:** {parts.Text(test.OriginalText ?? test.Entry.Text)}",
            Given(parts, states, test.Entry),
            Part(parts, "**When:**", test.Entry.When),
            Part(parts, "**Then:**", test.Entry.Then),
            $"**Covers:** {(test.Entry.Covers.Count == 0 ? "no requirement" : string.Join(", ", test.Entry.Covers.Distinct(StringComparer.Ordinal).Select(id => Covered(parts, id))))}",
            $"**Expected result from:** {(string.IsNullOrWhiteSpace(test.Entry.ExpectedFrom) ? "not written" : parts.Text(test.Entry.ExpectedFrom))}",
        ]);
        if (test.OwnerText is null)
            parts.MayBeOld(test);
        parts.AnswersBehind(test);
    }

    private static string Part(DocumentParts parts, string lead, string? text) => string.IsNullOrWhiteSpace(text) ? lead + " not written" : parts.Exact(lead, text);

    /// <summary>A requirement with what the owner said about it, because the test may not fit it any more.</summary>
    private static string Covered(DocumentParts parts, string id)
    {
        if (parts.Find(id) is not { } requirement)
            return parts.Names([id]);
        var said = new[]
        {
            requirement.OwnerText is null ? null : "you corrected it, so look whether this test still fits",
            requirement.DecisionDoubt is not null ? "your decision about it is asked for again" : requirement.Decision switch
            {
                RebuildDecision.Drop => "you dropped it, so a new version does not need this",
                RebuildDecision.Change => "you want it changed, so a new version needs another result",
                _ => null,
            },
        }.OfType<string>().ToList();
        return parts.Name(requirement) + (said.Count == 0 ? "" : $" **({string.Join("; ", said)})**");
    }

    private static void WithoutTest(DocumentParts parts)
    {
        parts.Section("Requirements without a test");
        var covered = parts.Of(EntryKind.Test).SelectMany(t => t.Entry.Covers).ToHashSet(StringComparer.Ordinal);
        parts.List(parts.Of(EntryKind.Requirement).Where(r => !covered.Contains(r.Entry.Id))
            .Select(r => $"{parts.Name(r)}: {(string.IsNullOrWhiteSpace(r.Entry.NoTestReason) ? "no reason is given." : parts.Sentence(r.Entry.NoTestReason))}{(r.Decision == RebuildDecision.Drop && r.DecisionDoubt is null ? " You dropped it for a new version." : "")}"),
            parts.Of(EntryKind.Requirement).Any() ? "Every requirement has a test." : "No requirement is written yet.");
    }
}
