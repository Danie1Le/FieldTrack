using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace FieldTrack.Simulator.Bench;

/// <summary>
/// The model behind Ask during a recorded <c>bench ask</c> run (#188): an OpenAI-compatible chat completions endpoint that the API's
/// <c>Ask:Endpoint</c> points at. Recording, it passes each request on to the real model and keeps the reply with the tool results the
/// request carried. Replaying, it answers from the recording instead, once it has checked that the tools returned what they returned when
/// it was made; a reply it cannot replay is an answer without the final line, so the question is graded wrong.
/// </summary>
internal sealed class AskModelEndpoint : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly Dictionary<string, string> _questionIds;
    private readonly HttpClient? _model;

    private AskModelEndpoint(WebApplication app, Dictionary<string, string> questionIds, AskRecording recording, HttpClient? model)
    {
        _app = app;
        _questionIds = questionIds;
        Recording = recording;
        _model = model;
    }

    /// <summary>What was recorded so far, or what is replayed.</summary>
    public AskRecording Recording { get; }

    /// <summary>Why replies could not be replayed, one line each; empty when every one was.</summary>
    public List<string> Mismatches { get; } = [];

    /// <summary>Where the endpoint listens; the API's <c>Ask:Endpoint</c> is this plus <c>/v1</c>.</summary>
    public Uri Address => new(_app.Urls.First());

    /// <summary>Starts recording the replies of the model at <paramref name="model"/> (an OpenAI-compatible API's base, such as Ollama's).</summary>
    public static Task<AskModelEndpoint> RecordAsync(Uri listen, IEnumerable<AskQuestion> questions, Uri model, CancellationToken cancellationToken) =>
        StartAsync(listen, questions, new AskRecording([]), new HttpClient { BaseAddress = model, Timeout = TimeSpan.FromMinutes(10) }, cancellationToken);

    /// <summary>Starts replaying <paramref name="recording"/>.</summary>
    public static Task<AskModelEndpoint> ReplayAsync(Uri listen, IEnumerable<AskQuestion> questions, AskRecording recording, CancellationToken cancellationToken) =>
        StartAsync(listen, questions, recording, model: null, cancellationToken);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _model?.Dispose();
    }

    private static async Task<AskModelEndpoint> StartAsync(
        Uri listen, IEnumerable<AskQuestion> questions, AskRecording recording, HttpClient? model, CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(listen.ToString());
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var endpoint = new AskModelEndpoint(app, questions.ToDictionary(AskBench.Turn, question => question.Id), recording, model);
        app.MapPost("/v1/chat/completions", async context =>
        {
            var request = (JsonObject)(await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted))!;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync((await endpoint.ReplyAsync(request, context.RequestAborted)).ToJsonString(), context.RequestAborted);
        });
        await app.StartAsync(cancellationToken);
        return endpoint;
    }

    private async Task<JsonObject> ReplyAsync(JsonObject request, CancellationToken cancellationToken)
    {
        // The agent asks once per step of a question: the conversation ends with the question, then one assistant message per earlier
        // step, each followed by its tool results.
        var messages = (request["messages"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var asked = messages.FindLastIndex(message => (string?)message["role"] == "user");
        var question = asked < 0 ? null : _questionIds.GetValueOrDefault(Text(messages[asked]));
        var step = messages.Skip(asked).Count(message => (string?)message["role"] == "assistant");
        List<string> toolResults = [.. messages.Skip(asked).Where(message => (string?)message["role"] == "tool").Select(Text)];

        if (_model is not null)
        {
            using var response = await _model.PostAsJsonAsync("v1/chat/completions", request, cancellationToken);
            var completion = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonObject>(cancellationToken))!;
            if (question is not null)
            {
                Recording.Questions.TryAdd(question, []);
                Recording.Questions[question].Add(new AskRecordedStep(toolResults, completion["choices"]![0]!["message"]!.DeepClone().AsObject()));
            }

            return completion;
        }

        var steps = question is null ? null : Recording.Questions.GetValueOrDefault(question);
        var mismatch = asked < 0 ? "a request with no question (no user message)"
            : steps is null ? "a question the recording does not hold"
            : step >= steps.Count ? $"{question} asked the model more often than recorded"
            : !AskRecording.SameToolResults(steps[step].ToolResults, toolResults) ? $"{question}: the tool results before reply {step + 1} differ from the recording: {string.Join(" | ", toolResults)}"
            : null;
        if (mismatch is not null)
        {
            Mismatches.Add(mismatch);
        }

        var reply = mismatch is null ? steps![step].Reply.DeepClone() : new JsonObject { ["role"] = "assistant", ["content"] = $"Replay mismatch: {mismatch}" };
        return new JsonObject
        {
            ["id"] = $"replay-{step}",
            ["object"] = "chat.completion",
            ["created"] = 0,
            ["model"] = request["model"]?.DeepClone(),
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0,
                ["message"] = reply,
                ["finish_reason"] = reply["tool_calls"] is JsonArray { Count: > 0 } ? "tool_calls" : "stop",
            }),
            ["usage"] = new JsonObject { ["prompt_tokens"] = 0, ["completion_tokens"] = 0, ["total_tokens"] = 0 },
        };
    }

    // A message's content is a string, or a list of parts whose text parts make it up.
    private static string Text(JsonObject message) => message["content"] switch
    {
        JsonArray parts => string.Concat(parts.Select(part => (string?)part?["text"])),
        var content => (string?)content ?? string.Empty,
    };
}
