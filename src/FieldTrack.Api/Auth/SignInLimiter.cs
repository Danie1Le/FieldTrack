using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace FieldTrack.Api.Auth;

/// <summary>
/// The limit on password attempts per client address and email, so people behind one address do not spend each other's
/// allowance (ADR 0002). The email is in the body, which the rate limiter middleware runs too early to read, so the
/// endpoints ask here before they check a password. The middleware's limit per address caps how many emails one address
/// can add here, and an allowance is dropped soon after its minute ends.
/// </summary>
public sealed class SignInLimiter(IOptions<AuthOptions> options) : IDisposable
{
    private readonly PartitionedRateLimiter<(IPAddress?, string)> _attempts =
        PartitionedRateLimiter.Create<(IPAddress?, string), (IPAddress?, string)>(attempt => RateLimitPartition.GetFixedWindowLimiter(
            attempt,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = options.Value.SignInPermitsPerMinute,
                Window = TimeSpan.FromMinutes(1),
            }));

    /// <summary>Counts an attempt; false when this address has none left for this email.</summary>
    /// <param name="address">The client's address.</param>
    /// <param name="normalizedEmail">The email as Identity looks it up, without surrounding spaces.</param>
    public bool TryAcquire(IPAddress? address, string normalizedEmail)
    {
        // Hashed because the email is whatever the client sent: a huge one must not stay in memory for a minute.
        var email = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedEmail)));
        using var lease = _attempts.AttemptAcquire((address, email));
        return lease.IsAcquired;
    }

    /// <inheritdoc />
    public void Dispose() => _attempts.Dispose();
}
