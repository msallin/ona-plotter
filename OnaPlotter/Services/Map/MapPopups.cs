using OnaPlotter.Engine.Vector;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The chart page's popup host, <c>MapPopupHost.razor</c>,
/// which renders the content of the popup and the tooltip the engine opened,
/// anchored boxes the engine then places on every frame. The engine calls it
/// after the frame or event that opened or closed one, never inside it.
/// <para>Every box has an id, new for each feature it opens on; a content
/// update of the box shown keeps it. A popup and a tooltip can show at once;
/// a new popup replaces the popup shown, a new tooltip the tooltip.</para>
/// </summary>
public interface IMapPopupHost
{
    /// <summary>The engine side, which hears when the helm closes a popup and
    /// moves the chart for a popup's action. Replaces the one attached.</summary>
    void Attach(IMapPopupControl control);

    /// <summary>Lets <paramref name="control"/> go, unless another one was
    /// attached since; what it showed is taken down.</summary>
    void Detach(IMapPopupControl control);

    /// <summary>Shows box <paramref name="id"/> with <paramref name="content"/>:
    /// a popup or a tooltip, replacing the one of its kind, or the content of
    /// the box with that id when it shows.</summary>
    void Show(int id, MapAnchored content);

    /// <summary>Takes box <paramref name="id"/> down; any other id is ignored.</summary>
    void Hide(int id);
}

/// <summary>What the popup host tells the engine that opened its boxes.</summary>
public interface IMapPopupControl
{
    /// <summary>The helm closed popup <paramref name="id"/> (its close
    /// button, Escape, an action that closes it).</summary>
    void Closed(int id);

    /// <summary>Puts (<paramref name="lat"/>, <paramref name="lon"/>) at the
    /// chart's centre at <paramref name="minZoom"/> or closer: a MOB popup's
    /// Show.</summary>
    void ShowPosition(double lat, double lon, double minZoom);
}

/// <summary>An anchored box's content: a <see cref="MapPopup"/> or a
/// <see cref="MapTooltip"/>.</summary>
public abstract record MapAnchored;

/// <summary>A popup's content (<c>data-ona-popup</c> names its kind,
/// <c>domHookKinds.js</c> <c>POPUP</c>).</summary>
public abstract record MapPopup : MapAnchored;

/// <summary>A hover tooltip's content.</summary>
public abstract record MapTooltip : MapAnchored;

/// <summary>An AIS target's popup:
/// the vessel as the last push left it, live while the popup shows.</summary>
/// <param name="SignalKBaseUrl">The server the flag image comes from; null
/// for none yet.</param>
public sealed record AisPopup(AisVesselPayload Vessel, AisVesselStatic Static, string? SignalKBaseUrl) : MapPopup;

/// <summary>The own boat's popup, from the last frame's fix when it
/// opened.</summary>
public sealed record OwnBoatPopup(FramePos Fix, string? Mmsi, string? Callsign, string? SignalKBaseUrl) : MapPopup;

/// <summary>A saved waypoint's popup, or a cleared MOB's
/// (<paramref name="ClearedMob"/>: Navigate and Share only).</summary>
public sealed record WaypointPopup(string Id, string Name, double Lat, double Lon, string? CreatedAtIso,
    bool ClearedMob) : MapPopup;

/// <summary>An active MOB's popup: raised when, how long ago (as it opened),
/// where, and the own MMSI to read onto the VHF.</summary>
public sealed record MobPopup(string Id, double Lat, double Lon, DateTimeOffset RaisedAt, string? OwnMmsi) : MapPopup;

/// <summary>A saved route's popup, or the active route's
/// (<paramref name="Active"/>: Stop navigation instead of Navigate).</summary>
public sealed record RoutePopup(string Id, string? Name, int WaypointCount, double TotalMeters, bool Active) : MapPopup;

/// <summary>A note's popup.</summary>
public sealed record NotePopup(string Id, string? Title, string? Description, double Lat, double Lon,
    string? CreatedAtIso) : MapPopup;

/// <summary>A region's popup: a circle's centre and radius, else a
/// polygon's centroid and vertex count.</summary>
public sealed record RegionPopup(string Id, string? Title, string? Description, bool IsHazard, double? AreaSqM,
    double? CenterLat, double? CenterLon, double? RadiusMeters, double? CentroidLat, double? CentroidLon,
    int VertexCount, string? CreatedAtIso) : MapPopup;

/// <summary>An AtoN's popup: its C#-resolved title, subtitle and detail.</summary>
public sealed record AtonPopup(AtonPayload Aton) : MapPopup;

/// <summary>A marine POI's popup: its name, category and OSM tags.</summary>
public sealed record MarinePoiPopup(MarinePoiPayload Poi) : MapPopup;

/// <summary>A Crow's Nest point's popup; its details are loaded by the
/// box.</summary>
public sealed record CrowsNestPopup(CrowsNestMark Mark) : MapPopup;

/// <summary>A mark of an electronic chart as its popup tells it: what the chart
/// says, in SI units and S-57 codes, null for what it does not say
/// (<c>ChartMarkText</c> writes it). <paramref name="Symbol"/> is what is drawn;
/// <paramref name="Class"/> is null where the tile kept no facts of the
/// mark.</summary>
public sealed record ChartMarkFacts(S57Shape Symbol, S57Class? Class)
{
    /// <summary>The depth over a hazard, negative where it dries (VALSOU); null
    /// for unknown, and for what is no hazard.</summary>
    public double? DepthM { get; init; }

    /// <summary>The depth of a shallower sounding the hazard's symbol hides;
    /// null for none.</summary>
    public double? SoundingM { get; init; }

    /// <summary>The tile had no room for this mark's facts: the chart may say
    /// more, also against its depth.</summary>
    public bool Incomplete { get; init; }

    public string? Name { get; init; }
    public string? Shape { get; init; }
    public string? Colours { get; init; }
    public string? Patterns { get; init; }
    public string? Category { get; init; }
    public string? Rhythm { get; init; }
    public string? Group { get; init; }
    public double? PeriodS { get; init; }
    public double? HeightM { get; init; }
    public double? RangeM { get; init; }
    public double? SectorFromDeg { get; init; }
    public double? SectorToDeg { get; init; }
    public double? OrientationDeg { get; init; }
    public string? WaterLevel { get; init; }
    public string? DepthQuality { get; init; }
    public string? Visibility { get; init; }
    public string? Status { get; init; }
    public string? Note { get; init; }
}

/// <summary>The popup of one place of an electronic chart: its buoy or beacon,
/// lights, topmarks and daymarks, and hazards, the shallowest first; at least
/// one.</summary>
public sealed record ChartMarkPopup(IReadOnlyList<ChartMarkFacts> Marks) : MapPopup;

/// <summary>A waypoint's hover tooltip: its name (or short id) above its
/// position.</summary>
public sealed record WaypointTooltip(string Id, string Name, double Lat, double Lon) : MapTooltip;

/// <summary>A saved route's vertex under the mouse: "Harbour run [3] · Buoy
/// A".</summary>
public sealed record RouteVertexTooltip(string Text) : MapTooltip;

/// <summary>An active-route waypoint under the mouse: "3 · Buoy A", and its
/// forecast ("14:20 · 14 kn g20"), which a compact map leaves out. The host adds
/// how far it is as the tooltip opens
/// (<see cref="IMapPageCallbacks.ProgressTo"/>).</summary>
public sealed record RouteWaypointTooltip(string RouteId, int Index, string Text, string? Forecast, bool TellsForecast = false) : MapTooltip;

/// <summary>A note's hover tooltip: its title.</summary>
public sealed record NoteTooltip(string? Title) : MapTooltip;
