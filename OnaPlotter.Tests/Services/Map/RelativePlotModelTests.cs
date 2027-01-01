using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins <see cref="RelativePlotModel"/>: geometry in true bearings
/// (screen metres relative to own boat, turned for course-up / head-up from
/// true angles whatever the magnetic preference), the range ladder and its
/// hysteresis, pinning and dropping beyond the range, the priority order
/// and cap (alarm, warning, rest; beacons and MOBs never dropped), the leg,
/// the anchor watch and its reach, the CPA band and staleness fade as the
/// chip had them, AIS age, the packed record, antimeridian and pole, and
/// steady updates through the real sources.
/// </summary>
public class RelativePlotModelTests
{
    private const double OwnLat = 54.3;
    private const double OwnLon = 10.9;
    private const double Nm = Unit.MetersPerNm;
    private static readonly DateTime Now = TestClock.FixedUtcNow;

    private static double Rad(double deg) => deg * Math.PI / 180.0;

    private static RelativePlotOwnShip Own(double? headingDeg = null, double? cogDeg = null,
        double lat = OwnLat, double lon = OwnLon, bool fixLost = false, double? displayVariationDeg = null,
        bool headingStale = false) =>
        new(lat, lon,
            new FrameRotation(headingDeg is double h ? Rad(h) : null, cogDeg is double c ? Rad(c) : null,
                headingStale, fixLost),
            displayVariationDeg is double v ? Directions.ShownReference(true, Rad(v)) : default);

    /// <summary>The own ship as the page builds it: the store's fix and
    /// the chart frame's rotation (the real <see cref="MapFrameBuilder"/>).</summary>
    private static RelativePlotOwnShip? FromFrame(NavigationData d) =>
        RelativePlotOwnShip.From(d, new MapFrameBuilder(TestClock.New()).Build(d).Rotation);

    /// <summary>The position <paramref name="meters"/> from own boat on
    /// true bearing <paramref name="bearingDeg"/>.</summary>
    private static (double Lat, double Lon) At(double bearingDeg, double meters, double lat = OwnLat, double lon = OwnLon) =>
        GeoMath.DestPoint(lat, lon, Rad(bearingDeg), meters);

    private static AisVesselPayload Payload(string context, double bearingDeg, double meters,
        Cpa.Threat band = Cpa.Threat.None, AisTone tone = AisTone.Ship, double? rotationDeg = null, double opacity = 1)
    {
        var (lat, lon) = At(bearingDeg, meters);
        return new AisVesselPayload
        {
            Context = context, Lat = lat, Lon = lon, CpaThreat = band, MarkerTone = tone, Opacity = opacity,
            RotationRad = rotationDeg is double r ? Rad(r) : null,
        };
    }

    private static readonly AisVesselStatic Vessel = new();
    private static AisVesselStatic Beacon(BeaconKind kind = BeaconKind.Mob) => new() { Beacon = kind };

    private static RelativePlotModel NewModel(RecordingLogger<RelativePlotModel>? logger = null) =>
        new(logger ?? new RecordingLogger<RelativePlotModel>());

    private static RelativePlotModel Build(Action<RelativePlotModel> add, RelativePlotOwnShip? own = null, OrientationMode orientation = OrientationMode.North)
    {
        var m = NewModel();
        m.Begin(own ?? Own(), orientation, Now);
        add(m);
        m.End();
        return m;
    }

    private static async Task AssertNear(double actual, double expected, double tolerance = 0.5) =>
        await Assert.That(actual).IsEqualTo(expected).Within(tolerance);

    // --- own ship, true vs magnetic -------------------------------------------------

    private static NavigationData Navigation(double? headingMagDeg = null, double? headingTrueDeg = null,
        double? cogMagDeg = null, double? variationDeg = null, bool preferMagnetic = false)
    {
        var d = new NavigationData(TestClock.New()) { PreferMagneticHeading = preferMagnetic, PreferMagneticCourse = preferMagnetic };
        d.ApplyPosition(OwnLat, OwnLon);
        if (headingMagDeg is double hm) d.Apply(SkPaths.Navigation.HeadingMagnetic, Rad(hm));
        if (headingTrueDeg is double ht) d.Apply(SkPaths.Navigation.HeadingTrue, Rad(ht));
        if (cogMagDeg is double cm) d.Apply(SkPaths.Navigation.CourseOverGroundMagnetic, Rad(cm));
        if (variationDeg is double v) d.Apply("navigation.magneticVariation", Rad(v));
        return d;
    }

    [Test]
    public async Task Head_Up_With_Only_A_Magnetic_Heading_Turns_By_The_True_Heading()
    {
        // The helm reads magnetic; the compass gives 080 M, variation 10° E,
        // so the boat heads 090 T. A target dead ahead by true bearing
        // (090) must draw dead ahead, not 10° off.
        var own = FromFrame(Navigation(headingMagDeg: 80, variationDeg: 10, preferMagnetic: true));
        var m = Build(p => p.AddTarget(Payload("ahead", 90, 600), Vessel), own, OrientationMode.Head);

        await AssertNear(m.UpRad, Rad(90), 1e-9);
        await AssertNear(m.Targets[0].X, 0);
        await AssertNear(m.Targets[0].Y, 600);
        // The text prints magnetic because the helm prefers it.
        await Assert.That(m.Shown.Reference).IsEqualTo(NorthReference.Magnetic);
        await AssertNear(m.Shown.OffsetRad, -Rad(10), 1e-12);
    }

    [Test]
    public async Task Course_Up_With_Only_A_Magnetic_Cog_Turns_By_The_True_Cog()
    {
        var own = FromFrame(Navigation(cogMagDeg: 350, variationDeg: 10, preferMagnetic: true));
        var m = Build(p => p.AddTarget(Payload("ahead", 0, 600), Vessel), own, OrientationMode.Course);

        // 350 M + 10 = 360 T: north, whichever way the angle wraps.
        await AssertNear(Math.Cos(m.UpRad), 1, 1e-12);
        await AssertNear(m.Targets[0].X, 0);
        await AssertNear(m.Targets[0].Y, 600);
    }

    [Test]
    public async Task The_Own_Ship_Prints_True_Without_The_Magnetic_Preference_Or_The_Variation()
    {
        var trueOnly = FromFrame(Navigation(headingTrueDeg: 45, variationDeg: 10, preferMagnetic: false));
        var noVariation = FromFrame(Navigation(headingMagDeg: 45, preferMagnetic: true));

        await Assert.That(trueOnly!.Value.Shown.Reference).IsEqualTo(NorthReference.True);
        await AssertNear(trueOnly.Value.Rotation.HeadUpRad!.Value, Rad(45), 1e-12);
        await Assert.That(noVariation!.Value.Shown.Reference).IsEqualTo(NorthReference.True);
        // A magnetic heading with no variation is no true heading.
        await Assert.That(noVariation.Value.Rotation.HeadUpRad).IsNull();
    }

    [Test]
    public async Task Bearings_Follow_The_Charts_Course_Preference_Not_The_Headings()
    {
        // Heading read magnetic, course read true: the chart prints its
        // bearings true (NavigationData.ShownReference), so the plot does.
        var d = Navigation(headingMagDeg: 80, variationDeg: 10);
        d.PreferMagneticHeading = true;
        d.PreferMagneticCourse = false;

        var own = FromFrame(d)!.Value;

        await Assert.That(own.Shown).IsEqualTo(d.ShownReference);
        await Assert.That(own.Shown.Reference).IsEqualTo(NorthReference.True);
    }

    [Test]
    public async Task Without_A_Finite_Position_There_Is_No_Own_Ship()
    {
        await Assert.That(RelativePlotOwnShip.From(new NavigationData(TestClock.New()), default)).IsNull();
    }

    // --- geometry -----------------------------------------------------------------

    [Test]
    [Arguments(0.0, 0.0, 500.0)]
    [Arguments(90.0, 500.0, 0.0)]
    [Arguments(180.0, 0.0, -500.0)]
    [Arguments(270.0, -500.0, 0.0)]
    [Arguments(359.9, -0.873, 499.999)]
    public async Task North_Up_Places_A_Target_At_Its_Bearing_In_Screen_Metres(double bearing, double x, double y)
    {
        var m = Build(p => p.AddTarget(Payload("t", bearing, 500), Vessel));

        var t = m.Targets[0];
        await AssertNear(t.X, x);
        await AssertNear(t.Y, y);
        await AssertNear(t.DistanceM, 500);
        await Assert.That(m.UpRad).IsEqualTo(0.0);
    }

    [Test]
    public async Task Course_Up_Turns_The_Picture_So_The_Course_Points_Up()
    {
        // Steering 090: a target dead ahead (bearing 090) is straight up the
        // screen, one on the beam to the south (180) is to the right.
        var m = Build(p =>
        {
            p.AddTarget(Payload("ahead", 90, 800, rotationDeg: 90), Vessel);
            p.AddTarget(Payload("beam", 180, 800), Vessel);
        }, Own(headingDeg: 100, cogDeg: 90), OrientationMode.Course);

        var ahead = m.Targets.ToArray().Single(t => t.Context == "ahead");
        var beam = m.Targets.ToArray().Single(t => t.Context == "beam");
        await AssertNear(ahead.X, 0);
        await AssertNear(ahead.Y, 800);
        await AssertNear(beam.X, 800);
        await AssertNear(beam.Y, 0);
        await AssertNear(m.UpRad, Rad(90), 1e-12);
        // The target sailing 090 points up; the own icon follows its heading.
        await AssertNear(ahead.RotationRad!.Value, 0, 1e-12);
        await AssertNear(m.OwnRotationRad!.Value, Rad(10), 1e-12);
    }

    [Test]
    public async Task Head_Up_Uses_The_Heading_And_Shows_North_Up_Without_One()
    {
        var m = NewModel();
        m.Begin(Own(headingDeg: 45, cogDeg: 90), OrientationMode.Head, Now);
        m.End();
        await AssertNear(m.UpRad, Rad(45), 1e-12);
        await Assert.That(m.RotationFallback).IsEqualTo(ChartRotationFallback.None);

        // Compass gone: the chart shows north up with its chip, so does the
        // plot; the icon falls back to COG.
        m.Begin(Own(headingDeg: null, cogDeg: 90), OrientationMode.Head, Now);
        m.End();
        await Assert.That(m.UpRad).IsEqualTo(0.0);
        await Assert.That(m.RotationFallback).IsEqualTo(ChartRotationFallback.NoTrueHeading);
        await AssertNear(m.OwnRotationRad!.Value, Rad(90), 1e-12);

        m.Begin(Own(headingDeg: null, cogDeg: 90), OrientationMode.North, Now);
        m.End();
        await Assert.That(m.UpRad).IsEqualTo(0.0);
        await Assert.That(m.Orientation).IsEqualTo(OrientationMode.North);
    }

    [Test]
    public async Task Without_Heading_Or_Cog_The_Own_Boat_Has_No_Rotation()
    {
        var m = Build(_ => { }, Own());

        await Assert.That(m.OwnRotationRad).IsNull();
        await Assert.That(((int)m.Packed[RelativePlotLayout.Flags] & RelativePlotLayout.FlagOwnRotation)).IsEqualTo(0);
    }

    [Test]
    public async Task Across_The_Antimeridian_A_Close_Target_Stays_Close_And_East()
    {
        // At 179.999 E, a boat at 179.999 W is 222 m east, not 40 000 km west.
        var m = Build(p => p.AddTarget(new AisVesselPayload { Context = "t", Lat = 0, Lon = -179.999 }, Vessel),
            Own(lat: 0, lon: 179.999));

        await AssertNear(m.Targets[0].DistanceM, 222.4, 0.5);
        await AssertNear(m.Targets[0].X, 222.4, 0.5);
        await AssertNear(m.Targets[0].Y, 0, 0.5);
    }

    [Test]
    public async Task Near_The_Pole_A_Target_Across_It_Is_Due_North()
    {
        // 89.99 N on the 0 meridian and 89.99 N on 180: 0.02° of arc across
        // the pole, due north.
        var m = Build(p => p.AddTarget(new AisVesselPayload { Context = "t", Lat = 89.99, Lon = 180 }, Vessel),
            Own(lat: 89.99, lon: 0));

        await AssertNear(m.Targets[0].DistanceM, 2223.9, 1);
        await AssertNear(m.Targets[0].X, 0, 1);
        await AssertNear(m.Targets[0].Y, 2223.9, 1);
    }

    [Test]
    public async Task Without_An_Own_Fix_Nothing_Is_Placed_But_Every_Mob_Is_Listed()
    {
        // No fix since boot: nothing can be drawn relative to the boat, yet
        // the text list must still say a MOB is active.
        var m = NewModel();
        m.Begin(null, OrientationMode.North, Now);
        m.AddTarget(Payload("t", 0, 100, Cpa.Threat.Alarm), Vessel);
        m.AddTarget(Payload("b", 0, 100), Beacon());
        m.AddMob(54.31, 10.91, Now.AddMinutes(-3));
        m.SetLeg(new FrameCourseLine(54.4, 11.0, 50, false));
        m.SetAnchor(new AnchorRing(54.3, 10.9, 40, false, false));
        m.End();

        await Assert.That(m.HasOwnPosition).IsFalse();
        await Assert.That(m.Targets.Length).IsEqualTo(0);
        // A beacon is listed like a MOB, unplaced.
        await Assert.That(m.Beacons.Length).IsEqualTo(1);
        await Assert.That(m.Beacons[0].Mark.Placed).IsFalse();
        await Assert.That(m.Packed[RelativePlotLayout.BeaconCount]).IsEqualTo(0.0);
        await Assert.That(m.Mobs.Length).IsEqualTo(1);
        await Assert.That(m.Mobs[0].Mark.Placed).IsFalse();
        await Assert.That(m.Mobs[0].Elapsed).IsEqualTo(TimeSpan.FromMinutes(3));
        await Assert.That(m.Leg).IsNull();
        await Assert.That(m.Anchor).IsNull();
        await Assert.That(m.Packed[RelativePlotLayout.Flags]).IsEqualTo(0.0);
        await Assert.That(m.Packed[RelativePlotLayout.MobCount]).IsEqualTo(0.0);
        await Assert.That(m.Packed.Length).IsEqualTo(RelativePlotLayout.HeaderLength);
    }

    [Test]
    public async Task A_Stale_Fix_Is_Flagged()
    {
        var m = Build(_ => { }, Own(fixLost: true));

        await Assert.That(m.PositionStale).IsTrue();
        await Assert.That(m.Packed[RelativePlotLayout.Flags]).IsEqualTo(
            (double)(RelativePlotLayout.FlagOwnPosition | RelativePlotLayout.FlagFixLost));
    }

    // --- range -----------------------------------------------------------------------

    [Test]
    public async Task Under_Way_With_Nothing_To_Keep_In_View_The_Range_Is_The_Default()
    {
        var m = Build(p => p.AddTarget(Payload("t", 10, 0.5 * Nm), Vessel));

        await Assert.That(m.Range).IsEqualTo(new RelativePlotRange(1.5, 0.25));
        await Assert.That(m.Range.RingCount).IsEqualTo(6);
    }

    [Test]
    [Arguments(2.0, 3.0)]      // 2.3 nm needed
    [Arguments(2.7, 6.0)]      // 3.1 nm needed: past the 3 nm rim margin
    [Arguments(10.0, 12.0)]
    [Arguments(40.0, 48.0)]
    public async Task The_Range_Grows_To_Keep_An_Alarm_Target_Inside_The_Rim(double targetNm, double rangeNm)
    {
        var m = Build(p => p.AddTarget(Payload("t", 45, targetNm * Nm, Cpa.Threat.Alarm), Vessel));

        await Assert.That(m.Range.RangeNm).IsEqualTo(rangeNm);
        await Assert.That(m.Targets[0].Pinned).IsFalse();
    }

    [Test]
    public async Task At_Anchor_The_Swing_Circle_Sets_The_Scale()
    {
        // 40 m radius, the boat 25 m from the anchor: 65 m x 1.15 fits
        // the 0.125 nm (231 m) scale, with 0.025 nm rings.
        var (lat, lon) = At(200, 25);
        var m = Build(p => p.SetAnchor(new AnchorRing(lat, lon, 40, false, false)));

        await Assert.That(m.Range).IsEqualTo(new RelativePlotRange(0.125, 0.025));
        await Assert.That(m.Anchor).IsNotNull();
        await AssertNear(m.Anchor!.Value.RadiusM, 40, 1e-9);
        await AssertNear(Math.Sqrt(m.Anchor.Value.X * m.Anchor.Value.X + m.Anchor.Value.Y * m.Anchor.Value.Y), 25);
    }

    [Test]
    [Arguments(0.3, true)]    // dragging, but at the anchor
    [Arguments(0.5, true)]    // the reach floor (10 radii is only 400 m)
    [Arguments(0.6, false)]
    [Arguments(30.0, false)]  // sailed off with the watch still set
    public async Task The_Anchor_Watch_Counts_Only_Within_Reach_Of_The_Anchor(double awayNm, bool shown)
    {
        // One rule sizes the range and draws the circle: a far-off watch
        // neither draws nor zooms the plot out to it.
        var (lat, lon) = At(0, awayNm * Nm - (awayNm == 0.5 ? 0.01 : 0));
        var m = Build(p => p.SetAnchor(new AnchorRing(lat, lon, 40, false, false)));

        await Assert.That(m.Anchor is not null).IsEqualTo(shown);
        if (shown) await Assert.That(m.Range.RangeNm).IsLessThanOrEqualTo(0.75);
        else await Assert.That(m.Range.RangeNm).IsEqualTo(RelativePlotModel.DefaultMinRangeNm);
    }

    [Test]
    public async Task The_Scale_Takes_In_The_Far_Side_Of_The_Swing_Circle()
    {
        // 500 m to the anchor, 400 m of circle beyond it: 900 m and the
        // margin need the 0.75 nm scale.
        var (lat, lon) = At(0, 500);
        var m = Build(p => p.SetAnchor(new AnchorRing(lat, lon, 400, false, false)));

        await Assert.That(m.Range.RangeNm).IsEqualTo(0.75);
    }

    [Test]
    public async Task A_Mark_Right_On_The_Rim_Is_Not_Pinned()
    {
        var mark = new PlotMark(0, 100, 100, 0, Placed: true, Pinned: false);

        await Assert.That(mark.PinTo(100).Pinned).IsFalse();
    }

    [Test]
    public async Task A_Large_Swing_Circle_Reaches_Ten_Radii()
    {
        // 150 m of scope out: 1.4 km from the anchor still watches it.
        var (lat, lon) = At(90, 1400);
        var m = Build(p => p.SetAnchor(new AnchorRing(lat, lon, 150, false, false)));

        await Assert.That(m.Anchor).IsNotNull();
    }

    [Test]
    public async Task The_Range_Shrinks_Only_Once_The_Targets_Are_Well_Inside_The_Smaller_Scale()
    {
        // An alarm target closing from 2.5 nm: 3 nm scale. At 2.2 nm (2.53
        // needed) a smaller scale can't fit. At 1.2 nm (1.38 needed) the
        // 1.5 nm scale would fit but the target sits past 80 % of it, so the
        // scale holds at 3 nm; at 0.9 nm it drops to 1.5 nm.
        var m = NewModel();
        RelativePlotRange RangeWithTargetAt(double nm)
        {
            m.Begin(Own(), OrientationMode.North, Now);
            m.AddTarget(Payload("t", 0, nm * Nm, Cpa.Threat.Alarm), Vessel);
            m.End();
            return m.Range;
        }

        await Assert.That(RangeWithTargetAt(2.5).RangeNm).IsEqualTo(3.0);
        await Assert.That(RangeWithTargetAt(2.2).RangeNm).IsEqualTo(3.0);
        await Assert.That(RangeWithTargetAt(1.2).RangeNm).IsEqualTo(3.0);
        await Assert.That(RangeWithTargetAt(0.9).RangeNm).IsEqualTo(1.5);
        // Growing never waits.
        await Assert.That(RangeWithTargetAt(2.5).RangeNm).IsEqualTo(3.0);
        // Nothing to show any more: straight to the default, no hold.
        m.Begin(Own(), OrientationMode.North, Now);
        m.End();
        await Assert.That(m.Range.RangeNm).IsEqualTo(1.5);
    }

    [Test]
    public async Task Beyond_The_Largest_Range_A_Cpa_Band_Target_Is_Pinned_To_The_Rim_And_Others_Are_Dropped()
    {
        var m = Build(p =>
        {
            p.AddTarget(Payload("far-alarm", 30, 80 * Nm, Cpa.Threat.Alarm), Vessel);
            p.AddTarget(Payload("far-ship", 100, 60 * Nm), Vessel);
            p.AddTarget(Payload("near", 100, 1 * Nm), Vessel);
            var (lat, lon) = At(200, 1 * Nm);
            p.AddMob(lat, lon, null);
        });

        await Assert.That(m.Range.RangeNm).IsEqualTo(48.0);
        await Assert.That(m.Targets.ToArray().Select(t => t.Context))
            .IsEquivalentTo(["far-alarm", "near"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var alarm = m.Targets[0];
        await Assert.That(alarm.Pinned).IsTrue();
        await AssertNear(Math.Sqrt(alarm.X * alarm.X + alarm.Y * alarm.Y), 48 * Nm, 1e-6);
        // Pinned on its bearing: 030 north-up.
        await AssertNear(Math.Atan2(alarm.X, alarm.Y), Rad(30), 1e-3);
        // The record says which are pinned: the far target, not the near
        // one or the near mark.
        int flags = RelativePlotLayout.HeaderLength + 3;
        await Assert.That(((int)m.Packed[flags] & RelativePlotLayout.CodePinned,
                (int)m.Packed[flags + RelativePlotLayout.TargetStride] & RelativePlotLayout.CodePinned,
                m.Packed[RelativePlotLayout.HeaderLength + 2 * RelativePlotLayout.TargetStride + 2]))
            .IsEqualTo((RelativePlotLayout.CodePinned, 0, 0.0));
    }

    [Test]
    public async Task A_Plain_Target_Beyond_The_Range_Is_Left_Off_A_Warning_Target_Is_Not()
    {
        var m = Build(p =>
        {
            p.AddTarget(Payload("ship", 0, 2 * Nm), Vessel);
            p.AddTarget(Payload("warn", 0, 2 * Nm, Cpa.Threat.Warn), Vessel);
        });

        // The warning target sets a 3 nm scale, which shows both.
        await Assert.That(m.Range.RangeNm).IsEqualTo(3.0);
        await Assert.That(m.Targets.Length).IsEqualTo(2);

        var quiet = Build(p => p.AddTarget(Payload("ship", 0, 2 * Nm), Vessel));
        await Assert.That(quiet.Targets.Length).IsEqualTo(0);
    }

    // --- priority ----------------------------------------------------------------------

    [Test]
    public async Task Targets_Come_Alarm_Then_Warning_Then_The_Rest_Nearest_First()
    {
        var m = Build(p =>
        {
            p.AddTarget(Payload("ship-near", 0, 200), Vessel);
            p.AddTarget(Payload("warn-far", 0, 900, Cpa.Threat.Warn), Vessel);
            p.AddTarget(Payload("alarm-far", 0, 1000, Cpa.Threat.Alarm, AisTone.Danger), Vessel);
            p.AddTarget(Payload("warn-near", 0, 300, Cpa.Threat.Warn), Vessel);
            p.AddTarget(Payload("alarm-near", 0, 400, Cpa.Threat.Alarm, AisTone.Danger), Vessel);
            p.AddTarget(Payload("ship-b", 0, 500), Vessel);
            p.AddTarget(Payload("ship-a", 0, 500), Vessel);
        });

        await Assert.That(m.Targets.ToArray().Select(t => t.Context)).IsEquivalentTo(
            ["alarm-near", "alarm-far", "warn-near", "warn-far", "ship-near", "ship-a", "ship-b"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Crowded_Harbour_Caps_The_Plain_Targets_And_Keeps_Every_Danger_And_The_Mob()
    {
        // 509 moored boats around the berth, three closing in the alarm
        // band further out, and a person in the water.
        var m = Build(p =>
        {
            for (int i = 0; i < 509; i++) p.AddTarget(Payload($"moored-{i:D3}", i, 100 + i), Vessel);
            for (int i = 0; i < 3; i++) p.AddTarget(Payload($"alarm-{i}", 120 * i, 0.9 * Nm, Cpa.Threat.Alarm), Vessel);
            var (lat, lon) = At(300, 150);
            p.AddMob(lat, lon, Now.AddMinutes(-1));
        });

        await Assert.That(m.Targets.Length).IsEqualTo(RelativePlotModel.MaxTargets);
        await Assert.That(m.Targets[..3].ToArray().All(t => t.Band == Cpa.Threat.Alarm)).IsTrue();
        await Assert.That(m.Mobs.Length).IsEqualTo(1);
        // Kept are the nearest of the rest.
        await Assert.That(m.Targets[^1].Context).IsEqualTo("moored-252");
    }

    [Test]
    public async Task The_Cap_Dropping_Cpa_Band_Targets_Is_Logged_Once_Per_Episode()
    {
        var logger = new RecordingLogger<RelativePlotModel>();
        var m = NewModel(logger);
        void Update(int warnTargets)
        {
            m.Begin(Own(), OrientationMode.North, Now);
            for (int i = 0; i < warnTargets; i++) m.AddTarget(Payload($"w{i:D3}", i, 300 + i, Cpa.Threat.Warn), Vessel);
            m.End();
        }

        Update(300);
        Update(300);
        await Assert.That(logger.Entries.Count).IsEqualTo(1);
        await Assert.That(logger.Entries[0].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(logger.Entries[0].Message).Contains("44 targets in a CPA band left off");

        // Back under the cap ends the episode; the next one logs again.
        Update(10);
        Update(300);
        await Assert.That(logger.Entries.Count).IsEqualTo(2);
        // Plain targets past the cap are no news.
        m.Begin(Own(), OrientationMode.North, Now);
        for (int i = 0; i < 300; i++) m.AddTarget(Payload($"s{i:D3}", i, 300 + i), Vessel);
        m.End();
        await Assert.That(logger.Entries.Count).IsEqualTo(2);
        // They end the episode too.
        Update(300);
        await Assert.That(logger.Entries.Count).IsEqualTo(3);
    }

    // --- beacons and mobs ------------------------------------------------------------------

    [Test]
    public async Task Distress_Beacons_Are_Never_Capped_Dropped_Or_Mixed_With_Targets()
    {
        // A liferaft's SART, a crew member's AIS-MOB and an EPIRB, among a
        // harbour full of boats, one beacon far beyond the largest scale.
        var m = Build(p =>
        {
            for (int i = 0; i < 400; i++) p.AddTarget(Payload($"t{i:D3}", i, 100 + i, Cpa.Threat.Warn), Vessel);
            p.AddTarget(Payload("sart", 10, 0.4 * Nm), Beacon(BeaconKind.Sart));
            p.AddTarget(Payload("aismob", 200, 0.2 * Nm), Beacon(BeaconKind.Mob));
            p.AddTarget(Payload("epirb", 300, 90 * Nm), Beacon(BeaconKind.Epirb));
        });

        await Assert.That(m.Targets.Length).IsEqualTo(RelativePlotModel.MaxTargets);
        await Assert.That(m.Targets.ToArray().Any(t => t.Context is "sart" or "aismob" or "epirb")).IsFalse();
        await Assert.That(m.Beacons.ToArray().Select(b => b.Kind)).IsEquivalentTo(
            [BeaconKind.Sart, BeaconKind.Mob, BeaconKind.Epirb], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(m.Range.RangeNm).IsEqualTo(48.0);
        var epirb = m.Beacons[2];
        await Assert.That(epirb.Mark.Pinned).IsTrue();
        await AssertNear(Math.Sqrt(epirb.Mark.X * epirb.Mark.X + epirb.Mark.Y * epirb.Mark.Y), 48 * Nm, 1e-6);
        await AssertNear(epirb.Mark.BearingDeg, 300, 1e-6);
        await AssertNear(m.Beacons[1].Mark.DistanceM, 0.2 * Nm);
        await Assert.That(m.Beacons[1].Mark.Pinned).IsFalse();
    }

    [Test]
    public async Task A_Beacon_Without_A_Finite_Position_Is_Listed_Unplaced_And_Sizes_Nothing()
    {
        var m = Build(p =>
        {
            p.AddTarget(new AisVesselPayload { Context = "sart", Lat = double.NaN, Lon = 10.9 }, Beacon(BeaconKind.Sart));
            p.AddTarget(Payload("near", 0, 300), Beacon(BeaconKind.Epirb));
        });

        await Assert.That(m.Beacons.ToArray().Select(b => (b.Kind, b.Mark.Placed)))
            .IsEquivalentTo([(BeaconKind.Sart, false), (BeaconKind.Epirb, true)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(m.Packed[RelativePlotLayout.BeaconCount]).IsEqualTo(1.0);
        await Assert.That(m.Range.RangeNm).IsEqualTo(RelativePlotModel.DefaultMinRangeNm);
    }

    [Test]
    public async Task Every_Beacon_Of_A_Whole_Crew_In_The_Water_Is_Plotted()
    {
        var m = Build(p =>
        {
            for (int i = 0; i < 9; i++) p.AddTarget(Payload("mob" + i, 40 * i, 100 * (i + 1)), Beacon());
        });

        await Assert.That(m.Beacons.ToArray().Select(b => Math.Round(b.Mark.DistanceM / 100)))
            .IsEquivalentTo(Enumerable.Range(1, 9).Select(i => (double)i), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(m.Packed[RelativePlotLayout.BeaconCount]).IsEqualTo(9.0);
    }

    [Test]
    public async Task A_Beacon_Widens_The_Range_Like_A_Mob()
    {
        var m = Build(p => p.AddTarget(Payload("sart", 10, 5 * Nm), Beacon(BeaconKind.Sart)));

        await Assert.That(m.Range.RangeNm).IsEqualTo(6.0);
    }

    [Test]
    public async Task Mobs_Are_Never_Dropped_And_Come_Last_In_The_Record()
    {
        // Two people in the water, one carried far beyond the largest
        // scale; the plot is also full of targets and a beacon.
        var m = Build(p =>
        {
            for (int i = 0; i < 300; i++) p.AddTarget(Payload($"t{i}", i, 0.3 * Nm, i % 2 == 0 ? Cpa.Threat.Warn : Cpa.Threat.None), Vessel);
            p.AddTarget(Payload("sart", 10, 0.4 * Nm), Beacon(BeaconKind.Sart));
            var (nearLat, nearLon) = At(90, 300);
            p.AddMob(nearLat, nearLon, Now.AddMinutes(-2));
            var (farLat, farLon) = At(10, 100 * Nm);
            p.AddMob(farLat, farLon, null);
        });

        await Assert.That(m.Mobs.Length).IsEqualTo(2);
        await Assert.That(m.Mobs[0].Mark.Pinned).IsFalse();
        await Assert.That(m.Mobs[1].Mark.Pinned).IsTrue();
        await AssertNear(m.Mobs[1].Mark.DistanceM, 100 * Nm, 1);
        await AssertNear(m.Mobs[1].Mark.BearingDeg, 10, 1e-6);
        await Assert.That(m.Mobs[1].Elapsed).IsNull();

        var packed = m.Packed.ToArray();
        int targets = (int)packed[RelativePlotLayout.TargetCount];
        int beacons = (int)packed[RelativePlotLayout.BeaconCount];
        await Assert.That(targets).IsEqualTo(RelativePlotModel.MaxTargets);
        await Assert.That(beacons).IsEqualTo(1);
        await Assert.That(packed[RelativePlotLayout.MobCount]).IsEqualTo(2.0);
        int mobStart = RelativePlotLayout.HeaderLength + targets * RelativePlotLayout.TargetStride
            + beacons * RelativePlotLayout.BeaconStride;
        await Assert.That(packed.Length).IsEqualTo(mobStart + 2 * RelativePlotLayout.MobStride);
        await AssertNear(packed[mobStart], m.Mobs[0].Mark.X, 1e-9);
        await Assert.That(packed[^1]).IsEqualTo((double)RelativePlotLayout.MarkPinned);
        // The far one widens the plot to the largest scale and sits on its rim.
        double rangeM = packed[RelativePlotLayout.RangeM];
        await Assert.That(rangeM).IsEqualTo(48 * Nm);
        await AssertNear(Math.Sqrt(m.Mobs[1].Mark.X * m.Mobs[1].Mark.X + m.Mobs[1].Mark.Y * m.Mobs[1].Mark.Y), rangeM, 1e-6);
    }

    [Test]
    public async Task A_Mob_Without_A_Position_Is_Listed_And_Neither_Drawn_Nor_Sizing_The_Range()
    {
        var (lat, lon) = At(45, 200);
        var m = Build(p =>
        {
            p.AddMob(null, null, Now.AddSeconds(-30));
            p.AddMob(lat, lon, null);
            p.AddMob(double.NaN, 10.9, null);
        });

        await Assert.That(m.Mobs.Length).IsEqualTo(3);
        await Assert.That(m.Mobs[0].Mark.Placed).IsFalse();
        await Assert.That(m.Mobs[0].Elapsed).IsEqualTo(TimeSpan.FromSeconds(30));
        await Assert.That(m.Mobs[1].Mark.Placed).IsTrue();
        await Assert.That(m.Mobs[2].Mark.Placed).IsFalse();
        await Assert.That(m.Packed[RelativePlotLayout.MobCount]).IsEqualTo(1.0);
        await Assert.That(m.Range.RangeNm).IsEqualTo(RelativePlotModel.DefaultMinRangeNm);
    }

    [Test]
    public async Task A_Mob_Carries_Bearing_Distance_And_Time_Since_The_Raise()
    {
        var (lat, lon) = At(135, 420);
        var m = Build(p => p.AddMob(lat, lon, Now.AddMinutes(-4).AddSeconds(-30)));

        var mob = m.Mobs[0];
        await AssertNear(mob.Mark.BearingDeg, 135, 1e-6);
        await AssertNear(mob.Mark.DistanceM, 420);
        await Assert.That(mob.Elapsed).IsEqualTo(TimeSpan.FromSeconds(270));
        await AssertNear(mob.Mark.X, 420 * Math.Sin(Rad(135)));
        await AssertNear(mob.Mark.Y, 420 * Math.Cos(Rad(135)));
    }

    [Test]
    public async Task A_Raise_Time_Ahead_Of_This_Clock_Reads_As_Just_Now_And_Local_Times_Are_Converted()
    {
        var (lat, lon) = At(0, 100);
        var m = Build(p =>
        {
            p.AddMob(lat, lon, Now.AddSeconds(20));
            p.AddMob(lat, lon, DateTime.SpecifyKind(Now.AddMinutes(-1), DateTimeKind.Utc).ToLocalTime());
        });

        await Assert.That(m.Mobs[0].Elapsed).IsEqualTo(TimeSpan.Zero);
        await Assert.That(m.Mobs[1].Elapsed).IsEqualTo(TimeSpan.FromMinutes(1));
    }

    // --- band, tone, fade -------------------------------------------------------------

    [Test]
    [Arguments(Cpa.Threat.Alarm)]
    [Arguments(Cpa.Threat.Warn)]
    [Arguments(Cpa.Threat.None)]
    public async Task The_Band_Is_The_Chips(Cpa.Threat band)
    {
        // A danger-toned target the chip shows only as a warning (a snoozed
        // alarm) stays a warning here: nothing is classified again.
        var m = Build(p => p.AddTarget(Payload("t", 0, 300, band, AisTone.Danger), Vessel));

        await Assert.That(m.Targets[0].Band).IsEqualTo(band);
        await Assert.That(m.Targets[0].Tone).IsEqualTo(AisTone.Danger);
    }

    [Test]
    public async Task The_Fade_Is_StalenessOpacity_s_Own_Output()
    {
        double faded = StalenessOpacity.Compute(StalenessOpacity.StaleSeconds + 1);
        var m = Build(p => p.AddTarget(Payload("t", 0, 300, opacity: faded), Vessel));

        await Assert.That(m.Targets[0].Opacity).IsEqualTo(StalenessOpacity.StaleOpacity);
        await Assert.That(m.Packed[RelativePlotLayout.HeaderLength + 4]).IsEqualTo(StalenessOpacity.StaleOpacity);
    }

    [Test]
    public async Task Targets_Without_A_Finite_Position_Are_Skipped()
    {
        var m = Build(p =>
        {
            p.AddTarget(Payload("t", 0, 300) with { Lat = double.NaN }, Vessel);
            p.AddTarget(Payload("u", 0, 300) with { Lon = double.PositiveInfinity }, Vessel);
        });

        await Assert.That(m.Targets.Length).IsEqualTo(0);
    }

    // --- AIS age -----------------------------------------------------------------------------

    private static AisLayerController NewAisLayer(AisStore store, TimeProvider time)
    {
        var tracker = new MooredVesselTracker();
        return new AisLayerController(new FakeAisLayer().Chart, store, tracker,
            TestTargetThreats.Create(new CpaThreatEvaluator(tracker)), new FakeSettings(), new FakeUnitPreferences(), time, NullLogger<AisLayerController>.Instance);
    }

    private static void SeedVessel(AisStore store, string context, double lat, double lon, string? mmsi = null)
    {
        store.Apply(context, "navigation.position", JsonSerializer.SerializeToElement(new { latitude = lat, longitude = lon }));
        store.Apply(context, "navigation.speedOverGround", 2.0);
        store.Apply(context, "navigation.courseOverGroundTrue", 1.0);
        if (mmsi is not null) store.Apply(context, "mmsi", mmsi);
    }

    [Test]
    public async Task The_Ais_Age_Is_Named_Once_It_Passes_The_Threshold()
    {
        // The pushes stopped (the page's timer gone): the
        // plot says how old its targets are.
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(Now));
        var store = TestAis.Store();
        var (lat, lon) = At(0, 300);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", lat, lon);
        var ais = NewAisLayer(store, time);
        var m = NewModel();

        m.Begin(Own(), OrientationMode.North, Now);
        m.AddTargets(ais.LatestTargets);
        m.End();
        await Assert.That(m.AisAge).IsNull();
        await Assert.That(m.AisStale).IsFalse();

        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        ais.Push(nav);
        DateTime later = Now + RelativePlotModel.AisStaleAfter;
        m.Begin(Own(), OrientationMode.North, later);
        m.AddTargets(ais.LatestTargets);
        m.End();
        await Assert.That(m.AisAge).IsEqualTo(RelativePlotModel.AisStaleAfter);
        await Assert.That(m.AisStale).IsFalse();
        await Assert.That(m.Targets.Length).IsEqualTo(1);

        m.Begin(Own(), OrientationMode.North, later.AddSeconds(1));
        m.AddTargets(ais.LatestTargets);
        m.End();
        await Assert.That(m.AisStale).IsTrue();
    }

    // --- leg, anchor ------------------------------------------------------------------

    [Test]
    public async Task The_Leg_Ends_At_The_Waypoint_Or_Is_Clipped_To_The_Rim()
    {
        var (lat, lon) = At(0, 0.8 * Nm);
        var near = Build(p => p.SetLeg(new FrameCourseLine(lat, lon, 90, false)));
        await Assert.That(near.Leg!.Value.Clipped).IsFalse();
        await AssertNear(near.Leg.Value.Y, 0.8 * Nm);
        await AssertNear(near.Leg.Value.ArrivalRadiusM, 90, 1e-9);

        var (farLat, farLon) = At(90, 20 * Nm);
        var far = Build(p => p.SetLeg(new FrameCourseLine(farLat, farLon, -5, false)));
        await Assert.That(far.Leg!.Value.Clipped).IsTrue();
        await AssertNear(far.Leg.Value.X, far.Range.RangeNm * Nm, 1e-6);
        await Assert.That(far.Leg.Value.ArrivalRadiusM).IsEqualTo(0.0);
        await Assert.That(far.Packed[RelativePlotLayout.LegFlags])
            .IsEqualTo((double)(RelativePlotLayout.LegPresent | RelativePlotLayout.LegClipped));
        // The leg doesn't widen the scale.
        await Assert.That(far.Range.RangeNm).IsEqualTo(1.5);

        await Assert.That(Build(p => p.SetLeg(null)).Leg).IsNull();
    }

    [Test]
    public async Task The_Anchor_Carries_Its_States()
    {
        var (lat, lon) = At(0, 30);
        var anchored = Build(p => p.SetAnchor(new AnchorRing(lat, lon, 45, Incomplete: true, Raising: true)));
        await Assert.That(anchored.Anchor!.Value.Incomplete).IsTrue();
        await Assert.That(anchored.Anchor.Value.Raising).IsTrue();
        await Assert.That(anchored.Packed[RelativePlotLayout.AnchorFlags]).IsEqualTo(
            (double)(RelativePlotLayout.AnchorPresent | RelativePlotLayout.AnchorIncomplete | RelativePlotLayout.AnchorRaising));
        await Assert.That(Build(p => p.SetAnchor(null)).Anchor).IsNull();
    }

    // --- record, lifecycle ---------------------------------------------------------------------

    [Test]
    public async Task The_Record_Packs_The_Header_And_Each_Section()
    {
        var (anchorLat, anchorLon) = At(270, 40);
        var (wpLat, wpLon) = At(0, 600);
        var m = Build(p =>
        {
            p.AddTarget(Payload("buddy", 90, 500, Cpa.Threat.Warn, AisTone.Buddy, rotationDeg: 180, opacity: 0.5), Vessel);
            p.AddTarget(Payload("radar", 180, 500, tone: AisTone.Radar), Vessel);
            p.AddTarget(Payload("beacon", 0, 60 * Nm), Beacon(BeaconKind.Sart));
            p.SetLeg(new FrameCourseLine(wpLat, wpLon, 50, false));
            p.SetAnchor(new AnchorRing(anchorLat, anchorLon, 30, false, false));
        }, Own(headingDeg: 20));

        var d = m.Packed.ToArray();
        await Assert.That(d.All(double.IsFinite)).IsTrue();
        await Assert.That(d[RelativePlotLayout.Flags]).IsEqualTo(
            (double)(RelativePlotLayout.FlagOwnPosition | RelativePlotLayout.FlagOwnRotation));
        await Assert.That(d[RelativePlotLayout.RangeM]).IsEqualTo(48 * Nm);
        await Assert.That(d[RelativePlotLayout.RingStepM]).IsEqualTo(8 * Nm);
        await Assert.That(d[RelativePlotLayout.RingCount]).IsEqualTo(6.0);
        await AssertNear(d[RelativePlotLayout.OwnRotRad], Rad(20), 1e-12);
        await Assert.That(d[RelativePlotLayout.LegFlags]).IsEqualTo((double)RelativePlotLayout.LegPresent);
        await AssertNear(d[RelativePlotLayout.LegY], 600);
        // The anchor 40 m off is in reach of its 30 m circle.
        await Assert.That(d[RelativePlotLayout.AnchorFlags]).IsEqualTo((double)RelativePlotLayout.AnchorPresent);
        await AssertNear(d[RelativePlotLayout.AnchorX], -40);
        await Assert.That(d[RelativePlotLayout.TargetCount]).IsEqualTo(2.0);
        await Assert.That(d[RelativePlotLayout.BeaconCount]).IsEqualTo(1.0);
        await Assert.That(d[RelativePlotLayout.MobCount]).IsEqualTo(0.0);

        int T(int i, int slot) => RelativePlotLayout.HeaderLength + i * RelativePlotLayout.TargetStride + slot;
        // Priority order: the warning buddy, then the radar target.
        await Assert.That((int)d[T(0, 3)]).IsEqualTo(RelativePlotLayout.CodeToneBuddy
            | (RelativePlotLayout.CodeBandWarn << RelativePlotLayout.CodeBandShift) | RelativePlotLayout.CodeHasRotation);
        await AssertNear(d[T(0, 2)], Rad(180), 1e-12);
        await Assert.That(d[T(0, 4)]).IsEqualTo(0.5);
        await Assert.That((int)d[T(1, 3)]).IsEqualTo(RelativePlotLayout.CodeToneRadar);
        await Assert.That(d[T(1, 4)]).IsEqualTo(1.0);
        int beacon = T(2, 0);
        await Assert.That(d[beacon + 2]).IsEqualTo((double)RelativePlotLayout.MarkPinned);
        await Assert.That(d.Length).IsEqualTo(beacon + RelativePlotLayout.BeaconStride);
    }

    [Test]
    public async Task Each_End_Bumps_The_Version_And_A_New_Update_Starts_Empty()
    {
        var m = NewModel();
        await Assert.That(m.Version).IsEqualTo(0);
        m.Begin(Own(), OrientationMode.North, Now);
        m.AddTarget(Payload("t", 0, 100), Vessel);
        m.AddTarget(Payload("b", 0, 100), Beacon());
        m.AddMob(OwnLat, OwnLon, null);
        m.SetLeg(new FrameCourseLine(OwnLat, OwnLon, 50, false));
        m.SetAnchor(new AnchorRing(OwnLat, OwnLon, 40, false, false));
        m.End();
        await Assert.That(m.Version).IsEqualTo(1);

        m.Begin(Own(), OrientationMode.North, Now);
        m.End();
        await Assert.That(m.Version).IsEqualTo(2);
        await Assert.That(m.Targets.Length).IsEqualTo(0);
        await Assert.That(m.Beacons.Length).IsEqualTo(0);
        await Assert.That(m.Mobs.Length).IsEqualTo(0);
        await Assert.That(m.Leg).IsNull();
        await Assert.That(m.Anchor).IsNull();
    }

    [Test]
    public async Task Adding_Outside_An_Update_Throws()
    {
        var m = NewModel();
        await Assert.That(() => m.AddTarget(Payload("t", 0, 100), Vessel)).Throws<InvalidOperationException>();
        await Assert.That(() => m.AddMob(OwnLat, OwnLon, null)).Throws<InvalidOperationException>();
        await Assert.That(() => m.SetLeg(null)).Throws<InvalidOperationException>();
        await Assert.That(() => m.SetAnchor(null)).Throws<InvalidOperationException>();
        var noTargets = NewAisLayer(TestAis.Store(), TestClock.New()).LatestTargets;
        await Assert.That(() => m.AddTargets(noTargets)).Throws<InvalidOperationException>();
        await Assert.That(m.End).Throws<InvalidOperationException>();
        m.Begin(Own(), OrientationMode.North, Now);
        m.End();
        await Assert.That(m.End).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Repeated_Updates_From_The_Real_Sources_Plot_The_Same_Marks()
    {
        // The page rebuilds the plot every tick while the context is lost,
        // reading the AIS controller's build, the waypoints and the
        // notification store as they are.
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(Now));
        var store = TestAis.Store();
        for (int i = 0; i < 200; i++)
        {
            // All inside the 0.5 nm scale the anchor and the beacon set.
            var (lat, lon) = At(i * 1.7, 200 + i * 3);
            SeedVessel(store, $"vessels.urn:mrn:imo:mmsi:{211000000 + i}", lat, lon);
        }
        var (sartLat, sartLon) = At(33, 700);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:970000001", sartLat, sartLon, mmsi: "970000001");
        var ais = NewAisLayer(store, time);
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        ais.Push(nav);

        var (mobLat, mobLon) = At(45, 300);
        var waypoints = new List<SignalkWaypoint>
        {
            new() { Id = "mob", Latitude = mobLat, Longitude = mobLon, IsMob = true, IsMobActive = true, MobAlarmId = "a1", CreatedAt = Now },
            new() { Id = "harbour", Latitude = OwnLat, Longitude = OwnLon },
        };
        var notifications = new ServerNotificationStore(TestClock.New());
        notifications.Apply("notifications.mob.a1", "emergency", "Person Overboard!", id: "a1", latitude: mobLat, longitude: mobLon);
        notifications.Apply("notifications.mob.b2", "emergency", "Person Overboard!", id: "b2");
        var (wpLat, wpLon) = At(10, 900);
        var anchor = new AnchorRing(OwnLat, OwnLon, 40, false, false);
        var course = new FrameCourseLine(wpLat, wpLon, 50, false);
        var own = Own(headingDeg: 30, cogDeg: 35);
        var m = NewModel();
        for (int i = 0; i < 3; i++)
        {
            m.Begin(own, OrientationMode.Course, Now);
            m.AddTargets(ais.LatestTargets);
            RelativePlotMobs.AddTo(m, waypoints, notifications);
            m.SetLeg(course);
            m.SetAnchor(anchor);
            m.End();
        }
        await Assert.That(m.Targets.Length).IsEqualTo(200);
        await Assert.That(m.Beacons.Length).IsEqualTo(1);
        await Assert.That(m.Mobs.Length).IsEqualTo(2);
    }

    [Test]
    public async Task The_Ladder_Is_The_Radar_Scales_With_Whole_Ring_Counts()
    {
        var ladder = RelativePlotModel.Ladder.ToArray();
        await Assert.That(ladder.Select(r => r.RangeNm)).IsEquivalentTo(
            [0.125, 0.25, 0.5, 0.75, 1.5, 3.0, 6.0, 12.0, 24.0, 48.0], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        foreach (var r in ladder)
            await Assert.That(r.RingCount * r.RingNm).IsEqualTo(r.RangeNm).Within(1e-12);
    }

    [Test]
    public async Task From_The_Frame_Turns_By_The_Charts_Angles_And_No_Course_From_A_Stale_Fix()
    {
        // A GPS gone quiet: the heading still turns head-up, but course-up
        // has no course (its COG is the GPS's too) and shows north up as
        // "position stale"; the targets stay placed from the last fix.
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(Now));
        var d = new NavigationData(clock);
        d.ApplyPosition(OwnLat, OwnLon);
        d.Apply(SkPaths.Navigation.HeadingTrue, Rad(30));
        d.Apply(SkPaths.Navigation.CourseOverGroundTrue, Rad(40));
        var live = FromFrame(d)!.Value;
        await AssertNear(live.Rotation.CourseUpRad!.Value, Rad(40), 1e-12);
        await Assert.That(live.PositionStale).IsFalse();

        clock.Advance(InstrumentFreshness.PositionStaleAfter);
        d.Apply(SkPaths.Navigation.HeadingTrue, Rad(30));
        d.RefreshFreshness();
        var stale = FromFrame(d)!.Value;

        await Assert.That(stale.PositionStale).IsTrue();
        await Assert.That(stale.Rotation.CourseUpRad).IsNull();
        await AssertNear(stale.Rotation.HeadUpRad!.Value, Rad(30), 1e-12);
        var m = Build(p => p.AddTarget(Payload("t", 90, 600), Vessel), stale, OrientationMode.Course);
        await Assert.That(m.UpRad).IsEqualTo(0.0);
        await Assert.That(m.RotationFallback).IsEqualTo(ChartRotationFallback.PositionStale);
        await Assert.That(m.Targets.Length).IsEqualTo(1);
    }

    [Test]
    [Arguments(OrientationMode.Head, false, ChartRotationFallback.NoTrueHeading)]
    [Arguments(OrientationMode.Head, true, ChartRotationFallback.HeadingStale)]
    [Arguments(OrientationMode.Course, false, ChartRotationFallback.NoTrueCourse)]
    [Arguments(OrientationMode.Waypoint, false, ChartRotationFallback.NoWaypoint)]
    public async Task Without_Its_Angle_The_Plot_Shows_North_Up_And_Says_Why(OrientationMode orientation, bool headingStale,
        ChartRotationFallback expected)
    {
        var m = Build(_ => { }, Own(headingStale: headingStale), orientation);

        await Assert.That(m.UpRad).IsEqualTo(0.0);
        await Assert.That(m.RotationFallback).IsEqualTo(expected);
    }

    [Test]
    [Arguments(1.2, 1.2, ChartRotationFallback.None)]
    [Arguments(double.NaN, 0.0, ChartRotationFallback.WaypointNoPosition)]
    public async Task Waypoint_Up_Turns_By_The_Frames_Bearing_To_The_Waypoint(double angle, double up,
        ChartRotationFallback expected)
    {
        var rotation = new FrameRotation(0.2, 0.3, WaypointUpRad: angle, HasWaypoint: true);

        var m = Build(_ => { }, new RelativePlotOwnShip(OwnLat, OwnLon, rotation, default), OrientationMode.Waypoint);

        await Assert.That(m.UpRad).IsEqualTo(up);
        await Assert.That(m.RotationFallback).IsEqualTo(expected);
        // The icon still shows the heading, turned with the plot.
        await AssertNear(m.OwnRotationRad!.Value, 0.2 - up, 1e-12);
    }

    [Test]
    public async Task Without_A_Position_There_Is_No_Rotation_Fallback()
    {
        // "No own position" says it all; a head-up chip on top would read as
        // a second fault.
        var m = NewModel();
        m.Begin(null, OrientationMode.Head, Now);
        m.End();

        await Assert.That(m.HasOwnPosition).IsFalse();
        await Assert.That(m.RotationFallback).IsEqualTo(ChartRotationFallback.None);
    }
}
