using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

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
            .WithTools<AssetTools>()
            .WithTools<AlertTools>();

        var app = builder.Build();

        // DNS rebinding: AllowedHosts (appsettings.json) refuses foreign Host names, and a browser always sends Origin,
        // which the MCP transport spec says to validate. The Ask endpoint and MCP clients send none.
        // shortcut: refuses every Origin rather than checking an allowlist; add one when a browser-based client needs it.
        app.Use((context, next) =>
        {
            if (!context.Request.Headers.ContainsKey(HeaderNames.Origin))
            {
                return next(context);
            }

            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        });
        app.MapMcp("/mcp");
        app.Run();
    }
}
