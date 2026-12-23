using OnaPlotter.Engine;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="MapCamera"/>: orientation conventions, seeded round-trip
/// and matrix/inverse consistency under rotation and fractional zoom,
/// pivots, follow mode, bounds and settle semantics.
/// </summary>
public class MapCameraTests
{
    private const int Iterations = 2000;
    private const int Seed = 0x0CA_3E7A;

    // Helm iPad in landscape (CSS px).
    private const double IpadW = 1366, IpadH = 1024;

    private static MapCamera RandomCamera(Random rng)
    {
        var cam = new MapCamera(200 + rng.NextDouble() * 2600, 200 + rng.NextDouble() * 1900, 1 + rng.Next(3));
        cam.JumpTo(new WorldPoint(rng.NextDouble() * 3 - 1, 0.02 + rng.NextDouble() * 0.96), rng.NextDouble() * 24, rng.NextDouble() * 360);
        return cam;
    }

    private static ScreenPoint RandomScreenPoint(Random rng, MapCamera cam) =>
        new((rng.NextDouble() * 1.4 - 0.2) * cam.ViewportWidth, (rng.NextDouble() * 1.4 - 0.2) * cam.ViewportHeight);

    [Test]
    [Arguments(17.0, 17.0)]
    [Arguments(17.24, 17.0)]
    [Arguments(17.25, 17.5)]
    [Arguments(17.5, 17.5)]
    [Arguments(17.74, 17.5)]
    [Arguments(17.75, 18.0)]
    [Arguments(0.0, 0.0)]
    [Arguments(-0.25, 0.0)]
    public async Task SnapZoom_RoundsToHalfSteps_HalvesUp(double zoom, double expected)
    {
        await Assert.That(MapCamera.SnapZoom(zoom)).IsEqualTo(expected);
    }

    [Test]
    public async Task Constructor_RejectsNonFiniteViewportAndBadZoomRange()
    {
        await Assert.That(() => new MapCamera(double.NaN, 100)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new MapCamera(100, double.PositiveInfinity)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new MapCamera(100, 100, double.NaN)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new MapCamera(100, 100, 1, minZoom: 5, maxZoom: 4)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new MapCamera(100, 100, 1, minZoom: double.NaN)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(0.0, 100.0)]
    [Arguments(100.0, -1.0)]
    [Arguments(0.0, 0.0)]
    public async Task Constructor_NonPositiveViewport_IsHiddenNotAnError(double w, double h)
    {
        var cam = new MapCamera(w, h, devicePixelRatio: 0);
        await Assert.That(cam.IsVisible).IsFalse();
        await Assert.That(cam.ViewportWidth).IsGreaterThan(0.0);
        await Assert.That(cam.ViewportHeight).IsGreaterThan(0.0);
        await Assert.That(cam.DevicePixelRatio).IsEqualTo(1.0);
        cam.SetViewport(800, 600, 2);
        await Assert.That(cam.IsVisible).IsTrue();
    }

    [Test]
    public async Task SetViewport_ZeroSize_KeepsTheLastValidSizeAndHides()
    {
        // A collapsed panel or a hidden tab reports 0 x 0; the camera must
        // keep working, not throw into Blazor's error UI.
        var cam = new MapCamera(800, 600);
        cam.JumpTo(new WorldPoint(0.4, 0.4), 12, 30);
        var w = cam.ScreenToWorld(new ScreenPoint(100, 100));
        cam.SetViewport(0, 0, 0);
        await Assert.That(cam.IsVisible).IsFalse();
        await Assert.That(cam.ViewportWidth).IsEqualTo(800.0);
        await Assert.That(cam.ViewportHeight).IsEqualTo(600.0);
        await Assert.That(cam.DevicePixelRatio).IsEqualTo(1.0);
        await Assert.That((cam.WorldToScreen(w) - new ScreenPoint(100, 100)).Length).IsLessThan(1e-6);
        await Assert.That(() => cam.SetViewport(double.NaN, 10, 1)).Throws<ArgumentOutOfRangeException>();
        cam.SetViewport(1024, 768, 2);
        await Assert.That(cam.IsVisible).IsTrue();
        await Assert.That(cam.ViewportWidth).IsEqualTo(1024.0);
    }

    [Test]
    public async Task Scale_IntegerZoomShowsTilesOneToOne()
    {
        var cam = new MapCamera(IpadW, IpadH);
        cam.JumpTo(zoom: 3);
        await Assert.That(cam.Scale).IsEqualTo(256.0 * 8);
    }

    [Test]
    public async Task NorthUp_EastIsRight_SouthIsDown()
    {
        var cam = new MapCamera(IpadW, IpadH);
        cam.JumpTo(new WorldPoint(0.5, 0.5), 10, 0);
        double px = 1 / cam.Scale;
        var east = cam.WorldToScreen(new WorldPoint(0.5 + 10 * px, 0.5));
        var south = cam.WorldToScreen(new WorldPoint(0.5, 0.5 + 10 * px));
        await Assert.That(east.X).IsEqualTo(IpadW / 2 + 10).Within(1e-9);
        await Assert.That(east.Y).IsEqualTo(IpadH / 2).Within(1e-9);
        await Assert.That(south.X).IsEqualTo(IpadW / 2).Within(1e-9);
        await Assert.That(south.Y).IsEqualTo(IpadH / 2 + 10).Within(1e-9);
    }

    [Test]
    public async Task Bearing90_EastIsUp_NorthIsLeft()
    {
        // Course-up while heading east: the bow points up the screen.
        var cam = new MapCamera(IpadW, IpadH);
        cam.JumpTo(new WorldPoint(0.5, 0.5), 10, 90);
        double px = 1 / cam.Scale;
        var east = cam.WorldToScreen(new WorldPoint(0.5 + 10 * px, 0.5));
        var north = cam.WorldToScreen(new WorldPoint(0.5, 0.5 - 10 * px));
        await Assert.That(east.X).IsEqualTo(IpadW / 2).Within(1e-9);
        await Assert.That(east.Y).IsEqualTo(IpadH / 2 - 10).Within(1e-9);
        await Assert.That(north.X).IsEqualTo(IpadW / 2 - 10).Within(1e-9);
        await Assert.That(north.Y).IsEqualTo(IpadH / 2).Within(1e-9);
    }

    [Test]
    [Arguments(-90.0, 270.0)]
    [Arguments(720.0, 0.0)]
    [Arguments(360.0, 0.0)]
    [Arguments(-1e-15, 0.0)]
    [Arguments(359.5, 359.5)]
    public async Task SetBearing_NormalisesIntoHalfOpenTurn(double input, double expected)
    {
        var cam = new MapCamera(IpadW, IpadH);
        cam.SetBearing(input);
        await Assert.That(cam.BearingDeg).IsEqualTo(expected).Within(1e-9);
    }

    [Test]
    public async Task SetBearing_NonFinite_Throws()
    {
        var cam = new MapCamera(IpadW, IpadH);
        await Assert.That(() => cam.SetBearing(double.NaN)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ScreenWorldRoundTrip_RandomRotatedCameras_IsExact()
    {
        var rng = new Random(Seed);
        double worstPx = 0, worstWorldPx = 0;
        for (int i = 0; i < Iterations; i++)
        {
            var cam = RandomCamera(rng);
            var s = RandomScreenPoint(rng, cam);
            var back = cam.WorldToScreen(cam.ScreenToWorld(s));
            worstPx = Math.Max(worstPx, (back - s).Length);

            var w = cam.ScreenToWorld(RandomScreenPoint(rng, cam));
            var w2 = cam.ScreenToWorld(cam.WorldToScreen(w));
            // Measure the world error in screen pixels at this zoom.
            worstWorldPx = Math.Max(worstWorldPx, Math.Max(Math.Abs(w2.X - w.X), Math.Abs(w2.Y - w.Y)) * cam.Scale);
        }
        await Assert.That(worstPx).IsLessThan(1e-6);
        await Assert.That(worstWorldPx).IsLessThan(1e-6);
    }

    [Test]
    public async Task WorldToScreen_RotationPreservesDistances()
    {
        var rng = new Random(Seed + 1);
        double worst = 0;
        for (int i = 0; i < Iterations; i++)
        {
            var cam = RandomCamera(rng);
            var a = cam.ScreenToWorld(RandomScreenPoint(rng, cam));
            var b = cam.ScreenToWorld(RandomScreenPoint(rng, cam));
            double world = Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y)) * cam.Scale;
            double screen = (cam.WorldToScreen(a) - cam.WorldToScreen(b)).Length;
            worst = Math.Max(worst, Math.Abs(world - screen));
        }
        await Assert.That(worst).IsLessThan(1e-6);
    }

    [Test]
    public async Task WorldToClip_RandomCameras_MatchesScreenTransform()
    {
        var rng = new Random(Seed + 2);
        double worst = 0;
        for (int i = 0; i < Iterations; i++)
        {
            var cam = RandomCamera(rng);
            var origin = cam.ScreenToWorld(RandomScreenPoint(rng, cam));
            var target = cam.ScreenToWorld(RandomScreenPoint(rng, cam));
            var m = Clip(cam, origin);
            double vx = target.X - origin.X, vy = target.Y - origin.Y;
            double cx = m[0] * vx + m[4] * vy + m[12];
            double cy = m[1] * vx + m[5] * vy + m[13];
            var s = cam.WorldToScreen(target);
            double ex = 2 * s.X / cam.ViewportWidth - 1;
            double ey = 1 - 2 * s.Y / cam.ViewportHeight;
            worst = Math.Max(worst, Math.Max(Math.Abs(cx - ex), Math.Abs(cy - ey)));
        }
        await Assert.That(worst).IsLessThan(1e-9);
    }

    [Test]
    public async Task WorldToClip_InverseOfMatrix_AgreesWithScreenToWorld()
    {
        // Inverting the 2D part of the matrix must give the same world
        // point as ScreenToWorld for a clip point: the hit tester (screen
        // to world) and the renderer (world to clip) agree under rotation.
        var rng = new Random(Seed + 3);
        double worstPx = 0;
        for (int i = 0; i < Iterations; i++)
        {
            var cam = RandomCamera(rng);
            var origin = cam.ScreenToWorld(RandomScreenPoint(rng, cam));
            var m = Clip(cam, origin);
            double det = m[0] * m[5] - m[4] * m[1];
            var s = RandomScreenPoint(rng, cam);
            double cx = 2 * s.X / cam.ViewportWidth - 1 - m[12];
            double cy = 1 - 2 * s.Y / cam.ViewportHeight - m[13];
            double vx = (m[5] * cx - m[4] * cy) / det;
            double vy = (-m[1] * cx + m[0] * cy) / det;
            var expected = cam.ScreenToWorld(s);
            double errPx = Math.Max(Math.Abs(origin.X + vx - expected.X), Math.Abs(origin.Y + vy - expected.Y)) * cam.Scale;
            worstPx = Math.Max(worstPx, errPx);
        }
        await Assert.That(worstPx).IsLessThan(1e-6);
    }

    [Test]
    public async Task WorldToClip_MatrixLayoutIsColumnMajorAffine()
    {
        var cam = new MapCamera(800, 600);
        cam.JumpTo(new WorldPoint(0.5, 0.5), 4, 30);
        var m = Clip(cam, new WorldPoint(0.5, 0.5));
        await Assert.That(m.Length).IsEqualTo(16);
        await Assert.That(m[2]).IsEqualTo(0.0);
        await Assert.That(m[3]).IsEqualTo(0.0);
        await Assert.That(m[10]).IsEqualTo(1.0);
        await Assert.That(m[15]).IsEqualTo(1.0);
        // Origin at the centre: no translation.
        await Assert.That(m[12]).IsEqualTo(0.0);
        await Assert.That(m[13]).IsEqualTo(0.0);
    }

    [Test]
    public async Task WriteWorldToClip_RelativeOrigin_KeepsSubPixelPrecisionAtZoom20()
    {
        // A tile corner 3 tiles from the centre at zoom 20 rendered with
        // float vertices: relative to the tile origin the error stays far
        // below a pixel; with absolute world coordinates in floats it is
        // several pixels, which is why batches carry an origin.
        var cam = new MapCamera(IpadW, IpadH);
        var center = Projection.ToWorld(54.3233, 10.1394); // Kiel harbour
        cam.JumpTo(center, 20, 37);
        double tile = 1.0 / (1 << 20);
        var origin = new WorldPoint(Math.Floor(center.X / tile) * tile + 3 * tile, Math.Floor(center.Y / tile) * tile);
        var target = new WorldPoint(origin.X + 0.37 * tile, origin.Y + 0.61 * tile);
        var expected = cam.WorldToScreen(target);

        var m = ClipAsGpu(cam, origin);
        float vx = (float)(target.X - origin.X), vy = (float)(target.Y - origin.Y);
        var rel = ClipToScreen(cam, m[0] * vx + m[4] * vy + m[12], m[1] * vx + m[5] * vy + m[13]);
        await Assert.That((rel - expected).Length).IsLessThan(0.01);

        m = ClipAsGpu(cam, new WorldPoint(0, 0));
        float ax = (float)target.X, ay = (float)target.Y;
        var abs = ClipToScreen(cam, m[0] * ax + m[4] * ay + m[12], m[1] * ax + m[5] * ay + m[13]);
        await Assert.That((abs - expected).Length).IsGreaterThan(1.0);
    }

    [Test]
    public async Task WriteWorldToClip_ShortDestination_Throws()
    {
        var cam = new MapCamera(100, 100);
        await Assert.That(() => cam.WriteWorldToClip(new double[15], default)).Throws<ArgumentException>();
    }

    [Test]
    public async Task PanByScreen_RandomRotatedCameras_MovesPointUnderFinger()
    {
        var rng = new Random(Seed + 4);
        double worst = 0;
        for (int i = 0; i < Iterations; i++)
        {
            var cam = RandomCamera(rng);
            if (cam.Center.Y < 0.1 || cam.Center.Y > 0.9) continue; // stay clear of the pole clamp
            // From zoom 4 a 200 px pan moves the centre at most 0.05 world.
            cam.JumpTo(zoom: Math.Max(cam.Zoom, 4));
            var p = RandomScreenPoint(rng, cam);
            var w = cam.ScreenToWorld(p);
            double dx = rng.NextDouble() * 400 - 200, dy = rng.NextDouble() * 400 - 200;
            cam.PanByScreen(dx, dy);
            var after = cam.WorldToScreen(w);
            worst = Math.Max(worst, (after - new ScreenPoint(p.X + dx, p.Y + dy)).Length);
        }
        await Assert.That(worst).IsLessThan(1e-6);
    }

    [Test]
    public async Task PanByScreen_PastThePole_ClampsCentre()
    {
        var cam = new MapCamera(800, 600);
        cam.JumpTo(new WorldPoint(0.5, 0.001), 2);
        cam.PanByScreen(0, 10_000);
        await Assert.That(cam.Center.Y).IsEqualTo(0.0);
    }

    [Test]
    public async Task PanByScreen_EastAcrossAntimeridian_KeepsCentreContinuous()
    {
        var cam = new MapCamera(800, 600);
        cam.JumpTo(Projection.ToWorld(-17, 179.9), 10);
        double before = cam.Center.X;
        cam.PanByScreen(-1000, 0); // drag left = look east
        await Assert.That(cam.Center.X).IsGreaterThan(1.0);
        await Assert.That((cam.Center.X - before) * cam.Scale).IsEqualTo(1000.0).Within(1e-6);
    }

    [Test]
    public async Task ZoomAround_RandomRotatedCameras_KeepsPivotFixed()
    {
        var rng = new Random(Seed + 5);
        double worst = 0;
        for (int i = 0; i < Iterations; i++)
        {
            var cam = RandomCamera(rng);
            if (cam.Center.Y < 0.1 || cam.Center.Y > 0.9) continue;
            // From zoom 7 a pivot zoom moves the centre less than 0.1 world,
            // so the pole clamp never interferes.
            cam.JumpTo(zoom: Math.Max(cam.Zoom, 7));
            var pivot = new ScreenPoint(rng.NextDouble() * cam.ViewportWidth, rng.NextDouble() * cam.ViewportHeight);
            var w = cam.ScreenToWorld(pivot);
            double z = cam.Zoom + rng.NextDouble() * 2 - 1;
            cam.ZoomAround(pivot, z);
            worst = Math.Max(worst, (cam.WorldToScreen(w) - pivot).Length);
        }
        await Assert.That(worst).IsLessThan(1e-6);
    }

    [Test]
    public async Task ZoomAround_ClampsToRange()
    {
        var cam = new MapCamera(800, 600, 1, minZoom: 2, maxZoom: 24);
        cam.ZoomAround(new ScreenPoint(10, 10), 99);
        await Assert.That(cam.Zoom).IsEqualTo(24.0);
        cam.ZoomAround(new ScreenPoint(10, 10), -5);
        await Assert.That(cam.Zoom).IsEqualTo(2.0);
        await Assert.That(() => cam.ZoomAround(default, double.NaN)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Follow_TargetSitsOnAnchor_ThroughZoomBearingAndResize()
    {
        // Own boat 10 % of the height above centre, as followPan places it.
        var cam = new MapCamera(IpadW, IpadH);
        var boat = Projection.ToWorld(54.3233, 10.1394);
        cam.Follow(boat, MapCamera.DefaultFollowOffsetFraction);
        await Assert.That(cam.FollowAnchor.X).IsEqualTo(IpadW / 2);
        await Assert.That(cam.FollowAnchor.Y).IsEqualTo(IpadH / 2 - 0.1 * IpadH).Within(1e-9);
        await AssertOnAnchor(cam, boat);

        cam.ZoomAround(new ScreenPoint(50, 900), 15.3); // off-centre pinch
        await Assert.That(cam.Zoom).IsEqualTo(15.3).Within(1e-12);
        await AssertOnAnchor(cam, boat);

        cam.SetBearing(123); // course-up turn
        await AssertOnAnchor(cam, boat);

        cam.SetViewport(1024, 1366, 2); // rotated to portrait
        // The anchor stays 10 % of the new height above centre.
        await Assert.That(cam.FollowAnchor.X).IsEqualTo(512.0);
        await Assert.That(cam.FollowAnchor.Y).IsEqualTo(683 - 136.6).Within(1e-9);
        await AssertOnAnchor(cam, boat);

        var moved = Projection.ToWorld(54.33, 10.15);
        cam.Follow(moved, MapCamera.DefaultFollowOffsetFraction);
        await AssertOnAnchor(cam, moved);
        await Assert.That(cam.IsFollowing).IsTrue();
    }

    [Test]
    public async Task Follow_JumpToIgnoresCentreWhileFollowing()
    {
        var cam = new MapCamera(800, 600);
        var boat = new WorldPoint(0.3, 0.4);
        cam.Follow(boat);
        cam.JumpTo(new WorldPoint(0.9, 0.9), 12);
        await AssertOnAnchor(cam, boat);
    }

    [Test]
    public async Task Follow_PanBreaksFollowAndRaisesOnce()
    {
        var cam = new MapCamera(800, 600);
        int disengaged = 0;
        cam.FollowDisengaged += () => disengaged++;
        cam.Follow(new WorldPoint(0.5, 0.5));
        cam.PanByScreen(10, 0);
        cam.PanByScreen(10, 0);
        await Assert.That(cam.IsFollowing).IsFalse();
        await Assert.That(disengaged).IsEqualTo(1);
    }

    [Test]
    public async Task StopFollowing_DoesNotRaiseDisengagedOrMove()
    {
        var cam = new MapCamera(800, 600);
        int disengaged = 0;
        cam.FollowDisengaged += () => disengaged++;
        cam.Follow(new WorldPoint(0.5, 0.5));
        var center = cam.Center;
        cam.StopFollowing();
        await Assert.That(cam.IsFollowing).IsFalse();
        await Assert.That(cam.Center).IsEqualTo(center);
        await Assert.That(disengaged).IsEqualTo(0);
    }

    [Test]
    public async Task Follow_AcrossAntimeridian_UnwrapsTargetNextToCamera()
    {
        var cam = new MapCamera(800, 600);
        cam.JumpTo(Projection.ToWorld(-17, 179.99), 12);
        var target = Projection.ToWorld(-17, -179.99); // X near 0
        cam.Follow(target);
        await Assert.That(cam.FollowTarget!.Value.X).IsGreaterThan(1.0);
        await Assert.That((cam.Center.X - Projection.ToWorld(-17, 179.99).X) * 360).IsEqualTo(0.02).Within(1e-6);
    }

    [Test]
    public async Task Follow_NonFiniteInput_Throws()
    {
        var cam = new MapCamera(800, 600);
        await Assert.That(() => cam.Follow(new WorldPoint(double.NaN, 0.5))).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => cam.Follow(new WorldPoint(0.5, 0.5), double.PositiveInfinity)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task VisibleBounds_NorthUp_MatchesCorners()
    {
        var cam = new MapCamera(800, 600);
        cam.JumpTo(Projection.ToWorld(54.3, 10.1), 12, 0);
        var b = cam.VisibleBounds();
        var (north, west) = Projection.ToLatLon(cam.ScreenToWorld(new ScreenPoint(0, 0)));
        var (south, east) = Projection.ToLatLon(cam.ScreenToWorld(new ScreenPoint(800, 600)));
        await Assert.That(b.North).IsEqualTo(north).Within(1e-12);
        await Assert.That(b.West).IsEqualTo(west).Within(1e-12);
        await Assert.That(b.South).IsEqualTo(south).Within(1e-12);
        await Assert.That(b.East).IsEqualTo(east).Within(1e-12);
    }

    [Test]
    public async Task VisibleBounds_Rotated_ContainsEveryCorner()
    {
        var rng = new Random(Seed + 6);
        int corners = 0;
        for (int i = 0; i < 500; i++)
        {
            var cam = RandomCamera(rng);
            var b = cam.VisibleBounds();
            double shift = Math.Floor(cam.Center.X) * 360;
            ScreenPoint[] screen = [new(0, 0), new(cam.ViewportWidth, 0), new(cam.ViewportWidth, cam.ViewportHeight), new(0, cam.ViewportHeight)];
            foreach (var c in screen.Select(cam.ScreenToWorld))
            {
                var (lat, lon) = Projection.ToLatLon(c);
                lon -= shift;
                if (lat < b.South - 1e-9 || lat > b.North + 1e-9 || lon < b.West - 1e-9 || lon > b.East + 1e-9)
                    throw new InvalidOperationException($"corner {lat},{lon} outside {b} at case {i}");
                corners++;
            }
        }
        await Assert.That(corners).IsEqualTo(2000);
    }

    [Test]
    public async Task VisibleBounds_OnAntimeridian_IsOneContinuousInterval()
    {
        // Fiji: the viewport straddles 180; West < 180 < East.
        var cam = new MapCamera(800, 600);
        cam.JumpTo(Projection.ToWorld(-17, 179.95), 10);
        var b = cam.VisibleBounds();
        await Assert.That(b.West).IsLessThan(180.0);
        await Assert.That(b.East).IsGreaterThan(180.0);
        await Assert.That(b.East - b.West).IsLessThan(2.0);
    }

    [Test]
    public async Task Settle_RaisesBoundsOncePerChange()
    {
        var cam = new MapCamera(800, 600);
        var raised = new List<GeoBounds>();
        cam.BoundsChanged += raised.Add;
        cam.Settle();
        await Assert.That(raised.Count).IsEqualTo(1);
        cam.Settle();
        await Assert.That(raised.Count).IsEqualTo(1);
        cam.PanByScreen(5, 0);
        cam.PanByScreen(5, 0);
        cam.Settle();
        cam.Settle();
        await Assert.That(raised.Count).IsEqualTo(2);
        await Assert.That(raised[^1]).IsEqualTo(cam.VisibleBounds());
    }

    [Test]
    public async Task Version_BumpsOncePerMutationThatChangesSomething()
    {
        var cam = new MapCamera(800, 600);
        long v0 = cam.Version;
        cam.JumpTo(zoom: 3);
        cam.SetBearing(10);
        cam.PanByScreen(1, 1);
        cam.ZoomAround(default, 4);
        cam.SetZoom(5);
        cam.SetViewport(900, 700, 2);
        cam.Follow(new WorldPoint(0.5, 0.5));
        await Assert.That(cam.Version - v0).IsEqualTo(7);
    }

    [Test]
    public async Task Version_FollowOnlyAndPixelRatioChanges_DoNotBump()
    {
        // Same picture, same tiles, same export: no re-selection.
        var cam = new MapCamera(800, 600);
        cam.JumpTo(Projection.ToWorld(54.3233, 10.1394), 12, 30);
        long v = cam.Version;
        cam.SetViewport(800, 600, 2);
        await Assert.That(cam.DevicePixelRatio).IsEqualTo(2.0);
        await Assert.That(cam.Version).IsEqualTo(v);
        // Following moves the picture once; leaving follow mode moves nothing.
        var boat = Projection.ToWorld(54.33, 10.15);
        cam.Follow(boat);
        await Assert.That(cam.Version).IsEqualTo(v + 1);
        cam.StopFollowing();
        await Assert.That(cam.IsFollowing).IsFalse();
        await Assert.That(cam.Version).IsEqualTo(v + 1);
        // A different offset does move the picture.
        cam.Follow(boat, 0.2);
        await Assert.That(cam.Version).IsEqualTo(v + 2);
    }

    [Test]
    public async Task ReportBounds_RaisesAtOnce_AndCountsAsTheSettle()
    {
        // Context restore: the layers need the bounds now, with no
        // interaction coming to rest.
        var cam = new MapCamera(800, 600);
        var raised = new List<GeoBounds>();
        cam.BoundsChanged += raised.Add;
        cam.Settle();
        await Assert.That(raised.Count).IsEqualTo(1);
        cam.ReportBounds();
        await Assert.That(raised.Count).IsEqualTo(2);
        await Assert.That(raised[^1]).IsEqualTo(cam.VisibleBounds());
        cam.Settle();
        await Assert.That(raised.Count).IsEqualTo(2);
        // A move reported at once leaves nothing for the next settle.
        cam.PanByScreen(10, 0);
        cam.ReportBounds();
        cam.Settle();
        await Assert.That(raised.Count).IsEqualTo(3);
    }

    [Test]
    public async Task PixelRatioVersion_BumpsOnRatioChangesOnly_ApartFromThePicture()
    {
        var cam = new MapCamera(800, 600, 2);
        long ratio = cam.PixelRatioVersion, picture = cam.Version;
        cam.SetViewport(800, 600, 2);
        cam.SetViewport(800, 600, 0); // unknown ratio: kept
        await Assert.That(cam.PixelRatioVersion).IsEqualTo(ratio);
        cam.SetViewport(800, 600, 3);
        await Assert.That(cam.PixelRatioVersion).IsEqualTo(ratio + 1);
        await Assert.That(cam.Version).IsEqualTo(picture);
        cam.SetViewport(900, 600, 3);
        await Assert.That(cam.PixelRatioVersion).IsEqualTo(ratio + 1);
        await Assert.That(cam.Version).IsEqualTo(picture + 1);
    }

    [Test]
    public async Task Version_MutationsThatChangeNothing_DoNotBump()
    {
        // A fix at anchor repeating the last position, a resize to the same
        // size, a bearing already set: the frame loop caches tile
        // selections and the camera export per Version, so these must not
        // cost a re-selection.
        var cam = new MapCamera(800, 600);
        cam.JumpTo(Projection.ToWorld(54.3233, 10.1394), 12, 30);
        cam.Follow(Projection.ToWorld(54.3233, 10.1394));
        long v = cam.Version;
        cam.Follow(Projection.ToWorld(54.3233, 10.1394));
        cam.SetViewport(800, 600, 1);
        cam.SetBearing(30);
        cam.SetBearing(390);
        cam.JumpTo();
        cam.JumpTo(zoom: 12, bearingDeg: 30);
        cam.SetZoom(12);
        cam.PanByScreen(0, 0);
        cam.ZoomPlacing(12, cam.ScreenToWorld(cam.FollowAnchor), cam.FollowAnchor);
        await Assert.That(cam.Version).IsEqualTo(v);
        // A hidden viewport is a change (IsVisible), and so is coming back.
        cam.SetViewport(0, 0, 1);
        await Assert.That(cam.Version).IsEqualTo(v + 1);
        cam.SetViewport(0, 0, 1);
        await Assert.That(cam.Version).IsEqualTo(v + 1);
        cam.SetViewport(800, 600, 1);
        await Assert.That(cam.Version).IsEqualTo(v + 2);
    }

    // --- Validation and no-op changes ------------------------------------------

    [Test]
    public async Task JumpTo_NonFiniteInput_ThrowsAndChangesNothing()
    {
        var cam = new MapCamera(800, 600);
        cam.JumpTo(new WorldPoint(0.4, 0.4), 10, 20);
        long v = cam.Version;
        await Assert.That(() => cam.JumpTo(new WorldPoint(double.NaN, 0.5))).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => cam.JumpTo(new WorldPoint(0.5, double.PositiveInfinity))).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => cam.JumpTo(zoom: double.NaN)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => cam.JumpTo(zoom: 12, bearingDeg: double.NegativeInfinity)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(cam.Version).IsEqualTo(v);
        await Assert.That(cam.Zoom).IsEqualTo(10.0);
        await Assert.That(cam.Center).IsEqualTo(new WorldPoint(0.4, 0.4));
    }

    [Test]
    public async Task ZoomAround_AtTheLimit_IsNoChange()
    {
        var cam = new MapCamera(800, 600, 1, minZoom: 2, maxZoom: 20);
        cam.JumpTo(zoom: 20);
        cam.Settle();
        int bounds = 0;
        cam.BoundsChanged += _ => bounds++;
        long v = cam.Version;
        cam.ZoomAround(new ScreenPoint(10, 10), 21);
        cam.SetZoom(20);
        cam.Settle();
        await Assert.That(cam.Version).IsEqualTo(v);
        await Assert.That(bounds).IsEqualTo(0);
    }

    // --- Matrix and export -------------------------------------------------------

    [Test]
    public async Task WorldToClip_HandComputedAtBearing30()
    {
        // 800 x 600, zoom 4 (scale 4096 px per world), bearing 30:
        //   a =  2/800 * 4096 * cos30 =  8.86810013...
        //   c =  2/800 * 4096 * sin30 =  5.12
        //   b =  2/600 * 4096 * sin30 =  6.82666666...
        //   d = -2/600 * 4096 * cos30 = -11.8241335...
        // Origin 10 px east and 6 px north of the centre (world offsets
        // 10/4096 and -6/4096): tx = a*ox + c*oy, ty = b*ox + d*oy.
        var cam = new MapCamera(800, 600);
        cam.JumpTo(new WorldPoint(0.5, 0.5), 4, 30);
        var m = Clip(cam, new WorldPoint(0.5 + 10.0 / 4096, 0.5 - 6.0 / 4096));
        double[] expected =
        [
            8.868100134752652, 6.826666666666667, 0, 0,
            5.12, -11.824133513003538, 0, 0,
            0, 0, 1, 0,
            0.014150635094610967, 0.03398717474235544, 0, 1,
        ];
        for (int i = 0; i < 16; i++) await Assert.That(m[i]).IsEqualTo(expected[i]).Within(1e-12);
    }

    [Test]
    public async Task WriteExport_RendererMathFromTheExport_MatchesWorldToClip()
    {
        // The renderer builds each batch matrix in float64 from the seven
        // exported doubles (CameraExport); it must equal the C# matrix.
        var rng = new Random(Seed + 7);
        var export = new double[CameraExport.Length];
        var m = new double[16];
        int checkedElements = 0;
        for (int i = 0; i < 500; i++)
        {
            var cam = RandomCamera(rng);
            var origin = cam.ScreenToWorld(RandomScreenPoint(rng, cam));
            cam.WriteExport(export);
            cam.WriteWorldToClip(m, origin);
            double w = export[CameraExport.ViewportWidth], h = export[CameraExport.ViewportHeight];
            double s = export[CameraExport.Scale], sin = export[CameraExport.Sin], cos = export[CameraExport.Cos];
            double dx = origin.X - export[CameraExport.CenterX], dy = origin.Y - export[CameraExport.CenterY];
            double a = 2 / w * s * cos, c = 2 / w * s * sin, b = 2 / h * s * sin, d = -2 / h * s * cos;
            double[] js = [a, b, 0, 0, c, d, 0, 0, 0, 0, 1, 0, a * dx + c * dy, b * dx + d * dy, 0, 1];
            // The parity rule the JS test applies too (WriteWorldToClip).
            for (int k = 0; k < 16; k++, checkedElements++)
                if (Math.Abs(js[k] - m[k]) > 1e-12 * Math.Max(1, Math.Abs(m[k])))
                    throw new InvalidOperationException($"case {i} element {k}: {js[k]} vs {m[k]}");
        }
        await Assert.That(checkedElements).IsEqualTo(500 * 16);
        await Assert.That(() => new MapCamera(10, 10).WriteExport(new double[6])).Throws<ArgumentException>();
    }

    [Test]
    public async Task WriteExport_AndWorldToClip_AllocateNothing()
    {
        var cam = new MapCamera(IpadW, IpadH);
        cam.JumpTo(Projection.ToWorld(54.3233, 10.1394), 14.5, 30);
        var export = new double[CameraExport.Length];
        var md = new double[16];
        cam.WriteExport(export);
        cam.WriteWorldToClip(md, cam.Center);
        long allocated = Allocations.MinOf(() =>
        {
            for (int i = 0; i < 100; i++)
            {
                cam.WriteExport(export);
                cam.WriteWorldToClip(md, cam.Center);
                cam.WorldToScreen(cam.Center);
            }
        });
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task WriteWorldToClip_BatchFarFromTheCentre_StaysSubPixel()
    {
        // A route batch whose origin is 20 000 px from the centre at zoom 20:
        // with origin minus centre in double and float vertices near the
        // origin, a vertex on screen still lands within 0.01 px.
        var cam = new MapCamera(IpadW, IpadH);
        var center = Projection.ToWorld(54.3233, 10.1394);
        cam.JumpTo(center, 20, 211);
        double px = 1 / cam.Scale;
        var origin = new WorldPoint(center.X + 16_000 * px, center.Y - 12_000 * px);
        var target = new WorldPoint(origin.X - 15_990 * px, origin.Y + 11_995 * px);
        var expected = cam.WorldToScreen(target);
        var m = ClipAsGpu(cam, origin);
        float vx = (float)(target.X - origin.X), vy = (float)(target.Y - origin.Y);
        var s = ClipToScreen(cam, m[0] * vx + m[4] * vy + m[12], m[1] * vx + m[5] * vy + m[13]);
        await Assert.That((s - expected).Length).IsLessThan(0.01);
    }

    // --- Follow options ----------------------------------------------------------

    [Test]
    public async Task Follow_OffsetFraction_IsClampedInsideTheViewport()
    {
        var cam = new MapCamera(800, 600);
        cam.Follow(new WorldPoint(0.5, 0.5), -3);
        await Assert.That(cam.FollowOffsetFraction).IsEqualTo(-MapCamera.MaxFollowOffsetFraction);
        await Assert.That(cam.FollowAnchor.Y).IsGreaterThan(0.0);
        cam.Follow(new WorldPoint(0.5, 0.5), 2);
        await Assert.That(cam.FollowAnchor.Y).IsLessThan(600.0);
    }

    [Test]
    public async Task PanBreaksFollow_Off_PanDisplacesUntilTheNextFollowUpdate()
    {
        var cam = new MapCamera(800, 600) { PanBreaksFollow = false };
        int disengaged = 0, engaged = 0;
        cam.FollowDisengaged += () => disengaged++;
        cam.FollowEngaged += () => engaged++;
        var boat = new WorldPoint(0.5, 0.5);
        cam.Follow(boat);
        cam.PanByScreen(100, 0);
        await Assert.That(cam.IsFollowing).IsTrue();
        await Assert.That(cam.FollowOwnsCenter).IsFalse();
        await Assert.That(disengaged).IsEqualTo(0);
        // A zoom while displaced pivots where asked, not on the boat.
        var p = new ScreenPoint(100, 100);
        var w = cam.ScreenToWorld(p);
        cam.ZoomAround(p, 3);
        await Assert.That((cam.WorldToScreen(w) - p).Length).IsLessThan(1e-6);
        // The next fix recentres.
        cam.Follow(boat);
        await AssertOnAnchor(cam, boat);
        await Assert.That(cam.FollowOwnsCenter).IsTrue();
        await Assert.That(engaged).IsEqualTo(2);
    }

    [Test]
    public async Task FollowEngaged_RaisedOnEngageNotOnEveryFix()
    {
        var cam = new MapCamera(800, 600);
        int engaged = 0;
        cam.FollowEngaged += () => engaged++;
        cam.Follow(new WorldPoint(0.5, 0.5));
        cam.Follow(new WorldPoint(0.50001, 0.5));
        await Assert.That(engaged).IsEqualTo(1);
        cam.StopFollowing();
        cam.Follow(new WorldPoint(0.5, 0.5));
        await Assert.That(engaged).IsEqualTo(2);
    }

    // --- Re-base -------------------------------------------------------------------

    [Test]
    public async Task Settle_FarOutCentre_RebasesByWholeWorldsWithoutMovingThePicture()
    {
        var cam = new MapCamera(800, 600);
        cam.JumpTo(new WorldPoint(3.25, 0.4), 6, 40);
        cam.Follow(new WorldPoint(3.25, 0.4), 0);
        var shifts = new List<double>();
        cam.WorldRebased += shifts.Add;
        var screenBefore = cam.WorldToScreen(new WorldPoint(3.26, 0.41));
        var boundsBefore = cam.VisibleBounds();
        cam.Settle();
        await Assert.That(shifts.Count).IsEqualTo(1);
        await Assert.That(shifts[0]).IsEqualTo(3.0);
        await Assert.That(cam.Center.X).IsEqualTo(0.25).Within(1e-12);
        await Assert.That(cam.FollowTarget!.Value.X).IsEqualTo(0.25).Within(1e-12);
        await Assert.That((cam.WorldToScreen(new WorldPoint(0.26, 0.41)) - screenBefore).Length).IsLessThan(1e-6);
        await Assert.That(cam.VisibleBounds().West).IsEqualTo(boundsBefore.West).Within(1e-9);
        // Within two worlds nothing moves.
        cam.StopFollowing();
        cam.JumpTo(new WorldPoint(-1.5, 0.4));
        cam.Settle();
        await Assert.That(shifts.Count).IsEqualTo(1);
        cam.JumpTo(new WorldPoint(-2.5, 0.4));
        cam.Settle();
        await Assert.That(shifts[^1]).IsEqualTo(-3.0);
        await Assert.That(cam.Center.X).IsEqualTo(0.5).Within(1e-12);
    }

    private static double[] Clip(MapCamera cam, WorldPoint origin)
    {
        var m = new double[16];
        cam.WriteWorldToClip(m, origin);
        return m;
    }

    // The matrix as the GPU receives it: built in float64, then narrowed.
    private static float[] ClipAsGpu(MapCamera cam, WorldPoint origin) =>
        Clip(cam, origin).Select(v => (float)v).ToArray();

    private static ScreenPoint ClipToScreen(MapCamera cam, double cx, double cy) =>
        new((cx + 1) / 2 * cam.ViewportWidth, (1 - cy) / 2 * cam.ViewportHeight);

    private static async Task AssertOnAnchor(MapCamera cam, WorldPoint target)
    {
        var s = cam.WorldToScreen(new WorldPoint(Projection.UnwrapNear(target.X, cam.Center.X), target.Y));
        await Assert.That((s - cam.FollowAnchor).Length).IsLessThan(1e-6);
    }

    [Test]
    public async Task The_Zoom_Step_Is_Per_Camera_And_Snap_Follows_It()
    {
        var cam = new MapCamera(800, 600);
        await Assert.That(cam.ZoomStep).IsEqualTo(MapCamera.ZoomSnap);
        await Assert.That(cam.Snap(12.3)).IsEqualTo(12.5);

        cam.ZoomStep = 1;
        await Assert.That(cam.Snap(12.3)).IsEqualTo(12.0);
        await Assert.That(cam.Snap(12.5)).IsEqualTo(13.0);
        await Assert.That(() => cam.ZoomStep = 0).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => cam.ZoomStep = double.NaN).Throws<ArgumentOutOfRangeException>();
        await Assert.That(cam.ZoomStep).IsEqualTo(1.0);
    }
    // --- MoveTo (a programmatic move) and the bounds of every bearing -----------------

    [Test]
    public async Task MoveTo_Sets_Centre_And_Zoom_In_One_Change()
    {
        var cam = new MapCamera(IpadW, IpadH, maxZoom: 20);
        cam.JumpTo(new WorldPoint(0.5, 0.5), 10, 30);
        long v = cam.Version;

        cam.MoveTo(new WorldPoint(0.51, 0.49), 12.25);

        await Assert.That(cam.Center).IsEqualTo(new WorldPoint(0.51, 0.49));
        await Assert.That(cam.Zoom).IsEqualTo(12.25);
        await Assert.That(cam.BearingDeg).IsEqualTo(30.0);
        await Assert.That(cam.Version).IsEqualTo(v + 1);
        cam.MoveTo(new WorldPoint(0.51, 0.49), 99);
        await Assert.That(cam.Zoom).IsEqualTo(20.0);
        await Assert.That(() => cam.MoveTo(new WorldPoint(double.NaN, 0.5), 10)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => cam.MoveTo(new WorldPoint(0.5, 0.5), double.PositiveInfinity)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task MoveTo_A_New_Centre_While_Following_Is_A_Pan(bool panBreaksFollow)
    {
        var cam = new MapCamera(IpadW, IpadH);
        cam.PanBreaksFollow = panBreaksFollow;
        int disengaged = 0;
        cam.FollowDisengaged += () => disengaged++;
        cam.JumpTo(zoom: 12);
        cam.Follow(new WorldPoint(0.5, 0.5));

        cam.MoveTo(new WorldPoint(0.52, 0.5), 12);

        await Assert.That(cam.IsFollowing).IsEqualTo(!panBreaksFollow);
        await Assert.That(cam.FollowOwnsCenter).IsFalse();
        await Assert.That(disengaged).IsEqualTo(panBreaksFollow ? 1 : 0);
        await Assert.That(cam.Center).IsEqualTo(new WorldPoint(0.52, 0.5));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task An_Armed_Follow_Is_Broken_By_A_Pan_Or_A_Moved_Centre_And_Taken_Over_By_A_Target(bool byPan)
    {
        var cam = new MapCamera(IpadW, IpadH);
        int disengaged = 0;
        cam.FollowDisengaged += () => disengaged++;
        cam.JumpTo(new WorldPoint(0.5, 0.5), 12);
        cam.ArmFollow();
        await Assert.That(cam.IsFollowArmed).IsTrue();
        await Assert.That(cam.IsFollowing).IsFalse();

        // A zoom about the centre is no pan.
        cam.MoveTo(cam.Center, 13);
        await Assert.That(cam.IsFollowArmed).IsTrue();
        if (byPan) cam.PanByScreen(30, 0);
        else cam.MoveTo(new WorldPoint(0.51, 0.5), 13);

        await Assert.That(cam.IsFollowArmed).IsFalse();
        await Assert.That(disengaged).IsEqualTo(1);

        cam.ArmFollow();
        cam.Follow(new WorldPoint(0.5, 0.5));
        await Assert.That(cam.IsFollowArmed).IsFalse();
        await Assert.That(cam.IsFollowing).IsTrue();
        cam.ArmFollow();
        await Assert.That(cam.IsFollowArmed).IsFalse();
        cam.StopFollowing();
        cam.ArmFollow();
        cam.StopFollowing();
        await Assert.That(cam.IsFollowArmed).IsFalse();
    }

    [Test]
    public async Task MoveTo_The_Follow_Centre_Keeps_Follow()
    {
        var cam = new MapCamera(IpadW, IpadH);
        int disengaged = 0;
        cam.FollowDisengaged += () => disengaged++;
        cam.JumpTo(zoom: 12);
        cam.Follow(new WorldPoint(0.5, 0.5));

        cam.MoveTo(cam.Center, 12);

        await Assert.That(cam.FollowOwnsCenter).IsTrue();
        await Assert.That(disengaged).IsEqualTo(0);
    }

    [Test]
    public async Task CircumscribedBounds_Hold_The_Viewport_At_Every_Bearing()
    {
        var cam = new MapCamera(IpadW, IpadH);
        cam.JumpTo(Projection.ToWorld(54.3233, 10.1394), 13, 0);
        var all = cam.CircumscribedBounds();
        for (int bearing = 0; bearing < 360; bearing += 15)
        {
            cam.SetBearing(bearing);
            var b = cam.VisibleBounds();
            await Assert.That(b.West).IsGreaterThanOrEqualTo(all.West - 1e-9);
            await Assert.That(b.East).IsLessThanOrEqualTo(all.East + 1e-9);
            await Assert.That(b.South).IsGreaterThanOrEqualTo(all.South - 1e-9);
            await Assert.That(b.North).IsLessThanOrEqualTo(all.North + 1e-9);
            await Assert.That(cam.CircumscribedBounds()).IsEqualTo(all);
        }
        // At 45 degrees a square's corner reaches the circle: no slack there.
        var square = new MapCamera(800, 800);
        square.JumpTo(new WorldPoint(0.5, 0.5), 10, 45);
        await Assert.That(square.VisibleBounds().East).IsEqualTo(square.CircumscribedBounds().East).Within(1e-9);
    }
}
