using System.Text.Json;
using System.Text.Json.Nodes;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests.Models;

public class TemporaryRouteTests
{
    private const string Line = """
        "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48]] }
        """;

    private static SignalkRoute Read(string json) => ResourceNormalizer.ReadRoute(JsonElement.Parse(json))!;

    private static SignalkRoute Plain() => Read("{ \"feature\": { " + Line + ", \"properties\": {} } }");

    // A copy of the route with that id, as this app stores one.
    private static SignalkRoute CopyOf(string? id)
    {
        var body = JsonNode.Parse("{ \"feature\": { " + Line + ", \"properties\": {} } }")!.AsObject();
        TemporaryRoute.Set(body, "Day sail", "r1");
        var mark = body["feature"]!["properties"]![TemporaryRoute.Mark]!.AsObject();
        if (id is null) mark.Remove("copyOfId");
        else mark["copyOfId"] = id;
        return Read(body.ToJsonString());
    }

    [Test]
    public async Task ACopyGoesOnFromItsRoute_AndFromAnotherCopyOfIt()
    {
        var copy = CopyOf("r1");

        await Assert.That(TemporaryRoute.GoesOnFrom(copy, "r1", null)).IsTrue();
        await Assert.That(TemporaryRoute.GoesOnFrom(copy, "c0", CopyOf("r1"))).IsTrue();
    }

    [Test]
    public async Task NothingElseGoesOnFromARoute()
    {
        var copy = CopyOf("r1");

        await Assert.That(TemporaryRoute.GoesOnFrom(null, "r1", null)).IsFalse();
        await Assert.That(TemporaryRoute.GoesOnFrom(Plain(), "r1", null)).IsFalse();
        await Assert.That(TemporaryRoute.GoesOnFrom(CopyOf(null), "r1", null)).IsFalse();
        await Assert.That(TemporaryRoute.GoesOnFrom(copy, "c0", null)).IsFalse();
        await Assert.That(TemporaryRoute.GoesOnFrom(copy, "c0", Plain())).IsFalse();
        await Assert.That(TemporaryRoute.GoesOnFrom(copy, "c0", CopyOf("r2"))).IsFalse();
    }

    [Test]
    [Arguments("{}")]
    [Arguments("""{ "feature": {} }""")]
    [Arguments("""{ "feature": { "properties": {} } }""")]
    public async Task ARouteWithPartsMissing_HasNoMark(string json)
    {
        var route = Read(json);

        await Assert.That(route.IsTemporary).IsFalse();
        await Assert.That(TemporaryRoute.SourceNameOf(route)).IsNull();
        await Assert.That(TemporaryRoute.LegStartIndex(route, reverse: false)).IsNull();
    }

    // Nothing can be told of what cannot be read: it is not this app's to delete.
    [Test]
    public async Task ARouteWithAFieldNameThatIsNoText_IsNoCopy()
    {
        var route = Read("""{ "x": { "a\ud800": 1 }, "feature": { "properties": { "onaPlotter": { "content": "00" } } } }""");

        await Assert.That(route.IsTemporary).IsFalse();
    }

    [Test]
    [Arguments("""{ "feature": { "properties": { "coordinatesMeta": {} } } }""", false)]
    [Arguments("""{ "feature": { "properties": { "coordinatesMeta": [{}, {}] } } }""", false)]
    [Arguments("""{ "feature": { "properties": { "coordinatesMeta": [{}, {}] } } }""", true)]
    public async Task ARouteWithoutTheStartOfALeg_HasNone_EitherWayRound(string json, bool reverse) =>
        await Assert.That(TemporaryRoute.LegStartIndex(Read(json), reverse)).IsNull();

    // The second point of three stored ones starts the last leg but one, the
    // first the last: in the direction of travel.
    [Test]
    [Arguments("[{S}, {}, {}]", false, 0)]
    [Arguments("[{S}, {}, {}]", true, 2)]
    [Arguments("[{}, {S}, {S}]", false, 2)]
    [Arguments("[{}, {S}, {S}]", true, 1)]
    public async Task TheStartOfTheLastLeg_IsCountedInTheDirectionOfTravel(string entries, bool reverse, int index)
    {
        var meta = entries.Replace("{S}", """{"onaPlotter":{"legStart":true}}""");
        var route = Read($$"""{ "feature": { "properties": { "coordinatesMeta": {{meta}} } } }""");

        await Assert.That(TemporaryRoute.LegStartIndex(route, reverse)).IsEqualTo(index);
    }

    // As this app stored a copy: the hash in its mark is kept on the server,
    // so what was stored yesterday must still be known today.
    private const string StoredCopy = """
        { "name": "Day sail", "distance": 1500.5,
          "feature": { "type": "Feature", "geometry": { "type": "LineString", "coordinates": [[8,47],[9,48]] },
            "properties": { "coordinatesMeta": [ { "name": "A", "timestamp": "kept" }, {} ],
              "onaPlotter": { "copyOf": "Day sail", "copyOfId": "r1", "content": "HASH" } } } }
        """;

    [Test]
    [Arguments("8,47", "8,47", true)]
    // Written anew by a server: the order of fields and the spelling of numbers.
    [Arguments("\"name\": \"Day sail\", \"distance\": 1500.5", "\"distance\": 1500.50, \"name\": \"Day sail\"", true)]
    // Changed by somebody: a waypoint, or a field the server stamps only on
    // the resource itself.
    [Arguments("[9,48]", "[9,48.1]", false)]
    [Arguments("\"kept\"", "\"changed\"", false)]
    public async Task ACopyIsOneUntilItsContentIsAnother(string was, string now, bool isCopy)
    {
        await Assert.That(Read(StoredCopy.Replace("HASH", "D0A4ECB76B33D4BE").Replace(was, now)).IsTemporary).IsEqualTo(isCopy);
    }

    [Test]
    [Arguments("{}")]
    [Arguments("""{ "feature": {} }""")]
    public async Task MakingARouteOrdinary_LeavesOneWithoutPropertiesAsItIs(string json)
    {
        var body = JsonNode.Parse(json)!.AsObject();

        TemporaryRoute.Remove(body);

        await Assert.That(body.ToJsonString()).IsEqualTo(JsonNode.Parse(json)!.ToJsonString());
    }
}
