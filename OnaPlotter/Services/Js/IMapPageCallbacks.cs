namespace OnaPlotter.Services.Js;

/// <summary>
/// The chart page's callbacks for an engine that runs in .NET (the GL
/// chart): the Map page's <c>[JSInvokable]</c> methods, which the Leaflet
/// chart calls through its <c>DotNetObjectReference</c>, with the same
/// names, signatures and meaning. The page implements each with that
/// method itself (<c>Map.EngineCallbacks.razor.cs</c>), so both engines
/// reach one body. The engine calls them after the frame or event that
/// raised them, never inside it.
/// <para>It is the page's whole <c>[JSInvokable]</c> set
/// (<c>MapPageCallbacksTests</c> pins both directions). The GL view calls
/// the view's; the AIS popup and resource actions are the GL popups'; the
/// visibility pair is the page's own listener's.</para>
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

    /// <summary>The chart turned follow mode on or off itself (a pan broke
    /// it).</summary>
    Task SetFollowFromJs(bool value);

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

    // --- The tab's visibility ---
    // The page's own listener (visibility.js) raises these on every
    // engine, and no GL layer calls them: the GL radar follows the tab
    // through its own IPageVisibility.

    /// <summary>The tab went hidden.</summary>
    void OnPageHidden();

    /// <summary>The tab became visible.</summary>
    void OnPageVisible();

    // --- Resource popups: waypoints (the page refuses a MOB's delete and edit) ---

    Task DeleteWaypoint(string id);
    Task WaypointFocus(string id);
    Task WaypointGoTo(string id);
    Task WaypointEdit(string id);
    Task WaypointShare(string id);

    // --- Notes ---

    Task DeleteNote(string id);
    Task NoteGoTo(string id);
    Task NoteEdit(string id);
    Task NoteShare(string id);

    // --- Regions ---

    Task DeleteRegion(string id);
    Task EditRegion(string id);

    // --- Routes ---

    Task ActivateRouteById(string id);
    Task DeleteRouteById(string id);
    Task EditRouteById(string id);
    Task DeactivateActiveRoute();

    /// <summary>The active route's waypoint <paramref name="pointIndex"/>
    /// becomes the next (with the page's confirm).</summary>
    Task JumpToRouteWaypoint(string routeId, int pointIndex);
}
