using FieldTrack.Domain.Telemetry;
using FieldTrack.Infrastructure.Ingest;
using FieldTrack.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FieldTrack.IntegrationTests;

/// <summary>
/// Base for Alert tests: an Engine overheat rule on an Asset fitted with a Device, and Readings written straight
/// through <see cref="ReadingWriter"/> so each test controls its batches exactly.
/// </summary>
public abstract class AlertTest(FieldTrackFixture fixture) : IntegrationTest(fixture)
{
    // A fresh writer per call, as a new ingest session would open.
    protected async Task WriteAsync(IReadOnlyList<ReceivedReading> readings)
    {
        await using var writer = await ReadingWriter.OpenAsync(Fixture.Api.Services.GetRequiredService<NpgsqlDataSource>(), TimeProvider.System, CancellationToken);
        await writer.WriteAsync(readings, [], CancellationToken);
    }

    protected static ReceivedReading Received(long seq, DateTimeOffset deviceTime, float engineTempC, string serialNumber = "TRK-007", int boot = 1) =>
        new(TelemetryPublisher.TopicOf(serialNumber), serialNumber, new Reading(boot, seq, TelemetryPublisher.MillisUp(deviceTime), 51.5, -0.12, null, engineTempC, null, null, null),
            DateTimeOffset.UtcNow, [(byte)seq], Redelivered: false);

    /// <summary>What a maintenance run does once the Reading keys of <paramref name="boot"/> are 8 days old: purges them, then lets rule states forget.</summary>
    protected async Task PurgeKeysAsync(int boot)
    {
        await using var database = await OpenDatabaseAsync();
        await SqlAsync(database, "DELETE FROM reading_keys WHERE boot = @p0", boot);
        await ForgetReadingsWithoutKeyAsync();
    }

    protected async Task ForgetReadingsWithoutKeyAsync()
    {
        await using var scope = Fixture.Api.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<FieldTrackDbContext>().ForgetReadingsWithoutKeyAsync(CancellationToken);
    }

    protected static async Task<(string Device, string Asset)> AttachedDeviceAsync(HttpClient admin, string serialNumber = "TRK-007", string? assetGroupId = null)
    {
        var device = await CreateAsync(admin, "/devices", new { serialNumber });
        var asset = await CreateAsync(admin, "/assets", new { name = $"Asset of {serialNumber}", type = "Truck", assetGroupId });
        await CreateAsync(admin, "/attachments", new { deviceId = device, assetId = asset });
        return (device, asset);
    }
}
