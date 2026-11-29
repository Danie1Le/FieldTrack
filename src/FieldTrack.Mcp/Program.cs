using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace FieldTrack.Mcp;

/// <summary>
/// The FieldTrack MCP server (spec #182): FieldTrack's read endpoints as MCP tools over streamable HTTP at <c>/mcp</c>,
/// for the Ask endpoint and any MCP client. Not top-level statements: the integration tests host it next to the API's
/// <c>Program</c>.
/// </summary>
internal sealed class Program
{
    private static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.Services.AddOptions<FieldTrackApiOptions>()
            .Configure<IConfiguration>(FieldTrackApiOptions.Bind)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<FieldTrackApi>();
        builder.Services.AddTransient<ReadOnlyHandler>();
        builder.Services
            .AddHttpClient(FieldTrackApi.HttpClientName, (services, http) =>
                http.BaseAddress = services.GetRequiredService<IOptions<FieldTrackApiOptions>>().Value.BaseAddress)
            .AddHttpMessageHandler<ReadOnlyHandler>();

        // Stateless (the SDK default): the tools need no server-to-client requests, and any replica can answer.
        builder.Services.AddMcpServer()
            .WithHttpTransport()
            .WithTools<AssetTools>();

        var app = builder.Build();
        app.MapMcp("/mcp");
        app.Run();
    }
}
