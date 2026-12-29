using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>Which speed a polar is compared with: the log's, and SOG only on a
/// boat that has none.</summary>
public class BoatSpeedTests
{
    private const string Log = "navigation.speedThroughWater";
    private const string Sog = "navigation.speedOverGround";

    private static (NavigationData Data, FakeTimeProvider Time) Boat()
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        return (new NavigationData(time), time);
    }

    [Test]
    public async Task InACurrent_TheLogCounts()
    {
        var (data, _) = Boat();
        data.Apply(Log, 3.0);
        data.Apply(Sog, 2.0);

        var speed = BoatSpeed.For(data);

        await Assert.That(speed).IsEqualTo(new BoatSpeed(3.0, InstrumentChannel.SpeedThroughWater));
        await Assert.That(speed.IsByLog).IsTrue();
        await Assert.That(BoatSpeed.For(data, smoothedLog: 2.9, smoothedSog: 1.9).Ms).IsEqualTo(2.9);
    }

    [Test]
    public async Task WithoutALog_SogCounts_AndIsNamed()
    {
        var (data, _) = Boat();
        await Assert.That(BoatSpeed.For(data)).IsEqualTo(new BoatSpeed(null, InstrumentChannel.SpeedOverGround));
        data.Apply(Sog, 2.0);

        var speed = BoatSpeed.For(data);

        await Assert.That(speed).IsEqualTo(new BoatSpeed(2.0, InstrumentChannel.SpeedOverGround));
        await Assert.That(speed.IsByLog).IsFalse();
        await Assert.That(BoatSpeed.For(data, smoothedSog: 1.9).Ms).IsEqualTo(1.9);
    }

    [Test]
    public async Task ASilentLog_GivesNoSpeed_NotSog()
    {
        var (data, time) = Boat();
        data.Apply(Log, 3.0);
        time.Advance(InstrumentFreshness.SpeedThroughWaterStaleAfter);
        data.Apply(Sog, 2.0);
        data.RefreshFreshness();

        await Assert.That(BoatSpeed.For(data, smoothedLog: 3.0, smoothedSog: 2.0))
            .IsEqualTo(new BoatSpeed(null, InstrumentChannel.SpeedThroughWater));
    }

    /// <summary>The server's cached value after a connect tells that the boat has
    /// a log, not that it works.</summary>
    [Test]
    public async Task ALogNotYetConfirmed_GivesNoSpeed_NotSog()
    {
        var (data, _) = Boat();
        data.BeginSubscription();
        data.Apply(Log, 3.0, TestClock.FixedUtcNow.Ticks, "log");
        data.Apply(Sog, 2.0);

        await Assert.That(BoatSpeed.For(data)).IsEqualTo(new BoatSpeed(null, InstrumentChannel.SpeedThroughWater));
    }
}
