namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>
/// The triangles that fill a polygon by the even-odd rule, whatever its rings
/// do: what <see cref="HitTester.TestPolygon"/> hits, so a region is filled
/// exactly where a tap on it lands.
///
/// <para>A polygon whose rings at most touch at corners they share, with
/// every hole inside the first ring, goes to <see cref="Earcut"/>, which
/// makes the fewest triangles. One that crosses itself (a figure eight) or
/// has edges that overlap, or whose rings are not outer and holes, is cut
/// into trapezoids (<see cref="EvenOddTrapezoids"/>), which take any input.
/// So is a polygon whose earcut does not add up to its area, the check
/// earcut's own tests use, or takes more ear work than it may
/// (<see cref="MaxEarWork"/>, unless told otherwise): what is slow for ears, a
/// spiral, is not for trapezoids.</para>
///
/// <para><b>Cost.</b> Finding where the rings meet and cutting trapezoids
/// both sweep down the polygon and look, at every corner, at the edges
/// beside it: n times the edges a horizontal line crosses, which is a few
/// for a coastline and n for a comb. The two share <see cref="MaxWork"/>, and
/// a polygon that needs more is given up on. Fills run on the one thread the
/// chart draws on, so <see cref="Start"/> and <see cref="Continue"/> fill a
/// large one over several frames. Regions have no holes; the holes are for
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
    public const int MaxEarWork = 1_000_000;

    private readonly int _maxEarWork;
    private readonly Earcut _earcut = new();
    private readonly EvenOddTrapezoids _trapezoids = new();
    private readonly RingContacts _contacts = new();
    private WorldPoint[] _triangles = [];
    private int _triangleCount;
    // Of MaxWork, for the polygon being filled.
    private int _workLeft;

    // What the next Continue goes on with, and where in the holes it is: the
    // hole and the ring it is held against.
    private enum Step : byte { Contacts, Holes, Trapezoids }
    private Step _step;
    private int _hole, _ring;

    /// <param name="maxEarWork">The vertices earcut may look at per polygon.
    /// It is not broken off between steps, so this bounds how long the one
    /// that cuts ears takes.</param>
    public PolygonFill(int maxEarWork = MaxEarWork) => _maxEarWork = maxEarWork;

    /// <summary>What every polygon so far took together, for a caller that
    /// spreads many over several frames.</summary>
    public long Work { get; private set; }

    /// <summary>Whether the last polygon is cut into trapezoids.</summary>
    internal bool UsedTrapezoids => _step == Step.Trapezoids;

    /// <summary>Whether the last polygon was given up on: it crosses itself
    /// more than <see cref="RingContacts.MaxCrossings"/> times or takes more
    /// than <see cref="MaxWork"/>.</summary>
    public bool TooTangled { get; private set; }

    /// <summary>The triangles of the polygon last filled, three corners each;
    /// valid until the next is started. Empty for a polygon of no area and
    /// for one given up on.</summary>
    public ReadOnlySpan<WorldPoint> Triangles =>
        TooTangled ? [] : UsedTrapezoids ? _trapezoids.Triangles : _triangles.AsSpan(0, _triangleCount);

    /// <summary>The same triangles as indices into the polygon's points, when
    /// ears filled it: a renderer that takes indices then needs each point
    /// once. Empty when trapezoids did, whose corners need not be points of
    /// the polygon. Valid as long as <see cref="Triangles"/>.</summary>
    public ReadOnlySpan<int> Corners =>
        TooTangled || UsedTrapezoids ? [] : _earcut.Triangles[.._triangleCount];

    /// <summary>
    /// Fills a polygon in one go: its <see cref="Triangles"/>.
    /// </summary>
    /// <param name="points">Every ring's points, unwrapped; a ring may
    /// repeat its first point.</param>
    /// <param name="ringStarts">Where each ring after the first starts,
    /// ascending; empty for one ring.</param>
    /// <param name="tooTangled">Whether the polygon was given up on
    /// (<see cref="TooTangled"/>).</param>
    public ReadOnlySpan<WorldPoint> Triangulate(ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> ringStarts, out bool tooTangled)
    {
        Start(points, ringStarts);
        // With all of the work there is, it is done at once.
        Continue(points, ringStarts, MaxWork);
        tooTangled = TooTangled;
        return Triangles;
    }

    /// <summary>Starts a polygon that <see cref="Continue"/> fills a part at
    /// a time; one not finished is dropped.</summary>
    public void Start(ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> ringStarts)
    {
        TooTangled = false;
        _triangleCount = 0;
        _workLeft = MaxWork;
        _step = Step.Contacts;
        (_hole, _ring) = (1, 0);
        _contacts.Start(points, ringStarts);
    }

    /// <summary>
    /// Goes on with the polygon started until it is filled or given up on
    /// (true), or about <paramref name="maxWork"/> edges were looked at
    /// (false). Ears are cut in one go, the ear work given to the constructor
    /// at most on top. The first call may take longer than its work says: it
    /// also sorts the edges, in one go. The triangles are the same however the
    /// work is divided.
    /// </summary>
    /// <param name="points">The points given to <see cref="Start"/>.</param>
    /// <param name="ringStarts">The ring starts given to it.</param>
    /// <param name="maxWork">The edges to look at now, more than 0.</param>
    public bool Continue(ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> ringStarts, int maxWork)
    {
        int given = Math.Min(maxWork, _workLeft), work = given;
        bool done = Fill(points, ringStarts, ref work);
        Work += given - work;
        _workLeft -= given - work;
        if (done || _workLeft > 0) return done;
        return TooTangled = true;
    }

    private bool Fill(ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> ringStarts, ref int work)
    {
        if (_step == Step.Contacts)
        {
            if (!_contacts.Find(ref work)) return false;
            if (_contacts.TooMany) return TooTangled = true;
            if (_contacts.AnyCross) StartTrapezoids();
            else _step = Step.Holes;
        }
        if (_step == Step.Holes)
        {
            if (AreHolesInside(points, ringStarts, ref work) is not { } inside) return false;
            if (inside && CutEars(points, ringStarts)) return true;
            StartTrapezoids();
        }
        return _trapezoids.Cut(_contacts.Edges, ref work);
    }

    private void StartTrapezoids()
    {
        _step = Step.Trapezoids;
        _trapezoids.Start(_contacts.Edges, _contacts.CrossingYs);
    }

    // Fills by ears; false when they take too much work or do not add up to
    // the polygon's area.
    private bool CutEars(ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> ringStarts)
    {
        var corners = _earcut.Triangulate(points, ringStarts, _maxEarWork);
        Work += _maxEarWork - _earcut.WorkLeft;
        Buffers.EnsureCapacityDiscarding(ref _triangles, corners.Length);
        for (int i = 0; i < corners.Length; i++) _triangles[i] = points[corners[i]];
        _triangleCount = corners.Length;
        double area = PolygonArea(points, ringStarts);
        return Math.Abs(TrianglesArea(_triangles.AsSpan(0, _triangleCount)) - area) <= AreaTolerance * area;
    }

    // Whether every ring after the first is in the first and in no other: one
    // point of each tells, as the rings do not cross. They may touch at their
    // corners, so it is the middle of an edge, which is on no other ring.
    // Null when the work is used up first: the next call goes on.
    private bool? AreHolesInside(ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> ringStarts, ref int work)
    {
        for (; _hole <= ringStarts.Length; _hole++, _ring = 0)
        {
            var hole = Ring(points, ringStarts, _hole);
            if (hole.IsEmpty) continue;
            var point = MiddleOfAnEdge(hole);
            for (; _ring <= ringStarts.Length; _ring++)
            {
                if (_ring == _hole) continue;
                if (work <= 0) return null;
                var ring = Ring(points, ringStarts, _ring);
                work -= ring.Length;
                if (EvenOdd.Contains(ring, point) != (_ring == 0)) return false;
            }
        }
        return true;
    }

    // Of the first edge of some length; the ring's point if it has none.
    private static WorldPoint MiddleOfAnEdge(ReadOnlySpan<WorldPoint> ring)
    {
        var from = ring[0];
        foreach (var to in ring)
        {
            if (to != from) return new((from.X + to.X) / 2, (from.Y + to.Y) / 2);
        }
        return from;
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
