using OnaPlotter.Engine;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="CameraAnimator"/>: each animation lands exactly on its target
/// over its Leaflet duration, asks for frames while it runs and none once
/// it ended, settles once; Leaflet's setView jump rules; zooms pivot on the
/// follow anchor and keep follow while a moved centre breaks it; the turn
/// takes the short way, eases from 10° and snaps below; a press stops a
/// move but not a turn; and a frame allocates nothing.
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
            A = new CameraAnimator(Cam, Gestures, () => Requests++);
            Cam.BoundsChanged += _ => Settles++;
            Cam.FollowDisengaged += () => Disengaged++;
            Cam.Settle();
            Settles = 0;
        }

        public MapCamera Cam { get; }
        public GestureRecognizer Gestures { get; }
        public CameraAnimator A { get; }
        public int Requests { get; set; }
        public int Settles { get; private set; }
        public int Disengaged { get; private set; }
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
            Gestures.Process([(double)PointerEventType.Down, id, x, y, 0, 0, T, 1, (double)PointerKind.Touch]);

        public void Lift(int id, double x, double y) =>
            Gestures.Process([(double)PointerEventType.Up, id, x, y, 0, 0, T, 0, (double)PointerKind.Touch]);
    }

    private static double Px(ScreenPoint a, ScreenPoint b) => (a - b).Length;

    [Test]
    public async Task PanTo_Eases_To_The_Target_In_Leaflets_Time_Then_Stops_Asking_For_Frames()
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
    public async Task SetView_Far_Away_Or_Far_In_Zoom_Jumps_As_Leaflet_Does()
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
    public async Task SetView_With_A_New_Zoom_Judges_The_Point_The_Zoom_Keeps_Not_The_Centre()
    {
        // A centre 310 px away zooming in by 0.5: the point that stays put
        // lies 310 / (1 - 2^-0.5), about 1058 px out, past the 1024 px
        // viewport: Leaflet jumps. 250 px away zooming in by 1 keeps a point
        // 500 px out: it animates.
        var r = new Rig();
        var target = r.Cam.ScreenToWorld(new ScreenPoint(W / 2 + 310, H / 2));
        r.A.SetView(target, 12.5);
        await Assert.That(r.A.IsMoving).IsFalse();
        await Assert.That(r.Cam.Center).IsEqualTo(target);

        var near = r.Cam.ScreenToWorld(new ScreenPoint(W / 2 + 250, H / 2));
        r.A.SetView(near, 13);
        await Assert.That(r.A.IsMoving).IsTrue();
    }

    [Test]
    public async Task A_Move_That_Replaces_A_Running_One_Moves_At_The_Next_Frame()
    {
        // A held arrow key: a new pan at every repeat, each frame moving on.
        var r = new Rig();
        r.A.PanBy(new ScreenPoint(0, -100));
        r.Frame();
        r.Frame();
        for (int i = 0; i < 10; i++)
        {
            var before = r.Cam.Center;
            r.A.PanBy(new ScreenPoint(0, -100));
            r.Frame(33);
            await Assert.That(r.Cam.Center).IsNotEqualTo(before);
        }
        // From rest the first frame is the start.
        r.RunToRest();
        var still = r.Cam.Center;
        r.A.PanBy(new ScreenPoint(0, -100));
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
        await Assert.That(r.Cam.FollowOwnsCenter).IsTrue();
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

        r.A.PanBy(new ScreenPoint(0, -100));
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
            r.A.PanBy(new ScreenPoint(0, -100));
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
        r.A.PanBy(new ScreenPoint(0, -100));
        r.Frame();
        r.Frame();
        // What a pinch does between two frames.
        r.Cam.ZoomAround(r.Cam.ViewportCenter, 12.7);
        r.Frame();
        await Assert.That(r.Cam.Zoom).IsEqualTo(12.7);

        r.A.PanBy(new ScreenPoint(0, -100));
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
        // A turn is no settle.
        await Assert.That(r.Settles).IsEqualTo(0);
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

    [Test]
    public async Task A_Frame_Of_Each_Animation_Allocates_Nothing()
    {
        var r = new Rig();
        var a = new WorldPoint(r.Cam.Center.X, r.Cam.Center.Y);
        var b = r.Cam.ScreenToWorld(new ScreenPoint(700, 300));
        int n = 0;
        // Alternates a pan, a zoom-pan, a fly and a turn, one frame at a time.
        void Step()
        {
            switch (n++ % 40)
            {
                case 0: r.A.PanTo(n % 80 < 40 ? b : a); break;
                case 10: r.A.SetView(n % 80 < 40 ? a : b, n % 80 < 40 ? 13 : 12); break;
                case 20: r.A.FlyTo(n % 80 < 40 ? b : a, 12, 300); break;
                case 30: r.A.TurnTo(n % 80 < 40 ? 45 : 0); break;
            }
            r.Frame();
        }

        await Assert.That(Allocations.MinOf(Step, iterations: 80)).IsEqualTo(0L);
    }
}
