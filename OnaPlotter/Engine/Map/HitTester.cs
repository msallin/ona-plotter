using System.Runtime.CompilerServices;
using OnaPlotter.Engine.Map.Geometry;

namespace OnaPlotter.Engine.Map;

/// <summary>
/// Finds what a tap, a long-press or the hovering mouse is on: the one hit
/// path of the engine. The caller starts a query with <see cref="Begin"/>,
/// each layer offers its features (an <see cref="IHitSource"/>) through
/// <see cref="TestIcon"/>, <see cref="TestPolyline"/> and
/// <see cref="TestPolygon"/>, and <see cref="Result"/> is the winner by
/// <see cref="HitResult.Beats"/>: the top slot, then the nearest, then the
/// one drawn on top. A miss (<see cref="HitResult.IsHit"/> false) is what
/// opens the chart's context menu.
///
/// <para><b>Targets.</b> For a finger or a pen every feature is at least
/// <see cref="MinTargetPx"/> across, the touch-target floor the layout
/// tests hold the chrome to: an icon's sprite rect is padded to that square
/// about its centre, and a line takes touches within half of it of its
/// centreline (or within its half width, if wider). The mouse is precise:
/// it takes what is drawn plus <see cref="MouseTolerancePx"/>, the
/// anti-aliased edge, so a hover tooltip does not open 20 px from a line.
/// A fill takes points inside it and nothing else; its outline, if it has
/// one, is a line.</para>
///
/// <para><b>Geometry.</b> Features are given in world units, as layers
/// keep them, and taken in the world copy the engine draws them in, by
/// <see cref="WorldWrap"/>'s rule: an icon, and the first point of a line
/// or polygon, in the copy the camera shows (<see cref="WorldWrap.NearView"/>);
/// every further point of a line or ring next to the point before it. With
/// more than one world on screen, a tap on a repeated copy hits only what is
/// drawn there, the tiles, and a passage longer than half a world is hit
/// along its whole drawn length. A layer that places its shape itself says
/// where (<see cref="TestPlacedPolyline"/>, the shift of
/// <see cref="TestPolygon(in HitTarget, ReadOnlySpan{WorldPoint}, double)"/>).
/// The camera is a similarity transform
/// (rotation and uniform scale), so a line's distance is measured in world
/// units (<see cref="SegmentMath"/>) and scaled to pixels, with no
/// projection per vertex and exact at any bearing; a fill is tested in
/// world units outright. Icons are projected, since their sprites are
/// screen-aligned. An icon's target is the axis-aligned sprite rect: a
/// rotated vessel sprite under the minimum size is covered by the padded
/// square at any heading.</para>
///
/// <para><b>Bad data.</b> A NaN or infinite position (an anchor, a vertex)
/// never hits: positions are data, a tap must not fail because one
/// feature's data is broken, and a NaN distance would neither win nor lose
/// against the others. Sizes and widths come from the layer's own drawing
/// code, not from data, so a NaN there is a bug in it and throws.</para>
///
/// <para>Allocation free; one instance is reused for every query. Not
/// thread safe.</para>
/// </summary>
public sealed class HitTester
{
    /// <summary>Smallest touch target, in CSS pixels across.</summary>
    public const double MinTargetPx = 44;

    /// <summary>How far past the drawn edge the mouse still hits, in CSS
    /// pixels: the anti-aliased fringe.</summary>
    public const double MouseTolerancePx = 1;

    private const double MinHalfTargetPx = MinTargetPx / 2;

    private static readonly int[] SingleRing = [0];

    private MapCamera? _camera;
    private WorldPoint _touchWorld;
    private double _scale;
    // The reach of a feature of half size h: max(h + _slack, _minHalf).
    private double _slack;
    private double _minHalf;
    private HitResult _best;

    /// <summary>The touch the current query tests, in CSS pixels.</summary>
    public ScreenPoint Point { get; private set; }

    /// <summary>The winning hit so far; <see cref="HitResult.Miss"/> until
    /// something was hit.</summary>
    public HitResult Result => _best;

    /// <summary>The camera of the current query.</summary>
    /// <exception cref="InvalidOperationException">No query was begun.</exception>
    public MapCamera Camera => _camera ?? throw new InvalidOperationException("call Begin before testing features");

    /// <summary>The query point in world units (the camera's world copy).</summary>
    public WorldPoint World => _touchWorld;

    /// <summary>How far from its centre, in CSS px, the current pointer
    /// hits a feature of half size <paramref name="halfPx"/>: the drawn
    /// size plus the mouse's edge, or the touch floor. For a source's own
    /// bounds rejection, so it rejects by the reach the tester applies.</summary>
    public double ReachPx(double halfPx) => Reach(halfPx);

    /// <summary>The pointer the current query is for.</summary>
    public PointerKind Pointer { get; private set; }

    /// <summary>Starts a query for <paramref name="pointer"/> at
    /// <paramref name="point"/>, forgetting the previous one.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The point is NaN or infinite.</exception>
    public void Begin(MapCamera camera, ScreenPoint point, PointerKind pointer)
    {
        ArgumentNullException.ThrowIfNull(camera);
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
            throw new ArgumentOutOfRangeException(nameof(point), point, "the touch point must be finite");
        _camera = camera;
        Point = point;
        Pointer = pointer;
        bool mouse = pointer == PointerKind.Mouse;
        _slack = mouse ? MouseTolerancePx : 0;
        _minHalf = mouse ? 0 : MinHalfTargetPx;
        _touchWorld = camera.ScreenToWorld(point);
        _scale = camera.Scale;
        _best = HitResult.Miss;
    }

    /// <summary>
    /// Tests an icon whose sprite covers <paramref name="rect"/> about the
    /// screen point of <paramref name="anchor"/>. Returns whether the touch
    /// is within its target, whether or not it wins.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The rect has a NaN or
    /// infinite field, or a negative size.</exception>
    public bool TestIcon(in HitTarget target, WorldPoint anchor, in IconRect rect)
    {
        var camera = Camera;
        if (!float.IsFinite(rect.CenterX) || !float.IsFinite(rect.CenterY)
            || !float.IsFinite(rect.Width) || rect.Width < 0 || !float.IsFinite(rect.Height) || rect.Height < 0)
            throw new ArgumentOutOfRangeException(nameof(rect), rect, $"icon {target.Batch}/{target.Key} needs a finite rect with a non-negative size");
        if (!IsFinite(anchor)) return false;
        var screen = camera.WorldToScreen(WorldWrap.NearView(anchor, camera));
        double dx = Math.Abs(Point.X - (screen.X + rect.CenterX));
        double dy = Math.Abs(Point.Y - (screen.Y + rect.CenterY));
        double halfWidth = rect.Width / 2.0;
        double halfHeight = rect.Height / 2.0;
        if (dx > Reach(halfWidth) || dy > Reach(halfHeight)) return false;
        double distance = double.Hypot(Math.Max(0, dx - halfWidth), Math.Max(0, dy - halfHeight));
        Offer(new HitResult(HitKind.Icon, target, distance, -1));
        return true;
    }

    /// <summary>
    /// Tests a polyline of <paramref name="widthPx"/> CSS pixels through
    /// <paramref name="points"/>; a single point is a dot of that diameter
    /// (a round marker is hit as one, by its distance, not its box). A
    /// NaN or infinite point breaks the line: the segments on either side of
    /// it are skipped. Returns whether the touch is within its tolerance,
    /// whether or not it wins.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="widthPx"/>
    /// is NaN, infinite or negative.</exception>
    public bool TestPolyline(in HitTarget target, ReadOnlySpan<WorldPoint> points, float widthPx)
    {
        _ = Camera;
        CheckWidth(target, widthPx);
        double nearest2 = double.PositiveInfinity;
        int segment = -1;
        if (points.Length == 1 && IsFinite(points[0]))
        {
            // A dot: a zero-length segment, and no segment index to report.
            var dot = WorldWrap.NearView(points[0], _camera!);
            nearest2 = SegmentMath.DistanceSquaredToSegment(_touchWorld, dot, dot);
        }
        // The last finite point as drawn, and whether the point before this
        // one was finite (a segment needs both ends).
        WorldPoint previous = default;
        bool started = false, joined = false;
        for (int i = 0; i < points.Length; i++)
        {
            var p = points[i];
            if (!IsFinite(p))
            {
                joined = false;
                continue;
            }
            var drawn = started ? new WorldPoint(WorldWrap.Continue(p.X, previous.X), p.Y) : WorldWrap.NearView(p, _camera!);
            if (joined)
            {
                double d2 = SegmentMath.DistanceSquaredToSegment(_touchWorld, previous, drawn);
                if (d2 < nearest2)
                {
                    nearest2 = d2;
                    segment = i - 1;
                }
            }
            previous = drawn;
            started = joined = true;
        }
        return OfferLine(target, nearest2, segment, widthPx, widthPx);
    }

    /// <summary>
    /// Tests a polyline its layer placed itself: continuous
    /// <paramref name="points"/> (a single one is a dot), drawn
    /// <paramref name="shiftX"/> world units to the right of where they are
    /// kept. It takes the touch within <paramref name="targetPx"/> CSS
    /// pixels across (or the pointer's floor) and measures the distance from
    /// what is drawn, <paramref name="drawnPx"/> across: of two lines whose
    /// wide targets overlap the nearer one wins, not the later. Returns
    /// whether the touch is on it, whether or not it wins.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A width is NaN,
    /// infinite or negative.</exception>
    public bool TestPlacedPolyline(in HitTarget target, ReadOnlySpan<WorldPoint> points, double shiftX, float targetPx,
        float drawnPx)
    {
        _ = Camera;
        CheckWidth(target, targetPx);
        CheckWidth(target, drawnPx);
        if (points.IsEmpty) return false;
        var touch = new WorldPoint(_touchWorld.X - shiftX, _touchWorld.Y);
        double nearest2 = double.PositiveInfinity;
        int segment = -1;
        if (points.Length == 1) nearest2 = SegmentMath.DistanceSquaredToSegment(touch, points[0], points[0]);
        for (int i = 1; i < points.Length; i++)
        {
            double d2 = SegmentMath.DistanceSquaredToSegment(touch, points[i - 1], points[i]);
            if (!(d2 < nearest2)) continue;
            nearest2 = d2;
            segment = i - 1;
        }
        return OfferLine(target, nearest2, segment, targetPx, drawnPx);
    }

    private static void CheckWidth(in HitTarget target, float px, [CallerArgumentExpression(nameof(px))] string? name = null)
    {
        if (!float.IsFinite(px) || px < 0)
            throw new ArgumentOutOfRangeException(name, px, $"line {target.Batch}/{target.Key} needs a finite, non-negative width");
    }

    // A line whose centreline is the square root of nearest2 world units
    // from the touch: hit within targetPx across, its distance measured
    // from its edge at drawnPx.
    private bool OfferLine(in HitTarget target, double nearest2, int segment, float targetPx, float drawnPx)
    {
        double nearest = Math.Sqrt(nearest2) * _scale;
        if (!(nearest <= Reach(targetPx / 2.0))) return false;
        Offer(new HitResult(HitKind.Line, target, Math.Max(0, nearest - drawnPx / 2.0), segment));
        return true;
    }

    /// <summary>
    /// Tests the inside of the polygon <paramref name="ring"/> (closed
    /// implicitly, last point back to the first) by the even-odd rule.
    /// Returns whether the touch is inside, whether or not it wins.
    /// </summary>
    public bool TestPolygon(in HitTarget target, ReadOnlySpan<WorldPoint> ring) =>
        TestPolygon(target, ring, SingleRing, null);

    /// <summary>The same for a ring its layer unwrapped and draws
    /// <paramref name="shift"/> worlds along X from its points: no point is
    /// moved to another copy, however long its edge.</summary>
    public bool TestPolygon(in HitTarget target, ReadOnlySpan<WorldPoint> ring, double shift) =>
        TestPolygon(target, ring, SingleRing, shift);

    /// <summary>
    /// Tests the inside of a polygon with holes: <paramref name="points"/>
    /// holds its rings one after another, ring <c>k</c> starting at
    /// <c>ringStarts[k]</c> and each closed implicitly. Inside is by the
    /// even-odd rule across all rings, so a touch in a hole (or on an island
    /// inside a hole) is decided by how many rings enclose it. A ring of
    /// fewer than three points encloses nothing. Returns whether the touch
    /// is inside, whether or not it wins; any NaN or infinite point makes it
    /// a miss.
    /// Example: an outer square and a smaller square inside it as a second
    /// ring; a touch between the two is inside, one in the inner square is
    /// not.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="ringStarts"/>
    /// does not start at 0, does not increase, or points past the end.</exception>
    public bool TestPolygon(in HitTarget target, ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> ringStarts) =>
        TestPolygon(target, points, ringStarts, null);

    private bool TestPolygon(in HitTarget target, ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> ringStarts, double? shift)
    {
        _ = Camera;
        if (ringStarts.IsEmpty || ringStarts[0] != 0)
            throw new ArgumentException($"polygon {target.Batch}/{target.Key}: the first ring starts at 0", nameof(ringStarts));
        for (int k = 1; k < ringStarts.Length; k++)
        {
            if (ringStarts[k] <= ringStarts[k - 1] || ringStarts[k] >= points.Length)
                throw new ArgumentException($"polygon {target.Batch}/{target.Key}: ring starts must increase within the points", nameof(ringStarts));
        }
        foreach (var p in points)
        {
            if (!IsFinite(p)) return false;
        }
        if (points.Length < 3) return false;
        double firstX = Drawn(points[0], null, shift).X;
        bool inside = false;
        for (int k = 0; k < ringStarts.Length; k++)
        {
            int start = ringStarts[k];
            int end = k + 1 < ringStarts.Length ? ringStarts[k + 1] : points.Length;
            if (end - start >= 3 && OddCrossings(points[start..end], firstX, shift)) inside = !inside;
        }
        if (!inside) return false;
        Offer(new HitResult(HitKind.Fill, target, 0, -1));
        return true;
    }

    // Whether a horizontal ray from the touch to the right crosses the ring
    // an odd number of times, the ring's first point next to the polygon's.
    private bool OddCrossings(ReadOnlySpan<WorldPoint> ring, double polygonFirstX, double? shift)
    {
        var first = Drawn(ring[0], polygonFirstX, shift);
        var a = first;
        bool odd = false;
        for (int i = 1; i <= ring.Length; i++)
        {
            var b = i < ring.Length ? Drawn(ring[i], a.X, shift) : first;
            odd ^= EvenOdd.Crosses(a.X, a.Y, b.X, b.Y, _touchWorld.X, _touchWorld.Y);
            a = b;
        }
        return odd;
    }

    // A point where it is drawn: moved by its layer's shift, else next to the
    // point before it, else (the first) in the copy the camera shows.
    private WorldPoint Drawn(WorldPoint p, double? previousX, double? shift) =>
        shift is double by ? new WorldPoint(p.X + by, p.Y)
        : previousX is double before ? new WorldPoint(WorldWrap.Continue(p.X, before), p.Y)
        : WorldWrap.NearView(p, _camera!);

    private double Reach(double half) => Math.Max(half + _slack, _minHalf);

    private void Offer(in HitResult hit)
    {
        if (hit.Beats(_best)) _best = hit;
    }

    private static bool IsFinite(WorldPoint p) => double.IsFinite(p.X) && double.IsFinite(p.Y);
}
