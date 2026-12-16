using System.Text.Json;
using OnaPlotter.Models;

namespace OnaPlotter.Tests.Models;

/// <summary>
/// Pins the lenient read of a route's coordinatesMeta: any Signal K
/// client writes it, so odd entries must degrade to null instead of
/// failing the route.
/// </summary>
public class RoutePointMetaTests
{
    private static SignalkRoute Route(string json) =>
        JsonSerializer.Deserialize<SignalkRoute>(json)!;

    [Test]
    public async Task PointMeta_ReadsNamesDescriptionsAndHrefEntries()
    {
        var route = Route("""
            { "name": "R", "feature": { "type": "Feature",
              "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48],[10,49]] },
              "properties": { "coordinatesMeta": [
                { "name": "WP1", "description": "x" },
                { "href": "/resources/waypoints/abc" },
                { "name": "Buoy" } ] } } }
            """);

        var meta = route.Feature!.Properties!.PointMeta!;
        await Assert.That(meta.Length).IsEqualTo(3);
        await Assert.That(meta[0]).IsEqualTo(new RoutePointMeta("WP1", "x"));
        await Assert.That(meta[1]).IsEqualTo(new RoutePointMeta(null, null));
        await Assert.That(meta[2]).IsEqualTo(new RoutePointMeta("Buoy", null));
    }

    [Test]
    public async Task PointMeta_MalformedEntries_ReadAsNull_RouteStillDeserialises()
    {
        var route = Route("""
            { "name": "R", "feature": { "type": "Feature",
              "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48]] },
              "properties": { "coordinatesMeta": [ 5, "WP2", { "name": 7, "description": true }, null ] } } }
            """);

        var meta = route.Feature!.Properties!.PointMeta!;
        await Assert.That(meta.Length).IsEqualTo(4);
        await Assert.That(meta[0]).IsNull();
        await Assert.That(meta[1]).IsNull();
        await Assert.That(meta[2]).IsEqualTo(new RoutePointMeta(null, null));
        await Assert.That(meta[3]).IsNull();
    }

    [Test]
    [Arguments("""{ "name": "R", "feature": { "properties": {} } }""")]
    [Arguments("""{ "name": "R", "feature": { "properties": { "coordinatesMeta": null } } }""")]
    [Arguments("""{ "name": "R", "feature": { "properties": { "coordinatesMeta": { "a": 1 } } } }""")]
    [Arguments("""{ "name": "R", "feature": { "properties": { "coordinatesMeta": "WP1" } } }""")]
    public async Task PointMeta_AbsentOrNotAnArray_IsNull(string json)
    {
        await Assert.That(Route(json).Feature!.Properties!.PointMeta).IsNull();
    }

    [Test]
    public async Task ReadArray_EmptyArray_IsEmpty()
    {
        using var doc = JsonDocument.Parse("[]");
        await Assert.That(RoutePointMeta.ReadArray(doc.RootElement)!.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Serialise_PropertiesWithoutMeta_OmitsKey()
    {
        // GeoJsonProperties is shared with waypoints / regions; their
        // bodies must not gain a "coordinatesMeta": null key.
        var json = JsonSerializer.Serialize(new GeoJsonProperties { Name = "W" });
        await Assert.That(json).DoesNotContain("coordinatesMeta");
    }
}
