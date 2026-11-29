using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace FieldTrack.Mcp;

/// <summary>MCP tools that read Assets and their Asset Status (spec #182). Results are compact JSON: no nulls, no defaults.</summary>
[McpServerToolType]
internal sealed class AssetTools(FieldTrackApi api)
{
    private static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    };

    /// <summary>Lists the Assets in use.</summary>
    [McpServerTool(Name = "list_assets", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists the Assets in use (not Archived), sorted by name: id, name, Asset Type (Truck, Excavator, Generator, ...) and Asset Group id. Use get_asset for one Asset's Asset Status.")]
    public async Task<string> ListAssetsAsync(CancellationToken cancellationToken) =>
        JsonSerializer.Serialize(await api.GetAsync<List<Asset>>("assets", cancellationToken), Compact);

    /// <summary>Reads one Asset with its Asset Status.</summary>
    [McpServerTool(Name = "get_asset", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Gets one Asset by id, Archived ones too, with its Asset Status (NoDevice, Alerting, Offline or Normal) and lastReceivedAt, when its Device was last heard from (ISO 8601 UTC). An Archived Asset has archived: true and no Asset Status.")]
    public async Task<string> GetAssetAsync([Description("The Asset's id, from list_assets.")] Guid id, CancellationToken cancellationToken)
    {
        var asset = await api.GetAsync<Asset>($"assets/{id}", cancellationToken) ?? throw new McpException($"No Asset has id {id}.");
        // shortcut: reads every live Asset for one Asset Status, as the API has no single-Asset live read; add one if fleets grow large.
        var live = asset.Archived ? null : (await api.GetAsync<List<LiveAsset>>("assets/live", cancellationToken))?.SingleOrDefault(row => row.Id == id);
        return JsonSerializer.Serialize(
            new AssetWithStatus(asset.Id, asset.Name, asset.Type, asset.AssetGroupId, asset.Archived, live?.Status, live?.LastReceivedAt), Compact);
    }

    private sealed record Asset(Guid Id, string Name, string Type, Guid? AssetGroupId, bool Archived);

    private sealed record LiveAsset(Guid Id, string Status, DateTimeOffset? LastReceivedAt);

    private sealed record AssetWithStatus(Guid Id, string Name, string Type, Guid? AssetGroupId, bool Archived, string? Status, DateTimeOffset? LastReceivedAt);
}
