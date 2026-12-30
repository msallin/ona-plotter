using System.Text.Json;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// <see cref="SavedRoutePoints.ReadablePoints"/> turns a route resource's GeoJSON
/// LineString into the [lat, lon] pairs that bounds and the
/// route editor use. A route resource read from the server is
/// untrusted: one bad vertex must cost that vertex, not throw out of
/// the Edit button's handler and take the chart page down.
/// </summary>
public class SavedRoutePointsTests
{
    private static SignalkRoute RouteWithCoordinates(string coordinatesJson) =>
        JsonSerializer.Deserialize<SignalkRoute>($$"""
            {
              "name": "Test",
              "feature": {
                "type": "Feature",
                "geometry": { "type": "LineString", "coordinates": {{coordinatesJson}} },
                "properties": {}
              }
            }
            """)!;

    [Test]
    [Arguments("[[24.95, 60.15], [24.96, 60.16]]", 60.15, 60.16, 24.96)]
    // a file written straight into resources-provider's directory is served
    // unchecked
    [Arguments("[[24.95, 60.19], [24.96, null], [24.97, 60.19]]", 60.19, 60.19, 24.97)]
    public async Task LonLatBecomesLatLon_UnreadableSkipped(
        string coordinates, double lat1, double lat2, double lon2)
    {
        var coords = SavedRoutePoints.ReadablePoints(RouteWithCoordinates(coordinates));

        await Assert.That(coords.Length).IsEqualTo(2);
        await Assert.That(coords[0]).IsEquivalentTo(new[] { lat1, 24.95 }, CollectionOrdering.Matching);
        await Assert.That(coords[1]).IsEquivalentTo(new[] { lat2, lon2 }, CollectionOrdering.Matching);
    }

    [Test]
    // strings, short and empty positions are skipped
    [Arguments("""[[24.95, 60.15], ["24.96", "60.16"], [24.97], [], 5, [24.98, 60.18]]""", 1, 24.98)]
    [Arguments("[[24.95, 60.18, 1.5], [24.96, 60.18, 0]]", 0, 24.95)] // a third value (altitude) is dropped
    public async Task MalformedOrLongerPositions(string coordinates, int index, double lon)
    {
        var coords = SavedRoutePoints.ReadablePoints(RouteWithCoordinates(coordinates));

        await Assert.That(coords.Length).IsEqualTo(2);
        await Assert.That(coords[index]).IsEquivalentTo(new[] { 60.18, lon }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task EmptyForNonArrayCoordinates()
    {
        await Assert.That(SavedRoutePoints.ReadablePoints(RouteWithCoordinates("null")).Length).IsEqualTo(0);
        await Assert.That(SavedRoutePoints.ReadablePoints(RouteWithCoordinates("{}")).Length).IsEqualTo(0);
        await Assert.That(SavedRoutePoints.ReadablePoints(RouteWithCoordinates("[]")).Length).IsEqualTo(0);
    }

    [Test]
    public async Task EmptyWithoutFeatureOrGeometry()
    {
        await Assert.That(SavedRoutePoints.ReadablePoints(new SignalkRoute()).Length).IsEqualTo(0);
        await Assert.That(SavedRoutePoints.ReadablePoints(new SignalkRoute { Feature = new GeoJsonFeature() }).Length).IsEqualTo(0);
        // Geometry present but no "coordinates" key: default JsonElement.
        await Assert.That(SavedRoutePoints.ReadablePoints(new SignalkRoute
        {
            Feature = new GeoJsonFeature { Geometry = new GeoJsonGeometry { Type = "LineString" } },
        }).Length).IsEqualTo(0);
    }

    [Test]
    // a line that left a point out would show a leg nobody planned
    [Arguments("[[25, 60], [24, 61], [null, 1]]", 0)]
    [Arguments("[[25, 60], [24, 61]]", 2)]
    public async Task Draws_Only_A_Whole_Line_And_Bounds_What_Can_Be_Read(string coordinates, int drawn)
    {
        var shape = SavedRoutePoints.Of(RouteWithCoordinates(coordinates));

        await Assert.That(shape.Line.Length).IsEqualTo(drawn);
        await Assert.That(shape.Bounds).IsEqualTo(new GeoBounds(South: 60, West: 24, North: 61, East: 25));
        await Assert.That(SavedRoutePoints.Of(RouteWithCoordinates("[]")).Bounds).IsNull();
    }

    [Test]
    [Arguments(179.6, -179.9, 179.6, 180.1)]
    [Arguments(-179.9, 179.6, -180.4, -179.9)]
    public async Task The_Box_Of_A_Route_Across_The_Antimeridian_Goes_On_Past_180(double from, double to, double west, double east)
    {
        var shape = SavedRoutePoints.Of(RouteWithCoordinates(string.Create(
            System.Globalization.CultureInfo.InvariantCulture, $"[[{from}, -17], [{to}, -18]]")));

        var box = shape.Bounds!.Value;
        await Assert.That((box.South, box.North)).IsEqualTo((-18, -17));
        await Assert.That(box.West).IsEqualTo(west).Within(1e-9);
        await Assert.That(box.East).IsEqualTo(east).Within(1e-9);
        await Assert.That(shape.Line[1][1]).IsEqualTo(to);
    }
}
