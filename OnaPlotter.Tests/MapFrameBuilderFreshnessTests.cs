using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// What the chart draws when an instrument dies: nothing built from a
/// dead reading, and everything back on the first frame after a fresh
/// one.
/// </summary>
public class MapFrameBuilderFreshnessTests
{
    private sealed class Boat
    {
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(TestClock.FixedUtcNow));
        public NavigationData Nav { get; }
        public MapFrameBuilder Builder { get; }

        public Boat()
        {
            Nav = new NavigationData(Clock);
            Builder = new MapFrameBuilder
            {
                LaylinesVisible = true, LaylinePushEveryNFixes = 1, TimeProvider = Clock,
            };
        }

        /// <summary>Close-hauled towards a waypoint, current running,
        /// every instrument live.</summary>
        public void AllLive()
        {
            Nav.ApplyPosition(54.0, 11.0);
            Nav.Apply("navigation.speedOverGround", 3.0);
            Nav.Apply("navigation.courseOverGroundTrue", 0.8);
            Nav.Apply("navigation.headingTrue", 0.7);
            Nav.Apply("environment.wind.directionTrue", 0.0);
            Nav.Apply("environment.wind.angleTrueWater", 0.7);
            Nav.Apply("environment.current.setTrue", 1.57);
            Nav.Apply("environment.current.drift", 0.5);
        }

        public void Age(TimeSpan by)
        {
            Clock.Advance(by);
            Nav.RefreshFreshness();
        }
    }

    [Test]
    public async Task LiveInstruments_DrawEverything()
    {
        var b = new Boat();
        b.AllLive();
        b.Nav.ApplyCourseNextPointPosition(54.1, 11.0);
        var f = b.Builder.Build(b.Nav);

        await Assert.That(f.Pos!.Value.PositionStale).IsFalse();
        await Assert.That(f.Rotation.HeadingStale).IsFalse();
        await Assert.That(f.Course).IsNotNull();
        await Assert.That(f.Current).IsNotNull();
        await Assert.That(f.ClearCurrent).IsFalse();
        await Assert.That(f.Laylines).IsNotNull();
        await Assert.That(f.ClearLaylines).IsFalse();
    }

    [Test]
    public async Task StaleFix_KeepsTheBoat_ClearsEverythingDrawnFromIt_AndRecovers()
    {
        // The GPS dies while beating to a waypoint. The boat stays at its
        // last fix, marked stale; no vector, course line, current arrow,
        // laylines or track segment is drawn from where it no longer is.
        var b = new Boat();
        b.AllLive();
        b.Nav.ApplyCourseNextPointPosition(54.1, 11.0);
        b.Builder.Build(b.Nav);

        b.Clock.Advance(InstrumentFreshness.PositionStaleAfter);
        // Wind, compass and current stay live; only the GPS went quiet.
        b.Nav.Apply("navigation.headingTrue", 0.7);
        b.Nav.Apply("environment.wind.directionTrue", 0.0);
        b.Nav.Apply("environment.wind.angleTrueWater", 0.7);
        b.Nav.Apply("environment.current.setTrue", 1.57);
        b.Nav.Apply("environment.current.drift", 0.5);
        b.Nav.RefreshFreshness();
        // Smoothed means still on hand must not stand in either.
        var stale = b.Builder.Build(b.Nav, new FrameSources(default, default, default, 0.8, null, 3.0));

        await Assert.That(stale.Pos!.Value.PositionStale).IsTrue();
        await Assert.That(stale.Pos!.Value.Lat).IsEqualTo(54.0);
        await Assert.That(stale.Pos!.Value.CogTrueRad).IsNull();
        await Assert.That(stale.Pos!.Value.Readout.Cog).IsEqualTo(Directions.Text(null));
        await Assert.That(stale.Rotation.CourseUpRad).IsNull();
        await Assert.That(stale.Rotation.PositionStale).IsTrue();
        // The live compass still turns the icon; no COG does.
        await Assert.That(stale.Pos!.Value.IconTrueRad).IsEqualTo(0.7);
        await Assert.That(stale.Pos!.Value.SogMs).IsNull();
        await Assert.That(stale.Track).IsNull();
        await Assert.That(stale.Course).IsNull();
        await Assert.That(stale.ClearCourse).IsTrue();
        await Assert.That(stale.Current).IsNull();
        await Assert.That(stale.ClearCurrent).IsTrue();
        await Assert.That(stale.Laylines).IsNull();
        await Assert.That(stale.ClearLaylines).IsTrue();

        // The next fix brings it all back on the next frame.
        b.Nav.ApplyPosition(54.001, 11.0);
        b.Nav.Apply("navigation.speedOverGround", 3.0);
        var back = b.Builder.Build(b.Nav);
        await Assert.That(back.Pos!.Value.PositionStale).IsFalse();
        await Assert.That(back.Pos!.Value.SogMs).IsEqualTo(3.0);
        await Assert.That(back.Course).IsNotNull();
        await Assert.That(back.Current).IsNotNull();
        await Assert.That(back.Laylines).IsNotNull();
    }

    [Test]
    public async Task StaleTrueWind_ClearsTheLaylines_AndRecovers()
    {
        // The masthead unit dies: laylines from the last TWD would send
        // the helm to the wrong tack.
        var b = new Boat();
        b.AllLive();
        await Assert.That(b.Builder.Build(b.Nav).Laylines).IsNotNull();

        b.Clock.Advance(InstrumentFreshness.WindStaleAfter);
        b.Nav.ApplyPosition(54.0, 11.0001);
        b.Nav.RefreshFreshness();
        var f = b.Builder.Build(b.Nav);
        await Assert.That(f.Laylines).IsNull();
        await Assert.That(f.ClearLaylines).IsTrue();

        b.Nav.Apply("environment.wind.directionTrue", 0.1);
        b.Nav.Apply("environment.wind.angleTrueWater", 0.7);
        var back = b.Builder.Build(b.Nav);
        await Assert.That(back.Laylines).IsNotNull();
        await Assert.That(back.ClearLaylines).IsFalse();
    }

    [Test]
    public async Task StaleCurrent_ClearsTheArrow_AndRecovers()
    {
        var b = new Boat();
        b.AllLive();
        await Assert.That(b.Builder.Build(b.Nav).Current).IsNotNull();

        b.Clock.Advance(InstrumentFreshness.CurrentStaleAfter);
        b.Nav.ApplyPosition(54.0, 11.0001);
        b.Nav.RefreshFreshness();
        var f = b.Builder.Build(b.Nav);
        await Assert.That(f.Current).IsNull();
        await Assert.That(f.ClearCurrent).IsTrue();

        b.Nav.Apply("environment.current.drift", 0.5);
        b.Nav.Apply("environment.current.setTrue", 1.57);
        await Assert.That(b.Builder.Build(b.Nav).Current).IsNotNull();
    }

    [Test]
    public async Task CurrentAtTheCutoff_ClearsTheArrow()
    {
        // Slack water: the arrow drawn on the ebb must go.
        var b = new Boat();
        b.AllLive();
        b.Nav.Apply("environment.current.drift", b.Builder.MinCurrentDriftMs);
        var f = b.Builder.Build(b.Nav);
        await Assert.That(f.Current).IsNull();
        await Assert.That(f.ClearCurrent).IsTrue();
    }

    [Test]
    public async Task LaylinesBetweenPushes_StayDrawn()
    {
        var b = new Boat();
        b.AllLive();
        var throttled = new MapFrameBuilder { LaylinesVisible = true, LaylinePushEveryNFixes = 3 };
        await Assert.That(throttled.Build(b.Nav).Laylines).IsNotNull();   // first frame draws at once
        var between = throttled.Build(b.Nav);
        await Assert.That(between.Laylines).IsNull();
        await Assert.That(between.ClearLaylines).IsFalse();
    }

    [Test]
    public async Task StaleCompass_FlagsHeadingStale_AndDropsTheRadarHeading()
    {
        // Head-up shows north up with the "heading stale" chip; the
        // radar shows NO HDG on the null true heading.
        var b = new Boat();
        b.AllLive();
        b.Clock.Advance(InstrumentFreshness.HeadingStaleAfter);
        b.Nav.ApplyPosition(54.0, 11.0001);
        b.Nav.RefreshFreshness();
        var f = b.Builder.Build(b.Nav);
        await Assert.That(f.Rotation.HeadingStale).IsTrue();
        await Assert.That(f.Rotation.HeadUpRad).IsNull();
        await Assert.That(ChartRotation.FallbackFor("head", f.Rotation)).IsEqualTo(ChartRotationFallback.HeadingStale);
        await Assert.That(f.Pos!.Value.HeadingTrueRad).IsNull();
        await Assert.That(f.Pos!.Value.PositionStale).IsFalse();

        b.Nav.Apply("navigation.headingTrue", 0.75);
        var back = b.Builder.Build(b.Nav).Pos!.Value;
        await Assert.That(back.HeadingTrueRad).IsEqualTo(0.75);
    }

    [Test]
    public async Task StaleFlags_SerialiseAs_TheNamesApplyFrameReads()
    {
        var b = new Boat();
        b.AllLive();
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        // Live: the flags are omitted on the wire.
        var live = System.Text.Json.JsonSerializer.Serialize(b.Builder.Build(b.Nav), options);
        await Assert.That(live).DoesNotContain("positionStale");
        await Assert.That(live).DoesNotContain("Stale\"");
        // Stale fix: positionStale is on the wire, the rotation's C#-only
        // flags never are.
        b.Age(InstrumentFreshness.PositionStaleAfter);
        var stale = System.Text.Json.JsonSerializer.Serialize(b.Builder.Build(b.Nav), options);
        await Assert.That(stale).Contains("\"positionStale\":true");
        await Assert.That(stale).Contains("\"clearCurrent\":true");
        await Assert.That(stale).Contains("\"clearLaylines\":true");
        await Assert.That(stale).DoesNotContain("headingStale");
    }

    [Test]
    public async Task Track_NeverBridgesAGpsOutage()
    {
        // Five minutes without a fix, then a fix 3 NM on: no straight
        // segment across water the boat didn't sail in a straight line.
        // The first fresh fix starts a new run.
        var clock = new FakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        var nav = new NavigationData(clock);
        var b = new MapFrameBuilder { TimeProvider = clock };
        nav.ApplyPosition(54.0, 11.0);
        b.Build(nav);
        clock.Advance(TimeSpan.FromMinutes(5));
        nav.RefreshFreshness();
        await Assert.That(b.Build(nav).Track).IsNull();
        await Assert.That(b.PrevLat).IsNull();

        nav.ApplyPosition(54.05, 11.0);
        await Assert.That(b.Build(nav).Track).IsNull();
        clock.Advance(TimeSpan.FromSeconds(5));
        nav.ApplyPosition(54.051, 11.0);
        var seg = b.Build(nav).Track;
        await Assert.That(seg).IsNotNull();
        await Assert.That(seg![3]).IsEqualTo(54.05);
    }

    [Test]
    public async Task StaleTwa_ClearsTheLaylines_ButANeverPublishedTwaUses45()
    {
        // TWA stale: laylines from a stale angle are wrong, clear them.
        var b = new Boat();
        b.AllLive();
        b.Clock.Advance(InstrumentFreshness.WindStaleAfter);
        b.Nav.ApplyPosition(54.0, 11.0001);
        b.Nav.Apply("environment.wind.directionTrue", 0.0);
        b.Nav.RefreshFreshness();
        var f = b.Builder.Build(b.Nav);
        await Assert.That(f.Laylines).IsNull();
        await Assert.That(f.ClearLaylines).IsTrue();

        // A boat that never publishes TWA: the close-hauled default.
        var noTwa = new MapFrameBuilder { LaylinesVisible = true, LaylinePushEveryNFixes = 1 };
        var nav = new NavigationData();
        nav.ApplyPosition(54.0, 11.0);
        nav.Apply("environment.wind.directionTrue", 0.0);
        var drawn = noTwa.Build(nav);
        await Assert.That(drawn.Laylines!.Value.TwaRad).IsEqualTo(MapFrameBuilder.DefaultTwaRad);
    }

    [Test]
    public async Task ColdStartFix_IsDrawnStale_UntilConfirmed()
    {
        // A dead GPS's cached fix after a fresh load: the boat appears
        // where it was, dimmed, with nothing drawn from it.
        var b = new Boat();
        b.Nav.BeginSubscription();
        b.Nav.ApplyPosition(54.0, 11.0, TestClock.FixedUtcNow.AddMinutes(-30).Ticks, "gps");
        var f = b.Builder.Build(b.Nav);
        await Assert.That(f.Pos!.Value.PositionStale).IsTrue();
        await Assert.That(f.Pos!.Value.Lat).IsEqualTo(54.0);
    }

    [Test]
    [Arguments("head", null, 0.5, true, false, ChartRotationFallback.HeadingStale)]
    [Arguments("head", null, 0.5, false, false, ChartRotationFallback.NoTrueHeading)]
    [Arguments("course", 1.0, null, false, true, ChartRotationFallback.PositionStale)]
    [Arguments("course", 1.0, null, false, false, ChartRotationFallback.NoTrueCourse)]
    [Arguments("head", 1.0, null, false, true, ChartRotationFallback.None)]
    [Arguments("course", null, 0.5, true, false, ChartRotationFallback.None)]
    [Arguments("north", null, null, true, true, ChartRotationFallback.None)]
    public async Task FallbackFor_NamesAStaleInstrument_ApartFromAMissingOne(
        string orientation, double? headUp, double? courseUp, bool headingStale, bool positionStale,
        ChartRotationFallback expected)
    {
        var rotation = new FrameRotation(headUp, courseUp, headingStale, positionStale);
        await Assert.That(ChartRotation.FallbackFor(orientation, rotation)).IsEqualTo(expected);
    }
}
