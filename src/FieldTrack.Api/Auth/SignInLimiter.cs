using System.Net;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace FieldTrack.Api.Auth;

/// <summary>
/// The limit on password attempts per client address and email (ADR 0002). The rate limiter middleware runs too early to
/// read the email from the body, so the endpoints ask here. Its limits per address cap how many emails are kept here.
/// </summary>
public sealed class SignInLimiter(IOptions<AuthOptions> options) : IDisposable
{
    private readonly PartitionedRateLimiter<(string, string)> _attempts =
        PartitionedRateLimiter.Create<(string, string), (string, string)>(attempt => RateLimitPartition.GetFixedWindowLimiter(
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
        using var lease = _attempts.AttemptAcquire((ClientAddress.Of(address), normalizedEmail));
        return lease.IsAcquired;
    }

    /// <inheritdoc />
    public void Dispose() => _attempts.Dispose();
}
