using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Geometry;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine.Map.Geometry;

/// <summary>
/// <see cref="RangeScale"/>. The pick cases port <c>rangeScale.test.js</c>
/// one for one (ladder pick, width clamp, floor, degenerate samples,
/// labels); the camera sample is checked against the arc along the
/// parallel it measures.
/// </summary>
public class RangeScaleTests
{
    private const int Seed = 0x5CA1E;

    // --- rangeScale.test.js: ladder pick ---

    [Test]
    public async Task Pick_OnALadderEntry_PicksIt()
    {
        var p = RangeScale.Pick(1.0, 200, 8);
        await Assert.That(p.NiceNm).IsEqualTo(1.0);
        await Assert.That(p.Label).IsEqualTo("1 nm");
    }

    [Test]
    public async Task Pick_BetweenEntries_PicksTheLowerNeighbour()
    {
        var p = RangeScale.Pick(0.7, 200, 8);
        await Assert.That(p.NiceNm).IsEqualTo(0.5);
        await Assert.That(p.Label).IsEqualTo("0.5 nm");
    }

    [Test]
    public async Task Pick_VeryLargeSample_SticksAtTheTopEntry()
    {
        var p = RangeScale.Pick(750, 200, 8);
        await Assert.That(p.NiceNm).IsEqualTo(500.0);
        await Assert.That(p.Label).IsEqualTo("500 nm");
    }

    [Test]
    public async Task Ladder_IsStrictlyAscending_AndTheChartplotterSteps()
    {
        double[] expected = [0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 20, 50, 100, 200, 500];
        await Assert.That(RangeScale.LadderNm.ToArray()).IsEquivalentTo(expected, CollectionOrdering.Matching);
        for (int i = 1; i < RangeScale.LadderNm.Length; i++)
            await Assert.That(RangeScale.LadderNm[i]).IsGreaterThan(RangeScale.LadderNm[i - 1]);
    }

    // --- rangeScale.test.js: width ---

    [Test]
    public async Task Pick_BelowTheFloor_PicksTheFloor_ButCapsTheWidthAtTheSample()
    {
        // Harbour zoom: 200 px cover 0.0027 nm (5 m); 0.02 nm would be
        // wider than the sample, so the bar stops at 200 px.
        var p = RangeScale.Pick(0.0027, 200, 8);
        await Assert.That(p.NiceNm).IsEqualTo(0.02);
        await Assert.That(p.WidthPx).IsEqualTo(200.0);
    }

    [Test]
    public async Task Pick_AtTheFloorExactly_RendersFullWidth()
    {
        var p = RangeScale.Pick(0.02, 200, 8);
        await Assert.That(p.NiceNm).IsEqualTo(0.02);
        await Assert.That(p.WidthPx).IsEqualTo(200.0);
    }

    [Test]
    public async Task Pick_ScalesTheBarByNiceOverSample()
    {
        // 1 nm of a 1.7 nm sample: round(200 / 1.7) = 118 px.
        var p = RangeScale.Pick(1.7, 200, 8);
        await Assert.That(p.NiceNm).IsEqualTo(1.0);
        await Assert.That(p.WidthPx).IsEqualTo(118.0);
    }

    [Test]
    public async Task Pick_AnExactLadderEntry_RendersTheFullSampleWidth()
    {
        await Assert.That(RangeScale.Pick(2.0, 200, 8).WidthPx).IsEqualTo(200.0);
    }

    [Test]
    public async Task Pick_HonoursTheMinPxFloor()
    {
        await Assert.That(RangeScale.Pick(100, 200, 8).WidthPx).IsEqualTo(200.0);
        // 500 nm of a 20000 nm sample is 5 px, floored to 8.
        await Assert.That(RangeScale.Pick(20000, 200, 8).WidthPx).IsEqualTo(8.0);
        await Assert.That(RangeScale.Pick(20000, 200, 12).WidthPx).IsEqualTo(12.0);
    }

    [Test]
    [Arguments(0.3, 0.2, "0.2 nm", 133.0)]
    [Arguments(12.5, 10.0, "10 nm", 160.0)]
    [Arguments(0.5000001, 0.5, "0.5 nm", 200.0)]
    public async Task Pick_MatchesPickRangeScaleJs(double sample, double nice, string label, double width)
    {
        // Printed by node from rangeScale.js.
        await Assert.That(RangeScale.Pick(sample, 200, 8)).IsEqualTo(new RangeScalePick(nice, label, width));
    }

    [Test]
    public async Task Pick_RoundsAHalfPixelUp_AsMathRoundDoes()
    {
        // 2 nm of a 4 nm sample over 201 px is 100.5 px: Math.round gives
        // 101 where banker's rounding would give 100.
        await Assert.That(RangeScale.Pick(4, 201, 8).WidthPx).IsEqualTo(101.0);
        await Assert.That(RangeScale.Pick(4, 203, 8).WidthPx).IsEqualTo(102.0);
    }

    // --- rangeScale.test.js: degenerate samples ---

    [Test]
    [Arguments(0.0)]
    [Arguments(-1.0)]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task Pick_DegenerateSample_ReturnsTheFloorAtMinPx(double sample)
    {
        await Assert.That(RangeScale.Pick(sample, 200, 8)).IsEqualTo(new RangeScalePick(0.02, "0.02 nm", 8));
    }

    // --- rangeScale.test.js: labels ---

    [Test]
    public async Task Labels_Below1_TrimTrailingZerosAndTheOrphanDot_From1Up_AreIntegers()
    {
        await Assert.That(RangeScale.Pick(0.5, 200, 8).Label).IsEqualTo("0.5 nm");
        await Assert.That(RangeScale.Pick(0.1, 200, 8).Label).IsEqualTo("0.1 nm");
        await Assert.That(RangeScale.Pick(0.05, 200, 8).Label).IsEqualTo("0.05 nm");
        await Assert.That(RangeScale.Pick(1.0, 200, 8).Label).IsEqualTo("1 nm");
        await Assert.That(RangeScale.Pick(5.0, 200, 8).Label).IsEqualTo("5 nm");
        await Assert.That(RangeScale.Label(0.0)).IsEqualTo("0 nm");
        await Assert.That(RangeScale.Label(0.25)).IsEqualTo("0.25 nm");
    }

    [Test]
    public async Task Pick_ReturnsOneSharedLabelPerStep_AndAllocatesNothing()
    {
        await Assert.That(ReferenceEquals(RangeScale.Pick(0.7, 200, 8).Label, RangeScale.Pick(0.9, 200, 8).Label)).IsTrue();
        double sample = 0.01;
        await Assert.That(Allocations.MinOf(() => RangeScale.Pick(sample *= 1.1, 200, 8))).IsEqualTo(0L);
    }

    // --- camera sample (leafletInterop.js computeNiceScale) ---

    [Test]
    public async Task SampleNm_IsTheGreatCircleDistanceBetweenTheSampleEnds()
    {
        // The two ends are 100 px west and east of the centre on its
        // parallel; their great-circle distance comes here from the chord
        // between their unit vectors, independently of the haversine.
        var rng = new Random(Seed);
        for (int i = 0; i < 500; i++)
        {
            double lat = rng.NextDouble() * 160 - 80;
            double zoom = 2 + rng.NextDouble() * 20;
            double scale = MapCamera.TileSizePx * Math.Pow(2, zoom);
            double lon = rng.NextDouble() * 360 - 180;
            var center = Projection.ToWorld(lat, lon);
            var (centerLat, _) = Projection.ToLatLon(center);
            double halfLon = 100 / scale * 2 * Math.PI;
            double phi = centerLat * Math.PI / 180;
            // Both ends at latitude phi, longitudes -halfLon and +halfLon
            // about the centre: the chord is 2 cos(phi) sin(halfLon).
            double chord = 2 * Math.Cos(phi) * Math.Sin(halfLon);
            double expectedNm = 2 * Math.Asin(chord / 2) * 6_371_000 / 1852;
            await Assert.That(RangeScale.SampleNm(center, scale, 100)).IsEqualTo(expectedNm).Within(expectedNm * 1e-9);
        }
    }

    [Test]
    public async Task ForCamera_SamplesTheViewportCentre_WhateverTheRotation()
    {
        // Kiel Fjord at zoom 14: 200 px are about 0.6 nm, so the chip
        // shows 0.5 nm over round(200 * 0.5 / sample) px.
        var camera = new MapCamera(800, 600);
        camera.JumpTo(Projection.ToWorld(54.4, 10.2), 14, 0);
        double sample = RangeScale.SampleNm(camera.Center, camera.Scale, RangeScale.SampleHalfPx);
        var pick = RangeScale.ForCamera(camera);
        await Assert.That(pick).IsEqualTo(RangeScale.Pick(sample, 200, 8));
        await Assert.That(pick.NiceNm).IsEqualTo(0.5);
        camera.SetBearing(135);
        await Assert.That(RangeScale.ForCamera(camera)).IsEqualTo(pick);
        await Assert.That(Allocations.MinOf(() => RangeScale.ForCamera(camera))).IsEqualTo(0L);
    }
}
