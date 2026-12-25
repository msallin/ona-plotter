using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>Pin the AIS marker fade ramp at every boundary age, for
/// both the default and a helm-configured faded threshold. The JS
/// renderer applies the string verbatim.</summary>
public class StalenessOpacityTests
{
    [Test]
    public async Task Compute_Fresh_IsOpaque()
    {
        await Assert.That(StalenessOpacity.Compute(0)).IsEqualTo(1);
        await Assert.That(StalenessOpacity.Compute(15)).IsEqualTo(1);
        await Assert.That(StalenessOpacity.Compute(29.999)).IsEqualTo(1);
    }

    [Test]
    public async Task Compute_AtFreshThreshold_StartsFade()
    {
        // The top of the ramp: 1 - 0.65 * (0/270).
        await Assert.That(StalenessOpacity.Compute(30)).IsEqualTo(1.0);
    }

    [Test]
    public async Task Compute_Midway_LinearInterpolated()
    {
        // 165 s = exactly halfway in the 30..300 window.
        var op = StalenessOpacity.Compute(165);
        await Assert.That(op).IsGreaterThan(0.5);
        await Assert.That(op).IsLessThan(0.8);
    }

    [Test]
    public async Task Compute_NearStaleEnd_NearFloor()
    {
        // 299 s old -> just shy of the floor.
        var op = StalenessOpacity.Compute(299);
        await Assert.That(op).IsLessThan(0.4);
        await Assert.That(op).IsGreaterThan(0.34);
    }

    [Test]
    public async Task Compute_AtStaleThreshold_PinnedAtFloor()
    {
        // 300+ s -> hard pin at 0.25 (the "essentially gone" floor).
        await Assert.That(StalenessOpacity.Compute(300)).IsEqualTo(0.25);
        await Assert.That(StalenessOpacity.Compute(600)).IsEqualTo(0.25);
        await Assert.That(StalenessOpacity.Compute(86400)).IsEqualTo(0.25);
    }

    [Test]
    public async Task Compute_CustomThreshold_PinsFloorAtThreshold()
    {
        // Harbour helm set "AIS inactive" to 2 min: the floor arrives
        // at 120 s instead of 300 s.
        await Assert.That(StalenessOpacity.Compute(119, fadedSeconds: 120)).IsNotEqualTo(0.25);
        await Assert.That(StalenessOpacity.Compute(120, fadedSeconds: 120)).IsEqualTo(0.25);
        await Assert.That(StalenessOpacity.Compute(200, fadedSeconds: 120)).IsEqualTo(0.25);
    }

    [Test]
    public async Task Compute_CustomThreshold_RampSpansFreshToThreshold()
    {
        // 75 s is halfway through a 30..120 window: 1 - 0.65 * 0.5.
        var op = StalenessOpacity.Compute(75, fadedSeconds: 120);
        await Assert.That(op).IsEqualTo(0.675).Within(0.0251);
    }

    [Test]
    public async Task Compute_LongThreshold_StaysAboveFloorPastDefault()
    {
        // 15 min threshold: a 300 s target is still on the ramp.
        var op = StalenessOpacity.Compute(300, fadedSeconds: 900);
        await Assert.That(op).IsGreaterThan(0.25);
        await Assert.That(op).IsLessThan(1.0);
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(30.0)]
    [Arguments(-5.0)]
    [Arguments(double.NaN)]
    public async Task Compute_DegenerateThreshold_PinsAtFloorPastFresh(double faded)
    {
        // A threshold at or below the fresh edge has no ramp: fresh
        // targets stay fresh, anything older pins at the floor.
        await Assert.That(StalenessOpacity.Compute(10, faded)).IsEqualTo(1);
        await Assert.That(StalenessOpacity.Compute(31, faded)).IsEqualTo(0.25);
    }

    [Test]
    public async Task Compute_JustPastFresh_WithDegenerateThreshold_StillOnRamp()
    {
        // Fallback window is 30..31 s, so exactly 30 s is the ramp top.
        await Assert.That(StalenessOpacity.Compute(30, 0)).IsEqualTo(1.0);
    }

    [Test]
    [Arguments(120.0)]
    [Arguments(300.0)]
    [Arguments(900.0)]
    public async Task Compute_FadesInStepsOfFiveHundredths_CloseToTheLine(double faded)
    {
        var seen = new List<double>();
        for (double age = StalenessOpacity.FreshSeconds; age < faded; age += 0.37)
        {
            double op = StalenessOpacity.Compute(age, faded);
            double line = 1.0 - 0.65 * (age - StalenessOpacity.FreshSeconds) / (faded - StalenessOpacity.FreshSeconds);
            await Assert.That(op).IsEqualTo(line).Within(0.0251);
            if (seen.Count == 0 || seen[^1] != op) seen.Add(op);
        }

        // 1.00, 0.95 .. 0.35, each once.
        await Assert.That(seen).IsEquivalentTo(Enumerable.Range(0, 14).Select(i => Math.Round(1 - i * 0.05, 2)));
    }
}
