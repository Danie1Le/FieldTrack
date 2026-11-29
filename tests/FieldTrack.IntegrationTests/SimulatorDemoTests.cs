using FieldTrack.Simulator;

namespace FieldTrack.IntegrationTests;

public sealed class SimulatorDemoTests(FieldTrackFixture fixture) : IntegrationTest(fixture)
{
    // The demo fleet's Assets the demo's rules name (fleets/demo.json).
    private static readonly FleetFile Fleet = FleetFile.Parse("""
        { "devices": [
          { "serial": "TRK-001", "assetName": "Haul truck 1", "assetType": "Truck" },
          { "serial": "TRK-002", "assetName": "Haul truck 2", "assetType": "Truck" },
          { "serial": "EXC-001", "assetName": "Excavator 1", "assetType": "Excavator" },
          { "serial": "GEN-001", "assetName": "Generator 1", "assetType": "Generator", "position": { "lat": 45.5231, "lon": -122.6765 } },
          { "serial": "SUB-001", "assetName": "Substation sensor 1", "assetType": "Sensor", "position": { "lat": 45.5262, "lon": -122.6742 } }
        ] }
        """, AppContext.BaseDirectory);

    private async Task<FieldTrackApi> SeededAsync()
    {
        var api = await FieldTrackApi.SignInAsync(Fixture.Api.CreateClient(), FieldTrackApiFactory.AdminEmail, FieldTrackApiFactory.AdminPassword, CancellationToken);
        await Seeder.SeedAsync(api, Fleet, TextWriter.Null, CancellationToken);
        return api;
    }

    // Each rule with the Asset or Asset Group it covers.
    private async Task<(string Name, string Kind, string Target)[]> RulesAsync()
    {
        using var admin = await AdminClientAsync();
        var targets = (await ListAsync(admin, "/assets")).Concat(await ListAsync(admin, "/asset-groups"))
            .ToDictionary(target => target.GetProperty("id").GetString()!, target => target.GetProperty("name").GetString()!);
        return [.. (await ListAsync(admin, "/alert-rules"))
            .Select(rule => (rule.GetProperty("name").GetString()!, rule.GetProperty("kind").GetString()!,
                targets[(rule.GetProperty("assetId").GetString() ?? rule.GetProperty("assetGroupId").GetString())!]))
            .OrderBy(rule => rule.Item1)];
    }

    // Each Asset with its Asset Group's name, or null.
    private async Task<(string Asset, string? Group)[]> GroupsAsync()
    {
        using var admin = await AdminClientAsync();
        var groups = (await ListAsync(admin, "/asset-groups")).ToDictionary(group => group.GetProperty("id").GetString()!, group => group.GetProperty("name").GetString()!);
        return [.. (await ListAsync(admin, "/assets"))
            .Select(asset => (asset.GetProperty("name").GetString()!, asset.GetProperty("assetGroupId").GetString() is { } id ? groups[id] : null))
            .OrderBy(asset => asset.Item1)];
    }

    [Fact]
    public async Task The_demo_adds_its_Geofence_its_Asset_Groups_and_a_rule_for_each_event_it_shows()
    {
        var api = await SeededAsync();

        await DemoSetup.ApplyAsync(api, TextWriter.Null, CancellationToken);

        using var admin = await AdminClientAsync();
        (await ListAsync(admin, "/geofences")).Select(geofence => geofence.GetProperty("name").GetString()).ShouldBe([DemoSetup.YardName]);
        (await RulesAsync()).ShouldBe([
            ("Demo: Generator 1 offline", "Offline", "Generator 1"),
            ("Demo: Generator 1 overheat", "Threshold", "Generator 1"),
            ("Demo: Haul fleet low fuel", "Threshold", "Haul fleet"),
            ("Demo: Haul truck 1 overheat", "Threshold", "Haul truck 1"),
            ("Demo: Haul truck 2 left North yard", "GeofenceExit", "Haul truck 2"),
        ]);
        (await GroupsAsync()).ShouldBe([
            ("Excavator 1", null),
            ("Generator 1", "Power site"),
            ("Haul truck 1", "Haul fleet"),
            ("Haul truck 2", "Haul fleet"),
            ("Substation sensor 1", "Power site"),
        ]);
    }

    [Fact]
    public async Task Setting_up_the_demo_twice_adds_nothing_the_second_time()
    {
        var api = await SeededAsync();
        await DemoSetup.ApplyAsync(api, TextWriter.Null, CancellationToken);

        await DemoSetup.ApplyAsync(api, TextWriter.Null, CancellationToken);

        using var admin = await AdminClientAsync();
        (await ListAsync(admin, "/geofences")).Length.ShouldBe(1);
        (await ListAsync(admin, "/asset-groups")).Length.ShouldBe(2);
        (await RulesAsync()).Length.ShouldBe(5);
    }

    [Fact]
    public async Task The_demo_needs_the_demo_fleet_seeded_first()
    {
        var api = await FieldTrackApi.SignInAsync(Fixture.Api.CreateClient(), FieldTrackApiFactory.AdminEmail, FieldTrackApiFactory.AdminPassword, CancellationToken);

        var exception = await Should.ThrowAsync<SimulatorException>(() => DemoSetup.ApplyAsync(api, TextWriter.Null, CancellationToken));

        exception.Message.ShouldContain("Haul truck 1");
    }
}
