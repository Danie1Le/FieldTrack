using System.Buffers.Binary;
using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FieldTrack.Infrastructure.Persistence;

/// <summary>
/// Streams one Asset's Readings as CSV straight from Postgres (#42): <c>COPY ... TO STDOUT</c> formats every Reading in
/// the range, never thinned, and the bytes go to the caller's stream as they arrive, so 31 days of a busy Asset
/// (over 10 million Readings at demo rate) never sit in memory. Running exports are counted per user with
/// session-level advisory locks, which work across replicas and vanish with a dropped connection.
/// </summary>
public static class ReadingCsvExport
{
    /// <summary>The most exports one user runs at once (spec #21).</summary>
    public const int MaxRunningPerUser = 2;

    /// <summary>
    /// The longest Device-time range one export, or one history read (<c>GET /assets/{id}/readings</c>), covers
    /// (#19: 31 days, no row cap for an export).
    /// </summary>
    public static readonly TimeSpan MaxRange = TimeSpan.FromDays(31);

    private const int BufferSize = 64 * 1024;

    // Every time is UTC in ISO 8601 with a Z (spec #21).
    private const string IsoUtc = "YYYY-MM-DD\"T\"HH24:MI:SS.US\"Z\"";

    /// <summary>
    /// The advisory lock key of one of a user's slots: the last 64 bits of the id, with the slot folded into the lowest.
    /// A user's id is a version 7 Guid: it starts with its creation time and ends in 62 random bits, after two fixed ones (10).
    /// The partition maintenance lock is in the same key space, but is a widened 32-bit hash, so its top two bits are equal
    /// and it never meets a slot.
    /// </summary>
    private static long SlotKey(Guid userId, int slot) =>
        BinaryPrimitives.ReadInt64BigEndian(userId.ToByteArray(bigEndian: true).AsSpan(8)) ^ slot;

    /// <summary>How many exports <paramref name="userId"/> is running now, on any host.</summary>
    public static Task<int> RunningAsync(FieldTrackDbContext db, Guid userId, CancellationToken cancellationToken) =>
        // A bigint advisory lock shows its key's halves as classid and objid, with objsubid 1.
        db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM pg_locks
            WHERE locktype = 'advisory' AND granted AND objsubid = 1
              AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
              AND ((classid::bigint << 32) | objid::bigint) = ANY({Enumerable.Range(0, MaxRunningPerUser).Select(slot => SlotKey(userId, slot)).ToArray()})
            """).SingleAsync(cancellationToken);

    /// <summary>
    /// Takes one of <paramref name="userId"/>'s export slots on <paramref name="connection"/>'s session, or returns null
    /// when all <see cref="MaxRunningPerUser"/> are taken. Dispose the slot when the export ends.
    /// </summary>
    public static async Task<IAsyncDisposable?> TryStartAsync(NpgsqlConnection connection, Guid userId, CancellationToken cancellationToken)
    {
        for (var slot = 0; slot < MaxRunningPerUser; slot++)
        {
            var key = SlotKey(userId, slot);
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock($1)", connection)
            {
                Parameters = { new() { Value = key } },
            };
            if ((bool)(await command.ExecuteScalarAsync(cancellationToken))!)
            {
                return new Slot(connection, key);
            }
        }

        return null;
    }

    /// <summary>
    /// How much Device time one COPY covers. A range spanning whole partitions makes the planner scan and sort them before
    /// the first row: 31 days at demo rate (10.7 million Readings) sent no byte for over 30 s, so Npgsql's read timed out,
    /// and the parallel sort starved ingest. A day sorts in about a second.
    /// </summary>
    private static readonly TimeSpan Chunk = TimeSpan.FromDays(1);

    /// <summary>
    /// Writes the Readings stamped with <paramref name="assetId"/> whose Device time is in [<paramref name="from"/>,
    /// <paramref name="to"/>) to <paramref name="destination"/> as CSV with a header row, ordered by Device time.
    /// </summary>
    public static async Task CopyAsync(
        NpgsqlConnection connection, Guid assetId, DateTimeOffset from, DateTimeOffset to, Stream destination, CancellationToken cancellationToken)
    {
        await using var writer = new StreamWriter(destination, new UTF8Encoding(false), BufferSize, leaveOpen: true);
        var buffer = new char[BufferSize];
        // Compares before adding: start + Chunk overflows for a range ending near DateTimeOffset.MaxValue.
        for (var start = from; start < to;)
        {
            var end = to - start > Chunk ? start + Chunk : to;
            // Npgsql's raw copy is binary only; a text export decodes and the writer encodes again, one buffer at a time.
            using var csv = await connection.BeginTextExportAsync(CopyCommand(assetId, start, end, header: start == from), cancellationToken);
            int read;
            while ((read = await csv.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await writer.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }

            start = end;
        }
    }

    // COPY takes no parameters. Only a Guid and UTC times formatted here reach the SQL, never text a user typed.
    // A serial starting with - (the only formula character a serial may hold) is prefixed with ' so a spreadsheet
    // reads it as text (CSV injection); Asset names are not in the file. The ' is part of the exported value and
    // consumers strip it (documented on ExportRequest).
    private static string CopyCommand(Guid assetId, DateTimeOffset from, DateTimeOffset to, bool header) =>
        string.Create(CultureInfo.InvariantCulture, $"""
            COPY (
                SELECT CASE WHEN d.serial_number ~ '^[-=+@]' THEN '''' || d.serial_number ELSE d.serial_number END AS device_serial,
                       r.boot, r.seq,
                       to_char(r.device_time AT TIME ZONE 'UTC', '{IsoUtc}') AS device_time,
                       to_char(r.received_time AT TIME ZONE 'UTC', '{IsoUtc}') AS received_time,
                       ST_Y(r.location::geometry) AS lat, ST_X(r.location::geometry) AS lon,
                       r.speed_kph, r.engine_temp_c, r.fuel_pct, r.vibration_mm_s, r.battery_v
                FROM readings r
                JOIN devices d ON d.id = r.device_id
                WHERE r.asset_id = '{assetId}' AND r.device_time >= '{from.UtcDateTime:O}' AND r.device_time < '{to.UtcDateTime:O}'
                ORDER BY r.device_time, r.device_id, r.boot, r.seq
            ) TO STDOUT WITH (FORMAT csv{(header ? ", HEADER" : "")})
            """);

    private sealed class Slot(NpgsqlConnection connection, long key) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            // A broken connection has ended its session, and the lock with it.
            if (connection.FullState != ConnectionState.Open)
            {
                return;
            }

            await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock($1)", connection)
            {
                Parameters = { new() { Value = key } },
            };
            await command.ExecuteScalarAsync(CancellationToken.None);
        }
    }
}
