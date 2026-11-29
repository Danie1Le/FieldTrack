using Microsoft.Extensions.Options;

namespace FieldTrack.Mcp;

/// <summary>
/// Lets only GET requests leave the MCP server, plus the sign-in and refresh that keep it signed in, so no tool can
/// write even if one is added by mistake (spec #182, read-only by construction). The Demo Operator's role limits it too.
/// </summary>
internal sealed class ReadOnlyHandler(IOptions<FieldTrackApiOptions> options) : DelegatingHandler
{
    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Check(request);
        return base.SendAsync(request, cancellationToken);
    }

    /// <inheritdoc />
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Check(request);
        return base.Send(request, cancellationToken);
    }

    private void Check(HttpRequestMessage request)
    {
        if (request.Method == HttpMethod.Get || (request.Method == HttpMethod.Post && IsSignInOrRefresh(request.RequestUri)))
        {
            return;
        }

        throw new InvalidOperationException($"The FieldTrack MCP server only reads: {request.Method} {request.RequestUri?.AbsolutePath} refused.");
    }

    private bool IsSignInOrRefresh(Uri? uri) =>
        uri == new Uri(options.Value.BaseAddress!, FieldTrackApi.SignInPath) || uri == new Uri(options.Value.BaseAddress!, FieldTrackApi.RefreshPath);
}
