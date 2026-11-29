using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;

namespace FieldTrack.Simulator.Bench;

/// <summary>What a hosted model charges, in US dollars per million tokens; a local model costs 0.</summary>
internal sealed record AskPrices(double UsdPerMillionPromptTokens, double UsdPerMillionCompletionTokens);

/// <summary>
/// <c>bench ask</c> (spec #182, #187): asks each question of a <see cref="AskQuestionFile"/> through an answerer (the real <c>POST /ask</c>),
/// computes its ground truth with the question's SQL just before asking, grades the answer (<see cref="AskGrader"/>) and writes accuracy
/// overall and by category, tool-call validity, answer time, tokens and cost per answer, and the model. A baseline answerer (the same
/// agent with no tools, #188) answers every question too, graded against the same truth and reported beside the agent.
/// <para>
/// The stack must be frozen: demo Assets, Asset Groups, Geofence and Alert Rules plus <c>bench seed-history</c> data, with nothing publishing, so the
/// answer and its truth read the same data. The run passes only if the Readings and Alerts are unchanged from its start to its end.
/// </para>
/// </summary>
internal static class AskBench
{
    /// <summary>The question file used unless <c>--questions</c> names another.</summary>
    public static readonly string DefaultQuestions = Path.Combine("bench", "ask", "questions.json");

    private const string DefaultOllama = "http://localhost:11434";

    // Where a recorded run's model listens; the compose API reaches it as http://host.docker.internal:5099/v1.
    private const string DefaultModelListen = "http://127.0.0.1:5099";

    private static readonly string DemoFleet = Path.Combine("src", "FieldTrack.Simulator", "fleets", "demo.json");

    // Longer than the 2 minutes after which an Asset counts as Offline in the question file's Asset Status question, with a margin.
    private static readonly TimeSpan _settle = TimeSpan.FromSeconds(150);

    /// <summary>The command line: signs in as the Admin at <paramref name="api"/> and runs the question file through its <c>POST /ask</c>.</summary>
    /// <exception cref="SimulatorException">An option is unusable, or Ask cannot answer.</exception>
    public static async Task<BenchOutcome> RunAsync(BenchTarget target, Options options, Uri api, CancellationToken cancellationToken)
    {
        var questions = AskQuestionFile.Load(options.Get("questions") ?? DefaultQuestions);
        var prices = new AskPrices(Price(options, "usd-per-million-prompt-tokens"), Price(options, "usd-per-million-completion-tokens"));
        var ollama = SimulatorCli.ApiAddress(options.Get("ollama") ?? DefaultOllama);
        var (email, password) = (SimulatorCli.Credential("email", "FIELDTRACK_ADMIN_EMAIL", options), SimulatorCli.Credential(null, "FIELDTRACK_ADMIN_PASSWORD", options));

        // The API's own time limit per question (Ask:TimeLimitSeconds) ends a slow answer; HttpClient's default 100 s would end it first.
        using var http = new HttpClient { BaseAddress = api, Timeout = TimeSpan.FromMinutes(30) };
        async Task SignInAsync(CancellationToken token) => await FieldTrackApi.SignInAsync(http, email, password, token);
        await SignInAsync(cancellationToken);
        var endpoint = new AskEndpoint(http, SignInAsync);
        if (options.Get("record") is not null || options.Get("replay") is not null)
        {
            return await RecordedAsync(target, options, questions, await FieldTrackApi.SignInAsync(http, email, password, cancellationToken), endpoint, ollama, cancellationToken);
        }

        Console.WriteLine($"Benchmark ask: {questions.Questions.Count} questions (version {questions.Version}).");
        var baseline = options.Get("baseline") switch
        {
            null or "true" => await endpoint.AnswererAsync(tools: false, cancellationToken),
            "false" => null,
            var other => throw new SimulatorException($"--baseline must be true or false, got '{other}'."),
        };
        return await RunAsync(target, questions, await endpoint.AnswererAsync(tools: true, cancellationToken), baseline, prices, ollama, replayMismatches: null, Console.Out, cancellationToken);
    }

    /// <summary>The text of the user's turn that asks <paramref name="question"/>: the question and how to end the answer.</summary>
    public static string Turn(AskQuestion question) => $"{question.Question}\n\n{AskGrader.Instruction(question.Expected.Kind)}";

    /// <summary>
    /// <c>--record</c> or <c>--replay</c> (#188): the agent alone, on a stack holding the demo fleet and <see cref="DemoSetup"/> and nothing
    /// else (no Readings, no Alerts), which this seeds, so a recording made on one fresh stack replays on another. The API's
    /// <c>Ask:Endpoint</c> must point at <c>--model-listen</c> plus <c>/v1</c>. Recording passes each request on to the model at
    /// <c>--ollama</c> and writes what it replied to the <c>--record</c> file; replaying asks only the recorded questions and passes only if
    /// nothing failed to replay, every answer is correct and every tool call valid, so a pull request that breaks a tool or the grader fails
    /// CI with no model.
    /// </summary>
    internal static async Task<BenchOutcome> RecordedAsync(
        BenchTarget target, Options options, AskQuestionFile questions, FieldTrackApi api, AskEndpoint endpoint, Uri ollama, CancellationToken cancellationToken)
    {
        var (record, replay) = (options.Get("record"), options.Get("replay"));
        if (record is not null && replay is not null)
        {
            throw new SimulatorException("Give --record or --replay, not both.");
        }

        await Seeder.SeedAsync(api, FleetFile.Load(options.Get("fleet") ?? DemoFleet), TextWriter.Null, cancellationToken);
        await DemoSetup.ApplyAsync(api, TextWriter.Null, cancellationToken);
        await using (var empty = target.Database.DataSource.CreateCommand("SELECT EXISTS (SELECT 1 FROM readings) OR EXISTS (SELECT 1 FROM alerts)"))
        {
            if ((bool)(await empty.ExecuteScalarAsync(cancellationToken))!)
            {
                throw new SimulatorException("A recorded run needs a stack with no Readings and no Alerts, so it replays on any fresh stack: start from an empty database.");
            }
        }

        var listen = ModelListen(options.Get("model-listen"), recording: record is not null);
        var recording = replay is null ? null : AskRecording.Load(replay);
        if (recording is not null)
        {
            questions = questions with { Questions = [.. questions.Questions.Where(question => recording.Questions.ContainsKey(question.Id))] };
            if (questions.Questions.Count != recording.Questions.Count || questions.Questions.Any(question => question.FollowUpTo is { } earlier && !recording.Questions.ContainsKey(earlier)))
            {
                throw new SimulatorException($"{replay} records a question the question file does not hold, or a follow-up without the question it follows.");
            }
        }

        Console.WriteLine($"Benchmark ask: {(recording is null ? "recording" : "replaying")} {questions.Questions.Count} questions (version {questions.Version}) at {listen}.");
        await using var model = recording is null
            ? await AskModelEndpoint.RecordAsync(listen, questions.Questions, ollama, cancellationToken)
            : await AskModelEndpoint.ReplayAsync(listen, questions.Questions, recording, cancellationToken);
        var outcome = await RunAsync(
            target, questions, await endpoint.AnswererAsync(tools: true, cancellationToken), baseline: null, new AskPrices(0, 0), ollama: null, replayMismatches: recording is null ? null : model.Mismatches,
            Console.Out, cancellationToken);
        model.Mismatches.ForEach(Console.WriteLine);
        if (record is not null)
        {
            model.Recording.Save(record);
            Console.WriteLine($"Recorded {model.Recording.Questions.Count} questions to {record}.");
        }

        return outcome;
    }

    /// <summary>
    /// Where the stand-in model listens: <c>--model-listen</c>, or loopback by default. Recording forwards every request to the model
    /// unauthenticated, so it listens on loopback only; a replay serves only recorded replies, and CI gives it every interface so the API
    /// container reaches it.
    /// </summary>
    /// <exception cref="SimulatorException">Not an http URL, or a recording asked to listen off loopback.</exception>
    internal static Uri ModelListen(string? listen, bool recording)
    {
        var address = Uri.TryCreate(listen ?? DefaultModelListen, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttp
            ? parsed
            : throw new SimulatorException($"--model-listen must be an http URL to listen on, such as {DefaultModelListen}.");
        return !recording || address.IsLoopback
            ? address
            : throw new SimulatorException($"--model-listen must be a loopback address when recording, which forwards to the model unauthenticated; got {address}.");
    }

    /// <summary>Asks every question of <paramref name="questions"/> through <paramref name="answerer"/>, grades the answers and writes the result file.</summary>
    /// <param name="target">The local stack whose database holds the ground truth.</param>
    /// <param name="questions">What to ask.</param>
    /// <param name="answerer">Answers a conversation: the real endpoint, or another answerer to compare with it.</param>
    /// <param name="baseline">Answers every question too, to compare with <paramref name="answerer"/>: the agent without tools; null for none.</param>
    /// <param name="prices">What the model charges.</param>
    /// <param name="ollama">An Ollama server to read the model's quantization and sampling settings from; null when the model is not served by Ollama.</param>
    /// <param name="replayMismatches">
    /// For a replayed run, why replies could not be replayed, filled while it runs: the run then passes only if there are none, every answer
    /// of <paramref name="answerer"/> is correct and every tool call valid. Null for a run with a real model.
    /// </param>
    /// <param name="log">One line per question.</param>
    /// <param name="cancellationToken">Stops the run.</param>
    /// <exception cref="SimulatorException">A question's SQL does not give a usable ground truth, or <paramref name="answerer"/> cannot answer.</exception>
    public static async Task<BenchOutcome> RunAsync(
        BenchTarget target,
        AskQuestionFile questions,
        AskAnswerer answerer,
        AskAnswerer? baseline,
        AskPrices prices,
        Uri? ollama,
        IReadOnlyList<string>? replayMismatches,
        TextWriter log,
        CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        var dataSource = target.Database.DataSource;
        var before = await DataStateAsync(dataSource, cancellationToken);
        await using (var newest = dataSource.CreateCommand("SELECT max(received_time) FROM readings"))
        {
            // Truths are taken at the start but the agent reads the clock as it answers, so an Asset whose silence crosses the
            // 2 minutes of the Offline Asset Status question mid-run would be graded against a stale truth.
            if (await newest.ExecuteScalarAsync(cancellationToken) is DateTime last && started - new DateTimeOffset(last) < _settle)
            {
                throw new SimulatorException(
                    $"A Reading was received {(started - new DateTimeOffset(last)).TotalSeconds:0} s ago; the stack is not frozen yet. Wait until nothing has been received for {_settle.TotalSeconds:0} s.");
            }
        }

        var agent = new Answering(answerer);
        var withoutTools = baseline is null ? null : new Answering(baseline);
        Answering[] answerings = withoutTools is null ? [agent] : [agent, withoutTools];
        var truths = new List<IReadOnlyList<string>>();

        foreach (var (question, index) in questions.Questions.Select((question, index) => (question, index)))
        {
            // Just before asking, so the answer and its truth read the same data; "now" is the run's start for every question.
            var truth = await TruthAsync(dataSource, question, started, cancellationToken);
            truths.Add(truth);
            foreach (var answering in answerings)
            {
                var reply = await answering.AskAsync(question, truth, cancellationToken);
                await log.WriteLineAsync(
                    $"[{index + 1}/{questions.Questions.Count}] {question.Id} ({answering.Answerer.Id}): {(answering.Graded[^1].Verdict.Correct ? "correct" : "wrong")}"
                    + $"{(reply.Failure is null ? string.Empty : $" ({reply.Failure})")}, {reply.ElapsedMs / 1000:0.0} s, {reply.ToolCalls.Count} tool calls");
            }
        }

        var after = await DataStateAsync(dataSource, cancellationToken);
        var models = answerings.SelectMany(answering => answering.Graded).Select(answer => answer.Reply.Model).OfType<string>().Distinct().ToList();
        return await target.WriteResultAsync(
            "ask",
            started,
            new
            {
                questionsVersion = questions.Version,
                questionsSha256 = questions.Sha256,
                questions = questions.Questions.Count,
                asOf = started,
                answerer = new { answerer.Id, answerer.Settings },
                baseline = baseline is null ? null : new { baseline.Id, baseline.Settings },
                prices,
                finalLinePrefix = AskGrader.FinalLinePrefix,
            },
            new
            {
                model = new
                {
                    name = models.Count == 0 ? null : string.Join(", ", models),
                    ollama = ollama is null || models.Count != 1 ? null : await OllamaAsync(ollama, models[0], cancellationToken),
                },
                gpu = await GpuAsync(cancellationToken),
                agent = Summary(agent.Graded, prices),
                baseline = withoutTools is null ? null : Summary(withoutTools.Graded, prices),
                replayMismatches,
                data = new { frozen = before == after, before, after },
                answers = questions.Questions.Select((question, index) => new
                {
                    question.Id,
                    question.Category,
                    question.Question,
                    kind = question.Expected.Kind,
                    question.Expected.Tolerance,
                    question.FollowUpTo,
                    truth = truths[index],
                    agent = Answer(agent.Graded[index]),
                    baseline = withoutTools is null ? null : Answer(withoutTools.Graded[index]),
                }),
            },
            pass: before == after && (replayMismatches is null || (replayMismatches.Count == 0 && agent.Graded.All(answer => answer.Verdict.Correct && answer.Reply.ToolCalls.All(call => call.Ok)))),
            cancellationToken);
    }

    /// <summary>One question with what an answerer replied and the grader's verdict.</summary>
    private sealed record GradedAnswer(AskQuestion Question, AskReply Reply, AskVerdict Verdict);

    /// <summary>One answerer's run through the questions: its own conversations, for follow-ups, and its graded answers.</summary>
    private sealed class Answering(AskAnswerer answerer)
    {
        private readonly Dictionary<string, List<AskTurn>> _conversations = [];

        public AskAnswerer Answerer => answerer;

        public List<GradedAnswer> Graded { get; } = [];

        // A follow-up comes after the question it follows and this answerer's own answer to it.
        public async Task<AskReply> AskAsync(AskQuestion question, IReadOnlyList<string> truth, CancellationToken cancellationToken)
        {
            List<AskTurn> conversation =
            [
                .. question.FollowUpTo is null ? [] : _conversations[question.FollowUpTo],
                new("User", Turn(question)),
            ];
            var reply = await answerer.AskAsync(conversation, cancellationToken);
            var verdict = reply.Answer is null ? new AskVerdict(false, false, null) : AskGrader.Grade(question.Expected, truth, reply.Answer);
            _conversations[question.Id] = [.. conversation, new("Assistant", reply.Answer ?? reply.Failure!)];
            Graded.Add(new GradedAnswer(question, reply, verdict));
            return reply;
        }
    }

    private static object Answer(GradedAnswer answer) => new
    {
        answer.Verdict.Correct,
        answer.Verdict.FinalLine,
        answer.Verdict.Given,
        answer.Reply.Answer,
        answer.Reply.Failure,
        answer.Reply.ElapsedMs,
        answer.Reply.PromptTokens,
        answer.Reply.CompletionTokens,
        answer.Reply.ToolCalls,
    };

    private static object Summary(List<GradedAnswer> graded, AskPrices prices)
    {
        var calls = graded.SelectMany(answer => answer.Reply.ToolCalls).ToList();
        var used = graded.Where(answer => answer.Reply.PromptTokens is not null).Select(answer => answer.Reply).ToList();
        double? promptTokens = used.Count == 0 ? null : used.Average(reply => (double)reply.PromptTokens!);
        double? completionTokens = used.Count == 0 ? null : used.Average(reply => (double)(reply.CompletionTokens ?? 0));
        return new
        {
            accuracy = Accuracy(graded),
            byCategory = graded.GroupBy(answer => answer.Question.Category).ToDictionary(group => group.Key, group => Accuracy([.. group])),
            // Answers without the final line, graded wrong; a stopped question has no answer at all.
            finalLineMissing = graded.Count(answer => answer.Reply.Answer is not null && !answer.Verdict.FinalLine),
            stopped = graded.Count(answer => answer.Reply.Failure is not null),
            // Each metric names the answers it covers: stopped questions carry no trace and no usage, so tool calls, tokens and $ cover
            // answered questions only (and miss the costliest ones), while answer time covers every question asked.
            // A call is valid when its arguments fit the tool's schema and it returned without error (spec #182).
            toolCalls = new
            {
                total = calls.Count,
                valid = calls.Count(call => call.Ok),
                validity = calls.Count == 0 ? (double?)null : (double)calls.Count(call => call.Ok) / calls.Count,
                answers = graded.Count(answer => answer.Reply.Answer is not null),
            },
            answerTimeMs = LatencySummary.Of([.. graded.Select(answer => answer.Reply.ElapsedMs)]),
            tokensPerAnswer = new { prompt = promptTokens, completion = completionTokens, answersWithUsage = used.Count },
            usdPerAnswer = new
            {
                usd = promptTokens is null ? (double?)null
                    : ((promptTokens.Value * prices.UsdPerMillionPromptTokens) + (completionTokens!.Value * prices.UsdPerMillionCompletionTokens)) / 1_000_000,
                answersWithUsage = used.Count,
            },
        };
    }

    private static object Accuracy(IReadOnlyList<GradedAnswer> answers) =>
        new { questions = answers.Count, correct = answers.Count(answer => answer.Verdict.Correct), accuracy = (double)answers.Count(answer => answer.Verdict.Correct) / answers.Count };

    /// <summary>
    /// The first column of every row <paramref name="question"/>'s SQL returns, as invariant text, read in a read-only transaction with
    /// <c>@as_of</c> bound to <paramref name="asOf"/>, so a recorded run's truths can be computed again (#188).
    /// </summary>
    private static async Task<List<string>> TruthAsync(NpgsqlDataSource dataSource, AskQuestion question, DateTimeOffset asOf, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // Rolled back on dispose; read-only so a question file can never change the data it grades.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
        {
            await readOnly.ExecuteNonQueryAsync(cancellationToken);
        }

        var values = new List<string>();
        await using (var command = new NpgsqlCommand(question.Sql, connection, transaction) { Parameters = { new("as_of", asOf) } })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                values.Add(reader.IsDBNull(0)
                    ? throw new SimulatorException($"Question '{question.Id}': its SQL returned NULL, so it has no ground truth on this data.")
                    : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!);
            }
        }

        if (question.Expected.Kind != AskAnswerKind.Names && values.Count != 1)
        {
            throw new SimulatorException($"Question '{question.Id}': its SQL returned {values.Count} rows; a number or an exact value needs exactly one.");
        }

        return question.Expected.Kind == AskAnswerKind.Number && !double.TryParse(values[0], CultureInfo.InvariantCulture, out _)
            ? throw new SimulatorException($"Question '{question.Id}': its SQL returned '{values[0]}', not a number.")
            : values;
    }

    // What the questions read; a change during the run means some truth and its answer may have read different data.
    private static async Task<string> DataStateAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT (SELECT count(*) FROM readings) || ' Readings, last received ' || coalesce((SELECT max(received_time) FROM readings)::text, 'never')
                || '; Alerts ' || coalesce((SELECT string_agg(status || ' ' || n, ', ' ORDER BY status) FROM (SELECT status, count(*) AS n FROM alerts GROUP BY status) s), 'none')
            """);
        return (string)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>What Ollama says about the model it served: these change a small model's accuracy as much as the model does.</summary>
    /// <param name="Version">The Ollama server's version, which sets the default context length when nothing else does.</param>
    /// <param name="Quantization">The weights' quantization, such as Q4_K_M.</param>
    /// <param name="Parameters">The model's sampling parameters (temperature, top_k, top_p...), which apply since Ask sends none.</param>
    /// <param name="ContextLength">The context length (num_ctx) the loaded model runs with; null when the server does not report it (before Ollama 0.11).</param>
    private sealed record OllamaModel(string? Version, string? Quantization, string? Parameters, long? ContextLength);

    // Another provider does not say, and the fields stay null.
    private static async Task<OllamaModel?> OllamaAsync(Uri ollama, string model, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { BaseAddress = ollama, Timeout = TimeSpan.FromSeconds(10) };
        async Task<JsonElement?> ReadAsync(Func<Task<HttpResponseMessage>> send)
        {
            try
            {
                using var response = await send();
                return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken) : null;
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
            {
                return null;
            }
        }

        static string? Text(JsonElement? element, params string[] path) =>
            path.Aggregate(element, (at, name) => at is { ValueKind: JsonValueKind.Object } found && found.TryGetProperty(name, out var next) ? next : null)?.ToString();

        var show = await ReadAsync(() => http.PostAsJsonAsync("api/show", new { model }, cancellationToken));
        // Still loaded just after the run (Ollama keeps a model for 5 minutes).
        var running = await ReadAsync(() => http.GetAsync("api/ps", cancellationToken));
        var loaded = running is { } ps && ps.TryGetProperty("models", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().FirstOrDefault(entry => Text(entry, "name") == model)
            : default;
        var version = Text(await ReadAsync(() => http.GetAsync("api/version", cancellationToken)), "version");
        return show is null && version is null
            ? null
            : new OllamaModel(version, Text(show, "details", "quantization_level"), Text(show, "parameters"),
                long.TryParse(Text(loaded, "context_length"), out var contextLength) ? contextLength : null);
    }

    // A local model's speed depends on the GPU far more than on the CPU the environment block records.
    private static async Task<string?> GpuAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await Shell.RunAsync("nvidia-smi", cancellationToken, "--query-gpu=name,memory.total,driver_version", "--format=csv,noheader");
        }
        catch (SimulatorException)
        {
            return null;
        }
    }

    private static double Price(Options options, string name) => options.GetNumber(name) switch
    {
        null => 0,
        { } price when double.IsFinite(price) && price >= 0 => price,
        { } price => throw new SimulatorException($"--{name} must be a price of 0 or more, got {price}."),
    };
}
