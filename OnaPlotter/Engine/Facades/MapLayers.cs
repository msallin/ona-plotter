using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Layers.Regions;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Engine.Render;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

// The chart page's features on the engine, one contract per feature. Bringing
// a feature to the chart is an implementation of its contract and one line of
// MapSession's wiring.

/// <summary>A layer whose labels name a length, a distance or a speed.</summary>
public interface IShowsUnits
{
    /// <summary>The helm's units, of what is on the chart already
    /// too.</summary>
    void SetUnits(UnitSystem units);
}

/// <summary>Camera, follow, orientation, the keyboard and the range
/// scale.</summary>
public interface IViewLayer : IShowsUnits
{
    /// <summary>Set the map orientation. North up is the default; the
    /// other two rotate the chart so the boat icon stays pointing up.</summary>
    void SetMapOrientation(OrientationMode mode);

    /// <summary>Toggle follow-boat mode. When on, every position
    /// update re-centres the chart on own boat. Off as the helm's choice, it
    /// stays off.</summary>
    void SetFollow(bool follow);

    /// <summary>Stops following to show something else the helm asked for:
    /// unlike <see cref="SetFollow"/> false, the helm's next pan may bring the
    /// boat back (<see cref="SetFollowResume"/>).</summary>
    void LetGoOfBoat();

    /// <summary>How much further ahead than astern a followed boat sees: the
    /// part of the free chart it is moved astern from the middle, 0 for
    /// none (<see cref="LookAhead"/>).</summary>
    void SetFollowLookAhead(double fraction);

    /// <summary>How long after a pan of the helm's own the chart follows the
    /// boat again; zero for never (<see cref="Layers.FollowResume"/>).</summary>
    void SetFollowResume(TimeSpan delay);

    /// <summary>Whether the helm works on the chart (an edit, a measurement)
    /// or has a menu or a dialog open: the chart does not move by itself
    /// meanwhile, but for the boat it follows.</summary>
    void SetHelmBusy(bool busy);

    /// <summary>Where the page's HUD lies over the chart
    /// (<see cref="HudLayout.Boxes"/>): a followed boat keeps clear of it
    /// (<see cref="HudBoxes"/>).</summary>
    void SetHudBoxes(double[] boxes);

    /// <summary>One-shot pan to the given lat/lon at the current zoom
    /// level. Distinct from <see cref="SetFollow"/>, which
    /// continuously re-centres.</summary>
    void PanTo(double lat, double lon);

    /// <summary>Shows the boat's first position at <paramref name="zoom"/>,
    /// at once, unless the view was moved since the map opened: the helm, or
    /// a link the page followed, has then chosen what to look at. Follow
    /// stays as it is, and so does a waiting one.</summary>
    void ShowFirstFix(double lat, double lon, double zoom);

    /// <summary>Shows the boat, zoomed in to level 13 at least.
    /// Follow stays as it is.</summary>
    void ZoomToBoat();

    /// <summary>One zoom step (the map's zoom delta, half a level) in or
    /// out. Keyboard +/-.</summary>
    void ZoomByStep(bool zoomIn);

    /// <summary>Zoom in or out by <paramref name="levels"/> whole zoom
    /// levels. Topbar +/- buttons.</summary>
    void ZoomByLevels(bool zoomIn, double levels);

    /// <summary>Pan + zoom to fit the given bounding box, in the part of the
    /// chart <paramref name="insets"/> leaves
    /// (<see cref="HudLayout.FreeAreaAsync"/>). Used by the FocusRoute deep
    /// link and "Fit track".</summary>
    void FitBounds(double minLat, double minLon, double maxLat, double maxLon, FitInsets insets);

    /// <summary>Fly to a place-search result and drop the search pin
    /// there, replacing any previous pin. A null
    /// <paramref name="zoom"/> keeps the current zoom but lifts it to at
    /// least 12.</summary>
    void FlyToSearchResult(double lat, double lon, double? zoom);

    /// <summary>Remove the search pin; a no-op when none is drawn.</summary>
    void ClearSearchPin();

    /// <summary>Send <paramref name="keys"/> (lower-cased KeyboardEvent.key
    /// values) to <see cref="IMapPageCallbacks.OnKeyShortcut"/>; every other
    /// key but the arrows stays with the browser. Done once the listener is
    /// attached; one that fails to attach is logged.</summary>
    Task EnableKeyboardShortcutsAsync(string[] keys);

    /// <summary>The current map centre. Null
    /// when the chart has torn down or hasn't initialised yet; callers fall
    /// back to the previous target. Used by the FAB menu's "Create at map
    /// centre" actions to seed the same target fields the long-press
    /// context-menu handlers already write.</summary>
    (double Lat, double Lon)? GetMapCenter();

    /// <summary>Says whether <paramref name="card"/> sits in the slot of the
    /// bottom-centre range scale, which shows while none does.</summary>
    void SetRangeScaleCovered(RangeScaleCover card, bool covered);
}

/// <summary>The cards that take the place of the range scale.</summary>
[Flags]
public enum RangeScaleCover
{
    None = 0,
    /// <summary>The card of the active route.</summary>
    RouteCard = 1,
    /// <summary>The time of the forecasts on the chart.</summary>
    ForecastBar = 2,
}

/// <summary>The own boat and its lines: the per-tick frame (position,
/// course line, current arrow, laylines), the COG vector, the distance
/// rings and the own-boat popup's identity.</summary>
public interface IOwnShipLayer : IShowsUnits
{
    /// <summary>Push a per-tick frame snapshot (position, track
    /// segment, course line, current arrow, laylines).</summary>
    void ApplyFrame(FramePayload frame);

    /// <summary>Master gate for own-ship informational lines (COG
    /// vector + tip + label, tidal current arrow). Set
    /// false to declutter the chart; the chart tears the existing
    /// lines down immediately so the helm sees the change without
    /// waiting for the next frame.</summary>
    void SetShipLinesVisible(bool enabled);

    /// <summary>Push the helm-configured distance-rings config to the
    /// chart layer. Rings are concentric grey circles on own boat at
    /// <c>baseNm × {1..count}</c>; pure visual scaffolding with no
    /// alarm semantics. Separate from the radar range rings (which
    /// live on the radar overlay and scale with the radar's current
    /// range) - distance rings stay fixed at the helm's chosen radii
    /// and render even without a radar source. The chart redraws
    /// on the next tick.</summary>
    void SetDistanceRings(bool enabled, double baseNm, int count);

    /// <summary>How far ahead the own boat's COG vector reaches. The
    /// targets have their own reach (<see cref="AisUpdatePayload"/>), so
    /// the helm can shorten theirs in busy harbours.</summary>
    void SetCogVectorMinutes(double minutes);

    /// <summary>Clears the next-leg course line (the bearing to
    /// the next waypoint), which <see cref="ApplyFrame"/> draws.</summary>
    void ClearCourseLine();

    /// <summary>The own vessel's MMSI, once the SignalK hello resolves it:
    /// the own boat's popup fetches the country flag with it, from the
    /// endpoint the AIS markers use.</summary>
    void SetOwnMmsi(string mmsi);

    /// <summary>The own vessel's VHF callsign, for the own boat's popup: the
    /// helm reads MMSI and callsign onto the VHF in distress without leaving
    /// the chart.</summary>
    void SetOwnCallsign(string callsign);
}

/// <summary>The speed-coloured own track and the server track.</summary>
public interface ITrackLayer
{
    /// <summary>Seed the speed-coloured own-track polyline from pre-bucketed
    /// runs. Each run is one polyline with a single speed-bucket colour;
    /// adjacent runs share a bridge coord so the boundary is continuous. <see cref="TrackPolylineGrouping"/>
    /// makes them. Pass an empty array to
    /// clear the layer.</summary>
    void SetColoredTrack(TrackPolylineRun[] runs);

    /// <summary>Render the server-fetched track history as a
    /// SOG-coloured polyline (same speed-bucket grouping as the
    /// own-track layer above). Each entry is <c>[lat, lon, bucket]</c>
    /// where <c>bucket</c> is the speed bucket
    /// (<see cref="SpeedBuckets.Bucket"/>), 0 for a point without a speed.
    /// <paramref name="clipToBounds"/> tells the chart to re-clip
    /// to the map viewport on pan / zoom without a re-fetch.</summary>
    void SetServerTrack(double[][] coords, bool clipToBounds);

    /// <summary>Toggle the clip to the viewport without a re-fetch: the
    /// chart holds the whole track it was given.</summary>
    void SetServerTrackClipToBounds(bool enabled);

    /// <summary>Drop the server-track polyline entirely.</summary>
    void ClearServerTrack();
}

/// <summary>AIS targets, their labels, harbor mode and their popups'
/// flag images.</summary>
public interface IAisLayer
{
    /// <summary>Takes an AIS update (full snapshot or versioned delta,
    /// see <see cref="AisUpdatePayload"/>).
    /// Returns false when the layer refused it (it doesn't hold the
    /// delta's base), in which case the caller must resend a full
    /// snapshot.</summary>
    bool UpdateAisTargets(AisUpdatePayload update);

    /// <summary>Shows or hides the AIS vessel name labels, the helm's
    /// lasting preference. Harbor mode hides labels on its own; a label
    /// shows when both let it.</summary>
    void SetAisLabelsVisible(bool visible);

    /// <summary>Hides the name labels that yield to the declutter while
    /// Harbor mode is on (the AtoN and marine POI names too); labels that
    /// always show stay. Moored vessels and the local CPA band are left out
    /// of <see cref="UpdateAisTargets"/>'s payload, not by this call.</summary>
    void SetHarborMode(bool enabled);

    /// <summary>Pan to the AIS marker for the given vessel context and
    /// open its popup. Returns false when the marker isn't on the map
    /// (vessel aged out, AIS filter hid it, etc.) so the caller can
    /// surface a "vessel no longer on the chart" toast.</summary>
    bool FocusVessel(string context);

    /// <summary>Tell the chart where the SignalK server lives so its
    /// origin-bound URLs (flag images) target the configured server rather
    /// than the page origin.</summary>
    void SetSignalKBaseUrl(string url);
}

/// <summary>Aids to navigation.</summary>
public interface IAtonLayer
{
    /// <summary>Draws the AtoN snapshot, each entry a buoy or beacon
    /// symbol.</summary>
    void SetAtons(AtonPayload[] atons);

    /// <summary>Shows or hides the layer. The markers stay, so a re-show
    /// needs no push.</summary>
    void SetAtonsVisible(bool visible);
}

/// <summary>Marine points of interest.</summary>
public interface IMarinePoiLayer
{
    /// <summary>Draws the snapshot, filtered to the view and the enabled
    /// categories. The layer diffs by id and adds, moves and removes
    /// markers accordingly.</summary>
    void SetMarinePois(MarinePoiPayload[] pois);

    /// <summary>Shows or hides the layer. The markers stay, so a re-show
    /// needs no fetch.</summary>
    void SetMarinePoisVisible(bool visible);
}

/// <summary>What a shade of an electronic chart stands for.</summary>
public enum DepthShadeKind
{
    /// <summary>What dries.</summary>
    Dries,
    /// <summary>Water from <see cref="DepthShade.FromM"/> deep.</summary>
    Depth,
    Unsurveyed,
}

/// <summary>A shade of the depths of an electronic chart, as the chart shows it.</summary>
/// <param name="Kind">What it stands for.</param>
/// <param name="FromM">The least depth of it in metres; null unless <paramref name="Kind"/>
/// is <see cref="DepthShadeKind.Depth"/>. The step from 0 is also water of unknown depth.</param>
/// <param name="Color">The CSS colour it has on the screen, the chart filter and night mode applied.</param>
public readonly record struct DepthShade(DepthShadeKind Kind, double? FromM, string Color);

/// <summary>Chart tile layers, their order and filter.</summary>
public interface IChartLayers : IShowsUnits
{
    /// <summary>The shades, from what dries to the deepest and then what is unsurveyed, while
    /// an electronic chart is on; else empty. The same list until one of them changes, so
    /// that a page may read it at each render.</summary>
    IReadOnlyList<DepthShade> DepthShades { get; }

    /// <summary><see cref="DepthShades"/> came or went: an electronic chart was
    /// added, or the last one is off the chart, which for a removal is a later
    /// frame than the call. Not raised for a change of their colours.</summary>
    event Action? DepthShadesChanged;

    /// <summary>How far the chart filter goes on the base charts, in the
    /// chart's theme; <see cref="DepthShadesChanged"/> also tells of a chart
    /// that changed it.</summary>
    ChartFilterLimits BaseFilterLimits { get; }

    /// <summary>The look the chart is drawn in.</summary>
    ChartThemeKind Look { get; }

    /// <summary>Adds a chart of tiles.</summary>
    void AddChartLayer(ChartSource source);

    /// <summary>Removes a chart. With <paramref name="coveredBy"/>, the id of
    /// the chart that takes its place (added before or after this call), it
    /// stays drawn until that one covers the view.</summary>
    void RemoveChartLayer(string id, string? coveredBy = null);

    /// <summary>Push the chart-stack draw order, the helm's order in the
    /// charts panel.</summary>
    void SetChartLayerOrder(string[] orderedIds);

    /// <summary>Sets the contrast, saturation and brightness of every chart;
    /// a chart added later takes them too.</summary>
    void SetChartFilter(ChartFilter filter);
}

/// <summary>One symbol of a flow over the chart.</summary>
/// <param name="Lat">Its position, decimal degrees.</param>
/// <param name="Lon">See <paramref name="Lat"/>.</param>
/// <param name="SpeedMs">How fast it flows.</param>
/// <param name="DirectionRad">Its direction from true north, in the convention
/// of its kind: a wind comes FROM it, a current goes TO it. NaN when it is not known.</param>
public readonly record struct FlowSymbol(double Lat, double Lon, float SpeedMs, float DirectionRad);

/// <summary>A forecast flow drawn as a symbol at each of a number of
/// positions.</summary>
public interface IFlowLayer
{
    /// <summary>Draws these symbols in place of the ones before. The list is
    /// read during the call only, so the caller may fill it anew for the next
    /// one. A symbol without a finite position or speed is left out.</summary>
    void Set(IReadOnlyList<FlowSymbol> symbols);

    /// <summary>Takes every symbol off the chart.</summary>
    void Clear();
}

/// <summary>The current: a <see cref="FlowSymbol.DirectionRad"/> is where the
/// water goes TO, and its drift is written beside the arrow.</summary>
public interface ICurrentLayer : IFlowLayer, IShowsUnits;

/// <summary>One picture of the rain.</summary>
/// <param name="TileUrl">The address of its tiles, which is this picture's
/// alone: its tiles never change.</param>
/// <param name="TimeUtc">When it rained like this.</param>
public sealed record WeatherFrame(string TileUrl, DateTime TimeUtc);

/// <summary>The weather radar tiles.</summary>
public interface IWeatherLayer
{
    /// <summary>Shows this picture at the given opacity (0..1). While
    /// another one is drawn, that one stays until this one has loaded.</summary>
    void SetWeatherOverlay(WeatherFrame frame, double opacity);

    /// <summary>The picture on the chart; null while there is none. One that
    /// is still loading behind it does not count.</summary>
    WeatherFrame? Drawn { get; }

    /// <summary>Whether <see cref="Drawn"/> covers the view as it is. While
    /// it does not, as during a pan to where no tile is yet, a part without
    /// rain may be one that is not there.</summary>
    bool DrawnInFull { get; }

    /// <summary>Another picture took over, or the one drawn is there in full
    /// (again). Not raised when it no longer is, as most pans load at once,
    /// nor for a call that shows the first one or clears.</summary>
    event Action? DrawnChanged;

    /// <summary>Live-update opacity of the active weather overlay
    /// without a full layer rebuild. Slider drag tick path.</summary>
    void SetWeatherOverlayOpacity(double opacity);

    /// <summary>Drop the weather overlay layer entirely.</summary>
    void ClearWeatherOverlay();
}

/// <summary>Waypoint pins, MOB pins included.</summary>
public interface IWaypointLayer : IShowsUnits
{
    /// <summary>Draws a waypoint pin, or replaces the one drawn under this
    /// id. One without a finite position is not drawn.</summary>
    /// <param name="id">The waypoint's id.</param>
    /// <param name="lat">Latitude, degrees.</param>
    /// <param name="lon">Longitude, degrees.</param>
    /// <param name="name">Its name, if it has one.</param>
    /// <param name="createdAtIso">The popup's "Created" line; null shows a
    /// dash. An active MOB counts its elapsed time from it.</param>
    /// <param name="isMob">Draws the red Man-Overboard pin instead of the
    /// regular one.</param>
    /// <param name="isActive">Whether a MOB pin pulses; a cleared one stays
    /// red and still.</param>
    void AddWaypointMarker(string id, double lat, double lon, string? name, string? createdAtIso, bool isMob,
        bool isActive);

    /// <summary>How an active MOB's label writes its position.</summary>
    void SetPositionFormat(CoordinateFormat format);

    /// <summary>Takes a waypoint pin off.</summary>
    void RemoveWaypointMarker(string id);
}

/// <summary>Notes, region polygons and the new-region circle preview: one
/// owner.</summary>
public interface INotesRegionsLayer
{
    /// <summary>Draws a note marker. <paramref name="createdAtIso"/> is the
    /// popup's "Created" line; null shows a dash.</summary>
    void AddNoteMarker(string id, double lat, double lon, string? title, string? description, string? createdAtIso);

    /// <summary>Takes a note marker off.</summary>
    void RemoveNoteMarker(string id);

    /// <summary>Takes every note marker off, for the helm hides
    /// them.</summary>
    void ClearNotes();

    /// <summary>Opens the popup of a note.</summary>
    void OpenNotePopup(string id);

    /// <summary>Draws a region.</summary>
    void AddRegion(RegionSpec region);

    /// <summary>Takes a region off.</summary>
    void RemoveRegion(string id);

    /// <summary>Takes every region off, for the helm hides them.</summary>
    void ClearRegions();

    /// <summary>Fits the first ring of a drawn region into the part of the
    /// chart <paramref name="insets"/> leaves (<see cref="HudLayout.FreeAreaAsync"/>)
    /// and opens its popup.</summary>
    void FocusRegion(string id, FitInsets insets);

    /// <summary>Draws or moves the circle of the new-region dialog while the
    /// helm sets the radius.</summary>
    void SetCirclePreview(double lat, double lon, double radiusMeters);

    /// <summary>Takes the circle preview off.</summary>
    void ClearCirclePreview();
}

/// <summary>Saved routes and the active route.</summary>
public interface IRouteLayer
{
    /// <summary>Draws a saved route as a polyline, or changes the one drawn
    /// under this id: an open popup stays open and shows the route as it is
    /// now, and the waypoint dots are rebuilt.</summary>
    /// <param name="id">The route's id.</param>
    /// <param name="name">Its name, if it has one.</param>
    /// <param name="coords">Its points, <c>[lat, lon]</c> each.</param>
    /// <param name="totalNm">Its length for the popup's "<c>N WP · X.X
    /// nm</c>" line, worked out here
    /// (<c>RouteProgress.TotalDistanceMeters</c>).</param>
    /// <param name="pointLabels">Parallel to <paramref name="coords"/>: the
    /// text in each waypoint dot's tooltip next to the route name and number
    /// (see <c>RoutePointLabels</c>); null when no point has one.</param>
    void UpdateRoute(string id, string? name, double[][] coords, double totalNm, string?[]? pointLabels);

    /// <summary>Remove a previously-added saved-route polyline.</summary>
    void RemoveRoute(string id);

    /// <summary>Render the active course overlay - the leg polyline +
    /// next-WP marker. <paramref name="wpIndex"/> is the
    /// 0-based index of the leg currently being navigated; the chart
    /// dims earlier legs as "passed". <paramref name="totalNm"/> is the
    /// route length shown in the tap-the-line popup. <paramref name="stopping"/>
    /// draws it dimmed for a pending Stop Navigation.</summary>
    void SetActiveRoute(double[][] coords, int wpIndex, string routeId, string routeName, double totalNm,
        bool stopping);

    /// <summary>Clear the active course overlay (used on
    /// deactivation, edit-end, page dispose). Drops the waypoint
    /// forecast labels too.</summary>
    void ClearActiveRoute();

    /// <summary>Forecast text per waypoint of the active route, indexed
    /// like its coordinates (null for none), appended to the waypoint
    /// tooltips: the full text on hover, the short one on the next
    /// waypoint's always-visible label. Kept across redraws of the same
    /// route.</summary>
    void SetActiveRouteWaypointLabels(RouteWaypointLabel?[] labels);

    /// <summary>Hide / show the active-route overlay without dropping
    /// state. Used during in-place route edit so the edit polyline
    /// doesn't double-draw with the active overlay.</summary>
    void SetActiveOverlayHidden(bool hidden);

    /// <summary>Dim the drawn active route while a Stop Navigation
    /// request is in flight; restored by passing <c>false</c> when the
    /// SK delta confirms (or the watchdog times out). The course line's
    /// dim rides on the frame (<c>FrameCourseLine.Stopping</c>).</summary>
    void SetActiveRouteStopping(bool stopping);
}

/// <summary>The anchor watch: pin, watch circle, swing trail and the move handle.</summary>
public interface IAnchorLayer
{
    /// <summary>Drop the anchor at the given lat/lon with the
    /// stated swing-watch radius (metres). <paramref name="incomplete"/>
    /// draws the "radius not set" look in the same call (no ring flash
    /// when the page opens mid-gap).</summary>
    void SetAnchor(double lat, double lon, double radiusMeters, bool incomplete);

    /// <summary>Clear the on-map anchor marker, ring, and trail.</summary>
    void ClearAnchor();

    /// <summary>Visually mark the anchor as "raising" while waiting
    /// for the server's cleared-anchor delta to land. Dims the
    /// marker + ring + trail without removing them so the helm sees
    /// the action took effect before the server confirms.</summary>
    void SetAnchorRaising(bool raising);

    /// <summary>Update the swing-watch radius (metres) without
    /// re-dropping the anchor. Used when the helm dials the radius
    /// up after dropping.</summary>
    void UpdateAnchorRadius(double radiusMeters);

    /// <summary>Visually mark the anchor as "drop committed but
    /// radius not yet set" - amber pulsing pin + dashed ring
    /// placeholder. Mirrors v2.0.0+'s two-step flow: once the helm
    /// taps Drop, the SK plugin's Incomplete Anchor Alarm starts
    /// ticking server-side, so the dropped-but-unarmed state needs to
    /// LOOK incomplete on the chart; otherwise the helm may walk away
    /// thinking they're done. The AnchorEditPanel
    /// SetRadius dialog is the helm-facing instruction surface
    /// during this state.</summary>
    void SetAnchorIncomplete(bool incomplete);

    /// <summary>Toggle manual-move mode. When enabled, a draggable
    /// handle is overlaid on the pin; dragging it repositions the
    /// pin + watch circle + radius line live (visual preview only -
    /// the PUT happens via <c>IAnchorAlarmApi.SetPositionAsync</c>
    /// when the helm commits). When disabled, the handle is removed;
    /// callers that disable without committing also call
    /// <see cref="SetAnchorPosition"/> to snap the visuals back
    /// to the server position.</summary>
    void SetAnchorMoveMode(bool enable);

    /// <summary>Reposition the pin, watch circle and radius line to a
    /// new anchor position without tearing the overlay down, so the
    /// swing trail survives (a server move, the move-cancel revert). In
    /// move mode the handle follows and the drag is dropped, so Set sends
    /// no position until the helm drags again.</summary>
    void SetAnchorPosition(double lat, double lon);

    /// <summary>Read the latest dragged position while move mode is
    /// active, or null when move mode is off / nothing was dragged since
    /// the pin was last placed.
    /// The page reads this on Set to decide whether the position
    /// actually moved before committing a PUT.</summary>
    AnchorLatLng? GetAnchorMovedLatLng();

    /// <summary>The same position for a look in between, also while the finger
    /// is still on the handle: it neither ends the drag nor commits it.</summary>
    AnchorLatLng? AnchorDragPosition { get; }
}

/// <summary>Lat/lon pair the anchor's move handle was left at.</summary>
public readonly record struct AnchorLatLng(double Lat, double Lon);

/// <summary>The radar overlay's display settings, and the overlays
/// themselves (<see cref="Overlays"/>), which the app's
/// <see cref="Services.Radar.RadarOverlayHost"/> forwards to.</summary>
public interface IRadarLayer : IShowsUnits
{
    /// <summary>Opens and stops each radar's overlay
    /// (<see cref="Services.Radar.RadarOverlayManager"/>'s calls).</summary>
    Services.Radar.IRadarOverlayHost Overlays { get; }

    /// <summary>Push the range-rings config (enabled + ring count) to every
    /// active radar overlay. Rings are concentric circles on own boat at
    /// evenly-spaced fractions of the radar's current range, helping the helm
    /// read "how far is the sweep showing me" at a glance. The chart
    /// refreshes each overlay so the rings appear / disappear / re-count on
    /// the next render tick.</summary>
    void SetRadarRangeRings(bool enabled, int count);

    /// <summary>Push the helm's "Trust wire bearing" opt-in to every
    /// active radar overlay so a live toggle takes effect on the next
    /// sweep without needing the helm to disable + re-enable the
    /// overlay. See <see cref="Services.Settings.IMapDisplaySettings.RadarUseWireBearing"/>
    /// for what the flag does.</summary>
    void SetRadarUseWireBearing(bool value);

    /// <summary>Push the helm's "Hide weak radar returns" setting to
    /// every active radar overlay; their palettes change at once and
    /// already painted weak echoes clear as the sweep passes. See
    /// <see cref="Services.Settings.IMapDisplaySettings.RadarClutterFilter"/>.</summary>
    void SetRadarClutterFilter(bool enabled);

    /// <summary>Push the helm's bearing-correction trim (degrees) to
    /// every active radar overlay so the picture re-rotates on the
    /// next sweep. Lets the helm tune visually against the chart with
    /// immediate feedback. See
    /// <see cref="Services.Settings.IMapDisplaySettings.RadarBearingCorrectionDeg"/>
    /// for the use case.</summary>
    void SetRadarBearingCorrection(double degrees);
}

/// <summary>What the whole chart is drawn in: the page's or its own theme,
/// night mode and big type.</summary>
public interface IMapStyleLayer
{
    /// <summary>The helm's big-type setting for the chart's labels: the
    /// chart redraws them at the big-type size.</summary>
    void SetBigType(bool enabled);

    /// <summary>The chart's colours for the dark hours.</summary>
    void SetNightMode(bool enabled);

    /// <summary>The helm's theme for the chart: one of its own, or the page's.
    /// Night mode wins over it.</summary>
    void SetChartTheme(ChartThemeChoice choice);

    /// <summary>The page's theme or night class changed: the chart reads the
    /// <c>--map-*</c> palette again and draws everything in it.</summary>
    void RefreshPalette();
}

/// <summary>The drawing of a route or a polygon the helm edits on the chart,
/// and the ruler. Coordinates are <c>[lat, lon]</c> pairs.</summary>
public interface IEditLayer : IShowsUnits
{
    /// <summary>The route or the polygon being edited has changed, by the
    /// helm on the chart or by a call. Raised within the frame that draws the
    /// change, at most once per frame: read the drawing after it, not in the
    /// handler. The ruler does not raise it.</summary>
    event Action? DrawingChanged;

    /// <summary>Enter route-edit mode (fresh route). Hooks click-to-add
    /// + drag-to-reposition handlers on the map.</summary>
    void StartRouteEdit();

    /// <summary>Exit route-edit mode. Removes the edit overlay + click
    /// handlers; safe to call when not in edit mode.</summary>
    void StopRouteEdit();

    /// <summary>Seed the route-edit overlay with an existing route's
    /// vertices so the user can mutate in place.</summary>
    void LoadRouteForEdit(double[][] coords);

    /// <summary>Remove the waypoint at the given 0-based index from
    /// the route-edit overlay.</summary>
    void RemoveRouteEditWaypoint(int index);

    /// <summary>Flip the route-edit waypoint order in place.</summary>
    void ReverseEditRoute();

    /// <summary>Take the last edit of the route back, whichever it was;
    /// nothing before the first one.</summary>
    void UndoRouteEdit();

    /// <summary>Returns the current route-edit vertices together with
    /// each vertex's index in the route as loaded (-1 when added during
    /// the edit), read in one call so the two always describe the same
    /// edit step. Null when no route is being edited, and once the
    /// chart is torn down. The page derives the stats (count + total
    /// NM) from the coords via <c>RouteProgress.TotalDistanceMeters</c>; the
    /// origins feed <c>RoutePointMetaMerge.Apply</c>.</summary>
    RouteEditState? GetEditRouteState();

    /// <summary>Enter polygon-edit mode (fresh region). Hooks
    /// click-to-add-vertex + drag-to-reposition handlers.</summary>
    void StartPolygonEdit();

    /// <summary>Seed the polygon-edit overlay with an existing region's
    /// outer ring so the user can mutate vertices in place. Caller
    /// drops the closing duplicate vertex first.</summary>
    void LoadPolygonForEdit(double[][] coords);

    /// <summary>Exit polygon-edit mode. Removes the edit overlay +
    /// click handlers.</summary>
    void StopPolygonEdit();

    /// <summary>Drop the most-recently-added vertex from the
    /// polygon-edit overlay. Bound to the Undo button on the edit
    /// bar.</summary>
    void UndoLastPolygonVertex();

    /// <summary>Remove the vertex at the given 0-based index from the
    /// polygon-edit overlay.</summary>
    void RemovePolygonEditVertex(int index);

    /// <summary>Returns the current polygon-edit vertices (open ring -
    /// no closing duplicate). Null when no polygon is being edited, and
    /// when the chart has torn down.</summary>
    double[][]? GetPolygonEditCoords();

    /// <summary>Toggle the bearing-line measure tool. While active,
    /// taps drop ruler points and the map renders a multi-leg
    /// polyline with leg-distance labels.</summary>
    void SetMeasureMode(bool active);

    /// <summary>Drop a fresh two-point measurement: own boat as the
    /// moving anchor, the given lat/lon as the fixed endpoint.</summary>
    void MeasureFromVesselTo(double lat, double lon);

    /// <summary>Activate the measure tool and seed a single fixed
    /// point at the given lat/lon. The helm's next tap on the chart
    /// adds the second point and the running tooltip kicks in. Used
    /// by "Measure from here" in the map context menu.</summary>
    void MeasureFromPoint(double lat, double lon);
}

/// <summary>
/// What <see cref="MapSession"/>'s wiring builds the layers from:
/// the started engine, the id of the page's element it draws in
/// (<see cref="MapInitRequest.ElementId"/>), the page's logger, the
/// engine's label atlas (the host's label metrics: a layer that labels adds
/// its source to
/// <see cref="GlEngineHost.AddLabelSource"/> and draws from
/// <see cref="Glyphs"/>), and <see cref="Own"/>, which hands a layer's
/// teardown to the session, so a layer's wiring line is the whole of its
/// wiring.
/// <code>View = context.Own(new ViewLayer(context.Host)),</code>
/// The atlas itself belongs to the engine's <see cref="MapLifetime"/>,
/// which releases it after the layers. <see cref="Page"/>,
/// <see cref="Edits"/> and <see cref="Popups"/> are the page's callbacks,
/// its edit in progress and its popup host, as in
/// <see cref="MapInitRequest"/>. <see cref="Notify"/> tells the helm of
/// something the chart cannot show (a toast).
/// </summary>
public sealed record MapLayerContext(GlEngineHost Host, string ElementId, ILogger Logger, GlyphAtlas Glyphs,
    IMapPageCallbacks Page, IEditSessionState Edits, IMapPopupHost Popups, Action<string> Notify)
{
    private readonly List<IDisposable> _owned = [];

    /// <summary>The layers' teardowns, in wiring order.</summary>
    public IReadOnlyList<IDisposable> Owned => _owned;

    /// <summary>Returns <paramref name="layer"/>; when it is
    /// <see cref="IDisposable"/> the session disposes it at teardown (once,
    /// however many features it serves).</summary>
    public T Own<T>(T layer) where T : class
    {
        ArgumentNullException.ThrowIfNull(layer);
        if (layer is IDisposable d && !_owned.Contains(d)) _owned.Add(d);
        return layer;
    }
}

/// <summary>
/// The feature layers of one chart, built once per session
/// (<see cref="MapSession"/>'s wiring, one line per feature);
/// <see cref="Silent"/> stands in before the engine starts and after the
/// page leaves. <see cref="Disposables"/> are what the
/// wiring <see cref="MapLayerContext.Own">owned</see>; the session's
/// teardown drains them.
/// </summary>
public sealed record MapLayers
{
    /// <summary>Every feature a silent no-op: no engine to draw on.</summary>
    public static MapLayers Silent { get; } = All(NoOpLayers.Silent);

    public required IViewLayer View { get; init; }
    public required IOwnShipLayer OwnShip { get; init; }
    public required ITrackLayer Track { get; init; }
    public required IAisLayer Ais { get; init; }
    public required IAtonLayer Aton { get; init; }
    public required IMarinePoiLayer MarinePoi { get; init; }
    public required IChartLayers Charts { get; init; }
    public required IWeatherLayer Weather { get; init; }
    public required IFlowLayer Wind { get; init; }
    public required ICurrentLayer Current { get; init; }
    public required IWaypointLayer Waypoints { get; init; }
    public required INotesRegionsLayer NotesRegions { get; init; }
    public required IRouteLayer Routes { get; init; }
    public required IAnchorLayer Anchor { get; init; }
    public required IEditLayer Edit { get; init; }
    public required IRadarLayer Radar { get; init; }
    public required IMapStyleLayer Style { get; init; }

    /// <summary>The layers' teardowns (<see cref="MapLayerContext.Owned"/>).</summary>
    public IReadOnlyList<IDisposable> Disposables { get; init; } = [];

    /// <summary>The helm's units, for every layer with a figure in its labels.
    /// The AIS has none of its own: its targets come with theirs
    /// (<see cref="Figure"/>).</summary>
    public void SetUnits(UnitSystem units)
    {
        View.SetUnits(units);
        OwnShip.SetUnits(units);
        Current.SetUnits(units);
        Charts.SetUnits(units);
        Waypoints.SetUnits(units);
        Radar.SetUnits(units);
        Edit.SetUnits(units);
    }

    /// <summary>The page is going: it hears no more bounds reports, keys or
    /// menus from the chart.</summary>
    public Action ClosePage { get; init; } = static () => { };

    private static MapLayers All(NoOpLayers layers) => new()
    {
        View = layers, OwnShip = layers, Track = layers, Ais = layers, Aton = layers, MarinePoi = layers,
        Charts = layers, Weather = layers, Wind = layers, Current = layers, Waypoints = layers, NotesRegions = layers, Routes = layers,
        Anchor = layers, Edit = layers, Radar = layers, Style = layers,
    };
}

/// <summary>The chart's layers for whoever draws on them. Read
/// <see cref="Layers"/> at each call and keep none of its layers: they are
/// <see cref="MapLayers.Silent"/> before the chart starts and after the page
/// leaves.</summary>
public interface IMapLayerSource
{
    MapLayers Layers { get; }
}
