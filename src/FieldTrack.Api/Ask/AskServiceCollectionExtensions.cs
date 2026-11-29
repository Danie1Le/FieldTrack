using System.ClientModel;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using OpenAI;
using OpenAI.Chat;

namespace FieldTrack.Api.Ask;

/// <summary>Registers Ask FieldTrack: its settings, the model client, the agent and the per-user rate limit (spec #182).</summary>
public static class AskServiceCollectionExtensions
{
    /// <summary>The rate limiter policy on the Ask endpoint: <see cref="AskOptions.RequestsPerMinute"/> per user.</summary>
    public const string AskRateLimit = "Ask";

    /// <summary>Adds Ask. It stays off, and nothing connects to a model, until <see cref="AskOptions.Enabled"/>.</summary>
    public static IServiceCollection AddFieldTrackAsk(this IServiceCollection services)
    {
        services.AddOptions<AskOptions>()
            .BindConfiguration(AskOptions.SectionName)
            .ValidateDataAnnotations()
            .Validate(ask => ask.HasValidEndpoints(), $"{AskOptions.EndpointKey} and {AskOptions.McpEndpointKey} must be absolute http(s) URLs when Ask is on.")
            .ValidateOnStart();

        // One OpenAI-compatible client serves Ollama and Azure OpenAI alike (see AskOptions), so a provider is configuration.
        services.AddSingleton<IChatClient>(provider =>
        {
            var ask = provider.GetRequiredService<IOptions<AskOptions>>().Value;
            // The OpenAI client requires a key; Ollama ignores it.
            var key = new ApiKeyCredential(string.IsNullOrEmpty(ask.ApiKey) ? "unused" : ask.ApiKey);
            return new ChatClient(ask.Model, key, new OpenAIClientOptions { Endpoint = new Uri(ask.Endpoint!) }).AsIChatClient();
        });
        services.AddHttpClient(AskAgent.McpHttpClientName);
        services.AddSingleton<AskAgent>();

        services.AddRateLimiter(options => options.AddPolicy(AskRateLimit, context => RateLimitPartition.GetFixedWindowLimiter(
            // The endpoint requires a signed-in user, so every request has a subject.
            context.User.FindFirstValue(JwtRegisteredClaimNames.Sub) ?? string.Empty,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = context.RequestServices.GetRequiredService<IOptions<AskOptions>>().Value.RequestsPerMinute,
                Window = TimeSpan.FromMinutes(1),
            })));

        return services;
    }
}
