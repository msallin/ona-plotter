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
/// the leg distances and the drag of one vertex. The renderer draws from
/// it and feeds the helm's taps and drags back in; nothing here knows
/// about a map or a screen.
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
/// costs two haversines.</para>
///
/// <para>Every mutation returns whether it changed anything and bumps
/// <see cref="Version"/> when it did, so a renderer redraws only on a new
/// version. A non-finite position throws before anything else is
/// checked; edits while the session is not active are then ignored. Each
/// edit is noted as what takes it back (<see cref="Undo"/>), a drag once it
/// ends. A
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

    private readonly List<RouteVertex> _vertices = [];
    private readonly List<double> _legMeters = [];
    private readonly List<EditStep> _steps = [];
    private VertexDrag _drag;

    private enum StepKind { Insert, Remove, Move, Reverse }

    /// <summary>What one edit did.</summary>
    /// <param name="Kind">The edit.</param>
    /// <param name="Index">The vertex's index; not used for a reversal.</param>
    /// <param name="Before">The vertex as it was before a removal or a
    /// move.</param>
    private readonly record struct EditStep(StepKind Kind, int Index = 0, RouteVertex Before = default);

    /// <summary>True from the start of the edit until it is stopped. The
    /// Map page defers a map engine reinit while an edit is active.</summary>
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

    /// <summary>True when the route has legs and no more than
    /// <see cref="MaxLegLabels"/> of them.</summary>
    public bool ShowsLegLabels => _legMeters.Count is > 0 and <= MaxLegLabels;

    /// <summary>Whether there is an edit to take back.</summary>
    public bool CanUndo => _steps.Count > 0;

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

    /// <summary>Ends the edit and forgets everything in it.</summary>
    public void Stop() => Reset();

    /// <summary>A tap: on the route's line it inserts a vertex there, else
    /// it appends one.</summary>
    public bool Tap(double lat, double lon, bool onLine) => onLine ? InsertOnSegment(lat, lon) : Add(lat, lon);

    /// <summary>Appends a vertex (a tap on open chart).</summary>
    public bool Add(double lat, double lon)
    {
        EditGeometry.RequireFinite(lat, lon);
        if (!IsActive) return false;
        BeginEdit();
        _steps.Add(new(StepKind.Insert, _vertices.Count));
        InsertVertex(_vertices.Count, new RouteVertex(lat, lon, RouteVertex.Added));
        return true;
    }

    /// <summary>
    /// Inserts a vertex at the tapped position into the leg closest to it
    /// (a tap on the route line). Needs at least two vertices.
    /// </summary>
    public bool InsertOnSegment(double lat, double lon)
    {
        EditGeometry.RequireFinite(lat, lon);
        if (!IsActive || _vertices.Count < 2) return false;
        BeginEdit();
        int index = EditGeometry.NearestLeg(Vertices, lat, lon) + 1;
        _steps.Add(new(StepKind.Insert, index));
        InsertVertex(index, new RouteVertex(lat, lon, RouteVertex.Added));
        return true;
    }

    /// <summary>Removes the vertex at <paramref name="index"/>; an index
    /// out of range changes nothing.</summary>
    public bool Remove(int index)
    {
        if (!IsActive || (uint)index >= (uint)_vertices.Count) return false;
        BeginEdit();
        _steps.Add(new(StepKind.Remove, index, _vertices[index]));
        RemoveVertex(index);
        return true;
    }

    /// <summary>Flips the route's direction, origins with it. Needs at
    /// least two vertices.</summary>
    public bool Reverse()
    {
        if (!IsActive || _vertices.Count < 2) return false;
        BeginEdit();
        _steps.Add(new(StepKind.Reverse));
        ReverseVertices();
        return true;
    }

    /// <summary>
    /// Takes the last edit back: the route is as it was before it, origins
    /// included. During a drag it cancels the drag instead. False when there is
    /// nothing to take back; it goes back to the route as loaded and no
    /// further.
    /// </summary>
    public bool Undo()
    {
        if (!IsActive) return false;
        if (_drag.IsActive) return CancelDrag();
        if (_steps.Count == 0) return false;
        EditStep step = _steps[^1];
        _steps.RemoveAt(_steps.Count - 1);
        switch (step.Kind)
        {
            case StepKind.Insert: RemoveVertex(step.Index); break;
            case StepKind.Remove: InsertVertex(step.Index, step.Before); break;
            case StepKind.Move:
                _vertices[step.Index] = step.Before;
                UpdateLegsAround(step.Index);
                Version++;
                break;
            default: ReverseVertices(); break;
        }
        return true;
    }

    /// <summary>Starts dragging the vertex at <paramref name="index"/>; a
    /// drag already in progress is committed first.</summary>
    public bool BeginDrag(int index)
    {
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
        if (!_drag.IsActive) return false;
        int index = _drag.Index;
        ref RouteVertex v = ref CollectionsMarshal.AsSpan(_vertices)[index];
        if (v.Lat == lat && v.Lon == lon) return false;
        v = v with { Lat = lat, Lon = lon };
        UpdateLegsAround(index);
        Version++;
        return true;
    }

    /// <summary>Ends the drag where the vertex is.</summary>
    public bool EndDrag()
    {
        if (!_drag.IsActive) return false;
        RouteVertex v = _vertices[_drag.Index];
        if (v.Lat != _drag.OriginLat || v.Lon != _drag.OriginLon)
            _steps.Add(new(StepKind.Move, _drag.Index, v with { Lat = _drag.OriginLat, Lon = _drag.OriginLon }));
        _drag.End();
        Version++;
        return true;
    }

    /// <summary>Ends the drag with the vertex back where it started.</summary>
    public bool CancelDrag()
    {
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
    /// A copy of the vertices and their origins in one read, and whether
    /// there is an edit to take back, the shape of
    /// <c>IEditLayer.GetEditRouteState</c>, so a geometry is never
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
        return new RouteEditState(coords, origins, CanUndo);
    }

    // Back to an inactive, empty session; a version only when something
    // drawn goes away.
    private void Reset()
    {
        bool drawn = IsActive || _vertices.Count > 0 || _drag.IsActive;
        IsActive = false;
        _vertices.Clear();
        _legMeters.Clear();
        _steps.Clear();
        _drag.End();
        if (drawn) Version++;
    }

    // A structural edit or a new drag starts by ending a drag in progress.
    private void BeginEdit() => EndDrag();

    // Leg k joins vertex k and k + 1, so an insert at index replaces the leg
    // that spanned the gap with the two legs on either side of the new vertex.
    private void InsertVertex(int index, RouteVertex vertex)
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

    private void RemoveVertex(int index)
    {
        _vertices.RemoveAt(index);
        // The two legs meeting at the vertex become one joining its neighbours.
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

    // Rebuilt, not reversed: a leg is always measured from its lower vertex, so
    // the values stay a pure function of the vertices.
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
}
