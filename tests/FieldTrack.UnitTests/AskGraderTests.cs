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
        AskGrader.Grade(new AskExpectation(AskAnswerKind.Number, Unit: "Readings"), ["1080"], "There are 1,080.\n\n**ANSWER:** 1,080 Readings\n").Correct.ShouldBeTrue();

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

    [Theory]
    // Digits of the names and time ranges the question itself mentions are not the answer.
    [InlineData("1", "Generator 1 raised 5 Alerts in the last 24 hours.")]
    [InlineData("24", "Generator 1 raised 5 Alerts in the last 24 hours.")]
    [InlineData("24", "There were 7 alerts in the last 24 hours.")]
    // Even the right number in prose is not graded: only the final line is.
    [InlineData("3", "Generator 1 raised 3 Alerts in the last 24 hours.")]
    public void Without_a_final_line_a_number_in_the_prose_is_wrong(string truth, string answer) =>
        AskGrader.Grade(Number, [truth], answer).ShouldBe(new AskVerdict(Correct: false, FinalLine: false, Given: null));

    [Fact]
    public void Without_a_final_line_names_or_a_value_in_the_prose_are_wrong()
    {
        // A superset, or a negation, mentions every expected value.
        AskGrader.Grade(Names, ["Haul truck 1"], "Assets: Haul truck 1, Haul truck 2, Generator 1 are trucks").Correct.ShouldBeFalse();
        AskGrader.Grade(Exact, ["North yard"], "It is not the North yard.").Correct.ShouldBeFalse();
        AskGrader.Grade(Names, ["Haul truck 1", "Generator 1"], "Generator 1 and Haul truck 1 have Active Alerts.").Correct.ShouldBeFalse();
    }

    [Theory]
    [InlineData("1", "ANSWER: Generator 1 raised 5 Alerts in the last 24 hours")]
    [InlineData("24", "ANSWER: Generator 1 raised 5 Alerts in the last 24 hours")]
    [InlineData("5", "ANSWER: Generator 1 raised 5 Alerts in the last 24 hours")]
    [InlineData("1", "ANSWER: Haul truck 1: 4")]
    // Anything but the number and one allowed unit word is wrong, even with the right number in it.
    [InlineData("3", "ANSWER: not 3")]
    [InlineData("3", "ANSWER: at most 3")]
    [InlineData("3", "ANSWER: no more than 3 alerts")]
    [InlineData("1", "ANSWER: Generator 1")]
    [InlineData("4", "ANSWER: Haul truck 1: 4")]
    [InlineData("30", "ANSWER: 12:30")]
    [InlineData("5", "ANSWER: .5")]
    [InlineData("3", "ANSWER: 3 or fewer")]
    [InlineData("3", "ANSWER: 3 plus")]
    public void A_final_line_that_is_not_the_number_alone_is_wrong(string truth, string answer) =>
        AskGrader.Grade(Number, [truth], answer).Correct.ShouldBeFalse();

    [Theory]
    [InlineData("3", "ANSWER: 3")]
    [InlineData("1080", "ANSWER: 1,080")]
    [InlineData("3", "ANSWER: 3 Alerts")]
    [InlineData("1", "ANSWER: 1 alert.")]
    [InlineData("-2.5", "ANSWER: -2.5")]
    public void A_number_alone_or_with_the_noun_its_question_counts_is_read(string truth, string answer) =>
        AskGrader.Grade(new AskExpectation(AskAnswerKind.Number, Unit: "Alerts"), [truth], answer).Correct.ShouldBeTrue();

    [Fact]
    public void A_number_may_carry_the_unit_its_question_declares_and_no_other()
    {
        var celsius = new AskExpectation(AskAnswerKind.Number, Tolerance: 0.5, Unit: "°C");
        var alerts = new AskExpectation(AskAnswerKind.Number, Unit: "Alerts");

        AskGrader.Grade(celsius, ["94.7"], "ANSWER: 94.7 °C").Correct.ShouldBeTrue();
        AskGrader.Grade(celsius, ["94.7"], "ANSWER: 94.7°C").Correct.ShouldBeTrue();
        AskGrader.Grade(celsius, ["94.7"], "ANSWER: 94.7 %").Correct.ShouldBeFalse();
        AskGrader.Grade(celsius, ["94.7"], "ANSWER: 94.7 Alerts").Correct.ShouldBeFalse();
        AskGrader.Grade(alerts, ["3"], "ANSWER: 3 Readings").Correct.ShouldBeFalse();
        AskGrader.Grade(Number, ["94.7"], "ANSWER: 94.7 °C").Correct.ShouldBeFalse();
        AskGrader.Grade(Number, ["3"], "ANSWER: 3 Alerts").Correct.ShouldBeFalse();
    }

    [Theory]
    [InlineData("ANSWER: ٣")]
    [InlineData("ANSWER: ３")]
    public void Digits_other_than_ASCII_are_wrong_and_do_not_stop_the_run(string answer) =>
        AskGrader.Grade(Number, ["3"], answer).Correct.ShouldBeFalse();

    [Fact]
    public void Names_on_the_final_line_may_be_joined_with_and_and_carry_extra_spaces()
    {
        AskGrader.Grade(Names, ["Haul truck 1", "Haul truck 2"], "ANSWER: Haul truck 1 and Haul truck 2").Correct.ShouldBeTrue();
        AskGrader.Grade(Names, ["Haul truck 1", "Haul truck 2", "Generator 1"], "ANSWER: Haul truck 1, Haul truck 2, and Generator 1").Correct.ShouldBeTrue();
        AskGrader.Grade(Names, ["Haul truck 1"], "ANSWER: Haul  truck 1").Correct.ShouldBeTrue();
        AskGrader.Grade(Exact, ["North yard"], "ANSWER: North  yard").Correct.ShouldBeTrue();
        // Joining with "and" does not make a negation a name.
        AskGrader.Grade(Names, ["Haul truck 1"], "ANSWER: Haul truck 1 and not Haul truck 2").Correct.ShouldBeFalse();
    }

    [Fact]
    public void The_instruction_spells_out_the_final_line_for_each_kind()
    {
        AskGrader.Instruction(AskAnswerKind.Number).ShouldContain("ANSWER: <number>");
        AskGrader.Instruction(AskAnswerKind.Number).ShouldContain("no name, unit or other words");
        AskGrader.Instruction(AskAnswerKind.Names).ShouldContain("separated by semicolons");
    }

    [Fact]
    public void A_final_line_that_is_not_the_last_line_is_a_miss_and_wrong()
    {
        var verdict = AskGrader.Grade(Number, ["3"], "ANSWER: 3\nLet me know if you need more.");

        verdict.ShouldBe(new AskVerdict(Correct: false, FinalLine: false, Given: null));
    }
}
