using System.Text.Json.Nodes;
using FieldTrack.Domain.Alerts;
using FieldTrack.Domain.Telemetry;
using FieldTrack.Infrastructure.Persistence;
using NetTopologySuite.Geometries;

namespace FieldTrack.UnitTests;

/// <summary>
/// Runs the rule cases shared with the Browser demo's TypeScript rules (tests/rule-cases.json, ADR 0008) through the
/// real <see cref="RuleEvaluator"/> and the ingest's <see cref="Geofence"/> containment, so the two engines cannot drift.
/// </summary>
public sealed class RuleCaseTests
{
    private static readonly Guid _asset = Guid.NewGuid();
    private static readonly Guid _device = Guid.NewGuid();
    private static readonly DateTimeOffset _attachedAt = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly JsonArray _cases = JsonNode.Parse(File.ReadAllText("rule-cases.json"))!["cases"]!.AsArray();

    public static TheoryData<string> Names => [.. _cases.Select(c => (string)c!["name"]!)];

    [Fact]
    public void Every_rule_kind_the_Browser_demo_runs_has_cases() =>
        _cases.Select(c => (string)c!["rule"]!["kind"]!).Distinct().Order().ShouldBe(["GeofenceExit", "Offline", "Threshold"]);

    [Theory]
    [MemberData(nameof(Names))]
    public void The_rules_engine_does_what_the_shared_case_expects(string name)
    {
        var @case = _cases.Single(c => (string)c!["name"]! == name)!;
        var rule = Rule(@case["rule"]!);
        RuleState? state = null;
        DateTimeOffset? lastReceivedAt = null;
        var sequenceNumber = 0L;
        foreach (var step in @case["steps"]!.AsArray().Select(s => s!))
        {
            var at = _attachedAt.AddSeconds((double)step["at"]!);
            var time = new FixedTime(at);
            RuleEvaluation evaluation;
            if (step["sweep"] is not null)
            {
                evaluation = RuleEvaluator.Sweep(rule, _asset, state, new SweepTick(at, _attachedAt, lastReceivedAt, _attachedAt), time);
            }
            else
            {
                var reading = Reading(step["reading"]!, sequenceNumber++, at);
                evaluation = RuleEvaluator.Evaluate(rule, _asset, _device, state, [new StoredReading(_device, reading)], time);
                lastReceivedAt = at;
            }

            var outcome = evaluation switch
            {
                { Raised: [var alert] } => $"raise {alert.Message}",
                { ResolveActiveAlertAt: not null } => "clear",
                _ => "none",
            };
            outcome.ShouldBe(((string)step["expect"]! + " " + (string?)step["message"]).TrimEnd(), $"step at {step["at"]} s");
            state = evaluation.State;
        }
    }

    private static AlertRule Rule(JsonNode rule)
    {
        var kind = Enum.Parse<AlertRuleKind>((string)rule["kind"]!);
        return new AlertRule
        {
            Id = Guid.NewGuid(),
            Name = "Shared case",
            Kind = kind,
            AssetId = _asset,
            Severity = Severity.Warning,
            Enabled = true,
            ThresholdSettings = kind == AlertRuleKind.Threshold
                ? new ThresholdSettings(
                    Enum.Parse<Sensor>((string)rule["sensor"]!),
                    Enum.Parse<ThresholdOperator>((string)rule["operator"]!),
                    (double)rule["threshold"]!,
                    (double)rule["hysteresis"]!)
                : null,
            Geofence = kind == AlertRuleKind.GeofenceExit ? new Geofence { Name = (string)rule["geofenceName"]!, Area = Area(rule["area"]!) } : null,
            OfflineSeconds = (int?)rule["offlineSeconds"],
        };
    }

    // GeoJSON Polygon coordinates: the outer ring of [lon, lat] positions, then any holes.
    private static Polygon Area(JsonNode coordinates)
    {
        LinearRing Ring(JsonNode ring) => new([.. ring.AsArray().Select(p => new Coordinate((double)p![0]!, (double)p[1]!))]);
        var rings = coordinates.AsArray().Select(r => Ring(r!)).ToArray();
        return new Polygon(rings[0], rings[1..]);
    }

    private static Reading Reading(JsonNode values, long sequenceNumber, DateTimeOffset at)
    {
        float? Sensor(string name) => (float?)values[name];
        return new Reading(1, sequenceNumber, at, (double?)values["latitude"] ?? 0, (double?)values["longitude"] ?? 0,
            Sensor("speedKph"), Sensor("engineTempC"), Sensor("fuelPct"), Sensor("vibrationMmS"), Sensor("batteryV"));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
