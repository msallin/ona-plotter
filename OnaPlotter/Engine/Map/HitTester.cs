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
/// <see cref="WorldWrap"/>'s rule: an icon, and the first point of a line,
/// in the copy the camera shows (<see cref="WorldWrap.NearView"/>); every
/// further point of a line next to the point before it. With
/// more than one world on screen, a tap on a repeated copy hits only what is
/// drawn there, the tiles, and a passage longer than half a world is hit
/// along its whole drawn length. A layer that places its shape itself says
/// where (<see cref="TestPlacedPolyline"/>, <see cref="TestPolygon"/>).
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
    /// size plus the mouse's edge, or the touch floor. For a line source's own
    /// bounds rejection, so it rejects by the reach the tester applies.</summary>
    public double ReachPx(double halfPx) => Reach(halfPx);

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
    /// Tests a round mark <paramref name="diameterPx"/> across at
    /// <paramref name="at"/>, as <see cref="TestPolyline"/> does a single
    /// point, after a cheap rejection by its reach around it.
    /// </summary>
    public bool TestDot(in HitTarget target, WorldPoint at, float diameterPx)
    {
        _ = Camera;
        return IsWithin(at, Reach(diameterPx / 2.0))
            && TestPolyline(target, new ReadOnlySpan<WorldPoint>(in at), diameterPx);
    }

    /// <summary>
    /// Whether a sprite reaching <paramref name="halfPx"/> from
    /// <paramref name="at"/> may be under the touch: the rejection to make
    /// before <see cref="TestIcon"/>. The box is wider than the reach by the
    /// square root of 2, since a sprite stands upright on the screen and a
    /// turned chart turns its corners, the touch floor's included.
    /// </summary>
    public bool MayReachIcon(WorldPoint at, double halfPx)
    {
        _ = Camera;
        return IsWithin(at, Reach(halfPx) * Math.Sqrt(2));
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
    /// implicitly, last point back to the first) by the even-odd rule. Its
    /// layer unwrapped the ring and draws it <paramref name="shift"/> worlds
    /// along X from its points: no point is moved to another copy, however
    /// long its edge. Returns whether the touch is inside, whether or not it
    /// wins. A ring of fewer than three points encloses nothing, and any NaN
    /// or infinite point makes it a miss.
    /// </summary>
    public bool TestPolygon(in HitTarget target, ReadOnlySpan<WorldPoint> ring, double shift)
    {
        _ = Camera;
        foreach (var p in ring)
        {
            if (!IsFinite(p)) return false;
        }
        if (ring.Length < 3) return false;
        bool inside = EvenOdd.Contains(ring, _touchWorld with { X = _touchWorld.X - shift });
        if (inside) Offer(new HitResult(HitKind.Fill, target, 0, -1));
        return inside;
    }

    private double Reach(double half) => Math.Max(half + _slack, _minHalf);

    // Whether the copy of `at` nearest the touch is within reachPx of it on
    // both world axes. A NaN is left to the test that follows.
    private bool IsWithin(WorldPoint at, double reachPx)
    {
        double reach = reachPx / _scale;
        return !(Math.Abs(WorldWrap.Near(at.X, _touchWorld.X) - _touchWorld.X) > reach
            || Math.Abs(at.Y - _touchWorld.Y) > reach);
    }

    private void Offer(in HitResult hit)
    {
        if (hit.Beats(_best)) _best = hit;
    }

    private static bool IsFinite(WorldPoint p) => double.IsFinite(p.X) && double.IsFinite(p.Y);
}
