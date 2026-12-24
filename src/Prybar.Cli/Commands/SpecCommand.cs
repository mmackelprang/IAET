// CA1303: CLI output strings are intentionally not localized.
#pragma warning disable CA1303

using System.CommandLine;
using System.Globalization;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.Export;
using Prybar.Native;
using Prybar.Native.DotNet;
using Prybar.Specification;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Cli.Commands;

/// <summary><c>prybar spec</c>: the specification of one program, from which its documents are written.</summary>
internal static partial class SpecCommand
{
    private const int ShownNotes = 10;
    private const int ShownEntries = 40;
    private const int MaxNote = 300;
    private const int ShownProblems = 500;
    private const int ShownValue = 40;

    internal static Command Create(IServiceProvider services)
    {
        var cmd = new Command("spec", "Specification of one program: what it does, how that is known, and what its owner says about it");
        cmd.Add(CreateFactsCmd(services));
        cmd.Add(CreateApplyCmd(services));
        cmd.Add(CreateShowCmd(services));
        cmd.Add(CreateCheckCmd(services));
        cmd.Add(CreateQuestionsCmd(services));
        cmd.Add(CreateAnswerCmd(services));
        cmd.Add(CreateCorrectCmd(services));
        cmd.Add(CreateDecideCmd(services));
        return cmd;
    }

    private static SelfStoppingCommand CreateFactsCmd(IServiceProvider services)
    {
        var factsCmd = new SelfStoppingCommand("facts", "Read facts from the results of 'prybar native analyze --program' into spec/spec.json, and copy the source and settings to spec/evidence with credentials hidden. Facts that did not change keep their ids");
        var projectOption = new Option<string>("--project") { Description = "Project name", Required = true };
        var acceptMissingOption = new Option<bool>("--accept-missing") { Description = "Go on when an assembly has no C# source any more, and give up the facts from its code with their ids" };
        factsCmd.Add(projectOption);
        factsCmd.Add(acceptMissingOption);

        // On another thread from the start: Ctrl+C is only heard when the first part of a command has returned.
        factsCmd.SetAction((parseResult, ct) => Task.Run(() => WriteFactsAsync(services, parseResult.GetRequiredValue(projectOption), parseResult.GetValue(acceptMissingOption), ct), CancellationToken.None));

        return factsCmd;
    }

    private static async Task<int> WriteFactsAsync(IServiceProvider services, string project, bool acceptMissing, CancellationToken ct)
    {
        try
        {
            using var scope = services.CreateScope();
            var projectDir = scope.ServiceProvider.GetRequiredService<IProjectStore>().GetProjectDirectory(project);
            // Before the lock, which makes a folder. The run reads it again.
            if (await ReadInventoryAsync(projectDir, ct).ConfigureAwait(false) is not { Program: not null })
                throw new CliException($"This project has no single program. Run \"prybar native analyze --project {project} --program <file>\" first.");

            var redactor = await ExportCommand.CreateRedactorForFilesAsync(scope.ServiceProvider).ConfigureAwait(false);
            var result = await FactsRun.WriteAsync(projectDir, redactor, KnowledgeLock.Patience, acceptMissing, ct).ConfigureAwait(false);
            foreach (var line in Describe(result, project, redactor))
                Console.WriteLine(line);
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await Console.Error.WriteLineAsync("Stopped. The specification was not changed.").ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<AppInventory?> ReadInventoryAsync(string projectDir, CancellationToken ct)
    {
        try
        {
            return await KnowledgeReader.ReadObjectAsync<AppInventory>(Path.Combine(projectDir, "knowledge", NativeKnowledge.InventoryFile), ct).ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            throw new CliException($"{ex.Message} Nothing was changed.", ex);
        }
    }

    /// <summary>The lines to print, safe for a terminal. They hold names from the program, and none of its values.</summary>
    internal static IEnumerable<string> Describe(FactsResult result, string project, TrafficRedactor redactor)
    {
        var ((spec, added, kept, gone), withoutSource) = result;
        yield return $"Facts about {Safe("name", spec.Program)}: {spec.Facts.Count} ({added.Count} new, {kept} kept), {gone.Count} gone";
        foreach (var kind in Enum.GetValues<FactKind>())
        {
            var count = spec.Facts.Count(f => f.Kind == kind);
            var left = gone.Count(f => f.Kind == kind);
            if (count + left > 0)
                yield return string.Create(CultureInfo.InvariantCulture, $"  {count,6}  {FactNames.Of(kind)}{(left == 0 ? string.Empty : $" ({left} gone)")}");
        }

        if (gone.Count(f => spec.GoneWithoutChange.ContainsKey(f.Id)) is > 0 and var unchanged)
            yield return $"Of those that are gone, {unchanged} {(unchanged == 1 ? "is" : "are")} from files that did not change: Prybar reads them differently now.";

        if (result.HasEarlier)
        {
            if (result.LastBuild is { } code)
            {
                if (!result.IsNewBuild)
                    yield return $"The program is the same as in the last run. This is what the last new build changed, found on {Date(code.At)}:";
                foreach (var line in ShownList("The code of these types and members changed:", code.Changed).Concat(ShownList("These are new:", code.Added)).Concat(ShownList("These are gone:", code.Removed)))
                    yield return line;
            }
            if (result.LastBuild is { IsNotCompared: true })
                yield return "The program changed, but the copies of the earlier one are missing or were changed. So not everything that changed in its code is named here.";
            foreach (var line in ShownList("These facts are new. Look whether a statement is not true any more because of one of them:", [.. added.Select(f => $"{f.Id}: {FactNames.Of(f.Kind)}, {f.Subject}")]))
                yield return line;
        }
        foreach (var line in ShownList("These entries may no longer be true, because the code behind them changed. Send each one again in a draft, also when it did not change:", [.. result.Review.Select(r => $"{r.Id}: {(r.Members.Count == 0 ? "what changed is not known" : string.Join(", ", r.Members))}")]))
            yield return line;

        foreach (var line in ShownList("Perhaps these are not true any more either. The code behind them is the same, but it calls something that changed. Look whether that matters to them:", [.. (result.LastBuild?.Perhaps ?? []).Select(p => $"{p.Id}: {string.Join(", ", p.Members)}")]))
            yield return line;

        var affected = SpecCheck.LostEvidence(spec);
        if (affected.Count > 0)
        {
            yield return "These entries rest on facts that are gone. They were kept, and need to be checked:";
            foreach (var (id, facts) in affected.Take(ShownEntries))
                yield return $"  {Safe("name", id)}: {Safe("name", string.Join(", ", facts))}";
            if (affected.Count > ShownEntries)
                yield return $"  and {affected.Count - ShownEntries} more. \"prybar spec check\" names all of them.";
        }

        if (result.OpenAgain.Count > 0)
        {
            yield return "A fact behind the answers to these questions is gone, so the owner has to be asked again:";
            foreach (var id in result.OpenAgain.Take(ShownEntries))
                yield return $"  {Safe("name", id)}";
            if (result.OpenAgain.Count > ShownEntries)
                yield return $"  and {result.OpenAgain.Count - ShownEntries} more";
        }

        foreach (var line in ShownList(result.Doubts.Any(d => d.IsNotCompared) ? AskLater : AskAgain, [.. result.Doubts.Select(d => $"{d.Entry.Id} ({d.Said})")]))
            yield return line;

        // What an agent found is not found again by itself, so it is not only counted.
        var ofAgents = gone.Where(f => f.ByAgent).ToList();
        if (ofAgents.Count > 0)
        {
            yield return "These facts of an agent are gone, because their quote was not found again, or the code changed and their subject names no member:";
            foreach (var fact in ofAgents.Take(ShownEntries))
                yield return $"  {Safe("name", fact.Id)}: {Safe("name", fact.Subject)}";
            if (ofAgents.Count > ShownEntries)
                yield return $"  and {ofAgents.Count - ShownEntries} more";
        }

        if (spec.Notes.Count > 0)
        {
            yield return "What was left out, and why:";
            foreach (var note in spec.Notes.Take(ShownNotes).Select(n => Safe("note", n)))
                yield return $"  {(note.Length <= MaxNote ? note : note[..(char.IsHighSurrogate(note[MaxNote - 1]) ? MaxNote - 1 : MaxNote)] + "...")}";
            yield return $"  {(spec.Notes.Count > ShownNotes ? $"and {spec.Notes.Count - ShownNotes} more. " : string.Empty)}All of them are in full under \"notes\" in spec/spec.json.";
        }
        if (withoutSource.Count > 0)
            yield return $"The C# source is made by ilspycmd. {IlspyLocator.InstallHint}. Then run \"prybar native analyze --project {project} --program <file>\" and this command again.";

        foreach (var line in Left(result.Unfinished))
            yield return line;
        yield return "Written: spec/spec.json, and the copies that it quotes in spec/evidence. Secrets without a known name or form are not hidden there, so read a file before you share it.";
        yield return affected.Count + result.Review.Count > 0
            ? "Next: correct the entries above with agents/spec-writer.md. It reads only spec/spec.json and spec/evidence."
            : "Next: write the features and requirements with agents/spec-writer.md. It reads only spec/spec.json and spec/evidence.";

        string Safe(string kind, string text) => TerminalText.Escape(redactor.RedactFound(kind, text));

        IEnumerable<string> ShownList(string title, IReadOnlyList<string> items)
        {
            if (items.Count == 0)
                yield break;
            yield return title;
            foreach (var item in items.Take(ShownEntries))
                yield return $"  {Safe("name", item)}";
            if (items.Count > ShownEntries)
                yield return $"  and {items.Count - ShownEntries} more";
        }
    }

    private const string AskLater = "The owner has to be asked again about these, because what they spoke about changed. First send the entries above again, because the owner would read texts that can be false. After that, \"prybar spec questions\" shows them:";
    private const string AskAgain = "The owner has to be asked again about these, because what they spoke about changed. \"prybar spec questions\" shows them:";

    // ── Apply ────────────────────────────────────────────────────────────────

    private static Command CreateApplyCmd(IServiceProvider services)
    {
        var applyCmd = new Command("apply", "Take in the features, requirements, design entries, tests, questions and facts that an agent drafted. A draft with any problem changes nothing");
        var projectOption = new Option<string>("--project") { Description = "Project name", Required = true };
        var fileOption = new Option<string>("--file") { Description = "The draft, a JSON file with \"facts\" and all \"entries\" that are to stay. New items have ids like new:orders", Required = true };
        var updateOption = new Option<bool>("--update") { Description = "Facts and entries that the draft does not name stay as they are. Ids to retire are in its list \"remove\"" };
        var idsOption = new Option<bool>("--ids") { Description = "List all new ids and all other lists in full, and not only the first 40 of each" };
        applyCmd.Add(projectOption);
        applyCmd.Add(fileOption);
        applyCmd.Add(updateOption);
        applyCmd.Add(idsOption);
        applyCmd.SetAction((parseResult, ct) => ApplyAsync(services, parseResult.GetRequiredValue(projectOption), parseResult.GetRequiredValue(fileOption), parseResult.GetValue(updateOption), parseResult.GetValue(idsOption), ct));
        return applyCmd;
    }

    private static async Task<int> ApplyAsync(IServiceProvider services, string project, string file, bool isUpdate, bool listIds, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var projectDir = scope.ServiceProvider.GetRequiredService<IProjectStore>().GetProjectDirectory(project);
        var redactor = await ExportCommand.CreateRedactorForFilesAsync(scope.ServiceProvider).ConfigureAwait(false);
        var result = await DraftRun.ApplyAsync(projectDir, file, redactor, KnowledgeLock.Patience, isUpdate, ct).ConfigureAwait(false);
        if (result.Problems.Count > 0)
        {
            var shown = result.Problems.Take(ShownProblems).Select(p => $"\n  {Safe(redactor, p)}");
            var more = result.Problems.Count > ShownProblems ? $"\n  and {result.Problems.Count - ShownProblems} more" : string.Empty;
            throw new CliException($"The draft has {Count(result.Problems.Count, "problem")}, so nothing was changed. Correct the file and run this again:{string.Concat(shown)}{more}");
        }
        foreach (var line in Describe(result, project, redactor, listIds))
            Console.WriteLine(line);
        return 0;
    }

    /// <summary>The lines to print, safe for a terminal.</summary>
    internal static IEnumerable<string> Describe(DraftResult result, string project, TrafficRedactor redactor, bool listIds = false)
    {
        var spec = result.Spec!;
        yield return $"Written: spec/spec.json, with {Count(spec.Facts.Count(f => f.ByAgent), "fact")} of an agent and {string.Join(", ", spec.Entries.GroupBy(e => e.Kind).OrderBy(g => g.Key).Select(g => Count(g.Count(), NameOf(g.Key))).DefaultIfEmpty("no entries"))}.";
        foreach (var line in Section("Ids of the new items:", [.. result.NewIds.Select(n => $"{n.Draft}: {n.Id}")]))
            yield return line;
        foreach (var line in Section("The quote of these facts was at another line, which was corrected:", [.. result.CorrectedLines.Select(c => $"{c.Id}: line {c.Line} instead of {c.Said}")]))
            yield return line;
        // A second run would find nothing to change, so nobody could ask for the rest.
        foreach (var line in Section("The draft changed these facts and entries:", [.. result.Changed.Select(c => $"{c.Id}: {string.Join("; ", c.Properties.Select(Change))}")], inFull: true))
            yield return line;
        if (result.IsOnlyReordered)
            yield return "The order of the entries changed.";
        foreach (var line in Section("Left out of the draft or removed by it, so these ids are retired:", [.. result.Retired.Select(r => $"{r.Id}: {r.Title}")]))
            yield return line;
        foreach (var line in Section("The texts of these entries name ids that are retired now:", [.. result.StillNamed.Select(s => $"{s.Id}: {string.Join(", ", s.Retired)} in {string.Join(", ", s.Properties)}")]))
            yield return line;
        foreach (var line in Section("Left out of the draft, but kept, because the owner answered, corrected or decided them:", result.KeptForOwner))
            yield return line;
        foreach (var line in Section("The owner answered, corrected or decided these before the draft changed them. What they say is the same; tell the owner when it matters:", [.. result.ChangedAfterOwner.Select(c => $"{c.Id}: {string.Join(", ", c.Properties)}")]))
            yield return line;
        foreach (var line in Section("The draft changed what these entries say, and they rest on words of the owner. Look whether each still fits:", [.. result.ChangedOnAnswer.Select(c => $"{c.Id}: {string.Join(", ", c.Properties)} (rests on {string.Join(", ", c.On)})")]))
            yield return line;
        foreach (var line in Section("The draft puts these questions on other facts than those that the owner answered about, so the owner has to be asked again:", result.OpenAgain))
            yield return line;
        foreach (var line in Section(AskAgain, [.. result.Doubts.Select(d => $"{d.Entry.Id} ({d.Said})")]))
            yield return line;
        foreach (var line in Section("Left out of the draft, but these facts were kept, because words of the owner rest on them:", [.. result.KeptFacts.Select(k => $"{k.Id}: {string.Join(", ", k.For)}")]))
            yield return line;
        foreach (var line in Left(result.Unfinished))
            yield return line;
        yield return $"Next: prybar spec check --project {project}";

        IEnumerable<string> Section(string title, IReadOnlyList<string> items, bool inFull = false)
        {
            if (items.Count == 0)
                yield break;
            var shown = listIds || inFull ? items.Count : ShownEntries;
            yield return title;
            foreach (var item in items.Take(shown))
                yield return $"  {Safe(redactor, item)}";
            if (items.Count > shown)
                yield return $"  and {items.Count - shown} more. With --ids, all of them are listed.";
        }
    }

    /// <summary>Short values are shown. A long one would hide the other changes, and <c>spec show</c> has it.</summary>
    private static string Change(ChangedProperty property)
    {
        var (name, before, after, isDropped) = property;
        var isShort = IsShort(before) && IsShort(after);
        return isDropped ? $"{name} dropped{(IsShort(before) ? $" (was {before}{(after is null ? "" : $", now {after}")})" : "")}"
            : isShort ? $"{name}: {before ?? "none"} → {after ?? "none"}"
            : before is null ? $"{name} added" : $"{name} changed";

        static bool IsShort(string? value) => value is null || value.Length <= ShownValue && !value.Contains('\n', StringComparison.Ordinal);
    }

    // ── Check ────────────────────────────────────────────────────────────────

    private static Command CreateCheckCmd(IServiceProvider services)
    {
        var checkCmd = new Command("check", "Compare the specification with its evidence. Exits with 1 when there is an error. It changes nothing");
        var projectOption = new Option<string>("--project") { Description = "Project name", Required = true };
        var allOption = new Option<bool>("--all") { Description = "Name every fact that no entry uses, and not only the first ones of each kind" };
        checkCmd.Add(projectOption);
        checkCmd.Add(allOption);
        checkCmd.SetAction((parseResult, ct) => CheckAsync(services, parseResult.GetRequiredValue(projectOption), parseResult.GetValue(allOption), ct));
        return checkCmd;
    }

    private static async Task<int> CheckAsync(IServiceProvider services, string project, bool listAll, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var projectDir = scope.ServiceProvider.GetRequiredService<IProjectStore>().GetProjectDirectory(project);
        var redactor = await ExportCommand.CreateRedactorForFilesAsync(scope.ServiceProvider).ConfigureAwait(false);
        var (spec, _, problems, _) = await ReadCheckedAsync(projectDir, listAll, ct).ConfigureAwait(false);
        foreach (var line in Describe(spec, problems, redactor))
            Console.WriteLine(line);
        return problems.Any(p => p.IsError) ? 1 : 0;
    }

    /// <summary>Reads the specification with what belongs to it, and compares it with its evidence.</summary>
    private static async Task<(AppSpec Spec, OwnerAnswers Answers, IReadOnlyList<CheckProblem> Problems, NativeKnowledge Knowledge)> ReadCheckedAsync(string projectDir, bool listAll, CancellationToken ct)
    {
        const string NoSpecification = "This project has no specification. Run \"prybar spec facts\" first.";
        var store = new SpecStore(projectDir);
        // Before the lock, which makes a folder.
        if (await store.LoadAsync(ct).ConfigureAwait(false) is null)
            throw new CliException(NoSpecification);

        // Without the lock, another run could exchange the copies between two of them.
        using var reading = await store.LockAsync(KnowledgeLock.Patience, ct).ConfigureAwait(false);
        var spec = await store.LoadAsync(ct).ConfigureAwait(false) ?? throw new CliException(NoSpecification);
        var answers = await store.LoadAnswersAsync(ct).ConfigureAwait(false);
        var problems = await SpecCheck.RunAsync(spec, answers, store.Folder, listAll, ct).ConfigureAwait(false);
        // Without results of an analysis the check has an error, and only a draft is written.
        var knowledge = await NativeKnowledge.LoadAsync(Path.Combine(projectDir, "knowledge"), ct).ConfigureAwait(false) ?? new NativeKnowledge();
        return (spec, answers, problems, knowledge);
    }

    /// <summary>The lines to print, safe for a terminal.</summary>
    internal static IEnumerable<string> Describe(AppSpec spec, IReadOnlyList<CheckProblem> problems, TrafficRedactor redactor)
    {
        var errors = problems.Count(p => p.IsError);
        yield return $"Checked {Count(spec.Facts.Count, "fact")} and {Count(spec.Entries.Count, "entry")}: {Count(errors, "error")}, {Count(problems.Count - errors, "warning")}";
        foreach (var isError in (bool[])[true, false])
        {
            var some = problems.Where(p => p.IsError == isError).ToList();
            if (some.Count > 0)
                yield return isError ? "Errors:" : "Warnings:";
            foreach (var line in DescribeProblems(some, redactor))
                yield return line;
        }
        if (errors == 0)
            yield return "Every quote is there, and every entry names its evidence. Whether the evidence means what an entry says has to be read.";
    }

    private static IEnumerable<string> DescribeProblems(IReadOnlyList<CheckProblem> problems, TrafficRedactor redactor)
    {
        foreach (var problem in problems.Take(ShownProblems))
            yield return $"  {Safe(redactor, $"{(problem.Id.Length == 0 ? "(no id)" : problem.Id)}: {problem.Message}")}";
        if (problems.Count > ShownProblems)
            yield return $"  and {problems.Count - ShownProblems} more";
    }

    private static string Safe(TrafficRedactor redactor, string text) => TerminalText.Escape(redactor.RedactFound("name", redactor.RedactFound("note", text)));

    private static string Count(int number, string what) => number == 1 ? $"1 {what}" : $"{number} {(what.EndsWith("ry", StringComparison.Ordinal) ? what[..^1] + "ies" : what + "s")}";

    private static string NameOf(EntryKind kind) => kind switch
    {
        EntryKind.Feature => "feature",
        EntryKind.Requirement => "requirement",
        EntryKind.Design => "design entry",
        EntryKind.Test => "test",
        _ => "question",
    };
}
