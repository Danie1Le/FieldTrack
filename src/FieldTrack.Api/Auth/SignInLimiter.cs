using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace FieldTrack.Api.Auth;

/// <summary>
/// The limit on password attempts per client address and email (ADR 0002). The rate limiter middleware runs too early to
/// read the email from the body, so the endpoints ask here. Its limits per address cap how many emails are kept here.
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
