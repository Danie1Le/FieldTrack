using FieldTrack.Simulator.Bench;

namespace FieldTrack.UnitTests;

/// <summary>Seam 3 of spec #182: the <c>bench ask</c> grader's verdict for a given answer.</summary>
public sealed class AskGraderTests
{
    private static readonly AskExpectation Number = new(AskAnswerKind.Number, Tolerance: 0.5);
    private static readonly AskExpectation Exact = new(AskAnswerKind.Exact);
    private static readonly AskExpectation Names = new(AskAnswerKind.Names);

    [Fact]
    public void A_number_on_the_final_line_within_the_tolerance_is_correct()
    {
        var verdict = AskGrader.Grade(Number, ["118.0"], "Haul truck 1 peaked at 117.6 °C yesterday.\nANSWER: 117.6");

        verdict.ShouldBe(new AskVerdict(Correct: true, FinalLine: true, Given: "117.6"));
    }

    [Fact]
    public void A_number_on_the_final_line_outside_the_tolerance_is_wrong() =>
        AskGrader.Grade(Number, ["118.0"], "ANSWER: 117.4").Correct.ShouldBeFalse();

    [Fact]
    public void A_number_may_carry_a_unit_thousands_separators_and_markdown() =>
        AskGrader.Grade(new AskExpectation(AskAnswerKind.Number), ["1080"], "There are 1,080.\n\n**ANSWER:** 1,080 Readings\n").Correct.ShouldBeTrue();

    [Fact]
    public void An_exact_value_matches_ignoring_case_quotes_and_a_full_stop() =>
        AskGrader.Grade(Exact, ["North yard"], "It must stay in North yard.\nANSWER: \"north yard\".").ShouldBe(new AskVerdict(true, true, "\"north yard\"."));

    [Fact]
    public void A_different_exact_value_is_wrong() =>
        AskGrader.Grade(Exact, ["North yard"], "ANSWER: South yard").Correct.ShouldBeFalse();

    [Fact]
    public void Names_match_as_a_set_in_any_order_and_case()
    {
        AskGrader.Grade(Names, ["Haul truck 1", "Generator 1"], "ANSWER: generator 1; Haul truck 1").Correct.ShouldBeTrue();
        AskGrader.Grade(Names, ["Haul truck 1", "Generator 1"], "ANSWER: Generator 1, Haul truck 1").Correct.ShouldBeTrue();
    }

    [Fact]
    public void Names_with_one_missing_or_one_extra_are_wrong()
    {
        AskGrader.Grade(Names, ["Haul truck 1", "Generator 1"], "ANSWER: Haul truck 1").Correct.ShouldBeFalse();
        AskGrader.Grade(Names, ["Haul truck 1"], "ANSWER: Haul truck 1; Generator 1").Correct.ShouldBeFalse();
    }

    [Fact]
    public void No_names_is_answered_with_none()
    {
        AskGrader.Grade(Names, [], "No Asset is outside its Geofence.\nANSWER: none").Correct.ShouldBeTrue();
        AskGrader.Grade(Names, ["Haul truck 2"], "ANSWER: none").Correct.ShouldBeFalse();
    }

    [Fact]
    public void Without_a_final_line_the_value_in_the_prose_still_counts_and_the_miss_is_recorded()
    {
        AskGrader.Grade(Number, ["3"], "Generator 1 raised 3 Alerts in the last 24 hours.").ShouldBe(new AskVerdict(Correct: true, FinalLine: false, Given: null));
        AskGrader.Grade(Exact, ["North yard"], "Haul truck 2 must stay inside North yard.").ShouldBe(new AskVerdict(true, false, null));
        AskGrader.Grade(Names, ["Haul truck 1", "Generator 1"], "Generator 1 and Haul truck 1 have Active Alerts.").ShouldBe(new AskVerdict(true, false, null));
    }

    [Fact]
    public void Without_a_final_line_an_answer_whose_prose_lacks_the_value_is_wrong()
    {
        AskGrader.Grade(Number, ["3"], "Generator 1 raised 7 Alerts.").ShouldBe(new AskVerdict(false, false, null));
        // A name inside a longer name is not that name.
        AskGrader.Grade(Names, ["Haul truck 1"], "Haul truck 12 has an Active Alert.").Correct.ShouldBeFalse();
        // Prose cannot say "no names" in a way the grader can check.
        AskGrader.Grade(Names, [], "None of them.").Correct.ShouldBeFalse();
    }

    [Fact]
    public void A_final_line_that_is_not_the_last_line_is_a_miss()
    {
        var verdict = AskGrader.Grade(Number, ["3"], "ANSWER: 3\nLet me know if you need more.");

        verdict.ShouldBe(new AskVerdict(Correct: true, FinalLine: false, Given: null));
    }
}
