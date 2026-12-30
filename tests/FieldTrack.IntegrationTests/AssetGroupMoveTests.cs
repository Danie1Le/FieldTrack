using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FieldTrack.Api.Live;
using FieldTrack.Infrastructure.Ingest;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FieldTrack.IntegrationTests;

/// <summary>What moving an Asset between Asset Groups does to the Alerts and Rule state of the old group's rules (#229).</summary>
public sealed class AssetGroupMoveTests(FieldTrackFixture fixture) : AlertTest(fixture)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Moving_an_Asset_to_another_Asset_Group_or_none_resolves_the_old_groups_Alert_and_pushes_it_live(bool toAnotherGroup)
    {
        using var admin = await AdminClientAsync();
        var (asset, _, _, alert) = await OpenGroupAlertAsync(admin);
        var target = toAnotherGroup ? await CreateAsync(admin, "/asset-groups", new { name = "Depot" }) : null;
        await using var live = await LiveClient.ConnectAsync(Fixture.Api, admin.DefaultRequestHeaders.Authorization!.Parameter);

        await MoveAsync(admin, asset, target);

        var resolved = await admin.GetFromJsonAsync<JsonElement>($"/alerts/{alert}", CancellationToken);
        resolved.GetProperty("status").GetString().ShouldBe("Resolved");
        resolved.GetProperty("resolveReason").GetString().ShouldBe("RuleChanged");
        resolved.GetProperty("resolvedBy").ValueKind.ShouldBe(JsonValueKind.Null);
        var pushed = await live.NextAsync(LiveHub.AlertUpdated, pushed => pushed.GetProperty("id").GetString() == alert);
        pushed.GetProperty("resolveReason").GetString().ShouldBe("RuleChanged");
    }

    [Fact]
    public async Task An_Asset_moved_back_starts_afresh_so_a_breach_that_still_holds_raises_a_new_Alert()
    {
        using var admin = await AdminClientAsync();
        var (asset, group, _, _) = await OpenGroupAlertAsync(admin);

        await MoveAsync(admin, asset, null);
        // Outside the group, its rule does not watch the Asset.
        await WriteAsync([Received(1, DateTimeOffset.UtcNow, 111)]);
        (await ListAsync(admin, "/alerts?active=true")).ShouldBeEmpty();
        await MoveAsync(admin, asset, group);
        await WriteAsync([Received(2, DateTimeOffset.UtcNow, 112)]);

        var active = (await ListAsync(admin, "/alerts?active=true")).ShouldHaveSingleItem();
        active.GetProperty("reading").GetProperty("sequenceNumber").GetInt64().ShouldBe(2);
    }

    [Fact]
    public async Task A_move_leaves_the_Assets_own_rules_and_the_groups_other_Assets_alone()
    {
        using var admin = await AdminClientAsync();
        var group = await CreateAsync(admin, "/asset-groups", new { name = "North quarry" });
        var (_, asset) = await AttachedDeviceAsync(admin, assetGroupId: group);
        var (_, other) = await AttachedDeviceAsync(admin, "TRK-008", group);
        var own = await CreateAsync(admin, "/alert-rules", Overheat(asset));
        var groupRule = await CreateAsync(admin, "/alert-rules", Overheat(assetGroupId: group));
        await WriteAsync([Received(0, DateTimeOffset.UtcNow, 110), Received(0, DateTimeOffset.UtcNow, 110, "TRK-008")]);

        await MoveAsync(admin, asset, null);
        // Still past the threshold: a rule that lost its Rule state would raise a second Alert.
        await WriteAsync([Received(1, DateTimeOffset.UtcNow, 111), Received(1, DateTimeOffset.UtcNow, 111, "TRK-008")]);

        (await ListAsync(admin, "/alerts")).Length.ShouldBe(3);
        (await ListAsync(admin, "/alerts?active=true"))
            .Select(alert => (alert.GetProperty("alertRuleId").GetString(), alert.GetProperty("assetId").GetString()))
            .ShouldBe([(own, asset), (groupRule, other)], ignoreOrder: true);
    }

    [Fact]
    public async Task An_edit_that_keeps_the_Asset_Group_changes_no_Alert_Rule_state_or_Alert_Rule_version()
    {
        using var admin = await AdminClientAsync();
        var (asset, group, _, alert) = await OpenGroupAlertAsync(admin);
        var version = await VersionAsync();

        await MoveAsync(admin, asset, group);
        (await VersionAsync()).ShouldBe(version);
        await WriteAsync([Received(1, DateTimeOffset.UtcNow, 111)]);

        (await admin.GetFromJsonAsync<JsonElement>($"/assets/{asset}", CancellationToken)).GetProperty("name").GetString().ShouldBe("Edited");
        var kept = (await ListAsync(admin, "/alerts")).ShouldHaveSingleItem();
        kept.GetProperty("id").GetString().ShouldBe(alert);
        kept.GetProperty("status").GetString().ShouldBe("Open");
    }

    [Fact]
    public async Task A_move_resolves_the_old_groups_Offline_Alert_and_a_move_back_lets_it_raise_again()
    {
        using var admin = await AdminClientAsync();
        var group = await CreateAsync(admin, "/asset-groups", new { name = "North quarry" });
        var (_, asset) = await AttachedDeviceAsync(admin, assetGroupId: group);
        await CreateAsync(admin, "/alert-rules", Silent(asset) with { assetId = null, assetGroupId = group });
        await using (var database = await OpenDatabaseAsync())
        {
            await SqlAsync(database, "UPDATE attachments SET attached_at = now() - interval '2 hours'");
        }

        await SweepAsync();
        var first = (await ListAsync(admin, "/alerts?active=true")).ShouldHaveSingleItem().GetProperty("id").GetString();
        await MoveAsync(admin, asset, null);
        await SweepAsync();
        var whileOut = (await ListAsync(admin, "/alerts")).ShouldHaveSingleItem();
        await MoveAsync(admin, asset, group);
        await SweepAsync();

        whileOut.GetProperty("resolveReason").GetString().ShouldBe("RuleChanged");
        (await ListAsync(admin, "/alerts?active=true")).ShouldHaveSingleItem().GetProperty("id").GetString().ShouldNotBe(first);
    }

    [Fact]
    public async Task A_move_resolves_an_Acknowledged_Alert_and_keeps_who_Acknowledged_it()
    {
        using var admin = await AdminClientAsync();
        var (asset, _, _, alert) = await OpenGroupAlertAsync(admin);
        using (var acknowledged = await admin.PostAsync($"/alerts/{alert}/acknowledge", content: null, CancellationToken))
        {
            acknowledged.EnsureSuccessStatusCode();
        }

        await MoveAsync(admin, asset, null);

        var resolved = await admin.GetFromJsonAsync<JsonElement>($"/alerts/{alert}", CancellationToken);
        resolved.GetProperty("resolveReason").GetString().ShouldBe("RuleChanged");
        resolved.GetProperty("acknowledgedBy").ValueKind.ShouldBe(JsonValueKind.String);
    }

    [Fact]
    public async Task A_move_clears_the_Rule_state_and_Alert_of_a_disabled_group_rule_too()
    {
        using var admin = await AdminClientAsync();
        var (asset, _, rule, _) = await OpenGroupAlertAsync(admin);
        await using var database = await OpenDatabaseAsync();
        // Disabling through the API would already resolve the Alert and drop the Rule state.
        await SqlAsync(database, "UPDATE alert_rules SET enabled = false WHERE id = @p0", Guid.Parse(rule));

        await MoveAsync(admin, asset, null);

        (await ListAsync(admin, "/alerts?active=true")).ShouldBeEmpty();
        (await SqlAsync(database, "SELECT count(*) FROM alert_rule_states")).ShouldBe(0L);
    }

    [Fact]
    public async Task A_refused_move_to_an_unknown_Asset_Group_leaves_everything_as_it_was()
    {
        using var admin = await AdminClientAsync();
        var (asset, group, _, alert) = await OpenGroupAlertAsync(admin);
        var version = await VersionAsync();

        using var refused = await PutAsync(admin, asset, Guid.NewGuid().ToString());

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await VersionAsync()).ShouldBe(version);
        await ShouldBeUnmovedAsync(admin, asset, group, alert);
    }

    [Fact]
    public async Task A_move_to_an_Asset_Group_being_deleted_waits_for_the_delete_and_is_refused_with_nothing_changed()
    {
        using var admin = await AdminClientAsync();
        var (asset, group, _, alert) = await OpenGroupAlertAsync(admin);
        var target = await CreateAsync(admin, "/asset-groups", new { name = "Depot" });
        await using var deleter = await OpenDatabaseAsync();
        await using var delete = await deleter.BeginTransactionAsync(CancellationToken);
        // What Asset Group delete does: bump the Alert Rule version, then lock and delete the group.
        await SqlAsync(deleter, "UPDATE alert_rule_version SET version = version + 1");

        var move = PutAsync(admin, asset, target);
        await LockWaitsAsync(1);
        // A move that took the group row before the version would hold it here: a deadlock.
        await SqlAsync(deleter, "DELETE FROM asset_groups WHERE id = @p0", Guid.Parse(target));
        await delete.CommitAsync(CancellationToken);

        using var refused = await move;
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await ShouldBeUnmovedAsync(admin, asset, group, alert);
    }

    [Fact]
    public async Task A_move_that_comes_while_another_move_is_open_waits_for_it_and_resolves_the_Alert_of_the_group_it_chose()
    {
        using var admin = await AdminClientAsync();
        var (asset, group, _, alert) = await OpenGroupAlertAsync(admin);
        var target = await CreateAsync(admin, "/asset-groups", new { name = "Depot" });
        await using var other = await OpenDatabaseAsync();
        // Out of the group with its Alert still Active: what a move that read the Asset too early would see.
        await SqlAsync(other, "UPDATE assets SET asset_group_id = NULL WHERE id = @p0", Guid.Parse(asset));
        await using var otherMove = await other.BeginTransactionAsync(CancellationToken);
        await SqlAsync(other, "UPDATE assets SET asset_group_id = @p0 WHERE id = @p1", Guid.Parse(group), Guid.Parse(asset));

        var move = MoveAsync(admin, asset, target);
        // Without the row lock the move would wait too, but only in its save, after it compared the group.
        await LockWaitsAsync(1);
        await otherMove.CommitAsync(CancellationToken);
        await move;

        (await admin.GetFromJsonAsync<JsonElement>($"/assets/{asset}", CancellationToken)).GetProperty("assetGroupId").GetString().ShouldBe(target);
        var resolved = await admin.GetFromJsonAsync<JsonElement>($"/alerts/{alert}", CancellationToken);
        resolved.GetProperty("status").GetString().ShouldBe("Resolved");
        resolved.GetProperty("resolveReason").GetString().ShouldBe("RuleChanged");
    }

    [Fact]
    public async Task A_move_that_comes_while_a_batch_is_storing_waits_for_it_and_resolves_the_Alert_it_raised()
    {
        await using var api = await StartIngestAsync();
        using var admin = await AdminClientAsync(api);
        var group = await CreateAsync(admin, "/asset-groups", new { name = "North quarry" });
        var (_, asset) = await AttachedDeviceAsync(admin, assetGroupId: group);
        await CreateAsync(admin, "/alert-rules", Overheat(assetGroupId: group));
        await using var blocker = await OpenDatabaseAsync();
        await using var hold = await blocker.BeginTransactionAsync(CancellationToken);
        // Holds the batch in its store statement, after it has read the Alert Rule version.
        await SqlAsync(blocker, "LOCK TABLE reading_keys IN SHARE MODE");
        await using var publisher = await TelemetryPublisher.ConnectAsync(Fixture);

        await publisher.PublishAsync("TRK-007", Temp(0, DateTimeOffset.UtcNow, 110));
        await LockWaitsAsync(1);
        var move = MoveAsync(admin, asset, null);
        await LockWaitsAsync(2);
        await hold.CommitAsync(CancellationToken);
        await move;

        (await ListAsync(admin, "/alerts")).ShouldHaveSingleItem().GetProperty("resolveReason").GetString().ShouldBe("RuleChanged");
    }

    // An Engine overheat rule on an Asset Group, its Asset fitted with TRK-007, and the Open Alert its first Reading raised.
    private async Task<(string Asset, string Group, string Rule, string Alert)> OpenGroupAlertAsync(HttpClient admin)
    {
        var group = await CreateAsync(admin, "/asset-groups", new { name = "North quarry" });
        var (_, asset) = await AttachedDeviceAsync(admin, assetGroupId: group);
        var rule = await CreateAsync(admin, "/alert-rules", Overheat(assetGroupId: group));
        await WriteAsync([Received(0, DateTimeOffset.UtcNow, 110)]);
        var alert = (await ListAsync(admin, "/alerts?active=true")).ShouldHaveSingleItem().GetProperty("id").GetString()!;
        return (asset, group, rule, alert);
    }

    // The Asset is still in its group, and the group's rule still holds its Alert and its breached Rule state.
    private async Task ShouldBeUnmovedAsync(HttpClient admin, string asset, string group, string alert)
    {
        var unmoved = await admin.GetFromJsonAsync<JsonElement>($"/assets/{asset}", CancellationToken);
        unmoved.GetProperty("name").GetString().ShouldNotBe("Edited");
        unmoved.GetProperty("assetGroupId").GetString().ShouldBe(group);
        await WriteAsync([Received(1, DateTimeOffset.UtcNow, 111)]);
        var kept = (await ListAsync(admin, "/alerts")).ShouldHaveSingleItem();
        kept.GetProperty("id").GetString().ShouldBe(alert);
        kept.GetProperty("status").GetString().ShouldBe("Open");
    }

    private async Task<long> VersionAsync()
    {
        await using var database = await OpenDatabaseAsync();
        return (long)(await SqlAsync(database, "SELECT version FROM alert_rule_version"))!;
    }

    // One sweep of a fresh ingest session that caught up with the broker backlog an hour ago.
    private async Task SweepAsync()
    {
        var now = DateTimeOffset.UtcNow;
        await using var writer = await ReadingWriter.OpenAsync(Fixture.Api.Services.GetRequiredService<NpgsqlDataSource>(), TimeProvider.System, CancellationToken);
        await writer.SweepAsync(now.AddSeconds(-1), now, now.AddHours(-1), CancellationToken);
    }

    private static async Task MoveAsync(HttpClient admin, string asset, string? group)
    {
        using var moved = await PutAsync(admin, asset, group);
        moved.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient admin, string asset, string? group) =>
        admin.PutAsJsonAsync($"/assets/{asset}", new { name = "Edited", type = "Truck", assetGroupId = group }, CancellationToken);
}
