using FieldTrack.Domain.Alerts;
using FieldTrack.Simulator;
using RuleSensor = FieldTrack.Domain.Alerts.Sensor;

namespace FieldTrack.UnitTests;

/// <summary>
/// <c>fleets/demo-setup.json</c> is the one copy of what <see cref="DemoSetup"/> creates; the Browser demo reads the same file. These
/// literals are what the real simulator has always created, so a change to the file shows up here.
/// </summary>
public sealed class DemoSetupTests
{
    private static readonly DemoSetupFile Setup = DemoSetup.Load();

    [Fact]
    public void North_yard_is_the_box_around_the_start_of_the_site_loop()
    {
        Setup.Yard.Name.ShouldBe(DemoSetup.YardName);
        Setup.Yard.Kind.ShouldBe("Inclusion");
        Setup.Yard.Area.Type.ShouldBe("Polygon");
        Setup.Yard.Area.Coordinates.ShouldBe(
            [[[-122.6845, 45.5280], [-122.6805, 45.5280], [-122.6805, 45.5300], [-122.6845, 45.5300], [-122.6845, 45.5280]]]);
    }

    [Fact]
    public void Excavator_1_stays_out_of_both_Asset_Groups()
    {
        Setup.Groups.Select(group => group.Name).ShouldBe(["Haul fleet", "Power site"]);
        Setup.Groups[0].Assets.ShouldBe(["Haul truck 1", "Haul truck 2"]);
        Setup.Groups[1].Assets.ShouldBe(["Generator 1", "Substation sensor 1"]);
    }

    [Fact]
    public void The_demo_has_five_Alert_Rules_with_the_real_Offline_wait_of_60_seconds()
    {
        Setup.Rules.Select(rule => (rule.Name, rule.Kind, rule.Severity, rule.Asset, rule.AssetGroup, rule.Geofence)).ShouldBe(
        [
            ("Demo: Haul truck 1 overheat", AlertRuleKind.Threshold, Severity.Critical, "Haul truck 1", null, null),
            ("Demo: Haul truck 2 left North yard", AlertRuleKind.GeofenceExit, Severity.Warning, "Haul truck 2", null, "North yard"),
            ("Demo: Generator 1 overheat", AlertRuleKind.Threshold, Severity.Critical, "Generator 1", null, null),
            ("Demo: Generator 1 offline", AlertRuleKind.Offline, Severity.Warning, "Generator 1", null, null),
            ("Demo: Haul fleet low fuel", AlertRuleKind.Threshold, Severity.Warning, null, "Haul fleet", null),
        ]);
        Setup.Rules.Select(rule => (rule.Sensor, rule.Operator, rule.Threshold, rule.Hysteresis, rule.OfflineSeconds)).ShouldBe(
        [
            (RuleSensor.EngineTempC, ThresholdOperator.GreaterThan, 105, 5, null),
            (null, null, null, null, null),
            (RuleSensor.EngineTempC, ThresholdOperator.GreaterThan, 105, 5, null),
            (null, null, null, null, 60),
            (RuleSensor.FuelPct, ThresholdOperator.LessThan, 10, 2, null),
        ]);
    }
}
