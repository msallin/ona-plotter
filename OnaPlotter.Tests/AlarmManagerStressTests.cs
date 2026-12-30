using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

/// <summary>
/// <see cref="AlarmManager.Evaluate"/> over a busy harbour's AIS feed: 200
/// targets, a few of them on collision tracks, raise the CPA alarm, and
/// harbour mode silences it.
/// </summary>
public class AlarmManagerStressTests
{
    [Test]
    public async Task Evaluate_FiveCollidersAmongTwoHundredVessels_RaisesACpaAlarm()
    {
        // Targets scattered across a 4 NM box around own boat with random
        // courses and speeds, five of them on collision tracks.
        var mgr = NewManager(BuildRules(), new MutableClock(), new FakeSettings());

        mgr.Evaluate(OwnNav(0.0, 0.0, cogRad: 0.0, sogMs: 3.0),     // heading north @ ~6 kn
            BuildHarbourFleet(200, includeColliders: 5, seed: 0xCA_FE_42));

        await Assert.That(mgr.ActiveAlarm).IsNotNull();
        await Assert.That(mgr.ActiveAlarm!.Title).IsEqualTo("CPA");
    }

    [Test]
    public async Task Evaluate_HarborMode_SuppressesCpaAcrossManyVessels()
    {
        // Harbor mode bundle silences CPA regardless of vessel count.
        // Pin the contract under a 200-vessel load so a partial
        // refactor that misses the early return still hits this.
        var rules = BuildRules();
        var settings = new FakeSettings();
        await settings.SetHarborModeAsync(true);
        var clock = new MutableClock();
        var mgr = NewManager(rules, clock, settings);

        var ownNav = OwnNav(0.0, 0.0, cogRad: 0.0, sogMs: 3.0);
        var vessels = BuildHarbourFleet(200, includeColliders: 10, seed: 0xCA_FE_43);

        mgr.Evaluate(ownNav, vessels);
        await Assert.That(mgr.ActiveAlarm).IsNull();
    }

    // -----------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------

    private static IAlarmRule[] BuildRules() =>
    [
        new ShallowAlarmRule(),
        TestCpaRule.Create(),
        new WindShiftAlarmRule(),
    ];

    private static AlarmManager NewManager(IAlarmRule[] rules, MutableClock clock, FakeSettings settings) =>
        AlarmManagerFactory.Create(rules, new DelegateTimeProvider(() => clock.Now), settings);

    private static NavigationData OwnNav(double lat, double lon, double cogRad, double sogMs)
    {
        var n = new NavigationData(TestClock.New());
        n.ApplyPosition(lat, lon);
        n.Apply("navigation.courseOverGroundTrue", cogRad);
        n.Apply("navigation.speedOverGround", sogMs);
        return n;
    }

    private static List<AisVessel> BuildHarbourFleet(int count, int includeColliders, int seed)
    {
        var rng = new Random(seed);
        var fleet = new List<AisVessel>(count);

        // Background traffic: random positions in a 4-NM box around
        // own boat, random courses, mostly slow.
        for (int i = 0; i < count - includeColliders; i++)
        {
            var v = TestAis.Vessel($"vessels.urn:mrn:imo:mmsi:21000{i:D4}");
            // ~4 NM per degree at the equator so 0.06 deg ~= 4 NM.
            v.Latitude = (rng.NextDouble() - 0.5) * 0.06;
            v.Longitude = (rng.NextDouble() - 0.5) * 0.06;
            v.CourseOverGround = rng.NextDouble() * Math.PI * 2.0;
            v.SpeedOverGround = 0.5 + rng.NextDouble() * 5.0;
            fleet.Add(v);
        }

        // Colliders: positioned dead ahead at varying distances within
        // the 30-min lookahead window, heading reciprocal at 5 m/s.
        // Closing speed = 8 m/s; from 0.005 deg (~0.3 NM) the CPA is
        // well inside the default guard zone.
        for (int i = 0; i < includeColliders; i++)
        {
            var v = TestAis.Vessel($"vessels.urn:mrn:imo:mmsi:99000{i:D4}");
            v.Latitude = 0.005 + i * 0.001;        // ahead, north of own
            v.Longitude = 0.0;
            v.CourseOverGround = Math.PI;          // heading south
            v.SpeedOverGround = 5.0;
            fleet.Add(v);
        }
        return fleet;
    }

    private sealed class MutableClock { public DateTime Now { get; set; } = TestClock.FixedUtcNow; }
}
