using System.Runtime.InteropServices;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Editing;

/// <summary>
/// A point of the measure ruler. A vessel point (<see cref="IsVessel"/>)
/// is anchored to the own boat: its position is the boat's and follows it
/// as it moves.
/// </summary>
public readonly record struct MeasurePoint(double Lat, double Lon, bool IsVessel) : IGeoVertex;

/// <summary>
/// One leg of the ruler, from point <c>k</c> to <c>k + 1</c>: its
/// great-circle length, its initial bearing (degrees true, 0..360) and the
/// ruler's length up to and including it. The label for leg <c>k</c> sits
/// at point <c>k + 1</c>.
/// </summary>
public readonly record struct MeasureLeg(double Meters, double BearingDeg, double TotalMeters)
{
    /// <summary>False for a leg to or from a boat without a fix, which has
    /// no length and no bearing (NaN), nor a total from there on.</summary>
    public bool IsKnown => !double.IsNaN(Meters);
}

/// <summary>
/// The model behind the measure tool: a multi-leg ruler whose points are
/// fixed on the chart or anchored to the own boat, so the helm can answer
/// both "how far is that island from where I am?" and "how long is this
/// planned leg?". Taps add points, a tap on a leg inserts one into it, a
/// fixed point can be dragged (a vessel point follows the boat instead),
/// and clearing the ruler keeps the tool active.
///
/// <para>A vessel point stores the boat's latest position, which
/// <see cref="SetBoatPosition"/> keeps current, so <see cref="Points"/>
/// always holds where every point is drawn. Without a fix there is no
/// boat to anchor to, so no vessel point can be added: a ruler from a
/// made-up position would show a real-looking bearing and distance. A
/// vessel point whose boat has no fix (<see cref="LoseBoatPosition"/>, or
/// <see cref="Restore"/> before the first one) stays where the boat was
/// last, and its legs are not measured (<see cref="MeasureLeg.IsKnown"/>)
/// until the next fix moves it.</para>
///
/// <para>Every mutation bumps <see cref="Version"/> when it changed
/// anything. A non-finite position from the helm (tap or drag) throws, even
/// while the tool is off; other edits are then ignored. A non-finite fix is
/// always ignored. A structural edit during a drag ends the drag first.
/// <see cref="Legs"/> are recomputed in one pass over the ruler (a
/// haversine and a bearing per leg) at most once per version, which a ruler
/// of a few points affords on every drag frame. The per-move path
/// (<see cref="DragTo"/>, then <see cref="Legs"/>) and the per-fix path
/// (<see cref="SetBoatPosition"/>) allocate nothing once the ruler's lists
/// have grown to size.
/// Single-threaded: the renderer's UI thread owns the session.</para>
/// </summary>
public sealed class MeasureSession : IEditSession
{
    private readonly List<MeasurePoint> _points = [];
    private readonly List<MeasureLeg> _legs = [];
    private long _legsVersion = -1;
    private double _boatLat;
    private double _boatLon;
    private VertexDrag _drag;
    private bool _suppressNextMapClick;

    /// <summary>True while the tool is on, with or without points. The
    /// Map page defers a map engine reset while it is.</summary>
    public bool IsActive { get; private set; }

    /// <summary>Bumped by every change a renderer draws: the points, the
    /// drag ghost and the active flag.</summary>
    public long Version { get; private set; }

    /// <summary>True from a finite boat position until
    /// <see cref="LoseBoatPosition"/>.</summary>
    public bool HasBoatPosition { get; private set; }

    public int Count => _points.Count;

    /// <summary>The ruler's points in order, at the positions they are
    /// drawn. Valid until the next mutation.</summary>
    public ReadOnlySpan<MeasurePoint> Points => CollectionsMarshal.AsSpan(_points);

    /// <summary>One leg per pair of consecutive points (none below two
    /// points). Valid until the next mutation.</summary>
    public ReadOnlySpan<MeasureLeg> Legs
    {
        get
        {
            if (_legsVersion != Version) RebuildLegs();
            return CollectionsMarshal.AsSpan(_legs);
        }
    }

    /// <summary>The ruler's whole length in metres, NaN while a leg is not
    /// known.</summary>
    public double TotalMeters
    {
        get
        {
            ReadOnlySpan<MeasureLeg> legs = Legs;
            return legs.IsEmpty ? 0.0 : legs[^1].TotalMeters;
        }
    }

    public bool IsDragging => _drag.IsActive;

    /// <summary>The point being dragged, or -1.</summary>
    public int DragIndex => _drag.Index;

    /// <summary>Where the dragged point started: the ghost's position.
    /// Meaningful only while <see cref="IsDragging"/>.</summary>
    public double DragOriginLat => _drag.OriginLat;

    /// <inheritdoc cref="DragOriginLat"/>
    public double DragOriginLon => _drag.OriginLon;

    /// <summary>How far the dragged point is from where it started, in
    /// metres; 0 with no drag.</summary>
    public double DragDeltaMeters
    {
        get
        {
            if (!_drag.IsActive) return 0.0;
            MeasurePoint p = _points[_drag.Index];
            return _drag.DeltaMeters(p.Lat, p.Lon);
        }
    }

    /// <summary>
    /// Turns the tool on or off. Turning it off clears the ruler; turning
    /// on a tool that is already on keeps it.
    /// </summary>
    public bool SetActive(bool active)
    {
        _suppressNextMapClick = false;
        if (active == IsActive) return false;
        if (!active) ClearCore();
        IsActive = active;
        Version++;
        return true;
    }

    /// <summary>
    /// The own boat's latest position, kept even while the tool is off for
    /// the next vessel point. Moves every vessel point. A non-finite fix
    /// (a lost or garbled position) is ignored and the last good one
    /// stays.
    /// </summary>
    public bool SetBoatPosition(double lat, double lon)
    {
        if (!double.IsFinite(lat) || !double.IsFinite(lon)) return false;
        if (HasBoatPosition && lat == _boatLat && lon == _boatLon) return false;
        _boatLat = lat;
        _boatLon = lon;
        HasBoatPosition = true;
        bool moved = false;
        Span<MeasurePoint> points = CollectionsMarshal.AsSpan(_points);
        for (int i = 0; i < points.Length; i++)
        {
            if (!points[i].IsVessel) continue;
            points[i] = new MeasurePoint(lat, lon, IsVessel: true);
            moved = true;
        }
        if (moved) Version++;
        return moved;
    }

    /// <summary>
    /// The boat's position is lost or stale: vessel points stay where they
    /// are, the legs at them are no longer measured, and no vessel point can
    /// be added until the next fix. True when that changes what is drawn.
    /// </summary>
    public bool LoseBoatPosition()
    {
        if (!HasBoatPosition) return false;
        HasBoatPosition = false;
        foreach (MeasurePoint p in _points)
        {
            if (!p.IsVessel) continue;
            Version++;
            return true;
        }
        return false;
    }

    /// <summary>Appends a fixed point (a tap on the chart).</summary>
    public bool Add(double lat, double lon)
    {
        EditGeometry.RequireFinite(lat, lon);
        _suppressNextMapClick = false;
        if (!IsActive) return false;
        BeginEdit();
        _points.Add(new MeasurePoint(lat, lon, IsVessel: false));
        Version++;
        return true;
    }

    /// <summary>Appends a point anchored to the own boat (a tap on the boat
    /// while measuring). False without a boat position.</summary>
    public bool AddVessel()
    {
        _suppressNextMapClick = false;
        if (!IsActive || !HasBoatPosition) return false;
        BeginEdit();
        _points.Add(new MeasurePoint(_boatLat, _boatLon, IsVessel: true));
        Version++;
        return true;
    }

    /// <summary>"Measure to here": a fresh two-point ruler from the own
    /// boat to the given position, with the tool on so further taps extend
    /// it. Without a boat position the ruler starts at the given position
    /// instead, and false says that nothing was measured from the
    /// boat.</summary>
    public bool FromVesselTo(double lat, double lon)
    {
        EditGeometry.RequireFinite(lat, lon);
        _suppressNextMapClick = false;
        StartFresh();
        bool fromBoat = AddVessel();
        Add(lat, lon);
        return fromBoat;
    }

    /// <summary>"Measure from here": a fresh ruler holding the given
    /// position, with the tool on so the next tap adds the endpoint.</summary>
    public bool FromPoint(double lat, double lon)
    {
        EditGeometry.RequireFinite(lat, lon);
        _suppressNextMapClick = false;
        StartFresh();
        Add(lat, lon);
        return true;
    }

    /// <summary>
    /// Inserts a fixed point at the tapped position into the leg closest
    /// to it, judged at the points' current positions (a tap on the ruler),
    /// and arms <see cref="ConsumeSuppressNextMapClick"/>. Needs at least
    /// two points.
    /// </summary>
    public bool InsertOnSegment(double lat, double lon)
    {
        EditGeometry.RequireFinite(lat, lon);
        _suppressNextMapClick = false;
        if (!IsActive || _points.Count < 2) return false;
        BeginEdit();
        int index = EditGeometry.NearestLeg(Points, lat, lon) + 1;
        _points.Insert(index, new MeasurePoint(lat, lon, IsVessel: false));
        _suppressNextMapClick = true;
        Version++;
        return true;
    }

    /// <summary>
    /// True once, right after <see cref="InsertOnSegment"/>, for a
    /// renderer that sees one tap twice: first as a click on the ruler, then
    /// as a click on the chart, which would also append a point. It asks
    /// this on the chart click and skips the append. Any other edit call,
    /// refused or not, disarms it (a position fix is not an edit), so a flag
    /// whose chart click went elsewhere never eats a later tap. A renderer
    /// that resolves each tap once does not call it.
    /// </summary>
    public bool ConsumeSuppressNextMapClick()
    {
        if (!_suppressNextMapClick) return false;
        _suppressNextMapClick = false;
        return true;
    }

    /// <summary>Removes every point and keeps the tool on (a long-press
    /// while measuring). False when the ruler is already empty.</summary>
    public bool Clear()
    {
        _suppressNextMapClick = false;
        bool changed = _points.Count > 0 || _drag.IsActive;
        ClearCore();
        if (changed) Version++;
        return changed;
    }

    /// <summary>True for a fixed point: a vessel point follows the boat, so
    /// a drag would fight the next position fix.</summary>
    public bool IsDraggable(int index) =>
        (uint)index < (uint)_points.Count && !_points[index].IsVessel;

    /// <summary>Starts dragging the fixed point at
    /// <paramref name="index"/>; a drag already in progress ends first.
    /// False for a vessel point.</summary>
    public bool BeginDrag(int index)
    {
        _suppressNextMapClick = false;
        if (!IsActive || !IsDraggable(index)) return false;
        BeginEdit();
        MeasurePoint p = _points[index];
        _drag.Begin(index, p.Lat, p.Lon);
        Version++;
        return true;
    }

    /// <summary>Moves the dragged point. Allocates nothing; false with no
    /// drag or no movement.</summary>
    public bool DragTo(double lat, double lon)
    {
        EditGeometry.RequireFinite(lat, lon);
        _suppressNextMapClick = false;
        if (!_drag.IsActive) return false;
        ref MeasurePoint p = ref CollectionsMarshal.AsSpan(_points)[_drag.Index];
        if (p.Lat == lat && p.Lon == lon) return false;
        p = new MeasurePoint(lat, lon, IsVessel: false);
        Version++;
        return true;
    }

    /// <summary>Ends the drag where the point is.</summary>
    public bool EndDrag()
    {
        _suppressNextMapClick = false;
        if (!_drag.IsActive) return false;
        _drag.End();
        Version++;
        return true;
    }

    /// <summary>Ends the drag with the point back where it started.</summary>
    public bool CancelDrag()
    {
        _suppressNextMapClick = false;
        if (!_drag.IsActive) return false;
        CollectionsMarshal.AsSpan(_points)[_drag.Index] = new MeasurePoint(_drag.OriginLat, _drag.OriginLon, IsVessel: false);
        _drag.End();
        Version++;
        return true;
    }

    /// <summary>A copy of the ruler's points, for reading the
    /// measurement before a map engine reset.</summary>
    public MeasurePoint[] ToPoints() => Points.ToArray();

    /// <summary>
    /// Brings back a ruler read with <see cref="ToPoints"/> and turns the
    /// tool on. Vessel points take the boat's current position, or keep
    /// their saved one until the first fix. A non-finite point throws
    /// before anything changes.
    /// </summary>
    public void Restore(ReadOnlySpan<MeasurePoint> points)
    {
        _suppressNextMapClick = false;
        foreach (MeasurePoint p in points) EditGeometry.RequireFinite(p.Lat, p.Lon);
        StartFresh();
        foreach (MeasurePoint p in points)
        {
            _points.Add(p.IsVessel && HasBoatPosition
                ? new MeasurePoint(_boatLat, _boatLon, IsVessel: true)
                : p);
        }
    }

    // A structural edit or a new drag starts by ending a drag in progress.
    private void BeginEdit() => EndDrag();

    private void StartFresh()
    {
        ClearCore();
        IsActive = true;
        Version++;
    }

    private void ClearCore()
    {
        _points.Clear();
        _drag.End();
        _suppressNextMapClick = false;
    }

    private void RebuildLegs()
    {
        _legs.Clear();
        ReadOnlySpan<MeasurePoint> points = Points;
        double total = 0;
        for (int k = 0; k < points.Length - 1; k++)
        {
            MeasurePoint a = points[k];
            MeasurePoint b = points[k + 1];
            bool known = HasBoatPosition || !(a.IsVessel || b.IsVessel);
            double meters = known ? GeoMath.HaversineMeters(a.Lat, a.Lon, b.Lat, b.Lon) : double.NaN;
            double bearing = known ? GeoMath.BearingDeg(a.Lat, a.Lon, b.Lat, b.Lon) : double.NaN;
            total += meters;
            _legs.Add(new MeasureLeg(meters, bearing, total));
        }
        _legsVersion = Version;
    }
}
