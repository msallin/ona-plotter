using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="LookAhead"/>: the boat lies astern of the middle of the free
/// chart for each way the chart can be turned, in the middle without a
/// course or slowly, still under a wandering course, and never under the HUD
/// or off the chart.
/// </summary>
public class LookAheadTests
{
    private const double W = 1000, H = 600, Knot = 1 / Unit.MsToKnots;

    private static double Rad(double deg) => deg * Math.PI / 180;

    // A quarter ahead, at 5 kn unless told otherwise.
    private static LookAhead New(double? courseDeg, double? knots = 5, bool aheadIsUp = false, double fraction = 0.25)
    {
        var look = new LookAhead { Fraction = fraction };
        double? course = courseDeg is { } c ? Rad(c) : null;
        look.Update(course, course, knots * Knot, aheadIsUp);
        return look;
    }

    private static async Task At(ScreenPoint actual, double x, double y)
    {
        await Assert.That(actual.X).IsEqualTo(x).Within(1e-9);
        await Assert.That(actual.Y).IsEqualTo(y).Within(1e-9);
    }

    [Test]
    [Arguments(0, 0, 150)]
    [Arguments(90, -250, 0)]
    [Arguments(180, 0, -150)]
    [Arguments(270, 250, 0)]
    public async Task On_A_North_Up_Chart_The_Boat_Lies_Astern_Of_The_Middle(double courseDeg, double x, double y)
        => await At(New(courseDeg).Place(W, H, default), x, y);

    [Test]
    public async Task On_A_Turned_Chart_The_Boat_Lies_Below_The_Middle_Whatever_The_Course()
        => await At(New(217, aheadIsUp: true).Place(W, H, default), 0, 150);

    [Test]
    [Arguments(null, 5.0)]
    [Arguments(double.NaN, 5.0)]
    [Arguments(90.0, null)]
    [Arguments(90.0, double.NaN)]
    [Arguments(90.0, 0.0)]
    [Arguments(90.0, 1.4)]
    public async Task Without_A_Course_Or_Slowly_The_Boat_Lies_In_The_Middle(double? courseDeg, double? knots)
    {
        await At(New(courseDeg, knots).Place(W, H, default), 0, 0);
        await At(New(courseDeg, knots, aheadIsUp: true).Place(W, H, default), 0, 0);
    }

    [Test]
    public async Task It_Looks_Ahead_From_The_Start_Speed_On()
    {
        var look = new LookAhead { Fraction = 0.25 };
        look.Update(Rad(90), Rad(90), LookAhead.StartMps, aheadIsUp: false);
        await At(look.Place(W, H, default), -250, 0);
    }

    [Test]
    public async Task A_Chart_Turned_To_The_Course_Puts_The_Boat_Below_However_Little_It_Was_Off()
    {
        var look = New(20);
        look.Update(Rad(20), Rad(20), 5 * Knot, aheadIsUp: true);
        await At(look.Place(W, H, default), 0, 150);
    }

    // Waypoint up with the waypoint on this bearing, at 5 kn: whether the boat
    // is below the middle (toward it) or in the middle (away).
    private const double WaypointDeg = 300;

    private static async Task ExpectAhead(LookAhead look, double? offDeg, double? settledOffDeg, bool ahead, double knots = 5)
    {
        double? course = offDeg is { } c ? Rad(WaypointDeg + c) : null;
        double? settled = settledOffDeg is { } s ? Rad(WaypointDeg + s) : null;
        look.Update(course, settled, knots * Knot, aheadIsUp: true, Rad(WaypointDeg));
        await At(look.Place(W, H, default), 0, ahead ? 150 : 0);
    }

    [Test]
    [Arguments(0, true)]
    [Arguments(100, true)]
    [Arguments(-109.5, true)]
    [Arguments(110.5, false)]
    [Arguments(-110.5, false)]
    [Arguments(180, false)]
    public async Task Waypoint_Up_The_Boat_Looks_Ahead_Only_On_Its_Way_There(double offDeg, bool ahead)
        => await ExpectAhead(new LookAhead { Fraction = 0.25 }, offDeg, offDeg, ahead);

    [Test]
    public async Task Between_Toward_And_Away_The_Boat_Stays_Where_It_Was()
    {
        var look = new LookAhead { Fraction = 0.25 };
        foreach (var (off, ahead) in new[]
            { (0.0, true), (109.5, true), (110.5, false), (100, false), (-90.5, false), (89.5, true), (-109.5, true), (-111, false) })
            await ExpectAhead(look, off, off, ahead);
    }

    [Test]
    public async Task In_A_Turn_Toward_Or_Away_Stays_As_It_Was()
    {
        var look = new LookAhead { Fraction = 0.25 };
        await ExpectAhead(look, 0, 0, ahead: true);
        await ExpectAhead(look, 180, null, ahead: true);
        await ExpectAhead(look, 180, double.NaN, ahead: true);
        await ExpectAhead(look, 180, 180, ahead: false);
        await ExpectAhead(look, 0, null, ahead: false);
    }

    [Test]
    [Arguments(180, false)]
    [Arguments(20, true)]
    public async Task Before_A_Course_Has_Settled_The_Course_Itself_Tells(double offDeg, bool ahead)
        => await ExpectAhead(new LookAhead { Fraction = 0.25 }, offDeg, null, ahead);

    [Test]
    public async Task Too_Slow_Or_Without_A_Course_The_Verdict_Starts_Anew()
    {
        var look = new LookAhead { Fraction = 0.25 };
        await ExpectAhead(look, 180, 180, ahead: false);
        await ExpectAhead(look, 100, 100, ahead: false, knots: 0.4);
        // 100° off is toward for a boat that was not away.
        await ExpectAhead(look, 100, 100, ahead: true);

        await ExpectAhead(look, 180, 180, ahead: false);
        await ExpectAhead(look, null, null, ahead: false);
        await ExpectAhead(look, double.NaN, null, ahead: false);
        await ExpectAhead(look, 100, 100, ahead: true);
    }

    [Test]
    public async Task A_Chart_No_Longer_Turned_To_The_Waypoint_Looks_Ahead_Again()
    {
        var look = new LookAhead { Fraction = 0.25 };
        await ExpectAhead(look, 180, 180, ahead: false);
        look.Update(Rad(120), Rad(120), 5 * Knot, aheadIsUp: true);
        await At(look.Place(W, H, default), 0, 150);
        // Nor does a bearing that is none say anything.
        look.Update(Rad(120), Rad(120), 5 * Knot, aheadIsUp: true, double.NaN);
        await At(look.Place(W, H, default), 0, 150);
    }

    [Test]
    public async Task A_Chart_That_Goes_North_Up_In_A_Turn_Places_The_Boat_For_Its_Course()
    {
        var look = New(180, aheadIsUp: true);
        look.Update(Rad(180), null, 5 * Knot, aheadIsUp: false);
        await At(look.Place(W, H, default), 0, -150);
        // As a first guess: the course it then settles on corrects it.
        look.Update(Rad(200), Rad(200), 5 * Knot, aheadIsUp: false);
        await At(look.Place(W, H, default), 250 * Math.Sin(Rad(20)), -150 * Math.Cos(Rad(20)));
    }

    [Test]
    public async Task A_Course_Exactly_The_Limit_Off_Leaves_The_Boat()
    {
        var look = New(0);
        look.Update(Rad(30), Rad(30), 5 * Knot, aheadIsUp: false);
        await At(look.Place(W, H, default), 0, 150);
    }

    [Test]
    public async Task A_Speed_About_The_Limit_Does_Not_Move_The_Boat_To_And_Fro()
    {
        var look = New(90, knots: 1.6);
        foreach (double knots in new[] { 1.4, 0.8, 1.8, 0.51 })
        {
            look.Update(Rad(90), Rad(90), knots * Knot, aheadIsUp: false);
            await At(look.Place(W, H, default), -250, 0);
        }
        foreach (double knots in new[] { 0.4, 1.4 })
        {
            look.Update(Rad(90), Rad(90), knots * Knot, aheadIsUp: false);
            await At(look.Place(W, H, default), 0, 0);
        }
    }

    [Test]
    public async Task A_Wandering_Course_Leaves_The_Boat_A_Turn_Moves_It()
    {
        var look = New(0);
        foreach (double wander in new[] { 25.0, 340.0, 29.0, 331.0 })
        {
            look.Update(Rad(wander), Rad(wander), 5 * Knot, aheadIsUp: false);
            await At(look.Place(W, H, default), 0, 150);
        }
        look.Update(Rad(90), Rad(90), 5 * Knot, aheadIsUp: false);
        await At(look.Place(W, H, default), -250, 0);
        // A chart turned to the course after that has the boat straight below.
        look.Update(Rad(90), Rad(90), 5 * Knot, aheadIsUp: true);
        await At(look.Place(W, H, default), 0, 150);
    }

    [Test]
    public async Task In_A_Turn_The_Boat_Stays_Placed_For_The_Course_Before_It()
    {
        var look = New(0);
        look.Update(Rad(90), null, 5 * Knot, aheadIsUp: false);
        await At(look.Place(W, H, default), 0, 150);
        // One that starts in a turn is placed for the course it has.
        look = new LookAhead { Fraction = 0.25 };
        look.Update(Rad(90), null, 5 * Knot, aheadIsUp: false);
        await At(look.Place(W, H, default), -250, 0);
        // That may have been a glimpse of its yaw: 20° off is put right, once.
        foreach (double settled in new[] { 110.0, 130.0 })
        {
            look.Update(Rad(90), Rad(settled), 5 * Knot, aheadIsUp: false);
            await At(look.Place(W, H, default), -250 * Math.Sin(Rad(110)), 150 * Math.Cos(Rad(110)));
        }
    }

    // The boat's course second by second, through the averages the page takes it
    // from, with the yaw of a following sea and the noise of a GPS on it.
    [Test]
    [Arguments("tack", 90, 10, 0, 3)]
    [Arguments("tack in waves", 90, 10, 20, 5)]
    [Arguments("gybe", -60, 6, 0, 3)]
    [Arguments("gybe that yaws", -60, 6, 35, 5)]
    [Arguments("U-turn", 180, 20, 0, 3)]
    [Arguments("U-turn on the spot", 180, 1, 0, 3)]
    [Arguments("slow turn", 90, 60, 0, 3)]
    [Arguments("yaw", 0, 1, 35, 5)]
    [Arguments("noisy GPS", 0, 1, 0, 15)]
    public async Task A_Manoeuvre_Moves_The_Boat_Once_Soon_After_It_Waves_Do_Not(
        string what, double turnDeg, int turnSeconds, double yawDeg, double noiseDeg)
    {
        const double Before = 45;
        for (int seed = 0; seed < 20; seed++)
        {
            var rng = new Random(seed);
            var clock = TestClock.New();
            var data = new NavigationData(TestClock.New());
            var client = new FakeSignalkClient { Data = data };
            using var averages = new NavigationAverages(client, new FakeTrackApi(), clock);
            var look = new LookAhead { Fraction = 0.25 };
            var moves = new List<(int Second, ScreenPoint To)>();
            for (int second = -60; second < 180; second++)
            {
                double noise = noiseDeg * Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(Math.Tau * rng.NextDouble());
                double course = Rad(Before + turnDeg * Math.Clamp((double)second / turnSeconds, 0, 1)
                    + yawDeg * Math.Sin(Math.Tau * second / 8 + seed) + noise);
                data.Apply("navigation.speedOverGround", 5 * Knot);
                data.Apply("navigation.courseOverGroundTrue", course);
                client.RaiseDataChanged();
                var at = look.Place(W, H, default);
                look.Update(course, averages.CogTrueSettled, 5 * Knot, aheadIsUp: false);
                if (second >= 0 && look.Place(W, H, default) != at) moves.Add((second - turnSeconds, look.Place(W, H, default)));
                clock.Advance(TimeSpan.FromSeconds(1));
            }

            await Assert.That(moves.Count).IsEqualTo(turnDeg == 0 ? 0 : 1).Because($"{what}, seed {seed}: {string.Join(", ", moves)}");
            if (turnDeg == 0) continue;
            await Assert.That(moves[0].Second).IsBetween(5, 25).Because($"{what}, seed {seed}");
            var to = moves[0].To;
            double placedFor = Math.Atan2(-to.X / W, to.Y / H) * 180 / Math.PI;
            await Assert.That(Math.Abs(Angle.Wrap180(placedFor - Before - turnDeg))).IsLessThan(12)
                .Because($"{what}, seed {seed}");
        }
    }

    [Test]
    public async Task The_Middle_Is_That_Of_The_Chart_The_Hud_Leaves_Free()
    {
        // 700 x 400 free, its middle 50 px right of and 60 px above the chart's.
        var hud = new FitInsets(200, 40, 100, 160);
        await At(New(null).Place(W, H, hud), 50, -60);
        await At(New(0).Place(W, H, hud), 50, -60 + 100);
    }

    [Test]
    [Arguments(double.NaN, 0)]
    [Arguments(-0.2, 0)]
    [Arguments(0, 0)]
    [Arguments(0.35, 210)]
    // 0.45 of the height, kept 48 px from the edge: 300 - 48.
    [Arguments(3, 252)]
    public async Task The_Fraction_Stays_On_The_Chart(double fraction, double y)
        => await At(New(0, fraction: fraction).Place(W, H, default), 0, y);

    [Test]
    public async Task On_A_Sliver_Of_Free_Chart_The_Boat_Lies_In_Its_Middle()
    {
        await At(New(0).Place(300, 90, default), 0, 0);
        // Covered whole.
        await At(New(0).Place(300, 90, new FitInsets(0, 60, 0, 60)), 0, 0);
    }
}
