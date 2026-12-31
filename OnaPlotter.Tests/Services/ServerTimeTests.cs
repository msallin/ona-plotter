using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests.Services;

/// <summary>
/// Which times <see cref="ServerTime"/> takes the server's clock to have shown
/// twice, and where a timestamp starts to read as ahead.
/// </summary>
public class ServerTimeTests
{
    private static readonly DateTime T0 = TestClock.FixedUtcNow;
    private readonly SleepingTimeProvider _clock = new();
    private readonly ServerTime _server;

    public ServerTimeTests() => _server = new ServerTime(_clock);

    private bool Twice(DateTime serverUtc) => _server.WasShownTwice(serverUtc.Ticks);

    [Test]
    [Arguments(0, false)]
    [Arguments(1, true)]
    public async Task AClockSetBackByMoreThanTheGap_ShowsItsTimesTwice(long ticksMore, bool twice)
    {
        _server.Told(T0);
        _server.Told(T0 - Observation.ClearGap - TimeSpan.FromTicks(ticksMore));

        await Assert.That(Twice(T0)).IsEqualTo(twice);
    }

    [Test]
    public async Task TheTimesShownTwice_ReachFromWhereItWasSetToWhereItWas()
    {
        var setTo = T0.AddMinutes(-1);
        _server.Told(T0);
        _server.Told(setTo);

        await Assert.That((Twice(setTo.AddTicks(-1)), Twice(setTo), Twice(T0), Twice(T0.AddTicks(1))))
            .IsEqualTo((false, true, true, false));
    }

    [Test]
    public async Task WithTheDevicesClockSetBack_TheTimerTellsWhatTheServerWouldShow()
    {
        _server.Told(T0);
        _clock.Advance(TimeSpan.FromSeconds(60));
        _clock.Sleeps(TimeSpan.FromSeconds(-60));
        _server.Told(T0.AddSeconds(30));

        await Assert.That(Twice(T0.AddSeconds(45))).IsTrue();
    }

    [Test]
    public async Task AfterASleep_TheDevicesClockTellsWhatTheServerWouldShow()
    {
        // The server is an hour behind the device.
        var told = T0.AddHours(-1);
        _server.Told(told);
        _clock.Sleeps(TimeSpan.FromSeconds(600));
        _server.Told(told.AddSeconds(300));

        await Assert.That((Twice(told.AddSeconds(500)), Twice(told.AddSeconds(700)))).IsEqualTo((true, false));
    }

    [Test]
    [Arguments(0, ObservationKind.Live)]
    [Arguments(1, ObservationKind.Ahead)]
    public async Task ATimestampFurtherAheadThanTheGap_ReadsAsTheFuture(long ticksMore, ObservationKind kind)
    {
        _server.Told(T0);
        _clock.Advance(ServerTime.ReplayTime);

        var seen = _server.Place(T0 + ServerTime.ReplayTime + Observation.ClearGap + TimeSpan.FromTicks(ticksMore));

        await Assert.That(seen.Kind).IsEqualTo(kind);
    }
}
