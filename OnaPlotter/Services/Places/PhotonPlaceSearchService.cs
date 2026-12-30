using OnaPlotter.Services.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Places;

/// <summary>
/// Photon (komoot) geocoder client. Free, no key, no User-Agent
/// requirement, fuzzy match across the global OSM corpus. Documented
/// at <c>https://photon.komoot.io/</c>; production endpoint
/// <c>https://photon.komoot.io/api/?q=...&amp;limit=N</c>.
///
/// <para>Provider behaviour relevant to this client:</para>
/// <list type="bullet">
///   <item><description>Fuzzy match - "fowl cay" returns the right
///     "Fowl Cay" without the helm having to spell it precisely.</description></item>
///   <item><description>Returns a GeoJSON FeatureCollection;
///     coordinates are <c>[lon, lat]</c> per RFC 7946.</description></item>
///   <item><description>No rate limit on the public service that's
///     practically a problem for a single-helm boat (their FAQ
///     warns against bulk pipelines, not interactive use).</description></item>
///   <item><description>HTTPS-only.</description></item>
/// </list>
///
/// <para>Failure handling matches the
/// <see cref="IPlaceSearchService"/> contract: every transient
/// error path returns an empty list. The cache decorator stores
/// hit-results only, so an offline-window of empty responses
/// doesn't poison the cache; the next online call refills.</para>
/// </summary>
public sealed class PhotonPlaceSearchService : IPlaceSearchService
{
    private const string EndpointBase = "https://photon.komoot.io/api/";

    private readonly HttpClient _http;
    private readonly ILogger<PhotonPlaceSearchService> _logger;
    /// <summary>Returns the helm's current position (or null if not
    /// yet known) so each Photon call can bias results by proximity
    /// via &amp;lat=...&amp;lon=... params. The helm searching "marina"
    /// from the Mediterranean wants Mediterranean marinas first, not
    /// the global ranking. DI threads this in from
    /// <c>SignalkClient.Data</c>; tests can pass null or a stub.</summary>
    private readonly Func<(double Lat, double Lon)?>? _selfPosition;

    public PhotonPlaceSearchService(
        HttpClient http,
        ILogger<PhotonPlaceSearchService> logger,
        Func<(double Lat, double Lon)?>? selfPosition = null)
    {
        _http = http;
        _logger = logger;
        _selfPosition = selfPosition;
    }

    public Task<IReadOnlyList<PlaceResult>> SearchAsync(string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return Task.FromResult<IReadOnlyList<PlaceResult>>([]);

        // Query parameters per photon.komoot.io:
        //   q=<text>          : the helm-typed search string
        //   limit=N           : cap on results
        //   dedupe            : Photon-side de-duplication so multiple OSM rows for
        //                       the same location collapse to one row (e.g. node +
        //                       way + relation for a city all reduce to one hit).
        //   osm_tag=...       : places (town, island, ...) and what a boat goes
        //                       to besides: marinas, bays, capes and harbour
        //                       areas. Several are combined with OR. Without the
        //                       filter roads and buildings are mixed in.
        //   lat,lon           : OPTIONAL bias by proximity to the helm's current
        //                       fix. Re-ranks results so a "marina" search from
        //                       the Mediterranean returns Mediterranean marinas
        //                       before global ones. Skipped before the first
        //                       SignalK position fix lands (selfPosition() is null).
        var url = EndpointBase
            + "?q=" + Uri.EscapeDataString(query)
            + "&limit=" + Geocoder.ResultLimit
            + "&dedupe"
            + "&osm_tag=place&osm_tag=leisure:marina&osm_tag=natural:bay"
            + "&osm_tag=natural:cape&osm_tag=landuse:harbour";

        if (_selfPosition?.Invoke() is (double lat, double lon)
            && double.IsFinite(lat) && double.IsFinite(lon))
        {
            url += "&lat=" + lat.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)
                +  "&lon=" + lon.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
        }

        return Geocoder.SearchAsync(
            _http, url, _logger, OnaJsonContext.Default.PhotonResponse,
            static response => response.Features, TryMapFeature, ct);
    }

    /// <summary>
    /// Convert one Photon feature to a dropdown row. Returns null
    /// when the feature lacks the minimum coords + name we need to
    /// render. Skipping a single bad row is preferable to dropping
    /// the whole result set on a malformed response.
    /// </summary>
    internal static PlaceResult? TryMapFeature(PhotonFeature? feature)
    {
        if (feature?.Geometry?.Coordinates is not { Length: >= 2 } coords) return null;
        var props = feature.Properties;
        var name = props?.Name;
        if (string.IsNullOrWhiteSpace(name)) return null;

        // GeoJSON convention: [lon, lat].
        double lon = coords[0];
        double lat = coords[1];
        if (!ChartPosition.IsOnGlobe(lat, lon)) return null;

        return new PlaceResult(
            Name: name,
            DisplayLabel: BuildDisplayLabel(name, props),
            Lat: lat,
            Lon: lon,
            Source: PlaceSource.Photon);
    }

    /// <summary>
    /// "Name - City, Country" with each piece optional. Photon
    /// fields are independently nullable, so a small rural place
    /// might have a name but no city; a country still anchors it.
    /// </summary>
    internal static string BuildDisplayLabel(string name, PhotonProperties? props)
    {
        var locality = props?.City ?? props?.State;
        var country = props?.Country;
        if (!string.IsNullOrWhiteSpace(locality) && !string.IsNullOrWhiteSpace(country))
            return $"{name} - {locality}, {country}";
        if (!string.IsNullOrWhiteSpace(locality))
            return $"{name} - {locality}";
        if (!string.IsNullOrWhiteSpace(country))
            return $"{name} - {country}";
        return name;
    }
}
