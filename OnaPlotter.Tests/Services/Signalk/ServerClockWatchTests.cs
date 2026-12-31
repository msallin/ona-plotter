using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests.Services.Signalk;

/// <summary>
/// When <see cref="ServerClockWatch"/> takes a jump in the age of a source's
/// data for a clock that was set. The sources send an update a second.
/// </summary>
public class ServerClockWatchTests
{
    private sealed class Rig
    {
        private readonly SleepingTimeProvider _clock = new();

        public Rig()
        {
            Watch = new ServerClockWatch(_clock, () => Told++);
            Watch.Measured(TimeSpan.Zero);
        }

        public ServerClockWatch Watch { get; }
        public int Told { get; private set; }

        /// <summary>For <paramref name="count"/> seconds each of
        /// <paramref name="feeds"/> sends data so old (in seconds, by the
        /// server time last told).</summary>
        public void Seconds(int count, params (string? Source, double Age)[] feeds)
        {
            for (int i = 0; i < count; i++)
            {
                foreach (var (source, age) in feeds) Watch.Saw(source, TimeSpan.FromSeconds(age));
                Passes(1);
            }
        }

        public void Passes(double seconds) => _clock.Advance(TimeSpan.FromSeconds(seconds));

        /// <summary>The monotonic clock stands still.</summary>
        public void Sleeps(double seconds) => _clock.Sleeps(TimeSpan.FromSeconds(seconds));
    }

    [Test]
    [Arguments(600)]
    [Arguments(-600)]
    public async Task AClockSet_IsToldOnce_AfterAWhileWithoutDataOnTime(double age)
    {
        var rig = new Rig();
        rig.Seconds(3, ("n2k", 0.2), ("nmea", 0.3));
        rig.Seconds(5, ("n2k", age), ("nmea", age));
        await Assert.That(rig.Told).IsEqualTo(0);
        rig.Seconds(60, ("n2k", age), ("nmea", age));
        await Assert.That(rig.Told).IsEqualTo(1);
    }

    [Test]
    public async Task AGpsWithItsOwnClock_DoesNotHideTheStep()
    {
        var rig = new Rig();
        rig.Seconds(3, ("gps", 0.2), ("n2k", 0.2));
        rig.Seconds(6, ("gps", 0.2), ("n2k", 600));
        await Assert.That(rig.Told).IsEqualTo(1);
    }

    [Test]
    public async Task ASecondStep_IsToldToo_OnceAHelloConfirmedTheFirst()
    {
        var rig = new Rig();
        rig.Seconds(1, ("n2k", 0.2));
        rig.Seconds(6, ("n2k", 600));
        rig.Watch.Measured(TimeSpan.FromSeconds(600));
        rig.Seconds(1, ("n2k", 0.2));
        rig.Seconds(6, ("n2k", -600));
        await Assert.That(rig.Told).IsEqualTo(2);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ASourceThatWasWrong_IsNotBelievedAgain_ButOthersAre(bool theHelloHasTheTime)
    {
        // A receiver whose own clock comes and goes.
        var rig = new Rig();
        rig.Seconds(1, ("gps", 0.2), ("n2k", 0.2));
        for (int i = 0; i < 3; i++)
        {
            rig.Seconds(6, ("gps", 600), ("n2k", 0.2));
            if (theHelloHasTheTime) rig.Watch.Measured(TimeSpan.FromSeconds(0.1));
            rig.Seconds(1, ("gps", 0.2), ("n2k", 0.2));
        }
        await Assert.That(rig.Told).IsEqualTo(1);

        rig.Seconds(6, ("gps", 600), ("n2k", 600));
        await Assert.That(rig.Told).IsEqualTo(2);
    }

    [Test]
    [Arguments(595, 1)]
    [Arguments(601, 2)]
    public async Task ASourceThatWasWrong_IsBelievedAgain_OnceItWasOnTimeForLong(int onTimeFor, int told)
    {
        // The only one on board: later steps would be missed.
        var rig = new Rig();
        rig.Seconds(1, ("gps", 0.2));
        rig.Seconds(6, ("gps", 600));
        rig.Watch.Measured(TimeSpan.Zero);
        rig.Seconds(onTimeFor, ("gps", 0.2));
        rig.Seconds(6, ("gps", -600));
        await Assert.That(rig.Told).IsEqualTo(told);
    }

    [Test]
    public async Task OnceASourceIsBelievedAgain_DataOffTimeIsToldAgain()
    {
        var rig = new Rig();
        rig.Seconds(6, ("log", 600));
        rig.Watch.Measured(TimeSpan.Zero);
        rig.Seconds(601, ("log", 0.2));
        rig.Seconds(6, ("another", 600));
        await Assert.That(rig.Told).IsEqualTo(2);
    }

    [Test]
    public async Task TwoDevicesUnderOneName_AreNotTheClock()
    {
        var rig = new Rig();
        rig.Seconds(60, ("n2k", 0.2), ("n2k", 600));
        await Assert.That(rig.Told).IsEqualTo(0);
    }

    [Test]
    [Arguments(600)]
    [Arguments(-600)]
    public async Task NoDataOnTimeAtAll_IsTold(double age)
    {
        // The clock was set before the first data, or the hello was late.
        var rig = new Rig();
        rig.Seconds(5, ("n2k", age), (null, age));
        await Assert.That(rig.Told).IsEqualTo(0);
        rig.Seconds(1, ("n2k", age), (null, age));
        await Assert.That(rig.Told).IsEqualTo(1);

        rig.Watch.Measured(TimeSpan.FromSeconds(age));
        rig.Seconds(60, ("n2k", 0.2), (null, 0.2));
        await Assert.That(rig.Told).IsEqualTo(1);
    }

    [Test]
    public async Task ALogPlayedBack_IsToldOnce_WhateverIsHeardLater()
    {
        var rig = new Rig();
        rig.Seconds(10, ("log", 86_400), ("ahead", -3600));
        rig.Watch.Measured(TimeSpan.Zero);
        rig.Seconds(60, ("log", 86_400), ("ahead", -3600), ("another", 86_400));
        await Assert.That(rig.Told).IsEqualTo(1);
    }

    [Test]
    public async Task DataThatNeverWasOnTime_TellsNothing_WhileOtherDataIs()
    {
        var rig = new Rig();
        rig.Seconds(60, ("log", 86_400), ("n2k", 0.2));
        await Assert.That(rig.Told).IsEqualTo(0);
    }

    [Test]
    public async Task ASlowSource_TellsAStepShorterThanItsPeriod_ByItsNextUpdate()
    {
        var rig = new Rig();
        foreach (double age in new[] { 0.2, 30, 30 })
        {
            await Assert.That(rig.Told).IsEqualTo(0);
            rig.Seconds(1, ("slow", age));
            rig.Passes(59);
        }
        await Assert.That(rig.Told).IsEqualTo(1);
    }

    [Test]
    [Arguments(9.9, 0)]
    [Arguments(10.0, 1)]
    [Arguments(-9.9, 0)]
    [Arguments(-10.0, 1)]
    public async Task AStepUnderTenSeconds_IsNotTold(double age, int told)
    {
        var rig = new Rig();
        rig.Seconds(1, ("n2k", 0));
        rig.Seconds(6, ("n2k", age));
        await Assert.That(rig.Told).IsEqualTo(told);
    }

    [Test]
    public async Task WhatWaitedThroughASleep_IsNotTheClock()
    {
        var rig = new Rig();
        rig.Seconds(3, ("n2k", 0.2));
        rig.Sleeps(600);
        rig.Seconds(4, ("n2k", 600));
        rig.Seconds(60, ("n2k", 0.2));
        await Assert.That(rig.Told).IsEqualTo(0);
    }

    [Test]
    public async Task AHelloThatTellsAnotherTime_HasEveryoneBelievedAgain()
    {
        var rig = new Rig();
        rig.Seconds(1, ("gps", 0.2));
        rig.Seconds(6, ("gps", 600));
        rig.Watch.Measured(ServerClockWatch.OnTimeWithin);
        rig.Seconds(1, ("gps", 0.2));
        rig.Seconds(6, ("gps", 600));
        await Assert.That(rig.Told).IsEqualTo(2);
    }

    [Test]
    public async Task AHelloThatTellsAnotherTime_LetsDataOffTimeBeToldAgain()
    {
        var rig = new Rig();
        rig.Seconds(6, ("log", 600));
        rig.Watch.Measured(TimeSpan.FromSeconds(600));
        rig.Seconds(6, ("log", -600));
        await Assert.That(rig.Told).IsEqualTo(2);
    }

    [Test]
    public async Task AHelloThatTellsTheSame_StartsTheSourcesThatWereRightAfresh()
    {
        var rig = new Rig();
        rig.Seconds(1, ("gps", 0.2), ("n2k", 0.2));
        rig.Watch.Measured(TimeSpan.Zero);
        rig.Seconds(6, ("gps", 600), ("n2k", 0.2));
        await Assert.That(rig.Told).IsEqualTo(0);
    }

    [Test]
    public async Task ASourceOnTimeWhenAnotherWasTold_StartsAfreshToo()
    {
        var rig = new Rig();
        rig.Seconds(1, ("gps", 0.2), ("n2k", 0.2), ("log", 0.2));
        // The GPS last: the others sent nothing since it was told.
        rig.Seconds(6, ("n2k", 0.2), ("log", 0.2), ("gps", 600));
        rig.Seconds(6, ("n2k", 600), ("log", 0.2));
        await Assert.That(rig.Told).IsEqualTo(1);
    }

    [Test]
    public async Task DataWithoutASourceAndOfAnEmptyOne_AreOfOneSource()
    {
        var rig = new Rig();
        rig.Seconds(1, (null, 0.2), ("n2k", 0.2));
        rig.Seconds(6, ("", 600), ("n2k", 0.2));
        await Assert.That(rig.Told).IsEqualTo(1);
    }

    [Test]
    [Arguments(11, 0)]
    [Arguments(11.001, 1)]
    public async Task DataAsOldAsTheLinkHeldItBack_HasNotJumped(double age, int told)
    {
        // A second after the last on time, so that second and the margin.
        var rig = new Rig();
        rig.Seconds(1, ("n2k", 0), ("other", 0));
        rig.Seconds(6, ("n2k", age), ("other", 0));
        await Assert.That(rig.Told).IsEqualTo(told);
    }

    [Test]
    public async Task DataOnTimeAtTheSameInstant_StillSpeaksForTheHello()
    {
        var rig = new Rig();
        rig.Seconds(1, ("log", 600), ("n2k", 0.2));
        rig.Seconds(5, ("log", 600));
        await Assert.That(rig.Told).IsEqualTo(0);
    }
}
