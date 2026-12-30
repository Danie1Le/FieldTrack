using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FieldTrack.Api.Live;
using Npgsql;

namespace FieldTrack.IntegrationTests;

public sealed class RuleLifecycleTests(FieldTrackFixture fixture) : AlertTest(fixture)
{
    [Theory]
    [InlineData("edit rule", "RuleChanged")]
    [InlineData("disable rule", "RuleDisabled")]
    [InlineData("archive Asset", "AssetArchived")]
    [InlineData("detach Device", "DeviceDetached")]
    [InlineData("archive Device", "DeviceDetached")]
    public async Task A_change_resolves_the_Active_Alert_as_the_platform_with_its_reason_and_pushes_it_live(string change, string reason)
    {
        using var admin = await AdminClientAsync();
        var (device, asset, rule, alert) = await OpenAlertAsync(admin);
        await using var live = await LiveClient.ConnectAsync(Fixture.Api, admin.DefaultRequestHeaders.Authorization!.Parameter);

        await ChangeAsync(admin, change, device, asset, rule);

        var resolved = await admin.GetFromJsonAsync<JsonElement>($"/alerts/{alert}", CancellationToken);
        resolved.GetProperty("status").GetString().ShouldBe("Resolved");
        resolved.GetProperty("resolveReason").GetString().ShouldBe(reason);
        resolved.GetProperty("resolvedBy").ValueKind.ShouldBe(JsonValueKind.Null);
        resolved.GetProperty("resolvedAt").GetDateTimeOffset().ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-1));
        var pushed = await live.NextAsync(LiveHub.AlertUpdated, pushed => pushed.GetProperty("id").GetString() == alert);
        pushed.GetProperty("resolveReason").GetString().ShouldBe(reason);
    }

    [Fact]
    public async Task An_edited_rule_restarts_from_clean_state_so_a_breach_that_still_holds_raises_a_new_Alert()
    {
        using var admin = await AdminClientAsync();
        var (_, asset, rule, _) = await OpenAlertAsync(admin);

        await ChangeAsync(admin, "edit rule", null, asset, rule);
        // Still past the threshold: a rule that kept its breached state would raise nothing.
        await WriteAsync([Received(1, DateTimeOffset.UtcNow, 111)]);

        var active = (await ListAsync(admin, "/alerts?active=true")).ShouldHaveSingleItem();
        active.GetProperty("reading").GetProperty("sequenceNumber").GetInt64().ShouldBe(1);
        active.GetProperty("latched").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task A_rename_or_a_new_severity_keeps_the_Active_Alert_and_the_rule_state()
    {
        using var admin = await AdminClientAsync();
        var (_, asset, rule, alert) = await OpenAlertAsync(admin);

        using (var renamed = await admin.PutAsJsonAsync($"/alert-rules/{rule}", Overheat(asset) with { name = "Engine hot", severity = "Warning" }, CancellationToken))
        {
            renamed.EnsureSuccessStatusCode();
        }

        // Still past the threshold: a rule that lost its breached state would raise a second Alert.
        await WriteAsync([Received(1, DateTimeOffset.UtcNow, 111)]);

        (await ListAsync(admin, "/alerts")).ShouldHaveSingleItem().GetProperty("id").GetString().ShouldBe(alert);
        (await ListAsync(admin, "/alerts?active=true")).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task After_a_detach_the_next_Device_starts_the_Asset_from_clean_state()
    {
        using var admin = await AdminClientAsync();
        var (device, asset, rule, _) = await OpenAlertAsync(admin);
        var next = await CreateAsync(admin, "/devices", new { serialNumber = "TRK-008" });

        await ChangeAsync(admin, "detach Device", device, asset, rule);
        await CreateAsync(admin, "/attachments", new { deviceId = next, assetId = asset });
        // Already past the threshold when fitted: the old Device's breached state must not hold this back.
        await WriteAsync([Received(0, DateTimeOffset.UtcNow, 112, "TRK-008")]);

        var active = (await ListAsync(admin, "/alerts?active=true")).ShouldHaveSingleItem();
        active.GetProperty("reading").GetProperty("deviceId").GetString().ShouldBe(next);
    }

    [Fact]
    public async Task A_Reading_timed_at_its_Attachments_instant_is_stamped_to_the_Asset()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin);
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        var attachedAt = (await ListAsync(admin, $"/attachments?assetId={asset}")).Single().GetProperty("attachedAt").GetDateTimeOffset();

        await WriteAsync([Received(0, attachedAt, 112)]);

        (await ListAsync(admin, "/alerts?active=true")).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Archiving_an_Asset_disables_its_own_rules_and_resolves_the_Alerts_of_its_Asset_Group_rules_too()
    {
        using var admin = await AdminClientAsync();
        var group = await CreateAsync(admin, "/asset-groups", new { name = "North quarry" });
        var (_, asset) = await AttachedDeviceAsync(admin, assetGroupId: group);
        var own = await CreateAsync(admin, "/alert-rules", Overheat(asset));
        var groupRule = await CreateAsync(admin, "/alert-rules", Overheat(assetGroupId: group));
        await WriteAsync([Received(0, DateTimeOffset.UtcNow, 110)]);

        await ChangeAsync(admin, "archive Asset", null, asset, own);

        (await ListAsync(admin, "/alerts?active=false")).Select(alert => alert.GetProperty("resolveReason").GetString())
            .ShouldBe(["AssetArchived", "AssetArchived"]);
        (await admin.GetFromJsonAsync<JsonElement>($"/alert-rules/{own}", CancellationToken)).GetProperty("enabled").GetBoolean().ShouldBeFalse();
        (await admin.GetFromJsonAsync<JsonElement>($"/alert-rules/{groupRule}", CancellationToken)).GetProperty("enabled").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task Every_change_to_what_ingest_evaluates_raises_the_Alert_Rule_version()
    {
        using var admin = await AdminClientAsync();
        var (device, asset) = await AttachedDeviceAsync(admin);
        await WriteAsync([Received(0, DateTimeOffset.UtcNow, 90)]);
        await using var database = await OpenDatabaseAsync();
        var rule = "";
        var changes = new Dictionary<string, Func<Task>>
        {
            ["create rule"] = async () => rule = await CreateAsync(admin, "/alert-rules", Overheat(asset)),
            ["edit rule"] = () => ChangeAsync(admin, "edit rule", device, asset, rule),
            ["delete rule"] = async () => (await admin.DeleteAsync($"/alert-rules/{rule}", CancellationToken)).EnsureSuccessStatusCode(),
            ["detach Device"] = () => ChangeAsync(admin, "detach Device", device, asset, rule),
            ["archive Asset"] = () => ChangeAsync(admin, "archive Asset", device, asset, rule),
        };

        foreach (var (name, change) in changes)
        {
            var before = (long)(await SqlAsync(database, "SELECT version FROM alert_rule_version"))!;
            await change();
            ((long)(await SqlAsync(database, "SELECT version FROM alert_rule_version"))!).ShouldBeGreaterThan(before, name);
        }
    }

    [Fact]
    public async Task A_rule_created_while_its_Asset_is_being_Archived_waits_for_the_Archive_and_is_refused()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin);
        await using var archiver = await OpenDatabaseAsync();
        await using var archive = await archiver.BeginTransactionAsync(CancellationToken);
        // What Asset Archive does: lock the Asset, bump the Alert Rule version, disable the Asset's rules.
        await SqlAsync(archiver, "SELECT FROM assets WHERE id = @p0 FOR UPDATE", Guid.Parse(asset));
        await SqlAsync(archiver, "UPDATE alert_rule_version SET version = version + 1");

        var create = admin.PostAsJsonAsync("/alert-rules", Overheat(asset), CancellationToken);
        await LockWaitsAsync(1);
        await SqlAsync(archiver, "UPDATE alert_rules SET enabled = false WHERE asset_id = @p0", Guid.Parse(asset));
        await SqlAsync(archiver, "UPDATE assets SET archived = true WHERE id = @p0", Guid.Parse(asset));
        await archive.CommitAsync(CancellationToken);

        using var created = await create;
        created.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ListAsync(admin, "/alert-rules")).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_rule_edited_while_its_Asset_is_being_Archived_waits_for_the_Archive_instead_of_deadlocking()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin);
        var rule = await CreateAsync(admin, "/alert-rules", Overheat(asset));
        await using var archiver = await OpenDatabaseAsync();
        await using var archive = await archiver.BeginTransactionAsync(CancellationToken);
        // What Asset Archive does: lock the Asset, bump the Alert Rule version, then disable the Asset's rules.
        await SqlAsync(archiver, "SELECT FROM assets WHERE id = @p0 FOR UPDATE", Guid.Parse(asset));
        await SqlAsync(archiver, "UPDATE alert_rule_version SET version = version + 1");

        var edit = admin.PutAsJsonAsync($"/alert-rules/{rule}", Overheat(asset) with { threshold = 100 }, CancellationToken);
        await LockWaitsAsync(1);
        // An edit that took the rule row before the version would hold it here: a deadlock.
        await SqlAsync(archiver, "UPDATE alert_rules SET enabled = false WHERE asset_id = @p0", Guid.Parse(asset));
        await archive.CommitAsync(CancellationToken);

        using var edited = await edit;
        edited.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_rule_edited_while_it_is_being_deleted_waits_for_the_delete_instead_of_deadlocking()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin);
        var rule = await CreateAsync(admin, "/alert-rules", Overheat(asset));
        await using var deleter = await OpenDatabaseAsync();
        await using var delete = await deleter.BeginTransactionAsync(CancellationToken);
        // What rule delete does: bump the Alert Rule version, then delete the rule row.
        await SqlAsync(deleter, "UPDATE alert_rule_version SET version = version + 1");

        var edit = admin.PutAsJsonAsync($"/alert-rules/{rule}", Overheat(asset) with { threshold = 100 }, CancellationToken);
        await LockWaitsAsync(1);
        // An edit that took the rule row before the version would hold it here: a deadlock.
        await SqlAsync(deleter, "DELETE FROM alert_rules WHERE id = @p0", Guid.Parse(rule));
        await delete.CommitAsync(CancellationToken);

        using var edited = await edit;
        edited.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_rule_edit_takes_effect_on_the_running_workers_next_Reading()
    {
        await using var api = await StartIngestAsync();
        using var admin = await AdminClientAsync(api);
        var (_, asset) = await AttachedDeviceAsync(admin);
        var rule = await CreateAsync(admin, "/alert-rules", Overheat(asset));
        var t = DateTimeOffset.UtcNow;
        await using var publisher = await TelemetryPublisher.ConnectAsync(Fixture);
        await publisher.PublishAsync("TRK-007", Temp(0, t, 110));
        await ActiveAlertsWhenAsync(admin, alerts => alerts.Length == 1);

        using (var edited = await admin.PutAsJsonAsync($"/alert-rules/{rule}", Overheat(asset) with { threshold = 115 }, CancellationToken))
        {
            edited.EnsureSuccessStatusCode();
        }

        // Under the new threshold: the old rule would raise here. Then past it: the old rule state (breached) would not.
        await publisher.PublishAsync("TRK-007", Temp(1, t.AddSeconds(1), 112));
        await publisher.PublishAsync("TRK-007", Temp(2, t.AddSeconds(2), 116));
        var active = (await ActiveAlertsWhenAsync(admin, alerts => alerts.Length == 1)).Single();

        active.GetProperty("reading").GetProperty("sequenceNumber").GetInt64().ShouldBe(2);
        active.GetProperty("message").GetString().ShouldBe("Engine temp 116 °C, above 115 (clears below 110)");
    }

    [Fact]
    public async Task A_Device_that_starts_again_at_Boot_1_raises_Alerts_on_the_running_worker_once_its_old_Reading_keys_are_purged()
    {
        await using var api = await StartIngestAsync();
        using var admin = await AdminClientAsync(api);
        var (_, asset) = await AttachedDeviceAsync(admin);
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        await using var database = await OpenDatabaseAsync();
        await using var publisher = await TelemetryPublisher.ConnectAsync(Fixture);
        await publisher.PublishAsync("TRK-007", Temp(0, DateTimeOffset.UtcNow, 90, boot: 57));
        (await EventuallyAsync(() => SqlAsync(database, "SELECT last_boot FROM alert_rule_states"), boot => boot is not null)).ShouldBe(57);

        // As if that Reading was taken 9 days ago. A new host runs the maintenance job on startup.
        await SqlAsync(database, "UPDATE reading_keys SET device_time = device_time - interval '9 days'");
        await using var maintenance = Fixture.Api.WithWebHostBuilder(_ => { });
        maintenance.StartServer();
        (await EventuallyAsync(() => SqlAsync(database, "SELECT count(*) FROM reading_keys"), keys => keys is 0L)).ShouldBe(0L);

        var seq = 0;
        var active = await EventuallyAsync(
            async () =>
            {
                await publisher.PublishAsync("TRK-007", Temp(seq++, DateTimeOffset.UtcNow, 110, boot: 1));
                return await ListAsync(admin, "/alerts?active=true");
            },
            alerts => alerts.Length > 0);

        // Stored, so nothing but the rule state can hold the Alert back.
        (await SqlAsync(database, "SELECT count(*) > 0 FROM readings WHERE boot = 1")).ShouldBe(true);
        active.ShouldHaveSingleItem().GetProperty("reading").GetProperty("boot").GetInt32().ShouldBe(1);
        await publisher.PublishAsync("TRK-007", Temp(seq, DateTimeOffset.UtcNow, 90, boot: 1));
        await ActiveAlertsWhenAsync(admin, alerts => alerts.Length == 0);
    }

    [Fact]
    public async Task Forgetting_Readings_without_a_key_raises_the_Alert_Rule_version_only_when_there_is_one_to_forget()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin);
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        await WriteAsync([Received(0, DateTimeOffset.UtcNow, 90, boot: 57)]);
        await using var database = await OpenDatabaseAsync();
        var version = await VersionAsync(database);

        await ForgetReadingsWithoutKeyAsync();
        (await VersionAsync(database)).ShouldBe(version);
        await PurgeKeysAsync(boot: 57);
        (await VersionAsync(database)).ShouldBe(version + 1);
        await ForgetReadingsWithoutKeyAsync();
        (await VersionAsync(database)).ShouldBe(version + 1);
    }

    [Fact]
    public async Task Forgetting_waits_for_a_running_batch_and_keeps_the_newer_Reading_it_evaluated()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin);
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        await WriteAsync([Received(0, DateTimeOffset.UtcNow, 90, boot: 57), Received(1, DateTimeOffset.UtcNow, 90, boot: 57)]);
        await using var batch = await OpenDatabaseAsync();
        // The rule last evaluated Sequence number 0, whose key is gone; the key of 1 is still there.
        await SqlAsync(batch, "UPDATE alert_rule_states SET last_sequence_number = 0");
        await SqlAsync(batch, "DELETE FROM reading_keys WHERE seq = 0");
        var version = await VersionAsync(batch);
        await using var transaction = await batch.BeginTransactionAsync(CancellationToken);
        // What a batch does: hold the Alert Rule version while it writes rule state.
        await SqlAsync(batch, "SELECT version FROM alert_rule_version FOR SHARE");

        var forget = ForgetReadingsWithoutKeyAsync();
        await LockWaitsAsync(1);
        await SqlAsync(batch, "UPDATE alert_rule_states SET last_sequence_number = 1");
        await transaction.CommitAsync(CancellationToken);
        await forget;

        (await SqlAsync(batch, "SELECT last_sequence_number FROM alert_rule_states")).ShouldBe(1L);
        (await VersionAsync(batch)).ShouldBe(version);
    }

    [Fact]
    public async Task A_rule_edit_that_comes_while_a_batch_is_storing_waits_for_it_and_resolves_the_Alert_it_raised()
    {
        await using var api = await StartIngestAsync();
        using var admin = await AdminClientAsync(api);
        var (_, asset) = await AttachedDeviceAsync(admin);
        var rule = await CreateAsync(admin, "/alert-rules", Overheat(asset));
        await using var blocker = await OpenDatabaseAsync();
        await using var hold = await blocker.BeginTransactionAsync(CancellationToken);
        // Holds the batch in its store statement, after it has read the Alert Rule version.
        await SqlAsync(blocker, "LOCK TABLE reading_keys IN SHARE MODE");
        await using var publisher = await TelemetryPublisher.ConnectAsync(Fixture);

        await publisher.PublishAsync("TRK-007", Temp(0, DateTimeOffset.UtcNow, 110));
        await LockWaitsAsync(1);
        var edit = admin.PutAsJsonAsync($"/alert-rules/{rule}", Overheat(asset) with { threshold = 100 }, CancellationToken);
        await LockWaitsAsync(2);
        await hold.CommitAsync(CancellationToken);
        using (var edited = await edit)
        {
            edited.EnsureSuccessStatusCode();
        }

        var alert = (await ListAsync(admin, "/alerts")).ShouldHaveSingleItem();
        alert.GetProperty("resolveReason").GetString().ShouldBe("RuleChanged");
    }

    [Theory]
    [InlineData("archive Asset", HttpStatusCode.Conflict)]
    [InlineData("archive Device", HttpStatusCode.Conflict)]
    [InlineData("delete Asset", HttpStatusCode.NotFound)]
    public async Task A_detach_during_an_Archive_or_delete_waits_for_it_instead_of_deadlocking(string change, HttpStatusCode expected)
    {
        using var admin = await AdminClientAsync();
        var (device, asset) = await AttachedDeviceAsync(admin);
        var attachment = (await ListAsync(admin, $"/attachments?assetId={asset}"))[0].GetProperty("id").GetString();
        var (lockSql, endSql, id) = change switch
        {
            "archive Asset" => ("SELECT FROM assets WHERE id = @p0 FOR UPDATE", "UPDATE attachments SET detached_at = attached_at WHERE asset_id = @p0", asset),
            "archive Device" => ("SELECT FROM devices WHERE id = @p0 FOR UPDATE", "UPDATE attachments SET detached_at = attached_at WHERE device_id = @p0", device),
            "delete Asset" => ("SELECT FROM assets WHERE id = @p0 FOR UPDATE", "DELETE FROM attachments WHERE asset_id = @p0", asset),
            _ => throw new ArgumentOutOfRangeException(nameof(change), change, null),
        };
        await using var changer = await OpenDatabaseAsync();
        await using var transaction = await changer.BeginTransactionAsync(CancellationToken);
        // What Archive and delete do: lock the Asset or Device, bump the Alert Rule version, then end or delete the Attachment.
        await SqlAsync(changer, lockSql, Guid.Parse(id));
        await SqlAsync(changer, "UPDATE alert_rule_version SET version = version + 1");

        var detach = admin.PostAsync($"/attachments/{attachment}/detach", content: null, CancellationToken);
        await LockWaitsAsync(1);
        // A detach that took the Attachment row before the version would hold it here: a deadlock.
        await SqlAsync(changer, endSql, Guid.Parse(id));
        await transaction.CommitAsync(CancellationToken);

        using var detached = await detach;
        detached.StatusCode.ShouldBe(expected);
    }

    [Fact]
    public async Task Deleting_a_Device_waits_for_a_sweep_that_is_raising_and_resolves_the_Offline_Alert_it_raised()
    {
        using var admin = await AdminClientAsync();
        var (device, asset) = await AttachedDeviceAsync(admin);
        var rule = await CreateAsync(admin, "/alert-rules", Silent(asset));
        await using var sweeper = await OpenDatabaseAsync();
        await using var sweep = await sweeper.BeginTransactionAsync(CancellationToken);
        // What a raising sweep does: hold the Alert Rule version while it writes its Alert.
        await SqlAsync(sweeper, "SELECT version FROM alert_rule_version FOR SHARE");

        var delete = admin.DeleteAsync($"/devices/{device}", CancellationToken);
        await LockWaitsAsync(1);
        // A delete that resolved Alerts before it bumped the version would already have missed this one.
        await InsertAlertAsync(rule, asset, offline: true);
        await sweep.CommitAsync(CancellationToken);

        using var deleted = await delete;
        deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await ListAsync(admin, "/alerts")).ShouldHaveSingleItem().GetProperty("resolveReason").GetString().ShouldBe("DeviceDetached");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deleting_a_Device_whose_Attachment_had_already_ended_leaves_the_Asset_to_its_next_Device(bool hasReadings)
    {
        await using var archiving = hasReadings ? ApiWhereEverythingHasReadings() : null;
        using var admin = await AdminClientAsync(archiving);
        var (device, asset) = await AttachedDeviceAsync(admin);
        var rule = await CreateAsync(admin, "/alert-rules", Silent(asset));
        await ChangeAsync(admin, "detach Device", device, asset, rule);
        var next = await CreateAsync(admin, "/devices", new { serialNumber = "TRK-008" });
        await CreateAsync(admin, "/attachments", new { deviceId = next, assetId = asset });
        await InsertAlertAsync(rule, asset, offline: true);
        await using var database = await OpenDatabaseAsync();
        await SqlAsync(database, "INSERT INTO alert_rule_states (alert_rule_id, asset_id, breached) VALUES (@p0, @p1, true)", Guid.Parse(rule), Guid.Parse(asset));
        var version = await SqlAsync(database, "SELECT version FROM alert_rule_version");

        using var deleted = await admin.DeleteAsync($"/devices/{device}", CancellationToken);

        deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await ListAsync(admin, "/alerts?active=true")).ShouldHaveSingleItem();
        (await SqlAsync(database, "SELECT breached FROM alert_rule_states")).ShouldBe(true);
        // Bumping the Alert Rule version is what holds ingest up (ADR 0005).
        (await SqlAsync(database, "SELECT version FROM alert_rule_version")).ShouldBe(version);
        // With Readings the Device is Archived and keeps its ended Attachment; without, both are gone.
        (await ListAsync(admin, "/devices?includeArchived=true"))
            .Select(listed => (listed.GetProperty("id").GetString(), listed.GetProperty("archived").GetBoolean()))
            .ShouldBe(hasReadings ? [(device, true), (next, false)] : [(next, false)], ignoreOrder: true);
        (await ListAsync(admin, "/attachments"))
            .Select(listed => (listed.GetProperty("deviceId").GetString(), listed.GetProperty("detachedAt").ValueKind != JsonValueKind.Null))
            .ShouldBe(hasReadings ? [(device, true), (next, false)] : [(next, false)], ignoreOrder: true);
    }

    // An Engine overheat rule on an Asset fitted with TRK-007, and the Open Alert its first Reading raised.
    private async Task<(string Device, string Asset, string Rule, string Alert)> OpenAlertAsync(HttpClient admin)
    {
        var (device, asset) = await AttachedDeviceAsync(admin);
        var rule = await CreateAsync(admin, "/alert-rules", Overheat(asset));
        await WriteAsync([Received(0, DateTimeOffset.UtcNow, 110)]);
        var alert = (await ListAsync(admin, "/alerts?active=true")).ShouldHaveSingleItem().GetProperty("id").GetString()!;
        return (device, asset, rule, alert);
    }

    private static async Task<long> VersionAsync(NpgsqlConnection database) => (long)(await SqlAsync(database, "SELECT version FROM alert_rule_version"))!;

    private static async Task<JsonElement[]> ActiveAlertsWhenAsync(HttpClient admin, Func<JsonElement[], bool> done)
    {
        var alerts = await EventuallyAsync(() => ListAsync(admin, "/alerts?active=true"), done);
        done(alerts).ShouldBeTrue();
        return alerts;
    }

    private static async Task ChangeAsync(HttpClient admin, string change, string? device, string asset, string rule)
    {
        using var response = change switch
        {
            "edit rule" => await admin.PutAsJsonAsync($"/alert-rules/{rule}", Overheat(asset) with { threshold = 100 }, CancellationToken),
            "disable rule" => await admin.PutAsJsonAsync($"/alert-rules/{rule}", Overheat(asset) with { enabled = false }, CancellationToken),
            "archive Asset" => await admin.DeleteAsync($"/assets/{asset}", CancellationToken),
            "detach Device" => await admin.PostAsync(
                $"/attachments/{(await ListAsync(admin, $"/attachments?assetId={asset}"))[0].GetProperty("id").GetString()}/detach", content: null, CancellationToken),
            "archive Device" => await admin.DeleteAsync($"/devices/{device}", CancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(change), change, null),
        };
        response.EnsureSuccessStatusCode();
    }
}
