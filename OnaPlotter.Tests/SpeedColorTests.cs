using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>Pin the SOG -&gt; rgb(...) ramp at every boundary speed
/// the helm cares about, and the per-bucket palette the map renderer
/// indexes.</summary>
public class SpeedColorTests
{
    [Test]
    public async Task Rgb_NullSog_DefaultBlue()
    {
        await Assert.That(SpeedColor.Rgb(null)).IsEqualTo(SpeedColor.DefaultRgb);
    }

    [Test]
    public async Task Rgb_Stopped_StartOfBlueGreenSegment()
    {
        // 0 m/s -> t=0 in the first half: pure blue start (59,130,246).
        await Assert.That(SpeedColor.Rgb(0)).IsEqualTo("rgb(59,130,246)");
    }

    [Test]
    [Arguments(4.0, "rgb(34,197,94)")] // the seam between the two halves
    [Arguments(8.0, "rgb(234,179,8)")] // the end of the ramp
    [Arguments(20.0, "rgb(234,179,8)")] // clamped
    public async Task Rgb_FromTheGreenAnchorToYellow(double knots, string expected)
    {
        var ms = knots / Format.MsToKnots;
        await Assert.That(SpeedColor.Rgb(ms)).IsEqualTo(expected);
    }

    [Test]
    public async Task Rgb_DistinctBetweenAdjacentSpeeds()
    {
        // Sanity: 0 vs 5 m/s and 2 vs 8 m/s map to different colours.
        await Assert.That(SpeedColor.Rgb(0)).IsNotEqualTo(SpeedColor.Rgb(5));
        await Assert.That(SpeedColor.Rgb(2)).IsNotEqualTo(SpeedColor.Rgb(8));
    }

    // - Bucket --------------------------------------------------

    [Test]
    public async Task Bucket_Null_ZeroBucket()
    {
        await Assert.That(SpeedBuckets.Bucket(null)).IsEqualTo(0);
    }

    [Test]
    [Arguments(-1.0, 0)]      // negative (shouldn't happen but defensive)
    [Arguments(0.0, 0)]       // exactly 0 -> bucket 0
    [Arguments(0.5, 0)]       // below 1 -> bucket 0
    [Arguments(1.0, 1)]       // exactly threshold -> bucket 1
    [Arguments(1.5, 1)]
    [Arguments(2.0, 2)]
    [Arguments(2.9999, 2)]
    [Arguments(3.0, 3)]
    [Arguments(4.9999, 3)]
    [Arguments(5.0, 4)]
    [Arguments(7.9999, 4)]
    [Arguments(8.0, 5)]       // top bucket
    [Arguments(20.0, 5)]      // anything above the last threshold stays in top bucket
    public async Task Bucket_IsTheHighestThresholdReached(double sogMs, int expected)
    {
        await Assert.That(SpeedBuckets.Bucket(sogMs)).IsEqualTo(expected);
    }

    // - BucketPalette -------------------------------------------

    [Test]
    public async Task BucketPalette_OneColourPerBucket()
    {
        await Assert.That(SpeedColor.BucketPalette.Length).IsEqualTo(SpeedBuckets.Buckets.Length);
    }

    [Test]
    public async Task BucketPalette_EntryIsRampAtBucketLowerBound()
    {
        // Bucket 0 (stopped) is the blue ramp start; bucket 5 (>= 8 m/s,
        // ~15.5 kn) clamps at the yellow end.
        await Assert.That(SpeedColor.BucketPalette[0]).IsEqualTo("rgb(59,130,246)");
        await Assert.That(SpeedColor.BucketPalette[5]).IsEqualTo("rgb(234,179,8)");
        for (int i = 0; i < SpeedBuckets.Buckets.Length; i++)
        {
            await Assert.That(SpeedColor.BucketPalette[i])
                .IsEqualTo(SpeedColor.Rgb(SpeedBuckets.Buckets[i]));
        }
    }

    // - Night palette -------------------------------------------

    [Test]
    public async Task NightRgb_NullSog_NightDefault()
    {
        await Assert.That(SpeedColor.NightRgb(null)).IsEqualTo(SpeedColor.NightDefaultRgb);
    }

    [Test]
    public async Task NightRgb_RampAnchors()
    {
        // Stopped -> dim crimson; 4 kn -> the red seam; 8+ kn clamps at
        // the amber end.
        await Assert.That(SpeedColor.NightRgb(0)).IsEqualTo("rgb(110,30,45)");
        await Assert.That(SpeedColor.NightRgb(4.0 / Format.MsToKnots)).IsEqualTo("rgb(190,45,35)");
        await Assert.That(SpeedColor.NightRgb(8.0 / Format.MsToKnots)).IsEqualTo("rgb(235,120,45)");
        await Assert.That(SpeedColor.NightRgb(30)).IsEqualTo("rgb(235,120,45)");
    }

    [Test]
    public async Task NightPalette_StaysInTheRedFamily()
    {
        // Night vision: every bucket red-dominant, so no blue or green
        // track survives the switch to night mode.
        foreach (var rgb in SpeedColor.NightBucketPalette)
        {
            var c = rgb["rgb(".Length..^1].Split(',').Select(int.Parse).ToArray();
            await Assert.That(c[0] > c[1] && c[0] > c[2]).IsTrue();
        }
    }

    [Test]
    public async Task NightPalette_KeepsSpeedsDistinguishable()
    {
        await Assert.That(SpeedColor.NightBucketPalette.Length).IsEqualTo(SpeedBuckets.Buckets.Length);
        await Assert.That(SpeedColor.NightBucketPalette.Distinct().Count())
            .IsEqualTo(SpeedColor.BucketPalette.Distinct().Count());
    }

    [Test]
    public async Task PaletteFor_PicksByNightMode()
    {
        await Assert.That(SpeedColor.PaletteFor(false)).IsSameReferenceAs(SpeedColor.BucketPalette);
        await Assert.That(SpeedColor.PaletteFor(true)).IsSameReferenceAs(SpeedColor.NightBucketPalette);
    }
}
