using OnaPlotter.Engine;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="CameraAnimator"/>: each animation lands exactly on its target
/// over its duration, asks for frames while it runs and none once
/// it ended, settles once; setView's jump rules; zooms pivot on the
/// follow anchor and keep follow while a moved centre breaks it; the turn
/// takes the short way, eases from 10° and snaps below; a press stops a
/// move but not a turn; and under reduced motion everything lands at once.
/// </summary>
public class CameraAnimatorTests
{
    private const double W = 1024, H = 768;

    private sealed class Rig
    {
        public Rig(double bearing = 0)
        {
            Cam = new MapCamera(W, H, maxZoom: 20);
            Cam.JumpTo(Projection.ToWorld(54.3233, 10.1394), 12, bearing);
            Gestures = new GestureRecognizer(Cam);
            A = new CameraAnimator(Cam, Gestures, () => Requests++, () => ReducedMotion);
            Cam.BoundsChanged += _ => Settles++;
            Cam.FollowDisengaged += () => Disengaged++;
            Cam.WorldRebased += _ => Rebased = true;
            Cam.Settle();
            Settles = 0;
        }

        public MapCamera Cam { get; }
        public GestureRecognizer Gestures { get; }
        public CameraAnimator A { get; }
        public bool ReducedMotion { get; set; }
        public int Requests { get; set; }
        public int Settles { get; private set; }
        public int Disengaged { get; private set; }
        public bool Rebased { get; private set; }
        public double T { get; private set; } = 1000;

        /// <summary>Runs frames 16 ms apart while the animator asks for them;
        /// returns how many ran.</summary>
        public int RunToRest(int max = 500)
        {
            int frames = 0;
            while (Requests > 0)
            {
                if (++frames > max) throw new InvalidOperationException("the animation did not end");
                Requests = 0;
                A.Run(T);
                T += 16;
            }
            return frames;
        }

        public void Frame(double stepMs = 16)
        {
            Requests = 0;
            A.Run(T);
            T += stepMs;
        }

        public void Press(int id, double x, double y) =>
            Gestures.Process([(double)PointerEventType.Down, id, x, y, 0, T, 1, (double)PointerKind.Touch]);

        public void Move(int id, double x, double y) =>
            Gestures.Process([(double)PointerEventType.Move, id, x, y, 0, T, 1, (double)PointerKind.Touch]);

        public void Lift(int id, double x, double y) =>
            Gestures.Process([(double)PointerEventType.Up, id, x, y, 0, T, 0, (double)PointerKind.Touch]);
    }

    private static double Px(ScreenPoint a, ScreenPoint b) => (a - b).Length;

    [Test]
    public async Task A_Pan_Started_While_A_Coast_Far_Out_Ends_Does_Not_Cross_Worlds()
    {
        // The chart was flung more than two worlds east: ending the coast
        // moves the camera back by whole worlds, and the pan with it.
        var r = new Rig();
        r.Cam.MoveTo(new WorldPoint(3.4, 0.4), 12);
        r.Press(1, 500, 300);
        for (int x = 480; x >= 400; x -= 20)
        {
            r.Frame();
            r.Move(1, x, 300);
        }
        r.Lift(1, 400, 300);
        await Assert.That(r.Gestures.IsIdle).IsFalse();

        r.A.PanBy(new ScreenPoint(100, 0), MovedBy.Helm);

        await Assert.That(await WidestStepPx(r)).IsLessThan(101);
        await Assert.That(r.Cam.Center.X).IsBetween(0, 1);
    }

    [Test]
    public async Task A_Lift_During_A_Pan_Far_Out_Does_Not_Send_It_Across_Worlds()
    {
        // An arrow key pans under a resting finger; the lift settles the
        // camera, which moves back by whole worlds mid-pan.
        var r = new Rig();
        r.Cam.MoveTo(new WorldPoint(3.4, 0.4), 12);
        r.Press(1, 500, 300);
        for (int x = 480; x >= 400; x -= 20)
        {
            r.Frame();
            r.Move(1, x, 300);
        }
        r.A.PanBy(new ScreenPoint(100, 0), MovedBy.Helm);
        r.Frame();
        r.Frame();
        r.Lift(1, 400, 300);

        await Assert.That(await WidestStepPx(r)).IsLessThan(101);
        await Assert.That(r.Cam.Center.X).IsBetween(0, 1);
    }

    // The widest step of the centre over the rest of the animation, in px,
    // whole worlds (which show the same picture) included.
    private static async Task<double> WidestStepPx(Rig r)
    {
        double widest = 0;
        for (int i = 0; i < 500 && r.Requests > 0; i++)
        {
            var before = r.Cam.Center;
            bool rebased = r.Rebased;
            r.Frame();
            if (rebased == r.Rebased) widest = Math.Max(widest, Math.Abs(r.Cam.Center.X - before.X) * r.Cam.Scale);
        }
        await Assert.That(r.A.IsActive).IsFalse();
        return widest;
    }

    [Test]
    public async Task PanTo_Eases_To_The_Target_In_Time_Then_Stops_Asking_For_Frames()
    {
        var r = new Rig();
        var target = r.Cam.ScreenToWorld(new ScreenPoint(800, 200));

        var from = r.Cam.Center;
        r.A.PanTo(target);
        await Assert.That(r.Requests).IsGreaterThan(0);
        // The clock starts at the first frame, which shows the start.
        r.Frame(CameraAnimator.PanDurationMs / 2);
        await Assert.That(r.Cam.Center).IsEqualTo(from);
        r.Frame();
        // Half way in time is three quarters of the way (power 2).
        double done = (r.Cam.Center.X - from.X) / (target.X - from.X);
        await Assert.That(done).IsEqualTo(0.75).Within(1e-6);
        int frames = r.RunToRest();

        await Assert.That(r.Cam.Center).IsEqualTo(target);
        await Assert.That(r.A.IsActive).IsFalse();
        await Assert.That(r.Settles).IsEqualTo(1);
        await Assert.That(frames).IsLessThanOrEqualTo(10);
        r.Frame();
        await Assert.That(r.Requests).IsEqualTo(0);
        await Assert.That(r.Settles).IsEqualTo(1);
    }

    [Test]
    public async Task SetView_Far_Away_Or_Far_In_Zoom_Jumps()
    {
        var r = new Rig();
        var far = r.Cam.ScreenToWorld(new ScreenPoint(W / 2 + W + 10, H / 2));

        r.A.SetView(far, 12);
        await Assert.That(r.Cam.Center).IsEqualTo(far);
        await Assert.That(r.A.IsMoving).IsFalse();
        r.RunToRest();
        await Assert.That(r.Settles).IsEqualTo(1);

        var near = r.Cam.ScreenToWorld(new ScreenPoint(W / 2 + 100, H / 2));
        r.A.SetView(near, 12 + CameraAnimator.ZoomAnimationThreshold + 0.5);
        await Assert.That(r.Cam.Zoom).IsEqualTo(16.5);
        await Assert.That(r.A.IsMoving).IsFalse();
    }

    [Test]
    [Arguments(310, 0)]
    [Arguments(0, 230)]
    public async Task SetView_With_A_New_Zoom_Judges_The_Point_The_Zoom_Keeps_Not_The_Centre(double dx, double dy)
    {
        // A centre 310 px across or 230 px down, zooming in by 0.5: the point
        // that stays put lies 1 / (1 - 2^-0.5) as far out, past the 1024 by
        // 768 viewport: it jumps. 250 px away zooming in by 1 keeps a point
        // 500 px out: it animates.
        var r = new Rig();
        var target = r.Cam.ScreenToWorld(new ScreenPoint(W / 2 + dx, H / 2 + dy));
        r.A.SetView(target, 12.5);
        await Assert.That(r.A.IsMoving).IsFalse();
        await Assert.That(r.Cam.Center).IsEqualTo(target);

        var near = r.Cam.ScreenToWorld(new ScreenPoint(W / 2 + 250, H / 2));
        r.A.SetView(near, 13);
        await Assert.That(r.A.IsMoving).IsTrue();
    }

    [Test]
    [Arguments(W, 0, true)]
    [Arguments(W + 1, 0, false)]
    [Arguments(0, H, true)]
    [Arguments(0, H + 1, false)]
    public async Task A_Centre_Up_To_A_Viewport_Away_Is_Glided_To(double dx, double dy, bool glides)
    {
        // Binary fractions, so the viewport's edge is exact.
        var r = new Rig();
        r.Cam.JumpTo(new WorldPoint(0.5, 0.5), 12);

        r.A.SetView(new WorldPoint(0.5 + dx / r.Cam.Scale, 0.5 + dy / r.Cam.Scale), 12);

        await Assert.That(r.A.IsMoving).IsEqualTo(glides);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Zoom_Change_Up_To_The_Threshold_Is_Animated(bool aboutAPoint)
    {
        var r = new Rig();
        double zoom = 12 + CameraAnimator.ZoomAnimationThreshold;

        if (aboutAPoint) r.A.ZoomAbout(zoom, r.Cam.ViewportCenter);
        else r.A.SetView(r.Cam.Center, zoom);

        await Assert.That(r.A.IsMoving).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Jump_Ends_The_Running_Move_Or_Coast(bool aboutAPoint)
    {
        var r = new Rig();
        void Jump()
        {
            if (aboutAPoint) r.A.ZoomAbout(18, r.Cam.ViewportCenter);
            else r.A.SetView(r.Cam.ScreenToWorld(new ScreenPoint(W / 2 + 3000, H / 2)), 12);
        }

        r.A.PanBy(new ScreenPoint(0, -100), MovedBy.Helm);
        Jump();
        await Assert.That(r.A.IsMoving).IsFalse();

        r.Press(1, 500, 300);
        for (int x = 480; x >= 400; x -= 20)
        {
            r.Frame();
            r.Move(1, x, 300);
        }
        r.Lift(1, 400, 300);
        await Assert.That(r.Gestures.IsIdle).IsFalse();
        r.Cam.JumpTo(zoom: 12);
        Jump();
        await Assert.That(r.Gestures.IsIdle).IsTrue();
    }

    [Test]
    public async Task A_Move_A_Turn_And_A_Shift_End_With_The_Frame_That_Reaches_Their_Duration()
    {
        var r = new Rig();
        r.Cam.Follow(r.Cam.Center);
        r.A.ZoomAbout(13, r.Cam.ViewportCenter);
        r.A.TurnTo(90);
        r.A.ShiftFollowTo(new ScreenPoint(-200, 100));

        r.Frame(CameraAnimator.ZoomDurationMs);
        r.Frame(CameraAnimator.TurnDurationMs - CameraAnimator.ZoomDurationMs);
        await Assert.That(r.A.IsMoving).IsFalse();
        r.Frame(CameraAnimator.ShiftDurationMs - CameraAnimator.TurnDurationMs);
        await Assert.That(r.A.IsTurning).IsFalse();
        r.Frame();

        await Assert.That(r.A.IsActive).IsFalse();
    }

    [Test]
    public async Task A_Move_That_Replaces_A_Running_One_Moves_At_The_Next_Frame()
    {
        // A held arrow key: a new pan at every repeat, each frame moving on.
        var r = new Rig();
        r.A.PanBy(new ScreenPoint(0, -100), MovedBy.Helm);
        r.Frame();
        r.Frame();
        for (int i = 0; i < 10; i++)
        {
            var before = r.Cam.Center;
            r.A.PanBy(new ScreenPoint(0, -100), MovedBy.Helm);
            r.Frame(33);
            await Assert.That(r.Cam.Center).IsNotEqualTo(before);
        }
        // From rest the first frame is the start.
        r.RunToRest();
        var still = r.Cam.Center;
        r.A.PanBy(new ScreenPoint(0, -100), MovedBy.Helm);
        r.Frame();
        await Assert.That(r.Cam.Center).IsEqualTo(still);
    }

    [Test]
    public async Task SetView_With_A_New_Zoom_Moves_Centre_And_Zoom_As_One_Similarity()
    {
        var r = new Rig();
        var from = r.Cam.Center;
        var target = r.Cam.ScreenToWorld(new ScreenPoint(700, 300));
        // The world point both views show at one screen point stays there.
        double s0 = 1, s1 = Math.Pow(2, 2);
        var fixedWorld = new WorldPoint((target.X - from.X * s0 / s1) / (1 - s0 / s1), (target.Y - from.Y * s0 / s1) / (1 - s0 / s1));
        var fixedScreen = r.Cam.WorldToScreen(fixedWorld);

        r.A.SetView(target, 14);
        r.Frame();
        for (int i = 0; i < 10; i++)
        {
            r.Frame(20);
            await Assert.That(Px(r.Cam.WorldToScreen(fixedWorld), fixedScreen)).IsLessThan(1e-6);
        }
        r.RunToRest();

        await Assert.That(r.Cam.Center).IsEqualTo(target);
        await Assert.That(r.Cam.Zoom).IsEqualTo(14.0);
    }

    [Test]
    public async Task ZoomAbout_While_Following_Pivots_On_The_Anchor_And_Keeps_Follow()
    {
        var r = new Rig(bearing: 40);
        var boat = r.Cam.Center;
        r.Cam.Follow(boat);

        r.A.ZoomAbout(13, new ScreenPoint(100, 100));
        r.RunToRest();

        await Assert.That(r.Cam.Zoom).IsEqualTo(13.0);
        await Assert.That(r.Cam.IsFollowing).IsTrue();
        await Assert.That(Px(r.Cam.WorldToScreen(boat), r.Cam.FollowAnchor)).IsLessThan(1e-6);
        await Assert.That(r.Disengaged).IsEqualTo(0);
        await Assert.That(r.A.TargetZoom).IsEqualTo(13.0);
    }

    [Test]
    public async Task A_Pan_During_A_Zoom_Lands_On_The_Zooms_Target()
    {
        var r = new Rig();
        r.A.ZoomAbout(12.5, r.Cam.ViewportCenter);
        r.Frame();
        r.Frame();
        await Assert.That(r.Cam.Zoom).IsLessThan(12.5);
        var target = r.Cam.ScreenToWorld(new ScreenPoint(700, 300));

        r.A.PanTo(target);
        r.RunToRest();

        await Assert.That(r.Cam.Zoom).IsEqualTo(12.5);
        await Assert.That(r.Cam.Center).IsEqualTo(target);
    }

    [Test]
    public async Task A_Pan_Late_In_A_Zoom_Still_Glides()
    {
        // Little of the zoom is left: only the centre's distance counts.
        var r = new Rig();
        r.A.ZoomAbout(12.5, r.Cam.ViewportCenter);
        for (int i = 0; i < 10; i++) r.Frame();
        await Assert.That(r.Cam.Zoom).IsGreaterThan(12.3);
        await Assert.That(r.Cam.Zoom).IsLessThan(12.5);
        var target = r.Cam.ScreenToWorld(new ScreenPoint(W / 2 + 300, H / 2));

        r.A.PanTo(target);
        await Assert.That(r.A.IsMoving).IsTrue();
        r.RunToRest();

        await Assert.That(r.Cam.Zoom).IsEqualTo(12.5);
        await Assert.That(r.Cam.Center).IsEqualTo(target);
    }

    [Test]
    public async Task PanBy_During_A_Zoom_Lands_On_The_Zooms_Target()
    {
        var r = new Rig();
        r.A.ZoomAbout(12.5, r.Cam.ViewportCenter);
        r.Frame();
        r.Frame();
        await Assert.That(r.Cam.Zoom).IsLessThan(12.5);
        var target = r.Cam.ScreenToWorld(new ScreenPoint(W / 2, H / 2 - 100));

        r.A.PanBy(new ScreenPoint(0, -100), MovedBy.Helm);
        await Assert.That(r.A.IsMoving).IsTrue();
        r.RunToRest();

        await Assert.That(r.Cam.Zoom).IsEqualTo(12.5);
        await Assert.That(Px(r.Cam.WorldToScreen(target), r.Cam.ViewportCenter)).IsLessThan(1e-6);
    }

    [Test]
    [Arguments(25)]
    [Arguments(33)]
    [Arguments(50)]
    public async Task An_Arrow_Key_Held_Through_A_Zoom_Keeps_Moving_And_Lands_On_Its_Target(double repeatMs)
    {
        var r = new Rig();
        r.A.ZoomAbout(12.5, r.Cam.ViewportCenter);
        r.Frame();
        r.Frame();
        double least = double.MaxValue, most = 0, first = 0, last = 0;
        for (int i = 0; i < 300; i++)
        {
            var before = r.Cam.Center;
            r.A.PanBy(new ScreenPoint(0, -100), MovedBy.Helm);
            r.Frame(repeatMs);
            double moved = Px(r.Cam.WorldToScreen(before), r.Cam.ViewportCenter);
            least = Math.Min(least, moved);
            most = Math.Max(most, moved);
            if (i == 200) first = moved;
            last = moved;
        }
        // The zoom's ease starts faster than the pan's, but nothing jerks
        // and nothing stalls.
        await Assert.That(least).IsGreaterThan(5.0);
        await Assert.That(most).IsLessThan(2.5 * least);
        await Assert.That(last).IsEqualTo(first).Within(0.01);

        r.RunToRest();
        await Assert.That(r.Cam.Zoom).IsEqualTo(12.5);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Zoom_Back_Before_The_First_Step_Stops_A_Move_To_Another_Zoom(bool fly)
    {
        var r = new Rig();
        var target = r.Cam.ScreenToWorld(new ScreenPoint(W / 2, H / 2 - 100));
        if (fly) r.A.FlyTo(target, 12.5, 1000);
        else r.A.SetView(target, 12.5);
        await Assert.That(r.A.IsMoving).IsTrue();

        r.A.ZoomAbout(12, r.Cam.ViewportCenter);
        await Assert.That(r.A.IsMoving).IsFalse();
        r.RunToRest();

        await Assert.That(r.Cam.Zoom).IsEqualTo(12.0);
    }

    [Test]
    public async Task A_Zoom_Stopped_Midway_Settles_Where_It_Is()
    {
        var r = new Rig();
        r.A.ZoomAbout(12.5, r.Cam.ViewportCenter);
        r.Frame();
        r.Frame(100);
        double zoom = r.Cam.Zoom;

        r.A.ZoomAbout(zoom, r.Cam.ViewportCenter);
        r.RunToRest();

        await Assert.That((r.Cam.Zoom, r.Settles)).IsEqualTo((zoom, 1));
    }

    [Test]
    public async Task A_Zoom_To_The_Zoom_Of_A_Running_Pan_Leaves_It_Running()
    {
        var r = new Rig();
        var target = r.Cam.ScreenToWorld(new ScreenPoint(W / 2, H / 2 - 100));
        r.A.PanTo(target);

        r.A.ZoomAbout(12, r.Cam.ViewportCenter);
        r.RunToRest();

        await Assert.That(r.Cam.Center).IsEqualTo(target);
    }

    [Test]
    public async Task A_Pan_During_A_Pinch_Leaves_The_Zoom_To_The_Fingers()
    {
        var r = new Rig();
        r.A.PanBy(new ScreenPoint(0, -100), MovedBy.Helm);
        r.Frame();
        r.Frame();
        // What a pinch does between two frames.
        r.Cam.ZoomAround(r.Cam.ViewportCenter, 12.7);
        r.Frame();
        await Assert.That(r.Cam.Zoom).IsEqualTo(12.7);

        r.A.PanBy(new ScreenPoint(0, -100), MovedBy.Helm);
        r.RunToRest();
        await Assert.That(r.Cam.Zoom).IsEqualTo(12.7);
    }

    [Test]
    public async Task ZoomAbout_Reports_Its_Target_While_It_Runs()
    {
        var r = new Rig();
        r.A.ZoomAbout(12.5, r.Cam.ViewportCenter);
        r.Frame();
        r.Frame();

        await Assert.That(r.A.TargetZoom).IsEqualTo(12.5);
        await Assert.That(r.Cam.Zoom).IsGreaterThan(12.0);
        await Assert.That(r.Cam.Zoom).IsLessThan(12.5);
    }

    [Test]
    public async Task A_Moved_Centre_While_Following_Breaks_Follow_Once()
    {
        var r = new Rig();
        r.Cam.Follow(r.Cam.Center);

        r.A.PanTo(r.Cam.ScreenToWorld(new ScreenPoint(700, 300)));
        r.RunToRest();

        await Assert.That(r.Cam.IsFollowing).IsFalse();
        await Assert.That(r.Disengaged).IsEqualTo(1);
    }

    [Test]
    public async Task FlyTo_Zooms_Out_On_The_Way_To_A_Far_Target_And_Lands_On_It()
    {
        var r = new Rig();
        var target = Projection.ToWorld(54.5, 11.5);

        r.A.FlyTo(target, 14, 600);
        double lowest = r.Cam.Zoom;
        int frames = 0;
        while (r.Requests > 0)
        {
            r.Frame();
            lowest = Math.Min(lowest, r.Cam.Zoom);
            frames++;
        }

        await Assert.That(r.Cam.Center).IsEqualTo(target);
        await Assert.That(r.Cam.Zoom).IsEqualTo(14.0);
        await Assert.That(lowest).IsLessThan(11.0);
        await Assert.That(frames).IsGreaterThanOrEqualTo((int)(600 / 16));
        await Assert.That(frames).IsLessThan((int)(600 / 16) + 4);
        await Assert.That(r.Settles).IsEqualTo(1);
    }

    [Test]
    public async Task A_Flight_Runs_Smoothly_With_Both_Places_One_View_Apart_At_Its_Highest()
    {
        // Van Wijk and Nuij's path: far apart, the flight climbs until start
        // and destination are about one view apart, and nothing jumps.
        var r = new Rig();
        var start = r.Cam.Center;
        var target = new WorldPoint(start.X + 0.03, start.Y + 0.04);
        r.A.FlyTo(target, 12, 2000);
        r.Frame();

        double apart = 0, zoomStep = 0, step = 0, lowest = 12;
        while (r.Requests > 0)
        {
            var (before, zoom) = (r.Cam.Center, r.Cam.Zoom);
            r.Frame(4);
            zoomStep = Math.Max(zoomStep, Math.Abs(r.Cam.Zoom - zoom));
            step = Math.Max(step, Px(r.Cam.WorldToScreen(before), r.Cam.ViewportCenter));
            if (r.Cam.Zoom < lowest)
            {
                lowest = r.Cam.Zoom;
                apart = Px(r.Cam.WorldToScreen(start), r.Cam.WorldToScreen(target));
            }
        }

        await Assert.That(apart).IsBetween(0.9 * W, 1.05 * W);
        await Assert.That(zoomStep).IsLessThan(0.25);
        await Assert.That(step).IsLessThan(W / 40);
        await Assert.That((r.Cam.Center, r.Cam.Zoom)).IsEqualTo((target, 12.0));
    }

    [Test]
    [Arguments(9)]
    [Arguments(15)]
    public async Task A_Flight_To_Another_Zoom_Ends_Without_A_Jump(double zoom)
    {
        var r = new Rig();
        var target = new WorldPoint(r.Cam.Center.X + 0.01, r.Cam.Center.Y + 0.01);
        r.A.FlyTo(target, zoom, 2000);
        r.Frame();

        double zoomStep = 0, step = 0;
        while (r.Requests > 0)
        {
            var (before, from) = (r.Cam.Center, r.Cam.Zoom);
            r.Frame(4);
            zoomStep = Math.Max(zoomStep, Math.Abs(r.Cam.Zoom - from));
            step = Math.Max(step, Px(r.Cam.WorldToScreen(before), r.Cam.ViewportCenter));
        }

        await Assert.That(zoomStep).IsLessThan(0.25);
        await Assert.That(step).IsLessThan(W / 20);
        await Assert.That((r.Cam.Center, r.Cam.Zoom)).IsEqualTo((target, zoom));
    }

    [Test]
    public async Task FlyTo_Here_Only_Zooms()
    {
        var r = new Rig();
        var here = r.Cam.Center;

        r.A.FlyTo(here, 13, 600);
        r.RunToRest();

        await Assert.That(r.Cam.Center).IsEqualTo(here);
        await Assert.That(r.Cam.Zoom).IsEqualTo(13.0);
    }

    [Test]
    public async Task TurnTo_Eases_Large_Turns_The_Short_Way_Across_North()
    {
        var r = new Rig(bearing: 350);

        r.A.TurnTo(30);
        r.Frame(CameraAnimator.TurnDurationMs / 2);
        double seen = r.Cam.BearingDeg;
        r.Frame();
        // Between 350 and 30 through north, never round by 180.
        double mid = r.Cam.BearingDeg;
        await Assert.That(mid < 30 || mid > 350).IsTrue();
        await Assert.That(seen).IsEqualTo(350.0);
        r.RunToRest();

        await Assert.That(r.Cam.BearingDeg).IsEqualTo(30.0).Within(1e-9);
        await Assert.That(r.A.IsTurning).IsFalse();
        await Assert.That(r.Settles).IsEqualTo(1);
    }

    [Test]
    public async Task TurnTo_A_Small_Step_Snaps_And_During_A_Turn_Moves_Its_End()
    {
        var r = new Rig();
        r.A.TurnTo(4);
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(4.0).Within(1e-9);
        await Assert.That(r.A.IsTurning).IsFalse();

        r.A.TurnTo(90);
        r.Frame();
        r.Frame(100);
        r.A.TurnTo(93); // a 3 degree step mid-turn: it ends there, smoothly
        await Assert.That(r.A.IsTurning).IsTrue();
        r.RunToRest();
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(93.0).Within(1e-9);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Turn_Of_The_Smooth_Step_Is_Eased_Unless_Motion_Is_Reduced(bool reduced)
    {
        var r = new Rig { ReducedMotion = reduced };

        r.A.TurnTo(CameraAnimator.SmoothTurnMinDeg);

        await Assert.That(r.A.IsTurning).IsEqualTo(!reduced);
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(reduced ? CameraAnimator.SmoothTurnMinDeg : 0.0);
    }

    [Test]
    public async Task A_Small_Step_Over_The_Half_Turn_Keeps_Turning_The_Same_Way()
    {
        var r = new Rig();
        r.A.TurnTo(175);
        r.Frame();
        r.Frame(100);

        r.A.TurnTo(183);
        double last = r.Cam.BearingDeg;
        while (r.Requests > 0)
        {
            r.Frame();
            await Assert.That(r.Cam.BearingDeg).IsGreaterThanOrEqualTo(last);
            last = r.Cam.BearingDeg;
        }

        await Assert.That(last).IsEqualTo(183.0).Within(1e-9);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Camera_Placed_By_A_Program_Is_Left_To_It(bool bearing)
    {
        var r = new Rig();
        r.A.PanTo(r.Cam.ScreenToWorld(new ScreenPoint(900, 200)));
        r.A.TurnTo(60);
        r.Frame();
        r.Frame(100);

        r.A.Release(bearing);
        await Assert.That((r.A.IsMoving, r.A.IsTurning)).IsEqualTo((false, !bearing));
        if (!bearing) return;
        r.RunToRest();
        // The settle is the program's.
        await Assert.That(r.Settles).IsEqualTo(0);
        // The next turn is measured from the bearing placed: 4 degrees snap.
        r.Cam.SetBearing(56);
        r.A.TurnTo(60);
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(60.0).Within(1e-9);
    }

    [Test]
    public async Task A_Press_Stops_The_Move_Where_It_Is_But_Not_The_Turn_And_Settles_After_The_Lift()
    {
        var r = new Rig();
        r.A.PanTo(r.Cam.ScreenToWorld(new ScreenPoint(900, 200)));
        r.A.TurnTo(60);
        r.Frame();
        r.Frame(60);

        r.Press(1, 500, 500);
        var stopped = r.Cam.Center;
        await Assert.That(r.A.IsMoving).IsFalse();
        await Assert.That(r.A.IsTurning).IsTrue();
        r.Frame(200);
        r.Frame(400);
        await Assert.That(r.Cam.Center).IsEqualTo(stopped);
        await Assert.That(r.Settles).IsEqualTo(0); // a finger is still down
        r.Lift(1, 500, 500);
        r.Requests = 1;
        r.RunToRest();

        await Assert.That(r.Settles).IsEqualTo(1);
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(60.0).Within(1e-9);
    }

    [Test]
    public async Task Follow_Engaging_Stops_The_Move()
    {
        var r = new Rig();
        r.A.PanTo(r.Cam.ScreenToWorld(new ScreenPoint(900, 200)));
        r.Frame();

        r.Cam.Follow(r.Cam.Center);

        await Assert.That(r.A.IsMoving).IsFalse();
    }

    // The helm zooms, and the fix that starts the follow comes meanwhile.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Zoom_Goes_On_About_The_Boat_When_Follow_Engages(bool hasBegun)
    {
        var r = new Rig();
        r.Cam.ArmFollow();
        var boat = r.Cam.ScreenToWorld(new ScreenPoint(900, 200));
        r.A.ZoomAbout(13, r.Cam.ViewportCenter);
        if (hasBegun) r.Frame();

        r.Cam.Follow(boat);
        r.RunToRest();

        await Assert.That(r.Cam.Zoom).IsEqualTo(13.0);
        await Assert.That(r.Cam.IsFollowing).IsTrue();
        await Assert.That(Px(r.Cam.WorldToScreen(boat), r.Cam.FollowAnchor)).IsLessThan(1e-6);
    }

    [Test]
    public async Task The_Follow_Anchor_Shifts_With_The_Boat_And_Settles_Once()
    {
        var r = new Rig();
        var boat = r.Cam.Center;
        r.Cam.Follow(boat);
        var to = new ScreenPoint(-200, 100);

        r.A.ShiftFollowTo(to);
        r.Frame();
        await Assert.That(r.Cam.FollowOffset).IsEqualTo(default(ScreenPoint));
        for (int i = 0; i < 20; i++) r.Frame();
        await Assert.That(r.Cam.FollowOffset.Length).IsBetween(1, to.Length - 1);
        await Assert.That(r.A.TargetFollowOffset).IsEqualTo(to);
        r.RunToRest();

        await Assert.That(r.Cam.FollowOffset).IsEqualTo(to);
        await Assert.That(Px(r.Cam.WorldToScreen(boat), r.Cam.ViewportCenter + to)).IsLessThan(1e-6);
        await Assert.That((r.Settles, r.Disengaged)).IsEqualTo((1, 0));
    }

    [Test]
    public async Task A_Run_Of_New_Offsets_Is_One_Shift_Without_A_Jump()
    {
        var r = new Rig();
        r.Cam.Follow(r.Cam.Center);
        r.A.ShiftFollowTo(new ScreenPoint(-200, 100));
        double furthest = 0;
        int frames = 0;
        for (; r.A.IsActive; frames++)
        {
            // The cards settle for the first 300 ms, one after the other.
            if (frames is > 0 and < 20) r.A.ShiftFollowTo(new ScreenPoint(-200, 100 + frames));
            var before = r.Cam.FollowOffset;
            r.Frame();
            furthest = Math.Max(furthest, Px(before, r.Cam.FollowOffset));
        }
        await Assert.That(r.Cam.FollowOffset).IsEqualTo(new ScreenPoint(-200, 119));
        await Assert.That(furthest).IsLessThan(8.0);
        await Assert.That(frames).IsLessThanOrEqualTo((int)(CameraAnimator.ShiftDurationMs / 16) + 3);
    }

    [Test]
    public async Task A_New_Offset_Late_In_A_Shift_Starts_From_Where_The_Boat_Is()
    {
        var r = new Rig();
        r.Cam.Follow(r.Cam.Center);
        r.A.ShiftFollowTo(new ScreenPoint(-200, 100));
        // Past half way.
        r.Frame(700);
        r.Frame(0);
        var at = r.Cam.FollowOffset;

        r.A.ShiftFollowTo(new ScreenPoint(100, -100));
        r.Frame();
        await Assert.That(r.Cam.FollowOffset).IsEqualTo(at);
        r.Frame(100);
        r.Frame();

        await Assert.That(Px(r.Cam.FollowOffset, at)).IsBetween(0.1, 20);
    }

    [Test]
    public async Task A_New_Offset_Early_In_A_Shift_Goes_On_From_Where_The_Boat_Is()
    {
        var r = new Rig();
        r.Cam.Follow(r.Cam.Center);
        r.A.ShiftFollowTo(new ScreenPoint(-200, 100));
        // Half way, to the frame: still early.
        r.Frame(CameraAnimator.ShiftDurationMs / 2);
        r.Frame(0);
        var at = r.Cam.FollowOffset;

        r.A.ShiftFollowTo(new ScreenPoint(150, -120));
        r.Frame(0);
        await Assert.That(Px(r.Cam.FollowOffset, at)).IsLessThan(1e-9);
        r.Frame();
        r.Frame();

        // At the pace it had: it does not start slowly again.
        await Assert.That(Px(r.Cam.FollowOffset, at)).IsGreaterThan(3);
        r.RunToRest();
        await Assert.That(r.Cam.FollowOffset).IsEqualTo(new ScreenPoint(150, -120));
    }

    [Test]
    public async Task A_Shift_After_A_Cancelled_One_Starts_Anew()
    {
        var r = new Rig();
        r.Cam.Follow(r.Cam.Center);
        r.A.ShiftFollowTo(new ScreenPoint(-200, 100));
        r.Frame();
        r.Frame(300);
        r.Frame();
        r.A.CancelShift();
        var at = r.Cam.FollowOffset;

        r.A.ShiftFollowTo(new ScreenPoint(100, -100));
        r.Frame();
        await Assert.That(r.Cam.FollowOffset).IsEqualTo(at);
        r.RunToRest();

        await Assert.That(r.Cam.FollowOffset).IsEqualTo(new ScreenPoint(100, -100));
    }

    [Test]
    [Arguments("press")]
    [Arguments("cancel")]
    [Arguments("pan")]
    public async Task A_Shift_Ends_Where_It_Is(string how)
    {
        var r = new Rig();
        r.Cam.Follow(r.Cam.Center);
        r.A.ShiftFollowTo(new ScreenPoint(-200, 100));
        for (int i = 0; i < 20; i++) r.Frame();

        switch (how)
        {
            case "press": r.Press(1, 300, 300); break;
            case "cancel": r.A.CancelShift(); break;
            default: r.Cam.PanByScreen(30, 0); break;
        }
        var center = r.Cam.Center;
        r.Frame();
        await Assert.That(r.A.IsActive).IsFalse();
        for (int i = 0; i < 100; i++) r.Frame();

        await Assert.That(r.Cam.Center).IsEqualTo(center);
        // Settled once, but for a finger still on the chart.
        await Assert.That(r.Settles).IsEqualTo(how == "press" ? 0 : 1);
        await Assert.That(r.A.TargetFollowOffset).IsEqualTo(r.Cam.FollowOffset);
    }

    [Test]
    public async Task A_Zoom_Of_Many_Levels_About_A_Point_Jumps_And_Keeps_The_Point()
    {
        var r = new Rig();
        var pivot = new ScreenPoint(800, 200);
        var world = r.Cam.ScreenToWorld(pivot);

        r.A.ZoomAbout(12 + CameraAnimator.ZoomAnimationThreshold + 1, pivot);

        await Assert.That(r.Cam.Zoom).IsEqualTo(17.0);
        await Assert.That(Px(r.Cam.WorldToScreen(world), pivot)).IsLessThan(1e-6);
        await Assert.That(r.A.IsMoving).IsFalse();
        r.RunToRest();
        await Assert.That(r.Settles).IsEqualTo(1);
    }

    [Test]
    [Arguments("pan")]
    [Arguments("fit")]
    [Arguments("zoom")]
    [Arguments("fly")]
    [Arguments("turn")]
    [Arguments("shift")]
    public async Task Under_Reduced_Motion_The_Chart_Is_There_At_The_First_Frame(string how)
    {
        var r = new Rig { ReducedMotion = true };
        var start = r.Cam.Center;
        var near = r.Cam.ScreenToWorld(new ScreenPoint(800, 200));
        var far = new WorldPoint(start.X + 0.2, start.Y);
        var offset = new ScreenPoint(-200, 100);
        if (how == "shift") r.Cam.Follow(start);

        switch (how)
        {
            case "pan": r.A.PanTo(near); break;
            case "fit": r.A.SetView(near, 13); break;
            case "zoom": r.A.ZoomAbout(13, r.Cam.ViewportCenter); break;
            case "fly": r.A.FlyTo(far, 14, 600); break;
            case "turn": r.A.TurnTo(90); break;
            default: r.A.ShiftFollowTo(offset); break;
        }
        await Assert.That(r.A.IsActive).IsFalse();
        await Assert.That(r.RunToRest()).IsEqualTo(1);

        var (center, zoom, bearing) = how switch
        {
            "pan" => (near, 12.0, 0.0),
            "fit" => (near, 13.0, 0.0),
            "zoom" => (start, 13.0, 0.0),
            "fly" => (far, 14.0, 0.0),
            "turn" => (start, 12.0, 90.0),
            // The boat is on the anchor's new place, so the chart is not.
            _ => (r.Cam.Center, 12.0, 0.0),
        };
        await Assert.That(Px(r.Cam.WorldToScreen(center), r.Cam.ViewportCenter)).IsLessThan(1e-6);
        await Assert.That((r.Cam.Zoom, r.Cam.BearingDeg)).IsEqualTo((zoom, bearing));
        if (how == "shift")
        {
            await Assert.That(r.Cam.FollowOffset).IsEqualTo(offset);
            await Assert.That(Px(r.Cam.WorldToScreen(start), r.Cam.ViewportCenter + offset)).IsLessThan(1e-6);
        }
        await Assert.That(r.Settles).IsEqualTo(1);
    }

    [Test]
    public async Task Under_Reduced_Motion_A_Zoom_And_A_Turn_Keep_Follow_And_A_Pan_Is_The_Helms()
    {
        var r = new Rig { ReducedMotion = true };
        int helmPans = 0;
        r.Cam.HelmPanned += () => helmPans++;
        r.Cam.Follow(r.Cam.Center);

        r.A.ZoomAbout(13, r.Cam.FollowAnchor);
        r.A.TurnTo(90);
        r.RunToRest();
        await Assert.That((r.Cam.IsFollowing, helmPans)).IsEqualTo((true, 0));

        r.A.PanBy(new ScreenPoint(80, 0), MovedBy.Helm);
        r.RunToRest();
        await Assert.That((r.Cam.IsFollowing, helmPans)).IsEqualTo((false, 1));
    }

    [Test]
    public async Task Reduced_Motion_Switched_On_Lets_What_Runs_End_And_Lands_What_Comes_Next()
    {
        var r = new Rig();
        r.Cam.Follow(r.Cam.Center);
        r.A.TurnTo(90);
        r.A.ShiftFollowTo(new ScreenPoint(-200, 100));
        for (int i = 0; i < 5; i++) r.Frame();

        r.ReducedMotion = true;
        r.Frame();
        await Assert.That(r.A.IsTurning).IsTrue();
        await Assert.That(r.Cam.BearingDeg).IsBetween(1, 89);

        r.A.TurnTo(200);
        r.A.ShiftFollowTo(new ScreenPoint(50, 60));
        await Assert.That(r.A.IsActive).IsFalse();
        r.RunToRest();
        await Assert.That(r.Cam.BearingDeg).IsEqualTo(200.0);
        await Assert.That(r.Cam.FollowOffset).IsEqualTo(new ScreenPoint(50, 60));
    }

    [Test]
    public async Task Under_Reduced_Motion_A_Shift_Without_Follow_Moves_Nothing()
    {
        var r = new Rig { ReducedMotion = true };
        var center = r.Cam.Center;

        r.A.ShiftFollowTo(new ScreenPoint(-200, 100));
        r.RunToRest();

        await Assert.That(r.Cam.Center).IsEqualTo(center);
        await Assert.That(r.Cam.FollowOffset).IsEqualTo(default(ScreenPoint));
    }

    [Test]
    public async Task FlyTo_From_Close_In_To_The_Whole_Sea_Around_Lands_There()
    {
        // The same place, 17 levels further out: too far for the flight's
        // path to be computed.
        var r = new Rig();
        r.Cam.JumpTo(zoom: 20);
        r.Cam.Settle();
        int settled = r.Settles;
        var here = r.Cam.Center;

        r.A.FlyTo(here, 3, 1000);
        r.RunToRest();

        await Assert.That(r.Cam.Zoom).IsEqualTo(3.0);
        await Assert.That(r.Cam.Center).IsEqualTo(here);
        await Assert.That(r.Settles).IsEqualTo(settled + 1);
    }
}
