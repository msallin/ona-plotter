using System.Net.Http.Headers;
using System.Text.Json;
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
        // Path is /skServer/loginStatus - NOT under /signalk/. The
        // SK spec doesn't define an auth-status surface; signalk-
        // server's internal admin endpoint is the de-facto source.
        // BaseUrl strips the plugin mount (origin only), so this
        // hits the SK server even when OnaPlotter runs under a
        // /signalk-onaplotter/ webapp mount.
        var url = _baseUrl.Combine("/skServer/loginStatus");

        // Live server state: never answered from the browser's HTTP cache
        // (the service worker passes /skServer/ through as well), so an
        // offline probe fails and yields "unknown" instead of the last
        // login the browser saw.
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.SetBrowserRequestCache(BrowserRequestCache.NoStore);

        return await SendAsync("probe", token => _http.SendAsync(request, token), OnaJsonContext.Default.LoginStatus, ct);
    }

    public async Task<LoginResult?> LoginAsync(string server, string username, string password,
        CancellationToken ct = default)
    {
        var url = server + "/signalk/v1/auth/login";
        // Hand-rolled JSON body so we don't have to add the request
        // shape to OnaJsonContext (it's only used here, and only with
        // two fields). System.Text.Json escapes the values for us.
        var bodyJson = JsonSerializer.Serialize(new[]
        {
            new KeyValuePair<string, string>("username", username),
            new KeyValuePair<string, string>("password", password),
        }.ToDictionary(kv => kv.Key, kv => kv.Value));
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

    /// <summary>Sends one request, which gets <see cref="ProbeTimeout"/>, and
    /// reads the answer. Null when there is none to be had, a cancel by the
    /// caller included: the reason goes to the log, not above Warning, as
    /// the helm or the next poll tries again.</summary>
    private async Task<T?> SendAsync<T>(string what, Func<CancellationToken, Task<HttpResponseMessage>> send,
        JsonTypeInfo<T> type, CancellationToken ct) where T : class
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ProbeTimeout);
        try
        {
            using var response = await send(cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("[auth] {What} HTTP {StatusCode}", what, (int)response.StatusCode);
                return null;
            }
            var json = await response.Content.ReadAsStringAsync(cts.Token);
            return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize(json, type);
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
        catch (JsonException ex)
        {
            _logger.LogWarning("[auth] {What} parse failed: {Message}", what, ex.Message);
        }
        return null;
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        var url = _baseUrl.Combine("/signalk/v1/auth/logout");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ProbeTimeout);
        try
        {
            using var response = await _http.PostAsync(url, content: null, cts.Token);
            // Don't surface non-success - the caller has already cleared
            // the local token; the server-side invalidation is best-
            // effort, the JWT will time out within timeToLive anyway.
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogInformation("[auth] logout HTTP {StatusCode}", (int)response.StatusCode);
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogInformation("[auth] logout transport failed: {Message}", ex.Message);
        }
        catch (TaskCanceledException)
        {
            _logger.LogInformation("[auth] logout timed out");
        }
    }
}
