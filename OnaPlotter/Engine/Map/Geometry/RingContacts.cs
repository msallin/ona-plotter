namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>An edge of a polygon's ring, its upper end (the smaller Y) first;
/// the left end first of a horizontal one.</summary>
/// <param name="Top">The end with the smaller Y, or X.</param>
/// <param name="Bottom">The other end.</param>
/// <param name="Ring">The ring's number.</param>
/// <param name="Index">The edge's place in the ring, among its edges of some
/// length.</param>
internal readonly record struct RingEdge(WorldPoint Top, WorldPoint Bottom, int Ring, int Index)
{
    /// <summary>The edge's X at <paramref name="y"/>, exact at its ends. Not
    /// for a horizontal edge.</summary>
    public double XAt(double y) => y <= Top.Y ? Top.X
        : y >= Bottom.Y ? Bottom.X
        : Top.X + (Bottom.X - Top.X) * ((y - Top.Y) / (Bottom.Y - Top.Y));
}

/// <summary>
/// The edges of a polygon's rings, and where edges that are not neighbours
/// meet: a sweep down the edges in order of their upper end, testing each
/// against those still open beside it. Rings that only touch, at a corner
/// both have (a ring pinched at a point, a hole that reaches the coast), are
/// told from those that cross. Goes as far as the work it is given allows and
/// on from there the next time. Reuses its buffers; not thread safe.
/// </summary>
internal sealed class RingContacts
{
    /// <summary>The most crossings of one polygon: every one splits
    /// triangles, and a scribble beyond it is not worth them.</summary>
    public const int MaxCrossings = 10_000;

    // Testing two edges for a shared point costs about as much as looking at
    // this many.
    private const int MeetWork = 4;

    private static readonly Comparison<RingEdge> ByTop = static (a, b) =>
    {
        int order = a.Top.Y.CompareTo(b.Top.Y);
        return order != 0 ? order : a.Top.X.CompareTo(b.Top.X);
    };

    private RingEdge[] _edges = [];
    private int _edgeCount;
    private int[] _ringEdges = [];
    // Every ring's corners in turn, repeated ones left out, and where each
    // ring's start: edge i of a ring ends at its corner i.
    private WorldPoint[] _corners = [];
    private int[] _ringCorners = [];
    // The edges open where the sweep is, and the next edge it takes.
    private int[] _open = [];
    private int _openCount;
    private int _next;
    private bool _sorted;
    private double[] _crossingYs = [];
    private int _crossingCount;

    /// <summary>Whether the rings do more than touch: two edges that are not
    /// neighbours in a ring cross, overlap or meet in the middle of one, or
    /// a ring crosses another, or itself, in a corner both have.</summary>
    public bool AnyCross { get; private set; }

    /// <summary>Every edge of some length, by upper end once
    /// <see cref="Find"/> began.</summary>
    public ReadOnlySpan<RingEdge> Edges => _edges.AsSpan(0, _edgeCount);

    /// <summary>The Y of every point where two edges cross inside both.</summary>
    public ReadOnlySpan<double> CrossingYs => _crossingYs.AsSpan(0, _crossingCount);

    /// <summary>Whether the polygon has more than <see cref="MaxCrossings"/>;
    /// the sweep stopped there.</summary>
    public bool TooMany { get; private set; }

    /// <summary>Reads the polygon's edges, for <see cref="Find"/>.</summary>
    public void Start(ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> ringStarts)
    {
        AnyCross = TooMany = _sorted = false;
        _crossingCount = _openCount = _next = 0;
        ReadEdges(points, ringStarts);
        if (_open.Length < _edgeCount) _open = new int[_edges.Length];
    }

    /// <summary>Finds where the edges meet; false when
    /// <paramref name="work"/>, the edges it may look at, is used up first:
    /// call again to go on. The first call sorts the edges, which is not
    /// counted.</summary>
    public bool Find(ref int work)
    {
        if (!_sorted)
        {
            _edges.AsSpan(0, _edgeCount).Sort(ByTop);
            _sorted = true;
        }
        var edges = Edges;
        int open = _openCount;
        for (; _next < edges.Length; _next++)
        {
            if (work <= 0) return false;
            work -= open + 1;
            int i = _next;
            ref readonly var edge = ref edges[i];
            double left = Math.Min(edge.Top.X, edge.Bottom.X), right = Math.Max(edge.Top.X, edge.Bottom.X);
            int kept = 0;
            for (int k = 0; k < open; k++)
            {
                ref readonly var other = ref edges[_open[k]];
                // Passed: this edge and all after it start lower, or to the
                // right of its end (corners along one parallel).
                if (other.Bottom.Y < edge.Top.Y || other.Bottom.Y == edge.Top.Y && other.Bottom.X < edge.Top.X) continue;
                _open[kept++] = _open[k];
                if (Math.Min(other.Top.X, other.Bottom.X) > right || Math.Max(other.Top.X, other.Bottom.X) < left) continue;
                work -= MeetWork;
                if (Neighbours(edge, other) || !Meet(edge, other, out double crossingY)) continue;
                if (double.IsNaN(crossingY))
                {
                    AnyCross = AnyCross || !OnlyTouch(edge, other);
                    continue;
                }
                AnyCross = true;
                if (_crossingCount == MaxCrossings) return TooMany = true;
                Buffers.EnsureCapacityKeeping(ref _crossingYs, _crossingCount + 1);
                _crossingYs[_crossingCount++] = crossingY;
            }
            _open[kept++] = i;
            _openCount = open = kept;
        }
        return true;
    }

    private void ReadEdges(ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> ringStarts)
    {
        _edgeCount = 0;
        Buffers.EnsureCapacityDiscarding(ref _edges, points.Length);
        Buffers.EnsureCapacityDiscarding(ref _corners, points.Length);
        int rings = ringStarts.Length + 1;
        if (_ringEdges.Length < rings) (_ringEdges, _ringCorners) = (new int[rings], new int[rings]);
        for (int r = 0; r < rings; r++)
        {
            var ring = PolygonFill.Ring(points, ringStarts, r);
            int n = 0;
            _ringCorners[r] = _edgeCount;
            for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
            {
                var a = ring[j];
                var b = ring[i];
                if (a == b) continue;
                _corners[_edgeCount] = b;
                _edges[_edgeCount++] = a.Y < b.Y || a.Y == b.Y && a.X < b.X ? new RingEdge(a, b, r, n) : new RingEdge(b, a, r, n);
                n++;
            }
            _ringEdges[r] = n;
        }
    }

    // Whether the edges follow each other in one ring, so they share a point.
    private bool Neighbours(in RingEdge a, in RingEdge b)
    {
        if (a.Ring != b.Ring) return false;
        int apart = Math.Abs(a.Index - b.Index);
        return apart == 1 || apart == _ringEdges[a.Ring] - 1;
    }

    // Whether two edges whose boxes overlap share a point; crossingY is
    // where they cross inside both, NaN when they only touch or overlap
    // (then an edge's end is there).
    private static bool Meet(in RingEdge a, in RingEdge b, out double crossingY)
    {
        crossingY = double.NaN;
        double a0 = PolygonFill.Cross(b.Top, b.Bottom, a.Top), a1 = PolygonFill.Cross(b.Top, b.Bottom, a.Bottom);
        double b0 = PolygonFill.Cross(a.Top, a.Bottom, b.Top), b1 = PolygonFill.Cross(a.Top, a.Bottom, b.Bottom);
        if ((a0 > 0 && a1 > 0) || (a0 < 0 && a1 < 0) || (b0 > 0 && b1 > 0) || (b0 < 0 && b1 < 0)) return false;
        if (a0 != 0 && a1 != 0 && b0 != 0 && b1 != 0) crossingY = a.Top.Y + (a.Bottom.Y - a.Top.Y) * (a0 / (a0 - a1));
        return true;
    }

    // Whether two edges that share a point, and are not neighbours, do so
    // only where their rings touch: at a corner both have, neither ring
    // running along the other there nor crossing over to its other side. The
    // first starts no higher than the second.
    private bool OnlyTouch(in RingEdge a, in RingEdge b)
    {
        WorldPoint at;
        if (a.Top == b.Top || a.Top == b.Bottom) at = a.Top;
        else if (a.Bottom == b.Bottom) at = a.Bottom;
        else return false;
        var (from, to) = Around(at, a);
        var (otherFrom, otherTo) = Around(at, b);
        if (SameWay(at, from, otherFrom) || SameWay(at, from, otherTo) || SameWay(at, to, otherFrom) || SameWay(at, to, otherTo)) return false;
        return IsBetween(at, from, to, otherFrom) == IsBetween(at, from, to, otherTo);
    }

    // The corners before and after the one an edge has at a point.
    private (WorldPoint Before, WorldPoint After) Around(WorldPoint at, in RingEdge edge)
    {
        int n = _ringEdges[edge.Ring];
        var corners = _corners.AsSpan(_ringCorners[edge.Ring], n);
        int corner = corners[edge.Index] == at ? edge.Index : (edge.Index + n - 1) % n;
        return (corners[(corner + n - 1) % n], corners[(corner + 1) % n]);
    }

    private static bool SameWay(WorldPoint at, WorldPoint a, WorldPoint b) =>
        PolygonFill.Cross(at, a, b) == 0 && (a.X - at.X) * (b.X - at.X) + (a.Y - at.Y) * (b.Y - at.Y) > 0;

    // Whether p, seen from a point and not the same way as from or to, comes
    // between them on the way round from the one to the other.
    private static bool IsBetween(WorldPoint at, WorldPoint from, WorldPoint to, WorldPoint p)
    {
        bool after = PolygonFill.Cross(at, from, p) > 0, before = PolygonFill.Cross(at, p, to) > 0;
        return PolygonFill.Cross(at, from, to) >= 0 ? after && before : after || before;
    }
}
