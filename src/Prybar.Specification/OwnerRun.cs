using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Prybar.Export;

namespace Prybar.Specification;

/// <param name="Question">The question as the specification has it.</param>
/// <param name="Answer">The answer of the owner; it is there too when the question is open again.</param>
/// <param name="OpenAgain">Why the answer does not count any more; null when it does, or when there is none.</param>
/// <param name="NewFacts">The facts behind the question that the owner did not have when they answered. Only for one that is open again.</param>
public sealed record OwnerQuestion(SpecEntry Question, OwnerAnswer? Answer, string? OpenAgain, IReadOnlyList<SpecFact> NewFacts)
{
    public bool IsOpen => Answer is null || OpenAgain is not null;

    /// <summary>Facts behind the answer that the specification does not have any more.</summary>
    public IReadOnlyList<string> GoneFacts { get; init; } = [];

    /// <summary>What happened to these facts, in sentences for the owner; null when none is gone.</summary>
    public string? Changed { get; init; }
}

/// <param name="Questions">All questions, the most important ones first.</param>
/// <param name="WithoutQuestion">Answers whose question no longer exists.</param>
public sealed record OwnerQuestions(IReadOnlyList<OwnerQuestion> Questions, IReadOnlyList<OwnerAnswer> WithoutQuestion)
{
    /// <summary>The questions of <see cref="WithoutQuestion"/> that a draft retired. Of others, only the id is known.</summary>
    public IReadOnlyList<SpecEntry> EarlierQuestions { get; init; } = [];

    /// <summary>Decisions and corrections that the owner has to look at again, with why.</summary>
    public IReadOnlyList<(OwnerDoubt Doubt, string Why)> Doubts { get; init; } = [];

    /// <summary>The questions, and the entries that the owner spoke about, whose text nobody compared with the changed code yet.</summary>
    public IReadOnlyList<string> NotCompared { get; init; } = [];

    /// <inheritdoc cref="SpecStore.DeleteUnfinishedAnswersAsync"/>
    public IReadOnlyList<string> Unfinished { get; init; } = [];
}

/// <param name="Entry">What the owner spoke about, as the specification has it.</param>
/// <param name="Now">What is stored now.</param>
/// <param name="Earlier">What was replaced and is stored nowhere any more. A file that was edited by hand can hold several.</param>
/// <param name="IsChanged">False when the owner had said the same before, so that nothing was written.</param>
/// <param name="OpenQuestions">How many questions are open now.</param>
public sealed record OwnerResult<T>(SpecEntry Entry, T Now, IReadOnlyList<T> Earlier, bool IsChanged, int OpenQuestions)
{
    /// <summary>The correction that counts for the entry, when the owner decided about one that they corrected.</summary>
    public string? OwnerText { get; init; }

    /// <summary>The code behind the entry changed, and nobody compared its text with it yet, so the text can be false.</summary>
    public bool IsNotCompared { get; init; }

    /// <inheritdoc cref="SpecStore.DeleteUnfinishedAnswersAsync"/>
    public IReadOnlyList<string> Unfinished { get; init; } = [];
}

/// <summary>What <c>spec answer --from</c> did.</summary>
/// <param name="Copied">The questions of this project that got an answer.</param>
public sealed record CopiedAnswers(IReadOnlyList<(SpecEntry Question, OwnerAnswer Answer)> Copied)
{
    /// <summary>Questions of this project with the same text that had an answer already.</summary>
    public IReadOnlyList<string> AlreadyAnswered { get; init; } = [];

    /// <summary>Questions of this project whose text the other project has more than once, with different answers.</summary>
    public IReadOnlyList<string> Contradicting { get; init; } = [];

    /// <summary>Questions of this project with an answer in the other one, but with an id or a hidden value in them, so that the same words can mean something else.</summary>
    public IReadOnlyList<SpecEntry> NotComparable { get; init; } = [];

    /// <summary>Answers of the other project whose question no longer exists there.</summary>
    public IReadOnlyList<string> WithoutQuestion { get; init; } = [];

    /// <inheritdoc cref="SpecStore.DeleteUnfinishedAnswersAsync"/>
    public IReadOnlyList<string> Unfinished { get; init; } = [];

    /// <summary>Questions of the other project that are open again there.</summary>
    public IReadOnlyList<string> OpenThere { get; init; } = [];

    /// <summary>Answered questions of the other project whose text no question here has.</summary>
    public IReadOnlyList<string> NotAskedHere { get; init; } = [];
}

/// <summary>
/// Stores what the owner says. Nobody can make these words again, so only <c>answers.json</c> is written, they are stored
/// as they were given, and whatever is replaced is returned to be shown.
/// </summary>
public static partial class OwnerRun
{
    internal const string Answer = "answer";
    private const int ShownIds = 40;
    private const string Unchanged = "Nothing was changed.";
    private const string NoSpecification = "There is no specification yet. Run `prybar spec facts` first. " + Unchanged;

    /// <summary>
    /// Whether an answer says that its owner does not know it. Only an answer that begins with one of these sentences counts:
    /// words like "nobody knows why" can be a part of a real answer.
    /// </summary>
    public static bool SaysNotKnown(string answer) => NotKnown().IsMatch(answer);

    [GeneratedRegex(@"\A\W*(?:(?:sorry,? )?(?:(?:i|we) )?(?:(?:really )?do not|(?:really )?don['’]?t) know(?: (?:it|this|that|yet|either))?|(?:(?:it|this|that) is )?(?:not known|unknown)|(?:i have )?no idea|(?:das )?wei(?:ß|ss) ich (?:leider )?nicht|ich wei(?:ß|ss) (?:es |das )?(?:leider )?nicht|keine ahnung|nicht bekannt|unbekannt)(?=\s*(?:[.,;:!?)\n\r-]|\z))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotKnown();

    // ── Questions ────────────────────────────────────────────────────────────

    /// <summary>All questions, the most important ones first.</summary>
    public static IReadOnlyList<OwnerQuestion> QuestionsOf(AppSpec spec, OwnerAnswers answers)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(answers);
        var rules = new EntryRules(spec, answers);
        var open = rules.OpenAgain().ToDictionary(q => q.Id, q => q.Reason, StringComparer.Ordinal);
        var said = answers.Answers.ToLookup(a => a.Id, StringComparer.Ordinal);
        var facts = spec.Facts.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. InOrder(spec.Entries.Where(e => e.Kind == EntryKind.Question)).Select(q =>
            {
                var answer = said[q.Id].LastOrDefault();
                var reason = open.GetValueOrDefault(q.Id);
                IReadOnlyList<string> gone = reason is null ? [] : [.. answer!.Facts.Except(facts, StringComparer.Ordinal)];
                return new OwnerQuestion(q, answer, reason, reason is null ? [] : [.. rules.FactsOf(q).Distinct().Where(f => !answer!.Facts.Contains(f.Id, StringComparer.Ordinal))])
                {
                    GoneFacts = gone,
                    Changed = gone.Count == 0 ? null : ChangeOf(spec, gone, Answer, id => id),
                };
            }),
        ];
    }

    /// <summary>
    /// Why something that the owner said is asked again. The program is only blamed when it is another one: Prybar can also
    /// read the same file in another way than before.
    /// </summary>
    /// <param name="spec">The specification.</param>
    /// <param name="gone">The facts behind it that the specification does not have any more; at least one.</param>
    /// <param name="said">What the owner gave: <see cref="Answer"/>, a correction or a decision.</param>
    /// <param name="show">Writes an id for the reader.</param>
    internal static string ChangeOf(AppSpec spec, IReadOnlyList<string> gone, string said, Func<string, string> show)
    {
        var reasons = gone.ToLookup(id => spec.GoneWithoutChange.TryGetValue(id, out var reason) ? reason : (GoneReason?)null);
        var sentences = new List<string>();
        if (reasons[null].Any())
        {
            sentences.Add($"The program changed since {(said == Answer ? "then" : $"your {said}")}: something that {(said == Answer ? $"your {said}" : "it")} was based on is no longer in it "
                + $"({string.Join(", ", reasons[null].Select(show))}).");
        }
        if (reasons[GoneReason.ReadDifferently].Any())
            sentences.Add($"The program is the same, but Prybar reads it differently now, and does not find something that your {said} was based on ({string.Join(", ", reasons[GoneReason.ReadDifferently].Select(show))}).");
        if (reasons[GoneReason.LeftOut].Any())
            sentences.Add($"The agent took back something that your {said} was based on ({string.Join(", ", reasons[GoneReason.LeftOut].Select(show))}).");
        return string.Join(" ", sentences);
    }

    /// <summary>What the owner does when their words are still right, and when they are not.</summary>
    internal static string HowToConfirm(OwnerDoubt doubt) => doubt.Said == EntryReviews.Correction
        ? $"{First(doubt)}`prybar spec correct {doubt.Entry.Id}` with the same text confirms it, and with another text replaces it."
        : $"{First(doubt)}`prybar spec decide {doubt.Entry.Id}` with the same decision confirms it, and with another one replaces it.";

    private static string First(OwnerDoubt doubt) => doubt.IsNotCompared ? "Compare the text with the code first. After that, " : "";

    /// <summary>Reads the questions of a project. It changes nothing.</summary>
    /// <exception cref="InvalidDataException">There is no specification, or a file is damaged.</exception>
    public static async Task<OwnerQuestions> QuestionsAsync(string projectDirectory, CancellationToken ct = default)
    {
        var store = new SpecStore(projectDirectory);
        var (spec, answers) = await LoadAsync(store, ct).ConfigureAwait(false);
        return new OwnerQuestions(QuestionsOf(spec, answers), WithoutQuestion(spec, answers))
        {
            Doubts = [.. EntryReviews.Doubts(spec, answers).Select(d => (d, d.Describe(spec, id => id, text => text)))],
            EarlierQuestions = spec.EarlierQuestions,
            NotCompared = EntryReviews.NotCompared(spec, answers),
            Unfinished = await store.FindUnfinishedAnswersAsync(ct).ConfigureAwait(false),
        };
    }

    private static IReadOnlyList<OwnerAnswer> WithoutQuestion(AppSpec spec, OwnerAnswers answers)
    {
        var questions = spec.Entries.Where(e => e.Kind == EntryKind.Question).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        return [.. answers.Answers.Where(a => !questions.Contains(a.Id))];
    }

    // ── Words of the owner ───────────────────────────────────────────────────

    /// <summary>Stores the answer to a question. An earlier one is replaced.</summary>
    /// <exception cref="InvalidDataException">The id or the text cannot be used, or a file is damaged. Nothing was changed.</exception>
    /// <exception cref="IOException">Another run kept the lock, or the file cannot be written. Nothing was changed.</exception>
    public static Task<OwnerResult<OwnerAnswer>> AnswerAsync(string projectDirectory, string id, string text, TimeSpan patience, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        CheckText(text, "The answer");
        return ChangeAsync(projectDirectory, patience, (spec, answers) =>
        {
            var question = Find(spec, answers, id, [EntryKind.Question], kind => kind == EntryKind.Requirement
                ? "To say that it is wrong and what is right, use `prybar spec correct`. To say whether a rebuild keeps it, use `prybar spec decide`."
                : "To say that it is wrong and what is right, use `prybar spec correct`.");
            var rules = new EntryRules(spec, answers);
            var earlier = answers.Answers.Where(a => a.Id == question.Id).ToList();
            // For a question that is open again, the same words are a new answer: the owner looked at the facts of today.
            if (earlier.Count > 0 && earlier[^1].Text == text && !rules.OpenAgain().Any(q => q.Id == question.Id) && !spec.Review.Any(r => r.Id == question.Id && r.Since > earlier[^1].At))
                return (answers, question, earlier[^1], []);
            var now = new OwnerAnswer(question.Id, text, Now(), FactIds(rules, question));
            return (answers with { Answers = [.. answers.Answers.Where(a => a.Id != question.Id), now] }, question, now, earlier);
        }, ct);
    }

    /// <summary>Stores what is right instead of the text of an entry. An earlier correction is replaced.</summary>
    /// <inheritdoc cref="AnswerAsync" path="/exception"/>
    public static Task<OwnerResult<OwnerAnswer>> CorrectAsync(string projectDirectory, string id, string text, TimeSpan patience, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        CheckText(text, "The correction");
        return ChangeAsync(projectDirectory, patience, (spec, answers) =>
        {
            var entry = Find(spec, answers, id, [EntryKind.Feature, EntryKind.Requirement, EntryKind.Design, EntryKind.Test], _ => "To answer it, use `prybar spec answer`.");
            var earlier = answers.Corrections.Where(c => c.Id == entry.Id).ToList();
            // When something behind it is another one now, the same words confirm the correction, as they do for an answer.
            if (earlier.Count > 0 && earlier[^1].Text == text && !IsInDoubt(spec, answers, entry, EntryReviews.Correction))
                return (answers, entry, earlier[^1], []);
            var now = new OwnerAnswer(entry.Id, text, Now(), FactsBehind(spec, answers, entry));
            return (answers with { Corrections = [.. answers.Corrections.Where(c => c.Id != entry.Id), now] }, entry, now, earlier);
        }, ct);
    }

    /// <summary>Stores what a rebuild does with a requirement. An earlier decision is replaced, or taken back with <see cref="RebuildDecision.Undecided"/>.</summary>
    /// <inheritdoc cref="AnswerAsync" path="/exception"/>
    public static async Task<OwnerResult<OwnerDecision>> DecideAsync(string projectDirectory, string id, RebuildDecision decision, string? why, TimeSpan patience, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (why is not null && decision == RebuildDecision.Undecided)
            throw new InvalidDataException($"A decision that is taken back has no reason, so the reason would be lost. {Unchanged}");
        if (why is not null)
            CheckText(why, "The reason");
        string? corrected = null;
        var result = await ChangeAsync(projectDirectory, patience, (spec, answers) =>
        {
            var requirement = Find(spec, answers, id, [EntryKind.Requirement], kind => kind == EntryKind.Question
                ? "Only requirements are decided. To answer it, use `prybar spec answer`."
                : "Only requirements are decided. To say that it is wrong and what is right, use `prybar spec correct`.");
            var earlier = answers.Decisions.Where(d => d.Id == requirement.Id).ToList();
            corrected = answers.Corrections.LastOrDefault(c => c.Id == requirement.Id)?.Text;
            if (decision == RebuildDecision.Undecided)
            {
                var none = new OwnerDecision(requirement.Id, decision, null, Now());
                return (earlier.Count == 0 ? answers : answers with { Decisions = [.. answers.Decisions.Where(d => d.Id != requirement.Id)] }, requirement, none, earlier);
            }
            // Without a reason, the same decision must not take the earlier reason away.
            if (earlier.Count > 0 && earlier[^1].Decision == decision && (why is null || earlier[^1].Why == why))
            {
                if (!IsInDoubt(spec, answers, requirement, EntryReviews.Decision) && earlier[^1].Text is not null)
                    return (answers, requirement, earlier[^1], []);
                why = earlier[^1].Why;
            }
            if (decision == RebuildDecision.Change && why is null)
                throw new InvalidDataException($"The text is missing: say what you want instead, with `prybar spec decide {requirement.Id} change \"<what you want instead>\"`, or put it in a file and use --file. {Unchanged}");
            // With what the owner decided about, because an agent can change it when the program changes.
            var now = new OwnerDecision(requirement.Id, decision, why, Now()) { Facts = FactsBehind(spec, answers, requirement), Title = requirement.Title, Text = corrected ?? requirement.Text };
            return (answers with { Decisions = [.. answers.Decisions.Where(d => d.Id != requirement.Id), now] }, requirement, now, earlier);
        }, ct).ConfigureAwait(false);
        return result with { OwnerText = corrected };
    }

    /// <summary>Those that exist. One that is gone would open the question again at once.</summary>
    private static IReadOnlyList<string> FactIds(EntryRules rules, SpecEntry entry) => [.. rules.FactsOf(entry).Select(f => f.Id).Distinct(StringComparer.Ordinal)];

    /// <summary>A test can also name its facts in expectedFrom.</summary>
    private static IReadOnlyList<string> FactsBehind(AppSpec spec, OwnerAnswers answers, SpecEntry entry) =>
        FactIds(new EntryRules(spec, answers), entry with { BasedOn = [.. entry.BasedOn, .. EntryRules.IdsIn(entry.ExpectedFrom)] });

    private static bool IsInDoubt(AppSpec spec, OwnerAnswers answers, SpecEntry entry, string said) => EntryReviews.Doubts(spec, answers).Any(d => d.Entry.Id == entry.Id && d.Said == said);

    /// <summary>With the time zone of the owner, so that the date is the one that they remember.</summary>
    private static DateTimeOffset Now() => TimeProvider.System.GetLocalNow();

    private static async Task<OwnerResult<T>> ChangeAsync<T>(string projectDirectory, TimeSpan patience,
        Func<AppSpec, OwnerAnswers, (OwnerAnswers After, SpecEntry Entry, T Now, IReadOnlyList<T> Earlier)> change, CancellationToken ct)
    {
        var store = new SpecStore(projectDirectory);
        await LoadAsync(store, ct).ConfigureAwait(false); // Before the lock, which makes a folder.
        using var writing = await store.LockAsync(patience, ct).ConfigureAwait(false);
        var (spec, before) = await LoadAsync(store, ct).ConfigureAwait(false);
        var (after, entry, now, earlier) = change(spec, before);
        var unfinished = await store.DeleteUnfinishedAnswersAsync(ct).ConfigureAwait(false);
        var isChanged = !ReferenceEquals(before, after);
        if (isChanged)
            await store.SaveAnswersAsync(after, ct).ConfigureAwait(false);
        return new OwnerResult<T>(entry, now, earlier, isChanged, QuestionsOf(spec, after).Count(q => q.IsOpen)) { IsNotCompared = EntryReviews.Open(spec).Any(r => r.Id == entry.Id), Unfinished = unfinished };
    }

    private static async Task<(AppSpec Spec, OwnerAnswers Answers)> LoadAsync(SpecStore store, CancellationToken ct)
    {
        var spec = await store.LoadAsync(ct).ConfigureAwait(false) ?? throw new InvalidDataException(NoSpecification);
        FactMerger.CheckIds(spec); // With an id that is there twice, nobody knows what the owner speaks about.
        return (spec, await store.LoadAnswersAsync(ct).ConfigureAwait(false));
    }

    // ── From another project ─────────────────────────────────────────────────

    /// <summary>Copies the answers to questions with the same text. No answer is replaced, and the other project is only read.</summary>
    /// <param name="projectDirectory">The project that gets the answers.</param>
    /// <param name="otherDirectory">The project that has them.</param>
    /// <param name="patience">How long to wait for another run.</param>
    /// <param name="ct">Cancels the run.</param>
    /// <inheritdoc cref="AnswerAsync" path="/exception"/>
    public static async Task<CopiedAnswers> CopyAnswersAsync(string projectDirectory, string otherDirectory, TimeSpan patience, CancellationToken ct = default)
    {
        if (string.Equals(FolderOf(projectDirectory), FolderOf(otherDirectory), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException($"The answers would be copied from the project to itself. Name another project. {Unchanged}");

        // Without its lock, which is a file. Each file is replaced in one step, so none is read half written.
        var other = new SpecStore(otherDirectory);
        var otherSpec = await other.LoadAsync(ct).ConfigureAwait(false) ?? throw new InvalidDataException($"The other project has no specification, so it has no answers. {Unchanged}");
        if (FactMerger.IdProblems(otherSpec).Any())
            throw new InvalidDataException($"The specification in {other.Folder} is damaged: an id is missing, used twice or retired. Run `prybar spec check` on that project. {Unchanged}");
        var otherAnswers = await other.LoadAnswersAsync(ct).ConfigureAwait(false);
        var there = QuestionsOf(otherSpec, otherAnswers).Where(q => q.Answer is not null).ToList();
        var valid = there.Where(q => !q.IsOpen).ToLookup(q => Joined(q.Question.Text), StringComparer.Ordinal);

        var store = new SpecStore(projectDirectory);
        await LoadAsync(store, ct).ConfigureAwait(false);
        using var writing = await store.LockAsync(patience, ct).ConfigureAwait(false);
        var (spec, answers) = await LoadAsync(store, ct).ConfigureAwait(false);
        var unfinished = await store.DeleteUnfinishedAnswersAsync(ct).ConfigureAwait(false);
        var here = QuestionsOf(spec, answers);
        var rules = new EntryRules(spec, answers);

        var copied = new List<(SpecEntry Question, OwnerAnswer Answer)>();
        var already = new List<string>();
        var contradicting = new List<string>();
        var notComparable = new List<SpecEntry>();
        foreach (var (question, answer, _, _) in here)
        {
            var found = valid[Joined(question.Text)].ToList();
            if (found.Count == 0)
                continue;
            if (answer is not null)
                already.Add(question.Id);
            else if (IsOfOneProject(question) || found.Exists(q => IsOfOneProject(q.Question)))
                notComparable.Add(question);
            else if (found.Exists(q => q.Answer!.Text != found[0].Answer!.Text))
                contradicting.Add(question.Id);
            else // The date stays, because that is when the owner said it.
                copied.Add((question, found[0].Answer! with { Id = question.Id, Facts = FactIds(rules, question) }));
        }
        if (copied.Count > 0)
            await store.SaveAnswersAsync(answers with { Answers = [.. answers.Answers, .. copied.Select(c => c.Answer)] }, ct).ConfigureAwait(false);

        var asked = here.Select(q => Joined(q.Question.Text)).ToHashSet(StringComparer.Ordinal);
        return new CopiedAnswers(copied)
        {
            AlreadyAnswered = already,
            Contradicting = contradicting,
            NotComparable = notComparable,
            WithoutQuestion = [.. WithoutQuestion(otherSpec, otherAnswers).Select(a => a.Id).Distinct(StringComparer.Ordinal)],
            Unfinished = unfinished,
            OpenThere = [.. there.Where(q => q.IsOpen).Select(q => q.Question.Id)],
            NotAskedHere = [.. there.Where(q => !q.IsOpen && !asked.Contains(Joined(q.Question.Text))).Select(q => q.Question.Id)],
        };
    }

    /// <summary>
    /// Whether the words mean something only in their project: an id is given out by each project for itself, and one mark
    /// stands for every hidden value. A hidden number or id shows zeros, so a zero counts as a mark too. In doubt it is true:
    /// the owner answers once more, which is better than an answer that they did not give.
    /// </summary>
    private static bool IsOfOneProject(SpecEntry question)
    {
        var words = $"{question.Title}\n{question.Text}".Normalize(NormalizationForm.FormKC); // Also full-width letters and digits.
        return LikeAnId().IsMatch(words) || words.Contains("REDACTED", StringComparison.OrdinalIgnoreCase) || TrafficRedactor.CountHidden(words) > 0 || OnlyZeros().IsMatch(words);
    }

    /// <summary>
    /// Looser than the ids of <see cref="EntryRules"/>, as people write them: "die REQ-1-Regel", "Req 1", "REQs 1 and 2",
    /// "REQ #1", "REQ:1", with any dash. In capitals it also counts directly after a letter, because
    /// Japanese has no spaces.
    /// </summary>
    [GeneratedRegex(@"(?:(?:FEA|REQ|DES|TST|QUE)|(?<![\p{Lu}\p{Ll}])(?i:FEA|REQ|DES|TST|QUE|F))[sS]?[\s\p{Pd}\p{Pc}\p{Cf}\u2212\u2043#:.]*\p{Nd}|(?<![\p{Lu}\p{Ll}])(?i:new)\s*:", RegexOptions.CultureInvariant)]
    private static partial Regex LikeAnId();

    [GeneratedRegex(@"(?<![\p{L}\p{Nd}]|\p{Nd}[.,])0+(?![\p{L}\p{Nd}]|[.,]\p{Nd})", RegexOptions.CultureInvariant)]
    private static partial Regex OnlyZeros();

    private static string FolderOf(string directory) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    private static string Joined(string text) => WhiteSpace().Replace(text, " ").Trim();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhiteSpace();

    // ── Input ────────────────────────────────────────────────────────────────

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Reads what the owner wrote into a file, without changing a character of it.</summary>
    /// <exception cref="InvalidDataException">It is not in a known encoding. This is not guessed, because letters could arrive wrong.</exception>
    public static async Task<string> ReadTextAsync(string path, CancellationToken ct = default)
    {
        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        (Encoding encoding, var start) = bytes switch
        {
            [0xEF, 0xBB, 0xBF, ..] => (Utf8, 3),
            [0xFF, 0xFE, ..] => (new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true), 2),
            [0xFE, 0xFF, ..] => (new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true), 2),
            _ => ((Encoding)Utf8, 0),
        };
        try
        {
            return encoding.GetString(bytes, start, bytes.Length - start);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException($"{path} is not a text file in UTF-8, so its letters would arrive wrong. Save it as UTF-8 and run this again. {Unchanged}", ex);
        }
    }

    private static void CheckText(string text, string what)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.EnumerateRunes().All(r => Rune.IsWhiteSpace(r) || Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format))
            throw new InvalidDataException($"{what} is empty. {Unchanged}");
        // The sign that stands for a lost character also comes out of half a pair, which JSON cannot hold.
        if (text.EnumerateRunes().Contains(Rune.ReplacementChar) || text.Contains('\0', StringComparison.Ordinal))
            throw new InvalidDataException($"{what} has characters that did not arrive correctly. Write it without them, or into a text file in UTF-8 where the command has --file. {Unchanged}");
    }

    private static SpecEntry Find(AppSpec spec, OwnerAnswers answers, string id, IReadOnlyList<EntryKind> kinds, Func<EntryKind, string> otherCommand)
    {
        id = id.Trim();
        if (spec.Entries.FirstOrDefault(e => Same(e.Id)) is { } entry)
            return kinds.Contains(entry.Kind) ? entry : throw new InvalidDataException($"{entry.Id} is a {EntryRules.NameOf(entry.Kind)}. {otherCommand(entry.Kind)} {Unchanged}");
        if (spec.Facts.FirstOrDefault(f => Same(f.Id)) is { } fact)
            throw new InvalidDataException($"{fact.Id} is a fact, which was read from a file. If what an entry says about it is wrong, use `prybar spec correct` with the id of that entry. {Unchanged}");

        var (what, fitting) = kinds switch
        {
            [EntryKind.Question] => ("Open questions", QuestionsOf(spec, answers).Where(q => q.IsOpen).Select(q => q.Question.Id).ToList()),
            [EntryKind.Requirement] => ("Requirements", IdsOf()),
            _ => ("Entries", IdsOf()),
        };
        var list = fitting.Count == 0 ? $"{what}: none." : $"{what}: {string.Join(", ", fitting.Take(ShownIds))}{(fitting.Count > ShownIds ? $" and {fitting.Count - ShownIds} more" : "")}.";
        if (spec.Retired.FirstOrDefault(Same) is { } retired)
            throw new InvalidDataException($"{retired} is retired: it was not found again, or a draft left it out. Its id is not used any more. {list} {Unchanged}");
        // What is not an id can be anything, also a password in the wrong place, so it is not repeated.
        throw new InvalidDataException($"{(IdForm().IsMatch(id) ? $"{id.ToUpperInvariant()} does not exist." : "This is not an id. An id looks like QUE-3 or REQ-14.")} {list} {Unchanged}");

        bool Same(string other) => other.Equals(id, StringComparison.OrdinalIgnoreCase);
        List<string> IdsOf() => [.. InOrder(spec.Entries.Where(e => kinds.Contains(e.Kind))).Select(e => e.Id)];
    }

    [GeneratedRegex(@"\A[A-Za-z]{1,3}-[0-9]{1,9}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdForm();

    /// <summary>Questions by importance, and all by number, so that QUE-10 comes after QUE-9.</summary>
    internal static IOrderedEnumerable<SpecEntry> InOrder(IEnumerable<SpecEntry> entries) =>
        entries.OrderBy(e => e.Kind).ThenBy(e => e.Kind == EntryKind.Question ? e.Importance : 0).ThenBy(e => e.Id.Length).ThenBy(e => e.Id, StringComparer.Ordinal);
}
