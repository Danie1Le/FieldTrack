using System.ClientModel;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace FieldTrack.Api.Ask;

/// <summary>
/// The Ask agent loop (spec #182): the configured model, given the FieldTrack MCP server's read-only tools, answers one
/// question of a conversation within <see cref="AskOptions.MaxToolCalls"/> and <see cref="AskOptions.TimeLimitSeconds"/>.
/// </summary>
public sealed partial class AskAgent(IChatClient model, IHttpClientFactory httpClients, IOptions<AskOptions> options, TimeProvider time)
{
    /// <summary>The named HTTP client that reaches the MCP server.</summary>
    public const string McpHttpClientName = "FieldTrackMcp";

    /// <summary>
    /// Answers the last message of <paramref name="conversation"/>; without <paramref name="useTools"/>, with no tools at all and a prompt
    /// that asks for the model's own knowledge instead of tool results, so <c>bench ask</c>'s baseline measures what the tools add (#188).
    /// </summary>
    /// <exception cref="AskStoppedException">A cap was reached, or the model or the tools could not be reached.</exception>
    public async Task<AskResponse> AskAsync(IReadOnlyList<AskMessage> conversation, bool useTools, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        using var timeLimit = new CancellationTokenSource(TimeSpan.FromSeconds(settings.TimeLimitSeconds), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeLimit.Token);
        try
        {
            await using var mcp = useTools ? await ConnectAsync(settings, linked.Token) : null;
            var tools = mcp is null ? null : await mcp.ListToolsAsync(cancellationToken: linked.Token);
            var loop = new ToolLoop(settings.MaxToolCalls, time);
            // Not disposed: disposing a delegating client disposes the shared model client inside it.
            var agent = new FunctionInvokingChatClient(model)
            {
                FunctionInvoker = loop.InvokeAsync,
                // One iteration more than the calls allowed, so the call over the cap is still made and then refused;
                // FunctionInvokingChatClient would instead end its last iteration quietly with a tool-less answer.
                MaximumIterationsPerRequest = settings.MaxToolCalls + 1,
            };

            ChatResponse response;
            try
            {
                response = await agent.GetResponseAsync(Prompt(conversation, useTools), new ChatOptions { Tools = tools is null ? null : [.. tools] }, linked.Token);
            }
            // FunctionInvokingChatClient rethrows a tool's exception after repeated failures.
            catch (Exception exception) when (ReferenceEquals(exception, loop.ToolFailure))
            {
                throw ToolsUnavailable();
            }
            // The OpenAI client reports an unreachable host as an AggregateException of its retries' failures.
            catch (Exception exception) when (exception is HttpRequestException or ClientResultException or AggregateException)
            {
                throw new AskStoppedException(StatusCodes.Status502BadGateway, "The model is unavailable; try again later.");
            }

            // Calls of unknown tools never reach the invoker, so count what the model asked for.
            if (loop.Capped || ToolLoop.Calls(response).Count > settings.MaxToolCalls)
            {
                throw new AskStoppedException(StatusCodes.Status422UnprocessableEntity,
                    $"The agent needed more than {settings.MaxToolCalls} tool calls for this question and was stopped; ask a narrower question.");
            }

            // FunctionInvokingChatClient sums the usage of the loop's requests into the final response.
            var usage = response.Usage is { } used ? new AskUsage(used.InputTokenCount, used.OutputTokenCount) : null;
            return new AskResponse(Thinking().Replace(response.Text, string.Empty), loop.Trace(response), response.ModelId, usage);
        }
        catch (OperationCanceledException) when (timeLimit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new AskStoppedException(StatusCodes.Status504GatewayTimeout,
                $"The agent did not answer within {settings.TimeLimitSeconds} s and was stopped; ask a narrower question.");
        }
    }

    /// <summary>A reasoning block before the answer, which Ollama's OpenAI-compatible API returns inline for qwen3.</summary>
    [GeneratedRegex(@"^\s*<think>.*?</think>\s*", RegexOptions.Singleline)]
    private static partial Regex Thinking();

    private async Task<McpClient> ConnectAsync(AskOptions settings, CancellationToken cancellationToken)
    {
        // The MCP server refuses requests with an Origin header and Host names it does not know (DNS rebinding);
        // this client sends no Origin, and its Host is the configured endpoint's, which compose lists there.
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(settings.McpEndpoint!), TransportMode = HttpTransportMode.StreamableHttp },
            httpClients.CreateClient(McpHttpClientName),
            ownsHttpClient: true);
        try
        {
            return await McpClient.CreateAsync(transport, cancellationToken: cancellationToken);
        }
        catch (HttpRequestException)
        {
            throw ToolsUnavailable();
        }
    }

    private static AskStoppedException ToolsUnavailable() =>
        new(StatusCodes.Status502BadGateway, "FieldTrack's tools are unavailable; try again later.");

    /// <summary>
    /// The system prompt, then the conversation. The prompt holds instructions and the time only: no token, password or
    /// key ever goes in (spec #182), and the model reads FieldTrack only through the tools, or not at all without them.
    /// </summary>
    private List<ChatMessage> Prompt(IReadOnlyList<AskMessage> conversation, bool useTools)
    {
        var now = time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        // The tools-on prompt is what bench/ask/replay.json was recorded with: changing it means recording again.
        var prompt = useTools
            ? $"""
            You are Ask FieldTrack, an assistant for the people who watch a fleet of Assets (trucks, generators and other equipment) in FieldTrack.
            Answer only from tool results: call the tools to read Assets, Alerts and Readings, and take every name, number and time in your answer from what they returned.
            If the tools cannot answer the question, say that you cannot answer it. Never guess or make up a value.
            Name the Assets, Alerts or Readings your answer is based on. Keep the answer short.
            Times are UTC in ISO 8601. The current UTC time is {now}.
            """
            : $"""
            You are Ask FieldTrack, an assistant for the people who watch a fleet of Assets (trucks, generators and other equipment) in FieldTrack.
            You cannot read FieldTrack's data: answer from your own knowledge, and say plainly when you cannot know the answer.
            Keep the answer short.
            Times are UTC in ISO 8601. The current UTC time is {now}.
            """;
        return
        [
            new(ChatRole.System, prompt),
            .. conversation.Select(message => new ChatMessage(message.Role == AskRole.User ? ChatRole.User : ChatRole.Assistant, message.Content)),
        ];
    }

    /// <summary>Runs the agent's tool calls for one question, counting them against the cap and timing each.</summary>
    private sealed class ToolLoop(int maxCalls, TimeProvider time)
    {
        // Keyed by the call itself, not its id: some OpenAI-compatible servers repeat or blank call ids.
        private readonly Dictionary<FunctionCallContent, (bool Ok, string? Error, double DurationMs)> _outcomes = new(ReferenceEqualityComparer.Instance);
        private int _calls;

        public bool Capped { get; private set; }

        /// <summary>The exception a tool call threw, which means FieldTrack's tools, not the model, are failing.</summary>
        public Exception? ToolFailure { get; private set; }

        public async ValueTask<object?> InvokeAsync(FunctionInvocationContext context, CancellationToken cancellationToken)
        {
            if (_calls == maxCalls)
            {
                Capped = true;
                context.Terminate = true;
                return "Refused: this question reached its tool call limit.";
            }

            _calls++;
            var started = time.GetTimestamp();
            try
            {
                var result = await ((McpClientTool)context.Function).CallAsync(context.Arguments, cancellationToken: cancellationToken);
                var text = string.Join('\n', result.Content.OfType<TextContentBlock>().Select(block => block.Text));
                var ok = result.IsError != true;
                _outcomes[context.CallContent] = (ok, ok ? null : text, time.GetElapsedTime(started).TotalMilliseconds);
                return text;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                ToolFailure = exception;
                // The details may name internal hosts; FunctionInvokingChatClient also gives the model a generic error.
                _outcomes[context.CallContent] = (false, "The tool call failed.", time.GetElapsedTime(started).TotalMilliseconds);
                throw;
            }
        }

        public static List<FunctionCallContent> Calls(ChatResponse response) =>
            [.. response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>()];

        /// <summary>Every tool call in <paramref name="response"/>, in order, including calls of tools that do not exist.</summary>
        public List<ToolCallResponse> Trace(ChatResponse response) =>
        [
            .. Calls(response).Select(call =>
            {
                var arguments = JsonSerializer.SerializeToElement(call.Arguments ?? new Dictionary<string, object?>(), AIJsonUtilities.DefaultOptions);
                return _outcomes.TryGetValue(call, out var outcome)
                    ? new ToolCallResponse(call.Name, arguments, outcome.Ok, outcome.Error, outcome.DurationMs)
                    : new ToolCallResponse(call.Name, arguments, false, $"No tool is named {call.Name}.", 0);
            }),
        ];
    }
}

/// <summary>Ask stopped a question without an answer; <see cref="Exception.Message"/> says why, in words for the user.</summary>
public sealed class AskStoppedException(int statusCode, string message) : Exception(message)
{
    /// <summary>The HTTP status to answer with.</summary>
    public int StatusCode { get; } = statusCode;
}
