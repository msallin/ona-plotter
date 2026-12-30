namespace OnaPlotter.Services.Api;

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using OnaPlotter.Models;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

/// <summary>HTTP client for the SignalK v2 Course API
/// (<c>/signalk/v2/api/vessels/self/navigation/course/...</c>). Owns the
/// active-route / destination / Navigate-Here verbs (Set Destination,
/// Set Active Route, Set Point Index, Cancel). The requests that set a
/// destination or an active route carry the helm-configured arrival circle
/// radius (<see cref="INavPreferences"/>), so that the server's arrival logic
/// matches the HUD ring. Replacing the active route, moving the leg, restart
/// and auto advance leave the server's circle as it is.</summary>
public sealed class CourseApi : ICourseApi
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly INavPreferences _navPrefs;
    private readonly ILogger<CourseApi> _logger;

    public CourseApi(HttpClient http, ISignalKBaseUrl baseUrl, INavPreferences navPrefs, ILogger<CourseApi> logger)
    {
        _http = http;
        _baseUrl = baseUrl;
        _navPrefs = navPrefs;
        _logger = logger;
    }

    public Task<ApiResult> SetDestinationAsync(string waypointId, CancellationToken ct = default)
    {
        // arrivalCircle is per the SK v2 Course API spec - the server
        // adopts our value as the effective navigation.course.arrivalCircle
        // so HUD ring + APPROACH alarm + auto-advance use it. Sourced
        // from helm settings (INavPreferences); the local read-side
        // (NavigationData.CourseArrivalCircleMeters) keeps mirroring
        // the SK delta so a peer plotter overwriting it still propagates.
        var body = new JsonObject
        {
            ["href"] = $"/resources/waypoints/{Uri.EscapeDataString(waypointId)}",
            ["arrivalCircle"] = _navPrefs.ArrivalCircleMeters,
        };
        return PutAsync(SignalKUrls.CourseDestinationPath, body, ct);
    }

    /// <summary>Sets a direct lat/lon destination - used for the Stop
    /// Navigation undo path, where we want to restore to an arbitrary point
    /// without having to identify the original waypoint or route.</summary>
    public Task<ApiResult> SetDestinationPositionAsync(double latitude, double longitude, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["position"] = new JsonObject { ["latitude"] = latitude, ["longitude"] = longitude },
            ["arrivalCircle"] = _navPrefs.ArrivalCircleMeters,
        };
        return PutAsync(SignalKUrls.CourseDestinationPath, body, ct);
    }

    public Task<ApiResult> SetActiveRouteAsync(string routeId, int pointIndex = 0,
        bool reverse = false, CancellationToken ct = default)
    {
        // SignalK v2 active-route body shape: href is the v1 relative
        // resource path (NOT the v2 full API path), pointIndex is
        // zero-based, reverse flips the leg direction. Servers that
        // don't honour pointIndex will default to the first leg,
        // which is still the common case. arrivalCircle plumbs the
        // helm-configured radius into the leg-by-leg APPROACH check.
        var body = ActiveRoute(routeId, pointIndex, reverse);
        body["arrivalCircle"] = _navPrefs.ArrivalCircleMeters;
        return PutAsync(SignalKUrls.CourseActiveRoutePath, body, ct);
    }

    public Task<ApiResult> ReplaceActiveRouteAsync(string routeId, int pointIndex, CancellationToken ct = default) =>
        // The server keeps the arrival circle that the body does not name.
        PutAsync(SignalKUrls.CourseActiveRoutePath, ActiveRoute(routeId, pointIndex, reverse: false), ct);

    private static JsonObject ActiveRoute(string routeId, int pointIndex, bool reverse) => new()
    {
        ["href"] = $"/resources/routes/{Uri.EscapeDataString(routeId)}",
        ["pointIndex"] = pointIndex,
        ["reverse"] = reverse,
    };

    public Task<ApiResult> SetPointIndexAsync(int pointIndex, CancellationToken ct = default)
    {
        // SignalK v2 Course API: PUT /activeRoute/pointIndex with body
        // {"value": N} where N is the 0-based absolute leg index.
        // Server clamps out-of-range and recomputes the rest of the
        // course state on its end.
        return PutAsync(SignalKUrls.CourseActiveRoutePointIndexPath, new() { ["value"] = pointIndex }, ct);
    }

    public Task<ApiResult> RestartAsync(CancellationToken ct = default) =>
        PutAsync(SignalKUrls.CourseRestartPath, [], ct);

    public Task<ApiResult<ServerCourse>> GetCourseAsync(CancellationToken ct = default) =>
        ResourceHttp.GetJsonAsync(_http, _baseUrl.Combine(SignalKUrls.CoursePath), _logger,
            static course => new ServerCourse(ParseActiveRoute(course), ServerAutoAdvance.Read(course),
                ParsePoint(course, "nextPoint"), ParsePoint(course, "previousPoint")), ct);

    // {"nextPoint":{"type":"RoutePoint","position":{"latitude":54.6,"longitude":11.3}}} -> (54.6, 11.3)
    private static (double Latitude, double Longitude)? ParsePoint(JsonElement course, string name) =>
        course.ValueKind == JsonValueKind.Object && course.TryGetProperty(name, out var point)
            && point.TryGetLatLon(out double lat, out double lon) ? (lat, lon) : null;

    /// <summary>What the helm reads when the server refuses a change of the
    /// course for lack of write access (HTTP 401 / 403: not logged in, or a
    /// read-only account). The server's own text is a page with a link to its
    /// login.</summary>
    public const string WriteAccessError = "it needs a login with write access on the server";

    private async Task<ApiResult> PutAsync(string path, JsonObject body, CancellationToken ct) =>
        InWords(await ResourceHttp.PutAsync(_http, _baseUrl.Combine(path), body, ct));

    private static ApiResult InWords(ApiResult result) =>
        result.StatusCode is 401 or 403 ? ApiResult.Fail(WriteAccessError, result.StatusCode) : result;

    public Task<ApiResult> SetAutoAdvanceAsync(RouteAdvanceMode mode, CancellationToken ct = default) =>
        PutAsync(SignalKUrls.CourseAutoAdvancePath, new() { ["value"] = ServerAutoAdvance.WireName(mode) }, ct);

    /// <code>
    /// {"activeRoute":{"href":"/resources/routes/x","pointIndex":3,"reverse":false}} -> x, 3, forward
    /// {"activeRoute":null}                                                         -> null
    /// </code>
    private static ActiveRoutePoint? ParseActiveRoute(JsonElement course)
    {
        if (course.ValueKind != JsonValueKind.Object
            || !course.TryGetProperty("activeRoute", out var route) || route.ValueKind != JsonValueKind.Object
            || !route.TryGetProperty("href", out var href) || href.ValueKind != JsonValueKind.String)
            return null;
        int? pointIndex = route.TryGetProperty("pointIndex", out var index) && index.ValueKind == JsonValueKind.Number
            && index.TryGetInt32(out int i) ? i : null;
        bool reverse = route.TryGetProperty("reverse", out var rv) && rv.ValueKind == JsonValueKind.True;
        return new(href.GetString()!, pointIndex, reverse);
    }

    public async Task<ApiResult> ClearAsync(CancellationToken ct = default) =>
        InWords(await ResourceHttp.DeleteAsync(_http, _baseUrl.Combine(SignalKUrls.CoursePath), ct));
}
