using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.Export;
using Prybar.Native;
using Prybar.Specification.Facts;

namespace Prybar.Specification;

/// <param name="Changes">What is new, kept and gone.</param>
/// <param name="WithoutSource">The .NET files of the program without C# source, so without facts from their code.</param>
public sealed record FactsResult(FactChanges Changes, IReadOnlyList<string> WithoutSource)
{
    /// <summary>Questions that the owner has to answer again, because a fact behind the answer is gone from the program.</summary>
    public IReadOnlyList<string> OpenAgain { get; init; } = [];

    /// <summary>What a new build changed in the code; empty for the first run and for the same program.</summary>
    public CodeChanges Code { get; init; } = CodeChanges.None;

    /// <summary>What the last new build changed, also when that was an earlier run; null when nothing did.</summary>
    public BuildChanges? LastBuild { get; init; }

    /// <summary>Whether the program is another one than in the run before.</summary>
    public bool IsNewBuild { get; init; }

    /// <summary>The entries that may no longer be true, because code behind them changed in this run or in an earlier one, and nobody looked at them since then.</summary>
    public IReadOnlyList<EntryReview> Review { get; init; } = [];

    /// <summary>Decisions and corrections about which the owner has to be asked again.</summary>
    public IReadOnlyList<OwnerDoubt> Doubts { get; init; } = [];

    /// <summary>False for the first facts of a project, where everything is new.</summary>
    public bool HasEarlier { get; init; }

    /// <inheritdoc cref="SpecStore.DeleteUnfinishedAnswersAsync"/>
    public IReadOnlyList<string> Unfinished { get; init; } = [];
}

/// <summary>Copies the evidence of one program, reads its facts from the copies, and stores both together.</summary>
public static class FactsRun
{
    private const string Unchanged = "The specification was not changed.";

    /// <param name="projectDirectory">The folder of the project.</param>
    /// <param name="redactor">Hides credentials in the copies.</param>
    /// <param name="patience">How long to wait for another run.</param>
    /// <param name="acceptMissing">Go on when an assembly has no C# source any more, and retire the facts from its code.</param>
    /// <param name="ct">Cancels the run. The stored files are then the earlier ones.</param>
    /// <exception cref="InvalidDataException">The project holds no program, or another one than its specification, or a file is damaged. Nothing was changed.</exception>
    /// <exception cref="IOException">A file is in use or cannot be written. The earlier files were kept, unless the message says otherwise.</exception>
    public static Task<FactsResult> WriteAsync(string projectDirectory, TrafficRedactor redactor, TimeSpan patience, bool acceptMissing = false, CancellationToken ct = default) =>
        WriteAsync(projectDirectory, () => NativeKnowledge.LoadAsync(Path.Combine(projectDirectory, "knowledge"), ct), redactor, patience, acceptMissing, ct);

    internal static async Task<FactsResult> WriteAsync(string projectDirectory, Func<Task<NativeKnowledge?>> loadKnowledge, TrafficRedactor redactor, TimeSpan patience, bool acceptMissing, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(redactor);
        var store = new SpecStore(projectDirectory);
        using var writing = await store.LockAsync(patience, ct).ConfigureAwait(false);
        var knowledge = await loadKnowledge().ConfigureAwait(false);
        if (knowledge?.Inventory is not { Program: { } name } inventory)
            throw new InvalidDataException($"The project has no single program. {Unchanged}");
        // Missing results would look like facts that are gone, and a retired id does not come back.
        if (inventory.IsUnfinished)
            throw new InvalidDataException($"The analysis of {TerminalText.Escape(name)} is not finished. Run the same `prybar native analyze --program` command again first. {Unchanged}");
        if (knowledge.Problems.FirstOrDefault(p => !p.Contains(NativeKnowledge.UnknownsFile, StringComparison.Ordinal)) is { } problem)
            throw new InvalidDataException($"{problem} {Unchanged}");
        var program = redactor.RedactFound("name", name);

        var earlier = await store.LoadAsync(ct).ConfigureAwait(false);
        if (earlier is not null && !earlier.Program.Equals(program, AppInventoryScanner.PathComparison))
        {
            throw new InvalidDataException($"The specification in {store.Folder} is about {TerminalText.Escape(redactor.RedactFound("name", earlier.Program))}, and the project now holds {TerminalText.Escape(program)}. "
                + $"What the owner said about one program does not count for another, so use a project of its own. {Unchanged}");
        }
        var answers = await store.LoadAnswersAsync(ct).ConfigureAwait(false);
        store.DeleteUnfinishedFiles();
        var unfinished = await store.DeleteUnfinishedAnswersAsync(ct).ConfigureAwait(false);
        await EvidenceCopies.RecoverAsync(projectDirectory, earlier?.EvidenceSha256, ct).ConfigureAwait(false);
        var ofAgents = earlier?.Facts.Where(f => f.ByAgent).ToList() ?? [];
        var quoted = ofAgents.Select(f => f.File).ToHashSet(StringComparer.Ordinal);
        var analyzed = knowledge.Binaries.Select(b => b.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The code is compared only where the program is another one, and before the new copies replace these.
        var (earlierIndex, earlierCopies) = await EvidenceCopies.ReadCurrentAsync(store.Folder, earlier?.EvidenceSha256, f => quoted.Contains(f.File) || !analyzed.Contains(f.BinarySha256), ct).ConfigureAwait(false);

        using var draft = await EvidenceCopies.PrepareAsync(projectDirectory, knowledge, redactor, ct).ConfigureAwait(false);
        if (earlier is not null && !acceptMissing)
            LostSource.Refuse(earlier, draft.Files, knowledge, redactor, Unchanged);
        var copies = new List<(EvidenceFile File, string Text)>();
        foreach (var file in draft.Files.OrderBy(f => f.File, StringComparer.Ordinal))
            copies.Add((file, await draft.ReadAsync(file, ct).ConfigureAwait(false)));

        var withoutSource = WithoutSource(knowledge, redactor);
        // Reading the code of a large program can take long and does not listen, so a cancelled run does not wait for it.
        var (changes, code) = await Task.Run(() =>
        {
            var source = new List<CSharpFile>();
            foreach (var (file, text) in copies.Where(c => c.File.File.StartsWith(EvidenceCopies.SourceCopies, StringComparison.Ordinal)))
            {
                ct.ThrowIfCancellationRequested();
                source.Add(CSharpFile.Parse(file, text));
            }
            var found = Extract(copies, source, draft.EntryType, withoutSource, ct);
            ct.ThrowIfCancellationRequested();
            var missing = ofAgents.Where(f => !earlierCopies.ContainsKey(f.File)).Select(f => f.Id).ToList();
            if (missing.Count > 0)
                found = found with { Notes = [$"The earlier copies from which an agent took these facts are missing or were changed, so they were only looked for by their quotes: {string.Join(", ", missing)}.", .. found.Notes] };
            var merged = FactMerger.Merge(earlier, program, found, new AgentQuotes(copies, source, earlierCopies).FindAgain, answers, f => IsSameFile(f, earlierIndex, draft.Files));
            return (merged, earlier is null ? CodeChanges.None : CodeChanges.Between(earlier, earlierIndex, earlierCopies, draft.Files, source));
        }, ct).WaitAsync(ct).ConfigureAwait(false);
        var at = TimeProvider.System.GetLocalNow();
        var review = earlier is null ? [] : EntryReviews.After(earlier, changes.Spec, code, at);
        var isNewBuild = earlier is not null && (code.Any || CodeChanges.IsNewBuild(earlierIndex, draft.Files));
        var lastBuild = code.Any ? new BuildChanges(at, code.Changed, code.Added, code.Removed) { IsNotCompared = code.IsNotCompared, Perhaps = [.. code.Perhaps.Select(p => new CallsChanged(p.Id, p.Members))] }
            : isNewBuild ? null : earlier?.LastBuild;
        changes = changes with { Spec = changes.Spec with { EvidenceSha256 = draft.IndexSha256, Review = review, LastBuild = lastBuild } };

        // The copies first: they can be put back with a move when the other file cannot be saved. Cancelling the save only
        // ends its wait for a program that has the file open.
        await draft.ReplaceAsync(() => store.SaveAsync(changes.Spec, ct), ct).ConfigureAwait(false);
        return new FactsResult(changes, withoutSource)
        {
            OpenAgain = earlier is null ? [] : EntryRules.OpenedBy(earlier, changes.Spec, answers),
            Unfinished = unfinished,
            Code = code,
            LastBuild = lastBuild,
            IsNewBuild = isNewBuild,
            Review = EntryReviews.Open(changes.Spec),
            Doubts = EntryReviews.Doubts(changes.Spec, answers),
            HasEarlier = earlier is not null,
        };
    }

    /// <summary>Whether the file from which a fact was read is still the same. Settings change without the program.</summary>
    private static bool IsSameFile(SpecFact fact, IReadOnlyList<EvidenceFile> earlier, IReadOnlyList<EvidenceFile> now) =>
        fact.File.StartsWith(EvidenceCopies.SettingsCopies, StringComparison.Ordinal)
            ? earlier.FirstOrDefault(f => f.File == fact.File) is { } before && now.Any(f => f.File == fact.File && f.OriginalSha256 == before.OriginalSha256)
            : now.Any(f => f.BinarySha256.Equals(fact.Sha256, StringComparison.OrdinalIgnoreCase));

    private static FoundFacts Extract(List<(EvidenceFile File, string Text)> copies, List<CSharpFile> source, string? entryType, List<string> withoutSource, CancellationToken ct)
    {
        var parts = new List<FoundFacts>();
        if (source.Count == 0)
            parts.Add(new FoundFacts([], ["There are no rules from code, because the project has no C# source of the program."]));
        else if (withoutSource.Count > 0)
            parts.Add(new FoundFacts([], [$"There are no rules from the code of {string.Join(", ", withoutSource)}, because the project has no C# source of it."]));

        foreach (var (file, text) in copies)
        {
            ct.ThrowIfCancellationRequested();
            if (file.File == EvidenceCopies.ProgramFile || file.File.StartsWith(EvidenceCopies.LibrariesCopies, StringComparison.Ordinal))
                parts.Add(MetadataFacts.Extract(file, text));
            else if (file.File.StartsWith(EvidenceCopies.SettingsCopies, StringComparison.Ordinal))
                parts.Add(SettingsFacts.Extract(file, text));
        }
        if (source.Count > 0)
        {
            parts.Add(DataFacts.Extract(source, InSource(entryType), copies.Find(c => c.File.File == EvidenceCopies.ProgramFile).File.Assembly));
            ct.ThrowIfCancellationRequested();
            parts.Add(ProgramFacts.Extract(source, InSource(entryType), copies.Find(c => c.File.File == EvidenceCopies.ProgramFile).File.Assembly));
        }
        return new FoundFacts([.. parts.SelectMany(p => p.Facts)], [.. parts.SelectMany(p => p.Notes)]);
    }

    /// <summary>ILSpy writes the characters that C# does not allow in a name as numbers.</summary>
    internal static string? InSource(string? type) => type is null ? null
        : string.Concat(type.Select(c => char.IsLetterOrDigit(c) || c is '_' or '.' ? c.ToString() : $"_{(int)c:X4}"));

    private static List<string> WithoutSource(NativeKnowledge knowledge, TrafficRedactor redactor) =>
    [
        .. knowledge.Binaries.Where(b => b.Kind == AppFileKind.DotNet && b.SourceFolder is null && !knowledge.IsOutsideApp(b))
            .Select(b => TerminalText.Escape(redactor.RedactFound("name", knowledge.DisplayName(b)))).Distinct(StringComparer.Ordinal),
    ];
}
