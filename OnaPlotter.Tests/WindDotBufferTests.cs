using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>The samples behind the wind rose, and which of them it draws.</summary>
public sealed class WindDotBufferTests
{
    private static readonly DateTime Start = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    private static WindDot At(int second) => new(Start.AddSeconds(second), second, 0, "#fff");

    private static WindDotBuffer Holding(params int[] seconds)
    {
        var buffer = new WindDotBuffer();
        foreach (int s in seconds) buffer.Add(At(s));
        return buffer;
    }

    /// <summary>The seconds of the drawn samples.</summary>
    private static double[] Drawn(WindDotBuffer buffer, int fromSecond, int maxDots = 1000)
        => [.. buffer.Visible(Start.AddSeconds(fromSecond), maxDots).Numbers.Select(n => buffer[n].X)];

    [Test]
    public async Task Draws_TheSamplesInTheWindow_InTimeOrder()
    {
        var buffer = Holding(0, 5, 10, 15);
        await Assert.That(Drawn(buffer, 5)).IsEquivalentTo(new double[] { 5, 10, 15 });
        await Assert.That(Drawn(buffer, 16)).IsEmpty();
        await Assert.That(Drawn(new WindDotBuffer(), 0)).IsEmpty();
    }

    [Test]
    public async Task ASample_KeepsItsNumber_WhileOthersComeAndGo()
    {
        var buffer = Holding(10, 15, 20);
        long number = buffer.Visible(Start.AddSeconds(15), 1000).First;

        buffer.Prepend([At(0), At(5)]);
        await Assert.That(buffer[number].X).IsEqualTo(15);
        buffer.EvictBefore(Start.AddSeconds(10));
        buffer.Add(At(25));

        await Assert.That(buffer[number].X).IsEqualTo(15);
        await Assert.That(buffer.Count).IsEqualTo(4);
    }

    [Test]
    public async Task Prepend_TakesOnlyWhatIsOlderThanTheBuffer()
    {
        var buffer = Holding(10, 15);
        buffer.Prepend([At(5), At(0), At(10), At(12), At(20)]);
        await Assert.That(Drawn(buffer, 0).SequenceEqual([0, 5, 10, 15])).IsTrue();
    }

    [Test]
    public async Task ALongWindow_IsThinned_AndSlidingItKeepsTheOtherDots()
    {
        var buffer = Holding([.. Enumerable.Range(0, 1000)]);
        buffer.Prepend([At(-3), At(-2), At(-1)]);
        double[] before = Drawn(buffer, 0, maxDots: 100);
        double[] after = Drawn(buffer, 5, maxDots: 100);

        await Assert.That(before.Length).IsBetween(99, 100);
        await Assert.That(before.Zip(before.Skip(1), (a, b) => b - a).All(step => step == 10)).IsTrue();
        await Assert.That(after.Except(before)).IsEmpty();
        await Assert.That(before.Except(after).Count()).IsLessThanOrEqualTo(1);
    }

    [Test]
    public async Task ASampleFromAClockSetBack_GoesWhereItsTimeBelongs_AndChangesTheRange()
    {
        var buffer = Holding(0, 10, 20);
        var before = buffer.Visible(Start, 1000);
        buffer.Add(At(5));
        buffer.EvictBefore(Start.AddSeconds(1));

        await Assert.That(Drawn(buffer, 0).SequenceEqual([5, 10, 20])).IsTrue();
        await Assert.That(buffer.Visible(Start, 1000)).IsNotEqualTo(before);
    }
}
