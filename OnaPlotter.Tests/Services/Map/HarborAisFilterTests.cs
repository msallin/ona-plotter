using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins the Harbour-mode AIS filter that AisLayerController delegates to:
/// Harbour mode drops the moored and forgets the vessels that are gone.
/// </summary>
public class HarborAisFilterTests
{
    private static AisVessel V(string ctx, double? sogMs = null, string? navState = null) =>
        TestAis.Vessel(ctx).With(v =>
        {
            v.SpeedOverGround = sogMs;
            v.NavigationState = navState;
            v.Latitude = 47.0;
            v.Longitude = 8.0;
        });

    [Test]
    public async Task HarborOff_ReturnsAllVessels()
    {
        var vessels = new[]
        {
            V("a", sogMs: 0.1),                     // would be moored under harbour mode
            V("b", sogMs: 5.0),                      // moving
            V("c", sogMs: null),                     // unknown speed
        };
        var tracker = new MooredVesselTracker();

        var kept = HarborAisFilter.Apply(vessels, tracker, harbor: false, TestClock.FixedUtcNow);

        await Assert.That(kept.Select(v => v.Context).ToList())
            .IsEquivalentTo(new[] { "a", "b", "c" });
    }

    [Test]
    public async Task HarborOn_DropsMooredVessels_KeepsActive()
    {
        // Tracker classifies the slow vessel as moored after dwell;
        // the filter must drop it. The active vessel passes through.
        var moored = V("anchor", sogMs: 0.1);
        var active = V("under-way", sogMs: 4.5);
        var tracker = new MooredVesselTracker();
        var t0 = TestClock.FixedUtcNow;

        // First call seeds dwell; both vessels still visible.
        var first = HarborAisFilter.Apply(new[] { moored, active }, tracker, harbor: true, t0);
        await Assert.That(first.Count).IsEqualTo(2);

        // After dwell elapses, the moored vessel drops.
        var second = HarborAisFilter.Apply(
            new[] { moored, active }, tracker, harbor: true, t0.AddSeconds(70));

        await Assert.That(second.Select(v => v.Context).ToList())
            .IsEquivalentTo(new[] { "under-way" });
    }

    [Test]
    public async Task HarborOn_AlwaysShow_KeepsAMooredVessel()
    {
        // A boat the banner alarms on stays on the chart even moored.
        var alarming = V("a1", sogMs: 0.0, navState: "anchored");
        var quiet = V("a2", sogMs: 0.0, navState: "anchored");
        var tracker = new MooredVesselTracker();

        var kept = HarborAisFilter.Apply(new[] { alarming, quiet }, tracker, harbor: true, TestClock.FixedUtcNow,
            alwaysShow: v => v.Context == "a1");

        await Assert.That(kept.Select(v => v.Context).ToList()).IsEquivalentTo(new[] { "a1" });
    }

    [Test]
    [Arguments("970123456")]   // SART
    [Arguments("972000001")]   // AIS-MOB
    [Arguments("974111222")]   // EPIRB
    public async Task HarborOn_KeepsADriftingDistressBeacon(string mmsi)
    {
        // A crew member's AIS-MOB drifts at 0.2 m/s past the marina: as
        // slow as the hull on the pontoon, and moored by the dwell rule
        // after 60 s. The hull goes, the beacon stays on the chart.
        var beacon = V("vessels.urn:mrn:imo:mmsi:" + mmsi, sogMs: 0.2);
        beacon.Mmsi = mmsi;
        var hull = V("vessels.urn:mrn:imo:mmsi:211234567", sogMs: 0.2);
        hull.Mmsi = "211234567";
        var tracker = new MooredVesselTracker();
        var t0 = TestClock.FixedUtcNow;

        var first = HarborAisFilter.Apply(new[] { beacon, hull }, tracker, harbor: true, t0);
        var later = HarborAisFilter.Apply(new[] { beacon, hull }, tracker, harbor: true, t0.AddSeconds(61));

        await Assert.That(first.Count).IsEqualTo(2);
        await Assert.That(later.Select(v => v.Context).ToList()).IsEquivalentTo(new[] { beacon.Context });
    }

    [Test]
    public async Task HarborOn_KeepsADistressBeaconReportedMoored()
    {
        // navigation.state "moored" drops a hull at once; a beacon still stays.
        var beacon = V("vessels.urn:mrn:imo:mmsi:970123456", sogMs: 0.0, navState: "moored");
        var tracker = new MooredVesselTracker();

        var kept = HarborAisFilter.Apply(new[] { beacon }, tracker, harbor: true, TestClock.FixedUtcNow);

        await Assert.That(kept.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("restricted manouverability")]
    [Arguments("not under command")]
    public async Task HarborOn_KeepsAVesselThatCannotManoeuvre(string state)
    {
        // Nearly stopped for longer than the moored dwell.
        var hampered = V("a1", sogMs: 0.1, navState: state);
        var tracker = new MooredVesselTracker();
        var t0 = TestClock.FixedUtcNow;

        HarborAisFilter.Apply(new[] { hampered }, tracker, harbor: true, t0);
        var later = HarborAisFilter.Apply(new[] { hampered }, tracker, harbor: true, t0.AddSeconds(70));

        await Assert.That(later.Count).IsEqualTo(1);
    }

    [Test]
    public async Task HarborOn_NavStateAnchored_DroppedImmediately()
    {
        // SK navigation.state = "anchored" is authoritative - no
        // dwell required, no SOG check. Pins the integration with the
        // tracker's nav.state branch.
        var anchored = V("a1", sogMs: 0.0, navState: "anchored");
        var sailing  = V("s1", sogMs: 4.0, navState: "sailing");
        var tracker = new MooredVesselTracker();

        var kept = HarborAisFilter.Apply(new[] { anchored, sailing }, tracker, harbor: true, TestClock.FixedUtcNow);

        await Assert.That(kept.Select(v => v.Context).ToList())
            .IsEquivalentTo(new[] { "s1" });
    }

    [Test]
    public async Task HarborOn_CallsCleanup_ToBoundDwellRing()
    {
        // The dwell ring must not leak across long sessions. Call the
        // filter twice - the second call's vessels list excludes the
        // first call's contexts, so Cleanup must drop them.
        var tracker = new MooredVesselTracker();
        var t0 = TestClock.FixedUtcNow;
        HarborAisFilter.Apply(new[]
        {
            V("a", sogMs: 0.1), V("b", sogMs: 0.1), V("c", sogMs: 0.1)
        }, tracker, harbor: true, t0);

        await Assert.That(tracker.TrackedCount).IsEqualTo(3);

        // Only "b" stays visible; a + c vanished from the AIS feed.
        HarborAisFilter.Apply(new[] { V("b", sogMs: 0.1) }, tracker, harbor: true, t0.AddSeconds(5));

        await Assert.That(tracker.TrackedCount).IsEqualTo(1);
    }

    [Test]
    public async Task HarborOff_DoesNotCallCleanup()
    {
        // When harbor is off, the dwell ring isn't consulted, so we
        // shouldn't tick Cleanup either. The tracker's existing state
        // must remain untouched.
        var tracker = new MooredVesselTracker();
        var t0 = TestClock.FixedUtcNow;
        // Seed dwell via the tracker directly.
        tracker.IsMoored(V("ghost", sogMs: 0.1), t0);
        await Assert.That(tracker.TrackedCount).IsEqualTo(1);

        // Now run the filter with harbor=false on a different vessel set.
        // "ghost" is no longer in the visible list - but because harbor
        // is off, Cleanup must NOT run, so "ghost" stays in the dwell
        // ring waiting for the next harbor toggle.
        HarborAisFilter.Apply(new[] { V("real", sogMs: 5.0) }, tracker, harbor: false, t0.AddSeconds(2));
        await Assert.That(tracker.TrackedCount).IsEqualTo(1);
    }
}
