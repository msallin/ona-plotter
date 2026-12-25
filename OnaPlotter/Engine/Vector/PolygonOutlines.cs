using System.Runtime.CompilerServices;
using OnaPlotter.Engine.Map.Geometry;

namespace OnaPlotter.Engine.Vector;

/// <summary>A piece of a polygon's edge, for
/// <see cref="PolygonOutlines.Next"/>.</summary>
/// <param name="Rule">The polygon's, and <paramref name="WidthPx"/> its line's
/// width.</param>
/// <param name="IsShared">Another polygon goes on beyond it: it is not of the
/// outline.</param>
internal readonly record struct OutlinePiece(WorldPoint From, WorldPoint To, int Rule, float WidthPx, bool IsShared);

/// <summary>
/// The outline of all polygons of a layer together: tells which parts of their
/// edges have nothing beyond them. A harbour basin and the sea, or an estuary
/// and its river, are polygons of their own in the tiles; where they meet is
/// no shore and must not look like one.
///
/// <para><b>How.</b> A piece of an edge is shared when a point <c>reach</c>
/// beyond it is in another polygon. Long edges are looked at every 2 px, as a
/// basin may open in the middle of one. Edges of one polygon never hide one
/// another, so both sides of a mole thinner than the reach are kept.</para>
///
/// <para><b>Speed.</b> The edges are sorted into bands across the tile, so a
/// point is compared with the few beside it. Most need not even that: what is
/// beyond an edge is the same as beyond the last one, unless another polygon's
/// edge passes near. <see cref="_owners"/> knows where that is.</para>
///
/// <para>In tile units, y down. <see cref="Add"/> every polygon, then
/// <see cref="Start"/> and take the pieces with <see cref="Next"/>. Reuses its
/// buffers. Not thread safe.</para>
/// </summary>
internal sealed class PolygonOutlines
{
    // Of real coasts a band has some 100 edges at most.
    private const int Bands = 512;

    // What comparing may cost before the rest of the tile is all outline: places
    // in bands and squares written, then edges looked at. Real tiles take a
    // fifth of it at most. One that takes more is damaged or made to do harm,
    // and would hold up what else the page does.
    private const int MaxPlaces = 1_000_000;
    private const int MaxLooks = 10_000_000;

    // The squares of _owners along a tile's side: 2 px of 512 each.
    private const int Squares = 256;

    // In tile units, past what a computed point can be off.
    private const double Rounding = 1e-6;

    // In a tile's side: a long edge is looked at every 2 px of 512.
    private const int CellsPerTile = 256;

    // Halves a cell to a sixteenth, where a piece ends.
    private const int Halvings = 4;

    // A ring's points are _points[First..Last], the first one again as last,
    // so an edge is known by its first point.
    private readonly record struct Ring(int First, int Last, int Polygon, int Rule, float WidthPx, Side Outside);

    // An edge in a band. In floats, for twice as many beside each other: two
    // edges that meet still do, being rounded alike.
    private readonly record struct BandEdge(float X0, float Y0, float X1, float Y1, int Polygon);

    // Of an edge, seen in its direction.
    private enum Side : byte { Unknown, Left, Right }

    private WorldPoint[] _points = [];
    private int _pointCount;
    private Ring[] _rings = [];
    private int _ringCount;
    private int _polygonCount;

    // What Next does: the edges are counted, then sorted, before the first
    // piece.
    private enum Phase : byte { Count, Place, Take }
    private Phase _phase;

    // The edges by band: those of band b are _bandEdges[_bandStarts[b].._bandStarts[b + 1]].
    private readonly int[] _bandStarts = new int[Bands + 1];
    private BandEdge[] _bandEdges = [];
    // Where the next edge of each band goes; while they are counted, how many
    // the band before has.
    private readonly int[] _bandNext = new int[Bands + 1];
    // For each square of the tile whose edges pass it: the polygon's, Nobody's
    // or those of Several.
    private int[] _owners = [];
    private const int Nobody = -1, Several = -2;

    private bool _compares;
    private int _places;
    private int _looks;
    private double _bandsPerUnit;
    private double _reach;
    private double _squaresPerUnit;
    private double _cellsPerUnit;

    // What comes next: the ring and its edge. Of that, once its first cell is
    // looked at, the next cell to look at, where along the edge (0 to 1) the
    // piece starts, and whether it is shared.
    private int _ring;
    private int _edge;
    private int _cell;
    private double _start;
    private bool _isShared;
    // The last point asked for on this ring, and whether it is in another
    // polygon.
    private WorldPoint _lastPoint;
    private bool _lastIsInside;

    /// <summary>Whether <see cref="Next"/> has gone through every
    /// edge.</summary>
    public bool IsDone => _ring == _ringCount;

    /// <summary>The edges <see cref="Next"/> is not through with: at least as
    /// many pieces are to come.</summary>
    public int EdgesLeft { get; private set; }

    /// <summary>The bytes there is room for without growing.</summary>
    public long Capacity => (long)_points.Length * Unsafe.SizeOf<WorldPoint>() + (long)_rings.Length * Unsafe.SizeOf<Ring>()
        + (long)_bandEdges.Length * Unsafe.SizeOf<BandEdge>() + (long)_owners.Length * sizeof(int);

    /// <summary>Forgets the polygons.</summary>
    public void Clear() => _pointCount = _ringCount = _polygonCount = _ring = _edge = _cell = EdgesLeft = 0;

    /// <summary>Forgets them and gives their room up.</summary>
    public void Release()
    {
        Clear();
        _points = [];
        _rings = [];
        _bandEdges = [];
        _owners = [];
    }

    /// <summary>Takes a polygon.</summary>
    /// <param name="rule">Its rule and its line's width, for the pieces.</param>
    /// <param name="points">Its rings one after the other, closed
    /// implicitly.</param>
    /// <param name="ringStarts">Where each ring after the first starts.</param>
    /// <param name="firstIsExterior">The first ring is the exterior one and
    /// the others its holes. False when which is which is unknown: all its
    /// edges count then.</param>
    public void Add(int rule, float widthPx, ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> ringStarts, bool firstIsExterior)
    {
        int rings = ringStarts.Length + 1;
        Buffers.EnsureCapacityKeeping(ref _points, _pointCount + points.Length + rings);
        Buffers.EnsureCapacityKeeping(ref _rings, _ringCount + rings);
        for (int r = 0; r < rings; r++)
        {
            var ring = PolygonFill.Ring(points, ringStarts, r);
            int first = _pointCount;
            ring.CopyTo(_points.AsSpan(first));
            _pointCount += ring.Length;
            _points[_pointCount++] = ring[0];
            // With y down, the inside of a ring of positive area is on its
            // right; a hole's inside is the polygon's outside.
            Side outside = !firstIsExterior ? Side.Unknown : IsPositive(ring) == (r == 0) ? Side.Left : Side.Right;
            _rings[_ringCount++] = new Ring(first, _pointCount - 1, _polygonCount, rule, widthPx, outside);
        }
        _polygonCount++;
        EdgesLeft += points.Length;
    }

    private static bool IsPositive(ReadOnlySpan<WorldPoint> ring)
    {
        double area = 0;
        var from = ring[^1];
        foreach (var to in ring)
        {
            area += from.X * to.Y - to.X * from.Y;
            from = to;
        }
        return area > 0;
    }

    /// <summary>Every polygon is here: gets ready for <see cref="Next"/>, which
    /// does the work.</summary>
    /// <param name="extent">The tile's side.</param>
    /// <param name="reach">Borders this near each other are one.</param>
    public void Start(int extent, double reach)
    {
        _ring = _edge = _cell = _places = _looks = 0;
        _reach = reach;
        _cellsPerUnit = (double)CellsPerTile / extent;
        _bandsPerUnit = (double)Bands / extent;
        _squaresPerUnit = (double)Squares / extent;
        _compares = _polygonCount > 1;
        _phase = _compares ? Phase.Count : Phase.Take;
        if (!_compares) return;
        Buffers.EnsureCapacityDiscarding(ref _owners, Squares * Squares);
        _owners.AsSpan().Fill(Nobody);
        Array.Clear(_bandNext);
    }

    // Counts the edges of each band and claims their squares, and in a second
    // round writes them to their bands. False when the work ran out before.
    private bool Prepare(ref long workLeft)
    {
        while (_phase != Phase.Take)
        {
            for (; _ring < _ringCount; _ring++, _edge = 0)
            {
                ref readonly var ring = ref _rings[_ring];
                for (; ring.First + _edge < ring.Last; _edge++)
                {
                    if (workLeft <= 0) return false;
                    int places = _phase == Phase.Count ? Count(ring.First + _edge, ring.Polygon) : Place(ring.First + _edge, ring.Polygon);
                    workLeft -= 1 + places;
                    if (_phase == Phase.Place || (_places += places) <= MaxPlaces) continue;
                    _compares = false;
                    _ring = _edge = 0;
                    _phase = Phase.Take;
                    return true;
                }
            }
            _ring = _edge = 0;
            if (_phase == Phase.Count)
            {
                for (int b = 0; b < Bands; b++) _bandNext[b + 1] += _bandNext[b];
                _bandNext.CopyTo(_bandStarts, 0);
                Buffers.EnsureCapacityDiscarding(ref _bandEdges, _bandStarts[Bands]);
            }
            _phase++;
        }
        return true;
    }

    // Both return the places they wrote to.
    private int Count(int edge, int polygon)
    {
        var (from, to) = BandsOf(edge);
        for (int b = from; b <= to; b++) _bandNext[b + 1]++;
        return to - from + 1 + Claim(_points[edge], _points[edge + 1], polygon);
    }

    private int Place(int edge, int polygon)
    {
        var (from, to) = BandsOf(edge);
        if (from > to) return 0;
        WorldPoint p0 = _points[edge], p1 = _points[edge + 1];
        var placed = new BandEdge((float)p0.X, (float)p0.Y, (float)p1.X, (float)p1.Y, polygon);
        for (int b = from; b <= to; b++) _bandEdges[_bandNext[b]++] = placed;
        return to - from + 1;
    }

    // Marks the squares an edge passes, row by row; how many.
    private int Claim(WorldPoint p, WorldPoint q, int polygon)
    {
        if (p.Y > q.Y) (p, q) = (q, p);
        int top = SquareOf(p.Y), bottom = SquareOf(q.Y), squares = 0;
        double slope = top == bottom ? 0 : (q.X - p.X) / (q.Y - p.Y);
        double x = p.X;
        for (int y = top; y <= bottom; y++)
        {
            // Where it leaves the row.
            double next = y == bottom ? q.X : p.X + ((y + 1) / _squaresPerUnit - p.Y) * slope;
            int left = SquareOf(Math.Min(x, next) - Rounding), right = SquareOf(Math.Max(x, next) + Rounding);
            foreach (ref int owner in _owners.AsSpan(y * Squares + left, right - left + 1))
            {
                if (owner != polygon) owner = owner == Nobody ? polygon : Several;
            }
            squares += right - left + 1;
            x = next;
        }
        return squares;
    }

    private (int Left, int Top, int Right, int Bottom) SquaresBetween(WorldPoint a, WorldPoint b) =>
        (SquareOf(Math.Min(a.X, b.X)), SquareOf(Math.Min(a.Y, b.Y)), SquareOf(Math.Max(a.X, b.X)), SquareOf(Math.Max(a.Y, b.Y)));

    private int SquareOf(double unit) => Math.Clamp((int)(unit * _squaresPerUnit), 0, Squares - 1);

    // The first and the last band an edge is in: none for a level one, which
    // a level ray never crosses.
    private (int From, int To) BandsOf(int edge)
    {
        double y0 = _points[edge].Y, y1 = _points[edge + 1].Y;
        return y0 == y1 ? (0, -1) : (BandOf(Math.Min(y0, y1)), BandOf(Math.Max(y0, y1)));
    }

    private int BandOf(double y) => Math.Clamp((int)(y * _bandsPerUnit), 0, Bands - 1);

    /// <summary>The next piece of an edge. False when there is none left
    /// (<see cref="IsDone"/>), or <paramref name="workLeft"/>, lowered by
    /// about one per edge looked at, ran out: what comes does not depend on
    /// where it did.</summary>
    public bool Next(ref long workLeft, out OutlinePiece piece)
    {
        piece = default;
        if (_phase != Phase.Take && !Prepare(ref workLeft)) return false;
        if (_ring == _ringCount || workLeft <= 0) return false;
        workLeft--;
        ref readonly var ring = ref _rings[_ring];
        WorldPoint from = _points[ring.First + _edge], to = _points[ring.First + _edge + 1];
        // Nothing to compare with, or no telling which side is outside.
        if (!_compares || ring.Outside == Side.Unknown)
        {
            // Of an edge begun before, the rest.
            if (_cell > 0) from = At(from, to.X - from.X, to.Y - from.Y, _start);
            piece = new OutlinePiece(from, to, ring.Rule, ring.WidthPx, IsShared: false);
            NextEdge(ring);
            return true;
        }

        double dx = to.X - from.X, dy = to.Y - from.Y, length = Math.Sqrt(dx * dx + dy * dy);
        double scale = ring.Outside == Side.Left ? _reach / length : -_reach / length;
        // Beside the edge, on its outside.
        WorldPoint origin = new(from.X + dy * scale, from.Y - dx * scale);
        int cells = Math.Max(1, (int)(length * _cellsPerUnit));
        // At least one cell a call, however little work is left.
        bool looked = _cell == 0;
        if (looked)
        {
            _start = 0;
            if (_edge == 0) _lastPoint = new(double.NaN, 0);
            _isShared = IsBeyondShared(ring, At(origin, dx, dy, 0.5 / cells), ref workLeft);
            _cell = 1;
        }
        for (; _cell < cells; _cell++)
        {
            if (_looks > MaxLooks)
            {
                // The rest of the edge is outline, and all that comes after it.
                _compares = false;
                return Next(ref workLeft, out piece);
            }
            if (looked && workLeft <= 0) return false;
            looked = true;
            if (IsBeyondShared(ring, At(origin, dx, dy, (_cell + 0.5) / cells), ref workLeft) != _isShared) break;
        }
        bool ends = _cell < cells;
        double end = 1;
        if (ends)
        {
            // It ends between the middles of two cells.
            double before = (_cell - 0.5) / cells, after = (_cell + 0.5) / cells;
            for (int i = 0; i < Halvings; i++)
            {
                double middle = (before + after) / 2;
                if (IsBeyondShared(ring, At(origin, dx, dy, middle), ref workLeft) == _isShared) before = middle;
                else after = middle;
            }
            end = (before + after) / 2;
        }
        piece = new OutlinePiece(_start == 0 ? from : At(from, dx, dy, _start), ends ? At(from, dx, dy, end) : to, ring.Rule, ring.WidthPx, _isShared);
        if (ends) (_cell, _start, _isShared) = (_cell + 1, end, !_isShared);
        else NextEdge(ring);
        _compares = _looks <= MaxLooks;
        return true;
    }

    private static WorldPoint At(WorldPoint from, double dx, double dy, double t) => new(from.X + dx * t, from.Y + dy * t);

    private void NextEdge(in Ring ring)
    {
        EdgesLeft--;
        _cell = 0;
        if (ring.First + ++_edge < ring.Last) return;
        _edge = 0;
        _ring++;
    }

    // Whether a point beyond the ring is in another polygon. As the last one is,
    // unless another's edge may lie between the two.
    private bool IsBeyondShared(in Ring ring, WorldPoint p, ref long workLeft)
    {
        workLeft--;
        if (double.IsNaN(_lastPoint.X) || IsNearAnother(ring.Polygon, _lastPoint, p)) _lastIsInside = IsInAnother(ring.Polygon, p, ref workLeft);
        _lastPoint = p;
        return _lastIsInside;
    }

    private bool IsNearAnother(int polygon, WorldPoint a, WorldPoint b)
    {
        var (left, top, right, bottom) = SquaresBetween(a, b);
        for (int y = top; y <= bottom; y++)
        {
            foreach (int owner in _owners.AsSpan(y * Squares + left, right - left + 1)) if (owner != polygon && owner != Nobody) return true;
        }
        return false;
    }

    // Counts the edges to the point's right: an odd number of a polygon's
    // means that it is inside. A band has a polygon's edges one after the
    // other. Which way an edge goes is a coin toss, so nothing branches on it.
    private bool IsInAnother(int polygon, WorldPoint p, ref long workLeft)
    {
        int band = BandOf(p.Y);
        var edges = _bandEdges.AsSpan(_bandStarts[band].._bandStarts[band + 1]);
        workLeft -= edges.Length;
        _looks += edges.Length;
        int counted = polygon;
        bool isOdd = false;
        foreach (ref readonly var e in edges)
        {
            if (e.Polygon != counted)
            {
                if (isOdd && counted != polygon) return true;
                counted = e.Polygon;
                isOdd = false;
            }
            double rise = e.Y1 - e.Y0;
            bool crosses = e.Y0 > p.Y != e.Y1 > p.Y;
            bool isRight = (p.X - e.X0) * rise < (p.Y - e.Y0) * (e.X1 - e.X0) != rise < 0;
            isOdd ^= crosses & isRight;
        }
        return isOdd && counted != polygon;
    }
}
