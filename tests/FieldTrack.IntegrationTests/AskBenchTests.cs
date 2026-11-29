using System.Text;
using System.Text.Json;
using FieldTrack.Api.Ask;
using FieldTrack.Simulator.Bench;
using Microsoft.Extensions.AI;
using Npgsql;
using static FieldTrack.IntegrationTests.ScriptedChatClient;

namespace FieldTrack.IntegrationTests;

/// <summary><c>bench ask</c> through the real Ask endpoint, MCP server and database, with a scripted model (spec #182).</summary>
public sealed class AskBenchTests(FieldTrackFixture fixture) : IntegrationTest(fixture), IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("fieldtrack-askbench-").FullName;
    private readonly NpgsqlDataSource _dataSource = NpgsqlDataSource.Create(fixture.DatabaseConnectionString);

    private BenchTarget Target => new(
        Fixture.BrokerHost, Fixture.BrokerPort, new BenchDatabase(_dataSource), Path.Combine(_directory, "state.json"), Path.Combine(_directory, "results"), "no-such-compose-project");

    public void Dispose()
    {
        _dataSource.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task Grades_each_answer_against_the_truth_its_SQL_gives_at_run_time_and_writes_the_metrics()
    {
        var model = Replying(
            CallTool("list_assets"), Answer("There are two.\nANSWER: 2"),
            Answer("Truck 7 and Truck 8 are the trucks."),
            CallTool("list_assets"), CallTool("list_assets"));
        await using var stack = AskHosts.Start(Fixture, model, (AskOptions.MaxToolCallsKey, "1"));
        using var admin = await AdminClientAsync(stack.Api);
        await CreateAsync(admin, "/assets", new { name = "Truck 7", type = "Truck" });
        await CreateAsync(admin, "/assets", new { name = "Truck 8", type = "Truck" });
        var questions = Questions("""
            { "id": "count", "category": "counts", "question": "How many Assets are in use?", "answer": { "kind": "number" }, "sql": "SELECT count(*) FROM assets WHERE NOT archived" },
            { "id": "trucks", "category": "lists", "question": "Which of them are trucks?", "answer": { "kind": "names" }, "sql": "SELECT name FROM assets WHERE type = 'Truck'", "followUpTo": "count" },
            { "id": "first", "category": "lists", "question": "Which Asset comes first by name?", "answer": { "kind": "exact" }, "sql": "SELECT min(name) FROM assets" }
            """);

        var outcome = await AskBench.RunAsync(Target, questions, new AskEndpoint(admin, _ => Task.CompletedTask).AskAsync, new AskPrices(1, 2), ollama: null, TextWriter.Null, CancellationToken);

        var result = JsonElement.Parse(outcome.Json);
        result.GetProperty("bench").GetString().ShouldBe("ask");
        outcome.Pass.ShouldBeTrue();
        var results = result.GetProperty("results");
        // The follow-up named the right trucks, but in prose without the final line, so it is wrong.
        Compact(results.GetProperty("accuracy")).ShouldBe("""{"questions":3,"correct":1,"accuracy":0.3333333333333333}""");
        Compact(results.GetProperty("byCategory").GetProperty("lists")).ShouldBe("""{"questions":2,"correct":0,"accuracy":0}""");
        // The third question hit the cap of one tool call and was stopped.
        results.GetProperty("finalLineMissing").GetInt32().ShouldBe(1);
        results.GetProperty("stopped").GetInt32().ShouldBe(1);
        Compact(results.GetProperty("toolCalls")).ShouldBe("""{"total":1,"valid":1,"validity":1}""");
        results.GetProperty("answerTimeMs").GetProperty("count").GetInt32().ShouldBe(3);
        // Two answers report usage: the first asked the model twice (200 prompt, 14 completion tokens), the second once (100, 7).
        Compact(results.GetProperty("tokensPerAnswer")).ShouldBe("""{"prompt":150,"completion":10.5,"answersWithUsage":2}""");
        results.GetProperty("usdPerAnswer").GetDouble().ShouldBe((150 * 1 + 10.5 * 2) / 1_000_000, 1e-12);
        results.GetProperty("model").GetProperty("name").GetString().ShouldBe(ModelId);
        results.GetProperty("data").GetProperty("frozen").GetBoolean().ShouldBeTrue();
        var answers = results.GetProperty("answers").EnumerateArray().ToList();
        Compact(answers[0].GetProperty("truth")).ShouldBe("""["2"]""");
        answers[0].GetProperty("given").GetString().ShouldBe("2");
        answers[2].GetProperty("failure").GetString()!.ShouldStartWith("422: ");
        result.GetProperty("environment").GetProperty("gitSha").ValueKind.ShouldNotBe(JsonValueKind.Undefined);
        // The follow-up was asked after the first question and the agent's own answer to it.
        var followUp = model.Requests.ElementAt(2).Messages.Skip(1).Select(message => (message.Role, message.Text)).ToList();
        followUp.Count.ShouldBe(3);
        followUp[0].Text.ShouldStartWith("How many Assets are in use?");
        followUp[0].Text.ShouldContain(AskGrader.Instruction(AskAnswerKind.Number));
        followUp[1].ShouldBe((ChatRole.Assistant, "There are two.\nANSWER: 2"));
        followUp[2].Text.ShouldStartWith("Which of them are trucks?");
        File.ReadAllText(outcome.Path).ShouldBe(outcome.Json);
    }

    [Fact]
    public async Task A_run_whose_Alerts_change_while_it_asks_fails_because_answers_and_truths_may_have_read_different_data()
    {
        string? asset = null, rule = null;
        var model = new ScriptedChatClient(async (_, _) =>
        {
            await InsertAlertAsync(rule!, asset!);
            return Answer("ANSWER: 1");
        });
        await using var stack = AskHosts.Start(Fixture, model);
        using var admin = await AdminClientAsync(stack.Api);
        asset = await CreateAsync(admin, "/assets", new { name = "Truck 7", type = "Truck" });
        rule = await CreateAsync(admin, "/alert-rules", Overheat(asset));
        var questions = Questions("""
            { "id": "count", "category": "counts", "question": "How many Assets are in use?", "answer": { "kind": "number" }, "sql": "SELECT count(*) FROM assets" }
            """);

        var outcome = await AskBench.RunAsync(Target, questions, new AskEndpoint(admin, _ => Task.CompletedTask).AskAsync, new AskPrices(0, 0), ollama: null, TextWriter.Null, CancellationToken);

        outcome.Pass.ShouldBeFalse();
        var data = JsonElement.Parse(outcome.Json).GetProperty("results").GetProperty("data");
        data.GetProperty("frozen").GetBoolean().ShouldBeFalse();
        data.GetProperty("before").GetString()!.ShouldEndWith("Alerts none");
        data.GetProperty("after").GetString()!.ShouldEndWith("Alerts Open 1");
    }

    // The result file is indented; compare its parts as compact JSON.
    private static string Compact(JsonElement element) => JsonSerializer.Serialize(element);

    private static AskQuestionFile Questions(string questions) =>
        AskQuestionFile.Parse(Encoding.UTF8.GetBytes($$"""{ "version": 1, "questions": [ {{questions}} ] }"""));
}
