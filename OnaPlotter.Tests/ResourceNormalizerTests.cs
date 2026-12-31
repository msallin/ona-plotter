using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// The REST loaders and the WebSocket delta handlers share
/// <see cref="ResourceNormalizer"/>; these pin what it keeps, drops and
/// fills in.
/// </summary>
public class ResourceNormalizerTests
{
    private static GeoJsonFeature Feature(string type, string coordinatesJson) => new()
    {
        Type = "Feature",
        Geometry = new GeoJsonGeometry
        {
            Type = type,
            Coordinates = JsonDocument.Parse(coordinatesJson).RootElement,
        },
    };

    [Test]
    public async Task Route_LineString_KeepsAndStampsId()
    {
        var route = new SignalkRoute { Feature = Feature("LineString", "[[1,2],[3,4]]") };

        var result = ResourceNormalizer.Route("r1", route);

        await Assert.That(result).IsSameReferenceAs(route);
        await Assert.That(result!.Id).IsEqualTo("r1");
    }

    [Test]
    public async Task Route_NonLineStringOrMissingFeature_IsDropped()
    {
        await Assert.That(ResourceNormalizer.Route("r1",
            new SignalkRoute { Feature = Feature("Polygon", "[]") })).IsNull();
        await Assert.That(ResourceNormalizer.Route("r2", new SignalkRoute())).IsNull();
    }

    [Test]
    public async Task Waypoint_PointGeometry_FillsLatLon()
    {
        var wp = new SignalkWaypoint { Feature = Feature("Point", "[-81.1,24.7]") };

        var result = ResourceNormalizer.Waypoint("w1", wp);

        await Assert.That(result.Id).IsEqualTo("w1");
        await Assert.That(result.Latitude).IsEqualTo(24.7);
        await Assert.That(result.Longitude).IsEqualTo(-81.1);
    }

    [Test]
    public async Task Waypoint_MalformedPoint_KeepsWaypointWithoutPosition()
    {
        var wp = new SignalkWaypoint { Feature = Feature("Point", "[null,24.7]") };

        var result = ResourceNormalizer.Waypoint("w1", wp);

        await Assert.That(result.Id).IsEqualTo("w1");
        await Assert.That(result.Latitude).IsNull();
        await Assert.That(result.Longitude).IsNull();
    }

    // A waypoint without the MOB block must not be taken for a MOB.
    [Test]
    [Arguments("""{"description":"Quiet bay"}""", "Quiet bay", false, false, null)]
    [Arguments("""{"description":""}""", null, false, false, null)]
    [Arguments("""{"isMob":true,"isActive":true,"mobAlarmId":"alarm-1"}""", null, true, true, "alarm-1")]
    public async Task Waypoint_LiftsDescriptionAndMobMarks_FromFeatureProperties(
        string properties, string? description, bool isMob, bool isActive, string? alarmId)
    {
        var json = """{"feature":{"type":"Feature","geometry":{"type":"Point","coordinates":[8.5,47.5]},"properties":""" + properties + "}}";
        var wp = ResourceNormalizer.ReadWaypoint(JsonDocument.Parse(json).RootElement)!;

        var result = ResourceNormalizer.Waypoint("w1", wp);

        await Assert.That((result.Description, result.IsMob, result.IsMobActive, result.MobAlarmId))
            .IsEqualTo((description, isMob, isActive, alarmId));
    }

    [Test]
    public async Task Note_WithoutPosition_IsDropped()
    {
        await Assert.That(ResourceNormalizer.Note("n1", new SignalkNote())).IsNull();
    }

    [Test]
    public async Task Note_WithPosition_StampsId()
    {
        var note = new SignalkNote { Position = new NotePosition { Latitude = 1, Longitude = 2 } };

        var result = ResourceNormalizer.Note("n1", note);

        await Assert.That(result!.Id).IsEqualTo("n1");
    }

    [Test]
    public async Task Region_Polygon_FillsOuterRingsInLatLonOrder()
    {
        var region = new SignalkRegion
        {
            Feature = Feature("Polygon", "[[[8.5,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.4]]]"),
        };

        var result = ResourceNormalizer.Region("g1", region);

        await Assert.That(result.Id).IsEqualTo("g1");
        await Assert.That(result.OuterRings.Count).IsEqualTo(1);
        await Assert.That(result.OuterRings[0][0][0]).IsEqualTo(47.4);
        await Assert.That(result.OuterRings[0][0][1]).IsEqualTo(8.5);
    }

    [Test]
    [Arguments("""{"name":"Reef","isHazard":true,"feature":5}""", "Reef", true)]
    [Arguments("""{"name":"Bay","isHazard":false,"feature":5}""", "Bay", false)]
    [Arguments("""{"name":"Bay","feature":5}""", "Bay", false)]
    [Arguments("""{"name":7,"isHazard":"yes"}""", null, true)]
    [Arguments("""{"name":"Reef","centerLat":"x","feature":{"properties":{"isHazard":true}}}""", "Reef", true)]
    [Arguments("""{"name":"\ud800","isHazard":false}""", null, false)]
    [Arguments("""{"name":"Bay","feature":{"geometry":{"type":"\ud800"}}}""", "Bay", false)]
    [Arguments("42", null, true)]
    public async Task ReadRegion_ThatCannotBeRead_IsAHazard_UnlessItSaysItIsNone(string json, string? name, bool isHazard)
    {
        var region = ResourceNormalizer.ReadRegion(JsonDocument.Parse(json).RootElement);

        await Assert.That(region!.Name).IsEqualTo(name);
        await Assert.That(region.IsHazard).IsEqualTo(isHazard);
        await Assert.That(region.OuterRings.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("""{"feature":{"properties":{"isHazard":true}}}""", true)]
    [Arguments("""{"isHazard":false,"feature":{"properties":{"isHazard":true}}}""", true)]
    [Arguments("""{"isHazard":true,"feature":{"properties":{"isHazard":false}}}""", true)]
    [Arguments("""{"feature":{"properties":{}}}""", false)]
    public async Task Region_IsAHazard_WhereverItIsMarked(string json, bool isHazard)
    {
        var region = ResourceNormalizer.Region("g1", ResourceNormalizer.ReadRegion(JsonDocument.Parse(json).RootElement)!);

        await Assert.That(region.IsHazard).IsEqualTo(isHazard);
    }

    [Test]
    [Arguments("\"description\":5")]
    [Arguments("\"centerLat\":\"47\"")]
    [Arguments("\"\\ud800\":1")]
    public async Task ReadRegion_WithOneBadField_KeepsTheHazardAndItsOutline(string field)
    {
        var json = "{\"name\":\"Reef\",\"isHazard\":true," + field
            + ""","feature":{"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[8.5,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.4]]]}}}""";

        var region = ResourceNormalizer.Region("g1", ResourceNormalizer.ReadRegion(JsonDocument.Parse(json).RootElement)!);

        await Assert.That((region.Name, region.IsHazard, region.OuterRings.Count)).IsEqualTo(("Reef", true, 1));
    }

    [Test]
    [Arguments("5")]
    [Arguments("\"\\ud800\"")]
    public async Task ATextThatIsNone_CostsAPinOrANoteOnlyThatText(string broken)
    {
        var pin = ResourceNormalizer.Waypoint("w1", ResourceNormalizer.ReadWaypoint(JsonElement.Parse($$"""
            { "name": {{broken}}, "description": {{broken}},
              "feature": { "geometry": { "type": "Point", "coordinates": [8.5, 47.4] } } }
            """))!);
        await Assert.That((pin.Name, pin.Description, pin.Latitude)).IsEqualTo(((string?)null, (string?)null, 47.4));

        var note = ResourceNormalizer.Note("n1", ResourceNormalizer.ReadNote(JsonElement.Parse($$"""
            { "title": {{broken}}, "description": {{broken}}, "mimeType": {{broken}}, "url": {{broken}},
              "position": { "latitude": 47.4, "longitude": 8.5 } }
            """))!)!;
        await Assert.That((note.Title, note.Description, note.MimeType, note.Url))
            .IsEqualTo(((string?)null, (string?)null, (string?)null, (string?)null));
    }

    [Test]
    [Arguments("MultiPolygon", "[[[[0,0],[1,0],[1,1]],[[0,0],[1,0],[1,1]]]]")] // one polygon with a hole
    [Arguments("Polygon", "[[[0,0],[1,0],[1,1]],[[0,0],[1,0],[1,1]]]")]
    public async Task APolygonWithAHole_HasMoreThanOneRing(string type, string coordinates)
    {
        var region = ResourceNormalizer.ReadRegion(System.Text.Json.JsonElement.Parse(
            $$$"""{ "feature": { "geometry": { "type": "{{{type}}}", "coordinates": {{{coordinates}}} } } }"""));

        await Assert.That(region.HasMoreThanOneRing).IsTrue();
    }

    // A peer may write anything where the first polygon should be.
    [Test]
    [Arguments("[5]")]
    [Arguments("[]")]
    public async Task AMultiPolygonThatHoldsNoPolygon_HasNoSecondRing(string coordinates)
    {
        var region = ResourceNormalizer.ReadRegion(System.Text.Json.JsonElement.Parse(
            $$$"""{ "feature": { "geometry": { "type": "MultiPolygon", "coordinates": {{{coordinates}}} } } }"""));

        await Assert.That(region.HasMoreThanOneRing).IsFalse();
    }
}
