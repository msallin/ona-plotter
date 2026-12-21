using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Api;

/// <summary>HTTP client for SignalK v2 route resources
/// (<c>/signalk/v2/api/resources/routes</c>). CRUD + list / fetch
/// for the route catalogue the helm sees on the Resources page and
/// the Layers panel. Create is a POST that returns the server-minted
/// id; edits PUT in place at <c>/routes/{id}</c>. Reads go through
/// <see cref="ResourceHttp"/>'s shared failure policy and return
/// empty / null on any failure.</summary>
public sealed class RouteApi : IRouteApi
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly ILogger<RouteApi> _logger;

    public RouteApi(HttpClient http, ISignalKBaseUrl baseUrl, ILogger<RouteApi> logger)
    {
        _http = http;
        _baseUrl = baseUrl;
        _logger = logger;
    }

    public Task<List<SignalkRoute>> GetAllAsync(CancellationToken ct = default) =>
        ResourceHttp.GetResourcesAsync<SignalkRoute>(
            _http, _baseUrl.Combine(SignalKUrls.RoutesPath), _logger, ResourceNormalizer.Route, ct);

    public async Task<double[][]?> GetCoordinatesAsync(string href, CancellationToken ct = default)
        => (await GetGeometryAsync(href, ct))?.Coords;

    public async Task<RouteGeometry?> GetGeometryAsync(string href, CancellationToken ct = default)
    {
        var routeId = SignalKUrls.ExtractRouteId(href);
        var url = _baseUrl.Combine(SignalKUrls.Route(routeId));
        var result = await ResourceHttp.GetJsonAsync<SignalkRoute>(
            _http, url, _logger, ct, JsonSerializerOptions.Web);
        if (!result.Success || result.Value is not { } route) return null;

        var coords = route.Feature?.Geometry?.Coordinates;
        if (coords is null || coords.Value.ValueKind != JsonValueKind.Array) return null;

        return new RouteGeometry(coords.Value.ToLeafletLineString(), RoutePointMetaMerge.ForParsedRoute(route));
    }

    public Task<ApiResult<string>> SaveAsync(string name, double[][] coordsLatLon,
        IReadOnlyList<RoutePointMeta?>? pointMeta = null, string? description = null, CancellationToken ct = default)
    {
        // POST /resources/routes -> new id. Returns the server-
        // generated uuid in Value so the caller can activate /
        // render the route without reloading the full list. Before
        // this was switched to PostCreateAsync the caller had to
        // refetch /resources/routes and DIFF against the prior id
        // set to find the fresh route, which was (a) racy against
        // the same server's next broadcast and (b) quietly wrong in
        // multi-plotter setups where another client might have
        // added its own route in the same interval.
        var body = BuildRouteBody(name, coordsLatLon, pointMeta, description);
        var url = _baseUrl.Combine(SignalKUrls.RoutesPath);
        return ResourceHttp.PostCreateAsync(_http, url, body, ct);
    }

    public Task<ApiResult> UpdateAsync(SignalkRoute route, string name, double[][] coordsLatLon,
        IReadOnlyList<RoutePointMeta?>? pointMeta = null, string? description = null, CancellationToken ct = default)
    {
        // PUT /resources/routes/{id} -> rewrite in place. Used when
        // the edit session was started from an existing route so the
        // helm's tweaks replace the original rather than spawning a
        // second copy on every save. The edit goes over the stored
        // route so the PUT keeps the fields it does not write.
        if (string.IsNullOrEmpty(route.Id)) return Task.FromResult(ApiResult.Fail("route id required"));
        // Points and point entries of the same stored version the edit
        // goes over, so the envelope and the points never disagree.
        var storedCoords = route.Feature?.Geometry?.Coordinates ?? default;
        var storedPoints = storedCoords.ToLeafletLineString();
        var body = ResourceBodyMerge.Merge(route, BuildRouteBody(name, coordsLatLon, pointMeta, description,
            StoredPointEntries(storedCoords, storedPoints, route.Feature?.Properties?.CoordinatesMeta, coordsLatLon)));
        // The body leaves the top-level copy out when there is no
        // description; over a stored one that would keep the old text.
        if (string.IsNullOrWhiteSpace(description)) body.Remove("description");
        if (coordsLatLon.Length < 2) body.Remove("distance");
        // start / end name the waypoints the route runs between (spec
        // hrefs); once an end point moved they name the wrong place.
        if (coordsLatLon.Length == 0 || storedPoints.Length == 0 || !SamePoint(storedPoints[0], coordsLatLon[0]))
            body.Remove("start");
        if (coordsLatLon.Length == 0 || storedPoints.Length == 0 || !SamePoint(storedPoints[^1], coordsLatLon[^1]))
            body.Remove("end");
        var url = _baseUrl.Combine(SignalKUrls.Route(route.Id));
        return ResourceHttp.PutAsync(_http, url, body, ct);
    }

    /// <summary>Each edited point's coordinatesMeta entry as the stored
    /// route holds it, found by position: a point still where a stored
    /// point is keeps that point's entry (its href, other clients' keys);
    /// a moved or added point has none, since a waypoint reference for the
    /// old spot would now be wrong. By position rather than by the
    /// editor's point mapping, so a restored draft and a route another
    /// client changed meanwhile both line up with the stored version.
    /// A route that passes one spot twice gives both visits the first
    /// visit's entry (the same spot, so the same waypoint).
    /// <code>
    /// stored [A(8,47), B(9,48)], edited [(8,47), (8.5,47.5), (9,48)] -> [A, null, B]
    /// </code></summary>
    private static JsonElement?[]? StoredPointEntries(JsonElement storedCoords, double[][] storedPoints,
        JsonElement? storedMeta, double[][] edited)
    {
        if (storedMeta is not { ValueKind: JsonValueKind.Array } meta || storedPoints.Length == 0) return null;
        var kept = storedCoords.ReadableLineStringIndices();
        var byPosition = new Dictionary<(double, double), JsonElement>(storedPoints.Length);
        int metaLength = meta.GetArrayLength();
        for (int i = 0; i < storedPoints.Length && i < kept.Length; i++)
        {
            if (kept[i] < metaLength)
                byPosition.TryAdd((storedPoints[i][0], storedPoints[i][1]), meta[kept[i]]);
        }
        var entries = new JsonElement?[edited.Length];
        for (int i = 0; i < edited.Length; i++)
        {
            if (edited[i].Length >= 2 && byPosition.TryGetValue((edited[i][0], edited[i][1]), out var entry))
                entries[i] = entry;
        }
        return entries;
    }

    // Leaflet [lat, lon] pairs; exact, since an unmoved point comes back
    // from the editor as the same doubles it was loaded with.
    private static bool SamePoint(double[] a, double[] b) =>
        a.Length >= 2 && b.Length >= 2 && a[0] == b[0] && a[1] == b[1];

    public Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default) =>
        ResourceHttp.DeleteAsync(_http, _baseUrl.Combine(SignalKUrls.Route(id)), ct);

    // --- shared body shape + transport helpers ----------------------

    private static object BuildRouteBody(string name, double[][] coordsLatLon,
        IReadOnlyList<RoutePointMeta?>? pointMeta, string? description,
        IReadOnlyList<JsonElement?>? storedEntries = null) =>
        GeoJsonBuilder.RouteFeatureBody(
            name,
            GeoJsonBuilder.LineString(coordsLatLon),
            waypointCount: coordsLatLon.Length,
            // Total leg-by-leg distance in metres along the route's
            // LineString. Without this field SignalkRoute.Distance
            // round-trips as null and the Layers panel + Resources
            // page show "-" for OnaPlotter-created routes (a route
            // created by another SignalK client on the same server
            // shows the value because peer clients always emit this
            // property).
            distanceMeters: coordsLatLon.Length >= 2
                ? OnaPlotter.Utilities.RouteProgress.TotalDistanceMeters(coordsLatLon)
                : (double?)null,
            description: description,
            pointMeta: pointMeta,
            storedEntries: storedEntries);
}
