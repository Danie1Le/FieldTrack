using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FieldTrack.Api.Auth;
using FieldTrack.Api.Ingest;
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
        var wire = new RecordingHandler(api.Server.CreateHandler());
        await using var mcp = McpServerFor(api, WithPrimaryHandler(wire));
        using var apiClient = mcp.Services.GetRequiredService<IHttpClientFactory>().CreateClient(FieldTrackApi.HttpClientName);
        var truck = Guid.NewGuid();

        var refusals = new[]
        {
            await Should.ThrowAsync<InvalidOperationException>(() => apiClient.DeleteAsync($"assets/{truck}", CancellationToken)),
            await Should.ThrowAsync<InvalidOperationException>(() => apiClient.PutAsJsonAsync($"assets/{truck}", new { name = "Renamed", type = "Truck" }, CancellationToken)),
            await Should.ThrowAsync<InvalidOperationException>(() => apiClient.PostAsJsonAsync(
                "auth/change-password", new { email = DemoEmail, currentPassword = DemoPassword, newPassword = "Hijacked-pass-1" }, CancellationToken)),
        };

        refusals.ShouldAllBe(refusal => refusal.Message.Contains("only reads"));
        wire.Requests.ShouldBeEmpty();
        // A GET goes through to the API, which answers it (401: this raw client has no token).
        (await apiClient.GetAsync("assets", CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        wire.Requests.ShouldBe(["GET /assets"]);
    }

    [Fact]
    public async Task A_concurrent_401_does_not_discard_the_tokens_another_call_just_refreshed()
    {
        // Tokens that expire a few seconds after they are issued, so every call after the first refreshes.
        var time = new AdjustableTimeProvider { Offset = TimeSpan.FromSeconds(5) - TokenService.AccessTokenLifetime };
        await using var api = DemoApi(services => services.AddSingleton<TimeProvider>(time));
        var wire = new RecordingHandler(api.Server.CreateHandler()) { RefuseFirstGet = true };
        await using var mcp = McpServerFor(api, WithPrimaryHandler(wire));
        var fieldTrack = mcp.Services.GetRequiredService<FieldTrackApi>();

        // Call A signs in and its GET is held; call B refreshes meanwhile; then A's GET comes back 401.
        var stale = fieldTrack.GetAsync<JsonElement[]>("assets", CancellationToken);
        await wire.FirstGetHeld;
        (await fieldTrack.GetAsync<JsonElement[]>("assets", CancellationToken)).ShouldBeEmpty();
        wire.ReleaseFirstGet();
        await Should.ThrowAsync<HttpRequestException>(() => stale);
        await fieldTrack.GetAsync<JsonElement[]>("assets", CancellationToken);

        // A's 401 was for the old tokens: it must not force another sign-in over the refreshed ones.
        wire.Requests.Count(request => request == "POST /auth/sign-in").ShouldBe(1);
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
        // Tokens that expire a few seconds after they are issued: the second call refreshes, so sign-in and refresh both log.
        var time = new AdjustableTimeProvider { Offset = TimeSpan.FromSeconds(5) - TokenService.AccessTokenLifetime };
        await using var api = DemoApi(services => services.AddSingleton<TimeProvider>(time), signInsPerMinute: 1);
        var wire = new RecordingHandler(api.Server.CreateHandler());
        var logs = new CapturingLoggerProvider();
        await using var mcp = McpServerFor(api, builder =>
        {
            WithPrimaryHandler(wire)(builder);
            builder
                .UseSetting("Logging:LogLevel:Default", "Trace")
                .UseSetting($"Logging:{CapturingLoggerProvider.Alias}:LogLevel:Default", "Trace")
                .ConfigureLogging(logging => logging.AddProvider(logs));
        });
        await using var client = await ConnectAsync(mcp);

        await CallAsync(client, "list_assets");
        await Task.Delay(TimeSpan.FromSeconds(6), CancellationToken);
        await CallAsync(client, "list_assets");

        wire.Requests.ShouldContain("POST /auth/refresh");
        wire.Tokens.Count.ShouldBe(4);
        logs.Entries.ShouldNotBeEmpty();
        logs.Entries.Where(entry =>
            entry.Contains(DemoPassword, StringComparison.Ordinal)
            || entry.Contains("eyJ", StringComparison.Ordinal)
            || wire.Tokens.Any(token => entry.Contains(token, StringComparison.Ordinal))).ShouldBeEmpty();
    }

    [Fact]
    public async Task Refuses_a_request_for_another_Host_or_with_an_Origin_so_a_browser_cannot_rebind_to_it()
    {
        await using var api = DemoApi();
        await using var mcp = McpServerFor(api);
        using var http = mcp.CreateClient();

        var accepted = await ListToolsAsync(http, host: "localhost", origin: null);
        var otherHost = await ListToolsAsync(http, host: "attacker.example:8082", origin: null);
        var otherOrigin = await ListToolsAsync(http, host: "localhost", origin: "http://attacker.example:8082");

        accepted.ShouldBe(HttpStatusCode.OK);
        otherHost.ShouldBe(HttpStatusCode.BadRequest);
        otherOrigin.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Get_asset_reports_the_Asset_Status_and_when_its_Device_last_reported()
    {
        var clientId = NewIngestClientId();
        await TelemetryPublisher.CreateIngestSessionAsync(Fixture, clientId);
        await using var api = DemoApi(services => services.AddHostedService<IngestWorker>(), ingestClientId: clientId);
        api.StartServer();
        using var admin = await AdminClientAsync(api);
        var device = await CreateAsync(admin, "/devices", new { serialNumber = "TRK-007" });
        var truck = await CreateAsync(admin, "/assets", new { name = "Truck 7", type = "Truck" });
        await CreateAsync(admin, "/attachments", new { deviceId = device, assetId = truck });
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);
        await using var publisher = await TelemetryPublisher.ConnectAsync(Fixture);
        var before = DateTimeOffset.UtcNow;

        await publisher.PublishAsync("TRK-007", TelemetryPublisher.Payload(1, 0, DateTimeOffset.UtcNow));
        var asset = await EventuallyAsync(
            async () => JsonDocument.Parse(await CallAsync(client, "get_asset", new() { ["id"] = truck })).RootElement,
            asset => asset.TryGetProperty("lastReceivedAt", out _));

        asset.GetProperty("status").GetString().ShouldBe("Normal");
        asset.GetProperty("lastReceivedAt").GetDateTimeOffset().ShouldBeInRange(before, DateTimeOffset.UtcNow);
    }

    private static Action<IWebHostBuilder> WithPrimaryHandler(HttpMessageHandler handler) =>
        builder => builder.ConfigureTestServices(services => services
            .AddHttpClient(FieldTrackApi.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler));

    private static async Task<HttpStatusCode> ListToolsAsync(HttpClient http, string host, string? origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Host = host;
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        return response.StatusCode;
    }

    /// <summary>Records what leaves the MCP server for the API; can hold and refuse its first GET to stage a race.</summary>
    private sealed class RecordingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _gets;

        /// <summary>"METHOD /path" of every request that reached the wire, in order.</summary>
        public ConcurrentQueue<string> Requests { get; } = new();

        /// <summary>The access and refresh tokens the API issued.</summary>
        public ConcurrentBag<string> Tokens { get; } = [];

        /// <summary>Holds the first GET until <see cref="ReleaseFirstGet"/>, then answers it 401 without asking the API.</summary>
        public bool RefuseFirstGet { get; init; }

        public Task FirstGetHeld => _held.Task;

        public void ReleaseFirstGet() => _release.SetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (RefuseFirstGet && request.Method == HttpMethod.Get && Interlocked.Increment(ref _gets) == 1)
            {
                _held.SetResult();
                await _release.Task;
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            var response = await base.SendAsync(request, cancellationToken);
            if (request.RequestUri.AbsolutePath.StartsWith("/auth/", StringComparison.Ordinal) && response.IsSuccessStatusCode)
            {
                await response.Content.LoadIntoBufferAsync(cancellationToken);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                Tokens.Add(body.RootElement.GetProperty("accessToken").GetString()!);
                Tokens.Add(body.RootElement.GetProperty("refreshToken").GetString()!);
            }

            return response;
        }
    }

    private WebApplicationFactory<Program> DemoApi(Action<IServiceCollection>? services = null, int? signInsPerMinute = null, string? ingestClientId = null) =>
        Fixture.Api.WithWebHostBuilder(builder =>
        {
            if (ingestClientId is not null)
            {
                builder.UseSetting($"{IngestOptions.SectionName}:{nameof(IngestOptions.ClientId)}", ingestClientId);
            }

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
