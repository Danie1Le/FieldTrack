using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FieldTrack.Api.Ask;
using FieldTrack.Simulator;
using FieldTrack.Simulator.Bench;
using Npgsql;

namespace FieldTrack.IntegrationTests;

/// <summary>
/// The CI replay (#188): the model replies of a recorded <c>bench ask</c> run, replayed through the real Ask endpoint, MCP server, API and
/// grader, with the API's real OpenAI-compatible client talking to <see cref="AskModelEndpoint"/> instead of a model.
/// </summary>
public sealed class AskReplayTests(FieldTrackFixture fixture) : IntegrationTest(fixture), IDisposable
{
    // Copied next to the tests from bench/ask and the simulator's fleets.
    private static readonly string QuestionFile = Path.Combine(AppContext.BaseDirectory, "bench-ask", "questions.json");
    private static readonly string CommittedRecording = Path.Combine(AppContext.BaseDirectory, "bench-ask", "replay.json");
    private static readonly string DemoFleet = Path.Combine(AppContext.BaseDirectory, "fleets", "demo.json");

    private readonly string _directory = Directory.CreateTempSubdirectory("fieldtrack-askreplay-").FullName;
    private readonly NpgsqlDataSource _dataSource = NpgsqlDataSource.Create(fixture.DatabaseConnectionString);

    private BenchTarget Target => new(
        Fixture.BrokerHost, Fixture.BrokerPort, new BenchDatabase(_dataSource), Path.Combine(_directory, "state.json"), Path.Combine(_directory, "results"), "no-such-compose-project");

    public void Dispose()
    {
        _dataSource.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task The_committed_recording_replays_on_a_fresh_stack_with_every_answer_correct()
    {
        var outcome = await RunAsync("--replay", CommittedRecording);

        var results = JsonElement.Parse(outcome.Json).GetProperty("results");
        outcome.Pass.ShouldBeTrue(outcome.Json);
        var agent = results.GetProperty("agent");
        agent.GetProperty("accuracy").GetProperty("accuracy").GetDouble().ShouldBe(1);
        agent.GetProperty("accuracy").GetProperty("questions").GetInt32().ShouldBe(AskRecording.Load(CommittedRecording).Questions.Count);
        agent.GetProperty("toolCalls").GetProperty("validity").GetDouble().ShouldBe(1);
        results.GetProperty("baseline").ValueKind.ShouldBe(JsonValueKind.Null);
        results.GetProperty("replayMismatches").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task A_tool_that_returns_something_else_than_when_recorded_fails_the_replay()
    {
        var recording = AskRecording.Load(CommittedRecording);
        var (question, steps) = recording.Questions.First(entry => entry.Value.Any(step => step.ToolResults.Count > 0));
        var step = steps.First(step => step.ToolResults.Count > 0);
        step.ToolResults[0] = step.ToolResults[0].Replace("\"name\":\"", "\"name\":\"Old ", StringComparison.Ordinal);
        var changed = Path.Combine(_directory, "changed.json");
        recording.Save(changed);

        var outcome = await RunAsync("--replay", changed);

        outcome.Pass.ShouldBeFalse();
        var answer = JsonElement.Parse(outcome.Json).GetProperty("results").GetProperty("answers").EnumerateArray()
            .Single(answer => answer.GetProperty("id").GetString() == question).GetProperty("agent");
        answer.GetProperty("correct").GetBoolean().ShouldBeFalse();
        answer.GetProperty("answer").GetString()!.ShouldStartWith($"Replay mismatch: {question}: the tool results");
        // The result file says why, for whoever reads the CI artifact.
        JsonElement.Parse(outcome.Json).GetProperty("results").GetProperty("replayMismatches").EnumerateArray().ShouldHaveSingleItem()
            .GetString()!.ShouldStartWith($"{question}: the tool results");
    }

    [Theory]
    [InlineData("""{ "model": "replay", "messages": [{ "role": "system", "content": "You are Ask FieldTrack." }] }""")]
    [InlineData("""{ "model": "replay" }""")]
    public async Task A_model_request_without_a_question_is_a_replay_mismatch_not_a_server_error(string request)
    {
        await using var model = await AskModelEndpoint.ReplayAsync(
            new Uri($"http://127.0.0.1:{FreePort()}"), AskQuestionFile.Load(QuestionFile).Questions, AskRecording.Load(CommittedRecording), CancellationToken);
        using var http = new HttpClient { BaseAddress = model.Address };

        using var response = await http.PostAsync("v1/chat/completions", new StringContent(request, Encoding.UTF8, "application/json"), CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(CancellationToken)).ShouldContain("Replay mismatch: a request with no question");
        model.Mismatches.ShouldHaveSingleItem().ShouldStartWith("a request with no question");
    }

    [Fact]
    public async Task Recording_keeps_each_model_reply_with_the_tool_results_the_agent_sent_before_it()
    {
        // The model recorded here is itself a replay of the committed recording.
        var committed = AskRecording.Load(CommittedRecording);
        var file = AskQuestionFile.Load(QuestionFile);
        // Recording asks every question it is given, so only those the stack can answer: the recorded ones.
        var questions = file with { Questions = [.. file.Questions.Where(question => committed.Questions.ContainsKey(question.Id))] };
        await using var model = await AskModelEndpoint.ReplayAsync(new Uri($"http://127.0.0.1:{FreePort()}"), questions.Questions, committed, CancellationToken);
        var recorded = Path.Combine(_directory, "recorded.json");

        await RunAsync("--record", recorded, questions, ("ollama", model.Address.ToString()));

        var recording = AskRecording.Load(recorded);
        recording.Questions.Keys.ShouldBe(committed.Questions.Keys);
        foreach (var (question, steps) in committed.Questions)
        {
            recording.Questions[question].Count.ShouldBe(steps.Count);
            foreach (var (step, again) in steps.Zip(recording.Questions[question]))
            {
                AskRecording.SameToolResults(step.ToolResults, again.ToolResults).ShouldBeTrue();
                again.Reply.ToJsonString().ShouldBe(step.Reply.ToJsonString());
            }
        }
    }

    // Runs bench ask's recorded mode as the command line does, against the API with its real model client pointed at the bench.
    private async Task<BenchOutcome> RunAsync(string mode, string file, AskQuestionFile? questions = null, params (string Name, string Value)[] more)
    {
        var port = FreePort();
        await using var stack = AskHosts.Start(Fixture, model: null, (AskOptions.EndpointKey, $"http://127.0.0.1:{port}/v1"));
        var http = stack.Api.CreateClient();
        var api = await FieldTrackApi.SignInAsync(http, FieldTrackApiFactory.AdminEmail, FieldTrackApiFactory.AdminPassword, CancellationToken);
        var options = Options.Parse([
            $"--{mode.TrimStart('-')}", file, "--model-listen", $"http://127.0.0.1:{port}", "--fleet", DemoFleet,
            .. more.SelectMany(option => new[] { $"--{option.Name}", option.Value }),
        ]);

        return await AskBench.RecordedAsync(
            Target, options, questions ?? AskQuestionFile.Load(QuestionFile), api, new AskEndpoint(http, _ => Task.CompletedTask),
            SimulatorCli.ApiAddress(options.Get("ollama") ?? "http://localhost:11434"), CancellationToken);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
