using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Vector;

/// <summary>From tile units to world units from the tile's north-west
/// corner.</summary>
/// <param name="Extent">The tile's side in tile units.</param>
/// <param name="Size">Its side in world units.</param>
internal readonly record struct TileScale(int Extent, double Size)
{
    // Divided first, so a point on the far edge is exactly the tile's size
    // away for any extent, where the next tile starts.
    public WorldPoint ToWorld(WorldPoint p) => new(p.X / Extent * Size, p.Y / Extent * Size);
}

/// <summary>
/// The triangles of one rule's fills, in pieces: a polygon's vertices with
/// the indices into them, or, where a polygon is too large for one batch, a
/// part of it. No piece has more than
/// <see cref="IndexedTriangles.MaxVertices"/> vertices.
/// </summary>
internal sealed class FillPieces
{
    /// <summary>How many vertices and indices a piece has.</summary>
    public readonly record struct Piece(int Vertices, int Indices);

    private readonly RecordStream<float> _vertices = new();
    private readonly RecordStream<ushort> _indices = new();
    private readonly RecordStream<Piece> _pieces = new();

    /// <summary><see cref="TriangleVertex"/> records, piece after
    /// piece.</summary>
    public ReadOnlySpan<float> Vertices => _vertices.Items;

    /// <summary>Counted from each piece's first vertex.</summary>
    public ReadOnlySpan<ushort> Indices => _indices.Items;

    public ReadOnlySpan<Piece> Pieces => _pieces.Items;

    /// <summary>The bytes there is room for without growing.</summary>
    public long Capacity => _vertices.Capacity + _indices.Capacity + _pieces.Capacity;

    /// <summary>Adds a polygon: its points, each once, and its triangles'
    /// corners among them. Returns the bytes added.</summary>
    /// <param name="points">At most
    /// <see cref="IndexedTriangles.MaxVertices"/>.</param>
    /// <param name="corners">Three points a triangle.</param>
    public long AddPolygon(ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> corners, TileScale scale, Rgba color)
    {
        long bytes = Append(points.Length, corners.Length, out var vertices, out var indices);
        for (int i = 0; i < points.Length; i++) WriteVertex(vertices, i, points[i], scale, color);
        for (int i = 0; i < corners.Length; i++) indices[i] = (ushort)corners[i];
        return bytes;
    }

    /// <summary>Adds triangles by their corners, three each. The two of a
    /// trapezoid, a b c and a c d one after the other, share a and c. Returns
    /// the bytes added.</summary>
    public long AddTriangles(ReadOnlySpan<WorldPoint> corners, TileScale scale, Rgba color)
    {
        long bytes = 0;
        while (!corners.IsEmpty)
        {
            // As many as one batch takes.
            int taken = 0, vertexCount = 0;
            while (taken < corners.Length)
            {
                int points = PointsAt(corners[taken..]);
                if (vertexCount + points > IndexedTriangles.MaxVertices) break;
                vertexCount += points;
                taken += CornersOf(points);
            }
            bytes += Append(vertexCount, indexCount: taken, out var vertices, out var indices);
            for (int at = 0, v = 0, i = 0; at < taken;)
            {
                int points = PointsAt(corners[at..]);
                for (int k = 0; k < 3; k++) WriteVertex(vertices, v + k, corners[at + k], scale, color);
                if (points == 4) WriteVertex(vertices, v + 3, corners[at + 5], scale, color);
                for (int k = 2; k < points; k++)
                {
                    indices[i++] = (ushort)v;
                    indices[i++] = (ushort)(v + k - 1);
                    indices[i++] = (ushort)(v + k);
                }
                v += points;
                at += CornersOf(points);
            }
            corners = corners[taken..];
        }
        return bytes;
    }

    // How many points the triangles that come next have: 4 for a trapezoid's
    // two, 3 for one.
    private static int PointsAt(ReadOnlySpan<WorldPoint> corners) =>
        corners.Length >= 6 && corners[3] == corners[0] && corners[4] == corners[2] ? 4 : 3;

    // Three corners a triangle, for one or a trapezoid's two.
    private static int CornersOf(int points) => 3 * (points - 2);

    private static void WriteVertex(Span<float> vertices, int vertex, WorldPoint p, TileScale scale, Rgba color)
    {
        var at = scale.ToWorld(p);
        TriangleVertex.Write(vertices.Slice(vertex * TriangleVertex.Floats, TriangleVertex.Floats), (float)at.X, (float)at.Y, color);
    }

    // Room for one more piece, to be written whole; its bytes.
    private long Append(int vertexCount, int indexCount, out Span<float> vertices, out Span<ushort> indices)
    {
        _pieces.Append(1)[0] = new Piece(vertexCount, indexCount);
        vertices = _vertices.Append(vertexCount * TriangleVertex.Floats);
        indices = _indices.Append(indexCount);
        return (long)vertices.Length * sizeof(float) + (long)indices.Length * sizeof(ushort);
    }

    public void Clear()
    {
        _vertices.Clear();
        _indices.Clear();
        _pieces.Clear();
    }

    /// <summary>Clears it and gives its room up.</summary>
    public void Release()
    {
        _vertices.Release();
        _indices.Release();
        _pieces.Release();
    }
}

/// <summary>
/// A tile's fills as batches of <see cref="IndexedTriangles"/>: every piece in
/// the order it was added, as many in a batch as its indices reach.
/// </summary>
internal sealed class TileFills
{
    private readonly RecordStream<float> _batches = new();
    private readonly RecordStream<int> _ends = new();
    // The batch being written: where it starts, how many vertices it has, and
    // its indices, which come after the last of them.
    private int _start;
    private int _vertices;
    private readonly RecordStream<ushort> _indices = new();

    /// <summary>The batches there are, but for the one still
    /// open.</summary>
    public int Count => _ends.Count;

    /// <summary>The floats of all of them.</summary>
    public int Floats => _batches.Count;

    /// <summary>The bytes there is room for without growing.</summary>
    public long Capacity => _batches.Capacity + _ends.Capacity + _indices.Capacity;

    public ReadOnlySpan<float> this[int batch] =>
        _batches.Items[(batch == 0 ? 0 : _ends.Items[batch - 1])..(_ends.Items[batch])];

    /// <summary>Adds a rule's pieces after those there.</summary>
    public void Add(FillPieces fills)
    {
        int vertex = 0, index = 0;
        foreach (var piece in fills.Pieces)
        {
            if (_vertices + piece.Vertices > IndexedTriangles.MaxVertices) CloseBatch();
            if (_vertices == 0)
            {
                _start = _batches.Count;
                _batches.Append(IndexedTriangles.HeaderFloats);
            }
            int floats = piece.Vertices * TriangleVertex.Floats;
            fills.Vertices.Slice(vertex, floats).CopyTo(_batches.Append(floats));
            var from = fills.Indices.Slice(index, piece.Indices);
            var to = _indices.Append(piece.Indices);
            for (int i = 0; i < from.Length; i++) to[i] = (ushort)(from[i] + _vertices);
            _vertices += piece.Vertices;
            vertex += floats;
            index += piece.Indices;
        }
    }

    /// <summary>Ends the batch being written, if there is one.</summary>
    public void CloseBatch()
    {
        if (_vertices == 0) return;
        _batches.Append((_indices.Count + 1) / 2).Clear();
        var batch = _batches.Written(_start);
        IndexedTriangles.WriteCounts(batch, _vertices, _indices.Count);
        _indices.Items.CopyTo(IndexedTriangles.Indices(batch));
        _ends.Append(1)[0] = _batches.Count;
        _indices.Clear();
        _vertices = 0;
    }

    public void Clear()
    {
        _batches.Clear();
        _ends.Clear();
        _indices.Clear();
        _vertices = 0;
    }

    /// <summary>Clears it and gives its room up.</summary>
    public void Release()
    {
        Clear();
        _batches.Release();
        _ends.Release();
        _indices.Release();
    }
}
