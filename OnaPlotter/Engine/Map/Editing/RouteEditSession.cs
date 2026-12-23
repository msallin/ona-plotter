using System.Runtime.InteropServices;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Editing;

/// <summary>
/// A route-edit vertex: its position and its <see cref="Origin"/>, the
/// index it had in the route as loaded, or <see cref="Added"/> for a
/// vertex added during this edit.
/// </summary>
public readonly record struct RouteVertex(double Lat, double Lon, int Origin) : IGeoVertex
{
    /// <summary>The origin of a vertex added during the edit.</summary>
    public const int Added = -1;
}

/// <summary>
/// The model behind the route editor: the vertices with their origins,
/// the leg distances, the drag of one vertex and an undo history. The
/// renderer draws from it and feeds the helm's taps and drags back in;
/// nothing here knows about a map or a screen.
///
/// <para>Origins let the page map the source route's point names and
/// descriptions onto the saved geometry (<c>RoutePointMetaMerge</c>), so
/// every edit keeps them in step with the vertices:</para>
/// <code>
/// load [A, B, C] -> [0, 1, 2]; insert X after A -> [0, -1, 1, 2];
/// remove B -> [0, -1, 2]; reverse -> [2, -1, 0]
/// </code>
///
/// <para>Leg <c>k</c> runs from vertex <c>k</c> to <c>k + 1</c>. Its
/// distance is computed once per change of its two ends, so a drag move
/// costs two haversines. <see cref="TotalMeters"/> re-sums the legs in
/// order once per version (additions only, a few microseconds for a
/// 4000-leg import), which keeps it bit-identical to
/// <c>RouteProgress.TotalDistanceMeters</c>. Every leg is a pure function
/// of its two vertices, which is what lets <see cref="Undo"/> restore the
/// previous state bit for bit.</para>
///
/// <para>Every mutation returns whether it changed anything and bumps
/// <see cref="Version"/> when it did, so a renderer redraws only on a new
/// version. A non-finite position throws before anything else is
/// checked; edits while the session is not active are then ignored. A
/// structural edit (add, insert, remove, reverse, a new drag) during a
/// drag commits the drag first, so a drag index never goes stale. The
/// per-move path (<see cref="DragTo"/>) allocates nothing.
/// Single-threaded: the renderer's UI thread owns the session.</para>
/// </summary>
public sealed class RouteEditSession : IEditSession
{
    /// <summary>Above this many legs the route shows no leg labels: an
    /// imported GPX track of thousands of legs would overlap its labels
    /// into an unreadable band at any zoom that shows the route.
    /// Hand-planned routes stay far below it.</summary>
    public const int MaxLegLabels = 200;

    /// <summary>Edit steps <see cref="Undo"/> can take back. Older steps
    /// are dropped first.</summary>
    public const int UndoDepth = 256;

    private readonly List<RouteVertex> _vertices = [];
    private readonly List<double> _legMeters = [];
    private readonly UndoStep[] _undo = new UndoStep[UndoDepth];
    private int _undoStart;
    private int _undoCount;
    private VertexDrag _drag;
    private bool _suppressNextMapClick;
    private double _totalMeters;
    private long _totalVersion = -1;

    /// <summary>True from the start of the edit until it is stopped. The
    /// Map page defers a map engine reset while an edit is active.</summary>
    public bool IsActive { get; private set; }

    /// <summary>Bumped by every change a renderer draws: the vertices,
    /// the drag ghost and the active flag.</summary>
    public long Version { get; private set; }

    public int Count => _vertices.Count;

    /// <summary>The vertices in route order. Valid until the next
    /// mutation.</summary>
    public ReadOnlySpan<RouteVertex> Vertices => CollectionsMarshal.AsSpan(_vertices);

    /// <summary>Great-circle length of each leg in metres, one fewer than
    /// <see cref="Count"/> (none below two vertices). Valid until the next
    /// mutation.</summary>
    public ReadOnlySpan<double> LegMeters => CollectionsMarshal.AsSpan(_legMeters);

    /// <summary>The route's length in metres, the in-order sum of
    /// <see cref="LegMeters"/>. Summed once per <see cref="Version"/>.</summary>
    public double TotalMeters
    {
        get
        {
            if (_totalVersion != Version)
            {
                double sum = 0;
                foreach (double leg in LegMeters) sum += leg;
                _totalMeters = sum;
                _totalVersion = Version;
            }
            return _totalMeters;
        }
    }

    /// <summary>True when the route has legs and no more than
    /// <see cref="MaxLegLabels"/> of them.</summary>
    public bool ShowsLegLabels => _legMeters.Count is > 0 and <= MaxLegLabels;

    public bool CanUndo => IsActive && (_drag.IsActive || _undoCount > 0);

    public bool IsDragging => _drag.IsActive;

    /// <summary>The vertex being dragged, or -1.</summary>
    public int DragIndex => _drag.Index;

    /// <summary>Where the dragged vertex started: the ghost's position.
    /// Meaningful only while <see cref="IsDragging"/>.</summary>
    public double DragOriginLat => _drag.OriginLat;

    /// <inheritdoc cref="DragOriginLat"/>
    public double DragOriginLon => _drag.OriginLon;

    /// <summary>How far the dragged vertex is from where it started, in
    /// metres; 0 with no drag.</summary>
    public double DragDeltaMeters
    {
        get
        {
            if (!_drag.IsActive) return 0.0;
            RouteVertex v = _vertices[_drag.Index];
            return _drag.DeltaMeters(v.Lat, v.Lon);
        }
    }

    /// <summary>Starts a fresh, empty route.</summary>
    public void Start()
    {
        Reset();
        IsActive = true;
        Version++;
    }

    /// <summary>
    /// Starts editing an existing route from its <c>[lat, lon]</c> rows.
    /// The rows are copied and every vertex's origin is its index. A
    /// malformed row (null, short or non-finite) throws before anything
    /// changes.
    /// </summary>
    public void Load(ReadOnlySpan<double[]> coords)
    {
        for (int i = 0; i < coords.Length; i++)
            EditGeometry.RequireLatLonRow(coords[i], i, nameof(coords));
        Reset();
        IsActive = true;
        for (int i = 0; i < coords.Length; i++)
            _vertices.Add(new RouteVertex(coords[i][0], coords[i][1], i));
        RebuildLegs();
        Version++;
    }

    /// <summary>
    /// Brings back an edit read earlier with <see cref="ToEditState"/>,
    /// origins included, for example after the map engine was reset. The
    /// undo history starts empty. Throws before anything changes when a
    /// row is malformed, the two arrays differ in length, or an origin is
    /// below <see cref="RouteVertex.Added"/> or appears twice (one source
    /// point's name would land on two vertices).
    /// </summary>
    public void Restore(RouteEditState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        double[][] coords = state.Coords;
        int[] origins = state.Origins;
        ArgumentNullException.ThrowIfNull(coords, nameof(state));
        ArgumentNullException.ThrowIfNull(origins, nameof(state));
        if (coords.Length != origins.Length)
            throw new ArgumentException($"{coords.Length} coordinates but {origins.Length} origins", nameof(state));
        var seen = new HashSet<int>();
        for (int i = 0; i < coords.Length; i++)
        {
            EditGeometry.RequireLatLonRow(coords[i], i, nameof(state));
            if (origins[i] < RouteVertex.Added)
                throw new ArgumentException($"origin {i} is {origins[i]}", nameof(state));
            if (origins[i] != RouteVertex.Added && !seen.Add(origins[i]))
                throw new ArgumentException($"origin {origins[i]} appears twice", nameof(state));
        }
        Reset();
        IsActive = true;
        for (int i = 0; i < coords.Length; i++)
            _vertices.Add(new RouteVertex(coords[i][0], coords[i][1], origins[i]));
        RebuildLegs();
        Version++;
    }

    /// <summary>Ends the edit and forgets everything in it.</summary>
    public void Stop() => Reset();

    /// <summary>Appends a vertex (a tap on open chart).</summary>
    public bool Add(double lat, double lon)
    {
        EditGeometry.RequireFinite(lat, lon);
        _suppressNextMapClick = false;
        if (!IsActive) return false;
        BeginEdit();
        InsertVertex(_vertices.Count, new RouteVertex(lat, lon, RouteVertex.Added));
        return true;
    }

    /// <summary>
    /// Inserts a vertex at the tapped position into the leg closest to it
    /// (a tap on the route line), and arms
    /// <see cref="ConsumeSuppressNextMapClick"/>. Needs at least two
    /// vertices.
    /// </summary>
    public bool InsertOnSegment(double lat, double lon)
    {
        EditGeometry.RequireFinite(lat, lon);
        _suppressNextMapClick = false;
        if (!IsActive || _vertices.Count < 2) return false;
        BeginEdit();
        int index = EditGeometry.NearestLeg(Vertices, lat, lon) + 1;
        InsertVertex(index, new RouteVertex(lat, lon, RouteVertex.Added));
        _suppressNextMapClick = true;
        return true;
    }

    /// <summary>
    /// True once, right after <see cref="InsertOnSegment"/>, for a
    /// renderer that sees one tap twice: first as a click on the route
    /// line, then as a click on the chart, which would also append a
    /// vertex. It asks this on the chart click and skips the append. Any
    /// other edit call, refused or not, disarms it, so a flag whose chart
    /// click went elsewhere never eats a later tap. A renderer that
    /// resolves each tap once does not call it.
    /// </summary>
    public bool ConsumeSuppressNextMapClick()
    {
        if (!_suppressNextMapClick) return false;
        _suppressNextMapClick = false;
        return true;
    }

    /// <summary>Removes the vertex at <paramref name="index"/>; an index
    /// out of range changes nothing.</summary>
    public bool Remove(int index)
    {
        _suppressNextMapClick = false;
        if (!IsActive || (uint)index >= (uint)_vertices.Count) return false;
        BeginEdit();
        RouteVertex removed = _vertices[index];
        RemoveVertex(index);
        Push(new UndoStep(UndoKind.Removed, index, removed));
        return true;
    }

    /// <summary>Flips the route's direction, origins with it. Needs at
    /// least two vertices.</summary>
    public bool Reverse()
    {
        _suppressNextMapClick = false;
        if (!IsActive || _vertices.Count < 2) return false;
        BeginEdit();
        ReverseVertices();
        Push(new UndoStep(UndoKind.Reversed, 0, default));
        return true;
    }

    /// <summary>Starts dragging the vertex at <paramref name="index"/>; a
    /// drag already in progress is committed first.</summary>
    public bool BeginDrag(int index)
    {
        _suppressNextMapClick = false;
        if (!IsActive || (uint)index >= (uint)_vertices.Count) return false;
        BeginEdit();
        RouteVertex v = _vertices[index];
        _drag.Begin(index, v.Lat, v.Lon);
        Version++;
        return true;
    }

    /// <summary>Moves the dragged vertex. Allocates nothing; false with no
    /// drag or no movement.</summary>
    public bool DragTo(double lat, double lon)
    {
        EditGeometry.RequireFinite(lat, lon);
        _suppressNextMapClick = false;
        if (!_drag.IsActive) return false;
        int index = _drag.Index;
        ref RouteVertex v = ref CollectionsMarshal.AsSpan(_vertices)[index];
        if (v.Lat == lat && v.Lon == lon) return false;
        v = v with { Lat = lat, Lon = lon };
        UpdateLegsAround(index);
        Version++;
        return true;
    }

    /// <summary>Ends the drag where the vertex is; it becomes one undo
    /// step when the vertex moved.</summary>
    public bool EndDrag()
    {
        _suppressNextMapClick = false;
        if (!_drag.IsActive) return false;
        CommitDrag();
        return true;
    }

    /// <summary>Ends the drag with the vertex back where it started.</summary>
    public bool CancelDrag()
    {
        _suppressNextMapClick = false;
        if (!_drag.IsActive) return false;
        int index = _drag.Index;
        ref RouteVertex v = ref CollectionsMarshal.AsSpan(_vertices)[index];
        v = v with { Lat = _drag.OriginLat, Lon = _drag.OriginLon };
        UpdateLegsAround(index);
        _drag.End();
        Version++;
        return true;
    }

    /// <summary>
    /// Takes back the latest edit step: an add or insert, a removal, a
    /// finished drag or a reverse. During a drag it cancels the drag.
    /// False when there is nothing to take back.
    /// </summary>
    public bool Undo()
    {
        _suppressNextMapClick = false;
        if (!IsActive) return false;
        if (_drag.IsActive) return CancelDrag();
        if (_undoCount == 0) return false;
        _undoCount--;
        UndoStep step = _undo[(_undoStart + _undoCount) % UndoDepth];
        // When adding an UndoKind: record it where the edit happens (Push)
        // and invert it here.
        switch (step.Kind)
        {
            case UndoKind.Inserted:
                RemoveVertex(step.Index);
                break;
            case UndoKind.Removed:
                InsertVertexCore(step.Index, step.Vertex);
                break;
            case UndoKind.Moved:
                CollectionsMarshal.AsSpan(_vertices)[step.Index] = step.Vertex;
                UpdateLegsAround(step.Index);
                break;
            case UndoKind.Reversed:
                ReverseVertices();
                break;
            default:
                throw new InvalidOperationException($"unknown undo step {step.Kind}");
        }
        Version++;
        return true;
    }

    /// <summary>
    /// A copy of the vertices and their origins in one read, the shape of
    /// <c>IMapEditJs.GetEditRouteStateAsync</c>, so a geometry is never
    /// paired with the origins of a different edit step.
    /// </summary>
    public RouteEditState ToEditState()
    {
        var coords = new double[_vertices.Count][];
        var origins = new int[_vertices.Count];
        for (int i = 0; i < coords.Length; i++)
        {
            RouteVertex v = _vertices[i];
            coords[i] = [v.Lat, v.Lon];
            origins[i] = v.Origin;
        }
        return new RouteEditState(coords, origins);
    }

    // Back to an inactive, empty session; a version only when something
    // drawn goes away.
    private void Reset()
    {
        bool drawn = IsActive || _vertices.Count > 0 || _drag.IsActive;
        IsActive = false;
        _vertices.Clear();
        _legMeters.Clear();
        _undoStart = 0;
        _undoCount = 0;
        _drag.End();
        _suppressNextMapClick = false;
        if (drawn) Version++;
    }

    // A structural edit or a new drag starts by committing a drag in
    // progress.
    private void BeginEdit() => CommitDrag();

    // Records the drag in progress as one undo step (when the vertex moved)
    // and ends it.
    private void CommitDrag()
    {
        if (!_drag.IsActive) return;
        int index = _drag.Index;
        RouteVertex v = _vertices[index];
        if (v.Lat != _drag.OriginLat || v.Lon != _drag.OriginLon)
            Push(new UndoStep(UndoKind.Moved, index, v with { Lat = _drag.OriginLat, Lon = _drag.OriginLon }));
        _drag.End();
        Version++;
    }

    private void InsertVertex(int index, RouteVertex vertex)
    {
        InsertVertexCore(index, vertex);
        Push(new UndoStep(UndoKind.Inserted, index, default));
    }

    // Leg k joins vertex k and k + 1, so an insert at index replaces the leg
    // that spanned the gap with the two legs on either side of the new vertex.
    private void InsertVertexCore(int index, RouteVertex vertex)
    {
        _vertices.Insert(index, vertex);
        Version++;
        int n = _vertices.Count;
        if (n < 2) return;
        if (index == 0)
        {
            _legMeters.Insert(0, Leg(0));
        }
        else if (index == n - 1)
        {
            _legMeters.Add(Leg(n - 2));
        }
        else
        {
            _legMeters[index - 1] = Leg(index - 1);
            _legMeters.Insert(index, Leg(index));
        }
    }

    // The inverse of InsertVertexCore: the two legs meeting at the removed
    // vertex become one leg joining its neighbours.
    private void RemoveVertex(int index)
    {
        _vertices.RemoveAt(index);
        int n = _vertices.Count;
        if (n > 0)
        {
            if (index == 0)
            {
                _legMeters.RemoveAt(0);
            }
            else if (index == n)
            {
                _legMeters.RemoveAt(n - 1);
            }
            else
            {
                _legMeters.RemoveAt(index);
                _legMeters[index - 1] = Leg(index - 1);
            }
        }
        Version++;
    }

    // Recomputed, not reversed: a leg is always measured from its lower
    // vertex, so the values stay a pure function of the vertices.
    private void ReverseVertices()
    {
        CollectionsMarshal.AsSpan(_vertices).Reverse();
        RebuildLegs();
        Version++;
    }

    private void UpdateLegsAround(int index)
    {
        Span<double> legs = CollectionsMarshal.AsSpan(_legMeters);
        if (index > 0) legs[index - 1] = Leg(index - 1);
        if (index < legs.Length) legs[index] = Leg(index);
    }

    private void RebuildLegs()
    {
        _legMeters.Clear();
        for (int k = 0; k < _vertices.Count - 1; k++) _legMeters.Add(Leg(k));
    }

    private double Leg(int k)
    {
        ReadOnlySpan<RouteVertex> v = Vertices;
        return GeoMath.HaversineMeters(v[k].Lat, v[k].Lon, v[k + 1].Lat, v[k + 1].Lon);
    }

    // A full history drops its oldest step.
    private void Push(UndoStep step)
    {
        if (_undoCount == UndoDepth)
        {
            _undoStart = (_undoStart + 1) % UndoDepth;
            _undoCount--;
        }
        _undo[(_undoStart + _undoCount) % UndoDepth] = step;
        _undoCount++;
    }

    private enum UndoKind : byte
    {
        Inserted,
        Removed,
        Moved,
        Reversed,
    }

    // Inserted: the vertex added at Index. Removed: Vertex, taken from
    // Index. Moved: Vertex as it was before the drag. Reversed: no operands.
    private readonly record struct UndoStep(UndoKind Kind, int Index, RouteVertex Vertex);
}
