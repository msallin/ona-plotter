using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins the contract of <see cref="AisLayerController"/>:
/// the payload the chart gets, harbor-mode filter pass-through, and the
/// "no map yet" guard. The detailed CPA / COLREGS / palette /
/// harbour math has its own dedicated test suites.
/// </summary>
public class AisLayerControllerTests
{
    private static AisLayerController NewService(
        AisStore store,
        FakeAisLayer layer,
        IAppSettings? settings = null,
        IMooredVesselTracker? tracker = null,
        TimeProvider? time = null,
        ICollisionAlertSource? source = null,
        ServerNotificationStore? notifications = null,
        ISnoozeLedger? snoozes = null) =>
        NewServiceWith(store, layer, settings, tracker ?? new MooredVesselTracker(), time, source, notifications, snoozes);

    private static AisLayerController NewServiceWith(
        AisStore store, FakeAisLayer layer, IAppSettings? settings, IMooredVesselTracker tracker,
        TimeProvider? time, ICollisionAlertSource? source, ServerNotificationStore? notifications,
        ISnoozeLedger? snoozes, ICpaThreatEvaluator? evaluator = null, IUnitPreferences? units = null) =>
        new(layer.Chart, store, tracker,
            TestTargetThreats.Create(evaluator ?? new CpaThreatEvaluator(tracker), source, notifications, snoozes),
            settings ?? new FakeSettings(), units ?? new FakeUnitPreferences(),
            time ?? TestClock.New(),
            NullLogger<AisLayerController>.Instance);

    /// <summary>A target 1000 m north of own ship (heading north at
    /// 5 m/s) heading west at 5 m/s, placed east so it crosses own course
    /// line <paramref name="aheadM"/> ahead of the bow.</summary>
    private static void SeedCrosserAhead(AisStore store, string context, double ownLat, double ownLon, double aheadM)
    {
        double metresPerDegLon = 111_320.0 * Math.Cos(ownLat * Math.PI / 180.0);
        SeedVessel(store, context, ownLat + 1000 / 111_320.0, ownLon + (1000 - aheadM) / metresPerDegLon,
            sog: 5.0, cog: 1.5 * Math.PI);
    }

    private static void SeedVessel(AisStore store, string context, double lat, double lon,
        double? sog = 5.0, double? cog = 1.5, string? name = null)
    {
        var pos = JsonSerializer.SerializeToElement(new { latitude = lat, longitude = lon });
        store.Apply(context, "navigation.position", pos);
        if (sog is double s) store.Apply(context, "navigation.speedOverGround", s);
        if (cog is double c) store.Apply(context, "navigation.courseOverGroundTrue", c);
        if (name is not null) store.Apply(context, "name", name);
    }

    [Test]
    public async Task Push_With_No_Vessels_Sends_Empty_Array()
    {
        var store = TestAis.Store();
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer);

        svc.Push(new NavigationData(TestClock.New()));

        await Assert.That(layer.Updates.Count).IsEqualTo(1);
        await Assert.That(layer.V(0).Length).IsEqualTo(0);
    }

    [Test]
    public async Task Push_Skips_Vessels_Without_Position()
    {
        // AisStore returns vessels with positions only, so a vessel
        // delta that arrives without lat/lon never makes it through.
        var store = TestAis.Store();
        store.Apply("vessels.urn:mrn:imo:mmsi:111", "name", "Ghost");
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", 47.0, 8.0, name: "Real");
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer);

        svc.Push(new NavigationData(TestClock.New()));

        await Assert.That(layer.V(0).Length).IsEqualTo(1);
    }

    [Test]
    public async Task Harbor_Mode_Drops_Moored_Vessels()
    {
        // Settings.HarborMode flag enables the moored-vessel filter via
        // HarborAisFilter; a low-SOG vessel after the dwell window
        // should disappear from the snapshot.
        var time = TestClock.New();
        var store = TestAis.Store(time);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, sog: 0.05);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", 47.1, 8.1, sog: 5.0);

        var settings = new FakeSettings { HarborMode = true };
        var tracker = new MooredVesselTracker();
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer, settings, tracker, time);

        svc.Push(new NavigationData(TestClock.New()));
        time.Advance(TimeSpan.FromSeconds(75));      // past dwell
        svc.Push(new NavigationData(TestClock.New()));

        // The moored vessel drops on the second push; the active one
        // stays, and is resent where it has moved on to.
        await Assert.That(layer.Updates[1].Removed).IsEquivalentTo(new[] { "vessels.urn:mrn:imo:mmsi:111" });
        await Assert.That(layer.V(1).Single().Context).EndsWith("222");
    }

    [Test]
    public async Task HarborMode_KeepsADriftingBeacon_LabelledAlways()
    {
        // An AIS-MOB beacon drifts at 0.05 m/s off the marina: it reads as
        // moored, like the hull on the pontoon beside it. Harbour mode
        // hides the hull and keeps the beacon, labelled through it.
        var time = TestClock.New();
        var store = TestAis.Store(time);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:972123456", 47.0, 8.0, sog: 0.05);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.001, sog: 0.05, name: "Pontoon");

        var settings = new FakeSettings { HarborMode = true };
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer, settings, new MooredVesselTracker(), time);

        svc.Push(new NavigationData(TestClock.New()));
        time.Advance(TimeSpan.FromSeconds(61));      // past the 60 s dwell
        svc.Push(new NavigationData(TestClock.New()));

        // The delta drops the hull only; the unchanged beacon keeps the
        // label it was sent with.
        await Assert.That(layer.Updates[1].Removed).IsEquivalentTo(new[] { "vessels.urn:mrn:imo:mmsi:111" });
        var beacon = layer.V(0).First(v => v.Context.EndsWith("972123456"));
        await Assert.That(beacon.Label).IsEqualTo(AisLabel.Always);
    }

    [Test]
    public async Task DisplayName_Transitions_From_Mmsi_To_Name_When_Name_Arrives()
    {
        // Helm-feedback: an AIS marker that initially shows the MMSI in
        // its on-chart label is expected to flip to the vessel name once
        // AIS Type 5 / 24 static delivers it on a subsequent delta. This
        // pins the C# side of that transition - if `name` later stops
        // overriding `mmsi` in the displayName fallback chain (rename,
        // bug, future refactor), this test catches it before the
        // chart sees the broken payload.
        var store = TestAis.Store();
        const string ctx = "vessels.urn:mrn:imo:mmsi:211234567";

        // Tick 1: position-only, no name yet (typical first delta for an
        // AIS target before the static message arrives).
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply(ctx, "navigation.position", pos);
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer);
        svc.Push(new NavigationData(TestClock.New()));
        var firstName = layer.V(0)[0].Static!.DisplayName;

        // Tick 2: name delta arrives (AIS Type 5 static). MUST override
        // the MMSI fallback on the next push.
        store.Apply(ctx, "name", "Salty Breeze");
        svc.Push(new NavigationData(TestClock.New()));
        var secondName = layer.V(1)[0].Static!.DisplayName;

        await Assert.That(firstName).IsEqualTo("211234567");
        await Assert.That(secondName).IsEqualTo("Salty Breeze");
    }

    [Test]
    public async Task Payload_Has_The_Expected_Shape()
    {
        // One vessel with the fields the chart draws from.
        var store = TestAis.Store();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "Test Boat");
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer);

        svc.Push(new NavigationData(TestClock.New()));

        // A representative subset of the fields.
        var entry = layer.V(0)[0];
        await Assert.That(entry.Context).IsEqualTo("vessels.urn:mrn:imo:mmsi:111");
        await Assert.That(entry.Lat).IsEqualTo(47.0);
        await Assert.That(entry.Lon).IsEqualTo(8.0);
        await Assert.That(entry.Static!.DisplayName).IsEqualTo("Test Boat");
        await Assert.That(entry.Static.Title).IsEqualTo("Test Boat");
        await Assert.That(entry.Static.Radar).IsFalse();
        await Assert.That(entry.CpaThreat).IsEqualTo(Cpa.Threat.None);
        await Assert.That(entry.MarkerTone).IsEqualTo(AisTone.Ship);
        await Assert.That(entry.Label).IsEqualTo(AisLabel.Declutter);
    }

    [Test]
    public async Task ChipClassifier_Anchored_JudgesOnTheSwingCircle()
    {
        // At anchor with a 60 m swing radius, two slow boats motoring past
        // at 2 kn: one 40 m off (inside the circle) paints, one 90 m off
        // (outside it, inside the underway warning distance) doesn't.
        const double ownLat = 47.0, ownLon = 8.0;
        double mPerDegLon = 111_320.0 * Math.Cos(ownLat * Math.PI / 180.0);
        var store = TestAis.Store();
        // Both 100 m south of the yacht heading north at 1 m/s: 100 s out.
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", ownLat - 100 / 111_320.0, ownLon + 40 / mPerDegLon,
            sog: 1.0, cog: 0.0);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", ownLat - 100 / 111_320.0, ownLon + 90 / mPerDegLon,
            sog: 1.0, cog: 0.0);
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(ownLat, ownLon);
        nav.Apply("navigation.speedOverGround", 0.3);    // swinging
        nav.Apply("navigation.courseOverGroundTrue", 2.0);
        nav.ApplyAnchorPosition(ownLat, ownLon);
        nav.Apply("navigation.anchor.maxRadius", 60.0);
        var layer = new FakeAisLayer();

        NewService(store, layer).Push(nav);

        var byCtx = layer.V(0).ToDictionary(v => v.Context, v => v.CpaThreat);
        await Assert.That(byCtx["vessels.urn:mrn:imo:mmsi:111"]).IsEqualTo(Cpa.Threat.Alarm);
        await Assert.That(byCtx["vessels.urn:mrn:imo:mmsi:222"]).IsEqualTo(Cpa.Threat.None);
    }

    // --- Push resilience pins ------------------------------------------
    //
    // Hardening against these failure modes:
    // a) a single bad vessel record blowing up the whole tick
    // b) the cache committing before the work succeeds, swallowing
    //    failed pushes and freezing the map on stale data
    // A failing push must not empty the chart for the rest of the session.

    [Test]
    public async Task A_Target_That_Cannot_Be_Rated_Does_Not_Take_The_Others_Off_The_Chart()
    {
        var store = TestAis.Store();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", 47.1, 8.1);
        var layer = new FakeAisLayer();
        var svc = NewServiceWith(store, layer, null, new MooredVesselTracker(), null, null, null, null,
            new FailingFor("vessels.urn:mrn:imo:mmsi:111"));
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(47.0, 8.0);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.speedOverGround", 5.0);

        svc.Push(nav);

        await Assert.That(layer.V(0).Select(v => v.Context)).IsEquivalentTo(new[] { "vessels.urn:mrn:imo:mmsi:222" });
    }

    /// <summary>The plotter's own judgement, which fails for one
    /// target.</summary>
    private sealed class FailingFor(string context) : ICpaThreatEvaluator
    {
        private readonly CpaThreatEvaluator _real = new(new MooredVesselTracker());

        /// <summary>The targets of the last cleanup.</summary>
        public string[] Kept { get; private set; } = [];

        public CpaAssessment Assess(AisVessel v, in CpaOwnState own, DateTime now) =>
            v.Context == context ? throw new InvalidOperationException("simulated") : _real.Assess(v, own, now);

        public Colregs.Category EncounterOf(string context, DateTime now) => _real.EncounterOf(context, now);

        public void Cleanup(IReadOnlyCollection<AisVessel> vessels)
        {
            Kept = [.. vessels.Select(v => v.Context)];
            _real.Cleanup(vessels);
        }
    }

    [Test]
    public async Task A_Failed_Push_Does_Not_Commit_The_Cache_And_The_Next_Tick_Retries()
    {
        // Cache-commit ordering: if the skip-when-unchanged cache
        // is written BEFORE the layer call and
        // the call throws, the next tick skips (because the cache
        // says "we already pushed this state") and the map freezes
        // on stale data until something else changes. Pin: a failed
        // first push leaves the cache in the
        // pre-push state so the next tick retries.
        var store = TestAis.Store();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0);
        var layer = new FakeAisLayer();
        layer.Answer = _ => layer.Updates.Count > 1 ? true : throw new InvalidOperationException("simulated failure of one push");
        var svc = NewService(store, layer);
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(47.0, 8.0);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.speedOverGround", 5.0);

        // First push: throws inside Update. The outer catch swallows.
        svc.Push(nav);
        await Assert.That(layer.Updates.Count).IsEqualTo(1);

        // Second push: identical inputs. If the cache had committed,
        // the skip-optimisation would short-circuit to 0 calls. With
        // the deferred commit, the real push runs.
        svc.Push(nav);
        await Assert.That(layer.Updates.Count).IsEqualTo(2)
            .Because("a failed push must NOT poison the skip cache");
        await Assert.That(layer.Updates[1].IsFull).IsTrue()
            .Because("after a failure the renderer's state is unknown");
    }

    [Test]
    public async Task A_Push_That_Throws_Does_Not_Take_The_Page_Down()
    {
        // An exception that left the push would trip Blazor's renderer error
        // UI and empty the chart.
        var store = TestAis.Store();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0);
        var layer = new FakeAisLayer { Answer = _ => throw new InvalidOperationException("simulated") };
        var svc = NewService(store, layer);

        // Must not throw out. The handled-and-recovered diagnostic
        // goes to Console.WriteLine; this assertion just pins the
        // no-throw contract.
        svc.Push(new NavigationData(TestClock.New()));
        await Assert.That(layer.Updates.Count).IsEqualTo(1);
    }

    // --- Threat-band integration pins ---------------------------------
    // The bands are unit-tested in CpaZonesTests / CpaThreatEvaluatorTests;
    // these tests pin that the plumbing through the push ends up
    // writing the right value into the payload.

    [Test]
    public async Task Push_UsesTrueOwnCourse_WhenHelmPrefersMagnetic()
    {
        // AIS COG is true; own COG must be true too. A 20 deg magnetic
        // offset on a 1.5 km head-on closer would push projected CPA to
        // ~0.14 nm (outside the 0.1 nm alarm tier).
        const double ownLat = 47.0, ownLon = 8.0;
        var store = TestAis.Store();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat + 1500 / 111320.0, ownLon, sog: 5.0, cog: Math.PI);
        var nav = new NavigationData(TestClock.New()) { PreferMagneticCourse = true };
        nav.ApplyPosition(ownLat, ownLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.courseOverGroundMagnetic", 20 * Math.PI / 180);
        nav.Apply("navigation.speedOverGround", 5.0);
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer);

        svc.Push(nav);

        await Assert.That(layer.V(0)[0].CpaThreat).IsEqualTo(Cpa.Threat.Alarm);
    }

    [Test]
    public async Task Push_FixTooOldToProject_GetsNoThreat()
    {
        // Same alarm-tier geometry, but the target's last fix is older
        // than AisDeadReckoning.MaxProjectionAge: the chip must agree
        // with CpaAlarmRule and drop the CPA rather than draw one from
        // a position the target left minutes ago.
        const double ownLat = 47.0, ownLon = 8.0;
        var now = TestClock.FixedUtcNow;
        var store = TestAis.Store();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat + 555.6 / 111320.0, ownLon, sog: 5.0, cog: Math.PI);
        store.GetVessels()[0].PositionUpdatedUtc =
            now - OnaPlotter.Utilities.AisDeadReckoning.MaxProjectionAge - TimeSpan.FromSeconds(1);
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(ownLat, ownLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.speedOverGround", 5.0);
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer, time: new FakeTimeProvider(new DateTimeOffset(now)));

        svc.Push(nav);

        await Assert.That(layer.V(0)[0].CpaThreat).IsEqualTo(Cpa.Threat.None);
    }

    [Test]
    public async Task Push_NonThreatVessel_HasNullColregsLabels()
    {
        // COLREGS is lazy: only computed when threat is
        // Warn or Alarm. Pin that the lazy path means popups
        // for non-threats see null labels (the popup then
        // suppresses the COLREGS row entirely - correct, since the
        // rules apply to closing encounters). Use a parallel-course
        // vessel so the threat is provably None.
        const double ownLat = 47.0, ownLon = 8.0;
        var store = TestAis.Store();
        double metresPerDegLon = 111_320.0 * Math.Cos(ownLat * Math.PI / 180.0);
        double dLon = (1.0 * 1852.0) / metresPerDegLon;
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat, ownLon + dLon, sog: 5.0, cog: 0.0);

        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(ownLat, ownLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.speedOverGround", 5.0);
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer);

        svc.Push(nav);

        await Assert.That(layer.V(0)[0].CpaThreat).IsEqualTo(Cpa.Threat.None);
        await Assert.That(layer.V(0)[0].ColregsLabel).IsNull();
        await Assert.That(layer.V(0)[0].ColregsRole).IsNull();
    }

    // --- chips follow the server's alarms and the snoozes --------------
    // How a target is rated is in TargetThreatsTests; here, that a change of
    // it reaches the chart.

    private const string PluginTarget = "vessels.urn:mrn:imo:mmsi:111";
    private const string PluginPath = CollisionAlertPaths.Prefix + "urn:mrn:imo:mmsi:111";

    /// <summary>Own ship at 47N 8E heading north at 5 m/s, and one target:
    /// head-on (local alarm tier) or abreast on a parallel course (no
    /// local threat).</summary>
    private static (AisStore store, NavigationData nav) PluginScene(bool headOn)
    {
        const double ownLat = 47.0, ownLon = 8.0;
        var store = TestAis.Store();
        if (headOn)
        {
            SeedVessel(store, PluginTarget, ownLat + 555.6 / 111320.0, ownLon, sog: 5.0, cog: Math.PI);
        }
        else
        {
            double dLon = 1852.0 / (111_320.0 * Math.Cos(ownLat * Math.PI / 180.0));
            SeedVessel(store, PluginTarget, ownLat, ownLon + dLon, sog: 5.0, cog: 0.0);
        }
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(ownLat, ownLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.speedOverGround", 5.0);
        return (store, nav);
    }

    // --- chip and banner read one evaluator -------------------------------

    [Test]
    public async Task ChipAndBanner_AgreeThroughAFlicker()
    {
        // A crosser whose bow crossing wanders across the alarm distance
        // (0.25 nm) with COG noise. The rule and the chart share
        // the evaluator, so whatever the hysteresis decides, the chip
        // shows what the banner shows, sample by sample.
        const double ownLat = 47.0, ownLon = 8.0;
        var tracker = new MooredVesselTracker();
        var evaluator = new CpaThreatEvaluator(tracker);
        var rule = TestCpaRule.Create(tracker: tracker, evaluator: evaluator);
        var time = TestClock.New();
        var store = TestAis.Store(time);
        var layer = new FakeAisLayer();
        var settings = new FakeSettings();
        var svc = NewServiceWith(store, layer, settings, tracker, time, null, null, null, evaluator);
        var nav = OwnAt(ownLat, ownLon);
        var mismatches = new List<string>();
        var banners = new List<Cpa.Threat>();
        double[] aheadNm = [0.24, 0.27, 0.24, 0.29, 0.31, 0.24];
        for (int i = 0; i < aheadNm.Length; i++)
        {
            time.Advance(TimeSpan.FromSeconds(2));
            var now = time.GetUtcNow().UtcDateTime;
            SeedCrosserAhead(store, "vessels.urn:mrn:imo:mmsi:111", ownLat, ownLon, aheadNm[i] * 1852);
            var alarms = rule.CheckMany(new AlarmEvaluationContext(nav, store.GetVessels(), settings, now, _ => false)).ToList();
            svc.Push(nav);
            Cpa.Threat banner = alarms.Count == 0 ? Cpa.Threat.None : alarms[0].Severity == AlarmSeverity.Danger ? Cpa.Threat.Alarm : Cpa.Threat.Warn;
            // Deltas carry only changed vessels: the newest one sent.
            Cpa.Threat chip = layer.Updates.SelectMany(u => u.Vessels).Last().CpaThreat;
            banners.Add(banner);
            if (banner != chip) mismatches.Add($"{aheadNm[i]} nm: banner {banner}, chip {chip}");
        }
        await Assert.That(mismatches).IsEmpty();
        await Assert.That(string.Join(",", banners)).IsEqualTo("Alarm,Alarm,Alarm,Alarm,Warn,Alarm")
            .Because("held through 0.27 / 0.29 nm, released past 0.30 nm");
    }

    [Test]
    public async Task SnoozedBoat_LocalAlarm_CappedAtWarning_OffersUnsnooze()
    {
        var (store, nav) = PluginScene(headOn: true);
        var until = TestClock.FixedUtcNow.AddMinutes(10);
        var snoozes = new FakeSnoozeLedger();
        snoozes.Snooze(PluginTarget, until);
        var layer = new FakeAisLayer();
        NewService(store, layer, snoozes: snoozes).Push(nav);

        var v = layer.V(0)[0];
        await Assert.That(v.CpaThreat).IsEqualTo(Cpa.Threat.Warn);
        await Assert.That(v.Pulse).IsFalse();
        await Assert.That(v.MarkerTone).IsEqualTo(AisTone.Ship);
        await Assert.That(v.Snoozable).IsFalse()
            .Because("the popup offers Unsnooze instead");
        await Assert.That(v.SnoozedUntil).IsEqualTo(TestClock.FixedUtcNow.AddMinutes(10));
    }

    [Test]
    public async Task SnoozedBuddy_CarriesNoSnoozeField()
    {
        var (store, nav) = PluginScene(headOn: true);
        store.UpdateBuddies(new[] { PluginTarget });
        var snoozes = new FakeSnoozeLedger();
        snoozes.Snooze(PluginTarget, TestClock.FixedUtcNow.AddMinutes(10));
        var layer = new FakeAisLayer();
        NewService(store, layer, snoozes: snoozes).Push(nav);

        await Assert.That(layer.V(0)[0].SnoozedUntil).IsNull();
    }

    [Test]
    public async Task Unsnooze_RepaintsWithinTheSkipWindow()
    {
        var (store, nav) = PluginScene(headOn: true);
        var snoozes = new FakeSnoozeLedger();
        snoozes.Snooze(PluginTarget, TestClock.FixedUtcNow.AddMinutes(10));
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer, snoozes: snoozes);
        svc.Push(nav);
        snoozes.Unsnooze(PluginTarget);
        svc.Push(nav);

        await Assert.That(layer.Updates.Count).IsEqualTo(2);
        await Assert.That(layer.V(1)[0].CpaThreat).IsEqualTo(Cpa.Threat.Alarm);
        await Assert.That(layer.V(1)[0].Snoozable).IsTrue();
    }

    [Test]
    public async Task HarborMode_KeepsAMooredBoatThePluginAlarmsOn()
    {
        // The banner sounds for the plugin's alarm whatever Harbor mode
        // hides; the hull must stay on the chart. Other moored boats go.
        var time = TestClock.New();
        var store = TestAis.Store(time);
        SeedVessel(store, PluginTarget, 47.0, 8.0, sog: 0.05);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", 47.001, 8.0, sog: 0.05);
        var notifications = new ServerNotificationStore(TestClock.New());
        notifications.Apply(PluginPath, "alarm", "m");
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer, new FakeSettings { HarborMode = true }, new MooredVesselTracker(), time,
            notifications: notifications);

        svc.Push(new NavigationData(TestClock.New()));
        time.Advance(TimeSpan.FromSeconds(75));      // past the moored dwell
        svc.Push(new NavigationData(TestClock.New()));

        await Assert.That(layer.Updates[1].Removed).IsEquivalentTo(new[] { "vessels.urn:mrn:imo:mmsi:222" });

        notifications.Clear(PluginPath);              // risk over: hidden again
        svc.Push(new NavigationData(TestClock.New()));
        await Assert.That(layer.Updates[2].Removed).IsEquivalentTo(new[] { PluginTarget });
    }

    // --- Wire protocol: full snapshot, then versioned deltas ----------

    private static NavigationData OwnAt(double lat, double lon, double cog = 0.0, double sog = 5.0)
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(lat, lon);
        nav.Apply("navigation.courseOverGroundTrue", cog);
        nav.Apply("navigation.speedOverGround", sog);
        return nav;
    }

    [Test]
    public async Task FirstPush_IsFullSnapshot_WithStaticAndTrail()
    {
        var store = TestAis.Store();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "A");
        var layer = new FakeAisLayer();
        NewService(store, layer).Push(new NavigationData(TestClock.New()));

        var u = layer.Updates[0];
        await Assert.That(u.IsFull).IsTrue();
        await Assert.That(u.Seq).IsEqualTo(1);
        await Assert.That(u.V0().Static).IsNotNull();
        await Assert.That(u.V0().Trail).IsEquivalentTo(new[] { 47.0, 8.0 });
        await Assert.That(u.V0().TrailAppend).IsNull();
    }

    [Test]
    public async Task UnchangedTick_SendsNothing_EvenAfterSkipWindow()
    {
        // Nothing moved: the skip gate elides the build inside the
        // window, and past it the diff is empty, so no push.
        var time = TestClock.New();
        var store = TestAis.Store(time);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "A");
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer, time: time);

        svc.Push(new NavigationData(TestClock.New()));
        svc.Push(new NavigationData(TestClock.New()));
        time.Advance(AisLayerController.MaxSkipInterval + TimeSpan.FromSeconds(1));
        svc.Push(new NavigationData(TestClock.New()));

        await Assert.That(layer.Updates.Count).IsEqualTo(1);
    }

    /// <summary>What a push reads that a rating does not depend on.</summary>
    public static IEnumerable<Func<(string, Action<TargetScene>)>> OtherChanges()
    {
        yield return () => ("target", s => s.Ais.Apply(s.Target, "name", "ALPHA"));
        yield return () => ("own position", s => s.Own.ApplyPosition(47.00001, 8.0));
        yield return () => ("own fix withdrawn", s => s.Own.Withdraw("navigation.position"));
        yield return () => ("own course", s => s.Own.Apply("navigation.courseOverGroundTrue", 0.01));
        yield return () => ("own speed", s => s.Own.Apply("navigation.speedOverGround", 5.1));
        yield return () => ("inactive after", s => s.Settings.AisInactiveMinutes++);
        yield return () => ("length of the COG vector", s => s.Settings.AisCogVectorMinutes++);
        yield return () => ("units", s => s.Units.Set(UnitSystem.ImperialUs));
        yield return () => ("course reference", s =>
        {
            s.Own.PreferMagneticCourse = true;
            s.Own.Apply("navigation.magneticVariation", 0.2);
        });
    }

    [Test]
    [MethodDataSource<TargetScene>(nameof(TargetScene.RatingChanges))]
    [MethodDataSource(nameof(OtherChanges))]
    public async Task AChangedInput_IsBuiltAtOnce(string what, Action<TargetScene> change)
    {
        var scene = new TargetScene(Cpa.Threat.Alarm);
        scene.Chart.Push(scene.Own);
        var first = scene.Now;
        scene.Time.Advance(TimeSpan.FromSeconds(1));
        scene.Chart.Push(scene.Own);
        await Assert.That(scene.Chart.LatestTargets.BuiltAtUtc).IsEqualTo(first).Because("nothing changed yet");

        change(scene);
        scene.Chart.Push(scene.Own);

        await Assert.That(scene.Chart.LatestTargets.BuiltAtUtc).IsEqualTo(scene.Now).Because(what);
    }

    [Test]
    public async Task AClockSetBack_DoesNotStopTheBuilds()
    {
        var scene = new TargetScene(Cpa.Threat.None);
        scene.Chart.Push(scene.Own);
        scene.Time.AdjustTime(scene.Time.GetUtcNow().AddHours(-1));

        scene.Chart.Push(scene.Own);

        await Assert.That(scene.Chart.LatestTargets.BuiltAtUtc).IsEqualTo(scene.Now);
    }

    [Test]
    public async Task FadingVessel_IsSentAgain_OnceItsOpacityMakesAStep()
    {
        var time = TestClock.New();
        var store = TestAis.Store(time);
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:111", "navigation.position", pos, time.GetUtcNow().UtcDateTime.AddSeconds(-83));
        var layer = new FakeAisLayer();
        var settings = new FakeSettings { AisInactiveMinutes = 5, AisRemoveMinutes = 10 };
        var svc = NewService(store, layer, settings, time: time);

        svc.Push(new NavigationData(TestClock.New()));
        time.Advance(TimeSpan.FromSeconds(17));
        svc.Push(new NavigationData(TestClock.New()));
        await Assert.That(layer.Updates.Select(u => u.V0().Opacity)).IsEquivalentTo([0.85]);

        time.Advance(TimeSpan.FromSeconds(17));
        svc.Push(new NavigationData(TestClock.New()));
        await Assert.That(layer.Updates.Select(u => u.V0().Opacity)).IsEquivalentTo([0.85, 0.8]);
    }

    [Test]
    public async Task MovedVessel_SentAsDelta_WithoutStatic_WithTrailAppend()
    {
        var store = TestAis.Store();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "A");
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", 47.5, 8.5, name: "B");
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer);
        svc.Push(new NavigationData(TestClock.New()));

        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.001, 8.0);
        svc.Push(new NavigationData(TestClock.New()));

        var u = layer.Updates[1];
        await Assert.That(u.IsFull).IsFalse();
        await Assert.That(u.BaseSeq).IsEqualTo(layer.Updates[0].Seq);
        await Assert.That(u.Vessels.Length).IsEqualTo(1);
        var v = u.V0();
        await Assert.That(v.Context).IsEqualTo("vessels.urn:mrn:imo:mmsi:111");
        await Assert.That(v.Lat).IsEqualTo(47.001);
        await Assert.That(v.Static).IsNull()
            .Because("identity fields are unchanged");
        await Assert.That(v.Trail).IsNull();
        await Assert.That(v.TrailAppend).IsEquivalentTo(new[] { 47.001, 8.0 })
            .Because("only the new trail point goes on the wire");
    }

    [Test]
    public async Task TwoVesselsGoingAtOnce_AreBothRemoved()
    {
        var time = TestClock.New();
        var store = TestAis.Store(time);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", 47.5, 8.5);
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer, new FakeSettings { AisRemoveMinutes = 10 }, time: time);
        svc.Push(new NavigationData(TestClock.New()));

        store.Evict("vessels.urn:mrn:imo:mmsi:111");
        store.Evict("vessels.urn:mrn:imo:mmsi:222");
        svc.Push(new NavigationData(TestClock.New()));

        await Assert.That(layer.Updates[1].Removed)
            .IsEquivalentTo(["vessels.urn:mrn:imo:mmsi:111", "vessels.urn:mrn:imo:mmsi:222"]);
    }

    [Test]
    public async Task AVesselBackAfterLeavingTheChart_StartsANewTrail()
    {
        const string boat = "vessels.urn:mrn:imo:mmsi:111";
        var time = TestClock.New();
        var store = TestAis.Store(time);
        SeedVessel(store, boat, 47.0, 8.0, sog: 0.05);
        var settings = new FakeSettings { HarborMode = true };
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer, settings, new MooredVesselTracker(), time);
        svc.Push(new NavigationData(TestClock.New()));
        time.Advance(TimeSpan.FromSeconds(75));      // past the moored dwell

        // Harbor mode takes the moored boat off the chart, until it is off.
        SeedVessel(store, boat, 47.001, 8.0, sog: 0.05);
        svc.Push(new NavigationData(TestClock.New()));
        settings.HarborMode = false;
        time.Advance(AisLayerController.MaxSkipInterval);
        svc.Push(new NavigationData(TestClock.New()));

        await Assert.That(layer.Updates[^1].V0().Trail).IsEquivalentTo(new[] { 47.001, 8.0 });
    }

    [Test]
    public async Task TheJudgement_IsToldWhichTargetsAreLeft()
    {
        var store = TestAis.Store();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0);
        var evaluator = new FailingFor("");
        var svc = NewServiceWith(store, new FakeAisLayer(), null, new MooredVesselTracker(), null, null, null, null, evaluator);
        svc.Push(new NavigationData(TestClock.New()));
        await Assert.That(evaluator.Kept).IsEquivalentTo(["vessels.urn:mrn:imo:mmsi:111"]);

        store.Evict("vessels.urn:mrn:imo:mmsi:111");
        svc.Push(new NavigationData(TestClock.New()));

        await Assert.That(evaluator.Kept).IsEmpty();
    }

    [Test]
    public async Task AFullSkipWindowOld_IsBuiltAgain()
    {
        var scene = new TargetScene(Cpa.Threat.None);
        scene.Chart.Push(scene.Own);
        scene.Time.Advance(AisLayerController.MaxSkipInterval);

        scene.Chart.Push(scene.Own);

        await Assert.That(scene.Chart.LatestTargets.BuiltAtUtc).IsEqualTo(scene.Now);
    }

    [Test]
    public async Task RenamedVessel_ResendsStatic()
    {
        var store = TestAis.Store();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "Old");
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer);
        svc.Push(new NavigationData(TestClock.New()));

        store.Apply("vessels.urn:mrn:imo:mmsi:111", "name", "New");
        svc.Push(new NavigationData(TestClock.New()));

        await Assert.That(layer.Updates[1].V0().Static!.Title).IsEqualTo("New");
    }

    [Test]
    public async Task RefusedDelta_IsAnsweredWithFullSnapshot()
    {
        // The renderer does not hold the base of the delta: it
        // refuses and the service resends everything in the same tick.
        var store = TestAis.Store();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "A");
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", 47.5, 8.5, name: "B");
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer);
        svc.Push(new NavigationData(TestClock.New()));

        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.001, 8.0);
        layer.Refusals = 1;
        svc.Push(new NavigationData(TestClock.New()));

        await Assert.That(layer.Updates.Count).IsEqualTo(3);
        await Assert.That(layer.Updates[1].IsFull).IsFalse();
        await Assert.That(layer.Updates[2].IsFull).IsTrue();
        await Assert.That(layer.Updates[2].Vessels.Length).IsEqualTo(2);
        await Assert.That(layer.Updates[2].Vessels.All(v => v.Static is not null && v.Trail is not null)).IsTrue();
    }

    [Test]
    public async Task RefusedFullSnapshot_RetriesFullNextTick()
    {
        // A renderer deferring mid-drag on a slow client refuses even
        // the full snapshot; the next tick must not fall back to a delta.
        var store = TestAis.Store();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "A");
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer);
        layer.Refusals = 1;
        svc.Push(new NavigationData(TestClock.New()));
        svc.Push(new NavigationData(TestClock.New()));

        await Assert.That(layer.Updates.Count).IsEqualTo(2);
        await Assert.That(layer.Updates[1].IsFull).IsTrue();
    }

    [Test]
    public async Task AlarmTarget_ResolvesOverlayTonePulseAndPopupFields()
    {
        // Head-on closer ~0.3 nm ahead: alarm tier.
        const double ownLat = 47.0, ownLon = 8.0;
        var store = TestAis.Store();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat + 555.6 / 111320.0, ownLon, sog: 5.0, cog: Math.PI, name: "Closer");
        var layer = new FakeAisLayer();
        NewService(store, layer, new FakeSettings { OwnVesselType = Colregs.VesselType.Power }).Push(OwnAt(ownLat, ownLon));

        var v = layer.V(0)[0];
        await Assert.That(v.CpaThreat).IsEqualTo(Cpa.Threat.Alarm);
        await Assert.That(v.CpaOverlay).IsEqualTo(AisCpaOverlay.Alarm);
        await Assert.That(v.MarkerTone).IsEqualTo(AisTone.Danger);
        await Assert.That(v.VectorTone).IsEqualTo(AisTone.Ship)
            .Because("the COG vector keeps the identity colour in alarm");
        await Assert.That(v.Pulse).IsTrue();
        await Assert.That(v.Snoozable).IsTrue();
        await Assert.That(v.CpaPointLat).IsNotNull();
        await Assert.That(v.OwnCpaPointLat).IsNotNull();
        await Assert.That(v.Cpa).IsNotNull();
        await Assert.That(v.TcpaMin!.Value).IsGreaterThanOrEqualTo(0);
        await Assert.That(v.ColregsLabel).IsNotNull();
        await Assert.That(v.ColregsGiveWay).IsTrue()
            .Because("head-on: both vessels give way");
        await Assert.That(v.Range).IsEqualTo(new Figure(0.3, Unit.NauticalMiles, 2));
        await Assert.That(v.BearingText).IsEqualTo("0°T");
        await Assert.That(v.Sog).IsEqualTo(new Figure(9.7, Unit.Knots, 1));
        await Assert.That(v.CogText).IsEqualTo("180°T");
    }

    [Test]
    public async Task AnotherUnit_IsSentAtOnce_WithTheHullInIt()
    {
        var store = TestAis.Store();
        SeedVessel(store, "vessels.a", 47.01, 8, name: "ALPHA");
        store.Apply("vessels.a", "design.length", JsonSerializer.SerializeToElement(new { overall = 10.0 }));
        store.Apply("vessels.a", "design.beam", 3.0);
        var layer = new FakeAisLayer();
        var units = new FakeUnitPreferences();
        var sut = NewServiceWith(store, layer, null, new MooredVesselTracker(), null, null, null, null, units: units);
        var own = new NavigationData(TestClock.New());
        own.ApplyPosition(47, 8);
        sut.Push(own);
        await Assert.That(layer.V(0)[0].Static!.Subtitle).EndsWith("10.0 × 3.0 m");

        units.Set(UnitSystem.ImperialUs);
        sut.Push(own);

        await Assert.That(layer.Updates.Count).IsEqualTo(2);
        await Assert.That(layer.V(1)[0].Static!.Subtitle).EndsWith("32.8 × 9.8 ft");
        await Assert.That(layer.V(1)[0].Range).IsEqualTo(new Figure(0.69, Unit.Miles, 2));
    }

    [Test]
    public async Task PopupDirections_VariationArrives_RepushesWithoutAnAisChange()
    {
        // Nothing about the targets or the own fix changes; the first
        // variation alone must rewrite the popups' text.
        const double ownLat = 47.0, ownLon = 8.0;
        var store = TestAis.Store();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat + 555.6 / 111320.0, ownLon, sog: 5.0, cog: Math.PI, name: "Closer");
        var layer = new FakeAisLayer();
        var own = OwnAt(ownLat, ownLon);
        own.PreferMagneticCourse = true;
        var service = NewService(store, layer);
        service.Push(own);
        own.Apply("navigation.magneticVariation", 10 * Math.PI / 180);
        service.Push(own);

        await Assert.That(layer.Updates.Count).IsEqualTo(2);
        var last = layer.V(1);
        await Assert.That(last.Single().CogText).IsEqualTo("170°M");
    }

    [Test]
    public async Task WarnTarget_AmberOverlay_NoPulse()
    {
        // A crosser that passes 700 m ahead of the bow: outside the alarm
        // tier (0.25 nm), inside the warning tier (0.5 nm).
        const double ownLat = 47.0, ownLon = 8.0;
        var store = TestAis.Store();
        SeedCrosserAhead(store, "vessels.urn:mrn:imo:mmsi:111", ownLat, ownLon, aheadM: 700);
        var layer = new FakeAisLayer();
        NewService(store, layer).Push(OwnAt(ownLat, ownLon));

        var v = layer.V(0)[0];
        await Assert.That(v.CpaThreat).IsEqualTo(Cpa.Threat.Warn);
        await Assert.That(v.CpaOverlay).IsEqualTo(AisCpaOverlay.Warn);
        await Assert.That(v.Pulse).IsFalse();
        await Assert.That(v.MarkerTone).IsEqualTo(AisTone.Ship);
        await Assert.That(v.Snoozable).IsTrue();
    }

    [Test]
    public async Task NoOwnFix_NoRangeBearing_NoCpa()
    {
        var store = TestAis.Store();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0);
        var layer = new FakeAisLayer();
        NewService(store, layer).Push(new NavigationData(TestClock.New()));

        var v = layer.V(0)[0];
        await Assert.That(v.Range).IsNull();
        await Assert.That(v.BearingText).IsNull();
        await Assert.That(v.CpaOverlay).IsEqualTo(AisCpaOverlay.None);
        await Assert.That(v.Cpa).IsNull();
        await Assert.That(v.Snoozable).IsFalse();
    }

    [Test]
    public async Task AFishingVesselCrossing_IsGivenWayUnderSail()
    {
        const double ownLat = 47.0, ownLon = 8.0;
        const string context = "vessels.urn:mrn:imo:mmsi:111";
        var store = TestAis.Store();
        SeedCrosserAhead(store, context, ownLat, ownLon, aheadM: 100);
        store.Apply(context, "navigation.state", "fishing");
        var layer = new FakeAisLayer();
        NewService(store, layer, new FakeSettings { OwnVesselType = Colregs.VesselType.Sail }).Push(OwnAt(ownLat, ownLon));

        var v = layer.V(0)[0];
        await Assert.That(v.ColregsLabel).IsEqualTo("Crossing (S)");
        await Assert.That(v.ColregsRole).IsEqualTo("Give way");
        await Assert.That(v.ColregsGiveWay).IsTrue();
    }

    [Test]
    public async Task MagneticOnlyOwnCogWithoutVariation_AlarmsButDrawsNoOwnCpaPointOrColregs()
    {
        // Own COG published magnetic only, no variation: the alarm band
        // still uses it as an approximation (a warning off by the
        // variation beats none), but nothing is drawn or classified from
        // an uncorrected course: no own CPA point, no COLREGS label.
        const double ownLat = 47.0, ownLon = 8.0;
        var store = TestAis.Store();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat + 555.6 / 111320.0, ownLon, sog: 5.0, cog: Math.PI, name: "Closer");
        var layer = new FakeAisLayer();
        var own = new NavigationData(TestClock.New());
        own.ApplyPosition(ownLat, ownLon);
        own.Apply("navigation.courseOverGroundMagnetic", 0.0);
        own.Apply("navigation.speedOverGround", 5.0);
        NewService(store, layer).Push(own);

        var v = layer.V(0)[0];
        await Assert.That(v.CpaOverlay).IsEqualTo(AisCpaOverlay.Alarm);
        await Assert.That(v.OwnCpaPointLat).IsNull();
        await Assert.That(v.ColregsLabel).IsNull();
        await Assert.That(v.ColregsGiveWay).IsFalse();
    }

    [Test]
    public async Task MagneticOnlyOwnCogWithVariation_DrawsOwnCpaPointAndColregs()
    {
        const double ownLat = 47.0, ownLon = 8.0;
        var store = TestAis.Store();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat + 555.6 / 111320.0, ownLon, sog: 5.0, cog: Math.PI, name: "Closer");
        var layer = new FakeAisLayer();
        var own = new NavigationData(TestClock.New());
        own.ApplyPosition(ownLat, ownLon);
        own.Apply("navigation.courseOverGroundMagnetic", 0.0);
        own.Apply("navigation.magneticVariation", 0.0);
        own.Apply("navigation.speedOverGround", 5.0);
        NewService(store, layer, new FakeSettings { OwnVesselType = Colregs.VesselType.Power }).Push(own);

        var v = layer.V(0)[0];
        await Assert.That(v.OwnCpaPointLat).IsNotNull();
        await Assert.That(v.ColregsGiveWay).IsTrue();
    }

    // --- LatestTargets ----------------------------------------------------

    private static (string Context, Cpa.Threat Band, bool Beacon)[] Latest(AisLayerController svc)
    {
        var list = new List<(string, Cpa.Threat, bool)>();
        foreach (var t in svc.LatestTargets) list.Add((t.Payload.Context, t.Payload.CpaThreat, t.Static.IsBeacon));
        return [.. list.OrderBy(x => x.Item1)];
    }

    [Test]
    public async Task LatestTargets_Follow_Every_Build_Even_One_The_Renderer_Refused()
    {
        // The relative plot reads the targets from here and must see the
        // crosser close in and the AIS-MOB beacon appear, whatever the
        // chart answers.
        var time = TestClock.New();
        var store = TestAis.Store(time);
        double ownLat = 47.0, ownLon = 8.0;
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.2, 8.2, name: "Far");
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer, time: time);
        await Assert.That(svc.LatestTargets.Count).IsEqualTo(0);
        svc.Push(OwnAt(ownLat, ownLon));
        await Assert.That(Latest(svc)).IsEquivalentTo([("vessels.urn:mrn:imo:mmsi:111", Cpa.Threat.None, false)]);

        // Refused from now on.
        layer.Refusals = 10;
        time.Advance(TimeSpan.FromSeconds(10));
        SeedCrosserAhead(store, "vessels.urn:mrn:imo:mmsi:222", ownLat, ownLon, aheadM: 50);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:972000001", 47.001, 8.001);
        svc.Push(OwnAt(ownLat, ownLon));

        await Assert.That(Latest(svc)).IsEquivalentTo(
        [
            ("vessels.urn:mrn:imo:mmsi:111", Cpa.Threat.None, false),
            ("vessels.urn:mrn:imo:mmsi:222", Cpa.Threat.Alarm, false),
            ("vessels.urn:mrn:imo:mmsi:972000001", Cpa.Threat.None, true),
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task LatestTargets_Keeps_Every_Target_Through_A_Refused_Then_An_Accepted_Build()
    {
        var time = TestClock.New();
        var store = TestAis.Store(time);
        for (int i = 0; i < 20; i++) SeedVessel(store, $"vessels.urn:mrn:imo:mmsi:{100 + i}", 47 + i * 0.001, 8.0);
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer, time: time);
        layer.Refusals = 1;
        svc.Push(new NavigationData(TestClock.New()));
        await Assert.That(svc.LatestTargets.Count).IsEqualTo(20);
        time.Advance(TimeSpan.FromSeconds(10));
        svc.Push(new NavigationData(TestClock.New()));
        await Assert.That(svc.LatestTargets.Count).IsEqualTo(20);
        await Assert.That(Latest(svc).Distinct().Count()).IsEqualTo(20);
    }

    [Test]
    public async Task LatestTargets_Carry_When_They_Were_Built()
    {
        // The relative plot names an AIS picture that stopped updating.
        var start = TestClock.FixedUtcNow;
        var time = TestClock.New();
        var store = TestAis.Store(time);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "A");
        var layer = new FakeAisLayer();
        var svc = NewService(store, layer, time: time);
        await Assert.That(svc.LatestTargets.BuiltAtUtc).IsNull();

        svc.Push(new NavigationData(TestClock.New()));
        await Assert.That(svc.LatestTargets.BuiltAtUtc).IsEqualTo(start);

        // Refused builds count: the targets are that fresh.
        layer.Refusals = 2;
        time.Advance(TimeSpan.FromSeconds(10));
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.001, 8.0, name: "A");
        svc.Push(new NavigationData(TestClock.New()));
        await Assert.That(svc.LatestTargets.BuiltAtUtc).IsEqualTo(start.AddSeconds(10));
    }
}

internal static class AisUpdatePayloadTestExtensions
{
    public static AisVesselPayload V0(this AisUpdatePayload u) => u.Vessels[0];
}
