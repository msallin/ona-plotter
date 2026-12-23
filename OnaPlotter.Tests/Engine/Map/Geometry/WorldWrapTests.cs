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
    public async Task NearView_Finds_The_Copy_On_Screen_At_Any_Width_Of_The_World_And_Bearing()
    {
        // From a world narrower than the view to one several times as wide,
        // in a view long enough for a turned one to show a copy more than
        // half a world from its centre while the near one is off screen:
        // whenever a copy is on screen, the copy taken is on screen.
        var rng = new Random(11);
        int farCopies = 0, wide = 0, narrow = 0;
        for (int run = 0; run < 4000; run++)
        {
            double worldPx = 500 + rng.NextDouble() * 3000;
            var camera = Camera(rng.NextDouble() * 360 - 180, worldPx, rng.NextDouble() * 360);
            var p = new WorldPoint(rng.NextDouble(), camera.Center.Y + (rng.NextDouble() - 0.5) * 1000 / worldPx);
            var near = WorldWrap.Near(p, camera.Center.X);
            int[] onScreen = [.. new[] { 0, -1, 1 }.Where(k => OnScreen(camera, near with { X = near.X + k }))];
            if (onScreen.Length == 0) continue;

            var shown = WorldWrap.NearView(p, camera);

            if (shown.X != near.X + onScreen[0]) Assert.Fail($"run {run}: X {shown.X}, not {near.X + onScreen[0]}");
            if (onScreen[0] != 0) farCopies++;
            if (worldPx > 1400) wide++;
            else narrow++;
        }
        await Assert.That(farCopies).IsGreaterThan(25);
        await Assert.That(wide).IsGreaterThan(200);
        await Assert.That(narrow).IsGreaterThan(200);
    }

    private static bool OnScreen(MapCamera camera, WorldPoint p)
    {
        var s = camera.WorldToScreen(p);
        return s.X >= 0 && s.X <= camera.ViewportWidth && s.Y >= 0 && s.Y <= camera.ViewportHeight;
    }
}
