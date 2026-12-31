using OnaPlotter.Engine;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="Fling"/>: the coast a lift gives the chart, from the samples of
/// the last <see cref="Fling.InertiaWindowMs"/> of the pan.
/// </summary>
public class FlingTests
{
    // The whole way of a coast that starts at t, in one step past its end.
    private static ScreenPoint Way(Fling fling, double t)
    {
        fling.Step(t + 60_000, out var by);
        return by;
    }

    private static Fling Panned(params (double T, double X, double Y)[] samples)
    {
        var fling = new Fling();
        foreach (var (t, x, y) in samples) fling.Add(t, new ScreenPoint(x, y));
        return fling;
    }

    [Test]
    // 30 by 40 px in 50 ms: 200 px/s once eased, 0.294 s long, half of speed
    // times time far.
    [Arguments(30, 40, 17.6470588, 23.5294118)]
    // Straight down, straight across.
    [Arguments(0, 50, 0, 29.4117647)]
    [Arguments(-50, 0, -29.4117647, 0)]
    // Faster than any hand: held to the top speed, along the same line.
    [Arguments(3000, 4000, 1129.4117647, 1505.8823529)]
    public async Task A_Coast_Goes_On_The_Way_The_Pan_Went(double dx, double dy, double x, double y)
    {
        var fling = Panned((0, 100, 100), (Fling.InertiaWindowMs, 100 + dx, 100 + dy));

        await Assert.That(fling.TryStart(Fling.InertiaWindowMs)).IsTrue();
        var way = Way(fling, Fling.InertiaWindowMs);

        await Assert.That(way.X).IsEqualTo(x).Within(1e-6);
        await Assert.That(way.Y).IsEqualTo(y).Within(1e-6);
    }

    [Test]
    public async Task A_Coast_Is_Taken_In_Steps_That_Slow_Down()
    {
        var fling = Panned((0, 0, 0), (50, 30, 40));
        fling.TryStart(50);

        // 200 px/s over 0.294 s: half way through in time, 31/32 of the way.
        bool going = fling.Step(50 + 147.0588235, out var first);
        bool more = fling.Step(50 + 300, out var rest);

        await Assert.That((going, more)).IsEqualTo((true, false));
        await Assert.That(first.X).IsEqualTo(17.6470588 * 31 / 32).Within(1e-5);
        await Assert.That(first.Y).IsEqualTo(23.5294118 * 31 / 32).Within(1e-5);
        await Assert.That(first.Y + rest.Y).IsEqualTo(23.5294118).Within(1e-6);
    }

    [Test]
    public async Task Only_The_Last_Moments_Of_A_Pan_Set_Its_Speed()
    {
        // Fast at first, then slow for the whole window.
        var fling = Panned((0, 0, 0), (10, 500, 0), (20, 510, 0), (70, 540, 0));
        fling.TryStart(70);

        var after = Panned((20, 510, 0), (70, 540, 0));
        after.TryStart(70);

        await Assert.That(Way(fling, 70)).IsEqualTo(Way(after, 70));
    }

    [Test]
    public async Task A_Pan_Of_More_Samples_Than_Are_Kept_Coasts_By_The_Latest()
    {
        // Half as many again as are kept, the first two thirds standing.
        var fling = new Fling();
        for (int i = 0; i < 96; i++) fling.Add(i * 0.25, new ScreenPoint(Math.Max(0, i - 64) * 0.25, 0));
        var latest = Panned((32 * 0.25, 0, 0), (95 * 0.25, 31 * 0.25, 0));

        await Assert.That(fling.TryStart(32)).IsTrue();
        await Assert.That(latest.TryStart(32)).IsTrue();
        await Assert.That(Way(fling, 32).X).IsEqualTo(Way(latest, 32).X).Within(1e-9);
    }

    [Test]
    // A finger that rested before it lifted.
    [Arguments(50, 40, 0, 101)]
    // Two samples of one instant have no speed.
    [Arguments(0, 40, 0, 0)]
    // It did not move.
    [Arguments(50, 0, 0, 50)]
    // A way that rounds to no pixel.
    [Arguments(50, 3, 3, 50)]
    public async Task A_Lift_With_Nothing_To_Go_On_With_Does_Not_Coast(double t, double dx, double dy, double lift)
    {
        var fling = Panned((0, 100, 100), (t, 100 + dx, 100 + dy));

        await Assert.That(fling.TryStart(lift)).IsFalse();
    }
}
