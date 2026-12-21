using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Api;

/// <summary>
/// SignalK regions client. Regions use a GeoJSON Feature wrapper with
/// Polygon or MultiPolygon geometry, same family as routes/waypoints.
/// Circles are emitted as 32-vertex polygon approximations to stay
/// wire-compatible with peer SignalK clients and any future consumer
/// that only understands GeoJSON Polygons.
/// </summary>
public sealed class RegionApi : IRegionApi
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly TimeProvider _time;
    private readonly ILogger<RegionApi> _logger;

    public RegionApi(HttpClient http, ISignalKBaseUrl baseUrl, TimeProvider time, ILogger<RegionApi> logger)
    {
        _http = http;
        _baseUrl = baseUrl;
        _time = time;
        _logger = logger;
    }

    // A region with a bad vertex is dropped whole (InvalidDataException
    // from the normaliser), never drawn distorted; the rest still load.
    public Task<List<SignalkRegion>> GetAllAsync(CancellationToken ct = default) =>
        ResourceHttp.GetResourcesAsync<SignalkRegion>(
            _http, _baseUrl.Combine(SignalKUrls.RegionsPath), _logger, ResourceNormalizer.Region, ct);

    public Task<ApiResult<string>> CreateCircleAsync(string name, string description,
        double lat, double lon, double radiusMeters,
        bool isHazard = false, CancellationToken ct = default)
    {
        var ring = CircleGeometry.BuildRing(lat, lon, radiusMeters, CircleGeometry.DefaultVertexCount);
        // Stamp createdAt + circle metadata so the popup can render
        // "Created" and "centre + radius" instead of a 32-vertex
        // polygon dump. The resources-fs provider round-trips
        // unknown top-level fields, so this is enough to preserve
        // the hint across re-fetches.
        var body = GeoJsonBuilder.RegionFeatureBody(
            name, GeoJsonBuilder.Polygon(ring), description, isHazard,
            createdAt: _time.GetUtcNow().UtcDateTime,
            centerLat: lat, centerLon: lon, radiusMeters: radiusMeters);
        return ResourceHttp.PostCreateAsync(
            _http, _baseUrl.Combine(SignalKUrls.RegionsPath), body, ct);
    }

    public Task<ApiResult<string>> CreatePolygonAsync(string name, string description,
        double[][] vertices,
        bool isHazard = false, CancellationToken ct = default)
    {
        // Freeform polygon: map the [lat, lon] Leaflet vertices back to
        // GeoJSON [lon, lat] order and close the ring by repeating the
        // first vertex at the end. Minimum 3 vertices - the toast on
        // fewer is more useful than a null return that looked identical
        // to a server-side rejection.
        var ring = BuildClosedRingFromLeaflet(vertices, out var err);
        if (ring is null) return Task.FromResult(ApiResult<string>.Fail(err!));
        var body = GeoJsonBuilder.RegionFeatureBody(
            name, GeoJsonBuilder.Polygon(ring), description, isHazard,
            createdAt: _time.GetUtcNow().UtcDateTime);
        return ResourceHttp.PostCreateAsync(
            _http, _baseUrl.Combine(SignalKUrls.RegionsPath), body, ct);
    }

    /// <summary>In-place update for polygon regions. PUT /resources/regions/{id}
    /// with a freshly-built polygon feature. Mirrors RouteApi.UpdateAsync -
    /// used when the user opens an existing region via the Layers-panel
    /// Edit button so tweaks replace the original instead of spawning
    /// a second region on save.
    /// <para>The resources-fs provider does FULL replacement on PUT, so the
    /// edit goes over the stored <paramref name="region"/>: its createdAt,
    /// circle metadata (until the vertices move) and every field the edit
    /// does not write survive the round-trip. A region without them (legacy / imported) gets
    /// none; the UI falls back to a dash and the polygon-centroid coords
    /// accordingly.</para></summary>
    public Task<ApiResult> UpdatePolygonAsync(SignalkRegion region, string name, string description,
        double[][] vertices,
        bool isHazard = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(region.Id))
            return Task.FromResult(ApiResult.Fail("region id required"));
        var ring = BuildClosedRingFromLeaflet(vertices, out var err);
        if (ring is null) return Task.FromResult(ApiResult.Fail(err!));
        // createdAt and the circle metadata are left to the stored region.
        var edit = GeoJsonBuilder.RegionFeatureBody(name, GeoJsonBuilder.Polygon(ring), description, isHazard);
        var body = ResourceBodyMerge.Merge(region, edit);
        // A circle whose vertices were moved is a freeform polygon now:
        // its centre / radius would describe a shape that is gone.
        if (!SameOuterRing(region, vertices))
        {
            body.Remove("centerLat");
            body.Remove("centerLon");
            body.Remove("radiusMeters");
        }
        var url = _baseUrl.Combine(SignalKUrls.Region(region.Id));
        return ResourceHttp.PutAsync(_http, url, body, ct);
    }

    /// <summary>True when <paramref name="vertices"/> (Leaflet order, open
    /// ring, as the editor returns them) are the region's first outer ring
    /// unchanged. Exact compare: an untouched vertex comes back as the
    /// same doubles it was loaded with.
    /// <c>stored [[a],[b],[c],[a]] vs [[a],[b],[c]] -> true</c></summary>
    internal static bool SameOuterRing(SignalkRegion region, double[][] vertices)
    {
        if (region.OuterRings.Count == 0) return false;
        var ring = region.OuterRings[0];
        int n = ring.Length;
        if (n > 1 && ring[0].AsSpan().SequenceEqual(ring[^1])) n--;
        if (n != vertices.Length) return false;
        for (int i = 0; i < n; i++)
        {
            if (!ring[i].AsSpan().SequenceEqual(vertices[i])) return false;
        }
        return true;
    }

    /// <summary>Validates a Leaflet-order vertex array and returns a
    /// closed GeoJSON-order ring (last vertex == first), or null + an
    /// error message via <paramref name="err"/>. Factored out so
    /// CreatePolygonAsync and UpdatePolygonAsync share the validation
    /// + flip + close logic instead of duplicating the same eight
    /// lines twice.</summary>
    internal static double[][]? BuildClosedRingFromLeaflet(double[][]? vertices, out string? err)
    {
        if (vertices is null || vertices.Length < 3)
        {
            err = "polygon needs at least 3 vertices";
            return null;
        }
        var ring = new double[vertices.Length + 1][];
        for (int i = 0; i < vertices.Length; i++)
        {
            if (vertices[i] is null || vertices[i].Length < 2)
            {
                err = "polygon vertex missing lat / lon";
                return null;
            }
            ring[i] = [vertices[i][1], vertices[i][0]];
        }
        ring[vertices.Length] = ring[0];
        err = null;
        return ring;
    }

    public Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default) =>
        ResourceHttp.DeleteAsync(_http, _baseUrl.Combine(SignalKUrls.Region(id)), ct);

    /// <summary>
    /// Extracts every outer ring from a GeoJSON Polygon or MultiPolygon
    /// <c>coordinates</c> element. Output rings are in Leaflet-native
    /// <c>[lat, lon]</c> order and do NOT include holes. Returns an
    /// empty list for geometry types we don't understand.
    /// Throws <see cref="InvalidDataException"/> when any ring holds a
    /// coordinate that isn't a <c>[lon, lat]</c> number pair: dropping
    /// the vertex would distort the polygon (a hazard region would lose
    /// a corner), so the whole region is rejected instead.
    /// </summary>
    internal static List<double[][]> ExtractOuterRings(JsonElement coords, string? geometryType)
    {
        var result = new List<double[][]>();
        if (coords.ValueKind != JsonValueKind.Array) return result;

        switch (geometryType)
        {
            case "Polygon":
                if (coords.GetArrayLength() > 0)
                    result.Add(ParseRing(coords[0]));
                break;
            case "MultiPolygon":
                foreach (var polygon in coords.EnumerateArray())
                {
                    if (polygon.ValueKind == JsonValueKind.Array && polygon.GetArrayLength() > 0)
                        result.Add(ParseRing(polygon[0]));
                }
                break;
        }
        // Drop empty rings from the result so callers don't see
        // degenerate single-vertex "polygons".
        result.RemoveAll(r => r.Length < 3);
        return result;
    }

    private static double[][] ParseRing(JsonElement ring)
    {
        if (ring.ValueKind != JsonValueKind.Array) return [];
        var list = new List<double[]>(ring.GetArrayLength());
        foreach (var coord in ring.EnumerateArray())
        {
            if (coord.ToLatLonPoint() is not { } p)
                throw new InvalidDataException("region ring has a coordinate that is not a [lon, lat] number pair");
            list.Add([p.Latitude, p.Longitude]); // swap to Leaflet order
        }
        return [.. list];
    }
}
