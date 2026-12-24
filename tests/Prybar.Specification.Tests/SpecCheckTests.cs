using FluentAssertions;
using Prybar.Core.Models;
using static Prybar.Specification.Tests.SpecFolder;

namespace Prybar.Specification.Tests;

/// <summary>Each test breaks one rule in a specification that is right otherwise.</summary>
public sealed class SpecCheckTests : IDisposable
{
    private readonly SpecFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private Task<IReadOnlyList<CheckProblem>> CheckAsync(AppSpec? spec = null, OwnerAnswers? answers = null) => SpecCheck.RunAsync(spec ?? _folder.Spec, answers ?? new OwnerAnswers(), _folder.Folder);

    private async Task AssertOneAsync(AppSpec? spec, string id, string message, bool isError = true, OwnerAnswers? answers = null)
    {
        var problem = (await CheckAsync(spec, answers)).Should().ContainSingle().Which;
        (problem.Id, problem.IsError).Should().Be((id, isError));
        problem.Message.Should().Contain(message);
    }

    private AppSpec With(string id, Func<SpecEntry, SpecEntry> change) => SpecFolder.With(_folder.Spec, id, change);

    private AppSpec WithFact(string id, Func<SpecFact, SpecFact> change) => _folder.Spec with { Facts = [.. _folder.Spec.Facts.Select(f => f.Id == id ? change(f) : f)] };

    private AppSpec Plus(params IReadOnlyList<SpecEntry> entries) => _folder.Spec with { Entries = [.. _folder.Spec.Entries, .. entries] };

    [Fact]
    public async Task A_question_about_the_users_needs_no_entry()
    {
        var question = Entry("QUE-1", EntryKind.Question, Certainty.Unknown) with { WhyItMatters = "It decides the screens." };

        (await CheckAsync(Plus(question with { Id = "QUE-2" }))).Should().ContainSingle(p => p.Id == "QUE-2");
        (await CheckAsync(Plus(question with { Id = "QUE-2", Topic = QuestionTopic.Users }))).Should().NotContain(p => p.Id == "QUE-2");
    }

    [Fact]
    public async Task All_unused_facts_are_named_when_asked()
    {
        var spec = _folder.Spec with { Facts = [.. _folder.Spec.Facts, .. Enumerable.Range(10, 15).Select(i => Fact($"F-{i}", FactKind.Message, "Report(\"Orders filled.\");", 9) with { Value = $"text {i}" })] };

        async Task<string> UnusedAsync(bool all) => (await SpecCheck.RunAsync(spec, new OwnerAnswers(), _folder.Folder, all)).Single(p => p.Id == "message").Message;

        (await UnusedAsync(false)).Should().Contain("F-19 and 5 more");
        (await UnusedAsync(true)).Should().Contain("F-19, F-20, F-21, F-22, F-23, F-24.");
    }

    [Fact]
    public async Task A_valid_specification_has_no_problems_and_nothing_is_written()
    {
        var before = Directory.EnumerateFileSystemEntries(_folder.Project, "*", SearchOption.AllDirectories).ToList();

        (await CheckAsync()).Should().BeEmpty();

        Directory.EnumerateFileSystemEntries(_folder.Project, "*", SearchOption.AllDirectories).Should().Equal(before);
    }

    [Fact]
    public async Task Without_entries_nothing_was_checked() =>
        (await CheckAsync(_folder.Spec with { Entries = [], Facts = [] })).Should().ContainSingle(p => p.IsError).Which.Id.Should().Be("entries");

    // ── References ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("F-99", "does not exist")]
    [InlineData("REQ-3", "is retired")]
    [InlineData("REQ-1", "names itself")]
    [InlineData("FEA-1", "is a feature, which is no evidence")]
    [InlineData("QUE-1", "has no answer of the owner yet")]
    public Task Evidence_has_to_exist_and_to_be_evidence(string id, string message) => AssertOneAsync(With("REQ-1", e => e with { BasedOn = [.. e.BasedOn, id] }), "REQ-1", $"basedOn: {id} {message}");

    [Theory]
    [InlineData("FEA-9", "does not exist")]
    [InlineData("REQ-3", "is retired")]
    [InlineData("REQ-1", "is a requirement. Name a feature")]
    [InlineData("F-1", "is a fact. Name a feature")]
    public Task A_requirement_belongs_to_a_feature_that_exists(string id, string message) => AssertOneAsync(With("REQ-2", e => e with { Feature = id }), "REQ-2", $"feature: {id} {message}");

    [Theory]
    [InlineData("REQ-9", "does not exist")]
    [InlineData("REQ-3", "is retired")]
    [InlineData("FEA-1", "is a feature. Name a requirement")]
    [InlineData("TST-1", "names itself")]
    public Task A_test_covers_requirements(string id, string message) => AssertOneAsync(With("TST-1", e => e with { Covers = ["REQ-1", id] }), "TST-1", $"covers: {id} {message}");

    [Theory]
    [InlineData("REQ-9", "does not exist")]
    [InlineData("F-1", "is a fact. Name a feature")]
    [InlineData("QUE-1", "names itself")]
    public Task A_question_affects_entries(string id, string message) => AssertOneAsync(With("QUE-1", e => e with { Affects = ["REQ-2", id] }), "QUE-1", $"affects: {id} {message}");

    [Theory]
    [InlineData("F-1 and F-99", "F-99 does not exist")]
    [InlineData("REQ-3.", "REQ-3 is retired")]
    [InlineData("new:orders", "new:orders does not exist")]
    public Task Ids_in_the_origin_of_an_expected_result_have_to_exist(string from, string message) => AssertOneAsync(With("TST-1", e => e with { ExpectedFrom = from }), "TST-1", $"expectedFrom: {message}");

    [Fact]
    public async Task An_answer_is_evidence_until_a_fact_behind_it_is_gone()
    {
        var spec = With("REQ-2", e => e with { Certainty = Certainty.Confirmed, BasedOn = ["QUE-1"] });

        (await CheckAsync(spec, Answered("QUE-1", "F-1"))).Should().BeEmpty();
        (await CheckAsync(spec, Answered("QUE-1", "F-1", "F-7"))).Should().SatisfyRespectively(
            p => p.Should().Match<CheckProblem>(e => e.Id == "REQ-2" && e.IsError && e.Message.Contains("QUE-1 is open again, because facts behind its answer are gone (F-7)", StringComparison.Ordinal)),
            p => p.Should().Match<CheckProblem>(e => e.Id == "QUE-1" && !e.IsError));
    }

    [Fact]
    public async Task A_question_that_is_open_again_is_named_even_when_nothing_rests_on_it()
    {
        await AssertOneAsync(null, "QUE-1", "facts behind its answer are gone (F-7)", isError: false, Answered("QUE-1", "F-7"));
        await AssertOneAsync(With("QUE-1", e => e with { BasedOn = ["F-1"] }), "QUE-1", "it rests on other facts now", isError: false, Answered("QUE-1", "F-2"));
        (await CheckAsync(With("QUE-1", e => e with { BasedOn = ["F-1"] }), Answered("QUE-1", "F-1"))).Should().BeEmpty();
    }

    [Fact]
    public async Task Questions_that_rest_on_each_other_are_one_problem()
    {
        var spec = SpecFolder.With(Plus(Entry("QUE-2", EntryKind.Question, Certainty.Unknown, "QUE-3"), Entry("QUE-3", EntryKind.Question, Certainty.Unknown, "QUE-1")), "QUE-1", e => e with { BasedOn = ["QUE-2"] });
        var answers = new OwnerAnswers { Answers = [.. Answered("QUE-1").Answers, .. Answered("QUE-2").Answers, .. Answered("QUE-3").Answers] };

        await AssertOneAsync(spec, "QUE-1", "QUE-1 → QUE-2 → QUE-3 → QUE-1 rest on each other", answers: answers);
    }

    [Fact]
    public async Task Damaged_ids_are_named()
    {
        await AssertOneAsync(_folder.Spec with { Retired = ["DES-1"] }, "DES-1", "also under \"retired\"");
        await AssertOneAsync(Plus(_folder.Spec.Entries[3]), "DES-1", "used twice");
        await AssertOneAsync(_folder.Spec with { Facts = [.. _folder.Spec.Facts, _folder.Spec.Facts[0]] }, "F-1", "used twice");
        await AssertOneAsync(With("DES-1", e => e with { Kind = EntryKind.Feature, Design = null }), "DES-1", "starts with FEA-");
    }

    // ── Evidence ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("F-1", 10, "its quote is not at line 10")]
    [InlineData("F-1", 0, "its quote is not at line 0")]
    [InlineData("F-2", 8, "not at line 8 of source/ShopFill/Program.cs, but at line 7")]
    public Task A_quote_has_to_be_at_its_line(string id, int line, string message) => AssertOneAsync(WithFact(id, f => f with { Line = line }), id, message);

    [Theory]
    [InlineData("", "proves nothing")]
    [InlineData("count", "proves nothing")]
    [InlineData("if (count > Maximum)", "not in source/ShopFill/Program.cs")]
    [InlineData("if (count > Ma", "not in source/ShopFill/Program.cs")]
    public Task A_quote_of_an_agent_has_to_prove_something(string quote, string message) => AssertOneAsync(WithFact("F-2", f => f with { Quote = quote }), "F-2", message);

    [Fact]
    public async Task A_fact_of_Prybar_without_a_quote_is_reported() => await AssertOneAsync(WithFact("F-1", f => f with { Quote = "" }), "F-1", "its quote is not at line 9");

    [Fact]
    public async Task A_fact_belongs_to_the_program_and_file_of_its_copy()
    {
        await AssertOneAsync(WithFact("F-1", f => f with { Sha256 = "another" }), "F-1", "another program file");
        await AssertOneAsync(WithFact("F-1", f => f with { File = "../../project.json" }), "F-1", "is not in the evidence");
        await AssertOneAsync(WithFact("F-2", f => f with { Evidence = EvidenceKind.Observation }), "F-2", "kind or evidence was changed");
        await AssertOneAsync(WithFact("F-2", f => f with { ByAgent = false }), "F-2", "kind or evidence was changed");
    }

    [Fact]
    public async Task A_copy_that_was_changed_or_is_missing_is_named_once_with_its_facts()
    {
        await File.AppendAllTextAsync(_folder.PathOf(ProgramCopy), "// if (count > Max)");
        await AssertOneAsync(null, "evidence/" + ProgramCopy, "was changed after it was made. Run `prybar spec facts` again. These facts quote it: F-1, F-2.");

        File.Delete(_folder.PathOf(ProgramCopy));
        await AssertOneAsync(null, "evidence/" + ProgramCopy, "the copy is missing");
    }

    [Fact]
    public async Task Copies_that_do_not_belong_to_the_specification_are_reported()
    {
        await AssertOneAsync(_folder.Spec with { EvidenceSha256 = null }, "evidence/index.json", "not those from which the facts");
        await File.AppendAllTextAsync(_folder.PathOf("index.json"), "\n");
        await AssertOneAsync(null, "evidence/index.json", "not those from which the facts");
        await File.WriteAllTextAsync(_folder.PathOf("index.json"), "{ broken");
        await AssertOneAsync(null, "evidence/index.json", "could not be read as JSON");
        Directory.Delete(_folder.PathOf(""), recursive: true);
        await AssertOneAsync(null, "evidence/index.json", "are missing");
    }

    [Fact]
    public async Task Copies_of_another_build_than_the_analyzed_one_are_reported()
    {
        _folder.WriteKnowledge(new string('e', 64));
        await AssertOneAsync(null, "evidence/" + ProgramCopy, "another file than the ShopFill that was analyzed last");

        await File.WriteAllTextAsync(Path.Combine(_folder.Project, "knowledge", "native-binaries.json"), "{ broken");
        await AssertOneAsync(null, "evidence/index.json", "nothing tells whether");
        Directory.Delete(Path.Combine(_folder.Project, "knowledge"), recursive: true);
        await AssertOneAsync(null, "evidence/index.json", "no results of an analysis");
    }

    // ── Certainty ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("FEA-1")]
    [InlineData("REQ-1")]
    [InlineData("DES-1")]
    public async Task An_entry_without_evidence_is_an_error(string id)
    {
        var errors = (await CheckAsync(With(id, e => e with { BasedOn = [], Certainty = Certainty.Inferred, Reason = "It seems so." }))).Where(p => p.IsError && p.Id != "TST-1"); // The test rests on REQ-1.

        errors.Should().ContainSingle().Which.Should().Match<CheckProblem>(p => p.Id == id && p.Message.StartsWith("it has no evidence", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("F-1", true)] // A message that Prybar found stands literally in the program.
    [InlineData("F-3", true)]
    [InlineData("F-2", false)]
    public async Task Observed_needs_an_observation(string fact, bool isRight)
    {
        var spec = With("REQ-1", e => e with { Certainty = Certainty.Observed, BasedOn = [fact] });

        var errors = (await CheckAsync(spec)).Where(p => p.IsError).ToList();

        if (isRight)
            errors.Should().BeEmpty();
        else
            errors.Should().ContainSingle().Which.Should().Match<CheckProblem>(p => p.Id == "REQ-1" && p.Message.Contains("is \"observed\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_test_is_observed_only_when_all_that_it_covers_is()
    {
        var spec = With("TST-1", e => e with { Certainty = Certainty.Observed });
        await AssertOneAsync(spec, "TST-1", "is \"observed\"");

        spec = SpecFolder.With(spec, "REQ-1", e => e with { Certainty = Certainty.Observed });
        (await CheckAsync(spec)).Should().BeEmpty();
        spec = SpecFolder.With(spec, "TST-1", e => e with { Covers = ["REQ-1", "REQ-2"] });
        await AssertOneAsync(spec, "TST-1", "is \"observed\"");
    }

    [Fact]
    public async Task Each_certainty_needs_what_it_claims()
    {
        await AssertOneAsync(With("REQ-2", e => e with { Certainty = Certainty.FromCode, BasedOn = ["QUE-1"] }), "REQ-2", "basedOn names no fact", answers: Answered("QUE-1"));
        await AssertOneAsync(With("FEA-1", e => e with { Reason = " " }), "FEA-1", "without a reason");
        await AssertOneAsync(With("REQ-1", e => e with { Certainty = Certainty.Confirmed }), "REQ-1", "the owner neither corrected it");
        await AssertOneAsync(With("REQ-1", e => e with { Certainty = Certainty.Confirmed }), "REQ-1", "the owner neither corrected it", answers: Decided("REQ-1"));
        await AssertOneAsync(With("REQ-1", e => e with { Certainty = Certainty.Unknown }), "REQ-1", "no question names it in affects");
        (await CheckAsync(With("REQ-1", e => e with { Certainty = Certainty.Confirmed }), Corrected("REQ-1"))).Should().BeEmpty();
        (await CheckAsync(With("REQ-2", e => e with { Certainty = Certainty.Confirmed }), Corrected("REQ-2"))).Should().BeEmpty();
    }

    // ── Parts ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Each_kind_has_its_parts()
    {
        await AssertOneAsync(With("REQ-1", e => e with { Feature = null }), "REQ-1", "belongs to no feature");
        await AssertOneAsync(With("REQ-2", e => e with { NoTestReason = " " }), "REQ-2", "no test covers it");
        await AssertOneAsync(With("TST-1", e => e with { Given = null }), "TST-1", "has no given.");
        await AssertOneAsync(With("TST-1", e => e with { When = "" }), "TST-1", "has no when.");
        await AssertOneAsync(With("TST-1", e => e with { Then = " " }), "TST-1", "has no then.");
        await AssertOneAsync(With("TST-1", e => e with { ExpectedFrom = null }), "TST-1", "has no expectedFrom.");
        await AssertOneAsync(SpecFolder.With(With("TST-1", e => e with { Covers = [], BasedOn = ["F-2"] }), "REQ-1", e => e with { NoTestReason = "Too slow." }), "TST-1", "covers no requirement");
        await AssertOneAsync(Plus(Entry("QUE-2", EntryKind.Question, Certainty.Unknown)), "QUE-2", "names neither");
        await AssertOneAsync(With("DES-1", e => e with { Title = " " }), "DES-1", "no title");
        await AssertOneAsync(With("QUE-1", e => e with { Importance = 0 }), "QUE-1", "Use 1 (most important), 2 or 3");
    }

    [Fact]
    public async Task Only_a_test_covers_a_requirement() =>
        await AssertOneAsync(SpecFolder.With(With("TST-1", e => e with { Covers = ["REQ-2"], BasedOn = ["F-2"] }), "QUE-1", e => e with { Covers = ["REQ-1"] }), "REQ-1", "no test covers it");

    [Theory]
    [InlineData("title", "REQ-1")]
    [InlineData("text", "REQ-1")]
    [InlineData("reason", "FEA-1")]
    [InlineData("noTestReason", "REQ-2")]
    [InlineData("given", "TST-1")]
    [InlineData("when", "TST-1")]
    [InlineData("then", "TST-1")]
    [InlineData("whyItMatters", "QUE-1")]
    public Task A_dot_is_no_text(string property, string id) => AssertOneAsync(With(id, e => DraftMergerTests.SetText(e, property, ".")), id, $"{property}: ");

    [Theory]
    [InlineData(".", "names no fact")]
    [InlineData("REQ-1", "is a requirement, which is no evidence")]
    [InlineData("QUE-1", "has no answer")]
    public Task An_expected_result_comes_from_evidence(string from, string message) => AssertOneAsync(With("TST-1", e => e with { ExpectedFrom = from }), "TST-1", message);

    // ── Warnings ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task One_quote_for_several_facts_is_a_warning()
    {
        var fact = _folder.Spec.Facts[1];
        var spec = With("REQ-1", e => e with { BasedOn = [.. e.BasedOn, "F-8", "F-9"] });

        await AssertOneAsync(spec with { Facts = [.. spec.Facts, fact with { Id = "F-8", Value = "Another rule." }, fact with { Id = "F-9", Value = "A third rule.", Quote = " if (count > Max) " }] }, "F-2", "F-2, F-8, F-9 rest on one quote", isError: false);
    }

    [Fact]
    public async Task A_quote_that_stands_on_many_lines_is_a_warning()
    {
        string Text(int lines) => $"class More {{ void Run() {{\n{string.Concat(Enumerable.Repeat("if (count > Max) Stop();\n", lines))}}} }}";

        (await CheckAsync(_folder.Replace("source/ShopFill/More.cs", Text(3)))).Should().BeEmpty();
        await AssertOneAsync(_folder.Replace("source/ShopFill/More.cs", Text(4)), "F-2", "stands on 5 or more lines", isError: false);
    }

    [Fact]
    public async Task One_test_or_one_fact_for_very_many_entries_is_a_warning()
    {
        AppSpec Many(int count) => SpecFolder.With(_folder.Spec with
        {
            Entries = [.. _folder.Spec.Entries, .. Enumerable.Range(10, count).Select(i => Entry($"REQ-{i}", EntryKind.Requirement, Certainty.FromCode, "F-2") with { Feature = "FEA-1" })],
        }, "TST-1", e => e with { Covers = ["REQ-1", .. Enumerable.Range(10, count).Select(i => $"REQ-{i}")] });

        (await CheckAsync(Many(4))).Should().BeEmpty();
        var warnings = await CheckAsync(Many(6));
        warnings.Should().OnlyContain(w => !w.IsError);
        warnings.Select(w => (w.Id, w.Message.Split('.')[0])).Should().Equal(("TST-1", "it covers 7 requirements"), ("F-2", "it is the only evidence of 6 entries: REQ-10, REQ-11, REQ-12, REQ-13, REQ-14, REQ-15"));
    }

    [Fact]
    public async Task What_has_to_be_looked_at_is_a_warning_after_the_errors()
    {
        await AssertOneAsync(With("REQ-1", e => e with { LooksLikeDefect = true }), "REQ-1", "looks like a defect", isError: false);
        await AssertOneAsync(null, "REQ-9", "words of the owner", isError: false, answers: Decided("REQ-9"));
        var unused = _folder.Spec with { Facts = [.. _folder.Spec.Facts, _folder.Spec.Facts[0] with { Id = "F-8" }, _folder.Spec.Facts[0] with { Id = "F-9" }] };
        await AssertOneAsync(unused, "message", "2 facts of this kind: F-8, F-9.", isError: false);

        var both = await CheckAsync(SpecFolder.With(unused, "QUE-1", e => e with { Importance = 9 }));
        both.Select(p => p.IsError).Should().Equal(true, false);
    }

    [Fact]
    public async Task Versions_and_references_that_no_entry_uses_are_no_sign_of_something_missing()
    {
        foreach (var kind in (FactKind[])[FactKind.Metadata, FactKind.Reference])
            (await CheckAsync(_folder.Spec with { Facts = [.. _folder.Spec.Facts, _folder.Spec.Facts[0] with { Id = "F-8", Kind = kind }] })).Should().ContainSingle().Which.Message.Should().Contain("F-8").And.NotContain("missing");
        await AssertOneAsync(_folder.Spec with { Facts = [.. _folder.Spec.Facts, _folder.Spec.Facts[0] with { Id = "F-8" }] }, "message", "Look whether something is missing.", isError: false);
    }

    [Fact]
    public Task Without_entries_only_that_is_said() => AssertOneAsync(_folder.Spec with { Entries = [] }, "entries", "there are no entries yet");
}
