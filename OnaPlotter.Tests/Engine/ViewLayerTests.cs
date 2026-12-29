using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine.Layers;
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
/// handle's camera read, and teardown.
/// </summary>
public class ViewLayerTests
{
    private const double Lat = 54.3233, Lon = 10.1394;
    private const double W = 1024, H = 768;

    private sealed class Rig
    {
        public Rig(double bearing = 0, bool keyboard = true, bool settle = true)
        {
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), TileBudget.For(false), Log, 0, 20);
            Host.Mount("map");
            Host.Camera.ZoomStep = 0.5;
            Host.Camera.JumpTo(Projection.ToWorld(Lat, Lon), 12, bearing);
            if (keyboard) Keys = new FakeKeyboardInput();
            View = new ViewLayer(Host, Page, Log, Edits, Keys, Overlay, Time, Visibility);
            if (settle) Bridge.Settle();
        }

        public FakeTimeProvider Time { get; } = new();
        public FakePageVisibility Visibility { get; } = new() { Initially = false };
        public Overlay Overlay { get; } = new();
        public FakeGlBridge Bridge { get; } = new();
        public RecordingLogger<ViewLayerTests> Log { get; } = new();
        public FakeMapPageCallbacks Page { get; } = new();
        public FakeKeyboardInput? Keys { get; }
        public FakeEditSession Edits { get; } = new();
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
            Host.OnPointer((double)PointerEventType.Wheel, 0, x, y, dy, Bridge.Clock, 0, (double)PointerKind.Mouse);

        /// <summary>Runs <paramref name="ms"/> of requested frames.</summary>
        public void Frames(double ms)
        {
            for (double end = Bridge.Clock + ms; Bridge.Clock < end && Bridge.FrameRequested;) Bridge.Frame();
        }

        /// <summary>A fix at the given place, with these up-angles and this
        /// speed.</summary>
        public void Fix(double lat = Lat, double lon = Lon, double? headDeg = null, double? courseDeg = null,
            double? speedMps = null) =>
            View.ApplyFrame(new ViewFrame(true, lat, lon, new UpAngles(Rad(headDeg), Rad(courseDeg)), speedMps, Rad(courseDeg)));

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

    internal sealed class Overlay : IPageOverlay
    {
        public Func<ScreenPoint, bool> CoversAt { get; set; } = _ => false;
        public List<int> Buzzes { get; } = [];
        public bool Covers(ScreenPoint point) => CoversAt(point);
        public void Vibrate(int ms) => Buzzes.Add(ms);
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

    // --- Ring tiles -----------------------------------------------------------------------------

    // A settled view over one chart, its rings in; `Requested` loads what
    // is asked for in each frame and says whether any of it was a ring tile.
    private static (Rig R, Func<bool> Requested) WithChart()
    {
        var r = new Rig(settle: false);
        r.Host.Tiles.Add("osm/{z}/{x}/{y}.png", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 1.0);
        r.Bridge.Settle();
        return (r, () =>
        {
            var selection = r.Host.Frame.Charts.Single().Selection;
            bool ring = r.Bridge.Pending.Values.Any(t => !selection.IsVisible(new TileId(t.Z, t.X, t.Y)));
            r.Bridge.LoadAll();
            return ring;
        });
    }

    [Test]
    [Arguments("wheel")]
    [Arguments("button")]
    [Arguments("fly")]
    [Arguments("drag")]
    public async Task While_The_Helm_Moves_The_View_Only_Visible_Tiles_Are_Requested_Then_The_Rings_By_Themselves(string how)
    {
        var (r, ringRequested) = WithChart();
        bool early = false;
        void Frame()
        {
            if (r.Bridge.FrameRequested) r.Bridge.Frame();
            else r.Bridge.Clock += 16;
            early |= ringRequested();
        }
        switch (how)
        {
            case "wheel":
                for (int step = 0; step < 6; step++)
                {
                    r.Wheel(W / 2, H / 2, -100);
                    for (int i = 0; i < 8; i++) Frame();
                }
                break;
            case "button": r.View.ZoomByLevels(zoomIn: true, 3); break;
            case "fly": r.View.FlyToSearchResult(Lat + 0.5, Lon, 14); break;
            case "drag":
                r.Pointer(PointerEventType.Down, 1, 100, 400);
                Frame();
                for (int i = 1; i <= 20; i++)
                {
                    r.Pointer(PointerEventType.Move, 1, 100 + 40 * i, 400);
                    Frame();
                }
                for (int i = 0; i < 20; i++) Frame(); // the finger rests before it lifts
                r.Pointer(PointerEventType.Up, 1, 900, 400);
                break;
        }
        for (int guard = 0; r.Bridge.FrameRequested; guard++)
        {
            if (guard == 1000) throw new InvalidOperationException("the view never came to rest");
            Frame();
        }
        await Assert.That(early).IsFalse();
        // At rest, no frame drawn: the wake timer (armed anew when it runs
        // before the last move's settle time is over) sends the rings.
        double rested = r.Bridge.Clock;
        for (int wakes = 0; wakes < 2 && !r.Bridge.FrameRequested; wakes++) r.Bridge.FireWake();
        await Assert.That(r.Bridge.Clock - rested).IsLessThanOrEqualTo(MapFrame.RingSettleMs);
        r.Bridge.Frame(0);
        await Assert.That(ringRequested()).IsTrue();
        r.Bridge.Settle();
        await Assert.That(r.Bridge.FrameRequested).IsFalse();
        await Assert.That(r.Bridge.WakeDelayMs).IsNull();
    }

    [Test]
    public async Task Following_The_Boat_Course_Up_Keeps_Requesting_Ring_Tiles()
    {
        var (r, ringRequested) = WithChart();
        r.View.SetMapOrientation(OrientationMode.Course);
        r.View.SetFollow(true);
        r.Fix(courseDeg: 0);
        r.Bridge.Settle(200);
        // A fast boat in a long turn, a fix every 100 ms: the view never rests.
        bool prefetched = false;
        for (int fix = 1; fix <= 100; fix++)
        {
            r.Fix(Lat + 0.002 * fix, Lon, courseDeg: 2 * fix);
            for (int i = 0; i < 6; i++)
            {
                if (r.Bridge.FrameRequested) r.Bridge.Frame();
                else r.Bridge.Clock += 16;
                prefetched |= ringRequested();
            }
        }
        await Assert.That(prefetched).IsTrue();
    }

    // --- Gestures -----------------------------------------------------------------------------

    [Test]
    public async Task A_Pan_Moves_The_Chart_Under_The_Finger_Breaks_Follow_And_The_Page_Hears_It_Once()
    {
        var r = new Rig(bearing: 30);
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
        var r = new Rig(bearing: 50);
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

    // --- Context menu -------------------------------------------------------------------------

    private static void LongPress(Rig r, double x, double y)
    {
        r.Pointer(PointerEventType.Down, 1, x, y);
        r.Frames(GestureRecognizer.LongPressMs + 50);
        r.Pointer(PointerEventType.Up, 1, x, y);
        r.Bridge.Settle(200);
    }

    [Test]
    public async Task A_Long_Press_On_Open_Chart_Opens_The_Menu_With_Its_Arguments()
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
    public async Task A_Long_Press_Or_Right_Click_On_A_Drawn_Feature_Opens_The_Menu()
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
    public async Task A_Tap_Dismisses_The_Menu_On_A_Feature_And_On_Open_Chart()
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

        await Assert.That(r.Page.Calls.Where(c => c != "bounds")).IsEquivalentTo(["dismiss", "dismiss"]);
    }

    // --- Camera commands ----------------------------------------------------------------------

    [Test]
    [Arguments("pan")]
    [Arguments("jump")]
    [Arguments("step")]
    public async Task A_Program_Placing_The_Camera_Stops_What_Would_Undo_It(string how)
    {
        var r = new Rig();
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
        var r = new Rig();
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
        var r = new Rig();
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
        var r = new Rig();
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
        var r = new Rig();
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
            var r = new Rig();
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
    public async Task The_Zoom_Steps_Are_Half_And_Whole_Levels_And_A_Second_Press_Steps_On()
    {
        var r = new Rig();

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
        r.View.ZoomByLevels(zoomIn: true, double.NaN);
        await Assert.That(r.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task A_Zoom_Step_While_Following_Keeps_The_Boat_On_The_Anchor()
    {
        var r = new Rig(bearing: 120);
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
        var r = new Rig(bearing: 70);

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
        var r = new Rig(bearing: 70);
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
        var r = new Rig();
        r.Cam.JumpTo(Projection.ToWorld(-17, 179.5), 7, 0);

        r.View.FitBounds(-17.5, 179.0, -16.5, 181.0, default);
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

        var center = r.View.GetMapCenter();

        await Assert.That(center!.Value.Lat).IsEqualTo(Lat).Within(1e-9);
        await Assert.That(center.Value.Lon).IsEqualTo(Lon).Within(1e-9);
    }

    [Test]
    public async Task ZoomToBoat_Shows_The_Boat_At_13_And_Does_Nothing_Without_A_Fix()
    {
        var r = new Rig();
        r.View.ZoomToBoat();
        await Assert.That(r.Bridge.FrameRequested).IsFalse();
        r.Fix(54.33, 10.14);
        r.View.ZoomToBoat();
        r.Bridge.Settle(200);
        await Assert.That(r.Cam.Zoom).IsEqualTo(ViewLayer.BoatMinZoom);
        await Assert.That(Projection.ToLatLon(r.Cam.Center).Lat).IsEqualTo(54.33).Within(1e-9);
    }

    [Test]
    public async Task The_Range_Scale_Is_Hidden_While_Any_Card_Covers_It()
    {
        var r = new Rig();
        r.View.SetRangeScaleCovered(RangeScaleCover.RouteCard, true);
        r.View.SetRangeScaleCovered(RangeScaleCover.ForecastBar, true);
        r.View.SetRangeScaleCovered(RangeScaleCover.RouteCard, false);
        await Assert.That(r.View.RangeScaleHidden).IsTrue();
        r.View.SetRangeScaleCovered(RangeScaleCover.ForecastBar, false);
        await Assert.That(r.View.RangeScaleHidden).IsFalse();
    }

    // --- Follow -------------------------------------------------------------------------------

    [Test]
    public async Task Follow_Waits_For_A_Fix_Then_Puts_The_Boat_On_The_Anchor_And_Skips_Sub_Pixel_Moves()
    {
        var r = new Rig();
        r.View.SetFollow(true);
        await Assert.That(r.Cam.IsFollowing).IsFalse();

        r.Fix(54.33, 10.14);
        await Assert.That(Px(r.Cam.WorldToScreen(Projection.ToWorld(54.33, 10.14)), r.Cam.FollowAnchor)).IsLessThan(1e-6);
        long v = r.Cam.Version;
        // About a pixel at zoom 12 (38 m per px at this latitude): skipped.
        r.Fix(54.33 + 0.000005, 10.14);
        await Assert.That(r.Cam.Version).IsEqualTo(v);
        r.Fix(54.34, 10.14);
        await Assert.That(r.Cam.Version).IsNotEqualTo(v);
        await Assert.That(Px(r.Cam.WorldToScreen(Projection.ToWorld(54.34, 10.14)), r.Cam.FollowAnchor)).IsLessThan(1e-6);

        r.View.SetFollow(false);
        r.Fix(54.35, 10.14);
        await Assert.That(r.Cam.IsFollowing).IsFalse();
        await r.Calls();
        await Assert.That(r.Page.Follows).IsEmpty();
    }

    [Test]
    public async Task Follow_Reports_The_Bounds_Each_Quarter_Of_The_View_It_Moves_The_Chart()
    {
        var r = new Rig();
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
    private static Rig UnderWay(double courseDeg, OrientationMode mode = OrientationMode.North)
    {
        var r = new Rig();
        r.View.SetFollowLookAhead(0.25);
        r.View.SetMapOrientation(mode);
        r.View.SetFollow(true);
        r.Fix(headDeg: 20, courseDeg: courseDeg, speedMps: 3);
        r.Bridge.Settle(200);
        return r;
    }

    // Where the boat is, from the middle of the chart, to the pixel.
    private static (double X, double Y) BoatAt(Rig r)
    {
        var p = r.Cam.WorldToScreen(Boat) - r.Cam.ViewportCenter;
        return (Math.Round(p.X) + 0.0, Math.Round(p.Y) + 0.0);
    }

    [Test]
    [Arguments(OrientationMode.North, -256, 0)]
    [Arguments(OrientationMode.Course, 0, 192)]
    [Arguments(OrientationMode.Head, 0, 192)]
    public async Task A_Followed_Boat_Under_Way_Sees_Further_Ahead(OrientationMode mode, double x, double y)
        => await Assert.That(BoatAt(UnderWay(90, mode))).IsEqualTo((x, y));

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
        r.View.SetHudBoxes([H, W, 0, W - 200, H, W]);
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

    // --- Resume -------------------------------------------------------------------------------

    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(20);

    // Under way, course up, to be followed again 20 s after a pan.
    private static Rig Resuming(double courseDeg = 90)
    {
        var r = UnderWay(courseDeg, OrientationMode.Course);
        r.View.SetFollowResume(Delay);
        return r;
    }

    private static async Task<string> FollowHeard(Rig r)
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

    private static void LookAt(Rig r, string what)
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
        var r = new Rig();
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
        var r = new Rig();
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
    public async Task ZoomToBoat_While_Following_Zooms_About_The_Boat_And_Keeps_Follow()
    {
        var r = new Rig();
        r.View.SetFollow(true);
        r.Fix();
        r.Bridge.Settle(200);

        r.View.ZoomToBoat();
        r.Bridge.Settle(200);
        await r.Calls();

        await Assert.That(r.Cam.Zoom).IsEqualTo(ViewLayer.BoatMinZoom);
        await Assert.That(r.Cam.IsFollowing).IsTrue();
        await Assert.That(Px(r.Cam.WorldToScreen(Boat), r.Cam.FollowAnchor)).IsLessThan(1e-6);
        await Assert.That(r.Page.Follows).IsEmpty();
    }

    [Test]
    public async Task PanTo_The_Boat_While_Following_Is_Nothing_Elsewhere_It_Breaks_Follow()
    {
        var r = new Rig();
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

    // --- Orientation --------------------------------------------------------------------------

    [Test]
    public async Task Head_Up_Turns_To_The_True_Heading_Eased_The_Short_Way_And_Gated_At_One_Degree()
    {
        var r = new Rig();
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
        var r = new Rig();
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
            default, new FrameRotation(0.25, 0.2, SettledCourseRad: 0.15));

        var view = ViewFrame.From(frame);

        await Assert.That(view).IsEqualTo(new ViewFrame(true, 54.3, 10.1, new UpAngles(0.25, 0.2), 3, 0.15));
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
        var r = new Rig();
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
        r.View.SetMapOrientation(OrientationMode.Head);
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
        r.View.SetMapOrientation(OrientationMode.Head);
        await r.Calls();
        await Assert.That(r.Page.Bounds.Count).IsEqualTo(reports + 1);
        var all = r.Cam.CircumscribedBounds();
        var turned = r.Page.Bounds[^1];
        await Assert.That((turned.West, turned.South, turned.East, turned.North)).IsEqualTo((all.West, all.South, all.East, all.North));

        // Head-up to course-up keeps the kind: nothing new.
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
        var r = new Rig();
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

    // --- Keyboard -----------------------------------------------------------------------------

    [Test]
    public async Task The_Arrows_Pan_A_Fifth_Of_The_View_In_Screen_Directions_Shift_All_Of_It()
    {
        var r = new Rig(bearing: 90);
        await r.View.EnableKeyboardShortcutsAsync(["f", "+"]);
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
        r.View.SetFollow(true);
        r.Fix();
        await r.View.EnableKeyboardShortcutsAsync(["f"]);

        r.Keys!.Press(KeyboardLayer.ArrowLeft);
        r.Bridge.Settle(200);
        r.Keys.Press("f");
        r.Keys.Press("q"); // not bound: nothing
        await r.Calls();

        await Assert.That(r.Page.Calls.Where(c => c != "bounds")).IsEquivalentTo(["follow False", "key f"]);
    }

    [Test]
    public async Task A_Teardown_While_The_Listener_Loads_Wins()
    {
        var input = new SlowKeyboardInput();
        var r = new Rig(keyboard: false);
        var log = new RecordingLogger<ViewLayerTests>();
        var view = new ViewLayer(r.Host, r.Page, log, r.Edits, input);

        var enable = view.EnableKeyboardShortcutsAsync(["f"]);
        view.Dispose();
        input.Loaded.SetResult();
        await enable;

        await Assert.That(input.Attached).IsFalse();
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

        public void Detach() => Attached = false;
    }

    [Test]
    public async Task Teardown_Detaches_The_Keyboard()
    {
        var r = new Rig();
        await r.View.EnableKeyboardShortcutsAsync(["f"]);
        r.View.Dispose();
        await Assert.That(r.Keys!.IsAttached).IsFalse();
        await Assert.That(r.Keys.Detaches).IsEqualTo(1);

        var none = new Rig(keyboard: false);
        await none.View.EnableKeyboardShortcutsAsync(["f"]);
        none.View.Dispose();
    }

    [Test]
    public async Task A_Keyboard_That_Fails_To_Detach_Is_Logged_Not_Thrown()
    {
        var r = new Rig(keyboard: false);
        var log = new RecordingLogger<ViewLayerTests>();
        var input = new FakeKeyboardInput { DetachThrows = true };
        var view = new ViewLayer(r.Host, r.Page, log, r.Edits, input);
        await view.EnableKeyboardShortcutsAsync(["f"]);

        view.Dispose();

        await Assert.That(input.Detaches).IsEqualTo(1);
        await Assert.That(log.Entries.Count).IsEqualTo(1);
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
        var r = new Rig();
        await r.Calls();
        r.Page.Calls.Clear();
        r.View.PanTo(Lat + 0.01, Lon);

        r.View.Dispose();
        r.View.Dispose();
        r.Bridge.Settle(200);
        LongPress(r, 300, 200);
        r.Cam.Follow(Boat);
        r.Drag(500, 400, 600, 400);
        await r.Calls();

        await Assert.That(r.Page.Calls).IsEmpty();
        r.View.SetFollow(true);
        await Assert.That(r.View.GetMapCenter()).IsNull();
    }

    [Test]
    public async Task A_Page_Callback_That_Throws_Is_Logged_Not_Thrown()
    {
        var r = new Rig();
        r.Page.Throws = true;
        r.View.SetFollow(true);
        r.Fix();

        r.Drag(500, 400, 600, 400);
        await r.Calls();

        await Assert.That(r.Log.Entries.Any(e => e.Level == LogLevel.Error && e.Message.Contains("follow change", StringComparison.Ordinal))).IsTrue();
    }
}
