using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.Engine.ViewRig;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="ViewLayer"/> on a <see cref="ViewRig"/>: pan (breaking follow),
/// pinch, wheel and double-tap about the follow anchor, no two-finger rotate,
/// the camera commands' animations (asking for frames, then none),
/// orientation by the true-north rule, the debounced bounds report, the test
/// handle's camera read, and teardown.
/// </summary>
public class ViewLayerTests
{
    // --- Gestures -----------------------------------------------------------------------------

    [Test]
    public async Task A_Pan_Moves_The_Chart_Under_The_Finger_Breaks_Follow_And_The_Page_Hears_It_Once()
    {
        var r = new ViewRig(bearing: 30);
        r.View.SetFollow(true);
        r.Fix();
        r.Bridge.Settle(200);
        var grabbed = r.Cam.ScreenToWorld(new ScreenPoint(500, 400));

        r.Drag(500, 400, 620, 330);
        await r.Calls();

        await Assert.That(Px(r.Cam.WorldToScreen(grabbed), new ScreenPoint(620, 330))).IsLessThan(1e-6);
        await Assert.That(r.Cam.IsFollowing).IsFalse();
        await Assert.That(r.View.IsFollowing).IsFalse();
        await Assert.That(r.Page.Follows).IsEquivalentTo([false]);
        // The next fix leaves the view where the helm put it.
        var center = r.Cam.Center;
        r.Fix(Lat + 0.001);
        await Assert.That(r.Cam.Center).IsEqualTo(center);
    }

    [Test]
    public async Task A_Pinch_While_Following_Zooms_About_The_Follow_Anchor_And_Keeps_Follow()
    {
        var r = new ViewRig(bearing: 50);
        r.View.SetFollow(true);
        r.Fix();
        r.Bridge.Settle(200);

        r.Pointer(PointerEventType.Down, 1, 300, 300);
        r.Pointer(PointerEventType.Down, 2, 400, 300);
        r.Bridge.Frame();
        for (int i = 1; i <= 5; i++)
        {
            r.Pointer(PointerEventType.Move, 1, 300 - 10 * i, 300);
            r.Pointer(PointerEventType.Move, 2, 400 + 10 * i, 300);
            r.Bridge.Frame();
        }
        r.Pointer(PointerEventType.Up, 1, 250, 300);
        r.Pointer(PointerEventType.Up, 2, 450, 300);
        r.Bridge.Settle(200);
        await r.Calls();

        // 100 px to 200 px is one level, landing on the half-step grid.
        await Assert.That(r.Cam.Zoom).IsEqualTo(13.0);
        await Assert.That(r.Cam.IsFollowing).IsTrue();
        await Assert.That(Px(r.Cam.WorldToScreen(Boat), r.Cam.FollowAnchor)).IsLessThan(1e-6);
        await Assert.That(r.Page.Follows).IsEmpty();
    }

    // --- Camera commands ----------------------------------------------------------------------

    [Test]
    [Arguments("pan")]
    [Arguments("jump")]
    [Arguments("step")]
    public async Task A_Program_Placing_The_Camera_Stops_What_Would_Undo_It(string how)
    {
        var r = new ViewRig();
        r.View.PanTo(Lat + 0.01, Lon + 0.01);
        r.View.Animator.TurnTo(90);
        for (int i = 0; i < 4; i++) r.Bridge.Frame();
        await Assert.That(r.View.Animator.IsMoving && r.View.Animator.IsTurning).IsTrue();
        int settles = 0;
        r.Cam.BoundsChanged += _ => settles++;

        switch (how)
        {
            case "pan": r.Host.OnCameraPanBy(30, -20); break;
            case "jump": r.Host.OnCameraJump(43.2, -7.6, 13); break;
            default: r.Host.OnCameraStep(43.2, -7.6, 13, 200); break;
        }
        var placed = (r.Cam.Center, r.Cam.Zoom);
        r.Bridge.Settle(200);

        await Assert.That((r.Cam.Center, r.Cam.Zoom)).IsEqualTo(placed);
        // Only a camera step sets the bearing; its settle is OnCameraEnd.
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(how == "step" ? 200 : 90).Within(1e-9);
        // The placing and the end of the turn it left running.
        await Assert.That(settles).IsEqualTo(how == "step" ? 0 : 2);
    }

    [Test]
    public async Task A_Camera_Step_Takes_Over_The_Settle_An_Ended_Move_Owes_And_The_Turn()
    {
        var r = new ViewRig();
        r.View.PanTo(Lat + 0.01, Lon + 0.01);
        r.View.Animator.TurnTo(90);
        while (r.View.Animator.IsMoving) r.Bridge.Frame();
        await Assert.That(r.View.Animator.IsTurning).IsTrue();
        int settles = 0;
        r.Cam.BoundsChanged += _ => settles++;

        r.Host.OnCameraStep(43.2, -7.6, 13, 200);
        r.Bridge.Settle(200);
        await Assert.That(settles).IsEqualTo(0);
        r.Host.OnCameraEnd();
        await Assert.That(settles).IsEqualTo(1);

        // Near the stopped turn's target, far from the chart's bearing: eased.
        r.View.Animator.TurnTo(95);
        await Assert.That(r.View.Animator.IsTurning).IsTrue();
    }

    [Test]
    public async Task Animations_Ask_For_Frames_Then_Stop_And_Report_The_Bounds_Once()
    {
        var r = new ViewRig();
        await r.Calls();
        int reports = r.Page.Bounds.Count;
        var target = Projection.ToWorld(Lat + 0.01, Lon + 0.01);

        r.View.PanTo(Lat + 0.01, Lon + 0.01);
        await Assert.That(r.Bridge.FrameRequested).IsTrue();
        int frames = r.Bridge.Settle(200);
        await r.Calls();

        await Assert.That(r.Cam.Center.X).IsEqualTo(target.X).Within(1e-12);
        await Assert.That(r.Cam.Center.Y).IsEqualTo(target.Y).Within(1e-12);
        await Assert.That(r.Bridge.FrameRequested).IsFalse();
        // The pan's frames, then none: the debounce waits on its clock.
        await Assert.That(frames).IsLessThanOrEqualTo((int)(CameraAnimator.PanDurationMs / 16) + 2);
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(reports);
        await r.Debounced();
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(reports + 1);
        await Assert.That(r.Page.Bounds[^1].Lat).IsEqualTo(Lat + 0.01).Within(1e-9);
        await Assert.That(r.Page.Bounds[^1].Zoom).IsEqualTo(12.0);
    }

    [Test]
    public async Task The_First_Fix_Shows_The_Boat_At_Once_And_Reports_The_View()
    {
        var r = new ViewRig();
        await r.Calls();
        int reports = r.Page.Bounds.Count;

        r.View.ShowFirstFix(48.0, 7.85, 14);

        await Assert.That(r.Cam.Center).IsEqualTo(Projection.ToWorld(48.0, 7.85));
        await Assert.That(r.Cam.Zoom).IsEqualTo(14.0);
        await r.Debounced();
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(reports + 1);
        await Assert.That(r.Page.Bounds[^1].Zoom).IsEqualTo(14.0);
    }

    [Test]
    public async Task The_First_Fix_Keeps_A_Waiting_Follow_Which_Then_Puts_The_Boat_On_Its_Anchor()
    {
        var r = new ViewRig();
        r.View.SetFollow(true);

        r.View.ShowFirstFix(48.0, 7.85, 14);
        r.Fix(48.0, 7.85);
        await r.Calls();

        await Assert.That(r.Cam.Zoom).IsEqualTo(14.0);
        await Assert.That(Px(r.Cam.WorldToScreen(Projection.ToWorld(48.0, 7.85)), r.Cam.FollowAnchor)).IsLessThan(1e-6);
        await Assert.That(r.Page.Follows).IsEmpty();
    }

    [Test]
    [Arguments("drag")]
    [Arguments("zoom")]
    [Arguments("fit just asked for")]
    public async Task The_First_Fix_Leaves_A_View_That_Was_Moved(string how)
    {
        async Task<(WorldPoint, double)> Run(bool fix)
        {
            var r = new ViewRig();
            switch (how)
            {
                case "drag": r.Drag(500, 400, 620, 330); break;
                case "zoom": r.Wheel(500, 400, -100); r.Bridge.Settle(200); break;
                default: r.View.FitBounds(Lat, Lon, Lat + 0.2, Lon + 0.2, default); break;
            }
            if (fix) r.View.ShowFirstFix(48.0, 7.85, 14);
            r.Bridge.Settle(200);
            return (r.Cam.Center, r.Cam.Zoom);
        }

        await Assert.That(await Run(fix: true)).IsEqualTo(await Run(fix: false));
    }

    [Test]
    public async Task A_Zoom_Button_Pressed_Just_Before_The_First_Fix_Still_Zooms_On_A_Following_Chart()
    {
        var r = new ViewRig();
        r.View.SetFollow(true);
        r.View.ZoomByLevels(zoomIn: true, 1);

        r.View.ShowFirstFix(48.0, 7.85, 14);
        r.Fix(48.0, 7.85);
        r.Bridge.Settle(200);

        await Assert.That(r.Cam.Zoom).IsEqualTo(13.0);
        await Assert.That(r.Cam.IsFollowing).IsTrue();
    }

    [Test]
    public async Task The_Zoom_Steps_Are_Half_And_Whole_Levels_And_A_Second_Press_Steps_On()
    {
        var r = new ViewRig();

        r.View.ZoomByStep(zoomIn: true);
        r.Bridge.Frame();
        r.View.ZoomByStep(zoomIn: true); // during the first: from where it goes
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.Zoom).IsEqualTo(13.0);

        r.View.ZoomByLevels(zoomIn: false, 1);
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.Zoom).IsEqualTo(12.0);

        r.View.ZoomByStep(zoomIn: false);
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.Zoom).IsEqualTo(11.5);
    }

    [Test]
    public async Task A_Zoom_Step_While_Following_Keeps_The_Boat_On_The_Anchor()
    {
        var r = new ViewRig(bearing: 120);
        r.View.SetFollow(true);
        r.Fix();
        r.Bridge.Settle(200);

        r.View.ZoomByStep(zoomIn: true);
        r.Bridge.Settle(200);
        await r.Calls();

        await Assert.That(r.Cam.Zoom).IsEqualTo(12.5);
        await Assert.That(Px(r.Cam.WorldToScreen(Boat), r.Cam.FollowAnchor)).IsLessThan(1e-6);
        await Assert.That(r.Page.Follows).IsEmpty();
    }

    [Test]
    public async Task FitBounds_Pads_40_Px_Fits_The_Turned_Box_And_Stops_At_Zoom_16()
    {
        var r = new ViewRig(bearing: 70);

        r.View.FitBounds(54.30, 10.10, 54.36, 10.20, default);
        r.Bridge.Settle(200);
        foreach (var (la, lo) in new[] { (54.30, 10.10), (54.36, 10.20), (54.30, 10.20), (54.36, 10.10) })
        {
            var p = r.Cam.WorldToScreen(Projection.ToWorld(la, lo));
            await Assert.That(p.X).IsGreaterThanOrEqualTo(ViewLayer.FitPaddingPx - 1e-6);
            await Assert.That(p.X).IsLessThanOrEqualTo(W - ViewLayer.FitPaddingPx + 1e-6);
            await Assert.That(p.Y).IsGreaterThanOrEqualTo(ViewLayer.FitPaddingPx - 1e-6);
            await Assert.That(p.Y).IsLessThanOrEqualTo(H - ViewLayer.FitPaddingPx + 1e-6);
        }
        await Assert.That(r.Cam.Zoom % 0.5).IsEqualTo(0.0);

        r.View.FitBounds(54.3233, 10.1394, 54.3234, 10.1395, default);
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.Zoom).IsEqualTo(ViewLayer.FitMaxZoom);
    }

    [Test]
    public async Task A_Fit_Lies_In_The_Part_Of_The_Chart_The_Hud_Leaves()
    {
        var box = new GeoBounds(54.30, 10.10, 54.36, 10.20);
        var insets = new FitInsets(300, 100, 20, 0);
        var r = new ViewRig(bearing: 70);
        r.Cam.JumpTo(new WorldPoint(0.5, 0.5), 5);
        r.View.FitBounds(box.South, box.West, box.North, box.East, insets);
        r.Bridge.Settle(200);
        var p = r.Cam.WorldToScreen(Projection.ToWorld(54.33, 10.15));
        await Assert.That(p.X).IsEqualTo((300 + W - 20) / 2.0).Within(0.1);
        await Assert.That(p.Y).IsEqualTo((100 + H) / 2.0).Within(0.1);
    }

    [Test]
    public async Task FitBounds_Across_The_Antimeridian_Fits_The_Copy_Next_To_The_Camera()
    {
        var r = new ViewRig();
        r.Cam.JumpTo(Projection.ToWorld(-17, 179.5), 7, 0);

        r.View.FitBounds(-17.5, 179.0, -16.5, 181.0, default);
        r.Bridge.Settle(200);

        var (_, lon) = Projection.ToLatLon(r.Cam.Center);
        await Assert.That(lon).IsEqualTo(180.0).Within(1e-6);
    }

    [Test]
    public async Task FlyToSearchResult_Lands_At_Least_At_Zoom_12_Or_The_Given_One_And_Pins_It()
    {
        var r = new ViewRig();
        r.Cam.JumpTo(zoom: 8);
        long pins = r.View.SearchPinVersion;

        r.View.FlyToSearchResult(55.0, 11.0, null);
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.Zoom).IsEqualTo(ViewLayer.SearchMinZoom);
        var at = Projection.ToLatLon(r.Cam.Center);
        await Assert.That(at.Lat).IsEqualTo(55.0).Within(1e-9);
        await Assert.That(r.View.SearchPin).IsEqualTo(r.Cam.Center);
        await Assert.That(r.View.SearchPinVersion).IsEqualTo(pins + 1);

        r.View.FlyToSearchResult(55.1, 11.1, 15.5);
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.Zoom).IsEqualTo(15.5);

        r.View.ClearSearchPin();
        r.View.ClearSearchPin();
        await Assert.That(r.View.SearchPin).IsNull();
        await Assert.That(r.View.SearchPinVersion).IsEqualTo(pins + 3);
    }

    [Test]
    public async Task The_Chart_Stops_And_Starts_Gliding_With_The_Systems_Reduced_Motion_Setting()
    {
        var r = new ViewRig();
        r.Bridge.ChangeReducedMotion(true);
        r.View.FlyToSearchResult(55.0, 11.0, null);
        await Assert.That(r.View.Animator.IsMoving).IsFalse();
        await Assert.That(Projection.ToLatLon(r.Cam.Center).Lat).IsEqualTo(55.0).Within(1e-9);

        r.Bridge.ChangeReducedMotion(false);
        r.View.FlyToSearchResult(55.1, 11.1, null);
        await Assert.That(r.View.Animator.IsMoving).IsTrue();
    }

    [Test]
    public async Task Fit_Shows_A_Box_Past_The_Antimeridian_In_The_Nearest_Copy_Up_To_The_Given_Zoom()
    {
        var r = new ViewRig();
        r.Cam.JumpTo(Projection.ToWorld(0, -170), 6);
        var (a, b) = (Projection.ToWorld(1, 179), Projection.ToWorld(-1, 181));
        r.View.Fit(a, b, 14, default);
        r.Bridge.Settle(200);
        var c = Projection.ToLatLon(r.Cam.Center);
        await Assert.That(c.Lat).IsEqualTo(0).Within(1e-6);
        await Assert.That(c.Lon).IsEqualTo(-180).Within(1e-6);
        await Assert.That(r.Cam.Zoom).IsGreaterThan(6).And.IsLessThan(14);

        r.View.Fit(Projection.ToWorld(1.0001, 179), Projection.ToWorld(1, 179.0001), 14, default);
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.Zoom).IsEqualTo(14);
    }

    [Test]
    public async Task GetMapCenter_Is_The_Centre_With_A_Wrapped_Longitude()
    {
        var r = new ViewRig();
        r.Cam.JumpTo(new WorldPoint(Projection.ToWorld(Lat, Lon).X + 1, Projection.ToWorld(Lat, Lon).Y));

        var center = r.View.GetMapCenter();

        await Assert.That(center!.Value.Lat).IsEqualTo(Lat).Within(1e-9);
        await Assert.That(center.Value.Lon).IsEqualTo(Lon).Within(1e-9);
    }

    [Test]
    public async Task ZoomToBoat_Shows_The_Boat_At_13_And_Does_Nothing_Without_A_Fix()
    {
        var r = new ViewRig();
        r.View.ZoomToBoat();
        await Assert.That(r.Bridge.FrameRequested).IsFalse();
        r.Fix(54.33, 10.14);
        r.View.ZoomToBoat();
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.Zoom).IsEqualTo(ViewLayer.BoatMinZoom);
        await Assert.That(Projection.ToLatLon(r.Cam.Center).Lat).IsEqualTo(54.33).Within(1e-9);
    }

    // --- Orientation --------------------------------------------------------------------------

    [Test]
    public async Task Head_Up_Turns_To_The_True_Heading_Eased_The_Short_Way_And_Gated_At_One_Degree()
    {
        var r = new ViewRig();
        r.Fix(headDeg: 350, courseDeg: 10);

        r.View.SetMapOrientation(OrientationMode.Head);
        await Assert.That(r.View.Orientation).IsEqualTo(OrientationMode.Head);
        r.Bridge.Frame();
        r.Bridge.Frame(250);
        await Assert.That(r.Cam.BearingDeg > 340 || r.Cam.BearingDeg == 0).IsTrue();
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(350.0).Within(1e-9);

        r.Fix(headDeg: 350.8);
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(350.0).Within(1e-9);
        r.Fix(headDeg: 353);                       // a small step: at once
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(353.0).Within(1e-9);

        r.Fix(headDeg: null);                      // no true heading: north up
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(0.0).Within(1e-9);
    }

    [Test]
    public async Task Course_Up_Turns_To_The_True_Course_And_North_Up_Turns_Back()
    {
        var r = new ViewRig();
        r.Fix(headDeg: 200, courseDeg: 90);

        r.View.SetMapOrientation(OrientationMode.Course);
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(90.0).Within(1e-9);

        r.View.SetMapOrientation(OrientationMode.North);
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(0.0).Within(1e-9);
    }

    [Test]
    public async Task The_Page_Frame_Gives_The_View_The_Charts_Rotation()
    {
        // The angles the chart turns by, not the frame's icon or
        // radar heading: course-up gets the own COG vector's true angle.
        var frame = new FramePayload(new FramePos(54.3, 10.1, 0.1, 0.2, 3, 0.3, default), null, null, null, null,
            default, new FrameRotation(0.25, 0.2, SettledCourseRad: 0.15, WaypointUpRad: 0.35));

        var view = ViewFrame.From(frame);

        await Assert.That(view).IsEqualTo(new ViewFrame(true, 54.3, 10.1, new UpAngles(0.25, 0.2, 0.35), 3, 0.15));
        await Assert.That(ViewFrame.From(default).HasFix).IsFalse();
    }

    [Test]
    public async Task Head_Up_Turns_Without_A_Fix_And_A_Stale_Fix_Gives_Course_Up_None()
    {
        // GPS gone, compass live: the bow stays up; the frame builder gives
        // course-up no angle from a stale fix, so the chart shows north up.
        var noFix = new FramePayload(null, null, null, null, null, default, new FrameRotation(0.4, null));

        var view = ViewFrame.From(noFix);

        await Assert.That(view.HasFix).IsFalse();
        await Assert.That(view.Up).IsEqualTo(new UpAngles(0.4, null));
    }

    [Test]
    public async Task A_Turn_While_Following_Pivots_On_The_Anchor()
    {
        var r = new ViewRig();
        r.View.SetFollow(true);
        r.Fix(headDeg: 120);
        r.View.SetMapOrientation(OrientationMode.Head);
        r.Bridge.Frame();
        for (int i = 0; i < 10; i++)
        {
            r.Bridge.Frame();
            await Assert.That(Px(r.Cam.WorldToScreen(Boat), r.Cam.FollowAnchor)).IsLessThan(1e-6);
        }
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(120.0).Within(1e-9);
        await Assert.That(r.View.IsFollowing).IsTrue();
    }

    // --- Bounds -------------------------------------------------------------------------------

    [Test]
    public async Task The_View_Reports_The_Bounds_At_Once_And_A_Settle_300_Ms_Later_Coalesced()
    {
        var r = new ViewRig(settle: false);
        await r.Calls();
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(1);
        r.Bridge.Settle(200);

        // Two wheel notches about the centre, the second inside the 300 ms.
        r.Wheel(W / 2, H / 2, -100);
        r.Bridge.Settle(200);
        r.Time.Advance(TimeSpan.FromMilliseconds(200));
        r.Wheel(W / 2, H / 2, -100);
        r.Bridge.Settle(200);
        r.Time.Advance(TimeSpan.FromMilliseconds(200));
        await r.Calls();
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(1);
        await r.Debounced();

        await Assert.That(r.Page.Bounds.Count).IsEqualTo(2);
        var b = r.Cam.VisibleBounds();
        var report = r.Page.Bounds[1];
        await Assert.That((report.West, report.South, report.East, report.North)).IsEqualTo((b.West, b.South, b.East, b.North));
        await Assert.That(report.Lat).IsEqualTo(Lat).Within(1e-9);
        await Assert.That(report.Lon).IsEqualTo(Lon).Within(1e-9);
        await Assert.That(report.Zoom).IsEqualTo(14.0);
    }

    [Test]
    public async Task A_Turning_Chart_Reports_The_Bounds_Of_Every_Bearing()
    {
        var r = new ViewRig();
        r.Fix(headDeg: 30);
        r.View.SetMapOrientation(OrientationMode.Head);
        r.Bridge.Settle(200);

        r.Drag(500, 400, 520, 400);
        await r.Debounced();

        var all = r.Cam.CircumscribedBounds();
        var last = r.Page.Bounds[^1];
        await Assert.That((last.West, last.South, last.East, last.North)).IsEqualTo((all.West, all.South, all.East, all.North));
    }

    [Test]
    [Arguments(OrientationMode.Head)]
    [Arguments(OrientationMode.Waypoint)]
    public async Task A_Switch_Between_North_Up_And_A_Turning_Mode_Reports_At_Once(OrientationMode mode)
    {
        var r = new ViewRig();
        r.Fix(headDeg: 30, waypointDeg: 30);
        await r.Calls();
        int reports = r.Page.Bounds.Count;

        // No gesture, no clock: the switch itself reports.
        r.View.SetMapOrientation(mode);
        await r.Calls();
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(reports + 1);
        var all = r.Cam.CircumscribedBounds();
        var turned = r.Page.Bounds[^1];
        await Assert.That((turned.West, turned.South, turned.East, turned.North)).IsEqualTo((all.West, all.South, all.East, all.North));

        // From one turning mode to another keeps the kind: nothing new.
        r.View.SetMapOrientation(OrientationMode.Course);
        await r.Calls();
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(reports + 1);

        r.View.SetMapOrientation(OrientationMode.North);
        r.Bridge.Settle(200);
        await r.Calls();
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(reports + 2);
    }

    [Test]
    public async Task Back_To_North_Up_The_Page_Hears_The_Bounds_Of_The_Upright_Chart()
    {
        var r = new ViewRig();
        r.Fix(headDeg: 90);
        r.View.SetMapOrientation(OrientationMode.Head);
        r.Bridge.Settle(200);

        // The switch itself reports, still at 90°: another box.
        r.View.SetMapOrientation(OrientationMode.North);
        r.Bridge.Settle(200);
        await r.Debounced();

        var upright = r.Cam.VisibleBounds();
        var last = r.Page.Bounds[^1];
        await Assert.That((last.West, last.South, last.East, last.North)).IsEqualTo((upright.West, upright.South, upright.East, upright.North));
    }

    // --- The test handle's camera read ----------------------------------------------------------

    // mapTestHandle.js's cameraInto through glCamera.js cameraToHandle.
    private static (double Lat, double Lon, double Zoom, double Bearing) CameraInto(double[] cam)
    {
        double lat = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * cam[CameraExport.CenterY]))) * 180 / Math.PI;
        double lon = Projection.NormalizeLongitude(cam[CameraExport.CenterX] * 360 - 180);
        double zoom = Math.Log2(cam[CameraExport.Scale] / 256);
        double bearing = Math.Atan2(cam[CameraExport.Sin], cam[CameraExport.Cos]) * 180 / Math.PI;
        if (bearing < 0) bearing += 360;
        return (lat, lon, zoom, bearing >= 360 ? 0 : bearing);
    }

    [Test]
    public async Task CameraInto_Reads_The_Camera_Of_The_Drawn_Frame()
    {
        var r = new ViewRig();
        r.View.SetFollow(true);
        r.Fix(54.4, 10.3, headDeg: 222);
        r.View.SetMapOrientation(OrientationMode.Head);
        r.View.ZoomByLevels(zoomIn: true, 1);
        r.Bridge.Settle(200);

        var read = CameraInto(r.Bridge.Camera);
        var (lat, lon) = Projection.ToLatLon(r.Cam.Center);

        await Assert.That(read.Lat).IsEqualTo(lat).Within(1e-9);
        await Assert.That(read.Lon).IsEqualTo(Projection.NormalizeLongitude(lon)).Within(1e-9);
        await Assert.That(read.Zoom).IsEqualTo(13.0).Within(1e-12);
        await Assert.That(read.Bearing).IsEqualTo(222.0).Within(1e-9);
    }

    // --- Teardown and failures ------------------------------------------------------------------

    [Test]
    public async Task Teardown_Leaves_The_Frame_And_The_Gestures_And_Calls_Nothing_More()
    {
        var r = new ViewRig();
        await r.Calls();
        r.Page.Calls.Clear();
        r.View.PanTo(Lat + 0.01, Lon);

        r.View.Dispose();
        r.Bridge.Settle(200);
        LongPress(r, 300, 200);
        r.Cam.Follow(Boat);
        r.Drag(500, 400, 600, 400);
        await r.Calls();

        await Assert.That(r.Page.Calls).IsEmpty();
    }

    [Test]
    public async Task A_Closed_Page_Hears_Nothing_More()
    {
        var r = new ViewRig();
        await r.Calls();
        r.Page.Calls.Clear();

        r.View.ClosePage();
        r.View.SetFollow(true);
        r.Fix();
        r.Drag(500, 400, 600, 400);
        await r.Debounced();

        await Assert.That(r.Page.Calls).IsEmpty();
    }

    [Test]
    public async Task A_Page_Callback_That_Throws_Is_Logged_Not_Thrown()
    {
        var r = new ViewRig();
        r.Page.Throws = true;
        r.View.SetFollow(true);
        r.Fix();

        r.Drag(500, 400, 600, 400);
        await r.Calls();

        await Assert.That(r.Log.Entries.Any(e => e.Level == LogLevel.Error && e.Message.Contains("follow change", StringComparison.Ordinal))).IsTrue();
    }
}
