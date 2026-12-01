using System.Text.Json;
using System.Text.Json.Serialization;
using FieldTrack.Domain.Alerts;
using RuleSensor = FieldTrack.Domain.Alerts.Sensor;

namespace FieldTrack.Simulator;

/// <summary>
/// The Geofence and Alert Rules the demo Scenario (<c>fleets/demo-scenario.json</c>) needs so that an Overheat, a Geofence exit,
/// an Offline Device and a Coverage gap backlog show on the dashboard, plus two Asset Groups and a rule on one of them, so <c>bench ask</c>
/// has Asset Groups to ask about (#188). Created through the REST API on the Assets of <c>fleets/demo.json</c>; running it again adds only
/// what is missing, matched by name.
/// </summary>
internal static class DemoSetup
{
    /// <summary>The Geofence Haul truck 2 starts in and drives out of about 25 s into a run.</summary>
    public const string YardName = "North yard";

    /// <summary>
    /// Reads <c>fleets/demo-setup.json</c>, embedded in the assembly. The yard is a box of about 310 m by 220 m around the start of
    /// <c>routes/site-loop.gpx</c> (45.5290, -122.6830), whose first leg heads east out of it; GeoJSON positions are [lon, lat].
    /// </summary>
    public static DemoSetupFile Load()
    {
        using var stream = typeof(DemoSetup).Assembly.GetManifestResourceStream("demo-setup.json")
            ?? throw new InvalidOperationException("demo-setup.json is not embedded.");
        return JsonSerializer.Deserialize<DemoSetupFile>(stream, _json)!;
    }

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>
    /// Adds <see cref="YardName"/>, the Asset Groups and the demo's Alert Rules unless rules, Asset Groups or a Geofence of those names
    /// exist, and moves the grouped Assets into their Asset Group. Writes one line per item to <paramref name="output"/>.
    /// </summary>
    /// <exception cref="SimulatorException">An Asset of the demo fleet is missing: seed <c>fleets/demo.json</c> first.</exception>
    public static async Task ApplyAsync(FieldTrackApi api, TextWriter output, CancellationToken cancellationToken)
    {
        var setup = Load();
        var assets = await api.ListAssetsAsync(cancellationToken);
        ApiAsset Asset(string name) =>
            assets.FirstOrDefault(asset => asset.Name == name) ?? throw new SimulatorException($"No Asset named '{name}': seed fleets/demo.json first.");

        // Every Asset a rule names is looked up before anything is created.
        var ruleAssets = setup.Rules.Select(rule => rule.Asset).OfType<string>().Distinct().ToDictionary(name => name, name => Asset(name).Id);

        var groups = (await api.ListAssetGroupsAsync(cancellationToken)).ToList();
        foreach (var (name, members) in setup.Groups)
        {
            var group = groups.Find(existing => existing.Name == name);
            output.WriteLine($"{name}: {(group is null ? "created" : "found")}");
            if (group is null)
            {
                group = await api.CreateAssetGroupAsync(name, cancellationToken);
                groups.Add(group);
            }

            foreach (var member in members.Select(Asset).Where(asset => asset.AssetGroupId != group.Id))
            {
                await api.MoveToAssetGroupAsync(member, group.Id, cancellationToken);
            }
        }

        var yard = (await api.ListGeofencesAsync(cancellationToken)).FirstOrDefault(geofence => geofence.Name == setup.Yard.Name);
        output.WriteLine($"{setup.Yard.Name}: {(yard is null ? "created" : "found")}");
        yard ??= await api.CreateGeofenceAsync(setup.Yard, cancellationToken);

        var rules = setup.Rules.Select(rule => new DemoRule(
            rule.Name, rule.Kind, rule.Asset is null ? null : ruleAssets[rule.Asset], rule.Severity,
            rule.AssetGroup is null ? null : groups.Single(group => group.Name == rule.AssetGroup).Id,
            rule.Sensor, rule.Operator, rule.Threshold, rule.Hysteresis,
            rule.Geofence is null ? null : yard.Id, rule.OfflineSeconds)).ToList();
        var existing = (await api.ListAlertRulesAsync(cancellationToken)).Select(rule => rule.Name).ToHashSet();
        foreach (var rule in rules)
        {
            var found = existing.Contains(rule.Name);
            if (!found)
            {
                await api.CreateAlertRuleAsync(rule, cancellationToken);
            }

            output.WriteLine($"{rule.Name}: {(found ? "found" : "created")}");
        }
    }

    /// <summary>
    /// The JSON of <c>POST /alert-rules</c> for one rule on one Asset or Asset Group; settings of other kinds stay null. Typed with the
    /// Domain enums, sent by name, so a renamed member fails the build instead of the demo.
    /// </summary>
    private sealed record DemoRule(
        string Name,
        AlertRuleKind Kind,
        Guid? AssetId,
        Severity Severity,
        Guid? AssetGroupId = null,
        RuleSensor? Sensor = null,
        ThresholdOperator? Operator = null,
        double? Threshold = null,
        double? Hysteresis = null,
        Guid? GeofenceId = null,
        int? OfflineSeconds = null,
        bool Enabled = true);
}

/// <summary>
/// <c>fleets/demo-setup.json</c>: the Geofence, Asset Groups and Alert Rules <see cref="DemoSetup"/> creates. Excavator 1 stays out of both
/// Asset Groups, so "in no Asset Group" has an answer. The Overheat Faults peak at 120 °C from a normal 85 °C, so clearing needs 100 °C.
/// Only Generator 1 gets an Offline rule: an Active Offline Alert ranks the Asset as Alerting, so Excavator 1 shows the Offline status;
/// 60 s raises the Alert well inside the Coverage gap, and the backlog resolves it. Live fuel never falls below 15 %, so the low fuel rule
/// raises nothing in the demo.
/// </summary>
internal sealed record DemoSetupFile(DemoYard Yard, DemoGroup[] Groups, DemoRuleSpec[] Rules);

/// <summary>The body of <c>POST /geofences</c>, so it is sent as read.</summary>
internal sealed record DemoYard(string Name, string Kind, DemoArea Area);

/// <summary>A GeoJSON Polygon.</summary>
internal sealed record DemoArea(string Type, double[][][] Coordinates);

/// <summary>An Asset Group and the Assets, by name, moved into it.</summary>
internal sealed record DemoGroup(string Name, string[] Assets);

/// <summary>
/// One Alert Rule, naming its Asset, Asset Group and Geofence instead of their ids, which only the API knows. Settings of other kinds
/// stay null.
/// </summary>
internal sealed record DemoRuleSpec(
    string Name,
    AlertRuleKind Kind,
    Severity Severity,
    string? Asset = null,
    string? AssetGroup = null,
    string? Geofence = null,
    RuleSensor? Sensor = null,
    ThresholdOperator? Operator = null,
    double? Threshold = null,
    double? Hysteresis = null,
    int? OfflineSeconds = null);
