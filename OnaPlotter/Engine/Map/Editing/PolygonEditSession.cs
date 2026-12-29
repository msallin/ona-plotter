using System.Runtime.InteropServices;

namespace OnaPlotter.Engine.Map.Editing;

/// <summary>A polygon-edit vertex, in decimal degrees.</summary>
public readonly record struct PolygonVertex(double Lat, double Lon) : IGeoVertex;

/// <summary>What a polygon edit draws for its vertex count.</summary>
public enum PolygonEditShape
{
    /// <summary>Fewer than two vertices: the markers only.</summary>
    None,

    /// <summary>Two vertices: a preview line between them.</summary>
    Line,

    /// <summary>Three or more: the closed, filled polygon.</summary>
    Polygon,
}

/// <summary>
/// The model behind the region (polygon) editor: an open ring of
/// vertices (the closing vertex is implied, never stored), the drag of one
/// vertex, and the edit bar's Undo, which removes the last vertex in ring
/// order. Vertex count and area are derived by the page from
/// <see cref="ToCoords"/> through <c>PolygonGeometry</c>.
///
/// <para>Every mutation returns whether it changed anything and bumps
/// <see cref="Version"/> when it did. A non-finite position throws before
/// anything else is checked; edits while the session is not active are
/// then ignored. A structural edit during a drag ends the drag first,
/// with the vertex where it is. The per-move path (<see cref="DragTo"/>)
/// allocates nothing. Single-threaded: the renderer's UI thread owns the
/// session.</para>
/// </summary>
public sealed class PolygonEditSession : IEditSession
{
    private readonly List<PolygonVertex> _vertices = [];
    private VertexDrag _drag;

    /// <summary>True from the start of the edit until it is stopped. The
    /// Map page defers a map engine reinit while an edit is active.</summary>
    public bool IsActive { get; private set; }

    /// <summary>Bumped by every change a renderer draws: the vertices,
    /// the drag ghost and the active flag.</summary>
    public long Version { get; private set; }

    public int Count => _vertices.Count;

    /// <summary>The ring's vertices in order, without the closing
    /// duplicate. Valid until the next mutation.</summary>
    public ReadOnlySpan<PolygonVertex> Vertices => CollectionsMarshal.AsSpan(_vertices);

    public PolygonEditShape Shape => _vertices.Count switch
    {
        >= 3 => PolygonEditShape.Polygon,
        2 => PolygonEditShape.Line,
        _ => PolygonEditShape.None,
    };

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
            PolygonVertex v = _vertices[_drag.Index];
            return _drag.DeltaMeters(v.Lat, v.Lon);
        }
    }

    /// <summary>Starts a fresh, empty region.</summary>
    public void Start()
    {
        Reset();
        IsActive = true;
        Version++;
    }

    /// <summary>
    /// Starts editing an existing region from its outer ring's
    /// <c>[lat, lon]</c> rows, without the closing duplicate (the caller
    /// drops it). The rows are copied; this is also how an edit read with
    /// <see cref="ToCoords"/> is restored. A malformed row (null, short or
    /// non-finite) throws before anything changes.
    /// </summary>
    public void Load(ReadOnlySpan<double[]> coords)
    {
        for (int i = 0; i < coords.Length; i++)
            EditGeometry.RequireLatLonRow(coords[i], i, nameof(coords));
        Reset();
        IsActive = true;
        foreach (double[] row in coords) _vertices.Add(new PolygonVertex(row[0], row[1]));
        Version++;
    }

    /// <summary>Ends the edit and forgets everything in it.</summary>
    public void Stop() => Reset();

    /// <summary>A tap: it appends a vertex, also on the outline.</summary>
    public bool Tap(double lat, double lon, bool onLine) => Add(lat, lon);

    /// <summary>Appends a vertex (a tap on the chart).</summary>
    public bool Add(double lat, double lon)
    {
        EditGeometry.RequireFinite(lat, lon);
        if (!IsActive) return false;
        EndDrag();
        _vertices.Add(new PolygonVertex(lat, lon));
        Version++;
        return true;
    }

    /// <summary>The edit bar's Undo: removes the last vertex in ring
    /// order. During a drag it cancels the drag instead, as the route
    /// editor's Undo does. False when there is nothing to take back.</summary>
    public bool UndoLastVertex()
    {
        if (!IsActive) return false;
        if (_drag.IsActive) return CancelDrag();
        if (_vertices.Count == 0) return false;
        _vertices.RemoveAt(_vertices.Count - 1);
        Version++;
        return true;
    }

    /// <summary>Removes the vertex at <paramref name="index"/>; an index
    /// out of range changes nothing.</summary>
    public bool Remove(int index)
    {
        if (!IsActive || (uint)index >= (uint)_vertices.Count) return false;
        EndDrag();
        _vertices.RemoveAt(index);
        Version++;
        return true;
    }

    /// <summary>Starts dragging the vertex at <paramref name="index"/>; a
    /// drag already in progress ends first.</summary>
    public bool BeginDrag(int index)
    {
        if (!IsActive || (uint)index >= (uint)_vertices.Count) return false;
        EndDrag();
        PolygonVertex v = _vertices[index];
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
        ref PolygonVertex v = ref CollectionsMarshal.AsSpan(_vertices)[_drag.Index];
        if (v.Lat == lat && v.Lon == lon) return false;
        v = new PolygonVertex(lat, lon);
        Version++;
        return true;
    }

    /// <summary>Ends the drag where the vertex is.</summary>
    public bool EndDrag()
    {
        if (!_drag.IsActive) return false;
        _drag.End();
        Version++;
        return true;
    }

    /// <summary>Ends the drag with the vertex back where it started.</summary>
    public bool CancelDrag()
    {
        if (!_drag.IsActive) return false;
        CollectionsMarshal.AsSpan(_vertices)[_drag.Index] = new PolygonVertex(_drag.OriginLat, _drag.OriginLon);
        _drag.End();
        Version++;
        return true;
    }

    /// <summary>A copy of the ring as <c>[lat, lon]</c> rows, the shape of
    /// <c>IEditLayer.GetPolygonEditCoords</c> (open ring, no closing
    /// duplicate).</summary>
    public double[][] ToCoords()
    {
        var coords = new double[_vertices.Count][];
        for (int i = 0; i < coords.Length; i++)
        {
            PolygonVertex v = _vertices[i];
            coords[i] = [v.Lat, v.Lon];
        }
        return coords;
    }

    // Back to an inactive, empty session; a version only when something
    // drawn goes away.
    private void Reset()
    {
        bool drawn = IsActive || _vertices.Count > 0 || _drag.IsActive;
        IsActive = false;
        _vertices.Clear();
        _drag.End();
        if (drawn) Version++;
    }
}
