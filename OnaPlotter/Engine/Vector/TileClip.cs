using System.Runtime.InteropServices;

namespace OnaPlotter.Engine.Vector;

/// <summary>
/// Cuts a feature's geometry at the tile's edge: tiles hold a strip of their
/// neighbours, and what is drawn of it would lie over the neighbour's own.
/// Coordinates are tile units, the tile the square from 0 to its extent. A
/// point cut in on an edge has exactly 0 or the extent there, and two
/// neighbours cut a segment they share at the same place, so no gap shows
/// between them. Computed in <see cref="double"/>: any 32-bit input is safe.
/// </summary>
public static class TileClip
{
    // The tile's sides in the order they cut: west, east, north, south.
    private const int Sides = 4;

    /// <summary>The most points <see cref="ClipRing"/> writes for a ring of
    /// <paramref name="points"/>: between two parallel sides an edge leaves
    /// two at most, and there are two such pairs.</summary>
    public static int MaxRingPoints(int points) => 4 * points;

    /// <summary>
    /// Clips a ring by Sutherland and Hodgman. A ring that leaves the tile
    /// several times stays one ring, its pieces joined along the edges, which
    /// fills the same.
    /// </summary>
    /// <param name="ring">x, y pairs, closed implicitly.</param>
    /// <param name="into">Room for <see cref="MaxRingPoints"/> x, y
    /// pairs.</param>
    /// <returns>The points written; less than 3 when nothing of the ring is
    /// in the tile.</returns>
    public static int ClipRing(ReadOnlySpan<int> ring, int extent, Span<double> into)
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        for (int i = 0; i < ring.Length; i += 2)
        {
            minX = Math.Min(minX, ring[i]);
            maxX = Math.Max(maxX, ring[i]);
            minY = Math.Min(minY, ring[i + 1]);
            maxY = Math.Max(maxY, ring[i + 1]);
        }
        if (maxX < 0 || maxY < 0 || minX > extent || minY > extent) return 0;
        // Most rings of a tile are wholly in it.
        if (minX >= 0 && minY >= 0 && maxX <= extent && maxY <= extent)
        {
            for (int i = 0; i < ring.Length; i++) into[i] = ring[i];
            return ring.Length / 2;
        }
        var clipper = new RingClipper(stackalloc SideState[Sides], extent, MemoryMarshal.Cast<double, WorldPoint>(into));
        for (int i = 0; i < ring.Length; i += 2) clipper.Add(new WorldPoint(ring[i], ring[i + 1]));
        return clipper.Close();
    }

    /// <summary>Clips a segment to the tile; false when it is outside. One
    /// that only touches an edge or a corner may be left with no
    /// length.</summary>
    public static bool ClipSegment(ref double x0, ref double y0, ref double x1, ref double y1, int extent)
    {
        WorldPoint a = new(x0, y0), b = new(x1, y1);
        for (int side = 0; side < Sides; side++)
        {
            bool aIn = IsInside(side, a, extent), bIn = IsInside(side, b, extent);
            if (!aIn && !bIn) return false;
            if (aIn == bIn) continue;
            var cut = Cut(side, a, b, extent);
            if (aIn) b = cut;
            else a = cut;
        }
        (x0, y0, x1, y1) = (a.X, a.Y, b.X, b.Y);
        return true;
    }

    private static bool IsInside(int side, WorldPoint p, int extent) => side switch
    {
        0 => p.X >= 0,
        1 => p.X <= extent,
        2 => p.Y >= 0,
        _ => p.Y <= extent,
    };

    // Where the segment from a to b, one end on either side, crosses the
    // side's line.
    private static WorldPoint Cut(int side, WorldPoint a, WorldPoint b, int extent)
    {
        double edge = side is 0 or 2 ? 0 : extent;
        return side < 2
            ? new WorldPoint(edge, Between(a.Y, b.Y, (edge - a.X) / (b.X - a.X)))
            : new WorldPoint(Between(a.X, b.X, (edge - a.Y) / (b.Y - a.Y)), edge);
    }

    // Rounding must not carry a point past either end, and so off the tile
    // on a side that cut before.
    private static double Between(double from, double to, double t) =>
        Math.Clamp(from + (to - from) * t, Math.Min(from, to), Math.Max(from, to));

    // What a side has seen of the ring that reaches it.
    private struct SideState
    {
        public WorldPoint First, Last;
        public bool Any;
    }

    // The four cuts in a row, each point handed on from side to side, so no
    // ring between them is stored.
    private ref struct RingClipper(Span<SideState> sides, int extent, Span<WorldPoint> into)
    {
        private readonly Span<SideState> _sides = sides;
        private readonly Span<WorldPoint> _into = into;
        private int _count;

        public void Add(WorldPoint p) => Add(0, p);

        // Every side cuts the edge from the ring's last point to its first.
        public int Close()
        {
            for (int side = 0; side < Sides; side++)
            {
                var state = _sides[side];
                if (state.Any && IsInside(side, state.Last, extent) != IsInside(side, state.First, extent))
                    Add(side + 1, Cut(side, state.Last, state.First, extent));
            }
            if (_count > 1 && _into[_count - 1] == _into[0]) _count--;
            return _count;
        }

        private void Add(int side, WorldPoint p)
        {
            if (side == Sides)
            {
                // A corner of the ring on the edge is both a cut and a point.
                if (_count == 0 || _into[_count - 1] != p) _into[_count++] = p;
                return;
            }
            ref var state = ref _sides[side];
            bool inside = IsInside(side, p, extent);
            if (!state.Any) state.First = p;
            else if (IsInside(side, state.Last, extent) != inside) Add(side + 1, Cut(side, state.Last, p, extent));
            state.Any = true;
            state.Last = p;
            if (inside) Add(side + 1, p);
        }
    }
}
