using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Components.WebAssembly.Http;
using OnaPlotter.Models;
using OnaPlotter.Services.Json;

namespace OnaPlotter.Services.Api;

/// <summary>signalk-server's <c>/skServer/loginStatus</c> probe.
/// The path is server-implementation-specific (not in the SK spec)
/// but every signalk-server build ships it; third-party servers may
/// 404 and we degrade gracefully to "unknown" (null).
///
/// <para>Logging note: every failure path here is fully recoverable
/// (the chip retries on the next poll) so logs go through ILogger
/// at Warning / Information level rather than <c>Console.Error</c>.
/// The <c>errorRelayBoot.js</c> wrapper hooks <c>console.error</c>
/// only - routing handled-and-recoverable lines through ILogger
/// keeps them out of the SK server's relayed-unhandled-error stream
/// while still surfacing them in the helm's devtools console.</para></summary>
public sealed class AuthApi : IAuthApi
{
    /// <summary>Per-probe timeout. Short (admin endpoint should
    /// answer in &lt; 100 ms locally; even on a sat link 8 s is
    /// generous). Without this, the default HttpClient timeout is
    /// 100 s - the 5-min poll fires again at 300 s and pending
    /// probes stack until the helm's connection pool is full of
    /// auth requests competing with the SignalK websocket.</summary>
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(8);

    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly ILogger<AuthApi> _logger;

    public AuthApi(HttpClient http, ISignalKBaseUrl baseUrl, ILogger<AuthApi> logger)
    {
        _http = http;
        _baseUrl = baseUrl;
        _logger = logger;
    }

    public async Task<LoginStatus?> GetLoginStatusAsync(CancellationToken ct = default)
    {
        using var request = LoginStatusRequest(new Uri(_baseUrl.Combine(SignalKUrls.LoginStatusPath)));
        return await SendAsync("probe", token => _http.SendAsync(request, token), OnaJsonContext.Default.LoginStatus, ct);
    }

    /// <summary>Asks for the live state: never answered from the browser's HTTP
    /// cache (the service worker passes /skServer/ through as well), so an
    /// offline probe fails and yields "unknown" instead of the last login the
    /// browser saw.</summary>
    internal static HttpRequestMessage LoginStatusRequest(Uri url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.SetBrowserRequestCache(BrowserRequestCache.NoStore);
        return request;
    }

    public async Task<LoginResult?> LoginAsync(string server, string username, string password,
        CancellationToken ct = default)
    {
        var url = server + SignalKUrls.LoginPath;
        var bodyJson = new JsonObject { ["username"] = username, ["password"] = password }.ToJsonString();
        // Content-Type MUST be exactly "application/json" - no charset.
        // signalk-server's /signalk/v1/auth/login does a strict equality
        // check on the Content-Type header (tokensecurity.ts:674): the
        // JSON branch returns 200 + { token, timeToLive }; anything else
        // (including "application/json; charset=utf-8" which is what
        // StringContent's 3-arg ctor produces) falls into the browser-
        // form branch - 302 + HttpOnly JAUTHENTICATION cookie + redirect
        // to /. The HttpClient auto-follows the 302, the JSON parser
        // chokes on the home page HTML, and the helm sees a silent
        // "login failed" toast even though the cookie was actually set.
        using var content = new StringContent(bodyJson);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        return await SendAsync("login", token => _http.PostAsync(url, content, token), OnaJsonContext.Default.LoginResult, ct);
    }

    // PUT: the server knows no POST here. It takes back the session cookie; the
    // token itself lives on until it expires, wherever a copy is.
    public Task LogoutAsync(CancellationToken ct = default) =>
        SendAsync("logout", token => _http.PutAsync(_baseUrl.Combine(SignalKUrls.LogoutPath), content: null, token), ct);

    /// <summary><see cref="SendAsync(string, Func{CancellationToken, Task{HttpResponseMessage}}, CancellationToken)"/>
    /// for an answer in JSON. Null also when it cannot be read.</summary>
    private async Task<T?> SendAsync<T>(string what, Func<CancellationToken, Task<HttpResponseMessage>> send,
        JsonTypeInfo<T> type, CancellationToken ct) where T : class
    {
        var json = await SendAsync(what, send, ct);
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize(json, type);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning("[auth] {What} parse failed: {Message}", what, ex.Message);
            return null;
        }
    }

    /// <summary>Sends one request, which gets <see cref="ProbeTimeout"/>, and
    /// returns the body of the answer. Null when there is none to be had, a
    /// cancel by the caller included: the reason goes to the log, not above
    /// Warning, as the helm or the next poll tries again.</summary>
    private async Task<string?> SendAsync(string what, Func<CancellationToken, Task<HttpResponseMessage>> send,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ProbeTimeout);
        try
        {
            using var response = await send(cts.Token);
            if (response.IsSuccessStatusCode) return await response.Content.ReadAsStringAsync(cts.Token);
            _logger.LogWarning("[auth] {What} HTTP {StatusCode}", what, (int)response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            // No network, or in the standalone mode a CORS block: the helm
            // has not added this origin to security.allowedCorsOrigins yet.
            _logger.LogWarning("[auth] {What} failed: {Message}", what, ex.Message);
        }
        catch (OperationCanceledException)
        {
            // Routine on flaky LTE.
            _logger.LogInformation("[auth] {What} timed out", what);
        }
        return null;
    }
}
