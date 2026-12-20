using System.Net.Http;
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
/// <item><description>The Stop-Navigation watchdog: warns when
/// <c>CourseApi.ClearAsync</c> returned success but the SK delta hasn't
/// cleared the route within the timeout, so the helm doesn't sit
/// staring at an indefinitely-dimmed polyline.</description></item>
/// </list>
///
/// Lifecycle: the page constructs once the JS module is loaded and
/// forwards <see cref="SyncAsync"/> from <c>HandleDataChanged</c>.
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
    private readonly Func<bool> _isSignalKConnected;
    private readonly Action<string> _stopTimeoutWarning;
    private readonly TimeProvider _time;

    /// <summary>How long to wait for a server-confirmation delta after
    /// the helm tapped Stop Navigation before surfacing a "didn't
    /// confirm" warning and restoring the un-dimmed polyline. Matches
    /// the value the page used before the extraction.</summary>
    private const int StopTimeoutSec = 5;

    // Diff state.
    private string? _lastActiveRouteHref;
    private double? _lastNextWpLat;
    private double? _lastNextWpLon;
    private int? _lastActiveRoutePointIndex;
    private double[][]? _activeRouteCoords;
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
    // Geometry fetches being awaited. SyncAsync is not
    // serialised: a tick arriving meanwhile (next point moved) may redraw
    // the geometry still held, which the fetch is about to replace, so
    // no press resolves against it and that redraw doesn't mark it
    // current (_drawnRouteHref).
    // A count, not a flag: a forced sync can start a second fetch
    // while the first is still out.
    private int _fetchesInFlight;
    private bool FetchInFlight => _fetchesInFlight > 0;
    private DateTime _refetchAfterUtc;
    /// <summary>Wait before retrying a failed geometry fetch: ticks come
    /// several times a second, and a server answering 503 should not be
    /// asked that often.</summary>
    private static readonly TimeSpan RefetchRetryDelay = TimeSpan.FromSeconds(5);
    private string? _activeRouteRegularSuppressed;
    private DateTime? _courseStopPendingUtc;
    // The stop dim the renderer was last told to show, so a change of
    // CourseStopPending is pushed once.
    private bool _stoppingShown;
    private string? _forecastHref;
    private IReadOnlyList<RouteLegForecast> _forecastLegs = [];
    // What the JS layer holds; null after the route was cleared there.
    private RouteWaypointLabel?[]? _pushedLabels;

    /// <summary>A forecast leg labels the drawn waypoint only while that
    /// waypoint is still where the forecast was planned (~1 cm), so an
    /// edit that moved or renumbered waypoints never shows a forecast on
    /// the wrong one.</summary>
    private const double SamePlaceDegrees = 1e-7;

    /// <summary>Visible state for the page: id of the route whose REGULAR
    /// polyline (from <c>addRoute</c>) is currently hidden because it's
    /// also the active route. Null when no suppression is in effect.
    /// Read by the page's route-edit panel binding (an in-place edit of
    /// the active route is detected by id-match).</summary>
    public string? ActiveRouteRegularSuppressed => _activeRouteRegularSuppressed;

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
        if (CourseStopPending || _refetchPending || FetchInFlight) return null;
        var href = data.ActiveRouteHref;
        if (string.IsNullOrEmpty(href) || href != _drawnRouteHref) return null;
        if (_activeRouteCoords is not { Length: > 0 } coords) return null;
        // Excludes the waypoint drawn as the pulse: what the helm sees.
        return ActiveRouteWaypointHit.Resolve(coords, _drawnNextIndex, lat, lon, metersPerPixel) is int index
            ? new PressedWaypoint(index, SignalKUrls.ExtractRouteId(href))
            : null;
    }

    /// <summary>True while a Stop Navigation request is in flight (helm
    /// tapped Stop, REST returned success, SK delta hasn't yet cleared
    /// the active route). Drives the page's "stopping" CSS class so the
    /// HUD chip dims while we wait.</summary>
    public bool CourseStopPending => _courseStopPendingUtc is not null;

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

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    public ActiveRouteController(
        IMapRouteJs routeJs,
        IMapControlsJs controlsJs,
        IRouteApi routeApi,
        Func<bool> isSignalKConnected,
        Action<string> stopTimeoutWarning,
        TimeProvider time)
    {
        _routeJs = routeJs ?? throw new ArgumentNullException(nameof(routeJs));
        _controlsJs = controlsJs ?? throw new ArgumentNullException(nameof(controlsJs));
        _routeApi = routeApi ?? throw new ArgumentNullException(nameof(routeApi));
        _isSignalKConnected = isSignalKConnected ?? throw new ArgumentNullException(nameof(isSignalKConnected));
        _stopTimeoutWarning = stopTimeoutWarning ?? throw new ArgumentNullException(nameof(stopTimeoutWarning));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    /// <summary>
    /// Arms the Stop Navigation watchdog and dims the drawn route. Called
    /// from the page's Stop path after <c>CourseApi.ClearAsync</c> returns
    /// success; the next sync tick that still sees a non-null active
    /// route after <see cref="StopTimeoutSec"/> fires the warning callback.
    /// </summary>
    public async Task MarkCourseStopPendingAsync()
    {
        _courseStopPendingUtc = UtcNow();
        await PushStoppingAsync();
    }

    /// <summary>
    /// Settles a pending Stop Navigation against <paramref name="data"/>:
    /// the watchdog's timeout, and the server clearing the course. Runs at
    /// the start of every <see cref="SyncAsync"/>; the page also calls it
    /// before building the frame, so the course line's dim
    /// (<see cref="CourseStopPending"/>) is current in the same tick.
    /// </summary>
    public async Task ResolveStopPendingAsync(NavigationData data)
    {
        // A course is still set while a route is active or a destination
        // (Navigate Here, no route) is: the stop is confirmed only once
        // neither is.
        bool courseSet = data.ActiveRouteHref is not null || data.HasActiveCourse;

        // Watchdog for a pending Stop Navigation: if the helm tapped
        // Stop and CourseApi.ClearAsync returned success but the SK
        // delta hasn't cleared the course within the timeout,
        // surface a warning rather than leaving the overlay dimmed
        // forever. Restore the un-dimmed style so the helm can see the
        // course is genuinely still active server-side.
        //
        // Suppressed while the WebSocket is disconnected: the delta
        // might exist server-side but the client isn't listening, so
        // a "server didn't confirm" warning would be misleading. Re-
        // arm the timer on every disconnected pass so the helm gets a
        // fresh 5 s grace once we reconnect.
        if (_courseStopPendingUtc is DateTime stopT && courseSet)
        {
            if (!_isSignalKConnected())
            {
                _courseStopPendingUtc = UtcNow();        // re-arm
            }
            else if ((UtcNow() - stopT).TotalSeconds > StopTimeoutSec)
            {
                _courseStopPendingUtc = null;
                _stopTimeoutWarning("Stop navigation not confirmed by server - still navigating");
            }
        }
        // The server cleared the course: the stop is confirmed.
        if (!courseSet) _courseStopPendingUtc = null;
        await PushStoppingAsync();
    }

    // The route dim follows CourseStopPending: on when a stop is pending,
    // off once the server confirmed it or the watchdog gave up.
    private async Task PushStoppingAsync()
    {
        if (CourseStopPending == _stoppingShown) return;
        _stoppingShown = CourseStopPending;
        await _routeJs.SetActiveRouteStoppingAsync(_stoppingShown);
    }

    /// <summary>
    /// Wipes the cached href so the next <see cref="SyncAsync"/>
    /// refetches and redraws even when the SK href is unchanged. Used
    /// after a deliberate "force a redraw now" event - e.g. just
    /// activated a route via the popup and want the polyline to
    /// appear before the next delta tick.
    /// </summary>
    public void InvalidateActiveRouteHref() => _lastActiveRouteHref = null;

    /// <summary>
    /// Sets the per-waypoint forecast for the route at
    /// <paramref name="href"/> (empty <paramref name="legs"/> to remove
    /// it, e.g. when the helm switched the labels off). Labels reach the
    /// chart once that route's geometry is drawn, and only when they
    /// differ from what it shows.
    /// </summary>
    public Task SetWaypointForecastAsync(string? href, IReadOnlyList<RouteLegForecast> legs)
    {
        _forecastHref = href;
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
        if (_forecastHref is not null && _forecastHref == _lastActiveRouteHref)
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
        bool same = _pushedLabels is null
            ? labels.All(l => l is null)
            : _pushedLabels.SequenceEqual(labels);
        _pushedLabels = labels;
        if (same) return;
        await _routeJs.SetActiveRouteWaypointLabelsAsync(labels);
    }

    /// <summary>Removes the drawn active route (polyline, next-waypoint
    /// pulse, course line and its labels) and forgets its geometry.</summary>
    private async Task ClearActiveOverlayAsync()
    {
        await _routeJs.ClearActiveRouteAsync();
        await _routeJs.ClearCourseLineAsync();
        _activeRouteCoords = null;
        _activeRoutePointLabels = null;
        _drawnRouteHref = null;
        _pushedLabels = null;
        OnActiveOverlayCleared?.Invoke();
    }

    /// <summary>
    /// Per-tick sync: detects href / next-WP / pointIndex diffs against
    /// the last-pushed state, fetches geometry on activation, redraws
    /// on leg advance, suppresses the saved-route polyline duplicate,
    /// pushes the live route ETA, and runs the stop-confirmation
    /// watchdog.
    /// </summary>
    /// <param name="force">When true, refetches geometry even if href
    /// is unchanged. Used after an in-place edit of an already-active
    /// route, where the href stays the same but the geometry doesn't.</param>
    public async Task SyncAsync(
        NavigationData data,
        IReadOnlySet<string> enabledRoutes,
        IReadOnlyList<SignalkRoute> availableRoutes,
        bool force = false)
    {
        if (data is null) return;

        var currentHref = data.ActiveRouteHref;
        var nextLat = data.CourseNextPointLatitude;
        var nextLon = data.CourseNextPointLongitude;
        var currentPointIndex = data.ActiveRoutePointIndex;

        await ResolveStopPendingAsync(data);

        bool hrefChanged = currentHref != _lastActiveRouteHref;
        bool nextWpChanged = nextLat != _lastNextWpLat || nextLon != _lastNextWpLon;
        // pointIndex change re-triggers a redraw on its own. Important
        // on page reload: pointIndex tends to land in the connect-time
        // delta snapshot before nextPoint.position, and we want the
        // "passed legs" portion of the polyline to dim straight away
        // - not wait for the next-point coordinates to arrive.
        bool pointIndexChanged = currentPointIndex != _lastActiveRoutePointIndex;
        bool refetchDue = _refetchPending && !FetchInFlight && UtcNow() >= _refetchAfterUtc;
        // Entered only to retry a failed fetch: if it fails again nothing
        // changed, and redrawing the same geometry would make the route
        // blink on every retry.
        bool retryOnly = refetchDue && !force && !hrefChanged && !nextWpChanged && !pointIndexChanged;
        bool skipRedraw = false;
        if (!force && !refetchDue && !hrefChanged && !nextWpChanged && !pointIndexChanged) return;

        if (hrefChanged || force || refetchDue)
        {
            // Refetching the route already active (forced after an
            // in-place edit or a meta-only change, or retrying a failed
            // fetch): what is drawn stays until the replacement geometry
            // has arrived, so a failed fetch doesn't leave the helm with
            // no route on the chart. A route change or deactivation
            // clears straight away: the old drawing is the wrong route.
            bool refetchSameRoute = !hrefChanged && !string.IsNullOrEmpty(currentHref);
            if (!refetchSameRoute && (_lastActiveRouteHref is not null || force))
                await ClearActiveOverlayAsync();

            _lastActiveRouteHref = currentHref;

            // Hide the bottom-centre range-scale chip while a route
            // is active; the route HUD card occupies the same vertical
            // slot. Restored when the route deactivates (currentHref
            // empty / null).
            await _controlsJs.SetRangeScaleHiddenAsync(!string.IsNullOrEmpty(currentHref));

            // The active overlay drawn by setActiveRoute would
            // otherwise sit on top of the regular polyline (drawn by
            // addRoute) for the same route id, producing a visible
            // double-stroke that confuses progress-vs-plan reading.
            // Hide the regular polyline of the new active route, and
            // restore the previous one if we suppressed it.
            string? newActiveId = string.IsNullOrEmpty(currentHref)
                ? null
                : SignalKUrls.ExtractRouteId(currentHref);
            if (_activeRouteRegularSuppressed is string prev
                && prev != newActiveId
                && enabledRoutes.Contains(prev))
            {
                if (OnRestoreSuppressedRoute is not null)
                {
                    try { await OnRestoreSuppressedRoute(prev); }
                    catch { /* layer may already exist; harmless */ }
                }
                _activeRouteRegularSuppressed = null;
            }
            if (!string.IsNullOrEmpty(newActiveId)
                && _activeRouteRegularSuppressed != newActiveId)
            {
                if (enabledRoutes.Contains(newActiveId))
                {
                    await _routeJs.RemoveRouteAsync(newActiveId);
                }
                _activeRouteRegularSuppressed = newActiveId;
            }

            // Route activated: fetch geometry once. The HTTP round-trip
            // is where dispose races most often - by the time the fetch
            // completes the page may have navigated away. The wrapped
            // IMapRouteJs treats post-dispose calls as no-ops so
            // SetActiveRouteAsync below can safely run even on
            // teardown.
            if (!string.IsNullOrEmpty(currentHref))
            {
                // Catch transport failures locally so a slow / unreachable
                // SK server (8 s HttpClient timeout -> TaskCanceledException,
                // or HttpRequestException on connection refused) doesn't
                // bubble up to HandleDataChanged's async-void boundary -
                // an unhandled exception there terminates the WASM runtime
                // (".NET runtime already exited with 1") and the helm has
                // to reload. We log to console so the relay still surfaces
                // the failure; the failure handling below keeps the
                // last-known geometry and schedules the retry.
                // No press resolves while the fetch is in flight: the drawn
                // geometry may be about to change.
                _drawnRouteHref = null;
                // The count covers the apply step too: until the new
                // geometry has replaced the old one (the clear below is
                // awaited), a concurrent tick must still treat the drawing
                // as about to change.
                _fetchesInFlight++;
                try
                {
                    RouteGeometry? geometry = null;
                    try
                    {
                        geometry = await _routeApi.GetGeometryAsync(currentHref);
                    }
                    catch (Exception ex)
                        when (ex is TaskCanceledException or HttpRequestException or OperationCanceledException)
                    {
                        // Console.WriteLine (not Console.Error) so a
                        // transient WS / HTTP outage doesn't surface as
                        // an unhandled error via the relay - the failure
                        // branch below preserves the previously-fetched
                        // geometry.
                        Console.WriteLine(
                            $"[active-route] geometry fetch failed: {ex.GetType().Name}: {ex.Message}");
                    }
                    if (geometry is not null)
                    {
                        if (refetchSameRoute) await ClearActiveOverlayAsync();
                        _activeRouteCoords = geometry.Coords;
                        _activeRoutePointLabels = RoutePointLabels.Build(geometry.PointMeta, geometry.Coords.Length);
                        _activeRouteDistanceTotal = RouteProgress.TotalDistanceMeters(geometry.Coords);
                        _refetchPending = false;
                    }
                    else
                    {
                        // Failed (transport error above, or the API's null on
                        // a non-success status). A previously-fetched route
                        // stays drawn through the outage, matching the helm's
                        // mental model ("the route I activated is still
                        // there"); a later tick retries.
                        _refetchPending = true;
                        _refetchAfterUtc = UtcNow() + RefetchRetryDelay;
                        skipRedraw = retryOnly;
                    }
                }
                finally
                {
                    _fetchesInFlight--;
                }
            }
            else
            {
                _activeRouteDistanceTotal = null;
                _refetchPending = false;
            }
        }

        // Redraw whenever we have the geometry and at least one
        // signal that tells us which leg we're on. Covers the initial
        // draw (hrefChanged or force), the leg-advance case
        // (nextWpChanged or pointIndexChanged on an unchanged route),
        // and the post-edit refetch (force). The leg index is resolved
        // here (server's pointIndex preferred, lat/lon fallback) so the
        // JS side stays a thin renderer; precedence is unit-tested in
        // RouteProgressTests.
        if (!skipRedraw && _activeRouteCoords is not null && _activeRouteCoords.Length > 0)
        {
            int? legIdx = RouteProgress.ResolveLegIndex(
                currentPointIndex, _activeRouteCoords, nextLat, nextLon);
            if (legIdx is int idx)
            {
                string routeId = string.IsNullOrEmpty(currentHref)
                    ? string.Empty
                    : SignalKUrls.ExtractRouteId(currentHref);
                // Pass the route name through so the active-route popup
                // (Deactivate / Edit / Delete) can show it as a title.
                // Falls back to Data.ActiveRouteName which the SK delta
                // sets, then to availableRoutes if the name hasn't
                // propagated yet, so the popup never reads "Route abc-12"
                // for a route the helm has named.
                string routeName = data.ActiveRouteName
                    ?? availableRoutes.FirstOrDefault(r => r.Id == routeId)?.Name
                    ?? string.Empty;
                double totalNm = (_activeRouteDistanceTotal ?? 0) / Format.MetersPerNm;
                await _routeJs.SetActiveRouteAsync(_activeRouteCoords, idx, routeId, routeName, totalNm,
                    CourseStopPending);
                // The renderer clamps the next index into the route. While
                // a fetch is in flight this geometry is about to be
                // replaced: drawn, but not marked current.
                if (!FetchInFlight) _drawnRouteHref = currentHref;
                _drawnNextIndex = Math.Clamp(idx, 0, _activeRouteCoords.Length - 1);
                await PushWaypointLabelsAsync();
            }
        }

        _lastNextWpLat = nextLat;
        _lastNextWpLon = nextLon;
        _lastActiveRoutePointIndex = currentPointIndex;
    }
}

/// <summary>A waypoint of the active route under a chart press: its 0-based
/// index and the id of the route it belongs to.</summary>
/// <param name="Index">0-based waypoint index in the route geometry.</param>
/// <param name="RouteId">SignalK resource id of the active route.</param>
public readonly record struct PressedWaypoint(int Index, string RouteId);
