using System.Text.Json.Nodes;
using OnaPlotter.Models;
using OnaPlotter.Services.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Api;

/// <summary>HTTP client for SignalK v2 waypoint resources
/// (<c>/signalk/v2/api/resources/waypoints</c>). CRUD + list / fetch
/// for waypoints the helm sees on the Resources page. Creates are a PUT at
/// an id of the client's, so that a retry leaves one waypoint also when an
/// earlier attempt got through.</summary>
public sealed class WaypointApi : IWaypointApi
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly TimeProvider _time;
    private readonly ILogger<WaypointApi> _logger;

    public WaypointApi(HttpClient http, ISignalKBaseUrl baseUrl, TimeProvider time, ILogger<WaypointApi> logger)
    {
        _http = http;
        _baseUrl = baseUrl;
        _time = time;
        _logger = logger;
    }

    public Task<ResourceList<SignalkWaypoint>> GetAllAsync(CancellationToken ct = default) =>
        ResourceHttp.GetResourcesAsync<SignalkWaypoint>(
            _http, _baseUrl.Combine(SignalKUrls.WaypointsPath), _logger, ResourceNormalizer.ReadWaypoint, ResourceNormalizer.Waypoint, ct);

    public Task<ApiResult<SignalkWaypoint>> GetAsync(string id, CancellationToken ct = default) =>
        string.IsNullOrEmpty(id)
            ? Task.FromResult(ApiResult<SignalkWaypoint>.Fail("waypoint id required"))
            : ResourceHttp.GetResourceAsync(_http, _baseUrl.Combine(SignalKUrls.Waypoint(id)), _logger, json => Read(id, json), ct);

    private const string NotOnTheChart = "its position is not on the chart";

    private static SignalkWaypoint? Read(string id, System.Text.Json.JsonElement value) =>
        ResourceNormalizer.ReadWaypoint(value) is { } wp ? ResourceNormalizer.Waypoint(id, wp) : null;

    public Task<ResourceWriteResult<SignalkWaypoint>> CreateAsync(NewWaypoint waypoint, CancellationToken ct = default) =>
        ChartPosition.IsValid(waypoint.Latitude, waypoint.Longitude)
            // createdAt, for the popup's "when was this pinned", is not of the
            // schema; the server keeps fields it does not know.
            ? PutAsync(waypoint.Id, GeoJsonBuilder.FeatureBody(
                waypoint.Name, GeoJsonBuilder.Point(waypoint.Latitude, waypoint.Longitude), waypoint.Description,
                createdAt: _time.GetUtcNow().UtcDateTime), ct)
            : Refused(NotOnTheChart);

    public Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default) =>
        ResourceHttp.DeleteAsync(_http, _baseUrl.Combine(SignalKUrls.Waypoint(id)), ct);

    public Task<ResourceWriteResult<SignalkWaypoint>> UpdateAsync(SignalkWaypoint wp, string? name, string? description,
        WaypointMove? move = null, CancellationToken ct = default)
    {
        if (FlawOf(wp, move) is { } flaw) return Refused(flaw);
        if (move is not null)
        {
            (double, double)? now = wp.Latitude is { } lat && wp.Longitude is { } lon ? (lat, lon) : null;
            bool isThere = now is { } at && at == (move.Latitude, move.Longitude);
            if (!isThere && !move.From.Contains(now))
                return Task.FromResult(ResourceWriteResult<SignalkWaypoint>.Changed("another plotter moved it", wp));
        }
        return PutAsync(wp.Id, EditedBody(wp, name, description, move), ct);
    }

    public Task<ApiResult> UpdateMobAsync(SignalkWaypoint wp, string name, string? description,
        bool isActive, string? mobAlarmId, CancellationToken ct = default) =>
        FlawOf(wp, null) is { } flaw
            ? Task.FromResult(ApiResult.Fail(flaw))
            : ResourceHttp.PutAsync(_http, _baseUrl.Combine(SignalKUrls.Waypoint(wp.Id)),
                EditedBody(wp, name, description, null, isMob: true, isActive, mobAlarmId), ct);

    private static string? FlawOf(SignalkWaypoint wp, WaypointMove? move) =>
        string.IsNullOrEmpty(wp.Id) ? "waypoint id required"
        : move is not null ? ChartPosition.IsValid(move.Latitude, move.Longitude) ? null : NotOnTheChart
        : wp.Latitude is null || wp.Longitude is null ? "waypoint position required"
        : null;

    // Over the stored waypoint, so the PUT keeps every field it does not write:
    // createdAt (an edit doesn't reset "first pinned"), a null MOB flag's stored
    // value, and unless the edit moves the pin the geometry as stored (an
    // elevation, a bbox): those belong to the place it was at. A waypoint
    // without a geometry gets the point too.
    private static JsonObject EditedBody(SignalkWaypoint wp, string? name, string? description,
        WaypointMove? move, bool? isMob = null, bool? isActive = null, string? mobAlarmId = null) =>
        ResourceBodyMerge.Merge(wp, GeoJsonBuilder.WaypointEditBody(
            name,
            move is not null ? GeoJsonBuilder.Point(move.Latitude, move.Longitude)
                : wp.Feature?.Geometry is null ? GeoJsonBuilder.Point(wp.Latitude!.Value, wp.Longitude!.Value)
                : null,
            description, isMob, isActive, mobAlarmId), SignalkJsonContext.Default.SignalkWaypoint);

    private Task<ResourceWriteResult<SignalkWaypoint>> PutAsync(string id, JsonObject body, CancellationToken ct) =>
        ResourceHttp.PutResourceAsync(_http, _baseUrl.Combine(SignalKUrls.Waypoint(id)), body,
            json => Read(id, json), ct);

    private static Task<ResourceWriteResult<SignalkWaypoint>> Refused(string error) =>
        Task.FromResult(ResourceWriteResult<SignalkWaypoint>.Refused(error));

    public Task<ApiResult> PutWithIdAsync(string id, string name, double lat, double lon,
        string? description, bool? isMob, bool? isActive, string? mobAlarmId,
        DateTime? createdAt, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(id)) return Task.FromResult(ApiResult.Fail("waypoint id required"));
        // The caller owns createdAt (the MOB raise time, carried through
        // every retry and the deactivate), so no clock is read here.
        var body = GeoJsonBuilder.FeatureBody(
            name, GeoJsonBuilder.Point(lat, lon), description,
            createdAt: createdAt,
            isMob: isMob, isActive: isActive, mobAlarmId: mobAlarmId);
        var url = _baseUrl.Combine(SignalKUrls.Waypoint(id));
        return ResourceHttp.PutAsync(_http, url, body, ct);
    }
}
