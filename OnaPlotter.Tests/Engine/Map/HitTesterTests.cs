using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using static OnaPlotter.Tests.Engine.Map.LabelTestSupport;

namespace OnaPlotter.Tests.Engine.Map;

/// <summary>
/// <see cref="HitTester"/>: the 44 px icon target and the sprite's own
/// rect, line tolerance and the nearest segment (against a screen-space
/// oracle, at any bearing), point in
/// polygon, world copies, which hit wins and that the winner does not
/// depend on the test order.
/// </summary>
public class HitTesterTests
{
    private const double Eps = 1e-6;
    private static readonly HitTarget Vessel = new(SceneSlot.Icons, 0, new BatchHandle(3), 3);
    private static readonly HitTarget Route = new(SceneSlot.Routes, 0, new BatchHandle(4), 0);
    private static readonly HitTarget Region = new(SceneSlot.Regions, 0, new BatchHandle(5), 0);

    private static WorldPoint W(MapCamera camera, double x, double y) => camera.ScreenToWorld(new ScreenPoint(x, y));

    private static double PixelDistance(ScreenPoint p, ScreenPoint a, ScreenPoint b) =>
        Math.Sqrt(SegmentMath.DistanceSquaredToSegment(new WorldPoint(p.X, p.Y), new WorldPoint(a.X, a.Y), new WorldPoint(b.X, b.Y)));

    private static HitTester Query(MapCamera camera, double x, double y)
    {
        var tester = new HitTester();
        tester.Begin(camera, new ScreenPoint(x, y), PointerKind.Touch);
        return tester;
    }

    // ---- Lifecycle ----

    [Test]
    public async Task BeforeBegin_TestsThrow_AndTheResultIsAMiss()
    {
        var tester = new HitTester();
        await Assert.That(tester.Result.IsHit).IsFalse();
        await Assert.That(() => tester.TestIcon(Vessel, new WorldPoint(0.5, 0.5), IconRect.Centered(10, 10))).Throws<InvalidOperationException>();
        await Assert.That(() => tester.TestPolyline(Route, [new WorldPoint(0.5, 0.5)], 2)).Throws<InvalidOperationException>();
        await Assert.That(() => tester.TestPolygon(Region, [new WorldPoint(0.5, 0.5)], 0)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Begin_RejectsANonFinitePoint_AndANullCamera()
    {
        var tester = new HitTester();
        await Assert.That(() => tester.Begin(Camera(), new ScreenPoint(double.NaN, 0), PointerKind.Touch)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => tester.Begin(Camera(), new ScreenPoint(0, double.PositiveInfinity), PointerKind.Touch)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => tester.Begin(null!, new ScreenPoint(0, 0), PointerKind.Touch)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task Begin_ForgetsThePreviousQuery()
    {
        var camera = Camera();
        var tester = Query(camera, 400, 300);
        tester.TestIcon(Vessel, W(camera, 400, 300), IconRect.Centered(10, 10));
        await Assert.That(tester.Result.IsHit).IsTrue();
        tester.Begin(camera, new ScreenPoint(10, 10), PointerKind.Touch);
        await Assert.That(tester.Result).IsEqualTo(HitResult.Miss);
        await Assert.That(tester.Point).IsEqualTo(new ScreenPoint(10, 10));
    }

    // ---- Dots and the rejection before an icon ----

    [Test]
    [Arguments(400.0, true)]
    [Arguments(421.9, true)]    // in the 44 px floor
    [Arguments(422.5, false)]
    public async Task TestDot_HitsWithinItsReach(double x, bool hit)
    {
        var camera = Camera();
        var tester = Query(camera, x, 300);
        await Assert.That(tester.TestDot(Vessel, W(camera, 400, 300), 10)).IsEqualTo(hit);
        await Assert.That(tester.Result.IsHit).IsEqualTo(hit);
        if (hit) await Assert.That(tester.Result.Target).IsEqualTo(Vessel);
    }

    [Test]
    public async Task TestDot_HitsAcrossTheAntimeridian()
    {
        // The touch just west of the line, the dot 5 px on, kept at x near 0.
        var camera = Camera();
        camera.JumpTo(new WorldPoint(1 - 2 / camera.Scale, 0.5));
        var centre = camera.ViewportCenter;
        var tester = Query(camera, centre.X, centre.Y);
        var at = new WorldPoint(Projection.WrapX(W(camera, centre.X + 5, centre.Y).X), 0.5);
        await Assert.That(at.X).IsLessThan(0.5);
        await Assert.That(tester.TestDot(Vessel, at, 10)).IsTrue();
    }

    [Test]
    public async Task MayReachIcon_KeepsTheCornerOfTheTouchSquare_OnATurnedChart()
    {
        // The corner of the 44 px square is 31 px from the sprite's centre,
        // and on a chart turned by 45 degrees that lies along a world axis.
        var camera = Camera();
        camera.JumpTo(camera.Center, bearingDeg: 45);
        var at = W(camera, 400, 300);
        var tester = Query(camera, 421.5, 321.5);
        await Assert.That(tester.MayReachIcon(at, 5)).IsTrue();
        await Assert.That(tester.TestIcon(Vessel, at, IconRect.Centered(10, 10))).IsTrue();
    }

    [Test]
    public async Task MayReachIcon_RejectsAMarkFarOff()
    {
        var camera = Camera();
        var tester = Query(camera, 400, 300);
        await Assert.That(tester.MayReachIcon(W(camera, 460, 300), 5)).IsFalse();
        await Assert.That(tester.MayReachIcon(W(camera, 400, 360), 5)).IsFalse();
    }

    // ---- Icons ----

    [Test]
    [Arguments(400.0, 300.0, true, 0.0)]          // on the sprite
    [Arguments(405.0, 305.0, true, 0.0)]          // its corner
    [Arguments(421.5, 300.0, true, 16.5)]         // in the 44 px pad
    [Arguments(421.9, 300.0, true, 16.9)]         // just inside the pad
    [Arguments(422.5, 300.0, false, 0.0)]
    [Arguments(378.5, 278.5, true, 23.334523779)] // the pad's corner: hypot(16.5, 16.5)
    [Arguments(400.0, 322.5, false, 0.0)]
    public async Task Icon_SmallSprite_PaddedToTheMinimumTarget(double x, double y, bool hit, double distance)
    {
        var camera = Camera();
        var tester = Query(camera, x, y);
        bool result = tester.TestIcon(Vessel, W(camera, 400, 300), IconRect.Centered(10, 10));
        await Assert.That(result).IsEqualTo(hit);
        await Assert.That(tester.Result.IsHit).IsEqualTo(hit);
        if (!hit) return;
        await Assert.That(tester.Result.Kind).IsEqualTo(HitKind.Icon);
        await Assert.That(tester.Result.Target).IsEqualTo(Vessel);
        await Assert.That(tester.Result.Segment).IsEqualTo(-1);
        await Assert.That(tester.Result.DistancePx).IsEqualTo(distance).Within(Eps);
    }

    [Test]
    [Arguments(429.0, 300.0, true, 0.0)]    // within the 60 px width
    [Arguments(431.0, 300.0, false, 0.0)]   // wider than 44: no pad
    [Arguments(400.0, 321.0, true, 11.0)]   // 20 px tall: padded to 44
    [Arguments(400.0, 322.0, true, 12.0)]   // the pad's own edge
    [Arguments(400.0, 323.0, false, 0.0)]
    public async Task Icon_LargeSprite_KeepsItsOwnRectOnTheLongSide(double x, double y, bool hit, double distance)
    {
        var camera = Camera();
        var tester = Query(camera, x, y);
        await Assert.That(tester.TestIcon(Vessel, W(camera, 400, 300), IconRect.Centered(60, 20))).IsEqualTo(hit);
        if (hit) await Assert.That(tester.Result.DistancePx).IsEqualTo(distance).Within(Eps);
    }

    [Test]
    public async Task Icon_RectOffsetFromItsAnchor()
    {
        // A pin drawn above its point: the rect is centred 20 px up.
        var camera = Camera();
        var pin = new IconRect(0, -20, 20, 30);
        var tester = Query(camera, 400, 280);
        tester.TestIcon(Vessel, W(camera, 400, 300), pin);
        await Assert.That(tester.Result.DistancePx).IsEqualTo(0.0).Within(Eps);
        tester.Begin(camera, new ScreenPoint(400, 303), PointerKind.Touch);
        await Assert.That(tester.TestIcon(Vessel, W(camera, 400, 300), pin)).IsFalse();
    }

    [Test]
    public async Task Icon_RectBesideItsAnchor()
    {
        // A flag flown to the right of its point: the rect is centred 100 px on.
        var camera = Camera();
        var tester = Query(camera, 500, 300);
        await Assert.That(tester.TestIcon(Vessel, W(camera, 400, 300), new IconRect(100, 0, 20, 20))).IsTrue();
        await Assert.That(tester.Result.DistancePx).IsEqualTo(0.0).Within(Eps);
    }

    [Test]
    public async Task Icon_ZeroSizeSprite_IsStillA44PxTarget()
    {
        var camera = Camera();
        var tester = Query(camera, 420, 300);
        await Assert.That(tester.TestIcon(Vessel, W(camera, 400, 300), IconRect.Centered(0, 0))).IsTrue();
        await Assert.That(tester.Result.DistancePx).IsEqualTo(20.0).Within(Eps);
    }

    [Test]
    public async Task Icon_InvalidRect_Throws()
    {
        var camera = Camera();
        var tester = Query(camera, 400, 300);
        IconRect[] bad = [new(float.NaN, 0, 10, 10), new(0, float.PositiveInfinity, 10, 10), new(0, 0, -1, 10), new(0, 0, 10, float.NaN)];
        foreach (var rect in bad)
            await Assert.That(() => tester.TestIcon(Vessel, W(camera, 400, 300), rect)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Icon_RotatedMap_HitsWhereTheAnchorIsDrawn_SpriteStaysUpright()
    {
        // A vessel 100 px east of the centre north-up is 100 px above it
        // with east up. Its 10x30 sprite stays upright on screen.
        var camera = Camera();
        var anchor = W(camera, 783, 512);
        camera.SetBearing(90);
        var at = camera.WorldToScreen(anchor);
        await Assert.That(at.X).IsEqualTo(683.0).Within(Eps);
        await Assert.That(at.Y).IsEqualTo(412.0).Within(Eps);
        var tester = Query(camera, 683, 412 + 14);
        await Assert.That(tester.TestIcon(Vessel, anchor, IconRect.Centered(10, 30))).IsTrue();
        await Assert.That(tester.Result.DistancePx).IsEqualTo(0.0).Within(Eps);
        tester.Begin(camera, new ScreenPoint(783, 512), PointerKind.Touch);
        await Assert.That(tester.TestIcon(Vessel, anchor, IconRect.Centered(10, 30))).IsFalse();
    }

    [Test]
    public async Task Icon_AnchorInAnotherWorldCopy_IsFoundNextToTheCamera()
    {
        var camera = new MapCamera(ViewportWidth, ViewportHeight, 2);
        camera.JumpTo(Projection.ToWorld(-17, -179.995), 14);
        var anchor = W(camera, 600, 500);
        var tester = Query(camera, 600, 500);
        await Assert.That(tester.TestIcon(Vessel, anchor with { X = anchor.X + 1 }, IconRect.Centered(10, 10))).IsTrue();
        await Assert.That(tester.TestIcon(Vessel, anchor with { X = anchor.X - 3 }, IconRect.Centered(10, 10))).IsTrue();
    }

    // ---- Lines ----

    [Test]
    [Arguments(2f, 400.0, 521.0, true, 20.0)]     // thin line: 22 px tolerance
    [Arguments(2f, 400.0, 501.0, true, 0.0)]      // on the stroke
    [Arguments(2f, 400.0, 521.9, true, 20.9)]     // just inside the tolerance
    [Arguments(2f, 400.0, 523.0, false, 0.0)]
    [Arguments(2f, 720.0, 500.0, true, 19.0)]     // past the end: endpoint distance
    [Arguments(2f, 730.0, 500.0, false, 0.0)]
    [Arguments(80f, 400.0, 539.0, true, 0.0)]     // wide line: its own half width
    [Arguments(80f, 400.0, 541.0, false, 0.0)]
    [Arguments(0f, 400.0, 510.0, true, 10.0)]
    public async Task Line_TouchToleranceAndDistance(float width, double x, double y, bool hit, double distance)
    {
        var camera = Camera();
        var tester = Query(camera, x, y);
        WorldPoint[] line = [W(camera, 100, 500), W(camera, 700, 500)];
        await Assert.That(tester.TestPolyline(Route, line, width)).IsEqualTo(hit);
        if (!hit) return;
        await Assert.That(tester.Result.Kind).IsEqualTo(HitKind.Line);
        await Assert.That(tester.Result.DistancePx).IsEqualTo(distance).Within(Eps);
        await Assert.That(tester.Result.Segment).IsEqualTo(0);
    }

    [Test]
    public async Task Line_ReportsTheNearestSegment_TheFirstOnATie()
    {
        // An L: (100,100)-(500,100)-(500,500). A tap right of the corner
        // leg is nearest segment 1; one equally far from both legs (on
        // the bisector inside the corner) takes segment 0.
        var camera = Camera();
        WorldPoint[] line = [W(camera, 100, 100), W(camera, 500, 100), W(camera, 500, 500)];
        var tester = Query(camera, 510, 300);
        tester.TestPolyline(Route, line, 2);
        await Assert.That(tester.Result.Segment).IsEqualTo(1);
        await Assert.That(tester.Result.DistancePx).IsEqualTo(9.0).Within(Eps);
        tester.Begin(camera, new ScreenPoint(500, 100), PointerKind.Touch);
        tester.TestPolyline(Route, line, 2);
        await Assert.That(tester.Result.Segment).IsEqualTo(0);
    }

    [Test]
    public async Task Line_SinglePointIsADot_EmptyIsAMiss()
    {
        var camera = Camera();
        var tester = Query(camera, 410, 300);
        await Assert.That(tester.TestPolyline(Route, [], 2)).IsFalse();
        await Assert.That(tester.TestPolyline(Route, [W(camera, 400, 300)], 4)).IsTrue();
        await Assert.That(tester.Result.DistancePx).IsEqualTo(8.0).Within(Eps);
        // A dot has no segment an edit could insert into.
        await Assert.That(tester.Result.Segment).IsEqualTo(-1);
    }

    [Test]
    public async Task Line_LongerThanHalfAWorld_IsHitWhereItIsDrawn_AndNowhereElse()
    {
        // At zoom 2 (1024 px a world) a 1366 px viewport centred on X 0.2
        // shows X -0.47 to 0.87. An ocean passage through X 0.0, 0.3, 0.6
        // and 0.9 is drawn from its first point next to the centre, each next
        // point continuing from the one before: at 0.0 to 0.9. A tap on its
        // last leg at X 0.85 hits it; a tap at X -0.15, where that leg's
        // other world copy would be but nothing is drawn, misses.
        var camera = new MapCamera(ViewportWidth, ViewportHeight, 2);
        camera.JumpTo(new WorldPoint(0.2, 0.5), 2);
        WorldPoint[] passage = [new(0.0, 0.5), new(0.3, 0.5), new(0.6, 0.5), new(0.9, 0.5)];
        double offset = 5 / camera.Scale;
        var drawn = camera.WorldToScreen(new WorldPoint(0.85, 0.5 + offset));
        var tester = Query(camera, drawn.X, drawn.Y);
        await Assert.That(tester.TestPolyline(Route, passage, 2)).IsTrue();
        await Assert.That(tester.Result.Segment).IsEqualTo(2);
        await Assert.That(tester.Result.DistancePx).IsEqualTo(4.0).Within(1e-6);
        var copy = camera.WorldToScreen(new WorldPoint(-0.15, 0.5 + offset));
        await Assert.That(copy.X).IsGreaterThan(0.0);
        tester.Begin(camera, copy, PointerKind.Touch);
        await Assert.That(tester.TestPolyline(Route, passage, 2)).IsFalse();
    }

    [Test]
    public async Task PlacedLine_IsHitWhereItsLayerDrewIt_AndNotInTheCopyNearTheView()
    {
        var camera = Camera();
        WorldPoint[] kept = [W(camera, 100, 500) with { X = W(camera, 100, 500).X - 1 }, W(camera, 700, 500) with { X = W(camera, 700, 500).X - 1 }];
        var tester = Query(camera, 400, 510);
        await Assert.That(tester.TestPlacedPolyline(Route, kept, 0, 36, 2)).IsFalse();
        await Assert.That(tester.Result.IsHit).IsFalse();
        await Assert.That(tester.TestPlacedPolyline(Route, kept, 1, 36, 2)).IsTrue();
        await Assert.That(tester.Result.Kind).IsEqualTo(HitKind.Line);
        await Assert.That(tester.Result.Segment).IsEqualTo(0);
        await Assert.That(tester.Result.DistancePx).IsEqualTo(9.0).Within(1e-5);
    }

    [Test]
    [Arguments(PointerKind.Mouse, 18.5, true)]
    [Arguments(PointerKind.Mouse, 19.5, false)]
    [Arguments(PointerKind.Touch, 21.5, true)]
    [Arguments(PointerKind.Touch, 22.5, false)]
    public async Task PlacedLine_ReachesItsTarget_OrTheTouchFloor(PointerKind pointer, double off, bool hit)
    {
        var camera = Camera();
        var tester = new HitTester();
        tester.Begin(camera, new ScreenPoint(400, 500 + off), pointer);
        await Assert.That(tester.TestPlacedPolyline(Route, [W(camera, 100, 500), W(camera, 700, 500)], 0, 36, 2)).IsEqualTo(hit);
    }

    [Test]
    public async Task PlacedLines_WhoseTargetsOverlap_TheNearestDrawnOneWins()
    {
        var camera = Camera();
        var later = Route with { Key = 1 };
        var tester = Query(camera, 400, 508);
        tester.TestPlacedPolyline(Route, [W(camera, 100, 500), W(camera, 700, 500)], 0, 36, 2);
        tester.TestPlacedPolyline(later, [W(camera, 100, 520), W(camera, 700, 520)], 0, 36, 2);
        await Assert.That(tester.Result.Target).IsEqualTo(Route);
    }

    [Test]
    public async Task PlacedLine_ReportsTheFirstOfTwoSegmentsEquallyNear()
    {
        // The touch is beyond the turn, nearest the point both legs share.
        var camera = Camera();
        var tester = Query(camera, 410, 510);
        await Assert.That(tester.TestPlacedPolyline(Route, [W(camera, 100, 500), W(camera, 400, 500), W(camera, 400, 200)], 0, 36, 2)).IsTrue();
        await Assert.That(tester.Result.Segment).IsEqualTo(0);
    }

    [Test]
    public async Task Line_IsNotHitInTheGapABrokenPointLeaves()
    {
        var camera = Camera();
        var tester = Query(camera, 400, 300);
        WorldPoint[] broken = [W(camera, 100, 300), W(camera, 200, 300), new(double.NaN, 0.5), W(camera, 600, 300), W(camera, 700, 300)];
        await Assert.That(tester.TestPolyline(Route, broken, 2)).IsFalse();
    }

    [Test]
    public async Task PlacedLine_OnePointIsADot_NoneIsAMiss_AndABadWidthThrows()
    {
        var camera = Camera();
        var tester = Query(camera, 410, 300);
        await Assert.That(tester.TestPlacedPolyline(Route, [], 0, 36, 2)).IsFalse();
        await Assert.That(tester.TestPlacedPolyline(Route, [W(camera, 400, 300)], 0, 36, 4)).IsTrue();
        await Assert.That(tester.Result.DistancePx).IsEqualTo(8.0).Within(Eps);
        await Assert.That(tester.Result.Segment).IsEqualTo(-1);
        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, -1f })
        {
            await Assert.That(() => tester.TestPlacedPolyline(Route, [new WorldPoint(0.5, 0.5)], 0, bad, 2)).Throws<ArgumentOutOfRangeException>().WithParameterName("targetPx");
            await Assert.That(() => tester.TestPlacedPolyline(Route, [new WorldPoint(0.5, 0.5)], 0, 36, bad)).Throws<ArgumentOutOfRangeException>().WithParameterName("drawnPx");
        }
    }

    [Test]
    public async Task Line_GivenInMixedWorldCopies_ContinuesFromItsFirstPoint()
    {
        // The same passage with its points given in mixed world copies is
        // the same drawn line: each point continues from the one before.
        var camera = new MapCamera(ViewportWidth, ViewportHeight, 2);
        camera.JumpTo(new WorldPoint(0.2, 0.5), 2);
        WorldPoint[] mixed = [new(0.0, 0.5), new(1.3, 0.5), new(-0.4, 0.5), new(0.9, 0.5)];
        var tap = camera.WorldToScreen(new WorldPoint(0.85, 0.5 + 5 / camera.Scale));
        var tester = Query(camera, tap.X, tap.Y);
        await Assert.That(tester.TestPolyline(Route, mixed, 2)).IsTrue();
        await Assert.That(tester.Result.Segment).IsEqualTo(2);
    }

    [Test]
    public async Task Polygon_NaNAfterTheFirstVertex_IsAMiss()
    {
        // Without the check the NaN edges would just drop out and leave an
        // edge that makes the touch look inside.
        var camera = Camera();
        WorldPoint[] ring = [W(camera, 500, 200), W(camera, 500, 400), new WorldPoint(double.NaN, 0.3), W(camera, 200, 300)];
        var tester = Query(camera, 400, 300);
        await Assert.That(tester.TestPolygon(Region, ring, 0)).IsFalse();
    }

    [Test]
    public async Task RepeatedWorldCopy_HitsOnlyWhatIsDrawnThere()
    {
        // At zoom 0 a 1920 px viewport shows the world 7.5 times over, but
        // a scene batch is drawn once, in the copy next to the camera
        // centre. A tap on the same spot one world east is on chart tiles
        // only: a miss, so a long-press there opens the context menu.
        var camera = new MapCamera(1920, 1080, 1);
        camera.JumpTo(new WorldPoint(0.5, 0.5), 0);
        var vessel = new WorldPoint(0.5, 0.5);
        var drawn = camera.WorldToScreen(vessel);
        var tester = Query(camera, drawn.X, drawn.Y);
        await Assert.That(tester.TestIcon(Vessel, vessel, IconRect.Centered(10, 10))).IsTrue();
        var copy = camera.WorldToScreen(vessel with { X = 1.5 });
        tester.Begin(camera, copy, PointerKind.Touch);
        await Assert.That(tester.TestIcon(Vessel, vessel, IconRect.Centered(10, 10))).IsFalse();
        await Assert.That(tester.TestPolyline(Route, [new WorldPoint(0.4, 0.5), new WorldPoint(0.6, 0.5)], 2)).IsFalse();
        await Assert.That(tester.TestPolygon(Region, [new WorldPoint(0.4, 0.4), new WorldPoint(0.6, 0.4), new WorldPoint(0.6, 0.6)], 0)).IsFalse();
    }

    [Test]
    public async Task NaNPositions_NeverHit()
    {
        // A broken record must not answer every tap (and so block the
        // context menu), nor make the winner depend on the test order.
        var camera = Camera();
        var nan = new WorldPoint(double.NaN, 0.3);
        var tester = Query(camera, 400, 300);
        await Assert.That(tester.TestIcon(Vessel, nan, IconRect.Centered(10, 10))).IsFalse();
        await Assert.That(tester.TestIcon(Vessel, new WorldPoint(0.5, double.PositiveInfinity), IconRect.Centered(10, 10))).IsFalse();
        await Assert.That(tester.TestPolyline(Route, [nan], 4)).IsFalse();
        await Assert.That(tester.TestPolyline(Route, [nan, W(camera, 500, 300)], 4)).IsFalse();
        await Assert.That(tester.TestPolygon(Region, [nan, W(camera, 300, 200), W(camera, 500, 400)], 0)).IsFalse();
        await Assert.That(tester.TestPolygon(Region, [W(camera, 300, 200), nan, W(camera, 500, 400)], 0)).IsFalse();
        await Assert.That(tester.Result.IsHit).IsFalse();
        // A good segment of a line with one broken vertex still hits.
        await Assert.That(tester.TestPolyline(Route, [W(camera, 300, 300), W(camera, 500, 300), nan], 2)).IsTrue();
        await Assert.That(tester.Result.Segment).IsEqualTo(0);
    }

    [Test]
    [Arguments(float.NaN)]
    [Arguments(float.PositiveInfinity)]
    [Arguments(-1f)]
    public async Task Line_InvalidWidth_Throws(float width)
    {
        var camera = Camera();
        var tester = Query(camera, 400, 300);
        await Assert.That(() => tester.TestPolyline(Route, [W(camera, 0, 0), W(camera, 10, 0)], width)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Line_RandomCamerasAndLines_MatchThePixelOracle()
    {
        // The tester measures in world units and scales; the oracle
        // projects every vertex and measures in screen pixels (the same
        // segment rule, applied to the projected points). They agree
        // at any bearing and zoom, and on which segment is nearest.
        var rng = new Random(0x11E);
        for (int i = 0; i < 500; i++)
        {
            var camera = new MapCamera(400 + rng.NextDouble() * 2000, 400 + rng.NextDouble() * 1500, 1 + rng.Next(3));
            // From zoom 4 the world is wider than twice the viewport, so
            // every vertex is in the camera's own world copy.
            camera.JumpTo(new WorldPoint(rng.NextDouble(), 0.1 + rng.NextDouble() * 0.8), 4 + rng.NextDouble() * 16, rng.NextDouble() * 360);
            var line = Enumerable.Range(0, 2 + rng.Next(6))
                .Select(_ => W(camera, rng.NextDouble() * camera.ViewportWidth, rng.NextDouble() * camera.ViewportHeight)).ToArray();
            var near = camera.WorldToScreen(line[rng.Next(line.Length)]);
            var tap = new ScreenPoint(near.X + rng.NextDouble() * 60 - 30, near.Y + rng.NextDouble() * 60 - 30);
            var perSegment = Enumerable.Range(0, line.Length - 1)
                .Select(s => PixelDistance(tap, camera.WorldToScreen(line[s]), camera.WorldToScreen(line[s + 1])))
                .ToArray();
            double expected = perSegment.Min();
            var tester = new HitTester();
            tester.Begin(camera, tap, PointerKind.Touch);
            bool hit = tester.TestPolyline(Route, line, 0);
            if (Math.Abs(expected - HitTester.MinTargetPx / 2) < 1e-6) continue;
            await Assert.That(hit).IsEqualTo(expected <= HitTester.MinTargetPx / 2).Because($"case {i}");
            if (!hit) continue;
            await Assert.That(tester.Result.DistancePx).IsEqualTo(expected).Within(1e-6).Because($"case {i}");
            // Taps near a vertex tie its two segments to rounding: either
            // is right, as long as it is a nearest one.
            await Assert.That(perSegment[tester.Result.Segment]).IsEqualTo(expected).Within(1e-6).Because($"case {i}");
        }
    }

    [Test]
    public async Task Line_InAnotherWorldCopy_IsFoundNextToTheCamera()
    {
        // A route across the antimeridian given in the eastern world copy.
        var camera = new MapCamera(ViewportWidth, ViewportHeight, 2);
        camera.JumpTo(Projection.ToWorld(-17, 179.995), 14);
        WorldPoint[] line = [W(camera, 100, 500), W(camera, 1200, 500)];
        WorldPoint[] shifted = [line[0] with { X = line[0].X + 1 }, line[1] with { X = line[1].X + 1 }];
        var tester = Query(camera, 600, 505);
        await Assert.That(tester.TestPolyline(Route, shifted, 2)).IsTrue();
        await Assert.That(tester.Result.DistancePx).IsEqualTo(4.0).Within(Eps);
    }

    // ---- Fills ----

    [Test]
    [Arguments(300.0, 300.0, true)]    // in the left arm of the U
    [Arguments(500.0, 300.0, false)]   // in the notch
    [Arguments(500.0, 550.0, true)]    // in the base
    [Arguments(100.0, 300.0, false)]   // left of it
    [Arguments(800.0, 300.0, false)]   // right of it
    [Arguments(500.0, 700.0, false)]   // below it
    public async Task Polygon_EvenOdd_ConcaveRing(double x, double y, bool inside)
    {
        // A U: 200..700 wide, 200..600 tall, notch 400..600 wide down to 500.
        var camera = Camera();
        WorldPoint[] u = [W(camera, 200, 200), W(camera, 400, 200), W(camera, 400, 500), W(camera, 600, 500),
            W(camera, 600, 200), W(camera, 700, 200), W(camera, 700, 600), W(camera, 200, 600)];
        var tester = Query(camera, x, y);
        await Assert.That(tester.TestPolygon(Region, u, 0)).IsEqualTo(inside);
        if (!inside) return;
        await Assert.That(tester.Result).IsEqualTo(new HitResult(HitKind.Fill, Region, 0, -1));
    }

    [Test]
    public async Task Polygon_FewerThanThreePoints_IsAMiss()
    {
        var camera = Camera();
        var tester = Query(camera, 400, 300);
        await Assert.That(tester.TestPolygon(Region, [], 0)).IsFalse();
        await Assert.That(tester.TestPolygon(Region, [W(camera, 300, 200), W(camera, 500, 400)], 0)).IsFalse();
    }

    [Test]
    public async Task Polygon_RotatedMap_AndAnotherWorldCopy()
    {
        // A thin east-west strip; with east up it stands upright on
        // screen, so a tap above the centre is inside and one beside it is not.
        var camera = Camera();
        WorldPoint[] strip = [W(camera, 583, 507), W(camera, 783, 507), W(camera, 783, 517), W(camera, 583, 517)];
        WorldPoint[] copy = strip.Select(p => p with { X = p.X - 1 }).ToArray();
        camera.SetBearing(90);
        var tester = Query(camera, 683 + 0, 512 - 80);
        await Assert.That(tester.TestPolygon(Region, copy, 1)).IsTrue();
        tester.Begin(camera, new ScreenPoint(683 + 80, 512), PointerKind.Touch);
        await Assert.That(tester.TestPolygon(Region, copy, 1)).IsFalse();
    }

    [Test]
    public async Task AFeature_WhoseLayerChoseTheWorldCopy_IsHitThereOnly()
    {
        // Three quarters of the world wide: with the camera over its far end
        // the copy nearest the first point is not the one the layer drew.
        var camera = Camera();
        camera.JumpTo(new WorldPoint(0.85, 0.5), 3);
        WorldPoint[] wide = [new(0.1, 0.45), new(0.4, 0.45), new(0.7, 0.45), new(0.87, 0.45), new(0.87, 0.55), new(0.4, 0.55), new(0.1, 0.55)];
        var tester = new HitTester();
        tester.Begin(camera, camera.WorldToScreen(new WorldPoint(0.8, 0.5)), PointerKind.Mouse);
        await Assert.That(tester.TestPolygon(Region, wide, 0)).IsTrue();
        await Assert.That(tester.TestPolygon(Region, wide, 1)).IsFalse();

        tester.Begin(camera, camera.WorldToScreen(new WorldPoint(0.8, 0.45)), PointerKind.Mouse);
        await Assert.That(tester.TestPolyline(Route, wide, 2)).IsFalse();
        await Assert.That(tester.TestPlacedPolyline(Route, wide, 0, 2, 2)).IsTrue();
        await Assert.That(tester.TestPlacedPolyline(Route, wide.AsSpan(0, 1), 0.7, 2, 2)).IsTrue();
    }

    [Test]
    [Arguments(0.5)]
    [Arguments(1.0)]
    public async Task AFeature_WhoseLayerChoseTheWorldCopy_HasItsEdgesAsGiven(double width)
    {
        // Edges of half the world and all of it: the copy nearest the point
        // before is another one, or a toss-up.
        var camera = Camera();
        camera.JumpTo(new WorldPoint(0.25, 0.5), 3);
        WorldPoint[] box = [new(0, 0.45), new(width, 0.45), new(width, 0.55), new(0, 0.55)];
        WorldPoint[] back = [.. box.AsEnumerable().Reverse()];
        var tester = new HitTester();
        foreach (double x in new[] { 0.1, 0.4 })
        {
            tester.Begin(camera, camera.WorldToScreen(new WorldPoint(x, 0.5)), PointerKind.Mouse);
            await Assert.That(tester.TestPolygon(Region, box, 0)).IsTrue();
            await Assert.That(tester.TestPolygon(Region, back, 0)).IsTrue();
            tester.Begin(camera, camera.WorldToScreen(new WorldPoint(x, 0.45)), PointerKind.Mouse);
            await Assert.That(tester.TestPlacedPolyline(Route, box.AsSpan(0, 2), 0, 2, 2)).IsTrue();
        }
        tester.Begin(camera, camera.WorldToScreen(new WorldPoint(-0.05, 0.5)), PointerKind.Mouse);
        await Assert.That(tester.TestPolygon(Region, box, 0)).IsFalse();
        await Assert.That(tester.TestPolygon(Region, box, -width)).IsTrue();
    }

    // ---- Which hit wins ----

    [Test]
    public async Task TopSlotWins_OverANearerHitBelow()
    {
        // The tap is on the route line and 15 px from a vessel's centre
        // (in its pad): the vessel, in the higher Icons slot, wins; the
        // region under both loses to either.
        var camera = Camera();
        var tester = Query(camera, 415, 300);
        tester.TestPolygon(Region, [W(camera, 300, 200), W(camera, 600, 200), W(camera, 600, 400), W(camera, 300, 400)], 0);
        await Assert.That(tester.Result.Kind).IsEqualTo(HitKind.Fill);
        tester.TestPolyline(Route, [W(camera, 100, 300), W(camera, 700, 300)], 2);
        await Assert.That(tester.Result.Kind).IsEqualTo(HitKind.Line);
        tester.TestIcon(Vessel, W(camera, 400, 300), IconRect.Centered(10, 10));
        await Assert.That(tester.Result.Target).IsEqualTo(Vessel);
        await Assert.That(tester.Result.DistancePx).IsEqualTo(10.0).Within(Eps);
    }

    [Test]
    public async Task SameSlot_ASquareTouchBeatsANeighboursPad_EvenDrawnOnTop()
    {
        // Two vessels 20 px apart; B is drawn over A. A tap squarely on A
        // is also inside B's padded target: A wins.
        var camera = Camera();
        var a = Vessel with { Key = 1 };
        var b = Vessel with { Key = 2, Order = 5 };
        var tester = Query(camera, 400, 300);
        tester.TestIcon(b, W(camera, 420, 300), IconRect.Centered(12, 12));
        tester.TestIcon(a, W(camera, 400, 300), IconRect.Centered(12, 12));
        await Assert.That(tester.Result.Target).IsEqualTo(a);
    }

    [Test]
    public async Task SameSlot_OverlappingSprites_TheOneDrawnOnTopWins()
    {
        // Both sprites cover the tap (distance 0): the draw order decides,
        // batch order, then batch handle, then key.
        var camera = Camera();
        var anchor = W(camera, 400, 300);
        (HitTarget Top, HitTarget Under)[] cases =
        [
            (Vessel with { Order = 2 }, Vessel with { Order = 1, Batch = new BatchHandle(99) }),
            (Vessel with { Batch = new BatchHandle(9) }, Vessel with { Batch = new BatchHandle(3), Key = 100 }),
            (Vessel with { Key = 8 }, Vessel with { Key = 7 }),
        ];
        foreach (var (top, under) in cases)
        {
            foreach (bool topFirst in new[] { true, false })
            {
                var tester = Query(camera, 401, 301);
                tester.TestIcon(topFirst ? top : under, anchor, IconRect.Centered(20, 20));
                tester.TestIcon(topFirst ? under : top, anchor, IconRect.Centered(20, 20));
                await Assert.That(tester.Result.Target).IsEqualTo(top);
            }
        }
    }

    [Test]
    public async Task TheMouse_TakesWhatIsDrawn_PlusItsEdge_NotTheTouchFloor()
    {
        // A 3.5 px line through the centre: the mouse hits within 1.75 + 1
        // px of its centreline, a finger or a pen within 22 px (the 44 px
        // floor). A 20 px sprite: the mouse within its rect plus 1 px.
        var camera = Camera();
        var a = W(camera, 300, 300);
        var b = W(camera, 500, 300);
        var tester = new HitTester();
        foreach (var (y, pointer, hit) in new (double, PointerKind, bool)[]
                 {
                     (302.75, PointerKind.Mouse, true), (302.76, PointerKind.Mouse, false),
                     (322, PointerKind.Touch, true), (322.01, PointerKind.Touch, false),
                     (322, PointerKind.Pen, true),
                 })
        {
            tester.Begin(camera, new ScreenPoint(400, y), pointer);
            await Assert.That(tester.TestPolyline(Route, [a, b], 3.5f)).IsEqualTo(hit).Because($"{pointer} at {y}");
        }
        var icon = W(camera, 600, 300);
        tester.Begin(camera, new ScreenPoint(611, 300), PointerKind.Mouse);
        await Assert.That(tester.TestIcon(Vessel, icon, IconRect.Centered(20, 20))).IsTrue();
        tester.Begin(camera, new ScreenPoint(611.01, 300), PointerKind.Mouse);
        await Assert.That(tester.TestIcon(Vessel, icon, IconRect.Centered(20, 20))).IsFalse();
        tester.Begin(camera, new ScreenPoint(622, 300), PointerKind.Touch);
        await Assert.That(tester.TestIcon(Vessel, icon, IconRect.Centered(20, 20))).IsTrue();
    }

    [Test]
    public async Task ADot_IsHitByItsDistance_NotItsBox()
    {
        // An 11 px round marker under the mouse: on the diagonal at 7 px
        // (inside the box's corner, outside the circle plus 1 px) it misses.
        var camera = Camera();
        var dot = W(camera, 400, 300);
        var tester = new HitTester();
        tester.Begin(camera, new ScreenPoint(400 + 5, 300 + 5), PointerKind.Mouse);
        await Assert.That(tester.TestPolyline(Vessel, [dot], 11)).IsFalse();
        tester.Begin(camera, new ScreenPoint(400 + 4.5, 300 + 4.5), PointerKind.Mouse);
        await Assert.That(tester.TestPolyline(Vessel, [dot], 11)).IsTrue();
        await Assert.That(tester.Result.Segment).IsEqualTo(-1);
    }

    [Test]
    public async Task World_AndReach_AreTheQuerys()
    {
        // A source rejects by the reach the tester applies, in world units
        // around the query's world point.
        var camera = Camera();
        var tester = new HitTester();
        tester.Begin(camera, new ScreenPoint(400, 300), PointerKind.Mouse);
        await Assert.That(tester.World).IsEqualTo(camera.ScreenToWorld(new ScreenPoint(400, 300)));
        await Assert.That(tester.ReachPx(1.75)).IsEqualTo(2.75);
        tester.Begin(camera, new ScreenPoint(400, 300), PointerKind.Touch);
        await Assert.That(tester.ReachPx(1.75)).IsEqualTo(HitTester.MinTargetPx / 2);
        await Assert.That(tester.ReachPx(30)).IsEqualTo(30.0);
    }

    [Test]
    public async Task Camera_BeforeBegin_Throws()
    {
        await Assert.That(() => new HitTester().Camera).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Winner_DoesNotDependOnTheTestOrder()
    {
        // A crowd of icons, lines and fills around one tap, offered in 50
        // shuffled orders: always the same winner.
        var camera = Camera();
        var rng = new Random(0xD0);
        var offers = new List<Action<HitTester>>();
        for (int i = 0; i < 40; i++)
        {
            var target = new HitTarget((SceneSlot)rng.Next(4, 9), rng.Next(3), new BatchHandle(rng.Next(1, 3)), i);
            var p = W(camera, 400 + rng.Next(-30, 31), 300 + rng.Next(-30, 31));
            var q = W(camera, 400 + rng.Next(-200, 201), 300 + rng.Next(-200, 201));
            int size = rng.Next(4, 30);
            switch (rng.Next(3))
            {
                case 0: offers.Add(t => t.TestIcon(target, p, IconRect.Centered(size, 12))); break;
                case 1: offers.Add(t => t.TestPolyline(target, [p, q], 3)); break;
                default: offers.Add(t => t.TestPolygon(target, [p, q, W(camera, 400, 300 + 200)], 0)); break;
            }
        }
        HitResult? winner = null;
        for (int run = 0; run < 50; run++)
        {
            var order = offers.OrderBy(_ => rng.Next()).ToArray();
            var tester = Query(camera, 400, 300);
            foreach (var offer in order) offer(tester);
            winner ??= tester.Result;
            await Assert.That(tester.Result).IsEqualTo(winner.Value).Because($"run {run}");
        }
        await Assert.That(winner!.Value.IsHit).IsTrue();
    }
}
