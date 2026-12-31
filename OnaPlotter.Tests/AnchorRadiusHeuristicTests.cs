using System.Globalization;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>The depth hint, and the Auto radius with what goes into it and its
/// breakdown.</summary>
public class AnchorRadiusHeuristicTests
{
    // --- DescribeDepth (the panel's eyebrow) --------------------------

    [Test]
    [Arguments(6.0, "5x 6.0 m depth")]
    [Arguments(13.5, "5x 13.5 m depth")]
    [Arguments(999.9, "5x 999.9 m depth")]
    [Arguments(null, null)]
    [Arguments(double.NaN, null)] // transducer on, not locked in yet
    [Arguments(double.PositiveInfinity, null)]
    [Arguments(0.0, null)] // calibration error or aground
    [Arguments(-3.0, null)] // sign flipped by a plugin config
    [Arguments(1000.0, null)] // the transducer has lost the bottom
    public async Task DescribeDepth_OnlyWithAUsableDepth(double? depth, string? expected) =>
        await Assert.That(AnchorRadiusHeuristic.DescribeDepth(depth, UnitSystem.NauticalMetric)).IsEqualTo(expected);

    // --- ChainHorizontalProjection -----------------------------------
    // Taut-rode horizontal reach: sqrt(rode^2 - depth^2), with
    // conservative fallbacks. Feeds the Auto-radius chain floor.

    [Test]
    public async Task ChainProjection_RodeAndDepth_ReturnsPythagoreanLeg()
    {
        // 3-4-5: 5 m rode, 3 m depth -> 4 m horizontal. Exact integer
        // triangle so the assert needs no tolerance.
        await Assert.That(AnchorRadiusHeuristic.ChainHorizontalProjection(5, 3)).IsEqualTo(4.0);
        // Realistic anchorage: 40 m rode, 8 m depth.
        await Assert.That(AnchorRadiusHeuristic.ChainHorizontalProjection(40, 8))
            .IsEqualTo(Math.Sqrt(40 * 40 - 8 * 8));
    }

    [Test]
    public async Task ChainProjection_NullDepth_ReturnsFullRode_Conservative()
    {
        // No depth -> assume rode lying flat (max horizontal reach).
        // Over-estimating the radius is the safe direction.
        await Assert.That(AnchorRadiusHeuristic.ChainHorizontalProjection(40, null)).IsEqualTo(40.0);
    }

    [Test]
    // No usable depth: the conservative full rode, as for a null depth.
    [Arguments(40.0, 0.0, 40.0)]
    [Arguments(40.0, -5.0, 40.0)]
    [Arguments(40.0, double.NaN, 40.0)]
    [Arguments(40.0, double.PositiveInfinity, 40.0)]
    // No usable rode: the chain adds nothing, and never feeds NaN onward.
    [Arguments(0.0, 8.0, 0.0)]
    [Arguments(-10.0, 8.0, 0.0)]
    [Arguments(double.NaN, 8.0, 0.0)]
    [Arguments(double.PositiveInfinity, 8.0, 0.0)]
    public async Task ChainProjection_UnusableInput(double rode, double depth, double expected) =>
        await Assert.That(AnchorRadiusHeuristic.ChainHorizontalProjection(rode, depth)).IsEqualTo(expected);

    [Test]
    public async Task ChainProjection_RodeShorterThanDepth_ReturnsZero()
    {
        // Sub-1:1 scope: the rode is effectively vertical, no
        // meaningful horizontal reach. Boundary rode == depth also
        // collapses to 0.
        await Assert.That(AnchorRadiusHeuristic.ChainHorizontalProjection(5, 8)).IsEqualTo(0.0);
        await Assert.That(AnchorRadiusHeuristic.ChainHorizontalProjection(8, 8)).IsEqualTo(0.0);
    }

    [Test]
    public async Task ChainProjection_AlwaysLessThanOrEqualRode()
    {
        // Invariant: the horizontal leg never exceeds the hypotenuse
        // (the rode). Sweep depths for a fixed rode.
        const double rode = 50;
        for (double d = 0.5; d < rode + 10; d += 0.5)
        {
            double proj = AnchorRadiusHeuristic.ChainHorizontalProjection(rode, d);
            await Assert.That(proj).IsGreaterThanOrEqualTo(0.0);
            await Assert.That(proj).IsLessThanOrEqualTo(rode);
        }
    }

    // --- Auto radius: ComputeAutoParts -----------------------------------

    private static AnchorRadiusHeuristic.AutoInputs Inputs(
        double? peak = null, double? current = null,
        double chain = 0, double? depth = null,
        double? tideNow = null, double? tideLow = null) =>
        new(peak, current, chain, depth, tideNow, tideLow);

    [Test]
    public async Task AutoParts_NoSignal_ReturnsNull()
    {
        await Assert.That(AnchorRadiusHeuristic.ComputeAutoParts(Inputs()).HasValue).IsFalse();
    }

    [Test]
    public async Task AutoParts_PeakWinsOverCurrent()
    {
        var p = AnchorRadiusHeuristic.ComputeAutoParts(Inputs(peak: 38, current: 12))!.Value;
        await Assert.That(p.Source).IsEqualTo(AnchorRadiusHeuristic.SwingSource.Peak);
        await Assert.That(p.SwingMeters).IsEqualTo(38.0);
    }

    [Test]
    [Arguments(0.0, null, AnchorRadiusHeuristic.SwingSource.Peak)]
    [Arguments(null, 0.0, AnchorRadiusHeuristic.SwingSource.Current)]
    public async Task AutoParts_ABoatOverItsAnchor_StillGetsASuggestion(
        double? peak, double? current, AnchorRadiusHeuristic.SwingSource source)
    {
        var parts = AnchorRadiusHeuristic.ComputeAutoParts(Inputs(peak: peak, current: current));

        await Assert.That(parts!.Value.SwingMeters).IsEqualTo(0.0);
        await Assert.That(parts.Value.Source).IsEqualTo(source);
    }

    [Test]
    public async Task AutoParts_ChainAsLongAsObserved_IsCalledAfterTheObservation()
    {
        var parts = AnchorRadiusHeuristic.ComputeAutoParts(Inputs(peak: 4, chain: 5, depth: 3));

        await Assert.That(parts!.Value.Source).IsEqualTo(AnchorRadiusHeuristic.SwingSource.Peak);
    }

    [Test]
    [Arguments(null)]
    [Arguments(-1.0)]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task AutoParts_UnusablePeak_FallsBackToCurrent(double? peak)
    {
        var p = AnchorRadiusHeuristic.ComputeAutoParts(Inputs(peak: peak, current: 12))!.Value;
        await Assert.That(p.Source).IsEqualTo(AnchorRadiusHeuristic.SwingSource.Current);
        await Assert.That(p.SwingMeters).IsEqualTo(12.0);
    }

    [Test]
    public async Task AutoParts_ChainLongerThanObserved_FloorsSwingAtChain()
    {
        // 50 m rode at 10 m depth reaches sqrt(2500-100) ~ 49 m even though
        // the boat has only drifted 12 m so far.
        var p = AnchorRadiusHeuristic.ComputeAutoParts(Inputs(current: 12, chain: 50, depth: 10))!.Value;
        await Assert.That(p.Source).IsEqualTo(AnchorRadiusHeuristic.SwingSource.Chain);
        await Assert.That(p.SwingMeters).IsCloseTo(Math.Sqrt(2400), 1e-9);
    }

    [Test]
    public async Task AutoParts_ChainShorterThanObserved_KeepsObserved()
    {
        var p = AnchorRadiusHeuristic.ComputeAutoParts(Inputs(peak: 60, chain: 40, depth: 8))!.Value;
        await Assert.That(p.Source).IsEqualTo(AnchorRadiusHeuristic.SwingSource.Peak);
        await Assert.That(p.SwingMeters).IsEqualTo(60.0);
    }

    [Test]
    public async Task AutoParts_ChainOnly_IsStillASuggestion()
    {
        var p = AnchorRadiusHeuristic.ComputeAutoParts(Inputs(chain: 30, depth: null))!.Value;
        await Assert.That(p.Source).IsEqualTo(AnchorRadiusHeuristic.SwingSource.Chain);
        await Assert.That(p.SwingMeters).IsEqualTo(30.0);
    }

    [Test]
    public async Task AutoParts_FallingTide_AddsDropToLow()
    {
        var p = AnchorRadiusHeuristic.ComputeAutoParts(Inputs(peak: 30, tideNow: 3.2, tideLow: 0.7))!.Value;
        await Assert.That(p.TideDropMeters).IsCloseTo(2.5, 1e-9);
    }

    [Test]
    [Arguments(0.7, 3.2)]
    [Arguments(1.0, 1.0)]
    [Arguments(null, 1.0)]
    [Arguments(1.0, null)]
    [Arguments(double.NaN, 1.0)]
    [Arguments(2.0, double.NaN)]
    public async Task AutoParts_RisingOrMissingTide_ContributesNothing(double? now, double? low)
    {
        var p = AnchorRadiusHeuristic.ComputeAutoParts(Inputs(peak: 30, tideNow: now, tideLow: low))!.Value;
        await Assert.That(p.TideDropMeters).IsEqualTo(0.0);
    }

    // --- Auto radius: PartsFor -------------------------------------------

    private const double PinLat = 47.0, PinLon = 8.0;

    /// <summary>A latitude this far north of the pin.</summary>
    private static double North(double meters) => PinLat + meters / 111_195;

    /// <summary>A boat at anchor, 20 m north of the pin after it was 38 m
    /// off.</summary>
    private static NavigationData AtAnchor()
    {
        var data = new NavigationData(TestClock.New());
        data.ApplyPosition(North(20), PinLon);
        data.ApplyAnchorPosition(PinLat, PinLon);
        data.Apply("navigation.anchor.currentRadius", 38.0);
        data.Apply("navigation.anchor.currentRadius", 20.0);
        return data;
    }

    [Test]
    [Arguments(0.0, 38.0, AnchorRadiusHeuristic.SwingSource.Peak)]
    [Arguments(50.0, 40.0, AnchorRadiusHeuristic.SwingSource.Chain)] // 3-4-5 with 30 m of water
    public async Task PartsFor_TakesThePeakAndTheChainAtThisDepth(
        double chain, double swing, AnchorRadiusHeuristic.SwingSource source)
    {
        var data = AtAnchor();
        data.Apply("environment.depth.belowTransducer", 30.0);

        var parts = AnchorRadiusHeuristic.PartsFor(data, null, chain, 24, TestClock.FixedUtcNow);

        await Assert.That(parts).IsEqualTo(new AnchorRadiusHeuristic.AutoParts(swing, 0, source));
    }

    [Test]
    [Arguments(-40.0, 0.0, 60.0, AnchorRadiusHeuristic.SwingSource.Current)] // dragged away from the boat
    [Arguments(15.0, 0.0, 5.0, AnchorRadiusHeuristic.SwingSource.Current)] // towards it: the 38 m were from the old pin
    [Arguments(15.0, 50.0, 50.0, AnchorRadiusHeuristic.SwingSource.Chain)]
    public async Task PartsFor_ADraggedPin_MeasuresFromThere(
        double pinNorth, double chain, double swing, AnchorRadiusHeuristic.SwingSource source)
    {
        var parts = AnchorRadiusHeuristic.PartsFor(
            AtAnchor(), (North(pinNorth), PinLon), chain, 24, TestClock.FixedUtcNow)!.Value;

        await Assert.That(parts.Source).IsEqualTo(source);
        await Assert.That(parts.SwingMeters).IsEqualTo(swing).Within(0.1);
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(50.0)]
    public async Task PartsFor_ADraggedPinWithoutALiveFix_LeavesTheChainOnly(double chain)
    {
        var data = AtAnchor();
        data.Withdraw(SkPaths.Navigation.Position);

        var parts = AnchorRadiusHeuristic.PartsFor(data, (North(-40), PinLon), chain, 24, TestClock.FixedUtcNow);

        await Assert.That(parts).IsEqualTo(chain == 0
            ? null : new AnchorRadiusHeuristic.AutoParts(chain, 0, AnchorRadiusHeuristic.SwingSource.Chain));
    }

    [Test]
    [Arguments(24.0, 1.9)] // the second low, lower than the next one
    [Arguments(6.0, 1.1)]  // only the next low is in the window
    [Arguments(1.0, 1.1)]  // none is: the published one
    public async Task PartsFor_PlansForTheLowestLowAheadOrElseThePublishedOne(double horizonHours, double drop)
    {
        var now = TestClock.FixedUtcNow;
        var data = AtAnchor();
        data.Apply("environment.tide.heightNow", 2.0);
        data.Apply("environment.tide.heightLow", 0.9);
        data.ApplyString("environment.tide.timeLow", now.AddHours(3).ToString("o", CultureInfo.InvariantCulture));
        data.ApplyTideForecast(new("MLLW", "Station",
            [new(now.AddHours(3), 0.9, IsLow: true), new(now.AddHours(15.4), 0.1, IsLow: true)]));

        var parts = AnchorRadiusHeuristic.PartsFor(data, null, 0, horizonHours, now)!.Value;

        await Assert.That(parts.TideDropMeters).IsEqualTo(drop).Within(1e-9);
    }

    // --- Auto radius: AutoRadiusMeters / DescribeAuto --------------------

    private static AnchorRadiusHeuristic.AutoParts Parts(
        double swing, double tide = 0,
        AnchorRadiusHeuristic.SwingSource source = AnchorRadiusHeuristic.SwingSource.Peak) =>
        new(swing, tide, source);

    [Test]
    [Arguments(38.0, 4.0, 5.0, 50)]    // 47 -> next multiple of 5
    [Arguments(40.0, 0.0, 5.0, 45)]    // exactly 45 stays 45
    [Arguments(40.1, 0.0, 5.0, 50)]    // just over rounds up
    [Arguments(2.0, 0.0, 5.0, 20)]     // floor
    [Arguments(10.0, 0.0, 10.0, 20)]   // exactly the floor
    [Arguments(30.0, 0.0, 0.0, 30)]    // zero margin
    public async Task AutoRadiusMeters_RoundsUpToFiveAndFloorsAtTwenty(
        double swing, double tide, double margin, int expected)
    {
        await Assert.That(AnchorRadiusHeuristic.AutoRadiusMeters(Parts(swing, tide), margin))
            .IsEqualTo(expected);
    }

    [Test]
    [Arguments(38.2, 3.6, "swing 38 m + tide drop 4 m + 5 m margin")]
    [Arguments(38d, 0.4, "swing 38 m + 5 m margin")] // a tide that rounds to zero is left out
    public async Task DescribeAuto_ListsTheTermsThatCount(double swing, double tideDrop, string expected)
    {
        await Assert.That(AnchorRadiusHeuristic.DescribeAuto(Parts(swing, tideDrop), 5, UnitSystem.NauticalMetric))
            .IsEqualTo(expected);
    }

    [Test]
    [Arguments(AnchorRadiusHeuristic.SwingSource.Peak, "swing")]
    [Arguments(AnchorRadiusHeuristic.SwingSource.Chain, "rode")]
    [Arguments(AnchorRadiusHeuristic.SwingSource.Current, "current")]
    public async Task DescribeAuto_LabelFollowsSource(AnchorRadiusHeuristic.SwingSource source, string label)
    {
        await Assert.That(AnchorRadiusHeuristic.DescribeAuto(Parts(20, 0, source), 5, UnitSystem.NauticalMetric))
            .IsEqualTo($"{label} 20 m + 5 m margin");
    }

    [Test]
    public async Task Descriptions_InFeet()
    {
        var units = UnitSystem.NauticalImperialUs;
        await Assert.That(AnchorRadiusHeuristic.DescribeDepth(6, units)).IsEqualTo("5x 19.7 ft depth");
        await Assert.That(AnchorRadiusHeuristic.DescribeAuto(Parts(38, 4), 5, units))
            .IsEqualTo("swing 125 ft + tide drop 13 ft + 16 ft margin");
    }
}
