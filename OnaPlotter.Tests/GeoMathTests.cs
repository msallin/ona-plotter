using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="GeoMath"/>, with the nullable COG and SOG paths of
/// <see cref="GeoMath.VectorEnd"/>.
/// </summary>
public class GeoMathTests
{
    private const double Epsilon = 1e-6;

    [Test]
    [Arguments(10.0, 10.5, 0.5)]
    [Arguments(179.9, -179.9, 0.2)]
    [Arguments(-179.9, 179.9, -0.2)]
    [Arguments(0.0, 180.0, -180.0)]
    [Arguments(0.0, -180.0, -180.0)]
    [Arguments(-180.0, 180.0, 0.0)]
    [Arguments(0.0, 540.0, -180.0)]
    [Arguments(0.0, -540.0, -180.0)]
    [Arguments(400.0, -170.0, 150.0)]     // below -540
    [Arguments(-170.0, 400.0, -150.0)]
    [Arguments(0.0, 1e9, -80.0)]
    [Arguments(0.0, -1e9, 80.0)]
    [Arguments(double.NaN, 0.0, double.NaN)]
    [Arguments(0.0, double.PositiveInfinity, double.NaN)]
    public async Task LongitudeDelta_IsTheShortWayRound(double from, double to, double expected)
    {
        await Assert.That(GeoMath.LongitudeDelta(from, to)).IsEqualTo(expected).Within(1e-9);
    }

    // Wide enough bounds for a sphere in place of the ellipsoid.
    [Test]
    [Arguments(48.0, -123.0, 48.0, -123.0, 0, 0)]
    [Arguments(0.0, 0.0, 1.0, 0.0, 111_100, 111_300)]                  // a degree of latitude
    [Arguments(0.0, 179.0, 0.0, -179.0, 220_000, 225_000)]             // the short way over the date line
    [Arguments(0.0, 0.0, 0.0, 180.0, 20_014_000, 20_016_000)]          // half way round
    public async Task HaversineMeters_OfKnownDistances(
        double lat1, double lon1, double lat2, double lon2, int min, int max) =>
        await Assert.That(GeoMath.HaversineMeters(lat1, lon1, lat2, lon2)).IsBetween(min, max);

    [Test]
    [Arguments(48.0, -123.0, 49.0, -123.0, 0.0)]
    [Arguments(0.0, 0.0, 0.0, 1.0, 90.0)]
    [Arguments(48.0, -123.0, 47.0, -123.0, 180.0)]
    [Arguments(0.0, 0.0, 0.0, -1.0, 270.0)]
    [Arguments(0.0, -175.0, 0.0, 175.0, 270.0)]     // the short way over the date line
    [Arguments(0.0, 175.0, 0.0, -175.0, 90.0)]
    public async Task BearingDeg_OfTheCardinalDirections(double lat1, double lon1, double lat2, double lon2, double expected)
    {
        await Assert.That(GeoMath.BearingDeg(lat1, lon1, lat2, lon2)).IsCloseTo(expected, Epsilon);
    }

    [Test]
    [Arguments(54.5, 11.2, -33.9, 151.2)]
    [Arguments(0.0, 179.9, 0.1, -179.9)]
    [Arguments(80.0, -90.0, -80.0, 90.5)]
    public async Task HaversineMeters_IsTheSameBothWays(double lat1, double lon1, double lat2, double lon2) =>
        await Assert.That(GeoMath.HaversineMeters(lat1, lon1, lat2, lon2))
            .IsEqualTo(GeoMath.HaversineMeters(lat2, lon2, lat1, lon1)).Within(1e-3);

    [Test]
    [Arguments(10.0, 10.0)]     // Through a point on the way.
    [Arguments(-25.0, 28.0)]    // Far off to the side.
    public async Task HaversineMeters_ByWayOfAThirdPointIsNoShorter(double lat, double lon)
    {
        double direct = GeoMath.HaversineMeters(0, 0, 20, 20);
        double around = GeoMath.HaversineMeters(0, 0, lat, lon) + GeoMath.HaversineMeters(lat, lon, 20, 20);

        await Assert.That(direct).IsLessThanOrEqualTo(around);
    }

    [Test]
    public async Task BearingDeg_AlwaysInZeroToThreeSixtyRange()
    {
        // Property: regardless of where two points are, BearingDeg
        // wraps into [0, 360). A bare atan2+%360 can return -180; the
        // +360 added before % is what this pins.
        var rng = new Random(unchecked((int)0xCA_FE_BA_BE));
        for (int i = 0; i < 200; i++)
        {
            double lat1 = rng.NextDouble() * 180 - 90;
            double lon1 = rng.NextDouble() * 360 - 180;
            double lat2 = rng.NextDouble() * 180 - 90;
            double lon2 = rng.NextDouble() * 360 - 180;
            double b = GeoMath.BearingDeg(lat1, lon1, lat2, lon2);
            await Assert.That(b).IsGreaterThanOrEqualTo(0);
            await Assert.That(b).IsLessThan(360);
        }
    }

    [Test]
    public async Task BearingDeg_SamePoint_ReturnsZero()
    {
        // atan2(0, 0) is 0; pin so a refactor can't introduce NaN here.
        await Assert.That(GeoMath.BearingDeg(46.4, 6.5, 46.4, 6.5)).IsEqualTo(0.0);
    }

    [Test]
    public async Task BearingDeg_FromNorthPole_PointsSouthOnEveryMeridian()
    {
        // At the pole every direction is south; atan2 must still return a
        // finite value in [0, 360) rather than NaN.
        for (double lon = -180; lon <= 180; lon += 45)
        {
            double b = GeoMath.BearingDeg(90.0, 0.0, 45.0, lon);
            await Assert.That(double.IsFinite(b)).IsTrue();
            await Assert.That(b).IsGreaterThanOrEqualTo(0);
            await Assert.That(b).IsLessThan(360);
        }
    }

    [Test]
    public async Task DestPoint_Roundtrip_ReturnsApproximateOriginal()
    {
        // Walk 1 km north from a known fix; the destination's lat
        // should be measurably higher and its lon unchanged. Walking
        // back south 1 km from the destination should land within a
        // metre or two of the start (rounded to 8 decimal places).
        var (lat2, lon2) = GeoMath.DestPoint(48.0, -123.0, bearingRad: 0, distMeters: 1000);
        await Assert.That(lat2).IsGreaterThan(48.0);
        await Assert.That(Math.Abs(lon2 - (-123.0))).IsLessThan(1e-9);

        var (latBack, lonBack) = GeoMath.DestPoint(lat2, lon2, bearingRad: Math.PI, distMeters: 1000);
        await Assert.That(Math.Abs(latBack - 48.0)).IsLessThan(1e-7);
        await Assert.That(Math.Abs(lonBack - (-123.0))).IsLessThan(1e-9);
    }

    // A boat at anchor, or one that tells no course or speed, has no vector:
    // a missing course taken as 0 would draw one due north.
    [Test]
    [Arguments(0.0, 0.05)]
    [Arguments(null, 5.0)]
    [Arguments(0.0, null)]
    public async Task VectorEnd_WithoutAWayToGo_IsNone(double? cog, double? sog) =>
        await Assert.That(GeoMath.VectorEnd(48.0, -123.0, cog, sog)).IsNull();

    [Test]
    public async Task VectorEnd_AtSpeedThreshold_ReturnsNonNull()
    {
        // Below 0.1 m/s there is no vector; at exactly 0.1 there is.
        var v = GeoMath.VectorEnd(48.0, -123.0, cogRad: 0, sogMs: 0.1);
        await Assert.That(v).IsNotNull();
    }

    [Test]
    public async Task VectorEnd_DefaultMinutes_TenMinuteHorizon()
    {
        // 5 m/s for 10 min = 3000 m north = ~0.027 deg of latitude.
        var v = GeoMath.VectorEnd(48.0, -123.0, cogRad: 0, sogMs: 5.0);
        await Assert.That(v).IsNotNull();
        var (vLat, _) = v!.Value;
        // 3000 m at this latitude is roughly 0.027 deg; tolerate a
        // small absolute error from spherical math.
        await Assert.That(vLat).IsBetween(48.025, 48.030);
    }

    [Test]
    public async Task VectorEnd_ExplicitMinutes_OverridesDefault()
    {
        // Pass 5 minutes; expected reach = 5 m/s * 5 min = 1500 m
        // (half the default-10-minute case above).
        var v10 = GeoMath.VectorEnd(48.0, -123.0, cogRad: 0, sogMs: 5.0, minutes: 10.0);
        var v5 = GeoMath.VectorEnd(48.0, -123.0, cogRad: 0, sogMs: 5.0, minutes: 5.0);
        await Assert.That(v10).IsNotNull();
        await Assert.That(v5).IsNotNull();
        // 5-minute reach should be roughly half the 10-minute reach
        // in latitude delta (small-angle linearisation; the spherical
        // term contributes less than 0.001 deg of error here).
        double d10 = v10!.Value.Lat - 48.0;
        double d5 = v5!.Value.Lat - 48.0;
        await Assert.That(d5 / d10).IsBetween(0.499, 0.501);
    }

    [Test]
    public async Task VectorEnd_NullOrInvalidMinutes_FallsBackToDefault()
    {
        // null -> default; 0 -> default; negative -> default; NaN -> default.
        var defaultVal = GeoMath.VectorEnd(48.0, -123.0, cogRad: 0, sogMs: 5.0, minutes: null);
        var zero = GeoMath.VectorEnd(48.0, -123.0, cogRad: 0, sogMs: 5.0, minutes: 0);
        var negative = GeoMath.VectorEnd(48.0, -123.0, cogRad: 0, sogMs: 5.0, minutes: -10);
        var nan = GeoMath.VectorEnd(48.0, -123.0, cogRad: 0, sogMs: 5.0, minutes: double.NaN);

        await Assert.That(zero!.Value.Lat).IsCloseTo(defaultVal!.Value.Lat, 1e-9);
        await Assert.That(negative!.Value.Lat).IsCloseTo(defaultVal.Value.Lat, 1e-9);
        await Assert.That(nan!.Value.Lat).IsCloseTo(defaultVal.Value.Lat, 1e-9);
    }

    [Test]
    [Arguments(null, 0)]
    [Arguments(0.0, 0)]
    [Arguments(0.99, 0)]
    [Arguments(1.0, 1)]
    [Arguments(2.0, 2)]
    [Arguments(3.0, 3)]
    [Arguments(5.0, 4)]
    [Arguments(8.0, 5)]
    [Arguments(20.0, 5)]
    public async Task SpeedBucket_BeginsAtItsSpeed(double? sog, int bucket) =>
        await Assert.That(SpeedBuckets.Bucket(sog)).IsEqualTo(bucket);
}
