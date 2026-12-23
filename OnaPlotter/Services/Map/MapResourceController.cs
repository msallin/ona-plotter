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
/// once the JS module reference is available; <see cref="ResetAsync"/>
/// after the chart engine lost its state. Disposal via the wrapper's
/// MarkDisposed.
/// </summary>
public sealed class MapResourceController
{
    private readonly IMapResourceJs _resourceJs;
    private readonly MobRaiseTime _mobRaiseTime;
    private bool _notesVisible = true;
    private bool _regionsVisible = true;

    /// <summary>Whether the notes layer is currently shown. Bound by
    /// the Layers panel checkbox.</summary>
    public bool NotesVisible => _notesVisible;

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
    public async Task DrawAllAsync(
        IEnumerable<SignalkWaypoint> waypoints,
        IEnumerable<SignalkNote> notes,
        IEnumerable<SignalkRegion> regions)
    {
        // Copied before the first await: the page passes its live lists,
        // and its store-delta drains may upsert into them while an interop
        // call is in flight, which would fault a live enumerator.
        var waypointSnapshot = waypoints.ToArray();
        var noteSnapshot = notes.ToArray();
        var regionSnapshot = regions.ToArray();

        foreach (var wp in waypointSnapshot) await AddWaypointAsync(wp);
        foreach (var n in noteSnapshot) await AddNoteAsync(n);
        foreach (var r in regionSnapshot) await AddRegionAsync(r);
    }

    /// <summary>
    /// The renderer lost what it drew: re-draws the page's current
    /// waypoints, notes and regions, honouring the hidden notes and
    /// regions layers. Active MOB waypoints go first, so the person in
    /// the water is back on the chart before anything else is sent, and
    /// they go remove-then-add: the renderer skips adding an id it still
    /// holds, and the MOB pin must be drawn even by a layer that kept its
    /// id map through the reset.
    /// <para>Page-driven, not retained: the page owns these lists. They are
    /// copied before the first await (see <see cref="DrawAllAsync"/>); the
    /// copies and the marker arguments are the only allocations. Idempotent:
    /// a second call re-sends the same markers, and adding one that exists is
    /// a no-op in the renderer.</para>
    /// </summary>
    public async Task ResetAsync(
        IEnumerable<SignalkWaypoint> waypoints,
        IEnumerable<SignalkNote> notes,
        IEnumerable<SignalkRegion> regions)
    {
        var waypointSnapshot = waypoints.ToArray();
        var noteSnapshot = _notesVisible ? notes.ToArray() : [];
        var regionSnapshot = _regionsVisible ? regions.ToArray() : [];

        await RedrawActiveMobsAsync(waypointSnapshot);
        await AddTheRestAsync(waypointSnapshot, noteSnapshot, regionSnapshot);
    }

    /// <summary>
    /// The first half of <see cref="ResetAsync"/>, on its own: every
    /// active MOB pin, remove-then-add. The Map page's engine reset runs it
    /// before anything else (<c>MapEngineReset</c>: distress first), then
    /// <see cref="ResetRestAsync"/> once the safety picture is back. The
    /// list is copied before the first await; the copy is the only
    /// allocation beyond the marker arguments. Idempotent.
    /// </summary>
    public Task ResetActiveMobsAsync(IEnumerable<SignalkWaypoint> waypoints) =>
        RedrawActiveMobsAsync(waypoints.ToArray());

    /// <summary>
    /// The second half of <see cref="ResetAsync"/>: every waypoint but an
    /// active MOB (which <see cref="ResetActiveMobsAsync"/> drew), then the
    /// notes and regions, honouring the hidden layers. Copied before the
    /// first await, as <see cref="ResetAsync"/>. Idempotent.
    /// </summary>
    public Task ResetRestAsync(
        IEnumerable<SignalkWaypoint> waypoints,
        IEnumerable<SignalkNote> notes,
        IEnumerable<SignalkRegion> regions) =>
        AddTheRestAsync(
            waypoints.ToArray(),
            _notesVisible ? notes.ToArray() : [],
            _regionsVisible ? regions.ToArray() : []);

    private async Task RedrawActiveMobsAsync(SignalkWaypoint[] waypoints)
    {
        foreach (var wp in waypoints)
            if (wp.IsMob && wp.IsMobActive) await RedrawWaypointAsync(wp);
    }

    private async Task AddTheRestAsync(SignalkWaypoint[] waypoints, SignalkNote[] notes, SignalkRegion[] regions)
    {
        foreach (var wp in waypoints)
            if (!(wp.IsMob && wp.IsMobActive)) await AddWaypointAsync(wp);
        foreach (var n in notes) await AddNoteAsync(n);
        foreach (var r in regions) await AddRegionAsync(r);
    }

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
    // check is just defensive.
    private Task AddNoteAsync(SignalkNote n) =>
        n.Position is not null
            ? _resourceJs.AddNoteMarkerAsync(
                n.Id, n.Position.Latitude, n.Position.Longitude,
                n.Title, n.Description,
                n.CreatedAt?.ToString("o", System.Globalization.CultureInfo.InvariantCulture))
            : Task.CompletedTask;

    // Region polygons: OuterRings is in Leaflet [lat, lon] order already,
    // one ring per polygon (MultiPolygon produces multiple). Without a valid
    // one there is nothing to draw; RegionFlawNotices tells the helm.
    private Task AddRegionAsync(SignalkRegion r) =>
        r.OuterRings.Count > 0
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
        if (wp.Latitude is null || wp.Longitude is null) return;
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
        await _resourceJs.RemoveNoteMarkerAsync(note.Id);
        await AddNoteAsync(note);
    }

    /// <summary>Re-render a region polygon after a store delta. Same
    /// hidden-layer guard as notes. One that no longer has a valid outline
    /// leaves the chart, as it leaves the hazard alarm.</summary>
    public async Task RedrawRegionAsync(SignalkRegion region)
    {
        if (!_regionsVisible) return;
        await _resourceJs.RemoveRegionAsync(region.Id);
        await AddRegionAsync(region);
    }

    /// <summary>Drop a waypoint marker after a store-side delete.</summary>
    public Task DropWaypointAsync(string id)
    {
        _mobRaiseTime.Forget(id);
        return _resourceJs.RemoveWaypointMarkerAsync(id);
    }

    /// <summary>Drop a note marker after a store-side delete.</summary>
    public Task DropNoteAsync(string id) => _resourceJs.RemoveNoteMarkerAsync(id);

    /// <summary>Drop a region polygon after a store-side delete.</summary>
    public Task DropRegionAsync(string id) => _resourceJs.RemoveRegionAsync(id);

    /// <summary>
    /// Show / hide the notes layer. Hide tears down every marker via
    /// <c>clearNotes</c>; show re-pushes the supplied collection (the
    /// page passes its current loadedNotes since the controller
    /// doesn't own that state).
    /// </summary>
    public async Task SetNotesVisibleAsync(bool visible, IEnumerable<SignalkNote> notes)
    {
        _notesVisible = visible;
        if (visible)
        {
            // Snapshot: see DrawAllAsync.
            foreach (var n in notes.ToArray()) await AddNoteAsync(n);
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
            // Snapshot: see DrawAllAsync.
            foreach (var r in regions.ToArray()) await AddRegionAsync(r);
        }
        else
        {
            await _resourceJs.ClearRegionsAsync();
        }
    }
}
