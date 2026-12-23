namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>
/// The triangles that fill a polygon by the even-odd rule, whatever its
/// rings do: what Leaflet fills (<c>fillRule: evenodd</c>) and what
/// <see cref="HitTester.TestPolygon"/> hits, so a region is filled exactly
/// where a tap on it lands.
///
/// <para>A polygon whose rings never meet, with every hole inside the first
/// ring, goes to <see cref="Earcut"/>, which makes the fewest triangles. One
/// that crosses or touches itself (a figure eight, a ring pinched at a
/// point), or whose rings are not outer and holes, is cut into trapezoids
/// (<see cref="EvenOddTrapezoids"/>), which take any input. So is a
/// polygon whose earcut does not add up to its area, the check earcut's own
/// tests use, or takes more than <see cref="MaxEarWork"/>: what is slow for
/// ears, a spiral, is not for trapezoids.</para>
///
/// <para><b>Cost.</b> Finding where the rings meet and cutting trapezoids
/// both sweep down the polygon and look, at every corner, at the edges
/// beside it: n times the edges a horizontal line crosses, which is a few
/// for a coastline and n for a comb. Fills run on the one thread the chart
/// draws on, so the two share <see cref="MaxWork"/>, and a polygon that
/// needs more is given up on. Regions have no holes; the holes are for
/// vector charts, whose areas have them.</para>
///
/// <para>Reuses its buffers: a triangulation allocates only while they grow.
/// Not thread safe.</para>
/// </summary>
public sealed class PolygonFill
{
    /// <summary>How far earcut's triangles may be off the polygon's area, as
    /// a share of it.</summary>
    public const double AreaTolerance = 1e-9;

    /// <summary>The edges looked at before a polygon is given up on.</summary>
    public const int MaxWork = 16_000_000;

    /// <summary>The vertices earcut looks at before the polygon is cut into
    /// trapezoids instead.</summary>
    public const int MaxEarWork = 4_000_000;

    private readonly Earcut _earcut = new();
    private readonly EvenOddTrapezoids _trapezoids = new();
    private readonly RingContacts _contacts = new();
    private WorldPoint[] _triangles = [];

    /// <summary>What every polygon so far took together, for a caller that
    /// spreads many over several frames.</summary>
    public long Work { get; private set; }

    /// <summary>Whether the last polygon was cut into trapezoids (tests).</summary>
    internal bool UsedTrapezoids { get; private set; }

    /// <summary>
    /// The triangles, three corners each; valid until the next call. Empty
    /// for a polygon of no area, and for one that crosses itself more than
    /// <see cref="RingContacts.MaxCrossings"/> times or takes more than
    /// <see cref="MaxWork"/>, when <paramref name="tooTangled"/> is true.
    /// </summary>
    /// <param name="points">Every ring's points, unwrapped; a ring may
    /// repeat its first point.</param>
    /// <param name="ringStarts">Where each ring after the first starts,
    /// ascending; empty for one ring.</param>
    /// <param name="tooTangled">Whether the polygon was given up on.</param>
    public ReadOnlySpan<WorldPoint> Triangulate(ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> ringStarts, out bool tooTangled)
    {
        int work = MaxWork;
        var triangles = Fill(points, ringStarts, ref work, out tooTangled);
        Work += MaxWork - work;
        return triangles;
    }

    private ReadOnlySpan<WorldPoint> Fill(ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> ringStarts, scoped ref int work,
        out bool tooTangled)
    {
        UsedTrapezoids = false;
        tooTangled = !_contacts.Find(points, ringStarts, ref work);
        if (tooTangled) return [];
        if (!_contacts.Any && HolesInside(points, ringStarts, ref work))
        {
            var corners = _earcut.Triangulate(points, ringStarts, MaxEarWork);
            Work += MaxEarWork - _earcut.WorkLeft;
            if (_triangles.Length < corners.Length) _triangles = new WorldPoint[Math.Max(corners.Length, 2 * _triangles.Length)];
            for (int i = 0; i < corners.Length; i++) _triangles[i] = points[corners[i]];
            var filled = _triangles.AsSpan(0, corners.Length);
            double area = PolygonArea(points, ringStarts);
            if (Math.Abs(TrianglesArea(filled) - area) <= AreaTolerance * area) return filled;
        }
        UsedTrapezoids = true;
        tooTangled = !_trapezoids.TryCut(_contacts.Edges, _contacts.CrossingYs, ref work);
        return tooTangled ? [] : _trapezoids.Triangles;
    }

    // Whether every ring after the first is in the first and in no other; the
    // rings do not meet, so one point of each tells. False once the work is
    // used up, which leaves none for the trapezoids either.
    private static bool HolesInside(ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> ringStarts, ref int work)
    {
        for (int h = 1; h <= ringStarts.Length; h++)
        {
            var hole = Ring(points, ringStarts, h);
            if (hole.IsEmpty) continue;
            for (int r = 0; r <= ringStarts.Length; r++)
            {
                if (r == h) continue;
                var ring = Ring(points, ringStarts, r);
                if ((work -= ring.Length) < 0 || EvenOdd.Contains(ring, hole[0]) != (r == 0)) return false;
            }
        }
        return true;
    }

    /// <summary>Ring <paramref name="ring"/> of the polygon, 0 the first.</summary>
    internal static ReadOnlySpan<WorldPoint> Ring(ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> ringStarts, int ring)
    {
        int start = ring == 0 ? 0 : ringStarts[ring - 1];
        int end = ring < ringStarts.Length ? ringStarts[ring] : points.Length;
        return points[start..end];
    }

    // Twice the area of the first ring less its holes'.
    private static double PolygonArea(ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> ringStarts)
    {
        double area = 0;
        for (int r = 0; r <= ringStarts.Length; r++)
        {
            var ring = Ring(points, ringStarts, r);
            double sum = 0;
            for (int i = 1; i + 1 < ring.Length; i++) sum += Cross(ring[0], ring[i], ring[i + 1]);
            area += r == 0 ? Math.Abs(sum) : -Math.Abs(sum);
        }
        return area;
    }

    private static double TrianglesArea(ReadOnlySpan<WorldPoint> triangles)
    {
        double area = 0;
        for (int i = 0; i < triangles.Length; i += 3) area += Math.Abs(Cross(triangles[i], triangles[i + 1], triangles[i + 2]));
        return area;
    }

    /// <summary>Twice the signed area of the triangle a b c.</summary>
    internal static double Cross(WorldPoint a, WorldPoint b, WorldPoint c) =>
        (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
}
