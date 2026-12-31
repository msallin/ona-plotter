using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>The samples behind the wind rose, and which of them it draws. The
/// rules of the seed and the clock set back are tested with
/// <see cref="TimeWindowBufferTests"/>.</summary>
public sealed class ApparentWindBufferTests
{
    private static readonly TimeSpan Always = TimeSpan.FromHours(1);
    private static readonly TimeSpan MinGap = TimeSpan.FromSeconds(5);

    // The speed of a sample is the second it was taken in.
    private readonly FakeTimeProvider _clock = TestClock.New();
    private readonly ApparentWindBuffer _buffer;

    public ApparentWindBufferTests() => _buffer = new ApparentWindBuffer(Always, _clock);

    private double Second => (_clock.GetUtcNow().UtcDateTime - TestClock.FixedUtcNow).TotalSeconds;

    private static ApparentWindSample Recorded(int second) => new(TestClock.FixedUtcNow.AddSeconds(second), 0, second);

    /// <summary>Adds the wind of this moment and goes on.</summary>
    private void Sample(int count, int secondsBetween = 5)
    {
        for (int i = 0; i < count; i++)
        {
            _buffer.Add(0, Second);
            _clock.Advance(TimeSpan.FromSeconds(secondsBetween));
        }
    }

    /// <summary>The seconds of the drawn samples.</summary>
    private double[] Drawn(TimeSpan window, int maxDots = 1000)
        => [.. _buffer.Visible(window, maxDots).Numbers.Select(n => _buffer[n].SpeedMs)];

    [Test]
    public async Task Draws_TheSamplesInTheWindow_InTimeOrder()
    {
        await Assert.That(Drawn(Always)).IsEmpty();
        Sample(4);
        await Assert.That(Drawn(TimeSpan.FromSeconds(15)).SequenceEqual([5, 10, 15])).IsTrue();
        await Assert.That(Drawn(TimeSpan.FromSeconds(4))).IsEmpty();
        // As many as may be drawn are all drawn.
        await Assert.That(Drawn(Always, maxDots: 4).SequenceEqual([0, 5, 10, 15])).IsTrue();
    }

    [Test]
    public async Task ASample_KeepsItsNumber_WhileOthersComeAndGo()
    {
        Sample(720);
        var before = _buffer.Visible(TimeSpan.FromSeconds(5), 1000);
        Sample(700);

        await Assert.That(_buffer[before.First].SpeedMs).IsEqualTo(719 * 5);
        await Assert.That(Drawn(Always).SequenceEqual(Enumerable.Range(700, 720).Select(i => i * 5.0))).IsTrue();
        await Assert.That(_buffer.Visible(Always, 1000).Edition).IsEqualTo(before.Edition);
        // Also once the expired ones are shifted out of the list.
        var newest = _buffer.Visible(TimeSpan.FromSeconds(5), 1000);
        Sample(100);
        await Assert.That(_buffer[newest.First].SpeedMs).IsEqualTo(1419 * 5);
        await Assert.That(Drawn(Always).SequenceEqual(Enumerable.Range(800, 720).Select(i => i * 5.0))).IsTrue();
    }

    [Test]
    public async Task ALongWindow_IsThinned_AndSlidingItKeepsTheOtherDots()
    {
        Sample(700);
        double[] before = Drawn(TimeSpan.FromSeconds(3000), maxDots: 100);
        Sample(5);
        double[] after = Drawn(TimeSpan.FromSeconds(3000), maxDots: 100);

        await Assert.That(before.Length).IsBetween(80, 100);
        await Assert.That(before.Zip(before.Skip(1), (a, b) => b - a).Distinct().Count()).IsEqualTo(1);
        await Assert.That(before.Except(after).Count()).IsLessThanOrEqualTo(1);
        await Assert.That(after.Except(before).Count()).IsLessThanOrEqualTo(1);
    }

    [Test]
    public async Task ASeed_FillsAHole_AndChangesTheRange()
    {
        Sample(1, secondsBetween: 20);
        Sample(1);
        var before = _buffer.Visible(Always, 1);

        _buffer.Seed([Recorded(-5), Recorded(5), Recorded(10), Recorded(18),
            Recorded(24) with { AngleRad = double.NaN }, Recorded(25) with { SpeedMs = double.NaN }], MinGap);

        await Assert.That(Drawn(Always).SequenceEqual([-5, 0, 5, 10, 20])).IsTrue();
        await Assert.That(_buffer.Visible(Always, 1).Edition).IsNotEqualTo(before.Edition);
        await Assert.That(() => _buffer.Seed(null!, MinGap)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task AClockSetBack_ReplacesTheLaterSamples_AndChangesTheRange()
    {
        Sample(3);
        var before = _buffer.Visible(Always, 1000);
        // As many samples as before, the last of them another one.
        _clock.AdjustTime(TestClock.FixedUtcNow.AddSeconds(7));
        _buffer.Add(0, Second);

        await Assert.That(Drawn(Always).SequenceEqual([0, 5, 7])).IsTrue();
        await Assert.That(_buffer.Visible(Always, 1000)).IsNotEqualTo(before);
    }

    [Test]
    public async Task ASeedAfterAClockSetBack_IsAChangeOfItsOwn()
    {
        Sample(3);
        var before = _buffer.Visible(Always, 1000);
        _clock.AdjustTime(TestClock.FixedUtcNow.AddSeconds(7));
        _buffer.Add(0, Second);
        _buffer.Seed([Recorded(-5)], MinGap);

        await Assert.That(_buffer.Visible(Always, 1000).Edition).IsNotEqualTo(before.Edition);
    }

    [Test]
    [Arguments(double.NaN, 5)]
    [Arguments(0, double.PositiveInfinity)]
    public async Task ANonFiniteReading_IsDropped(double angle, double speed)
    {
        _buffer.Add(angle, speed);
        await Assert.That(_buffer.Count).IsEqualTo(0);
    }
}
