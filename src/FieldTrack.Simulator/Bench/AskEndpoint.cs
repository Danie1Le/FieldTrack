using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace FieldTrack.Simulator.Bench;

/// <summary>One message of a conversation sent to Ask: <c>User</c> or <c>Assistant</c>, as the API names them.</summary>
internal sealed record AskTurn(string Role, string Content);

/// <summary>One tool call the agent made: whether it returned without error (schema-valid arguments, no tool error).</summary>
internal sealed record AskToolCall(string Name, bool Ok, string? Error);

/// <summary>What answering one question gave back.</summary>
/// <param name="Answer">The agent's answer; null when it was stopped (<paramref name="Failure"/>).</param>
/// <param name="ToolCalls">Its tool calls, in order; empty when it was stopped, since a refusal carries no trace.</param>
/// <param name="Model">The model that answered, as its provider names it.</param>
/// <param name="PromptTokens">Prompt tokens over the agent loop; null when the provider reports none.</param>
/// <param name="CompletionTokens">Completion tokens over the agent loop.</param>
/// <param name="ElapsedMs">From sending the question to the reply.</param>
/// <param name="Failure">Why the agent was stopped without an answer (tool call cap, time limit); null when it answered.</param>
internal sealed record AskReply(
    string? Answer, IReadOnlyList<AskToolCall> ToolCalls, string? Model, long? PromptTokens, long? CompletionTokens, double ElapsedMs, string? Failure);

/// <summary>What answers the questions of a <c>bench ask</c> run, so two results are told apart by more than their numbers (#188's no-tools baseline).</summary>
/// <param name="Id">Names the answerer in the result, such as <c>agent</c> for the real <c>POST /ask</c>.</param>
/// <param name="Settings">Its settings that decide the score (tool call cap, time limit), recorded in the result.</param>
/// <param name="AskAsync">Answers a conversation.</param>
internal sealed record AskAnswerer(string Id, object? Settings, Func<IReadOnlyList<AskTurn>, CancellationToken, Task<AskReply>> AskAsync);

/// <summary>
/// Asks FieldTrack through the real <c>POST /ask</c> (spec #182), signed in on <paramref name="http"/>. A stopped question (the tool call
/// cap or the time limit) is a wrong answer to grade; anything else that is not an answer (Ask off, model or tools down) ends the run.
/// </summary>
/// <param name="http">Sends the access token; its base address is the API.</param>
/// <param name="signIn">Signs in again on <paramref name="http"/>: access tokens last 15 minutes, a run longer.</param>
internal sealed class AskEndpoint(HttpClient http, Func<CancellationToken, Task> signIn)
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    // The Ask rate limit is a fixed one-minute window per user.
    private static readonly TimeSpan _rateLimitWait = TimeSpan.FromMinutes(1);

    /// <summary>
    /// This endpoint as the <c>agent</c> answerer, or without <paramref name="tools"/> as the <c>no-tools</c> baseline (the same model and
    /// limits with no tools, told to answer from its own knowledge), with the Ask settings <c>GET /ask/status</c> reports.
    /// </summary>
    public async Task<AskAnswerer> AnswererAsync(bool tools, CancellationToken cancellationToken) =>
        new(tools ? "agent" : "no-tools", await http.GetFromJsonAsync<JsonElement>("ask/status", _json, cancellationToken),
            (conversation, token) => AskAsync(conversation, tools, token));

    /// <summary>Asks the last turn of <paramref name="conversation"/>, with the agent's tools or with none.</summary>
    /// <exception cref="SimulatorException">Ask is off, refused the conversation, or could not reach the model or its tools.</exception>
    public async Task<AskReply> AskAsync(IReadOnlyList<AskTurn> conversation, bool tools, CancellationToken cancellationToken)
    {
        var signedInAgain = false;
        while (true)
        {
            var started = Stopwatch.GetTimestamp();
            using var response = await http.PostAsJsonAsync("ask", new { messages = conversation, tools }, _json, cancellationToken);
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK:
                    var body = (await response.Content.ReadFromJsonAsync<ResponseDto>(_json, cancellationToken))!;
                    return new AskReply(
                        body.Answer, [.. body.ToolCalls.Select(call => new AskToolCall(call.Name, call.Ok, call.Error))], body.Model,
                        body.Usage?.PromptTokens, body.Usage?.CompletionTokens, elapsedMs, Failure: null);
                case HttpStatusCode.Unauthorized when !signedInAgain:
                    await signIn(cancellationToken);
                    signedInAgain = true;
                    break;
                case HttpStatusCode.TooManyRequests:
                    // Waiting is not answer time: the next attempt is timed afresh.
                    await Task.Delay(_rateLimitWait, cancellationToken);
                    break;
                case HttpStatusCode.UnprocessableEntity or HttpStatusCode.GatewayTimeout:
                    return new AskReply(null, [], null, null, null, elapsedMs, $"{(int)response.StatusCode}: {await DetailAsync(response, cancellationToken)}");
                default:
                    throw new SimulatorException($"POST /ask failed with {(int)response.StatusCode}: {await DetailAsync(response, cancellationToken)}");
            }
        }
    }

    private static async Task<string> DetailAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            return JsonElement.Parse(text).TryGetProperty("detail", out var detail) ? detail.ToString() : text;
        }
        catch (JsonException)
        {
            return text;
        }
    }

    private sealed record ResponseDto(string Answer, List<ToolCallDto> ToolCalls, string? Model, UsageDto? Usage);

    private sealed record ToolCallDto(string Name, bool Ok, string? Error);

    private sealed record UsageDto(long? PromptTokens, long? CompletionTokens);
}
