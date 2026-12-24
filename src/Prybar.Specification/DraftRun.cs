using System.Text.RegularExpressions;
using Prybar.Export;
using Prybar.Specification.Facts;

namespace Prybar.Specification;

/// <param name="Problems">Everything that is wrong with the draft. When there is something, nothing was changed.</param>
/// <param name="Spec">The specification now; null when there is a problem.</param>
public sealed record DraftResult(IReadOnlyList<string> Problems, AppSpec? Spec)
{
    /// <summary>The ids that the new items of the draft have now.</summary>
    public IReadOnlyList<(string Draft, string Id)> NewIds { get; init; } = [];

    /// <summary>Facts of an agent whose quote was at another line than the draft said.</summary>
    public IReadOnlyList<(string Id, int Said, int Line)> CorrectedLines { get; init; } = [];

    /// <summary>What the draft leaves out, so that its id is retired, with its title or subject.</summary>
    public IReadOnlyList<(string Id, string Title)> Retired { get; init; } = [];

    /// <summary>Entries that the draft leaves out and that stay, because the owner said something about them.</summary>
    public IReadOnlyList<string> KeptForOwner { get; init; } = [];

    /// <summary>Facts of an agent that nothing in the draft names and that stay, because words of the owner rest on them, with the ids of those.</summary>
    public IReadOnlyList<(string Id, IReadOnlyList<string> For)> KeptFacts { get; init; } = [];

    /// <summary>Facts and entries that were there before and that the draft changed.</summary>
    public IReadOnlyList<(string Id, IReadOnlyList<ChangedProperty> Properties)> Changed { get; init; } = [];

    /// <summary>The draft has the entries in another order, and changed nothing else.</summary>
    public bool IsOnlyReordered { get; init; }

    /// <summary>Entries with a text that names an id which the draft retired, with the properties and these ids.</summary>
    public IReadOnlyList<(string Id, IReadOnlyList<string> Properties, IReadOnlyList<string> Retired)> StillNamed { get; init; } = [];

    /// <summary>Entries about which the owner said something, with the properties that the draft changed.</summary>
    public IReadOnlyList<(string Id, IReadOnlyList<string> Properties)> ChangedAfterOwner { get; init; } = [];

    /// <summary>Entries whose statement the draft changed and that rest on words of the owner about another entry, with the ids of those.</summary>
    public IReadOnlyList<(string Id, IReadOnlyList<string> Properties, IReadOnlyList<string> On)> ChangedOnAnswer { get; init; } = [];

    /// <summary>Questions that the owner has to answer again, because the draft puts them on other facts.</summary>
    public IReadOnlyList<string> OpenAgain { get; init; } = [];

    /// <summary>Decisions and corrections about which the owner has to be asked again.</summary>
    public IReadOnlyList<OwnerDoubt> Doubts { get; init; } = [];

    /// <inheritdoc cref="SpecStore.DeleteUnfinishedAnswersAsync"/>
    public IReadOnlyList<string> Unfinished { get; init; } = [];
}

/// <param name="Name">The property as in a draft, such as <c>looksLikeDefect</c>.</param>
/// <param name="Before">Its value before; null when it was not set.</param>
/// <param name="After">Its value now; null when it is not set.</param>
/// <param name="IsDropped">It was set before, and the draft leaves it out.</param>
public sealed record ChangedProperty(string Name, string? Before, string? After, bool IsDropped);

/// <summary>Takes the draft of an agent into the stored specification.</summary>
public static partial class DraftRun
{
    private const string Unchanged = "Nothing was changed.";
    private const string NoSpecification = "There is no specification yet. Run `prybar spec facts` first. " + Unchanged;

    /// <param name="projectDirectory">The folder of the project.</param>
    /// <param name="draftFile">The file that the agent wrote.</param>
    /// <param name="redactor">Recognizes credentials in the texts of the draft.</param>
    /// <param name="patience">How long to wait for another run.</param>
    /// <param name="isUpdate">Whether what the draft does not name stays as it is. Otherwise the draft holds everything that is to stay.</param>
    /// <param name="ct">Cancels the run. The stored file is then the earlier one.</param>
    /// <exception cref="InvalidDataException">There is no draft or no specification, or a stored file is damaged. Nothing was changed.</exception>
    /// <exception cref="IOException">A file is in use or cannot be read or written. The earlier specification was kept.</exception>
    public static async Task<DraftResult> ApplyAsync(string projectDirectory, string draftFile, TrafficRedactor redactor, TimeSpan patience, bool isUpdate = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draftFile);
        ArgumentNullException.ThrowIfNull(redactor);
        var store = new SpecStore(projectDirectory);
        var draft = await DraftFile.ReadAsync(draftFile, isUpdate, ct).ConfigureAwait(false);
        // Before the lock, which makes a folder.
        if (await store.LoadAsync(ct).ConfigureAwait(false) is null)
            throw new InvalidDataException(NoSpecification);

        using var writing = await store.LockAsync(patience, ct).ConfigureAwait(false);
        var spec = await store.LoadAsync(ct).ConfigureAwait(false) ?? throw new InvalidDataException(NoSpecification);
        var answers = await store.LoadAnswersAsync(ct).ConfigureAwait(false);
        store.DeleteUnfinishedFiles();
        var unfinished = await store.DeleteUnfinishedAnswersAsync(ct).ConfigureAwait(false);
        await EvidenceCopies.RecoverAsync(projectDirectory, spec.EvidenceSha256, ct).ConfigureAwait(false);
        var (index, damage) = await EvidenceReader.ReadIndexAsync(store.Folder, spec.EvidenceSha256, ct).ConfigureAwait(false);
        if (damage is not null)
            throw new InvalidDataException($"spec/{EvidenceReader.IndexName}: {damage} {Unchanged}");

        var (facts, problems, corrected) = await PlaceAsync(store.Folder, draft.Facts, index, ct).ConfigureAwait(false);
        var changes = DraftMerger.Merge(spec, facts, draft.Entries, answers, [.. index.Select(f => f.File)], draft.Unreadable, draft.HasList, isUpdate ? draft.Remove : null);
        problems = [.. draft.Problems, .. problems, .. changes.Problems, .. Credentials(draft.Texts, redactor)];
        if (problems.Count > 0 || changes.Spec is null)
            return new DraftResult(problems, null);

        await store.SaveAsync(changes.Spec, ct).ConfigureAwait(false);
        var ids = changes.NewIds.ToDictionary(n => n.Draft, n => n.Id, StringComparer.Ordinal);
        return new DraftResult([], changes.Spec)
        {
            NewIds = changes.NewIds,
            CorrectedLines = [.. corrected.Select(c => (ids.GetValueOrDefault(c.Id, c.Id), c.Said, c.Line))],
            Retired = changes.Retired,
            KeptForOwner = changes.KeptForOwner,
            Changed = changes.Changed,
            IsOnlyReordered = changes.IsOnlyReordered,
            StillNamed = changes.StillNamed,
            ChangedAfterOwner = changes.ChangedAfterOwner,
            ChangedOnAnswer = changes.ChangedOnAnswer,
            KeptFacts = changes.KeptFacts,
            OpenAgain = changes.OpenAgain,
            Doubts = changes.Doubts,
            Unfinished = unfinished,
        };
    }

    /// <summary>Looks for the quote of each fact. Only files of the index are opened, whatever a draft names.</summary>
    private static async Task<(IReadOnlyList<DraftItem<SpecFact>> Facts, IReadOnlyList<string> Problems, IReadOnlyList<(string Id, int Said, int Line)> Corrected)> PlaceAsync(
        string specFolder, IReadOnlyList<DraftItem<SpecFact>> facts, IReadOnlyList<EvidenceFile> index, CancellationToken ct)
    {
        var placed = facts.ToArray();
        var problems = new List<string>();
        var corrected = new List<(string, int, int)>();
        foreach (var group in facts.Index().GroupBy(f => f.Item.Value.File, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (index.FirstOrDefault(f => f.File == group.Key) is not { } file)
                continue; // The merger reports it.
            var (text, damage) = await EvidenceReader.ReadAsync(specFolder, file, ct).ConfigureAwait(false);
            var cited = text is null ? null : new CitedFile(file, text);
            foreach (var (at, (place, fact)) in group)
            {
                var (found, property, problem) = cited?.Place(fact) ?? (null, "file", damage!);
                if (found is null)
                {
                    problems.Add($"{DraftMerger.At(place, property, fact.Id)}: {problem}");
                    continue;
                }
                if (found.Line != fact.Line)
                    corrected.Add((fact.Id, fact.Line, found.Line));
                placed[at] = facts[at] with { Value = found };
            }
        }
        return (placed, problems, corrected);
    }

    /// <summary>
    /// Everything under <c>spec/</c> is made from copies without credentials, so a text with one is not stored. The message
    /// does not repeat it.
    /// </summary>
    private static IEnumerable<string> Credentials(IReadOnlyList<DraftItem<string>> texts, TrafficRedactor redactor) => texts
        .Where(t => redactor.RemoveKnown(t.Value) != t.Value || PartsOf(t.Value).Any(p => HasCredential(p, redactor)))
        .Select(t => $"{t.Place}: this looks like it holds a credential. Write it without the value.").Distinct(StringComparer.Ordinal);

    /// <summary>Each kind knows forms that the other one does not.</summary>
    private static bool HasCredential(string text, TrafficRedactor redactor) => redactor.RedactFound("note", text) != text || redactor.RedactFound("name", text) != text;

    /// <summary>
    /// Splits a text after a quoted label: in <c>asks for "Password:" and then for "Again:"</c>, what follows is no value. It
    /// is not split when a value can follow all the same.
    /// </summary>
    private static IEnumerable<string> PartsOf(string text)
    {
        var (start, counted, signs) = (0, 0, 0);
        var lastMixed = Mixed().Matches(text).LastOrDefault()?.Index ?? -1;
        foreach (Match label in EndOfLabel().Matches(text))
        {
            signs += text.AsSpan(counted, label.Index - counted).Count('"');
            counted = label.Index;
            var isClosing = signs % 2 == 1;
            if (!isClosing || lastMixed > label.Index)
                continue;
            yield return text[start..label.Index];
            start = label.Index + 1;
        }
        yield return text[start..];
    }

    // A quotation mark after a name with : or =, and then the end, a sign or a sentence that goes on.
    [GeneratedRegex(@"(?<=[\p{L}\p{Nd}_][:=] ?)""(?=\s*\z|[.,;)!?](?:\s|\z)|\s+\p{Ll}+[\s.])", RegexOptions.CultureInvariant)]
    private static partial Regex EndOfLabel();

    // A word with letters and digits, as many passwords and no words of a sentence. Ids of the specification are none.
    [GeneratedRegex(@"(?<![\p{L}\p{Nd}_-])(?!(?:F|FEA|REQ|DES|TST|QUE)-[0-9]+(?![\p{L}\p{Nd}_-])|new:)(?=[\p{L}_-]*\p{Nd})(?=[\p{Nd}_-]*\p{L})[\p{L}\p{Nd}_-]+", RegexOptions.CultureInvariant)]
    private static partial Regex Mixed();
}
