using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins the Layers-panel vessel list: dead-reckoned CPA (agreeing with
/// the alarm rule), sort order, and the cache that keeps own-ship sensor
/// noise from rebuilding the list every render. The bands are in
/// <see cref="TargetThreatsTests"/>.
/// </summary>
public class VesselListBuilderTests
{
    private const double OwnLat = 47.0, OwnLon = 8.0;

    private static VesselListBuilder NewBuilder() => new(TestTargetThreats.Create());

    private static NavigationData Own(double lat = OwnLat, double lon = OwnLon, double cog = 0.0, double sog = 5.0)
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(lat, lon);
        nav.Apply("navigation.courseOverGroundTrue", cog);
        nav.Apply("navigation.speedOverGround", sog);
        return nav;
    }

    private static AisVessel Vessel(string ctx, double lat, double lon, double? sog, double? cog,
        DateTime? fixUtc = null)
    {
        var store = TestAis.Store();
        store.Apply(ctx, "navigation.position",
            JsonSerializer.SerializeToElement(new { latitude = lat, longitude = lon }));
        if (sog is double s) store.Apply(ctx, "navigation.speedOverGround", s);
        if (cog is double c) store.Apply(ctx, "navigation.courseOverGroundTrue", c);
        var v = store.GetVessels()[0];
        if (fixUtc is DateTime f) v.PositionUpdatedUtc = f;
        return v;
    }

    [Test]
    public async Task Build_ClosingTarget_GetsCpaAndColregs_SortedFirst()
    {
        var now = TestClock.FixedUtcNow;
        // Head-on closer 0.3 nm ahead; a far, parallel target 1 nm east.
        double dLon = 1852.0 / (111_320.0 * Math.Cos(OwnLat * Math.PI / 180.0));
        var far = Vessel("vessels.urn:mrn:imo:mmsi:222", OwnLat, OwnLon + dLon, 5.0, 0.0, now);
        var closer = Vessel("vessels.urn:mrn:imo:mmsi:111", OwnLat + 555.6 / 111_320.0, OwnLon, 5.0, Math.PI, now);

        var list = NewBuilder().Build([far, closer], Own(), new FakeSettings(), now);

        await Assert.That(list[0].Context).IsEqualTo(closer.Context);
        await Assert.That(list[0].CpaNm).IsNotNull();
        await Assert.That(list[0].ColregsLabel).IsNotNull();
        await Assert.That(list[0].DistanceNm!.Value).IsEqualTo(0.3).Within(0.01);
        await Assert.That(list[1].TcpaMin).IsNull();
    }

    [Test]
    public async Task Build_ListsThreatsFirst_ThenByTimeThenByDistance()
    {
        var now = TestClock.FixedUtcNow;
        AisVessel At(string name, double north, double east, double sog, double cog) => Vessel(name,
            OwnLat + north / 111_320.0, OwnLon + east / (111_320.0 * Math.Cos(OwnLat * Math.PI / 180.0)), sog, cog, now);
        AisVessel[] vessels =
        [
            At("abreast, far", 0, 4000, 5, 0),
            At("abreast, near", 0, 2000, 5, 0),
            At("far off in 1 min", 600, 5000, 5, Math.PI),
            At("warning in 100 s", 1000, 300, 5, 1.5 * Math.PI),
            At("alarm in 5 min", 3000, 0, 5, Math.PI),
            At("alarm in 2 min", 1200, 0, 5, Math.PI),
        ];

        var list = NewBuilder().Build(vessels, Own(), new FakeSettings(), now);

        await Assert.That(string.Join("; ", list.Select(e => e.Context))).IsEqualTo(
            "alarm in 2 min; alarm in 5 min; warning in 100 s; far off in 1 min; abreast, near; abreast, far");
    }

    [Test]
    public async Task Build_UsesDeadReckonedPosition_LikeTheAlarmRule()
    {
        // Fix 60 s old, target heading north at 10 m/s from 600 m due
        // east: dead-reckoned it is 600 m further north, which changes
        // the CPA versus the stale fix.
        var now = TestClock.FixedUtcNow;
        double dLon = 600.0 / (111_320.0 * Math.Cos(OwnLat * Math.PI / 180.0));
        var v = Vessel("vessels.urn:mrn:imo:mmsi:111", OwnLat, OwnLon + dLon, 10.0, 0.0, now.AddSeconds(-60));
        var own = Own(sog: 0.5);

        var list = NewBuilder().Build([v], own, new FakeSettings(), now);

        var snap = Cpa.PrecomputeOwn(OwnLat, OwnLon, 0.0, 0.5)!.Value;
        var dr = AisDeadReckoning.PositionAt(v, now)!.Value;
        var expected = Cpa.Compute(snap, dr.Latitude, dr.Longitude, 0.0, 10.0);
        var stale = Cpa.Compute(snap, OwnLat, OwnLon + dLon, 0.0, 10.0);
        await Assert.That(list[0].CpaNm).IsEqualTo(expected?.CpaNm);
        await Assert.That(list[0].TcpaMin).IsNotEqualTo(stale?.TcpaMin);
    }

    [Test]
    public async Task Build_FixTooOldToProject_HasNoCpa()
    {
        var now = TestClock.FixedUtcNow;
        var v = Vessel("vessels.urn:mrn:imo:mmsi:111", OwnLat + 555.6 / 111_320.0, OwnLon, 5.0, Math.PI,
            now - AisDeadReckoning.MaxProjectionAge - TimeSpan.FromSeconds(1));

        var list = NewBuilder().Build([v], Own(), new FakeSettings(), now);

        await Assert.That(list[0].CpaNm).IsNull();
        await Assert.That(list[0].DistanceNm).IsNotNull();
    }

    [Test]
    public async Task Build_NoOwnFix_ListsTargetsWithoutRelativeFigures()
    {
        var now = TestClock.FixedUtcNow;
        var v = Vessel("vessels.urn:mrn:imo:mmsi:111", OwnLat, OwnLon, 5.0, 0.0, now);

        var list = NewBuilder().Build([v], new NavigationData(TestClock.New()), new FakeSettings(), now);

        await Assert.That(list.Count).IsEqualTo(1);
        await Assert.That(list[0].DistanceNm).IsNull();
        await Assert.That(list[0].CpaNm).IsNull();
        await Assert.That(list[0].DisplayName).IsEqualTo("MMSI 111");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Build_ATargetWithATimeToItsClosestApproach_ComesFirst(bool closingGivenFirst)
    {
        var now = TestClock.FixedUtcNow;
        // Both out of every band; only one closes.
        var abreast = Vessel("abreast", OwnLat, OwnLon + 0.05, 5.0, 0.0, now);
        var closing = Vessel("closing", OwnLat + 0.3, OwnLon + 0.3, 5.0, Math.PI, now);

        var list = NewBuilder().Build(closingGivenFirst ? [closing, abreast] : [abreast, closing],
            Own(), new FakeSettings(), now);

        await Assert.That(list.Select(e => e.Context)).IsEquivalentTo(
            ["closing", "abreast"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Build_WithoutTargets_IsEmpty() =>
        await Assert.That(NewBuilder().Build([], Own(), new FakeSettings(), TestClock.FixedUtcNow)).IsEmpty();

    [Test]
    public async Task Build_ATargetNothingIsKnownOf_IsUnknown()
    {
        var now = TestClock.FixedUtcNow;
        var v = TestAis.Vessel("vessels.urn:mrn:signalk:uuid:5ee0e0aa").With(v =>
        {
            v.Latitude = OwnLat;
            v.Longitude = OwnLon;
        });

        var list = NewBuilder().Build([v], new NavigationData(TestClock.New()), new FakeSettings(), now);

        await Assert.That(list.Single().DisplayName).IsEqualTo("Unknown");
    }

    [Test]
    public async Task Build_AFishingVesselCrossing_IsGivenWayUnderSail()
    {
        var now = TestClock.FixedUtcNow;
        double dLon = 900.0 / (111_320.0 * Math.Cos(OwnLat * Math.PI / 180.0));
        var v = Vessel("vessels.urn:mrn:imo:mmsi:111", OwnLat + 1000.0 / 111_320.0, OwnLon + dLon, 5.0, 1.5 * Math.PI, now);
        v.NavigationState = "fishing";

        var list = NewBuilder().Build([v], Own(), new FakeSettings { OwnVesselType = Colregs.VesselType.Sail }, now);

        await Assert.That(list[0].ColregsLabel).IsEqualTo("Crossing (S)");
        await Assert.That(list[0].ColregsRole).IsEqualTo(Colregs.Role.GiveWay);
    }

    [Test]
    public async Task Build_PassingAstern_NoBand_EvenClose()
    {
        // A crosser passing 300 m astern: close figures, no threat.
        var now = TestClock.FixedUtcNow;
        double dLon = 700.0 / (111_320.0 * Math.Cos(OwnLat * Math.PI / 180.0));
        var v = Vessel("vessels.urn:mrn:imo:mmsi:111", OwnLat + 400.0 / 111_320.0, OwnLon + dLon, 5.0, 1.5 * Math.PI, now);
        var list = NewBuilder().Build([v], Own(), new FakeSettings(), now);
        await Assert.That(list[0].CpaNm).IsNotNull();
        await Assert.That(list[0].Threat).IsEqualTo(Cpa.Threat.None);
    }

    // - Cache --------------------------------------------------------

    /// <summary>The list, and what it is after <paramref name="change"/>
    /// in the same time bucket.</summary>
    private static bool Rebuilds(Action<TargetScene> change)
    {
        var scene = new TargetScene(Cpa.Threat.Alarm);
        IReadOnlyList<VesselListEntry> Get() => scene.List.Get(scene.Ais, scene.Own, scene.Settings, scene.Now);
        var first = Get();
        change(scene);
        return !ReferenceEquals(Get(), first);
    }

    [Test]
    [MethodDataSource<TargetScene>(nameof(TargetScene.RatingChanges))]
    public async Task Get_WhatTheRatingsDependOnChanged_Rebuilds(string what, Action<TargetScene> change)
    {
        await Assert.That(Rebuilds(change)).IsTrue().Because(what);
    }

    [Test]
    [Arguments(47.00004, 0.003, 5.02, false)]    // ~5 m, 0.2 deg, 0.04 kn: sensor noise
    [Arguments(47.001, 0.0, 5.0, true)]          // ~110 m north
    [Arguments(47.0, 0.05, 5.0, true)]           // 3 deg
    [Arguments(47.0, 0.0, 5.3, true)]
    public async Task Get_OwnShip_RebuildsPastTheQuantumOnly(double lat, double cog, double sog, bool rebuilds)
    {
        await Assert.That(Rebuilds(scene => scene.Move(lat, cog, sog))).IsEqualTo(rebuilds);
    }

    [Test]
    public async Task Get_ANewTimeBucket_Rebuilds()
    {
        await Assert.That(Rebuilds(scene => scene.Time.Advance(TimeSpan.FromMilliseconds(500)))).IsFalse();
        await Assert.That(Rebuilds(scene => scene.Time.Advance(VesselListBuilder.TimeBucket))).IsTrue();
    }

    [Test]
    public async Task Get_TheFirstVariation_RewritesTheBearings()
    {
        await Assert.That(Rebuilds(scene =>
        {
            scene.Own.PreferMagneticCourse = true;
            scene.Own.Apply("navigation.magneticVariation", 0.2);
        })).IsTrue();
    }

    [Test]
    public async Task Build_Bearing_InTheHelmsCourseReference()
    {
        // Target due north (0°T); helm on magnetic, 10° east variation:
        // the list reads 350°M.
        var now = TestClock.FixedUtcNow;
        var north = Vessel("vessels.urn:mrn:imo:mmsi:111", OwnLat + 0.01, OwnLon, 5.0, Math.PI, now);
        var own = Own();
        own.PreferMagneticCourse = true;
        own.Apply("navigation.magneticVariation", 10 * Math.PI / 180);

        var entry = NewBuilder().Build([north], own, new FakeSettings(), now).Single();
        await Assert.That(entry.Bearing!.Value.Reference).IsEqualTo(NorthReference.Magnetic);
        await Assert.That(entry.Bearing!.Value.Rad * 180 / Math.PI).IsEqualTo(350).Within(1e-6);
    }

    [Test]
    public async Task Build_Bearing_HelmOnMagneticWithoutVariation_IsTrue()
    {
        var now = TestClock.FixedUtcNow;
        var north = Vessel("vessels.urn:mrn:imo:mmsi:111", OwnLat + 0.01, OwnLon, 5.0, Math.PI, now);
        var own = Own();
        own.PreferMagneticCourse = true;
        var entry = NewBuilder().Build([north], own, new FakeSettings(), now).Single();
        await Assert.That(entry.Bearing!.Value.Reference).IsEqualTo(NorthReference.True);
    }

}
