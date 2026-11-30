using System.Globalization;
using System.Text;
using System.Text.Json;
using FieldTrack.Api.Ask;
using FieldTrack.Simulator;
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

        var outcome = await AskBench.RunAsync(Target, questions, await AnswererAsync(admin), baseline: null, new AskPrices(1, 2), ollama: null, replayMismatches: null, TextWriter.Null, CancellationToken);

        var result = JsonElement.Parse(outcome.Json);
        result.GetProperty("bench").GetString().ShouldBe("ask");
        outcome.Pass.ShouldBeTrue();
        // The settings that decide the score are in the result, read from the API that answered.
        Compact(result.GetProperty("parameters").GetProperty("answerer")).ShouldBe("""{"id":"agent","settings":{"enabled":true,"maxToolCalls":1,"timeLimitSeconds":120,"requestsPerMinute":6,"maxMessages":20,"maxMessageLength":4000}}""");
        var results = result.GetProperty("results");
        result.GetProperty("parameters").GetProperty("baseline").ValueKind.ShouldBe(JsonValueKind.Null);
        results.GetProperty("baseline").ValueKind.ShouldBe(JsonValueKind.Null);
        var agent = results.GetProperty("agent");
        // The follow-up named the right trucks, but in prose without the final line, so it is wrong.
        Compact(agent.GetProperty("accuracy")).ShouldBe("""{"questions":3,"correct":1,"accuracy":0.3333333333333333}""");
        Compact(agent.GetProperty("byCategory").GetProperty("lists")).ShouldBe("""{"questions":2,"correct":0,"accuracy":0}""");
        // The third question hit the cap of one tool call and was stopped.
        agent.GetProperty("finalLineMissing").GetInt32().ShouldBe(1);
        agent.GetProperty("stopped").GetInt32().ShouldBe(1);
        // Tool calls, tokens and $ cover the two answered questions; answer time covers all three.
        Compact(agent.GetProperty("toolCalls")).ShouldBe("""{"total":1,"valid":1,"validity":1,"answers":2}""");
        agent.GetProperty("answerTimeMs").GetProperty("count").GetInt32().ShouldBe(3);
        // Two answers report usage: the first asked the model twice (200 prompt, 14 completion tokens), the second once (100, 7).
        Compact(agent.GetProperty("tokensPerAnswer")).ShouldBe("""{"prompt":150,"completion":10.5,"answersWithUsage":2}""");
        agent.GetProperty("usdPerAnswer").GetProperty("usd").GetDouble().ShouldBe((150 * 1 + 10.5 * 2) / 1_000_000, 1e-12);
        agent.GetProperty("usdPerAnswer").GetProperty("answersWithUsage").GetInt32().ShouldBe(2);
        results.GetProperty("model").GetProperty("name").GetString().ShouldBe(ModelId);
        results.GetProperty("data").GetProperty("frozen").GetBoolean().ShouldBeTrue();
        var answers = results.GetProperty("answers").EnumerateArray().ToList();
        Compact(answers[0].GetProperty("truth")).ShouldBe("""["2"]""");
        answers[0].GetProperty("agent").GetProperty("given").GetString().ShouldBe("2");
        answers[2].GetProperty("agent").GetProperty("failure").GetString()!.ShouldStartWith("422: ");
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
    public async Task Asks_every_question_again_without_tools_and_reports_that_baseline_beside_the_agent()
    {
        var model = Replying(
            CallTool("list_assets"), Answer("ANSWER: 1"), Answer("I have no tools.\nANSWER: 5"),
            Answer("ANSWER: Truck 7"), Answer("ANSWER: none"));
        await using var stack = AskHosts.Start(Fixture, model);
        using var admin = await AdminClientAsync(stack.Api);
        await CreateAsync(admin, "/assets", new { name = "Truck 7", type = "Truck" });
        var questions = Questions("""
            { "id": "count", "category": "counts", "question": "How many Assets are in use?", "answer": { "kind": "number" }, "sql": "SELECT count(*) FROM assets" },
            { "id": "trucks", "category": "lists", "question": "Which of them are trucks?", "answer": { "kind": "names" }, "sql": "SELECT name FROM assets WHERE type = 'Truck'", "followUpTo": "count" }
            """);
        var endpoint = new AskEndpoint(admin, _ => Task.CompletedTask);

        var outcome = await AskBench.RunAsync(
            Target, questions, await endpoint.AnswererAsync(tools: true, CancellationToken), await endpoint.AnswererAsync(tools: false, CancellationToken),
            new AskPrices(0, 0), ollama: null, replayMismatches: null, TextWriter.Null, CancellationToken);

        var result = JsonElement.Parse(outcome.Json);
        Compact(result.GetProperty("parameters").GetProperty("baseline")).ShouldBe("""{"id":"no-tools","settings":{"enabled":true,"maxToolCalls":10,"timeLimitSeconds":120,"requestsPerMinute":6,"maxMessages":20,"maxMessageLength":4000}}""");
        var results = result.GetProperty("results");
        Compact(results.GetProperty("agent").GetProperty("accuracy")).ShouldBe("""{"questions":2,"correct":2,"accuracy":1}""");
        Compact(results.GetProperty("baseline").GetProperty("accuracy")).ShouldBe("""{"questions":2,"correct":0,"accuracy":0}""");
        Compact(results.GetProperty("baseline").GetProperty("toolCalls")).ShouldBe("""{"total":0,"valid":0,"validity":null,"answers":2}""");
        results.GetProperty("baseline").GetProperty("answerTimeMs").GetProperty("count").GetInt32().ShouldBe(2);
        // Each answer is graded against one truth, side by side.
        var first = results.GetProperty("answers")[0];
        Compact(first.GetProperty("truth")).ShouldBe("""["1"]""");
        first.GetProperty("agent").GetProperty("given").GetString().ShouldBe("1");
        first.GetProperty("baseline").GetProperty("given").GetString().ShouldBe("5");
        // The baseline was asked with no tools, and its follow-up came after its own earlier answer.
        var requests = model.Requests.ToList();
        (requests[2].Options?.Tools ?? []).ShouldBeEmpty();
        requests[4].Messages.Skip(1).Select(message => message.Text).ElementAt(1).ShouldBe("I have no tools.\nANSWER: 5");
        (requests[4].Options?.Tools ?? []).ShouldBeEmpty();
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

        var outcome = await AskBench.RunAsync(Target, questions, await AnswererAsync(admin), baseline: null, new AskPrices(0, 0), ollama: null, replayMismatches: null, TextWriter.Null, CancellationToken);

        outcome.Pass.ShouldBeFalse();
        var data = JsonElement.Parse(outcome.Json).GetProperty("results").GetProperty("data");
        data.GetProperty("frozen").GetBoolean().ShouldBeFalse();
        data.GetProperty("before").GetString()!.ShouldEndWith("Alerts none");
        data.GetProperty("after").GetString()!.ShouldEndWith("Alerts Open 1");
    }

    [Fact]
    public async Task Every_truth_is_taken_at_the_run_start_which_the_result_records_as_as_of()
    {
        await using var stack = AskHosts.Start(Fixture, Replying(Answer("ANSWER: 0"), Answer("ANSWER: 0")));
        using var admin = await AdminClientAsync(stack.Api);
        var questions = Questions("""
            { "id": "first", "category": "time", "question": "What time is it?", "answer": { "kind": "number" }, "sql": "SELECT extract(epoch FROM @as_of)" },
            { "id": "second", "category": "time", "question": "And now?", "answer": { "kind": "number" }, "sql": "SELECT extract(epoch FROM @as_of)" }
            """);

        var outcome = await AskBench.RunAsync(Target, questions, await AnswererAsync(admin), baseline: null, new AskPrices(0, 0), ollama: null, replayMismatches: null, TextWriter.Null, CancellationToken);

        var result = JsonElement.Parse(outcome.Json);
        var asOf = result.GetProperty("parameters").GetProperty("asOf").GetDateTimeOffset();
        var truths = result.GetProperty("results").GetProperty("answers").EnumerateArray()
            .Select(answer => double.Parse(answer.GetProperty("truth")[0].GetString()!, CultureInfo.InvariantCulture)).ToList();
        truths.ShouldAllBe(truth => Math.Abs(truth - (asOf.ToUnixTimeMilliseconds() / 1000.0)) < 0.001);
    }

    [Fact]
    public async Task A_run_refuses_to_start_while_Readings_were_received_in_the_last_150_seconds()
    {
        var model = Replying(Answer("ANSWER: 1"));
        await using var stack = AskHosts.Start(Fixture, model);
        using var admin = await AdminClientAsync(stack.Api);
        var asset = await CreateAsync(admin, "/assets", new { name = "Generator 1", type = "Generator" });
        var device = await CreateAsync(admin, "/devices", new { serialNumber = "GEN-1" });
        await using (var insert = _dataSource.CreateCommand("""
            INSERT INTO readings (device_id, boot, seq, asset_id, device_time, received_time, location)
            VALUES (@device, 1, 0, @asset, now() - interval '100 seconds', now() - interval '100 seconds', ST_SetSRID(ST_MakePoint(0, 0), 4326)::geography)
            """))
        {
            insert.Parameters.AddWithValue("device", Guid.Parse(device));
            insert.Parameters.AddWithValue("asset", Guid.Parse(asset));
            await insert.ExecuteNonQueryAsync(CancellationToken);
        }

        var questions = Questions("""
            { "id": "count", "category": "counts", "question": "How many Assets are in use?", "answer": { "kind": "number" }, "sql": "SELECT count(*) FROM assets" }
            """);

        var answerer = await AnswererAsync(admin);

        var refusal = await Should.ThrowAsync<SimulatorException>(
            () => AskBench.RunAsync(Target, questions, answerer, baseline: null, new AskPrices(0, 0), ollama: null, replayMismatches: null, TextWriter.Null, CancellationToken));
        refusal.Message.ShouldContain("not frozen");
        model.Requests.ShouldBeEmpty();
    }

    private static Task<AskAnswerer> AnswererAsync(HttpClient admin) => new AskEndpoint(admin, _ => Task.CompletedTask).AnswererAsync(tools: true, CancellationToken);

    // The result file is indented; compare its parts as compact JSON.
    private static string Compact(JsonElement element) => JsonSerializer.Serialize(element);

    private static AskQuestionFile Questions(string questions) =>
        AskQuestionFile.Parse(Encoding.UTF8.GetBytes($$"""{ "version": 1, "questions": [ {{questions}} ] }"""));
}
