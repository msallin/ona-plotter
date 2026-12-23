using OnaPlotter.Services.Bench;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Bench;

/// <summary>
/// Pins the scripted bake-off loop (<see cref="BenchScript"/>): the camera
/// keyframes of plan WP-F6a (pan 400 px / 2 s, zoom 13 -> 16 -> 13 / 4 s,
/// rotate 0 -> 360 / 6 s), the 200 seeded 1 Hz icons, the 5000-point
/// track, and determinism, since every engine must replay the same scene.
/// </summary>
public class BenchScriptTests
{
    private static readonly double LonPerPxAtBase = 360 / (256 * Math.Pow(2, 13));

    private static BenchCamera At(double seconds) => BenchScript.CameraAt(TimeSpan.FromSeconds(seconds));

    [Test]
    public async Task Cycle_IsTwelveSeconds()
    {
        await Assert.That(BenchScript.CycleDuration).IsEqualTo(TimeSpan.FromSeconds(12));
    }

    [Test]
    public async Task Start_IsCentreNorthUpAtBaseZoom()
    {
        var c = At(0);
        await Assert.That(c).IsEqualTo(new BenchCamera(BenchScript.CentreLat, BenchScript.CentreLon, 13, 0));
    }

    [Test]
    public async Task NegativeTime_ReadsAsStart()
    {
        await Assert.That(BenchScript.CameraAt(TimeSpan.FromSeconds(-3))).IsEqualTo(At(0));
    }

    [Test]
    [Arguments(0.5, 100.0)]
    [Arguments(1.0, 200.0)]
    [Arguments(2.0, 400.0)]
    [Arguments(5.0, 400.0)]
    [Arguments(11.9, 400.0)]
    public async Task EvenCycle_PansOutEastAt200PxPerSecond(double seconds, double expectedPx)
    {
        var c = At(seconds);
        await Assert.That(c.Lon - BenchScript.CentreLon).IsEqualTo(expectedPx * LonPerPxAtBase).Within(1e-12);
        await Assert.That(c.Lat).IsEqualTo(BenchScript.CentreLat);
    }

    [Test]
    [Arguments(12.0, 400.0)]
    [Arguments(13.0, 200.0)]
    [Arguments(14.0, 0.0)]
    [Arguments(20.0, 0.0)]
    public async Task OddCycle_PansBack(double seconds, double expectedPx)
    {
        await Assert.That(At(seconds).Lon - BenchScript.CentreLon).IsEqualTo(expectedPx * LonPerPxAtBase).Within(1e-12);
    }

    [Test]
    [Arguments(0.0, 13.0)]
    [Arguments(2.0, 13.0)]
    [Arguments(3.0, 14.5)]
    [Arguments(4.0, 16.0)]
    [Arguments(5.0, 14.5)]
    [Arguments(5.999, 13.0015)]
    [Arguments(6.0, 13.0)]
    [Arguments(9.0, 13.0)]
    public async Task Zoom_Goes13To16To13OverFourSeconds(double seconds, double expectedZoom)
    {
        await Assert.That(At(seconds).Zoom).IsEqualTo(expectedZoom).Within(1e-9);
    }

    [Test]
    [Arguments(0.0, 0.0)]
    [Arguments(5.9, 0.0)]
    [Arguments(6.0, 0.0)]
    [Arguments(7.5, 90.0)]
    [Arguments(9.0, 180.0)]
    [Arguments(11.0, 300.0)]
    public async Task Bearing_Rotates0To360OverSixSeconds(double seconds, double expectedDeg)
    {
        await Assert.That(At(seconds).BearingDeg).IsEqualTo(expectedDeg).Within(1e-9);
    }

    [Test]
    public async Task Bearing_StaysInHalfOpenRange_AndEndsNorthUp()
    {
        await Assert.That(At(11.9999).BearingDeg).IsLessThan(360.0);
        await Assert.That(At(12).BearingDeg).IsEqualTo(0.0);
    }

    [Test]
    public async Task Pattern_RepeatsEveryTwoCycles()
    {
        foreach (double s in new[] { 0.0, 1.3, 4.2, 8.8, 13.7, 23.9 })
            await Assert.That(At(s + 24)).IsEqualTo(At(s));
    }

    [Test]
    public async Task Loop_IsContinuous_NoJumps()
    {
        // Realistic use: a 60 s loop sampled every 10 ms (exact in
        // TimeSpan ticks). A teleport would make tile loading, not
        // rendering, dominate the frame times. Per step: zoom moves at most
        // 1.5 levels/s, bearing 60 deg/s, the pan 200 px/s.
        const double stepS = 0.01;
        var prev = At(0);
        for (int i = 1; i <= 6000; i++)
        {
            var c = BenchScript.CameraAt(TimeSpan.FromMilliseconds(i * 10));
            double dBearing = Math.Abs(c.BearingDeg - prev.BearingDeg);
            dBearing = Math.Min(dBearing, 360 - dBearing);
            await Assert.That(Math.Abs(c.Zoom - prev.Zoom)).IsLessThanOrEqualTo(1.5 * stepS + 1e-9);
            await Assert.That(dBearing).IsLessThanOrEqualTo(60 * stepS + 1e-9);
            await Assert.That(Math.Abs(c.Lon - prev.Lon)).IsLessThanOrEqualTo(200 * LonPerPxAtBase * stepS + 1e-12);
            prev = c;
        }
    }

    [Test]
    public async Task CameraTable_MatchesCameraAt()
    {
        var step = TimeSpan.FromMilliseconds(10);
        double[] table = BenchScript.PackCameraTable(step);
        await Assert.That(table.Length).IsEqualTo(2400 * 4);
        foreach (int i in new[] { 0, 150, 450, 1000, 2399 })
        {
            var c = BenchScript.CameraAt(step * i);
            await Assert.That(table[i * 4]).IsEqualTo(c.Lat);
            await Assert.That(table[i * 4 + 1]).IsEqualTo(c.Lon);
            await Assert.That(table[i * 4 + 2]).IsEqualTo(c.Zoom);
            await Assert.That(table[i * 4 + 3]).IsEqualTo(c.BearingDeg);
        }
    }

    [Test]
    public async Task CameraTable_RejectsNonPositiveStep()
    {
        await Assert.That(() => BenchScript.PackCameraTable(TimeSpan.Zero)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => BenchScript.PackCameraTable(TimeSpan.FromMilliseconds(-1))).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Labels_AreTwoHundredDistinctNonEmptyNames()
    {
        string[] labels = BenchScript.Labels();
        await Assert.That(labels.Length).IsEqualTo(BenchScript.IconCount);
        await Assert.That(labels.Distinct().Count()).IsEqualTo(labels.Length);
        await Assert.That(labels.All(l => l.Length > 0)).IsTrue();
        await Assert.That(labels[0]).IsEqualTo("NORTH STAR 001");
        await Assert.That(labels[77]).IsEqualTo("CABO DE ORTEGAL 078");
    }

    [Test]
    public async Task Icons_PackedStrideFour_LabelIndexIsIconIndex()
    {
        double[] icons = BenchScript.IconsAt(0);
        await Assert.That(icons.Length).IsEqualTo(BenchScript.IconCount * BenchScript.IconStride);
        for (int i = 0; i < BenchScript.IconCount; i++)
        {
            await Assert.That(icons[i * 4 + 3]).IsEqualTo((double)i);
            await Assert.That(icons[i * 4 + 2]).IsGreaterThanOrEqualTo(0.0).And.IsLessThan(360.0);
        }
    }

    [Test]
    public async Task Icons_AreDeterministic()
    {
        await Assert.That(BenchScript.IconsAt(7)).IsEquivalentTo(BenchScript.IconsAt(7));
    }

    [Test]
    public async Task Icons_GoldenFirstIcon_PinsTheSeededScene()
    {
        // A changed PRNG, seed or motion model is a different scene and
        // makes committed bench JSON incomparable: this must fail then.
        double[] icons = BenchScript.IconsAt(0);
        // Tolerance, not exact digits: Math.Sin / Cos may differ in the
        // last ulp between x64 and WASM.
        await Assert.That(icons[0]).IsEqualTo(43.22411308779117).Within(1e-9);
        await Assert.That(icons[1]).IsEqualTo(-7.64656971257251).Within(1e-9);
        await Assert.That(icons[2]).IsEqualTo(100.29640689184993).Within(1e-7);
    }

    [Test]
    public async Task Icons_MoveAndTurnEveryTick()
    {
        double[] a = BenchScript.IconsAt(10), b = BenchScript.IconsAt(11);
        int headingChanged = 0;
        for (int i = 0; i < BenchScript.IconCount; i++)
            if (a[i * 4 + 2] != b[i * 4 + 2]) headingChanged++;
        await Assert.That(headingChanged).IsEqualTo(BenchScript.IconCount);
    }

    [Test]
    public async Task Icons_NeverExceedMaxSpeedPerTick()
    {
        // Chord of the turning circle <= arc = v * 1 s <= 20 kn * 1 s.
        double maxM = BenchScript.IconMaxSpeedKn * 1852 / 3600 + 1e-6;
        double cosLat = Math.Cos(BenchScript.CentreLat * Math.PI / 180);
        for (int tick = 0; tick < 60; tick++)
        {
            double[] a = BenchScript.IconsAt(tick), b = BenchScript.IconsAt(tick + 1);
            for (int i = 0; i < BenchScript.IconCount; i++)
            {
                double dn = (b[i * 4] - a[i * 4]) * 111_320;
                double de = (b[i * 4 + 1] - a[i * 4 + 1]) * 111_320 * cosLat;
                await Assert.That(Math.Sqrt(dn * dn + de * de)).IsLessThanOrEqualTo(maxM);
            }
        }
    }

    [Test]
    public async Task Icons_StayInsideTheSceneForAThirtyMinuteSoak()
    {
        // Box half-size plus the largest circle diameter (20 kn at
        // 0.5 deg/s: r = v / w ~ 1.18 km).
        double r = BenchScript.IconMaxSpeedKn * 1852 / 3600 / (BenchScript.IconMinTurnDegPerS * Math.PI / 180);
        double limitM = BenchScript.IconBoxHalfNm * 1852 + 2 * r;
        double cosLat = Math.Cos(BenchScript.CentreLat * Math.PI / 180);
        foreach (int tick in new[] { 0, 1, 59, 600, 1799, 1800 })
        {
            double[] icons = BenchScript.IconsAt(tick);
            for (int i = 0; i < BenchScript.IconCount; i++)
            {
                double n = Math.Abs(icons[i * 4] - BenchScript.CentreLat) * 111_320;
                double e = Math.Abs(icons[i * 4 + 1] - BenchScript.CentreLon) * 111_320 * cosLat;
                await Assert.That(Math.Max(n, e)).IsLessThanOrEqualTo(limitM);
            }
        }
    }

    [Test]
    public async Task Icons_RejectNegativeTick()
    {
        await Assert.That(() => BenchScript.IconsAt(-1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => BenchScript.IconsAt(-1, new double[BenchScript.IconCount * BenchScript.IconStride]))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Icons_IntoABuffer_MatchTheArray()
    {
        var buffer = new double[BenchScript.IconCount * BenchScript.IconStride + 3];
        buffer.AsSpan().Fill(-1);

        BenchScript.IconsAt(42, buffer);

        await Assert.That(buffer.AsSpan(0, BenchScript.IconCount * BenchScript.IconStride).ToArray())
            .IsEquivalentTo(BenchScript.IconsAt(42), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(buffer[^1]).IsEqualTo(-1.0);
    }

    [Test]
    public async Task Icons_IntoABuffer_AllocateNothing()
    {
        // The 1 Hz push reuses one buffer for the whole run.
        var buffer = new double[BenchScript.IconCount * BenchScript.IconStride];
        BenchScript.IconsAt(0, buffer);

        long allocated = Allocations.MinOf(() =>
        {
            for (int tick = 1; tick <= 100; tick++) BenchScript.IconsAt(tick, buffer);
        });

        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task Icons_IntoAShortBuffer_Throw()
    {
        await Assert.That(() => BenchScript.IconsAt(0, new double[BenchScript.IconCount * BenchScript.IconStride - 1]))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Track_IsFiveThousandLonLatPoints_AroundTheCentre()
    {
        var (lonLat, bucket) = BenchScript.Track();
        await Assert.That(lonLat.Length).IsEqualTo(BenchScript.TrackPointCount * 2);
        await Assert.That(bucket.Length).IsEqualTo(BenchScript.TrackPointCount);
        // lon first: every even entry is near the centre longitude, every
        // odd entry near the centre latitude (they differ by ~50 deg, so a
        // swapped order fails loudly).
        for (int k = 0; k < BenchScript.TrackPointCount; k++)
        {
            await Assert.That(Math.Abs(lonLat[k * 2] - BenchScript.CentreLon)).IsLessThan(0.1);
            await Assert.That(Math.Abs(lonLat[k * 2 + 1] - BenchScript.CentreLat)).IsLessThan(0.1);
        }
    }

    [Test]
    public async Task Track_UsesEverySpeedBucket()
    {
        var (_, bucket) = BenchScript.Track();
        await Assert.That(bucket.Distinct().OrderBy(b => b).ToArray())
            .IsEquivalentTo(Enumerable.Range(0, SpeedBuckets.Buckets.Length).Select(i => (byte)i).ToArray());
    }

    [Test]
    public async Task Track_IsDeterministic()
    {
        var a = BenchScript.Track();
        var b = BenchScript.Track();
        await Assert.That(a.LonLat).IsEquivalentTo(b.LonLat);
        await Assert.That(a.Bucket).IsEquivalentTo(b.Bucket);
    }
}
