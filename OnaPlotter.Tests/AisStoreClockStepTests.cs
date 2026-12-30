using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// The age of targets once the server's clock was set and it replays, on a
/// new connection, what it stamped by the old one.
/// </summary>
public class AisStoreClockStepTests
{
    private const string Ship = "vessels.urn:mrn:imo:mmsi:222222222";
    private const string Blip = "radar.1.7";

    private static FakeSettings TenMinutes() => new() { AisRemoveMinutes = 10 };

    private sealed class Rig
    {
        private TimeSpan _server;

        public Rig()
        {
            Store = TestAis.Store(Clock, TenMinutes());
            Connects();
        }

        public FakeTimeProvider Clock { get; } = new(TestClock.FixedUtcNow);
        public AisStore Store { get; }
        public DateTime Now => Clock.GetUtcNow().UtcDateTime;

        /// <summary>What the server's clock shows.</summary>
        public DateTime ServerNow => Now + _server;

        public void Connects() => Store.ObserveServerTime(ServerNow);

        /// <summary>The server's clock is set, and the link made again.</summary>
        public void ServerSteps(double minutes)
        {
            _server += TimeSpan.FromMinutes(minutes);
            Connects();
        }

        public void At(double latitude, DateTime stamp, string context = Ship) =>
            Store.Apply(context, context == Blip ? "position" : SkPaths.Navigation.Position,
                Json($$"""{"latitude":{{latitude}},"longitude":11}"""), stamp);

        public AisVessel? Target => Store.GetVessels().SingleOrDefault();

        public TimeSpan? FixAge => Now - Target?.PositionUpdatedUtc;

        public static JsonElement Json(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
    }

    [Test]
    [Arguments(-10)]
    [Arguments(-3)]
    public async Task AReplayAfterAStepBack_LeavesASilentTargetItsAge(int minutes)
    {
        var rig = new Rig();
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        var heard = rig.ServerNow;
        rig.At(54.1, heard);
        rig.Store.Apply(Ship, SkPaths.Navigation.SpeedOverGround, 3.0, heard);
        rig.Clock.Advance(TimeSpan.FromMinutes(4));

        rig.ServerSteps(minutes);
        // A second receiver heard the same one earlier.
        rig.At(54.0, heard.AddSeconds(-30));
        rig.Store.Apply(Ship, "name", "ALMA", heard);
        rig.Store.Apply(Ship, SkPaths.Navigation.SpeedOverGround, 3.0, heard);
        rig.At(54.1, heard);

        await Assert.That(rig.FixAge).IsEqualTo(TimeSpan.FromMinutes(4));
        await Assert.That(rig.Now - rig.Target!.LastAisSeen).IsEqualTo(TimeSpan.FromMinutes(4));
        await Assert.That(rig.Target.Latitude).IsEqualTo(54.1);
        await Assert.That(rig.Target.Name).IsEqualTo("ALMA");
    }

    [Test]
    public async Task ItsNextReport_HasALowerStamp_AndCounts()
    {
        var rig = new Rig();
        rig.At(54.1, rig.ServerNow);
        rig.ServerSteps(-10);
        rig.Clock.Advance(TimeSpan.FromSeconds(3));
        rig.At(54.2, rig.ServerNow);

        await Assert.That(rig.Target!.Latitude).IsEqualTo(54.2);
        await Assert.That(rig.FixAge).IsEqualTo(TimeSpan.Zero);
        await Assert.That(rig.Target.LastAisSeen).IsEqualTo(rig.Now);
    }

    [Test]
    public async Task ATargetFirstHeardOfInTheReplay_HasNoAge_UntilItsNextReport()
    {
        var rig = new Rig();
        var before = rig.ServerNow;
        rig.ServerSteps(-10);
        await Assert.That(rig.Store.ShouldSeed(Ship, before)).IsFalse();

        rig.At(54.1, before);
        await Assert.That(rig.Target!.Latitude).IsEqualTo(54.1);
        await Assert.That(rig.Target.PositionUpdatedUtc).IsEqualTo(DateTime.MinValue);
        await Assert.That(rig.Target.LastAisSeen).IsEqualTo(DateTime.MinValue);

        rig.Clock.Advance(TimeSpan.FromSeconds(3));
        rig.At(54.2, rig.ServerNow);
        await Assert.That(rig.FixAge).IsEqualTo(TimeSpan.Zero);
        await Assert.That(rig.Target.LastAisSeen).IsEqualTo(rig.Now);
    }

    [Test]
    public async Task ASenderWhoseOwnClockIsAhead_CountsAsNow_WhenItsStampAdvances()
    {
        var rig = new Rig();
        rig.Clock.Advance(ServerTime.ReplayTime);
        var ahead = rig.ServerNow.AddMinutes(2);
        rig.At(54.1, ahead);
        await Assert.That(rig.Target!.PositionUpdatedUtc).IsEqualTo(DateTime.MinValue);

        rig.At(54.2, ahead.AddSeconds(3));
        await Assert.That(rig.FixAge).IsEqualTo(TimeSpan.Zero);
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        rig.At(54.2, ahead.AddSeconds(3));
        await Assert.That(rig.FixAge).IsEqualTo(TimeSpan.FromSeconds(30));
        await Assert.That(rig.Now - rig.Target.LastAisSeen).IsEqualTo(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task ATargetFirstHeardBetweenAStepForwardAndTheHello_GetsItsAgeWithTheHello()
    {
        var rig = new Rig();
        rig.Clock.Advance(ServerTime.ReplayTime);
        var heard = rig.ServerNow.AddMinutes(10);
        rig.At(54.1, heard);
        await Assert.That(rig.Target!.PositionUpdatedUtc).IsEqualTo(DateTime.MinValue);

        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        rig.ServerSteps(10);
        rig.At(54.1, heard);

        await Assert.That(rig.FixAge).IsEqualTo(TimeSpan.FromSeconds(5));
        await Assert.That(rig.Now - rig.Target.LastAisSeen).IsEqualTo(TimeSpan.FromSeconds(5));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WhatWasHeardWhileTheLinkWasDown_StaysIgnored_WheneverItComesAgain(bool reportsSince)
    {
        var rig = new Rig();
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.At(54.1, rig.ServerNow);
        var last = rig.ServerNow.AddSeconds(30);
        rig.Clock.Advance(TimeSpan.FromMinutes(2));
        rig.ServerSteps(-10);
        rig.At(54.2, last);
        if (reportsSince) rig.At(54.3, rig.ServerNow);
        var known = rig.Target!.PositionUpdatedUtc;
        var at = rig.Target.Latitude;

        rig.Clock.Advance(ServerTime.ReplayTime);
        rig.At(54.2, last);

        await Assert.That(rig.Target.PositionUpdatedUtc).IsEqualTo(known);
        await Assert.That(rig.Target.Latitude).IsEqualTo(at);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OnceTheServersClockShowsAnOldStampAgain_TheCacheStillTellsNoAge(bool wasHeld)
    {
        var rig = new Rig();
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        if (wasHeld) rig.At(54.1, rig.ServerNow);
        var last = rig.ServerNow.AddSeconds(30);
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.ServerSteps(-3);
        rig.At(54.2, last);
        var known = rig.Target!.PositionUpdatedUtc;
        var evidence = rig.Target.LastAisSeen;

        rig.Clock.Advance(TimeSpan.FromMinutes(4));
        var fix = Rig.Json("""{"latitude":54.2,"longitude":11}""");
        rig.Store.Apply(Ship, SkPaths.Navigation.Position, fix, last, cached: true);
        await Assert.That(rig.Store.ShouldSeed("vessels.other", last)).IsFalse();
        rig.Connects();
        rig.At(54.2, last);

        await Assert.That(rig.Target.PositionUpdatedUtc).IsEqualTo(known);
        await Assert.That(rig.Target.LastAisSeen).IsEqualTo(evidence);
        await Assert.That(rig.Target.Latitude).IsEqualTo(wasHeld ? 54.1 : 54.2);
    }

    [Test]
    public async Task ATargetSilentForLongerThanTheRemoveWindow_IsNotBroughtBackByAReplay()
    {
        var rig = new Rig();
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        var last = rig.ServerNow;
        rig.ServerSteps(-10);
        rig.Clock.Advance(TimeSpan.FromMinutes(40));

        rig.Connects();
        rig.At(54.1, last);

        await Assert.That(rig.Target).IsNull();
    }

    [Test]
    public async Task AStepBackWhileTheDeviceSlept_IsKnownToo()
    {
        var clock = new SleepingTimeProvider();
        var store = TestAis.Store(clock, TenMinutes());
        var server = clock.GetUtcNow().UtcDateTime;
        store.ObserveServerTime(server);
        var fix = Rig.Json("""{"latitude":54.1,"longitude":11}""");

        clock.Sleeps(TimeSpan.FromMinutes(60));
        store.ObserveServerTime(server.AddMinutes(50));
        clock.Advance(TimeSpan.FromMinutes(6));
        store.Apply(Ship, SkPaths.Navigation.Position, fix, server.AddMinutes(55), cached: true);

        await Assert.That(store.GetVessels().Single().PositionUpdatedUtc).IsEqualTo(DateTime.MinValue);
    }

    [Test]
    public async Task ADeviceClockSetBack_LeavesNoFixInTheFuture_AfterTheReplay()
    {
        var clock = new SleepingTimeProvider();
        var store = TestAis.Store(clock, TenMinutes());
        var server = clock.GetUtcNow().UtcDateTime;
        store.ObserveServerTime(server);
        var fix = Rig.Json("""{"latitude":54.1,"longitude":11}""");
        store.Apply(Ship, SkPaths.Navigation.Position, fix, server);

        clock.Sleeps(TimeSpan.FromMinutes(-10));
        store.ObserveServerTime(server.AddMinutes(1));
        store.Apply(Ship, SkPaths.Navigation.Position, fix, server);

        var age = clock.GetUtcNow().UtcDateTime - store.GetVessels().Single().PositionUpdatedUtc;
        await Assert.That(age).IsEqualTo(TimeSpan.FromMinutes(1));
    }

    // The link stays up, so no hello tells the new offset.
    [Test]
    public async Task WhenTheDevicesClockIsSetBack_ASilentTargetAges_AndALiveOneGoesOn()
    {
        const string silent = "vessels.urn:mrn:imo:mmsi:333333333";
        var clock = new SleepingTimeProvider();
        var store = TestAis.Store(clock, TenMinutes());
        var server = clock.GetUtcNow().UtcDateTime;
        store.ObserveServerTime(server);
        AisVessel? Find(string context) => store.GetVessels().SingleOrDefault(v => v.Context == context);
        void Report(string context, double latitude) =>
            store.Apply(context, SkPaths.Navigation.Position, Rig.Json($$"""{"latitude":{{latitude}},"longitude":11}"""), server);
        Report(silent, 54.0);
        Report(Ship, 54.0);
        store.Apply(silent, SkPaths.Navigation.ClosestApproach, Rig.Json("""{"distance":100,"timeTo":60}"""), server);
        store.GetVessels();

        clock.Sleeps(TimeSpan.FromHours(-1));
        var now = clock.GetUtcNow().UtcDateTime;
        await Assert.That(Find(silent)!.PositionUpdatedUtc).IsEqualTo(now);
        await Assert.That(Find(silent)!.LastAisSeen).IsEqualTo(now);
        await Assert.That(Find(silent)!.ServerCpaUpdatedUtc).IsEqualTo(now);

        for (int minute = 1; minute <= 13; minute++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            server = server.AddMinutes(1);
            Report(Ship, 54 + minute * 0.01);
            await Assert.That(Find(Ship)!.Latitude).IsEqualTo(54 + minute * 0.01);
            await Assert.That(Find(Ship)!.LastAisSeen).IsEqualTo(clock.GetUtcNow().UtcDateTime);
        }
        await Assert.That(Find(silent)).IsNull();
    }

    // Plugins publish for it, and its transponder was never heard.
    [Test]
    public async Task WhenTheDevicesClockIsSetBack_ATargetWithoutAisEvidenceGoesToo()
    {
        var clock = new SleepingTimeProvider();
        var store = TestAis.Store(clock, TenMinutes());
        store.Apply(Ship, "sensors.ais.fromBow", 3.0);
        store.GetVessels();

        clock.Sleeps(TimeSpan.FromHours(-1));
        store.GetVessels();
        clock.Advance(TimeSpan.FromMinutes(13));
        store.GetVessels();

        await Assert.That(store.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(1)]
    [Arguments(-590)]
    public async Task ARadarTargetGivenUp_StaysGone_UntilTheRadarFindsItAgain(int lostAfter)
    {
        var rig = new Rig();
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        var seen = rig.ServerNow;
        rig.At(54.1, seen, Blip);
        rig.Store.RemoveContext(Blip, seen.AddSeconds(lostAfter));
        rig.Clock.Advance(TimeSpan.FromSeconds(5));

        rig.ServerSteps(-10);
        rig.At(54.1, seen, Blip);
        await Assert.That(rig.Target).IsNull();

        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        rig.At(54.2, rig.ServerNow, Blip);
        await Assert.That(rig.Target?.Latitude).IsEqualTo(54.2);
    }

    [Test]
    [Arguments(5, false)]
    [Arguments(13, true)]
    public async Task ARadarTargetFoundWhileTheLinkWasDown_AfterAStepBack_IsShownOnceItsLossIsPastTheRemoveWindow(
        int minutesLost, bool isShown)
    {
        // Its timestamp reads older than the loss, and may be from before it.
        var rig = new Rig();
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Store.RemoveContext(Blip, rig.ServerNow);
        rig.Store.GetVessels();
        rig.ServerSteps(-30);
        rig.Clock.Advance(TimeSpan.FromMinutes(minutesLost));
        rig.Store.GetVessels();
        var found = rig.ServerNow;
        rig.Clock.Advance(TimeSpan.FromSeconds(5));

        rig.Connects();
        rig.At(54.2, found, Blip);

        await Assert.That(rig.Target is not null).IsEqualTo(isShown);
    }

    [Test]
    [Arguments(-1, true)]
    [Arguments(1, false)]
    // By the new clock, 5 s before the hello.
    [Arguments(-600, false)]
    public async Task AReplayedLossOfARadarTarget_Counts_WhenItIsNewerThanItsData(int secondsAfter, bool stays)
    {
        var rig = new Rig();
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        var seen = rig.ServerNow;
        rig.At(54.1, seen, Blip);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));

        rig.ServerSteps(-10);
        rig.Store.RemoveContext(Blip, seen.AddSeconds(secondsAfter));

        await Assert.That(rig.Target is not null).IsEqualTo(stays);
    }

    [Test]
    [Arguments(-5, 11, false, true)]
    [Arguments(-600, 11, false, false)]
    [Arguments(-600, 1, false, false)]
    [Arguments(-600, 11, true, true)]
    public async Task ALossThatReadsOlderThanTheTarget_IsLate_OrFromAClockSetBack(
        int seconds, int minutesConnected, bool replayed, bool stays)
    {
        var rig = new Rig();
        rig.Clock.Advance(TimeSpan.FromMinutes(minutesConnected));
        rig.At(54.1, rig.ServerNow, Blip);
        if (replayed) rig.Connects();
        rig.Store.RemoveContext(Blip, rig.ServerNow.AddSeconds(seconds));

        await Assert.That(rig.Target is not null).IsEqualTo(stays);
    }

    [Test]
    public async Task AReplayedCollisionAlert_IsNotCurrent_AndTellsNoRefreshRate()
    {
        var rig = new Rig();
        var approach = Rig.Json("""{"distance":100,"timeTo":60}""");
        var before = rig.ServerNow;
        rig.At(54.1, before);
        rig.Store.ClearServerCollisionData();
        rig.ServerSteps(-10);

        rig.Store.Apply(Ship, SkPaths.Navigation.ClosestApproach, approach, before);
        await Assert.That(rig.Target!.ServerCpaUpdatedUtc).IsEqualTo(DateTime.MinValue);

        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        rig.Store.Apply(Ship, SkPaths.Navigation.ClosestApproach, approach, rig.ServerNow);
        await Assert.That(rig.Target.ServerCpaUpdatedUtc).IsEqualTo(rig.Now);
        await Assert.That(rig.Target.ServerCpaRefreshGap).IsNull();
    }
}
