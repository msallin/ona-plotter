using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Geometry;

namespace OnaPlotter.Tests.Engine.Map.Geometry;

public class WorldWrapTests
{
    // A camera whose viewport of 1200 x 200 shows the world `worldPx` wide.
    private static MapCamera Camera(double lon, double worldPx, double bearingDeg = 0)
    {
        var camera = new MapCamera(1200, 200);
        camera.JumpTo(Projection.ToWorld(0, lon), Math.Log2(worldPx / MapCamera.TileSizePx), bearingDeg);
        return camera;
    }

    [Test]
    // Zoomed in, the world far wider than the view.
    [Arguments(179.99, -179.99, 1e6, 0.0)]
    [Arguments(-179.99, 179.99, 1e6, 0.0)]
    [Arguments(179.99, -179.99, 1e6, 137.0)]
    [Arguments(180.0, -180.0, 1e6, 0.0)]
    [Arguments(-180.0, 180.0, 1e6, 0.0)]
    // The world a little wider than the view, and as wide as it.
    [Arguments(179.0, -170.0, 1500.0, 0.0)]
    [Arguments(-179.0, 170.0, 1500.0, 90.0)]
    [Arguments(179.0, -100.0, 1200.0, 0.0)]
    [Arguments(-179.0, 100.0, 1200.0, 0.0)]
    public async Task NearView_Takes_The_Copy_Across_The_Antimeridian(double cameraLon, double pointLon, double worldPx, double bearing)
    {
        var camera = Camera(cameraLon, worldPx, bearing);
        var shown = WorldWrap.NearView(Projection.ToWorld(0, pointLon), camera);

        double east = (pointLon - cameraLon + 540) % 360 - 180;
        await Assert.That(shown.X - camera.Center.X).IsEqualTo(east / 360).Within(1e-9);
    }

    [Test]
    public async Task NearView_Takes_The_Copy_Nearest_A_Turned_View_Although_Another_Is_Nearer_Its_Centre()
    {
        // Off screen in either copy: a wide region round the point reaches
        // into the view only from the one across the world's edge.
        var camera = new MapCamera(1366, 768);
        camera.JumpTo(new WorldPoint(0.995, 0.295), 3.08, 45);
        var p = new WorldPoint(0.488, 0.200);

        double expected = Nearest(p, camera);

        await Assert.That(expected).IsNotEqualTo(WorldWrap.Near(p, camera.Center.X).X);
        await Assert.That(WorldWrap.NearView(p, camera).X).IsEqualTo(expected);
    }

    [Test]
    public async Task NearView_Takes_The_Copy_On_Screen_Else_Nearest_It_At_Any_Width_Of_The_World_And_Bearing()
    {
        // From a world narrower than the view to one many times as wide, and
        // points on and off screen, up to a world north or south of it.
        var rng = new Random(11);
        int farOn = 0, farOff = 0, nearOn = 0, nearOff = 0;
        for (int run = 0; run < 20000; run++)
        {
            double worldPx = 500 * Math.Pow(2, rng.NextDouble() * 5);
            var camera = Camera(rng.NextDouble() * 360 - 180, worldPx, rng.NextDouble() * 360);
            double dy = run % 2 == 0 ? (rng.NextDouble() - 0.5) * 1000 / worldPx : rng.NextDouble() * 2 - 1;
            var p = new WorldPoint(rng.NextDouble(), camera.Center.Y + dy);

            double shown = WorldWrap.NearView(p, camera).X;

            double expected = Nearest(p, camera);
            if (shown != expected) Assert.Fail($"run {run}: X {shown}, not {expected}");
            bool on = Outside(camera, p with { X = shown }) == 0;
            if (shown == WorldWrap.Near(p, camera.Center.X).X)
            {
                if (on) nearOn++;
                else nearOff++;
            }
            else if (on) farOn++;
            else farOff++;
        }
        await Assert.That(Math.Min(farOn, farOff)).IsGreaterThan(50);
        await Assert.That(Math.Min(nearOn, nearOff)).IsGreaterThan(1000);
    }

    [Test]
    [Arguments(0.01, 0.99, 1.01)]
    [Arguments(0.99, 0.01, -0.01)]
    [Arguments(0.99, 1.01, 0.99)]
    public async Task Continue_Puts_A_Point_Next_To_The_One_Before(double x, double previousX, double expected)
    {
        var p = WorldWrap.Continue(new WorldPoint(x, 0.3), previousX);

        await Assert.That(p.X).IsEqualTo(expected).Within(1e-12);
        await Assert.That(p.Y).IsEqualTo(0.3);
    }

    // X of the copy nearest the viewport, of several on screen the one
    // nearest the centre.
    private static double Nearest(WorldPoint p, MapCamera camera)
    {
        double near = WorldWrap.Near(p, camera.Center.X).X;
        return new[] { near, near - 1, near + 1 }.MinBy(x => Outside(camera, p with { X = x }));
    }

    // Pixels from a point to the viewport, 0 on screen.
    private static double Outside(MapCamera camera, WorldPoint p)
    {
        var s = camera.WorldToScreen(p);
        return double.Hypot(s.X - Math.Clamp(s.X, 0, camera.ViewportWidth), s.Y - Math.Clamp(s.Y, 0, camera.ViewportHeight));
    }
}
