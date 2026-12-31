using OnaPlotter.Engine;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Tests.Engine;

/// <summary>When <see cref="CameraOrigin"/> keeps a batch origin and when it
/// moves it, at the edges of both rules.</summary>
public class CameraOriginTests
{
    // At zoom 14 and 15 a float offset of one world unit errs by 0.25 px and
    // 0.5 px; the longer side of the view is 1024 px.
    private static (CameraOrigin Origin, MapCamera Camera) At(double zoom, double y)
    {
        var camera = new MapCamera(1024, 768);
        camera.JumpTo(new WorldPoint(0.25, y), zoom, 0);
        var origin = new CameraOrigin();
        origin.Update(camera);
        return (origin, camera);
    }

    [Test]
    public async Task It_Stays_While_Every_Point_On_Screen_Errs_By_The_Limit_At_Most()
    {
        var (origin, camera) = At(15, 0.75);
        // 1024 px of this zoom in world units.
        const double View = 1.0 / (1 << 13);

        camera.JumpTo(new WorldPoint(0.25, 0.25 + View));
        await Assert.That(origin.Update(camera)).IsFalse();
        await Assert.That(origin.Value).IsEqualTo(new WorldPoint(0.25, 0.75));

        // The view reaches past it.
        camera.JumpTo(new WorldPoint(0.25, 0.25));
        await Assert.That(origin.Update(camera)).IsTrue();
        await Assert.That(origin.Value).IsEqualTo(camera.Center);
    }

    [Test]
    public async Task Half_A_World_Away_Is_Still_Near_Enough()
    {
        var (origin, camera) = At(14, 0.5);

        camera.JumpTo(new WorldPoint(0.75, 0.5));

        await Assert.That(origin.Update(camera)).IsFalse();
    }
}
