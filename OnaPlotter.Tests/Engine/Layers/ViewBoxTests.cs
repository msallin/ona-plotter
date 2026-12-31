using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Map;

namespace OnaPlotter.Tests.Engine.Layers;

public class ViewBoxTests
{
    private const double Width = 800, Height = 600;

    private static MapCamera Camera()
    {
        var camera = new MapCamera(Width, Height);
        camera.JumpTo(new WorldPoint(0.5, 0.5), 10);
        return camera;
    }

    // Past each side of the viewport, by a distance.
    private static ScreenPoint Past(string side, double px) => side switch
    {
        "left" => new ScreenPoint(-px, Height / 2),
        "right" => new ScreenPoint(Width + px, Height / 2),
        "top" => new ScreenPoint(Width / 2, -px),
        _ => new ScreenPoint(Width / 2, Height + px),
    };

    [Test]
    [Arguments("left")]
    [Arguments("right")]
    [Arguments("top")]
    [Arguments("bottom")]
    public async Task What_Reaches_Into_The_View_Is_Shown_And_What_Ends_Outside_Is_Not(string side)
    {
        var camera = Camera();
        var box = new ViewBox(camera);
        var near = camera.ScreenToWorld(Past(side, 9));
        var far = camera.ScreenToWorld(Past(side, 11));

        await Assert.That(box.Touches(near, near, 10)).IsTrue();
        await Assert.That(box.Touches(far, far, 10)).IsFalse();
        await Assert.That(ViewBox.Shows(camera, near, 10)).IsTrue();
        await Assert.That(ViewBox.Shows(camera, far, 10)).IsFalse();
    }

    [Test]
    public async Task What_Spans_The_View_Touches_It()
    {
        var camera = Camera();
        var min = camera.ScreenToWorld(Past("left", 50));
        var max = camera.ScreenToWorld(Past("right", 50));

        await Assert.That(new ViewBox(camera).Touches(min, max, 0)).IsTrue();
    }

    [Test]
    public async Task A_Viewport_Without_A_Size_Shows_Nothing()
    {
        var camera = new MapCamera(0, 0);
        await Assert.That(ViewBox.Shows(camera, camera.Center, 10)).IsFalse();
    }
}
