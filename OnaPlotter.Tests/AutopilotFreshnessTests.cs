using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Shared;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// When the autopilot's state and targets may still be shown: a pilot that
/// kept repeating itself and stopped is gone, one that only ever sent
/// changes keeps its last word (never as live), and the server's replay of
/// that word after a reconnect counts by its source and its timestamp.
/// </summary>
public class AutopilotFreshnessTests
{
    private const string State = SkPaths.Steering.Autopilot.State;
    private const string Target = SkPaths.Steering.Autopilot.TargetHeadingTrue;

    /// <summary>A pilot on a boat clock: readings are stamped with the
    /// current time.</summary>
    private sealed class Boat
    {
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(TestClock.FixedUtcNow));
        public NavigationData Nav { get; }

        public Boat() => Nav = new NavigationData(Clock);

        public long Now => Clock.GetUtcNow().UtcTicks;

        public void Say(string? state, string source = "pilot", long? at = null) =>
            Nav.ApplyString(State, state, at ?? Now, source);

        /// <summary>The state every second for <paramref name="seconds"/>.</summary>
        public void Repeat(string state, int seconds, string source = "pilot")
        {
            for (int i = 0; i < seconds; i++) { Say(state, source); Wait(1); }
        }

        public void Wait(double seconds)
        {
            Clock.Advance(TimeSpan.FromSeconds(seconds));
            Nav.RefreshFreshness();
        }
    }

    [Test]
    public async Task APilotThatRepeatsItsState_IsGoneOnceSilent()
    {
        var boat = new Boat();
        boat.Repeat("auto", 20);
        await Assert.That(boat.Nav.AutopilotState).IsEqualTo("auto");

        boat.Wait(15);
        await Assert.That(boat.Nav.AutopilotState).IsNull();
        await Assert.That(boat.Nav.AutopilotStateReported).IsNull();
        await Assert.That(StaleBadges.Autopilot(boat.Nav)!.Value.Value).Contains("No live AP");

        boat.Say("auto");
        await Assert.That(boat.Nav.AutopilotState).IsEqualTo("auto");
        await Assert.That(StaleBadges.Autopilot(boat.Nav)).IsNull();
    }

    /// <summary>Four words alike over at least the stale time show a
    /// repeater, also one that is only just fast enough.</summary>
    [Test]
    [Arguments(5)]
    [Arguments(15)]
    public async Task FourWordsAlikeShowARepeater(int secondsApart)
    {
        var boat = new Boat();
        for (int i = 0; i < 4; i++)
        {
            if (i > 0) boat.Wait(secondsApart);
            boat.Say("auto");
        }

        boat.Wait(60);

        await Assert.That(boat.Nav.AutopilotStateReported).IsNull();
    }

    [Test]
    public async Task ChangesInQuickSuccession_ShowNoRepeater()
    {
        var boat = new Boat();
        for (int i = 0; i < 8; i++)
        {
            boat.Say(i % 2 == 0 ? "auto" : "standby");
            boat.Wait(4);
        }

        boat.Wait(60);

        await Assert.That(boat.Nav.AutopilotStateReported).IsEqualTo("standby");
    }

    [Test]
    public async Task ARepeaterWithoutTimestamps_IsGoneOnceSilentToo()
    {
        var boat = new Boat();
        for (int i = 0; i < 20; i++)
        {
            boat.Say("auto", at: 0);
            boat.Wait(1);
        }
        await Assert.That(boat.Nav.AutopilotState).IsEqualTo("auto");
        boat.Wait(15);
        await Assert.That(boat.Nav.AutopilotStateReported).IsNull();
    }

    [Test]
    public async Task APilotThatSendsChangesOnly_KeepsItsLastWord_ButNotAsLive()
    {
        // Furuno and pypilot send the state once per change; the same mode
        // pressed twice is no repeat.
        var boat = new Boat();
        boat.Say("standby");
        boat.Wait(600);
        boat.Say("auto");
        boat.Wait(2);
        boat.Say("auto");
        await Assert.That(boat.Nav.AutopilotState).IsEqualTo("auto");

        boat.Wait(1200);
        await Assert.That(boat.Nav.AutopilotState).IsNull();
        await Assert.That(boat.Nav.AutopilotStateReported).IsEqualTo("auto");
        await Assert.That(StaleBadges.Autopilot(boat.Nav)!.Value.Value).Contains("Last reported");
    }

    [Test]
    public async Task APilotThatWasTakenForARepeater_IsJudgedAnewAfterAChange()
    {
        // The helm hammers Auto for 15 s; then the pilot sends changes only.
        var boat = new Boat();
        boat.Repeat("auto", 17);
        boat.Wait(300);
        await Assert.That(boat.Nav.AutopilotStateReported).IsNull();
        boat.Say("standby");
        boat.Wait(300);
        await Assert.That(boat.Nav.AutopilotStateReported).IsEqualTo("standby");
    }

    [Test]
    public async Task TheTargetsAreJudgedLikeTheState()
    {
        var boat = new Boat();
        for (int i = 0; i < 17; i++)
        {
            boat.Nav.Apply(Target, 1.5, boat.Now, "pilot");
            boat.Wait(1);
        }
        boat.Nav.Apply(SkPaths.Steering.Autopilot.TargetWindAngleApparent, 0.8, boat.Now, "pilot");
        boat.Wait(15);
        await Assert.That(boat.Nav.AutopilotTargetHeading).IsNull();
        await Assert.That(boat.Nav.AutopilotTargetHeadingReported).IsNull();
        await Assert.That(boat.Nav.IsLive(InstrumentChannel.AutopilotTargetWindAngle)).IsFalse();
        await Assert.That(boat.Nav.Reported(InstrumentChannel.AutopilotTargetWindAngle)).IsEqualTo(0.8);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    public async Task NoState_TakesTheLastWord_OnlyFromItsOwnSource(string? none)
    {
        var boat = new Boat();
        boat.Say("auto");
        boat.Wait(60);
        boat.Say(none, "another");
        await Assert.That(boat.Nav.AutopilotStateReported).IsEqualTo("auto");
        boat.Say(none);
        await Assert.That(boat.Nav.AutopilotStateReported).IsNull();
        await Assert.That(boat.Nav.HasReading(InstrumentChannel.AutopilotState)).IsTrue();
    }

    [Test]
    public async Task AfterAReconnect_ThePilotsCachedWord_ReplacesTheOldOne_NotLive()
    {
        // The pilot went to standby while Ona was not listening.
        var boat = new Boat();
        boat.Say("auto");
        boat.Wait(300);
        long meanwhile = boat.Now;
        boat.Wait(300);
        boat.Nav.BeginSubscription();
        boat.Say("standby", at: meanwhile);
        await Assert.That(boat.Nav.AutopilotState).IsNull();
        await Assert.That(boat.Nav.AutopilotStateReported).IsEqualTo("standby");
    }

    [Test]
    public async Task AfterAReconnect_AnotherSourcesCachedWord_CountsOnlyWhenNewer()
    {
        var boat = new Boat();
        long before = boat.Now;
        boat.Wait(60);
        boat.Say("auto");
        boat.Wait(60);
        boat.Nav.BeginSubscription();
        boat.Say("standby", "old pilot", before);
        await Assert.That(boat.Nav.AutopilotStateReported).IsEqualTo("auto");
        boat.Say("wind", "new pilot");
        await Assert.That(boat.Nav.AutopilotStateReported).IsEqualTo("wind");
    }

    [Test]
    public async Task ARepeaterStaysOneAcrossAReconnect()
    {
        // Its cached word after the reconnect is not its return.
        var boat = new Boat();
        boat.Repeat("auto", 20);
        long last = boat.Now;
        boat.Wait(60);
        boat.Nav.BeginSubscription();
        boat.Say("auto", at: last);
        boat.Wait(60);
        await Assert.That(boat.Nav.AutopilotStateReported).IsNull();
    }

    [Test]
    public async Task AnOlderState_DoesNotReplaceANewerOne()
    {
        var boat = new Boat();
        long before = boat.Now;
        boat.Wait(2);
        boat.Say("standby");
        boat.Say("auto", at: before);
        await Assert.That(boat.Nav.AutopilotState).IsEqualTo("standby");
    }

    [Test]
    public async Task RudderAngle_FollowsTheLivePath()
    {
        // steering.rudderAngle first, the autopilot's own path while that
        // one is silent, none without either.
        var boat = new Boat();
        boat.Nav.Apply(SkPaths.Steering.Autopilot.RudderAngle, 0.1);
        await Assert.That(boat.Nav.RudderAngle).IsEqualTo(0.1);
        boat.Nav.Apply(SkPaths.Steering.Autopilot.RudderAngle, 0.2);
        await Assert.That(boat.Nav.RudderAngle).IsEqualTo(0.2);
        boat.Nav.Apply(SkPaths.Steering.RudderAngle, 0.3);
        await Assert.That(boat.Nav.RudderAngle).IsEqualTo(0.3);
        boat.Wait(8);
        boat.Nav.Apply(SkPaths.Steering.Autopilot.RudderAngle, 0.4);
        boat.Wait(8);
        await Assert.That(boat.Nav.RudderAngle).IsEqualTo(0.4);
        await Assert.That(StaleBadges.Rudder(boat.Nav)).IsNull();
        boat.Wait(8);
        await Assert.That(boat.Nav.RudderAngle).IsNull();
        await Assert.That(StaleBadges.Rudder(boat.Nav)).IsNotNull();
    }

    [Test]
    [Arguments("auto", true, false, false)]
    [Arguments("WIND", true, false, false)]
    [Arguments("noDrift", true, false, false)]
    [Arguments("Standby", false, true, false)]
    [Arguments("disabled", false, true, false)]
    [Arguments("off-line", false, false, true)]
    [Arguments("", false, false, false)]
    [Arguments(null, false, false, false)]
    public async Task WhoSteers(string? state, bool steering, bool idle, bool offline)
    {
        await Assert.That(AutopilotStates.IsSteering(state)).IsEqualTo(steering);
        await Assert.That(AutopilotStates.IsIdle(state)).IsEqualTo(idle);
        await Assert.That(AutopilotStates.IsOffline(state)).IsEqualTo(offline);
    }
}
