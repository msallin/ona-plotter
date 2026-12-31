using System.Text.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class JsonElementExtensionsTests
{
    [Test]
    public async Task FlattenSignalKPaths_FindsLeafValues()
    {
        var json = """
        {
            "navigation": {
                "position": { "value": { "latitude": 47.0, "longitude": 8.0 } },
                "speedOverGround": { "value": 5.5 }
            },
            "environment": {
                "wind": {
                    "speedApparent": { "value": 3.2 }
                }
            }
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var paths = doc.RootElement.FlattenSignalKPaths();

        await Assert.That(paths).Contains("environment.wind.speedApparent");
        await Assert.That(paths).Contains("navigation.position");
        await Assert.That(paths).Contains("navigation.speedOverGround");
        await Assert.That(paths.Count).IsEqualTo(3);
    }

    [Test]
    public async Task FlattenSignalKPaths_SortedCaseInsensitive()
    {
        var json = """{"Zebra":{"value":1},"apple":{"value":2}}""";
        using var doc = JsonDocument.Parse(json);
        var paths = doc.RootElement.FlattenSignalKPaths();

        // Case-insensitive sort: "apple" before "Zebra".
        await Assert.That(paths[0]).IsEqualTo("apple");
        await Assert.That(paths[1]).IsEqualTo("Zebra");
    }

    [Test]
    public async Task FlattenSignalKPaths_SkipsNodesWithoutValue()
    {
        // Parent nodes with 'value' are leaves; their children are not explored.
        var json = """
        {
            "a": { "value": 1, "nested": { "value": 2 } },
            "b": { "nested": { "value": 3 } }
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var paths = doc.RootElement.FlattenSignalKPaths();

        await Assert.That(paths).Contains("a");
        await Assert.That(paths).Contains("b.nested");
        await Assert.That(paths.Count).IsEqualTo(2);
    }

    [Test]
    public async Task FlattenSignalKPaths_LeavesOutANameThatIsNoText()
    {
        using var doc = JsonDocument.Parse("""{"a":{"value":1,"\ud800":2},"\ud800":{"value":3},"name":"Ona"}""");

        await Assert.That(doc.RootElement.FlattenSignalKPaths()).IsEquivalentTo(["a"]);
    }

    [Test]
    public async Task ToLineString_ConvertsLonLatToLatLon()
    {
        // GeoJSON [[lon, lat], ...] -> [[lat, lon], ...]
        var json = "[[8.5,47.4],[9.0,48.0]]";
        using var doc = JsonDocument.Parse(json);
        var coords = doc.RootElement.ToLineString();

        await Assert.That(coords.Length).IsEqualTo(2);
        await Assert.That(coords[0][0]).IsEqualTo(47.4);
        await Assert.That(coords[0][1]).IsEqualTo(8.5);
        await Assert.That(coords[1][0]).IsEqualTo(48.0);
        await Assert.That(coords[1][1]).IsEqualTo(9.0);
    }

    [Test]
    public async Task ToLineString_EmptyForMalformed()
    {
        using var doc = JsonDocument.Parse("{}");
        var coords = doc.RootElement.ToLineString();
        await Assert.That(coords.Length).IsEqualTo(0);
    }

    [Test]
    public async Task ReadableLineStringIndices_MatchesWhatToLineStringKeeps()
    {
        // Same skip rule as ToLineString: null member, string
        // member, a one-number position and one past a pole are left out.
        var json = """[[8.5,47.4],[9.0,null],["x",1],[1],[48.0,120.0],[48.0,-90.1],[9.1,48.1,2.0],[9.1,-90]]""";
        using var doc = JsonDocument.Parse(json);

        var indices = doc.RootElement.ReadableLineStringIndices();

        await Assert.That(string.Join(",", indices)).IsEqualTo("0,6,7");
        await Assert.That(doc.RootElement.ToLineString().Length).IsEqualTo(indices.Length);
    }

    [Test]
    public async Task ReadableLineStringIndices_EmptyForMalformed()
    {
        using var doc = JsonDocument.Parse("{}");
        await Assert.That(doc.RootElement.ReadableLineStringIndices().Length).IsEqualTo(0);
    }

    [Test]
    public async Task ToLatLonPoint_ParsesPoint()
    {
        using var doc = JsonDocument.Parse("[8.5, 47.4]");
        var result = doc.RootElement.ToLatLonPoint();

        await Assert.That(result.HasValue).IsTrue();
        await Assert.That(result!.Value.Latitude).IsEqualTo(47.4);
        await Assert.That(result.Value.Longitude).IsEqualTo(8.5);
    }

    [Test]
    public async Task ToLatLonPoint_NullForObject()
    {
        using var doc = JsonDocument.Parse("{}");
        var result = doc.RootElement.ToLatLonPoint();
        await Assert.That(result.HasValue).IsFalse();
    }

    // --- TextOf, NumberOf --------------------------------------------

    [Test]
    [Arguments("""{"a":"x"}""", "x")]
    [Arguments("""{"a":""}""", "")]
    [Arguments("""{"a":"\ud800"}""", null)]
    [Arguments("""{"a":1}""", null)]
    [Arguments("""{"b":"x"}""", null)]
    [Arguments("""{"a":"x","\ud800":"y"}""", "x")]
    [Arguments("""{"a":"x","a":"y","\ud800":"z"}""", "y")]
    [Arguments("""{"\ud800":"y"}""", null)]
    [Arguments("""{"b":"y","\ud800":"z"}""", null)]
    [Arguments("""["a"]""", null)]
    public async Task TextOf_ReadsAReadableStringOfAnObject(string json, string? expected)
    {
        using var doc = JsonDocument.Parse(json);
        await Assert.That(doc.RootElement.TextOf("a")).IsEqualTo(expected);
    }

    [Test]
    [Arguments("""{"a":1.5}""", 1.5)]
    [Arguments("""{"a":1e999}""", null)]
    [Arguments("""{"a":"1"}""", null)]
    [Arguments("""{"b":1}""", null)]
    [Arguments("""{"a":1,"\ud800":2}""", 1.0)]
    [Arguments("""[1]""", null)]
    public async Task NumberOf_ReadsAFiniteNumberOfAnObject(string json, double? expected)
    {
        using var doc = JsonDocument.Parse(json);
        await Assert.That(doc.RootElement.NumberOf("a")).IsEqualTo(expected);
    }

    // --- UnwrapValue, LeafTimestamp ----------------------------------

    [Test]
    [Arguments("""{"value":1.5,"timestamp":"x"}""", 1.5)]
    [Arguments("""{"value":1.5,"\ud800":2}""", 1.5)]
    [Arguments("3.14", 3.14)]
    public async Task UnwrapValue_ReadsAnEnvelopeOrABareScalar(string json, double expected)
    {
        using var doc = JsonDocument.Parse(json);
        await Assert.That(doc.RootElement.UnwrapValue().GetDouble()).IsEqualTo(expected);
    }

    [Test]
    [Arguments("""{"timestamp":"2025-01-01T11:58:00Z"}""", true)]
    [Arguments("""{"timestamp":"x"}""", false)]
    [Arguments("""{"value":1}""", false)]
    [Arguments("1", false)]
    public async Task LeafTimestamp_ReadsTheStampOfALeaf(string json, bool stamped)
    {
        using var doc = JsonDocument.Parse(json);
        DateTime? expected = stamped ? new DateTime(2025, 1, 1, 11, 58, 0, DateTimeKind.Utc) : null;
        await Assert.That(doc.RootElement.LeafTimestamp()).IsEqualTo(expected);
    }

    // --- TryGetLatLon ------------------------------------------------

    private static (bool Ok, double Lat, double Lon) LatLon(string json)
    {
        using var doc = JsonDocument.Parse(json);
        bool ok = doc.RootElement.TryGetLatLon(out double lat, out double lon);
        return (ok, lat, lon);
    }

    [Test]
    // navigation.position as signalk-server publishes it
    [Arguments("""{"latitude": 59.91, "longitude": 10.75, "altitude": 2.1}""", 59.91, 10.75)]
    // the parent object of navigation.course.nextPoint (v2 course API)
    [Arguments("""{"type": "RoutePoint", "href": null, "position": {"latitude": -33.86, "longitude": 151.21}}""", -33.86, 151.21)]
    // the bare form wins
    [Arguments("""{"latitude": 1, "longitude": 2, "position": {"latitude": 3, "longitude": 4}}""", 1.0, 2.0)]
    // an incomplete bare form does not
    [Arguments("""{"latitude": 1, "position": {"latitude": 3, "longitude": 4}}""", 3.0, 4.0)]
    public async Task TryGetLatLon_AcceptedForms(string json, double lat, double lon)
    {
        var r = LatLon(json);
        await Assert.That(r).IsEqualTo((true, lat, lon));
    }

    [Test]
    [Arguments("""{"latitude": 0, "longitude": 0}""", 0.0, 0.0)]
    [Arguments("""{"latitude": 90, "longitude": 180}""", 90.0, 180.0)]
    [Arguments("""{"latitude": -90, "longitude": -180}""", -90.0, -180.0)]
    [Arguments("""{"latitude": 47, "longitude": 8}""", 47.0, 8.0)]
    [Arguments("""{"latitude": 4.7e1, "longitude": 8e0}""", 47.0, 8.0)]
    public async Task TryGetLatLon_NumericBoundaries(string json, double lat, double lon)
    {
        await Assert.That(LatLon(json)).IsEqualTo((true, lat, lon));
    }

    [Test]
    [Arguments("""{"latitude": 47.0}""")]
    [Arguments("""{"longitude": 8.0}""")]
    [Arguments("""{"latitude": "47.0", "longitude": 8.0}""")]
    [Arguments("""{"latitude": 47.0, "longitude": null}""")]
    [Arguments("""{"latitude": 1e400, "longitude": 8.0}""")]
    [Arguments("""{"latitude": 90.1, "longitude": 8.0}""")]
    [Arguments("""{"latitude": -214.7, "longitude": 8.0}""")]
    [Arguments("""{"position": {"latitude": 214.7, "longitude": 8.0}}""")]
    [Arguments("""{}""")]
    [Arguments("""{"position": null}""")]
    [Arguments("""{"position": {"latitude": 47.0}}""")]
    [Arguments("""{"value": {"position": {"latitude": 1, "longitude": 2}}}""")]
    [Arguments("""{"position": {"position": {"latitude": 1, "longitude": 2}}}""")]
    [Arguments("""[8.0, 47.0]""")]
    [Arguments("""null""")]
    [Arguments("""47.0""")]
    [Arguments("\"47,8\"")]
    public async Task TryGetLatLon_RejectsMalformed_WithZeroedOutputs(string json)
    {
        // A half-parsed fix must never leak: outputs are zeroed on false.
        await Assert.That(LatLon(json)).IsEqualTo((false, 0.0, 0.0));
    }

    [Test]
    [Arguments("\"lost\"", true)]
    [Arguments("\"tracking\"", false)]
    [Arguments("7", false)]
    [Arguments("\"\\ud800\"", false)]
    // Longer than the text, so that telling them apart has to read it.
    [Arguments("\"\\ud800ost\"", false)]
    public async Task IsText_IsTrueForThatStringOnly(string json, bool isLost)
    {
        using var doc = JsonDocument.Parse(json);

        await Assert.That(doc.RootElement.IsText("lost")).IsEqualTo(isLost);
    }

    [Test]
    public async Task TryGetField_FindsNoFieldAnObjectHasNot_ThoughOneOfItsNamesIsNoText()
    {
        using var doc = JsonDocument.Parse("""{"b":"y","\ud800":"z"}""");

        await Assert.That(doc.RootElement.TryGetField("a", out _)).IsFalse();
    }
}
