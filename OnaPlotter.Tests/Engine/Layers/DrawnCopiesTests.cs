using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;

namespace OnaPlotter.Tests.Engine.Layers;

public class DrawnCopiesTests
{
    [Test]
    public async Task A_Move_Ruled_Out_Shows_Every_Mark_Where_It_Was_Drawn()
    {
        var rng = new Random(7);
        int ruledOut = 0;
        for (int run = 0; run < 400; run++)
        {
            var camera = new MapCamera(800, 600);
            camera.JumpTo(new WorldPoint(rng.NextDouble(), 0.5), 1 + 9 * rng.NextDouble(), 360 * rng.NextDouble());
            // A few marks near the camera, or all over the world.
            double spread = run % 2 == 0 ? 0.02 : 1;
            var marks = new WorldPoint[4];
            var drawn = new WorldPoint[marks.Length];
            var copies = new DrawnCopies();
            copies.Clear();
            for (int i = 0; i < marks.Length; i++)
            {
                marks[i] = new WorldPoint(Projection.WrapX(camera.Center.X + spread * (rng.NextDouble() - 0.5)), 0.5 + 0.1 * rng.NextDouble());
                drawn[i] = WorldWrap.NearView(marks[i], camera);
                copies.Add(drawn[i].X);
            }
            // On by some, over the antimeridian and back in the next world.
            double to = run % 3 == 0 ? camera.Center.X - 1 : camera.Center.X + 0.4 * (rng.NextDouble() - 0.5);
            camera.JumpTo(new WorldPoint(to, 0.5), 1 + 9 * rng.NextDouble());
            if (copies.MayMove(camera)) continue;
            ruledOut++;
            for (int i = 0; i < marks.Length; i++)
            {
                var shown = WorldWrap.NearView(marks[i], camera);
                if (!ViewBox.Shows(camera, shown, 0)) continue;
                await Assert.That(shown.X).IsEqualTo(drawn[i].X).Within(1e-9).Because($"run {run}");
            }
        }
        await Assert.That(ruledOut).IsGreaterThan(50);
    }

    [Test]
    public async Task Marks_A_World_Away_May_Move_And_None_Never_Do()
    {
        var camera = new MapCamera(800, 600);
        camera.JumpTo(new WorldPoint(0.001, 0.5), 10);
        var copies = new DrawnCopies();
        copies.Clear();
        await Assert.That(copies.MayMove(camera)).IsFalse();
        copies.Add(1.001);
        await Assert.That(copies.MayMove(camera)).IsTrue();
        copies.Clear();
        copies.Add(0.001);
        await Assert.That(copies.MayMove(camera)).IsFalse();
    }
}
