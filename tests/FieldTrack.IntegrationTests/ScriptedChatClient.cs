using System.Collections.Concurrent;
using Microsoft.Extensions.AI;

namespace FieldTrack.IntegrationTests;

/// <summary>
/// A chat client that answers from a script instead of a model (spec #182, seam 2), so tests drive the Ask agent loop
/// with no model running. It records every request the agent sends, and reports <see cref="PromptTokens"/> and
/// <see cref="CompletionTokens"/> as the usage of every reply, from the model <see cref="ModelId"/>.
/// </summary>
internal sealed class ScriptedChatClient(Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<ChatMessage>> reply) : IChatClient
{
    /// <summary>The model every reply says it came from.</summary>
    public const string ModelId = "scripted-model";

    /// <summary>Prompt tokens each reply reports.</summary>
    public const long PromptTokens = 100;

    /// <summary>Completion tokens each reply reports.</summary>
    public const long CompletionTokens = 7;

    /// <summary>The messages and options of every request, in order.</summary>
    public ConcurrentQueue<(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options)> Requests { get; } = new();

    /// <summary>Replies with <paramref name="replies"/> in order, one per request.</summary>
    public static ScriptedChatClient Replying(params ChatMessage[] replies)
    {
        var script = new ConcurrentQueue<ChatMessage>(replies);
        return new((_, _) => script.TryDequeue(out var next)
            ? Task.FromResult(next)
            : throw new InvalidOperationException("The script has no reply left."));
    }

    /// <summary>A model reply asking for one call of <paramref name="tool"/>, with a fresh call id unless <paramref name="callId"/> gives one.</summary>
    public static ChatMessage CallTool(string tool, Dictionary<string, object?>? arguments = null, string? callId = null) =>
        new(ChatRole.Assistant, [new FunctionCallContent(callId ?? Guid.NewGuid().ToString("N"), tool, arguments ?? [])]);

    /// <summary>A model reply with the final answer.</summary>
    public static ChatMessage Answer(string text) => new(ChatRole.Assistant, text);

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var sent = messages.ToList();
        Requests.Enqueue((sent, options));
        return new ChatResponse(await reply(sent, cancellationToken))
        {
            ModelId = ModelId,
            Usage = new UsageDetails { InputTokenCount = PromptTokens, OutputTokenCount = CompletionTokens },
        };
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Ask does not stream (spec #182).");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
