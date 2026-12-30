using FieldTrack.Api.Auth;
using FieldTrack.Domain.Telemetry;
using FieldTrack.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FieldTrack.Api.Maintenance;

/// <summary>
/// Housekeeping the database needs on a clock, run at startup and then hourly: daily Reading partitions
/// for every day ingest may write to (ADR 0003), and the purge of old refresh tokens (ADR 0002), old Rejected messages and old Reading keys (ADR 0003),
/// after which rule states forget the Readings whose keys are gone.
/// </summary>
public sealed partial class DatabaseMaintenanceJob(IServiceScopeFactory scopes, TimeProvider time, ILogger<DatabaseMaintenanceJob> logger)
    : BackgroundService
{
    /// <summary>How many days ahead partitions exist (spec #21).</summary>
    public const int PartitionDaysAhead = 7;

    /// <summary>
    /// How long Rejected messages are kept. Anyone who can publish can add them, so they cannot be kept forever;
    /// a month is long enough to see why a Device's Readings went missing.
    /// </summary>
    public static readonly TimeSpan RejectedMessageRetention = TimeSpan.FromDays(30);

    /// <summary>
    /// How long a Reading key is kept, by Device time (ADR 0003). It must outlast every Device time ingest still accepts,
    /// or a resent Reading would be stored twice, so it follows <see cref="TelemetryPayload.MaxLate"/>. The extra day covers
    /// the time between a Reading's Received time and its commit, and a clock that was wrong for a while.
    /// </summary>
    public static readonly TimeSpan ReadingKeyRetention = TelemetryPayload.MaxLate + TimeSpan.FromDays(1);

    /// <summary>
    /// The most Reading keys one transaction deletes, so a large purge is many short transactions and not one long one.
    /// </summary>
    public const int ReadingKeyPurgeSize = 10_000;

    // A first purge of a table that grew for months stops here and goes on next hour, so it never delays the partitions.
    private static readonly TimeSpan _readingKeyPurgeLimit = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan _interval = TimeSpan.FromHours(1);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_interval, time);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                // Partitions exist days ahead, so one failed run is retried next hour without harm.
                LogFailed(exception);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<FieldTrackDbContext>();
        var now = time.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);

        // Back as far as the oldest Device time ingest accepts, so a late Reading always has a partition.
        await db.CreateReadingPartitionsAsync(today.AddDays(-TelemetryPayload.MaxLate.Days), today.AddDays(PartitionDaysAhead), cancellationToken);

        // A spent (revoked) token presented again is how token theft is detected (ADR 0002), so spent tokens stay
        // one extra lifetime after they expire; unspent ones go as soon as they expire.
        var spentCutoff = now - TokenService.RefreshTokenLifetime;
        await db.RefreshTokens
            .Where(token => token.ExpiresAt < spentCutoff || (token.RevokedAt == null && token.ExpiresAt < now))
            .ExecuteDeleteAsync(cancellationToken);

        var rejectedCutoff = now - RejectedMessageRetention;
        await db.RejectedMessages.Where(message => message.ReceivedTime < rejectedCutoff).ExecuteDeleteAsync(cancellationToken);

        var keyCutoff = now - ReadingKeyRetention;
        var started = time.GetTimestamp();
        DateTimeOffset? from = DateTimeOffset.MinValue;
        do
        {
            // From the last Device time deleted, not after it: more keys may share it.
            from = await db.DeleteReadingKeysAsync(from.Value, keyCutoff, ReadingKeyPurgeSize, cancellationToken);
        }
        while (from is not null && time.GetElapsedTime(started) < _readingKeyPurgeLimit);

        // Also after a purge that stopped at its limit: the keys it did delete may be ones that rule states look for.
        await db.ForgetReadingsWithoutKeyAsync(cancellationToken);
    }

    [LoggerMessage(LogLevel.Error, "Database maintenance failed; retrying in an hour.")]
    private partial void LogFailed(Exception exception);
}
