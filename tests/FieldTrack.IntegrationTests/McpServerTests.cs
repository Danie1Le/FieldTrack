using System.Net.Http.Json;
using FieldTrack.Api.Auth;
using FieldTrack.Infrastructure.Persistence;
using FieldTrack.Mcp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using static FieldTrack.IntegrationTests.FieldTrackMcpFactory;

namespace FieldTrack.IntegrationTests;

/// <summary>Seam 1 of spec #182: an MCP client against the MCP server, against the real API.</summary>
public sealed class McpServerTests(FieldTrackFixture fixture) : IntegrationTest(fixture)
{
    private const string DemoEmail = "demo@fieldtrack.test";
    private const string DemoPassword = "Demo-pass-1";

    [Fact]
    public async Task An_MCP_client_lists_the_Asset_tools()
    {
        await using var api = DemoApi();
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);

        var tools = await client.ListToolsAsync(cancellationToken: CancellationToken);

        tools.Select(tool => tool.Name).ShouldBe(["get_asset", "list_assets"], ignoreOrder: true);
        tools.ShouldAllBe(tool => tool.ProtocolTool.Annotations!.ReadOnlyHint == true && !string.IsNullOrEmpty(tool.Description));
    }

    [Fact]
    public async Task List_assets_returns_the_Assets_by_name_as_compact_JSON()
    {
        await using var api = DemoApi();
        using var admin = await AdminClientAsync(api);
        var truck = await CreateAsync(admin, "/assets", new { name = "Truck 7", type = "Truck" });
        var group = await CreateAsync(admin, "/asset-groups", new { name = "North yard" });
        var generator = await CreateAsync(admin, "/assets", new { name = "Generator 2", type = "Generator", assetGroupId = group });
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);

        var assets = await CallAsync(client, "list_assets");

        assets.ShouldBe($$"""
            [{"id":"{{generator}}","name":"Generator 2","type":"Generator","assetGroupId":"{{group}}"},{"id":"{{truck}}","name":"Truck 7","type":"Truck"}]
            """);
    }

    [Fact]
    public async Task Get_asset_returns_the_Asset_with_its_Asset_Status()
    {
        await using var api = DemoApi();
        using var admin = await AdminClientAsync(api);
        var truck = await CreateAsync(admin, "/assets", new { name = "Truck 7", type = "Truck" });
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);

        var asset = await CallAsync(client, "get_asset", new() { ["id"] = truck });

        asset.ShouldBe($$"""{"id":"{{truck}}","name":"Truck 7","type":"Truck","status":"NoDevice"}""");
    }

    [Fact]
    public async Task Get_asset_says_an_Archived_Asset_is_Archived()
    {
        await using var api = DemoApi(services => services.AddScoped<IReadingHistory, EverythingHasReadings>());
        using var admin = await AdminClientAsync(api);
        var truck = await CreateAsync(admin, "/assets", new { name = "Truck 7", type = "Truck" });
        (await admin.DeleteAsync($"/assets/{truck}", CancellationToken)).EnsureSuccessStatusCode();
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);

        var asset = await CallAsync(client, "get_asset", new() { ["id"] = truck });

        asset.ShouldBe($$"""{"id":"{{truck}}","name":"Truck 7","type":"Truck","archived":true}""");
    }

    [Fact]
    public async Task Get_asset_reports_an_unknown_id_as_a_tool_error()
    {
        await using var api = DemoApi();
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);
        var unknown = Guid.NewGuid();

        var result = await client.CallToolAsync("get_asset", new Dictionary<string, object?> { ["id"] = unknown }, cancellationToken: CancellationToken);

        result.IsError.ShouldBe(true);
        result.Content.OfType<TextContentBlock>().Single().Text.ShouldContain($"No Asset has id {unknown}");
    }

    [Fact]
    public async Task The_API_client_refuses_every_request_but_a_GET_before_sending_it()
    {
        await using var api = DemoApi();
        using var admin = await AdminClientAsync(api);
        var truck = await CreateAsync(admin, "/assets", new { name = "Truck 7", type = "Truck" });
        await using var mcp = McpServerFor(api);
        using var apiClient = mcp.Services.GetRequiredService<IHttpClientFactory>().CreateClient(FieldTrackApi.HttpClientName);

        await Should.ThrowAsync<InvalidOperationException>(() => apiClient.DeleteAsync($"assets/{truck}", CancellationToken));
        await Should.ThrowAsync<InvalidOperationException>(() => apiClient.PutAsJsonAsync($"assets/{truck}", new { name = "Renamed", type = "Truck" }, CancellationToken));
        await Should.ThrowAsync<InvalidOperationException>(() => apiClient.PostAsJsonAsync(
            "auth/change-password", new { email = DemoEmail, currentPassword = DemoPassword, newPassword = "Hijacked-pass-1" }, CancellationToken));

        var stored = await admin.GetFromJsonAsync<AssetRow>($"/assets/{truck}", CancellationToken);
        stored.ShouldBe(new AssetRow("Truck 7", false));
    }

    [Fact]
    public async Task Keeps_reading_after_its_access_token_expires_by_refreshing_it()
    {
        // Tokens that expire a few seconds after they are issued, and one sign-in a minute: only a refresh keeps it working.
        var time = new AdjustableTimeProvider { Offset = TimeSpan.FromSeconds(5) - TokenService.AccessTokenLifetime };
        await using var api = DemoApi(services => services.AddSingleton<TimeProvider>(time), signInsPerMinute: 1);
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);

        await CallAsync(client, "list_assets");
        await Task.Delay(TimeSpan.FromSeconds(6), CancellationToken);
        var later = await CallAsync(client, "list_assets");

        later.ShouldBe("[]");
    }

    [Fact]
    public async Task Never_logs_the_Demo_Operator_password_or_its_tokens_even_at_Trace_level()
    {
        await using var api = DemoApi();
        var logs = new CapturingLoggerProvider();
        await using var mcp = McpServerFor(api, builder => builder
            .UseSetting("Logging:LogLevel:Default", "Trace")
            .UseSetting($"Logging:{CapturingLoggerProvider.Alias}:LogLevel:Default", "Trace")
            .ConfigureLogging(logging => logging.AddProvider(logs)));
        await using var client = await ConnectAsync(mcp);

        await CallAsync(client, "list_assets");

        logs.Entries.ShouldNotBeEmpty();
        logs.Entries.Where(entry => entry.Contains(DemoPassword, StringComparison.Ordinal) || entry.Contains("Bearer ey", StringComparison.Ordinal)).ShouldBeEmpty();
    }

    private sealed record AssetRow(string Name, bool Archived);

    private WebApplicationFactory<Program> DemoApi(Action<IServiceCollection>? services = null, int? signInsPerMinute = null) =>
        Fixture.Api.WithWebHostBuilder(builder =>
        {
            builder
                .UseSetting(DemoOperatorOptions.EmailKey, DemoEmail)
                .UseSetting(DemoOperatorOptions.PasswordKey, DemoPassword)
                .ConfigureTestServices(collection => services?.Invoke(collection));
            if (signInsPerMinute is { } permits)
            {
                builder.UseSetting($"{AuthOptions.SectionName}:{nameof(AuthOptions.SignInPermitsPerMinute)}", permits.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        });

    private static WebApplicationFactory<FieldTrack.Mcp.Program> McpServerFor(WebApplicationFactory<Program> api, Action<IWebHostBuilder>? configure = null)
    {
        var mcp = new FieldTrackMcpFactory(api, DemoEmail, DemoPassword);
        return configure is null ? mcp : mcp.WithWebHostBuilder(configure);
    }
}
