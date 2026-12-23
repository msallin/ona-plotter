namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>
/// Fills any set of closed rings by the even-odd rule: a sweep down the
/// bands between the Ys of every corner and crossing. No two edges cross
/// inside a band, so its edges sorted by X, taken in pairs, bound what is
/// filled there. A pair that goes on through several bands is one
/// trapezoid, so a ring of n edges takes about n of them. The edges stay in
/// their order from band to band, so a band costs the edges through it.
/// Goes as far as the work it is given allows and on from there the next
/// time. Reuses its buffers; not thread safe.
/// </summary>
internal sealed class EvenOddTrapezoids
{
    private double[] _ys = [];
    private int _yCount;
    // The band the sweep takes next, the edges through the one before, how
    // many edges have entered and how many trapezoids are open.
    private int _band;
    private int _openCount;
    private int _entered;
    private int _filling;
    private int[] _open = [];
    private double[] _xs = [];
    // The trapezoid whose left edge each edge is, and the left edges of the
    // trapezoids open in the band before.
    private Trapezoid[] _trapezoids = [];
    private int[] _lefts = [];
    private WorldPoint[] _triangles = [];
    private int _count;

    // A fill from a left edge to a right one, from a Y down to the last band
    // it was seen in (counted from 1).
    private readonly record struct Trapezoid(int Right, double Top, int Band);

    /// <summary>The last cut's triangles, three corners each; valid until the
    /// next.</summary>
    public ReadOnlySpan<WorldPoint> Triangles => _triangles.AsSpan(0, _count);

    /// <summary>Takes the rings to cut, for <see cref="Cut"/>.</summary>
    /// <param name="edges">The rings' edges by upper end.</param>
    /// <param name="crossingYs">The Y of every crossing of two edges.</param>
    public void Start(ReadOnlySpan<RingEdge> edges, ReadOnlySpan<double> crossingYs)
    {
        _count = _band = _openCount = _entered = _filling = 0;
        _yCount = Bands(edges, crossingYs);
        if (_open.Length < edges.Length)
        {
            int size = Math.Max(edges.Length, 2 * _open.Length);
            _open = new int[size];
            _xs = new double[size];
            _trapezoids = new Trapezoid[size];
            _lefts = new int[size / 2];
        }
        Array.Clear(_trapezoids, 0, edges.Length);
    }

    /// <summary>Cuts the rings; false when <paramref name="work"/> is used up
    /// first: call again to go on.</summary>
    /// <param name="edges">The edges given to <see cref="Start"/>.</param>
    /// <param name="work">The edges it may still look at.</param>
    public bool Cut(ReadOnlySpan<RingEdge> edges, ref int work)
    {
        var ys = _ys.AsSpan(0, _yCount);
        for (; _band + 1 < ys.Length; _band++)
        {
            if (work <= 0) return false;
            int band = _band, open = _openCount;
            double top = ys[band], bottom = ys[band + 1], middle = top + (bottom - top) / 2;
            // The edges through the band: those that end at its top leave,
            // those that start there enter. A horizontal edge bounds no band.
            int kept = 0;
            for (int k = 0; k < open; k++)
            {
                if (edges[_open[k]].Bottom.Y >= bottom) _open[kept++] = _open[k];
            }
            for (; _entered < edges.Length && edges[_entered].Top.Y <= top; _entered++)
            {
                if (edges[_entered].Bottom.Y >= bottom) _open[kept++] = _entered;
            }
            work -= 1 + open + kept + SortByX(edges, kept, middle);
            _openCount = kept;
            _filling = Continue(edges, _filling, kept / 2, top, band + 1);
        }
        if (ys.Length > 0) Continue(edges, _filling, 0, ys[^1], ys.Length);
        return true;
    }

    // Puts the open edges in the order of their X at y; returns the places
    // moved. In order already but for the few that crossed or entered, so
    // each goes back from its old place.
    private int SortByX(ReadOnlySpan<RingEdge> edges, int open, double y)
    {
        int moved = 0;
        for (int k = 0; k < open; k++)
        {
            int edge = _open[k];
            double x = edges[edge].XAt(y);
            int at = k;
            for (; at > 0 && _xs[at - 1] > x; at--)
            {
                _xs[at] = _xs[at - 1];
                _open[at] = _open[at - 1];
            }
            _xs[at] = x;
            _open[at] = edge;
            moved += k - at;
        }
        return moved;
    }

    // Closes at y the trapezoids whose edges are not a pair of this band,
    // opens the band's new pairs, and returns how many are open now.
    private int Continue(ReadOnlySpan<RingEdge> edges, int filling, int pairs, double y, int band)
    {
        for (int p = 0; p < pairs; p++)
        {
            int left = _open[2 * p], right = _open[2 * p + 1];
            ref var trapezoid = ref _trapezoids[left];
            bool open = band > 1 && trapezoid.Band == band - 1;
            if (open && trapezoid.Right == right)
            {
                trapezoid = trapezoid with { Band = band };
                continue;
            }
            if (open) Close(edges, left, trapezoid, y);
            trapezoid = new Trapezoid(right, y, band);
        }
        for (int i = 0; i < filling; i++)
        {
            ref readonly var trapezoid = ref _trapezoids[_lefts[i]];
            if (trapezoid.Band != band) Close(edges, _lefts[i], trapezoid, y);
        }
        for (int p = 0; p < pairs; p++) _lefts[p] = _open[2 * p];
        return pairs;
    }

    private void Close(ReadOnlySpan<RingEdge> edges, int leftEdge, in Trapezoid trapezoid, double bottom)
    {
        ref readonly var left = ref edges[leftEdge];
        ref readonly var right = ref edges[trapezoid.Right];
        var a = new WorldPoint(left.XAt(trapezoid.Top), trapezoid.Top);
        var b = new WorldPoint(right.XAt(trapezoid.Top), trapezoid.Top);
        var c = new WorldPoint(right.XAt(bottom), bottom);
        var d = new WorldPoint(left.XAt(bottom), bottom);
        // One that starts or ends in a point is a single triangle.
        if (b.X > a.X) Emit(a, b, c);
        if (c.X > d.X) Emit(a, c, d);
    }

    private void Emit(WorldPoint a, WorldPoint b, WorldPoint c)
    {
        Buffers.EnsureCapacityKeeping(ref _triangles, _count + 3);
        _triangles[_count++] = a;
        _triangles[_count++] = b;
        _triangles[_count++] = c;
    }

    // Puts the distinct Ys of every edge's ends and every crossing in order;
    // returns how many.
    private int Bands(ReadOnlySpan<RingEdge> edges, ReadOnlySpan<double> crossingYs)
    {
        int need = 2 * edges.Length + crossingYs.Length;
        Buffers.EnsureCapacityDiscarding(ref _ys, need);
        int n = 0;
        foreach (ref readonly var edge in edges)
        {
            _ys[n++] = edge.Top.Y;
            _ys[n++] = edge.Bottom.Y;
        }
        crossingYs.CopyTo(_ys.AsSpan(n));
        var ys = _ys.AsSpan(0, need);
        ys.Sort();
        int distinct = 0;
        for (int i = 0; i < need; i++)
        {
            if (distinct == 0 || ys[i] != ys[distinct - 1]) ys[distinct++] = ys[i];
        }
        return distinct;
    }
}
