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

    [Test]
    public async Task FramePos_HeadingTrueRad_TracksHeadingTrueRegardlessOfHelmDisplayChoice()
    {
        // The radar overlay paints against a true-north canvas. If the
        // helm flips PreferMagneticHeading on, the HUD readouts swap to
        // magnetic but the radar must keep using true. FramePos carries
        // a separate HeadingTrueRad channel for the geometry path; this
        // pins that it follows NavigationData.HeadingTrueResolved (true,
        // or magnetic corrected by variation) and ignores the display
        // preference.
        var b = new MapFrameBuilder();
        var nav = NavAt(47.4, 8.5, headingRad: 3.53);  // headingTrue 202°
        nav.Apply("navigation.headingMagnetic", 3.67);  // 210°
        nav.PreferMagneticHeading = true;

        var frame = b.Build(nav);
        await Assert.That(frame.Pos).IsNotNull();
        // Display heading follows the helm's pick.
        await Assert.That(frame.Pos!.Value.HeadingRad).IsEqualTo(3.67);
        // Radar-bound true heading is the true value regardless.
        await Assert.That(frame.Pos!.Value.HeadingTrueRad).IsEqualTo(3.53);
    }

    [Test]
    public async Task FramePos_HeadingTrueRad_SerialisesAs_headingTrueRad_InCamelCase()
    {
        // Blazor's JS interop uses JsonSerializerDefaults.Web (camelCase
        // policy). The JS side reads `p.headingTrueRad`; pin the wire
        // key name so a future serialization-config change can't
        // silently break the field name (the JS would read undefined,
        // fall through the heading chain, and the radar overlay would
        // quietly mis-rotate again).
        var b = new MapFrameBuilder();
        var nav = NavAt(47.4, 8.5, headingRad: 3.14);
        var frame = b.Build(nav);
        var json = System.Text.Json.JsonSerializer.Serialize(frame.Pos!.Value,
            new System.Text.Json.JsonSerializerOptions(
                System.Text.Json.JsonSerializerDefaults.Web));
        await Assert.That(json).Contains("\"headingTrueRad\":3.14");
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
}
