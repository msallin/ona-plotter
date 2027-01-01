using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;
using OnaPlotter.Services.Map;
using static OnaPlotter.Tests.Engine.ViewRig;

namespace OnaPlotter.Tests.Engine;

/// <summary>Following the boat on a <see cref="ViewRig"/>: the fix, the follow anchor,
/// going back to the boat by itself, and holding still while the helm is busy.</summary>
public class ViewFollowTests
{
    // --- Follow -------------------------------------------------------------------------------

    [Test]
    public async Task Follow_Waits_For_A_Fix_Then_Puts_The_Boat_On_The_Anchor_And_Skips_Sub_Pixel_Moves()
    {
        var r = new ViewRig();
        r.View.SetFollow(true);
        await Assert.That(r.Cam.IsFollowing).IsFalse();

        r.Fix(54.33, 10.14);
        await Assert.That(Px(r.Cam.WorldToScreen(Projection.ToWorld(54.33, 10.14)), r.Cam.FollowAnchor)).IsLessThan(1e-6);
        r.Bridge.Settle();
        long v = r.Cam.Version;
        // About a pixel at zoom 12 (38 m per px at this latitude): skipped.
        r.Fix(54.33 + 0.000005, 10.14);
        await Assert.That(r.Cam.Version).IsEqualTo(v);
        r.Fix(54.34, 10.14);
        await Assert.That(r.Cam.Version).IsNotEqualTo(v);
        await Assert.That(r.Bridge.FrameRequested).IsTrue();
        await Assert.That(Px(r.Cam.WorldToScreen(Projection.ToWorld(54.34, 10.14)), r.Cam.FollowAnchor)).IsLessThan(1e-6);

        r.View.SetFollow(false);
        await Assert.That(r.Cam.IsFollowing).IsFalse();
        r.Fix(54.35, 10.14);
        await Assert.That(r.Cam.IsFollowing).IsFalse();
        await r.Calls();
        await Assert.That(r.Page.Follows).IsEmpty();
        // So does the page letting go of the boat.
        r.View.SetFollow(true);
        await Assert.That(r.Cam.IsFollowing).IsTrue();
        r.View.LetGoOfBoat();
        await Assert.That(r.Cam.IsFollowing).IsFalse();
    }

    [Test]
    public async Task Follow_Reports_The_Bounds_Each_Quarter_Of_The_View_It_Moves_The_Chart()
    {
        var r = new ViewRig();
        r.View.SetFollow(true);
        // North, in steps of a tenth of the view's shorter side.
        double step = Math.Min(r.Cam.ViewportWidth, r.Cam.ViewportHeight) / 10 / r.Cam.Scale;
        var start = Projection.ToWorld(Lat, Lon);
        async Task Sail(int from, int to)
        {
            for (int i = from; i <= to; i++)
            {
                var (lat, lon) = Projection.ToLatLon(new WorldPoint(start.X, start.Y - i * step));
                r.Fix(lat, lon);
            }
            await r.Calls();
        }

        await Sail(1, 3);
        int reports = r.Page.Bounds.Count;
        await Sail(4, 5);
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(reports);
        await Sail(6, 6);
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(reports + 1);
        await Assert.That(r.Page.Bounds[^1].Lat).IsEqualTo(Projection.ToLatLon(r.Cam.Center).Lat).Within(1e-9);
        await Sail(7, 12);
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(reports + 3);
    }

    // --- The follow anchor --------------------------------------------------------------------

    // Following at 3 m/s with a quarter of look-ahead: 256 px across, 192 down.
    private static ViewRig UnderWay(double courseDeg, OrientationMode mode = OrientationMode.North)
    {
        var r = new ViewRig();
        r.View.SetFollowLookAhead(0.25);
        r.View.SetMapOrientation(mode);
        r.View.SetFollow(true);
        r.Fix(headDeg: 20, courseDeg: courseDeg, speedMps: 3, waypointDeg: 40);
        r.Bridge.Settle(200);
        return r;
    }

    // Where the boat is, from the middle of the chart, to the pixel.
    private static (double X, double Y) BoatAt(ViewRig r)
    {
        var p = r.Cam.WorldToScreen(Boat) - r.Cam.ViewportCenter;
        return (Math.Round(p.X) + 0.0, Math.Round(p.Y) + 0.0);
    }

    [Test]
    [Arguments(OrientationMode.North, -256, 0)]
    [Arguments(OrientationMode.Course, 0, 192)]
    [Arguments(OrientationMode.Head, 0, 192)]
    [Arguments(OrientationMode.Waypoint, 0, 192)]
    public async Task A_Followed_Boat_Under_Way_Sees_Further_Ahead(OrientationMode mode, double x, double y)
        => await Assert.That(BoatAt(UnderWay(90, mode))).IsEqualTo((x, y));

    // The waypoint is up at 40°.
    [Test]
    [Arguments(OrientationMode.Waypoint, 0)]
    [Arguments(OrientationMode.Course, 192)]
    [Arguments(OrientationMode.Head, 192)]
    public async Task Sailing_Away_From_The_Waypoint_Takes_The_View_Ahead_From_Waypoint_Up_Only(OrientationMode mode, double y)
        => await Assert.That(BoatAt(UnderWay(220, mode))).IsEqualTo((0.0, y));

    [Test]
    public async Task ZoomToBoat_Under_Way_Keeps_Follow_And_The_View_Ahead()
    {
        var r = UnderWay(90);
        r.View.ZoomToBoat();
        r.Bridge.Settle(200);
        await r.Calls();

        await Assert.That(r.Cam.Zoom).IsEqualTo(ViewLayer.BoatMinZoom);
        await Assert.That(r.Cam.IsFollowing).IsTrue();
        await Assert.That(BoatAt(r)).IsEqualTo((-256.0, 0.0));
        await Assert.That(r.Page.Follows).IsEmpty();
    }

    [Test]
    public async Task A_Tack_Slides_The_Boat_Across_Without_A_Jump_And_Follow_Stays()
    {
        var r = UnderWay(90);
        r.Fix(courseDeg: 0, speedMps: 3);
        await Assert.That(BoatAt(r)).IsEqualTo((-256.0, 0.0));
        double furthest = 0;
        while (r.Bridge.FrameRequested)
        {
            var before = r.Cam.WorldToScreen(Boat);
            r.Bridge.Frame();
            furthest = Math.Max(furthest, Px(before, r.Cam.WorldToScreen(Boat)));
        }
        await r.Calls();
        await Assert.That(BoatAt(r)).IsEqualTo((0.0, 192.0));
        await Assert.That(furthest).IsLessThan(12.0);
        await Assert.That(r.Page.Follows).IsEmpty();
    }

    [Test]
    public async Task Without_A_Course_The_Boat_Goes_To_The_Middle_As_The_Chart_Goes_North_Up()
    {
        var r = UnderWay(90, OrientationMode.Course);
        r.Fix(speedMps: 3);
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(0.0).Within(1e-9);
        await Assert.That(BoatAt(r)).IsEqualTo((0.0, 0.0));
    }

    [Test]
    public async Task A_Mode_Switch_Moves_The_Boat_For_The_New_Way_Up()
    {
        var r = UnderWay(90);
        r.View.SetMapOrientation(OrientationMode.Course);
        r.Bridge.Settle(200);
        await Assert.That(BoatAt(r)).IsEqualTo((0.0, 192.0));
        r.View.SetMapOrientation(OrientationMode.North);
        r.Bridge.Settle(200);
        await Assert.That(BoatAt(r)).IsEqualTo((-256.0, 0.0));
    }

    [Test]
    public async Task Turning_The_Device_Keeps_The_Boat_On_The_Chart()
    {
        var r = UnderWay(90);
        r.Host.OnResize(300, 700, 2);
        // At once, before the page sends another frame.
        await Assert.That(BoatAt(r)).IsEqualTo((-75.0, 0.0));
    }

    [Test]
    public async Task The_Boat_Lies_In_The_Part_Of_The_Chart_The_Hud_Leaves()
    {
        var r = UnderWay(90, OrientationMode.Course);
        // A bar over the bottom 168 px: 600 are left, their middle 84 px up.
        r.View.SetHudBoxes([W, H, 0, H - 168, W, H]);
        await Assert.That(BoatAt(r)).IsEqualTo((0.0, -84.0 + 150));

        // A card that comes later slides it.
        r.View.SetHudBoxes([W, H, 0, H - 168, W, H, 0, 0, W, 100]);
        await Assert.That(BoatAt(r)).IsEqualTo((0.0, -84.0 + 150));
        r.Bridge.Settle(200);
        await Assert.That(BoatAt(r)).IsEqualTo((0.0, -34.0 + 125));
        await Assert.That(r.Cam.IsFollowing).IsTrue();
    }

    [Test]
    public async Task A_Slide_Of_Just_The_Least_Distance_Is_Made()
    {
        var r = new ViewRig();
        r.View.SetHudBoxes([W, H]);
        r.View.SetFollow(true);
        r.Fix();
        r.Bridge.Settle(200);
        double Right() => r.Cam.WorldToScreen(Boat).X - r.Cam.ViewportCenter.X;
        await Assert.That(Right()).IsEqualTo(0.0).Within(1e-6);

        // A card 3 px wide down the left edge: the free middle is 1.5 px on.
        r.View.SetHudBoxes([W, H, 0, 0, 3, H]);
        r.Bridge.Settle(200);

        await Assert.That(Right()).IsEqualTo(ViewLayer.FollowPanMinPx).Within(1e-6);
    }

    [Test]
    public async Task A_Banner_That_Came_And_Went_Leaves_The_Boat_Where_It_Was()
    {
        var r = UnderWay(90, OrientationMode.Course);
        double[] cards = [W, H, 0, H - 168, W, H], banner = [.. cards, 0, 0, W, 60];
        r.View.SetHudBoxes(cards);
        var before = BoatAt(r);
        r.View.SetHudBoxes(banner);
        r.Bridge.Settle(200);
        r.View.SetHudBoxes(cards);
        r.Bridge.Settle(200);
        await Assert.That(BoatAt(r)).IsNotEqualTo(before);

        r.Time.Advance(FollowAnchor.HudSettles);
        r.Bridge.Settle(200);
        await Assert.That(BoatAt(r)).IsEqualTo(before);
    }

    [Test]
    public async Task On_A_Turned_Device_The_Boat_Waits_For_The_Hud_In_The_Whole_Chart()
    {
        var r = UnderWay(90, OrientationMode.Course);
        r.View.SetHudBoxes([W, H, 0, H - 168, W, H]);
        r.Host.OnResize(H, W, 2);
        await Assert.That(BoatAt(r)).IsEqualTo((0.0, 256.0));
        r.Bridge.Settle(200);
        r.View.SetHudBoxes([H, W, 0, W - 200, H, W]);
        // Put there at once, to be drawn.
        await Assert.That(r.Bridge.FrameRequested).IsTrue();
        await Assert.That(BoatAt(r)).IsEqualTo((0.0, -100.0 + 206));
    }

    [Test]
    public async Task Nothing_Slides_Under_A_Finger_And_The_Slide_Is_Made_Up_For_After_It()
    {
        var r = UnderWay(90);
        r.Fix(courseDeg: 0, speedMps: 3);
        r.Frames(400);
        r.Pointer(PointerEventType.Down, 1, 500, 300);
        r.Bridge.Frame();
        var held = r.Cam.Center;
        r.Fix(courseDeg: 0, speedMps: 3);
        r.Frames(300);
        await Assert.That(r.Cam.Center).IsEqualTo(held);

        r.Pointer(PointerEventType.Up, 1, 500, 300);
        r.Bridge.Settle(200);
        r.Fix(courseDeg: 0, speedMps: 3);
        r.Bridge.Settle(200);
        await Assert.That(BoatAt(r)).IsEqualTo((0.0, 192.0));
    }

    [Test]
    public async Task Another_Look_Ahead_Slides_The_Boat_At_Once()
    {
        var r = UnderWay(90);
        r.View.SetFollowLookAhead(0.1);
        r.Bridge.Settle(200);
        await Assert.That(BoatAt(r)).IsEqualTo((-102.0, 0.0));
    }

    [Test]
    public async Task A_Device_Turned_During_A_Slide_Has_The_Boat_In_Its_Place_At_Once()
    {
        var r = UnderWay(90);
        r.View.SetFollowLookAhead(0.1);
        r.Frames(100);
        r.Host.OnResize(300, 700, 2);
        var placed = BoatAt(r);

        // The slide would go on from here.
        r.Frames(100);

        await Assert.That(BoatAt(r)).IsEqualTo(placed);
    }

    // The helm is busy: the boat only moves when it cannot be seen. From the
    // middle of the 1024 by 768 chart, on either side of each edge.
    [Test]
    [Arguments(-502, 0, true)]
    [Arguments(-492, 0, false)]
    [Arguments(502, 0, true)]
    [Arguments(492, 0, false)]
    [Arguments(0, -374, true)]
    [Arguments(0, -364, false)]
    [Arguments(0, 374, true)]
    [Arguments(0, 364, false)]
    public async Task A_Busy_Helms_Boat_Comes_Back_From_The_Charts_Edge(double x, double y, bool hidden)
    {
        var r = UnderWay(90);
        r.View.SetHelmBusy(true);
        r.Cam.SetFollowOffset(new ScreenPoint(x, y));

        r.Fix(courseDeg: 90, speedMps: 3);
        r.Bridge.Settle(200);

        await Assert.That(BoatAt(r)).IsEqualTo(hidden ? (-256.0, 0.0) : (x, y));
    }

    // --- Resume -------------------------------------------------------------------------------

    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(20);

    // Under way, course up, to be followed again 20 s after a pan.
    private static ViewRig Resuming(double courseDeg = 90)
    {
        var r = UnderWay(courseDeg, OrientationMode.Course);
        r.View.SetFollowResume(Delay);
        return r;
    }

    private static async Task<string> FollowHeard(ViewRig r)
    {
        await r.Calls();
        return string.Join(" ", r.Page.Follows);
    }

    [Test]
    [Arguments("drag")]
    [Arguments("arrow")]
    public async Task After_A_Pan_The_Chart_Goes_Back_To_The_Boat_By_Itself(string how)
    {
        var r = Resuming();
        await r.View.EnableKeyboardShortcutsAsync([]);
        if (how == "drag") r.Drag(500, 300, 700, 250);
        else r.Keys!.Press(KeyboardLayer.ArrowUp);
        r.Bridge.Settle(200);
        var panned = BoatAt(r);
        await Assert.That(await FollowHeard(r)).IsEqualTo("False");
        await Assert.That(string.Join(" ", r.Page.Waiting)).IsEqualTo("True");

        r.Time.Advance(Delay - TimeSpan.FromSeconds(1));
        await Assert.That(r.View.IsFollowing).IsFalse();
        r.Time.Advance(TimeSpan.FromSeconds(1));

        // It starts from where the boat is, and ends on the anchor.
        await Assert.That(r.View.IsFollowing).IsTrue();
        await Assert.That(BoatAt(r)).IsEqualTo(panned);
        r.Bridge.Settle(200);
        await Assert.That(BoatAt(r)).IsEqualTo((0.0, 192.0));
        await Assert.That(await FollowHeard(r)).IsEqualTo("False True");
        await Assert.That(string.Join(" ", r.Page.Waiting)).IsEqualTo("True False");
    }

    [Test]
    public async Task A_Boat_Far_Off_Is_Shown_At_Once()
    {
        var r = Resuming();
        r.Drag(500, 300, 700, 250);
        r.Cam.JumpTo(Projection.ToWorld(Lat + 3, Lon));
        r.Time.Advance(Delay);
        await Assert.That(BoatAt(r)).IsEqualTo((0.0, 192.0));
    }

    [Test]
    public async Task Without_A_Fix_The_Resumed_Follow_Waits_For_One()
    {
        var r = Resuming();
        r.Drag(500, 300, 700, 250);
        r.View.ApplyFrame(default);
        var center = r.Cam.Center;
        r.Time.Advance(Delay);
        await Assert.That(r.Cam.Center).IsEqualTo(center);
        r.Fix(courseDeg: 90, speedMps: 3);
        await Assert.That(BoatAt(r)).IsEqualTo((0.0, 192.0));
    }

    [Test]
    public async Task A_Pan_While_The_Resumed_Follow_Waits_For_A_Fix_Breaks_It_Again()
    {
        var r = Resuming();
        r.Drag(500, 300, 700, 250);
        r.View.ApplyFrame(default);
        r.Time.Advance(Delay);

        r.Drag(500, 300, 700, 250);
        var center = r.Cam.Center;
        r.Fix(courseDeg: 90, speedMps: 3);

        await Assert.That(r.Cam.Center).IsEqualTo(center);
        await Assert.That(r.View.IsFollowing).IsFalse();
    }

    [Test]
    public async Task Follow_Switched_Off_Before_The_First_Fix_Leaves_The_Chart()
    {
        var r = new ViewRig();
        r.View.SetFollow(true);
        r.View.SetFollow(false);

        await Assert.That(r.Cam.IsFollowArmed).IsFalse();
    }

    private static void LookAt(ViewRig r, string what)
    {
        switch (what)
        {
            case "fit": r.View.FitBounds(54.4, 10.2, 54.5, 10.3, default); break;
            case "search": r.View.FlyToSearchResult(54.4, 10.2, 13); break;
            // As the page shows a waypoint.
            default: r.View.LetGoOfBoat(); r.View.PanTo(54.33, 10.15); break;
        }
        r.Bridge.Settle(200);
    }

    [Test]
    [Arguments("fit")]
    [Arguments("search")]
    [Arguments("focus")]
    public async Task What_The_Helm_Asked_To_See_Stays_Until_The_Helm_Pans_On(string what)
    {
        // From a followed boat, and in place of a pan that would have resumed.
        foreach (bool panned in new[] { false, true })
        {
            var r = Resuming();
            if (panned) r.Drag(500, 300, 700, 250);
            LookAt(r, what);
            r.Wheel(300, 300, -100);
            r.Bridge.Settle(200);
            var center = r.Cam.Center;
            r.Time.Advance(10 * Delay);
            await Assert.That(r.View.IsFollowing).IsFalse();
            await Assert.That(r.Cam.Center).IsEqualTo(center);

            r.Drag(500, 300, 700, 250);
            r.Time.Advance(Delay);
            await Assert.That(r.View.IsFollowing).IsTrue();
        }
    }

    [Test]
    [Arguments("tap")]
    [Arguments("wheel")]
    [Arguments("zoom button")]
    [Arguments("another pan")]
    [Arguments("right click")]
    [Arguments("shortcut key")]
    public async Task Each_Touch_Of_The_Chart_Starts_The_Wait_Anew(string how)
    {
        var r = Resuming();
        await r.View.EnableKeyboardShortcutsAsync(["o"]);
        r.Drag(500, 300, 700, 250);
        r.Time.Advance(Delay - TimeSpan.FromSeconds(1));
        switch (how)
        {
            case "tap":
                r.Pointer(PointerEventType.Down, 1, 300, 300);
                r.Pointer(PointerEventType.Up, 1, 300, 300);
                break;
            case "wheel": r.Wheel(300, 300, -100); break;
            case "zoom button": r.View.ZoomByLevels(zoomIn: true, 1); break;
            case "shortcut key": r.Keys!.Press("o"); break;
            case "another pan": r.Drag(500, 300, 520, 300); break;
            default: r.Pointer(PointerEventType.Down, 2, 300, 300, PointerKind.Mouse, buttons: 2); break;
        }
        r.Bridge.Settle(200);
        r.Time.Advance(Delay - TimeSpan.FromSeconds(1));
        await Assert.That(r.View.IsFollowing).IsFalse();
        r.Time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(r.View.IsFollowing).IsTrue();
    }

    [Test]
    public async Task A_Chart_That_Turns_With_The_Boat_Does_Not_Put_The_Resume_Off()
    {
        var r = Resuming();
        r.Drag(500, 300, 700, 250);
        for (int s = 1; s <= Delay.TotalSeconds; s++)
        {
            r.Time.Advance(TimeSpan.FromSeconds(1));
            r.Fix(courseDeg: 90 + 15 * (s % 2), speedMps: 3);
            r.Bridge.Settle(200);
        }
        await Assert.That(r.View.IsFollowing).IsTrue();
    }

    [Test]
    public async Task No_Resume_While_A_Finger_Is_Down()
    {
        var r = Resuming();
        r.Drag(500, 300, 700, 250);
        r.Pointer(PointerEventType.Down, 1, 300, 300);
        r.Bridge.Frame();
        r.Time.Advance(3 * Delay);
        await Assert.That(r.View.IsFollowing).IsFalse();
        r.Pointer(PointerEventType.Up, 1, 300, 300);
        r.Bridge.Settle(200);
        r.Time.Advance(Delay);
        await Assert.That(r.View.IsFollowing).IsTrue();
    }

    [Test]
    public async Task A_Dark_Screen_Does_Not_Count_As_Leaving_The_Chart_Alone()
    {
        var r = Resuming();
        r.Drag(500, 300, 700, 250);
        var center = r.Cam.Center;
        r.Time.Advance(Delay / 2);
        r.Visibility.OnHidden!(true);
        r.Time.Advance(10 * Delay);
        r.Visibility.OnHidden(false);
        r.Time.Advance(Delay - TimeSpan.FromSeconds(1));
        await Assert.That(r.View.IsFollowing).IsFalse();
        await Assert.That(r.Cam.Center).IsEqualTo(center);
        r.Time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(r.View.IsFollowing).IsTrue();

        r.View.Dispose();
        await Assert.That(r.Visibility.Stopped).IsTrue();
    }

    [Test]
    public async Task The_Helm_Switching_Follow_Ends_The_Wait()
    {
        var r = Resuming();
        r.Drag(500, 300, 700, 250);
        // What the drag told the page reads the follow as it is then.
        await r.Calls();
        r.View.SetFollow(true);
        r.View.SetFollow(false);
        r.Bridge.Settle(200);
        r.Time.Advance(2 * Delay);
        await Assert.That(r.View.IsFollowing).IsFalse();
        await Assert.That(await FollowHeard(r)).IsEqualTo("False");
        // Nothing brings back what the helm switched off.
        LookAt(r, "search");
        r.Drag(500, 300, 700, 250);
        r.Time.Advance(2 * Delay);
        await Assert.That(r.View.IsFollowing).IsFalse();
    }

    // --- The chart holds still ------------------------------------------------------------------

    [Test]
    public async Task The_Chart_Does_Not_Move_By_Itself_While_The_Helm_Is_Busy()
    {
        var r = Resuming();
        r.Drag(500, 300, 700, 250);
        r.View.SetHelmBusy(true);
        var center = r.Cam.Center;
        r.Time.Advance(10 * Delay);
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.Center).IsEqualTo(center);
        r.View.SetHelmBusy(false);
        r.Time.Advance(Delay - TimeSpan.FromSeconds(1));
        await Assert.That(r.View.IsFollowing).IsFalse();
        r.Time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(r.View.IsFollowing).IsTrue();
    }

    [Test]
    public async Task While_The_Helm_Is_Busy_A_Followed_Boat_Slides_Only_Out_From_Under_A_Card()
    {
        var r = UnderWay(90);
        r.View.SetHudBoxes([W, H]);
        // A tack, half way through when the helm starts to edit.
        r.Fix(courseDeg: 0, speedMps: 3);
        r.Frames(500);
        r.View.SetHelmBusy(true);
        var center = r.Cam.Center;
        r.Bridge.Settle(200);
        r.Fix(courseDeg: 0, speedMps: 3);
        // The edit bar over the bottom, clear of the boat.
        r.View.SetHudBoxes([W, H, 0, H - 80, W, H]);
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.Center).IsEqualTo(center);

        // A list over the left half, the boat under it.
        r.View.SetHudBoxes([W, H, 0, 0, W / 2, H]);
        r.Bridge.Settle(200);
        await Assert.That(BoatAt(r)).IsEqualTo((256.0, 192.0));
        r.View.SetHudBoxes([W, H]);
        r.View.SetHelmBusy(false);
        r.Bridge.Settle(200);
        await Assert.That(BoatAt(r)).IsEqualTo((0.0, 192.0));
    }

    [Test]
    public async Task A_Boat_On_Its_Way_Back_Comes_Into_Sight_Though_The_Helm_Gets_Busy()
    {
        var r = Resuming();
        r.Drag(100, 300, 900, 300);
        r.Time.Advance(Delay);
        r.Frames(100);
        r.View.SetHelmBusy(true);
        await Assert.That(BoatAt(r).X).IsGreaterThan(W / 2);

        r.Fix(courseDeg: 90, speedMps: 3);
        r.Bridge.Settle(200);

        await Assert.That(BoatAt(r)).IsEqualTo((0.0, 192.0));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Pan_Before_The_First_Fix_Breaks_Follow_Too(bool byArrow)
    {
        var r = new ViewRig();
        r.View.SetFollow(true);
        await r.View.EnableKeyboardShortcutsAsync([]);

        if (byArrow)
        {
            r.Keys!.Press(KeyboardLayer.ArrowUp);
            r.Bridge.Settle(200);
        }
        else r.Drag(500, 400, 600, 400);
        var center = r.Cam.Center;
        r.Fix(54.0, 10.0);
        await r.Calls();

        await Assert.That(r.View.IsFollowing).IsFalse();
        await Assert.That(r.Page.Follows).IsEquivalentTo([false]);
        // The first fix leaves the view where the helm put it.
        await Assert.That(r.Cam.Center).IsEqualTo(center);
    }

    [Test]
    public async Task ZoomToBoat_And_The_Search_During_A_Zoom_Keep_The_Zoom_It_Lands_On()
    {
        var r = new ViewRig();
        r.Fix();
        foreach (var command in new Action[]
                 {
                     () => r.View.ZoomToBoat(),
                     () => r.View.FlyToSearchResult(Lat + 0.001, Lon, null),
                 })
        {
            r.View.Animator.SetView(r.Cam.Center, 14);
            r.Bridge.Settle(200);
            r.View.Animator.ZoomAbout(14.5, r.Cam.ViewportCenter);
            r.Bridge.Frame();
            r.Bridge.Frame();
            r.Bridge.Frame();
            await Assert.That(r.Cam.Zoom).IsLessThan(14.5);

            command();
            r.Bridge.Settle(200);
            await Assert.That(r.Cam.Zoom).IsEqualTo(14.5);
        }
    }

    [Test]
    public async Task PanTo_The_Boat_While_Following_Is_Nothing_Elsewhere_It_Breaks_Follow()
    {
        var r = new ViewRig();
        r.View.SetFollow(true);
        r.Fix();
        r.Bridge.Settle(200);

        r.View.PanTo(Lat, Lon);
        await Assert.That(r.Bridge.FrameRequested).IsFalse();
        await Assert.That(r.Cam.IsFollowing).IsTrue();

        r.View.PanTo(Lat + 0.02, Lon);
        r.Bridge.Settle(200);
        await r.Calls();
        await Assert.That(r.Cam.IsFollowing).IsFalse();
        await Assert.That(r.Page.Follows).IsEquivalentTo([false]);
    }
}
