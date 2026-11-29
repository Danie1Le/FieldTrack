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
              { "id": "count", "category": "counts", "question": "How many Assets?", "answer": { "kind": "number", "tolerance": 0.5, "unit": "°C" }, "sql": "SELECT 1" },
              { "id": "which", "category": "follow-ups", "question": "Which?", "answer": { "kind": "names" }, "sql": "SELECT 'a'", "followUpTo": "count" }
            ] }
            """);

        file.Version.ShouldBe(2);
        file.Sha256.Length.ShouldBe(64);
        file.Questions.ShouldBe([
            new AskQuestion("count", "counts", "How many Assets?", new AskExpectation(AskAnswerKind.Number, 0.5, "°C"), "SELECT 1", null),
            new AskQuestion("which", "follow-ups", "Which?", new AskExpectation(AskAnswerKind.Names), "SELECT 'a'", "count"),
        ]);
    }

    [Fact]
    public void The_hash_is_the_same_for_LF_and_CRLF_line_endings_so_a_Windows_and_a_Linux_checkout_agree()
    {
        const string json = "{ \"version\": 1, \"questions\": [\n  { \"id\": \"a\", \"category\": \"c\", \"question\": \"q\", \"answer\": { \"kind\": \"number\" }, \"sql\": \"SELECT 1\" }\n] }\n";

        Parse(json.Replace("\n", "\r\n", StringComparison.Ordinal)).Sha256.ShouldBe(Parse(json).Sha256);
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

    [Theory]
    [InlineData("SELECT count(*) FROM alerts WHERE raised_at >= now() - interval '24 hours'")]
    [InlineData("SELECT count(*) FROM alerts WHERE raised_at >= CURRENT_DATE")]
    [InlineData("SELECT count(*) FROM alerts WHERE raised_at >= 'yesterday'::timestamptz")]
    [InlineData("SELECT count(*) FROM alerts WHERE raised_at >= ' now '::timestamptz")]
    [InlineData("SELECT count(*) FROM alerts WHERE raised_at >= now/**/() - interval '1 day'")]
    [InlineData("SELECT count(*) FROM alerts WHERE age(raised_at) < interval '1 day'")]
    [InlineData("SELECT count(*) FROM alerts WHERE age(date_trunc('day', raised_at)) < interval '1 day'")]
    [InlineData("SELECT count(*) FROM assets WHERE name = 'a--b' AND created_at > now()")]
    [InlineData("SELECT count(*) FROM assets WHERE name = 'a/*b' AND created_at > now() AND name <> '*/'")]
    public void SQL_that_reads_the_clock_instead_of_as_of_is_refused(string sql)
    {
        var json = $$"""{ "version": 1, "questions": [ { "id": "a", "category": "c", "question": "q", "answer": { "kind": "number" }, "sql": "{{sql}}" } ] }""";

        Should.Throw<SimulatorException>(() => Parse(json)).Message.ShouldContain("@as_of");
        Parse(json.Replace(sql, "SELECT count(*) FROM alerts WHERE raised_at >= @as_of - interval '24 hours'", StringComparison.Ordinal)).Questions.Count.ShouldBe(1);
    }

    [Fact]
    public void Age_between_as_of_and_a_time_is_allowed() =>
        Parse("""{ "version": 1, "questions": [ { "id": "a", "category": "c", "question": "q", "answer": { "kind": "number" }, "sql": "SELECT count(*) FROM alerts WHERE age(@as_of, raised_at) < interval '1 day'" } ] }""")
            .Questions.Count.ShouldBe(1);

    private static AskQuestionFile Parse(string json) => AskQuestionFile.Parse(Encoding.UTF8.GetBytes(json));
}
