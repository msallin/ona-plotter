using System.Text.Json;
using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests;

/// <summary>
/// <see cref="Map.ParseRouteCoords"/> turns a route resource's GeoJSON
/// LineString into the Leaflet [lat, lon] pairs that drawing, bounds
/// and the route editor use. A route resource read from the server is
/// untrusted: one bad vertex must cost that vertex, not throw out of
/// the Edit button's handler and take the chart page down.
/// </summary>
public class MapParseRouteCoordsTests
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
    public async Task ConvertsLonLatToLatLon()
    {
        var coords = Map.ParseRouteCoords(RouteWithCoordinates("[[24.95, 60.15], [24.96, 60.16]]"));

        await Assert.That(coords.Length).IsEqualTo(2);
        await Assert.That(coords[0]).IsEquivalentTo(new[] { 60.15, 24.95 }, CollectionOrdering.Matching);
        await Assert.That(coords[1]).IsEquivalentTo(new[] { 60.16, 24.96 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task SkipsNullCoordinateInsteadOfThrowing()
    {
        // Route file written straight into resources-provider's
        // directory; the server serves it without schema validation.
        var coords = Map.ParseRouteCoords(RouteWithCoordinates(
            "[[24.95, 60.19], [24.96, null], [24.97, 60.19]]"));

        await Assert.That(coords.Length).IsEqualTo(2);
        await Assert.That(coords[0]).IsEquivalentTo(new[] { 60.19, 24.95 }, CollectionOrdering.Matching);
        await Assert.That(coords[1]).IsEquivalentTo(new[] { 60.19, 24.97 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task SkipsStringAndShortPositions()
    {
        var coords = Map.ParseRouteCoords(RouteWithCoordinates(
            """[[24.95, 60.15], ["24.96", "60.16"], [24.97], [], 5, [24.98, 60.18]]"""));

        await Assert.That(coords.Length).IsEqualTo(2);
        await Assert.That(coords[1]).IsEquivalentTo(new[] { 60.18, 24.98 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task DropsAltitude()
    {
        var coords = Map.ParseRouteCoords(RouteWithCoordinates("[[24.95, 60.18, 1.5], [24.96, 60.18, 0]]"));

        await Assert.That(coords.Length).IsEqualTo(2);
        await Assert.That(coords[0]).IsEquivalentTo(new[] { 60.18, 24.95 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task EmptyForNonArrayCoordinates()
    {
        await Assert.That(Map.ParseRouteCoords(RouteWithCoordinates("null")).Length).IsEqualTo(0);
        await Assert.That(Map.ParseRouteCoords(RouteWithCoordinates("{}")).Length).IsEqualTo(0);
        await Assert.That(Map.ParseRouteCoords(RouteWithCoordinates("[]")).Length).IsEqualTo(0);
    }

    [Test]
    public async Task EmptyWithoutFeatureOrGeometry()
    {
        await Assert.That(Map.ParseRouteCoords(new SignalkRoute()).Length).IsEqualTo(0);
        await Assert.That(Map.ParseRouteCoords(new SignalkRoute { Feature = new GeoJsonFeature() }).Length).IsEqualTo(0);
        // Geometry present but no "coordinates" key: default JsonElement.
        await Assert.That(Map.ParseRouteCoords(new SignalkRoute
        {
            Feature = new GeoJsonFeature { Geometry = new GeoJsonGeometry { Type = "LineString" } },
        }).Length).IsEqualTo(0);
    }
}
