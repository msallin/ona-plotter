using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="ViewLayer"/> on a <see cref="GlEngineHost"/> through
/// <see cref="FakeGlBridge"/>, the page's callbacks recorded by
/// <see cref="FakeMapPageCallbacks"/>: pan (breaking follow), pinch, wheel
/// and double-tap about the follow anchor, the long-press and right-click
/// menu over open chart and drawn features alike, no two-finger rotate, the camera commands'
/// animations (asking for frames, then none), follow, orientation by the
/// true-north rule, the debounced bounds report, the keyboard, the test
/// handle's camera read, teardown, and zero allocations per gesture,
/// animation and 1 Hz frame.
/// </summary>
public class ViewLayerTests
{
    private const double Lat = 54.3233, Lon = 10.1394;
    private const double W = 1024, H = 768;

    private sealed class Rig
    {
        public Rig(double bearing = 0, ITrackExtent? track = null, bool keyboard = true, bool settle = true)
        {
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), TileBudget.For(false), Log, 0, 20);
            Host.Mount("map");
            Host.Camera.ZoomStep = 0.5;
            Host.Camera.JumpTo(Projection.ToWorld(Lat, Lon), 12, bearing);
            if (keyboard) Keys = new FakeKeyboardInput();
            View = new ViewLayer(Host, Page, Log, Keys, track, Edits, Overlay, Time);
            if (settle) Bridge.Settle();
        }

        public FakeTimeProvider Time { get; } = new();
        public Overlay Overlay { get; } = new();
        public FakeGlBridge Bridge { get; } = new();
        public RecordingLogger<ViewLayerTests> Log { get; } = new();
        public FakeMapPageCallbacks Page { get; } = new();
        public FakeKeyboardInput? Keys { get; }
        public Edits Edits { get; } = new();
        public GlEngineHost Host { get; }
        public ViewLayer View { get; }
        public MapCamera Cam => Host.Camera;

        public async Task Calls() => await View.CallbacksRun;

        /// <summary>The bounds debounce runs out; its report reaches the page.</summary>
        public async Task Debounced()
        {
            Time.Advance(ViewLayer.BoundsDebounce);
            await Calls();
        }

        public void Pointer(PointerEventType type, int id, double x, double y, PointerKind kind = PointerKind.Touch,
            int buttons = 1) => Bridge.Pointer(type, id, x, y, kind, type is PointerEventType.Up ? 0 : buttons);

        public void Wheel(double x, double y, double dy) =>
            Host.OnPointer((double)PointerEventType.Wheel, 0, x, y, 0, dy, Bridge.Clock, 0, (double)PointerKind.Mouse);

        /// <summary>Runs <paramref name="ms"/> of requested frames.</summary>
        public void Frames(double ms)
        {
            for (double end = Bridge.Clock + ms; Bridge.Clock < end && Bridge.FrameRequested;) Bridge.Frame();
        }

        /// <summary>A fix at the given place, with these up-angles.</summary>
        public void Fix(double lat = Lat, double lon = Lon, double? headDeg = null, double? courseDeg = null) =>
            View.ApplyFrame(new ViewFrame(true, lat, lon, new UpAngles(Rad(headDeg), Rad(courseDeg))));

        public void Drag(double x0, double y0, double x1, double y1, int id = 1)
        {
            Pointer(PointerEventType.Down, id, x0, y0);
            Bridge.Frame();
            for (int i = 1; i <= 5; i++)
            {
                Pointer(PointerEventType.Move, id, x0 + (x1 - x0) * i / 5, y0 + (y1 - y0) * i / 5);
                Bridge.Frame();
            }
            Frames(200); // the finger rests before it lifts: no coast
            Pointer(PointerEventType.Up, id, x1, y1);
            Bridge.Settle();
        }
    }

    internal sealed class Edits : IEditSessionState
    {
        public bool IsActive { get; set; }
    }

    internal sealed class Overlay : IPageOverlay
    {
        public Func<ScreenPoint, bool> CoversAt { get; set; } = _ => false;
        public List<int> Buzzes { get; } = [];
        public bool Covers(ScreenPoint point) => CoversAt(point);
        public void Vibrate(int ms) => Buzzes.Add(ms);
    }

    private sealed class Track(GeoBounds? bounds) : ITrackExtent
    {
        public bool TryGetBounds(out GeoBounds b)
        {
            b = bounds ?? default;
            return bounds is not null;
        }
    }

    // A feature covering a screen point, in a slot.
    private sealed class Feature(WorldPoint at) : IHitSource
    {
        public void Test(HitTester tester) =>
            tester.TestIcon(new HitTarget(SceneSlot.Icons, 0, default, 1), at, IconRect.Centered(20, 20));
    }

    private static double? Rad(double? deg) => deg * Math.PI / 180;

    private static double Px(ScreenPoint a, ScreenPoint b) => (a - b).Length;

    private static WorldPoint Boat => Projection.ToWorld(Lat, Lon);

    // --- Gestures -----------------------------------------------------------------------------

    [Test]
    public async Task A_Pan_Moves_The_Chart_Under_The_Finger_Breaks_Follow_And_The_Page_Hears_It_Once()
    {
        var r = new Rig(bearing: 30);
        await r.View.SetFollowAsync(true);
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
        var r = new Rig(bearing: 50);
        await r.View.SetFollowAsync(true);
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
        await Assert.That(r.Cam.FollowOwnsCenter).IsTrue();
        await Assert.That(Px(r.Cam.WorldToScreen(Boat), r.Cam.FollowAnchor)).IsLessThan(1e-6);
        await Assert.That(r.Page.Follows).IsEmpty();
    }

    [Test]
    public async Task Two_Fingers_Turning_Never_Turn_The_Chart()
    {
        var r = new Rig(bearing: 20);
        r.Pointer(PointerEventType.Down, 1, 400, 400);
        r.Pointer(PointerEventType.Down, 2, 600, 400);
        r.Bridge.Frame();
        for (int deg = 10; deg <= 90; deg += 10)
        {
            double a = deg * Math.PI / 180;
            r.Pointer(PointerEventType.Move, 1, 500 - 100 * Math.Cos(a), 400 - 100 * Math.Sin(a));
            r.Pointer(PointerEventType.Move, 2, 500 + 100 * Math.Cos(a), 400 + 100 * Math.Sin(a));
            r.Bridge.Frame();
        }
        r.Pointer(PointerEventType.Up, 1, 500, 300);
        r.Pointer(PointerEventType.Up, 2, 500, 500);
        r.Bridge.Settle(200);

        await Assert.That(r.Cam.BearingDeg).IsEqualTo(20.0);
        await Assert.That(r.Cam.Zoom).IsEqualTo(12.0);
    }

    [Test]
    public async Task The_Wheel_While_Following_Zooms_About_The_Anchor_Not_The_Cursor()
    {
        var r = new Rig();
        await r.View.SetFollowAsync(true);
        r.Fix();
        r.Bridge.Settle(200);

        r.Wheel(50, 50, -100);
        r.Bridge.Settle(200);

        await Assert.That(r.Cam.Zoom).IsEqualTo(13.0);
        await Assert.That(Px(r.Cam.WorldToScreen(Boat), r.Cam.FollowAnchor)).IsLessThan(1e-6);
        await Assert.That(r.View.IsFollowing).IsTrue();
    }

    [Test]
    public async Task A_Double_Tap_Zooms_In_Half_A_Step_About_The_Tap()
    {
        var r = new Rig();
        var p = new ScreenPoint(300, 250);
        var world = r.Cam.ScreenToWorld(p);

        for (int i = 0; i < 2; i++)
        {
            r.Pointer(PointerEventType.Down, 1, p.X, p.Y);
            r.Bridge.Frame(40);
            r.Pointer(PointerEventType.Up, 1, p.X, p.Y);
            r.Bridge.Frame(40);
        }
        r.Bridge.Settle(200);

        await Assert.That(r.Cam.Zoom).IsEqualTo(12.5);
        await Assert.That(Px(r.Cam.WorldToScreen(world), p)).IsLessThan(1e-6);
    }

    // --- Context menu -------------------------------------------------------------------------

    private static void LongPress(Rig r, double x, double y)
    {
        r.Pointer(PointerEventType.Down, 1, x, y);
        r.Frames(GestureRecognizer.LongPressMs + 50);
        r.Pointer(PointerEventType.Up, 1, x, y);
        r.Bridge.Settle(200);
    }

    [Test]
    public async Task A_Long_Press_On_Open_Chart_Opens_The_Menu_With_Leaflets_Arguments()
    {
        var r = new Rig(bearing: 30);
        var at = new ScreenPoint(300, 200);
        var (lat, lon) = Projection.ToLatLon(r.Cam.ScreenToWorld(at));

        LongPress(r, at.X, at.Y);
        await r.Calls();

        var menu = r.Page.Menus.Single();
        await Assert.That(menu.Lat).IsEqualTo(lat).Within(1e-12);
        await Assert.That(menu.Lon).IsEqualTo(lon).Within(1e-12);
        await Assert.That((menu.X, menu.Y, menu.MapHeight)).IsEqualTo((300.0, 200.0, H));
        // Mercator: metres per CSS px at the point, any bearing.
        await Assert.That(menu.MetersPerPixel).IsEqualTo(Projection.MetersPerWorldUnit(lat) / r.Cam.Scale).Within(1e-12);
        await Assert.That(menu.MetersPerPixel).IsGreaterThan(20.0);
        await Assert.That(menu.MetersPerPixel).IsLessThan(25.0);
        // The release after it is no tap: the menu is not dismissed.
        await Assert.That(r.Page.Calls).DoesNotContain("dismiss");
    }

    [Test]
    public async Task The_Menu_Keeps_Clear_Of_The_Right_Edge_And_Inside_The_Map()
    {
        var r = new Rig();
        LongPress(r, 1020, 760);
        LongPress(r, 1, 100);
        await r.Calls();

        await Assert.That((r.Page.Menus[0].X, r.Page.Menus[0].Y)).IsEqualTo((W - ContextMenuLayer.MenuWidthPx, 760.0));
        await Assert.That(r.Page.Menus[1].X).IsEqualTo(ContextMenuLayer.MinLeftPx);
    }

    [Test]
    public async Task A_Long_Press_Or_Right_Click_On_A_Drawn_Feature_Opens_The_Menu_As_On_Leaflet()
    {
        // The helm long-presses beside a route to put a waypoint there.
        var r = new Rig();
        r.Host.AddHitSource(new Feature(r.Cam.ScreenToWorld(new ScreenPoint(310, 210))));

        LongPress(r, 300, 200);     // within the finger's 44 px of it
        r.Pointer(PointerEventType.Down, 2, 310, 210, PointerKind.Mouse, buttons: 2);
        r.Bridge.Settle(200);
        await r.Calls();

        await Assert.That(r.Page.Menus.Select(m => (m.X, m.Y))).IsEquivalentTo([(300.0, 200.0), (310.0, 210.0)]);
    }

    [Test]
    public async Task A_Press_A_Layer_Captured_Never_Opens_The_Menu()
    {
        var r = new Rig();
        r.Host.Gesture += e =>
        {
            if (e.Kind == GestureKind.Press) r.Host.Gestures.TryCapture(e.PointerId);
        };

        LongPress(r, 300, 200);
        await r.Calls();

        await Assert.That(r.Page.Menus).IsEmpty();
    }

    [Test]
    public async Task A_Long_Press_Under_A_Banner_That_Popped_In_Opens_Nothing_One_That_Opens_Buzzes()
    {
        var r = new Rig();
        // An alarm banner over the top 100 px of the chart by the time it fires.
        r.Overlay.CoversAt = p => p.Y < 100;

        LongPress(r, 300, 50);
        LongPress(r, 300, 400);
        await r.Calls();

        await Assert.That(r.Page.Menus.Single().Y).IsEqualTo(400.0);
        await Assert.That(r.Overlay.Buzzes).IsEquivalentTo([ContextMenuLayer.LongPressVibrateMs]);
    }

    [Test]
    public async Task No_Menu_While_An_Edit_Owns_The_Presses()
    {
        var r = new Rig();
        r.Edits.IsActive = true;

        LongPress(r, 300, 200);
        r.Pointer(PointerEventType.Down, 1, 300, 200, PointerKind.Mouse, buttons: 2);
        r.Bridge.Settle(200);
        await r.Calls();

        await Assert.That(r.Page.Calls.Where(c => c != "bounds")).IsEmpty();
    }

    [Test]
    public async Task A_Right_Click_Opens_The_Menu_And_A_Mouse_Never_Long_Presses()
    {
        var r = new Rig();

        r.Pointer(PointerEventType.Down, 1, 400, 300, PointerKind.Mouse);
        r.Frames(1000);
        r.Pointer(PointerEventType.Up, 1, 400, 300, PointerKind.Mouse);
        r.Bridge.Settle(200);
        await r.Calls();
        await Assert.That(r.Page.Menus).IsEmpty();

        r.Pointer(PointerEventType.Down, 2, 450, 320, PointerKind.Mouse, buttons: 2);
        r.Pointer(PointerEventType.Up, 2, 450, 320, PointerKind.Mouse);
        r.Bridge.Settle(200);
        await r.Calls();
        await Assert.That(r.Page.Menus.Single().X).IsEqualTo(450.0);
    }

    [Test]
    public async Task A_Tap_On_Open_Chart_Dismisses_The_Menu_A_Tap_On_A_Feature_Does_Not()
    {
        var r = new Rig();
        r.Host.AddHitSource(new Feature(r.Cam.ScreenToWorld(new ScreenPoint(100, 100))));

        foreach (var (x, y) in new[] { (100.0, 100.0), (600.0, 400.0) })
        {
            r.Pointer(PointerEventType.Down, 1, x, y);
            r.Bridge.Frame(400);
            r.Pointer(PointerEventType.Up, 1, x, y);
            r.Bridge.Settle(200);
        }
        await r.Calls();

        await Assert.That(r.Page.Calls.Where(c => c != "bounds")).IsEquivalentTo(["dismiss"]);
    }

    // --- Camera commands ----------------------------------------------------------------------

    [Test]
    [Arguments("pan")]
    [Arguments("jump")]
    [Arguments("step")]
    public async Task A_Program_Placing_The_Camera_Stops_What_Would_Undo_It(string how)
    {
        var r = new Rig();
        await r.View.PanToAsync(Lat + 0.01, Lon + 0.01);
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
        // Only a bench step sets the bearing; its settle is OnCameraEnd.
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(how == "step" ? 200 : 90).Within(1e-9);
        await Assert.That(settles).IsEqualTo(how == "step" ? 0 : 1);
    }

    [Test]
    public async Task A_Bench_Step_Takes_Over_The_Settle_An_Ended_Move_Owes_And_The_Turn()
    {
        var r = new Rig();
        await r.View.PanToAsync(Lat + 0.01, Lon + 0.01);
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
        var r = new Rig();
        await r.Calls();
        int reports = r.Page.Bounds.Count;
        var target = Projection.ToWorld(Lat + 0.01, Lon + 0.01);

        await r.View.PanToAsync(Lat + 0.01, Lon + 0.01);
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
        var r = new Rig();
        await r.Calls();
        int reports = r.Page.Bounds.Count;

        await r.View.ShowFirstFixAsync(48.0, 7.85, 14);

        await Assert.That(r.Cam.Center).IsEqualTo(Projection.ToWorld(48.0, 7.85));
        await Assert.That(r.Cam.Zoom).IsEqualTo(14.0);
        await r.Debounced();
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(reports + 1);
        await Assert.That(r.Page.Bounds[^1].Zoom).IsEqualTo(14.0);
    }

    [Test]
    public async Task The_First_Fix_Keeps_A_Waiting_Follow_Which_Then_Puts_The_Boat_On_Its_Anchor()
    {
        var r = new Rig();
        await r.View.SetFollowAsync(true);

        await r.View.ShowFirstFixAsync(48.0, 7.85, 14);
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
            var r = new Rig();
            switch (how)
            {
                case "drag": r.Drag(500, 400, 620, 330); break;
                case "zoom": r.Wheel(500, 400, -100); r.Bridge.Settle(200); break;
                default: await r.View.FitBoundsAsync(Lat, Lon, Lat + 0.2, Lon + 0.2, default); break;
            }
            if (fix) await r.View.ShowFirstFixAsync(48.0, 7.85, 14);
            r.Bridge.Settle(200);
            return (r.Cam.Center, r.Cam.Zoom);
        }

        await Assert.That(await Run(fix: true)).IsEqualTo(await Run(fix: false));
    }

    [Test]
    public async Task The_Zoom_Steps_Are_Half_And_Whole_Levels_And_A_Second_Press_Steps_On()
    {
        var r = new Rig();

        await r.View.ZoomByStepAsync(zoomIn: true);
        r.Bridge.Frame();
        await r.View.ZoomByStepAsync(zoomIn: true); // during the first: from where it goes
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.Zoom).IsEqualTo(13.0);

        await r.View.ZoomByLevelsAsync(zoomIn: false, 1);
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.Zoom).IsEqualTo(12.0);

        await r.View.ZoomByStepAsync(zoomIn: false);
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.Zoom).IsEqualTo(11.5);
        await r.View.ZoomByLevelsAsync(zoomIn: true, double.NaN);
        await Assert.That(r.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task A_Zoom_Step_While_Following_Keeps_The_Boat_On_The_Anchor()
    {
        var r = new Rig(bearing: 120);
        await r.View.SetFollowAsync(true);
        r.Fix();
        r.Bridge.Settle(200);

        await r.View.ZoomByStepAsync(zoomIn: true);
        r.Bridge.Settle(200);
        await r.Calls();

        await Assert.That(r.Cam.Zoom).IsEqualTo(12.5);
        await Assert.That(Px(r.Cam.WorldToScreen(Boat), r.Cam.FollowAnchor)).IsLessThan(1e-6);
        await Assert.That(r.Page.Follows).IsEmpty();
    }

    [Test]
    public async Task FitBounds_Pads_40_Px_Fits_The_Turned_Box_And_Stops_At_Zoom_16()
    {
        var r = new Rig(bearing: 70);

        await r.View.FitBoundsAsync(54.30, 10.10, 54.36, 10.20, default);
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

        await r.View.FitBoundsAsync(54.3233, 10.1394, 54.3234, 10.1395, default);
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.Zoom).IsEqualTo(ViewLayer.FitMaxZoom);
    }

    [Test]
    public async Task Each_Fit_Of_The_Page_Lies_In_The_Part_Of_The_Chart_The_Hud_Leaves()
    {
        var box = new GeoBounds(54.30, 10.10, 54.36, 10.20);
        var insets = new FitInsets(300, 100, 20, 0);
        var r = new Rig(bearing: 70, track: new Track(box));
        foreach (var fit in new Func<Task>[]
                 {
                     () => r.View.FitBoundsAsync(box.South, box.West, box.North, box.East, insets),
                     () => r.View.ZoomToTrackAsync(insets),
                 })
        {
            r.Cam.JumpTo(new WorldPoint(0.5, 0.5), 5);
            await fit();
            r.Bridge.Settle(200);
            var p = r.Cam.WorldToScreen(Projection.ToWorld(54.33, 10.15));
            await Assert.That(p.X).IsEqualTo((300 + W - 20) / 2.0).Within(0.1);
            await Assert.That(p.Y).IsEqualTo((100 + H) / 2.0).Within(0.1);
        }
    }

    [Test]
    public async Task FitBounds_Across_The_Antimeridian_Fits_The_Copy_Next_To_The_Camera()
    {
        var r = new Rig();
        r.Cam.JumpTo(Projection.ToWorld(-17, 179.5), 7, 0);

        await r.View.FitBoundsAsync(-17.5, 179.0, -16.5, 181.0, default);
        r.Bridge.Settle(200);

        var (_, lon) = Projection.ToLatLon(r.Cam.Center);
        await Assert.That(lon).IsEqualTo(180.0).Within(1e-6);
    }

    [Test]
    public async Task FlyToSearchResult_Lands_At_Least_At_Zoom_12_Or_The_Given_One_And_Pins_It()
    {
        var r = new Rig();
        r.Cam.JumpTo(zoom: 8);
        long pins = r.View.SearchPinVersion;

        await r.View.FlyToSearchResultAsync(55.0, 11.0, null);
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.Zoom).IsEqualTo(ViewLayer.SearchMinZoom);
        var at = Projection.ToLatLon(r.Cam.Center);
        await Assert.That(at.Lat).IsEqualTo(55.0).Within(1e-9);
        await Assert.That(r.View.SearchPin).IsEqualTo(r.Cam.Center);
        await Assert.That(r.View.SearchPinVersion).IsEqualTo(pins + 1);

        await r.View.FlyToSearchResultAsync(55.1, 11.1, 15.5);
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.Zoom).IsEqualTo(15.5);

        await r.View.ClearSearchPinAsync();
        await r.View.ClearSearchPinAsync();
        await Assert.That(r.View.SearchPin).IsNull();
        await Assert.That(r.View.SearchPinVersion).IsEqualTo(pins + 3);
    }

    [Test]
    public async Task Fit_Shows_A_Box_Past_The_Antimeridian_In_The_Nearest_Copy_Up_To_The_Given_Zoom()
    {
        var r = new Rig();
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
        var r = new Rig();
        r.Cam.JumpTo(new WorldPoint(Projection.ToWorld(Lat, Lon).X + 1, Projection.ToWorld(Lat, Lon).Y));

        var center = await r.View.GetMapCenterAsync();

        await Assert.That(center![0]).IsEqualTo(Lat).Within(1e-9);
        await Assert.That(center[1]).IsEqualTo(Lon).Within(1e-9);
    }

    [Test]
    public async Task ZoomToTrack_Fits_The_Track_Else_Shows_The_Boat_At_13_Else_Does_Nothing()
    {
        var withTrack = new Rig(track: new Track(new GeoBounds(54.30, 10.10, 54.36, 10.20)));
        await withTrack.View.ZoomToTrackAsync(default);
        withTrack.Bridge.Settle(200);
        var c = Projection.ToLatLon(withTrack.Cam.Center);
        await Assert.That(c.Lon).IsEqualTo(10.15).Within(1e-9);

        var noTrack = new Rig(track: new Track(null));
        await noTrack.View.ZoomToTrackAsync(default);
        await Assert.That(noTrack.Bridge.FrameRequested).IsFalse();
        noTrack.Fix(54.33, 10.14);
        await noTrack.View.ZoomToTrackAsync(default);
        noTrack.Bridge.Settle(200);
        await Assert.That(noTrack.Cam.Zoom).IsEqualTo(ViewLayer.TrackFallbackMinZoom);
        await Assert.That(Projection.ToLatLon(noTrack.Cam.Center).Lat).IsEqualTo(54.33).Within(1e-9);
    }

    [Test]
    public async Task SetRangeScaleHidden_Is_Kept_For_The_Range_Scale()
    {
        var r = new Rig();
        await r.View.SetRangeScaleHiddenAsync(true);
        await Assert.That(r.View.RangeScaleHidden).IsTrue();
        await r.View.SetRangeScaleHiddenAsync(false);
        await Assert.That(r.View.RangeScaleHidden).IsFalse();
    }

    // --- Follow -------------------------------------------------------------------------------

    [Test]
    public async Task Follow_Waits_For_A_Fix_Then_Puts_The_Boat_On_The_Anchor_And_Skips_Sub_Pixel_Moves()
    {
        var r = new Rig();
        await r.View.SetFollowAsync(true);
        await Assert.That(r.Cam.IsFollowing).IsFalse();

        r.Fix(54.33, 10.14);
        await Assert.That(Px(r.Cam.WorldToScreen(Projection.ToWorld(54.33, 10.14)), r.Cam.FollowAnchor)).IsLessThan(1e-6);
        await Assert.That(r.Cam.FollowOffsetFraction).IsEqualTo(MapCamera.DefaultFollowOffsetFraction);
        long v = r.Cam.Version;
        // About a pixel at zoom 12 (38 m per px at this latitude): skipped.
        r.Fix(54.33 + 0.000005, 10.14);
        await Assert.That(r.Cam.Version).IsEqualTo(v);
        r.Fix(54.34, 10.14);
        await Assert.That(r.Cam.Version).IsNotEqualTo(v);
        await Assert.That(Px(r.Cam.WorldToScreen(Projection.ToWorld(54.34, 10.14)), r.Cam.FollowAnchor)).IsLessThan(1e-6);

        await r.View.SetFollowAsync(false);
        r.Fix(54.35, 10.14);
        await Assert.That(r.Cam.IsFollowing).IsFalse();
        await r.Calls();
        await Assert.That(r.Page.Follows).IsEmpty();
    }

    [Test]
    public async Task Follow_Reports_The_Bounds_Each_Quarter_Of_The_View_It_Moves_The_Chart()
    {
        var r = new Rig();
        await r.View.SetFollowAsync(true);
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

        // Follow shows the boat a tenth of the view above the centre, so the
        // chart is three tenths from where it opened at the fourth step.
        await Sail(1, 4);
        int reports = r.Page.Bounds.Count;
        await Sail(5, 6);
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(reports);
        await Sail(7, 7);
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(reports + 1);
        await Assert.That(r.Page.Bounds[^1].Lat).IsEqualTo(Projection.ToLatLon(r.Cam.Center).Lat).Within(1e-9);
        await Sail(8, 13);
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(reports + 3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Pan_Before_The_First_Fix_Breaks_Follow_Too(bool byArrow)
    {
        var r = new Rig();
        await r.View.SetFollowAsync(true);
        await r.View.EnableKeyboardShortcutsAsync<object>(null!, []);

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
    public async Task ZoomToTrack_And_The_Search_During_A_Zoom_Keep_The_Zoom_It_Lands_On()
    {
        var r = new Rig(track: new Track(null));
        r.Fix();
        foreach (var command in new Func<Task>[]
                 {
                     () => r.View.ZoomToTrackAsync(default),
                     () => r.View.FlyToSearchResultAsync(Lat + 0.001, Lon, null),
                 })
        {
            r.View.Animator.SetView(r.Cam.Center, 14);
            r.Bridge.Settle(200);
            r.View.Animator.ZoomAbout(14.5, r.Cam.ViewportCenter);
            r.Bridge.Frame();
            r.Bridge.Frame();
            r.Bridge.Frame();
            await Assert.That(r.Cam.Zoom).IsLessThan(14.5);

            await command();
            r.Bridge.Settle(200);
            await Assert.That(r.Cam.Zoom).IsEqualTo(14.5);
        }
    }

    [Test]
    public async Task ZoomToTrack_Without_A_Track_While_Following_Zooms_About_The_Boat_And_Keeps_Follow()
    {
        var r = new Rig(track: new Track(null));
        await r.View.SetFollowAsync(true);
        r.Fix();
        r.Bridge.Settle(200);

        await r.View.ZoomToTrackAsync(default);
        r.Bridge.Settle(200);
        await r.Calls();

        await Assert.That(r.Cam.Zoom).IsEqualTo(ViewLayer.TrackFallbackMinZoom);
        await Assert.That(r.Cam.FollowOwnsCenter).IsTrue();
        await Assert.That(Px(r.Cam.WorldToScreen(Boat), r.Cam.FollowAnchor)).IsLessThan(1e-6);
        await Assert.That(r.Page.Follows).IsEmpty();
    }

    [Test]
    public async Task PanTo_The_Boat_While_Following_Is_Nothing_Elsewhere_It_Breaks_Follow()
    {
        var r = new Rig();
        await r.View.SetFollowAsync(true);
        r.Fix();
        r.Bridge.Settle(200);

        await r.View.PanToAsync(Lat, Lon);
        await Assert.That(r.Bridge.FrameRequested).IsFalse();
        await Assert.That(r.Cam.FollowOwnsCenter).IsTrue();

        await r.View.PanToAsync(Lat + 0.02, Lon);
        r.Bridge.Settle(200);
        await r.Calls();
        await Assert.That(r.Cam.IsFollowing).IsFalse();
        await Assert.That(r.Page.Follows).IsEquivalentTo([false]);
    }

    // --- Orientation --------------------------------------------------------------------------

    [Test]
    public async Task Head_Up_Turns_To_The_True_Heading_Eased_The_Short_Way_And_Gated_At_One_Degree()
    {
        var r = new Rig();
        r.Fix(headDeg: 350, courseDeg: 10);

        await r.View.SetMapOrientationAsync("head");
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
        var r = new Rig();
        r.Fix(headDeg: 200, courseDeg: 90);

        await r.View.SetMapOrientationAsync("course");
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(90.0).Within(1e-9);

        await r.View.SetMapOrientationAsync("north");
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(0.0).Within(1e-9);
    }

    [Test]
    public async Task The_Page_Frame_Gives_The_View_The_Charts_Rotation()
    {
        // The angles the Leaflet chart turns by, not the frame's icon or
        // radar heading: course-up gets the own COG vector's true angle.
        var frame = new FramePayload(new FramePos(54.3, 10.1, 0.1, 0.2, 3, 0.3, default), null, null, false, null, false, null, false,
            default, new FrameRotation(0.25, 0.2));

        var view = ViewFrame.From(frame);

        await Assert.That(view).IsEqualTo(new ViewFrame(true, 54.3, 10.1, new UpAngles(0.25, 0.2)));
        await Assert.That(ViewFrame.From(default).HasFix).IsFalse();
    }

    [Test]
    public async Task Head_Up_Turns_Without_A_Fix_And_A_Stale_Fix_Gives_Course_Up_None()
    {
        // GPS gone, compass live: the bow stays up; the frame builder gives
        // course-up no angle from a stale fix, so the chart shows north up.
        var noFix = new FramePayload(null, null, null, false, null, false, null, false, default, new FrameRotation(0.4, null));

        var view = ViewFrame.From(noFix);

        await Assert.That(view.HasFix).IsFalse();
        await Assert.That(view.Up).IsEqualTo(new UpAngles(0.4, null));
    }

    [Test]
    public async Task A_Turn_While_Following_Pivots_On_The_Anchor()
    {
        var r = new Rig();
        await r.View.SetFollowAsync(true);
        r.Fix(headDeg: 120);
        await r.View.SetMapOrientationAsync("head");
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
        var r = new Rig(settle: false);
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
        var r = new Rig();
        r.Fix(headDeg: 30);
        await r.View.SetMapOrientationAsync("head");
        r.Bridge.Settle(200);

        r.Drag(500, 400, 520, 400);
        await r.Debounced();

        var all = r.Cam.CircumscribedBounds();
        var last = r.Page.Bounds[^1];
        await Assert.That((last.West, last.South, last.East, last.North)).IsEqualTo((all.West, all.South, all.East, all.North));
    }

    [Test]
    public async Task A_Switch_Between_North_Up_And_A_Turning_Mode_Reports_At_Once()
    {
        var r = new Rig();
        r.Fix(headDeg: 30);
        await r.Calls();
        int reports = r.Page.Bounds.Count;

        // No gesture, no clock: the switch itself reports.
        await r.View.SetMapOrientationAsync("head");
        await r.Calls();
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(reports + 1);
        var all = r.Cam.CircumscribedBounds();
        var turned = r.Page.Bounds[^1];
        await Assert.That((turned.West, turned.South, turned.East, turned.North)).IsEqualTo((all.West, all.South, all.East, all.North));

        // Head-up to course-up keeps the kind: nothing new.
        await r.View.SetMapOrientationAsync("course");
        await r.Calls();
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(reports + 1);

        await r.View.SetMapOrientationAsync("north");
        r.Bridge.Settle(200);
        await r.Calls();
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(reports + 2);
    }

    // --- Keyboard -----------------------------------------------------------------------------

    [Test]
    public async Task The_Arrows_Pan_A_Fifth_Of_The_View_In_Screen_Directions_Shift_All_Of_It()
    {
        var r = new Rig(bearing: 90);
        await r.View.EnableKeyboardShortcutsAsync<object>(null!, ["f", "+"]);
        var keys = r.Keys!;
        await Assert.That(keys.Keys).IsEquivalentTo(["f", "+"]);

        var above = r.Cam.ScreenToWorld(new ScreenPoint(W / 2, H / 2 - H / 5));
        keys.Press(KeyboardLayer.ArrowUp);
        r.Bridge.Settle(200);
        await Assert.That(Px(r.Cam.WorldToScreen(above), r.Cam.ViewportCenter)).IsLessThan(1e-6);

        var right = r.Cam.ScreenToWorld(new ScreenPoint(W / 2 + W, H / 2));
        keys.Press(KeyboardLayer.ArrowRight, shift: true);
        r.Bridge.Settle(200);
        await Assert.That(Px(r.Cam.WorldToScreen(right), r.Cam.ViewportCenter)).IsLessThan(1e-6);
    }

    [Test]
    public async Task An_Arrow_Breaks_Follow_And_A_Bound_Key_Reaches_The_Page()
    {
        var r = new Rig();
        await r.View.SetFollowAsync(true);
        r.Fix();
        await r.View.EnableKeyboardShortcutsAsync<object>(null!, ["f"]);

        r.Keys!.Press(KeyboardLayer.ArrowLeft);
        r.Bridge.Settle(200);
        r.Keys.Press("f");
        r.Keys.Press("q"); // not bound: nothing
        await r.Calls();

        await Assert.That(r.Page.Calls.Where(c => c != "bounds")).IsEquivalentTo(["follow False", "key f"]);
    }

    [Test]
    public async Task A_Disable_While_The_Listener_Loads_Wins()
    {
        var input = new SlowKeyboardInput();
        var r = new Rig(keyboard: false);
        var log = new RecordingLogger<ViewLayerTests>();
        var view = new ViewLayer(r.Host, r.Page, log, input);

        var enable = view.EnableKeyboardShortcutsAsync<object>(null!, ["f"]);
        await view.DisableKeyboardShortcutsAsync();
        input.Loaded.SetResult();
        await enable;

        await Assert.That(input.Attached).IsFalse();
        view.Dispose();
    }

    // A listener whose module takes a while to load.
    private sealed class SlowKeyboardInput : IKeyboardInput
    {
        public TaskCompletionSource Loaded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Attached { get; private set; }

        public async Task AttachAsync(string[] keys, Action<string, bool> onKey)
        {
            await Loaded.Task;
            Attached = true;
        }

        public Task DetachAsync()
        {
            Attached = false;
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task Disable_And_Teardown_Detach_The_Keyboard()
    {
        var r = new Rig();
        await r.View.EnableKeyboardShortcutsAsync<object>(null!, ["f"]);
        await r.View.DisableKeyboardShortcutsAsync();
        await Assert.That(r.Keys!.IsAttached).IsFalse();

        await r.View.EnableKeyboardShortcutsAsync<object>(null!, ["f"]);
        r.View.Dispose();
        await Assert.That(r.Keys.IsAttached).IsFalse();
        await Assert.That(r.Keys.Detaches).IsEqualTo(2);

        var none = new Rig(keyboard: false);
        await none.View.EnableKeyboardShortcutsAsync<object>(null!, ["f"]);
        await none.View.DisableKeyboardShortcutsAsync();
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
        var r = new Rig();
        await r.View.SetFollowAsync(true);
        r.Fix(54.4, 10.3, headDeg: 222);
        await r.View.SetMapOrientationAsync("head");
        await r.View.ZoomByLevelsAsync(zoomIn: true, 1);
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
        var r = new Rig();
        await r.Calls();
        r.Page.Calls.Clear();
        await r.View.PanToAsync(Lat + 0.01, Lon);

        r.View.Dispose();
        r.View.Dispose();
        r.Bridge.Settle(200);
        LongPress(r, 300, 200);
        r.Cam.Follow(Boat);
        r.Drag(500, 400, 600, 400);
        await r.Calls();

        await Assert.That(r.Page.Calls).IsEmpty();
        await r.View.SetFollowAsync(true);
        await Assert.That(await r.View.GetMapCenterAsync()).IsNull();
    }

    [Test]
    public async Task A_Page_Callback_That_Throws_Is_Logged_Not_Thrown()
    {
        var r = new Rig();
        r.Page.Throws = true;
        await r.View.SetFollowAsync(true);
        r.Fix();

        r.Drag(500, 400, 600, 400);
        await r.Calls();

        await Assert.That(r.Log.Entries.Any(e => e.Level == LogLevel.Error && e.Message.Contains("follow change", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Unwired_Page_Callbacks_Log_Each_Once()
    {
        var log = new RecordingLogger<ViewLayerTests>();
        var page = new UnwiredPageCallbacks(log);

        // Every callback, three times each, with default arguments.
        var callbacks = typeof(OnaPlotter.Services.Js.IMapPageCallbacks).GetMethods();
        for (int i = 0; i < 3; i++)
        {
            foreach (var m in callbacks)
            {
                var args = m.GetParameters()
                    .Select(p => p.ParameterType == typeof(string) ? "x" : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)
                    .ToArray();
                if (m.Invoke(page, args) is Task task) await task;
            }
        }

        await Assert.That(log.Entries.Count).IsEqualTo(callbacks.Length);
        await Assert.That(log.Entries.All(e => e.Level == LogLevel.Debug)).IsTrue();
    }

    [Test]
    public async Task The_Frame_Tap_Gives_The_View_Its_Frame_And_Forwards_Everything()
    {
        var r = new Rig();
        var inner = new RecordingOwnShip();
        var tap = new ViewFrameTap(r.View, inner);
        await r.View.SetFollowAsync(true);

        await tap.ApplyFrameAsync(new FramePayload(new FramePos(54.4, 10.2, null, null, null, null, default), null, null, false, null, false, null, false, default, default));
        await tap.ApplyFrameAsync("not a frame");
        await tap.ClearLaylinesAsync();
        await tap.SetShipLinesVisibleAsync(true);
        await tap.SetDistanceRingsAsync(true, 0.5, 3);
        await tap.SetCogVectorMinutesAsync(6, 12);
        await tap.ClearCourseLineAsync();
        await tap.SetOwnMmsiAsync("230000000");
        await tap.SetOwnCallsignAsync("OH1234");
        await tap.RefreshPaletteAsync();

        await Assert.That(Px(r.Cam.WorldToScreen(Projection.ToWorld(54.4, 10.2)), r.Cam.FollowAnchor)).IsLessThan(1e-6);
        await Assert.That(inner.Calls).IsEquivalentTo([
            "frame", "frame not a frame", "clear laylines", "lines True", "rings True 0.5 3", "cog 6 12",
            "clear course", "mmsi 230000000", "callsign OH1234", "palette",
        ], CollectionOrdering.Matching);
    }

    private sealed class RecordingOwnShip : IOwnShipLayer
    {
        public List<string> Calls { get; } = [];

        private Task Note(FormattableString call)
        {
            Calls.Add(FormattableString.Invariant(call));
            return Task.CompletedTask;
        }

        public Task ApplyFrameAsync(object frame) => frame is FramePayload ? Note($"frame") : Note($"frame {frame}");
        public Task ClearLaylinesAsync() => Note($"clear laylines");
        public Task SetShipLinesVisibleAsync(bool enabled) => Note($"lines {enabled}");
        public Task SetDistanceRingsAsync(bool enabled, double baseNm, int count) => Note($"rings {enabled} {baseNm} {count}");
        public Task SetCogVectorMinutesAsync(double ownMinutes, double aisMinutes) => Note($"cog {ownMinutes} {aisMinutes}");
        public Task ClearCourseLineAsync() => Note($"clear course");
        public Task SetOwnMmsiAsync(string mmsi) => Note($"mmsi {mmsi}");
        public Task SetOwnCallsignAsync(string callsign) => Note($"callsign {callsign}");
        public Task RefreshPaletteAsync() => Note($"palette");
    }

    // --- Allocation ---------------------------------------------------------------------------

    private static Rig Quiet(double bearing = 0)
    {
        var r = new Rig(bearing);
        r.Bridge.RecordLog = false;
        return r;
    }

    [Test]
    public async Task A_Pan_Frame_Allocates_Nothing()
    {
        var r = Quiet(bearing: 30);
        r.Pointer(PointerEventType.Down, 1, 500, 400);
        r.Bridge.Frame();
        r.Pointer(PointerEventType.Move, 1, 560, 400);
        r.Bridge.Frame();
        int i = 0;
        void Step()
        {
            r.Pointer(PointerEventType.Move, 1, 560 + (i++ % 2 == 0 ? 3 : -3), 400);
            r.Bridge.Frame();
        }

        await Assert.That(Allocations.MinOf(Step, iterations: 20)).IsEqualTo(0L);
    }

    [Test]
    public async Task A_Pinch_Frame_While_Following_Allocates_Nothing()
    {
        var r = Quiet(bearing: 30);
        await r.View.SetFollowAsync(true);
        r.Fix();
        r.Pointer(PointerEventType.Down, 1, 400, 400);
        r.Pointer(PointerEventType.Down, 2, 600, 400);
        r.Bridge.Frame();
        int i = 0;
        void Step()
        {
            double spread = 100 + (i++ % 2 == 0 ? 20 : 0);
            r.Pointer(PointerEventType.Move, 1, 500 - spread, 400);
            r.Pointer(PointerEventType.Move, 2, 500 + spread, 400);
            r.Bridge.Frame();
        }

        await Assert.That(Allocations.MinOf(Step, iterations: 20)).IsEqualTo(0L);
    }

    [Test]
    public async Task A_Captured_Drag_Frame_Allocates_Nothing()
    {
        var r = Quiet();
        int drags = 0;
        r.Host.Gesture += e =>
        {
            if (e.Kind == GestureKind.Press) r.Host.Gestures.TryCapture(e.PointerId);
            else if (e.Kind == GestureKind.DragMove) drags++;
        };
        r.Pointer(PointerEventType.Down, 1, 500, 400);
        r.Bridge.Frame();
        r.Pointer(PointerEventType.Move, 1, 540, 400);
        r.Bridge.Frame();
        long v = r.Cam.Version;
        int i = 0;
        void Step()
        {
            r.Pointer(PointerEventType.Move, 1, 540 + (i++ % 2 == 0 ? 3 : -3), 400);
            r.Bridge.Frame();
        }

        await Assert.That(Allocations.MinOf(Step, iterations: 20)).IsEqualTo(0L);
        await Assert.That(drags).IsGreaterThan(100);
        await Assert.That(r.Cam.Version).IsEqualTo(v);
    }

    [Test]
    public async Task A_Zoom_Animation_Frame_Allocates_Nothing()
    {
        // A zoom step every 10 frames, in then out: each lands mid-zoom on the
        // last one's target, so the zoom keeps running and nothing settles
        // (a settle's report is per interaction, not per frame).
        var r = Quiet();
        int i = 0;
        void Step()
        {
            if (i % 10 == 0) r.View.ZoomByStepAsync(zoomIn: i % 20 == 0);
            i++;
            r.Bridge.StrayFrame();
        }

        await Assert.That(Allocations.MinOf(Step, iterations: 40)).IsEqualTo(0L);
        await Assert.That(r.View.Animator.IsMoving).IsTrue();
    }

    [Test]
    public async Task A_1_Hz_Frame_Following_Head_Up_Allocates_Nothing()
    {
        var r = Quiet();
        await r.View.SetFollowAsync(true);
        await r.View.SetMapOrientationAsync("head");
        r.Fix(headDeg: 10);
        r.Bridge.Settle(200);
        var tap = new ViewFrameTap(r.View, NoOpLayers.Silent);
        // Boxed once, as the page's frame is boxed by the page.
        object[] frames =
        [
            new FramePayload(new FramePos(Lat, Lon, null, null, null, 10 * Math.PI / 180, default), null, null, false, null, false, null, false, default,
                new FrameRotation(10 * Math.PI / 180, null)),
            new FramePayload(new FramePos(Lat + 0.001, Lon, null, null, null, 13 * Math.PI / 180, default), null, null, false, null, false, null, false, default,
                new FrameRotation(13 * Math.PI / 180, null)),
        ];
        int i = 0;
        void Step()
        {
            tap.ApplyFrameAsync(frames[i++ % 2]);
            r.Bridge.StrayFrame();
        }

        await Assert.That(Allocations.MinOf(Step, iterations: 20)).IsEqualTo(0L);
        await Assert.That(r.Cam.FollowOwnsCenter).IsTrue();
    }
}
