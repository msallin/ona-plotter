using OnaPlotter.Engine;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="GestureRecognizer"/>: tap, double-tap, long-press (700 ms /
/// 8 px), pan with inertia, pinch about the centroid (about the follow anchor while
/// following), no two-finger rotate, wheel zoom, and the batch contract.
/// Time is the event clock: every event and tick carries its timestamp.
/// </summary>
public class GestureRecognizerTests
{
    private const double W = 1000, H = 800;

    private sealed class Rig
    {
        public Rig(double bearing = 0, double maxZoom = 24)
        {
            Cam = new MapCamera(W, H, maxZoom: maxZoom);
            Cam.JumpTo(Projection.ToWorld(54.3233, 10.1394), 10, bearing);
            G = new GestureRecognizer(Cam);
            G.Recognized += e =>
            {
                All.Add(e);
                if (e.Kind != GestureKind.Press) Events.Add(e);
            };
            Cam.BoundsChanged += _ => BoundsChanges++;
            Cam.FollowDisengaged += () => Disengaged++;
        }

        public MapCamera Cam { get; }
        public GestureRecognizer G { get; }
        // Everything raised, and the same without the presses, which
        // announce every primary down (see the capture tests).
        public List<GestureEvent> All { get; } = [];
        public List<GestureEvent> Events { get; } = [];
        public int BoundsChanges { get; private set; }
        public int Disengaged { get; private set; }

        public List<GestureKind> Kinds => Events.Select(e => e.Kind).ToList();

        public void Send(PointerEventType type, int id, double x, double y, double t,
            PointerKind kind = PointerKind.Touch, int buttons = 1, double wheelDelta = 0) =>
            G.Process([(double)type, id, x, y, wheelDelta, t, buttons, (double)kind]);

        public void Down(int id, double x, double y, double t, PointerKind kind = PointerKind.Touch, int buttons = 1) =>
            Send(PointerEventType.Down, id, x, y, t, kind, buttons);
        public void Move(int id, double x, double y, double t, PointerKind kind = PointerKind.Touch, int buttons = 1) =>
            Send(PointerEventType.Move, id, x, y, t, kind, buttons);
        public void Up(int id, double x, double y, double t, PointerKind kind = PointerKind.Touch) =>
            Send(PointerEventType.Up, id, x, y, t, kind, buttons: 0);
        public void Cancel(int id, double x, double y, double t) =>
            Send(PointerEventType.Cancel, id, x, y, t);
        public void Wheel(double x, double y, double deltaY, double t) =>
            Send(PointerEventType.Wheel, 0, x, y, t, PointerKind.Mouse, buttons: 0, wheelDelta: deltaY);
    }

    private static double Px(ScreenPoint a, ScreenPoint b) => (a - b).Length;

    // --- Tap and double-tap ----------------------------------------------------

    [Test]
    public async Task Tap_PressAndRelease_EmitsTapAndLeavesCameraAlone()
    {
        var r = new Rig();
        long v = r.Cam.Version;
        r.Down(1, 100, 100, 0);
        r.Move(1, 105, 103, 40); // finger jitter inside the slop
        r.Up(1, 105, 103, 90);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.Tap], CollectionOrdering.Matching);
        await Assert.That(r.Events[0].Position).IsEqualTo(new ScreenPoint(105, 103));
        await Assert.That(r.Cam.Version).IsEqualTo(v);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    public async Task DoubleTap_CloseInTimeAndPlace_ZoomsInHalfStepAboutTheTap()
    {
        var r = new Rig();
        var p = new ScreenPoint(300, 200);
        var world = r.Cam.ScreenToWorld(new ScreenPoint(310, 205));
        r.Down(1, p.X, p.Y, 0);
        r.Up(1, p.X, p.Y, 60);
        r.Down(1, 310, 205, 200);
        r.Up(1, 310, 205, 260);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.Tap, GestureKind.Tap, GestureKind.DoubleTap, GestureKind.InteractionStart, GestureKind.InteractionEnd], CollectionOrdering.Matching);
        await Assert.That(r.Events.Select(e => e.SecondTap)).IsEquivalentTo([false, true, false, false, false], CollectionOrdering.Matching);
        await Assert.That(r.Cam.Zoom).IsEqualTo(10.5);
        await Assert.That(Px(r.Cam.WorldToScreen(world), new ScreenPoint(310, 205))).IsLessThan(1e-6);
        await Assert.That(r.BoundsChanges).IsEqualTo(1);
    }

    [Test]
    [Arguments(360.0, 40.0, true)]    // both limits still count
    [Arguments(361.0, 0.0, false)]    // second press 301 ms after the first release
    [Arguments(200.0, 41.0, false)]   // 41 px away
    public async Task DoubleTap_OnlyWithinItsTimeAndDistance(double secondDownT, double offsetPx, bool counts)
    {
        var r = new Rig();
        r.Down(1, 300, 200, 0);
        r.Up(1, 300, 200, 60);
        r.Down(1, 300 + offsetPx, 200, secondDownT);
        r.Up(1, 300 + offsetPx, 200, secondDownT + 50);
        await Assert.That(r.Events.Count(e => e.Kind == GestureKind.Tap)).IsEqualTo(2);
        await Assert.That(r.Events.Any(e => e.SecondTap)).IsEqualTo(counts);
        await Assert.That(r.Cam.Zoom).IsEqualTo(counts ? 10.5 : 10.0);
    }

    [Test]
    public async Task DoubleTap_ThirdTap_DoesNotZoomAgain()
    {
        var r = new Rig();
        for (int i = 0; i < 3; i++)
        {
            r.Down(1, 300, 200, i * 150);
            r.Up(1, 300, 200, i * 150 + 50);
        }
        await Assert.That(r.Kinds.Count(k => k == GestureKind.DoubleTap)).IsEqualTo(1);
        await Assert.That(r.Events.Where(e => e.Kind == GestureKind.Tap).Select(e => e.SecondTap))
            .IsEquivalentTo([false, true, false], CollectionOrdering.Matching);
        await Assert.That(r.Cam.Zoom).IsEqualTo(10.5);
    }

    [Test]
    public async Task DoubleTap_WhileFollowing_ZoomsAboutTheAnchor()
    {
        var r = new Rig();
        var boat = r.Cam.Center;
        r.Cam.SetFollowOffset(new ScreenPoint(0, -60));
        r.Cam.Follow(boat);
        r.Down(1, 100, 700, 0);
        r.Up(1, 100, 700, 50);
        r.Down(1, 100, 700, 150);
        r.Up(1, 100, 700, 200);
        await Assert.That(r.Cam.Zoom).IsEqualTo(10.5);
        await Assert.That(Px(r.Cam.WorldToScreen(boat), r.Cam.FollowAnchor)).IsLessThan(1e-6);
        await Assert.That(r.Cam.IsFollowing).IsTrue();
    }

    // --- Long-press ------------------------------------------------------------

    [Test]
    public async Task LongPress_FiresAt700Ms_NotBefore_AndSuppressesTheTap()
    {
        var r = new Rig();
        r.Down(1, 400, 300, 1000);
        r.G.Tick(1699);
        await Assert.That(r.Events.Count).IsEqualTo(0);
        await Assert.That(r.G.IsIdle).IsFalse();
        r.G.Tick(1700);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.LongPress], CollectionOrdering.Matching);
        await Assert.That(r.Events[0].Position).IsEqualTo(new ScreenPoint(400, 300));
        await Assert.That(r.Events[0].TimeMs).IsEqualTo(1700.0);
        r.Up(1, 400, 300, 1900);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.LongPress], CollectionOrdering.Matching);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    [Arguments(8.0, 0.0)]
    [Arguments(5.0, 5.0)]     // 7.07 px diagonal
    [Arguments(0.0, -8.0)]
    public async Task LongPress_JitterWithinEightPixels_StillFires(double dx, double dy)
    {
        var r = new Rig();
        long v = r.Cam.Version;
        r.Down(1, 400, 300, 0);
        r.Move(1, 400 + dx, 300 + dy, 300);
        r.G.Tick(700);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.LongPress], CollectionOrdering.Matching);
        await Assert.That(r.Cam.Version).IsEqualTo(v);
    }

    [Test]
    public async Task LongPress_MovePastEightPixels_CancelsAndPans()
    {
        var r = new Rig();
        r.Down(1, 400, 300, 0);
        r.Move(1, 408.01, 300, 300);
        r.G.Tick(1000);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.InteractionStart], CollectionOrdering.Matching);
    }

    [Test]
    public async Task LongPress_DeadlinePassedBetweenFrames_FiresBeforeTheLateEvent()
    {
        // No tick arrived during the hold; the next move at 750 ms first
        // fires the long-press at its deadline, then is ignored (the context
        // menu is open, the chart must not move under it).
        var r = new Rig();
        long v = r.Cam.Version;
        r.Down(1, 400, 300, 0);
        r.Move(1, 450, 300, 750);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.LongPress], CollectionOrdering.Matching);
        await Assert.That(r.Events[0].TimeMs).IsEqualTo(700.0);
        await Assert.That(r.Cam.Version).IsEqualTo(v);
    }

    [Test]
    public async Task LongPress_ReleaseAfterDeadlineWithoutTick_IsLongPressNotTap()
    {
        var r = new Rig();
        r.Down(1, 400, 300, 0);
        r.Up(1, 400, 300, 720);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.LongPress], CollectionOrdering.Matching);
    }

    [Test]
    public async Task LongPress_SecondFinger_Cancels()
    {
        var r = new Rig();
        r.Down(1, 400, 300, 0);
        r.Down(2, 500, 300, 100);
        r.G.Tick(2000);
        await Assert.That(r.Kinds.Contains(GestureKind.LongPress)).IsFalse();
    }

    [Test]
    public async Task LongPress_MouseNeverLongPresses()
    {
        var r = new Rig();
        r.Down(1, 400, 300, 0, PointerKind.Mouse);
        r.G.Tick(5000);
        r.Up(1, 400, 300, 5000, PointerKind.Mouse);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.Tap], CollectionOrdering.Matching);
    }

    [Test]
    public async Task LongPress_PenBehavesLikeTouch()
    {
        var r = new Rig();
        r.Down(1, 400, 300, 0, PointerKind.Pen);
        r.G.Tick(700);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.LongPress], CollectionOrdering.Matching);
    }

    // --- Pan and inertia ---------------------------------------------------------

    [Test]
    public async Task Pan_Rotated_KeepsTheChartPointUnderTheFinger()
    {
        var r = new Rig(bearing: 33);
        var start = new ScreenPoint(500, 400);
        var world = r.Cam.ScreenToWorld(start);
        r.Down(1, start.X, start.Y, 0);
        for (int i = 1; i <= 10; i++) r.Move(1, 500 + 15 * i, 400 - 8 * i, 20 * i);
        var finger = new ScreenPoint(650, 320);
        await Assert.That(Px(r.Cam.WorldToScreen(world), finger)).IsLessThan(1e-6);
        // Hold still, then lift: no coast, the interaction ends at the lift.
        r.Up(1, finger.X, finger.Y, 400);
        await Assert.That(Px(r.Cam.WorldToScreen(world), finger)).IsLessThan(1e-6);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.InteractionStart, GestureKind.InteractionEnd], CollectionOrdering.Matching);
        await Assert.That(r.BoundsChanges).IsEqualTo(1);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    public async Task Pan_MouseStartsAfterThreePixels()
    {
        var r = new Rig();
        long v = r.Cam.Version;
        r.Down(1, 400, 300, 0, PointerKind.Mouse);
        r.Move(1, 402, 300, 10, PointerKind.Mouse);
        await Assert.That(r.Cam.Version).IsEqualTo(v);
        r.Move(1, 404, 300, 20, PointerKind.Mouse);
        await Assert.That(r.Cam.Version).IsGreaterThan(v);
    }

    [Test]
    public async Task Pan_NonPrimaryMouseButton_DoesNotPan_TheSecondaryOpensTheContextMenu()
    {
        var r = new Rig();
        long v = r.Cam.Version;
        r.Down(1, 400, 300, 0, PointerKind.Mouse, buttons: 2);
        r.Move(1, 600, 300, 10, PointerKind.Mouse);
        r.Up(1, 600, 300, 20, PointerKind.Mouse);
        r.Down(2, 100, 100, 40, PointerKind.Mouse, buttons: 4); // the middle button
        r.Up(2, 100, 100, 50, PointerKind.Mouse);

        await Assert.That(r.Events).IsEquivalentTo(
            [new GestureEvent(GestureKind.ContextClick, new ScreenPoint(400, 300), 0, PointerKind.Mouse, 1)],
            CollectionOrdering.Matching);
        await Assert.That(r.Cam.Version).IsEqualTo(v);
    }

    [Test]
    public async Task Pan_BreaksFollow()
    {
        var r = new Rig();
        r.Cam.Follow(r.Cam.Center);
        r.Down(1, 400, 300, 0);
        r.Move(1, 450, 300, 20);
        await Assert.That(r.Cam.IsFollowing).IsFalse();
        await Assert.That(r.Disengaged).IsEqualTo(1);
    }

    // A 1000 px/s fling to the right, sampled every 10 ms, lifted at 100 ms.
    private static (Rig Rig, WorldPoint World) Fling()
    {
        var r = new Rig();
        var world = r.Cam.ScreenToWorld(new ScreenPoint(500, 400));
        r.Down(1, 500, 400, 0);
        for (int i = 1; i <= 10; i++) r.Move(1, 500 + 10 * i, 400, 10 * i);
        r.Up(1, 600, 400, 100);
        return (r, world);
    }

    [Test]
    public async Task Inertia_Fling_CoastsThenSettles()
    {
        // Speed = 1000 * 0.2 = 200, duration = 200 / (3400 * 0.2)
        // = 0.294 s, distance = 200 * 0.294 / 2 = 29.4 px.
        var (r, world) = Fling();
        await Assert.That(r.G.IsIdle).IsFalse();
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.InteractionStart], CollectionOrdering.Matching);
        double expected = 200 * (200.0 / 680) / 2;
        for (double t = 116; t < 500; t += 16) r.G.Tick(t);
        var s = r.Cam.WorldToScreen(world);
        await Assert.That(s.X).IsEqualTo(600 + expected).Within(1e-6);
        await Assert.That(s.Y).IsEqualTo(400.0).Within(1e-6);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.InteractionStart, GestureKind.InteractionEnd], CollectionOrdering.Matching);
        await Assert.That(r.BoundsChanges).IsEqualTo(1);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    public async Task Inertia_EasesOut_FastFirstSlowLast()
    {
        var (r, world) = Fling();
        double Pos() => r.Cam.WorldToScreen(world).X;
        r.G.Tick(150);
        double first = Pos() - 600;
        r.G.Tick(300);
        double mid = Pos() - 600 - first;
        r.G.Tick(394);
        double last = Pos() - 600 - first - mid;
        await Assert.That(first).IsGreaterThan(mid / 3);
        await Assert.That(last).IsLessThan(first);
        await Assert.That(last).IsGreaterThanOrEqualTo(0.0);
    }

    [Test]
    public async Task Inertia_FingerStoppedBeforeLift_NoCoast()
    {
        var r = new Rig();
        r.Down(1, 500, 400, 0);
        for (int i = 1; i <= 10; i++) r.Move(1, 500 + 10 * i, 400, 10 * i);
        r.Up(1, 600, 400, 151); // 51 ms after the last movement
        await Assert.That(r.G.IsIdle).IsTrue();
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.InteractionStart, GestureKind.InteractionEnd], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Inertia_TouchCatchesTheChart_AndTheCatchIsNoTap()
    {
        var (r, world) = Fling();
        r.G.Tick(150);
        r.Down(2, 300, 300, 160);
        double caughtAt = r.Cam.WorldToScreen(world).X;
        await Assert.That(caughtAt).IsLessThan(600 + 29.0);
        r.G.Tick(190);
        await Assert.That(r.Cam.WorldToScreen(world).X).IsEqualTo(caughtAt).Within(1e-9);
        r.Up(2, 300, 300, 200);
        await Assert.That(r.Kinds.Contains(GestureKind.Tap)).IsFalse();
        await Assert.That(r.Kinds[^1]).IsEqualTo(GestureKind.InteractionEnd);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    public async Task A_Coast_That_Ran_Out_Between_Frames_Is_Settled_Before_The_Next_Press()
    {
        var (r, _) = Fling();

        r.Down(2, 300, 300, 1000); // no frame since the lift

        await Assert.That(r.All.TakeLast(2).Select(e => e.Kind))
            .IsEquivalentTo([GestureKind.InteractionEnd, GestureKind.Press], CollectionOrdering.Matching);
        await Assert.That(r.BoundsChanges).IsEqualTo(1);
    }

    [Test]
    public async Task Inertia_FlickOfOneMove_Coasts()
    {
        var r = new Rig();
        var world = r.Cam.ScreenToWorld(new ScreenPoint(500, 400));
        r.Down(1, 500, 400, 0);
        r.Move(1, 550, 400, 20);
        r.Up(1, 550, 400, 25);
        r.G.Tick(1500);
        // 50 px in 20 ms: speed 500, for 500 / 680 s.
        await Assert.That(r.Cam.WorldToScreen(world).X).IsEqualTo(550 + 500 * (500.0 / 680) / 2).Within(1e-6);
    }

    [Test]
    public async Task Inertia_ANewPanCoastsByItsOwnSpeedAlone()
    {
        var (r, _) = Fling();
        r.Down(2, 300, 300, 110); // catches the chart, within the last pan's window
        var world = r.Cam.ScreenToWorld(new ScreenPoint(300, 300));
        r.Move(2, 320, 300, 130);
        r.Up(2, 320, 300, 135);
        r.G.Tick(1500);
        await Assert.That(r.Cam.WorldToScreen(world).X).IsEqualTo(320 + 200 * (200.0 / 680) / 2).Within(1e-6);
    }

    [Test]
    public async Task CancelMotion_DuringACoast_EndsTheInteractionAtOnce()
    {
        var (r, _) = Fling();
        r.G.CancelMotion();
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.InteractionStart, GestureKind.InteractionEnd], CollectionOrdering.Matching);
        await Assert.That(r.BoundsChanges).IsEqualTo(1);
    }

    [Test]
    public async Task A_Lost_Lift_Told_By_A_Later_Move_Elsewhere_Is_No_Tap()
    {
        var r = new Rig();
        r.Down(1, 300, 200, 0, PointerKind.Mouse);
        r.Move(1, 700, 500, 400, PointerKind.Mouse, buttons: 0);
        await Assert.That(r.Events).IsEmpty();
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    public async Task Cancel_DuringPan_NoCoast_DuringPress_NoTap()
    {
        var r = new Rig();
        r.Down(1, 500, 400, 0);
        for (int i = 1; i <= 10; i++) r.Move(1, 500 + 10 * i, 400, 10 * i);
        r.Cancel(1, 600, 400, 100);
        await Assert.That(r.G.IsIdle).IsTrue();
        r.Down(1, 500, 400, 500);
        r.Cancel(1, 500, 400, 550);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.InteractionStart, GestureKind.InteractionEnd], CollectionOrdering.Matching);
    }

    // --- Pinch ----------------------------------------------------------------

    private static void Pinch(Rig r, ScreenPoint c, double fromHalf, double toHalf, double t0, int steps = 10, double angleDeg = 0, ScreenPoint? shift = null)
    {
        var d = shift ?? default;
        r.Down(1, c.X - fromHalf, c.Y, t0);
        r.Down(2, c.X + fromHalf, c.Y, t0 + 1);
        for (int i = 1; i <= steps; i++)
        {
            double f = (double)i / steps;
            double half = fromHalf + (toHalf - fromHalf) * f;
            double a = angleDeg * f * Math.PI / 180;
            double cx = c.X + d.X * f, cy = c.Y + d.Y * f;
            double ox = half * Math.Cos(a), oy = half * Math.Sin(a);
            r.Move(1, cx - ox, cy - oy, t0 + 10 * i);
            r.Move(2, cx + ox, cy + oy, t0 + 10 * i + 1);
        }
    }

    [Test]
    public async Task Pinch_Spread_ZoomsAboutTheCentroid()
    {
        var r = new Rig(bearing: 20);
        var c = new ScreenPoint(400, 300); // off-centre
        var world = r.Cam.ScreenToWorld(c);
        Pinch(r, c, 50, 100, 0);
        await Assert.That(r.Cam.Zoom).IsEqualTo(11.0).Within(1e-9);
        await Assert.That(Px(r.Cam.WorldToScreen(world), c)).IsLessThan(1e-6);
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(20.0);
    }

    [Test]
    public async Task Pinch_FreeWhileMoving_SnapsOnRelease()
    {
        var r = new Rig();
        var c = new ScreenPoint(400, 300);
        var world = r.Cam.ScreenToWorld(c);
        Pinch(r, c, 50, 50 * Math.Pow(2, 0.3), 0);
        await Assert.That(r.Cam.Zoom).IsEqualTo(10.3).Within(1e-9);
        r.Up(1, 0, 0, 200);
        await Assert.That(r.Cam.Zoom).IsEqualTo(10.5);
        await Assert.That(Px(r.Cam.WorldToScreen(world), c)).IsLessThan(1e-6);
        r.Up(2, 0, 0, 210);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.InteractionStart, GestureKind.InteractionEnd], CollectionOrdering.Matching);
        await Assert.That(r.BoundsChanges).IsEqualTo(1);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    public async Task Pinch_Translation_PansWithTheCentroid()
    {
        var r = new Rig();
        var c = new ScreenPoint(400, 300);
        var world = r.Cam.ScreenToWorld(c);
        Pinch(r, c, 60, 60, 0, shift: new ScreenPoint(120, -40));
        await Assert.That(r.Cam.Zoom).IsEqualTo(10.0).Within(1e-9);
        await Assert.That(Px(r.Cam.WorldToScreen(world), new ScreenPoint(520, 260))).IsLessThan(1e-6);
    }

    [Test]
    public async Task Pinch_TwistingFingers_NeverRotatesTheChart()
    {
        var r = new Rig(bearing: 15);
        var c = new ScreenPoint(500, 400);
        var world = r.Cam.ScreenToWorld(c);
        Pinch(r, c, 80, 80, 0, steps: 18, angleDeg: 90);
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(15.0);
        await Assert.That(r.Cam.Zoom).IsEqualTo(10.0).Within(1e-9);
        await Assert.That(Px(r.Cam.WorldToScreen(world), c)).IsLessThan(1e-6);
    }

    [Test]
    public async Task Pinch_WhileFollowing_PivotsOnTheBoatAndKeepsFollow()
    {
        var r = new Rig(bearing: 75);
        var boat = r.Cam.Center;
        r.Cam.SetFollowOffset(new ScreenPoint(0, 90)); // course-up, boat below centre
        r.Cam.Follow(boat);
        Pinch(r, new ScreenPoint(200, 150), 40, 160, 0, shift: new ScreenPoint(90, 60));
        await Assert.That(r.Cam.Zoom).IsEqualTo(12.0).Within(1e-9);
        await Assert.That(r.Cam.IsFollowing).IsTrue();
        await Assert.That(r.Disengaged).IsEqualTo(0);
        await Assert.That(Px(r.Cam.WorldToScreen(boat), r.Cam.FollowAnchor)).IsLessThan(1e-6);
    }

    [Test]
    public async Task Pinch_RemainingFinger_IsIgnoredUntilAllLift()
    {
        var r = new Rig();
        Pinch(r, new ScreenPoint(400, 300), 50, 100, 0);
        r.Up(1, 0, 0, 200);
        long v = r.Cam.Version;
        r.Move(2, 900, 700, 220);
        await Assert.That(r.Cam.Version).IsEqualTo(v);
        r.Up(2, 900, 700, 240);
        await Assert.That(r.G.IsIdle).IsTrue();
        await Assert.That(r.Kinds.Contains(GestureKind.Tap)).IsFalse();
    }

    [Test]
    public async Task Pinch_SecondFingerAfterPinchEnded_StartsANewPinch()
    {
        var r = new Rig();
        Pinch(r, new ScreenPoint(400, 300), 50, 100, 0); // zoom 11
        r.Up(1, 0, 0, 200);
        // Finger 2 still at (500, 300); a new finger 3 at (400, 300) then spread.
        r.Down(3, 400, 300, 300);
        r.Move(3, 300, 300, 310);
        await Assert.That(r.Cam.Zoom).IsEqualTo(12.0).Within(1e-9);
    }

    [Test]
    public async Task Pinch_ThirdFinger_IsIgnored()
    {
        var r = new Rig();
        Pinch(r, new ScreenPoint(400, 300), 50, 100, 0);
        double z = r.Cam.Zoom;
        r.Down(3, 10, 10, 200);
        r.Move(3, 900, 700, 210);
        await Assert.That(r.Cam.Zoom).IsEqualTo(z);
    }

    // A pixel apart is far enough to measure from: the second finger starts
    // `start` px from the first and is moved to each of `then`.
    [Test]
    [Arguments(1.0, new[] { 2.0 }, 11.0)]
    [Arguments(0.0, new[] { 1.0, 2.0 }, 11.0)]
    [Arguments(2.0, new[] { 1.0 }, 9.0)]
    [Arguments(0.0, new[] { 100.0 }, 10.0)]        // on one point: measured from where they part
    [Arguments(100.0, new[] { 200.0, 0.0 }, 11.0)] // back together: the zoom they had
    public async Task Pinch_MeasuresFromOnePixelOn(double start, double[] then, double zoom)
    {
        var r = new Rig();
        r.Down(1, 400, 300, 0);
        r.Down(2, 400 + start, 300, 1);
        for (int i = 0; i < then.Length; i++) r.Move(2, 400 + then[i], 300, 10 * (i + 1));
        await Assert.That(r.Cam.Zoom).IsEqualTo(zoom);
    }

    // --- Wheel ------------------------------------------------------------------

    [Test]
    [Arguments(-100.0, 11.0)]   // one notch in
    [Arguments(100.0, 9.0)]     // one notch out
    [Arguments(-5.0, 10.5)]     // trackpad nudge still moves one snap step
    [Arguments(-1000.0, 14.0)]  // the curve flattens big bursts
    public async Task Wheel_ZoomsAboutTheCursorAfterTheDebounce(double deltaY, double expectedZoom)
    {
        var r = new Rig();
        var cursor = new ScreenPoint(200, 150);
        var world = r.Cam.ScreenToWorld(cursor);
        r.Wheel(cursor.X, cursor.Y, deltaY, 1000);
        r.G.Tick(1039);
        await Assert.That(r.Cam.Zoom).IsEqualTo(10.0);
        await Assert.That(r.G.IsIdle).IsFalse();
        r.G.Tick(1040);
        await Assert.That(r.Cam.Zoom).IsEqualTo(expectedZoom);
        await Assert.That(Px(r.Cam.WorldToScreen(world), cursor)).IsLessThan(1e-6);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.InteractionStart, GestureKind.InteractionEnd], CollectionOrdering.Matching);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    [Arguments(-5.0, 11.0)]     // a nudge moves one whole level
    [Arguments(-200.0, 12.0)]   // 1.5 levels round away to 2
    [Arguments(100.0, 9.0)]
    public async Task Wheel_On_A_Whole_Level_Map_Lands_On_Whole_Levels(double deltaY, double expectedZoom)
    {
        var r = new Rig();
        r.Cam.ZoomStep = 1;
        r.Wheel(200, 150, deltaY, 0);
        r.G.Tick(40);
        await Assert.That(r.Cam.Zoom).IsEqualTo(expectedZoom);
    }

    [Test]
    public async Task Pinch_And_DoubleTap_On_A_Whole_Level_Map_Land_On_Whole_Levels()
    {
        var r = new Rig();
        r.Cam.ZoomStep = 1;
        var c = new ScreenPoint(500, 400);
        // Spread by 2^0.6: a 10.6 pinch lands on 11.
        Pinch(r, c, 50, 50 * Math.Pow(2, 0.6), 0);
        r.Up(1, c.X, c.Y, 200);
        r.Up(2, c.X, c.Y, 201);
        await Assert.That(r.Cam.Zoom).IsEqualTo(11.0);

        r.Down(5, 300, 300, 2000);
        r.Up(5, 300, 300, 2050);
        r.Down(5, 300, 300, 2200);
        r.Up(5, 300, 300, 2250);
        await Assert.That(r.Cam.Zoom).IsEqualTo(12.0);
    }

    [Test]
    public async Task Events_Carry_The_Kind_Of_Pointer_That_Made_Them()
    {
        var r = new Rig();
        r.Down(1, 100, 100, 0, PointerKind.Touch);
        r.Up(1, 100, 100, 50, PointerKind.Touch);
        r.Down(2, 600, 100, 1000, PointerKind.Pen);
        r.Up(2, 600, 100, 1050, PointerKind.Pen);
        r.Down(3, 100, 600, 2000, PointerKind.Mouse);
        r.Up(3, 100, 600, 2050, PointerKind.Mouse);
        r.Wheel(200, 150, -100, 3000);
        r.G.Tick(3040);

        await Assert.That(r.Events.Where(e => e.Kind == GestureKind.Tap).Select(e => e.Pointer))
            .IsEquivalentTo([PointerKind.Touch, PointerKind.Pen, PointerKind.Mouse], CollectionOrdering.Matching);
        await Assert.That(r.Events.Last().Pointer).IsEqualTo(PointerKind.Mouse);
    }

    [Test]
    public async Task Wheel_TwoNotchesInOneWindow_ZoomOneAndAHalf()
    {
        var r = new Rig();
        r.Wheel(200, 150, -100, 0);
        r.Wheel(200, 150, -100, 20);
        r.G.Tick(40);
        await Assert.That(r.Cam.Zoom).IsEqualTo(11.5);
    }

    [Test]
    public async Task Wheel_Up_And_Down_Again_In_One_Window_Leaves_The_Zoom_Of_A_Fit()
    {
        var r = new Rig();
        r.Cam.JumpTo(zoom: 10.3);
        r.Wheel(200, 150, -100, 0);
        r.Wheel(200, 150, 100, 20);
        r.G.Tick(40);
        await Assert.That(r.Cam.Zoom).IsEqualTo(10.3);
        await Assert.That(r.Events).IsEmpty();
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    public async Task Wheel_WhileFollowing_PivotsOnTheBoat()
    {
        var r = new Rig();
        var boat = r.Cam.Center;
        r.Cam.SetFollowOffset(new ScreenPoint(0, -60));
        r.Cam.Follow(boat);
        r.Wheel(50, 50, -100, 0);
        r.G.Tick(40);
        await Assert.That(r.Cam.Zoom).IsEqualTo(11.0);
        await Assert.That(Px(r.Cam.WorldToScreen(boat), r.Cam.FollowAnchor)).IsLessThan(1e-6);
    }

    [Test]
    public async Task Wheel_ZeroOrNonFiniteDelta_IsIgnored()
    {
        var r = new Rig();
        r.Wheel(200, 150, 0, 0);
        r.Wheel(200, 150, double.NaN, 0);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    // --- Batch contract -----------------------------------------------------------

    [Test]
    public async Task Process_WholeGestureInOneBatch_IsHandledInOrder()
    {
        var r = new Rig();
        double[] batch =
        [
            0, 7, 120, 80, 0, 1500, 1, 1,
            1, 7, 124, 83, 0, 1516, 1, 1,
            2, 7, 124, 83, 0, 1550, 0, 1,
        ];
        r.G.Process(batch);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.Tap], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Process_UnknownPointer_IsIgnored()
    {
        var r = new Rig();
        r.Move(42, 10, 10, 0);
        r.Up(42, 10, 10, 10);
        await Assert.That(r.Events.Count).IsEqualTo(0);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    // --- Malformed input -------------------------------------------------------

    [Test]
    public async Task Process_MalformedRecords_AreSkippedAndTheRestApplies()
    {
        var r = new Rig();
        double[] batch =
        [
            0, 7, 120, 80, 0, 1500, 1, 1,                 // down
            double.NaN, 7, 120, 80, 0, 1510, 1, 1,        // NaN type
            9, 7, 120, 80, 0, 1511, 1, 1,                 // unknown type
            1.5, 7, 120, 80, 0, 1512, 1, 1,               // fractional type
            1, 7, 120, 80, 0, 1513, 1, 7,                 // unknown kind
            1, 7, double.NaN, 80, 0, 1514, 1, 1,          // NaN position
            1, 7, 120, 80, 0, double.PositiveInfinity, 1, 1, // infinite time
            1, 1e12, 120, 80, 0, 1515, 1, 1,              // id out of int range
            2, 7, 120, 80, 0, 1550, 0, 1,                 // up
        ];
        r.G.Process(batch);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.Tap], CollectionOrdering.Matching);
        await Assert.That(r.G.MalformedRecords).IsEqualTo(7L);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    public async Task Process_IdsAndButtonsAtTheLimitsOfAnInt_AreTaken()
    {
        var r = new Rig();
        double[] batch =
        [
            0, int.MaxValue, 120, 80, 0, 0, int.MaxValue, 0,
            2, int.MaxValue, 120, 80, 0, 50, 0, 0,
            0, int.MinValue, 620, 80, 0, 1000, 1, 1,
            2, int.MinValue, 620, 80, 0, 1050, 0, 1,
        ];
        r.G.Process(batch);
        await Assert.That(r.Events.Select(e => (e.Kind, e.PointerId)))
            .IsEquivalentTo([(GestureKind.Tap, int.MaxValue), (GestureKind.Tap, int.MinValue)], CollectionOrdering.Matching);
        await Assert.That(r.G.MalformedRecords).IsEqualTo(0L);
    }

    [Test]
    public async Task Process_BatchOfTheWrongLength_IsDroppedWholeWithoutThrowing()
    {
        var r = new Rig();
        r.G.Process([0, 7, 120, 80, 0, 1500, 1, 1, 0]); // a press and one number too many
        r.G.Process([0, 7, 120, 80, 0, 1500, 1]);       // one too few
        r.G.Process([]);
        await Assert.That(r.G.MalformedRecords).IsEqualTo(2L);
        await Assert.That(r.Events.Count).IsEqualTo(0);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    // --- Lost pointers -----------------------------------------------------------

    [Test]
    public async Task ProcessBeforeTick_LiftJustBeforeTheDeadline_IsATap()
    {
        // The lift happened at 695 ms but reaches C# in the frame at 705 ms.
        // Process first, as each frame does: a tap. Tick first: the 700 ms
        // deadline fires and the helm's tap opens the context menu.
        var right = new Rig();
        right.Down(1, 400, 300, 0);
        for (double t = 16; t < 700; t += 16) right.G.Tick(t);
        right.Up(1, 400, 300, 695);
        right.G.Tick(705);
        await Assert.That(right.Kinds).IsEquivalentTo([GestureKind.Tap], CollectionOrdering.Matching);

        var wrong = new Rig();
        wrong.Down(1, 400, 300, 0);
        for (double t = 16; t < 700; t += 16) wrong.G.Tick(t);
        wrong.G.Tick(705);
        wrong.Up(1, 400, 300, 695);
        await Assert.That(wrong.Kinds).IsEquivalentTo([GestureKind.LongPress], CollectionOrdering.Matching);
    }

    [Test]
    public async Task CancelAll_DuringPan_EndsTheInteractionWithoutCoast()
    {
        var r = new Rig();
        r.Down(1, 500, 400, 0);
        for (int i = 1; i <= 10; i++) r.Move(1, 500 + 10 * i, 400, 10 * i);
        var center = r.Cam.Center;
        r.G.CancelAll(100);
        for (double t = 116; t < 500; t += 16) r.G.Tick(t);
        await Assert.That(r.Cam.Center).IsEqualTo(center);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.InteractionStart, GestureKind.InteractionEnd], CollectionOrdering.Matching);
        await Assert.That(r.G.IsIdle).IsTrue();
        // The recognizer is usable again: a fresh tap is a tap.
        r.Down(2, 300, 300, 600);
        r.Up(2, 300, 300, 650);
        await Assert.That(r.Kinds[^1]).IsEqualTo(GestureKind.Tap);
    }

    [Test]
    public async Task CancelAll_DuringPinch_SnapsAndDropsPendingWheel()
    {
        var r = new Rig();
        Pinch(r, new ScreenPoint(400, 300), 50, 50 * Math.Pow(2, 0.3), 0);
        r.Wheel(200, 150, -100, 150);
        r.G.CancelAll(160);
        r.G.Tick(300);
        await Assert.That(r.Cam.Zoom).IsEqualTo(10.5);
        await Assert.That(r.G.IsIdle).IsTrue();
        await Assert.That(r.Kinds[^1]).IsEqualTo(GestureKind.InteractionEnd);
    }

    [Test]
    [Arguments(PointerKind.Touch, 0)]
    [Arguments(PointerKind.Pen, 0)]
    [Arguments(PointerKind.Mouse, 2)] // right button still down, primary up
    public async Task Move_WithTheContactGone_CountsAsTheLift(PointerKind kind, int buttons)
    {
        var r = new Rig();
        r.Down(1, 400, 300, 0, kind);
        r.Move(1, 401, 300, 50, kind, buttons);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.Tap], CollectionOrdering.Matching);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    public async Task Move_MouseDragWithButtonReleased_EndsThePan()
    {
        var r = new Rig();
        r.Down(1, 400, 300, 0, PointerKind.Mouse);
        r.Move(1, 450, 300, 20, PointerKind.Mouse);
        r.Move(1, 460, 300, 400, PointerKind.Mouse, buttons: 0);
        await Assert.That(r.G.IsIdle).IsTrue();
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.InteractionStart, GestureKind.InteractionEnd], CollectionOrdering.Matching);
    }

    [Test]
    public async Task TouchDown_AfterALongPressWhoseLiftWasLost_StartsFresh()
    {
        var r = new Rig();
        r.Down(1, 400, 300, 0);
        r.G.Tick(700);
        // Pointer 1's lift never arrives; the next touch is a normal tap.
        r.Down(2, 200, 200, 2000);
        r.Up(2, 200, 200, 2050);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.LongPress, GestureKind.Tap], CollectionOrdering.Matching);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    public async Task TouchDown_AfterAPinchFingerWasLost_StartsFreshOnceItIsStale()
    {
        var r = new Rig();
        Pinch(r, new ScreenPoint(400, 300), 50, 100, 0);
        r.Up(1, 0, 0, 200);
        // Finger 2's lift is lost; a touch long after is a tap, not a pinch
        // with a ghost.
        double t = 200 + GestureRecognizer.StalePointerMs + 1;
        r.Down(3, 300, 300, t);
        r.Up(3, 300, 300, t + 50);
        await Assert.That(r.Kinds[^1]).IsEqualTo(GestureKind.Tap);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    public async Task TouchDown_PinchesWithAFingerSilentExactlyAsLongAsTheLimit()
    {
        var r = new Rig();
        r.Down(1, 300, 300, 0);
        r.Move(1, 320, 300, 10); // panning, so no long-press
        r.Down(2, 520, 300, 10 + GestureRecognizer.StalePointerMs);
        r.Move(2, 720, 300, 20 + GestureRecognizer.StalePointerMs);
        await Assert.That(r.Cam.Zoom).IsGreaterThan(10.0);
    }

    [Test]
    public async Task TouchDown_AfterAPanWhoseLiftWasLost_EndsItAndStartsFresh()
    {
        var r = new Rig();
        r.Down(1, 500, 400, 0);
        r.Move(1, 600, 400, 20);
        double t = 20 + GestureRecognizer.StalePointerMs + 1;
        double zoom = r.Cam.Zoom;
        r.Down(2, 300, 300, t);
        r.Move(2, 302, 300, t + 10);
        r.Up(2, 302, 300, t + 50);
        await Assert.That(r.Cam.Zoom).IsEqualTo(zoom);
        await Assert.That(r.Kinds).IsEquivalentTo(
            [GestureKind.InteractionStart, GestureKind.InteractionEnd, GestureKind.Tap], CollectionOrdering.Matching);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    public async Task Pinch_MouseAndTouch_NeverPinch()
    {
        // A mouse button held while a finger lands (a helm screen with a
        // mouse attached): no pinch, the mouse drag still pans.
        var r = new Rig();
        r.Down(1, 400, 300, 0, PointerKind.Mouse);
        r.Down(2, 500, 300, 10);
        r.Move(2, 700, 300, 20);
        await Assert.That(r.Cam.Zoom).IsEqualTo(10.0);
        var world = r.Cam.ScreenToWorld(new ScreenPoint(400, 300));
        r.Move(1, 450, 300, 30, PointerKind.Mouse);
        await Assert.That(Px(r.Cam.WorldToScreen(world), new ScreenPoint(450, 300))).IsLessThan(1e-6);
        await Assert.That(r.Cam.Zoom).IsEqualTo(10.0);
    }

    // --- Options ---------------------------------------------------------------

    [Test]
    public async Task DoubleTap_ZoomDisabled_StillReportsTheSequenceButKeepsTheZoom()
    {
        var r = new Rig();
        r.G.DoubleTapZoomEnabled = false;
        long v = r.Cam.Version;
        r.Down(1, 300, 200, 0);
        r.Up(1, 300, 200, 60);
        r.Down(1, 300, 200, 200);
        r.Up(1, 300, 200, 260);
        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.Tap, GestureKind.Tap, GestureKind.DoubleTap], CollectionOrdering.Matching);
        await Assert.That(r.Cam.Version).IsEqualTo(v);
    }

    // --- Inertia, follow and the velocity window ----------------------------------

    [Test]
    public async Task Inertia_FollowEngagedDuringCoast_StopsTheCoastAndKeepsFollow()
    {
        var (r, _) = Fling();
        r.G.Tick(130);
        r.Cam.Follow(r.Cam.Center);
        await Assert.That(r.G.IsIdle).IsTrue();
        for (double t = 146; t < 500; t += 16) r.G.Tick(t);
        await Assert.That(r.Cam.IsFollowing).IsTrue();
        await Assert.That(r.Disengaged).IsEqualTo(0);
        await Assert.That(r.Kinds[^1]).IsEqualTo(GestureKind.InteractionEnd);
    }

    [Test]
    public async Task Inertia_FollowArmedDuringCoast_StopsTheCoastAndStaysArmed()
    {
        var (r, _) = Fling();
        r.G.Tick(130);
        r.Cam.ArmFollow();
        for (double t = 146; t < 500; t += 16) r.G.Tick(t);
        await Assert.That(r.Cam.IsFollowArmed).IsTrue();
        await Assert.That(r.Disengaged).IsEqualTo(0);
    }

    [Test]
    public async Task Inertia_FollowEngagedUnderAPanningFinger_LiftsWithoutACoast()
    {
        var r = new Rig();
        r.Down(1, 500, 400, 0);
        for (int i = 1; i <= 10; i++) r.Move(1, 500 + 10 * i, 400, 10 * i);
        r.Cam.Follow(r.Cam.Center);
        r.Up(1, 600, 400, 101);
        await Assert.That(r.G.IsIdle).IsTrue();
        r.G.Tick(300);
        await Assert.That(r.Cam.IsFollowing).IsTrue();
    }

    [Test]
    public async Task CancelMotion_StopsTheCoast()
    {
        var (r, world) = Fling();
        r.G.Tick(130);
        r.G.CancelMotion();
        var at = r.Cam.WorldToScreen(world);
        r.G.Tick(300);
        await Assert.That(r.Cam.WorldToScreen(world)).IsEqualTo(at);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    public async Task Inertia_SlowThenFastFlick_UsesOnlyTheLast50Ms()
    {
        // The fling keeps only the samples within 50 ms of
        // the newest one: 210..240 ms, 60 px in 30 ms = 2000 px/s. Speed
        // 2000 * 0.2 = 400, duration 400 / 680 s, coast 400 * duration / 2.
        var r = new Rig();
        var world = r.Cam.ScreenToWorld(new ScreenPoint(500, 400));
        r.Down(1, 500, 400, 0);
        r.Move(1, 510, 400, 20);
        r.Move(1, 515, 400, 100);
        r.Move(1, 520, 400, 180);
        for (int i = 1; i <= 4; i++) r.Move(1, 520 + 20 * i, 400, 200 + 10 * i);
        r.Up(1, 600, 400, 240);
        for (double t = 256; t < 1200; t += 16) r.G.Tick(t);
        double expected = 400 * (400.0 / 680) / 2;
        await Assert.That(r.Cam.WorldToScreen(world).X).IsEqualTo(600 + expected).Within(1e-6);
    }

    // --- Pinch from the gesture start ------------------------------------------

    [Test]
    public async Task Pinch_BackFromTheZoomClamp_RestoresTheStartZoom()
    {
        var r = new Rig(maxZoom: 11);
        var c = new ScreenPoint(400, 300);
        var world = r.Cam.ScreenToWorld(c);
        r.Down(1, 350, 300, 0);
        r.Down(2, 450, 300, 1);
        r.Move(1, 250, 300, 10);
        r.Move(2, 550, 300, 11); // x3 would be zoom 11.58; clamped to 11
        await Assert.That(r.Cam.Zoom).IsEqualTo(11.0);
        r.Move(1, 350, 300, 20);
        r.Move(2, 450, 300, 21);
        await Assert.That(r.Cam.Zoom).IsEqualTo(10.0).Within(1e-9);
        await Assert.That(Px(r.Cam.WorldToScreen(world), c)).IsLessThan(1e-6);
    }

    // --- Wheel limits ------------------------------------------------------------

    [Test]
    public async Task Wheel_AtMaxZoom_ChangesNothingAndReportsNothing()
    {
        var r = new Rig();
        r.Cam.JumpTo(zoom: r.Cam.MaxZoom);
        r.Cam.Settle();
        long v = r.Cam.Version;
        int bounds = r.BoundsChanges;
        r.Wheel(200, 150, -100, 0);
        r.G.Tick(40);
        await Assert.That(r.Cam.Version).IsEqualTo(v);
        await Assert.That(r.BoundsChanges).IsEqualTo(bounds);
        await Assert.That(r.Events.Count).IsEqualTo(0);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    public async Task DoubleTap_AtMaxZoom_Is_Told_And_Moves_Nothing()
    {
        var r = new Rig();
        r.Cam.JumpTo(zoom: r.Cam.MaxZoom);
        long v = r.Cam.Version;

        r.Down(1, 300, 200, 0);
        r.Up(1, 300, 200, 60);
        r.Down(1, 300, 200, 200);
        r.Up(1, 300, 200, 260);

        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.Tap, GestureKind.Tap, GestureKind.DoubleTap], CollectionOrdering.Matching);
        await Assert.That(r.Cam.Version).IsEqualTo(v);
    }

    [Test]
    public async Task A_Drag_Moves_The_Camera_Also_With_Nobody_Listening()
    {
        var cam = new MapCamera(W, H);
        cam.JumpTo(new WorldPoint(0.5, 0.3), 10);
        var under = cam.ScreenToWorld(new ScreenPoint(300, 200));
        var g = new GestureRecognizer(cam);

        g.Process([(double)PointerEventType.Down, 1, 300, 200, 0, 0, 1, (double)PointerKind.Touch]);
        g.Process([(double)PointerEventType.Move, 1, 360, 200, 0, 20, 1, (double)PointerKind.Touch]);

        await Assert.That(Px(cam.WorldToScreen(under), new ScreenPoint(360, 200))).IsLessThan(1e-6);
    }

    // --- Every gesture in turn --------------------------------------------------

    [Test]
    public async Task EveryGestureInTurn_ReportsItself_AndLeavesTheRecognizerIdle()
    {
        // Pan with a coast, pinch, wheel, double-tap, long-press, a captured
        // drag and a right-click, one after the other on one recognizer.
        var cam = new MapCamera(W, H, maxZoom: 24);
        var start = Projection.ToWorld(54.3233, 10.1394);
        cam.JumpTo(start, 10, 30);
        var g = new GestureRecognizer(cam);
        var counts = new int[Enum.GetValues<GestureKind>().Length];
        bool captureNext = false;
        g.Recognized += e =>
        {
            counts[(int)e.Kind]++;
            if (e.Kind == GestureKind.Press && captureNext) captureNext = !g.TryCapture(e.PointerId);
        };
        var rec = new double[PointerBatch.Stride];
        double now = 0;

        void Send(PointerEventType type, int id, double x, double y, int buttons,
            PointerKind kind = PointerKind.Touch, double wheelDelta = 0)
        {
            rec[PointerBatch.Type] = (double)type;
            rec[PointerBatch.PointerId] = id;
            rec[PointerBatch.X] = x;
            rec[PointerBatch.Y] = y;
            rec[PointerBatch.WheelDelta] = wheelDelta;
            rec[PointerBatch.Time] = now;
            rec[PointerBatch.Buttons] = buttons;
            rec[PointerBatch.Kind] = (double)kind;
            g.Process(rec);
        }
        void Frames(double ms)
        {
            for (double end = now + ms; now < end; now += 16) g.Tick(now);
        }
        // Pan and coast.
        Send(PointerEventType.Down, 1, 500, 400, 1);
        for (int i = 1; i <= 30; i++) { now += 10; Send(PointerEventType.Move, 1, 500 + 10 * i, 400, 1); }
        Send(PointerEventType.Up, 1, 800, 400, 0);
        Frames(1200);
        // Pinch out and back.
        Send(PointerEventType.Down, 1, 450, 400, 1);
        Send(PointerEventType.Down, 2, 550, 400, 1);
        for (int i = 1; i <= 20; i++)
        {
            now += 10;
            double spread = 50 + 5 * (i <= 10 ? i : 20 - i);
            Send(PointerEventType.Move, 1, 500 - spread, 400, 1);
            Send(PointerEventType.Move, 2, 500 + spread, 400, 1);
            g.Tick(now);
        }
        Send(PointerEventType.Up, 1, 450, 400, 0);
        Send(PointerEventType.Up, 2, 550, 400, 0);
        Frames(600);
        // Wheel: one notch in, settled after the debounce.
        Send(PointerEventType.Wheel, 0, 500, 400, 0, PointerKind.Mouse, wheelDelta: -100);
        Frames(600);
        // Double-tap.
        Send(PointerEventType.Down, 1, 300, 200, 1);
        now += 50;
        Send(PointerEventType.Up, 1, 300, 200, 0);
        now += 100;
        Send(PointerEventType.Down, 1, 305, 202, 1);
        now += 50;
        Send(PointerEventType.Up, 1, 305, 202, 0);
        Frames(600);
        // Long-press.
        Send(PointerEventType.Down, 1, 400, 300, 1);
        Frames(800);
        Send(PointerEventType.Up, 1, 400, 300, 0);
        Frames(400);
        // A captured drag.
        captureNext = true;
        Send(PointerEventType.Down, 7, 200, 200, 1);
        for (int i = 1; i <= 10; i++) { now += 10; Send(PointerEventType.Move, 7, 200 + 5 * i, 200, 1); }
        Send(PointerEventType.Up, 7, 250, 200, 0);
        Frames(100);
        // A right-click.
        Send(PointerEventType.Down, 3, 100, 100, 2, PointerKind.Mouse);
        Send(PointerEventType.Up, 3, 100, 100, 0, PointerKind.Mouse);
        Frames(100);
        await Assert.That(counts[(int)GestureKind.DoubleTap]).IsEqualTo(1);
        await Assert.That(counts[(int)GestureKind.LongPress]).IsEqualTo(1);
        // Pan, pinch, wheel and double-tap zoom each start and end an interaction.
        await Assert.That(counts[(int)GestureKind.InteractionStart]).IsEqualTo(4);
        await Assert.That(counts[(int)GestureKind.InteractionEnd]).IsEqualTo(4);
        // The drag is the camera's business no more: no interaction of its own.
        await Assert.That(counts[(int)GestureKind.DragStart]).IsEqualTo(1);
        // The first 5 px are inside the slop, the 10 px move starts the drag.
        await Assert.That(counts[(int)GestureKind.DragMove]).IsEqualTo(8);
        await Assert.That(counts[(int)GestureKind.DragEnd]).IsEqualTo(1);
        await Assert.That(counts[(int)GestureKind.ContextClick]).IsEqualTo(1);
        await Assert.That(g.IsIdle).IsTrue();
        await Assert.That(g.IsCaptured).IsFalse();
    }

    // --- Press, capture and drag -------------------------------------------------

    [Test]
    public async Task Press_Announces_Every_Primary_Down_With_Its_Pointer()
    {
        var r = new Rig();
        r.Down(4, 100, 120, 0);
        r.Up(4, 100, 120, 40);
        r.Down(9, 300, 300, 1000, PointerKind.Mouse);
        r.Down(5, 310, 310, 1010); // a second pointer is no press
        r.Up(9, 300, 300, 1100, PointerKind.Mouse);

        var presses = r.All.Where(e => e.Kind == GestureKind.Press).ToList();
        await Assert.That(presses).IsEquivalentTo(
            [
                new GestureEvent(GestureKind.Press, new ScreenPoint(100, 120), 0, PointerKind.Touch, 4),
                new GestureEvent(GestureKind.Press, new ScreenPoint(300, 300), 1000, PointerKind.Mouse, 9),
            ], CollectionOrdering.Matching);
    }

    // A rig whose first press is captured by a "layer".
    private static Rig Capturing(out Func<bool> captured)
    {
        var r = new Rig();
        bool took = false;
        r.G.Recognized += e =>
        {
            if (e.Kind == GestureKind.Press && !took) took = r.G.TryCapture(e.PointerId);
        };
        captured = () => took;
        return r;
    }

    [Test]
    public async Task Capture_Drags_Instead_Of_Panning_And_Ends_On_The_Lift()
    {
        var r = Capturing(out var captured);
        long v = r.Cam.Version;
        r.Down(1, 200, 200, 0);
        await Assert.That(captured()).IsTrue();
        await Assert.That(r.G.IsCaptured).IsTrue();
        r.Move(1, 205, 203, 10);   // inside the slop: nothing yet
        r.Move(1, 230, 200, 20);   // past it: the drag starts
        r.Move(1, 260, 210, 30);
        r.G.Tick(900);             // still: no long-press for a captured pointer
        r.Up(1, 262, 211, 1000);

        await Assert.That(r.Events.Select(e => (e.Kind, e.Position))).IsEquivalentTo(
            [
                (GestureKind.DragStart, new ScreenPoint(230, 200)),
                (GestureKind.DragMove, new ScreenPoint(260, 210)),
                (GestureKind.DragEnd, new ScreenPoint(262, 211)),
            ], CollectionOrdering.Matching);
        await Assert.That(r.Events.All(e => e.PointerId == 1)).IsTrue();
        await Assert.That(r.Events[^1].Cancelled).IsFalse();
        await Assert.That(r.Cam.Version).IsEqualTo(v);
        await Assert.That(r.G.IsCaptured).IsFalse();
        await Assert.That(r.G.IsIdle).IsTrue();
        // The lift released it: the next press pans again.
        r.Down(2, 200, 200, 2000);
        r.Move(2, 260, 200, 2020);
        r.Up(2, 260, 200, 2030);
        await Assert.That(r.Cam.Version).IsNotEqualTo(v);
    }

    [Test]
    public async Task Capture_Released_Inside_The_Slop_Is_A_Tap()
    {
        var r = Capturing(out _);
        r.Down(1, 200, 200, 0);
        r.Move(1, 205, 204, 20);
        r.Up(1, 205, 204, 60);

        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.Tap], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Capture_Mouse_Drags_After_Three_Pixels()
    {
        var r = Capturing(out _);
        r.Down(1, 200, 200, 0, PointerKind.Mouse);
        r.Move(1, 203, 200, 10, PointerKind.Mouse);
        r.Move(1, 204, 200, 20, PointerKind.Mouse);
        r.Up(1, 204, 200, 30, PointerKind.Mouse);

        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.DragStart, GestureKind.DragEnd], CollectionOrdering.Matching);
        await Assert.That(r.Events[0].Position).IsEqualTo(new ScreenPoint(204, 200));
        await Assert.That(r.Events[0].Pointer).IsEqualTo(PointerKind.Mouse);
    }

    [Test]
    public async Task Capture_A_Second_Finger_Does_Not_Pinch_The_Drag()
    {
        var r = Capturing(out _);
        double zoom = r.Cam.Zoom;
        r.Down(1, 200, 200, 0);
        r.Move(1, 230, 200, 10);
        r.Down(2, 400, 400, 20);
        r.Move(2, 600, 600, 30);
        r.Move(1, 240, 200, 40);
        r.Up(2, 600, 600, 50);
        r.Up(1, 240, 200, 60);

        await Assert.That(r.Kinds).IsEquivalentTo(
            [GestureKind.DragStart, GestureKind.DragMove, GestureKind.DragEnd], CollectionOrdering.Matching);
        await Assert.That(r.Cam.Zoom).IsEqualTo(zoom);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Capture_A_Cancel_Ends_The_Drag_As_Cancelled_And_Releases_It(bool cancelAll)
    {
        var r = Capturing(out _);
        r.Down(1, 200, 200, 0);
        r.Move(1, 230, 200, 10);
        if (cancelAll) r.G.CancelAll(20);
        else r.Cancel(1, 231, 200, 20);

        var end = r.Events[^1];
        await Assert.That(end.Kind).IsEqualTo(GestureKind.DragEnd);
        await Assert.That(end.Cancelled).IsTrue();
        await Assert.That(r.G.IsCaptured).IsFalse();
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    public async Task Capture_A_Captured_Press_Cancelled_Before_It_Moved_Ends_As_Cancelled()
    {
        var r = Capturing(out _);
        r.Down(1, 200, 200, 0);
        r.Cancel(1, 201, 200, 20);

        await Assert.That(r.Events).IsEquivalentTo(
            [new GestureEvent(GestureKind.DragEnd, new ScreenPoint(201, 200), 20, PointerKind.Touch, 1, Cancelled: true)],
            CollectionOrdering.Matching);
        await Assert.That(r.G.IsCaptured).IsFalse();
    }

    [Test]
    public async Task Capture_A_Press_That_Caught_The_Coast_Ends_Cancelled_On_The_Lift()
    {
        var (r, _) = Fling();
        r.G.Tick(116);
        r.G.Recognized += e =>
        {
            if (e.Kind == GestureKind.Press) r.G.TryCapture(e.PointerId);
        };
        r.Down(2, 300, 300, 120);
        r.Up(2, 300, 300, 160);

        var end = r.Events.Single(e => e.Kind == GestureKind.DragEnd);
        await Assert.That((end.PointerId, end.Cancelled)).IsEqualTo((2, true));
        await Assert.That(r.Kinds).DoesNotContain(GestureKind.Tap);
    }

    [Test]
    public async Task Capture_Its_Taps_Carry_The_Pointer_And_Its_Double_Tap_Never_Zooms()
    {
        var r = new Rig();
        r.G.Recognized += e =>
        {
            if (e.Kind == GestureKind.Press) r.G.TryCapture(e.PointerId);
        };
        double zoom = r.Cam.Zoom;
        r.Down(3, 300, 200, 0);
        r.Up(3, 300, 200, 60);
        r.Down(4, 302, 201, 200);
        r.Up(4, 302, 201, 260);

        await Assert.That(r.Events.Select(e => (e.Kind, e.PointerId))).IsEquivalentTo(
            [(GestureKind.Tap, 3), (GestureKind.Tap, 4), (GestureKind.DoubleTap, 4)], CollectionOrdering.Matching);
        await Assert.That(r.Cam.Zoom).IsEqualTo(zoom);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Drag_End_Handler_That_Throws_Still_Settles_And_Ends_The_Interaction(bool lifted)
    {
        var (r, _) = Fling();
        r.G.Tick(116);
        // A finger catches the coasting chart on something it can drag.
        r.G.Recognized += e =>
        {
            if (e.Kind == GestureKind.Press) r.G.TryCapture(e.PointerId);
            if (e.Kind == GestureKind.DragEnd) throw new InvalidOperationException("drag end");
        };
        r.Down(2, 300, 300, 120);
        r.Move(2, 360, 300, 130);
        await Assert.That(r.Kinds[^1]).IsEqualTo(GestureKind.DragStart);
        await Assert.That(r.Kinds).DoesNotContain(GestureKind.InteractionEnd);
        await Assert.That(r.BoundsChanges).IsEqualTo(0);

        await Assert.That(() =>
        {
            if (lifted) r.Up(2, 360, 300, 140);
            else r.G.CancelAll(140);
        }).Throws<InvalidOperationException>();

        await Assert.That(r.G.IsIdle).IsTrue();
        await Assert.That(r.BoundsChanges).IsEqualTo(1);
        await Assert.That(r.Kinds.Count(k => k == GestureKind.InteractionEnd)).IsEqualTo(1);
    }

    [Test]
    public async Task A_Handler_That_Throws_Costs_No_Record_After_Its_Own()
    {
        var r = new Rig();
        r.G.Recognized += e =>
        {
            if (e.Kind == GestureKind.Press) r.G.TryCapture(e.PointerId);
            if (e.Kind is GestureKind.DragMove or GestureKind.DragEnd) throw new InvalidOperationException($"{e.Kind}");
        };
        r.Down(1, 300, 300, 0);
        r.Move(1, 360, 300, 10);

        // The move and the lift of one frame, both failing: the first is told.
        await Assert.That(() => r.G.Process(
        [
            (double)PointerEventType.Move, 1, 370, 300, 0, 20, 1, (double)PointerKind.Touch,
            (double)PointerEventType.Up, 1, 370, 300, 0, 30, 0, (double)PointerKind.Touch,
        ])).Throws<InvalidOperationException>().WithMessage(nameof(GestureKind.DragMove));

        await Assert.That(r.G.IsIdle).IsTrue();
        r.Down(2, 100, 100, 40);
        await Assert.That(r.All.Count(e => e.Kind == GestureKind.Press)).IsEqualTo(2);
    }

    [Test]
    public async Task A_Long_Press_Handler_That_Throws_Does_Not_Cost_The_Lift_That_Came_After_It()
    {
        var r = new Rig();
        r.G.Recognized += e => { if (e.Kind == GestureKind.LongPress) throw new InvalidOperationException("menu"); };
        r.Down(1, 300, 300, 0);

        await Assert.That(() => r.Up(1, 300, 300, 900)).Throws<InvalidOperationException>();

        await Assert.That(r.Kinds).IsEquivalentTo([GestureKind.LongPress], CollectionOrdering.Matching);
        await Assert.That(r.G.IsIdle).IsTrue();
    }

    [Test]
    public async Task The_Chart_Stays_Under_The_Finger_After_A_Handler_Of_The_Pan_Start_Threw()
    {
        var r = new Rig();
        var held = r.Cam.ScreenToWorld(new ScreenPoint(300, 300));
        r.G.Recognized += e => { if (e.Kind == GestureKind.InteractionStart) throw new InvalidOperationException("start"); };
        r.Down(1, 300, 300, 0);
        await Assert.That(() => r.Move(1, 320, 300, 10)).Throws<InvalidOperationException>();

        r.Move(1, 340, 310, 20);

        var at = r.Cam.WorldToScreen(held);
        await Assert.That(at.X).IsEqualTo(340).Within(1e-6);
        await Assert.That(at.Y).IsEqualTo(310).Within(1e-6);
    }

    [Test]
    public async Task TryCapture_Only_Takes_The_One_Pointer_Still_Inside_The_Slop()
    {
        var r = new Rig();
        await Assert.That(r.G.TryCapture(1)).IsFalse();     // nothing down
        r.Down(1, 200, 200, 0);
        await Assert.That(r.G.TryCapture(2)).IsFalse();     // another id
        r.Move(1, 260, 200, 20);                            // a pan now
        await Assert.That(r.G.TryCapture(1)).IsFalse();
        r.Up(1, 260, 200, 30);

        r.Down(1, 200, 200, 1000);
        r.Down(2, 300, 300, 1010);                          // a pinch now
        await Assert.That(r.G.TryCapture(1)).IsFalse();
        r.Up(1, 200, 200, 1020);
        r.Up(2, 300, 300, 1020);

        r.Down(3, 200, 200, 2000);
        await Assert.That(r.G.TryCapture(3)).IsTrue();
        await Assert.That(r.G.TryCapture(3)).IsFalse();     // taken already
        r.G.CancelAll(2010);
        await Assert.That(r.G.IsCaptured).IsFalse();
    }

    [Test]
    public async Task Inertia_Of_A_Pointer_Reporting_Faster_Than_The_Samples_Kept_Uses_The_Newest()
    {
        // Moves 0.5 ms apart: 30 slow ones and 63 fast ones after the slow
        // ones' last, 1 px each: 2000 px/s, as in the test above.
        var r = new Rig();
        var world = r.Cam.ScreenToWorld(new ScreenPoint(500, 400));
        r.Down(1, 500, 400, 0);
        double t = 100, x = 510;
        for (int i = 0; i < 30; i++) r.Move(1, x += 0.01, 400, t += 0.5);
        for (int i = 0; i < 63; i++) r.Move(1, x += 1, 400, t += 0.5);
        r.Up(1, x, 400, t);
        for (double tick = t + 16; tick < 1200; tick += 16) r.G.Tick(tick);
        double expected = 400 * (400.0 / 680) / 2;
        await Assert.That(r.Cam.WorldToScreen(world).X).IsEqualTo(x + expected).Within(1e-6);
    }
}
