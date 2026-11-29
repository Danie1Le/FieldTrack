using System.Collections.Concurrent;
using Microsoft.Extensions.AI;

namespace FieldTrack.IntegrationTests;

/// <summary>
/// A chat client that answers from a script instead of a model (spec #182, seam 2), so tests drive the Ask agent loop
/// with no model running. It records every request the agent sends.
/// </summary>
internal sealed class ScriptedChatClient(Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<ChatMessage>> reply) : IChatClient
{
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

    /// <summary>A model reply asking for one call of <paramref name="tool"/>.</summary>
    public static ChatMessage CallTool(string tool, Dictionary<string, object?>? arguments = null) =>
        new(ChatRole.Assistant, [new FunctionCallContent(Guid.NewGuid().ToString("N"), tool, arguments ?? [])]);

    /// <summary>A model reply with the final answer.</summary>
    public static ChatMessage Answer(string text) => new(ChatRole.Assistant, text);

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var sent = messages.ToList();
        Requests.Enqueue((sent, options));
        return new ChatResponse(await reply(sent, cancellationToken));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Ask does not stream (spec #182).");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
