using System.Globalization;
using OnaPlotter.Services.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Places;

/// <summary>
/// Nominatim (OpenStreetMap) geocoder client. Used as the
/// <see cref="FallbackPlaceSearchService"/> backup behind Photon: if
/// Photon is rate-limited, down, or returns nothing for a query
/// Nominatim might still answer.
///
/// <para>Nominatim usage policy
/// (<c>https://operations.osmfoundation.org/policies/nominatim/</c>)
/// mandates two things this client honours:</para>
/// <list type="number">
///   <item><description>An identifying <b>User-Agent</b> header. We
///     send <c>OnaPlotter/1.0 (+https://github.com/msallin/ona-plotter)</c>
///     so the OSMF can reach the project if there's an issue.</description></item>
///   <item><description>Max <b>1 request per second</b>. The fallback
///     decorator only calls us when Photon misses and the merging
///     layer caches non-empty results, so steady-state load on a
///     single helm is far below 1 rps; the rate limiter in this
///     class is belt-and-braces in case a debounce flutter or a
///     burst of misses bunches up several calls in the same
///     second.</description></item>
/// </list>
///
/// <para>All transient failure paths (timeout, network, non-2xx,
/// malformed JSON) return an empty list to honour the
/// <see cref="IPlaceSearchService"/> contract; the cache decorator
/// won't poison its store with an empty hit, so the next call after
/// connectivity returns will re-fetch.</para>
/// </summary>
public sealed class NominatimPlaceSearchService : IPlaceSearchService
{
    /// <summary>OSMF policy is &lt;= 1 rps. We enforce a 1.1 s
    /// minimum interval between two outbound requests to leave a
    /// little headroom against clock drift.</summary>
    public static readonly TimeSpan MinRequestInterval = TimeSpan.FromMilliseconds(1100);

    /// <summary>User-Agent string Nominatim requires. Includes the
    /// project name + a contactable URL; updating the version is a
    /// no-op for the API but useful for OSMF traffic-shaping
    /// telemetry.</summary>
    internal const string UserAgent = "OnaPlotter/1.0 (+https://github.com/msallin/ona-plotter)";

    private const string EndpointBase = "https://nominatim.openstreetmap.org/search";

    private readonly HttpClient _http;
    private readonly ILogger<NominatimPlaceSearchService> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _rateGate = new(1, 1);
    // A timestamp, not the wall clock: a clock set back would hold every
    // request until it had caught up. Null before the first one.
    private long? _lastRequest;

    public NominatimPlaceSearchService(
        HttpClient http,
        ILogger<NominatimPlaceSearchService> logger,
        TimeProvider time)
    {
        _http = http;
        _logger = logger;
        _time = time;
    }

    public async Task<IReadOnlyList<PlaceResult>> SearchAsync(string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];

        // One request at a time, MinRequestInterval apart. A caller that gives
        // up leaves the queue, and costs no request.
        await _rateGate.WaitAsync(ct);
        try
        {
            // On the injected clock, so that a test can drive the wait.
            if (_lastRequest is { } last
                && MinRequestInterval - _time.GetElapsedTime(last) is var wait && wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, _time, ct);
            }
            _lastRequest = _time.GetTimestamp();

            var url = EndpointBase
                + "?q=" + Uri.EscapeDataString(query)
                + "&format=jsonv2"
                + "&limit=" + Geocoder.ResultLimit;

            // Per OSMF policy: identify the client. A browser may drop or
            // override the header, and then sends its own with a Referer; a
            // refusal finds nothing.
            return await Geocoder.SearchAsync(
                _http, url, _logger, OnaJsonContext.Default.NominatimResultArray,
                static rows => rows, TryMapResult, ct, _time,
                static request => request.Headers.UserAgent.ParseAdd(UserAgent));
        }
        finally
        {
            _rateGate.Release();
        }
    }

    /// <summary>
    /// Convert one Nominatim row to a dropdown <see cref="PlaceResult"/>.
    /// Returns null when the row lacks parseable coords / a name we
    /// can render. Nominatim emits lat/lon as strings, so we parse with
    /// <see cref="CultureInfo.InvariantCulture"/> regardless of the
    /// ambient locale.
    /// </summary>
    internal static PlaceResult? TryMapResult(NominatimResult? row)
    {
        if (row is null) return null;

        if (!double.TryParse(row.Lat, NumberStyles.Float, CultureInfo.InvariantCulture, out var lat))
            return null;
        if (!double.TryParse(row.Lon, NumberStyles.Float, CultureInfo.InvariantCulture, out var lon))
            return null;
        if (!ChartPosition.IsOnGlobe(lat, lon)) return null;

        // Nominatim's `name` is sometimes empty even for a real place
        // (e.g. small admin boundaries) - fall back to the head of
        // display_name so the row still has a label.
        string? name = !string.IsNullOrWhiteSpace(row.Name) ? row.Name : null;
        if (name is null && !string.IsNullOrWhiteSpace(row.DisplayName))
        {
            var head = row.DisplayName.Split(',', 2)[0].Trim();
            if (!string.IsNullOrEmpty(head)) name = head;
        }
        if (string.IsNullOrWhiteSpace(name)) return null;

        var label = !string.IsNullOrWhiteSpace(row.DisplayName) ? row.DisplayName : name;

        return new PlaceResult(
            Name: name,
            DisplayLabel: label,
            Lat: lat,
            Lon: lon,
            Source: PlaceSource.Nominatim);
    }
}
