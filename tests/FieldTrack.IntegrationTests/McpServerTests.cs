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
public sealed class McpServerTests(FieldTrackFixture fixture) : AlertTest(fixture)
{
    private const string DemoEmail = "demo@fieldtrack.test";
    private const string DemoPassword = "Demo-pass-1";

    [Fact]
    public async Task An_MCP_client_lists_the_read_tools()
    {
        await using var api = DemoApi();
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);

        var tools = await client.ListToolsAsync(cancellationToken: CancellationToken);

        tools.Select(tool => tool.Name).ShouldBe(
            ["get_asset", "get_readings", "list_alert_rules", "list_alerts", "list_asset_groups", "list_assets", "list_geofences", "list_live_assets"],
            ignoreOrder: true);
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
    public async Task List_asset_groups_returns_the_Asset_Groups_by_name()
    {
        await using var api = DemoApi();
        using var admin = await AdminClientAsync(api);
        var south = await CreateAsync(admin, "/asset-groups", new { name = "South yard" });
        var north = await CreateAsync(admin, "/asset-groups", new { name = "North yard" });
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);

        var groups = await CallAsync(client, "list_asset_groups");

        groups.ShouldBe($$"""[{"id":"{{north}}","name":"North yard"},{"id":"{{south}}","name":"South yard"}]""");
    }

    [Fact]
    public async Task List_geofences_returns_the_Geofences_by_name_without_their_areas()
    {
        await using var api = DemoApi();
        using var admin = await AdminClientAsync(api);
        var quarry = await CreateAsync(admin, "/geofences", new { name = "Quarry", kind = "Exclusion", area = Square(-0.2, 51.4) });
        var depot = await CreateAsync(admin, "/geofences", new { name = "Depot", kind = "Inclusion", area = Square(-0.13, 51.5) });
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);

        var geofences = await CallAsync(client, "list_geofences");

        geofences.ShouldBe($$"""[{"id":"{{depot}}","name":"Depot","kind":"Inclusion"},{"id":"{{quarry}}","name":"Quarry","kind":"Exclusion"}]""");
    }

    [Fact]
    public async Task List_alert_rules_returns_each_rule_with_the_settings_of_its_kind()
    {
        await using var api = DemoApi();
        using var admin = await AdminClientAsync(api);
        var truck = await CreateAsync(admin, "/assets", new { name = "Truck 7", type = "Truck" });
        var group = await CreateAsync(admin, "/asset-groups", new { name = "Generators" });
        var depot = await CreateAsync(admin, "/geofences", new { name = "Depot", kind = "Inclusion", area = Square(-0.13, 51.5) });
        var leftDepot = await CreateAsync(admin, "/alert-rules", new { name = "Left depot", kind = "GeofenceExit", assetId = truck, severity = "Warning", geofenceId = depot });
        var silent = await CreateAsync(admin, "/alert-rules", Silent(truck) with { assetId = null, assetGroupId = group, enabled = false });
        // A threshold of 0 is a real setting, so it must not be dropped as a default.
        var frozen = await CreateAsync(admin, "/alert-rules", new RuleRequest("Frozen engine", "Threshold", truck, null, "Warning", true, "EngineTempC", "LessThan", 0, 2));
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);

        var rules = await CallAsync(client, "list_alert_rules");

        rules.ShouldBe($$"""
            [{"id":"{{frozen}}","name":"Frozen engine","kind":"Threshold","assetId":"{{truck}}","severity":"Warning","enabled":true,"sensor":"EngineTempC","operator":"LessThan","threshold":0},{"id":"{{silent}}","name":"Generator silent","kind":"Offline","assetGroupId":"{{group}}","severity":"Critical","enabled":false,"offlineSeconds":60},{"id":"{{leftDepot}}","name":"Left depot","kind":"GeofenceExit","assetId":"{{truck}}","severity":"Warning","enabled":true,"geofenceId":"{{depot}}"}]
            """);
    }

    [Fact]
    public async Task List_live_assets_returns_each_Asset_Status_with_its_latest_Reading()
    {
        await using var api = DemoApi();
        using var admin = await AdminClientAsync(api);
        var (_, truck) = await AttachedDeviceAsync(admin);
        var generator = await CreateAsync(admin, "/assets", new { name = "Generator 2", type = "Generator" });
        var t = WholeSecondsNow();
        await WriteAsync([Received(0, t, 90) with { ReceivedTime = t }]);
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);

        var assets = await CallAsync(client, "list_live_assets");

        assets.ShouldBe($$$"""
            [{"id":"{{{truck}}}","name":"Asset of TRK-007","type":"Truck","status":"Normal","lastReceivedAt":"{{{Iso(t)}}}","latest":{"deviceTime":"{{{Iso(t)}}}","latitude":51.5,"longitude":-0.12,"engineTempC":90}},{"id":"{{{generator}}}","name":"Generator 2","type":"Generator","status":"NoDevice"}]
            """);
    }

    [Fact]
    public async Task List_alerts_filters_by_status_Asset_Alert_Rule_and_time_raised()
    {
        await using var api = DemoApi();
        using var admin = await AdminClientAsync(api);
        var truck = await CreateAsync(admin, "/assets", new { name = "Truck 7", type = "Truck" });
        var generator = await CreateAsync(admin, "/assets", new { name = "Generator 2", type = "Generator" });
        var overheat = await CreateAsync(admin, "/alert-rules", Overheat(truck));
        var truckSilent = await CreateAsync(admin, "/alert-rules", Silent(truck) with { name = "Truck silent" });
        var silent = await CreateAsync(admin, "/alert-rules", Silent(generator));
        var t = WholeSecondsNow();
        // A rule has at most one Active Alert per Asset, so the two Active Alerts on the truck come from two rules.
        var open = await InsertAlertAsync(overheat, truck, "Open", t.AddHours(-1));
        var acknowledged = await InsertAlertAsync(truckSilent, truck, "Open", t.AddHours(-2), offline: true);
        (await admin.PostAsync($"/alerts/{acknowledged}/acknowledge", null, CancellationToken)).EnsureSuccessStatusCode();
        var resolved = await InsertAlertAsync(overheat, truck, "Resolved", t.AddHours(-3));
        var offline = await InsertAlertAsync(silent, generator, "Open", t.AddMinutes(-30), offline: true);
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);

        async Task<Guid[]> AlertsAsync(Dictionary<string, object?> arguments) =>
            [.. JsonDocument.Parse(await CallAsync(client, "list_alerts", arguments)).RootElement.GetProperty("alerts").EnumerateArray().Select(alert => alert.GetProperty("id").GetGuid())];

        (await AlertsAsync(new())).ShouldBe([offline, open, acknowledged, resolved]);
        (await AlertsAsync(new() { ["status"] = "Active" })).ShouldBe([offline, open, acknowledged]);
        (await AlertsAsync(new() { ["status"] = "Acknowledged" })).ShouldBe([acknowledged]);
        (await AlertsAsync(new() { ["status"] = "Resolved", ["assetId"] = truck })).ShouldBe([resolved]);
        (await AlertsAsync(new() { ["status"] = "Open", ["assetId"] = truck })).ShouldBe([open]);
        (await AlertsAsync(new() { ["alertRuleId"] = silent })).ShouldBe([offline]);
        // From inclusive, to exclusive, like Readings.
        (await AlertsAsync(new() { ["from"] = Iso(t.AddHours(-2)), ["to"] = Iso(t.AddMinutes(-30)) })).ShouldBe([open, acknowledged]);
        (await CallAsync(client, "list_alerts", new() { ["alertRuleId"] = overheat, ["status"] = "Open" })).ShouldBe($$"""
            {"count":1,"alerts":[{"id":"{{open}}","alertRuleId":"{{overheat}}","assetId":"{{truck}}","severity":"Critical","status":"Open","message":"Engine temp 108.4 °C, above 105 (clears below 100)","raisedAt":"{{Iso(t.AddHours(-1))}}"}]}
            """);
    }

    [Fact]
    public async Task List_alerts_refuses_a_filter_of_its_own_only_when_the_API_cut_the_list_short()
    {
        await using var api = DemoApi();
        using var admin = await AdminClientAsync(api);
        var truck = await CreateAsync(admin, "/assets", new { name = "Truck 7", type = "Truck" });
        var silent = await CreateAsync(admin, "/alert-rules", Silent(truck));
        // One more Offline Alert than the API's newest-first list returns, one a minute.
        var now = WholeSecondsNow();
        await using (var database = await OpenDatabaseAsync())
        {
            await SqlAsync(database, """
                INSERT INTO alerts (id, alert_rule_id, asset_id, severity, message, status, raised_at, created_at, resolved_at, resolve_reason, from_backlog)
                SELECT gen_random_uuid(), @p0, @p1, 'Critical', 'No Reading received for 60 s', 'Resolved', @p2 - make_interval(mins => i), now(), now(), 'Cleared', false
                FROM generate_series(1, 501) i
                """, Guid.Parse(silent), Guid.Parse(truck), now);
        }

        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);

        var everything = JsonElement.Parse(await CallAsync(client, "list_alerts"));
        var resolvedOnTruck = JsonElement.Parse(await CallAsync(client, "list_alerts", new() { ["status"] = "Resolved", ["assetId"] = truck }));
        var ofRule = await client.CallToolAsync("list_alerts", new Dictionary<string, object?> { ["alertRuleId"] = silent }, cancellationToken: CancellationToken);
        // The 500th Alert returned is about 8.3 h old, so a range from 10 h ago needs Alerts the API did not return.
        var pastTheOldest = await client.CallToolAsync(
            "list_alerts", new Dictionary<string, object?> { ["from"] = Iso(now.AddHours(-10)), ["to"] = Iso(now) }, cancellationToken: CancellationToken);
        var lastHour = JsonDocument.Parse(await CallAsync(client, "list_alerts", new() { ["from"] = Iso(now.AddHours(-1)), ["to"] = Iso(now) })).RootElement;

        // The API applies these filters, so its total is the count.
        foreach (var counted in new[] { everything, resolvedOnTruck })
        {
            counted.GetProperty("count").GetInt32().ShouldBe(501);
            counted.GetProperty("alerts").GetArrayLength().ShouldBe(50);
        }

        // The API does not know these, and the list it cut short may miss some of their Alerts.
        foreach (var refused in new[] { ofRule, pastTheOldest })
        {
            refused.IsError.ShouldBe(true);
            refused.Content.OfType<TextContentBlock>().Single().Text.ShouldContain("this call needs older ones, so its count is unknown");
        }

        // The exact count comes with only the newest 50.
        lastHour.GetProperty("count").GetInt32().ShouldBe(60);
        lastHour.GetProperty("alerts").GetArrayLength().ShouldBe(50);

        // Exactly as many Alerts as the API lists: nothing is cut off, so the same calls are answered.
        await using (var database = await OpenDatabaseAsync())
        {
            await SqlAsync(database, "DELETE FROM alerts WHERE raised_at = (SELECT min(raised_at) FROM alerts)");
        }

        foreach (var arguments in new Dictionary<string, object?>[] { new() { ["alertRuleId"] = silent }, new() { ["from"] = Iso(now.AddHours(-10)), ["to"] = Iso(now) } })
        {
            JsonElement.Parse(await CallAsync(client, "list_alerts", arguments)).GetProperty("count").GetInt32().ShouldBe(500);
        }
    }

    [Fact]
    public async Task The_Asset_Status_descriptions_say_an_Alerting_Asset_can_be_silent()
    {
        await using var api = DemoApi();
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);

        var tools = await client.ListToolsAsync(cancellationToken: CancellationToken);

        foreach (var name in new[] { "get_asset", "list_live_assets" })
        {
            tools.Single(tool => tool.Name == name).Description.ShouldContain("even if its Device is silent");
        }
    }

    [Fact]
    public async Task Get_readings_returns_an_Assets_Readings_in_the_range_by_Device_time()
    {
        await using var api = DemoApi();
        using var admin = await AdminClientAsync(api);
        var (_, truck) = await AttachedDeviceAsync(admin);
        var t = WholeSecondsNow();
        await WriteAsync([Received(0, t, 90), Received(1, t.AddSeconds(1), 0), Received(2, t.AddSeconds(2), 92)]);
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);

        var readings = await CallAsync(client, "get_readings", new() { ["assetId"] = truck, ["from"] = Iso(t), ["to"] = Iso(t.AddSeconds(2)) });

        readings.ShouldBe($$"""
            {"readings":[{"deviceTime":"{{Iso(t)}}","latitude":51.5,"longitude":-0.12,"engineTempC":90},{"deviceTime":"{{Iso(t.AddSeconds(1))}}","latitude":51.5,"longitude":-0.12,"engineTempC":0}]}
            """);
    }

    [Fact]
    public async Task Get_readings_thins_a_long_range_to_at_most_100_Readings()
    {
        await using var api = DemoApi();
        using var admin = await AdminClientAsync(api);
        var (_, truck) = await AttachedDeviceAsync(admin);
        var t = WholeSecondsNow();
        await WriteAsync([.. Enumerable.Range(0, 150).Select(i => Received(i, t.AddSeconds(i), 90))]);
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);

        var result = JsonDocument.Parse(await CallAsync(client, "get_readings", new() { ["assetId"] = truck, ["from"] = Iso(t), ["to"] = Iso(t.AddHours(1)) })).RootElement;
        var readings = result.GetProperty("readings").EnumerateArray().Select(reading => reading.GetProperty("deviceTime").GetDateTimeOffset()).ToArray();

        result.GetProperty("thinned").GetBoolean().ShouldBeTrue();
        readings.Length.ShouldBe(100);
        readings[0].ShouldBe(t);
        readings[^1].ShouldBe(t.AddSeconds(149));
    }

    [Theory]
    [InlineData(100, 0, 100, false)]
    // The last Reading comes an hour after the rest, so most slices hold none.
    [InlineData(101, 3600, 4, true)]
    public async Task Get_readings_says_it_thinned_only_when_Readings_were_left_out(int held, int gapSeconds, int returned, bool thinned)
    {
        await using var api = DemoApi();
        using var admin = await AdminClientAsync(api);
        var (_, truck) = await AttachedDeviceAsync(admin);
        var t = WholeSecondsNow();
        await WriteAsync([.. Enumerable.Range(0, held).Select(i => Received(i, t.AddSeconds(i == held - 1 ? i + gapSeconds : i), 90))]);
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);

        var result = JsonElement.Parse(await CallAsync(client, "get_readings", new() { ["assetId"] = truck, ["from"] = Iso(t), ["to"] = Iso(t.AddHours(2)) }));

        result.GetProperty("readings").GetArrayLength().ShouldBe(returned);
        result.TryGetProperty("thinned", out _).ShouldBe(thinned);
    }

    [Theory]
    [InlineData(2, "true", true)]
    [InlineData(100, "false", false)]
    [InlineData(100, null, false)]
    public async Task Get_readings_takes_thinned_from_the_API_and_not_from_the_count(int returned, string? header, bool thinned)
    {
        await using var api = DemoApi();
        await using var mcp = McpServerFor(api, WithPrimaryHandler(new CannedReadingsHandler(api.Server.CreateHandler(), returned, header)));
        await using var client = await ConnectAsync(mcp);

        var result = JsonElement.Parse(await CallAsync(
            client, "get_readings", new() { ["assetId"] = Guid.NewGuid(), ["from"] = "2026-11-01T00:00:00Z", ["to"] = "2026-11-02T00:00:00Z" }));

        result.GetProperty("readings").GetArrayLength().ShouldBe(returned);
        result.TryGetProperty("thinned", out _).ShouldBe(thinned);
    }

    [Theory]
    [InlineData("get_readings", """{"assetId":"00000000-0000-0000-0000-000000000184","from":"2026-11-01T00:00:00Z","to":"2026-11-02T00:00:00Z"}""", "No Asset has id 00000000-0000-0000-0000-000000000184")]
    [InlineData("get_readings", """{"assetId":"00000000-0000-0000-0000-000000000184","from":"2026-11-02T00:00:00Z","to":"2026-11-01T00:00:00Z"}""", "to must be after from")]
    [InlineData("get_readings", """{"assetId":"00000000-0000-0000-0000-000000000184","from":"2026-10-01T00:00:00Z","to":"2026-11-02T00:00:00Z"}""", "at most 31 days")]
    [InlineData("list_alerts", """{"assetId":"00000000-0000-0000-0000-000000000184"}""", "No Asset has id 00000000-0000-0000-0000-000000000184")]
    [InlineData("list_alerts", """{"alertRuleId":"00000000-0000-0000-0000-000000000184"}""", "No Alert Rule has id 00000000-0000-0000-0000-000000000184")]
    [InlineData("list_alerts", """{"status":"Closed"}""", "status must be Active, Open, Acknowledged or Resolved")]
    [InlineData("list_alerts", """{"from":"2026-11-01T00:00:00Z"}""", "Give both from and to, or neither")]
    [InlineData("list_alerts", """{"from":"2026-11-01T00:00:00Z","to":"2026-11-01T00:00:00Z"}""", "to must be after from")]
    [InlineData("list_alerts", """{"from":"2026-10-01T00:00:00Z","to":"2026-11-02T00:00:00Z"}""", "at most 31 days")]
    public async Task Invalid_arguments_are_a_tool_error_that_says_what_is_wrong(string tool, string arguments, string error)
    {
        await using var api = DemoApi();
        await using var mcp = McpServerFor(api);
        await using var client = await ConnectAsync(mcp);

        var result = await client.CallToolAsync(
            tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments), cancellationToken: CancellationToken);

        result.IsError.ShouldBe(true);
        result.Content.OfType<TextContentBlock>().Single().Text.ShouldContain(error);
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

    // Now rounded up to a whole second, so a time written as JSON reads back the same and a Reading at it falls after
    // an Attachment made just before.
    private static DateTimeOffset WholeSecondsNow() =>
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1);

    // How System.Text.Json writes a UTC time, the form the tools return.
    private static string Iso(DateTimeOffset time) => JsonSerializer.Serialize(time).Trim('"');

    private static object Square(double lon, double lat) =>
        new { type = "Polygon", coordinates = new[] { new[] { new[] { lon, lat }, [lon + 0.01, lat], [lon + 0.01, lat + 0.01], [lon, lat + 0.01], [lon, lat] } } };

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

    /// <summary>Answers every GET with <paramref name="count"/> Readings and the given X-Thinned header; the API answers the sign-in.</summary>
    private sealed class CannedReadingsHandler(HttpMessageHandler inner, int count, string? thinned) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get)
            {
                return await base.SendAsync(request, cancellationToken);
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(Enumerable.Repeat(new { deviceTime = DateTimeOffset.UnixEpoch, latitude = 51.5, longitude = -0.12 }, count)),
            };
            if (thinned is not null)
            {
                response.Headers.Add("X-Thinned", thinned);
            }

            return response;
        }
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
