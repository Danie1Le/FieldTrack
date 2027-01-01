using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FieldTrack.Api.Auth;
using FieldTrack.Api.Ingest;
using FieldTrack.Api.Live;
using FieldTrack.Domain.Telemetry;
using FieldTrack.Infrastructure.Ingest;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace FieldTrack.IntegrationTests;

public sealed class LiveTests(FieldTrackFixture fixture) : IntegrationTest(fixture)
{
    [Fact]
    public async Task The_dashboard_read_lists_Assets_with_Asset_Status_and_their_latest_Reading()
    {
        using var admin = await AdminClientAsync();
        await CreateAsync(admin, "/assets", new { name = "Spare generator", type = "Generator" });
        await AttachedDeviceAsync(admin, "TRK-001");
        await AttachedDeviceAsync(admin, "TRK-002");
        var (_, alerting) = await AttachedDeviceAsync(admin, "TRK-003");
        var (_, archived) = await AttachedDeviceAsync(admin, "TRK-004");
        await CreateAsync(admin, "/alert-rules", Overheat(alerting));
        var t = DateTimeOffset.UtcNow.AddSeconds(1);
        // The newest by Device time is the latest, even when an older one is stored after it.
        await WriteAsync(Received("TRK-002", 0, t.AddSeconds(2), 90, lat: 51.6), Received("TRK-003", 0, t, 110), Received("TRK-004", 0, t, 90));
        await WriteAsync(Received("TRK-002", 1, t.AddSeconds(1), 95, lat: 51.4));
        // An Asset with Readings is Archived, not removed.
        (await admin.DeleteAsync($"/assets/{archived}", CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var assets = (await ListAsync(admin, "/assets/live")).ToDictionary(asset => asset.GetProperty("name").GetString()!);

        assets.ShouldNotContainKey("Asset of TRK-004");
        assets["Spare generator"].GetProperty("status").GetString().ShouldBe("NoDevice");
        assets["Spare generator"].GetProperty("latest").ValueKind.ShouldBe(JsonValueKind.Null);
        assets.Values.ShouldAllBe(asset => !asset.GetProperty("silent").GetBoolean());
        // Attached moments ago and silent since: its 120 s have not run out (Offline itself is tested in Domain).
        assets["Asset of TRK-001"].GetProperty("status").GetString().ShouldBe("Normal");
        assets["Asset of TRK-001"].GetProperty("lastReceivedAt").ValueKind.ShouldBe(JsonValueKind.Null);
        assets["Asset of TRK-003"].GetProperty("status").GetString().ShouldBe("Alerting");
        var normal = assets["Asset of TRK-002"];
        normal.GetProperty("status").GetString().ShouldBe("Normal");
        normal.GetProperty("lastReceivedAt").GetDateTimeOffset().ShouldBeGreaterThan(t.AddMinutes(-1));
        var latest = normal.GetProperty("latest");
        latest.GetProperty("sequenceNumber").GetInt64().ShouldBe(0);
        latest.GetProperty("deviceSerialNumber").GetString().ShouldBe("TRK-002");
        latest.GetProperty("latitude").GetDouble().ShouldBe(51.6, tolerance: 1e-9);
        latest.GetProperty("longitude").GetDouble().ShouldBe(-0.12, tolerance: 1e-9);
        latest.GetProperty("engineTempC").GetSingle().ShouldBe(90);
        // Same shape and values as the history read's newest Reading.
        var from = Uri.EscapeDataString(t.AddMinutes(-1).ToString("O"));
        var to = Uri.EscapeDataString(t.AddMinutes(1).ToString("O"));
        var history = await ListAsync(admin, $"/assets/{normal.GetProperty("id").GetString()}/readings?from={from}&to={to}");
        latest.GetRawText().ShouldBe(history[^1].GetRawText());
    }

    [Fact]
    public async Task Anyone_signed_in_connects_to_the_hub_with_the_access_token_query_parameter_and_nobody_else()
    {
        using var admin = await AdminClientAsync();
        await AuthClient.CreateUserAsync(admin, "operator@fieldtrack.test", "Operator", "Operator-pass-1");
        var operatorTokens = await AuthClient.SignInAsync(Fixture.Api.CreateClient(), "operator@fieldtrack.test", "Operator-pass-1");

        await using (await LiveClient.ConnectAsync(Fixture.Api, operatorTokens.AccessToken))
        {
        }

        (await Should.ThrowAsync<HttpRequestException>(() => LiveClient.ConnectAsync(Fixture.Api, accessToken: null)))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Should.ThrowAsync<HttpRequestException>(() => LiveClient.ConnectAsync(Fixture.Api, "not-a-token")))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task An_Alert_update_reaches_every_dashboard_with_its_Asset_Status()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin, "TRK-007");
        await AttachedDeviceAsync(admin, "TRK-008");
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        await WriteAsync(Received("TRK-007", 0, DateTimeOffset.UtcNow.AddSeconds(1), 110));
        var alert = (await ListAsync(admin, "/alerts")).ShouldHaveSingleItem().GetProperty("id").GetString()!;
        await using var first = await LiveClient.ConnectAsync(Fixture.Api, Token(admin));
        await using var second = await LiveClient.ConnectAsync(Fixture.Api, Token(admin));

        // What Acknowledge and Resolve (#31) call once their change commits.
        await Fixture.Api.Services.GetRequiredService<LivePush>().AlertUpdatedAsync(Guid.Parse(alert), CancellationToken);

        foreach (var client in new[] { first, second })
        {
            var updated = await client.NextAsync(LiveHub.AlertUpdated);
            updated.GetProperty("id").GetString().ShouldBe(alert);
            updated.GetProperty("status").GetString().ShouldBe("Open");
            // Only the Alert's Asset, not TRK-008's.
            var assets = await client.NextAsync(LiveHub.AssetsUpdated);
            var pushed = assets.EnumerateArray().ShouldHaveSingleItem();
            pushed.GetProperty("id").GetString().ShouldBe(asset);
            pushed.GetProperty("status").GetString().ShouldBe("Alerting");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_Archived_Asset_leaves_every_dashboard(bool withActiveAlert)
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin, "TRK-015");
        if (withActiveAlert)
        {
            await CreateAsync(admin, "/alert-rules", Overheat(asset));
        }

        await WriteAsync(Received("TRK-015", 0, DateTimeOffset.UtcNow.AddSeconds(1), 110));
        await using var first = await LiveClient.ConnectAsync(Fixture.Api, Token(admin));
        await using var second = await LiveClient.ConnectAsync(Fixture.Api, Token(admin));

        (await admin.DeleteAsync($"/assets/{asset}", CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        foreach (var client in new[] { first, second })
        {
            (await client.NextAsync(LiveHub.AssetsRemoved)).EnumerateArray().ShouldHaveSingleItem().GetString().ShouldBe(asset);
        }
    }

    [Fact]
    public async Task Creating_editing_and_deleting_an_Asset_reach_the_dashboards()
    {
        using var admin = await AdminClientAsync();
        await using var live = await LiveClient.ConnectAsync(Fixture.Api, Token(admin));

        var asset = await CreateAsync(admin, "/assets", new { name = "Spare generator", type = "Generator" });
        var created = (await live.NextAsync(LiveHub.AssetsUpdated)).EnumerateArray().ShouldHaveSingleItem();
        (await admin.PutAsJsonAsync($"/assets/{asset}", new { name = "Standby generator", type = "Generator" }, CancellationToken)).EnsureSuccessStatusCode();
        var edited = (await live.NextAsync(LiveHub.AssetsUpdated)).EnumerateArray().ShouldHaveSingleItem();
        // No history, so it is deleted outright: gone from the dashboards all the same.
        (await admin.DeleteAsync($"/assets/{asset}", CancellationToken)).EnsureSuccessStatusCode();
        var removed = await live.NextAsync(LiveHub.AssetsRemoved);

        created.GetProperty("id").GetString().ShouldBe(asset);
        created.GetProperty("status").GetString().ShouldBe("NoDevice");
        edited.GetProperty("name").GetString().ShouldBe("Standby generator");
        removed.EnumerateArray().ShouldHaveSingleItem().GetString().ShouldBe(asset);
    }

    [Fact]
    public async Task Attach_detach_and_Device_delete_reach_the_dashboards_with_the_Asset_Status()
    {
        using var admin = await AdminClientAsync();
        var asset = await CreateAsync(admin, "/assets", new { name = "Haul truck 15", type = "Truck" });
        var first = await CreateAsync(admin, "/devices", new { serialNumber = "TRK-016" });
        var second = await CreateAsync(admin, "/devices", new { serialNumber = "TRK-017" });
        await using var live = await LiveClient.ConnectAsync(Fixture.Api, Token(admin));
        async Task<string?> StatusPushedAsync() =>
            (await live.NextAsync(LiveHub.AssetsUpdated)).EnumerateArray().ShouldHaveSingleItem().GetProperty("status").GetString();

        var attachment = await CreateAsync(admin, "/attachments", new { deviceId = first, assetId = asset });
        var attached = await StatusPushedAsync();
        (await admin.PostAsync($"/attachments/{attachment}/detach", null, CancellationToken)).EnsureSuccessStatusCode();
        var detached = await StatusPushedAsync();
        await CreateAsync(admin, "/attachments", new { deviceId = second, assetId = asset });
        await StatusPushedAsync();
        (await admin.DeleteAsync($"/devices/{second}", CancellationToken)).EnsureSuccessStatusCode();
        var deviceDeleted = await StatusPushedAsync();

        attached.ShouldBe("Normal");
        detached.ShouldBe("NoDevice");
        deviceDeleted.ShouldBe("NoDevice");
    }

    [Fact]
    public async Task Every_Alert_Rule_and_Asset_Group_change_tells_the_dashboards_to_reload_them()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin, "TRK-018");
        await using var live = await LiveClient.ConnectAsync(Fixture.Api, Token(admin));

        var rule = await CreateAsync(admin, "/alert-rules", Overheat(asset));
        await live.NextAsync(LiveHub.AlertRulesChanged);
        (await admin.PutAsJsonAsync($"/alert-rules/{rule}", Overheat(asset), CancellationToken)).EnsureSuccessStatusCode();
        await live.NextAsync(LiveHub.AlertRulesChanged);
        (await admin.DeleteAsync($"/alert-rules/{rule}", CancellationToken)).EnsureSuccessStatusCode();
        await live.NextAsync(LiveHub.AlertRulesChanged);
        var group = await CreateAsync(admin, "/asset-groups", new { name = "North yard" });
        await live.NextAsync(LiveHub.AssetGroupsChanged);
        (await admin.PutAsJsonAsync($"/asset-groups/{group}", new { name = "South yard" }, CancellationToken)).EnsureSuccessStatusCode();
        await live.NextAsync(LiveHub.AssetGroupsChanged);
        (await admin.DeleteAsync($"/asset-groups/{group}", CancellationToken)).EnsureSuccessStatusCode();
        await live.NextAsync(LiveHub.AssetGroupsChanged);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Archiving_or_deleting_an_Asset_with_Alert_Rules_of_its_own_tells_the_dashboards_to_reload_them(bool archived, bool ruleEnabled)
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin, "TRK-019");
        await CreateAsync(admin, "/alert-rules", Overheat(asset, enabled: ruleEnabled));
        if (archived)
        {
            await WriteAsync(Received("TRK-019", 0, DateTimeOffset.UtcNow.AddSeconds(1), 90));
        }

        await using var live = await LiveClient.ConnectAsync(Fixture.Api, Token(admin));

        (await admin.DeleteAsync($"/assets/{asset}", CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        await live.NextAsync(LiveHub.AlertRulesChanged);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Archiving_or_deleting_an_Asset_with_only_its_Asset_Groups_Alert_Rules_does_not_reload_them(bool archived)
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin, "TRK-020");
        var (_, other) = await AttachedDeviceAsync(admin, "TRK-021");
        var group = await CreateAsync(admin, "/asset-groups", new { name = "North yard" });
        (await admin.PutAsJsonAsync($"/assets/{asset}", new { name = "Grouped truck", type = "Truck", assetGroupId = group }, CancellationToken)).EnsureSuccessStatusCode();
        await CreateAsync(admin, "/alert-rules", Overheat(assetId: null, assetGroupId: group));
        await CreateAsync(admin, "/alert-rules", Overheat(other));
        if (archived)
        {
            await WriteAsync(Received("TRK-020", 0, DateTimeOffset.UtcNow.AddSeconds(1), 90));
        }

        await using var live = await LiveClient.ConnectAsync(Fixture.Api, Token(admin));

        (await admin.DeleteAsync($"/assets/{asset}", CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        // Pushes arrive in order, so one this change sent would come before the next change's.
        await CreateAsync(admin, "/asset-groups", new { name = "South yard" });

        (await live.NextAsync()).Name.ShouldBe(LiveHub.AssetsRemoved);
        (await live.NextAsync()).Name.ShouldBe(LiveHub.AssetGroupsChanged);
    }

    [Fact]
    public async Task A_breach_published_over_MQTT_is_pushed_after_commit_with_the_Asset_and_its_clear_as_an_Alert_update()
    {
        await using var api = await StartIngestAsync();
        using var admin = await AdminClientAsync(api);
        var (_, asset) = await AttachedDeviceAsync(admin, "TRK-007");
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        await using var live = await LiveClient.ConnectAsync(api, Token(admin));
        await using var publisher = await TelemetryPublisher.ConnectAsync(Fixture);
        var t = DateTimeOffset.UtcNow.AddSeconds(1);

        await publisher.PublishAsync("TRK-007", TelemetryPublisher.Payload(1, 0, t, lat: 51.6, more: ",\"engineTempC\":110"));
        var raised = await live.NextAsync(LiveHub.AlertRaised);
        var breached = (await live.NextAsync(LiveHub.AssetsUpdated)).EnumerateArray().ShouldHaveSingleItem();
        await publisher.PublishAsync("TRK-007", TelemetryPublisher.Payload(1, 1, t.AddSeconds(1), more: ",\"engineTempC\":90"));
        var resolved = await live.NextAsync(LiveHub.AlertUpdated);
        var cleared = (await live.NextAsync(LiveHub.AssetsUpdated)).EnumerateArray().ShouldHaveSingleItem();

        raised.GetProperty("assetId").GetString().ShouldBe(asset);
        raised.GetProperty("status").GetString().ShouldBe("Open");
        breached.GetProperty("id").GetString().ShouldBe(asset);
        breached.GetProperty("status").GetString().ShouldBe("Alerting");
        breached.GetProperty("latest").GetProperty("latitude").GetDouble().ShouldBe(51.6, tolerance: 1e-9);
        resolved.GetProperty("id").GetString().ShouldBe(raised.GetProperty("id").GetString());
        resolved.GetProperty("status").GetString().ShouldBe("Resolved");
        resolved.GetProperty("resolveReason").GetString().ShouldBe("Cleared");
        cleared.GetProperty("status").GetString().ShouldBe("Normal");
        cleared.GetProperty("latest").GetProperty("sequenceNumber").GetInt64().ShouldBe(1);
    }

    [Fact]
    public async Task Batches_within_250_ms_reach_the_dashboards_in_one_Asset_push_and_an_Alert_does_not_wait_for_it()
    {
        // The clock moves only when the test moves it.
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var api = await StartIngestAsync(time);
        using var admin = await AdminClientAsync(api);
        var (_, waiting) = await AttachedDeviceAsync(admin, "TRK-020");
        var (_, alsoWaiting) = await AttachedDeviceAsync(admin, "TRK-021");
        var (_, breaching) = await AttachedDeviceAsync(admin, "TRK-022");
        await CreateAsync(admin, "/alert-rules", Overheat(breaching));
        await using var live = await LiveClient.ConnectAsync(api, Token(admin));
        await using var publisher = await TelemetryPublisher.ConnectAsync(Fixture);

        await PublishBatchAsync(api, publisher, "TRK-020", time);
        await PublishBatchAsync(api, publisher, "TRK-021", time);
        await publisher.PublishAsync("TRK-022", TelemetryPublisher.Payload(1, 0, time.GetUtcNow(), more: ",\"engineTempC\":110"));
        var first = await live.NextAsync();
        var second = await live.NextAsync();
        time.Advance(IngestWorker.PushAssetsEvery);
        var third = await live.NextAsync();

        first.Name.ShouldBe(LiveHub.AlertRaised);
        second.Name.ShouldBe(LiveHub.AssetsUpdated);
        var alerting = second.Payload.EnumerateArray().ShouldHaveSingleItem();
        alerting.GetProperty("id").GetString().ShouldBe(breaching);
        alerting.GetProperty("status").GetString().ShouldBe("Alerting");
        // Nothing was published after the breach, so this is also the last change before ingest went quiet.
        third.Name.ShouldBe(LiveHub.AssetsUpdated);
        AssetIds(third.Payload).ShouldBe([waiting, alsoWaiting, breaching], ignoreOrder: true);
    }

    [Fact]
    public async Task Stopping_ingest_pushes_the_Assets_still_waiting()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var api = await StartIngestAsync(time);
        using var admin = await AdminClientAsync(api);
        var (_, asset) = await AttachedDeviceAsync(admin, "TRK-023");
        await using var live = await LiveClient.ConnectAsync(api, Token(admin));
        await using var publisher = await TelemetryPublisher.ConnectAsync(Fixture);
        await PublishBatchAsync(api, publisher, "TRK-023", time);

        // The clock never moves, so only the stop can send it.
        await Worker(api.Services).StopAsync(CancellationToken);

        var (name, payload) = await live.NextAsync();
        name.ShouldBe(LiveHub.AssetsUpdated);
        AssetIds(payload).ShouldBe([asset]);
    }

    [Fact]
    public async Task An_Admin_change_is_pushed_at_once_while_Assets_from_ingest_wait()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var api = await StartIngestAsync(time);
        using var admin = await AdminClientAsync(api);
        await AttachedDeviceAsync(admin, "TRK-024");
        await using var live = await LiveClient.ConnectAsync(api, Token(admin));
        await using var publisher = await TelemetryPublisher.ConnectAsync(Fixture);
        await PublishBatchAsync(api, publisher, "TRK-024", time);

        var created = await CreateAsync(admin, "/assets", new { name = "Spare generator", type = "Generator" });

        // The clock never moved, so the Asset from ingest still waits.
        var (name, payload) = await live.NextAsync();
        name.ShouldBe(LiveHub.AssetsUpdated);
        AssetIds(payload).ShouldBe([created]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ingest_keeps_committing_while_the_push_stalls_or_throws(bool stalled)
    {
        // Set up on a working host: the attach pushes too, and a stalled push would hold its response.
        using var admin = await AdminClientAsync();
        var (device, _) = await AttachedDeviceAsync(admin, "TRK-011");
        var hub = stalled ? BrokenLiveHub.Stalled() : BrokenLiveHub.Throwing();
        await using var api = await StartIngestAsync(services: services => services.AddSingleton<HubLifetimeManager<LiveHub>>(hub));
        await using var publisher = await TelemetryPublisher.ConnectAsync(Fixture);
        await using var database = await OpenDatabaseAsync();
        var t = DateTimeOffset.UtcNow.AddSeconds(1);

        await publisher.PublishAsync("TRK-011", TelemetryPublisher.Payload(1, 0, t));
        await hub.Sent.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken);
        // A later batch, published while the first push is still stuck or after it failed.
        await publisher.PublishAsync("TRK-011", TelemetryPublisher.Payload(1, 1, t.AddSeconds(1)));

        (await EventuallyAsync(() => SqlAsync(database, "SELECT count(*) FROM readings WHERE device_id = @p0", Guid.Parse(device)), n => n is 2L))
            .ShouldBe(2L);
        // Nor does it hold up the stop: the worker gives up on the push long before the host's 30 s run out.
        await Worker(api.Services).StopAsync(CancellationToken).WaitAsync(TimeSpan.FromSeconds(15), CancellationToken);
    }

    [Fact]
    public async Task A_redelivered_batch_changes_nothing_to_push()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin, "TRK-012");
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        var t = DateTimeOffset.UtcNow.AddSeconds(1);
        ReceivedReading[] batch = [Received("TRK-012", 0, t, 110), Received("TRK-012", 1, t.AddSeconds(1), 90)];
        (await WriteAsync(batch)).AssetIds.ShouldBe([Guid.Parse(asset)]);

        var redelivered = await WriteAsync([.. batch.Select(reading => reading with { Redelivered = true })]);

        redelivered.AssetIds.ShouldBeEmpty();
        redelivered.RaisedAlertIds.ShouldBeEmpty();
        redelivered.ResolvedAlertIds.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_Alert_raised_and_Resolved_in_one_batch_is_reported_raised_once_and_not_resolved()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin, "TRK-013");
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        var t = DateTimeOffset.UtcNow.AddSeconds(1);

        var written = await WriteAsync(Received("TRK-013", 0, t, 110), Received("TRK-013", 1, t.AddSeconds(1), 90));

        var alert = (await ListAsync(admin, "/alerts")).ShouldHaveSingleItem();
        alert.GetProperty("status").GetString().ShouldBe("Resolved");
        written.RaisedAlertIds.ShouldBe([alert.GetProperty("id").GetGuid()]);
        written.ResolvedAlertIds.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_Asset_quiet_for_days_still_shows_its_latest_Reading()
    {
        var time = new AdjustableTimeProvider();
        await using var api = Fixture.Api.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(time)));
        using var admin = await AdminClientAsync(api);
        // Attached three days ago, so a Reading from two days ago is stamped with the Asset.
        time.Offset = TimeSpan.FromDays(-3);
        var (_, asset) = await AttachedDeviceAsync(admin, "TRK-014");
        var t = DateTimeOffset.UtcNow.AddDays(-2);
        (await WriteAsync(Received("TRK-014", 0, t.AddSeconds(-1), 80), Received("TRK-014", 1, t, 85))).AssetIds.ShouldBe([Guid.Parse(asset)]);
        time.Offset = TimeSpan.Zero;

        var live = (await ListAsync(admin, "/assets/live")).Single(a => a.GetProperty("id").GetString() == asset);

        live.GetProperty("latest").GetProperty("sequenceNumber").GetInt64().ShouldBe(1);
    }

    [Fact]
    public async Task An_Alert_raised_and_Resolved_in_one_commit_goes_as_updated_not_raised()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin, "TRK-009");
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        var t = DateTimeOffset.UtcNow.AddSeconds(1);
        await WriteAsync(Received("TRK-009", 0, t, 110));
        await WriteAsync(Received("TRK-009", 1, t.AddSeconds(1), 90));
        var alert = (await ListAsync(admin, "/alerts")).ShouldHaveSingleItem();
        alert.GetProperty("status").GetString().ShouldBe("Resolved");
        var id = Guid.Parse(alert.GetProperty("id").GetString()!);
        await using var client = await LiveClient.ConnectAsync(Fixture.Api, Token(admin));

        await Fixture.Api.Services.GetRequiredService<LivePush>().PushAsync([], [id], [id], CancellationToken);

        var (name, payload) = await client.NextAsync();
        name.ShouldBe(LiveHub.AlertUpdated);
        payload.GetProperty("id").GetGuid().ShouldBe(id);
        (await client.NextAsync()).Name.ShouldBe(LiveHub.AssetsUpdated);
    }

    [Fact]
    public async Task A_failed_push_is_logged_and_never_reaches_the_caller()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin, "TRK-010");
        var hub = BrokenLiveHub.Throwing();
        await using var api = Fixture.Api.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<HubLifetimeManager<LiveHub>>(hub)));

        await Should.NotThrowAsync(() => api.Services.GetRequiredService<LivePush>().PushAsync([Guid.Parse(asset)], [], [], CancellationToken));
        hub.Sent.IsCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task A_WebSocket_connection_closes_when_its_access_token_expires()
    {
        // Issue a token with 5 s left, then put the clock right so only the token is old.
        var time = new AdjustableTimeProvider { Offset = -(TokenService.AccessTokenLifetime - TimeSpan.FromSeconds(5)) };
        await using var api = Fixture.Api.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(time)));
        var tokens = await AuthClient.SignInAsync(api.CreateClient(), FieldTrackApiFactory.AdminEmail, FieldTrackApiFactory.AdminPassword);
        time.Offset = TimeSpan.Zero;

        await using var client = await LiveClient.ConnectAsync(api, tokens.AccessToken, webSockets: true);

        client.Closed.IsCompleted.ShouldBeFalse();
        await client.Closed.WaitAsync(TimeSpan.FromSeconds(20), CancellationToken);
    }

    private static IngestWorker Worker(IServiceProvider services) => services.GetServices<IHostedService>().OfType<IngestWorker>().Single();

    private static IEnumerable<string?> AssetIds(JsonElement assets) => assets.EnumerateArray().Select(asset => asset.GetProperty("id").GetString());

    // Publishes the Device's first Reading and waits until its batch committed, so the next message is another batch.
    private static async Task PublishBatchAsync(WebApplicationFactory<Program> api, TelemetryPublisher publisher, string serialNumber, TimeProvider time)
    {
        using var batches = new InstrumentRecorder(api.Services, IngestMetrics.MeterName, IngestMetrics.BatchSizeInstrument);
        await publisher.PublishAsync(serialNumber, TelemetryPublisher.Payload(1, 0, time.GetUtcNow()));
        (await EventuallyAsync(() => Task.FromResult(batches.Total), total => total == 1)).ShouldBe(1);
    }

    private static string Token(HttpClient client) => client.DefaultRequestHeaders.Authorization!.Parameter!;

    private async Task<WrittenBatch> WriteAsync(params ReceivedReading[] readings)
    {
        await using var writer = await ReadingWriter.OpenAsync(Fixture.Api.Services.GetRequiredService<NpgsqlDataSource>(), TimeProvider.System, CancellationToken);
        return await writer.WriteAsync(readings, [], CancellationToken);
    }

    // Device time must come after the Attachment's server-time start for the Reading to be stamped with the Asset.
    private static ReceivedReading Received(string serialNumber, long seq, DateTimeOffset deviceTime, float engineTempC, double lat = 51.5) =>
        new(TelemetryPublisher.TopicOf(serialNumber), serialNumber,
            new Reading(1, seq, DateTimeOffset.FromUnixTimeMilliseconds(deviceTime.ToUnixTimeMilliseconds()), lat, -0.12, null, engineTempC, null, null, null),
            DateTimeOffset.UtcNow, [(byte)seq], Redelivered: false);

    private static object Overheat(string? assetId, string? assetGroupId = null, bool enabled = true) => new
    {
        name = "Engine overheat",
        kind = "Threshold",
        assetId,
        assetGroupId,
        severity = "Critical",
        sensor = "EngineTempC",
        @operator = "GreaterThan",
        threshold = 105,
        hysteresis = 5,
        enabled,
    };

    private static async Task<(string Device, string Asset)> AttachedDeviceAsync(HttpClient admin, string serialNumber)
    {
        var device = await CreateAsync(admin, "/devices", new { serialNumber });
        var asset = await CreateAsync(admin, "/assets", new { name = $"Asset of {serialNumber}", type = "Truck" });
        await CreateAsync(admin, "/attachments", new { deviceId = device, assetId = asset });
        return (device, asset);
    }
}
