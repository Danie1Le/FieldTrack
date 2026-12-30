using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace FieldTrack.Mcp;

/// <summary>MCP tools that read Assets, their Asset Status and their Readings (spec #182).</summary>
[McpServerToolType]
internal sealed class AssetTools(FieldTrackApi api)
{
    /// <summary>The most Readings <see cref="GetReadingsAsync"/> returns: the API thins a range holding more to this many.</summary>
    public const int MaxReadings = 100;

    /// <summary>Lists the Assets in use.</summary>
    [McpServerTool(Name = "list_assets", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists the Assets in use (not Archived), sorted by name: id, name, Asset Type (Truck, Excavator, Generator, ...) and Asset Group id. Use get_asset for one Asset's Asset Status.")]
    public async Task<string> ListAssetsAsync(CancellationToken cancellationToken) =>
        ToolJson.Serialize(await api.GetAsync<List<Asset>>("assets", cancellationToken));

    /// <summary>Reads one Asset with its Asset Status.</summary>
    // The 120 s here and in list_live_assets is the Domain's AssetStatuses.OfflineAfter; a description must be a constant, so change both with it.
    [McpServerTool(Name = "get_asset", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Gets one Asset by id, Archived ones too, with its Asset Status, the first that applies: NoDevice (no Device attached); Alerting (it has an Active Alert, even if its Device is silent); Offline (its Device has sent nothing for 120 s); Normal. lastReceivedAt is when its Device was last heard from (ISO 8601 UTC); an Asset whose lastReceivedAt is over 120 s ago is silent whatever its Asset Status. An Archived Asset has archived: true and no Asset Status.")]
    public async Task<string> GetAssetAsync([Description("The Asset's id, from list_assets.")] Guid id, CancellationToken cancellationToken)
    {
        var asset = await api.GetAsync<Asset>($"assets/{id}", cancellationToken) ?? throw new McpException($"No Asset has id {id}.");
        // shortcut: reads every live Asset for one Asset Status, as the API has no single-Asset live read; add one if fleets grow large.
        var live = asset.Archived ? null : (await api.GetAsync<List<LiveAsset>>("assets/live", cancellationToken))?.SingleOrDefault(row => row.Id == id);
        return ToolJson.Serialize(
            new AssetWithStatus(asset.Id, asset.Name, asset.Type, asset.AssetGroupId, asset.Archived, live?.Status, live?.LastReceivedAt));
    }

    /// <summary>Lists the Asset Groups.</summary>
    [McpServerTool(Name = "list_asset_groups", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists the Asset Groups, sorted by name: id and name. An Asset's assetGroupId and an Alert Rule's assetGroupId refer to these.")]
    public async Task<string> ListAssetGroupsAsync(CancellationToken cancellationToken) =>
        ToolJson.Serialize(await api.GetAsync<List<AssetGroup>>("asset-groups", cancellationToken));

    /// <summary>Lists the Assets in use with their live Asset Status and latest Reading.</summary>
    [McpServerTool(Name = "list_live_assets", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists the Assets in use (not Archived), sorted by name, live: id, name, Asset Type, Asset Group id, Asset Status, the first that applies (NoDevice: no Device attached; Alerting: it has an Active Alert, even if its Device is silent; Offline: its Device has sent nothing for 120 s; Normal), lastReceivedAt (when its Device was last heard from, ISO 8601 UTC; over 120 s ago means silent whatever the Asset Status, so to find offline Assets check lastReceivedAt, not only Offline) and latest, its latest Reading (fields as in get_readings).")]
    public async Task<string> ListLiveAssetsAsync(CancellationToken cancellationToken) =>
        ToolJson.Serialize(await api.GetAsync<List<LiveAsset>>("assets/live", cancellationToken));

    /// <summary>Reads an Asset's Readings over a time range, thinned to <see cref="MaxReadings"/>.</summary>
    [McpServerTool(Name = "get_readings", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Gets an Asset's Readings with a Device time from from (inclusive) to to (exclusive), oldest first: deviceTime (ISO 8601 UTC), latitude and longitude (WGS 84 degrees), and the sensors its Device has: speedKph (km/h), engineTempC (°C), fuelPct (%), vibrationMmS (mm/s), batteryV (volts). Gives {readings} and, when the range held more than 100 Readings (at 5 Readings a second, 20 seconds), thinned: true: these are a sample of at most 100 spread over it, so a minimum or maximum is approximate: say so, or ask for a shorter range to see every Reading. Archived Assets keep their Readings.")]
    public async Task<string> GetReadingsAsync(
        [Description("The Asset's id, from list_assets.")] Guid assetId,
        [Description("Start of the range, inclusive, ISO 8601 UTC such as 2026-11-29T08:00:00Z.")] DateTimeOffset from,
        [Description("End of the range, exclusive, ISO 8601 UTC; at most 31 days after from.")] DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        TimeRange.Check(from, to);
        var (readings, headers) = await api.GetWithHeadersAsync<List<Reading>>(
            $"assets/{assetId}/readings?from={TimeRange.Query(from)}&to={TimeRange.Query(to)}&thinTo={MaxReadings}", cancellationToken);
        if (readings is null)
        {
            throw new McpException($"No Asset has id {assetId}.");
        }

        // The API's ReadingsController.ThinnedHeader: sent only when it thinned, so without it every Reading is here.
        var thinned = headers.TryGetValues("X-Thinned", out var values) && values.Contains("true");
        return ToolJson.Serialize(new ReadingList(thinned, readings));
    }

    private sealed record Asset(Guid Id, string Name, string Type, Guid? AssetGroupId, bool Archived);

    // Thinned is false, and then left out, when every Reading in the range is here.
    private sealed record ReadingList(bool Thinned, List<Reading> Readings);

    private sealed record AssetGroup(Guid Id, string Name);

    private sealed record LiveAsset(Guid Id, string Name, string Type, Guid? AssetGroupId, string Status, DateTimeOffset? LastReceivedAt, Reading? Latest);

    // Position is nullable so a 0 latitude or longitude is written. Device, Boot, Sequence number and received time are left out.
    private sealed record Reading(
        DateTimeOffset DeviceTime,
        double? Latitude,
        double? Longitude,
        float? SpeedKph,
        float? EngineTempC,
        float? FuelPct,
        float? VibrationMmS,
        float? BatteryV);

    private sealed record AssetWithStatus(Guid Id, string Name, string Type, Guid? AssetGroupId, bool Archived, string? Status, DateTimeOffset? LastReceivedAt);
}
