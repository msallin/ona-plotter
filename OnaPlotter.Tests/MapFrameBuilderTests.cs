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
        var nav = new NavigationData();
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
        var b = new MapFrameBuilder();
        var frame = b.Build(new NavigationData());
        await Assert.That(frame.Pos).IsNull();
        await Assert.That(frame.Track).IsNull();
        await Assert.That(frame.Course).IsNull();
        await Assert.That(frame.ClearCourse).IsFalse();
        await Assert.That(frame.Current).IsNull();
        await Assert.That(frame.ClearCurrent).IsTrue();
        await Assert.That(frame.Laylines).IsNull();
        await Assert.That(frame.ClearLaylines).IsTrue();
    }

    // - Own-boat angles: geometry true, readout in the helm's reference --

    private static double Rad(double deg) => deg * Math.PI / 180.0;
    private static double Deg(double rad) => rad * 180.0 / Math.PI;

    /// <summary>A boat whose instruments publish magnetic only (fluxgate
    /// compass, magnetic COG) plus the variation, with the helm reading
    /// magnetic: the settings a helm who prefers magnetic ends up with
    /// (the legacy magnetic-course flag migrates both COG sources).</summary>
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
        var pos = new MapFrameBuilder().Build(nav, sources).Pos!.Value;

        await Assert.That(Deg(pos.IconTrueRad!.Value)).IsEqualTo(110).Within(1e-9);
        await Assert.That(Deg(pos.HeadingTrueRad!.Value)).IsEqualTo(110).Within(1e-9);
        await Assert.That(Deg(pos.CogTrueRad!.Value)).IsEqualTo(115).Within(1e-9);
        await Assert.That(pos.Readout).IsEqualTo(new FrameReadout(Heading: "100°M", Cog: "105°M"));
    }

    [Test]
    public async Task MagneticPreference_WithoutVariation_DrawsNothingMagnetic()
    {
        // No variation: no magnetic value can be turned to true. The
        // chart gets no icon angle, no COG vector and no head-up /
        // course-up angle (north up, ChartRotation), never one off by the
        // variation; the readout is unaffected.
        var (nav, sources) = MagneticBoat(variationDeg: null);
        var pos = new MapFrameBuilder().Build(nav, sources).Pos!.Value;

        await Assert.That(pos.IconTrueRad).IsNull();
        await Assert.That(pos.HeadingTrueRad).IsNull();
        await Assert.That(pos.CogTrueRad).IsNull();
        await Assert.That(pos.Readout).IsEqualTo(new FrameReadout(Heading: "100°M", Cog: "105°M"));
    }

    [Test]
    public async Task MagneticPreference_WithoutVariation_TrueCogStillTurnsCourseUp()
    {
        // Fluxgate without variation, GPS COG true: course-up and the
        // icon (falling back to COG) still have a true angle; head-up
        // has none.
        var (nav, sources) = MagneticBoat(variationDeg: null);
        nav.Apply("navigation.courseOverGroundTrue", Rad(98));
        var pos = new MapFrameBuilder().Build(nav, sources).Pos!.Value;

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
        var pos = new MapFrameBuilder().Build(nav, sources).Pos!.Value;

        await Assert.That(Deg(pos.IconTrueRad!.Value)).IsEqualTo(202).Within(1e-9);
        await Assert.That(Deg(pos.HeadingTrueRad!.Value)).IsEqualTo(202).Within(1e-9);
        await Assert.That(Deg(pos.CogTrueRad!.Value)).IsEqualTo(200).Within(1e-9);
        await Assert.That(pos.Readout).IsEqualTo(new FrameReadout(Heading: "210°M", Cog: "208°M"));
    }

    [Test]
    public async Task TruePreference_ReadoutReadsTrue()
    {
        var nav = NavAt(47.4, 8.5, cogRad: Rad(45), headingRad: Rad(47));
        var pos = new MapFrameBuilder().Build(nav).Pos!.Value;
        await Assert.That(pos.Readout).IsEqualTo(new FrameReadout(Heading: "47°T", Cog: "45°T"));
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
        var pos = new MapFrameBuilder().Build(nav, sources).Pos!.Value;
        await Assert.That(pos.Readout).IsEqualTo(new FrameReadout(Heading: "47°T", Cog: "45°T"));
    }

    [Test]
    public async Task Readout_NoHeadingNoCog_IsDashes()
    {
        var pos = new MapFrameBuilder().Build(NavAt(47.4, 8.5)).Pos!.Value;
        await Assert.That(pos.Readout).IsEqualTo(new FrameReadout(Heading: "--°", Cog: "--°"));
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
        var b = new MapFrameBuilder();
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
        var pos = new MapFrameBuilder().Build(nav, sources with { CogMagneticMean = null }).Pos!.Value;
        await Assert.That(Deg(pos.CogTrueRad!.Value)).IsEqualTo(114).Within(1e-9);
        await Assert.That(pos.SogMs).IsEqualTo(3.0);
        await Assert.That(pos.Readout.Cog).IsEqualTo("104°M");
    }

    [Test]
    public async Task SogMean_WinsOverLiveSog()
    {
        var nav = NavAt(47.4, 8.5, sogMs: 3.0);
        var pos = new MapFrameBuilder().Build(nav, default(FrameSources) with { SogMean = 2.5 }).Pos!.Value;
        await Assert.That(pos.SogMs).IsEqualTo(2.5);
    }

    [Test]
    public async Task VectorPick_SmoothedTrue_UsesTheMean()
    {
        var nav = NavAt(47.4, 8.5, cogRad: 1.0);
        var pos = new MapFrameBuilder().Build(nav, default(FrameSources) with { CogTrueMean = 0.9 }).Pos!.Value;
        await Assert.That(pos.CogTrueRad).IsEqualTo(0.9);
    }

    [Test]
    public async Task FramePos_SerialisesTheKeysApplyFrameReads()
    {
        // Blazor's JS interop uses JsonSerializerDefaults.Web (camelCase).
        // applyFrame reads these keys; a rename would leave the chart
        // unrotated or the radar without a heading, silently.
        var nav = NavAt(47.4, 8.5, sogMs: 2.0, cogRad: 1.5, headingRad: 3.14);
        var pos = new MapFrameBuilder().Build(nav).Pos!.Value;
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(pos,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        var root = json.RootElement;
        await Assert.That(root.GetProperty("iconTrueRad").GetDouble()).IsEqualTo(3.14);
        await Assert.That(root.GetProperty("cogTrueRad").GetDouble()).IsEqualTo(1.5);
        await Assert.That(root.GetProperty("headingTrueRad").GetDouble()).IsEqualTo(3.14);
        await Assert.That(root.GetProperty("sogMs").GetDouble()).IsEqualTo(2.0);
        await Assert.That(root.GetProperty("readout").GetProperty("heading").GetString()).IsEqualTo("180°T");
        await Assert.That(root.GetProperty("readout").GetProperty("cog").GetString()).IsEqualTo("86°T");
    }

    private static System.Text.Json.JsonElement Wire(FramePayload frame) =>
        System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(frame,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))).RootElement;

    [Test]
    public async Task FramePayload_WireKeys_ClearsAndStopping()
    {
        // applyFrame reads frame.clearCurrent, frame.clearLaylines and
        // frame.course.stopping (Blazor interop serialises with the Web
        // defaults): pin the keys so a rename can't silently leave a
        // stale arrow or a wrong dim on the chart.
        var b = new MapFrameBuilder { CourseStopping = true };
        var nav = NavAt(47.4, 8.5);
        nav.ApplyCourseNextPointPosition(47.6, 8.7);
        var json = Wire(b.Build(nav));

        await Assert.That(json.GetProperty("clearCurrent").GetBoolean()).IsTrue();
        await Assert.That(json.GetProperty("clearLaylines").GetBoolean()).IsTrue();
        await Assert.That(json.GetProperty("course").GetProperty("stopping").GetBoolean()).IsTrue();
        await Assert.That(json.GetProperty("course").GetProperty("arrivalRadiusMeters").GetDouble()).IsEqualTo(0.0);
    }

    [Test]
    public async Task FramePayload_WireOmitsFalseClears()
    {
        // A frame that draws the arrow and the laylines carries neither
        // clear: false is the default JS reads for a missing key.
        var b = new MapFrameBuilder { LaylinesVisible = true, LaylinePushEveryNFixes = 1 };
        var nav = NavAt(47.4, 8.5);
        nav.Apply("environment.wind.directionTrue", 3.14);
        nav.Apply("environment.current.setTrue", 1.57);
        nav.Apply("environment.current.drift", 0.5);
        var json = Wire(b.Build(nav));

        await Assert.That(json.TryGetProperty("clearCurrent", out _)).IsFalse();
        await Assert.That(json.TryGetProperty("clearLaylines", out _)).IsFalse();
        await Assert.That(json.TryGetProperty("current", out _)).IsTrue();
        await Assert.That(json.TryGetProperty("laylines", out _)).IsTrue();
    }

    [Test]
    public async Task FirstFix_Emits_Position_But_No_TrackSegment()
    {
        // Track segments need BOTH endpoints - the first tick after
        // boot has no previous point to draw from, so only Pos fires.
        var b = new MapFrameBuilder();
        var frame = b.Build(NavAt(47.4, 8.5, sogMs: 3.0));
        await Assert.That(frame.Pos).IsNotNull();
        await Assert.That(frame.Track).IsNull();
        // Previous position now latched for the next tick.
        await Assert.That(b.PrevLat).IsEqualTo(47.4);
        await Assert.That(b.PrevLon).IsEqualTo(8.5);
    }

    [Test]
    public async Task SecondFix_Emits_Track_From_Previous_To_Current()
    {
        var b = new MapFrameBuilder();
        b.Build(NavAt(47.4, 8.5));
        var frame = b.Build(NavAt(47.5, 8.6, sogMs: 4.0));
        await Assert.That(frame.Track).IsNotNull();
        // Shape: [lat, lon, speedBucket, prevLat, prevLon]; 4 m/s is
        // bucket 3 (3 <= 4 < 5).
        await Assert.That(frame.Track![0]).IsEqualTo(47.5);
        await Assert.That(frame.Track![1]).IsEqualTo(8.6);
        await Assert.That(frame.Track![2]).IsEqualTo(3.0);
        await Assert.That(frame.Track![3]).IsEqualTo(47.4);
        await Assert.That(frame.Track![4]).IsEqualTo(8.5);
    }

    [Test]
    public async Task CourseLine_Fires_When_NextPoint_Present()
    {
        var b = new MapFrameBuilder();
        var nav = NavAt(47.4, 8.5);
        nav.ApplyCourseNextPointPosition(47.6, 8.7);
        var frame = b.Build(nav);
        await Assert.That(frame.Course).IsNotNull();
        await Assert.That(frame.Course!.Value.WpLat).IsEqualTo(47.6);
        await Assert.That(frame.Course!.Value.WpLon).IsEqualTo(8.7);
        await Assert.That(frame.ClearCourse).IsFalse();
        await Assert.That(b.CourseLineDrawn).IsTrue();
    }

    [Test]
    public async Task CourseLine_Stopping_Follows_The_Page_Every_Tick()
    {
        // Stop Navigation tapped: the course line is dimmed while the
        // stop is pending, and drawn normally again once it isn't.
        var b = new MapFrameBuilder();
        var nav = NavAt(47.4, 8.5);
        nav.ApplyCourseNextPointPosition(47.6, 8.7);
        await Assert.That(b.Build(nav).Course!.Value.Stopping).IsFalse();

        b.CourseStopping = true;
        await Assert.That(b.Build(nav).Course!.Value.Stopping).IsTrue();

        b.CourseStopping = false;
        await Assert.That(b.Build(nav).Course!.Value.Stopping).IsFalse();
    }

    [Test]
    public async Task CourseLine_Cleared_On_Transition_To_NoCourse()
    {
        // Course-line-drawn latches so a teardown produces a single
        // clear-course frame, not a sequence of them.
        var b = new MapFrameBuilder();
        var withCourse = NavAt(47.4, 8.5);
        withCourse.ApplyCourseNextPointPosition(47.6, 8.7);
        b.Build(withCourse);
        await Assert.That(b.CourseLineDrawn).IsTrue();

        var noCourse = NavAt(47.4, 8.5);
        var clearFrame = b.Build(noCourse);
        await Assert.That(clearFrame.ClearCourse).IsTrue();
        await Assert.That(clearFrame.Course).IsNull();
        await Assert.That(b.CourseLineDrawn).IsFalse();

        // Subsequent tick with still-no-course should NOT re-emit clear.
        var nextFrame = b.Build(noCourse);
        await Assert.That(nextFrame.ClearCourse).IsFalse();
    }

    [Test]
    public async Task Current_Arrow_Suppressed_Below_Drift_Cutoff()
    {
        var b = new MapFrameBuilder { MinCurrentDriftMs = 0.05 };
        var nav = NavAt(47.4, 8.5);
        nav.Apply("environment.current.setTrue", 1.0);
        nav.Apply("environment.current.drift", 0.04);           // below cutoff
        var frame = b.Build(nav);
        await Assert.That(frame.Current).IsNull();
        await Assert.That(frame.ClearCurrent).IsTrue();
    }

    [Test]
    public async Task Current_Arrow_Included_When_Drift_Above_Cutoff()
    {
        var b = new MapFrameBuilder { MinCurrentDriftMs = 0.05 };
        var nav = NavAt(47.4, 8.5);
        nav.Apply("environment.current.setTrue", 1.57);
        nav.Apply("environment.current.drift", 0.5);
        var frame = b.Build(nav);
        await Assert.That(frame.Current).IsNotNull();
        await Assert.That(frame.Current!.Value.SetRad).IsEqualTo(1.57);
        await Assert.That(frame.Current!.Value.DriftMs).IsEqualTo(0.5);
        await Assert.That(frame.ClearCurrent).IsFalse();
    }

    [Test]
    public async Task Current_Arrow_Cleared_When_Drift_Falls_To_Cutoff()
    {
        // Slack water: the tide eases from 1 kn to the cutoff. The arrow
        // drawn on the ebb must go, not linger as a current that no
        // longer runs. Every frame without an arrow says so, so a frame
        // the page skips or resends still leaves the chart clear.
        var b = new MapFrameBuilder { MinCurrentDriftMs = 0.05 };
        var nav = NavAt(47.4, 8.5);
        nav.Apply("environment.current.setTrue", 1.57);
        nav.Apply("environment.current.drift", 0.5);
        await Assert.That(b.Build(nav).ClearCurrent).IsFalse();

        nav.Apply("environment.current.drift", 0.05);           // at cutoff
        var slack = b.Build(nav);
        await Assert.That(slack.Current).IsNull();
        await Assert.That(slack.ClearCurrent).IsTrue();
        await Assert.That(b.Build(nav).ClearCurrent).IsTrue();
    }

    [Test]
    public async Task Laylines_Suppressed_When_Invisible()
    {
        var b = new MapFrameBuilder { LaylinesVisible = false };
        var nav = NavAt(47.4, 8.5);
        nav.Apply("environment.wind.directionTrue", 3.14);
        for (int i = 0; i < 10; i++)
        {
            var f = b.Build(nav);
            await Assert.That(f.Laylines).IsNull();
            await Assert.That(f.ClearLaylines).IsTrue();
        }
    }

    [Test]
    public async Task Laylines_Throttled_Every_Nth_Fix()
    {
        // Default throttle: every 5th fix after the first, which pushes.
        var b = new MapFrameBuilder { LaylinesVisible = true, LaylinePushEveryNFixes = 5 };
        var nav = NavAt(47.4, 8.5);
        nav.Apply("environment.wind.directionTrue", 3.14);
        await Assert.That(b.Build(nav).Laylines).IsNotNull();
        for (int round = 0; round < 2; round++)
        {
            for (int i = 1; i <= 4; i++)
            {
                var f = b.Build(nav);
                await Assert.That(f.Laylines).IsNull();
                // Between pushes the drawn laylines stay.
                await Assert.That(f.ClearLaylines).IsFalse();
            }
            await Assert.That(b.Build(nav).Laylines).IsNotNull();
        }
    }

    [Test]
    public async Task Laylines_Pushed_On_The_First_Fix_After_Toggled_On()
    {
        // The helm ticks "Show laylines" mid-race: they appear on the
        // next fix, not five fixes later.
        var b = new MapFrameBuilder { LaylinesVisible = false, LaylinePushEveryNFixes = 5 };
        var nav = NavAt(47.4, 8.5);
        nav.Apply("environment.wind.directionTrue", 3.14);
        b.Build(nav);
        b.Build(nav);

        b.LaylinesVisible = true;
        await Assert.That(b.Build(nav).Laylines).IsNotNull();
        await Assert.That(b.Build(nav).Laylines).IsNull();
    }

    [Test]
    public async Task Laylines_ToggledOffAndOn_BetweenTwoFrames_PushedAtOnce()
    {
        // The helm flicks laylines off and on again between two fixes: no
        // frame ever saw them hidden, but the renderer dropped them on
        // the off. The toggle invalidates the renderer state, so the next
        // frame pushes them.
        var b = new MapFrameBuilder { LaylinesVisible = true, LaylinePushEveryNFixes = 5 };
        var nav = NavAt(47.4, 8.5);
        nav.Apply("environment.wind.directionTrue", 3.14);
        await Assert.That(b.Build(nav).Laylines).IsNotNull();

        b.InvalidateLaylines();
        b.InvalidateLaylines();

        var next = b.Build(nav);
        await Assert.That(next.Laylines).IsNotNull();
        await Assert.That(b.LaylinesSkip).IsEqualTo(0);
    }

    [Test]
    public async Task InvalidateLaylines_Keeps_The_ClearCourse_Owed()
    {
        // Navigate Here course drawn, the helm toggles laylines, then the
        // course ends: the clear-course frame is still emitted.
        var b = new MapFrameBuilder { LaylinesVisible = true };
        var withCourse = NavAt(47.4, 8.5);
        withCourse.ApplyCourseNextPointPosition(47.6, 8.7);
        b.Build(withCourse);

        b.InvalidateLaylines();

        await Assert.That(b.CourseLineDrawn).IsTrue();
        await Assert.That(b.Build(NavAt(47.4, 8.5)).ClearCourse).IsTrue();
    }

    [Test]
    public async Task InvalidateRenderer_Owes_No_ClearCourse()
    {
        // The renderer restarted with nothing drawn: a course that ends
        // afterwards needs no clear-course frame.
        var b = new MapFrameBuilder();
        var withCourse = NavAt(47.4, 8.5);
        withCourse.ApplyCourseNextPointPosition(47.6, 8.7);
        b.Build(withCourse);

        b.InvalidateRenderer();

        await Assert.That(b.CourseLineDrawn).IsFalse();
        await Assert.That(b.Build(NavAt(47.4, 8.5)).ClearCourse).IsFalse();
    }

    [Test]
    public async Task Laylines_Pushed_On_The_First_Fix_Once_Wind_Is_Known_Again()
    {
        // Laylines drawn, two frames in, then a snapshot without a true
        // wind direction clears them; the next one with wind redraws at
        // once.
        var b = new MapFrameBuilder { LaylinesVisible = true, LaylinePushEveryNFixes = 5 };
        var withWind = NavAt(47.4, 8.5);
        withWind.Apply("environment.wind.directionTrue", 3.14);
        await Assert.That(b.Build(withWind).Laylines).IsNotNull();
        await Assert.That(b.Build(withWind).Laylines).IsNull();

        await Assert.That(b.Build(NavAt(47.4, 8.5)).ClearLaylines).IsTrue();

        var back = b.Build(withWind);
        await Assert.That(back.Laylines).IsNotNull();
        await Assert.That(back.ClearLaylines).IsFalse();
    }

    [Test]
    public async Task Laylines_Cleared_When_True_Wind_Direction_Unknown()
    {
        // Beating to windward with laylines shown, then a snapshot without
        // a true wind direction: the laylines drawn from the last known
        // wind must go, not keep pointing the helm at stale tacks.
        var b = new MapFrameBuilder { LaylinesVisible = true, LaylinePushEveryNFixes = 1 };
        var withWind = NavAt(47.4, 8.5);
        withWind.Apply("environment.wind.directionTrue", 3.14);
        var drawn = b.Build(withWind);
        await Assert.That(drawn.Laylines).IsNotNull();
        await Assert.That(drawn.ClearLaylines).IsFalse();

        var noWind = b.Build(NavAt(47.4, 8.5));
        await Assert.That(noWind.Laylines).IsNull();
        await Assert.That(noWind.ClearLaylines).IsTrue();
    }

    [Test]
    public async Task Laylines_WpCoords_Only_When_Active_Course()
    {
        // With active course, WP coords pass through so JS can draw
        // layline intercepts with the destination. Without, WP coords
        // are null and JS draws bare laylines from own-boat outward.
        var b = new MapFrameBuilder { LaylinesVisible = true, LaylinePushEveryNFixes = 1 };
        var nav = NavAt(47.4, 8.5);
        nav.Apply("environment.wind.directionTrue", 3.14);
        nav.Apply("environment.wind.angleTrueWater", 0.8);

        var noCourse = b.Build(nav);
        await Assert.That(noCourse.Laylines!.Value.WpLat).IsNull();

        nav.ApplyCourseNextPointPosition(47.6, 8.7);
        var withCourse = b.Build(nav);
        await Assert.That(withCourse.Laylines!.Value.WpLat).IsEqualTo(47.6);
        await Assert.That(withCourse.Laylines!.Value.WpLon).IsEqualTo(8.7);
    }

    [Test]
    public async Task SeededPrevPosition_Fires_Track_Segment_On_First_Tick()
    {
        // Map.razor seeds PrevLat/Lon from the server-side track on
        // page init so the first tick's movement is captured too.
        // Pin that behaviour.
        var b = new MapFrameBuilder { PrevLat = 47.4, PrevLon = 8.5 };
        var frame = b.Build(NavAt(47.41, 8.51, sogMs: 2.0));
        await Assert.That(frame.Track).IsNotNull();
        await Assert.That(frame.Track![3]).IsEqualTo(47.4);
    }

    [Test]
    public async Task SuppressLocalTrack_Drops_TrackSegment_Even_With_BothEndpoints()
    {
        // Map.razor flips SuppressLocalTrack on the route-active /
        // server-track-on transition so the long server polyline can
        // be the trail-of-record without the local trail overlapping
        // it. Pin that the gate kills the segment even when prev +
        // current are both present and the cadence has elapsed.
        var b = new MapFrameBuilder
        {
            PrevLat = 47.4,
            PrevLon = 8.5,
            SuppressLocalTrack = true,
        };
        var frame = b.Build(NavAt(47.5, 8.6, sogMs: 4.0));
        await Assert.That(frame.Track).IsNull();
        // Pos still fires - we want the boat icon to keep moving;
        // it's only the trail polyline that's suppressed.
        await Assert.That(frame.Pos).IsNotNull();
    }

    [Test]
    public async Task SuppressLocalTrack_Off_Resumes_TrackEmission()
    {
        // After the route ends and SuppressLocalTrack is dropped, the
        // trail should resume. PrevLat / PrevLon must be re-seeded by
        // the parent first (Map.razor does this on the deactivation
        // transition); without a seed there's no pair to draw from.
        var b = new MapFrameBuilder { SuppressLocalTrack = true };
        b.Build(NavAt(47.4, 8.5));    // first fix; suppression on, no segment yet
        b.SuppressLocalTrack = false;
        var frame = b.Build(NavAt(47.5, 8.6, sogMs: 4.0));
        await Assert.That(frame.Track).IsNotNull();
        await Assert.That(frame.Track![3]).IsEqualTo(47.4);
    }

    [Test]
    public async Task BearingRef_FollowsTheCoursePreferenceAndVariation()
    {
        // measure tool and MOB labels take their reference from the frame.
        var nav = NavAt(47.4, 8.5);
        await Assert.That(new MapFrameBuilder().Build(nav).BearingRef).IsEqualTo(new ShownReferenceWire("T", 0));
        nav.PreferMagneticCourse = true;
        await Assert.That(new MapFrameBuilder().Build(nav).BearingRef).IsEqualTo(new ShownReferenceWire("T", 0));
        nav.Apply("navigation.magneticVariation", Rad(12));
        var r = new MapFrameBuilder().Build(nav).BearingRef;
        await Assert.That(r.Suffix).IsEqualTo("M");
        await Assert.That(r.OffsetDeg).IsEqualTo(-12).Within(1e-9);
        // Present without a fix too: a measurement needs no own position.
        await Assert.That(new MapFrameBuilder().Build(new NavigationData { PreferMagneticCourse = true }).BearingRef.Suffix)
            .IsEqualTo("T");
    }

    [Test]
    public async Task BearingRef_SerialisesTheKeysApplyFrameReads()
    {
        var nav = NavAt(47.4, 8.5);
        nav.PreferMagneticCourse = true;
        nav.Apply("navigation.magneticVariation", Rad(12));
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(
            new MapFrameBuilder().Build(nav),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        var r = json.RootElement.GetProperty("bearingRef");
        await Assert.That(r.GetProperty("suffix").GetString()).IsEqualTo("M");
        await Assert.That(r.GetProperty("offsetDeg").GetDouble()).IsEqualTo(-12).Within(1e-9);
    }
}
