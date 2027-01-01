using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Covers the decision tree in MapFrameBuilder.Build. The builder is
/// separate from Map.razor's HandleDataChanged so the per-tick
/// layering logic (what's in the frame, what's not, throttle counters,
/// clear-course latching) can be asserted directly instead of relying
/// on Playwright to notice a regression.
/// </summary>
public class MapFrameBuilderTests
{
    private static NavigationData NavAt(double? lat, double? lon,
        double? sogMs = null, double? cogRad = null, double? headingRad = null)
    {
        var nav = new NavigationData(TestClock.New());
        if (lat is not null && lon is not null)
            nav.ApplyPosition(lat.Value, lon.Value);
        if (sogMs is not null) nav.Apply("navigation.speedOverGround", sogMs.Value);
        if (cogRad is not null) nav.Apply("navigation.courseOverGroundTrue", cogRad.Value);
        if (headingRad is not null) nav.Apply("navigation.headingTrue", headingRad.Value);
        return nav;
    }

    [Test]
    public async Task NoPosition_Builds_EmptyFrame()
    {
        var b = new MapFrameBuilder(TestClock.New());
        var frame = b.Build(new NavigationData(TestClock.New()));
        await Assert.That(frame.Pos).IsNull();
        await Assert.That(frame.Track).IsNull();
        await Assert.That(frame.Course).IsNull();
        await Assert.That(frame.Current).IsNull();
        await Assert.That(frame.Laylines).IsNull();
    }

    // - Own-boat angles: geometry true, readout in the helm's reference --

    private static readonly FrameSources Laylines = default(FrameSources) with { LaylinesVisible = true };

    private static double Rad(double deg) => deg * Math.PI / 180.0;
    private static double Deg(double rad) => rad * 180.0 / Math.PI;
    private static DirectionReading True(double deg) => new(Rad(deg), NorthReference.True);
    private static DirectionReading Magnetic(double deg) => new(Rad(deg), NorthReference.Magnetic);

    /// <summary>A boat whose instruments publish magnetic only (fluxgate
    /// compass, magnetic COG) plus the variation, with the helm reading
    /// magnetic, on both COG sources.</summary>
    private static (NavigationData Nav, FrameSources Sources) MagneticBoat(double? variationDeg)
    {
        var nav = NavAt(47.4, 8.5, sogMs: 3.0);
        nav.Apply("navigation.headingMagnetic", Rad(100));
        nav.Apply("navigation.courseOverGroundMagnetic", Rad(104));
        if (variationDeg is double v) nav.Apply("navigation.magneticVariation", Rad(v));
        nav.PreferMagneticHeading = true;
        nav.PreferMagneticCourse = true;
        var sources = new FrameSources(
            Icon: ShipOrientationSource.HeadingMagnetic,
            Vector: CogSource.MagneticSmoothed,
            Readout: CogSource.MagneticSmoothed,
            CogTrueMean: null,
            CogMagneticMean: Rad(105),
            SogMean: null);
        return (nav, sources);
    }

    [Test]
    public async Task MagneticPreference_WithVariation_DrawsTrue_ReadsMagnetic()
    {
        // 10° east: magnetic heading 100° is 110° true, the 105° magnetic
        // COG mean 115° true. Icon, head-up, course-up and the COG vector
        // all turn by true; the popup still reads the helm's magnetic.
        var (nav, sources) = MagneticBoat(variationDeg: 10);
        var pos = new MapFrameBuilder(TestClock.New()).Build(nav, sources).Pos!.Value;

        await Assert.That(Deg(pos.IconTrueRad!.Value)).IsEqualTo(110).Within(1e-9);
        await Assert.That(Deg(pos.HeadingTrueRad!.Value)).IsEqualTo(110).Within(1e-9);
        await Assert.That(Deg(pos.CogTrueRad!.Value)).IsEqualTo(115).Within(1e-9);
        await Assert.That(pos.Readout).IsEqualTo(new FrameReadout(Heading: Magnetic(100), Cog: Magnetic(105)));
    }

    [Test]
    public async Task MagneticPreference_WithoutVariation_DrawsNothingMagnetic()
    {
        // No variation: no magnetic value can be turned to true. The
        // chart gets no icon angle, no COG vector and no head-up /
        // course-up angle (north up, ChartRotation), never one off by the
        // variation; the readout is unaffected.
        var (nav, sources) = MagneticBoat(variationDeg: null);
        var pos = new MapFrameBuilder(TestClock.New()).Build(nav, sources).Pos!.Value;

        await Assert.That(pos.IconTrueRad).IsNull();
        await Assert.That(pos.HeadingTrueRad).IsNull();
        await Assert.That(pos.CogTrueRad).IsNull();
        await Assert.That(pos.Readout).IsEqualTo(new FrameReadout(Heading: Magnetic(100), Cog: Magnetic(105)));
    }

    [Test]
    [Arguments(95.0, 80.0, 95.0)]
    // A server with the magnetic course alone: turned to true.
    [Arguments(null, 85.0, 95.0)]
    // A turn.
    [Arguments(null, null, null)]
    public async Task The_Settled_Course_Is_True_Whatever_The_Vector_Shows(double? trueDeg, double? magneticDeg, double? expected)
    {
        var (nav, sources) = MagneticBoat(variationDeg: 10);
        var rotation = new MapFrameBuilder(TestClock.New()).Build(nav, sources with
        {
            CogTrueSettled = trueDeg is { } t ? Rad(t) : null,
            CogMagneticSettled = magneticDeg is { } m ? Rad(m) : null,
        }).Rotation;

        await Assert.That(rotation.CourseUpRad).IsNotNull();
        if (expected is null) await Assert.That(rotation.SettledCourseRad).IsNull();
        else await Assert.That(Deg(rotation.SettledCourseRad!.Value)).IsEqualTo(expected.Value).Within(1e-9);
    }

    [Test]
    public async Task MagneticPreference_WithoutVariation_TrueCogStillTurnsCourseUp()
    {
        // Fluxgate without variation, GPS COG true: course-up and the
        // icon (falling back to COG) still have a true angle; head-up
        // has none.
        var (nav, sources) = MagneticBoat(variationDeg: null);
        nav.Apply("navigation.courseOverGroundTrue", Rad(98));
        var pos = new MapFrameBuilder(TestClock.New()).Build(nav, sources).Pos!.Value;

        await Assert.That(Deg(pos.CogTrueRad!.Value)).IsEqualTo(98).Within(1e-9);
        await Assert.That(Deg(pos.IconTrueRad!.Value)).IsEqualTo(98).Within(1e-9);
        await Assert.That(pos.HeadingTrueRad).IsNull();
    }

    [Test]
    public async Task MagneticPreference_BothPublished_GeometryUsesTrue_ReadoutUsesMagnetic()
    {
        // Server publishes both references (SK derived data): the helm
        // flipping to magnetic changes the readout only.
        var nav = NavAt(47.4, 8.5, cogRad: Rad(200), headingRad: Rad(202));
        nav.Apply("navigation.headingMagnetic", Rad(210));
        nav.Apply("navigation.courseOverGroundMagnetic", Rad(208));
        nav.Apply("navigation.magneticVariation", Rad(-8));
        nav.PreferMagneticHeading = true;
        var sources = new FrameSources(
            ShipOrientationSource.HeadingTrue, CogSource.TrueSmoothed, CogSource.MagneticRealtime,
            CogTrueMean: null, CogMagneticMean: null, SogMean: null);
        var pos = new MapFrameBuilder(TestClock.New()).Build(nav, sources).Pos!.Value;

        await Assert.That(Deg(pos.IconTrueRad!.Value)).IsEqualTo(202).Within(1e-9);
        await Assert.That(Deg(pos.HeadingTrueRad!.Value)).IsEqualTo(202).Within(1e-9);
        await Assert.That(Deg(pos.CogTrueRad!.Value)).IsEqualTo(200).Within(1e-9);
        await Assert.That(pos.Readout).IsEqualTo(new FrameReadout(Heading: Magnetic(210), Cog: Magnetic(208)));
    }

    [Test]
    public async Task TruePreference_ReadoutReadsTrue()
    {
        var nav = NavAt(47.4, 8.5, cogRad: Rad(45), headingRad: Rad(47));
        var pos = new MapFrameBuilder(TestClock.New()).Build(nav).Pos!.Value;
        await Assert.That(pos.Readout).IsEqualTo(new FrameReadout(Heading: True(47), Cog: True(45)));
    }

    [Test]
    public async Task Readout_PreferredReferenceMissing_LabelsTheOneShown()
    {
        // Helm prefers magnetic, server publishes true only: the popup
        // shows the true numbers and says T, not M.
        var nav = NavAt(47.4, 8.5, cogRad: Rad(45), headingRad: Rad(47));
        nav.PreferMagneticHeading = true;
        var sources = new FrameSources(
            ShipOrientationSource.HeadingMagnetic, CogSource.MagneticSmoothed, CogSource.MagneticSmoothed,
            CogTrueMean: null, CogMagneticMean: null, SogMean: null);
        var pos = new MapFrameBuilder(TestClock.New()).Build(nav, sources).Pos!.Value;
        await Assert.That(pos.Readout).IsEqualTo(new FrameReadout(Heading: True(47), Cog: True(45)));
    }

    [Test]
    public async Task Readout_NoHeadingNoCog_IsEmpty()
    {
        var pos = new MapFrameBuilder(TestClock.New()).Build(NavAt(47.4, 8.5)).Pos!.Value;
        await Assert.That(pos.Readout).IsEqualTo(new FrameReadout(Heading: null, Cog: null));
        await Assert.That(pos.IconTrueRad).IsNull();
        await Assert.That(pos.CogTrueRad).IsNull();
        await Assert.That(pos.HeadingTrueRad).IsNull();
    }

    [Test]
    public async Task StaleVariation_StillCorrectsLaterMagneticFixes()
    {
        // magneticVariation arrives rarely (a GPS sentence every few
        // seconds, or once at start); the last value keeps correcting
        // every later magnetic heading.
        var (nav, sources) = MagneticBoat(variationDeg: 10);
        var b = new MapFrameBuilder(TestClock.New());
        b.Build(nav, sources);
        nav.Apply("navigation.headingMagnetic", Rad(250));
        var pos = b.Build(nav, sources).Pos!.Value;
        await Assert.That(Deg(pos.IconTrueRad!.Value)).IsEqualTo(260).Within(1e-9);
        await Assert.That(Deg(pos.HeadingTrueRad!.Value)).IsEqualTo(260).Within(1e-9);
    }

    [Test]
    public async Task StaleMeans_FallBackToTheLastPublishedValues()
    {
        // At rest the 30 s means age out (null): the vector and course-up
        // use the raw COG, corrected, and SOG the live value.
        var (nav, sources) = MagneticBoat(variationDeg: 10);
        var pos = new MapFrameBuilder(TestClock.New()).Build(nav, sources with { CogMagneticMean = null }).Pos!.Value;
        await Assert.That(Deg(pos.CogTrueRad!.Value)).IsEqualTo(114).Within(1e-9);
        await Assert.That(pos.SogMs).IsEqualTo(3.0);
        await Assert.That(pos.Readout.Cog).IsEqualTo(Magnetic(104));
    }

    [Test]
    public async Task SogMean_WinsOverLiveSog()
    {
        var nav = NavAt(47.4, 8.5, sogMs: 3.0);
        var pos = new MapFrameBuilder(TestClock.New()).Build(nav, default(FrameSources) with { SogMean = 2.5 }).Pos!.Value;
        await Assert.That(pos.SogMs).IsEqualTo(2.5);
    }

    [Test]
    public async Task VectorPick_SmoothedTrue_UsesTheMean()
    {
        var nav = NavAt(47.4, 8.5, cogRad: 1.0);
        var pos = new MapFrameBuilder(TestClock.New()).Build(nav, default(FrameSources) with { CogTrueMean = 0.9 }).Pos!.Value;
        await Assert.That(pos.CogTrueRad).IsEqualTo(0.9);
    }

    [Test]
    public async Task FirstFix_Emits_Position_But_No_TrackSegment()
    {
        // Track segments need BOTH endpoints - the first tick after
        // boot has no previous point to draw from, so only Pos fires.
        var b = new MapFrameBuilder(TestClock.New());
        var frame = b.Build(NavAt(47.4, 8.5, sogMs: 3.0));
        await Assert.That(frame.Pos).IsNotNull();
        await Assert.That(frame.Track).IsNull();
        // Previous position now latched for the next tick.
        await Assert.That(b.Prev).IsEqualTo((47.4, 8.5));
    }

    [Test]
    public async Task SecondFix_Emits_Track_From_Previous_To_Current()
    {
        var b = new MapFrameBuilder(TestClock.New());
        b.Build(NavAt(47.4, 8.5));
        var frame = b.Build(NavAt(47.5, 8.6, sogMs: 4.0));
        // 4 m/s is bucket 3 (3 <= 4 < 5).
        await Assert.That(frame.Track).IsEqualTo(new FrameTrack(new TrackFix(47.5, 8.6, 3), 47.4, 8.5));
    }

    [Test]
    public async Task CourseLine_Fires_When_NextPoint_Present()
    {
        var b = new MapFrameBuilder(TestClock.New());
        var nav = NavAt(47.4, 8.5);
        nav.ApplyCourseNextPointPosition(47.6, 8.7);
        var frame = b.Build(nav);
        await Assert.That(frame.Course).IsNotNull();
        await Assert.That(frame.Course!.Value.WpLat).IsEqualTo(47.6);
        await Assert.That(frame.Course!.Value.WpLon).IsEqualTo(8.7);
    }

    [Test]
    public async Task CourseLine_Stopping_Follows_The_Page_Every_Tick()
    {
        // Stop Navigation tapped: the course line is dimmed while the
        // stop is pending, and drawn normally again once it isn't.
        var b = new MapFrameBuilder(TestClock.New());
        var nav = NavAt(47.4, 8.5);
        nav.ApplyCourseNextPointPosition(47.6, 8.7);
        await Assert.That(b.Build(nav).Course!.Value.Stopping).IsFalse();

        var stopping = default(FrameSources) with { CourseStopping = true };
        await Assert.That(b.Build(nav, stopping).Course!.Value.Stopping).IsTrue();

        await Assert.That(b.Build(nav).Course!.Value.Stopping).IsFalse();
    }

    [Test]
    public async Task CourseLine_Leaves_The_Frame_With_The_Course()
    {
        var b = new MapFrameBuilder(TestClock.New());
        var nav = NavAt(47.4, 8.5);
        nav.ApplyCourseNextPointPosition(47.6, 8.7);
        await Assert.That(b.Build(nav).Course).IsNotNull();

        nav.ClearCourse();
        await Assert.That(b.Build(nav).Course).IsNull();
    }

    [Test]
    public async Task Waypoint_Up_Bears_On_The_Next_Point_In_The_Frame_That_Brings_It()
    {
        // No bearing of the server's: none without its course provider.
        var b = new MapFrameBuilder(TestClock.New());
        var nav = NavAt(47.4, 8.5);
        await Assert.That(b.Build(nav).Rotation.HasWaypoint).IsFalse();

        nav.ApplyCourseNextPointPosition(47.6, 8.5);
        var north = b.Build(nav).Rotation;
        await Assert.That(north.HasWaypoint).IsTrue();
        await Assert.That(north.WaypointUpRad!.Value).IsEqualTo(0.0).Within(1e-9);

        nav.ApplyCourseNextPointPosition(47.2, 8.5);
        await Assert.That(b.Build(nav).Rotation.WaypointUpRad!.Value).IsEqualTo(Math.PI).Within(1e-9);

        // Close to it the builder's hold lasts from one frame to the next.
        nav.ApplyCourseNextPointPosition(47.401, 8.5);
        b.Build(nav);
        nav.ApplyPosition(47.401, 8.501);
        await Assert.That(b.Build(nav).Rotation.WaypointUpRad!.Value).IsEqualTo(0.0).Within(1e-9);

        nav.ClearCourse();
        var ended = b.Build(nav).Rotation;
        await Assert.That(ended.WaypointUpRad).IsNull();
        await Assert.That(ended.HasWaypoint).IsFalse();
    }

    [Test]
    public async Task Waypoint_Up_On_A_Boat_Without_A_Position_Says_So()
    {
        var nav = NavAt(null, null);
        nav.ApplyCourseNextPointPosition(47.6, 8.5);
        var rotation = new MapFrameBuilder(TestClock.New()).Build(nav).Rotation;
        await Assert.That(ChartRotation.FallbackFor(OrientationMode.Waypoint, rotation))
            .IsEqualTo(ChartRotationFallback.WaypointNoPosition);
    }

    [Test]
    public async Task Current_Arrow_Suppressed_Below_Drift_Cutoff()
    {
        var b = new MapFrameBuilder(TestClock.New());
        var nav = NavAt(47.4, 8.5);
        nav.Apply("environment.current.setTrue", 1.0);
        nav.Apply("environment.current.drift", 0.04);           // below cutoff
        var frame = b.Build(nav);
        await Assert.That(frame.Current).IsNull();
    }

    [Test]
    public async Task Current_Arrow_Included_When_Drift_Above_Cutoff()
    {
        var b = new MapFrameBuilder(TestClock.New());
        var nav = NavAt(47.4, 8.5);
        nav.Apply("environment.current.setTrue", 1.57);
        nav.Apply("environment.current.drift", 0.5);
        var frame = b.Build(nav);
        await Assert.That(frame.Current).IsNotNull();
        await Assert.That(frame.Current!.Value.SetRad).IsEqualTo(1.57);
        await Assert.That(frame.Current!.Value.DriftMs).IsEqualTo(0.5);
    }

    [Test]
    public async Task Laylines_Suppressed_When_Invisible()
    {
        var b = new MapFrameBuilder(TestClock.New());
        var nav = NavAt(47.4, 8.5);
        nav.Apply("environment.wind.directionTrue", 3.14);
        await Assert.That(b.Build(nav).Laylines).IsNull();
    }

    [Test]
    public async Task Laylines_Need_A_Wind_Direction()
    {
        var nav = NavAt(47.4, 8.5);
        nav.Apply("environment.wind.angleTrueWater", 0.8);

        await Assert.That(new MapFrameBuilder(TestClock.New()).Build(nav, Laylines).Laylines).IsNull();
    }

    [Test]
    public async Task Laylines_Start_At_The_Boat_In_Every_Frame()
    {
        var b = new MapFrameBuilder(TestClock.New());
        var nav = NavAt(47.4, 8.5);
        nav.Apply("environment.wind.directionTrue", 3.14);
        for (int i = 0; i < 3; i++)
        {
            nav.ApplyPosition(47.4 + 0.001 * i, 8.5);
            await Assert.That(b.Build(nav, Laylines).Laylines!.Value.Lat).IsEqualTo(47.4 + 0.001 * i);
        }
    }

    [Test]
    public async Task Laylines_WpCoords_Only_When_Active_Course()
    {
        // With active course, WP coords pass through so the chart can draw
        // layline intercepts with the destination. Without, WP coords
        // are null and the chart draws bare laylines from own-boat outward.
        var b = new MapFrameBuilder(TestClock.New());
        var nav = NavAt(47.4, 8.5);
        nav.Apply("environment.wind.directionTrue", 3.14);
        nav.Apply("environment.wind.angleTrueWater", 0.8);

        var noCourse = b.Build(nav, Laylines);
        await Assert.That(noCourse.Laylines!.Value.WpLat).IsNull();

        nav.ApplyCourseNextPointPosition(47.6, 8.7);
        var withCourse = b.Build(nav, Laylines);
        await Assert.That(withCourse.Laylines!.Value.WpLat).IsEqualTo(47.6);
        await Assert.That(withCourse.Laylines!.Value.WpLon).IsEqualTo(8.7);
    }

    private static MapFrameBuilder SeededBuilder(double lat, double lon)
    {
        var builder = new MapFrameBuilder(TestClock.New());
        builder.SeedPrevFromTrackTail(
            new TrackPoint(TestClock.FixedUtcNow, lat, lon, null, null, null, null, null, null, null, null),
            TestClock.FixedUtcNow);
        return builder;
    }

    [Test]
    public async Task The_Trail_Grows_Every_Five_Seconds_Each_Segment_From_Where_The_Last_Ended()
    {
        var clock = TestClock.New();
        var b = new MapFrameBuilder(clock);
        var nav = new NavigationData(clock);
        FrameTrack? Sail(double lat, int ms)
        {
            clock.Advance(TimeSpan.FromMilliseconds(ms));
            nav.ApplyPosition(lat, 8.0);
            return b.Build(nav).Track;
        }

        await Assert.That(Sail(47.000, 0)).IsNull();
        await Assert.That(Sail(47.001, 1000)!.Value.PrevLat).IsEqualTo(47.000);
        await Assert.That(Sail(47.002, 4999)).IsNull();
        await Assert.That(Sail(47.003, 1)!.Value.PrevLat).IsEqualTo(47.001);
    }

    [Test]
    public async Task SeededPrevPosition_Fires_Track_Segment_On_First_Tick()
    {
        // The page seeds it from the track on page init, so the first tick's
        // movement is captured too.
        var b = SeededBuilder(47.4, 8.5);
        var frame = b.Build(NavAt(47.41, 8.51, sogMs: 2.0));
        await Assert.That(frame.Track).IsNotNull();
        await Assert.That(frame.Track!.Value.PrevLat).IsEqualTo(47.4);
    }

    [Test]
    public async Task SuppressLocalTrack_Drops_TrackSegment_Even_With_BothEndpoints()
    {
        // Map.razor flips SuppressLocalTrack on the route-active /
        // server-track-on transition so the long server polyline can
        // be the trail-of-record without the local trail overlapping
        // it. Pin that the gate kills the segment even when prev +
        // current are both present and the cadence has elapsed.
        var b = SeededBuilder(47.4, 8.5);
        var frame = b.Build(NavAt(47.5, 8.6, sogMs: 4.0), default(FrameSources) with { SuppressLocalTrack = true });
        await Assert.That(frame.Track).IsNull();
        // Pos still fires - we want the boat icon to keep moving;
        // it's only the trail polyline that's suppressed.
        await Assert.That(frame.Pos).IsNotNull();
    }

    [Test]
    public async Task SuppressLocalTrack_Off_Resumes_TrackEmission()
    {
        // After the route ends and SuppressLocalTrack is dropped, the
        // trail should resume from the fix of the suppressed tick.
        var b = new MapFrameBuilder(TestClock.New());
        // First fix; suppression on, no segment yet.
        b.Build(NavAt(47.4, 8.5), default(FrameSources) with { SuppressLocalTrack = true });
        var frame = b.Build(NavAt(47.5, 8.6, sogMs: 4.0));
        await Assert.That(frame.Track).IsNotNull();
        await Assert.That(frame.Track!.Value.PrevLat).IsEqualTo(47.4);
    }

    [Test]
    public async Task BearingRef_FollowsTheCoursePreferenceAndVariation()
    {
        // measure tool and MOB labels take their reference from the frame.
        var nav = NavAt(47.4, 8.5);
        await Assert.That(new MapFrameBuilder(TestClock.New()).Build(nav).BearingRef).IsEqualTo(new ShownReference(NorthReference.True, 0));
        nav.PreferMagneticCourse = true;
        await Assert.That(new MapFrameBuilder(TestClock.New()).Build(nav).BearingRef).IsEqualTo(new ShownReference(NorthReference.True, 0));
        nav.Apply("navigation.magneticVariation", Rad(12));
        var r = new MapFrameBuilder(TestClock.New()).Build(nav).BearingRef;
        await Assert.That(r.Reference).IsEqualTo(NorthReference.Magnetic);
        await Assert.That(r.OffsetRad).IsEqualTo(Rad(-12)).Within(1e-9);
        // Present without a fix too: a measurement needs no own position.
        await Assert.That(new MapFrameBuilder(TestClock.New()).Build(new NavigationData(TestClock.New()) { PreferMagneticCourse = true }).BearingRef.Reference)
            .IsEqualTo(NorthReference.True);
    }
}
