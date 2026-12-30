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
