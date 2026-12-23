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
    public async Task A_Frame_Time_That_Is_Not_Finite_Throws()
    {
        await Assert.That(() => MobPulse.At(double.NaN)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => MobPulse.At(double.PositiveInfinity)).Throws<ArgumentOutOfRangeException>();
    }
}
