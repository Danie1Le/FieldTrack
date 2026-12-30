using System.Globalization;
using FieldTrack.Api.Maintenance;
using FieldTrack.Domain.Telemetry;
using FieldTrack.Infrastructure.Identity;
using FieldTrack.Infrastructure.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FieldTrack.IntegrationTests;

public sealed class DatabaseMaintenanceTests(FieldTrackFixture fixture) : AlertTest(fixture)
{
    [Fact]
    public async Task Startup_creates_daily_Reading_partitions_from_7_days_back_to_7_days_ahead()
    {
        // A clock far from the shared host's, so these partitions are made by this host alone.
        var time = new AdjustableTimeProvider { Offset = TimeSpan.FromDays(400) };
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var expected = Enumerable.Range(-7, 15).Select(day => PartitionName(today.AddDays(day))).ToList();

        await using var api = Fixture.Api.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(time)));
        api.StartServer();

        var partitions = await EventuallyAsync(
            () => ReadingPartitionsAsync(),
            names => expected.All(names.Contains));

        expected.ShouldBeSubsetOf(partitions);
        partitions.ShouldNotContain(PartitionName(today.AddDays(-8)));
        partitions.ShouldNotContain(PartitionName(today.AddDays(8)));
    }

    [Fact]
    public async Task A_Reading_partition_holds_one_UTC_day()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        // The shared host's startup run makes it, and this test may run before that run commits.
        var bound = await EventuallyAsync(
            async () =>
            {
                await using var connection = await OpenAsync();
                await using var command = new NpgsqlCommand(
                    "SELECT pg_get_expr(c.relpartbound, c.oid) FROM pg_class c WHERE c.relname = @name", connection);
                command.Parameters.AddWithValue("name", PartitionName(today));
                return (string?)await command.ExecuteScalarAsync(CancellationToken);
            },
            bound => bound is not null);

        bound.ShouldBe($"FOR VALUES FROM ('{today:yyyy-MM-dd} 00:00:00+00') TO ('{today.AddDays(1):yyyy-MM-dd} 00:00:00+00')");
    }

    [Fact]
    public async Task Creating_a_partition_gives_up_rather_than_queue_ingest_behind_a_long_reader()
    {
        await using var reader = await OpenAsync();
        await using var transaction = await reader.BeginTransactionAsync(CancellationToken);
        await using (var lockReadings = new NpgsqlCommand("LOCK TABLE readings IN ACCESS SHARE MODE", reader, transaction))
        {
            await lockReadings.ExecuteNonQueryAsync(CancellationToken);
        }

        await using var scope = Fixture.Api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<FieldTrackDbContext>();
        var day = new DateOnly(2100, 1, 1);

        var refused = await Should.ThrowAsync<PostgresException>(() => db.CreateReadingPartitionsAsync(day, day, CancellationToken));

        refused.SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
    }

    [Fact]
    public async Task Expired_refresh_tokens_are_purged_and_spent_ones_are_kept_one_extra_lifetime()
    {
        var now = DateTimeOffset.UtcNow;
        await using (var scope = Fixture.Api.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FieldTrackDbContext>();
            var user = await db.Users.SingleAsync(CancellationToken);
            db.RefreshTokens.AddRange(
                Token(user.Id, 1, expiresAt: now.AddMinutes(-1), revokedAt: null),
                Token(user.Id, 2, expiresAt: now.AddDays(-8), revokedAt: now.AddDays(-9)),
                // A spent token presented again revokes the whole family (ADR 0002), so it stays one lifetime past expiry.
                Token(user.Id, 3, expiresAt: now.AddDays(1), revokedAt: now.AddMinutes(-1)),
                Token(user.Id, 4, expiresAt: now.AddDays(1), revokedAt: null),
                Token(user.Id, 5, expiresAt: now.AddDays(-1), revokedAt: now.AddDays(-2)));
            await db.SaveChangesAsync(CancellationToken);
        }

        // A new host runs the maintenance job on startup.
        await using var api = Fixture.Api.WithWebHostBuilder(_ => { });
        api.StartServer();

        var kept = await EventuallyAsync(
            async () =>
            {
                await using var scope = Fixture.Api.Services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<FieldTrackDbContext>();
                var hashes = await db.RefreshTokens.Select(token => token.TokenHash).ToListAsync(CancellationToken);
                return hashes.Select(hash => hash[0]).Order().ToList();
            },
            hashes => hashes.Count == 3);

        kept.ShouldBe([(byte)3, (byte)4, (byte)5]);
    }

    [Fact]
    public async Task Rejected_messages_older_than_the_retention_are_purged()
    {
        var now = DateTimeOffset.UtcNow;
        await using (var scope = Fixture.Api.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FieldTrackDbContext>();
            db.RejectedMessages.AddRange(
                Rejected("old", now - DatabaseMaintenanceJob.RejectedMessageRetention - TimeSpan.FromMinutes(1)),
                Rejected("recent", now - DatabaseMaintenanceJob.RejectedMessageRetention + TimeSpan.FromHours(1)));
            await db.SaveChangesAsync(CancellationToken);
        }

        // A new host runs the maintenance job on startup.
        await using var api = Fixture.Api.WithWebHostBuilder(_ => { });
        api.StartServer();

        var kept = await EventuallyAsync(
            async () =>
            {
                await using var scope = Fixture.Api.Services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<FieldTrackDbContext>();
                return await db.RejectedMessages.Select(message => message.Topic).ToListAsync(CancellationToken);
            },
            topics => topics.Count == 1);

        kept.ShouldBe(["recent"]);
    }

    [Fact]
    public async Task Reading_keys_older_than_8_days_by_Device_time_are_purged_and_newer_ones_are_kept()
    {
        var now = DateTimeOffset.UtcNow;
        await using var database = await OpenAsync();
        await InsertKeysAsync(database, seq: 1, now.AddDays(-8).AddMinutes(-1));
        await InsertKeysAsync(database, seq: 2, now.AddDays(-8).AddHours(1));
        await InsertKeysAsync(database, seq: 3, now);

        // A new host runs the maintenance job on startup.
        await using var api = Fixture.Api.WithWebHostBuilder(_ => { });
        api.StartServer();

        (await EventuallyAsync(() => KeySequenceNumbersAsync(database), kept => kept.Length == 2)).ShouldBe([2L, 3L]);
    }

    [Fact]
    public async Task One_maintenance_run_purges_more_old_Reading_keys_than_one_transaction_deletes()
    {
        var now = DateTimeOffset.UtcNow;
        await using var database = await OpenAsync();
        await InsertKeysAsync(database, seq: 1, now.AddDays(-30), count: (2 * DatabaseMaintenanceJob.ReadingKeyPurgeSize) + 1);
        await InsertKeysAsync(database, seq: 1_000_000, now);

        await using var api = Fixture.Api.WithWebHostBuilder(_ => { });
        api.StartServer();

        (await EventuallyAsync(() => KeySequenceNumbersAsync(database), kept => kept.Length == 1)).ShouldBe([1_000_000L]);
    }

    [Fact]
    public async Task A_Reading_key_delete_takes_the_oldest_up_to_its_limit_and_keeps_a_key_exactly_at_the_cutoff()
    {
        // Far ahead, so the shared host's own purge, which may still be running, never takes these keys.
        var cutoff = new DateTimeOffset(2100, 1, 2, 0, 0, 0, TimeSpan.Zero);
        await using var database = await OpenAsync();
        await using var scope = Fixture.Api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<FieldTrackDbContext>();
        (await DeleteAsync(DateTimeOffset.MinValue)).ShouldBeNull();
        // Newest first, so the order they are deleted in is not the order they were stored in.
        await InsertKeysAsync(database, seq: 4, cutoff);
        await InsertKeysAsync(database, seq: 3, cutoff.AddMilliseconds(-1));
        await InsertKeysAsync(database, seq: 2, cutoff.AddDays(-1));
        await InsertKeysAsync(database, seq: 1, cutoff.AddDays(-2));

        (await DeleteAsync(DateTimeOffset.MinValue)).ShouldBe(cutoff.AddDays(-1));
        (await KeySequenceNumbersAsync(database)).ShouldBe([3L, 4L]);
        (await DeleteAsync(cutoff)).ShouldBeNull();
        (await DeleteAsync(cutoff.AddMilliseconds(-1))).ShouldBe(cutoff.AddMilliseconds(-1));
        (await DeleteAsync(DateTimeOffset.MinValue)).ShouldBeNull();
        (await KeySequenceNumbersAsync(database)).ShouldBe([4L]);

        Task<DateTimeOffset?> DeleteAsync(DateTimeOffset from) => db.DeleteReadingKeysAsync(from, cutoff, 2, CancellationToken);
    }

    [Fact]
    public async Task Rule_states_forget_Readings_whose_keys_are_gone_also_when_the_purge_stops_at_its_time_limit()
    {
        var now = DateTimeOffset.UtcNow;
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin);
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        await WriteAsync([Received(0, DateTimeOffset.UtcNow, 90, boot: 57)]);
        await using var database = await OpenAsync();
        await SqlAsync(database, "UPDATE reading_keys SET device_time = device_time - interval '40 days'");
        await InsertKeysAsync(database, seq: 1, now.AddDays(-30), count: 2 * DatabaseMaintenanceJob.ReadingKeyPurgeSize);

        await using var api = Fixture.Api.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(new HurriedTimeProvider())));
        api.StartServer();

        (await EventuallyAsync(() => SqlAsync(database, "SELECT last_boot FROM alert_rule_states"), boot => boot is DBNull)).ShouldBe(DBNull.Value);
        (await KeySequenceNumbersAsync(database)).Length.ShouldBe(DatabaseMaintenanceJob.ReadingKeyPurgeSize + 1);
    }

    [Fact]
    public async Task Looking_for_Readings_without_a_key_does_not_scan_the_Reading_keys()
    {
        using var admin = await AdminClientAsync();
        var (_, asset) = await AttachedDeviceAsync(admin);
        await CreateAsync(admin, "/alert-rules", Overheat(asset));
        await WriteAsync([Received(0, DateTimeOffset.UtcNow, 90)]);
        await using var database = await OpenAsync();
        await InsertKeysAsync(database, seq: 1, DateTimeOffset.UtcNow, count: 20_000);
        await using var scope = Fixture.Api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<FieldTrackDbContext>();
        // Postgres publishes a session's scan counts between transactions, so within one they only grow. The lookup joins this
        // one, as it finds nothing to forget.
        await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken);
        var (scansBefore, probesBefore) = await ScansAsync();

        await db.ForgetReadingsWithoutKeyAsync(CancellationToken);

        var (scans, probes) = await ScansAsync();
        (scans - scansBefore).ShouldBe(0);
        (probes - probesBefore).ShouldBe(1);

        async Task<(long Sequential, long ByIndex)> ScansAsync()
        {
            var counts = await db.Database
                .SqlQuery<long>($"""SELECT unnest(ARRAY[seq_scan, idx_scan]) AS "Value" FROM pg_stat_xact_user_tables WHERE relname = 'reading_keys'""")
                .ToListAsync(CancellationToken);
            return (counts[0], counts[1]);
        }
    }

    // Every look at the clock finds 11 minutes gone, past the purge's limit.
    private sealed class HurriedTimeProvider : TimeProvider
    {
        private long _timestamp;

        public override long GetTimestamp() => Interlocked.Add(ref _timestamp, 11 * 60 * TimestampFrequency);
    }

    // Keys with consecutive Sequence numbers from seq, all at one Device time.
    private static async Task InsertKeysAsync(NpgsqlConnection database, long seq, DateTimeOffset deviceTime, int count = 1) =>
        await SqlAsync(database, """
            INSERT INTO reading_keys (device_id, boot, seq, device_time, content_hash)
            SELECT '00000000-0000-0000-0000-000000000001'::uuid, 1, g, @p1, '\x00'::bytea FROM generate_series(@p0, @p0 + @p2 - 1) g
            """, seq, deviceTime, (long)count);

    private static async Task<long[]> KeySequenceNumbersAsync(NpgsqlConnection database) =>
        (long[])(await SqlAsync(database, "SELECT coalesce(array_agg(seq ORDER BY seq), '{}') FROM reading_keys"))!;

    private static RejectedMessage Rejected(string topic, DateTimeOffset receivedTime) =>
        new() { Topic = topic, Payload = [], Reason = RejectReason.BadJson, ReceivedTime = receivedTime };

    private static RefreshToken Token(Guid userId, byte hash, DateTimeOffset expiresAt, DateTimeOffset? revokedAt) => new()
    {
        UserId = userId,
        TokenHash = [hash],
        CreatedAt = expiresAt.AddDays(-7),
        ExpiresAt = expiresAt,
        RevokedAt = revokedAt,
    };

    private static string PartitionName(DateOnly day) => $"readings_{day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";

    private async Task<List<string>> ReadingPartitionsAsync()
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT c.relname FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid WHERE i.inhparent = 'readings'::regclass",
            connection);
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        var names = new List<string>();
        while (await reader.ReadAsync(CancellationToken))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(Fixture.DatabaseConnectionString);
        await connection.OpenAsync(CancellationToken);
        return connection;
    }
}
