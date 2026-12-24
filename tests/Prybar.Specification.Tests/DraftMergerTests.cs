using System.Text;
using FluentAssertions;
using Prybar.Core.Models;
using static Prybar.Specification.Tests.SpecFolder;

namespace Prybar.Specification.Tests;

public sealed class DraftMergerTests
{
    private static readonly SpecEntry[] Same = [.. Valid.Entries];

    private static SpecFact New(string id, string value = "At most 100 orders.") => Fact(id, FactKind.Code, "if (count > Max)", 7) with { Value = value };

    private static (AppSpec? Spec, IReadOnlyList<string> Problems) Merge(IReadOnlyList<SpecEntry> entries, OwnerAnswers? answers = null, params IReadOnlyList<SpecFact> facts) =>
        DraftMerger.Merge(Valid, new SpecDraft(facts, entries), answers ?? new OwnerAnswers(), [ProgramCopy, SettingsCopy]);

    private static void AssertRefused((AppSpec? Spec, IReadOnlyList<string> Problems) result, params string[] problems)
    {
        result.Spec.Should().BeNull();
        result.Problems.Should().HaveCount(problems.Length);
        foreach (var (problem, expected) in result.Problems.Zip(problems))
            problem.Should().Match(expected);
    }

    private static SpecEntry[] Change(string id, Func<SpecEntry, SpecEntry> change) => [.. SpecFolder.With(Valid, id, change).Entries];

    [Fact]
    public void New_items_get_ids_and_every_reference_follows()
    {
        var (spec, problems) = Merge(
        [
            .. Same,
            Entry("new:orders", EntryKind.Feature, Certainty.Inferred, "new:limit") with { Reason = "new:limit says so, and new:other is a word." },
            Entry("new:max", EntryKind.Requirement, Certainty.FromCode, "new:limit") with { Feature = "new:orders" },
            Entry("new:t", EntryKind.Test, Certainty.FromCode) with { Covers = ["new:max"], ExpectedFrom = "new:limit, line 7" },
            Entry("new:q", EntryKind.Question, Certainty.Unknown) with { Affects = ["new:max", "new:orders"] },
        ], null, New("new:limit"));

        problems.Should().BeEmpty();
        spec!.Entries.Take(6).Should().BeEquivalentTo(Same, o => o.WithStrictOrdering());
        var added = spec.Entries.Skip(6).ToList();
        added.Select(e => e.Id).Should().Equal("FEA-2", "REQ-4", "TST-2", "QUE-2");
        added[0].Should().Match<SpecEntry>(e => e.BasedOn[0] == "F-4" && e.Reason == "F-4 says so, and new:other is a word.");
        added[1].Feature.Should().Be("FEA-2");
        added[2].Should().Match<SpecEntry>(e => e.Covers[0] == "REQ-4" && e.ExpectedFrom == "F-4, line 7");
        added[3].Affects.Should().Equal("REQ-4", "FEA-2");
        spec.LastIds.Should().BeEquivalentTo(new Dictionary<string, int> { ["F"] = 4, ["FEA"] = 2, ["REQ"] = 4, ["DES"] = 1, ["TST"] = 2, ["QUE"] = 2 });
        (spec.Program, spec.Notes, spec.Retired).Should().BeEquivalentTo((Valid.Program, Valid.Notes, Valid.Retired));
    }

    [Fact]
    public void An_agent_cannot_choose_the_kind_or_evidence_of_its_fact()
    {
        var (spec, _) = Merge(Same, null, New("new:a") with { Kind = FactKind.Message, ByAgent = false, Evidence = EvidenceKind.Observation });

        spec!.Facts.Single(f => f.Id == "F-4").Should().Match<SpecFact>(f => f.Kind == FactKind.Code && f.ByAgent && f.Evidence == EvidenceKind.Derivation);
    }

    [Fact]
    public void An_entry_that_is_left_out_is_retired_and_its_id_is_not_used_again()
    {
        var (spec, _) = Merge([.. Same.Where(e => e.Id != "DES-1"), Entry("new:d", EntryKind.Design, Certainty.Observed, "F-3")]);

        spec!.Retired.Should().Equal("REQ-3", "DES-1");
        spec.Entries[^1].Id.Should().Be("DES-2");
    }

    [Fact]
    public void An_answered_question_stays_when_the_draft_drops_it()
    {
        var draft = Same.Where(e => e.Id is not ("QUE-1" or "DES-1")).ToList();

        Merge(draft, Answered("QUE-1")).Spec!.Entries.Should().ContainEquivalentOf(Same[^1]);
        Merge(draft, Corrected("DES-1")).Spec!.Entries.Select(e => e.Id).Should().Contain("DES-1").And.NotContain("QUE-1");
        Merge(draft, Decided("DES-1")).Spec!.Entries.Select(e => e.Id).Should().Contain("DES-1");
        Merge(draft).Spec!.Retired.Should().Equal("REQ-3", "DES-1", "QUE-1");
    }

    [Fact]
    public void What_stays_for_the_owner_can_be_named_and_keeps_its_facts()
    {
        Merge([.. Same.Where(e => e.Id != "QUE-1"), Entry("new:r", EntryKind.Requirement, Certainty.Inferred, "QUE-1")], Answered("QUE-1")).Problems.Should().BeEmpty();

        // Only REQ-1 and the test name the fact F-2.
        Merge([Same[0], Entry("new:t", EntryKind.Test, Certainty.Unknown) with { Covers = ["REQ-1"] }], Decided("REQ-1")).Spec!.Facts.Should().Contain(f => f.Id == "F-2");
    }

    [Fact]
    public void Two_items_with_the_same_new_id_are_refused()
    {
        AssertRefused(Merge([.. Same, Entry("new:a", EntryKind.Feature, Certainty.Inferred, "F-1"), Entry("new:a", EntryKind.Design, Certainty.Inferred, "F-1")]), "entries[7].id (new:a): entries[6] has this id too*");
        AssertRefused(Merge([.. Same, Entry("new:a", EntryKind.Feature, Certainty.Inferred, "F-1")], null, New("new:a")), "entries[6].id (new:a): facts[0] has this id too*");
        AssertRefused(Merge([.. Same, Same[0]]), "entries[6].id (FEA-1): entries[0] has this id too*");
    }

    [Fact]
    public void One_id_for_a_fact_and_an_entry_is_one_problem_with_its_cause()
    {
        SpecEntry[] entries =
        [
            .. Same, Entry("new:a", EntryKind.Requirement, Certainty.FromCode, "new:a") with { Feature = "FEA-1" },
            Entry("new:t", EntryKind.Test, Certainty.FromCode, "new:a") with { Covers = ["new:a"], ExpectedFrom = "new:a" }, Entry("new:q", EntryKind.Question, Certainty.Unknown) with { Affects = ["new:a"] },
        ];

        AssertRefused(Merge(entries, null, New("new:a")), "entries[6].id (new:a): facts[0] has this id too. Facts and entries share one set of ids. Give every item an id of its own.");
        AssertRefused(Merge(Same, null, New("new:a"), New("new:a")), "facts[1].id (new:a): facts[0] has this id too*");
    }

    [Theory]
    [InlineData("REQ-3", "*REQ-3 is retired and is not used again*")]
    [InlineData("REQ-77", "*REQ-77 was never given out*")]
    [InlineData("orders", "*orders was never given out*new:orders*")]
    [InlineData("F-1", "*F-1 is not an entry*")]
    [InlineData("new:", "*a new id is \"new:\" and then letters*")]
    [InlineData("new:a b", "*a new id is \"new:\" and then letters*")]
    [InlineData("new:a\n", "*a new id is \"new:\" and then letters*")]
    public void Only_ids_that_were_given_out_or_are_new_can_be_used(string id, string problem) => AssertRefused(Merge([.. Same, Entry(id, EntryKind.Requirement, Certainty.Inferred, "F-2")]), problem);

    [Fact]
    public void Facts_of_Prybar_cannot_be_changed()
    {
        AssertRefused(Merge(Same, null, Valid.Facts[0]), "facts[0].id (F-1): Prybar found this fact*");
        AssertRefused(Merge(Same, null, New("F-3")), "facts[0].id (F-3): Prybar found this fact*");
        AssertRefused(Merge(Same, null, New("F-77")), "*F-77 was never given out*");
    }

    [Fact]
    public void A_fact_of_an_agent_keeps_its_id_and_its_statement()
    {
        var fact = Valid.Facts[1];
        AssertRefused(Merge(Same, null, fact with { Value = "At most 200 orders." }), "facts[0].id (F-2): the subject or value is not that of F-2*");

        Merge(Same, null, fact with { Limitations = ["One place."] }).Spec!.Facts.Single(f => f.Id == "F-2").Limitations.Should().Equal("One place.");
        // The same draft again.
        var (spec, _) = Merge(Change("DES-1", e => e with { BasedOn = ["F-3", "new:again"] }), null, fact with { Id = "new:again" });
        spec!.Facts.Should().HaveCount(3);
        spec.Entries[3].BasedOn.Should().Equal("F-3", "F-2");
        AssertRefused(Merge(Same, null, New("new:a"), New("new:b")), "facts[1].value (new:b): facts[0] says the same*");
    }

    [Fact]
    public void A_fact_of_an_agent_goes_when_nothing_names_it()
    {
        var draft = SpecFolder.With(Valid with { Entries = Change("REQ-1", e => e with { BasedOn = ["F-1"] }) }, "TST-1", e => e with { ExpectedFrom = "the message F-1" }).Entries;

        Merge(draft).Spec!.Should().Match<AppSpec>(s => s.Facts.Count == 2 && s.Retired.Contains("F-2"));
        Merge(draft, null, Valid.Facts[1]).Spec!.Facts.Should().HaveCount(3);
    }

    [Theory]
    [InlineData("source/ShopFill/program.cs")]
    [InlineData("../spec.json")]
    [InlineData("C:/shop/Program.cs")]
    [InlineData("index.json")]
    public void A_file_has_to_be_in_the_evidence(string file) => AssertRefused(Merge(Same, null, New("new:a") with { File = file }), "facts[0].file (new:a): this is not a file of spec/evidence*");

    [Fact]
    public void All_references_are_checked_with_the_names_of_the_draft()
    {
        var result = Merge(
        [
            .. Same.Where(e => e.Id != "DES-1"),
            Entry("new:r", EntryKind.Requirement, Certainty.FromCode, "new:none", "DES-1", "new:r") with { Feature = "REQ-1" },
            Entry("new:t", EntryKind.Test, Certainty.FromCode) with { Covers = ["FEA-1"], ExpectedFrom = "new:gone" },
            Entry("new:q", EntryKind.Question, Certainty.Unknown, "QUE-1") with { Affects = ["F-1"] },
        ]);

        AssertRefused(result, "entries[5].basedOn (new:r): new:none does not exist*", "entries[5].basedOn (new:r): DES-1 is retired*", "entries[5].basedOn (new:r): new:r names itself*",
            "entries[5].feature (new:r): REQ-1 is a requirement*", "entries[6].covers (new:t): FEA-1 is a feature*", "entries[6].expectedFrom (new:t): new:gone does not exist*",
            "entries[7].basedOn (new:q): QUE-1 has no answer*", "entries[7].affects (new:q): F-1 is a fact*");
    }

    [Fact]
    public void An_agent_cannot_speak_for_the_owner_or_claim_an_observation()
    {
        AssertRefused(Merge(Change("REQ-1", e => e with { Certainty = Certainty.Confirmed })), "entries[1].certainty (REQ-1): only the owner confirms*");
        // Not even what the owner did say.
        AssertRefused(Merge(Change("REQ-1", e => e with { Certainty = Certainty.Confirmed }), Corrected("REQ-1")), "entries[1].certainty (REQ-1): only the owner confirms*");
        AssertRefused(Merge(Change("REQ-1", e => e with { Certainty = Certainty.Observed, BasedOn = ["F-2"] })), "entries[1].certainty (REQ-1): It is \"observed\"*");
        AssertRefused(Merge(Change("QUE-1", e => e with { Importance = 4 })), "entries[5].importance (QUE-1): 4 is not allowed*");
        AssertRefused(Merge(Change("QUE-1", e => e with { Kind = EntryKind.Feature })), "entries[5].kind (QUE-1): QUE-1 is a question and stays one*");
    }

    [Fact]
    public void What_the_owner_read_cannot_change_after_they_answered()
    {
        AssertRefused(Merge(Change("QUE-1", e => e with { ProposedAnswer = "No", Text = "Another question" }), Answered("QUE-1")), "entries[5].text (QUE-1): *so its text, proposedAnswer cannot change*add a new question*");
        AssertRefused(Merge(Change("REQ-1", e => e with { Title = "Another" }), Decided("REQ-1")), "entries[1].title (REQ-1): *cannot change*make it \"unknown\"*");
        AssertRefused(Merge(Change("REQ-1", e => e with { LooksLikeDefect = true }), Corrected("REQ-1")), "entries[1].looksLikeDefect (REQ-1): *cannot change*");
        Merge(Change("REQ-1", e => e with { Title = "Another" })).Problems.Should().BeEmpty();
    }

    [Fact]
    public void Other_changes_after_the_owner_spoke_are_told()
    {
        var entries = DraftItem<SpecEntry>.Of("entries", Change("REQ-1", e => e with { BasedOn = ["F-2"], Certainty = Certainty.Inferred, Reason = "It follows from it." }));

        DraftChanges Run(OwnerAnswers answers) => DraftMerger.Merge(Valid, [], entries, answers, [], new Dictionary<string, string>());

        var (id, properties) = Run(Decided("REQ-1")).ChangedAfterOwner.Should().ContainSingle().Which;
        id.Should().Be("REQ-1");
        properties.Should().Equal("certainty", "basedOn", "reason");
        Run(Decided("REQ-2")).ChangedAfterOwner.Should().BeEmpty();
    }

    [Fact]
    public void An_entry_cannot_lose_its_id_by_accident()
    {
        AssertRefused(Merge([.. Same.Skip(1).Select(e => e.Feature is null ? e : e with { Feature = "new:f" }), Same[0] with { Id = "new:f" }]), "entries[5].id (new:f): this is FEA-1*Use that id*");
        AssertRefused(Merge([]), "entries: the list is empty, which would retire all 6 entries*");
    }

    [Fact]
    public void A_damaged_specification_is_not_used() =>
        FluentActions.Invoking(() => DraftMerger.Merge(Valid with { Retired = ["REQ-1"] }, new SpecDraft([], Same), new OwnerAnswers(), [])).Should().Throw<InvalidDataException>().WithMessage("*REQ-1 is in use and also under*");

    // ── What the owner relied on ─────────────────────────────────────────────

    [Theory]
    [InlineData("F-2", "answer")]
    [InlineData("new:same", "answer")]
    [InlineData("F-2", "decision")]
    [InlineData("new:same", "correction of the test")] // It names the fact in expectedFrom.
    public void The_quote_behind_words_of_the_owner_cannot_be_replaced(string id, string words)
    {
        var answers = words switch { "answer" => Answered("QUE-1", "F-2"), "decision" => Decided("REQ-1"), _ => Corrected("TST-1") };
        var fact = Valid.Facts[1] with { Id = id };

        AssertRefused(Merge(Same, answers, fact with { Quote = "Report(\"Orders filled.\");", Line = 9 }), $"facts[0].quote ({id}): *F-2*owner*another subject or value*");
        AssertRefused(Merge(Same, answers, fact with { Line = 9 }), $"facts[0].line ({id}): *F-2*owner*");
        Merge(Same, answers, fact).Problems.Should().BeEmpty();
        Merge(Same, null, fact with { Line = 9 }).Problems.Should().BeEmpty();
    }

    private static DraftChanges Changes(IReadOnlyList<SpecEntry> entries, OwnerAnswers answers, AppSpec? current = null, params IReadOnlyList<SpecFact> facts) =>
        DraftMerger.Merge(current ?? Valid, DraftItem<SpecFact>.Of("facts", facts), DraftItem<SpecEntry>.Of("entries", entries), answers, [ProgramCopy, SettingsCopy], new Dictionary<string, string>());

    /// <summary>Entries of which none names F-2 any more, except the question when it is given facts.</summary>
    private static IReadOnlyList<SpecEntry> WithoutF2(params IReadOnlyList<string> behindQuestion) => [.. Same.Select(e => e.Id switch
    {
        "REQ-1" => e with { BasedOn = ["F-1"] },
        "TST-1" => e with { ExpectedFrom = "the message F-1" },
        "QUE-1" => e with { BasedOn = behindQuestion },
        _ => e,
    })];

    private static readonly AppSpec AskedAboutF2 = SpecFolder.With(Valid, "QUE-1", e => e with { BasedOn = ["F-2"] });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_fact_behind_an_answer_stays_when_a_draft_leaves_it_out(bool isCorrection)
    {
        var said = Answered("QUE-1", "F-2");
        var answers = isCorrection ? new OwnerAnswers { Corrections = said.Answers } : said;

        // Also when the question itself does not name it any more.
        var changes = Changes(WithoutF2(), answers, AskedAboutF2);

        changes.Problems.Should().BeEmpty();
        changes.Spec!.Facts.Should().Contain(f => f.Id == "F-2");
        changes.KeptFacts.Select(k => $"{k.Id}: {string.Join(' ', k.For)}").Should().Equal("F-2: QUE-1");
        (changes.Retired.Count, changes.OpenAgain.Count).Should().Be((0, 0));
        Changes(WithoutF2("F-2"), answers, AskedAboutF2).KeptFacts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("F-1")]
    [InlineData("new:better")]
    public void A_question_that_a_draft_puts_on_other_facts_is_open_again(string other)
    {
        var changes = Changes(WithoutF2(other), Answered("QUE-1", "F-2"), AskedAboutF2, New("new:better"));

        changes.OpenAgain.Should().Equal("QUE-1");
        changes.KeptFacts.Should().BeEmpty();
        changes.Retired.Select(r => r.Id).Should().Equal("F-2");
        // Not reported a second time, and nothing can rest on the answer.
        Changes(changes.Spec!.Entries, Answered("QUE-1", "F-2"), changes.Spec).OpenAgain.Should().BeEmpty();
        AssertRefused(Merge([.. WithoutF2("F-1"), Entry("new:r", EntryKind.Requirement, Certainty.Inferred, "QUE-1")], Answered("QUE-1", "F-2")), "entries[6].basedOn (new:r): QUE-1 is open again*F-2*");
    }

    [Fact]
    public void A_question_with_an_old_fact_that_others_still_name_is_open_too() =>
        Changes([.. Same.Select(e => e.Id == "QUE-1" ? e with { BasedOn = ["F-1"] } : e)], Answered("QUE-1", "F-2"), AskedAboutF2).Should().Match<DraftChanges>(c => c.OpenAgain.Count == 1 && c.Retired.Count == 0);

    [Fact]
    public void More_facts_behind_a_question_do_not_open_it() => Changes(WithoutF2("F-2", "F-1"), Answered("QUE-1", "F-2"), AskedAboutF2).OpenAgain.Should().BeEmpty();

    [Theory]
    [InlineData("verschlüsselt", true)]
    [InlineData("注文上限", true)]
    [InlineData("500", false)]
    [InlineData("F-1", false)]
    public void One_word_is_enough_for_the_value_of_a_fact(string value, bool isTaken) => Merge(Same, null, New("new:a", value)).Problems.Should().HaveCount(isTaken ? 0 : 1);

    [Fact]
    public void A_changed_statement_that_rests_on_an_answer_is_named()
    {
        var current = SpecFolder.With(Valid, "REQ-2", e => e with { Certainty = Certainty.Inferred, Reason = "The owner said so.", BasedOn = ["QUE-1"] });
        IReadOnlyList<string> Named(Func<SpecEntry, SpecEntry> change) =>
            [.. Changes([.. current.Entries.Select(e => e.Id == "REQ-2" ? change(e) : e)], Answered("QUE-1"), current).ChangedOnAnswer.Select(c => $"{c.Id} {string.Join(',', c.Properties)} {string.Join(',', c.On)}")];

        Named(e => e).Should().BeEmpty();
        Named(e => e with { Reason = "It follows from the answer." }).Should().BeEmpty();
        Named(e => e with { Text = "Orders are deleted.", Title = "Deleted" }).Should().Equal("REQ-2 title,text QUE-1");
        // Also when the draft takes the answer away from it at the same time.
        Named(e => e with { Text = "Orders are deleted.", BasedOn = ["F-1"] }).Should().Equal("REQ-2 text QUE-1");
        Changes(Change("REQ-1", e => e with { Text = "Orders are deleted." }), Answered("QUE-1")).ChangedOnAnswer.Should().BeEmpty();
        // The result of a test can come from an answer or a correction too.
        var tested = SpecFolder.With(Valid, "TST-1", e => e with { ExpectedFrom = "REQ-1 as corrected" });
        Changes([.. tested.Entries.Select(e => e.Id == "TST-1" ? e with { Then = "it goes on" } : e)], Corrected("REQ-1"), tested).ChangedOnAnswer.Should().ContainSingle().Which.On.Should().Equal("REQ-1");
    }

    [Fact]
    public void An_expected_result_can_come_from_a_requirement_that_the_owner_corrected()
    {
        var draft = Change("TST-1", e => e with { ExpectedFrom = "the correction of REQ-1" });

        Merge(draft, Corrected("REQ-1")).Problems.Should().BeEmpty();
        AssertRefused(Merge(draft, Decided("REQ-1")), "entries[4].expectedFrom (TST-1): REQ-1 is a requirement, which is no evidence*");
        AssertRefused(Merge(draft, Corrected("REQ-2")), "entries[4].expectedFrom (TST-1): REQ-1 is a requirement*");
        AssertRefused(Merge(Change("DES-1", e => e with { BasedOn = ["F-3", "REQ-1"] }), Corrected("REQ-1")), "entries[3].basedOn (DES-1): REQ-1 is a requirement*");
    }

    [Fact]
    public void A_new_fact_instead_of_the_one_behind_an_answer_opens_the_question_again()
    {
        var draft = SpecFolder.With(Valid with { Entries = Change("REQ-1", e => e with { BasedOn = ["new:better"] }) }, "TST-1", e => e with { ExpectedFrom = "new:better" }).Entries.Select(e => e.Id == "QUE-1" ? e with { BasedOn = ["new:better"] } : e).ToList();

        var (spec, problems) = Merge(draft, Answered("QUE-1", "F-2"), New("new:better"));

        problems.Should().BeEmpty();
        spec!.Retired.Should().Contain("F-2");
        new EntryRules(spec, Answered("QUE-1", "F-2")).References(Entry("REQ-9", EntryKind.Requirement, Certainty.Inferred, "QUE-1")).Should().ContainSingle().Which.Message.Should().Contain("open again");
    }

    [Fact]
    public void A_test_with_words_of_the_owner_can_name_another_origin_of_its_result()
    {
        var entries = Change("TST-1", e => e with { ExpectedFrom = "F-1" });

        DraftMerger.Merge(Valid, new SpecDraft([], entries), Corrected("TST-1"), []).Problems.Should().BeEmpty();
        DraftMerger.Merge(Valid, [], DraftItem<SpecEntry>.Of("entries", entries), Corrected("TST-1"), [], new Dictionary<string, string>())
            .ChangedAfterOwner.Should().ContainSingle().Which.Properties.Should().Equal("expectedFrom");
    }

    // ── Words ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("title", "TST-1", ".")]
    [InlineData("title", "REQ-1", "?")]
    [InlineData("text", "REQ-1", ".")]
    [InlineData("text", "REQ-1", "Usage")]
    [InlineData("text", "REQ-1", "x y z")]
    [InlineData("text", "REQ-1", "same same")]
    [InlineData("text", "REQ-1", "F-1, F-2")]
    [InlineData("reason", "FEA-1", ".")]
    [InlineData("noTestReason", "REQ-2", ".")]
    [InlineData("given", "TST-1", ".")]
    [InlineData("when", "TST-1", "-")]
    [InlineData("then", "TST-1", "...")]
    [InlineData("whyItMatters", "QUE-1", ".")]
    [InlineData("reason", "FEA-1", "Obvious")]
    [InlineData("reason", "FEA-1", "오류")]
    [InlineData("noTestReason", "REQ-2", "Nothing")]
    [InlineData("then", "TST-1", "500")]
    [InlineData("proposedAnswer", "QUE-1", ".")]
    public void A_text_needs_words(string property, string id, string text) =>
        AssertRefused(Merge(Change(id, e => SetText(e, property, text))), $"entries[*].{property} ({id}): *words*");

    [Theory]
    [InlineData("text", "Zeigt die Bedienung an.")]
    [InlineData("text", "显示使用说明")]
    [InlineData("text", "Endet mit 3")]
    [InlineData("title", "Usage")]
    [InlineData("title", "用法")]
    [InlineData("given", "101 orders")]
    [InlineData("given", "Nothing")]
    [InlineData("given", "Programmstart")]
    [InlineData("when", "起動時")]
    [InlineData("then", "終了")]
    [InlineData("then", "오류")]
    [InlineData("then", "Ошибка")]
    [InlineData("then", "Programmabbruch")]
    [InlineData("reason", "Fehlermeldungstext")]
    [InlineData("reason", "終了")]
    [InlineData("text", "Auftragsnummernprüfung")]
    [InlineData("proposedAnswer", "500")]
    public void Words_can_be_in_any_language(string property, string text) =>
        Merge(Change(property == "proposedAnswer" ? "QUE-1" : "TST-1", e => SetText(e, property, text))).Problems.Should().BeEmpty();

    internal static SpecEntry SetText(SpecEntry entry, string property, string text) => property switch
    {
        "title" => entry with { Title = text },
        "text" => entry with { Text = text },
        "reason" => entry with { Reason = text },
        "noTestReason" => entry with { NoTestReason = text },
        "given" => entry with { Given = text },
        "when" => entry with { When = text },
        "then" => entry with { Then = text },
        "whyItMatters" => entry with { WhyItMatters = text },
        _ => entry with { ProposedAnswer = text },
    };

    [Theory]
    [InlineData(".", "*names no fact*")]
    [InlineData("the usage text", "*names no fact*")]
    [InlineData("REQ-1", "*REQ-1 is a requirement, which is no evidence*")]
    [InlineData("QUE-1", "*QUE-1 has no answer of the owner yet*")]
    [InlineData("F-1 and TST-1", "*TST-1 names itself*")]
    public void An_expected_result_comes_from_evidence(string from, string problem) => AssertRefused(Merge(Change("TST-1", e => e with { ExpectedFrom = from })), $"entries[4].expectedFrom (TST-1): {problem}");

    [Fact]
    public void An_expected_result_can_come_from_an_answer() => Merge(Change("TST-1", e => e with { ExpectedFrom = "the answer to QUE-1" }), Answered("QUE-1")).Problems.Should().BeEmpty();

    [Fact]
    public void Many_references_between_questions_are_judged_quickly()
    {
        const int Count = 1500;
        var entries = Enumerable.Range(0, Count).Select(i => Entry($"new:q{i}", EntryKind.Question, Certainty.Unknown, [.. Enumerable.Range(1, 249).Select(j => $"new:q{(i + j) % Count}")])).ToList();
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var circles = new EntryRules(Valid with { Entries = entries }, new OwnerAnswers()).Circles().ToList();

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        circles.Should().ContainSingle();
    }

    // ── The file ─────────────────────────────────────────────────────────────

    private const string Fact1 = """{ "id": "new:f", "subject": "Program.Load", "value": "v", "quote": "q", "file": "f", "line": 7 }""";

    private static ParsedDraft Parse(string json) => DraftFile.Parse(Encoding.UTF8.GetBytes(json));

    private static string Draft(string entry) => $$"""{ "facts": [], "entries": [{{entry}}] }""";

    [Fact]
    public void Everything_that_an_agent_can_say_is_read()
    {
        var draft = Parse($$"""
            { "facts": [{{Fact1}}], "entries": [
              { "id": "new:r", "kind": "requirement", "title": "t", "text": "x", "certainty": "fromCode", "basedOn": ["new:f"], "reason": "r", "feature": "FEA-1", "looksLikeDefect": true, "noTestReason": "n", "given": null },
              { "id": "new:d", "kind": "design", "title": "t", "text": "x", "certainty": "unknown", "design": "externalSystem" },
              { "id": "new:t", "kind": "test", "title": "t", "text": "x", "certainty": "inferred", "given": "g", "when": "w", "then": "h", "covers": ["new:r"], "expectedFrom": "e" },
              { "id": "new:q", "kind": "question", "title": "t", "text": "x", "certainty": "unknown", "whyItMatters": "w", "proposedAnswer": "p", "affects": ["new:r"], "importance": 2, "topic": "users" }] }
            """);

        draft.Problems.Should().BeEmpty();
        draft.Facts.Should().ContainSingle().Which.Value.Should().Match<SpecFact>(f => f.Line == 7 && f.ByAgent && f.Kind == FactKind.Code && f.Evidence == EvidenceKind.Derivation);
        draft.Entries.Select(e => e.Place).Should().Equal("entries[0]", "entries[1]", "entries[2]", "entries[3]");
        draft.Entries[0].Value.Should().Match<SpecEntry>(e => e.LooksLikeDefect && e.Feature == "FEA-1" && e.NoTestReason == "n" && e.BasedOn.Count == 1 && e.Importance == 3);
        draft.Entries[1].Value.Design.Should().Be(DesignKind.ExternalSystem);
        draft.Entries[2].Value.Should().Match<SpecEntry>(e => e.Given == "g" && e.When == "w" && e.Then == "h" && e.ExpectedFrom == "e" && e.Covers.Count == 1);
        draft.Entries[3].Value.Should().Match<SpecEntry>(e => e.WhyItMatters == "w" && e.ProposedAnswer == "p" && e.Importance == 2 && e.Affects.Count == 1 && e.Topic == QuestionTopic.Users);
        Parse(Draft("""{ "id": "new:f", "kind": "feature", "title": "t", "text": "x", "certainty": "unknown", "topic": "users" }""")).Problems.Should().ContainSingle().Which.Should().Contain("only a question has this");
        Parse(Draft("""{ "id": "new:q", "kind": "question", "title": "t", "text": "x", "certainty": "unknown", "topic": "data" }""")).Problems.Should().ContainSingle().Which.Should().Contain("Allowed: users");
    }

    [Fact]
    public async Task An_entry_copied_from_the_stored_file_can_be_read()
    {
        using var folder = new SpecFolder();
        await folder.Store.SaveAsync(folder.Spec);
        using var stored = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder.Folder, "spec.json")));

        var draft = Parse($$"""{ "facts": [], "entries": {{stored.RootElement.GetProperty("entries").GetRawText()}} }""");

        draft.Problems.Should().BeEmpty();
        draft.Entries.Select(e => e.Value).Should().BeEquivalentTo(Valid.Entries, o => o.WithStrictOrdering());
    }

    [Fact]
    public void All_problems_are_listed_with_their_places()
    {
        var draft = Parse("""
            { "Facts": [], "program": "x", "entries": [], "entries": [
              { "id": "new:a", "kind": "rule", "Title": "t", "text": " ", "certainty": "FromCode", "basedOn": "F-1", "basedOn": [], "importance": "1" },
              7,
              { "id": "new:b", "kind": "feature", "title": 5, "text": "x", "certainty": "inferred", "covers": ["REQ-1"], "design": "data", "looksLikeDefect": "no", "decision": "keep" }] }
            """);

        draft.Problems.Should().SatisfyRespectively(
            p => p.Should().Be("Facts: write it as facts."),
            p => p.Should().Be("program: there is no such property. Allowed: facts, entries."),
            p => p.Should().StartWith("entries: this is there twice."),
            p => p.Should().StartWith("facts: it is missing."));

        draft = Parse("""
            { "facts": [{ "id": "new:f", "kind": "table", "sha256": "0", "subject": "s", "quote": "q", "file": "f", "line": 0 }], "entries": [
              { "id": "new:a", "kind": "rule", "Title": "t", "text": " ", "certainty": "FromCode", "basedOn": "F-1", "basedOn": [], "importance": "1" },
              7,
              { "id": "new:b", "kind": "feature", "title": 5, "text": "x", "certainty": "inferred", "covers": ["REQ-1"], "design": "data", "looksLikeDefect": "no", "decision": "keep" }] }
            """);
        draft.Problems.Select(p => p[..p.IndexOf(':', p.IndexOf(')', StringComparison.Ordinal) is > 0 and var id ? id : 0)]).Should().BeEquivalentTo(
            "facts[0].kind (new:f)", "facts[0].sha256 (new:f)", "facts[0].value (new:f)", "facts[0].line (new:f)",
            "entries[0].Title (new:a)", "entries[0].basedOn (new:a)", "entries[0].basedOn (new:a)", "entries[0].kind (new:a)", "entries[0].title (new:a)", "entries[0].text (new:a)", "entries[0].certainty (new:a)", "entries[0].importance (new:a)",
            "entries[1]", "entries[2].title (new:b)", "entries[2].covers (new:b)", "entries[2].design (new:b)", "entries[2].looksLikeDefect (new:b)", "entries[2].decision (new:b)");
        draft.Problems.Should().Contain("entries[0].kind (new:a): this value is not allowed. Allowed: feature, requirement, design, test, question.")
            .And.Contain("entries[0].certainty (new:a): this value is not allowed. Allowed: observed, fromCode, inferred, unknown.")
            .And.Contain("entries[2].covers (new:b): only a test has this. Leave it out of a feature.");
        draft.Unreadable.Keys.Should().Equal("new:f", "new:a", "new:b");
    }

    [Theory]
    [InlineData("{\n \"facts\": [,] }", "line 2, byte 12: this is not JSON.*")]
    [InlineData("", "*this is not JSON*")]
    [InlineData("[]", "the file has to be an object*")]
    [InlineData("null", "the file has to be an object*")]
    [InlineData("{ \"facts\": [], \"entries\": [{ \"id\": \"\\ud800\" }] }", "a text has half of a character*")]
    [InlineData("{ \"facts\": [], \"entries\": [], \"\\ud800\": 1 }", "a text has half of a character*")]
    public void What_is_not_a_draft_is_refused(string json, string problem) => Parse(json).Problems.Should().ContainSingle().Which.Should().Match(problem);

    [Fact]
    public void Only_UTF_8_is_read()
    {
        DraftFile.Parse(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(Draft(""))).ToArray()).Problems.Should().ContainSingle().Which.Should().Contain("not UTF-8");
        DraftFile.Parse(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(Draft(""))).ToArray()).Problems.Should().BeEmpty();
    }

    // ── Updates ──────────────────────────────────────────────────────────────

    private static DraftChanges Update(IReadOnlyList<SpecEntry> entries, OwnerAnswers? answers = null, IReadOnlyList<SpecFact>? facts = null, AppSpec? current = null, params IReadOnlyList<string> remove) =>
        DraftMerger.Merge(current ?? Valid, DraftItem<SpecFact>.Of("facts", facts ?? []), DraftItem<SpecEntry>.Of("entries", entries), answers ?? new OwnerAnswers(), [ProgramCopy, SettingsCopy],
            new Dictionary<string, string>(), remove: DraftItem<string>.Of("remove", remove));

    private static void AssertRefused(DraftChanges changes, params string[] problems) => AssertRefused((changes.Spec, changes.Problems), problems);

    [Fact]
    public void An_update_changes_and_adds_only_what_it_names()
    {
        var unused = New("F-4", "Nothing names this.");
        var changes = Update([Same[1] with { Text = "At most 100 orders are filled." }, Entry("new:d", EntryKind.Design, Certainty.FromCode, "new:limit")], facts: [New("new:limit")],
            current: Valid with { Facts = [.. Valid.Facts, unused], LastIds = new Dictionary<string, int>(Valid.LastIds) { ["F"] = 4 } });

        changes.Problems.Should().BeEmpty();
        changes.Spec!.Entries.Select(e => e.Id).Should().Equal("FEA-1", "REQ-1", "REQ-2", "DES-1", "TST-1", "QUE-1", "DES-2");
        changes.Spec.Entries[1].Text.Should().Be("At most 100 orders are filled.");
        changes.Spec.Entries.Where(e => e.Id is not ("REQ-1" or "DES-2")).Should().BeEquivalentTo(Same.Where(e => e.Id != "REQ-1"));
        changes.Spec.Facts.Should().ContainEquivalentOf(unused).And.Contain(f => f.Id == "F-5").And.HaveCount(5);
        changes.Spec.Retired.Should().Equal(Valid.Retired);
        (changes.Retired.Count, changes.KeptForOwner.Count, changes.KeptFacts.Count).Should().Be((0, 0, 0));
        changes.NewIds.Should().Equal(("new:limit", "F-5"), ("new:d", "DES-2"));
    }

    [Fact]
    public void An_update_does_not_touch_the_texts_of_other_entries()
    {
        var current = SpecFolder.With(Valid, "FEA-1", e => e with { Text = "It shows new:limit as a text." });

        Update([], facts: [New("new:limit")], current: current).Spec!.Entries[0].Text.Should().Be("It shows new:limit as a text.");
    }

    [Fact]
    public void An_update_retires_what_it_removes()
    {
        var changes = Update([Same[4] with { ExpectedFrom = "F-1" }, Same[1] with { BasedOn = ["F-1"] }], remove: ["DES-1", "F-2"]);

        changes.Problems.Should().BeEmpty();
        changes.Spec!.Entries.Should().NotContain(e => e.Id == "DES-1");
        changes.Spec.Facts.Should().NotContain(f => f.Id == "F-2");
        changes.Spec.Retired.Should().Equal("REQ-3", "F-2", "DES-1");
        changes.Retired.Select(r => r.Id).Should().Equal("F-2", "DES-1");
    }

    [Theory]
    [InlineData("F-1", "remove[0] (F-1): Prybar found this fact*")]
    [InlineData("REQ-3", "remove[0] (REQ-3): it is retired already*")]
    [InlineData("REQ-77", "remove[0] (REQ-77): there is no such*")]
    [InlineData("new:a", "remove[0] (new:a): there is no such*")]
    [InlineData("F-2", "remove[0] (F-2): these entries rest on it: REQ-1, TST-1. *")]
    public void Only_what_nothing_needs_can_be_removed(string id, string problem) => AssertRefused(Update([], remove: [id]), problem);

    [Fact]
    public void What_an_update_names_and_removes_is_refused()
    {
        AssertRefused(Update([Same[3]], remove: ["DES-1"]), "remove[0] (DES-1): entries[0] has it too*");
        AssertRefused(Update([], remove: ["DES-1", "DES-1"]), "remove[1] (DES-1): remove[0] has it too*");
        // The new fact is the old one, which the update removes.
        AssertRefused(Update([Same[1] with { BasedOn = ["F-1"] }, Same[4] with { ExpectedFrom = "F-1" }], facts: [Valid.Facts[1] with { Id = "new:same" }], remove: ["F-2"]), "remove[0] (F-2): facts[0] says the same*");
    }

    [Fact]
    public void An_update_cannot_remove_what_the_owner_spoke_about()
    {
        AssertRefused(Update([], Answered("QUE-1"), remove: ["QUE-1"]), "remove[0] (QUE-1): the owner answered, corrected or decided it*");
        AssertRefused(Update([], Decided("DES-1"), remove: ["DES-1"]), "remove[0] (DES-1): the owner answered, corrected or decided it*");
        AssertRefused(Update([Same[1] with { BasedOn = ["F-1"] }, Same[4] with { ExpectedFrom = "F-1" }], Answered("QUE-1", "F-2"), remove: ["F-2"]), "remove[0] (F-2): words of the owner rest on it: QUE-1*");
        AssertRefused(Update([Same[3] with { Text = "Something else is configured." }], Decided("DES-1")), "entries[0].text (DES-1): the owner decided DES-1*");
    }

    [Fact]
    public void An_update_cannot_take_away_what_an_entry_of_the_owner_names()
    {
        // The owner decided REQ-1 and answered QUE-1. Both stay, and they would name something that is gone.
        AssertRefused(Update([Same[2] with { Feature = null }], Decided("REQ-1"), remove: ["FEA-1"]), "spec.json entries[1].feature (REQ-1): FEA-1 is retired*");
        AssertRefused(Update([], Answered("QUE-1"), remove: ["REQ-2"]), "spec.json entries[5].affects (QUE-1): REQ-2 is retired*");
        Update([], Answered("QUE-1"), remove: ["QUE-1"]).Problems.Should().ContainSingle().Which.Should().NotContain("unknown");
    }

    [Fact]
    public void The_whole_result_of_an_update_is_judged()
    {
        AssertRefused(Update([], remove: ["REQ-1"]), "spec.json entries[4].covers (TST-1): REQ-1 is retired*");
        // Sent again with a new id, it would be there twice.
        AssertRefused(Update([Same[1] with { Id = "new:r" }]), "entries[0].id (new:r): this is REQ-1, with the same title and text*");
        AssertRefused(Update([Entry("new:x", EntryKind.Design, Certainty.FromCode, "F-99")]), "entries[0].basedOn (new:x): F-99 does not exist*");
    }

    [Fact]
    public void An_update_needs_only_the_lists_that_it_uses()
    {
        ParsedDraft Read(string json, bool isUpdate = true) => DraftFile.Parse(Encoding.UTF8.GetBytes(json), isUpdate);

        var removed = Read("""{ "remove": ["REQ-1"] }""");
        removed.Problems.Should().BeEmpty();
        removed.Remove.Should().Equal(new DraftItem<string>("remove[0]", "REQ-1"));
        Read("""{ "entries": [{ "id": "new:f", "kind": "feature", "title": "t", "text": "x", "certainty": "unknown" }] }""").Problems.Should().BeEmpty();
        Read("""{ "remove": [7] }""").Problems.Should().ContainSingle().Which.Should().StartWith("remove: this has to be a list of texts");
        Read("""{ "facts": [], "entries": [], "remove": [] }""").Problems.Should().ContainSingle().Which.Should().StartWith("the draft names nothing");
        Read("""{ "facts": [], "entries": [], "remove": ["REQ-1"] }""", false).Problems.Should().ContainSingle().Which.Should().StartWith("remove: this belongs to an update. Add --update");
    }

    [Fact]
    public void A_removed_id_in_a_text_is_told()
    {
        var current = SpecFolder.With(SpecFolder.With(Valid, "REQ-2", e => e with { NoTestReason = "DES-1 says why.", Text = "It is as in DES-1 and REQ-1." }), "QUE-1", e => e with { Text = "Is DES-10 right?" });

        Update([], current: current, remove: ["DES-1"]).StillNamed.Select(s => $"{s.Id}: {string.Join(' ', s.Retired)} in {string.Join(' ', s.Properties)}").Should().Equal("REQ-2: DES-1 in text noTestReason");
        Changes(current, [.. current.Entries.Where(e => e.Id != "DES-1")]).StillNamed.Should().ContainSingle();
        Update([current.Entries[2] with { NoTestReason = "Nothing is known.", Text = "It is unknown." }], current: current, remove: ["DES-1"]).StillNamed.Should().BeEmpty();

        static DraftChanges Changes(AppSpec current, IReadOnlyList<SpecEntry> entries) => DraftMerger.Merge(current, [], DraftItem<SpecEntry>.Of("entries", entries), new OwnerAnswers(), [], new Dictionary<string, string>());
    }
}
