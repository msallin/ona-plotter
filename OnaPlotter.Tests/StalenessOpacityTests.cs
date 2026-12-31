using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>Pin the AIS marker fade ramp at every boundary age, for
/// both the default and a helm-configured faded threshold. The
/// chart applies the value as it is.</summary>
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
    [Arguments(20.0)]
    [Arguments(30.0)]
    [Arguments(0.0)]
    [Arguments(-5.0)]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task Compute_ThresholdWithoutARamp_GoesStraightToTheFloor(double faded)
    {
        // A target stays fresh for 30 s whatever the threshold, so there is
        // nothing left to fade over.
        await Assert.That(StalenessOpacity.Compute(29.9, faded)).IsEqualTo(1);
        await Assert.That(StalenessOpacity.Compute(30, faded)).IsEqualTo(0.25);
        await Assert.That(StalenessOpacity.Compute(30.5, faded)).IsEqualTo(0.25);
    }

    [Test]
    [Arguments(120.0)]
    [Arguments(300.0)]
    [Arguments(900.0)]
    public async Task Compute_FadesInStepsOfFiveHundredths_CloseToTheLine(double faded)
    {
        var seen = new List<double>();
        var offTheLine = new List<double>();
        for (double age = StalenessOpacity.FreshSeconds; age < faded; age += 0.37)
        {
            double op = StalenessOpacity.Compute(age, faded);
            double line = 1.0 - 0.65 * (age - StalenessOpacity.FreshSeconds) / (faded - StalenessOpacity.FreshSeconds);
            if (Math.Abs(op - line) > 0.0251) offTheLine.Add(age);
            if (seen.Count == 0 || seen[^1] != op) seen.Add(op);
        }
        await Assert.That(offTheLine).IsEmpty();

        // 1.00, 0.95 .. 0.35, each once.
        await Assert.That(seen).IsEquivalentTo(Enumerable.Range(0, 14).Select(i => Math.Round(1 - i * 0.05, 2)));
    }
}
