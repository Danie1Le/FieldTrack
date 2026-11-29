using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FieldTrack.Simulator.Bench;

/// <summary>
/// A recorded <c>bench ask</c> run (#188): for each question, every reply the model gave in order, each with the tool results the agent
/// had sent it. Replayed, it stands in for the model, so the real API, MCP server and grader answer and grade it with no model running.
/// </summary>
/// <param name="Questions">Question id to its steps, in the order the questions were asked.</param>
internal sealed partial record AskRecording(Dictionary<string, List<AskRecordedStep>> Questions)
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Reads the recording at <paramref name="path"/>.</summary>
    /// <exception cref="SimulatorException">The file is missing or not a recording.</exception>
    public static AskRecording Load(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<AskRecording>(File.ReadAllBytes(path), _json) is { Questions.Count: > 0 } recording
                ? recording
                : throw new SimulatorException($"The recording {path} holds no question.");
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            throw new SimulatorException($"Cannot read the recording {path}: {exception.Message}", exception);
        }
    }

    /// <summary>Writes the recording to <paramref name="path"/>.</summary>
    public void Save(string path) => File.WriteAllText(path, JsonSerializer.Serialize(this, _json) + "\n");

    /// <summary>
    /// The tool results of a recorded and a live step compare equal. A fresh stack gives every Asset, Asset Group, Geofence and Alert Rule
    /// a new id, so each id is compared by its order of first appearance: the ids differ, but which results share one (an Asset's Asset
    /// Group, a rule's Geofence) must not.
    /// </summary>
    public static bool SameToolResults(IReadOnlyList<string> recorded, IReadOnlyList<string> live) =>
        NumberedIds(recorded).SequenceEqual(NumberedIds(live));

    private static List<string> NumberedIds(IReadOnlyList<string> results)
    {
        var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string Number(Match id)
        {
            ids.TryAdd(id.Value, ids.Count);
            return $"<id {ids[id.Value]}>";
        }

        return [.. results.Select(result => Guid().Replace(result, Number))];
    }

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex Guid();
}

/// <summary>One model reply of a recorded question.</summary>
/// <param name="ToolResults">The results of the tool calls the agent had made for this question before this reply, in order.</param>
/// <param name="Reply">The reply, as the OpenAI chat completions API's <c>message</c>: its content and tool calls.</param>
internal sealed record AskRecordedStep(List<string> ToolResults, JsonObject Reply);
