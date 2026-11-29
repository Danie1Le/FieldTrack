using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using static FieldTrack.IntegrationTests.FieldTrackApiFactory;

namespace FieldTrack.IntegrationTests;

public sealed class TokenLoggingTests(FieldTrackFixture fixture) : IntegrationTest(fixture)
{
    [Fact]
    public async Task Passwords_and_tokens_never_appear_in_logs_even_at_Trace_level()
    {
        var logs = new CapturingLoggerProvider();
        await using var api = Fixture.Api.WithWebHostBuilder(builder => builder
            .UseSetting("Logging:LogLevel:Default", "Trace")
            .UseSetting("Logging:LogLevel:Microsoft.AspNetCore", "Trace")
            // A provider-specific level outranks every provider-less rule, so it must not bring the token back.
            .UseSetting($"Logging:{CapturingLoggerProvider.Alias}:LogLevel:Default", "Trace")
            .ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = api.CreateClient();

        var signedIn = await AuthClient.AuthorizeAsync(client, AdminEmail, AdminPassword);
        using var refreshed = await AuthClient.PostRefreshAsync(client, signedIn.RefreshToken);
        var tokens = await AuthClient.ReadTokensAsync(refreshed);
        await using (await LiveClient.ConnectAsync(api, tokens.AccessToken))
        {
        }

        await AuthClient.CreateUserAsync(client, "operator@fieldtrack.test", "Operator", "Operator-pass-1");

        logs.Entries.ShouldNotBeEmpty();
        string[] secrets =
        [
            AdminPassword, signedIn.AccessToken, signedIn.RefreshToken, tokens.AccessToken, tokens.RefreshToken,
            AuthClient.TemporaryPassword, "Operator-pass-1",
        ];
        foreach (var secret in secrets)
        {
            logs.Entries.Where(entry => entry.Contains(secret, StringComparison.Ordinal)).ShouldBeEmpty();
        }
    }
}
