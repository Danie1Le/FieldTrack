using System.Text.Json;
using FieldTrack.Infrastructure.Ingest;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FieldTrack.IntegrationTests;

public sealed class ThresholdAlertTests(FieldTrackFixture fixture) : AlertTest(fixture)
{
    [Fact]
    public async Task A_breach_published_over_MQTT_raises_an_Alert_and_a_clear_past_the_Hysteresis_resolves_it()
    {
        await using var api = await StartIngestAsync();
        using var admin = await AdminClientAsync(api);
        var (device, asset) = await AttachedDeviceAsync(admin);
        // Created while the worker runs: ingest picks up rules on its next batch.
        var rule = await CreateAsync(admin, "/alert-rules", Overheat(asset));
        var t = DateTimeOffset.UtcNow;
        await using var publisher = await TelemetryPublisher.ConnectAsync(Fixture);

        await publisher.PublishAsync("TRK-007", Temp(0, t, 108.4));
        var raised = await AlertsWhenAsync(admin, alerts => alerts.Length == 1);
        await publisher.PublishAsync("TRK-007", Temp(1, t.AddSeconds(1), 101));
        await publisher.PublishAsync("TRK-007", Temp(2, t.AddSeconds(2), 99.5));
        var resolved = await AlertsWhenAsync(admin, alerts => alerts.Any(alert => alert.GetProperty("status").GetString() == "Resolved"));

        var open = raised.Single();
        open.GetProperty("status").GetString().ShouldBe("Open");
        open.GetProperty("alertRuleId").GetString().ShouldBe(rule);
        open.GetProperty("assetId").GetString().ShouldBe(asset);
        open.GetProperty("reading").GetProperty("deviceId").GetString().ShouldBe(device);
        open.GetProperty("reading").GetProperty("sequenceNumber").GetInt64().ShouldBe(0);
        open.GetProperty("severity").GetString().ShouldBe("Critical");
        open.GetProperty("message").GetString().ShouldBe("Engine temp 108.4 °C, above 105 (clears below 100)");
        open.GetProperty("raisedAt").GetDateTimeOffset().ShouldBe(TelemetryPublisher.MillisUp(t));
        open.GetProperty("createdAt").GetDateTimeOffset().ShouldBeGreaterThan(t.AddMinutes(-1));
        var closed = resolved.Single();
        closed.GetProperty("id").GetString().ShouldBe(open.GetProperty("id").GetString());
        closed.GetProperty("resolvedAt").GetDateTimeOffset().ShouldBe(TelemetryPublisher.MillisUp(t.AddSeconds(2)));
        closed.GetProperty("resolveReason").GetString().ShouldBe("Cleared");
        closed.GetProperty("fromBacklog").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task Rule_state_survives_a_worker_restart_so_a_breach_that_still_holds_raises_nothing_new()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin);
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        var t = DateTimeOffset.UtcNow;
        await using var publisher = await TelemetryPublisher.ConnectAsync(Fixture);
        await using (await StartIngestAsync())
        {
            await publisher.PublishAsync("TRK-007", Temp(0, t, 110));
            await AlertsWhenAsync(admin, alerts => alerts.Length == 1);
        }

        await using var restarted = await StartIngestAsync();
        // Still breached, which raises only if the restarted worker forgot the state, then a clear.
        await publisher.PublishAsync("TRK-007", Temp(1, t.AddSeconds(1), 112));
        await publisher.PublishAsync("TRK-007", Temp(2, t.AddSeconds(2), 90));
        var alerts = await AlertsWhenAsync(admin, alerts => alerts.Any(alert => alert.GetProperty("status").GetString() == "Resolved"));

        var alert = alerts.ShouldHaveSingleItem();
        alert.GetProperty("reading").GetProperty("sequenceNumber").GetInt64().ShouldBe(0);
        alert.GetProperty("resolvedAt").GetDateTimeOffset().ShouldBe(TelemetryPublisher.MillisUp(t.AddSeconds(2)));
    }

    [Fact]
    public async Task An_Active_Alert_is_not_raised_again_and_clears_when_its_Device_starts_again_at_Boot_1_after_the_key_purge()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin);
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        await WriteAsync([Received(0, DateTimeOffset.UtcNow, 110, boot: 57)]);
        await PurgeKeysAsync(boot: 57);

        await WriteAsync([Received(0, DateTimeOffset.UtcNow, 111)]);
        var open = (await ListAsync(admin, "/alerts")).ShouldHaveSingleItem();
        await WriteAsync([Received(1, DateTimeOffset.UtcNow, 90)]);
        var cleared = (await ListAsync(admin, "/alerts")).ShouldHaveSingleItem();

        open.GetProperty("status").GetString().ShouldBe("Open");
        open.GetProperty("reading").GetProperty("boot").GetInt32().ShouldBe(57);
        cleared.GetProperty("resolveReason").GetString().ShouldBe("Cleared");
    }

    [Fact]
    public async Task A_manual_resolve_still_holds_back_a_second_Alert_after_the_key_purge_until_the_condition_clears()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin);
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        await WriteAsync([Received(0, DateTimeOffset.UtcNow, 110, boot: 57)]);
        var alert = (await ListAsync(admin, "/alerts")).ShouldHaveSingleItem().GetProperty("id").GetString();
        using (var resolved = await admin.PostAsync($"/alerts/{alert}/resolve", content: null, CancellationToken))
        {
            resolved.EnsureSuccessStatusCode();
        }

        await PurgeKeysAsync(boot: 57);

        await WriteAsync([Received(0, DateTimeOffset.UtcNow, 111)]);
        (await ListAsync(admin, "/alerts?active=true")).ShouldBeEmpty();
        await WriteAsync([Received(1, DateTimeOffset.UtcNow, 90)]);
        await WriteAsync([Received(2, DateTimeOffset.UtcNow, 110)]);
        (await ListAsync(admin, "/alerts?active=true")).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_rule_keeps_its_order_until_the_key_of_its_last_evaluated_Reading_is_gone_whatever_newer_keys_there_are()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin);
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        await WriteAsync([Received(0, DateTimeOffset.UtcNow, 90, boot: 57)]);

        await ForgetReadingsWithoutKeyAsync();
        await WriteAsync([Received(0, DateTimeOffset.UtcNow, 110)]);
        (await ListAsync(admin, "/alerts")).ShouldBeEmpty();

        await PurgeKeysAsync(boot: 57);
        await WriteAsync([Received(1, DateTimeOffset.UtcNow, 110)]);
        (await ListAsync(admin, "/alerts")).ShouldHaveSingleItem().GetProperty("reading").GetProperty("sequenceNumber").GetInt64().ShouldBe(1);
    }

    [Fact]
    public async Task A_rule_on_an_Asset_Group_raises_one_Alert_per_Asset_and_disabled_rules_raise_nothing()
    {
        await using var api = await StartIngestAsync();
        using var admin = await AdminClientAsync(api);
        var group = await CreateAsync(admin, "/asset-groups", new { name = "North quarry" });
        var (_, first) = await AttachedDeviceAsync(admin, "TRK-007", group);
        var (_, second) = await AttachedDeviceAsync(admin, "TRK-008", group);
        var (_, outside) = await AttachedDeviceAsync(admin, "TRK-009");
        await CreateAsync(admin, "/alert-rules", Overheat(assetGroupId: group));
        await CreateAsync(admin, "/alert-rules", Overheat(outside) with { enabled = false });
        var t = DateTimeOffset.UtcNow;
        await using var publisher = await TelemetryPublisher.ConnectAsync(Fixture);

        foreach (var serialNumber in new[] { "TRK-009", "TRK-007", "TRK-008" })
        {
            await publisher.PublishAsync(serialNumber, Temp(0, t, 120));
            await publisher.PublishAsync(serialNumber, Temp(1, t.AddSeconds(1), 121));
        }

        var alerts = await AlertsWhenAsync(admin, alerts => alerts.Length >= 2);

        alerts.Select(alert => alert.GetProperty("assetId").GetString()).Order().ShouldBe(new[] { first, second }.Order());
    }

    [Fact]
    public async Task A_Coverage_gap_backlog_published_one_Reading_at_a_time_resolves_its_breach_from_backlog()
    {
        await using var api = await StartIngestAsync();
        using var admin = await AdminClientAsync(api);
        var (_, asset) = await AttachedDeviceAsync(admin);
        await AttachedLongAgoAsync();
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        var gap = DateTimeOffset.UtcNow.AddMinutes(-3);
        await using var publisher = await TelemetryPublisher.ConnectAsync(Fixture);

        // The breach came and went during the gap; the Device sends its backlog after it, waiting for each PUBACK, so
        // the raise and the clear land in different batches.
        await publisher.PublishAsync("TRK-007", Temp(0, gap, 90));
        await publisher.PublishAsync("TRK-007", Temp(1, gap.AddSeconds(30), 110));
        await AlertsWhenAsync(admin, alerts => alerts.Length == 1);
        await publisher.PublishAsync("TRK-007", Temp(2, gap.AddSeconds(60), 95));
        var alerts = await AlertsWhenAsync(admin, alerts => alerts.Any(alert => alert.GetProperty("status").GetString() == "Resolved"));

        var alert = alerts.ShouldHaveSingleItem();
        alert.GetProperty("resolveReason").GetString().ShouldBe("Cleared");
        alert.GetProperty("fromBacklog").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task A_live_breach_that_clears_inside_one_batch_is_resolved_but_not_from_backlog()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin);
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        var t = DateTimeOffset.UtcNow;

        await WriteAsync([Received(0, t, 110), Received(1, t.AddMilliseconds(100), 95)]);

        var alert = (await ListAsync(admin, "/alerts")).ShouldHaveSingleItem();
        alert.GetProperty("status").GetString().ShouldBe("Resolved");
        alert.GetProperty("fromBacklog").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task A_backlog_breach_that_clears_inside_one_batch_is_stored_raised_and_resolved_from_backlog()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin);
        await AttachedLongAgoAsync();
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        var t = DateTimeOffset.UtcNow.AddMinutes(-3);

        // One batch, as a Coverage gap's backlog arrives, and not in Sequence number order.
        await using (var writer = await ReadingWriter.OpenAsync(Fixture.Api.Services.GetRequiredService<NpgsqlDataSource>(), TimeProvider.System, CancellationToken))
        {
            await writer.WriteAsync([Received(2, t.AddSeconds(2), 95), Received(0, t, 90), Received(1, t.AddSeconds(1), 107)], [], CancellationToken);
        }

        var alert = (await ListAsync(admin, "/alerts")).ShouldHaveSingleItem();
        alert.GetProperty("status").GetString().ShouldBe("Resolved");
        alert.GetProperty("raisedAt").GetDateTimeOffset().ShouldBe(TelemetryPublisher.MillisUp(t.AddSeconds(1)));
        alert.GetProperty("resolvedAt").GetDateTimeOffset().ShouldBe(TelemetryPublisher.MillisUp(t.AddSeconds(2)));
        alert.GetProperty("resolveReason").GetString().ShouldBe("Cleared");
        alert.GetProperty("fromBacklog").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task A_batch_saves_the_rule_state_of_all_its_rules_and_Assets_in_one_statement()
    {
        using var admin = await AdminClientAsync();
        var group = await CreateAsync(admin, "/asset-groups", new { name = "North quarry" });
        var (_, first) = await AttachedDeviceAsync(admin, "TRK-007", group);
        await AttachedDeviceAsync(admin, "TRK-008", group);
        await CreateAsync(admin, "/alert-rules", Overheat(assetGroupId: group));
        await CreateAsync(admin, "/alert-rules", Overheat(assetGroupId: group) with { name = "Engine warm", threshold = 85 });
        // Already breached with no Reading evaluated, as a sweep leaves it: an update with nulls among the inserts.
        var silent = await CreateAsync(admin, "/alert-rules", Silent(first));
        await using var database = await OpenDatabaseAsync();
        await SqlAsync(database, "INSERT INTO alert_rule_states (alert_rule_id, asset_id, breached) VALUES (@p0, @p1, true)", Guid.Parse(silent), Guid.Parse(first));
        var t = DateTimeOffset.UtcNow;

        await WriteAsync([Received(1, t, 110), Received(2, t, 90, "TRK-008")]);

        (await SqlAsync(database, """
            SELECT string_agg(concat_ws(' ', r.name, a.name, s.breached, d.serial_number, s.last_boot, s.last_sequence_number), E'\n' ORDER BY r.name, a.name)
            FROM alert_rule_states s
            JOIN alert_rules r ON r.id = s.alert_rule_id
            JOIN assets a ON a.id = s.asset_id
            LEFT JOIN devices d ON d.id = s.last_device_id
            """)).ShouldBe(string.Join('\n',
            "Engine overheat Asset of TRK-007 t TRK-007 1 1",
            "Engine overheat Asset of TRK-008 f TRK-008 1 2",
            "Engine warm Asset of TRK-007 t TRK-007 1 1",
            "Engine warm Asset of TRK-008 t TRK-008 1 2",
            "Generator silent Asset of TRK-007 f"));
        // Postgres stamps each row with the transaction (xmin) and the statement within it (cmin) that wrote it.
        (await SqlAsync(database, "SELECT count(DISTINCT (xmin::text, cmin::text)) FROM alert_rule_states")).ShouldBe(1L);
    }

    [Fact]
    public async Task A_batch_redelivered_after_commit_from_the_Device_swapped_out_raises_no_second_Alert_and_keeps_the_rule_state()
    {
        using var admin = await AdminClientAsync();
        var first = await CreateAsync(admin, "/devices", new { serialNumber = "TRK-007" });
        var second = await CreateAsync(admin, "/devices", new { serialNumber = "TRK-008" });
        var asset = await CreateAsync(admin, "/assets", new { name = "Haul truck 7", type = "Truck" });
        var attachment = await CreateAsync(admin, "/attachments", new { deviceId = first, assetId = asset });
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        ReceivedReading[] breach = [Received(0, DateTimeOffset.UtcNow, 110)];
        await WriteAsync(breach);
        using (var detached = await admin.PostAsync($"/attachments/{attachment}/detach", content: null, CancellationToken))
        {
            detached.EnsureSuccessStatusCode();
        }

        await CreateAsync(admin, "/attachments", new { deviceId = second, assetId = asset });
        await WriteAsync([Received(0, DateTimeOffset.UtcNow.AddSeconds(1), 90, "TRK-008")]);

        // Committed but never acknowledged, so the broker delivers it again to a new ingest session. Only the store
        // statement's duplicate filter stops it: another Device's Reading always counts as newer (ADR 0005).
        await WriteAsync([breach[0] with { Redelivered = true }]);

        var alert = (await ListAsync(admin, "/alerts")).ShouldHaveSingleItem();
        alert.GetProperty("status").GetString().ShouldBe("Resolved");
        await using var database = await OpenDatabaseAsync();
        (await SqlAsync(database, "SELECT last_device_id FROM alert_rule_states")).ShouldBe(Guid.Parse(second));
    }

    [Fact]
    public async Task A_backlog_Reading_stamped_with_an_Archived_Asset_is_stored_but_evaluates_no_rule()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin);
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        var t = DateTimeOffset.UtcNow;
        await WriteAsync([Received(0, t, 90)]);
        using (var archived = await admin.DeleteAsync($"/assets/{asset}", CancellationToken))
        {
            archived.EnsureSuccessStatusCode();
        }

        // Taken before the Archive ended the Attachment, so stamped with the Archived Asset.
        await WriteAsync([Received(1, t.AddMilliseconds(1), 120)]);

        (await ListAsync(admin, "/alerts")).ShouldBeEmpty();
        await using var database = await OpenDatabaseAsync();
        (await SqlAsync(database, "SELECT asset_id FROM readings WHERE seq = 1")).ShouldBe(Guid.Parse(asset));
    }

    // Readings are stamped only after the Attachment's attached_at, so a backlog from minutes ago needs an older one.
    private async Task AttachedLongAgoAsync()
    {
        await using var database = await OpenDatabaseAsync();
        await SqlAsync(database, "UPDATE attachments SET attached_at = now() - interval '1 hour'");
    }

    private static async Task<JsonElement[]> AlertsWhenAsync(HttpClient admin, Func<JsonElement[], bool> done)
    {
        var alerts = await EventuallyAsync(() => ListAsync(admin, "/alerts"), done);
        done(alerts).ShouldBeTrue();
        return alerts;
    }
}
