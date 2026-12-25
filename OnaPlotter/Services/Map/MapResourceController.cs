using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Regions;
using OnaPlotter.Models;
using OnaPlotter.Services.Mob;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Owns the batch and toggle-visibility lifecycle for the user-placed
/// resources rendered as map markers: waypoints, notes, and regions.
/// The CRUD flows themselves stay on Map.razor.cs (they need the
/// dialog state which belongs to the page); this controller is the
/// "wire a list to the map and let the helm hide/show it" facade.
///
/// Lifecycle: instantiated by Map.razor in <c>OnAfterRenderAsync</c>
/// once the chart engine has opened.
/// </summary>
public sealed class MapResourceController
{
    private readonly IMapLayerSource _map;
    private readonly MobRaiseTime _mobRaiseTime;
    private bool _notesVisible = true;
    private bool _regionsVisible = true;

    /// <summary>Whether the notes layer is currently shown (tests).</summary>
    internal bool NotesVisible => _notesVisible;

    /// <summary>Whether the regions layer is currently shown.</summary>
    public bool RegionsVisible => _regionsVisible;

    public MapResourceController(IMapLayerSource map, MobRaiseTime mobRaiseTime)
    {
        _map = map ?? throw new ArgumentNullException(nameof(map));
        _mobRaiseTime = mobRaiseTime ?? throw new ArgumentNullException(nameof(mobRaiseTime));
    }

    /// <summary>
    /// Push a fresh waypoint / note / region batch to the chart.
    /// Used at page init; the CRUD flow on Map.razor.cs pushes
    /// individual markers as the helm creates / deletes them.
    /// </summary>
    public void DrawAll(
        IEnumerable<SignalkWaypoint> waypoints,
        IEnumerable<SignalkNote> notes,
        IEnumerable<SignalkRegion> regions)
    {
        foreach (var wp in waypoints) AddWaypoint(wp);
        foreach (var n in notes) AddNote(n);
        foreach (var r in regions) AddRegion(r);
    }

    // Waypoints have nullable lat/lon on the model; guard each even
    // though GetAllAsync usually filters position-less rows out before
    // they reach us. MOB flags drive the pulsing-red icon (active) /
    // solid red icon (cleared, persistent history) variants; non-MOB
    // waypoints render as the plain dot regardless of how they got here.
    private void AddWaypoint(SignalkWaypoint wp)
    {
        if (wp.Latitude is not double lat || wp.Longitude is not double lon) return;
        _map.Layers.Waypoints.AddWaypointMarker(wp.Id, lat, lon, wp.Name, WaypointTimeIso(wp), wp.IsMob, wp.IsMobActive);
    }

    // Notes use a bare position (not a GeoJSON Feature); GetAllAsync
    // already filters out entries without a position so the nullability
    // check is just defensive. Nothing is added to a hidden layer.
    private void AddNote(SignalkNote n)
    {
        if (!_notesVisible || n.Position is null) return;
        _map.Layers.NotesRegions.AddNoteMarker(
            n.Id, n.Position.Latitude, n.Position.Longitude,
            n.Title, n.Description,
            n.CreatedAt?.ToString("o", System.Globalization.CultureInfo.InvariantCulture));
    }

    // Region polygons: OuterRings is in [lat, lon] order already,
    // one ring per polygon (MultiPolygon produces multiple). Without a valid
    // one there is nothing to draw; RegionFlawNotices tells the helm.
    private void AddRegion(SignalkRegion r)
    {
        if (!_regionsVisible || r.OuterRings.Count == 0) return;
        _map.Layers.NotesRegions.AddRegion(new RegionSpec(
            r.Id, r.OuterRings, OnaPlotter.Utilities.PolygonGeometry.AreaSquareMeters(r.OuterRings[0]),
            r.Name, r.Description, r.IsHazard,
            r.CenterLat, r.CenterLon, r.RadiusMeters,
            FormatCreatedAt(r.CreatedAt)));
    }

    /// <summary>The time a waypoint marker shows: an active MOB's raise
    /// time, which its elapsed counter runs from (never null, see
    /// <see cref="MobRaiseTime"/>), else the waypoint's creation time
    /// (null renders a dash).</summary>
    private string? WaypointTimeIso(SignalkWaypoint wp)
    {
        if (wp.IsMob && wp.IsMobActive) return FormatCreatedAt(_mobRaiseTime.Resolve(wp));
        if (wp.IsMob) _mobRaiseTime.Forget(wp.Id);
        return FormatCreatedAt(wp.CreatedAt);
    }

    private static string? FormatCreatedAt(DateTime? createdAt) =>
        createdAt is DateTime t
            ? t.ToUniversalTime().ToString("o", System.Globalization.CultureInfo.InvariantCulture)
            : null;

    // --- Per-resource redraw (delta-driven path) ---------------------
    //
    // Map.razor's HandleXxxChangedFromStore handlers call these when a
    // SignalK delta or REST reconcile lands a new / updated entry. The
    // pattern is remove-then-add, not an update in place as for a route:
    // waypoints / notes are single-point markers (no geometry-update
    // micro-flicker concern), and regions rebuild their ring polygon either
    // way. Add silently no-ops if the marker already exists for a
    // duplicate-add path; remove is idempotent.

    /// <summary>Re-render a waypoint marker after a store delta. No-op
    /// when the waypoint has no position (delta-fed waypoints with
    /// missing geometry already get filtered upstream by
    /// ResourceStore, but the guard is cheap and matches the batch
    /// path's defensive null-check).</summary>
    public void RedrawWaypoint(SignalkWaypoint wp)
    {
        if (wp.Latitude is null || wp.Longitude is null) return;
        _map.Layers.Waypoints.RemoveWaypointMarker(wp.Id);
        AddWaypoint(wp);
    }

    /// <summary>Re-render a note marker after a store delta. Skipped
    /// while the notes layer is hidden - the helm hid them on
    /// purpose; a remote edit shouldn't pop them back into view.</summary>
    public void RedrawNote(SignalkNote note)
    {
        if (!_notesVisible) return;
        if (note.Position is null) return;
        _map.Layers.NotesRegions.RemoveNoteMarker(note.Id);
        AddNote(note);
    }

    /// <summary>Re-render a region polygon after a store delta. Same
    /// hidden-layer guard as notes. One that no longer has a valid outline
    /// leaves the chart, as it leaves the hazard alarm.</summary>
    public void RedrawRegion(SignalkRegion region)
    {
        if (!_regionsVisible) return;
        _map.Layers.NotesRegions.RemoveRegion(region.Id);
        AddRegion(region);
    }

    /// <summary>Drop a waypoint marker after a store-side delete.</summary>
    public void DropWaypoint(string id)
    {
        _mobRaiseTime.Forget(id);
        _map.Layers.Waypoints.RemoveWaypointMarker(id);
    }

    /// <summary>Drop a note marker after a store-side delete.</summary>
    public void DropNote(string id)
    {
        _map.Layers.NotesRegions.RemoveNoteMarker(id);
    }

    /// <summary>Drop a region polygon after a store-side delete.</summary>
    public void DropRegion(string id)
    {
        _map.Layers.NotesRegions.RemoveRegion(id);
    }

    /// <summary>
    /// Show / hide the notes layer. Hide takes every marker off
    /// the chart; show re-pushes the supplied collection (the
    /// page passes its current notes since the controller
    /// doesn't own that state).
    /// </summary>
    public void SetNotesVisible(bool visible, IEnumerable<SignalkNote> notes)
    {
        _notesVisible = visible;
        if (visible)
        {
            DrawAll([], notes, []);
        }
        else
        {
            _map.Layers.NotesRegions.ClearNotes();
        }
    }

    /// <summary>Show / hide the regions layer. Same pattern as notes.</summary>
    public void SetRegionsVisible(bool visible, IEnumerable<SignalkRegion> regions)
    {
        _regionsVisible = visible;
        if (visible)
        {
            DrawAll([], [], regions);
        }
        else
        {
            _map.Layers.NotesRegions.ClearRegions();
        }
    }
}
