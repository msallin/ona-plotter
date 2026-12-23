using OnaPlotter.Models;
using OnaPlotter.Services.Js;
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
/// once the JS module reference is available; <see cref="ResetActiveMobsAsync"/>
/// and <see cref="ResetRestAsync"/> after the chart engine lost its state. Disposal via the wrapper's
/// MarkDisposed.
/// </summary>
public sealed class MapResourceController
{
    private readonly IMapResourceJs _resourceJs;
    private readonly MobRaiseTime _mobRaiseTime;
    private bool _notesVisible = true;
    private bool _regionsVisible = true;

    /// <summary>For each batch being drawn, what was redrawn or dropped since
    /// it began: its own copy of that is stale.</summary>
    private readonly List<HashSet<(Type, string)>> _staleInBatches = [];

    /// <summary>Whether the notes layer is currently shown (tests).</summary>
    internal bool NotesVisible => _notesVisible;

    /// <summary>Whether the regions layer is currently shown.</summary>
    public bool RegionsVisible => _regionsVisible;

    public MapResourceController(IMapResourceJs resourceJs, MobRaiseTime mobRaiseTime)
    {
        _resourceJs = resourceJs ?? throw new ArgumentNullException(nameof(resourceJs));
        _mobRaiseTime = mobRaiseTime ?? throw new ArgumentNullException(nameof(mobRaiseTime));
    }

    /// <summary>
    /// Push a fresh waypoint / note / region batch to the JS layer.
    /// Used at page init; the CRUD flow on Map.razor.cs pushes
    /// individual markers as the helm creates / deletes them.
    /// </summary>
    public Task DrawAllAsync(
        IEnumerable<SignalkWaypoint> waypoints,
        IEnumerable<SignalkNote> notes,
        IEnumerable<SignalkRegion> regions) => DrawAsync(waypoints, notes, regions);

    /// <summary>Draws a batch. While the chart is at an earlier call, an
    /// item may be redrawn or dropped, or its layer hidden; the batch then
    /// leaves it alone.</summary>
    /// <param name="replaceWaypoints">Takes each waypoint off first.</param>
    private async Task DrawAsync(
        IEnumerable<SignalkWaypoint> waypoints,
        IEnumerable<SignalkNote> notes,
        IEnumerable<SignalkRegion> regions,
        bool replaceWaypoints = false)
    {
        // Copied before the first await: the page passes its live lists,
        // and its store-delta drains may upsert into them while an interop
        // call is in flight, which would fault a live enumerator.
        var waypointSnapshot = waypoints.ToArray();
        var noteSnapshot = notes.ToArray();
        var regionSnapshot = regions.ToArray();

        var stale = new HashSet<(Type, string)>();
        _staleInBatches.Add(stale);
        try
        {
            foreach (var wp in waypointSnapshot)
            {
                if (replaceWaypoints) await _resourceJs.RemoveWaypointMarkerAsync(wp.Id);
                if (!stale.Contains((typeof(SignalkWaypoint), wp.Id))) await AddWaypointAsync(wp);
            }
            foreach (var n in noteSnapshot)
                if (!stale.Contains((typeof(SignalkNote), n.Id))) await AddNoteAsync(n);
            foreach (var r in regionSnapshot)
                if (!stale.Contains((typeof(SignalkRegion), r.Id))) await AddRegionAsync(r);
        }
        finally { _staleInBatches.Remove(stale); }
    }

    private void MarkStale<T>(string id)
    {
        foreach (var stale in _staleInBatches) stale.Add((typeof(T), id));
    }

    private static bool IsActiveMob(SignalkWaypoint wp) => wp.IsMob && wp.IsMobActive;

    /// <summary>
    /// First step after the renderer lost what it drew: every active MOB
    /// pin, so the person in the water is back on the chart before anything
    /// else is sent. Remove-then-add: the renderer skips adding an id it
    /// still holds, and the pin must be drawn even by a layer that kept its
    /// id map through the reset. <see cref="ResetRestAsync"/> draws the rest
    /// once the safety picture is back (<see cref="MapEngineReset"/>).
    /// <para>Idempotent.</para>
    /// </summary>
    public Task ResetActiveMobsAsync(IEnumerable<SignalkWaypoint> waypoints) =>
        DrawAsync(waypoints.Where(wp => IsActiveMob(wp) && HasPlace(wp)), [], [], replaceWaypoints: true);

    /// <summary>
    /// Second step after the renderer lost what it drew: every waypoint but
    /// an active MOB (which <see cref="ResetActiveMobsAsync"/> drew), then
    /// the notes and regions unless their layer is hidden. Idempotent.
    /// </summary>
    public Task ResetRestAsync(
        IEnumerable<SignalkWaypoint> waypoints,
        IEnumerable<SignalkNote> notes,
        IEnumerable<SignalkRegion> regions) => DrawAsync(waypoints.Where(wp => !IsActiveMob(wp)), notes, regions);

    private static bool HasPlace(SignalkWaypoint wp) => wp.Latitude is not null && wp.Longitude is not null;

    // Waypoints have nullable lat/lon on the model; guard each even
    // though GetAllAsync usually filters position-less rows out before
    // they reach us. MOB flags drive the JS pulsing-red icon (active) /
    // solid red icon (cleared, persistent history) variants; non-MOB
    // waypoints render as the plain dot regardless of how they got here.
    private Task AddWaypointAsync(SignalkWaypoint wp) =>
        wp.Latitude is double lat && wp.Longitude is double lon
            ? _resourceJs.AddWaypointMarkerAsync(
                wp.Id, lat, lon, wp.Name, WaypointTimeIso(wp),
                wp.IsMob, wp.IsMobActive)
            : Task.CompletedTask;

    // Notes use a bare position (not a GeoJSON Feature); GetAllAsync
    // already filters out entries without a position so the nullability
    // check is just defensive. Nothing is added to a hidden layer.
    private Task AddNoteAsync(SignalkNote n) =>
        _notesVisible && n.Position is not null
            ? _resourceJs.AddNoteMarkerAsync(
                n.Id, n.Position.Latitude, n.Position.Longitude,
                n.Title, n.Description,
                n.CreatedAt?.ToString("o", System.Globalization.CultureInfo.InvariantCulture))
            : Task.CompletedTask;

    // Region polygons: OuterRings is in Leaflet [lat, lon] order already,
    // one ring per polygon (MultiPolygon produces multiple). Without a valid
    // one there is nothing to draw; RegionFlawNotices tells the helm.
    private Task AddRegionAsync(SignalkRegion r) =>
        _regionsVisible && r.OuterRings.Count > 0
            ? _resourceJs.AddRegionAsync(
                r.Id, r.OuterRings, r.Name, r.Description,
                r.IsHazard,
                OnaPlotter.Utilities.PolygonGeometry.AreaSquareMeters(r.OuterRings[0]),
                r.CenterLat, r.CenterLon, r.RadiusMeters,
                FormatCreatedAt(r.CreatedAt))
            : Task.CompletedTask;

    /// <summary>The time a waypoint marker shows: an active MOB's raise
    /// time, which its elapsed counter runs from (never null, see
    /// <see cref="MobRaiseTime"/>), else the waypoint's creation time
    /// (null renders a dash).</summary>
    private string? WaypointTimeIso(SignalkWaypoint wp)
    {
        if (IsActiveMob(wp)) return FormatCreatedAt(_mobRaiseTime.Resolve(wp));
        if (wp.IsMob) _mobRaiseTime.Forget(wp.Id);
        return FormatCreatedAt(wp.CreatedAt);
    }

    private static string? FormatCreatedAt(DateTime? createdAt) =>
        createdAt is DateTime t
            ? t.ToUniversalTime().ToString("o", System.Globalization.CultureInfo.InvariantCulture)
            : null;

    // --- Per-resource redraw (delta-driven path) ---------------------
    //
    // Map.razor's HandleXxxChangedFromStore handlers call these when
    // a SignalK delta or REST reconcile lands a new / updated entry.
    // The pattern is remove-then-add: cheaper than the route-side
    // setLatLngs because waypoints / notes are single-point markers
    // (no geometry-update micro-flicker concern), and regions rebuild
    // their ring polygon either way. Add silently no-ops if the marker
    // already exists for a duplicate-add path; remove is idempotent.

    /// <summary>Re-render a waypoint marker after a store delta. No-op
    /// when the waypoint has no position (delta-fed waypoints with
    /// missing geometry already get filtered upstream by
    /// ResourceStore, but the guard is cheap and matches the batch
    /// path's defensive null-check).</summary>
    public async Task RedrawWaypointAsync(SignalkWaypoint wp)
    {
        if (!HasPlace(wp)) return;
        MarkStale<SignalkWaypoint>(wp.Id);
        await _resourceJs.RemoveWaypointMarkerAsync(wp.Id);
        await AddWaypointAsync(wp);
    }

    /// <summary>Re-render a note marker after a store delta. Skipped
    /// while the notes layer is hidden - the helm hid them on
    /// purpose; a remote edit shouldn't pop them back into view.</summary>
    public async Task RedrawNoteAsync(SignalkNote note)
    {
        if (!_notesVisible) return;
        if (note.Position is null) return;
        MarkStale<SignalkNote>(note.Id);
        await _resourceJs.RemoveNoteMarkerAsync(note.Id);
        await AddNoteAsync(note);
    }

    /// <summary>Re-render a region polygon after a store delta. Same
    /// hidden-layer guard as notes. One that no longer has a valid outline
    /// leaves the chart, as it leaves the hazard alarm.</summary>
    public async Task RedrawRegionAsync(SignalkRegion region)
    {
        if (!_regionsVisible) return;
        MarkStale<SignalkRegion>(region.Id);
        await _resourceJs.RemoveRegionAsync(region.Id);
        await AddRegionAsync(region);
    }

    /// <summary>Drop a waypoint marker after a store-side delete.</summary>
    public Task DropWaypointAsync(string id)
    {
        MarkStale<SignalkWaypoint>(id);
        _mobRaiseTime.Forget(id);
        return _resourceJs.RemoveWaypointMarkerAsync(id);
    }

    /// <summary>Drop a note marker after a store-side delete.</summary>
    public Task DropNoteAsync(string id)
    {
        MarkStale<SignalkNote>(id);
        return _resourceJs.RemoveNoteMarkerAsync(id);
    }

    /// <summary>Drop a region polygon after a store-side delete.</summary>
    public Task DropRegionAsync(string id)
    {
        MarkStale<SignalkRegion>(id);
        return _resourceJs.RemoveRegionAsync(id);
    }

    /// <summary>
    /// Show / hide the notes layer. Hide tears down every marker via
    /// <c>clearNotes</c>; show re-pushes the supplied collection (the
    /// page passes its current notes since the controller
    /// doesn't own that state).
    /// </summary>
    public async Task SetNotesVisibleAsync(bool visible, IEnumerable<SignalkNote> notes)
    {
        _notesVisible = visible;
        if (visible)
        {
            await DrawAsync([], notes, []);
        }
        else
        {
            await _resourceJs.ClearNotesAsync();
        }
    }

    /// <summary>Show / hide the regions layer. Same pattern as notes.</summary>
    public async Task SetRegionsVisibleAsync(bool visible, IEnumerable<SignalkRegion> regions)
    {
        _regionsVisible = visible;
        if (visible)
        {
            await DrawAsync([], [], regions);
        }
        else
        {
            await _resourceJs.ClearRegionsAsync();
        }
    }
}
