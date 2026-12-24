using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Prybar.Export;

namespace Prybar.Specification.Tests;

/// <summary>What happens to a finished specification when the program is another one.</summary>
public sealed class NewBuildTests : IAsyncLifetime, IDisposable
{
    private readonly ShopFillProject _shop = new();

    public async Task InitializeAsync()
    {
        (await _shop.CreateAsync()).Should().BeEmpty();
        File.Delete(Path.Combine(_shop.Store.Folder, "answers.json"));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose() => _shop.Dispose();

    private static string OneOrder(string source) => source.Replace("_journal.InsertOnSubmit(line);", "_journal.Insert(line + 1);", StringComparison.Ordinal);

    private async Task<AppSpec> SpecAsync() => (await _shop.Store.LoadAsync())!;

    private async Task<SpecEntry> EntryAsync(string id) => (await SpecAsync()).Entries.Single(e => e.Id == id);

    private Task<OwnerResult<OwnerDecision>> DecideAsync(string id, RebuildDecision decision = RebuildDecision.Keep, string? why = null) => OwnerRun.DecideAsync(_shop.Folder, id, decision, why, TimeSpan.Zero);

    private Task<OwnerResult<OwnerAnswer>> CorrectAsync(string id, string text) => OwnerRun.CorrectAsync(_shop.Folder, id, text, TimeSpan.Zero);

    /// <summary>Sends these entries again as they are, or changed.</summary>
    private async Task<DraftResult> SendAsync(Func<SpecEntry, SpecEntry> change, params string[] ids)
    {
        var file = Path.Combine(_shop.Folder, "update.json");
        var entries = (await SpecAsync()).Entries.Where(e => ids.Contains(e.Id)).Select(change);
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new { entries }, Prybar.Native.NativeBinaryAnalyzer.JsonOptions));
        return await DraftRun.ApplyAsync(_shop.Folder, file, new TrafficRedactor([]), TimeSpan.Zero, isUpdate: true);
    }

    private async Task<IReadOnlyList<CheckProblem>> CheckAsync() => await SpecCheck.RunAsync(await SpecAsync(), await _shop.Store.LoadAnswersAsync(), _shop.Store.Folder);

    private Task<string> PrdAsync() => DocumentAsync("prd.md");

    private async Task<string> DocumentAsync(string name)
    {
        var (spec, answers) = (await SpecAsync(), await _shop.Store.LoadAnswersAsync());
        var input = new Prybar.Specification.Documents.DocumentInput("ShopFill", spec, EffectiveSpec.Build(spec, answers), new Prybar.Native.NativeKnowledge()) { EarlierQuestions = EffectiveSpec.EarlierQuestions(spec, answers) };
        return Prybar.Specification.Documents.SpecDocuments.Generate(input, new TrafficRedactor([])).Single(d => d.Name == name).Content;
    }

    private Task<OwnerResult<OwnerAnswer>> AnswerAsync(string id, string text) => OwnerRun.AnswerAsync(_shop.Folder, id, text, TimeSpan.Zero);

    private async Task<DraftResult> RemoveAsync(params object[] entries)
    {
        var file = Path.Combine(_shop.Folder, "remove.json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new { entries, remove = (string[])["QUE-2"] }, Prybar.Native.NativeBinaryAnalyzer.JsonOptions));
        return await DraftRun.ApplyAsync(_shop.Folder, file, new TrafficRedactor([]), TimeSpan.Zero, isUpdate: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_answered_question_on_changed_code_can_be_replaced_and_the_answer_stays(bool isSentBefore)
    {
        await AnswerAsync("QUE-2", "I do not know.");
        var question = await EntryAsync("QUE-2");
        (await RemoveAsync()).Problems.Should().ContainSingle().Which.Should().Contain("QUE-2").And.Contain("so it stays");
        (await PrdAsync()).Should().Contain("Answered with \"not known\": QUE-2 (Second order of a customer). A new version still needs this answer");

        await _shop.BuildAgainAsync(OneOrder);
        (await PrdAsync()).Should().NotContain("A new version still needs").And.Contain("Answered with \"not known\", but the code behind it changed: QUE-2 (Second order of a customer) (not yet compared with the changed code). It can be that nobody needs this answer any more.");
        if (isSentBefore)
            (await SendAsync(e => e, "QUE-2")).Problems.Should().BeEmpty();
        // Under the same id, the answer would belong to words that the owner never read.
        (await SendAsync(e => e with { Text = "Is the number needed?" }, "QUE-2")).Problems.Should().ContainSingle().Which.Should().Contain("\"remove\"").And.Contain("a new question");
        var requirement = (await EntryAsync("REQ-1")) with { Text = "A line becomes an order, and its number is written down." };
        var sent = await RemoveAsync(requirement, new { id = "new:number", kind = "question", title = "The number", text = "Is the number needed?", whyItMatters = "A new version has to write it.", certainty = "unknown", basedOn = question.BasedOn, affects = (string[])["REQ-1"], importance = 2 });

        sent.Problems.Should().BeEmpty();
        (await SpecAsync()).EarlierQuestions.Should().ContainSingle().Which.Should().BeEquivalentTo(question);
        (await _shop.Store.LoadAnswersAsync()).Answers.Should().ContainSingle().Which.Text.Should().Be("I do not know.");
        var questions = await DocumentAsync("questions.md");
        questions[questions.IndexOf("## Earlier questions", StringComparison.Ordinal)..].Should().Contain("### QUE-2: Second order of a customer").And.Contain(question.Text[..30]).And.Contain("**Your answer** of ").And.Contain("> “I do not know.”");
        questions[..questions.IndexOf("## Earlier questions", StringComparison.Ordinal)].Should().NotContain("QUE-2").And.Contain("Is the number needed?");
        (await PrdAsync()).Should().NotContain("QUE-2").And.NotContain("A new version still needs");
        (await CheckAsync()).Should().NotContain(p => p.Id == "QUE-2");
        var all = await OwnerRun.QuestionsAsync(_shop.Folder);
        all.WithoutQuestion.Should().ContainSingle();
        all.EarlierQuestions.Should().ContainSingle();
        // Another build and another draft lose nothing.
        await _shop.BuildAgainAsync(s => s);
        (await SendAsync(e => e, "REQ-1")).Problems.Should().BeEmpty();
        (await SpecAsync()).EarlierQuestions.Should().ContainSingle();
    }

    [Fact]
    public async Task An_answered_question_without_evidence_can_be_replaced_when_what_it_is_about_changed()
    {
        await AnswerAsync("QUE-2", "Yes.");
        await SendAsync(e => e with { BasedOn = [], Affects = ["REQ-1"] }, "QUE-2");
        await _shop.BuildAgainAsync(OneOrder);
        (await SpecAsync()).Review.Should().NotContain(r => r.Id == "QUE-2");
        (await SendAsync(e => e with { Text = "A line becomes an order." }, "REQ-1")).Problems.Should().BeEmpty();

        (await RemoveAsync()).Problems.Should().BeEmpty();
        (await SpecAsync()).EarlierQuestions.Should().ContainSingle();
    }

    [Fact]
    public async Task What_rests_on_a_replaced_question_has_to_change_too()
    {
        await AnswerAsync("QUE-2", "Yes, always.");
        (await SendAsync(e => e with { Certainty = Certainty.Inferred, Reason = "The owner said so.", BasedOn = ["QUE-2"] }, "REQ-1")).Problems.Should().BeEmpty();
        await _shop.BuildAgainAsync(OneOrder);

        (await RemoveAsync()).Problems.Should().ContainSingle().Which.Should().Contain("REQ-1").And.Contain("QUE-2 is retired");
    }

    [Fact]
    public async Task Changed_members_and_the_entries_on_them_are_named()
    {
        var result = await _shop.BuildAgainAsync(s => OneOrder(s).Replace("private static void Finish(", "private static void Ready() { }\n\n\tprivate static void Finish(", StringComparison.Ordinal)
            .Replace("private void CheckFile(string file)", "private void CheckFile(object file)", StringComparison.Ordinal).Replace("CheckFile(text)", "CheckFile((object)text)", StringComparison.Ordinal));

        result.Code.Changed.Should().Equal("Program.Load", "Program.Main");
        result.Code.Added.Should().Equal("Program.CheckFile(object)", "Program.Ready");
        result.Code.Removed.Should().Equal("Program.CheckFile(string)");
        result.Code.IsNotCompared.Should().BeFalse();
        // REQ-3 rests on Load, and FEA-3 on Main.
        result.Review.Should().Contain(r => r.Id == "REQ-3" && r.Members.Count == 1 && r.Members[0] == "Program.Load").And.Contain(r => r.Id == "FEA-3" && r.Members.Contains("Program.Main"));
        result.Review.Should().NotContain(r => r.Id == "REQ-13", "Cleanup is the same");
        (await SpecAsync()).Review.Should().BeEquivalentTo(result.Review);
        (await CheckAsync()).Should().Contain(p => p.Id == "REQ-3" && !p.IsError && p.Message.StartsWith("it may no longer be true. The code behind it changed: Program.Load.", StringComparison.Ordinal));
    }

    /// <summary>A run that ended without any cleaning up, after it moved the earlier copies away.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_changed_is_still_named_after_an_interrupted_run(bool hasNewCopies)
    {
        var evidence = Path.Combine(_shop.Store.Folder, "evidence");
        Directory.Move(evidence, evidence + ".old");
        if (hasNewCopies)
        {
            Directory.CreateDirectory(evidence);
            await File.WriteAllTextAsync(Path.Combine(evidence, "index.json"), "{}");
        }

        var result = await _shop.BuildAgainAsync(OneOrder);

        result.Code.Changed.Should().Equal("Program.Load");
        result.Code.IsNotCompared.Should().BeFalse();
        (await _shop.BuildAgainAsync(s => s)).Code.Any.Should().BeFalse();
    }

    [Fact]
    public async Task What_the_last_new_build_changed_is_shown_again_until_the_next_one()
    {
        (await SpecAsync()).LastBuild.Should().BeNull();
        var first = await _shop.BuildAgainAsync(s => OneOrder(s).Replace("private static void Finish(", "private static void Ready() { }\n\n\tprivate static void Finish(", StringComparison.Ordinal));
        first.IsNewBuild.Should().BeTrue();

        var again = await FactsRun.WriteAsync(_shop.Folder, new TrafficRedactor([]), TimeSpan.Zero);

        again.IsNewBuild.Should().BeFalse();
        again.LastBuild.Should().BeEquivalentTo(first.LastBuild);
        again.LastBuild!.Changed.Should().Equal("Program.Load");
        again.LastBuild.Added.Should().Equal("Program.Ready");
        // A comment is another program file with the same code.
        (await _shop.BuildAgainAsync(s => "// Later.\n" + s)).LastBuild.Should().BeNull();
        (await SpecAsync()).LastBuild.Should().BeNull();
    }

    [Fact]
    public async Task Entries_on_code_that_calls_something_changed_are_named_as_perhaps()
    {
        var result = await _shop.BuildAgainAsync(OneOrder);

        // Main calls Load and did not change itself. FEA-3 rests on Main, and REQ-13 on Cleanup.
        result.LastBuild!.Perhaps.Should().Contain(p => p.Id == "FEA-3" && p.Members.Count == 1 && p.Members[0] == "Program.Load").And.NotContain(p => p.Id == "REQ-13");
        result.LastBuild.Perhaps.Select(p => p.Id).Should().NotIntersectWith(result.Review.Select(r => r.Id), "those are named already");
        (await CheckAsync()).Should().NotContain(p => p.Id == "FEA-3" && p.Message.Contains("no longer be true", StringComparison.Ordinal), "nothing behind it changed");

        await SendAsync(e => e, "FEA-3");
        (await SpecAsync()).LastBuild!.Perhaps.Should().NotBeEmpty().And.NotContain(p => p.Id == "FEA-3", "somebody looked at it");
    }

    [Theory]
    [InlineData("class A { static void Main() { B.Go(); } } class B { public static void Go() { X(1); } static void X(int i) { } }", true)]
    [InlineData("class A { static void Main() { new B().Go(); } } class B { public void Go() { X(1); } static void X(int i) { } }", true)]
    [InlineData("class A { static void Main() { I b = new B(); b.Go(); } } interface I { void Go(); } class B : I { public void Go() { X(1); } static void X(int i) { } }", true)]
    [InlineData("class A { static void Main() { C.Go(); } } class C { public static void Go() { } } class B { public static void Go() { X(1); } static void X(int i) { } }", false)]
    [InlineData("class A { static void Main() { C.Do(); } } class C { public static void Do() { B.Go(); } } class B { public static void Go() { X(1); } static void X(int i) { } }", false)]
    public void Only_direct_callers_of_a_changed_method_count(string code, bool isNamed)
    {
        ArgumentNullException.ThrowIfNull(code);
        static EvidenceFile File(string hash) => new("source/A/A.cs", "A", hash, hash, hash, []);
        var fact = new SpecFact { Id = "F-1", Kind = FactKind.Code, Subject = "A.Main", Value = "v", Quote = code, File = "source/A/A.cs", Line = 1, Sha256 = "old", Evidence = Prybar.Core.Models.EvidenceKind.Derivation, ByAgent = true };
        // One line for each type, so that a fact is about one of them.
        var lines = code.Replace("} } ", "} }\n", StringComparison.Ordinal);
        var spec = new AppSpec { Program = "A.exe", Facts = [fact with { Quote = lines.Split('\n')[0] }], Entries = [new SpecEntry { Id = "REQ-1", Kind = EntryKind.Requirement, Title = "t", Text = "t", Certainty = Certainty.FromCode, BasedOn = ["F-1"] }] };

        var changes = CodeChanges.Between(spec, [File("old")], new Dictionary<string, string> { ["source/A/A.cs"] = lines }, [File("new")], [Prybar.Specification.Facts.CSharpFile.Parse(File("new"), lines.Replace("X(1)", "X(2)", StringComparison.Ordinal))]);

        changes.Changed.Should().Equal("B.Go");
        changes.Entries.Should().BeEmpty();
        changes.Perhaps.Select(p => p.Id).Should().Equal(isNamed ? ["REQ-1"] : []);
    }

    [Fact]
    public async Task Comments_and_white_space_are_no_change()
    {
        var result = await _shop.BuildAgainAsync(s => "// A new build.\n" + s.Replace("\t\tint max = 100;", "\t\t// The limit.\n\n\t\tint   max = 100;", StringComparison.Ordinal));

        result.Code.Any.Should().BeFalse();
        result.Review.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_way_of_writing_the_same_program_is_no_change()
    {
        await DecideAsync("REQ-3");
        var result = await _shop.BuildAgainAsync(s => s.Replace("All orders were filled.", "Ready.", StringComparison.Ordinal), isSameFile: true);

        result.Code.Any.Should().BeFalse();
        result.Changes.Gone.Should().NotBeEmpty();
        result.Changes.Spec.GoneWithoutChange.Keys.Should().BeEquivalentTo(result.Changes.Gone.Select(f => f.Id));
    }

    [Fact]
    public async Task What_was_not_looked_at_stays_named_until_it_is_sent_again()
    {
        await _shop.BuildAgainAsync(OneOrder);
        (await _shop.BuildAgainAsync(s => s)).Review.Should().Contain(r => r.Id == "REQ-1", "the second build changed nothing, but nobody looked at the first");

        (await SendAsync(e => e, "REQ-1")).Problems.Should().BeEmpty();

        (await SpecAsync()).Review.Should().NotBeEmpty().And.NotContain(r => r.Id == "REQ-1");
        (await CheckAsync()).Should().NotContain(p => p.Id == "REQ-1" && p.Message.Contains("no longer be true", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_the_earlier_copies_it_is_said_that_the_change_is_not_known()
    {
        await File.AppendAllTextAsync(Path.Combine(_shop.Store.Folder, "evidence", "source", "ShopFill", "Program.cs"), " ");

        var result = await _shop.BuildAgainAsync(OneOrder);

        result.Code.IsNotCompared.Should().BeTrue();
        result.Code.Added.Should().BeEmpty("what is only missing in the copy is not new");
        result.Review.Should().Contain(r => r.Id == "REQ-1" && r.Members.Count == 0);
        (await PrdAsync()).Should().Contain("the earlier code is not there any more to compare it");
    }

    [Fact]
    public async Task A_decision_holds_the_text_until_the_code_behind_it_changes()
    {
        await DecideAsync("REQ-1", why: "We need it.");
        var before = await EntryAsync("REQ-1");
        SpecEntry Changed(SpecEntry e) => e with { Text = "A line becomes an order, and its number is written down." };

        (await SendAsync(Changed, "REQ-1")).Problems.Should().ContainSingle().Which.Should().Contain("decided REQ-1").And.Contain("prybar spec decide REQ-1 undecided");

        await _shop.BuildAgainAsync(OneOrder);
        (await PrdAsync()).Should().Contain("Is this still right?").And.Contain("The code behind it changed since your decision: `Program.Load`.");
        var sent = await SendAsync(Changed, "REQ-1");

        sent.Problems.Should().BeEmpty();
        sent.Doubts.Should().ContainSingle().Which.Should().Match<OwnerDoubt>(d => d.Said == "decision" && d.EarlierText == before.Text);
        (await _shop.Store.LoadAnswersAsync()).Decisions.Should().ContainSingle().Which.Why.Should().Be("We need it.");
        (await CheckAsync()).Should().Contain(p => p.Id == "REQ-1" && !p.IsError && p.Message.Contains("You decided this about an earlier text: ", StringComparison.Ordinal));
        (await OwnerRun.QuestionsAsync(_shop.Folder)).Doubts.Should().ContainSingle();
        var prd = await PrdAsync();
        prd.Should().Contain("You decided this about an earlier text: ").And.Contain("its number is written down");

        // The same decision again counts for the new text.
        var again = await DecideAsync("REQ-1");
        (again.IsChanged, again.Now.Why).Should().Be((true, "We need it."));
        (await OwnerRun.QuestionsAsync(_shop.Folder)).Doubts.Should().BeEmpty();
        (await PrdAsync()).Should().NotContain("earlier text");
        (await DecideAsync("REQ-1")).IsChanged.Should().BeFalse();
        (await SendAsync(e => e with { Text = "Another text again." }, "REQ-1")).Problems.Should().ContainSingle("nothing changed since the owner decided again");
    }

    /// <summary>A decision says what the owner wants. Whether the text is true is for the agent to see.</summary>
    [Fact]
    public async Task A_decision_before_the_agent_worked_does_not_make_the_old_text_true()
    {
        await DecideAsync("REQ-1", why: "We need it.");
        var before = await EntryAsync("REQ-1");
        await _shop.BuildAgainAsync(OneOrder);

        var decided = await DecideAsync("REQ-1");

        (decided.IsChanged, decided.IsNotCompared).Should().Be((true, true));
        (await CheckAsync()).Should().Contain(p => p.Id == "REQ-1" && p.Message.StartsWith("it may no longer be true.", StringComparison.Ordinal));
        (await PrdAsync()).Should().Contain("**This may no longer be true.** The code behind it changed: `Program.Load`. This statement was not yet compared with the changed code.");
        var questions = await OwnerRun.QuestionsAsync(_shop.Folder);
        questions.Doubts.Should().BeEmpty("the owner decided after the change");
        questions.NotCompared.Should().Contain("REQ-1").And.NotContain("REQ-3", "the owner said nothing about it");
        (await DecideAsync("REQ-1")).Should().Match<OwnerResult<OwnerDecision>>(r => !r.IsChanged && r.IsNotCompared);

        (await SendAsync(e => e with { Text = "A line becomes an order, and its number is written down." }, "REQ-1")).Problems.Should().BeEmpty();

        (await SpecAsync()).Review.Should().NotContain(r => r.Id == "REQ-1" && !r.IsSentAgain);
        (await OwnerRun.QuestionsAsync(_shop.Folder)).NotCompared.Should().NotContain("REQ-1");
        (await OwnerRun.QuestionsAsync(_shop.Folder)).Doubts.Should().ContainSingle().Which.Doubt.EarlierText.Should().Be(before.Text);
        (await PrdAsync()).Should().Contain("You decided this about an earlier text: ").And.Contain("its number is written down").And.Contain("We need it.");
        (await DecideAsync("REQ-1")).IsNotCompared.Should().BeFalse();
        (await OwnerRun.QuestionsAsync(_shop.Folder)).Doubts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_text_that_is_still_true_ends_the_review_and_the_later_decision_holds()
    {
        await _shop.BuildAgainAsync(OneOrder);
        (await DecideAsync("REQ-1")).IsNotCompared.Should().BeTrue();

        (await SendAsync(e => e, "REQ-1")).Doubts.Should().BeEmpty();

        (await SpecAsync()).Review.Should().NotContain(r => r.Id == "REQ-1");
        (await SendAsync(e => e with { Text = "Another text." }, "REQ-1")).Problems.Should().ContainSingle("the text was compared, and the owner decided about it");
    }

    [Fact]
    public async Task A_decision_between_two_builds_leaves_the_text_to_be_compared()
    {
        await _shop.BuildAgainAsync(OneOrder);
        await DecideAsync("REQ-1");

        (await _shop.BuildAgainAsync(s => s)).Review.Should().Contain(r => r.Id == "REQ-1");
        (await OwnerRun.QuestionsAsync(_shop.Folder)).Doubts.Should().BeEmpty("the second build changed nothing");

        await _shop.BuildAgainAsync(s => OneOrder(s).Replace("private void CheckFile(string file)", "private void CheckFile(object file)", StringComparison.Ordinal).Replace("CheckFile(text)", "CheckFile((object)text)", StringComparison.Ordinal)
            .Replace("_journal.Insert(line + 1);", "_journal.Insert(line + 2);", StringComparison.Ordinal));
        (await OwnerRun.QuestionsAsync(_shop.Folder)).Should().Match<OwnerQuestions>(q => q.Doubts.Count == 1 && q.NotCompared.Contains("REQ-1"));
        (await SendAsync(e => e with { Text = "Another text." }, "REQ-1")).Problems.Should().BeEmpty();
    }

    [Fact]
    public async Task What_changed_before_a_decision_is_not_said_to_have_changed_since_then()
    {
        var spec = await SpecAsync();
        var (first, second) = (DateTimeOffset.UnixEpoch.AddDays(1), DateTimeOffset.UnixEpoch.AddDays(3));
        CodeChanges Of(string member) => new([member], [], []) { Entries = [("REQ-1", [member])] };
        var once = spec with { Review = EntryReviews.After(spec, spec, Of("Program.Load"), first) };
        var answers = new OwnerAnswers { Decisions = [new OwnerDecision("REQ-1", RebuildDecision.Keep, null, first.AddDays(1))] };

        var twice = once with { Review = EntryReviews.After(once, once, Of("Program.Main"), second) };

        EntryReviews.Open(twice).Should().ContainSingle().Which.Members.Should().Equal("Program.Load", "Program.Main");
        EntryReviews.Doubts(twice, answers).Should().ContainSingle().Which.Describe(twice, m => m, t => t).Should().Be("The code behind it changed since your decision: Program.Main.");
    }

    [Fact]
    public async Task While_the_text_is_not_compared_the_agent_goes_first()
    {
        await DecideAsync("REQ-1");
        await _shop.BuildAgainAsync(OneOrder);

        (await PrdAsync()).Should().Contain("Let the agent compare the statement with the changed code first.");
        (await CheckAsync()).Should().Contain(p => p.Id == "REQ-1" && p.Message.Contains("the owner's decision has to be asked again", StringComparison.Ordinal) && p.Message.Contains("Compare the text with the code first", StringComparison.Ordinal));
        (await SendAsync(e => e, "REQ-1")).Problems.Should().BeEmpty();
        (await PrdAsync()).Should().NotContain("Let the agent compare").And.Contain("Is this still right?");
    }

    [Fact]
    public async Task A_decision_without_its_text_does_not_let_the_text_change()
    {
        await DecideAsync("REQ-1");
        var answers = await _shop.Store.LoadAnswersAsync();
        await _shop.Store.SaveAnswersAsync(answers with { Decisions = [answers.Decisions[0] with { Text = null, Title = null }] });
        await _shop.BuildAgainAsync(OneOrder);

        // The owner could not be told what they decided about.
        (await SendAsync(e => e with { Text = "Another text." }, "REQ-1")).Problems.Should().ContainSingle();
    }

    [Fact]
    public async Task A_corrected_entry_keeps_the_words_of_the_owner_and_the_same_words_confirm_them()
    {
        await CorrectAsync("REQ-1", "Only the first line counts.");
        await _shop.BuildAgainAsync(OneOrder);

        (await SendAsync(e => e with { Text = "Another text." }, "REQ-1")).Problems.Should().ContainSingle().Which.Should().Contain("corrected REQ-1").And.Contain("prybar spec correct REQ-1");
        (await SendAsync(e => e, "REQ-1")).Problems.Should().BeEmpty();
        // The agent looked at it, and the owner did not.
        (await PrdAsync()).Should().NotContain("Your words, and what was drafted before them");
        (await PrdAsync()).Should().Contain("The code behind it changed since your correction: `Program.Load`.").And.Contain("Only the first line counts.");

        (await CorrectAsync("REQ-1", "Only the first line counts.")).IsChanged.Should().BeTrue();

        (await PrdAsync()).Should().NotContain("since your correction");
        (await SpecAsync()).Review.Should().Contain(r => r.Id == "REQ-1", "only a run of the agent or a new build cleans the list");
        EntryReviews.Doubts(await SpecAsync(), await _shop.Store.LoadAnswersAsync()).Should().BeEmpty();
        (await CorrectAsync("REQ-1", "Only the first line counts.")).IsChanged.Should().BeFalse();
    }

    /// <summary>The owner knows what is right, and not whether the rest of the entry still fits the changed code.</summary>
    [Theory]
    [InlineData("REQ-1", "prd.md")]
    [InlineData("TST-1", "test-plan.md")]
    public async Task A_correction_leaves_the_entry_to_be_compared(string id, string document)
    {
        const string Notice = "in your correction of ";
        await _shop.BuildAgainAsync(OneOrder);
        (await SpecAsync()).Review.Should().Contain(r => r.Id == id);

        (await CorrectAsync(id, "Only the first line counts.")).IsNotCompared.Should().BeTrue();

        (await CheckAsync()).Should().Contain(p => p.Id == id && p.Message.StartsWith("it may no longer be true.", StringComparison.Ordinal));
        (await OwnerRun.QuestionsAsync(_shop.Folder)).NotCompared.Should().Contain(id);
        var text = await DocumentAsync(document);
        text.Should().Contain("> “Only the first line counts.”").And.Contain("Your words, and what was drafted before them, were not yet compared with the changed code.");
        text.Should().Contain(id == "REQ-1" ? $"*confirmed by you*, {Notice}" : "*confirmed by you*:");
        (await _shop.BuildAgainAsync(s => s)).Review.Should().Contain(r => r.Id == id, "another build compares nothing");

        (await SendAsync(e => e with { Text = "Another text." }, id)).Problems.Should().ContainSingle();
        (await SendAsync(e => e, id)).Problems.Should().BeEmpty();

        (await SpecAsync()).Review.Should().NotContain(r => r.Id == id);
        (await DocumentAsync(document)).Should().Contain("> “Only the first line counts.”").And.NotContain("Your words, and what was drafted");
        (await CorrectAsync(id, "Only the first line counts.")).Should().Match<OwnerResult<OwnerAnswer>>(r => !r.IsChanged && !r.IsNotCompared);
    }

#pragma warning disable CA5394 // The seed is fixed, so that a failure can be repeated.
    /// <summary>Only a draft that sends an entry again ends its review, in whatever order the rest happens.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task What_is_not_compared_is_marked_wherever_it_is_shown(int seed)
    {
        const string Mark = "not yet compared with the changed code";
        var random = new Random(seed);
        var open = new HashSet<string>(StringComparer.Ordinal);
        var corrections = new Dictionary<string, string>(StringComparer.Ordinal);
        var steps = new List<string>();
        // prd.md shows a question about the users in a place of its own.
        (await SendAsync(e => e with { Topic = QuestionTopic.Users }, "QUE-2")).Problems.Should().BeEmpty();
        // Each kind of step at least once, and every order can come up.
        foreach (var step in Enumerable.Range(0, 14).Select(i => i == 0 ? 0 : i < 6 ? i - 1 : random.Next(5)).OrderBy(_ => random.Next()).ToList())
        {
            var entries = (await SpecAsync()).Entries;
            string Any(params EntryKind[] kinds) => entries.Where(e => kinds.Contains(e.Kind)).ToList() is var of && of.FindAll(e => open.Contains(e.Id)) is { Count: > 0 } marked && random.Next(3) > 0 ? marked[random.Next(marked.Count)].Id : of[random.Next(of.Count)].Id;
            switch (step)
            {
                case 0:
                    // Only new lines, so that every fact stays and any entry can be sent again as it is.
                    var member = new[] { " Main(string[] args)", " Load(string line, int max)", " Cleanup()", " Report(ShopDataContext db, string mode)" }[random.Next(4)];
                    var result = await _shop.BuildAgainAsync(s => s.Replace(member + "\n\t{\n", $"{member}\n\t{{\n\t\tint step{steps.Count} = 1;\n", StringComparison.Ordinal));
                    result.Code.Entries.Should().NotBeEmpty();
                    open.UnionWith(result.Code.Entries.Select(e => e.Id));
                    steps.Add("facts");
                    break;
                case 1:
                    var decided = Any(EntryKind.Requirement);
                    await DecideAsync(decided, (RebuildDecision)random.Next(1, 4), "Because of " + steps.Count);
                    steps.Add("decide " + decided);
                    break;
                case 2:
                    var corrected = Any(new[] { EntryKind.Feature, EntryKind.Requirement, EntryKind.Design, EntryKind.Test, EntryKind.Test }[random.Next(5)]);
                    await CorrectAsync(corrected, corrections[corrected] = $"What is right in step {steps.Count}.");
                    steps.Add("correct " + corrected);
                    break;
                case 3:
                    var answered = Any(EntryKind.Question);
                    await AnswerAsync(answered, random.Next(2) == 0 ? "I do not know." : $"Yes, {steps.Count}.");
                    steps.Add("answer " + answered);
                    break;
                default:
                    string[] sent = [.. Enumerable.Range(0, 4).Select(_ => Any(Enum.GetValues<EntryKind>())).Distinct()];
                    (await SendAsync(e => e, sent)).Problems.Should().BeEmpty();
                    open.ExceptWith(sent);
                    steps.Add("draft " + string.Join(' ', sent));
                    break;
            }

            var order = string.Join(", ", steps);
            var (spec, answers) = (await SpecAsync(), await _shop.Store.LoadAnswersAsync());
            (await CheckAsync()).Where(p => p.Message.StartsWith("it may no longer be true.", StringComparison.Ordinal)).Select(p => p.Id).Should().BeEquivalentTo(open, order);
            var input = new Prybar.Specification.Documents.DocumentInput("ShopFill", spec, EffectiveSpec.Build(spec, answers), new Prybar.Native.NativeKnowledge());
            var documents = Prybar.Specification.Documents.SpecDocuments.Generate(input, new TrafficRedactor([]));
            documents.Should().HaveCount(4);
            var shown = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (name, content) in documents.Select(d => (d.Name, d.Content)))
            {
                if (open.Count == 0)
                    content.Should().NotContain(Mark, $"{name} after {order}");
                foreach (var entry in spec.Entries)
                {
                    foreach (var (part, isMarked) in ShownIn(content, entry.Id))
                    {
                        isMarked.Should().Be(open.Contains(entry.Id), $"{entry.Id} in {name} after {order}: {part}");
                        shown.Add(entry.Id);
                    }
                }
            }
            open.Except(shown).Should().BeEmpty(order);
            foreach (var (id, words) in corrections)
                documents.Should().Contain(d => d.Content.Contains($"> “{words}”", StringComparison.Ordinal), $"the words of the owner about {id} stay after {order}");
        }
    }

#pragma warning restore CA5394

    /// <summary>
    /// Every place that shows more of an entry than its id, and whether it has the notice of its own. The names of other
    /// entries in the same place can have theirs.
    /// </summary>
    private static IEnumerable<(string Part, bool IsMarked)> ShownIn(string document, string id)
    {
        const string Mark = @"\(not yet compared with the changed code\)";
        const string Notice = "w(?:as|ere) not yet compared with the changed code";
        const string Title = @"(?:[^()\n]|\([^()\n]*\))*?";
        return new (string Place, string Own)[]
        {
            // Its text, up to the next entry or section.
            ($@"\n(?:#{{3,4}} {id}: |\*\*{id}(?:: |\*\*: ))[\s\S]*?(?=\n(?:\*\*[A-Z]{{3}}-[0-9]+(?:: |\*\*: )|#{{2,4}} )|\z)", $@"\A\n#[^\n]*{Mark}\n|{Notice}"),
            // Its name in a sentence.
            ($@"(?<![A-Z-]){id} \({Title}\)(?: {Mark})?", Mark),
            // An open question, a defect, and the question about a defect in a list.
            ($@"\n- \*\*{id}\*\*[^\n]*", $@"\A\n- \*\*{id}\*\* {Mark}"),
            ($@"(?<=\n- [^\n]*)\*\*{id}: {Title}\*\*(?: {Mark})?", Mark),
            ($@"(?<=\n- [^\n]*\. ){id}: [^\n]*", Notice),
            // A state that several tests share.
            ($@"(?<=\n- \*\*State [0-9]+\*\*, for [^:\n]*){id}(?: {Mark})?(?=[,:])", Mark),
        }.SelectMany(p => Regex.Matches(document, p.Place, RegexOptions.CultureInvariant).Select(m => (m.Value, Regex.IsMatch(m.Value, p.Own, RegexOptions.CultureInvariant))));
    }

    [Fact]
    public async Task A_question_on_changed_code_is_marked_in_the_requirements_too()
    {
        await SendAsync(e => e with { Topic = QuestionTopic.Users }, "QUE-2");
        await _shop.BuildAgainAsync(OneOrder);

        var prd = await PrdAsync();
        var part = prd[prd.IndexOf("## Who uses it", StringComparison.Ordinal)..prd.IndexOf("## Features", StringComparison.Ordinal)];

        part.Should().Contain("**QUE-2**").And.Contain("**This may no longer be true.** The code behind it changed: `Program.Load`. This question was not yet compared with the changed code.");
    }

    [Fact]
    public async Task A_decision_on_a_fact_that_is_gone_is_asked_again()
    {
        var entry = await EntryAsync("REQ-9");
        await DecideAsync("REQ-9");
        (await _shop.Store.LoadAnswersAsync()).Decisions.Single().Facts.Should().Equal(entry.BasedOn);

        var result = await _shop.BuildAgainAsync(s => s.Replace("Usage: ShopFill <connection>", "Usage: ShopFill <database>", StringComparison.Ordinal));

        result.Doubts.Should().ContainSingle().Which.GoneFacts.Should().Equal("F-24");
        (await PrdAsync()).Should().Contain("The program changed since your decision: something that it was based on is no longer in it (F-24).");
    }

    [Fact]
    public async Task New_facts_are_listed_with_their_ids()
    {
        var result = await _shop.BuildAgainAsync(s => s.Replace("ShowUsage();\n\t\t\tEnv", "ShowUsage();\n\t\t\tConsole.WriteLine(\"Two texts are needed.\");\n\t\t\tEnv", StringComparison.Ordinal));

        result.HasEarlier.Should().BeTrue();
        result.Changes.Added.Should().Contain(f => f.Id.StartsWith("F-", StringComparison.Ordinal) && f.Value == "Two texts are needed.");
    }
}
