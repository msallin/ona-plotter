using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins the contract of <see cref="AisLayerController"/>:
/// payload-shape (the JS layer expects
/// specific field names), harbor-mode filter pass-through, and the
/// "no map yet" guard. The detailed CPA / COLREGS / palette /
/// harbour math has its own dedicated test suites.
/// </summary>
public class AisLayerControllerTests
{
    private sealed class FakeAisJs : IMapAisJs
    {
        public List<AisUpdatePayload> Updates { get; } = [];
        /// <summary>Renderer answers; true (accepted) once exhausted.</summary>
        public Queue<bool> Answers { get; } = new();

        /// <summary>Vessels of the Nth accepted-or-not update.</summary>
        public AisVesselPayload[] V(int n) => Updates[n].Vessels;

        public Task<bool> UpdateAisTargetsAsync(AisUpdatePayload update)
        {
            Updates.Add(update);
            return Task.FromResult(Answers.Count == 0 || Answers.Dequeue());
        }

        public Task SetAtonsAsync(AtonPayload[] atons) => Task.CompletedTask;
        public Task SetAtonsVisibleAsync(bool visible) => Task.CompletedTask;
        public Task SetAisLabelsVisibleAsync(bool visible) => Task.CompletedTask;
        public Task SetOwnMmsiAsync(string mmsi) => Task.CompletedTask;
        public Task SetOwnCallsignAsync(string callsign) => Task.CompletedTask;
        public Task SetHarborModeAsync(bool enabled) => Task.CompletedTask;
        public Task<bool> FocusVesselAsync(string context) => Task.FromResult(false);
    }

    /// <summary>Mutable time provider for the harbor-mode dwell test.
    /// Avoids dragging in <c>Microsoft.Extensions.Time.Testing</c> for
    /// a single Advance() call.</summary>
    private sealed class FakeTime : TimeProvider
    {
        private DateTimeOffset _now;
        public FakeTime(DateTime utc) { _now = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)); }
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private static AisLayerController NewService(
        AisStore store,
        IMapAisJs js,
        IAppSettings? settings = null,
        IMooredVesselTracker? tracker = null,
        TimeProvider? time = null,
        ICollisionAlertSource? source = null,
        ServerNotificationStore? notifications = null,
        ISnoozeLedger? snoozes = null) =>
        NewServiceWith(store, js, settings, tracker ?? new MooredVesselTracker(), time, source, notifications, snoozes);

    private static AisLayerController NewServiceWith(
        AisStore store, IMapAisJs js, IAppSettings? settings, IMooredVesselTracker tracker,
        TimeProvider? time, ICollisionAlertSource? source, ServerNotificationStore? notifications,
        ISnoozeLedger? snoozes, ICpaThreatEvaluator? evaluator = null) =>
        new(js, store, tracker, evaluator ?? new CpaThreatEvaluator(tracker), settings ?? new FakeSettings(),
            source ?? FakeCollisionAlertSource.None, notifications ?? new ServerNotificationStore(),
            snoozes ?? FakeSnoozeLedger.None,
            time ?? new FakeTime(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc)));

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
        var store = new AisStore();
        var js = new FakeAisJs();
        var svc = NewService(store, js);

        await svc.PushAsync(new NavigationData());

        await Assert.That(js.Updates.Count).IsEqualTo(1);
        await Assert.That(js.V(0).Length).IsEqualTo(0);
    }

    [Test]
    public async Task Push_Skips_Vessels_Without_Position()
    {
        // AisStore returns vessels with positions only, so a vessel
        // delta that arrives without lat/lon never makes it through.
        // This mirrors HarborAisFilter's bedrock guarantee.
        var store = new AisStore();
        store.Apply("vessels.urn:mrn:imo:mmsi:111", "name", "Ghost");
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", 47.0, 8.0, name: "Real");
        var js = new FakeAisJs();
        var svc = NewService(store, js);

        await svc.PushAsync(new NavigationData());

        await Assert.That(js.V(0).Length).IsEqualTo(1);
    }

    [Test]
    public async Task Harbor_Mode_Drops_Moored_Vessels()
    {
        // Settings.HarborMode flag enables the moored-vessel filter via
        // HarborAisFilter; a low-SOG vessel after the dwell window
        // should disappear from the snapshot.
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, sog: 0.05);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", 47.1, 8.1, sog: 5.0);

        var settings = new FakeSettings { HarborMode = true };
        var time = new FakeTime(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var tracker = new MooredVesselTracker();
        var js = new FakeAisJs();
        var svc = NewService(store, js, settings, tracker, time);

        await svc.PushAsync(new NavigationData());
        time.Advance(TimeSpan.FromSeconds(75));      // past dwell
        await svc.PushAsync(new NavigationData());

        // The moored vessel drops on the second push; the active one
        // stays and, being unchanged, isn't resent.
        await Assert.That(js.Updates[1].Removed).IsEquivalentTo(new[] { "vessels.urn:mrn:imo:mmsi:111" });
        await Assert.That(js.V(1).Any(v => v.Context.EndsWith("222"))).IsFalse();
    }

    [Test]
    public async Task HarborMode_KeepsADriftingBeacon_LabelledAlways()
    {
        // An AIS-MOB beacon drifts at 0.05 m/s off the marina: it reads as
        // moored, like the hull on the pontoon beside it. Harbour mode
        // hides the hull and keeps the beacon, labelled through it.
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:972123456", 47.0, 8.0, sog: 0.05);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.001, sog: 0.05, name: "Pontoon");

        var settings = new FakeSettings { HarborMode = true };
        var time = new FakeTime(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var js = new FakeAisJs();
        var svc = NewService(store, js, settings, new MooredVesselTracker(), time);

        await svc.PushAsync(new NavigationData());
        time.Advance(TimeSpan.FromSeconds(61));      // past the 60 s dwell
        await svc.PushAsync(new NavigationData());

        // The delta drops the hull only; the unchanged beacon keeps the
        // label it was sent with.
        await Assert.That(js.Updates[1].Removed).IsEquivalentTo(new[] { "vessels.urn:mrn:imo:mmsi:111" });
        var beacon = js.V(0).First(v => v.Context.EndsWith("972123456"));
        await Assert.That(beacon.Label).IsEqualTo(AisLabel.Always);
    }

    [Test]
    [Arguments("vessels.urn:mrn:imo:mmsi:970123456", AisLabel.Always)]   // SART
    [Arguments("vessels.urn:mrn:imo:mmsi:972123456", AisLabel.Always)]   // AIS-MOB
    [Arguments("vessels.urn:mrn:imo:mmsi:974123456", AisLabel.Always)]   // EPIRB
    [Arguments("vessels.urn:mrn:imo:mmsi:211234567", AisLabel.Declutter)]
    public async Task Label_BeaconAlways_OrdinaryVesselDeclutters(string context, AisLabel expected)
    {
        var store = new AisStore();
        SeedVessel(store, context, 47.0, 8.0);
        var js = new FakeAisJs();
        await NewService(store, js, new FakeSettings()).PushAsync(new NavigationData());

        await Assert.That(js.V(0)[0].Label).IsEqualTo(expected);
    }

    [Test]
    public async Task DisplayName_Transitions_From_Mmsi_To_Name_When_Name_Arrives()
    {
        // Helm-feedback: an AIS marker that initially shows the MMSI in
        // its on-chart label is expected to flip to the vessel name once
        // AIS Type 5 / 24 static delivers it on a subsequent delta. This
        // pins the C# side of that transition - if `name` later stops
        // overriding `mmsi` in the displayName fallback chain (rename,
        // bug, future refactor), this test catches it before the JS
        // layer sees the broken payload.
        var store = new AisStore();
        const string ctx = "vessels.urn:mrn:imo:mmsi:211234567";

        // Tick 1: position-only, no name yet (typical first delta for an
        // AIS target before the static message arrives).
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply(ctx, "navigation.position", pos);
        var js = new FakeAisJs();
        var svc = NewService(store, js);
        await svc.PushAsync(new NavigationData());
        var firstName = js.V(0)[0].Static!.DisplayName;

        // Tick 2: name delta arrives (AIS Type 5 static). MUST override
        // the MMSI fallback on the next push.
        store.Apply(ctx, "name", "Salty Breeze");
        await svc.PushAsync(new NavigationData());
        var secondName = js.V(1)[0].Static!.DisplayName;

        await Assert.That(firstName).IsEqualTo("211234567");
        await Assert.That(secondName).IsEqualTo("Salty Breeze");
    }

    [Test]
    public async Task Payload_Has_The_Expected_Shape_For_JS_Renderer()
    {
        // The JS side reads specific property names off each entry; if
        // the contract drifts, markers vanish silently. Walk one entry
        // via reflection so a renamed field shouts at compile time when
        // someone adds an enum entry.
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "Test Boat");
        var js = new FakeAisJs();
        var svc = NewService(store, js);

        await svc.PushAsync(new NavigationData());

        // Spot-check a representative subset of the fields the JS side
        // expects. With the typed AisVesselPayload these become direct
        // property reads instead of reflection probes; the property
        // existence is enforced at compile time. The wire-key contract
        // (camelCase) is enforced separately by the [JsonPropertyName]
        // annotations on the type itself.
        var entry = js.V(0)[0];
        await Assert.That(entry.Context).IsEqualTo("vessels.urn:mrn:imo:mmsi:111");
        await Assert.That(entry.Lat).IsEqualTo(47.0);
        await Assert.That(entry.Lon).IsEqualTo(8.0);
        await Assert.That(entry.Static!.DisplayName).IsEqualTo("Test Boat");
        await Assert.That(entry.Static.Title).IsEqualTo("Test Boat");
        await Assert.That(entry.Static.Radar).IsFalse();
        await Assert.That(entry.CpaThreat).IsEqualTo("none");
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
        var store = new AisStore();
        // Both 100 m south of the yacht heading north at 1 m/s: 100 s out.
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", ownLat - 100 / 111_320.0, ownLon + 40 / mPerDegLon,
            sog: 1.0, cog: 0.0);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", ownLat - 100 / 111_320.0, ownLon + 90 / mPerDegLon,
            sog: 1.0, cog: 0.0);
        var nav = new NavigationData();
        nav.ApplyPosition(ownLat, ownLon);
        nav.Apply("navigation.speedOverGround", 0.3);    // swinging
        nav.Apply("navigation.courseOverGroundTrue", 2.0);
        nav.ApplyAnchorPosition(ownLat, ownLon);
        nav.Apply("navigation.anchor.maxRadius", 60.0);
        var js = new FakeAisJs();

        await NewService(store, js).PushAsync(nav);

        var byCtx = js.V(0).ToDictionary(v => v.Context, v => v.CpaThreat);
        await Assert.That(byCtx["vessels.urn:mrn:imo:mmsi:111"]).IsEqualTo("alarm");
        await Assert.That(byCtx["vessels.urn:mrn:imo:mmsi:222"]).IsEqualTo("none");
    }

    [Test]
    public async Task Buddy_Vessels_Get_Star_Prefix()
    {
        // displayName = "★ NAME" when the vessel is on the buddy list.
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "Friend");
        store.UpdateBuddies(new[] { "vessels.urn:mrn:imo:mmsi:111" });
        var js = new FakeAisJs();
        var svc = NewService(store, js);

        await svc.PushAsync(new NavigationData());

        var entry = js.V(0)[0];
        await Assert.That(entry.Static!.DisplayName).IsEqualTo("★ Friend");
        await Assert.That(entry.Static.Title).IsEqualTo("★ Friend");
        await Assert.That(entry.MarkerTone).IsEqualTo(AisTone.Buddy);
        await Assert.That(entry.VectorTone).IsEqualTo(AisTone.Buddy);
    }

    // --- BuildSnapshot resilience pins --------------------------------
    //
    // Hardening against these failure modes:
    // a) NaN/Infinity slipping through AisStore poisoning JSInterop
    // b) a single bad vessel record blowing up the whole tick
    // c) the cache committing before the work succeeds, swallowing
    //    failed pushes and freezing the map on stale data
    // A failing JS-side push (rare but real - radar-overlay leak)
    // must not empty the chart for the rest of the session.

    [Test]
    public async Task BuildSnapshot_Skips_Vessel_With_NaN_Position_DoesNotPoisonOthers()
    {
        // AisStore.GetVessels filters null lat/lon, but a NaN slipping
        // through (manually-crafted delta, future schema migration)
        // would reach JSInterop, which throws "Cannot serialize NaN
        // to JSON" and dumps the entire snapshot. The per-vessel
        // finite gate skips the offender and keeps the rest.
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "Real");
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", 47.5, 8.5, name: "BadOne");
        // Manually corrupt the bad vessel's coords post-seed. AisStore's
        // ConcurrentDictionary exposes the live AisVessel instance via
        // GetVessels; we mutate it to simulate a NaN that slipped past
        // the nullable filter.
        var bad = store.GetVessels().First(v => v.Context.EndsWith("222"));
        bad.Latitude = double.NaN;

        var js = new FakeAisJs();
        var svc = NewService(store, js);
        await svc.PushAsync(new NavigationData());

        // Only the good vessel survives.
        await Assert.That(js.V(0).Length).IsEqualTo(1);
        await Assert.That(js.V(0)[0].Context).IsEqualTo("vessels.urn:mrn:imo:mmsi:111");
    }

    [Test]
    public async Task BuildSnapshot_Skips_Vessel_With_Infinity_Sog()
    {
        // Same defensive shape on SOG. NaN/Infinity in COG/SOG would
        // flow into Cpa.Compute (which guards) but ALSO into the
        // anonymous-payload write that JSInterop serialises - which
        // doesn't.
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "Real");
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", 47.5, 8.5, name: "BadSog");
        var bad = store.GetVessels().First(v => v.Context.EndsWith("222"));
        bad.SpeedOverGround = double.PositiveInfinity;

        var js = new FakeAisJs();
        var svc = NewService(store, js);
        await svc.PushAsync(new NavigationData());

        await Assert.That(js.V(0).Length).IsEqualTo(1);
        await Assert.That(js.V(0)[0].Context).IsEqualTo("vessels.urn:mrn:imo:mmsi:111");
    }

    [Test]
    public async Task PushAsync_OnInteropFailure_DoesNotCommitCache_NextTickRetries()
    {
        // Cache-commit ordering: if the skip-when-unchanged cache
        // (_lastPushed*) is written BEFORE the JS interop call and
        // the call throws, the next tick skips (because the cache
        // says "we already pushed this state") and the map freezes
        // on stale data until something else changes. Pin: a failed
        // first push leaves the cache in the
        // pre-push state so the next tick retries.
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0);
        var js = new ThrowOnceAisJs();
        var svc = NewService(store, js);
        var nav = new NavigationData();
        nav.ApplyPosition(47.0, 8.0);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.speedOverGround", 5.0);

        // First push: throws inside Update. The outer catch swallows.
        await svc.PushAsync(nav);
        await Assert.That(js.SuccessfulPushes).IsEqualTo(0);

        // Second push: identical inputs. If the cache had committed,
        // the skip-optimisation would short-circuit to 0 calls. With
        // the deferred commit, the real push runs.
        await svc.PushAsync(nav);
        await Assert.That(js.SuccessfulPushes).IsEqualTo(1)
            .Because("a failed push must NOT poison the skip cache");
        await Assert.That(js.Updates[0].IsFull).IsTrue()
            .Because("after a failure the renderer's state is unknown");
    }

    [Test]
    public async Task PushAsync_NonJsException_IsCaught_DoesNotPropagate()
    {
        // An outer catch narrowed to JSException lets an
        // InvalidOperationException from a stale Leaflet handle (e.g.
        // a leaked radar overlay) propagate, trip Blazor's renderer
        // error UI, and empty the chart. Pin that the catch is broad
        // enough to keep the page functional.
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0);
        var js = new ThrowAlwaysNonJsAisJs();
        var svc = NewService(store, js);

        // Must not throw out. The handled-and-recovered diagnostic
        // goes to Console.WriteLine; this assertion just pins the
        // no-throw contract.
        await svc.PushAsync(new NavigationData());
        await Assert.That(js.AttemptedPushes).IsEqualTo(1);
    }

    // --- Threat-band integration pins ---------------------------------
    // The bands are unit-tested in CpaZonesTests / CpaThreatEvaluatorTests;
    // these tests pin that the plumbing through BuildSnapshot ends up
    // writing the right wire-string into the JS-bound payload.

    [Test]
    public async Task BuildSnapshot_AlarmTier_GeometryProducesAlarmWireString()
    {
        // Target ~0.3 nm north of own boat, head-on closing at 5 m/s
        // each. Projected CPA ~ 0 nm; with default CpaAlarmNm = 0.1
        // and TcpaAlarmMin = 30, classification lands in the alarm
        // tier.
        const double ownLat = 47.0, ownLon = 8.0;
        // 0.3 nm = 555.6 m. dLat = 555.6 / 111320 = 0.00499 deg.
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat + 555.6 / 111320.0, ownLon, sog: 5.0, cog: Math.PI);

        var nav = new NavigationData();
        nav.ApplyPosition(ownLat, ownLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);   // due north
        nav.Apply("navigation.speedOverGround", 5.0);
        var js = new FakeAisJs();
        var svc = NewService(store, js);

        await svc.PushAsync(nav);

        await Assert.That(js.V(0)[0].CpaThreat).IsEqualTo("alarm");
    }

    [Test]
    public async Task BuildSnapshot_UsesTrueOwnCourse_WhenHelmPrefersMagnetic()
    {
        // AIS COG is true; own COG must be true too. A 20 deg magnetic
        // offset on a 1.5 km head-on closer would push projected CPA to
        // ~0.14 nm (outside the 0.1 nm alarm tier).
        const double ownLat = 47.0, ownLon = 8.0;
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat + 1500 / 111320.0, ownLon, sog: 5.0, cog: Math.PI);
        var nav = new NavigationData { PreferMagneticCourse = true };
        nav.ApplyPosition(ownLat, ownLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.courseOverGroundMagnetic", 20 * Math.PI / 180);
        nav.Apply("navigation.speedOverGround", 5.0);
        var js = new FakeAisJs();
        var svc = NewService(store, js);

        await svc.PushAsync(nav);

        await Assert.That(js.V(0)[0].CpaThreat).IsEqualTo("alarm");
    }

    [Test]
    public async Task BuildSnapshot_FixTooOldToProject_GetsNoThreat()
    {
        // Same alarm-tier geometry, but the target's last fix is older
        // than AisDeadReckoning.MaxProjectionAge: the chip must agree
        // with CpaAlarmRule and drop the CPA rather than draw one from
        // a position the target left minutes ago.
        const double ownLat = 47.0, ownLon = 8.0;
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat + 555.6 / 111320.0, ownLon, sog: 5.0, cog: Math.PI);
        store.GetVessels()[0].PositionUpdatedUtc =
            now - OnaPlotter.Utilities.AisDeadReckoning.MaxProjectionAge - TimeSpan.FromSeconds(1);
        var nav = new NavigationData();
        nav.ApplyPosition(ownLat, ownLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.speedOverGround", 5.0);
        var js = new FakeAisJs();
        var svc = NewService(store, js, time: new FakeTime(now));

        await svc.PushAsync(nav);

        await Assert.That(js.V(0)[0].CpaThreat).IsEqualTo("none");
    }

    [Test]
    public async Task BuildSnapshot_WarnTier_GeometryProducesWarnWireString()
    {
        // A crosser that passes 700 m ahead of the bow: outside the alarm
        // tier (0.25 nm), inside the warning tier (0.5 nm).
        const double ownLat = 47.0, ownLon = 8.0;
        var store = new AisStore();
        SeedCrosserAhead(store, "vessels.urn:mrn:imo:mmsi:111", ownLat, ownLon, aheadM: 700);

        var nav = new NavigationData();
        nav.ApplyPosition(ownLat, ownLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.speedOverGround", 5.0);
        var js = new FakeAisJs();
        var svc = NewService(store, js);

        await svc.PushAsync(nav);

        await Assert.That(js.V(0)[0].CpaThreat).IsEqualTo("warn");
    }

    [Test]
    public async Task BuildSnapshot_NonClosingVessel_ProducesNoneWireString()
    {
        // Parallel-course vessel at the same speed never closes.
        // Cpa.Compute returns null for parallel-same-velocity pairs,
        // which surfaces as Threat.None on the wire. Pin so the
        // chart stays quiet on convoy formations.
        const double ownLat = 47.0, ownLon = 8.0;
        var store = new AisStore();
        // Target 1 nm east, going due north at the same speed as own
        // -> they cruise abreast and never approach each other.
        double metresPerDegLon = 111_320.0 * Math.Cos(ownLat * Math.PI / 180.0);
        double dLon = (1.0 * 1852.0) / metresPerDegLon;
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat, ownLon + dLon, sog: 5.0, cog: 0.0);

        var nav = new NavigationData();
        nav.ApplyPosition(ownLat, ownLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.speedOverGround", 5.0);
        var js = new FakeAisJs();
        var svc = NewService(store, js);

        await svc.PushAsync(nav);

        await Assert.That(js.V(0)[0].CpaThreat).IsEqualTo("none");
    }

    [Test]
    public async Task BuildSnapshot_BuddyVessel_ProducesNoneWireString_EvenInAlarmTier()
    {
        // Same alarm-tier geometry as the band test above, but the
        // vessel is on the buddy list: the evaluator returns None for a
        // buddy, regardless of distance.
        const double ownLat = 47.0, ownLon = 8.0;
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat + 555.6 / 111320.0, ownLon, sog: 5.0, cog: Math.PI);
        store.UpdateBuddies(new[] { "vessels.urn:mrn:imo:mmsi:111" });

        var nav = new NavigationData();
        nav.ApplyPosition(ownLat, ownLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.speedOverGround", 5.0);
        var js = new FakeAisJs();
        var svc = NewService(store, js);

        await svc.PushAsync(nav);

        await Assert.That(js.V(0)[0].CpaThreat).IsEqualTo("none");
    }

    [Test]
    public async Task BuildSnapshot_NonThreatVessel_HasNullColregsLabels()
    {
        // COLREGS is lazy: only computed when threat is
        // Awareness or Alarm. Pin that the lazy path means popups
        // for non-threats see null labels (the JS popup then
        // suppresses the COLREGS row entirely - correct, since the
        // rules apply to closing encounters). Use a parallel-course
        // vessel so the threat is provably None.
        const double ownLat = 47.0, ownLon = 8.0;
        var store = new AisStore();
        double metresPerDegLon = 111_320.0 * Math.Cos(ownLat * Math.PI / 180.0);
        double dLon = (1.0 * 1852.0) / metresPerDegLon;
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat, ownLon + dLon, sog: 5.0, cog: 0.0);

        var nav = new NavigationData();
        nav.ApplyPosition(ownLat, ownLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.speedOverGround", 5.0);
        var js = new FakeAisJs();
        var svc = NewService(store, js);

        await svc.PushAsync(nav);

        await Assert.That(js.V(0)[0].CpaThreat).IsEqualTo("none");
        await Assert.That(js.V(0)[0].ColregsLabel).IsNull();
        await Assert.That(js.V(0)[0].ColregsRole).IsNull();
    }

    [Test]
    public async Task BuildSnapshot_ThreatVessel_PopulatesColregsLabels()
    {
        // The complementary pin: a vessel in the alarm tier gets
        // COLREGS labels populated. This exercises the lazy-COLREGS
        // path AND the head-on geometry classifier.
        const double ownLat = 47.0, ownLon = 8.0;
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat + 555.6 / 111320.0, ownLon, sog: 5.0, cog: Math.PI);

        var nav = new NavigationData();
        nav.ApplyPosition(ownLat, ownLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.speedOverGround", 5.0);
        var js = new FakeAisJs();
        var svc = NewService(store, js);

        await svc.PushAsync(nav);

        await Assert.That(js.V(0)[0].CpaThreat).IsEqualTo("alarm");
        await Assert.That(js.V(0)[0].ColregsLabel).IsNotNull();
        // Role can legitimately be null for indeterminate categories;
        // we just pin that the label landed (the head-on case maps
        // to "Head-on" - both vessels give way).
    }

    // --- chips follow the Collision Alerts plugin ----------------------
    // The chip turns red exactly when a CPA alarm can be raised for the
    // boat: by the plugin, or by the local rule for a boat the plugin
    // doesn't cover. Banner and chart never disagree.

    private const string PluginTarget = "vessels.urn:mrn:imo:mmsi:111";
    private const string PluginPath = CollisionAlertData.NotificationPathPrefix + "urn:mrn:imo:mmsi:111";

    /// <summary>Own ship at 47N 8E heading north at 5 m/s, and one target:
    /// head-on (local alarm tier) or abreast on a parallel course (no
    /// local threat).</summary>
    private static (AisStore store, NavigationData nav) PluginScene(bool headOn)
    {
        const double ownLat = 47.0, ownLon = 8.0;
        var store = new AisStore();
        if (headOn)
        {
            SeedVessel(store, PluginTarget, ownLat + 555.6 / 111320.0, ownLon, sog: 5.0, cog: Math.PI);
        }
        else
        {
            double dLon = 1852.0 / (111_320.0 * Math.Cos(ownLat * Math.PI / 180.0));
            SeedVessel(store, PluginTarget, ownLat, ownLon + dLon, sog: 5.0, cog: 0.0);
        }
        var nav = new NavigationData();
        nav.ApplyPosition(ownLat, ownLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.speedOverGround", 5.0);
        return (store, nav);
    }

    private static async Task<string> PushPluginScene(bool headOn, string? pluginState,
        bool covered = false, bool acknowledged = false, FakeSettings? settings = null)
    {
        var (store, nav) = PluginScene(headOn);
        var notifications = new ServerNotificationStore();
        if (pluginState is not null)
            notifications.Apply(PluginPath, pluginState, "Collision risk",
                status: new NotificationStatus(false, acknowledged, true, true, true));
        var source = new FakeCollisionAlertSource();
        if (covered) source.Covered.Add(PluginTarget);
        var js = new FakeAisJs();
        var svc = NewService(store, js, settings: settings, source: source, notifications: notifications);
        await svc.PushAsync(nav);
        return js.V(0)[0].CpaThreat;
    }

    [Test]
    public async Task PluginAlarm_PaintsRed_EvenWithoutLocalThreat()
    {
        await Assert.That(await PushPluginScene(headOn: false, "alarm", covered: true)).IsEqualTo("alarm");
    }

    [Test]
    public async Task PluginWarning_PaintsAwareness()
    {
        await Assert.That(await PushPluginScene(headOn: false, "warn", covered: true)).IsEqualTo("warn");
    }

    [Test]
    public async Task PluginWarning_Covered_CapsLocalAlarmAtAwareness()
    {
        // The plugin judges this boat and only warns; the local rule
        // stays silent, so the chip must not show red.
        await Assert.That(await PushPluginScene(headOn: true, "warn", covered: true)).IsEqualTo("warn");
    }

    [Test]
    public async Task Covered_NoNotification_CapsLocalAlarmAtAwareness()
    {
        await Assert.That(await PushPluginScene(headOn: true, null, covered: true)).IsEqualTo("warn");
    }

    [Test]
    public async Task NotCovered_LocalAlarmStands_WhateverThePluginSays()
    {
        // Paused or quiet plugin, or a warning from a plugin this plotter
        // isn't sure about: the local rule raises its own alarm, red chip.
        await Assert.That(await PushPluginScene(headOn: true, null, covered: false)).IsEqualTo("alarm");
        await Assert.That(await PushPluginScene(headOn: true, "warn", covered: false)).IsEqualTo("alarm");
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
        var time = new FakeTime(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var store = new AisStore(time);
        var js = new FakeAisJs();
        var settings = new FakeSettings();
        var svc = NewServiceWith(store, js, settings, tracker, time, null, null, null, evaluator);
        var nav = OwnAt(ownLat, ownLon);
        var mismatches = new List<string>();
        var banners = new List<string>();
        double[] aheadNm = [0.24, 0.27, 0.24, 0.29, 0.31, 0.24];
        for (int i = 0; i < aheadNm.Length; i++)
        {
            time.Advance(TimeSpan.FromSeconds(2));
            var now = time.GetUtcNow().UtcDateTime;
            SeedCrosserAhead(store, "vessels.urn:mrn:imo:mmsi:111", ownLat, ownLon, aheadNm[i] * 1852);
            var alarms = rule.CheckMany(new AlarmEvaluationContext(nav, store.GetVessels(), settings, now, _ => false)).ToList();
            await svc.PushAsync(nav);
            string banner = alarms.Count == 0 ? "none" : alarms[0].Severity == AlarmSeverity.Danger ? "alarm" : "warn";
            // Deltas carry only changed vessels: the newest one sent.
            string chip = js.Updates.SelectMany(u => u.Vessels).Last().CpaThreat;
            banners.Add(banner);
            if (banner != chip) mismatches.Add($"{aheadNm[i]} nm: banner {banner}, chip {chip}");
        }
        await Assert.That(mismatches).IsEmpty();
        await Assert.That(string.Join(",", banners)).IsEqualTo("alarm,alarm,alarm,alarm,warn,alarm")
            .Because("held through 0.27 / 0.29 nm, released past 0.30 nm");
    }

    // --- chips follow the helm's snooze and Harbor mode ---------------
    // A snoozed boat raises no banner from any CPA source, and Harbor mode
    // silences the local rule: the chip must not show red for either.

    [Test]
    public async Task SnoozedBoat_LocalAlarm_CappedAtWarning_OffersUnsnooze()
    {
        var (store, nav) = PluginScene(headOn: true);
        var until = new DateTime(2026, 1, 1, 12, 10, 0, DateTimeKind.Utc);
        var snoozes = new FakeSnoozeLedger();
        snoozes.Snooze(PluginTarget, until);
        var js = new FakeAisJs();
        await NewService(store, js, snoozes: snoozes).PushAsync(nav);

        var v = js.V(0)[0];
        await Assert.That(v.CpaThreat).IsEqualTo("warn");
        await Assert.That(v.Pulse).IsFalse();
        await Assert.That(v.MarkerTone).IsEqualTo(AisTone.Ship);
        await Assert.That(v.Snoozable).IsFalse()
            .Because("the popup offers Unsnooze instead");
        await Assert.That(v.SnoozedUntil).IsEqualTo("2026-01-01T12:10:00Z");
    }

    [Test]
    public async Task SnoozedBoat_PluginAlarm_CappedAtWarning()
    {
        var (store, nav) = PluginScene(headOn: false);
        var notifications = new ServerNotificationStore();
        notifications.Apply(PluginPath, "alarm", "Collision risk");
        var snoozes = new FakeSnoozeLedger();
        snoozes.Snooze(PluginTarget, new DateTime(2026, 1, 1, 12, 10, 0, DateTimeKind.Utc));
        var js = new FakeAisJs();
        await NewService(store, js, notifications: notifications, snoozes: snoozes).PushAsync(nav);

        await Assert.That(js.V(0)[0].CpaThreat).IsEqualTo("warn");
    }

    [Test]
    public async Task SnoozedBuddy_CarriesNoSnoozeField()
    {
        var (store, nav) = PluginScene(headOn: true);
        store.UpdateBuddies(new[] { PluginTarget });
        var snoozes = new FakeSnoozeLedger();
        snoozes.Snooze(PluginTarget, new DateTime(2026, 1, 1, 12, 10, 0, DateTimeKind.Utc));
        var js = new FakeAisJs();
        await NewService(store, js, snoozes: snoozes).PushAsync(nav);

        await Assert.That(js.V(0)[0].SnoozedUntil).IsNull();
    }

    [Test]
    public async Task Unsnooze_RepaintsWithinTheSkipWindow()
    {
        var (store, nav) = PluginScene(headOn: true);
        var snoozes = new FakeSnoozeLedger();
        snoozes.Snooze(PluginTarget, new DateTime(2026, 1, 1, 12, 10, 0, DateTimeKind.Utc));
        var js = new FakeAisJs();
        var svc = NewService(store, js, snoozes: snoozes);
        await svc.PushAsync(nav);
        snoozes.Unsnooze(PluginTarget);
        await svc.PushAsync(nav);

        await Assert.That(js.Updates.Count).IsEqualTo(2);
        await Assert.That(js.V(1)[0].CpaThreat).IsEqualTo("alarm");
        await Assert.That(js.V(1)[0].Snoozable).IsTrue();
    }

    [Test]
    public async Task HarborMode_LocalThreatPaintsNothing()
    {
        await Assert.That(await PushPluginScene(headOn: true, null,
            settings: new FakeSettings { HarborMode = true })).IsEqualTo("none");
    }

    [Test]
    public async Task HarborMode_PluginAlarmStillPaints()
    {
        await Assert.That(await PushPluginScene(headOn: false, "alarm", covered: true,
            settings: new FakeSettings { HarborMode = true })).IsEqualTo("alarm");
    }

    [Test]
    public async Task CapForSnooze_OnlyLowersTheAlarmBand()
    {
        await Assert.That(AisLayerController.CapForSnooze(Cpa.Threat.Alarm, snoozed: true)).IsEqualTo(Cpa.Threat.Warn);
        await Assert.That(AisLayerController.CapForSnooze(Cpa.Threat.Warn, snoozed: true)).IsEqualTo(Cpa.Threat.Warn);
        await Assert.That(AisLayerController.CapForSnooze(Cpa.Threat.None, snoozed: true)).IsEqualTo(Cpa.Threat.None);
        await Assert.That(AisLayerController.CapForSnooze(Cpa.Threat.Alarm, snoozed: false)).IsEqualTo(Cpa.Threat.Alarm);
    }

    [Test]
    public async Task AcknowledgedPluginAlarm_DoesNotPaint()
    {
        // Hidden by an acknowledge: the banner shows nothing for it.
        await Assert.That(await PushPluginScene(headOn: false, "alarm", acknowledged: true)).IsEqualTo("none");
    }

    private static async Task<string> PushDerivedDataScene(string state, FakeSettings? settings = null, bool acknowledged = false)
    {
        var (store, nav) = PluginScene(headOn: false);
        var notifications = new ServerNotificationStore();
        notifications.Apply(ClosestApproachPublishers.OtherPublisherKey(PluginPath, "derived-data"), state,
            "Crossing vessel", status: new NotificationStatus(false, acknowledged, true, true, false),
            targetRef: PluginTarget, source: "derived-data");
        var js = new FakeAisJs();
        var svc = NewService(store, js, settings: settings, source: new FakeCollisionAlertSource(), notifications: notifications);
        await svc.PushAsync(nav);
        return js.V(0)[0].CpaThreat;
    }

    [Test]
    [Arguments("alarm", "alarm")]
    [Arguments("warn", "warn")]
    public async Task DerivedDataAlarm_PaintsLikeTheBanner(string state, string chip)
    {
        // SK Derived Data's alarm shows in the banner as CPA; the chip
        // follows it, as for the plugin's.
        await Assert.That(await PushDerivedDataScene(state)).IsEqualTo(chip);
    }

    [Test]
    public async Task DerivedDataAlarm_PaintsEvenWithThePluginsAlarmsSwitchedOff()
    {
        // The CPA switch hides the plugin's alarms, not Derived Data's.
        var settings = new FakeSettings();
        settings.DisabledAlarmRulesSet.Add(AlarmRuleId.CollisionAlerts.PersistedKey()!);
        await Assert.That(await PushDerivedDataScene("alarm", settings)).IsEqualTo("alarm");
        await Assert.That(await PushDerivedDataScene("alarm", acknowledged: true)).IsEqualTo("none");
    }

    [Test]
    public async Task PluginAlarmsSwitchedOff_DoNotPaint()
    {
        var settings = new FakeSettings();
        settings.DisabledAlarmRulesSet.Add(AlarmRuleId.CollisionAlerts.PersistedKey()!);
        await Assert.That(await PushPluginScene(headOn: false, "alarm", settings: settings)).IsEqualTo("none");
    }

    [Test]
    public async Task PluginAlarm_OnRadarTarget_MapsToItsContext()
    {
        // The plugin keys a Mayara ARPA target as targets.radar:<rid>-<n>;
        // this plotter's context is radar.<rid>.<n>.
        const double ownLat = 47.0, ownLon = 8.0;
        var store = new AisStore();
        SeedVessel(store, "radar.nav1.17", ownLat + 0.01, ownLon, sog: 0.0, cog: 0.0);
        var nav = new NavigationData();
        nav.ApplyPosition(ownLat, ownLon);
        var notifications = new ServerNotificationStore();
        notifications.Apply(CollisionAlertData.NotificationPathPrefix + "radar:nav1-17", "alarm", "m");
        var js = new FakeAisJs();
        var svc = NewService(store, js, notifications: notifications);

        await svc.PushAsync(nav);

        await Assert.That(js.V(0).Single(v => v.Context == "radar.nav1.17").CpaThreat).IsEqualTo("alarm");
    }

    [Test]
    public async Task PluginAlarmArriving_RepaintsWithoutWaitingForAis()
    {
        // No AIS delta, own ship unchanged: the skip optimisation must
        // still notice a plugin alarm arming.
        var (store, nav) = PluginScene(headOn: false);
        var notifications = new ServerNotificationStore();
        var js = new FakeAisJs();
        var svc = NewService(store, js, notifications: notifications);
        await svc.PushAsync(nav);

        notifications.Apply(PluginPath, "alarm", "m");
        await svc.PushAsync(nav);

        await Assert.That(js.Updates.Count).IsEqualTo(2);
        await Assert.That(js.V(1).Single().CpaThreat).IsEqualTo("alarm");
    }

    [Test]
    public async Task HarborMode_KeepsAMooredBoatThePluginAlarmsOn()
    {
        // The banner sounds for the plugin's alarm whatever Harbor mode
        // hides; the hull must stay on the chart. Other moored boats go.
        var store = new AisStore();
        SeedVessel(store, PluginTarget, 47.0, 8.0, sog: 0.05);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", 47.001, 8.0, sog: 0.05);
        var notifications = new ServerNotificationStore();
        notifications.Apply(PluginPath, "alarm", "m");
        var time = new FakeTime(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var js = new FakeAisJs();
        var svc = NewService(store, js, new FakeSettings { HarborMode = true }, new MooredVesselTracker(), time,
            notifications: notifications);

        await svc.PushAsync(new NavigationData());
        time.Advance(TimeSpan.FromSeconds(75));      // past the moored dwell
        await svc.PushAsync(new NavigationData());

        await Assert.That(js.Updates[1].Removed).IsEquivalentTo(new[] { "vessels.urn:mrn:imo:mmsi:222" });

        notifications.Clear(PluginPath);              // risk over: hidden again
        await svc.PushAsync(new NavigationData());
        await Assert.That(js.Updates[2].Removed).IsEquivalentTo(new[] { PluginTarget });
    }

    [Test]
    public async Task QuietFlipAlone_Repaints()
    {
        // The plugin goes quiet (paused): it no longer covers the boat, so
        // the local alarm band shows red again, without any AIS delta.
        var (store, nav) = PluginScene(headOn: true);
        var source = new FakeCollisionAlertSource();
        source.Covered.Add(PluginTarget);
        var js = new FakeAisJs();
        var svc = NewService(store, js, source: source);
        await svc.PushAsync(nav);
        await Assert.That(js.V(0).Single().CpaThreat).IsEqualTo("warn");

        source.Covered.Clear();
        source.Quiet = CollisionAlertsQuiet.Paused;
        await svc.PushAsync(nav);

        await Assert.That(js.Updates.Count).IsEqualTo(2);
        await Assert.That(js.V(1).Single().CpaThreat).IsEqualTo("alarm");
    }

    [Test]
    [Arguments(Cpa.Threat.None, null, false, Cpa.Threat.None)]
    [Arguments(Cpa.Threat.Warn, null, true, Cpa.Threat.Warn)]
    [Arguments(Cpa.Threat.Alarm, null, false, Cpa.Threat.Alarm)]
    [Arguments(Cpa.Threat.Alarm, null, true, Cpa.Threat.Warn)]
    [Arguments(Cpa.Threat.None, AlarmSeverity.Warn, true, Cpa.Threat.Warn)]
    [Arguments(Cpa.Threat.Alarm, AlarmSeverity.Warn, true, Cpa.Threat.Warn)]
    [Arguments(Cpa.Threat.Alarm, AlarmSeverity.Warn, false, Cpa.Threat.Alarm)]
    [Arguments(Cpa.Threat.None, AlarmSeverity.Danger, true, Cpa.Threat.Alarm)]
    [Arguments(Cpa.Threat.Warn, AlarmSeverity.Danger, false, Cpa.Threat.Alarm)]
    public async Task CombineWithPlugin_Table(Cpa.Threat local, AlarmSeverity? plugin, bool covered, Cpa.Threat expected)
    {
        await Assert.That(AisLayerController.CombineWithPlugin(local, plugin, covered)).IsEqualTo(expected);
    }

    [Test]
    public async Task ThreatToWireString_ContractIsStable()
    {
        // Pin the C#/JS contract: aisLayer.js reads
        //   case 'alarm': ... case 'awareness': ... default: none
        // so any rename here silently breaks the chart-overlay
        // classifier on the JS side. Test reads the static helper
        // (internal-visible to tests via InternalsVisibleTo) so a
        // rename of the underlying enum case still surfaces here at
        // compile time.
        await Assert.That(AisLayerController.ThreatToWireString(
            OnaPlotter.Utilities.Cpa.Threat.Alarm)).IsEqualTo("alarm");
        await Assert.That(AisLayerController.ThreatToWireString(
            OnaPlotter.Utilities.Cpa.Threat.Warn)).IsEqualTo("warn");
        await Assert.That(AisLayerController.ThreatToWireString(
            OnaPlotter.Utilities.Cpa.Threat.None)).IsEqualTo("none");
    }

    private sealed class ThrowOnceAisJs : IMapAisJs
    {
        public int AttemptedPushes;
        public int SuccessfulPushes;

        public List<AisUpdatePayload> Updates { get; } = [];

        public Task<bool> UpdateAisTargetsAsync(AisUpdatePayload update)
        {
            AttemptedPushes++;
            if (AttemptedPushes == 1)
                throw new Microsoft.JSInterop.JSException("simulated transient JS-side failure");
            SuccessfulPushes++;
            Updates.Add(update);
            return Task.FromResult(true);
        }

        public Task SetAtonsAsync(AtonPayload[] atons) => Task.CompletedTask;
        public Task SetAtonsVisibleAsync(bool visible) => Task.CompletedTask;
        public Task SetAisLabelsVisibleAsync(bool visible) => Task.CompletedTask;
        public Task SetOwnMmsiAsync(string mmsi) => Task.CompletedTask;
        public Task SetOwnCallsignAsync(string callsign) => Task.CompletedTask;
        public Task SetHarborModeAsync(bool enabled) => Task.CompletedTask;
        public Task<bool> FocusVesselAsync(string context) => Task.FromResult(false);
    }

    private sealed class ThrowAlwaysNonJsAisJs : IMapAisJs
    {
        public int AttemptedPushes;

        public Task<bool> UpdateAisTargetsAsync(AisUpdatePayload update)
        {
            AttemptedPushes++;
            // InvalidOperationException is the canonical "Leaflet
            // handle stale" shape on the radar-HUD path the helm
            // hit. Throwing it through here pins that the outer
            // catch is broad enough to not let it escape.
            throw new InvalidOperationException("simulated stale Leaflet handle");
        }

        public Task SetAtonsAsync(AtonPayload[] atons) => Task.CompletedTask;
        public Task SetAtonsVisibleAsync(bool visible) => Task.CompletedTask;
        public Task SetAisLabelsVisibleAsync(bool visible) => Task.CompletedTask;
        public Task SetOwnMmsiAsync(string mmsi) => Task.CompletedTask;
        public Task SetOwnCallsignAsync(string callsign) => Task.CompletedTask;
        public Task SetHarborModeAsync(bool enabled) => Task.CompletedTask;
        public Task<bool> FocusVesselAsync(string context) => Task.FromResult(false);
    }

    [Test]
    public async Task Payload_Forwards_AisVessel_Loa_And_Beam_Values()
    {
        // Two vessels: one with both dimensions set via the canonical
        // SK shapes, one with neither. Pin (a) values flow through to
        // the JS payload verbatim, and (b) absence stays null (the JS
        // popup's "no dimensions" path branches on null/non-null -
        // a defaulted-to-0 leak here would render "0m / 0m").
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0);
        store.Apply("vessels.urn:mrn:imo:mmsi:111", "design.length",
            JsonSerializer.SerializeToElement(new { overall = 32.5 }));
        store.Apply("vessels.urn:mrn:imo:mmsi:111", "design.beam",
            JsonSerializer.SerializeToElement(6.2));
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", 47.1, 8.1);

        var js = new FakeAisJs();
        var svc = NewService(store, js);
        await svc.PushAsync(new NavigationData());

        // Payload order is store-determined; locate by context.
        var entries = js.V(0);
        var dims = entries.First(e => e.Context == "vessels.urn:mrn:imo:mmsi:111");
        var bare = entries.First(e => e.Context == "vessels.urn:mrn:imo:mmsi:222");

        await Assert.That(dims.Static!.Subtitle).IsEqualTo("MMSI 111 · 32.5 × 6.2 m");
        await Assert.That(bare.Static!.Subtitle).IsEqualTo("MMSI 222");
    }

    [Test]
    public async Task Opacity_FollowsStalenessRamp_AgainstInactiveSetting()
    {
        // 120 s since the last AIS evidence. Default 5 min inactive
        // threshold puts it on the ramp; a 1 min threshold pins it at
        // the floor.
        // AisStore prunes against the wall clock, so stay near it.
        var now = DateTime.UtcNow;
        var store = new AisStore();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:111", "navigation.position", pos, now.AddSeconds(-120));

        var settings = new FakeSettings { AisInactiveMinutes = 5 };
        var js = new FakeAisJs();
        var svc = NewService(store, js, settings, time: new FakeTime(now));
        await svc.PushAsync(new NavigationData());
        await Assert.That(js.V(0)[0].Opacity).IsEqualTo("0.80");

        settings.AisInactiveMinutes = 1;
        var js2 = new FakeAisJs();
        await NewService(store, js2, settings, time: new FakeTime(now)).PushAsync(new NavigationData());
        await Assert.That(js2.V(0)[0].Opacity).IsEqualTo("0.25");
    }

    [Test]
    public async Task Opacity_NullForFreshTargets()
    {
        // AisStore prunes against the wall clock, so stay near it.
        var now = DateTime.UtcNow;
        var store = new AisStore();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:111", "navigation.position", pos, now.AddSeconds(-5));
        var js = new FakeAisJs();
        await NewService(store, js, time: new FakeTime(now)).PushAsync(new NavigationData());
        await Assert.That(js.V(0)[0].Opacity).IsNull();
    }

    // --- Wire protocol: full snapshot, then versioned deltas ----------

    private static NavigationData OwnAt(double lat, double lon, double cog = 0.0, double sog = 5.0)
    {
        var nav = new NavigationData();
        nav.ApplyPosition(lat, lon);
        nav.Apply("navigation.courseOverGroundTrue", cog);
        nav.Apply("navigation.speedOverGround", sog);
        return nav;
    }

    [Test]
    public async Task FirstPush_IsFullSnapshot_WithStaticAndTrail()
    {
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "A");
        var js = new FakeAisJs();
        await NewService(store, js).PushAsync(new NavigationData());

        var u = js.Updates[0];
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
        // window, and past it the diff is empty, so no interop call.
        var time = new FakeTime(DateTime.UtcNow);
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "A");
        var js = new FakeAisJs();
        var svc = NewService(store, js, time: time);

        await svc.PushAsync(new NavigationData());
        await svc.PushAsync(new NavigationData());
        time.Advance(AisLayerController.MaxSkipInterval + TimeSpan.FromSeconds(1));
        await svc.PushAsync(new NavigationData());

        await Assert.That(js.Updates.Count).IsEqualTo(1);
    }

    [Test]
    public async Task FadingVessel_IsSentAgain_OnceItsOpacityMakesAStep()
    {
        var time = new FakeTime(DateTime.UtcNow);
        var store = new AisStore();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:111", "navigation.position", pos, time.GetUtcNow().UtcDateTime.AddSeconds(-83));
        var js = new FakeAisJs();
        var svc = NewService(store, js, time: time);

        await svc.PushAsync(new NavigationData());
        time.Advance(TimeSpan.FromSeconds(17));
        await svc.PushAsync(new NavigationData());
        await Assert.That(js.Updates.Select(u => u.V0().Opacity!)).IsEquivalentTo(["0.85"]);

        time.Advance(TimeSpan.FromSeconds(17));
        await svc.PushAsync(new NavigationData());
        await Assert.That(js.Updates.Select(u => u.V0().Opacity!)).IsEquivalentTo(["0.85", "0.80"]);
    }

    [Test]
    public async Task MovedVessel_SentAsDelta_WithoutStatic_WithTrailAppend()
    {
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "A");
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", 47.5, 8.5, name: "B");
        var js = new FakeAisJs();
        var svc = NewService(store, js);
        await svc.PushAsync(new NavigationData());

        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.001, 8.0);
        await svc.PushAsync(new NavigationData());

        var u = js.Updates[1];
        await Assert.That(u.IsFull).IsFalse();
        await Assert.That(u.BaseSeq).IsEqualTo(js.Updates[0].Seq);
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
    public async Task RenamedVessel_ResendsStatic()
    {
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "Old");
        var js = new FakeAisJs();
        var svc = NewService(store, js);
        await svc.PushAsync(new NavigationData());

        store.Apply("vessels.urn:mrn:imo:mmsi:111", "name", "New");
        await svc.PushAsync(new NavigationData());

        await Assert.That(js.Updates[1].V0().Static!.Title).IsEqualTo("New");
    }

    [Test]
    public async Task RefusedDelta_IsAnsweredWithFullSnapshot()
    {
        // The renderer lost the base of the delta (map re-init): it
        // refuses and the service resends everything in the same tick.
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "A");
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", 47.5, 8.5, name: "B");
        var js = new FakeAisJs();
        var svc = NewService(store, js);
        await svc.PushAsync(new NavigationData());

        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.001, 8.0);
        js.Answers.Enqueue(false);
        await svc.PushAsync(new NavigationData());

        await Assert.That(js.Updates.Count).IsEqualTo(3);
        await Assert.That(js.Updates[1].IsFull).IsFalse();
        await Assert.That(js.Updates[2].IsFull).IsTrue();
        await Assert.That(js.Updates[2].Vessels.Length).IsEqualTo(2);
        await Assert.That(js.Updates[2].Vessels.All(v => v.Static is not null && v.Trail is not null)).IsTrue();
    }

    [Test]
    public async Task RefusedFullSnapshot_RetriesFullNextTick()
    {
        // A renderer deferring mid-drag on a slow client refuses even
        // the full snapshot; the next tick must not fall back to a delta.
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "A");
        var js = new FakeAisJs();
        var svc = NewService(store, js);
        js.Answers.Enqueue(false);
        await svc.PushAsync(new NavigationData());
        await svc.PushAsync(new NavigationData());

        await Assert.That(js.Updates.Count).IsEqualTo(2);
        await Assert.That(js.Updates[1].IsFull).IsTrue();
    }

    [Test]
    public async Task AlarmTarget_ResolvesOverlayTonePulseAndPopupFields()
    {
        // Head-on closer ~0.3 nm ahead: alarm tier.
        const double ownLat = 47.0, ownLon = 8.0;
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat + 555.6 / 111320.0, ownLon, sog: 5.0, cog: Math.PI, name: "Closer");
        var js = new FakeAisJs();
        await NewService(store, js).PushAsync(OwnAt(ownLat, ownLon));

        var v = js.V(0)[0];
        await Assert.That(v.CpaOverlay).IsEqualTo(AisCpaOverlay.Alarm);
        await Assert.That(v.MarkerTone).IsEqualTo(AisTone.Danger);
        await Assert.That(v.VectorTone).IsEqualTo(AisTone.Ship)
            .Because("the COG vector keeps the identity colour in alarm");
        await Assert.That(v.Pulse).IsTrue();
        await Assert.That(v.Snoozable).IsTrue();
        await Assert.That(v.CpaPointLat).IsNotNull();
        await Assert.That(v.OwnCpaPointLat).IsNotNull();
        await Assert.That(v.CpaNm).IsNotNull();
        await Assert.That(v.TcpaMin!.Value).IsGreaterThanOrEqualTo(0);
        await Assert.That(v.ColregsGiveWay).IsTrue()
            .Because("head-on: both vessels give way");
        await Assert.That(v.RangeNm!.Value).IsEqualTo(0.3).Within(0.01);
        await Assert.That(v.BearingText).IsEqualTo("0°T");
        await Assert.That(v.SogKn).IsEqualTo(9.7);
        await Assert.That(v.CogText).IsEqualTo("180°T");
    }

    [Test]
    public async Task PopupDirections_HelmOnMagneticWithVariation_ReadMagnetic()
    {
        // AIS COG and the bearing are true; a helm on magnetic COG reads
        // them in magnetic like the HUD beside them (10° east: 180°T is
        // 170°M, 0°T is 350°M).
        const double ownLat = 47.0, ownLon = 8.0;
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat + 555.6 / 111320.0, ownLon, sog: 5.0, cog: Math.PI, name: "Closer");
        var js = new FakeAisJs();
        var own = OwnAt(ownLat, ownLon);
        own.PreferMagneticCourse = true;
        own.Apply("navigation.magneticVariation", 10 * Math.PI / 180);
        await NewService(store, js).PushAsync(own);

        var v = js.V(0)[0];
        await Assert.That(v.CogText).IsEqualTo("170°M");
        await Assert.That(v.BearingText).IsEqualTo("350°M");
        await Assert.That(v.HeadingText).IsEqualTo("--°");
    }

    [Test]
    public async Task PopupDirections_HelmOnMagneticWithoutVariation_ReadTrue()
    {
        const double ownLat = 47.0, ownLon = 8.0;
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat + 555.6 / 111320.0, ownLon, sog: 5.0, cog: Math.PI, name: "Closer");
        var js = new FakeAisJs();
        var own = OwnAt(ownLat, ownLon);
        own.PreferMagneticCourse = true;
        await NewService(store, js).PushAsync(own);

        var v = js.V(0)[0];
        await Assert.That(v.CogText).IsEqualTo("180°T");
        await Assert.That(v.BearingText).IsEqualTo("0°T");
    }

    [Test]
    public async Task PopupDirections_VariationArrives_RepushesWithoutAnAisChange()
    {
        // Nothing about the targets or the own fix changes; the first
        // variation alone must rewrite the popups' text.
        const double ownLat = 47.0, ownLon = 8.0;
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat + 555.6 / 111320.0, ownLon, sog: 5.0, cog: Math.PI, name: "Closer");
        var js = new FakeAisJs();
        var own = OwnAt(ownLat, ownLon);
        own.PreferMagneticCourse = true;
        var service = NewService(store, js);
        await service.PushAsync(own);
        own.Apply("navigation.magneticVariation", 10 * Math.PI / 180);
        await service.PushAsync(own);

        await Assert.That(js.Updates.Count).IsEqualTo(2);
        var last = js.V(1);
        await Assert.That(last.Single().CogText).IsEqualTo("170°M");
    }

    [Test]
    public async Task WarnTarget_AmberOverlay_NoPulse()
    {
        const double ownLat = 47.0, ownLon = 8.0;
        var store = new AisStore();
        SeedCrosserAhead(store, "vessels.urn:mrn:imo:mmsi:111", ownLat, ownLon, aheadM: 700);
        var js = new FakeAisJs();
        await NewService(store, js).PushAsync(OwnAt(ownLat, ownLon));

        var v = js.V(0)[0];
        await Assert.That(v.CpaOverlay).IsEqualTo(AisCpaOverlay.Warn);
        await Assert.That(v.Pulse).IsFalse();
        await Assert.That(v.MarkerTone).IsEqualTo(AisTone.Ship);
        await Assert.That(v.Snoozable).IsTrue();
    }

    [Test]
    public async Task NoOwnFix_NoRangeBearing_NoCpa()
    {
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0);
        var js = new FakeAisJs();
        await NewService(store, js).PushAsync(new NavigationData());

        var v = js.V(0)[0];
        await Assert.That(v.RangeNm).IsNull();
        await Assert.That(v.BearingText).IsNull();
        await Assert.That(v.CpaOverlay).IsEqualTo(AisCpaOverlay.None);
        await Assert.That(v.CpaNm).IsNull();
        await Assert.That(v.Snoozable).IsFalse();
    }

    [Test]
    public async Task StaleTarget_HidesLabel_ButBuddyKeepsIt()
    {
        var now = DateTime.UtcNow;
        var store = new AisStore();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:111", "navigation.position", pos, now.AddMinutes(-3));
        store.Apply("vessels.urn:mrn:imo:mmsi:222", "navigation.position", pos, now.AddMinutes(-3));
        store.UpdateBuddies(new[] { "vessels.urn:mrn:imo:mmsi:222" });
        var settings = new FakeSettings { AisInactiveMinutes = 2 };
        var js = new FakeAisJs();
        await NewService(store, js, settings, time: new FakeTime(now)).PushAsync(new NavigationData());

        var ghost = js.V(0).First(v => v.Context.EndsWith("111"));
        var buddy = js.V(0).First(v => v.Context.EndsWith("222"));
        await Assert.That(ghost.Label).IsEqualTo(AisLabel.Hidden);
        await Assert.That(ghost.Opacity).IsEqualTo("0.25");
        await Assert.That(buddy.Label).IsEqualTo(AisLabel.Declutter);
        await Assert.That(buddy.Opacity).IsNull();
    }

    [Test]
    public async Task InactiveSettingChange_PushesWithinSkipWindow()
    {
        // The skip gate keys on the AIS-inactive setting so a Settings
        // change reaches the chart on the next tick.
        var now = DateTime.UtcNow;
        var store = new AisStore();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:111", "navigation.position", pos, now.AddMinutes(-3));
        var settings = new FakeSettings { AisInactiveMinutes = 10 };
        var js = new FakeAisJs();
        var svc = NewService(store, js, settings, time: new FakeTime(now));
        await svc.PushAsync(new NavigationData());

        settings.AisInactiveMinutes = 2;
        await svc.PushAsync(new NavigationData());

        await Assert.That(js.Updates.Count).IsEqualTo(2);
        await Assert.That(js.V(1)[0].Label).IsEqualTo(AisLabel.Hidden);
    }

    [Test]
    public async Task TickWhilePushInFlight_IsSkipped()
    {
        // A slow renderer still holding the previous push: the next
        // timer tick must not build a second delta on the same base.
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0);
        var js = new GatedAisJs();
        var svc = NewService(store, js);

        var first = svc.PushAsync(new NavigationData());
        await svc.PushAsync(OwnAt(47.0, 8.0));
        js.Gate.SetResult(true);
        await first;

        await Assert.That(js.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task MagneticOnlyOwnCogWithoutVariation_AlarmsButDrawsNoOwnCpaPointOrColregs()
    {
        // Own COG published magnetic only, no variation: the alarm band
        // still uses it as an approximation (a warning off by the
        // variation beats none), but nothing is drawn or classified from
        // an uncorrected course: no own CPA point, no COLREGS label.
        const double ownLat = 47.0, ownLon = 8.0;
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat + 555.6 / 111320.0, ownLon, sog: 5.0, cog: Math.PI, name: "Closer");
        var js = new FakeAisJs();
        var own = new NavigationData();
        own.ApplyPosition(ownLat, ownLon);
        own.Apply("navigation.courseOverGroundMagnetic", 0.0);
        own.Apply("navigation.speedOverGround", 5.0);
        await NewService(store, js).PushAsync(own);

        var v = js.V(0)[0];
        await Assert.That(v.CpaOverlay).IsEqualTo(AisCpaOverlay.Alarm);
        await Assert.That(v.OwnCpaPointLat).IsNull();
        await Assert.That(v.ColregsLabel).IsNull();
        await Assert.That(v.ColregsGiveWay).IsFalse();
    }

    [Test]
    public async Task MagneticOnlyOwnCogWithVariation_DrawsOwnCpaPointAndColregs()
    {
        const double ownLat = 47.0, ownLon = 8.0;
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111",
            ownLat + 555.6 / 111320.0, ownLon, sog: 5.0, cog: Math.PI, name: "Closer");
        var js = new FakeAisJs();
        var own = new NavigationData();
        own.ApplyPosition(ownLat, ownLon);
        own.Apply("navigation.courseOverGroundMagnetic", 0.0);
        own.Apply("navigation.magneticVariation", 0.0);
        own.Apply("navigation.speedOverGround", 5.0);
        await NewService(store, js).PushAsync(own);

        var v = js.V(0)[0];
        await Assert.That(v.OwnCpaPointLat).IsNotNull();
        await Assert.That(v.ColregsGiveWay).IsTrue();
    }

    // --- ResetAsync ------------------------------------------------------

    /// <summary>The AIS updates the chart was sent, in order.</summary>
    private static AisUpdatePayload[] AisPushes(ChartCallRecorder js) =>
        js.Calls.Where(c => c.Function == "UpdateAisTargets").Select(c => (AisUpdatePayload)c.Arguments[0]!).ToArray();

    [Test]
    public async Task Reset_Sends_A_Full_Snapshot_Of_Every_Target_With_Its_Band_And_Trail()
    {
        // A GL context loss in a crossing situation: the renderer comes
        // back empty and the next push must carry every target in full,
        // the crosser still in the alarm band, not a delta it can't apply.
        var store = new AisStore();
        double ownLat = 47.0, ownLon = 8.0;
        SeedCrosserAhead(store, "vessels.urn:mrn:imo:mmsi:111", ownLat, ownLon, aheadM: 50);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", 47.2, 8.2, name: "Far");
        var js = new ChartCallRecorder();
        js.Answers["UpdateAisTargets"] = () => Task.FromResult(true);
        var time = new FakeTime(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var svc = NewService(store, js.Surface<IMapAisJs>(), time: time);
        await svc.PushAsync(OwnAt(ownLat, ownLon));
        time.Advance(TimeSpan.FromSeconds(10));
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:222", 47.21, 8.21, name: "Far");
        await svc.PushAsync(OwnAt(ownLat, ownLon));
        await Assert.That(AisPushes(js).Last().IsFull).IsFalse();
        js.Calls.Clear();

        await svc.ResetAsync(OwnAt(ownLat, ownLon));
        await svc.ResetAsync(OwnAt(ownLat, ownLon));

        var resets = AisPushes(js);
        await Assert.That(resets.Length).IsEqualTo(2);
        foreach (var u in resets)
        {
            await Assert.That(u.BaseSeq).IsEqualTo(AisUpdatePayload.FullSnapshot);
            await Assert.That(u.Removed).IsEmpty();
            await Assert.That(u.Vessels.Select(v => v.Context).Order())
                .IsEquivalentTo(["vessels.urn:mrn:imo:mmsi:111", "vessels.urn:mrn:imo:mmsi:222"],
                    TUnit.Assertions.Enums.CollectionOrdering.Matching);
            await Assert.That(u.Vessels.All(v => v.Static is not null && v.Trail is not null)).IsTrue();
            var crosser = u.Vessels.Single(v => v.Context.EndsWith(":111"));
            await Assert.That(crosser.CpaThreat).IsEqualTo("alarm");
            await Assert.That(crosser.MarkerTone).IsEqualTo(AisTone.Danger);
        }
        // Idempotent: the second reset sends the same picture, one seq on.
        await Assert.That(resets[1].Seq).IsEqualTo(resets[0].Seq + 1);
        await Assert.That(resets[1].Vessels.OrderBy(v => v.Context).Select(Describe))
            .IsEquivalentTo(resets[0].Vessels.OrderBy(v => v.Context).Select(Describe),
                TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // The trail survived the reset: the far target's two fixes.
        await Assert.That(resets[0].Vessels.Single(v => v.Context.EndsWith(":222")).Trail!.Length).IsEqualTo(4);
    }

    /// <summary>The drawn state of one target, trail included, as text
    /// (record equality would compare the arrays by reference).</summary>
    private static string Describe(AisVesselPayload v) =>
        $"{(v with { Static = null, Trail = null })} {v.Static} {string.Join(",", v.Trail ?? [])}";

    [Test]
    public async Task Reset_After_The_Snapshot_Returns_To_Deltas()
    {
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "A");
        var js = new FakeAisJs();
        var time = new FakeTime(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var svc = NewService(store, js, time: time);
        await svc.PushAsync(new NavigationData());

        await svc.ResetAsync(new NavigationData());
        time.Advance(TimeSpan.FromSeconds(10));
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.001, 8.0, name: "A");
        await svc.PushAsync(new NavigationData());

        await Assert.That(js.Updates[1].IsFull).IsTrue();
        await Assert.That(js.Updates[2].IsFull).IsFalse();
        await Assert.That(js.Updates[2].BaseSeq).IsEqualTo(js.Updates[1].Seq);
    }

    [Test]
    public async Task Reset_During_A_Push_Completes_Once_The_Snapshot_Is_Answered()
    {
        // The push in flight was answered by the renderer that lost its
        // state: its "accepted" proves nothing, and the full snapshot
        // follows at once rather than on the next 3 s tick. Awaiting the
        // reset waits for that snapshot.
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "A");
        var js = new GatedAisJs();
        var svc = NewService(store, js);
        var first = svc.PushAsync(new NavigationData());

        var reset = svc.ResetAsync(new NavigationData());
        await Assert.That(reset.IsCompleted).IsFalse();
        await Assert.That(js.Calls).IsEqualTo(1);
        js.Gate.SetResult(true);
        await reset;

        await Assert.That(first.IsCompleted).IsTrue();
        await Assert.That(js.Calls).IsEqualTo(2);
        await Assert.That(js.Updates[0].IsFull).IsTrue();
        await Assert.That(js.Updates[1].IsFull).IsTrue();
        await Assert.That(js.Updates[1].Seq).IsEqualTo(js.Updates[0].Seq + 1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Delta_In_Flight_At_A_Reset_Is_Followed_By_One_Full_Snapshot(bool deltaAccepted)
    {
        // Under way, a delta is out when the context is lost. Whatever the
        // old renderer answers, exactly one more call follows, a full
        // snapshot: no full retry of the delta to the renderer that is
        // gone, and no trust in its acceptance.
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "A");
        var js = new GatedAisJs { PassThrough = true };
        var time = new FakeTime(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var svc = NewService(store, js, time: time);
        await svc.PushAsync(new NavigationData());
        js.PassThrough = false;
        time.Advance(TimeSpan.FromSeconds(10));
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.001, 8.0, name: "A");
        var delta = svc.PushAsync(new NavigationData());

        var reset = svc.ResetAsync(new NavigationData());
        js.Gate.SetResult(deltaAccepted);
        await reset;
        await delta;

        await Assert.That(js.Calls).IsEqualTo(3);
        await Assert.That(js.Updates[1].IsFull).IsFalse();
        await Assert.That(js.Updates[2].IsFull).IsTrue();
        await Assert.That(js.Updates[2].Seq).IsEqualTo(js.Updates[1].Seq + (deltaAccepted ? 1 : 0));
    }

    [Test]
    public async Task A_Push_That_Throws_During_A_Reset_Is_Followed_By_The_Snapshot()
    {
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "A");
        var js = new GatedAisJs();
        var svc = NewService(store, js);
        var first = svc.PushAsync(new NavigationData());

        var reset = svc.ResetAsync(new NavigationData());
        js.Gate.SetException(new Microsoft.JSInterop.JSException("map gone"));
        await reset;
        await first;

        // The snapshot went out (and failed the same way: the next tick
        // sends a full snapshot again).
        await Assert.That(js.Calls).IsEqualTo(2);
        await Assert.That(js.Updates[1].IsFull).IsTrue();
    }

    // --- LatestTargets ----------------------------------------------------

    [Test]
    public async Task ThreatFromWireString_Reads_Back_Every_Band_And_Nothing_Else()
    {
        foreach (var t in Enum.GetValues<Cpa.Threat>())
            await Assert.That(AisLayerController.ThreatFromWireString(AisLayerController.ThreatToWireString(t))).IsEqualTo(t);
        await Assert.That(() => AisLayerController.ThreatFromWireString("Alarm")).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => AisLayerController.ThreatFromWireString("")).Throws<ArgumentOutOfRangeException>();
    }

    private static (string Context, string Band, bool Beacon)[] Latest(AisLayerController svc)
    {
        var list = new List<(string, string, bool)>();
        foreach (var t in svc.LatestTargets) list.Add((t.Payload.Context, t.Payload.CpaThreat, t.Static.SartCategory is not null));
        return [.. list.OrderBy(x => x.Item1)];
    }

    [Test]
    public async Task LatestTargets_Follow_Every_Build_Even_One_The_Renderer_Refused()
    {
        // With its GPU context gone the chart refuses pushes; the
        // relative plot reads the targets from here and must still see the
        // crosser close in and the AIS-MOB beacon appear.
        var store = new AisStore();
        double ownLat = 47.0, ownLon = 8.0;
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.2, 8.2, name: "Far");
        var js = new FakeAisJs();
        var time = new FakeTime(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var svc = NewService(store, js, time: time);
        await Assert.That(svc.LatestTargets.Count).IsEqualTo(0);
        await svc.PushAsync(OwnAt(ownLat, ownLon));
        await Assert.That(Latest(svc)).IsEquivalentTo([("vessels.urn:mrn:imo:mmsi:111", "none", false)]);

        // Refused from now on: the old context answers nothing useful.
        for (int i = 0; i < 10; i++) js.Answers.Enqueue(false);
        time.Advance(TimeSpan.FromSeconds(10));
        SeedCrosserAhead(store, "vessels.urn:mrn:imo:mmsi:222", ownLat, ownLon, aheadM: 50);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:972000001", 47.001, 8.001);
        await svc.PushAsync(OwnAt(ownLat, ownLon));

        await Assert.That(Latest(svc)).IsEquivalentTo(
        [
            ("vessels.urn:mrn:imo:mmsi:111", "none", false),
            ("vessels.urn:mrn:imo:mmsi:222", "alarm", false),
            ("vessels.urn:mrn:imo:mmsi:972000001", "none", true),
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task LatestTargets_Keeps_Every_Target_Through_A_Refused_Then_An_Accepted_Build()
    {
        var store = new AisStore();
        for (int i = 0; i < 20; i++) SeedVessel(store, $"vessels.urn:mrn:imo:mmsi:{100 + i}", 47 + i * 0.001, 8.0);
        var js = new FakeAisJs();
        var time = new FakeTime(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var svc = NewService(store, js, time: time);
        js.Answers.Enqueue(false);
        await svc.PushAsync(new NavigationData());
        await Assert.That(svc.LatestTargets.Count).IsEqualTo(20);
        time.Advance(TimeSpan.FromSeconds(10));
        await svc.PushAsync(new NavigationData());
        await Assert.That(svc.LatestTargets.Count).IsEqualTo(20);
        await Assert.That(Latest(svc).Distinct().Count()).IsEqualTo(20);
    }

    [Test]
    public async Task LatestTargets_Carry_When_They_Were_Built()
    {
        // The relative plot names an AIS picture that stopped updating.
        var store = new AisStore();
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.0, 8.0, name: "A");
        var js = new FakeAisJs();
        var start = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var time = new FakeTime(start);
        var svc = NewService(store, js, time: time);
        await Assert.That(svc.LatestTargets.BuiltAtUtc).IsNull();

        await svc.PushAsync(new NavigationData());
        await Assert.That(svc.LatestTargets.BuiltAtUtc).IsEqualTo(start);

        // Refused builds count: the targets are that fresh.
        js.Answers.Enqueue(false);
        js.Answers.Enqueue(false);
        time.Advance(TimeSpan.FromSeconds(10));
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", 47.001, 8.0, name: "A");
        await svc.PushAsync(new NavigationData());
        await Assert.That(svc.LatestTargets.BuiltAtUtc).IsEqualTo(start.AddSeconds(10));
    }
}

internal sealed class GatedAisJs : IMapAisJs
{
    public TaskCompletionSource<bool> Gate { get; } = new();
    public int Calls;
    public List<AisUpdatePayload> Updates { get; } = [];
    /// <summary>Answer "accepted" at once instead of waiting on the gate.</summary>
    public bool PassThrough { get; set; }
    public Task<bool> UpdateAisTargetsAsync(AisUpdatePayload update)
    {
        Calls++;
        Updates.Add(update);
        return PassThrough ? Task.FromResult(true) : Gate.Task;
    }
    public Task SetAtonsAsync(AtonPayload[] atons) => Task.CompletedTask;
    public Task SetAtonsVisibleAsync(bool visible) => Task.CompletedTask;
    public Task SetAisLabelsVisibleAsync(bool visible) => Task.CompletedTask;
    public Task SetOwnMmsiAsync(string mmsi) => Task.CompletedTask;
    public Task SetOwnCallsignAsync(string callsign) => Task.CompletedTask;
    public Task SetHarborModeAsync(bool enabled) => Task.CompletedTask;
    public Task<bool> FocusVesselAsync(string context) => Task.FromResult(false);
}

internal static class AisUpdatePayloadTestExtensions
{
    public static AisVesselPayload V0(this AisUpdatePayload u) => u.Vessels[0];

}
