using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Map.Geometry;

/// <summary>
/// <see cref="RangeScale"/>: the pick (ladder step, bar width, degenerate
/// samples, labels); the camera sample is checked against the length of the
/// parallel it spans.
/// </summary>
public class RangeScaleTests
{
    private const int Seed = 0x5CA1E;

    private static readonly RangeScale InMiles = new(UnitSystem.NauticalMetric);

    private static RangeScalePick Pick(double sampleNm, double widthPx) => InMiles.Pick(sampleNm * 1852, widthPx);

    // --- ladder pick ---

    [Test]
    [Arguments(1.0, "1 nm")] // on an entry
    [Arguments(0.7, "0.5 nm")] // between two: the lower one
    [Arguments(0.02, "0.02 nm")] // the first step in miles
    [Arguments(0.015, "20 m")] // short of it: metres
    [Arguments(20000d, "10000 nm")] // over the top entry
    public async Task Pick_TakesTheLadderEntryAtOrBelowTheSample(double sampleNm, string label)
    {
        await Assert.That(Pick(sampleNm, 200).Label).IsEqualTo(label);
    }

    // --- width ---

    [Test]
    [Arguments(0.0027, "5 m", 200.0)] // 5.0004 m
    [Arguments(0.015, "20 m", 144.0)] // 27.78 m
    [Arguments(0.3, "0.2 nm", 133.0)]
    [Arguments(0.5000001, "0.5 nm", 200.0)]
    [Arguments(1.7, "1 nm", 118.0)]
    [Arguments(2.0, "2 nm", 200.0)] // an exact entry spans the whole sample
    [Arguments(12.5, "10 nm", 160.0)]
    [Arguments(20000d, "10000 nm", 100.0)]
    public async Task Pick_GivesTheStepLabelAndWidth(double sample, string label, double width)
    {
        // Computed outside the class.
        await Assert.That(Pick(sample, 200)).IsEqualTo(new RangeScalePick(label, width));
    }

    [Test]
    public async Task Pick_UpToTheTopStep_TheBarIsFromTwoFifthsOfTheSampleToAllOfIt()
    {
        foreach (var units in new[] { UnitSystem.NauticalMetric, UnitSystem.NauticalImperialUs, UnitSystem.Metric, UnitSystem.ImperialUs })
        {
            var scale = new RangeScale(units);
            double top = units.Distance.ToSi(10000);
            for (double meters = 1; meters <= top; meters *= 1.01)
            {
                await Assert.That(scale.Pick(meters, 200).WidthPx).IsBetween(80, 200);
            }
        }
    }

    [Test]
    public async Task Pick_RoundsAHalfPixelUp_AsMathRoundDoes()
    {
        // 2 nm of a 4 nm sample over 201 px is 100.5 px: Math.round gives
        // 101 where banker's rounding would give 100.
        await Assert.That(Pick(4, 201).WidthPx).IsEqualTo(101.0);
        await Assert.That(Pick(4, 203).WidthPx).IsEqualTo(102.0);
    }

    // --- degenerate samples ---

    [Test]
    [Arguments(0.0)]
    [Arguments(-1.0)]
    [Arguments(0.00001)] // below the first step
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task Pick_DegenerateSample_ReturnsTheFirstStepAtMinPx(double sample)
    {
        await Assert.That(Pick(sample, 200)).IsEqualTo(new RangeScalePick("0.1 m", RangeScale.MinPx));
    }

    [Test]
    public async Task Pick_ASampleOfExactlyTheFirstStep_SpansIt()
    {
        await Assert.That(Pick(0.1 / 1852, 200)).IsEqualTo(new RangeScalePick("0.1 m", 200));
    }

    // --- labels ---

    [Test]
    public async Task Labels_Below1_TrimTrailingZerosAndTheOrphanDot_From1Up_AreIntegers()
    {
        await Assert.That(Pick(0.5, 200).Label).IsEqualTo("0.5 nm");
        await Assert.That(Pick(0.1, 200).Label).IsEqualTo("0.1 nm");
        await Assert.That(Pick(0.05, 200).Label).IsEqualTo("0.05 nm");
        await Assert.That(Pick(1.0, 200).Label).IsEqualTo("1 nm");
        await Assert.That(Pick(5.0, 200).Label).IsEqualTo("5 nm");
        await Assert.That(RangeScale.Label(0.0, Unit.NauticalMiles)).IsEqualTo("0 nm");
        await Assert.That(RangeScale.Label(0.25, Unit.NauticalMiles)).IsEqualTo("0.25 nm");
    }

    // --- camera sample ---

    [Test]
    public async Task SampleMeters_IsTheLengthOfTheParallelTheBarSpans()
    {
        var rng = new Random(Seed);
        for (int i = 0; i < 500; i++)
        {
            double lat = rng.NextDouble() * 160 - 80;
            double zoom = rng.NextDouble() * 24;
            double scale = MapCamera.TileSizePx * Math.Pow(2, zoom);
            var center = Projection.ToWorld(lat, rng.NextDouble() * 360 - 180);
            // 200 px of a parallel that is as long as the world is wide.
            double expected = 200 / scale * 2 * Math.PI * 6_371_000 * Math.Cos(lat * Math.PI / 180);
            await Assert.That(RangeScale.SampleMeters(center, scale, 100)).IsEqualTo(expected).Within(expected * 1e-9);
        }
    }

    // Harbour zooms, where 200 px are a few metres.
    [Test]
    [Arguments(20, 0.0, "20 m")]
    [Arguments(22, 0.0, "5 m")]
    [Arguments(24, 0.0, "1 m")]
    [Arguments(20, 52.0, "10 m")]
    public async Task ForCamera_InAHarbour_CountsInMetres(int zoom, double lat, string label)
    {
        var camera = new MapCamera(800, 600);
        camera.JumpTo(Projection.ToWorld(lat, 10), zoom, 0);
        await Assert.That(InMiles.ForCamera(camera).Label).IsEqualTo(label);
    }

    [Test]
    [Arguments(20, 0.0)]
    [Arguments(22, 0.0)]
    [Arguments(24, 0.0)]
    [Arguments(20, 52.0)]
    [Arguments(22, 52.0)]
    [Arguments(24, 52.0)]
    [Arguments(0, 0.0)]
    [Arguments(1, 52.0)]
    public async Task ForCamera_TheBarSpansTheDistanceItNames_AtEveryZoom(int zoom, double lat)
    {
        var camera = new MapCamera(800, 600);
        camera.JumpTo(Projection.ToWorld(lat, 10), zoom, 0);
        // The parallel's length over the world's width in px at this zoom.
        double metersPerPx = 2 * Math.PI * 6_371_000 * Math.Cos(lat * Math.PI / 180) / (256 * Math.Pow(2, zoom));
        foreach (var units in new[] { UnitSystem.NauticalMetric, UnitSystem.NauticalImperialUs, UnitSystem.Metric })
        {
            var (label, widthPx) = new RangeScale(units).ForCamera(camera);
            await Assert.That(widthPx).IsEqualTo(Meters(label) / metersPerPx).Within(0.5);
        }
    }

    private static double Meters(string label)
    {
        var parts = label.Split(' ');
        var unit = new[] { Unit.Meters, Unit.Feet, Unit.NauticalMiles, Unit.Kilometers }.Single(u => u.Symbol == parts[1]);
        return unit.ToSi(double.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture));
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
        await Assert.That(pick).IsEqualTo(InMiles.Pick(sample, 200));
        await Assert.That(pick.Label).IsEqualTo("0.5 nm");
        camera.SetBearing(135);
        await Assert.That(InMiles.ForCamera(camera)).IsEqualTo(pick);
    }

    [Test]
    public async Task InAnotherUnit_TheStepsAreRoundInThatOne()
    {
        // 1.7 nm are 3.15 km: 2 km is the step below.
        await Assert.That(new RangeScale(UnitSystem.Metric).Pick(1.7 * 1852, 200)).IsEqualTo(new RangeScalePick("2 km", 127));
        // Feet up to 100, as 0.02 mi is 32 m.
        await Assert.That(new RangeScale(UnitSystem.ImperialUs).Pick(31, 200).Label).IsEqualTo("100 ft");
        await Assert.That(Pick(1.7, 200).Label).IsEqualTo("1 nm");
    }
}
