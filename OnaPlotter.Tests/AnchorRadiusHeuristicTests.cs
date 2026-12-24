using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Layered coverage for <see cref="AnchorRadiusHeuristic.Suggest"/>:
/// boundary values (null depth, zero, MinValue, MaxValue, NaN, +inf,
/// -inf), the floor + ceiling clamps, scope-multiplier scaling, and
/// the realistic-anchorage scenarios that motivated the helper.
/// </summary>
public class AnchorRadiusHeuristicTests
{
    // --- white-box: scope multiplier + clamp boundaries ---------------

    [Test]
    [Arguments(null, 30.0, 30)] // no depth sensor: the last choice, or the 30 m default
    [Arguments(4.0, 30.0, 20)] // 5:1 scope lands exactly on the floor
    [Arguments(4.0, 50.0, 20)] // the depth wins over the last choice
    [Arguments(40.0, 30.0, 200)] // exactly on the ceiling
    [Arguments(double.NaN, 30.0, 30)] // transducer on, not locked in yet
    [Arguments(0.0, 30.0, 30)] // calibration error or aground: no seed for a radius
    [Arguments(-3.0, 30.0, 30)] // sign flipped by a plugin config
    [Arguments(1500.0, 30.0, 30)] // over 1000 m the transducer has lost the bottom
    [Arguments(null, 250.0, 250)] // a radius the helm chose is not cut to the 200 m ceiling
    public async Task Suggest_FromTheDepth_OrTheLastChosenRadius(double? depth, double lastChosen, int expected)
    {
        await Assert.That(AnchorRadiusHeuristic.Suggest(depth, lastChosen)).IsEqualTo(expected);
    }

    [Test]
    public async Task NullDepth_FallsBack_RoundsToWholeMeter()
    {
        // Settings stores a double; we always render whole metres.
        // Math.Round defaults to banker's rounding (half-to-even),
        // which is fine for "rough swing radius" semantics: 32.5
        // rounds to 32, 33.5 rounds to 34. Pin the exact behaviour
        // so a refactor to MidpointRounding.AwayFromZero is a
        // deliberate choice, not an accident.
        await Assert.That(AnchorRadiusHeuristic.Suggest(null, 32.4)).IsEqualTo(32);
        await Assert.That(AnchorRadiusHeuristic.Suggest(null, 32.5)).IsEqualTo(32);
        await Assert.That(AnchorRadiusHeuristic.Suggest(null, 33.5)).IsEqualTo(34);
        await Assert.That(AnchorRadiusHeuristic.Suggest(null, 32.6)).IsEqualTo(33);
    }

    [Test]
    // Corrupted storage or a first run with 0: never below the smallest preset.
    [Arguments(null, 0.0, 20)]
    [Arguments(null, -10.0, 20)]
    [Arguments(null, double.NaN, 20)]
    [Arguments(null, double.NegativeInfinity, 20)]
    // Shallow: 5:1 scope is under the floor, a wind shift would edge the alarm.
    [Arguments(2.0, 30.0, 20)]
    [Arguments(0.5, 30.0, 20)]
    // Deep: 5:1 scope is over the ceiling.
    [Arguments(50.0, 30.0, 200)]
    [Arguments(100.0, 30.0, 200)]
    // An infinite reading is a transducer fault, not a deep anchorage.
    [Arguments(double.PositiveInfinity, 30.0, 30)]
    [Arguments(double.NegativeInfinity, 30.0, 30)]
    public async Task Suggest_ClampsAndIgnoresInfiniteDepths(double? depth, double lastChosen, int expected) =>
        await Assert.That(AnchorRadiusHeuristic.Suggest(depth, lastChosen)).IsEqualTo(expected);

    [Test]
    public async Task PositiveDepth_AppliesScopeMultiplier()
    {
        // 6 m anchorage * 5:1 scope = 30 m radius. Common Lake Geneva /
        // Lago Maggiore depth.
        await Assert.That(AnchorRadiusHeuristic.Suggest(6.0, 30.0)).IsEqualTo(30);
        // 10 m * 5 = 50 m. Common Mediterranean coastal anchorage.
        await Assert.That(AnchorRadiusHeuristic.Suggest(10.0, 30.0)).IsEqualTo(50);
        // 15 m * 5 = 75 m. Deeper bay.
        await Assert.That(AnchorRadiusHeuristic.Suggest(15.0, 30.0)).IsEqualTo(75);
    }

    // --- equivalence-class boundaries on depth: NaN / infinities / 0 / negative

    // --- realistic helm scenarios -------------------------------------

    // --- lastChosenMeters boundary defence ---------------------------
    // Storage corruption (private-browsing fallthrough, manual
    // edit of localStorage, future migration glitch) can produce
    // NaN / +/-Infinity in the persisted radius. Pin the behaviour
    // so a refactor that drops the IsNaN/IsInfinity guard surfaces.

    [Test]
    public async Task NullDepth_PositiveInfinityLastChosen_LandsOnCeiling()
    {
        // +Infinity -> the helm once typed something insane
        // OR storage is corrupted. Cap at the ceiling (Max) so the
        // panel still has a usable preset to render rather than
        // proposing int.MaxValue (which would render as "2147483647 m"
        // and snap-up to the largest preset only by accident).
        await Assert.That(AnchorRadiusHeuristic.Suggest(null, double.PositiveInfinity))
            .IsEqualTo(AnchorRadiusHeuristic.MaxSuggestedMeters);
    }

    // --- IsUsableDepth (now public) ----------------------------------
    // Single source of truth shared with DescribeSuggestion + Suggest;
    // pin a few cases so a future tweak is visible to consumers.

    [Test]
    public async Task IsUsableDepth_RejectsNonFiniteAndOutOfRange()
    {
        await Assert.That(AnchorRadiusHeuristic.IsUsableDepth(double.NaN)).IsFalse();
        await Assert.That(AnchorRadiusHeuristic.IsUsableDepth(double.PositiveInfinity)).IsFalse();
        await Assert.That(AnchorRadiusHeuristic.IsUsableDepth(double.NegativeInfinity)).IsFalse();
        await Assert.That(AnchorRadiusHeuristic.IsUsableDepth(0.0)).IsFalse();
        await Assert.That(AnchorRadiusHeuristic.IsUsableDepth(-1.0)).IsFalse();
        await Assert.That(AnchorRadiusHeuristic.IsUsableDepth(1500.0)).IsFalse();
        await Assert.That(AnchorRadiusHeuristic.IsUsableDepth(0.5)).IsTrue();
        await Assert.That(AnchorRadiusHeuristic.IsUsableDepth(6.0)).IsTrue();
        await Assert.That(AnchorRadiusHeuristic.IsUsableDepth(999.99)).IsTrue();
    }

    // --- DescribeSuggestion (eyebrow label) --------------------------
    // Same gate as Suggest. The exact format ("5x 6.0 m depth" / "from
    // last drop") is consumed by AnchorEditPanel's eyebrow; cross-call
    // invariant tests pin it so a multiplier change can't drift.

    [Test]
    public async Task DescribeSuggestion_UsableDepth_IncludesScopeAndDepth()
    {
        await Assert.That(AnchorRadiusHeuristic.DescribeSuggestion(6.0))
            .IsEqualTo("5x 6.0 m depth");
        await Assert.That(AnchorRadiusHeuristic.DescribeSuggestion(13.5))
            .IsEqualTo("5x 13.5 m depth");
    }

    [Test]
    public async Task DescribeSuggestion_NoDepth_FromLastDrop()
    {
        await Assert.That(AnchorRadiusHeuristic.DescribeSuggestion(null))
            .IsEqualTo("from last drop");
    }

    [Test]
    public async Task DescribeSuggestion_UnusableDepth_FromLastDrop()
    {
        // Same gate as Suggest - non-finite or out-of-range depth
        // routes to the fallback message so the eyebrow doesn't lie
        // about what the heuristic actually used.
        await Assert.That(AnchorRadiusHeuristic.DescribeSuggestion(double.NaN))
            .IsEqualTo("from last drop");
        await Assert.That(AnchorRadiusHeuristic.DescribeSuggestion(double.PositiveInfinity))
            .IsEqualTo("from last drop");
        await Assert.That(AnchorRadiusHeuristic.DescribeSuggestion(0.0))
            .IsEqualTo("from last drop");
        await Assert.That(AnchorRadiusHeuristic.DescribeSuggestion(-3.0))
            .IsEqualTo("from last drop");
        await Assert.That(AnchorRadiusHeuristic.DescribeSuggestion(1500.0))
            .IsEqualTo("from last drop");
    }

    [Test]
    public async Task ScopeMultiplier_IsWhole_SoIntCastInLabelIsLossless()
    {
        // The eyebrow renders ScopeMultiplier as "(int)5" -> "5".
        // If a future bump to 5.5 lands silently the label would
        // show "5x" while the heuristic uses 5.5x - a one-line
        // contradiction. Either the multiplier stays whole (this
        // test pins it) or the format string moves to "G3" so
        // the displayed value tracks the applied value.
        double mod = AnchorRadiusHeuristic.ScopeMultiplier % 1.0;
        await Assert.That(mod).IsEqualTo(0.0);
    }

    // --- Property-style continuity check -----------------------------
    // For a sweep across the typical-anchorage depth range, the
    // result must always land in [floor, ceiling]. Catches a
    // refactor that breaks the clamp at a boundary spot-checks
    // happen to miss.

    [Test]
    public async Task Suggest_AcrossDepthRange_AlwaysInClampBounds()
    {
        for (double d = 0.1; d < 60.0; d += 0.3)
        {
            var got = AnchorRadiusHeuristic.Suggest(d, 30.0);
            await Assert.That(got).IsGreaterThanOrEqualTo(AnchorRadiusHeuristic.MinSuggestedMeters);
            await Assert.That(got).IsLessThanOrEqualTo(AnchorRadiusHeuristic.MaxSuggestedMeters);
        }
    }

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
        double? anchorLat = null, double? anchorLon = null,
        double? ownLat = null, double? ownLon = null,
        double chain = 0, double? depth = null,
        double? tideNow = null, double? tideLow = null) =>
        new(peak, current, anchorLat, anchorLon, ownLat, ownLon, chain, depth, tideNow, tideLow);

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
    public async Task AutoParts_NoPluginRadii_UsesDistanceToPin()
    {
        var p = AnchorRadiusHeuristic.ComputeAutoParts(Inputs(
            anchorLat: 47.0, anchorLon: 8.0, ownLat: 47.001, ownLon: 8.0))!.Value;
        await Assert.That(p.Source).IsEqualTo(AnchorRadiusHeuristic.SwingSource.Distance);
        await Assert.That(p.SwingMeters)
            .IsCloseTo(GeoMath.HaversineMeters(47.0, 8.0, 47.001, 8.0), 1e-9);
    }

    [Test]
    public async Task AutoParts_MissingOwnFix_ReturnsNull()
    {
        var parts = AnchorRadiusHeuristic.ComputeAutoParts(Inputs(anchorLat: 47.0, anchorLon: 8.0));
        await Assert.That(parts.HasValue).IsFalse();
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
        await Assert.That(AnchorRadiusHeuristic.DescribeAuto(Parts(swing, tideDrop), 5))
            .IsEqualTo(expected);
    }

    [Test]
    [Arguments(AnchorRadiusHeuristic.SwingSource.Peak, "swing")]
    [Arguments(AnchorRadiusHeuristic.SwingSource.Chain, "rode")]
    [Arguments(AnchorRadiusHeuristic.SwingSource.Current, "current")]
    [Arguments(AnchorRadiusHeuristic.SwingSource.Distance, "current")]
    public async Task DescribeAuto_LabelFollowsSource(AnchorRadiusHeuristic.SwingSource source, string label)
    {
        await Assert.That(AnchorRadiusHeuristic.DescribeAuto(Parts(20, 0, source), 5))
            .IsEqualTo($"{label} 20 m + 5 m margin");
    }
}
