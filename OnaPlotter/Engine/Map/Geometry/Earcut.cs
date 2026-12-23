// Earcut is a port of mapbox/earcut (https://github.com/mapbox/earcut), which is
//
//   ISC License
//
//   Copyright (c) 2024, Mapbox
//
//   Permission to use, copy, modify, and/or distribute this software for any purpose
//   with or without fee is hereby granted, provided that the above copyright notice
//   and this permission notice appear in all copies.
//
//   THE SOFTWARE IS PROVIDED "AS IS" AND THE AUTHOR DISCLAIMS ALL WARRANTIES WITH
//   REGARD TO THIS SOFTWARE INCLUDING ALL IMPLIED WARRANTIES OF MERCHANTABILITY AND
//   FITNESS. IN NO EVENT SHALL THE AUTHOR BE LIABLE FOR ANY SPECIAL, DIRECT,
//   INDIRECT, OR CONSEQUENTIAL DAMAGES OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS
//   OF USE, DATA OR PROFITS, WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR OTHER
//   TORTIOUS ACTION, ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF
//   THIS SOFTWARE.
//
// Where it differs from upstream, on purpose:
//   - The signed area is taken about the ring's first point, not the origin: a small
//     ring far from the origin keeps its winding.
//   - The z-order curve's box holds every point of the outer ring; upstream leaves the
//     first one out.
//   - The nodes are in one reused array and linked by index.
//   - It stops after a given number of vertices looked at.

using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>
/// Triangulates a polygon with holes by ear clipping: mapbox/earcut in C#,
/// its nodes in one reused array (links are indices), so a triangulation
/// allocates only while the buffers grow. Above <see cref="HashPoints"/>
/// points the ear test looks only at the vertices near the ear on a
/// z-order curve: about n log n for a coastline, but quadratic in the worst
/// case, a ring whose corners' boxes lie across many others (a spiral), so
/// a caller may bound the vertices looked at.
///
/// <para>Rings may run either way round, may repeat their first point and
/// may hold duplicate or collinear points. Rings that cross or overlap
/// (themselves or each other) give some triangles, not the right ones:
/// <see cref="PolygonFill"/> sends those elsewhere. Every triangle's
/// corners are input points. Not thread safe.</para>
/// </summary>
public sealed class Earcut
{
    /// <summary>Points above which the ear test uses the z-order curve.</summary>
    public const int HashPoints = 80;

    // The z-order curve's cells per side.
    private const double CurveCells = 32767;

    // The link that leads nowhere; node 0 is never used.
    private const int None = 0;

    private struct Node
    {
        public double X, Y;
        // The input point.
        public int Point;
        public int Prev, Next;
        // The z-order curve.
        public int Z, PrevZ, NextZ;
        // A hole of one point, kept though it spans no area.
        public bool Steiner;
    }

    private Node[] _nodes = new Node[64];
    private int _nodeCount;
    private int[] _triangles = [];
    private int _triangleCount;
    private int[] _holes = [];
    private readonly Comparison<int> _byLeftmost;
    private double _minX, _minY, _invSize;
    // The vertices it may still look at; it stops below 0.
    private long _work;

    /// <summary>What the last triangulation left of the work it was given,
    /// below 0 when it needed more.</summary>
    public long WorkLeft => _work;

    public Earcut() => _byLeftmost = CompareLeftmost;

    /// <summary>
    /// The triangles of the polygon as indices into <paramref name="points"/>,
    /// three each; valid until the next call. None once
    /// <paramref name="maxWork"/> is used up.
    /// </summary>
    /// <param name="points">Every ring's points, the outer ring first.</param>
    /// <param name="holeStarts">Where each hole starts in
    /// <paramref name="points"/>, ascending; empty for no hole.</param>
    /// <param name="maxWork">The vertices it may look at.</param>
    public ReadOnlySpan<int> Triangulate(ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> holeStarts = default, long maxWork = long.MaxValue)
    {
        _work = maxWork;
        _nodeCount = 1;
        _triangleCount = 0;
        _invSize = 0;
        int outerEnd = holeStarts.IsEmpty ? points.Length : holeStarts[0];
        int outer = LinkedRing(points, 0, outerEnd, clockwise: true);
        if (outer == None || _nodes[outer].Next == _nodes[outer].Prev) return [];
        if (!holeStarts.IsEmpty) outer = EliminateHoles(points, holeStarts, outer);
        if (points.Length > HashPoints)
        {
            var (min, max) = Polylines.Bounds(points[..outerEnd]);
            _minX = min.X;
            _minY = min.Y;
            double size = Math.Max(max.X - min.X, max.Y - min.Y);
            _invSize = size > 0 ? CurveCells / size : 0;
        }
        Clip(outer, pass: 0);
        return _work < 0 ? [] : _triangles.AsSpan(0, _triangleCount);
    }

    // A ring as a circular doubly linked list in the winding asked for.
    private int LinkedRing(ReadOnlySpan<WorldPoint> points, int start, int end, bool clockwise)
    {
        int last = None;
        if (clockwise == (SignedArea(points[start..end]) > 0))
        {
            for (int i = start; i < end; i++) last = Insert(i, points[i], last);
        }
        else
        {
            for (int i = end - 1; i >= start; i--) last = Insert(i, points[i], last);
        }
        if (last != None && Same(last, _nodes[last].Next))
        {
            int next = _nodes[last].Next;
            Unlink(last);
            last = next;
        }
        return last;
    }

    // Twice the area, relative to the first point so a small ring far from
    // the origin keeps its digits.
    private static double SignedArea(ReadOnlySpan<WorldPoint> ring)
    {
        double sum = 0;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
        {
            sum += (ring[j].X - ring[i].X) * ((ring[i].Y - ring[0].Y) + (ring[j].Y - ring[0].Y));
        }
        return sum;
    }

    // Drops duplicate and collinear points from start to end.
    private int Filter(int start, int end = None)
    {
        if (start == None) return start;
        if (end == None) end = start;
        int p = start;
        bool again;
        do
        {
            again = false;
            var node = _nodes[p];
            if (!node.Steiner && (Same(p, node.Next) || Area(node.Prev, p, node.Next) == 0))
            {
                Unlink(p);
                p = end = node.Prev;
                if (p == _nodes[p].Next) break;
                again = true;
            }
            else p = node.Next;
        }
        while (again || p != end);
        return end;
    }

    // Cuts ears off the ring until a triangle is left; when no ear is found,
    // tries again without the degenerate points (pass 1), then without local
    // crossings (pass 2), then in two halves.
    private void Clip(int ear, int pass)
    {
        if (ear == None) return;
        if (pass == 0 && _invSize > 0) IndexCurve(ear);
        int stop = ear;
        while (_nodes[ear].Prev != _nodes[ear].Next)
        {
            int prev = _nodes[ear].Prev, next = _nodes[ear].Next;
            _work--;
            bool isEar = _invSize > 0 ? IsEarOnCurve(ear) : IsEar(ear);
            if (_work < 0) return;
            if (isEar)
            {
                Emit(prev, ear, next);
                Unlink(ear);
                // Skipping the next vertex gives fewer slivers.
                ear = stop = _nodes[next].Next;
                continue;
            }
            ear = next;
            if (ear != stop) continue;
            if (pass == 0) Clip(Filter(ear), 1);
            else if (pass == 1) Clip(CureLocalCrossings(Filter(ear)), 2);
            else SplitAndClip(ear);
            return;
        }
    }

    // Whether the ring's corner is an ear: convex, with no reflex vertex in it.
    private bool IsEar(int ear)
    {
        int a = _nodes[ear].Prev, c = _nodes[ear].Next;
        if (Area(a, ear, c) >= 0) return false;
        var corner = new Corner(_nodes[a], _nodes[ear], _nodes[c]);
        for (int p = _nodes[c].Next; p != a; p = _nodes[p].Next)
        {
            _work--;
            if (Blocks(corner, p)) return false;
        }
        return true;
    }

    // IsEar looking only at the vertices whose place on the curve is in the
    // corner's box.
    private bool IsEarOnCurve(int ear)
    {
        int a = _nodes[ear].Prev, c = _nodes[ear].Next;
        if (Area(a, ear, c) >= 0) return false;
        var corner = new Corner(_nodes[a], _nodes[ear], _nodes[c]);
        int minZ = ZOrder(corner.MinX, corner.MinY), maxZ = ZOrder(corner.MaxX, corner.MaxY);
        for (int p = _nodes[ear].PrevZ; p != None && _nodes[p].Z >= minZ; p = _nodes[p].PrevZ)
        {
            _work--;
            if (p != a && p != c && Blocks(corner, p)) return false;
        }
        for (int n = _nodes[ear].NextZ; n != None && _nodes[n].Z <= maxZ; n = _nodes[n].NextZ)
        {
            _work--;
            if (n != a && n != c && Blocks(corner, n)) return false;
        }
        return true;
    }

    private bool Blocks(in Corner corner, int p)
    {
        ref readonly var node = ref _nodes[p];
        return corner.HoldsExceptFirst(node.X, node.Y) && Area(node.Prev, p, node.Next) >= 0;
    }

    // Cuts off the small loops two crossing edges two apart make.
    private int CureLocalCrossings(int start)
    {
        int p = start;
        do
        {
            _work--;
            int a = _nodes[p].Prev, next = _nodes[p].Next, b = _nodes[next].Next;
            if (!Same(a, b) && Crosses(a, p, next, b) && LocallyInside(a, b) && LocallyInside(b, a))
            {
                Emit(a, p, b);
                Unlink(p);
                Unlink(next);
                p = start = b;
            }
            p = _nodes[p].Next;
        }
        while (p != start);
        return Filter(p);
    }

    // Splits the ring along the first valid diagonal and clips both halves.
    private void SplitAndClip(int start)
    {
        int a = start;
        do
        {
            for (int b = _nodes[_nodes[a].Next].Next; b != _nodes[a].Prev; b = _nodes[b].Next)
            {
                if (--_work < 0) return;
                if (_nodes[a].Point == _nodes[b].Point || !IsDiagonal(a, b)) continue;
                int c = Split(a, b);
                a = Filter(a, _nodes[a].Next);
                c = Filter(c, _nodes[c].Next);
                Clip(a, 0);
                Clip(c, 0);
                return;
            }
            a = _nodes[a].Next;
        }
        while (a != start);
    }

    // Joins every hole to the outer ring by a bridge, from left to right.
    private int EliminateHoles(ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> holeStarts, int outer)
    {
        if (_holes.Length < holeStarts.Length) _holes = new int[Math.Max(holeStarts.Length, 2 * _holes.Length)];
        int count = 0;
        for (int i = 0; i < holeStarts.Length; i++)
        {
            int end = i + 1 < holeStarts.Length ? holeStarts[i + 1] : points.Length;
            int ring = LinkedRing(points, holeStarts[i], end, clockwise: false);
            if (ring == None) continue;
            if (ring == _nodes[ring].Next) _nodes[ring].Steiner = true;
            _holes[count++] = Leftmost(ring);
        }
        var holes = _holes.AsSpan(0, count);
        holes.Sort(_byLeftmost);
        foreach (int hole in holes)
        {
            if (_work < 0) break;
            int bridge = HoleBridge(hole, outer);
            if (bridge == None) continue;
            int back = Split(bridge, hole);
            Filter(back, _nodes[back].Next);
            outer = Filter(bridge, _nodes[bridge].Next);
        }
        return outer;
    }

    // By leftmost point; holes that share it by the slope of their next edge.
    private int CompareLeftmost(int a, int b)
    {
        ref readonly var p = ref _nodes[a];
        ref readonly var q = ref _nodes[b];
        int order = p.X.CompareTo(q.X);
        if (order == 0) order = p.Y.CompareTo(q.Y);
        if (order != 0) return order;
        ref readonly var pn = ref _nodes[p.Next];
        ref readonly var qn = ref _nodes[q.Next];
        return ((pn.Y - p.Y) / (pn.X - p.X)).CompareTo((qn.Y - q.Y) / (qn.X - q.X));
    }

    // David Eberly's bridge: the outer vertex the hole's leftmost point sees.
    private int HoleBridge(int hole, int outer)
    {
        if (Same(hole, outer)) return outer;
        double hx = _nodes[hole].X, hy = _nodes[hole].Y;
        double qx = double.NegativeInfinity;
        int m = None;
        // The nearest edge a ray to the left hits.
        int p = outer;
        do
        {
            ref readonly var from = ref _nodes[p];
            ref readonly var to = ref _nodes[from.Next];
            if (Same(hole, from.Next)) return from.Next;
            if (hy <= from.Y && hy >= to.Y && to.Y != from.Y)
            {
                double x = from.X + (hy - from.Y) * (to.X - from.X) / (to.Y - from.Y);
                if (x <= hx && x > qx)
                {
                    qx = x;
                    m = from.X < to.X ? p : from.Next;
                    // The hole touches the edge.
                    if (x == hx) return m;
                }
            }
            _work--;
            p = from.Next;
        }
        while (p != outer);
        if (m == None) return None;

        // A vertex inside the triangle of the hole's point, the hit and the
        // edge's end hides that end: take the one at the least angle.
        int stop = m;
        double mx = _nodes[m].X, my = _nodes[m].Y;
        double least = double.PositiveInfinity;
        p = m;
        do
        {
            _work--;
            ref readonly var node = ref _nodes[p];
            if (hx >= node.X && node.X >= mx && hx != node.X
                && InTriangle(hy < my ? hx : qx, hy, mx, my, hy < my ? qx : hx, hy, node.X, node.Y))
            {
                double tan = Math.Abs(hy - node.Y) / (hx - node.X);
                if (LocallyInside(p, hole) && (tan < least || (tan == least
                    && (node.X > _nodes[m].X || (node.X == _nodes[m].X && SectorHolds(m, p))))))
                {
                    m = p;
                    least = tan;
                }
            }
            p = node.Next;
        }
        while (p != stop);
        return m;
    }

    // Whether the sector at m holds the sector at p, both at one point.
    private bool SectorHolds(int m, int p) =>
        Area(_nodes[m].Prev, m, _nodes[p].Prev) < 0 && Area(_nodes[p].Next, m, _nodes[m].Next) < 0;

    // Links the ring's nodes in z-order.
    private void IndexCurve(int start)
    {
        int p = start;
        do
        {
            ref var node = ref _nodes[p];
            if (node.Z == 0) node.Z = ZOrder(node.X, node.Y);
            node.PrevZ = node.Prev;
            node.NextZ = node.Next;
            p = node.Next;
        }
        while (p != start);
        _nodes[_nodes[p].PrevZ].NextZ = None;
        _nodes[p].PrevZ = None;
        SortCurve(p);
    }

    // Simon Tatham's merge sort of a linked list, by z.
    private void SortCurve(int list)
    {
        int merges;
        int inSize = 1;
        do
        {
            int p = list, tail = None;
            list = None;
            merges = 0;
            while (p != None)
            {
                merges++;
                int q = p, pSize = 0;
                for (; pSize < inSize && q != None; pSize++) q = _nodes[q].NextZ;
                int qSize = inSize;
                while (pSize > 0 || (qSize > 0 && q != None))
                {
                    int e;
                    if (pSize != 0 && (qSize == 0 || q == None || _nodes[p].Z <= _nodes[q].Z))
                    {
                        e = p;
                        p = _nodes[p].NextZ;
                        pSize--;
                    }
                    else
                    {
                        e = q;
                        q = _nodes[q].NextZ;
                        qSize--;
                    }
                    if (tail != None) _nodes[tail].NextZ = e;
                    else list = e;
                    _nodes[e].PrevZ = tail;
                    tail = e;
                }
                p = q;
            }
            _nodes[tail].NextZ = None;
            inSize *= 2;
        }
        while (merges > 1);
    }

    // The z-order of a point: 15 bits of each axis over the outer ring's box.
    private int ZOrder(double x, double y) => Spread((x - _minX) * _invSize) | (Spread((y - _minY) * _invSize) << 1);

    private static int Spread(double cell)
    {
        int v = (int)Math.Clamp(cell, 0, CurveCells);
        v = (v | (v << 8)) & 0x00FF00FF;
        v = (v | (v << 4)) & 0x0F0F0F0F;
        v = (v | (v << 2)) & 0x33333333;
        return (v | (v << 1)) & 0x55555555;
    }

    private int Leftmost(int start)
    {
        int p = start, leftmost = start;
        do
        {
            ref readonly var node = ref _nodes[p];
            ref readonly var best = ref _nodes[leftmost];
            if (node.X < best.X || (node.X == best.X && node.Y < best.Y)) leftmost = p;
            p = node.Next;
        }
        while (p != start);
        return leftmost;
    }

    // Whether a to b is a diagonal inside the polygon.
    private bool IsDiagonal(int a, int b)
    {
        ref readonly var p = ref _nodes[a];
        ref readonly var q = ref _nodes[b];
        if (_nodes[p.Next].Point == q.Point || _nodes[p.Prev].Point == q.Point || CrossesRing(a, b)) return false;
        // Inside at both ends and no part of it degenerate, or of no length.
        return (LocallyInside(a, b) && LocallyInside(b, a) && MiddleInside(a, b)
                && (Area(p.Prev, a, q.Prev) != 0 || Area(a, q.Prev, b) != 0))
            || (Same(a, b) && Area(p.Prev, a, p.Next) > 0 && Area(q.Prev, b, q.Next) > 0);
    }

    // Twice the signed area of the triangle p q r.
    private double Area(int p, int q, int r)
    {
        ref readonly var a = ref _nodes[p];
        ref readonly var b = ref _nodes[q];
        ref readonly var c = ref _nodes[r];
        return (b.Y - a.Y) * (c.X - b.X) - (b.X - a.X) * (c.Y - b.Y);
    }

    private bool Same(int p, int q) => _nodes[p].X == _nodes[q].X && _nodes[p].Y == _nodes[q].Y;

    // Whether the segments p1 q1 and p2 q2 meet.
    private bool Crosses(int p1, int q1, int p2, int q2)
    {
        int o1 = Math.Sign(Area(p1, q1, p2)), o2 = Math.Sign(Area(p1, q1, q2));
        int o3 = Math.Sign(Area(p2, q2, p1)), o4 = Math.Sign(Area(p2, q2, q1));
        return (o1 != o2 && o3 != o4)
            || (o1 == 0 && OnSegment(p1, p2, q1)) || (o2 == 0 && OnSegment(p1, q2, q1))
            || (o3 == 0 && OnSegment(p2, p1, q2)) || (o4 == 0 && OnSegment(p2, q1, q2));
    }

    // Whether q, on the line of p r, is between them.
    private bool OnSegment(int p, int q, int r)
    {
        ref readonly var a = ref _nodes[p];
        ref readonly var b = ref _nodes[q];
        ref readonly var c = ref _nodes[r];
        return b.X <= Math.Max(a.X, c.X) && b.X >= Math.Min(a.X, c.X) && b.Y <= Math.Max(a.Y, c.Y) && b.Y >= Math.Min(a.Y, c.Y);
    }

    private bool CrossesRing(int a, int b)
    {
        int from = _nodes[a].Point, to = _nodes[b].Point;
        int p = a;
        do
        {
            _work--;
            int next = _nodes[p].Next;
            int i = _nodes[p].Point, j = _nodes[next].Point;
            if (i != from && j != from && i != to && j != to && Crosses(p, next, a, b)) return true;
            p = next;
        }
        while (p != a);
        return false;
    }

    // Whether the diagonal a b leaves a into the polygon.
    private bool LocallyInside(int a, int b)
    {
        int prev = _nodes[a].Prev, next = _nodes[a].Next;
        return Area(prev, a, next) < 0
            ? Area(a, b, next) >= 0 && Area(a, prev, b) >= 0
            : Area(a, b, prev) < 0 || Area(a, next, b) < 0;
    }

    private bool MiddleInside(int a, int b)
    {
        double px = (_nodes[a].X + _nodes[b].X) / 2, py = (_nodes[a].Y + _nodes[b].Y) / 2;
        bool inside = false;
        int p = a;
        do
        {
            _work--;
            ref readonly var from = ref _nodes[p];
            ref readonly var to = ref _nodes[from.Next];
            inside ^= EvenOdd.Crosses(from.X, from.Y, to.X, to.Y, px, py);
            p = from.Next;
        }
        while (p != a);
        return inside;
    }

    // Links a and b both ways: one ring becomes two, or a hole joins the
    // outer ring. The new copy of b starts the other half.
    private int Split(int a, int b)
    {
        int a2 = Add(_nodes[a].Point, _nodes[a].X, _nodes[a].Y);
        int b2 = Add(_nodes[b].Point, _nodes[b].X, _nodes[b].Y);
        int an = _nodes[a].Next, bp = _nodes[b].Prev;
        _nodes[a].Next = b;
        _nodes[b].Prev = a;
        _nodes[a2].Next = an;
        _nodes[an].Prev = a2;
        _nodes[b2].Next = a2;
        _nodes[a2].Prev = b2;
        _nodes[bp].Next = b2;
        _nodes[b2].Prev = bp;
        return b2;
    }

    // Links a point after last, or starts a ring with it.
    private int Insert(int point, WorldPoint at, int last)
    {
        int p = Add(point, at.X, at.Y);
        if (last == None)
        {
            _nodes[p].Prev = _nodes[p].Next = p;
            return p;
        }
        int next = _nodes[last].Next;
        _nodes[p].Next = next;
        _nodes[p].Prev = last;
        _nodes[next].Prev = p;
        _nodes[last].Next = p;
        return p;
    }

    private int Add(int point, double x, double y)
    {
        if (_nodeCount == _nodes.Length) Array.Resize(ref _nodes, 2 * _nodes.Length);
        _nodes[_nodeCount] = new Node { Point = point, X = x, Y = y };
        return _nodeCount++;
    }

    private void Unlink(int p)
    {
        ref readonly var node = ref _nodes[p];
        _nodes[node.Next].Prev = node.Prev;
        _nodes[node.Prev].Next = node.Next;
        if (node.PrevZ != None) _nodes[node.PrevZ].NextZ = node.NextZ;
        if (node.NextZ != None) _nodes[node.NextZ].PrevZ = node.PrevZ;
    }

    private void Emit(int a, int b, int c)
    {
        if (_triangles.Length < _triangleCount + 3) Array.Resize(ref _triangles, Math.Max(96, 2 * _triangles.Length));
        _triangles[_triangleCount++] = _nodes[a].Point;
        _triangles[_triangleCount++] = _nodes[b].Point;
        _triangles[_triangleCount++] = _nodes[c].Point;
    }

    private static bool InTriangle(double ax, double ay, double bx, double by, double cx, double cy, double px, double py) =>
        (cx - px) * (ay - py) >= (ax - px) * (cy - py)
        && (ax - px) * (by - py) >= (bx - px) * (ay - py)
        && (bx - px) * (cy - py) >= (cx - px) * (by - py);

    // The triangle of a corner of the ring, with its box.
    private readonly struct Corner(in Node a, in Node b, in Node c)
    {
        private readonly double _ax = a.X, _ay = a.Y, _bx = b.X, _by = b.Y, _cx = c.X, _cy = c.Y;

        public readonly double MinX = Math.Min(a.X, Math.Min(b.X, c.X));
        public readonly double MinY = Math.Min(a.Y, Math.Min(b.Y, c.Y));
        public readonly double MaxX = Math.Max(a.X, Math.Max(b.X, c.X));
        public readonly double MaxY = Math.Max(a.Y, Math.Max(b.Y, c.Y));

        // Whether the point is in the triangle; a point on its first corner
        // is a bridge's other end, not in it.
        public bool HoldsExceptFirst(double x, double y) =>
            x >= MinX && x <= MaxX && y >= MinY && y <= MaxY
            && !(x == _ax && y == _ay)
            && InTriangle(_ax, _ay, _bx, _by, _cx, _cy, x, y);
    }
}
