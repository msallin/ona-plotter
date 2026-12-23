using System.Text.Json;
using Microsoft.Extensions.Logging;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Js;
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
/// chip had them, AIS age, the packed record, antimeridian and pole, and a
/// steady update through the real sources that allocates nothing.
/// </summary>
public class RelativePlotModelTests
{
    private const double OwnLat = 54.3;
    private const double OwnLon = 10.9;
    private const double Nm = Format.MetersPerNm;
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
        RelativePlotOwnShip.From(d, new MapFrameBuilder().Build(d).Rotation);

    /// <summary>The position <paramref name="meters"/> from own boat on
    /// true bearing <paramref name="bearingDeg"/>.</summary>
    private static (double Lat, double Lon) At(double bearingDeg, double meters, double lat = OwnLat, double lon = OwnLon) =>
        GeoMath.DestPoint(lat, lon, Rad(bearingDeg), meters);

    private static AisVesselPayload Payload(string context, double bearingDeg, double meters,
        string band = "none", AisTone tone = AisTone.Ship, double? rotationDeg = null, string? opacity = null)
    {
        var (lat, lon) = At(bearingDeg, meters);
        return new AisVesselPayload
        {
            Context = context, Lat = lat, Lon = lon, CpaThreat = band, MarkerTone = tone, Opacity = opacity,
            RotationRad = rotationDeg is double r ? Rad(r) : null,
        };
    }

    private static readonly AisVesselStatic Vessel = new();
    private static AisVesselStatic Beacon(string category = "MOB") => new() { SartCategory = category };

    private static RelativePlotModel NewModel(RecordingLogger<RelativePlotModel>? logger = null) =>
        new(logger ?? new RecordingLogger<RelativePlotModel>());

    private static RelativePlotModel Build(Action<RelativePlotModel> add, RelativePlotOwnShip? own = null, string? orientation = "north")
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
        var d = new NavigationData { PreferMagneticHeading = preferMagnetic, PreferMagneticCourse = preferMagnetic };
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
        var m = Build(p => p.AddTarget(Payload("ahead", 90, 600), Vessel), own, "head");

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
        var m = Build(p => p.AddTarget(Payload("ahead", 0, 600), Vessel), own, "course");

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
        await Assert.That(RelativePlotOwnShip.From(new NavigationData(), default)).IsNull();
        await Assert.That(() => RelativePlotOwnShip.From(null!, default)).Throws<ArgumentNullException>();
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
        }, Own(headingDeg: 100, cogDeg: 90), "course");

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
        m.Begin(Own(headingDeg: 45, cogDeg: 90), "head", Now);
        m.End();
        await AssertNear(m.UpRad, Rad(45), 1e-12);
        await Assert.That(m.RotationFallback).IsEqualTo(ChartRotationFallback.None);

        // Compass gone: the chart shows north up with its chip, so does the
        // plot; the icon falls back to COG.
        m.Begin(Own(headingDeg: null, cogDeg: 90), "head", Now);
        m.End();
        await Assert.That(m.UpRad).IsEqualTo(0.0);
        await Assert.That(m.RotationFallback).IsEqualTo(ChartRotationFallback.NoTrueHeading);
        await AssertNear(m.OwnRotationRad!.Value, Rad(90), 1e-12);

        m.Begin(Own(headingDeg: null, cogDeg: 90), "north", Now);
        m.End();
        await Assert.That(m.UpRad).IsEqualTo(0.0);
        await Assert.That(m.Orientation).IsEqualTo(RelativePlotOrientation.North);
    }

    [Test]
    [Arguments("north", RelativePlotOrientation.North)]
    [Arguments("course", RelativePlotOrientation.Course)]
    [Arguments("head", RelativePlotOrientation.Head)]
    [Arguments(null, RelativePlotOrientation.North)]
    [Arguments("", RelativePlotOrientation.North)]
    [Arguments("Course", RelativePlotOrientation.North)]
    public async Task Orientation_Text_Is_Read_As_The_Page_Records_It(string? text, RelativePlotOrientation expected)
    {
        await Assert.That(RelativePlotModel.ParseOrientation(text)).IsEqualTo(expected);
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
        m.Begin(null, "north", Now);
        m.AddTarget(Payload("t", 0, 100, "alarm"), Vessel);
        m.AddTarget(Payload("b", 0, 100), Beacon());
        m.AddMob(54.31, 10.91, Now.AddMinutes(-3));
        m.SetLeg(new FrameCourseLine(54.4, 11.0, 50, false));
        m.SetAnchor(new AnchorRing(54.3, 10.9, 40, false, false));
        m.End();

        await Assert.That(m.HasOwnPosition).IsFalse();
        await Assert.That(m.Targets.Length).IsEqualTo(0);
        // A beacon is listed like a MOB, unplaced.
        await Assert.That(m.Beacons.Length).IsEqualTo(1);
        await Assert.That(m.Beacons[0].Placed).IsFalse();
        await Assert.That(m.Packed[RelativePlotLayout.BeaconCount]).IsEqualTo(0.0);
        await Assert.That(m.Mobs.Length).IsEqualTo(1);
        await Assert.That(m.Mobs[0].Placed).IsFalse();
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
        var m = Build(p => p.AddTarget(Payload("t", 45, targetNm * Nm, "alarm"), Vessel));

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
            m.Begin(Own(), "north", Now);
            m.AddTarget(Payload("t", 0, nm * Nm, "alarm"), Vessel);
            m.End();
            return m.Range;
        }

        await Assert.That(RangeWithTargetAt(2.5).RangeNm).IsEqualTo(3.0);
        await Assert.That(RangeWithTargetAt(2.2).RangeNm).IsEqualTo(3.0);
        await Assert.That(RangeWithTargetAt(1.2).RangeNm).IsEqualTo(3.0);
        await Assert.That(RangeWithTargetAt(0.9).RangeNm).IsEqualTo(1.5);
        // Nothing to show any more: straight to the default, no hold.
        m.Begin(Own(), "north", Now);
        m.End();
        await Assert.That(m.Range.RangeNm).IsEqualTo(1.5);
    }

    [Test]
    public async Task Beyond_The_Largest_Range_A_Cpa_Band_Target_Is_Pinned_To_The_Rim_And_Others_Are_Dropped()
    {
        var m = Build(p =>
        {
            p.AddTarget(Payload("far-alarm", 30, 80 * Nm, "alarm"), Vessel);
            p.AddTarget(Payload("far-ship", 100, 60 * Nm), Vessel);
            p.AddTarget(Payload("near", 100, 1 * Nm), Vessel);
        });

        await Assert.That(m.Range.RangeNm).IsEqualTo(48.0);
        await Assert.That(m.Targets.ToArray().Select(t => t.Context))
            .IsEquivalentTo(["far-alarm", "near"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var alarm = m.Targets[0];
        await Assert.That(alarm.Pinned).IsTrue();
        await AssertNear(Math.Sqrt(alarm.X * alarm.X + alarm.Y * alarm.Y), 48 * Nm, 1e-6);
        // Pinned on its bearing: 030 north-up.
        await AssertNear(Math.Atan2(alarm.X, alarm.Y), Rad(30), 1e-3);
    }

    [Test]
    public async Task A_Plain_Target_Beyond_The_Range_Is_Left_Off_A_Warning_Target_Is_Not()
    {
        var m = Build(p =>
        {
            p.AddTarget(Payload("ship", 0, 2 * Nm), Vessel);
            p.AddTarget(Payload("warn", 0, 2 * Nm, "warn"), Vessel);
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
            p.AddTarget(Payload("warn-far", 0, 900, "warn"), Vessel);
            p.AddTarget(Payload("alarm-far", 0, 1000, "alarm", AisTone.Danger), Vessel);
            p.AddTarget(Payload("warn-near", 0, 300, "warn"), Vessel);
            p.AddTarget(Payload("alarm-near", 0, 400, "alarm", AisTone.Danger), Vessel);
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
        // 400 moored boats around the berth, three closing in the alarm
        // band further out, and a person in the water.
        var m = Build(p =>
        {
            for (int i = 0; i < 400; i++) p.AddTarget(Payload($"moored-{i:D3}", i, 100 + i), Vessel);
            for (int i = 0; i < 3; i++) p.AddTarget(Payload($"alarm-{i}", 120 * i, 0.9 * Nm, "alarm"), Vessel);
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
            m.Begin(Own(), "north", Now);
            for (int i = 0; i < warnTargets; i++) m.AddTarget(Payload($"w{i:D3}", i, 300 + i, "warn"), Vessel);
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
        m.Begin(Own(), "north", Now);
        for (int i = 0; i < 300; i++) m.AddTarget(Payload($"s{i:D3}", i, 300 + i), Vessel);
        m.End();
        await Assert.That(logger.Entries.Count).IsEqualTo(2);
    }

    // --- beacons and mobs ------------------------------------------------------------------

    [Test]
    public async Task Distress_Beacons_Are_Never_Capped_Dropped_Or_Mixed_With_Targets()
    {
        // A liferaft's SART, a crew member's AIS-MOB and an EPIRB, among a
        // harbour full of boats, one beacon far beyond the largest scale.
        var m = Build(p =>
        {
            for (int i = 0; i < 400; i++) p.AddTarget(Payload($"t{i:D3}", i, 100 + i, "warn"), Vessel);
            p.AddTarget(Payload("sart", 10, 0.4 * Nm), Beacon("SART"));
            p.AddTarget(Payload("aismob", 200, 0.2 * Nm), Beacon("MOB"));
            p.AddTarget(Payload("epirb", 300, 90 * Nm), Beacon("EPIRB"));
        });

        await Assert.That(m.Targets.Length).IsEqualTo(RelativePlotModel.MaxTargets);
        await Assert.That(m.Targets.ToArray().Any(t => t.Context is "sart" or "aismob" or "epirb")).IsFalse();
        await Assert.That(m.Beacons.ToArray().Select(b => (b.Context, b.Category))).IsEquivalentTo(
            [("sart", "SART"), ("aismob", "MOB"), ("epirb", "EPIRB")], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(m.Range.RangeNm).IsEqualTo(48.0);
        var epirb = m.Beacons[2];
        await Assert.That(epirb.Pinned).IsTrue();
        await AssertNear(Math.Sqrt(epirb.X * epirb.X + epirb.Y * epirb.Y), 48 * Nm, 1e-6);
        await AssertNear(epirb.BearingDeg, 300, 1e-6);
        await AssertNear(m.Beacons[1].DistanceM, 0.2 * Nm);
        await Assert.That(m.Beacons[1].Pinned).IsFalse();
    }

    [Test]
    public async Task A_Beacon_Without_A_Finite_Position_Is_Listed_Unplaced_And_Sizes_Nothing()
    {
        var m = Build(p =>
        {
            p.AddTarget(new AisVesselPayload { Context = "sart", Lat = double.NaN, Lon = 10.9 }, Beacon("SART"));
            p.AddTarget(Payload("near", 0, 300), Beacon("EPIRB"));
        });

        await Assert.That(m.Beacons.ToArray().Select(b => (b.Context, b.Placed)))
            .IsEquivalentTo([("sart", false), ("near", true)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(m.Packed[RelativePlotLayout.BeaconCount]).IsEqualTo(1.0);
        await Assert.That(m.Range.RangeNm).IsEqualTo(RelativePlotModel.DefaultMinRangeNm);
    }

    [Test]
    public async Task A_Beacon_Widens_The_Range_Like_A_Mob()
    {
        var m = Build(p => p.AddTarget(Payload("sart", 10, 5 * Nm), Beacon("SART")));

        await Assert.That(m.Range.RangeNm).IsEqualTo(6.0);
    }

    [Test]
    public async Task Mobs_Are_Never_Dropped_And_Come_Last_In_The_Record()
    {
        // Two people in the water, one carried far beyond the largest
        // scale; the plot is also full of targets and a beacon.
        var m = Build(p =>
        {
            for (int i = 0; i < 300; i++) p.AddTarget(Payload($"t{i}", i, 0.3 * Nm, i % 2 == 0 ? "warn" : "none"), Vessel);
            p.AddTarget(Payload("sart", 10, 0.4 * Nm), Beacon("SART"));
            var (nearLat, nearLon) = At(90, 300);
            p.AddMob(nearLat, nearLon, Now.AddMinutes(-2));
            var (farLat, farLon) = At(10, 100 * Nm);
            p.AddMob(farLat, farLon, null);
        });

        await Assert.That(m.Mobs.Length).IsEqualTo(2);
        await Assert.That(m.Mobs[0].Pinned).IsFalse();
        await Assert.That(m.Mobs[1].Pinned).IsTrue();
        await AssertNear(m.Mobs[1].DistanceM, 100 * Nm, 1);
        await AssertNear(m.Mobs[1].BearingDeg, 10, 1e-6);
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
        await AssertNear(packed[mobStart], m.Mobs[0].X, 1e-9);
        await Assert.That(packed[^1]).IsEqualTo((double)RelativePlotLayout.MarkPinned);
        // The far one widens the plot to the largest scale and sits on its rim.
        double rangeM = packed[RelativePlotLayout.RangeM];
        await Assert.That(rangeM).IsEqualTo(48 * Nm);
        await AssertNear(Math.Sqrt(m.Mobs[1].X * m.Mobs[1].X + m.Mobs[1].Y * m.Mobs[1].Y), rangeM, 1e-6);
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
        await Assert.That(m.Mobs[0].Placed).IsFalse();
        await Assert.That(m.Mobs[0].Latitude).IsNull();
        await Assert.That(m.Mobs[0].Elapsed).IsEqualTo(TimeSpan.FromSeconds(30));
        await Assert.That(m.Mobs[1].Placed).IsTrue();
        await Assert.That(m.Mobs[2].Placed).IsFalse();
        await Assert.That(m.Packed[RelativePlotLayout.MobCount]).IsEqualTo(1.0);
        await Assert.That(m.Range.RangeNm).IsEqualTo(RelativePlotModel.DefaultMinRangeNm);
    }

    [Test]
    public async Task A_Mob_Carries_Bearing_Distance_And_Time_Since_The_Raise()
    {
        var (lat, lon) = At(135, 420);
        var m = Build(p => p.AddMob(lat, lon, Now.AddMinutes(-4).AddSeconds(-30)));

        var mob = m.Mobs[0];
        await AssertNear(mob.BearingDeg, 135, 1e-6);
        await AssertNear(mob.DistanceM, 420);
        await Assert.That(mob.Elapsed).IsEqualTo(TimeSpan.FromSeconds(270));
        await AssertNear(mob.X, 420 * Math.Sin(Rad(135)));
        await AssertNear(mob.Y, 420 * Math.Cos(Rad(135)));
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
    [Arguments("alarm", Cpa.Threat.Alarm)]
    [Arguments("warn", Cpa.Threat.Warn)]
    [Arguments("none", Cpa.Threat.None)]
    public async Task The_Band_Is_The_Chips_As_Written(string wire, Cpa.Threat band)
    {
        // A danger-toned target the chip shows only as a warning (a snoozed
        // alarm) stays a warning here: nothing is classified again.
        var m = Build(p => p.AddTarget(Payload("t", 0, 300, wire, AisTone.Danger), Vessel));

        await Assert.That(m.Targets[0].Band).IsEqualTo(band);
        await Assert.That(m.Targets[0].Tone).IsEqualTo(AisTone.Danger);
    }

    [Test]
    public async Task A_Band_Text_The_Controller_Never_Writes_Throws()
    {
        var m = NewModel();
        m.Begin(Own(), "north", Now);

        await Assert.That(() => m.AddTarget(Payload("t", 0, 300, "ALARM"), Vessel)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(null, 1.0)]
    [Arguments("0.25", 0.25)]
    [Arguments("0.87", 0.87)]
    [Arguments("1.00", 1.0)]
    [Arguments("garbage", 1.0)]
    [Arguments("1.5", 1.0)]
    public async Task A_Target_Carries_The_Chart_Markers_Staleness_Fade(string? opacity, double expected)
    {
        // Same rule as the chart: StalenessOpacity's text, verbatim; a
        // target not heard from for minutes dims on the plot as there.
        var m = Build(p => p.AddTarget(Payload("t", 0, 300, opacity: opacity), Vessel));

        await Assert.That(m.Targets[0].Opacity).IsEqualTo(expected);
        await Assert.That(m.Packed[RelativePlotLayout.HeaderLength + 4]).IsEqualTo(expected);
    }

    [Test]
    public async Task The_Fade_Is_StalenessOpacity_s_Own_Output()
    {
        string? faded = StalenessOpacity.Compute(StalenessOpacity.StaleSeconds + 1);
        var m = Build(p => p.AddTarget(Payload("t", 0, 300, opacity: faded), Vessel));

        await Assert.That(m.Targets[0].Opacity).IsEqualTo(StalenessOpacity.StaleOpacity);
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

    private static AisLayerController NewAisLayer(AisStore store, RecordingJsRef js, TimeProvider time)
    {
        var tracker = new MooredVesselTracker();
        return new AisLayerController(new MapAisJs(js), store, tracker,
            new CpaThreatEvaluator(tracker), new FakeSettings(), FakeCollisionAlertSource.None,
            new ServerNotificationStore(), FakeSnoozeLedger.None, time);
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
        // The pushes stopped (a push hanging on the dead renderer): the
        // plot says how old its targets are.
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(Now));
        var store = new AisStore();
        var (lat, lon) = At(0, 300);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:111", lat, lon);
        var js = new RecordingJsRef();
        js.Returns["updateAisTargets"] = true;
        var ais = NewAisLayer(store, js, time);
        var m = NewModel();

        m.Begin(Own(), "north", Now);
        m.AddTargets(ais.LatestTargets);
        m.End();
        await Assert.That(m.AisAge).IsNull();
        await Assert.That(m.AisStale).IsFalse();

        var nav = new NavigationData();
        nav.ApplyPosition(OwnLat, OwnLon);
        await ais.PushAsync(nav);
        DateTime later = Now + RelativePlotModel.AisStaleAfter;
        m.Begin(Own(), "north", later);
        m.AddTargets(ais.LatestTargets);
        m.End();
        await Assert.That(m.AisAge).IsEqualTo(RelativePlotModel.AisStaleAfter);
        await Assert.That(m.AisStale).IsFalse();
        await Assert.That(m.Targets.Length).IsEqualTo(1);

        m.Begin(Own(), "north", later.AddSeconds(1));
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
        await AssertNear(far.Leg.Value.DistanceM, 20 * Nm, 1);
        await Assert.That(far.Leg.Value.ArrivalRadiusM).IsEqualTo(0.0);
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
            p.AddTarget(Payload("buddy", 90, 500, "warn", AisTone.Buddy, rotationDeg: 180, opacity: "0.50"), Vessel);
            p.AddTarget(Payload("radar", 180, 500, tone: AisTone.Radar), Vessel);
            p.AddTarget(Payload("beacon", 0, 60 * Nm), Beacon("SART"));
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
        m.Begin(Own(), "north", Now);
        m.AddTarget(Payload("t", 0, 100), Vessel);
        m.AddTarget(Payload("b", 0, 100), Beacon());
        m.AddMob(OwnLat, OwnLon, null);
        m.End();
        await Assert.That(m.Version).IsEqualTo(1);

        m.Begin(Own(), "north", Now);
        m.End();
        await Assert.That(m.Version).IsEqualTo(2);
        await Assert.That(m.Targets.Length).IsEqualTo(0);
        await Assert.That(m.Beacons.Length).IsEqualTo(0);
        await Assert.That(m.Mobs.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Adding_Outside_An_Update_Throws()
    {
        var m = NewModel();
        await Assert.That(() => m.AddTarget(Payload("t", 0, 100), Vessel)).Throws<InvalidOperationException>();
        await Assert.That(() => m.AddMob(OwnLat, OwnLon, null)).Throws<InvalidOperationException>();
        await Assert.That(() => m.SetLeg(null)).Throws<InvalidOperationException>();
        await Assert.That(() => m.SetAnchor(null)).Throws<InvalidOperationException>();
        await Assert.That(m.End).Throws<InvalidOperationException>();
        m.Begin(Own(), "north", Now);
        m.End();
        await Assert.That(m.End).Throws<InvalidOperationException>();
        await Assert.That(() => new RelativePlotModel(null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task A_Steady_Update_From_The_Real_Sources_Allocates_Nothing()
    {
        // The page rebuilds the plot every tick while the context is lost,
        // reading the AIS controller's build, the waypoints and the
        // notification store as they are: once the buffers have grown, an
        // update is allocation-free.
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(Now));
        var store = new AisStore();
        for (int i = 0; i < 200; i++)
        {
            // All inside the 0.5 nm scale the anchor and the beacon set.
            var (lat, lon) = At(i * 1.7, 200 + i * 3);
            SeedVessel(store, $"vessels.urn:mrn:imo:mmsi:{211000000 + i}", lat, lon);
        }
        var (sartLat, sartLon) = At(33, 700);
        SeedVessel(store, "vessels.urn:mrn:imo:mmsi:970000001", sartLat, sartLon, mmsi: "970000001");
        var js = new RecordingJsRef();
        js.Returns["updateAisTargets"] = true;
        var ais = NewAisLayer(store, js, time);
        var nav = new NavigationData();
        nav.ApplyPosition(OwnLat, OwnLon);
        await ais.PushAsync(nav);

        var (mobLat, mobLon) = At(45, 300);
        var waypoints = new List<SignalkWaypoint>
        {
            new() { Id = "mob", Latitude = mobLat, Longitude = mobLon, IsMob = true, IsMobActive = true, MobAlarmId = "a1", CreatedAt = Now },
            new() { Id = "harbour", Latitude = OwnLat, Longitude = OwnLon },
        };
        var notifications = new ServerNotificationStore();
        notifications.Apply("notifications.mob.a1", "emergency", "Person Overboard!", id: "a1", latitude: mobLat, longitude: mobLon);
        notifications.Apply("notifications.mob.b2", "emergency", "Person Overboard!", id: "b2");
        var (wpLat, wpLon) = At(10, 900);
        var anchor = new AnchorRing(OwnLat, OwnLon, 40, false, false);
        var course = new FrameCourseLine(wpLat, wpLon, 50, false);
        var own = Own(headingDeg: 30, cogDeg: 35);
        var m = NewModel();
        void Update()
        {
            m.Begin(own, "course", Now);
            m.AddTargets(ais.LatestTargets);
            RelativePlotMobs.AddTo(m, waypoints, notifications);
            m.SetLeg(course);
            m.SetAnchor(anchor);
            m.End();
        }
        Update();
        Update();

        long allocated = Allocations.MinOf(() =>
        {
            for (int i = 0; i < 50; i++) Update();
        }, warmUp: 30);

        await Assert.That(allocated).IsEqualTo(0L);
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
        var m = Build(p => p.AddTarget(Payload("t", 90, 600), Vessel), stale, "course");
        await Assert.That(m.UpRad).IsEqualTo(0.0);
        await Assert.That(m.RotationFallback).IsEqualTo(ChartRotationFallback.PositionStale);
        await Assert.That(m.Targets.Length).IsEqualTo(1);
    }

    [Test]
    [Arguments("head", false, ChartRotationFallback.NoTrueHeading)]
    [Arguments("head", true, ChartRotationFallback.HeadingStale)]
    [Arguments("course", false, ChartRotationFallback.NoTrueCourse)]
    public async Task Without_Its_Angle_The_Plot_Shows_North_Up_And_Says_Why(string orientation, bool headingStale,
        ChartRotationFallback expected)
    {
        var m = Build(_ => { }, Own(headingStale: headingStale), orientation);

        await Assert.That(m.UpRad).IsEqualTo(0.0);
        await Assert.That(m.RotationFallback).IsEqualTo(expected);
    }

    [Test]
    public async Task Without_A_Position_There_Is_No_Rotation_Fallback()
    {
        // "No own position" says it all; a head-up chip on top would read as
        // a second fault.
        var m = NewModel();
        m.Begin(null, "head", Now);
        m.End();

        await Assert.That(m.HasOwnPosition).IsFalse();
        await Assert.That(m.RotationFallback).IsEqualTo(ChartRotationFallback.None);
    }
}
