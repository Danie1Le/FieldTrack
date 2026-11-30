using System.ComponentModel.DataAnnotations;

namespace FieldTrack.Api.Ask;

/// <summary>
/// Settings for Ask FieldTrack (spec #182), bound from the <c>Ask</c> section. Ask is off until a model endpoint and
/// model are set. The endpoint speaks the OpenAI chat completions API, which both Ollama (<c>http://localhost:11434/v1</c>)
/// and Azure OpenAI (<c>https://&lt;resource&gt;.openai.azure.com/openai/v1/</c> with an API key) serve, so changing
/// provider is configuration only.
/// </summary>
public sealed class AskOptions
{
    /// <summary>The configuration section these options bind from.</summary>
    public const string SectionName = "Ask";

    /// <summary>Configuration key of <see cref="Endpoint"/>.</summary>
    public const string EndpointKey = $"{SectionName}:{nameof(Endpoint)}";

    /// <summary>Configuration key of <see cref="Model"/>.</summary>
    public const string ModelKey = $"{SectionName}:{nameof(Model)}";

    /// <summary>Configuration key of <see cref="ApiKey"/>.</summary>
    public const string ApiKeyKey = $"{SectionName}:{nameof(ApiKey)}";

    /// <summary>Configuration key of <see cref="McpEndpoint"/>.</summary>
    public const string McpEndpointKey = $"{SectionName}:{nameof(McpEndpoint)}";

    /// <summary>Configuration key of <see cref="MaxToolCalls"/>.</summary>
    public const string MaxToolCallsKey = $"{SectionName}:{nameof(MaxToolCalls)}";

    /// <summary>Configuration key of <see cref="TimeLimitSeconds"/>.</summary>
    public const string TimeLimitSecondsKey = $"{SectionName}:{nameof(TimeLimitSeconds)}";

    /// <summary>Configuration key of <see cref="RequestsPerMinute"/>.</summary>
    public const string RequestsPerMinuteKey = $"{SectionName}:{nameof(RequestsPerMinute)}";

    // The Ollama service of docker-compose.yml's ollama profile: traffic to it stays on the compose network.
    private const string ComposeServiceName = "ollama";

    /// <summary>Base URL of the model's OpenAI-compatible API; unset turns Ask off.</summary>
    public string? Endpoint { get; set; }

    /// <summary>The model (Ollama) or deployment (Azure OpenAI) name; unset turns Ask off.</summary>
    public string? Model { get; set; }

    /// <summary>The model API's key, when it needs one (Ollama does not). A secret: environment or Key Vault only.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The FieldTrack MCP server's streamable HTTP endpoint, whose tools the agent uses.</summary>
    public string? McpEndpoint { get; set; }

    /// <summary>Tool calls allowed per question, so a looping agent stops.</summary>
    [Range(1, 100)]
    public int MaxToolCalls { get; set; } = 10;

    /// <summary>Seconds allowed per question, tool calls included.</summary>
    [Range(1, 3600)]
    public int TimeLimitSeconds { get; set; } = 120;

    /// <summary>Questions each user may ask per minute, so one user cannot tie up the model.</summary>
    [Range(1, int.MaxValue)]
    public int RequestsPerMinute { get; set; } = 6;

    /// <summary>True when a model is configured, so Ask is on.</summary>
    public bool Enabled => !string.IsNullOrEmpty(Endpoint) && !string.IsNullOrEmpty(Model);

    /// <summary>True when Ask is off, or on with absolute http(s) URLs for the model and the MCP server.</summary>
    internal bool HasValidEndpoints() => !Enabled || (IsHttpUrl(Endpoint) && IsHttpUrl(McpEndpoint));

    /// <summary>True unless an <see cref="ApiKey"/> would travel over plain HTTP to a model beyond loopback or the compose network.</summary>
    internal bool KeepsTheKeyOffPlainHttp() =>
        string.IsNullOrEmpty(ApiKey)
        || !Uri.TryCreate(Endpoint, UriKind.Absolute, out var endpoint)
        || endpoint.Scheme != Uri.UriSchemeHttp
        || endpoint.IsLoopback
        || endpoint.Host == ComposeServiceName;

    private static bool IsHttpUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
