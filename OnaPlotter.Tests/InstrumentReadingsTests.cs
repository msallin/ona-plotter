using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// What <see cref="InstrumentReadings"/> remembers per channel and source:
/// which reading refreshes, who gets the grace before "lost", and that what
/// happens to one channel leaves the others alone. What the channels do in
/// the app is in <see cref="InstrumentFreshnessTests"/>.
/// </summary>
public class InstrumentReadingsTests
{
    private const InstrumentChannel Sog = InstrumentChannel.SpeedOverGround;
    private const InstrumentChannel Heading = InstrumentChannel.HeadingTrue;
    private const InstrumentChannel Pilot = InstrumentChannel.AutopilotState;

    private static readonly TimeSpan PastLost = InstrumentFreshness.LostAfter + TimeSpan.FromSeconds(1);

    private sealed class Rig
    {
        public Rig() => Readings = new InstrumentReadings(Clock);

        public FakeTimeProvider Clock { get; } = TestClock.New();
        public InstrumentReadings Readings { get; }

        public ReadingKind Say(InstrumentChannel channel, long stamp = 0, string source = "a", double value = 1) =>
            Readings.Record(channel, value, stamp, source);

        public void Wait(TimeSpan time)
        {
            Clock.Advance(time);
            Readings.Refresh(ClockMoment.Now(Clock));
        }
    }

    [Test]
    public async Task AStampOlderByTheStaleTime_IsLate_AndOneStillOlderIsAClockSetBack()
    {
        var rig = new Rig();
        long stale = InstrumentFreshness.StaleAfter(Sog).Ticks;
        rig.Say(Sog, 10 * stale);
        // A live value keeps its place against any cached one.
        rig.Wait(InstrumentFreshness.StaleAfter(Sog));

        await Assert.That(rig.Say(Sog, 9 * stale)).IsEqualTo(ReadingKind.Ignored);
        await Assert.That(rig.Say(Sog, 9 * stale - 1)).IsEqualTo(ReadingKind.Provisional);
    }

    [Test]
    public async Task ASensorLostAtTheSubscribe_StaysLost_WhateverTheOthersSend()
    {
        var rig = new Rig();
        rig.Say(Heading, 1);
        rig.Wait(PastLost);
        rig.Readings.BeginSubscription();

        await Assert.That(rig.Say(Sog, 1)).IsEqualTo(ReadingKind.Provisional);
        rig.Say(Sog, 2);
        rig.Say(Heading, 1);

        await Assert.That(rig.Readings.IsLost(Heading)).IsTrue();
    }

    [Test]
    public async Task ASensorNotYetLostAtTheSubscribe_GetsItsGrace_ThoughAnotherWentLive()
    {
        var rig = new Rig();
        rig.Say(Heading, 1);
        rig.Wait(InstrumentFreshness.LostAfter - TimeSpan.FromSeconds(1));
        rig.Readings.BeginSubscription();
        rig.Say(Sog, 1);
        rig.Say(Sog, 2);
        rig.Wait(TimeSpan.FromSeconds(2));

        rig.Say(Heading, 1);

        await Assert.That(rig.Readings.IsLost(Heading)).IsFalse();
    }

    [Test]
    public async Task ACachedReadingOfOne_LeavesAnotherItsGraceAfterTheNextSleep()
    {
        var clock = new SplitClock();
        var readings = new InstrumentReadings(clock);
        void Sleep()
        {
            clock.Wall += TimeSpan.FromMinutes(10);
            clock.Monotonic += TimeSpan.FromSeconds(10);
            readings.Resume();
        }
        readings.Record(Sog, 1, 0, "a");
        readings.Record(Heading, 1, 0, "a");
        Sleep();
        readings.Record(Sog, 2, 0, "a");
        readings.Record(Heading, 2, 0, "a");
        readings.BeginSubscription();
        readings.Record(Sog, 3, 1, "a");

        Sleep();

        await Assert.That(readings.IsLost(Heading)).IsFalse();
    }

    [Test]
    public async Task AForgottenChannel_LeavesEveryOtherAsItWas()
    {
        var rig = new Rig();
        const InstrumentChannel cached = InstrumentChannel.WindSpeedTrue;
        rig.Readings.BeginSubscription();
        rig.Say(cached, 1);
        rig.Say(Heading, 0);
        rig.Readings.Report(Pilot, 1, 0, "pilot");
        rig.Say(InstrumentChannel.DepthBelowKeel, 0);

        rig.Readings.Forget(InstrumentChannel.DepthBelowKeel);

        await Assert.That(rig.Readings.IsConfirmed(cached)).IsFalse();
        await Assert.That(rig.Readings.IsWithdrawn(Heading)).IsFalse();
        await Assert.That(rig.Readings.IsStale(Heading)).IsFalse();
        await Assert.That(rig.Readings.LostMask).IsEqualTo(0);
        await Assert.That(rig.Readings.IsLastReported(Heading)).IsFalse();
        rig.Wait(TimeSpan.FromSeconds(1));
        await Assert.That(rig.Readings.IsLive(Heading)).IsTrue();
        // The pilot only ever said it once: its silence tells nothing.
        rig.Wait(TimeSpan.FromMinutes(1));
        await Assert.That(rig.Readings.IsLastReported(Pilot)).IsTrue();
        await Assert.That(rig.Readings.IsLastReported(Heading)).IsFalse();
    }

    [Test]
    public async Task AForgottenChannel_ChangesNobodyElsesGrace()
    {
        var rig = new Rig();
        const InstrumentChannel lost = InstrumentChannel.WindSpeedTrue;
        const InstrumentChannel forgotten = InstrumentChannel.DepthBelowKeel;
        rig.Say(lost, 1);
        rig.Wait(TimeSpan.FromSeconds(2));
        rig.Say(Heading, 1);
        rig.Wait(InstrumentFreshness.LostAfter - TimeSpan.FromSeconds(1));
        rig.Readings.BeginSubscription();

        rig.Readings.Forget(forgotten);
        rig.Wait(TimeSpan.FromSeconds(2));
        rig.Say(lost, 1);
        rig.Say(Heading, 1);

        await Assert.That(rig.Readings.IsLost(lost)).IsTrue();
        await Assert.That(rig.Readings.IsLost(Heading)).IsFalse();
    }

    [Test]
    public async Task AForgottenChannel_LeavesAnotherItsGraceAfterASleep()
    {
        var clock = new SplitClock();
        var readings = new InstrumentReadings(clock);
        readings.Record(Heading, 1, 0, "a");
        readings.Record(Sog, 1, 0, "a");

        readings.Forget(Sog);
        readings.Refresh(ClockMoment.Now(clock));
        clock.Wall += TimeSpan.FromMinutes(10);
        readings.Resume();

        await Assert.That(readings.IsLost(Heading)).IsFalse();
    }

    [Test]
    public async Task AForgottenChannel_TakesTheSameReadingAgain()
    {
        var rig = new Rig();
        rig.Say(Sog, 5);
        await Assert.That(rig.Say(Sog, 5)).IsEqualTo(ReadingKind.Ignored);

        rig.Readings.Forget(Sog);

        await Assert.That(rig.Say(Sog, 5)).IsEqualTo(ReadingKind.Live);
    }

    [Test]
    public async Task AWithdrawal_TellsWhetherSomethingWent()
    {
        var rig = new Rig();
        rig.Say(Sog);
        rig.Readings.Report(Pilot, 1, 0, "pilot");

        await Assert.That(rig.Readings.Withdraw(Sog, "another")).IsFalse();
        await Assert.That(rig.Readings.Withdraw(Sog, "a")).IsTrue();

        rig.Wait(TimeSpan.FromMinutes(1));
        await Assert.That(rig.Readings.Withdraw(Pilot, "another")).IsFalse();
        await Assert.That(rig.Readings.Withdraw(Pilot, "pilot")).IsTrue();
    }

    [Test]
    public async Task ALiveReportOfAnotherSource_TakesOver()
    {
        var rig = new Rig();
        rig.Readings.Report(Pilot, 1, 10, "old");

        await Assert.That(rig.Readings.Report(Pilot, 2, 5, "new")).IsTrue();

        await Assert.That(rig.Readings.Live(Pilot)).IsEqualTo(2.0);
    }

    [Test]
    [Arguments(10L, false)]
    [Arguments(11L, true)]
    public async Task ACachedWordOfAnotherSource_CountsOnlyWhenNewerThanTheOneHeld(long stamp, bool counts)
    {
        var rig = new Rig();
        rig.Readings.Report(Pilot, 1, 10, "old");
        rig.Wait(TimeSpan.FromMinutes(1));
        rig.Readings.BeginSubscription();

        await Assert.That(rig.Readings.Report(Pilot, 2, stamp, "new")).IsEqualTo(counts);
    }

    [Test]
    public async Task OnceTheWordIsTakenBack_AnOlderOneOfAnotherSourceCounts()
    {
        var rig = new Rig();
        rig.Readings.Report(Pilot, 1, 10, "old");
        rig.Readings.Withdraw(Pilot, "old");
        rig.Readings.BeginSubscription();

        await Assert.That(rig.Readings.Report(Pilot, 2, 5, "new")).IsTrue();
    }
}
