using OnaPlotter.Engine;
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
    private const double W = 1000, H = 600, Knot = 1 / Format.MsToKnots;

    private static double Rad(double deg) => deg * Math.PI / 180;

    // A quarter ahead, at 5 kn unless told otherwise.
    private static LookAhead New(double? courseDeg, double? knots = 5, bool aheadIsUp = false, double fraction = 0.25)
    {
        var look = new LookAhead { Fraction = fraction };
        look.Update(courseDeg is { } c ? Rad(c) : null, knots * Knot, aheadIsUp);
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
    public async Task A_Speed_About_The_Limit_Does_Not_Move_The_Boat_To_And_Fro()
    {
        var look = New(90, knots: 1.6);
        foreach (double knots in new[] { 1.4, 1.1, 1.6, 1.01 })
        {
            look.Update(Rad(90), knots * Knot, aheadIsUp: false);
            await At(look.Place(W, H, default), -250, 0);
        }
        foreach (double knots in new[] { 0.9, 1.4 })
        {
            look.Update(Rad(90), knots * Knot, aheadIsUp: false);
            await At(look.Place(W, H, default), 0, 0);
        }
    }

    [Test]
    public async Task A_Wandering_Course_Leaves_The_Boat_A_Turn_Moves_It()
    {
        var look = New(0);
        foreach (double wander in new[] { 25.0, 340.0, 29.0, 331.0 })
        {
            look.Update(Rad(wander), 5 * Knot, aheadIsUp: false);
            await At(look.Place(W, H, default), 0, 150);
        }
        look.Update(Rad(90), 5 * Knot, aheadIsUp: false);
        await At(look.Place(W, H, default), -250, 0);
        // A chart turned to the course after that has the boat straight below.
        look.Update(Rad(90), 5 * Knot, aheadIsUp: true);
        await At(look.Place(W, H, default), 0, 150);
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
