using System.ComponentModel;
using System.Globalization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace FieldTrack.Mcp;

/// <summary>MCP tools that read Alerts and what raises them: Alert Rules and Geofences (spec #182).</summary>
[McpServerToolType]
internal sealed class AlertTools(FieldTrackApi api)
{
    // How many Alerts a result lists; count says how many matched, so a count question never needs the list.
    private const int MaxListed = 50;

    /// <summary>Lists Alerts, Active and Resolved, filtered by status, Asset, Alert Rule and time raised.</summary>
    [McpServerTool(Name = "list_alerts", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists Alerts as {count, alerts}: count is how many Alerts match, alerts the newest 50 of them (all, if 50 or fewer), newest first by raisedAt: id, alertRuleId, assetId, severity (Warning or Critical), status (Open, Acknowledged or Resolved), message, raisedAt and, once Resolved, resolvedAt. raisedAt is the Device time of the Reading that raised it; an Offline Alert's is when the silence was noticed. Times are ISO 8601 UTC. Every argument is an optional filter; give from and to together. The API lists only the newest 500 Alerts; a call with status Open or Acknowledged, alertRuleId, or from and to that needs older ones is refused: give assetId, status Active or Resolved, or a from within the newest 500.")]
    public async Task<string> ListAlertsAsync(
        [Description("Active (Open or Acknowledged: still needs attention), Open (Active and not Acknowledged), Acknowledged or Resolved; leave out for every Alert.")] string? status = null,
        [Description("Only this Asset's Alerts: an id from list_assets.")] Guid? assetId = null,
        [Description("Only the Alerts this Alert Rule raised: an id from list_alert_rules.")] Guid? alertRuleId = null,
        [Description("Only Alerts raised at or after this time, ISO 8601 UTC such as 2026-11-29T08:00:00Z.")] DateTimeOffset? from = null,
        [Description("Only Alerts raised before this time, ISO 8601 UTC; at most 31 days after from.")] DateTimeOffset? to = null,
        CancellationToken cancellationToken = default)
    {
        bool? active = status switch
        {
            null => null,
            "Active" or "Open" or "Acknowledged" => true,
            "Resolved" => false,
            _ => throw new McpException("status must be Active, Open, Acknowledged or Resolved, or left out."),
        };
        if (from.HasValue != to.HasValue)
        {
            throw new McpException("Give both from and to, or neither.");
        }

        if (from is { } start)
        {
            TimeRange.Check(start, to!.Value);
        }

        // The API answers an unknown id with an empty list; a model should hear that the id is wrong instead.
        if (assetId is { } asset && await api.GetAsync<object>($"assets/{asset}", cancellationToken) is null)
        {
            throw new McpException($"No Asset has id {asset}.");
        }

        if (alertRuleId is { } rule && await api.GetAsync<object>($"alert-rules/{rule}", cancellationToken) is null)
        {
            throw new McpException($"No Alert Rule has id {rule}.");
        }

        var query = new List<string>();
        if (active is { } isActive)
        {
            query.Add(isActive ? "active=true" : "active=false");
        }

        if (assetId is not null)
        {
            query.Add($"assetId={assetId}");
        }

        var (listed, headers) = await api.GetWithHeadersAsync<List<Alert>>($"alerts?{string.Join('&', query)}", cancellationToken);
        var alerts = listed!;
        // The API's AlertsController.TotalHeader: how many Alerts match active and assetId, though it lists only the newest.
        // It is always sent; an answer without it fails the call, as nothing else tells whether the list is whole.
        var total = int.Parse(headers.GetValues("X-Total-Count").Single(), CultureInfo.InvariantCulture);
        if (status is not ("Open" or "Acknowledged") && alertRuleId is null && from is null)
        {
            return ToolJson.Serialize(new AlertList(total, alerts.Take(MaxListed)));
        }

        // The API does not apply the other filters, so older Alerts that match them may be among the ones it cut off.
        if (total > alerts.Count && (from is null || alerts[^1].RaisedAt >= from))
        {
            throw new McpException(
                $"The API lists only the newest {alerts.Count} Alerts{(assetId is null ? "" : " of this Asset")}, back to {alerts[^1].RaisedAt:O}; this call needs older ones, so its count is unknown. "
                + "Give assetId, or status Active or Resolved, or a from after that time.");
        }

        var matching = alerts.Where(alert =>
            (status is not ("Open" or "Acknowledged") || alert.Status == status)
            && (alertRuleId is null || alert.AlertRuleId == alertRuleId)
            && (from is null || (alert.RaisedAt >= from && alert.RaisedAt < to))).ToList();
        return ToolJson.Serialize(new AlertList(matching.Count, matching.Take(MaxListed)));
    }

    /// <summary>Lists the Alert Rules.</summary>
    [McpServerTool(Name = "list_alert_rules", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists the Alert Rules, sorted by name, disabled ones too: id, name, kind (Threshold, GeofenceExit, GeofenceEnter or Offline), the one Asset (assetId) or Asset Group (assetGroupId) it covers, severity (Warning or Critical) and enabled. Threshold rules add sensor (SpeedKph in km/h, EngineTempC in °C, FuelPct in %, VibrationMmS in mm/s, BatteryV in volts), operator (GreaterThan or LessThan) and threshold in that sensor's unit; Geofence rules add geofenceId; Offline rules add offlineSeconds, how long without a Reading raises the Alert.")]
    public async Task<string> ListAlertRulesAsync(CancellationToken cancellationToken) =>
        ToolJson.Serialize(await api.GetAsync<List<AlertRule>>("alert-rules", cancellationToken));

    /// <summary>Lists the Geofences, without their areas.</summary>
    [McpServerTool(Name = "list_geofences", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists the Geofences, sorted by name: id, name and kind (Inclusion: an area Assets should stay in; Exclusion: one they should keep out of). Their areas are left out: to find Assets outside their Geofence, list the Active Alerts of the GeofenceExit rules that name it.")]
    public async Task<string> ListGeofencesAsync(CancellationToken cancellationToken) =>
        ToolJson.Serialize(await api.GetAsync<List<Geofence>>("geofences", cancellationToken));

    // Threshold settings are nullable: a 0 threshold is a real setting, not a default to leave out. Enabled is too, so
    // a disabled rule says enabled: false. Hysteresis is left out: the threshold says when a rule fires.
    private sealed record AlertRule(
        Guid Id,
        string Name,
        string Kind,
        Guid? AssetId,
        Guid? AssetGroupId,
        string Severity,
        bool? Enabled,
        string? Sensor,
        string? Operator,
        double? Threshold,
        Guid? GeofenceId,
        int? OfflineSeconds);

    // Count is nullable so a 0 is written.
    private sealed record AlertList(int? Count, IEnumerable<Alert> Alerts);

    private sealed record Geofence(Guid Id, string Name, string Kind);

    // Who Acknowledged or Resolved it, its note, Latch and Reading are left out: a model answers from the rest.
    private sealed record Alert(
        Guid Id,
        Guid AlertRuleId,
        Guid AssetId,
        string Severity,
        string Status,
        string Message,
        DateTimeOffset RaisedAt,
        DateTimeOffset? ResolvedAt);
}
