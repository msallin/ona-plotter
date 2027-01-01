using OnaPlotter.Engine;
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

    [Test]
    public async Task A_Margin_Goes_No_Further_Than_A_Pole_Or_The_Antimeridian()
    {
        await Assert.That(PoiBox.WithMargin(new GeoBounds(85, 150, 89, 170), 2))
            .IsEqualTo(new GeoBounds(77, 110, 90, 180));
        // A view across the antimeridian gets none to its sides.
        await Assert.That(PoiBox.WithMargin(new GeoBounds(-1, 179, 1, -179), 0.5))
            .IsEqualTo(new GeoBounds(-2, 179, 2, -179));
    }

    // South, west, north, east of the view, against a box across the antimeridian.
    [Test]
    [Arguments(-1.0, 179.0, 1.0, -179.0, true)]
    [Arguments(-1.0, 178.0, 1.0, -179.0, false)]
    // Not comparable with one that is not across it.
    [Arguments(-1.0, 179.2, 1.0, 179.8, false)]
    [Arguments(-3.0, 179.0, 1.0, -179.0, false)]
    public async Task Covers_Compares_Boxes_Of_The_Same_Kind(
        double south, double west, double north, double east, bool covers)
    {
        await Assert.That(PoiBox.Covers(new GeoBounds(-2, 178.5, 2, -178.5), new GeoBounds(south, west, north, east)))
            .IsEqualTo(covers);
    }
}
