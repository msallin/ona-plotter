using System.Net;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Drives the on-map active-route visualisation in response to course
/// changes from the SignalK delta stream. Owns:
/// <list type="bullet">
/// <item><description>The href / next-WP / pointIndex diff state used
/// to keep the JS interop quiet when nothing material has changed.</description></item>
/// <item><description>The cached route geometry + total distance so a
/// leg advance redraws without a fresh HTTP fetch.</description></item>
/// <item><description>The "regular polyline suppression" id used to
/// avoid double-stroking the active route's saved polyline beneath the
/// active overlay.</description></item>
/// <item><description>The forecast labels on the active route's
/// waypoints (<see cref="SetWaypointForecastAsync"/>), pushed only when
/// they change and only for the route they were planned on.</description></item>
/// <item><description>A Stop Navigation belongs to <see cref="StopNavigationFlow"/>; this controller only asks whether one is in progress (no re-route from the chart menu, the route drawn dimmed).</description></item>
/// </list>
///
/// Lifecycle: the page constructs it once the chart engine has opened,
/// forwards <see cref="SyncAsync"/> from <c>HandleDataChanged</c>, and
/// <see cref="ResetAsync"/> when the chart engine lost its state.
/// Disposal is implicit - the wrapped <see cref="IMapRouteJs"/> is
/// marked disposed by the page, after which interop becomes a silent
/// no-op.
///
/// Threading: Blazor WASM is single-threaded; all public methods run
/// on the renderer's synchronisation context, so the mutable fields
/// don't need locks.
/// </summary>
public sealed class ActiveRouteController
{
    private readonly IMapRouteJs _routeJs;
    private readonly IMapControlsJs _controlsJs;
    private readonly IRouteApi _routeApi;
    private readonly Func<bool> _isCourseStopping;
    private readonly TimeProvider _time;
    private readonly ILogger<ActiveRouteController> _logger;

    // Diff state.
    private string? _lastActiveRouteHref;
    private double? _lastNextWpLat;
    private double? _lastNextWpLon;
    private int? _lastActiveRoutePointIndex;
    // The geometry held, in travel order.
    private double[][]? _activeRouteCoords;
    // The direction _activeRouteCoords and _activeRoutePointLabels are in,
    // and the next geometry fetched will be.
    private bool _reverse;
    // Per-point name / description text of the active route
    // (RoutePointLabels), parallel to _activeRouteCoords; null when the
    // route has none. Fetched with the geometry.
    private string?[]? _activeRoutePointLabels;
    // Href and next-waypoint index of the overlay last drawn from
    // _activeRouteCoords; null while nothing is drawn (geometry cleared,
    // being refetched, or no leg known yet). Data.ActiveRouteHref moves on
    // the delta, the drawing only once SyncAsync has caught up, so a
    // reader pairing the two must check they still match.
    private string? _drawnRouteHref;
    private int _drawnNextIndex;
    private double? _activeRouteDistanceTotal;
    // A geometry fetch for the active route failed. The last good
    // geometry (if any) stays drawn, and a later tick fetches again once
    // _refetchAfterUtc has passed, even when nothing in the course moved.
    private bool _refetchPending;
    // Number of the latest route change or refetch. SyncAsync is not
    // serialised: a later one can run while an earlier one awaits, and the
    // earlier one then ends without touching the chart, or a route stopped
    // or switched during its fetch would be drawn as the active one.
    private int _change;
    // The latest change has not got its geometry yet. A tick arriving
    // meanwhile (next point moved) may redraw the geometry still held, which
    // the fetch is about to replace, so no press resolves against it and
    // that redraw doesn't mark it current (_drawnRouteHref).
    private bool _fetchInFlight;
    // A call to the chart failed while a change was applied: the next sync
    // applies the route again.
    private bool _resyncDue;
    // What the store has of the active route after a change to it, or its
    // removal, until it has been read: a sync that a failed chart call ends
    // leaves it to the next.
    private ApiResult<RouteGeometry>? _fromStore;
    // Clearing the chart failed: it may show a former route, geometry or
    // labels. The next sync clears it again before it draws.
    private bool _clearDue;
    // The chart may not show the geometry and leg held: the next sync draws
    // them even when nothing in the course moved.
    private bool _redrawDue;
    private DateTime _refetchAfterUtc;
    /// <summary>Wait before retrying a failed geometry fetch: ticks come
    /// several times a second, and a server answering 503 should not be
    /// asked that often.</summary>
    private static readonly TimeSpan RefetchRetryDelay = TimeSpan.FromSeconds(5);
    /// <summary>The same for a route the server does not have, or whose
    /// points cannot be read. It is asked again because a server that is
    /// starting up says so too, and another plotter may repair it.</summary>
    private static readonly TimeSpan MissingRetryDelay = TimeSpan.FromSeconds(30);
    // The helm was told that the active route cannot be read.
    private bool _missingTold;
    private string? _activeRouteRegularSuppressed;
    // The saved polyline of the active route may be on the chart. Stays set
    // until a change gets as far as removing it, so one that ends early
    // leaves the removal to the next.
    private bool _hideSavedDue;
    // Former active routes whose saved polyline is to be put back.
    private List<string> _restoreDue = [];
    private DateTime _restoreAfterUtc;
    private string? _forecastHref;
    private bool _forecastReverse;
    private IReadOnlyList<RouteLegForecast> _forecastLegs = [];
    // What the chart holds; null after the route was cleared there.
    private RouteWaypointLabel?[]? _pushedLabels;
    // A label push or a reset failed: the layer may hold other labels than
    // _pushedLabels.
    private bool _labelsUnsure;
    // The arguments of the last SetActiveRouteAsync, kept so a reset can
    // re-draw the overlay as it stands; references and values the call
    // already had, so keeping them allocates nothing. _drawnCoords is null
    // while no overlay is drawn.
    private double[][]? _drawnCoords;
    private int _drawnWpIndex;
    private string _drawnRouteId = string.Empty;
    private string _drawnRouteName = string.Empty;
    private double _drawnTotalNm;
    private bool _drawnReverse;
    // Last value pushed to SetRangeScaleHiddenAsync; null before the first.
    private bool? _rangeScaleHidden;
    // Id of the route active as of the last route change SyncAsync handled;
    // null while none is.
    private string? _activeRouteId;

    /// <summary>A forecast leg labels the drawn waypoint only while that
    /// waypoint is still where the forecast was planned (~1 cm), so an
    /// edit that moved or renumbered waypoints never shows a forecast on
    /// the wrong one.</summary>
    private const double SamePlaceDegrees = 1e-7;

    /// <summary>Visible state for the page: id of the route whose REGULAR
    /// polyline is currently hidden because it's also the active route.
    /// Null when no suppression is in effect.
    /// Read by the page's route-edit panel binding (an in-place edit of
    /// the active route is detected by id-match).</summary>
    public string? ActiveRouteRegularSuppressed => _activeRouteRegularSuppressed;

    /// <summary>True when the saved polyline of route <paramref name="id"/>
    /// stays off the chart because the active overlay draws that route.
    /// Only for the route active now: <see cref="ActiveRouteRegularSuppressed"/>
    /// is still the former one while a change clears the chart.</summary>
    public bool SuppressesSavedRoute(string id) =>
        _activeRouteRegularSuppressed == id && id == _activeRouteId;

    /// <summary>The drawn route is followed from its end: the direction the
    /// waypoints on the chart are counted in.</summary>
    public bool DrawnReverse => _drawnReverse;

    /// <summary>Total leg-by-leg distance (metres) of the active route's
    /// geometry, computed once when the geometry lands. Read by the HUD
    /// card so it can show "passed / total nm" instead of just the SK
    /// course payload's remaining-only value. Null when no active route
    /// or before the fetch completes.</summary>
    public double? ActiveRouteDistanceTotal => _activeRouteDistanceTotal;

    /// <summary>
    /// The active-route waypoint a long-press / right-click at
    /// (<paramref name="lat"/>, <paramref name="lon"/>) landed on, for the
    /// chart menu's "Make WP N next" row, with the id of the route it
    /// belongs to. Null when no route overlay is drawn for
    /// <paramref name="data"/>'s active route (none active, a Navigate-Here
    /// course, fetch not landed, no leg known yet, or the course switched
    /// and the drawing is still the previous route's), while the drawing is
    /// known to be stale (a refetch of the same route failed and is due
    /// again), while a Stop Navigation is pending
    /// (re-routing a course the server is clearing could revive it), when
    /// nothing is in reach, or when the hit is the waypoint already drawn
    /// as next.
    /// </summary>
    /// <param name="data">Current course state.</param>
    /// <param name="lat">Latitude of the press.</param>
    /// <param name="lon">Longitude of the press.</param>
    /// <param name="metersPerPixel">Map scale at the press point.</param>
    public PressedWaypoint? ResolvePressedWaypoint(NavigationData data, double lat, double lon, double metersPerPixel)
    {
        if (_isCourseStopping() || _refetchPending || _fetchInFlight) return null;
        var href = data.ActiveRouteHref;
        if (string.IsNullOrEmpty(href) || href != _drawnRouteHref || !IsHeldRoute(data)) return null;
        if (_activeRouteCoords is not { Length: > 0 } coords) return null;
        // Excludes the waypoint drawn as the marker: what the helm sees.
        return ActiveRouteWaypointHit.Resolve(coords, _drawnNextIndex, lat, lon, metersPerPixel) is int index
            ? new PressedWaypoint(index, SignalKUrls.ExtractRouteId(href), _reverse)
            : null;
    }

    /// <summary>Optional callback to redraw a previously-suppressed
    /// regular route polyline when the active route changes. Invoked
    /// with the suppressed route id; the page side calls
    /// <c>AddRouteToMap(route)</c> if the id is currently enabled.
    /// Null in tests that don't care.</summary>
    public Func<string, Task>? OnRestoreSuppressedRoute { get; set; }

    /// <summary>Optional callback fired when the active overlay is
    /// cleared (route deactivated, switched, or forced refresh). The
    /// page uses it to clear the per-tick frame builder's
    /// <c>CourseLineDrawn</c> flag so the next frame redraws the
    /// course line from scratch.</summary>
    public Action? OnActiveOverlayCleared { get; set; }

    /// <summary>Optional callback fired once when the active route turns out
    /// not to be on the server (deleted while followed) or to have points
    /// that cannot be read: it is no longer drawn, though its course goes
    /// on.</summary>
    public Action? OnRouteMissing { get; set; }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    public ActiveRouteController(
        IMapRouteJs routeJs,
        IMapControlsJs controlsJs,
        IRouteApi routeApi,
        Func<bool> isCourseStopping,
        TimeProvider time,
        ILogger<ActiveRouteController> logger)
    {
        _routeJs = routeJs ?? throw new ArgumentNullException(nameof(routeJs));
        _controlsJs = controlsJs ?? throw new ArgumentNullException(nameof(controlsJs));
        _routeApi = routeApi ?? throw new ArgumentNullException(nameof(routeApi));
        _isCourseStopping = isCourseStopping ?? throw new ArgumentNullException(nameof(isCourseStopping));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Sets the per-waypoint forecast for the route at
    /// <paramref name="href"/>, planned for the direction
    /// <paramref name="reverse"/> (empty <paramref name="legs"/> to remove
    /// it, e.g. when the helm switched the labels off). Labels reach the
    /// chart once that route's geometry is drawn, and only when they
    /// differ from what it shows.
    /// </summary>
    public Task SetWaypointForecastAsync(string? href, bool reverse, IReadOnlyList<RouteLegForecast> legs)
    {
        _forecastHref = href;
        _forecastReverse = reverse;
        _forecastLegs = legs;
        return PushWaypointLabelsAsync();
    }

    private async Task PushWaypointLabelsAsync()
    {
        if (_activeRouteCoords is not { Length: > 0 } coords) return;
        var labels = new RouteWaypointLabel?[coords.Length];
        if (_activeRoutePointLabels is { } points)
        {
            for (int i = 0; i < labels.Length && i < points.Length; i++)
                if (points[i] is { } point) labels[i] = new RouteWaypointLabel(null, null, point);
        }
        if (_forecastHref is not null && _forecastHref == _lastActiveRouteHref && _forecastReverse == _reverse)
        {
            foreach (var leg in _forecastLegs)
            {
                if (leg.Index < 0 || leg.Index >= labels.Length) continue;
                var c = coords[leg.Index];
                if (Math.Abs(c[0] - leg.Latitude) > SamePlaceDegrees
                    || Math.Abs(c[1] - leg.Longitude) > SamePlaceDegrees) continue;
                labels[leg.Index] = new RouteWaypointLabel(leg.Label, leg.ShortLabel, labels[leg.Index]?.Point);
            }
        }
        // A freshly cleared layer holds no labels: nothing to push for none.
        bool same = !_labelsUnsure && (_pushedLabels is null
            ? labels.All(l => l is null)
            : _pushedLabels.SequenceEqual(labels));
        _pushedLabels = labels;
        if (same) return;
        _labelsUnsure = false;
        try
        {
            await _routeJs.SetActiveRouteWaypointLabelsAsync(labels);
        }
        catch
        {
            _labelsUnsure = true;
            _redrawDue = true;
            throw;
        }
    }

    /// <summary>Forgets the active route's geometry and what was drawn of
    /// it. Called before the chart is cleared
    /// (<see cref="ClearActiveOverlayAsync"/>): a tick during that call must
    /// not draw it again.</summary>
    private void ForgetActiveOverlay()
    {
        _drawnCoords = null;
        _activeRouteCoords = null;
        _activeRoutePointLabels = null;
        _drawnRouteHref = null;
        _pushedLabels = null;
    }

    /// <summary>The helm turned round on the active route: the geometry held
    /// counts from its other end. What is drawn of it is cleared by the draw
    /// that follows.</summary>
    private void TurnRoute()
    {
        if (_activeRouteCoords is not { } coords) return;
        _activeRouteCoords = RouteProgress.InTravelOrder(coords, reverse: true);
        if (_activeRoutePointLabels is { } labels)
            _activeRoutePointLabels = RouteProgress.InTravelOrder(labels, reverse: true);
        _drawnRouteHref = null;
        _clearDue = true;
    }

    /// <summary>Whether <paramref name="data"/>'s course is on the route,
    /// and in the direction, of the geometry held.</summary>
    private bool IsHeldRoute(NavigationData data) =>
        data.ActiveRouteHref == _lastActiveRouteHref && (data.ActiveRouteReverse ?? false) == _reverse;

    /// <summary>Takes a change to, or the removal of, a route without drawing
    /// it. When it is the one last drawn, the next <see cref="SyncAsync"/>
    /// goes by the route as it is now, also if the course left it and came
    /// back in between: the former line must not look current while the
    /// server does not answer. Any other route is read when it becomes the
    /// active one.</summary>
    /// <param name="id">The route's id.</param>
    /// <param name="route">The route now, null when it is gone.</param>
    public void KeepChanged(string id, SignalkRoute? route)
    {
        if (id != _activeRouteId) return;
        _change++;   // A sync on its way has the former points.
        _fromStore = route is null
            ? ApiResult<RouteGeometry>.Fail("removed", (int)HttpStatusCode.NotFound)
            : RouteGeometry.Of(route);
        _drawnRouteHref = null;
        _resyncDue = true;
    }

    /// <summary>Puts the saved polylines of former active routes back. One
    /// that fails is tried again after <see cref="RefetchRetryDelay"/>.</summary>
    private async Task RestoreSavedRoutesAsync(IReadOnlySet<string> enabledRoutes)
    {
        if (_restoreDue.Count == 0 || UtcNow() < _restoreAfterUtc) return;
        var due = _restoreDue;
        _restoreDue = [];
        foreach (var id in due)
        {
            if (id == _activeRouteId || !enabledRoutes.Contains(id) || OnRestoreSuppressedRoute is null) continue;
            try
            {
                await OnRestoreSuppressedRoute(id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[active-route] saved route {Id} not redrawn; it is tried again", id);
                _restoreDue.Add(id);
                _restoreAfterUtc = UtcNow() + RefetchRetryDelay;
            }
        }
    }

    /// <summary>Removes the drawn active route (polyline, next-waypoint
    /// marker, course line and its labels) from the chart.</summary>
    private async Task ClearActiveOverlayAsync()
    {
        _clearDue = false;
        _pushedLabels = null;
        try
        {
            await _routeJs.ClearActiveRouteAsync();
            await _routeJs.ClearCourseLineAsync();
        }
        catch
        {
            _clearDue = true;
            throw;
        }
        OnActiveOverlayCleared?.Invoke();
    }

    /// <summary>
    /// The renderer lost what it drew: re-pushes everything this
    /// controller put on the chart, from what it retained of each push
    /// (no fetch, no allocation):
    /// <list type="bullet">
    /// <item><description>the range-scale chip's hidden flag;</description></item>
    /// <item><description>while a route is active: the removal of its saved
    /// polyline (<see cref="ActiveRouteRegularSuppressed"/>), so it is not
    /// stroked twice once the overlay is drawn; run this after the page has
    /// re-added its saved routes;</description></item>
    /// <item><description>while the overlay is drawn: the overlay on its
    /// next-waypoint index, its waypoint labels and, while a Stop
    /// Navigation is pending, its "stopping" dim. While it is not (geometry
    /// being fetched, no leg known yet) the labels are forgotten, so the
    /// draw that follows sends them to the new renderer.</description></item>
    /// </list>
    /// The course line rides on the page's next frame. While the helm edits
    /// the active route the page hides its overlay; it must hide it again
    /// <b>before</b> this call (the renderer drops a draw while hidden, and
    /// a fresh renderer starts shown). When that edit ends it calls this
    /// too: what was drawn meanwhile did not reach the chart. Idempotent;
    /// when it throws, the next sync makes up for it.
    /// </summary>
    public async Task ResetAsync()
    {
        try
        {
            if (_rangeScaleHidden is bool hidden) await _controlsJs.SetRangeScaleHiddenAsync(hidden);
            // Only the route active now: during a change the suppressed id can
            // still be the former one, whose saved polyline is to show again.
            if (_activeRouteRegularSuppressed is { } suppressed && SuppressesSavedRoute(suppressed))
                await _routeJs.RemoveRouteAsync(suppressed);
        }
        catch
        {
            _resyncDue = _labelsUnsure = true;
            throw;
        }
        if (_drawnCoords is not { } coords)
        {
            _pushedLabels = null;
            return;
        }
        try
        {
            await _routeJs.SetActiveRouteAsync(coords, _drawnWpIndex, _drawnRouteId, _drawnRouteName, _drawnTotalNm,
                _isCourseStopping());
            if (_pushedLabels is { } labels && Array.Exists(labels, static l => l is not null))
                await _routeJs.SetActiveRouteWaypointLabelsAsync(labels);
        }
        catch
        {
            _redrawDue = _labelsUnsure = true;
            throw;
        }
    }

    /// <summary>
    /// Per-tick sync: detects href / next-WP / pointIndex diffs against
    /// the last-pushed state, fetches geometry on activation, redraws
    /// on leg advance, and suppresses the saved-route polyline duplicate.
    /// </summary>
    /// <param name="force">When true, refetches geometry even if href
    /// is unchanged; a change kept for the next sync
    /// (<see cref="KeepChanged"/>) is drawn instead.</param>
    /// <param name="changed">The active route as the resource store has it
    /// after a change to it: its geometry replaces the one held, without a
    /// fetch, which could fail and leave the former line on the chart.</param>
    public async Task SyncAsync(
        NavigationData data,
        IReadOnlySet<string> enabledRoutes,
        IReadOnlyList<SignalkRoute> availableRoutes,
        bool force = false,
        SignalkRoute? changed = null)
    {
        if (data is null) return;

        bool routeChanged = data.ActiveRouteHref != _lastActiveRouteHref;
        bool reverse = data.ActiveRouteReverse ?? false;
        bool turned = reverse != _reverse;
        bool retryDue = _refetchPending && UtcNow() >= _refetchAfterUtc;
        // A forced refetch does not take back a change not drawn yet: the
        // server may not answer, and a removed route would stay.
        if (changed is not null || routeChanged)
            _fromStore = changed is null ? null : RouteGeometry.Of(changed);
        bool applyDue = force || changed is not null || routeChanged || _resyncDue;
        if (!applyDue && !retryDue && !turned && !_redrawDue && !_clearDue && !IsLegChanged(data))
        {
            await RestoreSavedRoutesAsync(enabledRoutes);
            return;
        }
        _reverse = reverse;
        if (turned && !routeChanged) TurnRoute();

        if (applyDue || retryDue)
        {
            int change = ++_change;
            bool replaces = !routeChanged && _activeRouteCoords is not null;
            bool fetched;
            try
            {
                fetched = await ApplyRouteAsync(change, data.ActiveRouteHref, routeChanged, enabledRoutes);
            }
            catch
            {
                _resyncDue = true;
                throw;
            }
            finally
            {
                if (change == _change) _fetchInFlight = false;
            }
            if (change != _change) return;
            // A retry that failed again changed nothing, and redrawing the
            // same geometry would make the route blink on every retry.
            if (!fetched && !applyDue && !_redrawDue && !_clearDue && !IsLegChanged(data)) return;
            _redrawDue = true;
            // The replaced geometry of a route that stayed active.
            if (fetched && replaces)
            {
                await ClearActiveOverlayAsync();
                if (change != _change) return;
            }
        }
        await DrawAsync(data, availableRoutes);
    }

    /// <summary>
    /// Takes over the route at <paramref name="href"/> (null: none) as the
    /// active one and fetches its geometry. It ends early, with nothing left
    /// to do, once a later change runs: that one does all of this again.
    /// </summary>
    /// <param name="change">This change's number.</param>
    /// <param name="href">Href of the active route.</param>
    /// <param name="routeChanged">False for the route already active: a
    /// forced refetch, or a retry of a failed fetch or chart call.</param>
    /// <param name="enabledRoutes">Ids of the saved routes shown.</param>
    /// <returns>True when the geometry held is new.</returns>
    private async Task<bool> ApplyRouteAsync(
        int change, string? href, bool routeChanged, IReadOnlySet<string> enabledRoutes)
    {
        bool active = !string.IsNullOrEmpty(href);
        // Refetching the route already active: what is drawn stays until the
        // replacement geometry has arrived, so a failed fetch doesn't leave
        // the helm with no route on the chart. A route change or deactivation
        // clears straight away: the old drawing is the wrong route.
        bool sameRoute = active && !routeChanged;
        bool mayShowFormer = _clearDue || (!sameRoute && _lastActiveRouteHref is not null);

        _hideSavedDue |= routeChanged || _resyncDue;
        _resyncDue = false;
        _refetchPending = false;
        _fetchInFlight = active;
        _lastActiveRouteHref = href;
        string? newActiveId = active ? SignalKUrls.ExtractRouteId(href!) : null;
        _activeRouteId = newActiveId;
        // No press resolves until the new geometry is drawn.
        _drawnRouteHref = null;
        if (!sameRoute)
        {
            ForgetActiveOverlay();
            _activeRouteDistanceTotal = null;
            _missingTold = false;
        }
        // Geometry still held is of this route: what is drawn of it stays
        // through the fetch, and the draw makes up for a failed clear.
        if (mayShowFormer && _activeRouteCoords is null)
        {
            await ClearActiveOverlayAsync();
            if (change != _change) return false;
        }

        // Hide the bottom-centre range-scale chip while a route
        // is active; the route HUD card occupies the same vertical
        // slot. Restored when the route deactivates.
        _rangeScaleHidden = active;
        await _controlsJs.SetRangeScaleHiddenAsync(active);
        if (change != _change) return false;

        // The active route's own drawing would otherwise sit on top of the
        // regular polyline for the same route id, producing a visible
        // double-stroke that confuses progress-vs-plan reading. Hide the
        // regular polyline of the new active route, and restore the previous
        // one if we suppressed it.
        if (_activeRouteRegularSuppressed is string prev && prev != newActiveId)
        {
            // Before the call: a switch back to it during the call
            // hides it again.
            _activeRouteRegularSuppressed = null;
            _restoreDue.Add(prev);
            _restoreAfterUtc = default;
        }
        await RestoreSavedRoutesAsync(enabledRoutes);
        if (change != _change) return false;
        if (newActiveId is null) return false;
        if (_hideSavedDue)
        {
            _hideSavedDue = false;
            _activeRouteRegularSuppressed = newActiveId;
            if (enabledRoutes.Contains(newActiveId))
            {
                await _routeJs.RemoveRouteAsync(newActiveId);
                if (change != _change) return false;
            }
        }

        ApiResult<RouteGeometry>? fetched = null;
        try
        {
            fetched = _fromStore ?? await _routeApi.GetGeometryAsync(href!);
        }
        catch (Exception ex)
        {
            // Caught here, whatever it is, so it is retried after a delay
            // like any failed fetch and doesn't bubble up to the page.
            // A warning, not an error: the relay sends errors to the server.
            _logger.LogWarning(ex, "[active-route] the route's points were not read; it is tried again");
        }
        if (change != _change) return false;
        _fromStore = null;
        if (fetched?.StatusCode is (int)HttpStatusCode.NotFound or (int)HttpStatusCode.OK)
        {
            // Not an outage: the route is gone, or not all of its points can
            // be read, so what is drawn of it is no plan to steer by.
            _refetchPending = true;
            _refetchAfterUtc = UtcNow() + MissingRetryDelay;
            _activeRouteDistanceTotal = null;
            bool held = _activeRouteCoords is not null;
            ForgetActiveOverlay();
            if (!_missingTold)
            {
                _missingTold = true;
                OnRouteMissing?.Invoke();
            }
            if (held) await ClearActiveOverlayAsync();
            return false;
        }
        if (fetched?.Value is not { } geometry)
        {
            // Failed. A previously-fetched route stays drawn
            // through the outage, matching the helm's mental model ("the
            // route I activated is still there"); a later tick retries.
            _refetchPending = true;
            _refetchAfterUtc = UtcNow() + RefetchRetryDelay;
            return false;
        }
        ForgetActiveOverlay();
        _missingTold = false;
        _activeRouteCoords = RouteProgress.InTravelOrder(geometry.Coords, _reverse);
        _activeRoutePointLabels = RoutePointLabels.Build(geometry.PointMeta, geometry.Coords.Length) is { } labels
            ? RouteProgress.InTravelOrder(labels, _reverse)
            : null;
        _activeRouteDistanceTotal = RouteProgress.TotalDistanceMeters(geometry.Coords);
        return true;
    }

    /// <summary>Whether <paramref name="data"/>'s next point or leg is not
    /// the one last drawn. The point index counts on its own: on a page load
    /// it tends to land before the next point's position, and the passed legs
    /// are to dim straight away.</summary>
    private bool IsLegChanged(NavigationData data)
        => data.CourseNextPointLatitude != _lastNextWpLat
           || data.CourseNextPointLongitude != _lastNextWpLon
           || data.ActiveRoutePointIndex != _lastActiveRoutePointIndex;

    /// <summary>
    /// Draws the geometry held on the leg <paramref name="data"/> has now,
    /// once there is geometry and a signal that tells the leg. The leg index
    /// is resolved here (<see cref="RouteProgress.ResolveLegIndex"/>) so
    /// the chart only draws it; precedence is unit-tested in
    /// RouteProgressTests.
    /// </summary>
    private async Task DrawAsync(NavigationData data, IReadOnlyList<SignalkRoute> availableRoutes)
    {
        // The course moved to another route, or turned round, while this sync
        // awaited: the leg is not of the geometry held. The next sync takes
        // the change over, or draws if the course is back by then.
        if (!IsHeldRoute(data))
        {
            _redrawDue = true;
            return;
        }
        if (_clearDue)
        {
            _drawnCoords = null;
            _drawnRouteHref = null;
            _redrawDue = true;
            int change = _change;
            await ClearActiveOverlayAsync();
            if (change != _change || !IsHeldRoute(data)) return;
        }
        _redrawDue = false;
        _lastNextWpLat = data.CourseNextPointLatitude;
        _lastNextWpLon = data.CourseNextPointLongitude;
        _lastActiveRoutePointIndex = data.ActiveRoutePointIndex;
        if (_activeRouteCoords is not { Length: > 0 } coords || _activeRouteId is not { } routeId) return;
        if (RouteProgress.ResolveLegIndex(_lastActiveRoutePointIndex, coords, _lastNextWpLat, _lastNextWpLon)
            is not int idx)
        {
            // The leg last drawn stays, but not labels it no longer has.
            if (ReferenceEquals(_drawnCoords, coords)) await PushWaypointLabelsAsync();
            return;
        }

        // Pass the route name through so the active-route popup
        // (Deactivate / Edit / Delete) can show it as a title.
        // Falls back to Data.ActiveRouteName which the SK delta
        // sets, then to availableRoutes if the name hasn't
        // propagated yet, so the popup never reads "Route abc-12"
        // for a route the helm has named.
        string routeName = data.ActiveRouteName
            ?? availableRoutes.FirstOrDefault(r => r.Id == routeId)?.Name
            ?? string.Empty;
        // Recorded before the calls: the overlay may be cleared, or the next
        // route drawn, during them.
        _drawnCoords = coords;
        _drawnWpIndex = idx;
        _drawnRouteId = routeId;
        _drawnRouteName = routeName;
        _drawnTotalNm = (_activeRouteDistanceTotal ?? 0) / Format.MetersPerNm;
        _drawnReverse = _reverse;
        // The renderer clamps the next index into the route. While a fetch
        // is in flight this geometry is about to be replaced: drawn, but not
        // marked current.
        if (!_fetchInFlight) _drawnRouteHref = _lastActiveRouteHref;
        _drawnNextIndex = Math.Clamp(idx, 0, coords.Length - 1);
        try
        {
            await _routeJs.SetActiveRouteAsync(coords, idx, routeId, routeName, _drawnTotalNm, _isCourseStopping());
            await PushWaypointLabelsAsync();
        }
        catch
        {
            _redrawDue = true;
            // No press resolves on a leg that may not show; a later draw of
            // other geometry keeps its own.
            if (ReferenceEquals(_drawnCoords, coords)) _drawnRouteHref = null;
            throw;
        }
    }
}

/// <summary>A waypoint of the active route the helm picked on the
/// chart.</summary>
/// <param name="Index">0-based waypoint index in the direction of travel.</param>
/// <param name="RouteId">SignalK resource id of the active route.</param>
/// <param name="Reverse">The direction it was counted in: the route is
/// followed from its end.</param>
public readonly record struct PressedWaypoint(int Index, string RouteId, bool Reverse);
