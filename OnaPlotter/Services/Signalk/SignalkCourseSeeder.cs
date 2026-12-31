using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// One-shot REST fetch of the SignalK v2 Course API
/// (<c>/signalk/v2/api/vessels/self/navigation/course</c>). The v1
/// self-tree doesn't expose this endpoint at all, which is why a
/// route activated BEFORE OnaPlotter connects (another plotter, a
/// previous browser session, freeboard-sk in a second tab) is
/// otherwise invisible: the subscription stream only delivers deltas on
/// change, and the activeRoute href hasn't changed since we connected.
///
/// <para>
/// Response shape (per SignalK Course API v2 spec): flat object,
/// unwrapped scalars.
/// <code>
/// {
///   "startTime": "...", "targetArrivalTime": "...", "arrivalCircle": 4000,
///   "autoAdvance": "either",
///   "activeRoute": {"href": "...", "pointIndex": 0, "pointTotal": 5,
///                    "reverse": false, "name": "..."},
///   "nextPoint": {"type": "RoutePoint", "position": {"latitude": ..., "longitude": ...}},
///   "previousPoint": {"position": {...}}
/// }
/// </code>
/// activeRoute / nextPoint / previousPoint are null (or absent) when no
/// course is active. The seed is authoritative for those three: a field
/// that is absent or null clears the matching local state, because a
/// course cleared on the server while this plotter was offline produces
/// no delta to replay. calcValues.* numbers are NOT in this body - they
/// come from the delta stream which the course-provider plugin re-emits
/// every tick as the boat moves, so they trickle in normally; they are
/// left untouched while a course stays active so the auto-advance edge
/// detector doesn't see a reset leg flag as a fresh edge.
/// </para>
/// <para>autoAdvance is a setting of the server, not of the course: it is
/// taken also when the course is not, and what an earlier connection told is
/// forgotten when the server answers without it
/// (<see cref="NavigationData.SeedServerAutoAdvance"/>). No answer says nothing
/// about the server: the setting stays, and the caller asks again.</para>
/// <para>Transport, timeout and malformed-body failures follow
/// <see cref="ResourceHttp"/>'s policy (logged at Warning; the course
/// then arrives through live deltas).</para>
/// </summary>
public sealed class SignalkCourseSeeder
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly NavigationData _data;
    private readonly ILogger<SignalkCourseSeeder> _logger;
    private readonly Action _onDataChanged;

    public SignalkCourseSeeder(
        HttpClient http,
        ISignalKBaseUrl baseUrl,
        NavigationData data,
        ILogger<SignalkCourseSeeder> logger,
        Action onDataChanged)
    {
        _http = http;
        _baseUrl = baseUrl;
        _data = data;
        _logger = logger;
        _onDataChanged = onDataChanged;
    }

    /// <summary>
    /// Fetch the v2 course endpoint and apply autoAdvance, activeRoute,
    /// nextPoint and previousPoint to <see cref="NavigationData"/>.
    /// Best-effort: 404 (no v2 Course API or no course-provider plugin) is
    /// silent at Debug level.
    /// </summary>
    /// <returns>False when no answer came.</returns>
    public async Task<bool> SeedAsync(CancellationToken ct)
    {
        try
        {
            var url = _baseUrl.Combine(SignalKUrls.CoursePath);
            int courseRevision = _data.CourseRevision;
            int autoAdvanceRevision = _data.ServerAutoAdvanceRevision;
            var result = await ResourceHttp.GetJsonAsync(_http, url, _logger, static root => root.Clone(), ct);
            bool isAnswer = result.Success || !ApiResult.IsNoAnswer(result.StatusCode);
            bool changed = isAnswer && _data.SeedServerAutoAdvance(
                ServerAutoAdvance.Read(result.Value), autoAdvanceRevision);
            if (result.Success)
            {
                changed |= ApplyCourse(result.Value, courseRevision);
            }
            else
            {
                // 404 is expected on servers without the v2 Course API
                // or course-provider plugin; log at Debug to keep the
                // noise floor low. Transport failures were already
                // logged at Warning by ResourceHttp.
                _logger.LogDebug("v2 course endpoint {Url} failed: {Status} {Error}", url, result.StatusCode, result.Error);
            }
            if (changed) _onDataChanged.Invoke();
            return isAnswer;
        }
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>Applies the answer's course. Returns whether anything was
    /// applied.</summary>
    /// <param name="root">The answer.</param>
    /// <param name="revisionAtRequest"><see cref="NavigationData.CourseRevision"/>
    /// when the server was asked.</param>
    private bool ApplyCourse(JsonElement root, int revisionAtRequest)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;

        // A course delta landed while the GET was in flight (a route
        // activated or cleared on another plotter). The stream is
        // newer than this snapshot; applying it would clear the live
        // course or bring back a cleared one.
        if (_data.CourseRevision != revisionAtRequest)
        {
            _logger.LogDebug("Course changed on the stream during the REST seed; dropping the snapshot");
            return false;
        }

        bool hasActiveRoute = root.TryGetField("activeRoute", out var route)
            && route.ValueKind == JsonValueKind.Object;
        bool seeded = hasActiveRoute && _data.ApplyActiveRoute(route);
        bool hasNext = SeedNextPoint(root);
        bool hasPrevious = SeedPreviousPoint(root);
        seeded |= hasNext || hasPrevious;

        // arrivalCircle: per-leg radius in metres set by the route
        // author / course-provider. Seeding it lets the chart's
        // arrival ring + the client APPROACH alarm threshold use
        // the server's value on the very first frame after connect,
        // rather than waiting for the next delta to land.
        if (root.TryGetField("arrivalCircle", out var ac)
            && ac.ValueKind == JsonValueKind.Number)
        {
            seeded |= _data.Apply(
                SkPaths.Navigation.Course.ArrivalCircle, ac);
        }

        seeded |= ClearAbsent(hasActiveRoute, hasNext, hasPrevious);

        if (seeded)
        {
            _logger.LogInformation("Seeded active course from v2 REST (href={Href}, nextPoint={HasNext})",
                _data.ActiveRouteHref ?? "(none)",
                _data.HasActiveCourse);
        }
        return seeded;
    }

    // nextPoint / previousPoint are objects carrying a position and a type
    // ("RoutePoint" / "Waypoint" / ...); only the position counts.
    private bool SeedNextPoint(JsonElement root)
    {
        if (!root.TryGetField("nextPoint", out var point) || !point.TryGetLatLon(out var lat, out var lon))
            return false;
        _data.ApplyCourseNextPointPosition(lat, lon);
        return true;
    }

    private bool SeedPreviousPoint(JsonElement root)
    {
        if (!root.TryGetField("previousPoint", out var point) || !point.TryGetLatLon(out var lat, out var lon))
            return false;
        _data.ApplyCoursePreviousPointPosition(lat, lon);
        return true;
    }

    // Absent course fields clear local state (see class summary). No next
    // point means no course at all: drop everything, calcValues included.
    // Otherwise only the parts the server no longer reports. True when the
    // whole course went: a part that goes beside a next point is part of the
    // change that point already is.
    private bool ClearAbsent(bool hasActiveRoute, bool hasNext, bool hasPrevious)
    {
        if (hasNext)
        {
            if (!hasActiveRoute) _data.ClearActiveRoute();
            if (!hasPrevious) _data.ClearCoursePreviousPoint();
            return false;
        }
        bool hadCourse = _data.HasActiveCourse || _data.HasPreviousPoint
            || _data.ActiveRouteHref is not null || _data.ActiveRoutePointIndex is not null;
        if (hadCourse) _data.ClearCourse();
        return hadCourse;
    }
}
