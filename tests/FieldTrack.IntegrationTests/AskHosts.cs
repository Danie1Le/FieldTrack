using FieldTrack.Api.Ask;
using FieldTrack.Api.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace FieldTrack.IntegrationTests;

/// <summary>The API in demo mode with Ask on, a scripted model (or its real model client), and the real MCP server it reads FieldTrack through.</summary>
internal sealed record AskHosts(WebApplicationFactory<Program> Api, FieldTrackMcpFactory Mcp, AskHosts.SwitchableHandler McpDown) : IAsyncDisposable
{
    public const string DemoEmail = "demo@fieldtrack.test";
    public const string DemoPassword = "Demo-pass-1";
    public const string ModelApiKey = "model-api-key-secret";

    /// <summary>
    /// Starts the hosts on <paramref name="fixture"/>'s database and broker, with <paramref name="settings"/> over the Ask defaults; without
    /// <paramref name="model"/>, the API's own OpenAI-compatible client asks the model at its <c>Ask:Endpoint</c>.
    /// </summary>
    public static AskHosts Start(FieldTrackFixture fixture, ScriptedChatClient? model, params (string Key, string Value)[] settings)
    {
        FieldTrackMcpFactory? mcp = null;
        var down = new SwitchableHandler();
        var api = fixture.Api.WithWebHostBuilder(builder =>
        {
            builder
                .UseSetting(DemoOperatorOptions.EmailKey, DemoEmail)
                .UseSetting(DemoOperatorOptions.PasswordKey, DemoPassword)
                .UseSetting(AskOptions.EndpointKey, "https://model.invalid/v1")
                .UseSetting(AskOptions.ModelKey, "scripted")
                .UseSetting(AskOptions.ApiKeyKey, ModelApiKey)
                .UseSetting(AskOptions.McpEndpointKey, "http://localhost/mcp");
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureTestServices(services =>
            {
                if (model is not null)
                {
                    services.AddSingleton<IChatClient>(model);
                }

                // The Ask agent's MCP client reaches the MCP server's test host in process.
                services.AddHttpClient(AskAgent.McpHttpClientName).ConfigurePrimaryHttpMessageHandler(() => down.Over(mcp!.Server.CreateHandler()));
                // A client can name its address, so the rate limit can tell visitors apart.
                services.AddSingleton<IStartupFilter, PeerFromHeader>();
            });
        });
        mcp = new FieldTrackMcpFactory(api, DemoEmail, DemoPassword);
        return new AskHosts(api, mcp, down);
    }

    public async ValueTask DisposeAsync()
    {
        await Mcp.DisposeAsync();
        await Api.DisposeAsync();
    }

    /// <summary>Stands for the MCP server going away: while <see cref="Down"/>, every request fails like an unreachable host.</summary>
    internal sealed class SwitchableHandler : DelegatingHandler
    {
        public volatile bool Down;

        public SwitchableHandler Over(HttpMessageHandler inner)
        {
            InnerHandler = inner;
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Down ? throw new HttpRequestException("Connection refused") : base.SendAsync(request, cancellationToken);
    }
}
