using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// Resolves the self-vessel URN by hitting <c>/signalk/v1/api/self</c>.
/// The endpoint returns a single JSON string (the URN), which lets us
/// tag own-boat even when the websocket hello envelope never arrives
/// or the server only emits the prefixed-URN form on the delta stream.
///
/// <para>The resolved URN goes to the <c>setSelfContext</c> callback,
/// <see cref="SignalkDeltaDispatcher.SetSelfContext"/>, which normalises it
/// (prefix <c>vessels.</c> when missing) and evicts own boat from the AIS
/// store, as for the hello message.</para>
/// </summary>
public sealed class SignalkSelfContextSeeder
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly ILogger<SignalkSelfContextSeeder> _logger;
    private readonly Action<string?> _setSelfContext;

    public SignalkSelfContextSeeder(
        HttpClient http,
        ISignalKBaseUrl baseUrl,
        ILogger<SignalkSelfContextSeeder> logger,
        Action<string?> setSelfContext)
    {
        _http = http;
        _baseUrl = baseUrl;
        _logger = logger;
        _setSelfContext = setSelfContext;
    }

    /// <summary>
    /// Fetch <c>/signalk/v1/api/self</c> and forward the trimmed URN
    /// to the <c>setSelfContext</c> callback. Best-effort: a non-2xx
    /// response is silent at Debug level; transport failures and
    /// timeouts are logged at Warning by <see cref="ResourceHttp"/>
    /// since a missing self URN noticeably degrades AIS filtering.
    /// </summary>
    /// <remarks>
    /// Response shape: a bare JSON string, e.g.
    /// <code>"vessels.urn:mrn:imo:mmsi:261006533"</code>
    /// or just <code>"urn:mrn:imo:mmsi:261006533"</code> - the
    /// surrounding quotes are part of the JSON encoding and get
    /// stripped before the callback runs.
    /// </remarks>
    public async Task SeedAsync(CancellationToken ct)
    {
        try
        {
            var url = _baseUrl.Combine("/signalk/v1/api/self");
            var result = await ResourceHttp.GetTextAsync(_http, url, _logger, ct);
            if (!result.Success)
            {
                _logger.LogDebug("self endpoint {Url} failed: {Status} {Error}", url, result.StatusCode, result.Error);
                return;
            }
            // Server returns the URN as a JSON-encoded string; strip the
            // surrounding quotes so callers see the raw URN.
            var raw = (result.Value ?? "").Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(raw)) _setSelfContext(raw);
        }
        catch (OperationCanceledException) { }
    }
}
