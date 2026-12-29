using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Draws the active route as the course changes: it decides when to read its
/// points (<see cref="ActiveRouteGeometry"/>), to hide and restore its saved
/// line (<see cref="SavedRouteHiding"/>) and to send the labels of its
/// waypoints (<see cref="WaypointLabels"/>), and leaves the chart alone when
/// nothing has changed. A Stop Navigation belongs to
/// <see cref="StopNavigationFlow"/>; while one is in progress the route is
/// drawn dimmed and no waypoint of it can be picked.
///
/// Lifecycle: the page constructs it once the chart engine has opened,
/// forwards <see cref="SyncAsync"/> from <c>HandleDataChanged</c>, and
/// calls <see cref="Redraw"/> when an edit of the active route ends.
/// It has no teardown: once the page has marked the map disposed, the
/// chart takes its calls silently.
///
/// Threading: Blazor WASM is single-threaded; all public methods run
/// on the renderer's synchronisation context, so the mutable fields
/// don't need locks.
/// </summary>
/// <param name="map">The chart.</param>
/// <param name="routeApi">The server's routes.</param>
/// <param name="isCourseStopping">Whether a Stop Navigation is in
/// progress.</param>
/// <param name="onRestoreSavedRoute">Draws the saved line of a former active
/// route again, by its id. Only called for a route that is switched on; it is
/// tried again when it throws.</param>
/// <param name="onRouteMissing">Called once when the active route turns out not
/// to be on the server (deleted while followed) or to have points that cannot
/// be read: it is no longer drawn, though its course goes on.</param>
/// <param name="time">Clock of the retries.</param>
/// <param name="logger">Gets what failed and is tried again.</param>
public sealed class ActiveRouteController(
    IMapLayerSource map,
    IRouteApi routeApi,
    Func<bool> isCourseStopping,
    Action<string> onRestoreSavedRoute,
    Action onRouteMissing,
    TimeProvider time,
    ILogger<ActiveRouteController> logger)
{
    private readonly ActiveRouteGeometry _geometry = new(routeApi, time, onRouteMissing, logger);
    private readonly SavedRouteHiding _savedLine = new(map, onRestoreSavedRoute, time, logger);
    private readonly WaypointLabels _labels = new(map);

    // The leg last drawn.
    private double? _lastNextWpLat;
    private double? _lastNextWpLon;
    private int? _lastActiveRoutePointIndex;
    // What the chart shows; null while no overlay is drawn. The course moves
    // on with the delta, the drawing only once SyncAsync has caught up.
    private Drawing? _drawn;
    // Number of the latest route change or refetch. SyncAsync is not
    // serialised: a later one can run while an earlier one fetches, and the
    // earlier one then ends without touching the chart, or a route stopped
    // or switched during its fetch would be drawn as the active one.
    private int _change;
    // A call to the chart failed while a change was applied: the next sync
    // applies the route again.
    private bool _resyncDue;
    // Clearing the chart failed: it may show a former route, geometry or
    // labels. The next sync clears it again before it draws.
    private bool _clearDue;
    // The chart may not show the geometry and leg held: the next sync draws
    // them even when nothing in the course moved.
    private bool _redrawDue;

    /// <summary>The overlay as last drawn.</summary>
    /// <param name="Points">The points drawn, with the leg they are on.</param>
    /// <param name="WpIndex">The next waypoint as the server counts it: it may
    /// lie past the end, the chart clamps it.</param>
    /// <param name="Name">The route's name, empty when it is not
    /// known.</param>
    /// <param name="IsCurrent">False once the points are known, or suspected,
    /// not to be the route's any more: no press resolves on it.</param>
    private sealed record Drawing(RoutePoints Points, int WpIndex, string Name, bool IsCurrent);

    /// <summary>Visible state for the page: id of the route whose REGULAR
    /// polyline is currently hidden because it's also the active route.
    /// Null when no suppression is in effect.
    /// Read by the page's route-edit panel binding (an in-place edit of
    /// the active route is detected by id-match).</summary>
    public string? ActiveRouteRegularSuppressed => _savedLine.HiddenId;

    /// <summary>True when the saved polyline of route <paramref name="id"/>
    /// stays off the chart because the active overlay draws that route.
    /// Only for the route active now: <see cref="ActiveRouteRegularSuppressed"/>
    /// is still the former one after a switch whose chart call failed.</summary>
    public bool SuppressesSavedRoute(string id) =>
        _savedLine.HiddenId == id && id == _geometry.RouteId;

    /// <summary>Total leg-by-leg distance (metres) of the active route's
    /// geometry, worked out once when the geometry lands. Read by the HUD
    /// card so it can show "passed / total nm" instead of just the SK
    /// course payload's remaining-only value. Null when no active route
    /// or before the fetch completes.</summary>
    public double? ActiveRouteDistanceTotal => _geometry.Points?.Along[^1];

    /// <summary>
    /// The active-route waypoint a long-press / right-click at
    /// (<paramref name="lat"/>, <paramref name="lon"/>) landed on, for the
    /// chart menu's rows, with the id of the route it
    /// belongs to. Null when no route overlay is drawn for
    /// <paramref name="data"/>'s active route (none active, a Navigate-Here
    /// course, fetch not landed, no leg known yet, or the course switched
    /// and the drawing is still the previous route's), while the drawing is
    /// known to be stale (a refetch of the same route failed and is due
    /// again), while a Stop Navigation is pending
    /// (re-routing a course the server is clearing could revive it), or when
    /// nothing is in reach.
    /// </summary>
    /// <param name="data">Current course state.</param>
    /// <param name="lat">Latitude of the press.</param>
    /// <param name="lon">Longitude of the press.</param>
    /// <param name="metersPerPixel">Map scale at the press point.</param>
    public PressedWaypoint? ResolvePressedWaypoint(NavigationData data, double lat, double lon, double metersPerPixel) =>
        // By the waypoint drawn as the marker: what the helm sees.
        !isCourseStopping() && DrawnPoints(data) is { } points
            && RouteWaypointHit.Resolve(points.Coords, points.Next, lat, lon, metersPerPixel) is { } hit
            ? new(points, hit.Index)
            : null;

    /// <summary>The points of the route drawn, with the leg it is drawn on.
    /// Null when that is not <paramref name="data"/>'s active route, or known
    /// to be stale. The same object until the route is drawn again.</summary>
    /// <param name="data">Current course state.</param>
    public RoutePoints? DrawnPoints(NavigationData data) =>
        _drawn is { IsCurrent: true } drawn && _geometry.IsOf(data) ? drawn.Points : null;

    /// <summary>
    /// Sets the per-waypoint forecast for the route at
    /// <paramref name="href"/>, planned for the direction
    /// <paramref name="reverse"/> (empty <paramref name="legs"/> to remove
    /// it, e.g. when the helm switched the labels off). Labels reach the
    /// chart once that route's geometry is drawn, and only when they
    /// differ from what it shows.
    /// </summary>
    public void SetWaypointForecast(string? href, bool reverse, IReadOnlyList<RouteLegForecast> legs)
    {
        _labels.SetForecast(href, reverse, legs);
        PushWaypointLabels();
    }

    private void PushWaypointLabels()
    {
        if (_geometry.Points is not { } points) return;
        try
        {
            _labels.Push(_geometry.Href, points);
        }
        catch
        {
            _redrawDue = true;
            throw;
        }
    }

    /// <summary>Forgets what was drawn of the active route.</summary>
    private void ForgetDrawing()
    {
        _drawn = null;
        _labels.Forget();
    }

    /// <summary>No press resolves on what is drawn until it is drawn
    /// anew.</summary>
    private void MarkOutdated() => _drawn = _drawn is { } drawn ? drawn with { IsCurrent = false } : null;

    /// <summary>The helm turned round on the active route. What is drawn of it
    /// is cleared by the draw that follows.</summary>
    private void TurnRoute()
    {
        _geometry.Turn();
        if (_geometry.Points is null) return;
        MarkOutdated();
        _clearDue = true;
    }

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
        if (id != _geometry.RouteId) return;
        _change++;   // A sync on its way has the former points.
        _geometry.KeepChanged(route);
        MarkOutdated();
        _resyncDue = true;
    }

    /// <summary>Removes the drawn active route (polyline, next-waypoint
    /// marker, course line and its labels) from the chart.</summary>
    private void ClearActiveOverlay()
    {
        _clearDue = false;
        _labels.Forget();
        try
        {
            map.Layers.Routes.ClearActiveRoute();
            map.Layers.OwnShip.ClearCourseLine();
        }
        catch
        {
            _clearDue = true;
            throw;
        }
    }

    /// <summary>
    /// Draws the overlay again as it stands: while the helm edits the active
    /// route the page hides its overlay and the chart drops what is drawn, so
    /// the page calls this once the edit has ended and the overlay shows
    /// again. Sends the overlay on its next-waypoint index, dimmed while a
    /// Stop Navigation is pending, and its waypoint labels, from what the
    /// last draw left here (no fetch). Without a drawn overlay (geometry
    /// being fetched, no leg known yet) the labels are forgotten, so the
    /// draw that follows sends them. When it throws, the next sync makes up
    /// for it.
    /// </summary>
    public void Redraw()
    {
        if (_drawn is not { } drawn)
        {
            _labels.Forget();
            return;
        }
        try
        {
            Send(drawn);
            _labels.Resend();
        }
        catch
        {
            _redrawDue = true;
            _labels.Distrust();
            throw;
        }
    }

    private void Send(Drawing drawing) =>
        map.Layers.Routes.SetActiveRoute(drawing.Points.Coords, drawing.WpIndex, drawing.Points.RouteId, drawing.Name,
            drawing.Points.Along[^1], isCourseStopping());

    /// <summary>
    /// Per-tick sync: detects href / next-WP / pointIndex diffs against
    /// the last-pushed state, takes the geometry on activation from
    /// <paramref name="availableRoutes"/> or else fetches it, redraws on leg
    /// advance, and suppresses the saved-route polyline duplicate.
    /// </summary>
    /// <param name="availableRoutes">The routes the store has.</param>
    /// <param name="force">When true, fetches the geometry anew, also with
    /// the href unchanged; a change kept for the next sync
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

        bool routeChanged = data.ActiveRouteHref != _geometry.Href;
        bool turned = (data.ActiveRouteReverse ?? false) != _geometry.Reverse;
        bool retryDue = _geometry.IsRetryDue;
        // A forced refetch does not take back a change not drawn yet: the
        // server may not answer, and a removed route would stay.
        if (changed is not null) _geometry.KeepChanged(changed);
        else if (routeChanged) _geometry.LookUp(data.ActiveRouteHref, force ? [] : availableRoutes);
        bool applyDue = force || changed is not null || routeChanged || _resyncDue;
        if (!applyDue && !retryDue && !turned && !_redrawDue && !_clearDue && !IsLegChanged(data))
        {
            _savedLine.RestoreDue(_geometry.RouteId, enabledRoutes);
            return;
        }
        if (turned) TurnRoute();

        if (applyDue || retryDue)
        {
            int change = ++_change;
            bool replaces = !routeChanged && _geometry.Points is not null;
            bool fetched;
            try
            {
                fetched = await ApplyRouteAsync(change, data.ActiveRouteHref, enabledRoutes);
            }
            catch
            {
                _resyncDue = true;
                throw;
            }
            if (change != _change) return;
            // A retry that failed again changed nothing, and redrawing the
            // same geometry would make the route blink on every retry.
            if (!fetched && !applyDue && !_redrawDue && !_clearDue && !IsLegChanged(data)) return;
            _redrawDue = true;
            // The replaced geometry of a route that stayed active.
            if (fetched && replaces) ClearActiveOverlay();
        }
        Draw(data, availableRoutes);
    }

    /// <summary>
    /// Takes over the route at <paramref name="href"/> (null: none) as the
    /// active one and reads its geometry. It ends early, with nothing left
    /// to do, once a later change runs: that one does all of this again.
    /// </summary>
    /// <param name="change">This change's number.</param>
    /// <param name="href">Href of the active route.</param>
    /// <param name="enabledRoutes">Ids of the saved routes shown.</param>
    /// <returns>True when the geometry held is new.</returns>
    private async Task<bool> ApplyRouteAsync(int change, string? href, IReadOnlySet<string> enabledRoutes)
    {
        bool routeChanged = href != _geometry.Href;
        bool mayShowFormer = _clearDue || (routeChanged && _geometry.Href is not null);
        // The saved polyline of the active route may be on the chart.
        bool hideSaved = routeChanged || _resyncDue;
        _resyncDue = false;
        _geometry.Take(href);
        // Refetching the route already active: what is drawn stays until the
        // replacement geometry has arrived, so a failed fetch doesn't leave
        // the helm with no route on the chart. A route change or deactivation
        // clears straight away: the old drawing is the wrong route.
        if (routeChanged) ForgetDrawing();
        else MarkOutdated();
        // Geometry still held is of this route: what is drawn of it stays
        // through the fetch, and the draw makes up for a failed clear.
        if (mayShowFormer && _geometry.Points is null) ClearActiveOverlay();

        string? newActiveId = _geometry.RouteId;
        // Hide the bottom-centre range-scale chip while a route
        // is active; the route HUD card occupies the same vertical
        // slot. Restored when the route deactivates.
        map.Layers.View.SetRangeScaleCovered(RangeScaleCover.RouteCard, newActiveId is not null);

        _savedLine.Release(newActiveId);
        _savedLine.RestoreDue(newActiveId, enabledRoutes);
        if (newActiveId is null) return false;
        if (hideSaved) _savedLine.Hide(newActiveId, enabledRoutes);

        var answer = await _geometry.ReadAsync();
        if (change != _change) return false;
        bool held = _geometry.Points is not null;
        bool isNew = _geometry.Adopt(answer);
        bool isLost = held && _geometry.Points is null;
        if (isNew || isLost) ForgetDrawing();
        if (isLost) ClearActiveOverlay();
        return isNew;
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
    private void Draw(NavigationData data, IReadOnlyList<SignalkRoute> availableRoutes)
    {
        // The course moved to another route, or turned round, while this sync
        // fetched: the leg is not of the geometry held. The next sync takes
        // the change over, or draws if the course is back by then.
        if (!_geometry.IsOf(data))
        {
            _redrawDue = true;
            return;
        }
        if (_clearDue)
        {
            _drawn = null;
            ClearActiveOverlay();
        }
        _redrawDue = false;
        _lastNextWpLat = data.CourseNextPointLatitude;
        _lastNextWpLon = data.CourseNextPointLongitude;
        _lastActiveRoutePointIndex = data.ActiveRoutePointIndex;
        if (_geometry.Points is not { Coords: var coords } points) return;
        if (RouteProgress.ResolveLegIndex(_lastActiveRoutePointIndex, coords, _lastNextWpLat, _lastNextWpLon)
            is not int idx)
        {
            // The leg last drawn stays, but not labels it no longer has.
            if (ReferenceEquals(_drawn?.Points.Coords, coords)) PushWaypointLabels();
            return;
        }

        // Pass the route name through so the active-route popup
        // (Deactivate / Edit / Delete) can show it as a title.
        // Falls back to Data.ActiveRouteName which the SK delta
        // sets, then to availableRoutes if the name hasn't
        // propagated yet, so the popup never reads "Route abc-12"
        // for a route the helm has named.
        string routeName = data.ActiveRouteName
            ?? availableRoutes.FirstOrDefault(r => r.Id == points.RouteId)?.Name
            ?? string.Empty;
        // Geometry about to be replaced is drawn, but not marked current.
        _drawn = new(points with { Next = Math.Clamp(idx, 0, coords.Length - 1) }, idx, routeName, _geometry.IsCurrent);
        try
        {
            Send(_drawn);
            PushWaypointLabels();
        }
        catch
        {
            _redrawDue = true;
            // No press resolves on a leg that may not show.
            MarkOutdated();
            throw;
        }
    }
}

/// <summary>A waypoint of the active route the helm picked on the
/// chart.</summary>
/// <param name="Route">The route as it was drawn: in another version of it the
/// number is another place.</param>
/// <param name="Index">0-based waypoint index in the direction of travel.</param>
public readonly record struct PressedWaypoint(RoutePoints Route, int Index)
{
    /// <summary>It is the waypoint the boat heads for.</summary>
    public bool IsNext => Index == Route.Next;
}
