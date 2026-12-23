using OnaPlotter.Engine.Layers;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="MobPulse"/>: the active MOB's ping as <c>@keyframes mob-ping</c>
/// draws it, a disc from the marker's size to 2.5 times it fading out over
/// 1.2 s, eased out as CSS <c>ease-out</c> eases.
/// </summary>
public class MobPulseTests
{
    [Test]
    [Arguments(0.0)]
    [Arguments(1200.0)]
    [Arguments(-1200.0)]
    [Arguments(36_000.0)]
    public async Task A_Ping_Starts_At_The_Marker_Fully_Opaque_At_Every_Period(double t)
    {
        var (scale, opacity) = MobPulse.At(t);

        await Assert.That(scale).IsEqualTo(1.0).Within(1e-9);
        await Assert.That(opacity).IsEqualTo(1.0).Within(1e-9);
    }

    [Test]
    public async Task A_Ping_Ends_At_Its_Largest_And_Clear()
    {
        var (scale, opacity) = MobPulse.At(MobPulse.PeriodMs - 1e-6);

        await Assert.That(scale).IsEqualTo(MobPulse.MaxScale).Within(1e-6);
        await Assert.That(opacity).IsEqualTo(0.0).Within(1e-6);
    }

    [Test]
    public async Task A_Ping_Grows_And_Fades_Monotonically_Through_Its_Period()
    {
        double lastScale = 0, lastOpacity = 2;
        for (double t = 0; t < MobPulse.PeriodMs; t += 7)
        {
            var (scale, opacity) = MobPulse.At(t);
            if (scale < lastScale || opacity > lastOpacity) Assert.Fail($"not monotonic at {t} ms");
            lastScale = scale;
            lastOpacity = opacity;
        }
        await Assert.That(lastScale).IsGreaterThan(2.4);
    }

    [Test]
    [Arguments(0.25, 0.378)]
    [Arguments(0.5, 0.685)]
    [Arguments(0.75, 0.906)]
    public async Task The_Easing_Is_Css_Ease_Out(double progress, double expected)
    {
        // cubic-bezier(0, 0, 0.58, 1), solved by hand at these points.
        await Assert.That(MobPulse.EaseOut(progress)).IsEqualTo(expected).Within(2e-3);
    }

    [Test]
    public async Task A_Frame_Time_That_Is_Not_Finite_Throws()
    {
        await Assert.That(() => MobPulse.At(double.NaN)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => MobPulse.At(double.PositiveInfinity)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task The_Pulse_Allocates_Nothing()
    {
        double t = 0, sink = 0;
        long allocated = Allocations.MinOf(() =>
        {
            t += 16;
            var (scale, opacity) = MobPulse.At(t);
            sink += scale + opacity;
        }, iterations: 100);

        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(sink).IsGreaterThan(0.0);
    }
}
