using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>The ring <see cref="CircleGeometry.BuildRing"/> draws for a circle.</summary>
public class CircleGeometryTests
{
    private static double HaversineMeters(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6_371_000;
        double phi1 = lat1 * Math.PI / 180;
        double phi2 = lat2 * Math.PI / 180;
        double dPhi = (lat2 - lat1) * Math.PI / 180;
        double dLambda = (lon2 - lon1) * Math.PI / 180;
        double a = Math.Sin(dPhi / 2) * Math.Sin(dPhi / 2)
                 + Math.Cos(phi1) * Math.Cos(phi2)
                 * Math.Sin(dLambda / 2) * Math.Sin(dLambda / 2);
        return 2 * R * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    [Test]
    [Arguments(90.0, 0.0, 500.0)]       // a pole: no degrees of longitude to a metre
    [Arguments(-90.0, 0.0, 500.0)]
    [Arguments(47.4, 8.5, -500.0)]
    public async Task ARing_IsFinite_AtThePolesAndWithANegativeRadius(double lat, double lon, double radius)
    {
        var ring = CircleGeometry.BuildRing(lat, lon, radius, 32);

        await Assert.That(ring.Length).IsEqualTo(33);
        await Assert.That(ring.All(v => double.IsFinite(v[0]) && double.IsFinite(v[1]))).IsTrue();
    }

    [Test]
    [Arguments(0.0, 0.0, 1000.0, 64)]
    [Arguments(47.4, 8.5, 500.0, 32)]
    [Arguments(-47.4, 8.5, 500.0, 32)]
    public async Task ARing_IsClosed_AndEveryVertexIsTheRadiusOff(double lat, double lon, double radius, int vertices)
    {
        var ring = CircleGeometry.BuildRing(lat, lon, radius, vertices);

        await Assert.That(ring.Length).IsEqualTo(vertices + 1);
        await Assert.That((ring[^1][0], ring[^1][1])).IsEqualTo((ring[0][0], ring[0][1]));
        foreach (var v in ring) // [lon, lat]
            await Assert.That(Math.Abs(HaversineMeters(lat, lon, v[1], v[0]) - radius)).IsLessThan(radius * 0.01);
    }

    [Test]
    [Arguments(0.0, 179.999, 500.0)]
    [Arguments(0.0, -179.999, 500.0)]
    [Arguments(90.0, 0.0, 5000.0)]      // the metre-per-degree floor: many turns wide
    public async Task Longitudes_StayOnTheGlobe(double lat, double lon, double radius)
    {
        foreach (var v in CircleGeometry.BuildRing(lat, lon, radius, 32))
            await Assert.That(v[0]).IsGreaterThanOrEqualTo(-180.0).And.IsLessThan(180.0);
    }

    [Test]
    public async Task ZeroRadius_AllVerticesEqualCentre()
    {
        // A single point, and still a ring.
        var ring = CircleGeometry.BuildRing(47.4, 8.5, 0, 32);
        await Assert.That(ring.Length).IsEqualTo(33);
        foreach (var v in ring)
        {
            await Assert.That(v[0]).IsEqualTo(8.5);
            await Assert.That(v[1]).IsEqualTo(47.4);
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    [Arguments(2)]
    public async Task FewerThanThreeVertices_Throw(int vertices)
    {
        await Assert.That(() => CircleGeometry.BuildRing(47.4, 8.5, 500, vertices))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ThreeVertices_MakeARing() =>
        await Assert.That(CircleGeometry.BuildRing(47.4, 8.5, 500, 3).Length).IsEqualTo(4);

    [Test]
    public async Task GeoJsonOrder_LonComesFirst()
    {
        var ring = CircleGeometry.BuildRing(47.4, 8.5, 100, 4);
        // Vertex 0 (angle 0): pure-north offset, lon ~= 8.5.
        await Assert.That(Math.Abs(ring[0][0] - 8.5) < 0.001).IsTrue();
        await Assert.That(ring[0][1] > 47.4).IsTrue();
        // The ring runs from the north to the east next.
        await Assert.That(ring[1][0] > 8.5).IsTrue();
    }
}
