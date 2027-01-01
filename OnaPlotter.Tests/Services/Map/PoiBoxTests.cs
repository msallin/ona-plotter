using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

public class PoiBoxTests
{
    // Predicate signature: IsRenderable(west, south, east, north, zoom).
    // West / east are longitudes; south / north are latitudes. The
    // parameterised cases below test (in order): normal viewport,
    // low-zoom-but-still-renderable, NaN, infinity, lat-out-of-range
    // (south, then north), zero-area degenerate (lat-span,
    // lon-span), and antimeridian-crossing (valid).
    [Test]
    [Arguments(-75.0, 40.0, -74.0, 41.0, 12.0, true)]
    [Arguments(-75.0, 40.0, -74.0, 41.0, 8.0, true)]
    [Arguments(double.NaN, 40.0, -74.0, 41.0, 12.0, false)]
    [Arguments(-75.0, double.NaN, -74.0, 41.0, 12.0, false)]
    [Arguments(-75.0, 40.0, double.PositiveInfinity, 41.0, 12.0, false)]
    [Arguments(-75.0, -91.0, -74.0, 41.0, 12.0, false)]
    [Arguments(-75.0, 40.0, -74.0, 91.0, 12.0, false)]
    [Arguments(-75.0, 40.0, -74.0, 40.0, 12.0, false)]
    [Arguments(-75.0, 40.0, -75.0, 41.0, 12.0, false)]
    [Arguments(175.0, -1.0, -175.0, 1.0, 12.0, true)]
    [Arguments(-75.0, -90.0, -74.0, 90.0, 12.0, true)]
    public async Task IsRenderable_BoundaryCases(
        double west, double south, double east, double north, double zoom, bool expected)
    {
        await Assert.That(PoiBox.IsRenderable(west, south, east, north, zoom))
            .IsEqualTo(expected);
    }
}
