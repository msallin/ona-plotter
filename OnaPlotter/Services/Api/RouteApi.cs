using System.Text.Json;
using System.Text.Json.Nodes;
using OnaPlotter.Models;
using OnaPlotter.Services.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Api;

/// <summary>HTTP client for SignalK v2 route resources
/// (<c>/signalk/v2/api/resources/routes</c>). CRUD + list / fetch
/// for the route catalogue the helm sees on the Resources page and
/// the Layers panel. Creates and edits are a PUT at
/// <c>/routes/{id}</c>. The read of the list
/// throws <see cref="HttpRequestException"/> when it fails; the reads
/// of one route return the failure as an <see cref="ApiResult{T}"/>.</summary>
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

    public Task<ResourceList<SignalkRoute>> GetAllAsync(CancellationToken ct = default) =>
        ResourceHttp.GetResourcesAsync<SignalkRoute>(
            _http, _baseUrl.Combine(SignalKUrls.RoutesPath), _logger, ResourceNormalizer.ReadRoute, ResourceNormalizer.Route, ct);

    public Task<ApiResult<SignalkRoute>> GetAsync(string id, CancellationToken ct = default) =>
        ResourceHttp.GetResourceAsync(_http, _baseUrl.Combine(SignalKUrls.Route(id)), _logger, json => Read(id, json), ct);

    private static SignalkRoute? Read(string id, JsonElement value) =>
        ResourceNormalizer.ReadRoute(value) is { } route ? ResourceNormalizer.Route(id, route) : null;

    public async Task<ApiResult<RouteGeometry>> GetGeometryAsync(string href, CancellationToken ct = default)
    {
        var routeId = SignalKUrls.ExtractRouteId(href);
        var url = _baseUrl.Combine(SignalKUrls.Route(routeId));
        var result = await ResourceHttp.GetJsonAsync(
            _http, url, _logger, SignalkWebJsonContext.Default.SignalkRoute, ct);
        return result.Success
            ? RouteGeometry.Of(result.Value)
            : ApiResult<RouteGeometry>.Fail(result.Error, result.StatusCode);
    }

    public Task<ResourceWriteResult<SignalkRoute>> CreateAsync(string id, string name, double[][] coordsLatLon,
        IReadOnlyList<RoutePointMeta?>? pointMeta = null, string? description = null, SignalkRoute? copyOf = null,
        CancellationToken ct = default)
    {
        if (FlawOf(coordsLatLon) is { } flaw) return Refused(flaw);
        return PutAsync(id, copyOf is null
            ? GeoJsonBuilder.RouteFeatureBody(name, GeoJsonBuilder.LineString(coordsLatLon), coordsLatLon.Length,
                Distance(coordsLatLon), description, pointMeta)
            : CopyBody(copyOf, name, coordsLatLon, pointMeta), ct);
    }

    public Task<ResourceWriteResult<SignalkRoute>> CreateAsync(string id, JsonObject body, CancellationToken ct = default) =>
        PutAsync(id, body, ct);

    public Task<ResourceWriteResult<SignalkRoute>> UpdateAsync(
        SignalkRoute stored, RouteChanges changes, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(stored.Id)) return Refused("route id required");
        if (changes.IsEmpty) return Task.FromResult(ResourceWriteResult<SignalkRoute>.Stored(stored));
        if (changes.Coords is { } coords)
        {
            if (FlawOf(coords) is { } flaw) return Refused(flaw);
            var storedPoints = (stored.Feature?.Geometry?.Coordinates ?? default).ToLineString();
            if (!StoredPoints.Same(storedPoints, coords)
                && !changes.KnownCoords.Any(known => StoredPoints.Same(storedPoints, known)))
                return Changed("another client changed its waypoints");
        }
        if (changes.KnownNames is { } names && stored.Name != changes.Name && !names.Contains(stored.Name ?? ""))
            return Changed("another client renamed it");
        return PutAsync(stored.Id, EditedBody(stored, changes.Name, changes.Coords, changes.PointMeta), ct);
    }

    private Task<ResourceWriteResult<SignalkRoute>> PutAsync(string id, JsonObject body, CancellationToken ct) =>
        ResourceHttp.PutResourceAsync(_http, _baseUrl.Combine(SignalKUrls.Route(id)), body, json => Read(id, json), ct);

    private static Task<ResourceWriteResult<SignalkRoute>> Refused(string error) =>
        Task.FromResult(ResourceWriteResult<SignalkRoute>.Refused(error));

    private static Task<ResourceWriteResult<SignalkRoute>> Changed(string error) =>
        Task.FromResult(ResourceWriteResult<SignalkRoute>.Changed(error));

    /// <summary>Why these points ([lat, lon] pairs) cannot be a route, for the
    /// helm; null when they can.</summary>
    private static string? FlawOf(double[][] coords)
    {
        if (coords.Length < 2) return "a route needs at least 2 waypoints";
        return coords.All(c => c.Length >= 2 && ChartPosition.IsValid(c[0], c[1])) ? null : "a waypoint of it is not on the chart";
    }

    // What says which route it is, and since when, is not the copy's.
    private static JsonObject CopyBody(SignalkRoute original, string name, double[][] coords,
        IReadOnlyList<RoutePointMeta?>? pointMeta)
    {
        var body = EditedBody(original, name, coords, pointMeta);
        body.Remove("id");
        body.Remove("createdAt");
        (body["feature"] as JsonObject)?.Remove("id");
        return body;
    }

    /// <summary>The stored route with the given values in place of its own;
    /// null leaves its own.</summary>
    private static JsonObject EditedBody(SignalkRoute stored, string? name, double[][]? coords,
        IReadOnlyList<RoutePointMeta?>? pointMeta)
    {
        JsonObject? geometry = null;
        JsonArray? entries = null;
        bool startMoved = false, endMoved = false;
        if (coords is not null)
        {
            // Points and point entries of the same stored version the edit
            // goes over, so the envelope and the points never disagree.
            var storedCoords = stored.Feature?.Geometry?.Coordinates ?? default;
            var storedPoints = storedCoords.ToLineString();
            // The stored points are the readable ones of the coordinates.
            var readable = storedCoords.ReadableLineStringIndices();
            var storedAt = StoredIndices(readable, storedPoints, coords);
            startMoved = readable is not [0, ..] || !SamePoint(storedPoints[0], coords[0]);
            endMoved = readable.Length == 0 || readable[^1] != storedCoords.GetArrayLength() - 1
                || !SamePoint(storedPoints[^1], coords[^1]);
            geometry = GeoJsonBuilder.LineString(coords, StoredPoints.At(storedCoords, storedAt));
            entries = GeoJsonBuilder.RoutePointEntries(coords.Length,
                PointMeta(stored.Feature?.Properties?.PointMeta, storedAt, pointMeta),
                StoredPoints.At(stored.Feature?.Properties?.CoordinatesMeta, storedAt));
        }
        var body = ResourceBodyMerge.Merge(stored, GeoJsonBuilder.RouteEditBody(
            name, geometry, coords is null ? null : Distance(coords), entries), SignalkJsonContext.Default.SignalkRoute);
        // start / end name the waypoints the route runs between (spec hrefs);
        // once an end point moved, or was left out as unreadable, they name
        // the wrong place.
        if (startMoved) body.Remove("start");
        if (endMoved) body.Remove("end");
        // What the helm has worked on, or copied, is an ordinary route.
        TemporaryRoute.Remove(body);
        return body;
    }

    /// <summary>The meta of each edited point: that of the stored point it is
    /// at (<paramref name="storedAt"/>), which another client may have changed
    /// meanwhile and the chart's editor does not offer to change, else its
    /// <paramref name="edited"/> one.</summary>
    private static RoutePointMeta?[] PointMeta(
        RoutePointMeta?[]? stored, int[] storedAt, IReadOnlyList<RoutePointMeta?>? edited)
    {
        var meta = new RoutePointMeta?[storedAt.Length];
        for (int i = 0; i < meta.Length; i++)
        {
            int at = storedAt[i];
            meta[i] = at >= 0
                ? at < (stored?.Length ?? 0) ? stored![at] : null
                : i < (edited?.Count ?? 0) ? edited![i] : null;
        }
        return meta;
    }

    /// <summary>For each edited point, the index in the stored coordinates of
    /// the point at the same position, -1 without one: a point still there
    /// keeps its coordinate (its altitude) and coordinatesMeta entry (its
    /// href, other clients' keys); a moved or added point has none, since a
    /// waypoint reference for the old spot would now be wrong.
    /// <code>
    /// stored [A(8,47), B(9,48)], edited [(8,47), (8.5,47.5), (9,48)] -> [0, -1, 1]
    /// </code></summary>
    /// <param name="readable">The index of each stored point in the stored
    /// coordinates.</param>
    private static int[] StoredIndices(int[] readable, double[][] storedPoints, double[][] edited) =>
        Array.ConvertAll(StoredPoints.Match(storedPoints, edited), i => i < 0 ? -1 : readable[i]);

    // [lat, lon] pairs; exact, since an unmoved point comes back
    // from the editor as the same doubles it was loaded with.
    private static bool SamePoint(double[] a, double[] b) =>
        a.Length >= 2 && b.Length >= 2 && a[0] == b[0] && a[1] == b[1];

    public Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default) =>
        ResourceHttp.DeleteAsync(_http, _baseUrl.Combine(SignalKUrls.Route(id)), ct);

    // Metres along the route, for the lists of this app and of other clients.
    private static double? Distance(double[][] coordsLatLon) =>
        coordsLatLon.Length >= 2 ? RouteProgress.TotalDistanceMeters(coordsLatLon) : null;
}
