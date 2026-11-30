using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace FieldTrack.Api.Ask;

/// <summary>Who said a message of an Ask conversation. The system prompt is the API's own, so a client cannot send one.</summary>
public enum AskRole
{
    /// <summary>The signed-in user's question.</summary>
    User,

    /// <summary>An earlier answer of the agent.</summary>
    Assistant,
}

/// <summary>A question with the conversation so far, oldest first; the last message is the question to answer.</summary>
/// <param name="Messages">The conversation, which lives in the browser tab (spec #182).</param>
/// <param name="Tools">False to ask the model with no tools at all: <c>bench ask</c>'s baseline, which measures what the tools add (#188).</param>
public sealed record AskRequest([Required, MinLength(1), MaxLength(AskRequest.MaxMessages)] AskMessage[]? Messages, bool Tools = true)
{
    /// <summary>The longest conversation accepted.</summary>
    public const int MaxMessages = 20;
}

/// <summary>One message of an Ask conversation.</summary>
/// <param name="Role">Who said it.</param>
/// <param name="Content">What was said, as plain text.</param>
public sealed record AskMessage([Required] AskRole? Role, [Required, MaxLength(AskMessage.MaxLength)] string? Content)
{
    /// <summary>The longest message accepted, in characters.</summary>
    public const int MaxLength = 4000;
}

/// <summary>The agent's answer, the tool calls it made to reach it, and what the model spent on it.</summary>
/// <param name="Answer">The answer, as plain text.</param>
/// <param name="ToolCalls">Every tool call, in the order the agent made them.</param>
/// <param name="Model">The model that answered, as its provider names it; null when the provider does not say.</param>
/// <param name="Usage">Tokens over every model request of the answer, so <c>bench ask</c> can report the cost of an answer; null when the provider reports none.</param>
public sealed record AskResponse(string Answer, IReadOnlyList<ToolCallResponse> ToolCalls, string? Model, AskUsage? Usage);

/// <summary>The tokens one answer took, summed over the agent loop's model requests.</summary>
/// <param name="PromptTokens">Tokens sent to the model: prompts, conversation and tool results.</param>
/// <param name="CompletionTokens">Tokens the model generated, thinking and tool calls included.</param>
public sealed record AskUsage(long? PromptTokens, long? CompletionTokens);

/// <summary>One tool call of the agent.</summary>
/// <param name="Name">The MCP tool.</param>
/// <param name="Arguments">The arguments the agent passed, as a JSON object.</param>
/// <param name="Ok">False when the tool refused the call or failed.</param>
/// <param name="Error">Why the call failed; null when it succeeded.</param>
/// <param name="DurationMs">How long the call took.</param>
public sealed record ToolCallResponse(string Name, JsonElement Arguments, bool Ok, string? Error, double DurationMs);

/// <summary>
/// Whether Ask is on, so the dashboard shows its panel only then, and Ask's limits: <c>bench ask</c> records them, and the dashboard
/// keeps a conversation within them.
/// </summary>
/// <param name="Enabled">True when a model is configured.</param>
/// <param name="MaxToolCalls">Tool calls allowed per question.</param>
/// <param name="TimeLimitSeconds">Seconds allowed per question.</param>
/// <param name="RequestsPerMinute">Questions a user may ask per minute.</param>
/// <param name="MaxMessages">The longest conversation accepted, <see cref="AskRequest.MaxMessages"/>.</param>
/// <param name="MaxMessageLength">The longest message accepted, in characters, <see cref="AskMessage.MaxLength"/>.</param>
public sealed record AskStatusResponse(bool Enabled, int MaxToolCalls, int TimeLimitSeconds, int RequestsPerMinute, int MaxMessages, int MaxMessageLength);
