using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using static OnaPlotter.Tests.Engine.Map.LabelTestSupport;

namespace OnaPlotter.Tests.Engine.Map;

/// <summary>
/// <see cref="LowerLabelPlacer"/>: what its labels stay off, when it places
/// them again, how it waits for the placers above it and what
/// <see cref="LowerLabelPlacer.Clear"/> forgets.
/// </summary>
public class LowerLabelPlacerTests
{
    private static readonly double IntervalMs = LabelPlacer.DefaultMinPassInterval.TotalMilliseconds;

    private static long[] Keys(LowerLabelPlacer placer) => placer.Placed.ToArray().Select(p => p.Key).ToArray();

    // A clock that stands still unless a test gives it a step, so no pass is
    // cut by the load on the runner.
    private sealed class Rig
    {
        public MapCamera Camera { get; } = LabelTestSupport.Camera();
        public SteppingTimeProvider Clock { get; } = new(TimeSpan.Zero);
        public FakeLabelSource Upper { get; } = new();
        public LabelPlacer Labels { get; }

        public Rig()
        {
            Labels = Placer(Camera, Clock);
            Labels.AddSource(Upper);
        }

        public LowerLabelPlacer Lower(ILabelSource source, LowerLabelPlacer? above = null, IVersionedObstacles? around = null) =>
            new(Camera, Labels, source, Metrics, above, around);

        public LabelCandidate Name(long key, double x, double y, float symbol = 0, float dx = 0) =>
            At(Camera, key, LabelPriority.Poi, x, y, dx: dx, symbol: symbol);

        public FakeLabelSource Many(int count) => new(Grid(Camera, count, LabelPriority.Poi));

        // Half a millisecond a read: 4 reads to the lower budget, 8 labels each.
        public void Slow() => Clock.Step = TimeSpan.FromMilliseconds(0.5);
    }

    private sealed class Box(MapCamera camera, double x, double y) : IVersionedObstacles
    {
        public long ObstacleVersion { get; set; }

        public void AddObstaclesTo(LabelGrid grid)
        {
            var at = camera.WorldToScreen(camera.ScreenToWorld(new ScreenPoint(x, y)));
            grid.Add(new LabelBox(at.X, at.Y, at.X + 20, at.Y + 20, LabelLayout.NoOwner));
        }
    }

    [Test]
    public async Task Its_Labels_Stay_Off_What_Is_Above_Them_And_Every_Other_Symbol()
    {
        var rig = new Rig();
        // The upper label's symbol is its first candidate, as is the lower
        // label that would lie on it.
        rig.Upper.Set(rig.Name(1, 100, 100, symbol: 20, dx: 80));
        rig.Labels.Tick(0);
        var above = rig.Lower(new FakeLabelSource(rig.Name(10, 100, 300)));
        above.Tick(0);
        var source = new FakeLabelSource(
            rig.Name(20, 95, 100),                              // the upper symbol
            rig.Name(21, 190, 100),                             // the upper label
            rig.Name(22, 110, 300),                             // the label above
            rig.Name(23, 110, 500),                             // what else is around
            rig.Name(24, 100, 700, symbol: 20),                 // on its own symbol
            rig.Name(25, 100, 700),                             // on the symbol of another
            rig.Name(26, 600, 600));
        var lower = rig.Lower(source, above, new Box(rig.Camera, 120, 495));

        lower.Tick(0);

        await Assert.That(Keys(lower)).IsEquivalentTo([24L, 26L]);
    }

    [Test]
    public async Task A_Change_Is_Placed_Once_The_Interval_Is_Over_And_Nothing_Else_Is()
    {
        var rig = new Rig();
        var source = new FakeLabelSource(rig.Name(1, 100, 100));
        var lower = rig.Lower(source);

        await Assert.That(lower.Tick(0)).IsTrue();
        long version = lower.Version;
        await Assert.That(lower.NextWorkMs).IsNull();
        await Assert.That(lower.Tick(5 * IntervalMs)).IsFalse();
        await Assert.That(lower.NextWorkMs).IsNull();

        source.Set(rig.Name(2, 100, 100));
        await Assert.That(lower.Tick(6 * IntervalMs)).IsTrue();
        await Assert.That(lower.Version).IsGreaterThan(version);

        source.Set(rig.Name(3, 100, 100));
        await Assert.That(lower.Tick(6.5 * IntervalMs)).IsFalse();
        await Assert.That(lower.NextWorkMs).IsEqualTo(7 * IntervalMs);
        await Assert.That(Keys(lower)).IsEquivalentTo([2L]);
        await Assert.That(lower.Tick(7 * IntervalMs)).IsTrue();
        await Assert.That(Keys(lower)).IsEquivalentTo([3L]);
    }

    [Test]
    public async Task A_Pass_Over_Many_Labels_Takes_Its_Share_Of_Each_Frame()
    {
        var rig = new Rig();
        rig.Slow();
        var lower = rig.Lower(rig.Many(100));

        for (int frame = 0; frame < 3; frame++)
        {
            await Assert.That(lower.Tick(frame)).IsFalse();
            await Assert.That(lower.NextWorkMs).IsEqualTo(0);
        }
        await Assert.That(lower.Tick(3)).IsTrue();
        await Assert.That(lower.Placed.Length).IsEqualTo(100);
    }

    [Test]
    public async Task A_Pass_That_Ends_With_Its_Share_Is_Done_In_That_Frame()
    {
        var rig = new Rig();
        rig.Slow();
        var lower = rig.Lower(rig.Many(4 * LabelPass.ClockCheckInterval));

        await Assert.That(lower.Tick(0)).IsTrue();
    }

    [Test]
    public async Task No_Pass_Starts_While_The_Labels_Above_Are_Still_Being_Placed()
    {
        var rig = new Rig();
        rig.Slow();
        rig.Upper.Set(Grid(rig.Camera, 100, LabelPriority.Poi));
        rig.Labels.Tick(0);
        var lower = rig.Lower(new FakeLabelSource(rig.Name(500, 1000, 900)));

        await Assert.That(lower.Tick(0)).IsFalse();
        await Assert.That(lower.Placed.Length).IsEqualTo(0);
        await Assert.That(lower.NextWorkMs).IsEqualTo(0);
    }

    [Test]
    public async Task It_Waits_For_The_Lower_Labels_Above_It()
    {
        var rig = new Rig();
        var source = new FakeLabelSource(rig.Name(500, 1000, 900));
        var above = rig.Lower(rig.Many(100));
        var lower = rig.Lower(source, above);
        lower.Tick(0);
        rig.Slow();
        above.Tick(0);
        source.Set(rig.Name(501, 1000, 900));

        // Before its interval is over it names when that is; after it, the next frame.
        await Assert.That(lower.Tick(IntervalMs / 2)).IsFalse();
        await Assert.That(lower.NextWorkMs).IsEqualTo(IntervalMs);
        foreach (double t in new[] { IntervalMs, 2 * IntervalMs })
        {
            await Assert.That(lower.Tick(t)).IsFalse();
            await Assert.That(lower.NextWorkMs).IsEqualTo(0);
            await Assert.That(Keys(lower)).IsEquivalentTo([500L]);
        }
    }

    [Test]
    public async Task Cleared_It_Drops_A_Running_Pass_And_Places_The_Next_Labels_At_Once()
    {
        var rig = new Rig();
        rig.Slow();
        var source = rig.Many(100);
        var lower = rig.Lower(source);
        lower.Tick(0);
        long version = lower.Version;

        lower.Clear();
        await Assert.That(lower.Version).IsGreaterThan(version);
        await Assert.That(lower.NextWorkMs).IsNull();
        source.Set(rig.Name(500, 100, 100));

        await Assert.That(lower.Tick(1)).IsTrue();
        await Assert.That(Keys(lower)).IsEquivalentTo([500L]);
    }

    [Test]
    public async Task Cleared_It_Forgets_The_Sizes_Of_The_Labels_It_Showed()
    {
        var rig = new Rig();
        var shown = rig.Name(1, 100, 100);
        var source = new FakeLabelSource(shown);
        var lower = rig.Lower(source);
        lower.Tick(0);

        lower.Clear();
        source.Set(shown with { Text = "no size yet" });
        lower.Tick(1);

        await Assert.That(lower.Placed.Length).IsEqualTo(0);
    }
}
