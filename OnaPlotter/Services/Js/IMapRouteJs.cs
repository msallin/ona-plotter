namespace OnaPlotter.Services.Js;

/// <summary>
/// Typed C# wrapper over the leafletInterop.js route + active-route
/// surface. Covers the saved-route polylines (update / remove) and the
/// active-course overlay (set / clear / dim-while-stopping / hide
/// during edit / live ETA push). Same JSDisconnected / ObjectDisposed
/// swallow as the other Map* JS wrappers so call sites stop
/// re-implementing the dance.
/// </summary>
public interface IMapRouteJs
{
    /// <summary>Draws a saved route as a polyline, or changes the one drawn
    /// under this id: an open popup stays open and shows the route as it is
    /// now, and the waypoint dots are rebuilt.</summary>
    /// <param name="id">The route's id.</param>
    /// <param name="name">Its name, if it has one.</param>
    /// <param name="coords">Its points, <c>[lat, lon]</c> each.</param>
    /// <param name="totalNm">Its length for the popup's
    /// "<c>N WP &middot; X.X nm</c>" line, worked out here
    /// (<c>RouteProgress.TotalDistanceMeters</c>) so that JS need not.</param>
    /// <param name="pointLabels">Parallel to <paramref name="coords"/>: the
    /// text in each waypoint dot's tooltip next to the route name and number
    /// (see <c>RoutePointLabels</c>); null when no point has one.</param>
    Task UpdateRouteAsync(string id, string? name, double[][] coords, double totalNm, string?[]? pointLabels = null);

    /// <summary>Remove a previously-added saved-route polyline.</summary>
    Task RemoveRouteAsync(string id);

    /// <summary>Render the active course overlay - the leg polyline +
    /// pulsing next-WP marker. <paramref name="wpIndex"/> is the
    /// 0-based index of the leg currently being navigated; the JS side
    /// dims earlier legs as "passed". <paramref name="totalNm"/> is the
    /// route length shown in the tap-the-line popup. <paramref name="stopping"/>
    /// draws it dimmed for a pending Stop Navigation.</summary>
    Task SetActiveRouteAsync(double[][] coords, int wpIndex, string routeId, string routeName, double totalNm,
        bool stopping);

    /// <summary>Clear the active course overlay (used on
    /// deactivation, edit-end, page dispose). Drops the waypoint
    /// forecast labels too.</summary>
    Task ClearActiveRouteAsync();

    /// <summary>Forecast text per waypoint of the active route, indexed
    /// like its coordinates (null for none), appended to the waypoint
    /// tooltips: the full text on hover, the short one on the next
    /// waypoint's always-visible label. Kept across redraws of the same
    /// route.</summary>
    Task SetActiveRouteWaypointLabelsAsync(OnaPlotter.Utilities.RouteWaypointLabel?[] labels);

    /// <summary>Hide / show the active-route overlay without dropping
    /// state. Used during in-place route edit so the edit polyline
    /// doesn't double-draw with the active overlay.</summary>
    Task SetActiveOverlayHiddenAsync(bool hidden);

    /// <summary>Dim the drawn active route while a Stop Navigation
    /// request is in flight; restored by passing <c>false</c> when the
    /// SK delta confirms (or the watchdog times out). The course line's
    /// dim rides on the frame (<c>FrameCourseLine.Stopping</c>).</summary>
    Task SetActiveRouteStoppingAsync(bool stopping);

    /// <summary>Clear the next-leg course-line overlay (the bearing /
    /// XTE tick to the next waypoint). Drawn by <c>applyFrame</c>;
    /// cleared explicitly on deactivation / dispose.</summary>
    Task ClearCourseLineAsync();
}
