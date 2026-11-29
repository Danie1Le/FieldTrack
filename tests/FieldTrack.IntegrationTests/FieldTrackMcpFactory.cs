using FieldTrack.Mcp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace FieldTrack.IntegrationTests;

/// <summary>
/// The real MCP server host, signed in to <paramref name="api"/> as <paramref name="email"/>. Its API client's requests
/// go to that host in process, through the same handlers as in production.
/// </summary>
internal sealed class FieldTrackMcpFactory(WebApplicationFactory<Program> api, string email, string password)
    : WebApplicationFactory<FieldTrack.Mcp.Program>
{
    /// <summary>Connects an MCP client over streamable HTTP, as Claude Desktop or the Ask endpoint would.</summary>
    public static async Task<McpClient> ConnectAsync(WebApplicationFactory<FieldTrack.Mcp.Program> mcp)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(mcp.Server.BaseAddress, "mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            mcp.CreateClient(),
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }

    /// <summary>Calls <paramref name="tool"/> and returns its one text result; fails the test on a tool error.</summary>
    public static async Task<string> CallAsync(McpClient client, string tool, Dictionary<string, object?>? arguments = null)
    {
        var result = await client.CallToolAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.ShouldNotBe(true, text);
        return text;
    }

    /// <inheritdoc />
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting(FieldTrackApiOptions.BaseAddressKey, api.Server.BaseAddress.ToString());
        builder.UseSetting(FieldTrackApiOptions.EmailKey, email);
        builder.UseSetting(FieldTrackApiOptions.PasswordKey, password);
        builder.ConfigureTestServices(services => services
            .AddHttpClient(FieldTrackApi.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => api.Server.CreateHandler()));
    }
}
