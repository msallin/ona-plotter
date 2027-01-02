using OnaPlotter.Engine.Charts;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// What the chart reports to the Map page, which implements it with its
/// own methods. The engine calls them after the frame or event that raised
/// them, never inside it.
/// </summary>
public interface IMapPageCallbacks
{
    // --- The view: camera, gestures, keyboard, context menu (ViewLayer) ---

    /// <summary>The view came to rest (an interaction, an animation or a
    /// resize ended): its bounds, centre and zoom. Longitudes are continuous
    /// across the antimeridian (West 170, East 190), the centre's wrapped to
    /// [-180, 180).</summary>
    void OnMapBoundsChanged(double west, double south, double east, double north,
        double centerLat, double centerLon, double zoom);

    /// <summary>The chart turned follow mode on or off itself: a pan broke
    /// it, or it resumed.</summary>
    Task SetFollowFromMap(bool value);

    /// <summary>Whether the chart will follow the boat again by itself, after
    /// a pan (<c>FollowResume</c>).</summary>
    Task SetFollowWaiting(bool value);

    /// <summary>What the electronic charts do not show of the view, or show
    /// enlarged; <see cref="ChartNotice.None"/> once there is nothing to
    /// say.</summary>
    Task OnChartNotice(ChartNotice notice);

    /// <summary>A long-press or right-click on open chart: the point, where
    /// the menu goes in the map's CSS px (<c>ContextMenuPlacement</c>), the
    /// map's height, and the ground metres per CSS px there (0 when
    /// unknown).</summary>
    Task OnMapContextMenu(double lat, double lon, double px, double py, double mapHeight, double metersPerPixel);

    /// <summary>A tap on open chart: an open context menu closes.</summary>
    void OnDismissContextMenu();

    /// <summary>A bound shortcut key (lower-cased <c>KeyboardEvent.key</c>,
    /// <c>MapKeyboardShortcuts</c>).</summary>
    Task OnKeyShortcut(string key);

    // --- The AIS popup ---

    /// <summary>The popup's COLREGS "?" link: the quick-reference opens.</summary>
    void OnShowColregsHelp();

    /// <summary>The popup's Buddy link: the vessel (its Signal K
    /// <paramref name="context"/>) joins or leaves the buddy list.</summary>
    Task OnToggleBuddy(string context, string? mmsi, string? name, bool currentlyBuddy);

    /// <summary>The popup's Snooze link: the vessel's active alarm is
    /// snoozed.</summary>
    Task OnSnoozeVessel(string context, string? name);

    /// <summary>The popup's Unsnooze link: the vessel's alarms may sound
    /// again.</summary>
    Task OnUnsnoozeVessel(string context, string? name);

    // --- Resource popups: waypoints (the page refuses a MOB's delete and edit) ---

    Task DeleteWaypoint(string id);
    Task NavigateToWaypointById(string id);
    Task WaypointEdit(string id);
    Task WaypointShare(string id);

    // --- Notes ---

    Task DeleteNote(string id);
    Task NavigateToNoteById(string id);
    Task NoteEdit(string id);
    Task NoteShare(string id);

    // --- Regions ---

    Task DeleteRegion(string id);
    Task EditRegion(string id);

    // --- Routes ---

    Task NavigateRouteById(string id);

    /// <summary>A saved route is followed from one of its waypoints on.</summary>
    Task StartRouteAt(PressedSavedWaypoint waypoint);

    /// <summary>The waypoint where the boat would join the saved route
    /// (<c>RouteProgress.JoinIndex</c>); null without a live position, or a
    /// route that can be read.</summary>
    PressedSavedWaypoint? NearestRouteWaypoint(string id);

    /// <summary>Whether the route is stored only as long as it is
    /// followed.</summary>
    bool IsTemporaryRoute(string id);

    /// <summary>Lists the route's points, the active one's or a saved
    /// one's.</summary>
    void ShowRoutePoints(string id);

    /// <summary>How far and how long it is to the active route's waypoint
    /// <paramref name="pointIndex"/>; empty for one passed, or on another
    /// route.</summary>
    PointProgress ProgressTo(string routeId, int pointIndex);

    /// <summary>Deletes a route that is not followed.</summary>
    /// <param name="id">The route's id.</param>
    /// <param name="isTemporary">The helm was asked about a route that is stored
    /// only as long as it is followed; one that is kept by now stays.</param>
    Task DeleteRouteById(string id, bool isTemporary);
    Task EditRouteById(string id);
    Task StopRouteNavigation();

    /// <summary>The active route's waypoint <paramref name="pointIndex"/>
    /// becomes the next (with the page's confirm).</summary>
    Task JumpToRouteWaypoint(string routeId, int pointIndex);
}
