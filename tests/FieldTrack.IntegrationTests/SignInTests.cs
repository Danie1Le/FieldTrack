using System.Globalization;
using System.Net;
using System.Text;
using FieldTrack.Api.Auth;
using FieldTrack.Infrastructure.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using static FieldTrack.IntegrationTests.FieldTrackApiFactory;

namespace FieldTrack.IntegrationTests;

public sealed class SignInTests(FieldTrackFixture fixture) : IntegrationTest(fixture)
{
    [Fact]
    public async Task Admin_signs_in_with_email_and_password_and_gets_a_15_minute_access_token_and_a_refresh_token()
    {
        using var client = Fixture.Api.CreateClient();

        var tokens = await AuthClient.SignInAsync(client, AdminEmail, AdminPassword);

        var accessToken = new JsonWebToken(tokens.AccessToken);
        accessToken.Alg.ShouldBe("HS256");
        (accessToken.ValidTo - accessToken.IssuedAt).ShouldBe(TimeSpan.FromMinutes(15));
        AuthClient.RolesOf(tokens.AccessToken).ShouldBe(["Admin"]);
        accessToken.GetClaim("email").Value.ShouldBe(AdminEmail);
        tokens.AccessTokenExpiresAt.ShouldBe(new DateTimeOffset(accessToken.ValidTo, TimeSpan.Zero));
        tokens.RefreshToken.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Wrong_password_is_refused()
    {
        using var client = Fixture.Api.CreateClient();

        using var response = await AuthClient.PostSignInAsync(client, AdminEmail, "Wrong-pass-1");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Five_wrong_passwords_lock_the_account_out()
    {
        using var client = Fixture.Api.CreateClient();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            using var failed = await AuthClient.PostSignInAsync(client, AdminEmail, "Wrong-pass-1");
        }

        using var response = await AuthClient.PostSignInAsync(client, AdminEmail, AdminPassword);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Four_wrong_passwords_do_not_lock_the_account_out()
    {
        using var client = Fixture.Api.CreateClient();
        for (var attempt = 0; attempt < 4; attempt++)
        {
            using var failed = await AuthClient.PostSignInAsync(client, AdminEmail, "Wrong-pass-1");
        }

        using var response = await AuthClient.PostSignInAsync(client, AdminEmail, AdminPassword);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Eleven_people_behind_one_address_sign_in_within_a_minute()
    {
        const string password = "Operator-pass-1";
        using var admin = Fixture.Api.CreateClient();
        await AuthClient.AuthorizeAsync(admin, AdminEmail, AdminPassword);
        var emails = Enumerable.Range(1, 11).Select(person => $"person{person}@fieldtrack.test").ToList();
        foreach (var email in emails)
        {
            await AuthClient.CreateUserAsync(admin, email, "Operator", password);
        }

        await using var api = WithDefaultLimits();
        using var client = api.CreateClient();

        foreach (var email in emails)
        {
            (await SignInStatusAsync(client, email, password)).ShouldBe(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task The_eleventh_attempt_on_one_email_within_a_minute_is_refused_with_429()
    {
        await using var api = WithDefaultLimits();
        using var client = api.CreateClient();
        for (var attempt = 0; attempt < 10; attempt++)
        {
            (await SignInStatusAsync(client, AdminEmail, AdminPassword)).ShouldBe(HttpStatusCode.OK);
        }

        (await SignInStatusAsync(client, AdminEmail, AdminPassword)).ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData("ADMIN@FieldTrack.test")]
    [InlineData("  admin@fieldtrack.test\t")]
    public async Task Email_case_and_surrounding_spaces_do_not_open_a_fresh_allowance(string variant)
    {
        await using var api = WithLimits(perEmail: 1, perAddress: 100);
        using var client = api.CreateClient();

        (await SignInStatusAsync(client, AdminEmail, AdminPassword)).ShouldBe(HttpStatusCode.OK);

        (await SignInStatusAsync(client, variant, AdminPassword)).ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Trying_many_emails_from_one_address_is_refused_at_the_ceiling()
    {
        await using var api = WithLimits(perEmail: 10, perAddress: 3);
        using var client = api.CreateClient();
        for (var account = 1; account <= 3; account++)
        {
            (await SignInStatusAsync(client, $"nobody{account}@fieldtrack.test", AdminPassword)).ShouldBe(HttpStatusCode.Unauthorized);
        }

        (await SignInStatusAsync(client, AdminEmail, AdminPassword)).ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Attempts_refused_for_their_email_still_count_towards_the_ceiling()
    {
        await using var api = WithLimits(perEmail: 1, perAddress: 3);
        using var client = api.CreateClient();
        (await SignInStatusAsync(client, AdminEmail, AdminPassword)).ShouldBe(HttpStatusCode.OK);
        (await SignInStatusAsync(client, AdminEmail, AdminPassword)).ShouldBe(HttpStatusCode.TooManyRequests);
        (await SignInStatusAsync(client, AdminEmail, AdminPassword)).ShouldBe(HttpStatusCode.TooManyRequests);

        (await SignInStatusAsync(client, "nobody@fieldtrack.test", AdminPassword)).ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData("""{"password":"Wrong-pass-1"}""")]
    [InlineData("""{"email":null,"password":"Wrong-pass-1"}""")]
    [InlineData("""{"email":"   ","password":"Wrong-pass-1"}""")]
    [InlineData("""{"email":42,"password":"Wrong-pass-1"}""")]
    [InlineData("""{"email":"admin@""")]
    [InlineData("")]
    public async Task Requests_with_no_readable_email_use_up_the_ceiling(string body)
    {
        await using var api = WithLimits(perEmail: 10, perAddress: 2);
        await ShouldReachTheCeilingAfterAsync(api, requests: 2, body);
    }

    [Fact]
    public async Task An_email_longer_than_any_account_can_have_is_a_bad_request_that_counts_towards_the_ceiling()
    {
        await using var api = WithLimits(perEmail: 10, perAddress: 2);
        using var client = api.CreateClient();
        var longest = "nobody@fieldtrack.test".PadLeft(256, 'a');

        (await SignInStatusAsync(client, longest, "Wrong-pass-1")).ShouldBe(HttpStatusCode.Unauthorized);
        (await SignInStatusAsync(client, "a" + longest, "Wrong-pass-1")).ShouldBe(HttpStatusCode.BadRequest);

        (await SignInStatusAsync(client, AdminEmail, AdminPassword)).ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task The_ceiling_is_30_requests_a_minute_by_default()
    {
        await using var api = WithDefaultLimits();
        await ShouldReachTheCeilingAfterAsync(api, requests: 30, body: "");
    }

    [Fact]
    public async Task A_known_and_an_unknown_email_are_refused_alike_and_without_a_password_hash()
    {
        var hasher = new CountingPasswordHasher();
        await using var limited = WithLimits(perEmail: 1, perAddress: 100);
        await using var api = limited.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IPasswordHasher<FieldTrackUser>>(hasher)));
        using var client = api.CreateClient();
        using var firstKnown = await AuthClient.PostSignInAsync(client, AdminEmail, "Wrong-pass-1");
        using var firstUnknown = await AuthClient.PostSignInAsync(client, "nobody@fieldtrack.test", "Wrong-pass-1");
        var beforeRefusals = hasher.Verifications;

        using var known = await AuthClient.PostSignInAsync(client, AdminEmail, "Wrong-pass-1");
        using var unknown = await AuthClient.PostSignInAsync(client, "nobody@fieldtrack.test", "Wrong-pass-1");

        known.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        unknown.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        unknown.Headers.Select(header => header.Key).ShouldBe(known.Headers.Select(header => header.Key));
        hasher.Verifications.ShouldBe(beforeRefusals);
    }

    [Fact]
    public async Task Password_changes_stay_limited_per_address_whatever_the_email()
    {
        await using var api = WithLimits(perEmail: 2, perAddress: 100);
        using var client = api.CreateClient();

        using var first = await AuthClient.PostChangePasswordAsync(client, "nobody1@fieldtrack.test", "Wrong-pass-1", "New-pass-1");
        using var second = await AuthClient.PostChangePasswordAsync(client, "nobody2@fieldtrack.test", "Wrong-pass-1", "New-pass-1");
        using var third = await AuthClient.PostChangePasswordAsync(client, "nobody3@fieldtrack.test", "Wrong-pass-1", "New-pass-1");

        second.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        third.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Changing_the_password_offers_no_extra_guesses_on_an_email_whose_sign_ins_are_used_up()
    {
        await using var api = WithLimits(perEmail: 1, perAddress: 100);
        using var client = api.CreateClient();
        (await SignInStatusAsync(client, AdminEmail, AdminPassword)).ShouldBe(HttpStatusCode.OK);

        using var change = await AuthClient.PostChangePasswordAsync(client, AdminEmail, AdminPassword, "New-pass-1");

        change.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    // The limits a deployment gets when it configures none.
    private WebApplicationFactory<Program> WithDefaultLimits()
    {
        var defaults = new AuthOptions();
        return WithLimits(defaults.SignInPermitsPerMinute, defaults.SignInPermitsPerMinutePerAddress);
    }

    private WebApplicationFactory<Program> WithLimits(int perEmail, int perAddress) =>
        Fixture.Api.WithWebHostBuilder(builder => UseLimits(builder, perEmail, perAddress));

    private static IWebHostBuilder UseLimits(IWebHostBuilder builder, int perEmail, int perAddress) => builder
        .UseSetting($"{AuthOptions.SectionName}:{nameof(AuthOptions.SignInPermitsPerMinute)}", perEmail.ToString(CultureInfo.InvariantCulture))
        .UseSetting($"{AuthOptions.SectionName}:{nameof(AuthOptions.SignInPermitsPerMinutePerAddress)}", perAddress.ToString(CultureInfo.InvariantCulture));

    private static async Task ShouldReachTheCeilingAfterAsync(WebApplicationFactory<Program> api, int requests, string body)
    {
        using var client = api.CreateClient();
        for (var request = 0; request < requests; request++)
        {
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(new Uri("/auth/sign-in", UriKind.Relative), content, TestContext.Current.CancellationToken);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        (await SignInStatusAsync(client, AdminEmail, AdminPassword)).ShouldBe(HttpStatusCode.TooManyRequests);
    }

    private static async Task<HttpStatusCode> SignInStatusAsync(HttpClient client, string email, string password)
    {
        using var response = await AuthClient.PostSignInAsync(client, email, password);
        return response.StatusCode;
    }

    [Theory]
    // The limit per address and email, which the endpoint asks for.
    [InlineData(2, 100)]
    // The ceiling, which the rate limiter middleware applies: it must run after the forwarded headers.
    [InlineData(100, 2)]
    public async Task Behind_the_dashboard_proxy_each_client_address_gets_its_own_sign_in_rate_limit(int perEmail, int perAddress)
    {
        await using var api = BehindProxy(perEmail, perAddress);
        // nginx sends the client's address; the API's own ingress appends nginx's (10.0.0.7) and connects from 10.0.0.5.
        using var client = ClientFrom(api, peer: "10.0.0.5", forwardedFor: "203.0.113.1, 10.0.0.7");
        using var otherClient = ClientFrom(api, peer: "10.0.0.5", forwardedFor: "203.0.113.2, 10.0.0.7");

        using var first = await AuthClient.PostSignInAsync(client, AdminEmail, AdminPassword);
        using var second = await AuthClient.PostSignInAsync(client, AdminEmail, AdminPassword);
        using var other = await AuthClient.PostSignInAsync(otherClient, AdminEmail, AdminPassword);
        using var third = await AuthClient.PostSignInAsync(client, AdminEmail, AdminPassword);

        other.StatusCode.ShouldBe(HttpStatusCode.OK);
        third.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    // A peer outside the trusted networks: someone reaching the API directly.
    [InlineData("198.51.100.9", "{0}")]
    // A trusted peer, but the varying address sits beyond the two proxy hops: a client's own claim.
    [InlineData("10.0.0.5", "{0}, 203.0.113.50, 10.0.0.7")]
    // Every hop is trusted, so only ForwardLimit = 2 stops the walk at 10.0.0.8; without it the varying address is believed.
    [InlineData("10.0.0.5", "{0}, 10.0.0.8, 10.0.0.7")]
    public async Task X_Forwarded_For_that_no_trusted_proxy_vouches_for_does_not_escape_the_sign_in_rate_limit(string peer, string chain)
    {
        await using var api = BehindProxy(perEmail: 2, perAddress: 100);
        using var first = ClientFrom(api, peer, string.Format(CultureInfo.InvariantCulture, chain, "192.0.2.1"));
        using var second = ClientFrom(api, peer, string.Format(CultureInfo.InvariantCulture, chain, "192.0.2.2"));
        using var third = ClientFrom(api, peer, string.Format(CultureInfo.InvariantCulture, chain, "192.0.2.3"));

        using var one = await AuthClient.PostSignInAsync(first, AdminEmail, AdminPassword);
        using var two = await AuthClient.PostSignInAsync(second, AdminEmail, AdminPassword);
        using var three = await AuthClient.PostSignInAsync(third, AdminEmail, AdminPassword);

        two.StatusCode.ShouldBe(HttpStatusCode.OK);
        three.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData("192.0.2.1", "192.0.2.2", false)]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:3::1", false)]
    // One IPv6 host usually holds a whole /64, so the /64 is one address.
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2:abcd::9", true)]
    [InlineData("::ffff:192.0.2.1", "192.0.2.1", true)]
    public async Task Every_password_attempt_limit_counts_an_IPv6_64_or_an_IPv4_mapped_address_as_one_address(string address, string otherAddress, bool shared)
    {
        await using var api = BehindProxy(perEmail: 1, perAddress: 2);
        using var client = ClientFrom(api, peer: "10.0.0.5", forwardedFor: address);
        using var otherClient = ClientFrom(api, peer: "10.0.0.5", forwardedFor: otherAddress);
        (await SignInStatusAsync(client, AdminEmail, AdminPassword)).ShouldBe(HttpStatusCode.OK);
        using var firstChange = await AuthClient.PostChangePasswordAsync(client, "nobody1@fieldtrack.test", "Wrong-pass-1", "New-pass-1");
        firstChange.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var sameEmail = await SignInStatusAsync(otherClient, AdminEmail, AdminPassword);
        // The third sign-in from both addresses together, but only the second from this one.
        var otherEmail = await SignInStatusAsync(otherClient, "nobody2@fieldtrack.test", "Wrong-pass-1");
        using var otherChange = await AuthClient.PostChangePasswordAsync(otherClient, "nobody3@fieldtrack.test", "Wrong-pass-1", "New-pass-1");

        sameEmail.ShouldBe(shared ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK);
        otherEmail.ShouldBe(shared ? HttpStatusCode.TooManyRequests : HttpStatusCode.Unauthorized);
        otherChange.StatusCode.ShouldBe(shared ? HttpStatusCode.TooManyRequests : HttpStatusCode.Unauthorized);
    }

    // Behind proxies in 10.0.0.0/8, the way the Azure demo configures its private ranges.
    private WebApplicationFactory<Program> BehindProxy(int perEmail, int perAddress) =>
        Fixture.Api.WithWebHostBuilder(builder => UseLimits(builder, perEmail, perAddress)
            .UseSetting($"{Program.TrustedProxyNetworksKey}:0", "10.0.0.0/8")
            .ConfigureTestServices(services => services.AddSingleton<IStartupFilter, PeerFromHeader>()));

    private static HttpClient ClientFrom(WebApplicationFactory<Program> api, string peer, string forwardedFor)
    {
        var client = api.CreateClient();
        client.DefaultRequestHeaders.Add(PeerFromHeader.Header, peer);
        client.DefaultRequestHeaders.Add("X-Forwarded-For", forwardedFor);
        return client;
    }

    [Fact]
    public async Task Unknown_email_is_refused_like_a_wrong_password()
    {
        using var client = Fixture.Api.CreateClient();

        using var response = await AuthClient.PostSignInAsync(client, "nobody@fieldtrack.test", AdminPassword);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Unknown_email_and_locked_out_account_cost_a_password_hash_like_a_wrong_password()
    {
        var hasher = new CountingPasswordHasher();
        await using var api = Fixture.Api.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IPasswordHasher<FieldTrackUser>>(hasher)));
        using var client = api.CreateClient();

        using var unknown = await AuthClient.PostSignInAsync(client, "nobody@fieldtrack.test", AdminPassword);
        var afterUnknown = hasher.Verifications;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            using var failed = await AuthClient.PostSignInAsync(client, AdminEmail, "Wrong-pass-1");
        }

        var afterLockout = hasher.Verifications;
        using var lockedOut = await AuthClient.PostSignInAsync(client, AdminEmail, AdminPassword);

        afterUnknown.ShouldBe(1);
        lockedOut.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (hasher.Verifications - afterLockout).ShouldBe(1);
    }

    /// <summary>Identity's hasher, counting how often a password is checked.</summary>
    private sealed class CountingPasswordHasher : IPasswordHasher<FieldTrackUser>
    {
        private readonly PasswordHasher<FieldTrackUser> _hasher = new();
        private int _verifications;

        public int Verifications => _verifications;

        public string HashPassword(FieldTrackUser user, string password) => _hasher.HashPassword(user, password);

        public PasswordVerificationResult VerifyHashedPassword(FieldTrackUser user, string hashedPassword, string providedPassword)
        {
            Interlocked.Increment(ref _verifications);
            return _hasher.VerifyHashedPassword(user, hashedPassword, providedPassword);
        }
    }
}
