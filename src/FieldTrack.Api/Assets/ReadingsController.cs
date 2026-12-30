using System.ComponentModel.DataAnnotations;
using FieldTrack.Api.Auth;
using FieldTrack.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace FieldTrack.Api.Assets;

/// <summary>An Asset's stored Readings, for history views and route replay. Everyone signed in reads them.</summary>
[ApiController]
[Route("assets/{assetId:guid}/readings")]
[Authorize(Policy = Policies.Read)]
public sealed class ReadingsController(FieldTrackDbContext db) : ControllerBase
{
    /// <summary>
    /// The most Readings one request returns. This read is materialized in the process that also runs ingest,
    /// so a busy Asset's long range is refused instead of filling memory; the streamed CSV export (#42) has no cap.
    /// </summary>
    public const int MaxReadings = 100_000;

    /// <summary>
    /// The most points <c>thinTo</c> may ask for. Each point costs an index probe and a PostGIS conversion, and a
    /// screen draws a few thousand: 100,000 cost about 1.3 s, six times the most expensive unthinned read.
    /// </summary>
    public const int MaxThinTo = 5_000;

    /// <summary>
    /// The response header, <c>true</c>, that marks a thinned range. The count cannot tell: a range with gaps thins to
    /// fewer than <c>thinTo</c> Readings, and one holding exactly <c>thinTo</c> is not thinned.
    /// </summary>
    public const string ThinnedHeader = "X-Thinned";

    /// <summary>
    /// Lists the Readings stamped with the Asset whose Device time is in [<paramref name="from"/>, <paramref name="to"/>),
    /// ordered by Device time. Archived Assets keep their history, so they are listed too.
    /// </summary>
    /// <remarks>
    /// With <c>thinTo</c>, for display: a range holding more Readings than that is thinned to the first Reading of
    /// each of <c>thinTo</c> - 1 even slices of Device time between its first and last Reading, then the last one,
    /// and is never refused for size. A screen draws no more than a few thousand points, and 24 h at demo rate hold
    /// over 300,000 Readings: thinning here keeps the replay's response small and cheap under load (#126).
    /// A thinned response carries the header <c>X-Thinned: true</c>; without it, every Reading in the range is listed.
    /// </remarks>
    /// <response code="400">A missing bound, <paramref name="to"/> not after <paramref name="from"/>, a range over 31 days, <c>thinTo</c> below 2 or above <see cref="MaxThinTo"/>, or an unthinned range holding more than <see cref="MaxReadings"/> Readings.</response>
    /// <response code="404">No Asset has this id.</response>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<ReadingResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<ReadingResponse>>> List(
        Guid assetId,
        [Required] DateTimeOffset? from,
        [Required] DateTimeOffset? to,
        [Range(2, MaxThinTo)] int? thinTo,
        CancellationToken cancellationToken)
    {
        // Npgsql writes timestamptz from UTC values only.
        var (start, end) = (from!.Value.ToUniversalTime(), to!.Value.ToUniversalTime());
        // The same bound as a CSV export.
        if (end <= start || end - start > ReadingCsvExport.MaxRange)
        {
            ModelState.AddModelError(nameof(to), $"The range must end after it starts and span at most {ReadingCsvExport.MaxRange.Days} days.");
            return ValidationProblem(ModelState);
        }

        if (!await db.Assets.AnyAsync(asset => asset.Id == assetId, cancellationToken))
        {
            return NotFound();
        }

        // Readings are outside the EF model (ADR 0003), so this reads them with SQL; the index on
        // (asset_id, device_time) and partition pruning on device_time serve it. Counting up to thinTo + 1 reads
        // the index only.
        if (thinTo is { } points && await db.Database.SqlQuery<long>($"""
                SELECT count(*) AS "Value" FROM (
                    SELECT FROM readings WHERE asset_id = {assetId} AND device_time >= {start} AND device_time < {end}
                    LIMIT {points + 1}) r
                """).SingleAsync(cancellationToken) > points)
        {
            Response.Headers[ThinnedHeader] = "true";
            return await ThinnedAsync(assetId, start, end, points, cancellationToken);
        }

        var readings = await db.Database.SqlQuery<ReadingResponse>($"""
            SELECT d.serial_number AS device_serial_number, r.boot, r.seq AS sequence_number, r.device_time, r.received_time,
                   ST_Y(r.location::geometry) AS latitude, ST_X(r.location::geometry) AS longitude,
                   r.speed_kph, r.engine_temp_c, r.fuel_pct, r.vibration_mm_s, r.battery_v
            FROM readings r
            JOIN devices d ON d.id = r.device_id
            WHERE r.asset_id = {assetId} AND r.device_time >= {start} AND r.device_time < {end}
            ORDER BY r.device_time, r.device_id, r.boot, r.seq
            LIMIT {MaxReadings + 1}
            """).ToListAsync(cancellationToken);
        if (readings.Count > MaxReadings)
        {
            ModelState.AddModelError(nameof(to), $"The range holds more than {MaxReadings} Readings; ask for a shorter one.");
            return ValidationProblem(ModelState);
        }

        return readings;
    }

    /// <summary>
    /// The first Reading of each of <paramref name="points"/> - 1 even slices of Device time between the range's
    /// first and last Reading, then the last. One index probe per slice, so the cost follows the points drawn, not
    /// how many Readings the range holds (24 h at demo rate: about 1 s to number every Reading, tens of ms to probe).
    /// </summary>
    private async Task<List<ReadingResponse>> ThinnedAsync(
        Guid assetId, DateTimeOffset start, DateTimeOffset end, int points, CancellationToken cancellationToken)
    {
        var slices = points - 1;
        // Offsets are built from seconds: an interval's days part would be added as calendar days in the session
        // TimeZone, which moves a slice bound by an hour across a DST change.
        return await db.Database.SqlQuery<ReadingResponse>($"""
            WITH span AS (
                SELECT min(device_time) AS first, max(device_time) AS last FROM readings
                WHERE asset_id = {assetId} AND device_time >= {start} AND device_time < {end}),
            picked AS (
                SELECT slice, r.device_id, r.boot, r.seq, r.device_time, r.received_time, r.location,
                       r.speed_kph, r.engine_temp_c, r.fuel_pct, r.vibration_mm_s, r.battery_v
                FROM span, generate_series(0, {slices - 1}) slice
                CROSS JOIN LATERAL (
                    SELECT * FROM readings r
                    WHERE r.asset_id = {assetId}
                      AND r.device_time >= span.first + make_interval(secs => (extract(epoch FROM span.last - span.first) * slice / {slices})::float8)
                      AND r.device_time < span.first + make_interval(secs => (extract(epoch FROM span.last - span.first) * (slice + 1) / {slices})::float8)
                    ORDER BY r.device_time, r.device_id, r.boot, r.seq
                    LIMIT 1) r
                UNION ALL
                SELECT {slices}, r.device_id, r.boot, r.seq, r.device_time, r.received_time, r.location,
                       r.speed_kph, r.engine_temp_c, r.fuel_pct, r.vibration_mm_s, r.battery_v
                FROM (
                    SELECT * FROM readings
                    WHERE asset_id = {assetId} AND device_time >= {start} AND device_time < {end}
                    ORDER BY device_time DESC, device_id DESC, boot DESC, seq DESC
                    LIMIT 1) r)
            SELECT d.serial_number AS device_serial_number, p.boot, p.seq AS sequence_number, p.device_time, p.received_time,
                   ST_Y(p.location::geometry) AS latitude, ST_X(p.location::geometry) AS longitude,
                   p.speed_kph, p.engine_temp_c, p.fuel_pct, p.vibration_mm_s, p.battery_v
            FROM picked p
            JOIN devices d ON d.id = p.device_id
            ORDER BY p.slice
            """).ToListAsync(cancellationToken);
    }
}
