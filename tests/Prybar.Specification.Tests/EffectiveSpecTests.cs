using FluentAssertions;
using static Prybar.Specification.Tests.SpecFolder;

namespace Prybar.Specification.Tests;

public sealed class EffectiveSpecTests
{
    private static EffectiveEntry Build(string id, OwnerAnswers answers, AppSpec? spec = null) => EffectiveSpec.Build(spec ?? Valid, answers).Single(e => e.Entry.Id == id);

    [Fact]
    public void Without_words_of_the_owner_every_entry_is_as_it_was()
    {
        var entries = EffectiveSpec.Build(Valid, new OwnerAnswers());

        entries.Select(e => e.Entry).Should().Equal(Valid.Entries);
        entries.Should().OnlyContain(e => e.Decision == RebuildDecision.Undecided && e.DecisionReason == null && e.OwnerText == null && e.OriginalText == null && !e.IsReopened);
    }

    [Fact]
    public void A_correction_gives_the_text_of_the_owner_and_keeps_title_and_original()
    {
        var original = Valid.Entries.Single(e => e.Id == "REQ-1");

        var corrected = Build("REQ-1", Corrected("REQ-1"));

        corrected.Entry.Should().BeEquivalentTo(original with { Text = "Only open orders.", Certainty = Certainty.Confirmed });
        (corrected.OwnerText, corrected.OriginalText, corrected.SaidAt).Should().Be(("Only open orders.", original.Text, DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public void Of_a_corrected_test_it_is_known_what_is_still_as_drafted()
    {
        var corrected = Build("TST-1", Corrected("TST-1"));

        corrected.AsDrafted.Should().Equal("title", "given", "when", "then", "expectedFrom");
        corrected.OriginalCertainty.Should().Be(Certainty.FromCode);
        (corrected.Entry.Then, corrected.Entry.Certainty).Should().Be(("it stops", Certainty.Confirmed));
        Build("FEA-1", Corrected("FEA-1")).AsDrafted.Should().Equal("title", "reason");
        Build("REQ-2", Corrected("REQ-2")).AsDrafted.Should().Equal("title", "noTestReason");
        Build("TST-1", new OwnerAnswers()).AsDrafted.Should().BeEmpty();
    }

    [Fact]
    public void A_decision_has_its_reason()
    {
        var decided = Build("REQ-1", new OwnerAnswers { Decisions = [new OwnerDecision("REQ-1", RebuildDecision.Drop, "Nobody uses it.", DateTimeOffset.UnixEpoch)] });

        (decided.Decision, decided.DecisionReason, decided.OwnerText).Should().Be((RebuildDecision.Drop, "Nobody uses it.", null));
    }

    [Fact]
    public void An_answer_is_given_with_its_question_and_opens_again_when_its_fact_is_gone()
    {
        var spec = With(Valid, "QUE-1", q => q with { BasedOn = ["F-1"] });

        var answered = Build("QUE-1", Answered("QUE-1", "F-1"), spec);
        (answered.OwnerText, answered.IsReopened).Should().Be(("Yes.", false));
        answered.SaidAt.Should().Be(DateTimeOffset.UnixEpoch);
        answered.GoneFacts.Should().BeEmpty();

        var again = Build("QUE-1", Answered("QUE-1", "F-1"), spec with { Facts = [.. spec.Facts.Skip(1)], Retired = ["F-1"] });
        (again.OwnerText, again.IsReopened).Should().Be(("Yes.", true));
        again.GoneFacts.Should().Equal("F-1");
    }

    [Fact]
    public void Of_two_words_about_one_entry_the_later_ones_count()
    {
        var twice = new OwnerAnswers { Corrections = [.. Corrected("REQ-1").Corrections, new OwnerAnswer("REQ-1", "All orders.", DateTimeOffset.UnixEpoch, [])] };

        Build("REQ-1", twice).Entry.Text.Should().Be("All orders.");
    }
}
