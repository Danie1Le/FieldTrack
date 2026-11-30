using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace FieldTrack.Mcp;

/// <summary>
/// How every tool writes its result: compact JSON with no nulls and no defaults, so answers fit a small model's
/// context (spec #182). A value whose default means something (a 0 threshold, a 0 latitude) is declared nullable.
/// </summary>
internal static class ToolJson
{
    private static readonly JsonSerializerOptions _compact = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        // Text such as "108.4 °C" stays as written rather than escaped as °; HTML-sensitive characters are still escaped.
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    /// <summary>Writes <paramref name="value"/> as a tool result.</summary>
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, _compact);
}
