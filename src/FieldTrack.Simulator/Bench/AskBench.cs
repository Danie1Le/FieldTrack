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
/// overall and by category, tool-call validity, answer time, tokens and cost per answer, and the model.
/// <para>
/// The stack must be frozen: demo Assets, Geofence and Alert Rules plus <c>bench seed-history</c> data, with nothing publishing, so the
/// answer and its truth read the same data. The run passes only if the Readings and Alerts are unchanged from its start to its end.
/// </para>
/// </summary>
internal static class AskBench
{
    /// <summary>The question file used unless <c>--questions</c> names another.</summary>
    public static readonly string DefaultQuestions = Path.Combine("bench", "ask", "questions.json");

    private const string DefaultOllama = "http://localhost:11434";

    // Longer than the 2 minutes of the question file's silence question, with a margin.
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
        Console.WriteLine($"Benchmark ask: {questions.Questions.Count} questions (version {questions.Version}).");
        var answerer = await new AskEndpoint(http, SignInAsync).AnswererAsync(cancellationToken);
        return await RunAsync(target, questions, answerer, prices, ollama, Console.Out, cancellationToken);
    }

    /// <summary>Asks every question of <paramref name="questions"/> through <paramref name="answerer"/>, grades the answers and writes the result file.</summary>
    /// <param name="target">The local stack whose database holds the ground truth.</param>
    /// <param name="questions">What to ask.</param>
    /// <param name="answerer">Answers a conversation: the real endpoint, or another answerer to compare with it.</param>
    /// <param name="prices">What the model charges.</param>
    /// <param name="ollama">An Ollama server to read the model's quantization and sampling settings from; null when the model is not served by Ollama.</param>
    /// <param name="log">One line per question.</param>
    /// <param name="cancellationToken">Stops the run.</param>
    /// <exception cref="SimulatorException">A question's SQL does not give a usable ground truth, or <paramref name="answerer"/> cannot answer.</exception>
    public static async Task<BenchOutcome> RunAsync(
        BenchTarget target,
        AskQuestionFile questions,
        AskAnswerer answerer,
        AskPrices prices,
        Uri? ollama,
        TextWriter log,
        CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        var dataSource = target.Database.DataSource;
        var before = await DataStateAsync(dataSource, cancellationToken);
        await using (var newest = dataSource.CreateCommand("SELECT max(received_time) FROM readings"))
        {
            // Truths are taken at the start but the agent reads the clock as it answers, so an Asset whose silence crosses the
            // 2 minutes of the silence question mid-run would be graded against a stale truth.
            if (await newest.ExecuteScalarAsync(cancellationToken) is DateTime last && started - new DateTimeOffset(last) < _settle)
            {
                throw new SimulatorException(
                    $"A Reading was received {(started - new DateTimeOffset(last)).TotalSeconds:0} s ago; the stack is not frozen yet. Wait until nothing has been received for {_settle.TotalSeconds:0} s.");
            }
        }

        var conversations = new Dictionary<string, List<AskTurn>>();
        var graded = new List<GradedAnswer>();

        foreach (var (question, index) in questions.Questions.Select((question, index) => (question, index)))
        {
            // Just before asking, so the answer and its truth read the same data; "now" is the run's start for every question.
            var truth = await TruthAsync(dataSource, question, started, cancellationToken);
            List<AskTurn> conversation =
            [
                .. question.FollowUpTo is null ? [] : conversations[question.FollowUpTo],
                new("User", $"{question.Question}\n\n{AskGrader.Instruction(question.Expected.Kind)}"),
            ];
            var reply = await answerer.AskAsync(conversation, cancellationToken);
            var verdict = reply.Answer is null ? new AskVerdict(false, false, null) : AskGrader.Grade(question.Expected, truth, reply.Answer);
            conversations[question.Id] = [.. conversation, new("Assistant", reply.Answer ?? reply.Failure!)];
            graded.Add(new GradedAnswer(question, truth, reply, verdict));
            await log.WriteLineAsync(
                $"[{index + 1}/{questions.Questions.Count}] {question.Id}: {(verdict.Correct ? "correct" : "wrong")}{(reply.Failure is null ? string.Empty : $" ({reply.Failure})")}, "
                + $"{reply.ElapsedMs / 1000:0.0} s, {reply.ToolCalls.Count} tool calls");
        }

        var after = await DataStateAsync(dataSource, cancellationToken);
        var models = graded.Select(answer => answer.Reply.Model).OfType<string>().Distinct().ToList();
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
                prices,
                finalLinePrefix = AskGrader.FinalLinePrefix,
            },
            Results(graded, prices, models, ollama is null || models.Count != 1 ? null : await OllamaAsync(ollama, models[0], cancellationToken), await GpuAsync(cancellationToken), before, after),
            pass: before == after,
            cancellationToken);
    }

    /// <summary>One question with its ground truth, what the agent replied and the grader's verdict.</summary>
    private sealed record GradedAnswer(AskQuestion Question, IReadOnlyList<string> Truth, AskReply Reply, AskVerdict Verdict);

    private static object Results(
        List<GradedAnswer> graded, AskPrices prices, List<string> models, OllamaModel? ollama, string? gpu, string before, string after)
    {
        var calls = graded.SelectMany(answer => answer.Reply.ToolCalls).ToList();
        var used = graded.Where(answer => answer.Reply.PromptTokens is not null).Select(answer => answer.Reply).ToList();
        double? promptTokens = used.Count == 0 ? null : used.Average(reply => (double)reply.PromptTokens!);
        double? completionTokens = used.Count == 0 ? null : used.Average(reply => (double)(reply.CompletionTokens ?? 0));
        return new
        {
            model = new { name = models.Count == 0 ? null : string.Join(", ", models), ollama },
            gpu,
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
            data = new { frozen = before == after, before, after },
            answers = graded.Select(answer => new
            {
                answer.Question.Id,
                answer.Question.Category,
                answer.Question.Question,
                kind = answer.Question.Expected.Kind,
                answer.Question.Expected.Tolerance,
                answer.Question.FollowUpTo,
                truth = answer.Truth,
                answer.Verdict.Correct,
                answer.Verdict.FinalLine,
                answer.Verdict.Given,
                answer.Reply.Answer,
                answer.Reply.Failure,
                answer.Reply.ElapsedMs,
                answer.Reply.PromptTokens,
                answer.Reply.CompletionTokens,
                answer.Reply.ToolCalls,
            }),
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
