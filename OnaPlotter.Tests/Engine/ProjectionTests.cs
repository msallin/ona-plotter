using OnaPlotter.Engine;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="Projection"/>: fixed points of the Mercator square, a
/// published tile address, input validation, and seeded round-trip
/// properties including the polar band and the antimeridian.
/// </summary>
public class ProjectionTests
{
    private const int Iterations = 5000;
    private const int Seed = 0x5EA_C4A7;

    [Test]
    public async Task ToWorld_OriginAndEdges_MapToSquare()
    {
        var o = Projection.ToWorld(0, 0);
        await Assert.That(o.X).IsEqualTo(0.5).Within(1e-15);
        await Assert.That(o.Y).IsEqualTo(0.5).Within(1e-15);
        await Assert.That(Projection.ToWorld(0, -180).X).IsEqualTo(0.0).Within(1e-15);
        await Assert.That(Projection.ToWorld(0, 180).X).IsEqualTo(1.0).Within(1e-15);
        await Assert.That(Projection.ToWorld(Projection.MaxLatitude, 0).Y).IsEqualTo(0.0).Within(1e-12);
        await Assert.That(Projection.ToWorld(-Projection.MaxLatitude, 0).Y).IsEqualTo(1.0).Within(1e-12);
    }

    [Test]
    [Arguments(90.0, 0.0)]
    [Arguments(89.999, 0.0)]
    [Arguments(-90.0, 1.0)]
    [Arguments(-1000.0, 1.0)]
    public async Task ToWorld_BeyondMercatorLimit_ClampsToEdge(double lat, double expectedY)
    {
        await Assert.That(Projection.ToWorld(lat, 12).Y).IsEqualTo(expectedY).Within(1e-12);
    }

    [Test]
    public async Task MaxLatitude_IsTheWebMercatorLimit()
    {
        await Assert.That(Projection.MaxLatitude).IsEqualTo(85.0511287798066).Within(1e-12);
    }

    [Test]
    public async Task ToWorld_London_LandsOnPublishedZ10Tile()
    {
        // Charing Cross, the OSM wiki's slippy-map example: z10 tile 511/340.
        var p = Projection.ToWorld(51.5073, -0.1278);
        await Assert.That((int)Math.Floor(p.X * 1024)).IsEqualTo(511);
        await Assert.That((int)Math.Floor(p.Y * 1024)).IsEqualTo(340);
    }

    [Test]
    [Arguments(double.NaN, 0.0)]
    [Arguments(double.PositiveInfinity, 0.0)]
    [Arguments(double.NegativeInfinity, 0.0)]
    [Arguments(0.0, double.NaN)]
    [Arguments(0.0, double.PositiveInfinity)]
    [Arguments(0.0, double.NegativeInfinity)]
    public async Task ToWorld_NonFinite_Throws(double lat, double lon)
    {
        await Assert.That(() => Projection.ToWorld(lat, lon)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ToWorld_LongitudeIsNotWrapped()
    {
        // Lon 190 is the next world copy east, not lon -170.
        await Assert.That(Projection.ToWorld(0, 190).X).IsEqualTo(1.0 + 10.0 / 360.0).Within(1e-15);
        await Assert.That(Projection.ToWorld(0, -190).X).IsEqualTo(-10.0 / 360.0).Within(1e-15);
    }

    [Test]
    public async Task RoundTrip_RandomPositions_RecoversLatLon()
    {
        var rng = new Random(Seed);
        double worst = 0;
        for (int i = 0; i < Iterations; i++)
        {
            double lat = (rng.NextDouble() * 2 - 1) * Projection.MaxLatitude;
            double lon = rng.NextDouble() * 360 - 180;
            var (lat2, lon2) = Projection.ToLatLon(Projection.ToWorld(lat, lon));
            worst = Math.Max(worst, Math.Max(Math.Abs(lat - lat2), Math.Abs(lon - lon2)));
        }
        await Assert.That(worst).IsLessThan(1e-9);
    }

    [Test]
    public async Task RoundTrip_PolarBand_RecoversLatitude()
    {
        // Within 0.2 degrees of the Mercator edge y changes fastest per
        // degree; the asinh(tan) form must still invert cleanly there.
        var rng = new Random(Seed + 1);
        double worst = 0;
        for (int i = 0; i < Iterations; i++)
        {
            double lat = Projection.MaxLatitude - rng.NextDouble() * 0.2;
            if (rng.Next(2) == 0) lat = -lat;
            double lon = rng.NextDouble() * 360 - 180;
            var (lat2, _) = Projection.ToLatLon(Projection.ToWorld(lat, lon));
            worst = Math.Max(worst, Math.Abs(lat - lat2));
        }
        await Assert.That(worst).IsLessThan(1e-9);
    }

    [Test]
    public async Task RoundTrip_RandomWorldPoints_RecoversWorld()
    {
        var rng = new Random(Seed + 2);
        double worst = 0;
        for (int i = 0; i < Iterations; i++)
        {
            var w = new WorldPoint(rng.NextDouble() * 3 - 1, rng.NextDouble());
            var (lat, lon) = Projection.ToLatLon(w);
            var back = Projection.ToWorld(lat, lon);
            worst = Math.Max(worst, Math.Max(Math.Abs(back.X - w.X), Math.Abs(back.Y - w.Y)));
        }
        await Assert.That(worst).IsLessThan(1e-12);
    }

    [Test]
    public async Task ToWorld_IsMonotonic_NorthIsSmallerY_EastIsLargerX()
    {
        var rng = new Random(Seed + 3);
        int checkedPairs = 0;
        for (int i = 0; i < Iterations; i++)
        {
            double a = (rng.NextDouble() * 2 - 1) * Projection.MaxLatitude;
            double b = (rng.NextDouble() * 2 - 1) * Projection.MaxLatitude;
            if (a == b) continue;
            double lo = Math.Min(a, b), hi = Math.Max(a, b);
            if (!(Projection.ToWorld(hi, 0).Y < Projection.ToWorld(lo, 0).Y))
                throw new InvalidOperationException($"y not decreasing between lat {lo} and {hi}");
            double lonA = rng.NextDouble() * 360 - 180, lonB = lonA + 1e-6;
            if (!(Projection.ToWorld(0, lonB).X > Projection.ToWorld(0, lonA).X))
                throw new InvalidOperationException($"x not increasing at lon {lonA}");
            checkedPairs++;
        }
        await Assert.That(checkedPairs).IsGreaterThan(Iterations - 10);
    }

    [Test]
    public async Task Antimeridian_NeighboursAreAdjacentAfterUnwrap()
    {
        // Two boats 0.002 degrees apart either side of the date line.
        var west = Projection.ToWorld(-16.5, 179.999);
        var east = Projection.ToWorld(-16.5, -179.999);
        await Assert.That(Math.Abs(east.X - west.X)).IsGreaterThan(0.99);
        double unwrapped = Projection.UnwrapNear(east.X, west.X);
        await Assert.That(unwrapped - west.X).IsEqualTo(0.002 / 360.0).Within(1e-12);
    }

    [Test]
    public async Task UnwrapNear_RandomPairs_LandsWithinHalfAWorldByWholeWorlds()
    {
        var rng = new Random(Seed + 4);
        for (int i = 0; i < Iterations; i++)
        {
            double x = rng.NextDouble() * 10 - 5;
            double reference = rng.NextDouble() * 10 - 5;
            double u = Projection.UnwrapNear(x, reference);
            double shift = u - x;
            if (Math.Abs(u - reference) > 0.5 + 1e-12 || Math.Abs(shift - Math.Round(shift)) > 1e-9)
                throw new InvalidOperationException($"UnwrapNear({x}, {reference}) = {u}");
        }
        await Assert.That(Projection.UnwrapNear(0.01, 0.99)).IsEqualTo(1.01).Within(1e-12);
        await Assert.That(Projection.UnwrapNear(0.99, 0.01)).IsEqualTo(-0.01).Within(1e-12);
        await Assert.That(Projection.UnwrapNear(0.4, 0.5)).IsEqualTo(0.4);
    }

    [Test]
    [Arguments(0.0, 0.0)]
    [Arguments(179.0, 179.0)]
    [Arguments(180.0, -180.0)]
    [Arguments(-180.0, -180.0)]
    [Arguments(190.0, -170.0)]
    [Arguments(-190.0, 170.0)]
    [Arguments(540.0, -180.0)]
    [Arguments(-725.0, -5.0)]
    public async Task NormalizeLongitude_WrapsIntoHalfOpenRange(double lon, double expected)
    {
        await Assert.That(Projection.NormalizeLongitude(lon)).IsEqualTo(expected).Within(1e-9);
    }

    [Test]
    [Arguments(0.0, 0.0)]
    [Arguments(0.25, 0.25)]
    [Arguments(1.0, 0.0)]
    [Arguments(1.25, 0.25)]
    [Arguments(-0.25, 0.75)]
    [Arguments(-1e-17, 0.0)]
    public async Task WrapX_WrapsIntoUnitInterval(double x, double expected)
    {
        double w = Projection.WrapX(x);
        await Assert.That(w).IsEqualTo(expected).Within(1e-15);
        await Assert.That(w >= 0 && w < 1).IsTrue();
    }

    [Test]
    public async Task MetersPerWorldUnit_ShrinksWithCosLatitude()
    {
        await Assert.That(Projection.MetersPerWorldUnit(0)).IsEqualTo(Projection.EquatorMeters).Within(1e-6);
        await Assert.That(Projection.MetersPerWorldUnit(60)).IsEqualTo(Projection.EquatorMeters / 2).Within(1e-6);
        await Assert.That(Projection.MetersPerWorldUnit(-60)).IsEqualTo(Projection.EquatorMeters / 2).Within(1e-6);
        await Assert.That(Projection.MetersPerWorldUnit(90)).IsGreaterThan(0.0);
    }
}
