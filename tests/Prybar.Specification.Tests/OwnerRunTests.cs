using System.Text;
using FluentAssertions;
using static Prybar.Specification.Tests.SpecFolder;

namespace Prybar.Specification.Tests;

public sealed class OwnerRunTests : IAsyncLifetime, IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    private readonly SpecFolder _here = new();
    private readonly SpecFolder _other = new();

    public Task InitializeAsync() => _here.Store.SaveAsync(With(_here.Spec, "QUE-1", q => q with { BasedOn = ["F-1", "F-2"] }));

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        _here.Dispose();
        _other.Dispose();
    }

    private string AnswersFile => Path.Combine(_here.Folder, "answers.json");

    private Task<OwnerResult<OwnerAnswer>> AnswerAsync(string id, string text) => OwnerRun.AnswerAsync(_here.Project, id, text, Patience);
    private Task<OwnerResult<OwnerAnswer>> CorrectAsync(string id, string text) => OwnerRun.CorrectAsync(_here.Project, id, text, Patience);
    private Task<OwnerResult<OwnerDecision>> DecideAsync(string id, RebuildDecision decision, string? why = null) => OwnerRun.DecideAsync(_here.Project, id, decision, why, Patience);
    private Task<OwnerAnswers> StoredAsync() => _here.Store.LoadAnswersAsync();

    private async Task ChangeSpecAsync(Func<AppSpec, AppSpec> change) => await _here.Store.SaveAsync(change((await _here.Store.LoadAsync())!));

    private static async Task RefusedAsync(Func<Task> action, params string[] parts)
    {
        var message = (await action.Should().ThrowAsync<InvalidDataException>()).Which.Message;
        message.Should().ContainAll(parts).And.EndWith("Nothing was changed.");
    }

    // ── Answers ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_answer_is_stored_as_given_with_its_facts_and_the_specification_stays()
    {
        const string Text = "  Ja, für \"alle\" Größen.\r\n\n\t注文は毎朝です。 🛒\u200d \\ 'x' \u001b[31m\n";
        var before = await File.ReadAllBytesAsync(Path.Combine(_here.Folder, "spec.json"));
        await DecideAsync("REQ-1", RebuildDecision.Keep);

        var result = await AnswerAsync(" que-1 ", Text);

        var stored = await StoredAsync();
        stored.Answers.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Id = "QUE-1", Text, Facts = (string[])["F-1", "F-2"] });
        stored.Answers[0].At.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        stored.Decisions.Should().ContainSingle();
        (result.IsChanged, result.OpenQuestions, result.Earlier.Count).Should().Be((true, 0, 0));
        (await File.ReadAllBytesAsync(Path.Combine(_here.Folder, "spec.json"))).Should().Equal(before);
    }

    [Fact]
    public async Task Another_answer_replaces_the_first_and_the_same_one_changes_nothing()
    {
        await AnswerAsync("QUE-1", "Yes.");
        var before = await File.ReadAllBytesAsync(AnswersFile);

        var same = await AnswerAsync("QUE-1", "Yes.");
        (same.IsChanged, same.Earlier.Count).Should().Be((false, 0));
        (await File.ReadAllBytesAsync(AnswersFile)).Should().Equal(before);

        (await AnswerAsync("QUE-1", "No.")).Earlier.Should().ContainSingle().Which.Text.Should().Be("Yes.");
        (await StoredAsync()).Answers.Should().ContainSingle().Which.Text.Should().Be("No.");
    }

    [Fact]
    public async Task The_same_words_count_again_for_a_question_that_is_open_again()
    {
        await AnswerAsync("QUE-1", "Yes.");
        await ChangeSpecAsync(s => With(s with { Facts = [.. s.Facts.Where(f => f.Id != "F-1")], Retired = [.. s.Retired, "F-1"] }, "QUE-1", q => q with { BasedOn = ["F-1", "F-2", "F-3"] }));

        var open = (await OwnerRun.QuestionsAsync(_here.Project)).Questions.Should().ContainSingle().Which;
        open.IsOpen.Should().BeTrue();
        open.OpenAgain.Should().Contain("F-1");
        open.GoneFacts.Should().Equal("F-1");
        open.NewFacts.Select(f => f.Id).Should().Equal("F-3");

        (await AnswerAsync("QUE-1", "Yes.")).IsChanged.Should().BeTrue();
        (await StoredAsync()).Answers.Should().ContainSingle().Which.Facts.Should().Equal("F-2", "F-3");
        (await OwnerRun.QuestionsAsync(_here.Project)).Questions[0].IsOpen.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \r\n\t\u00a0\u200b")]
    public async Task Empty_text_is_refused(string text)
    {
        await RefusedAsync(() => AnswerAsync("QUE-1", text), "The answer is empty.");
        await RefusedAsync(() => CorrectAsync("REQ-1", text), "The correction is empty.");
        await RefusedAsync(() => DecideAsync("REQ-1", RebuildDecision.Keep, text), "The reason is empty.");
        File.Exists(AnswersFile).Should().BeFalse();
    }

    [Theory]
    [InlineData("Gr\ufffd\ufffde")]
    [InlineData("a\0b")]
    public Task Text_with_lost_characters_is_refused(string text) => RefusedAsync(() => AnswerAsync("QUE-1", text), "did not arrive correctly");

    [Fact]
    public Task Half_a_character_is_refused() => RefusedAsync(() => AnswerAsync("QUE-1", "a" + (char)0xD83D), "did not arrive correctly");

    [Theory]
    [InlineData("QUE-9", "QUE-9 does not exist.", "Open questions: QUE-1.")]
    [InlineData("hunter2-Correct", "This is not an id.", "Open questions: QUE-1.")]
    [InlineData("req-3", "REQ-3 is retired", "Open questions: QUE-1.")]
    [InlineData("REQ-1", "REQ-1 is a requirement.", "`prybar spec correct`", "`prybar spec decide`")]
    [InlineData("FEA-1", "FEA-1 is a feature.", "`prybar spec correct`")]
    [InlineData("F-1", "F-1 is a fact")]
    public async Task An_id_that_cannot_be_answered_says_what_to_do(string id, params string[] parts)
    {
        await RefusedAsync(() => AnswerAsync(id, "Yes."), parts);
        File.Exists(AnswersFile).Should().BeFalse();
    }

    [Fact]
    public async Task What_is_not_an_id_is_not_repeated() =>
        (await FluentActions.Awaiting(() => AnswerAsync("hunter2-Correct", "Yes.")).Should().ThrowAsync<InvalidDataException>()).Which.Message.Should().NotContain("hunter2");

    [Fact]
    public async Task Damaged_files_are_kept()
    {
        await File.WriteAllTextAsync(AnswersFile, "{ broken");
        await FluentActions.Awaiting(() => AnswerAsync("QUE-1", "Yes.")).Should().ThrowAsync<InvalidDataException>().WithMessage("The file with your answers is damaged. It was kept and nothing was changed. Restore an earlier copy.*answers.json*");
        (await File.ReadAllTextAsync(AnswersFile)).Should().Be("{ broken");
    }

    [Fact]
    public async Task Answers_at_the_same_time_are_all_kept()
    {
        await ChangeSpecAsync(s => s with { Entries = [.. s.Entries, .. Enumerable.Range(2, 7).Select(n => Entry($"QUE-{n}", EntryKind.Question, Certainty.Unknown) with { Affects = ["REQ-1"] })] });

        await Task.WhenAll(Enumerable.Range(1, 8).Select(n => Task.Run(() => OwnerRun.AnswerAsync(_here.Project, $"QUE-{n}", $"Answer {n}.", TimeSpan.FromSeconds(30)))));

        (await StoredAsync()).Answers.Select(a => a.Text).Should().BeEquivalentTo(Enumerable.Range(1, 8).Select(n => $"Answer {n}."));
    }

    [Fact]
    public async Task Without_a_specification_no_folder_is_made()
    {
        var project = Path.Combine(_here.Project, "empty");
        await RefusedAsync(() => OwnerRun.AnswerAsync(project, "QUE-1", "Yes.", Patience), "`prybar spec facts`");
        Directory.Exists(project).Should().BeFalse();
    }

    // ── Corrections and decisions ────────────────────────────────────────────

    [Fact]
    public async Task A_correction_stores_the_facts_of_the_entry_and_replaces_the_first()
    {
        await CorrectAsync("req-1", "Only open orders.");
        (await StoredAsync()).Corrections.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Id = "REQ-1", Text = "Only open orders.", Facts = (string[])["F-1", "F-2"] });

        (await CorrectAsync("REQ-1", "Only open orders.")).IsChanged.Should().BeFalse();
        (await CorrectAsync("REQ-1", "All orders.")).Earlier.Should().ContainSingle().Which.Text.Should().Be("Only open orders.");
        (await CorrectAsync("TST-1", "It stops.")).Now.Facts.Should().Equal("F-2");
        (await StoredAsync()).Corrections.Select(c => c.Text).Should().Equal("All orders.", "It stops.");
    }

    [Fact]
    public async Task A_decision_replaces_the_first_and_keeps_its_reason_when_it_is_only_repeated()
    {
        await DecideAsync("req-1", RebuildDecision.Keep, "We need it.");

        (await DecideAsync("REQ-1", RebuildDecision.Keep)).IsChanged.Should().BeFalse();
        (await StoredAsync()).Decisions.Should().ContainSingle().Which.Why.Should().Be("We need it.");

        (await DecideAsync("REQ-1", RebuildDecision.Drop)).Earlier.Should().ContainSingle().Which.Why.Should().Be("We need it.");
        (await StoredAsync()).Decisions.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Id = "REQ-1", Decision = RebuildDecision.Drop, Why = (string?)null });
    }

    [Fact]
    public async Task A_decision_can_be_taken_back()
    {
        (await DecideAsync("REQ-1", RebuildDecision.Undecided)).IsChanged.Should().BeFalse();
        await DecideAsync("REQ-1", RebuildDecision.Keep, "We need it.");

        await RefusedAsync(() => DecideAsync("REQ-1", RebuildDecision.Undecided, "Not sure."), "has no reason");
        await RefusedAsync(() => DecideAsync("REQ-1", RebuildDecision.Change), "The text is missing", "`prybar spec decide REQ-1 change \"<what you want instead>\"`", "--file");
        var result = await DecideAsync("REQ-1", RebuildDecision.Undecided);

        result.IsChanged.Should().BeTrue();
        result.Earlier.Should().ContainSingle().Which.Why.Should().Be("We need it.");
        (await StoredAsync()).Decisions.Should().BeEmpty();
    }

    [Fact]
    public async Task A_decision_is_about_the_corrected_text()
    {
        await CorrectAsync("REQ-1", "Only open orders.");
        (await DecideAsync("REQ-1", RebuildDecision.Keep)).OwnerText.Should().Be("Only open orders.");
    }

    [Fact]
    public async Task The_wrong_kind_of_entry_says_which_command_fits()
    {
        await RefusedAsync(() => CorrectAsync("QUE-1", "x"), "QUE-1 is a question.", "`prybar spec answer`");
        await RefusedAsync(() => DecideAsync("QUE-1", RebuildDecision.Keep), "QUE-1 is a question.", "Only requirements", "`prybar spec answer`");
        await RefusedAsync(() => DecideAsync("DES-1", RebuildDecision.Keep), "DES-1 is a design entry.", "Only requirements", "`prybar spec correct`");
        await RefusedAsync(() => DecideAsync("REQ-9", RebuildDecision.Keep), "REQ-9 does not exist.", "Requirements: REQ-1, REQ-2.");
    }

    // ── Questions ────────────────────────────────────────────────────────────

    [Fact]
    public void Questions_are_sorted_by_importance_and_number()
    {
        SpecEntry Question(int number, int importance) => Entry($"QUE-{number}", EntryKind.Question, Certainty.Unknown) with { Importance = importance };
        var spec = Valid with { Entries = [Question(10, 2), Question(9, 2), Question(3, 3), Question(11, 1)] };

        OwnerRun.QuestionsOf(spec, new OwnerAnswers()).Select(q => q.Question.Id).Should().Equal("QUE-11", "QUE-9", "QUE-10", "QUE-3");
    }

    // ── From another project ─────────────────────────────────────────────────

    private static SpecEntry Asked(string id, string text, params IReadOnlyList<string> basedOn) => Entry(id, EntryKind.Question, Certainty.Unknown, basedOn) with { Title = "Rule", Text = text };

    private static OwnerAnswer Said(string id, string text, params IReadOnlyList<string> facts) => new(id, text, DateTimeOffset.UnixEpoch, facts);

    [Fact]
    public async Task Answers_to_the_same_text_are_copied_with_the_facts_of_this_project()
    {
        await ChangeSpecAsync(s => s with { Entries = [Asked("QUE-1", "Who runs it?", "F-3"), Asked("QUE-2", "When does it run?"), Asked("QUE-3", "Which\n days? "), Asked("QUE-4", "which days?"), Asked("QUE-5", "Twice?"), Asked("QUE-6", "Old?")] });
        await AnswerAsync("QUE-2", "Mine.");
        await _other.Store.SaveAsync(_other.Spec with
        {
            Entries = [Asked("QUE-7", " Who  runs\tit?", "F-1"), Asked("QUE-8", "When does it run?"), Asked("QUE-9", "Which days?"), Asked("QUE-10", "Twice?"), Asked("QUE-11", "Twice?"), Asked("QUE-12", "Old?", "F-1"), Asked("QUE-13", "Only there?")],
        });
        await _other.Store.SaveAnswersAsync(new OwnerAnswers { Answers = [Said("QUE-7", " The shop. ", "F-1"), Said("QUE-8", "Theirs."), Said("QUE-9", "Monday."), Said("QUE-10", "Yes."), Said("QUE-11", "No."), Said("QUE-12", "Old answer.", "F-99"), Said("QUE-13", "There.")] });
        var before = Snapshot();

        var result = await OwnerRun.CopyAnswersAsync(_here.Project, _other.Project, Patience);

        result.Copied.Select(c => (c.Question.Id, c.Answer.Text)).Should().Equal(("QUE-1", " The shop. "), ("QUE-3", "Monday."));
        result.AlreadyAnswered.Should().Equal("QUE-2");
        result.Contradicting.Should().Equal("QUE-5");
        result.OpenThere.Should().Equal("QUE-12");
        result.NotAskedHere.Should().Equal("QUE-13");
        var stored = (await StoredAsync()).Answers;
        stored.Select(a => (a.Id, a.Text)).Should().Equal(("QUE-2", "Mine."), ("QUE-1", " The shop. "), ("QUE-3", "Monday."));
        stored[1].Should().BeEquivalentTo(new { Facts = (string[])["F-3"], At = DateTimeOffset.UnixEpoch });
        Snapshot().Should().Equal(before, "the other project is only read");

        (await OwnerRun.CopyAnswersAsync(_here.Project, _other.Project, Patience)).Copied.Should().BeEmpty();

        List<(string, string)> Snapshot() => [.. Directory.EnumerateFiles(_other.Project, "*", SearchOption.AllDirectories).Select(f => (f, Convert.ToHexString(File.ReadAllBytes(f))))];
    }

    [Fact]
    public async Task An_answer_that_is_open_again_here_is_not_replaced_by_a_copy()
    {
        await AnswerAsync("QUE-1", "Mine.");
        await ChangeSpecAsync(s => s with { Facts = [.. s.Facts.Skip(1)], Retired = [.. s.Retired, "F-1"] });
        await _other.Store.SaveAsync(_other.Spec);
        await _other.Store.SaveAnswersAsync(Answered("QUE-1"));

        (await OwnerRun.CopyAnswersAsync(_here.Project, _other.Project, Patience)).AlreadyAnswered.Should().Equal("QUE-1");
        (await StoredAsync()).Answers.Should().ContainSingle().Which.Text.Should().Be("Mine.");
    }

    [Fact]
    public async Task The_same_project_or_one_without_a_specification_is_no_source()
    {
        await RefusedAsync(() => OwnerRun.CopyAnswersAsync(_here.Project, _here.Project + Path.DirectorySeparatorChar, Patience), "to itself");
        await RefusedAsync(() => OwnerRun.CopyAnswersAsync(_here.Project, _other.Project, Patience), "The other project has no specification");
    }

    [Theory]
    [InlineData("Rule", "Is the rule in REQ-1 still wanted?")]
    [InlineData("Rule", "Is the rule in req-1 still wanted?")]
    [InlineData("About REQ-1", "Is it still wanted?")]
    [InlineData("Rule", "Ist die REQ-1-Regel noch gewünscht?")]
    [InlineData("REQ-1-Regel", "Noch gewünscht?")]
    [InlineData("Rule", "Is req-1_x wanted?")]
    [InlineData("Rule", "Is x_REQ-1 wanted?")]
    [InlineData("Rule", "Is REQ\u20131 wanted?")]
    [InlineData("Rule", "Is REQ\u20111 wanted?")]
    [InlineData("Rule", "Is REQ\u22121 wanted?")]
    [InlineData("Rule", "Is Req\u00a01 wanted?")]
    [InlineData("Rule", "Is REQ1 wanted?")]
    [InlineData("Rule", "Is it wanted (REQ-1)?")]
    [InlineData("Rule", "Is [F-12] right?")]
    [InlineData("Rule", "Is \"DES-1\" right?")]
    [InlineData("Rule", "Is 'tst-1' right?")]
    [InlineData("Rule", "Is spec/FEA-1/QUE-2 right?")]
    [InlineData("Rule", "規則REQ-1は必要ですか")]
    [InlineData("Rule", "Is ＲＥＱ－１ wanted?")]
    [InlineData("Rule", "Is new:orders wanted?")]
    [InlineData("Rule", "Are REQs 1 and 2 wanted?")]
    [InlineData("Rule", "Are reqs 1 and 2 wanted?")]
    [InlineData("REQs 1 and 2", "Are they wanted?")]
    [InlineData("Rule", "Is REQ #1 wanted?")]
    [InlineData("Rule", "Is REQ#1 wanted?")]
    [InlineData("Rule", "Is REQ:1 wanted?")]
    [InlineData("Rule", "Is req: 1 wanted?")]
    [InlineData("Rule", "Is REQ. 1 wanted?")]
    [InlineData("Rule", "Are REQs: #1 and #2 wanted?")]
    [InlineData("Rule", "Is F #12 right?")]
    [InlineData("Rule", "Is \"[REDACTED]\" still used?")]
    [InlineData("Server <REDACTED>", "Is it still used?")]
    [InlineData("Rule", "Is redacted_secret still used?")]
    [InlineData("Rule", "Is the limit still 0?")]
    [InlineData("Rule", "Is /shop/00000000-0000-0000-0000-000000000000/list still used?")]
    public async Task An_answer_is_not_copied_when_the_same_words_can_mean_something_else(string title, string text)
    {
        // The title of one of the two is enough.
        foreach (var (here, there) in new[] { (title, "Rule"), ("Rule", title) })
        {
            await ChangeSpecAsync(s => s with { Entries = [Asked("QUE-1", text) with { Title = here }] });
            await _other.Store.SaveAsync(_other.Spec with { Entries = [Asked("QUE-7", text) with { Title = there }] });
            await _other.Store.SaveAnswersAsync(new OwnerAnswers { Answers = [Said("QUE-7", "Yes.")] });

            var result = await OwnerRun.CopyAnswersAsync(_here.Project, _other.Project, Patience);

            result.Copied.Should().BeEmpty();
            result.NotComparable.Select(q => q.Id).Should().Equal("QUE-1");
            File.Exists(AnswersFile).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("Are 100 orders, 0.5 percent or 1.0.0.0 right?")]
    [InlineData("Is UTF-8 right?")]
    [InlineData("Is order #5 for shelfs 7 or UTF: 8 right?")]
    [InlineData("Which requests: 5 or 7?")]
    [InlineData("If 5 of 7 modes 1 to 3 fail, does it stop?")]
    public async Task Other_numbers_do_not_hinder_a_copy(string text)
    {
        await ChangeSpecAsync(s => s with { Entries = [Asked("QUE-1", text)] });
        await _other.Store.SaveAsync(_other.Spec with { Entries = [Asked("QUE-7", text)] });
        await _other.Store.SaveAnswersAsync(new OwnerAnswers { Answers = [Said("QUE-7", "Yes.")] });

        (await OwnerRun.CopyAnswersAsync(_here.Project, _other.Project, Patience)).Copied.Should().ContainSingle();
    }

    [Fact]
    public async Task Answers_without_a_question_are_named()
    {
        await _here.Store.SaveAnswersAsync(new OwnerAnswers { Answers = [Said("QUE-1", "Yes."), Said("QUE-8", "Lost."), Said("REQ-1", "Odd.")] });
        (await OwnerRun.QuestionsAsync(_here.Project)).WithoutQuestion.Select(a => a.Text).Should().Equal("Lost.", "Odd.");

        await _other.Store.SaveAsync(_other.Spec);
        (await OwnerRun.CopyAnswersAsync(_other.Project, _here.Project, Patience)).WithoutQuestion.Should().Equal("QUE-8", "REQ-1");
    }

    // ── Files that a crash left ──────────────────────────────────────────────

    private async Task<string> LeaveAsync(string content, TimeSpan after)
    {
        var name = $"answers.json.{Guid.NewGuid():N}.tmp";
        var file = Path.Combine(_here.Folder, name);
        await File.WriteAllTextAsync(file, content);
        File.SetLastWriteTimeUtc(file, (File.Exists(AnswersFile) ? File.GetLastWriteTimeUtc(AnswersFile) : DateTime.UtcNow) + after);
        return name;
    }

    [Theory]
    [InlineData(-60)]
    [InlineData(0)]
    [InlineData(60)]
    public async Task What_a_crash_left_without_other_words_is_deleted(int seconds)
    {
        await AnswerAsync("QUE-1", "Yes.");
        var empty = await LeaveAsync("", TimeSpan.FromSeconds(seconds));
        var whole = await LeaveAsync(await File.ReadAllTextAsync(AnswersFile), TimeSpan.FromSeconds(seconds));
        await File.WriteAllTextAsync(Path.Combine(_here.Folder, "answers.json.mine.tmp"), "x");

        (await OwnerRun.QuestionsAsync(_here.Project)).Unfinished.Should().BeEmpty();
        File.Exists(Path.Combine(_here.Folder, empty)).Should().BeTrue("questions only reads");
        (await AnswerAsync("QUE-1", "Yes.")).Unfinished.Should().BeEmpty();

        File.Exists(Path.Combine(_here.Folder, empty)).Should().BeFalse();
        File.Exists(Path.Combine(_here.Folder, whole)).Should().BeFalse();
        File.Exists(Path.Combine(_here.Folder, "answers.json.mine.tmp")).Should().BeTrue();
    }

    [Fact]
    public async Task What_can_hold_the_last_words_of_the_owner_is_kept_and_named()
    {
        // The first answer of all: there is no file to compare with.
        var first = await LeaveAsync("{", TimeSpan.Zero);
        (await AnswerAsync("QUE-1", "Yes.")).Unfinished.Should().Equal(first);
        File.Delete(Path.Combine(_here.Folder, first));

        var newer = await LeaveAsync("{", TimeSpan.FromSeconds(60));
        (await AnswerAsync("QUE-1", "Yes.")).Unfinished.Should().Equal(newer);
        (await DecideAsync("REQ-1", RebuildDecision.Keep)).Unfinished.Should().Equal(newer);
        // Half a file can hold the beginning of words, so it stays after every later save too.
        File.SetLastWriteTimeUtc(Path.Combine(_here.Folder, newer), DateTime.UtcNow.AddDays(-1));
        (await DecideAsync("REQ-1", RebuildDecision.Drop)).Unfinished.Should().Equal(newer);
        (await DecideAsync("REQ-1", RebuildDecision.Keep)).Unfinished.Should().Equal(newer);
        (await OwnerRun.QuestionsAsync(_here.Project)).Unfinished.Should().Equal(newer);
        using (await _here.Store.LockAsync(Patience))
            (await OwnerRun.QuestionsAsync(_here.Project)).Unfinished.Should().Equal(newer);
        File.Delete(Path.Combine(_here.Folder, newer));

        // Older by now, but with words that were never stored.
        var words = await LeaveAsync("""{ "corrections": [{ "id": "REQ-1", "text": "Only open orders.", "at": "2026-01-01T00:00:00Z", "facts": [] }] }""", TimeSpan.FromSeconds(-60));
        (await AnswerAsync("QUE-1", "Yes.")).Unfinished.Should().Equal(words);
        (await CorrectAsync("REQ-1", "Only open orders.")).Unfinished.Should().Equal(words);
        (await AnswerAsync("QUE-1", "Yes.")).Unfinished.Should().BeEmpty();
        File.Exists(Path.Combine(_here.Folder, words)).Should().BeFalse();
    }

    [Fact]
    public async Task What_a_newer_Prybar_left_is_kept()
    {
        await AnswerAsync("QUE-1", "Yes.");
        var left = await LeaveAsync("""{ "version": 2, "answers": [] }""", TimeSpan.Zero);

        (await AnswerAsync("QUE-1", "No.")).Unfinished.Should().Equal(left);
        File.Exists(Path.Combine(_here.Folder, left)).Should().BeTrue();
    }

    [Fact]
    public async Task With_damaged_answers_nothing_is_deleted_and_the_error_names_it()
    {
        await File.WriteAllTextAsync(AnswersFile, "{ broken");
        var left = await LeaveAsync("{", TimeSpan.FromSeconds(-60));

        await FluentActions.Awaiting(() => AnswerAsync("QUE-1", "Yes.")).Should().ThrowAsync<InvalidDataException>().WithMessage($"*{left}*");
        File.Exists(Path.Combine(_here.Folder, left)).Should().BeTrue();
    }

    [Fact]
    public async Task A_read_only_file_is_named_and_nothing_is_stored()
    {
        await AnswerAsync("QUE-1", "Yes.");
        File.SetAttributes(AnswersFile, FileAttributes.ReadOnly);
        try
        {
            (await FluentActions.Awaiting(() => AnswerAsync("QUE-1", "No.")).Should().ThrowAsync<IOException>()).Which.Message.Should().Contain("answers.json").And.Contain("read-only").And.Contain("Nothing was stored.");
            (await StoredAsync()).Answers.Should().ContainSingle().Which.Text.Should().Be("Yes.");
            Directory.EnumerateFiles(_here.Folder, "*.tmp").Should().BeEmpty();
        }
        finally
        {
            File.SetAttributes(AnswersFile, FileAttributes.Normal);
        }
    }

    // ── Text files ───────────────────────────────────────────────────────────

    public static TheoryData<Encoding> Encodings => [new UTF8Encoding(false), new UTF8Encoding(true), new UnicodeEncoding(false, true), new UnicodeEncoding(true, true)];

    [Theory]
    [MemberData(nameof(Encodings), DisableDiscoveryEnumeration = true)]
    public async Task A_text_file_is_read_without_a_change(Encoding encoding)
    {
        const string Text = "Größe\r\n注文 🛒\n\n";
        var file = Path.Combine(_here.Project, "answer.txt");
        await File.WriteAllTextAsync(file, Text, encoding);

        (await OwnerRun.ReadTextAsync(file)).Should().Be(Text);
    }

    [Fact]
    public async Task A_file_in_an_unknown_encoding_is_refused()
    {
        var file = Path.Combine(_here.Project, "answer.txt");
        await File.WriteAllBytesAsync(file, Encoding.Latin1.GetBytes("Größe"));

        await RefusedAsync(() => OwnerRun.ReadTextAsync(file), "Save it as UTF-8");
    }
}
