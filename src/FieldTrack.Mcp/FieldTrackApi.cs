using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;

namespace FieldTrack.Mcp;

/// <summary>
/// The REST API, read as the Demo Operator: signs in on first use and refreshes the access token before it expires.
/// The MCP server's only way to FieldTrack data; it holds no database connection (spec #182).
/// </summary>
internal sealed class FieldTrackApi(IHttpClientFactory clients, IOptions<FieldTrackApiOptions> options, TimeProvider time) : IDisposable
{
    /// <summary>The named HTTP client, which carries the <see cref="ReadOnlyHandler"/>.</summary>
    public const string HttpClientName = "FieldTrackApi";

    /// <summary>The sign-in endpoint, relative to the API's address.</summary>
    public const string SignInPath = "auth/sign-in";

    /// <summary>The refresh endpoint, relative to the API's address.</summary>
    public const string RefreshPath = "auth/refresh";

    // Same margin as the dashboard: refresh a minute before the access token expires.
    private static readonly TimeSpan _refreshBefore = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _tokensLock = new(1, 1);
    private Tokens? _tokens;

    /// <summary>GETs <paramref name="path"/> (relative to the API's address) as JSON; null when the API answers 404.</summary>
    public async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken)
        where T : class =>
        (await GetWithHeadersAsync<T>(path, cancellationToken)).Body;

    /// <summary>As <see cref="GetAsync{T}"/>, with the response's headers, for an endpoint that says something about its list there.</summary>
    public async Task<(T? Body, HttpResponseHeaders Headers)> GetWithHeadersAsync<T>(string path, CancellationToken cancellationToken)
        where T : class
    {
        using var http = clients.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        var used = await AccessTokenAsync(http, cancellationToken);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", used.AccessToken);
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return (null, response.Headers);
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            // The API refused a token it issued (a new signing key, a reset Demo Operator): sign in afresh on the next call,
            // unless a concurrent call has already replaced the tokens this request used.
            Interlocked.CompareExchange(ref _tokens, null, used);
        }

        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>(cancellationToken), response.Headers);
    }

    /// <inheritdoc />
    public void Dispose() => _tokensLock.Dispose();

    private async Task<Tokens> AccessTokenAsync(HttpClient http, CancellationToken cancellationToken)
    {
        // One sign-in or refresh at a time: a refresh token is single-use (ADR 0002).
        await _tokensLock.WaitAsync(cancellationToken);
        try
        {
            var tokens = Volatile.Read(ref _tokens);
            if (tokens is null)
            {
                tokens = await SignInAsync(http, cancellationToken);
            }
            else if (tokens.AccessTokenExpiresAt - _refreshBefore <= time.GetUtcNow())
            {
                tokens = await RefreshAsync(http, tokens.RefreshToken, cancellationToken) ?? await SignInAsync(http, cancellationToken);
            }

            Volatile.Write(ref _tokens, tokens);
            return tokens;
        }
        finally
        {
            _tokensLock.Release();
        }
    }

    private async Task<Tokens> SignInAsync(HttpClient http, CancellationToken cancellationToken)
    {
        var demoOperator = options.Value;
        using var response = await http.PostAsJsonAsync(SignInPath, new { demoOperator.Email, demoOperator.Password }, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"The FieldTrack API refused the Demo Operator's sign-in ({(int)response.StatusCode}).");
        }

        return (await response.Content.ReadFromJsonAsync<Tokens>(cancellationToken))!;
    }

    private static async Task<Tokens?> RefreshAsync(HttpClient http, string refreshToken, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsJsonAsync(RefreshPath, new { refreshToken }, cancellationToken);
        // A refused refresh token (expired, or revoked when the API reset the Demo Operator) means signing in again.
        return response.StatusCode == HttpStatusCode.Unauthorized
            ? null
            : await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<Tokens>(cancellationToken);
    }

    /// <summary>The API's token pair; ToString leaves the tokens out so they never reach a log.</summary>
    private sealed record Tokens(string AccessToken, DateTimeOffset AccessTokenExpiresAt, string RefreshToken)
    {
        public override string ToString() => $"{nameof(Tokens)} {{ {nameof(AccessTokenExpiresAt)} = {AccessTokenExpiresAt:O} }}";
    }
}
