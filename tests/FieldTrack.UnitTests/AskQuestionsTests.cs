using System.Text;
using FieldTrack.Simulator;
using FieldTrack.Simulator.Bench;

namespace FieldTrack.UnitTests;

public sealed class AskQuestionsTests
{
    [Fact]
    public void The_committed_question_file_loads_with_a_question_for_every_answer_kind_and_a_follow_up()
    {
        var file = AskQuestionFile.Load(Path.Combine("bench-ask", "questions.json"));

        file.Version.ShouldBeGreaterThan(0);
        file.Questions.Count.ShouldBeGreaterThanOrEqualTo(10);
        file.Questions.Select(question => question.Expected.Kind).Distinct().Count().ShouldBe(Enum.GetValues<AskAnswerKind>().Length);
        file.Questions.ShouldContain(question => question.FollowUpTo != null);
    }

    [Fact]
    public void A_question_file_reads_each_question_with_its_grading_and_hashes_the_bytes()
    {
        var file = Parse("""
            { "version": 2, "questions": [
              { "id": "count", "category": "counts", "question": "How many Assets?", "answer": { "kind": "number", "tolerance": 0.5 }, "sql": "SELECT 1" },
              { "id": "which", "category": "follow-ups", "question": "Which?", "answer": { "kind": "names" }, "sql": "SELECT 'a'", "followUpTo": "count" }
            ] }
            """);

        file.Version.ShouldBe(2);
        file.Sha256.Length.ShouldBe(64);
        file.Questions.ShouldBe([
            new AskQuestion("count", "counts", "How many Assets?", new AskExpectation(AskAnswerKind.Number, 0.5), "SELECT 1", null),
            new AskQuestion("which", "follow-ups", "Which?", new AskExpectation(AskAnswerKind.Names), "SELECT 'a'", "count"),
        ]);
    }

    [Theory]
    [InlineData("""{ "version": 1, "questions": [ { "id": "a", "category": "c", "question": "q", "answer": { "kind": "number" }, "sql": "SELECT 1", "followUpTo": "b" } ] }""")]
    [InlineData("""{ "version": 1, "questions": [ { "id": "a", "category": "c", "question": "q", "answer": { "kind": "number" }, "sql": "SELECT 1" }, { "id": "a", "category": "c", "question": "q", "answer": { "kind": "number" }, "sql": "SELECT 1" } ] }""")]
    [InlineData("""{ "version": 1, "questions": [ { "id": "a", "category": "c", "question": "q", "answer": { "kind": "guess" }, "sql": "SELECT 1" } ] }""")]
    [InlineData("""{ "version": 1, "questions": [ { "id": "a", "category": "c", "question": "q", "answer": { "kind": "number", "tolerance": -1 }, "sql": "SELECT 1" } ] }""")]
    [InlineData("""{ "version": 1, "questions": [ { "id": "a", "category": "c", "question": "q", "answer": { "kind": "number" } } ] }""")]
    [InlineData("""{ "version": 0, "questions": [ { "id": "a", "category": "c", "question": "q", "answer": { "kind": "number" }, "sql": "SELECT 1" } ] }""")]
    public void A_follow_up_of_no_earlier_question_a_repeated_id_an_unknown_kind_or_a_missing_field_is_refused(string json) =>
        Should.Throw<SimulatorException>(() => Parse(json));

    private static AskQuestionFile Parse(string json) => AskQuestionFile.Parse(Encoding.UTF8.GetBytes(json));
}
