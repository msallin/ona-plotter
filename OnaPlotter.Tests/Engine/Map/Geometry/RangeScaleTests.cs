using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Map.Geometry;

/// <summary>
/// <see cref="RangeScale"/>: the pick (ladder step, width clamp, floor,
/// degenerate samples, labels); the camera sample is checked against the arc
/// along the parallel it measures.
/// </summary>
public class RangeScaleTests
{
    private const int Seed = 0x5CA1E;

    private static readonly RangeScale InMiles = new(Unit.NauticalMiles);

    private static RangeScalePick Pick(double sampleNm, double widthPx, double minPx) =>
        InMiles.Pick(sampleNm * 1852, widthPx, minPx);

    // --- ladder pick ---

    [Test]
    [Arguments(1.0, "1 nm")] // on an entry
    [Arguments(0.7, "0.5 nm")] // between two: the lower one
    [Arguments(750d, "500 nm")] // over the top entry
    public async Task Pick_TakesTheLadderEntryAtOrBelowTheSample(double sampleNm, string label)
    {
        await Assert.That(Pick(sampleNm, 200, 8).Label).IsEqualTo(label);
    }

    // --- width ---

    [Test]
    [Arguments(0.0027, "0.02 nm", 200.0)] // harbour zoom: 0.02 nm would be wider than the 200 px
    [Arguments(0.02, "0.02 nm", 200.0)] // exactly the floor
    [Arguments(1.7, "1 nm", 118.0)] // 1 nm of a 1.7 nm sample: round(200 / 1.7)
    public async Task Pick_ScalesTheBar_ButNeverPastTheSample(double sampleNm, string label, double widthPx)
    {
        var p = Pick(sampleNm, 200, 8);
        await Assert.That(p.Label).IsEqualTo(label);
        await Assert.That(p.WidthPx).IsEqualTo(widthPx);
    }

    [Test]
    public async Task Pick_AnExactLadderEntry_RendersTheFullSampleWidth()
    {
        await Assert.That(Pick(2.0, 200, 8).WidthPx).IsEqualTo(200.0);
    }

    [Test]
    public async Task Pick_HonoursTheMinPxFloor()
    {
        await Assert.That(Pick(100, 200, 8).WidthPx).IsEqualTo(200.0);
        // 500 nm of a 20000 nm sample is 5 px, floored to 8.
        await Assert.That(Pick(20000, 200, 8).WidthPx).IsEqualTo(8.0);
        await Assert.That(Pick(20000, 200, 12).WidthPx).IsEqualTo(12.0);
    }

    [Test]
    [Arguments(0.3, "0.2 nm", 133.0)]
    [Arguments(12.5, "10 nm", 160.0)]
    [Arguments(0.5000001, "0.5 nm", 200.0)]
    public async Task Pick_GivesTheStepLabelAndWidth(double sample, string label, double width)
    {
        // Computed outside the class.
        await Assert.That(Pick(sample, 200, 8)).IsEqualTo(new RangeScalePick(label, width));
    }

    [Test]
    public async Task Pick_RoundsAHalfPixelUp_AsMathRoundDoes()
    {
        // 2 nm of a 4 nm sample over 201 px is 100.5 px: Math.round gives
        // 101 where banker's rounding would give 100.
        await Assert.That(Pick(4, 201, 8).WidthPx).IsEqualTo(101.0);
        await Assert.That(Pick(4, 203, 8).WidthPx).IsEqualTo(102.0);
    }

    // --- degenerate samples ---

    [Test]
    [Arguments(0.0)]
    [Arguments(-1.0)]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task Pick_DegenerateSample_ReturnsTheFloorAtMinPx(double sample)
    {
        await Assert.That(Pick(sample, 200, 8)).IsEqualTo(new RangeScalePick("0.02 nm", 8));
    }

    // --- labels ---

    [Test]
    public async Task Labels_Below1_TrimTrailingZerosAndTheOrphanDot_From1Up_AreIntegers()
    {
        await Assert.That(Pick(0.5, 200, 8).Label).IsEqualTo("0.5 nm");
        await Assert.That(Pick(0.1, 200, 8).Label).IsEqualTo("0.1 nm");
        await Assert.That(Pick(0.05, 200, 8).Label).IsEqualTo("0.05 nm");
        await Assert.That(Pick(1.0, 200, 8).Label).IsEqualTo("1 nm");
        await Assert.That(Pick(5.0, 200, 8).Label).IsEqualTo("5 nm");
        await Assert.That(RangeScale.Label(0.0, Unit.NauticalMiles)).IsEqualTo("0 nm");
        await Assert.That(RangeScale.Label(0.25, Unit.NauticalMiles)).IsEqualTo("0.25 nm");
    }

    // --- camera sample ---

    [Test]
    public async Task SampleMeters_IsTheGreatCircleDistanceBetweenTheSampleEnds()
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
            double expected = 2 * Math.Asin(chord / 2) * 6_371_000;
            await Assert.That(RangeScale.SampleMeters(center, scale, 100)).IsEqualTo(expected).Within(expected * 1e-9);
        }
    }

    [Test]
    public async Task ForCamera_SamplesTheViewportCentre_WhateverTheRotation()
    {
        // Kiel Fjord at zoom 14: 200 px are about 0.6 nm, so the chip
        // shows 0.5 nm over round(200 * 0.5 / sample) px.
        var camera = new MapCamera(800, 600);
        camera.JumpTo(Projection.ToWorld(54.4, 10.2), 14, 0);
        double sample = RangeScale.SampleMeters(camera.Center, camera.Scale, RangeScale.SampleHalfPx);
        var pick = InMiles.ForCamera(camera);
        await Assert.That(pick).IsEqualTo(InMiles.Pick(sample, 200, 8));
        await Assert.That(pick.Label).IsEqualTo("0.5 nm");
        camera.SetBearing(135);
        await Assert.That(InMiles.ForCamera(camera)).IsEqualTo(pick);
    }

    [Test]
    public async Task InAnotherUnit_TheStepsAreRoundInThatOne()
    {
        // 1.7 nm are 3.15 km: 2 km is the step below.
        await Assert.That(new RangeScale(Unit.Kilometers).Pick(1.7 * 1852, 200, 8)).IsEqualTo(new RangeScalePick("2 km", 127));
        await Assert.That(Pick(1.7, 200, 8).Label).IsEqualTo("1 nm");
    }
}
