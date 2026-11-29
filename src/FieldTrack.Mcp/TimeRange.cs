using System.Globalization;
using ModelContextProtocol;

namespace FieldTrack.Mcp;

/// <summary>
/// The from and to arguments the tools share: a range of [from, to) in ISO 8601 UTC, at most 31 days long like the
/// API's Readings range, so a model gets a clear tool error instead of the API's 400.
/// </summary>
internal static class TimeRange
{
    /// <summary>The longest range, the API's bound on a Readings range and a CSV export.</summary>
    public static readonly TimeSpan MaxLength = TimeSpan.FromDays(31);

    /// <summary>Throws a tool error unless <paramref name="to"/> is after <paramref name="from"/> and at most <see cref="MaxLength"/> later.</summary>
    public static void Check(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from)
        {
            throw new McpException("to must be after from.");
        }

        if (to - from > MaxLength)
        {
            throw new McpException($"The range from from to to must span at most {MaxLength.Days} days; ask for a shorter one.");
        }
    }

    /// <summary><paramref name="time"/> as a query string value: ISO 8601 UTC, escaped.</summary>
    public static string Query(DateTimeOffset time) => Uri.EscapeDataString(time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
}
