using OnaPlotter.Engine;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="Easing"/>: exact end points, monotonic curves, the ease-out
/// powers, and the CSS cubic-bezier curves against values the browser's own
/// solver gives.
/// </summary>
public class EasingTests
{
    [Test]
    public async Task Every_Curve_Starts_At_0_Ends_At_1_And_Clamps()
    {
        foreach (var f in new Func<double, double>[] { p => Easing.OutPower(p, 2), p => Easing.OutPower(p, 1.5), Easing.Zoom, Easing.EaseOut, Easing.EaseInOut })
        {
            await Assert.That(f(0)).IsEqualTo(0.0);
            await Assert.That(f(1)).IsEqualTo(1.0);
            await Assert.That(f(-0.5)).IsEqualTo(0.0);
            await Assert.That(f(1.5)).IsEqualTo(1.0);
        }
    }

    [Test]
    public async Task Every_Curve_Rises_Monotonically_And_Eases_Out()
    {
        foreach (var f in new Func<double, double>[] { p => Easing.OutPower(p, 2), Easing.Zoom, Easing.EaseOut })
        {
            double last = 0;
            for (int i = 1; i <= 200; i++)
            {
                double y = f(i / 200.0);
                await Assert.That(y).IsGreaterThanOrEqualTo(last);
                last = y;
            }
            // Ease-out: ahead of linear in the middle.
            await Assert.That(f(0.5)).IsGreaterThan(0.5);
        }
    }

    [Test]
    public async Task OutPower_Is_The_Ease_Out()
    {
        await Assert.That(Easing.OutPower(0.5, 2)).IsEqualTo(0.75);
        await Assert.That(Easing.OutPower(0.25, 1.5)).IsEqualTo(1 - Math.Pow(0.75, 1.5)).Within(1e-15);
    }

    // Reference values from a 200-step bisection of x(s) = p, a solver
    // independent of the Newton one under test.
    [Test]
    [Arguments(0.25, 0.3781, 0.5481)]
    [Arguments(0.5, 0.6846, 0.8231)]
    [Arguments(0.75, 0.9065, 0.9599)]
    public async Task The_Css_Curves_Match_An_Independent_Solve(double p, double easeOut, double zoom)
    {
        await Assert.That(Easing.EaseOut(p)).IsEqualTo(easeOut).Within(1e-4);
        await Assert.That(Easing.Zoom(p)).IsEqualTo(zoom).Within(1e-4);
    }

    [Test]
    public async Task CubicBezier_Is_Solved_Also_Where_The_Curve_Is_Flat()
    {
        // x(s) stands still at one half; the value is of the same bisection.
        await Assert.That(Easing.CubicBezier(0.5001, 1, 0, 0, 1)).IsEqualTo(0.5438103).Within(1e-6);
    }

    [Test]
    [Arguments(0.0, 0.0)]
    [Arguments(0.125, 0.129162)]
    [Arguments(0.25, 0.5)]
    [Arguments(0.5, 1.0)]
    [Arguments(0.75, 0.5)]
    [Arguments(0.875, 0.129162)]
    public async Task ThereAndBack_Eases_In_And_Out_To_The_Half_And_Back(double p, double expected)
    {
        await Assert.That(Easing.ThereAndBack(p)).IsEqualTo(expected).Within(1e-5);
    }

    [Test]
    [Arguments(0.0, 0.0)]
    [Arguments(275.0, 0.25)]
    [Arguments(1100.0, 0.0)]
    [Arguments(2475.0, 0.25)]
    [Arguments(-275.0, 0.75)]
    public async Task Phase_Is_The_Share_Of_The_Period_Passed(double t, double expected)
    {
        await Assert.That(Easing.Phase(t, 1100)).IsEqualTo(expected).Within(1e-12);
    }

    [Test]
    public async Task CubicBezier_Of_The_Linear_Curve_Is_Linear()
    {
        for (int i = 0; i <= 20; i++)
        {
            double p = i / 20.0;
            await Assert.That(Easing.CubicBezier(p, 1.0 / 3, 1.0 / 3, 2.0 / 3, 2.0 / 3)).IsEqualTo(p).Within(1e-9);
        }
    }
}
