using System.Net;
using System.Net.Http.Headers;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Json;

namespace OnaPlotter.Services.Auth;

/// <summary>
/// HTTP message handler that attaches <c>Authorization: Bearer &lt;jwt&gt;</c>
/// to requests to the SignalK server when <see cref="ITokenStore"/> has a
/// valid token. Inserted between the OnaPlotter HttpClient and the
/// platform handler so all *Api clients (RouteApi, NotificationsApi,
/// ChartApi, ...) inherit the auth attachment for free.
///
/// <para>Skips attachment in five cases:</para>
/// <list type="bullet">
///   <item>The request goes to another origin than
///   <see cref="ISignalKBaseUrl.BaseUrl"/> (place search, marine services):
///   the token is a login to the boat and nobody else's business.</item>
///   <item>No token (same-origin install relies on the browser
///   session cookie that signalk-server sets at login).</item>
///   <item>Token expired (the cached value would just 401; let the
///   request go anonymous so the helm sees the right "not signed in"
///   response).</item>
///   <item>The login request: its body carries the credentials, and its
///   answer says nothing about the login held.</item>
///   <item>Caller already attached an Authorization header.</item>
/// </list>
///
/// <para>signalk-server answers 401 for a token it refuses and for a user
/// who lacks the right, so a 401 alone ends no login: the handler asks the
/// server whether it still knows the token, and clears it only when not. It
/// never signs in again itself: replaying the refused request could write
/// twice, so the caller gets the 401.</para>
/// </summary>
public sealed class AuthHandler : DelegatingHandler
{
    private readonly ITokenStore _tokens;
    private readonly ISignalKBaseUrl _baseUrl;

    public AuthHandler(ITokenStore tokens, ISignalKBaseUrl baseUrl)
    {
        _tokens = tokens;
        _baseUrl = baseUrl;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!IsToServer(request.RequestUri) || request.RequestUri!.AbsolutePath == SignalKUrls.LoginPath)
            return await base.SendAsync(request, cancellationToken);

        if (request.Headers.Authorization is null && _tokens.IsValid)
        {
            // _tokens.Token is non-null when IsValid is true (see
            // TokenStore.IsValid implementation), so the bang here is
            // safe; null-forgiving keeps the analyzer quiet.
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer", _tokens.Token!);
        }

        var response = await base.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized && _tokens.Token is { } held
            && await IsRefusedAsync(held, request, response, cancellationToken)
            // A login that landed while the server was asked stays.
            && _tokens.Token == held)
        {
            // ClearAsync's persistence wipe is best-effort; even if it
            // fails the in-memory copy is gone, so the next request
            // goes anonymous and the not-signed-in chip flips. The
            // OnTokenChanged event fans out to the WS reconnect loop
            // so the stream URL drops the stale ?token=...
            await _tokens.ClearAsync(cancellationToken);
        }

        return response;
    }

    /// <summary>Whether <paramref name="held"/> is of no more use after the 401
    /// to <paramref name="request"/>.</summary>
    private async Task<bool> IsRefusedAsync(string held, HttpRequestMessage request, HttpResponseMessage response,
        CancellationToken ct)
    {
        // Sent without it: it had expired, or came only after the request left.
        if (request.Headers.Authorization?.Parameter != held) return !_tokens.IsValid;

        try
        {
            // Read first, so that the caller gets it even when its time runs
            // out over the question.
            await response.Content.LoadIntoBufferAsync(ct);
            using var question = AuthApi.LoginStatusRequest(new Uri(request.RequestUri!, SignalKUrls.LoginStatusPath));
            question.Headers.Authorization = request.Headers.Authorization;
            using var answer = await base.SendAsync(question, ct);
            // A server without the question: the 401 is all there is.
            if (answer.StatusCode == HttpStatusCode.NotFound) return true;
            if (!answer.IsSuccessStatusCode) return false;
            var status = await answer.Content.ReadFromJsonAsync(OnaJsonContext.Default.LoginStatus, ct);
            return string.Equals(status?.Status, "notLoggedIn", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            // No answer, or none that can be read: the login stays, and the
            // caller gets the 401 whatever went wrong here.
            return false;
        }
    }

    // Same scheme, host and port. Asked per request: the server can change in
    // Settings.
    private bool IsToServer(Uri? target) =>
        target is { IsAbsoluteUri: true }
        && Uri.TryCreate(_baseUrl.BaseUrl, UriKind.Absolute, out var server)
        && Uri.Compare(target, server, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
}
