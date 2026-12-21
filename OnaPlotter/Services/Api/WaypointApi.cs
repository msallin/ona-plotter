using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Api;

/// <summary>HTTP client for SignalK v2 waypoint resources
/// (<c>/signalk/v2/api/resources/waypoints</c>). CRUD + list / fetch
/// for waypoints the helm sees on the Resources page; PUT-with-
/// client-id create so the offline-resilient MOB / route-edit flows
/// can retry without minting duplicates if the original POST
/// eventually lands too.</summary>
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

    public Task<List<SignalkWaypoint>> GetAllAsync(CancellationToken ct = default) =>
        ResourceHttp.GetResourcesAsync<SignalkWaypoint>(
            _http, _baseUrl.Combine(SignalKUrls.WaypointsPath), _logger, ResourceNormalizer.Waypoint, ct);

    public async Task<ApiResult<SignalkWaypoint>> GetAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(id)) return ApiResult<SignalkWaypoint>.Fail("waypoint id required");
        var result = await ResourceHttp.GetJsonAsync<System.Text.Json.JsonElement>(
            _http, _baseUrl.Combine(SignalKUrls.Waypoint(id)), _logger, ct);
        if (!result.Success) return ApiResult<SignalkWaypoint>.Fail(result.Error ?? "waypoint read failed", result.StatusCode);
        SignalkWaypoint? wp;
        try { wp = ResourceNormalizer.Read<SignalkWaypoint>(result.Value); }
        catch (System.Text.Json.JsonException ex)
        {
            _logger.LogWarning(ex, "[waypoints] malformed waypoint '{Id}'", id);
            return ApiResult<SignalkWaypoint>.Fail("malformed waypoint body");
        }
        if (wp is null) return ApiResult<SignalkWaypoint>.Fail("empty waypoint body");
        return ApiResult<SignalkWaypoint>.Ok(ResourceNormalizer.Waypoint(id, wp));
    }

    public Task<ApiResult<string>> CreateAsync(string name, double lat, double lon,
        string? description = null, CancellationToken ct = default)
        => CreateAsync(name, lat, lon, description, null, null, null, ct);

    /// <summary>Create overload that also stamps the MOB metadata
    /// fields (<c>isMob</c> / <c>isActive</c> / <c>mobAlarmId</c>)
    /// when present. Call from <c>MobService.RaiseAsync</c> so the
    /// resulting waypoint renders with the pulsing MOB icon and
    /// correlates with the SignalK notification id. Non-MOB
    /// callers use the simpler 4-arg overload above.</summary>
    public Task<ApiResult<string>> CreateAsync(string name, double lat, double lon,
        string? description, bool? isMob, bool? isActive, string? mobAlarmId,
        CancellationToken ct = default)
    {
        // Shared GeoJSON envelope builder: SignalK core + peer
        // clients refuse feature documents without a `properties`
        // block, so the helper always emits one (empty description
        // is the spec-friendly "no description" value, not a missing
        // key).
        // CreatedAt is stamped on first PUT so the popup can show
        // "when was this pinned" without a sidecar resource. Same
        // approach as SignalkNote - relies on resources-fs round-
        // tripping arbitrary top-level body fields.
        var body = GeoJsonBuilder.FeatureBody(
            name, GeoJsonBuilder.Point(lat, lon), description,
            createdAt: _time.GetUtcNow().UtcDateTime,
            isMob: isMob, isActive: isActive, mobAlarmId: mobAlarmId);
        var url = _baseUrl.Combine(SignalKUrls.WaypointsPath);
        return ResourceHttp.PostCreateAsync(_http, url, body, ct);
    }

    public Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default) =>
        ResourceHttp.DeleteAsync(_http, _baseUrl.Combine(SignalKUrls.Waypoint(id)), ct);

    public Task<ApiResult> UpdateAsync(SignalkWaypoint wp, string name, string? description, CancellationToken ct = default)
        => UpdateAsync(wp, name, description, null, null, null, ct);

    /// <summary>Update overload that also writes MOB metadata; a null
    /// flag keeps the stored one (the text-only overload above passes
    /// none). <c>MobService</c> passes <c>isActive: false</c> to
    /// deactivate without deleting.</summary>
    public Task<ApiResult> UpdateAsync(SignalkWaypoint wp, string name, string? description,
        bool? isMob, bool? isActive, string? mobAlarmId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(wp.Id)) return Task.FromResult(ApiResult.Fail("waypoint id required"));
        if (wp.Latitude is not double lat || wp.Longitude is not double lon)
            return Task.FromResult(ApiResult.Fail("waypoint position required"));
        // Same envelope as Create, over the stored waypoint, so the PUT
        // keeps every field it does not write: createdAt (an edit doesn't
        // reset "first pinned"), a null MOB flag's stored value, and the
        // geometry as stored (an elevation, a bbox), since an edit never
        // moves the pin. Only a waypoint without a geometry gets the point.
        var edit = GeoJsonBuilder.FeatureBody(
            name, wp.Feature?.Geometry is null ? GeoJsonBuilder.Point(lat, lon) : null, description,
            isMob: isMob, isActive: isActive, mobAlarmId: mobAlarmId);
        var body = ResourceBodyMerge.Merge(wp, edit);
        // The spec's top-level copy, which other clients read: kept in
        // step so the waypoint never shows two descriptions.
        body["description"] = description ?? "";
        var url = _baseUrl.Combine(SignalKUrls.Waypoint(wp.Id));
        return ResourceHttp.PutAsync(_http, url, body, ct);
    }

    public Task<ApiResult> PutWithIdAsync(string id, string name, double lat, double lon,
        string? description, bool? isMob, bool? isActive, string? mobAlarmId,
        DateTime? createdAt, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(id)) return Task.FromResult(ApiResult.Fail("waypoint id required"));
        // Same body builder as Create / Update; SK v2 resources-api
        // accepts PUT on a not-yet-existing id and creates the
        // resource at that id (idempotent: a retry just overwrites).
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
