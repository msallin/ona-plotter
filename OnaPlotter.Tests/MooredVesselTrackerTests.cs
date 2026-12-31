using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

public class MooredVesselTrackerTests
{
    private static AisVessel Vessel(string context, double? sogMs)
    {
        var v = TestAis.Vessel(context);
        v.SpeedOverGround = sogMs;
        v.Latitude = 47;
        v.Longitude = 8;
        return v;
    }

    [Test]
    [Arguments(3.0)] // under way
    [Arguments(null)] // speed unknown
    public async Task WithoutALowSpeed_NotMoored_NoStateTracked(double? sogMs)
    {
        var t = new MooredVesselTracker();
        var v = Vessel("ctx1", sogMs: sogMs);

        await Assert.That(t.IsMoored(v, TestClock.FixedUtcNow)).IsFalse();
        await Assert.That(t.TrackedCount).IsEqualTo(0);
    }

    [Test]
    public async Task SlowVessel_ReturnsFalse_UntilHoldElapses()
    {
        // Dwell is 60 s. First tick tracks, 30 s in still false,
        // 60 s in flips to true.
        var t = new MooredVesselTracker();
        var v = Vessel("ctx1", sogMs: 0.1);
        var t0 = TestClock.FixedUtcNow;

        await Assert.That(t.IsMoored(v, t0)).IsFalse();
        await Assert.That(t.TrackedCount).IsEqualTo(1);

        await Assert.That(t.IsMoored(v, t0.AddSeconds(30))).IsFalse();
        await Assert.That(t.IsMoored(v, t0.AddSeconds(60))).IsTrue();
    }

    [Test]
    public async Task SlowThenMoving_ResetsClock()
    {
        var t = new MooredVesselTracker();
        var v = Vessel("ctx1", sogMs: 0.1);
        var t0 = TestClock.FixedUtcNow;
        t.IsMoored(v, t0);
        t.IsMoored(v, t0.AddSeconds(30));

        // Vessel picks up speed - state cleared.
        v.SpeedOverGround = 5.0;
        await Assert.That(t.IsMoored(v, t0.AddSeconds(40))).IsFalse();
        await Assert.That(t.TrackedCount).IsEqualTo(0);
    }

    [Test]
    public async Task ThresholdBoundary_OneKnot()
    {
        // 0.514 m/s ~ 1 kn is the cutoff. Strictly below = tracked as
        // slow, at-or-above = not tracked (clock never starts).
        var t = new MooredVesselTracker();
        var t0 = TestClock.FixedUtcNow;

        var justBelow = Vessel("below", sogMs: 0.513);
        await Assert.That(t.IsMoored(justBelow, t0)).IsFalse();          // tracked, not yet moored
        await Assert.That(t.IsMoored(justBelow, t0.AddSeconds(61))).IsTrue();

        var justAbove = Vessel("above", sogMs: 0.514);
        await Assert.That(t.IsMoored(justAbove, t0)).IsFalse();
        await Assert.That(t.IsMoored(justAbove, t0.AddSeconds(300))).IsFalse();
    }

    [Test]
    public async Task Cleanup_EmptyActiveSet_ClearsAll()
    {
        var t = new MooredVesselTracker();
        t.IsMoored(Vessel("ctx1", 0.1), TestClock.FixedUtcNow);
        t.IsMoored(Vessel("ctx2", 0.1), TestClock.FixedUtcNow);

        t.Cleanup([]);

        await Assert.That(t.TrackedCount).IsEqualTo(0);
    }

    [Test]
    public async Task Cleanup_DropsTheVesselsThatAreGone()
    {
        var t = new MooredVesselTracker();
        t.IsMoored(Vessel("ctx1", 0.1), TestClock.FixedUtcNow);
        t.IsMoored(Vessel("ctx2", 0.1), TestClock.FixedUtcNow);
        t.IsMoored(Vessel("ctx3", 0.1), TestClock.FixedUtcNow);
        await Assert.That(t.TrackedCount).IsEqualTo(3);

        // Active set carries only ctx2 and a fresh ctx4.
        var active = new[] { Vessel("ctx2", 1.0), Vessel("ctx4", 1.0) };
        t.Cleanup(active);

        await Assert.That(t.TrackedCount).IsEqualTo(1)
            .Because("ctx1 + ctx3 dropped, ctx2 retained");
        // What an earlier cleanup kept is no reason to keep it now.
        t.Cleanup([]);
        await Assert.That(t.TrackedCount).IsEqualTo(0);
    }

    [Test]
    [Arguments("ctx1", 0.3, "anchored")] // about 0.6 kn, swinging at anchor
    [Arguments("ctx", null, "moored")] // no speed yet: nothing speaks against the state (static data only)
    [Arguments("ctx1", 0.1, "moored")] // no dwell needed
    public async Task NavState_AtRest_IsTrustedAtOnce(string context, double? sogMs, string state)
    {
        var t = new MooredVesselTracker();
        var v = Vessel(context, sogMs: sogMs);
        v.NavigationState = state;

        await Assert.That(t.IsMoored(v, TestClock.FixedUtcNow)).IsTrue();
    }

    [Test]
    [Arguments("moored")]
    [Arguments("anchored")]
    [Arguments("aground")]
    public async Task NavState_AtRest_AtFourKnots_IsUnderWay(string state)
    {
        // The state was not changed after the vessel left.
        var t = new MooredVesselTracker();
        var v = Vessel("ctx1", sogMs: 2.0);
        v.NavigationState = state;

        await Assert.That(t.IsMoored(v, TestClock.FixedUtcNow)).IsFalse();
        await Assert.That(t.IsMoored(v, TestClock.FixedUtcNow.AddSeconds(120))).IsFalse();
    }

    [Test]
    public async Task NavState_Moored_IsBelievedUpToTheSpeedLimit()
    {
        var t = new MooredVesselTracker();
        var atCap = Vessel("at-cap", sogMs: MooredVesselTracker.MooredNavStateMaxSogMs);
        atCap.NavigationState = "moored";
        await Assert.That(t.IsMoored(atCap, TestClock.FixedUtcNow)).IsTrue();

        var aboveCap = Vessel("above", sogMs: MooredVesselTracker.MooredNavStateMaxSogMs + 0.001);
        aboveCap.NavigationState = "moored";
        await Assert.That(t.IsMoored(aboveCap, TestClock.FixedUtcNow)).IsFalse();
    }

    /// <summary>Slow enough for the heuristic, but a sailboat ghosting in
    /// light wind and a fishing vessel on station are under way, and one that
    /// can't manoeuvre is a hazard.</summary>
    [Test]
    [Arguments("sailing", 0.1)]
    [Arguments("fishing", 0.4)]
    [Arguments("constrained by draft", 0.2)]
    [Arguments("not under command", 0.1)]
    [Arguments("restricted manouverability", 0.1)]
    public async Task NavState_UnderWay_IsNotMoored_HoweverSlow(string state, double sogMs)
    {
        var t = new MooredVesselTracker();
        var v = Vessel("ctx1", sogMs: sogMs);
        v.NavigationState = state;
        var t0 = TestClock.FixedUtcNow;

        await Assert.That(t.IsMoored(v, t0)).IsFalse();
        await Assert.That(t.IsMoored(v, t0.AddSeconds(120))).IsFalse();
        await Assert.That(t.TrackedCount).IsEqualTo(0);
    }

    [Test]
    public async Task NavState_Underway_ClearsExistingDwell()
    {
        // Vessel started slow, accumulated dwell, then the AIS plugin
        // begins publishing nav.state = "under way": the new authoritative
        // signal must clear the dwell ring so a re-classification later
        // doesn't carry stale state.
        var t = new MooredVesselTracker();
        var v = Vessel("ctx1", sogMs: 0.1);
        var t0 = TestClock.FixedUtcNow;
        t.IsMoored(v, t0);
        await Assert.That(t.TrackedCount).IsEqualTo(1);

        v.NavigationState = "under way";
        await Assert.That(t.IsMoored(v, t0.AddSeconds(30))).IsFalse();
        await Assert.That(t.TrackedCount).IsEqualTo(0);
    }

    [Test]
    public async Task NavState_Unknown_FallsBackToHeuristic()
    {
        var t = new MooredVesselTracker();
        var v = Vessel("ctx1", sogMs: 0.1);
        v.NavigationState = "running silent running deep";
        var t0 = TestClock.FixedUtcNow;

        await Assert.That(t.IsMoored(v, t0)).IsFalse();
        await Assert.That(t.IsMoored(v, t0.AddSeconds(61))).IsTrue();
    }

    [Test]
    public async Task NavState_CaseInsensitive_ViaApply()
    {
        // AisVessel.Apply lower-cases nav.state on ingest so capitalised
        // server payloads ("Anchored", "AT ANCHOR") still match. Pin
        // both ends together via the Apply path.
        var t = new MooredVesselTracker();
        var v = TestAis.Vessel("ctx1").With(v => v.SpeedOverGround = 0.3);
        v.Apply("navigation.state", System.Text.Json.JsonSerializer.SerializeToElement("Anchored"));

        await Assert.That(v.NavigationState).IsEqualTo("anchored");
        await Assert.That(t.IsMoored(v, TestClock.FixedUtcNow)).IsTrue();
    }
}
