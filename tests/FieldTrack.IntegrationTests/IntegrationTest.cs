using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FieldTrack.Api.Auth;
using FieldTrack.Api.Ingest;
using FieldTrack.Infrastructure.Identity;
using FieldTrack.Infrastructure.Ingest;
using FieldTrack.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FieldTrack.IntegrationTests;

/// <summary>
/// Base for tests against the API host: each test starts from an empty database. Tests share one
/// database and reset it before each test, so test collections run serially (xunit.runner.json).
/// </summary>
public abstract class IntegrationTest(FieldTrackFixture fixture) : IAsyncLifetime
{
    private readonly List<string> _ingestClientIds = [];

    /// <summary>The shared containers and API host.</summary>
    protected FieldTrackFixture Fixture { get; } = fixture;

    /// <summary>Cancelled when the test run is aborted or the test times out.</summary>
    protected static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        await Fixture.ResetDatabaseAsync();
        // The reset also deletes the users the host seeded at startup; seed them again.
        await UserSeeder.SeedAsync(Fixture.Api.Services);

        // Unlike a freshly started host, let tests sign in as the Admin with the configured password.
        // AuthStartupTests covers the first-sign-in password change (#61).
        await WithUsersAsync(async users =>
        {
            var admin = (await users.FindByEmailAsync(FieldTrackApiFactory.AdminEmail)).ShouldNotBeNull();
            admin.MustChangePassword = false;
            (await users.UpdateAsync(admin)).Succeeded.ShouldBeTrue();
        });
    }

    /// <summary>Runs <paramref name="action"/> with a <see cref="UserManager{TUser}"/> from a fresh scope of the shared host.</summary>
    protected async Task WithUsersAsync(Func<UserManager<FieldTrackUser>, Task> action)
    {
        await using var scope = Fixture.Api.Services.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<UserManager<FieldTrackUser>>());
    }

    /// <summary>
    /// A host where every Asset and Device counts as having Readings, so deletes take the Archive branch
    /// without publishing telemetry first. AssetTests and IngestTests cover the same branch with real Readings.
    /// </summary>
    protected WebApplicationFactory<Program> ApiWhereEverythingHasReadings() =>
        Fixture.Api.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddScoped<IReadingHistory, EverythingHasReadings>()));

    /// <summary>
    /// Starts a host running the ingest worker on a broker session of its own, created before this returns,
    /// so every message published afterwards reaches it. <paramref name="time"/> replaces the clock; pass
    /// <paramref name="clientId"/> to resume a session the test set up, <paramref name="crashes"/> to make it crash, and
    /// <paramref name="services"/> to replace more.
    /// </summary>
    protected async Task<WebApplicationFactory<Program>> StartIngestAsync(
        TimeProvider? time = null, string? clientId = null, IIngestCrashPoints? crashes = null, Action<IServiceCollection>? services = null)
    {
        clientId ??= NewIngestClientId();
        await TelemetryPublisher.CreateIngestSessionAsync(Fixture, clientId);
        var api = Fixture.Api.WithWebHostBuilder(builder => builder
            .UseSetting($"{IngestOptions.SectionName}:{nameof(IngestOptions.ClientId)}", clientId)
            .ConfigureTestServices(collection =>
            {
                collection.AddHostedService<IngestWorker>();
                if (time is not null)
                {
                    collection.AddSingleton(time);
                }

                if (crashes is not null)
                {
                    collection.AddSingleton(crashes);
                }

                services?.Invoke(collection);
            }));
        api.StartServer();
        return api;
    }

    /// <summary>A broker session name no other test uses; the session is dropped when the test ends.</summary>
    protected string NewIngestClientId()
    {
        var clientId = $"fieldtrack-ingest-test-{Guid.NewGuid():N}";
        _ingestClientIds.Add(clientId);
        return clientId;
    }

    /// <summary>A payload carrying only an engine temperature, for Alert Rule tests.</summary>
    protected static string Temp(long seq, DateTimeOffset deviceTime, double engineTempC, int boot = 1) =>
        TelemetryPublisher.Payload(boot, seq, deviceTime, more: FormattableString.Invariant($",\"engineTempC\":{engineTempC}"));

    /// <summary>Reads until <paramref name="done"/> holds or <paramref name="within"/> (30 s by default: only a failing test waits that long, and a shared CI runner can be several times slower than a laptop) passes, and returns the last value read.</summary>
    protected static async Task<T> EventuallyAsync<T>(Func<Task<T>> read, Func<T, bool> done, TimeSpan? within = null)
    {
        var deadline = DateTime.UtcNow + (within ?? TimeSpan.FromSeconds(30));
        while (true)
        {
            var value = await read();
            if (done(value) || DateTime.UtcNow > deadline)
            {
                return value;
            }

            await Task.Delay(50, CancellationToken);
        }
    }

    /// <summary>
    /// Waits until <paramref name="count"/> sessions on the database are waiting for a lock. A host's startup purge of Reading
    /// keys is not counted: it runs in the background, so it can meet a test's lock on that table.
    /// </summary>
    protected async Task LockWaitsAsync(int count)
    {
        await using var database = await OpenDatabaseAsync();
        var waiting = await EventuallyAsync(
            async () => (long)(await SqlAsync(database, """
                SELECT count(*) FROM pg_stat_activity
                WHERE wait_event_type = 'Lock' AND datname = current_database() AND query NOT LIKE '%DELETE FROM reading_keys%'
                """))!,
            waiting => waiting >= count);
        waiting.ShouldBe(count);
    }

    /// <summary>A connection of the test's own to the API's database, for SQL the API does not expose.</summary>
    protected async Task<NpgsqlConnection> OpenDatabaseAsync()
    {
        var connection = new NpgsqlConnection(Fixture.DatabaseConnectionString);
        await connection.OpenAsync(CancellationToken);
        return connection;
    }

    /// <summary>Runs <paramref name="sql"/> with parameters <c>@p0</c>, <c>@p1</c>... and returns the first column of the first row.</summary>
    protected static async Task<object?> SqlAsync(NpgsqlConnection connection, string sql, params object[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        for (var i = 0; i < parameters.Length; i++)
        {
            command.Parameters.AddWithValue($"p{i}", parameters[i]);
        }

        return await command.ExecuteScalarAsync(CancellationToken);
    }

    /// <summary>A client signed in as the Admin, on <paramref name="api"/> or the shared host.</summary>
    protected async Task<HttpClient> AdminClientAsync(WebApplicationFactory<Program>? api = null)
    {
        var client = (api ?? Fixture.Api).CreateClient();
        await AuthClient.AuthorizeAsync(client, FieldTrackApiFactory.AdminEmail, FieldTrackApiFactory.AdminPassword);
        return client;
    }

    /// <summary>POSTs <paramref name="body"/> to <paramref name="path"/>, expects 201 and returns the new id.</summary>
    protected static async Task<string> CreateAsync(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body, CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken)).GetProperty("id").GetString()!;
    }

    /// <summary>GETs a list endpoint.</summary>
    protected static async Task<JsonElement[]> ListAsync(HttpClient client, string path) =>
        (await client.GetFromJsonAsync<JsonElement[]>(path, CancellationToken)).ShouldNotBeNull();

    /// <summary>The body of POST /alert-rules; nullable members so tests can leave each one out.</summary>
#pragma warning disable IDE1006 // JSON property names
    protected sealed record RuleRequest(
        string name, string? kind, string? assetId, string? assetGroupId, string? severity, bool enabled,
        string? sensor, string? @operator, object? threshold, double? hysteresis, object? offlineSeconds = null);
#pragma warning restore IDE1006

    /// <summary>A Threshold rule: engine temperature above 105, clearing below 100.</summary>
    protected static RuleRequest Overheat(string? assetId = null, string? assetGroupId = null) =>
        new("Engine overheat", "Threshold", assetId, assetGroupId, "Critical", true, "EngineTempC", "GreaterThan", 105, 5);

    /// <summary>An Offline rule on <paramref name="assetId"/>: <paramref name="offlineSeconds"/> without a Reading.</summary>
    protected static RuleRequest Silent(string assetId, int? offlineSeconds = 60) =>
        new("Generator silent", "Offline", assetId, null, "Critical", true, null, null, null, null, offlineSeconds);

    /// <summary>
    /// Places an Alert directly, as ingest would write it: a Threshold Alert with a Reading, or with
    /// <paramref name="offline"/> an Offline Alert, which has none. Resolved ones resolved as Cleared.
    /// </summary>
    protected async Task<Guid> InsertAlertAsync(string rule, string asset, string status = "Open", DateTimeOffset? raisedAt = null, bool offline = false)
    {
        var id = Guid.NewGuid();
        await using var database = await OpenDatabaseAsync();
        await SqlAsync(database, """
            INSERT INTO alerts (id, alert_rule_id, asset_id, reading_device_id, reading_boot, reading_sequence_number, severity, message,
                                status, raised_at, created_at, resolved_at, resolve_reason, from_backlog)
            SELECT @p0, @p1, @p2, r.device_id, r.boot, r.seq, 'Critical', r.message,
                   @p3, @p4, now(), CASE WHEN @p3 = 'Resolved' THEN now() END, CASE WHEN @p3 = 'Resolved' THEN 'Cleared' END, false
            FROM (SELECT gen_random_uuid() AS device_id, 1 AS boot, 7::bigint AS seq, 'Engine temp 108.4 °C, above 105 (clears below 100)' AS message
                  WHERE NOT @p5
                  UNION ALL
                  SELECT NULL, NULL, NULL, 'No Reading received for 60 s' WHERE @p5) r
            """, id, Guid.Parse(rule), Guid.Parse(asset), status, raisedAt ?? DateTimeOffset.UtcNow, offline);
        return id;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // A session a test leaves behind keeps queueing every later test's telemetry on the shared broker, so the bench's backlog never empties.
        foreach (var clientId in _ingestClientIds)
        {
            await TelemetryPublisher.DropIngestSessionAsync(Fixture, clientId);
        }

        GC.SuppressFinalize(this);
    }
}
