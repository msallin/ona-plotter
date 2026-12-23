using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Js;

/// <summary>
/// The chart page's popup host for an engine that draws its features itself
/// (the GL chart; Leaflet keeps its own popups): <c>MapPopupHost.razor</c>,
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
    /// GO, as Leaflet's <c>setView([lat, lon], max(zoom, 15))</c>.</summary>
    void ShowPosition(double lat, double lon, double minZoom);
}

/// <summary>An anchored box's content: a <see cref="MapPopup"/> or a
/// <see cref="MapTooltip"/>.</summary>
public abstract record MapAnchored;

/// <summary>A popup's content: what the Leaflet popup of the same feature
/// shows (<c>data-ona-popup</c> names its kind, <c>domHookKinds.js</c>
/// <c>POPUP</c>).</summary>
public abstract record MapPopup : MapAnchored;

/// <summary>A hover tooltip's content.</summary>
public abstract record MapTooltip : MapAnchored;

/// <summary>An AIS target's popup (<c>aisLayer.js</c> <c>buildAisPopupHtml</c>):
/// the vessel as the last push left it, live while the popup shows.</summary>
/// <param name="SignalKBaseUrl">The server the flag image comes from
/// (<c>setSignalKBaseUrl</c>); null for none yet.</param>
public sealed record AisPopup(AisVesselPayload Vessel, AisVesselStatic Static, string? SignalKBaseUrl) : MapPopup;

/// <summary>The own boat's popup (<c>ownBoatPopup.js</c>), from the last
/// frame's fix when it opened.</summary>
public sealed record OwnBoatPopup(FramePos Fix, string? Mmsi, string? Callsign, string? SignalKBaseUrl) : MapPopup;

/// <summary>A saved waypoint's popup, or a cleared MOB's
/// (<paramref name="ClearedMob"/>: Go and Share only).</summary>
public sealed record WaypointPopup(string Id, string Name, double Lat, double Lon, string? CreatedAtIso,
    bool ClearedMob) : MapPopup;

/// <summary>An active MOB's popup (<c>buildMobPopupHtml</c>): raised when,
/// how long ago (as it opened), where, and the own MMSI to read onto the
/// VHF.</summary>
public sealed record MobPopup(string Id, double Lat, double Lon, DateTimeOffset RaisedAt, string? OwnMmsi) : MapPopup;

/// <summary>A saved route's popup, or the active route's
/// (<paramref name="Active"/>: Deactivate instead of Activate).</summary>
public sealed record RoutePopup(string Id, string? Name, int WaypointCount, double TotalNm, bool Active) : MapPopup;

/// <summary>A note's popup.</summary>
public sealed record NotePopup(string Id, string? Title, string? Description, double Lat, double Lon,
    string? CreatedAtIso) : MapPopup;

/// <summary>A region's popup (<c>regionLayer.js</c>
/// <c>buildRegionPopupHtml</c>): a circle's centre and radius, else a
/// polygon's centroid and vertex count.</summary>
public sealed record RegionPopup(string Id, string? Title, string? Description, bool IsHazard, double? AreaSqM,
    double? CenterLat, double? CenterLon, double? RadiusMeters, double? CentroidLat, double? CentroidLon,
    int VertexCount, string? CreatedAtIso) : MapPopup;

/// <summary>An AtoN's popup: its C#-resolved title, subtitle and detail.</summary>
public sealed record AtonPopup(AtonPayload Aton) : MapPopup;

/// <summary>A marine POI's popup: its name, category and OSM tags.</summary>
public sealed record MarinePoiPopup(MarinePoiPayload Poi) : MapPopup;

/// <summary>A waypoint's hover tooltip (<c>formatWaypointTooltip</c>): its
/// name (or short id) above its position.</summary>
public sealed record WaypointTooltip(string Id, string Name, double Lat, double Lon) : MapTooltip;

/// <summary>A saved route's vertex under the mouse: "Harbour run [3] · Buoy
/// A".</summary>
public sealed record RouteVertexTooltip(string Text) : MapTooltip;

/// <summary>An active-route waypoint under the mouse: "3 · Buoy A", and its
/// forecast ("14:20 · 14 kn g20"), which a compact map leaves out.</summary>
public sealed record RouteWaypointTooltip(string Text, string? Forecast) : MapTooltip;

/// <summary>A note's hover tooltip: its title.</summary>
public sealed record NoteTooltip(string? Title) : MapTooltip;
