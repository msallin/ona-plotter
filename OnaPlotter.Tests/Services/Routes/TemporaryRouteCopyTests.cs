using System.Text.Json;
using System.Text.Json.Nodes;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Routes;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Routes;

/// <summary>What the copy of a route holds that ends early.</summary>
public class TemporaryRouteCopyTests
{
    private const string DaySail = """
        {
          "name": "Day sail", "description": "With the tide",
          "feature": {
            "type": "Feature",
            "geometry": { "type": "LineString", "coordinates": [[8, 47, 1.5], [8, 47.1], [8, 47.2], [8, 47.1], [8, 47]] },
            "properties": { "coordinatesMeta": [
              { "name": "WP1" }, { "name": "Buoy A", "description": "Leave to port", "x": 1 },
              { "href": "/resources/waypoints/w" }, { "name": "WP4" }, { "name": "WP5" } ] }
          }
        }
        """;

    private static SignalkRoute Route(string json, string id = "r1") =>
        ResourceNormalizer.Route(id, ResourceNormalizer.ReadRoute(JsonElement.Parse(json))!)!;

    private static JsonObject Copy(SignalkRoute route, int end, int next, bool reverse = false, (double, double)? legStart = null) =>
        TemporaryRouteCopy.Of(route, RouteProgress.InTravelOrder(RouteGeometry.Of(route).Value!.Coords, reverse),
            reverse, end, next, legStart);

    private static string Points(JsonObject copy) =>
        copy["feature"]!["geometry"]!["coordinates"]!.ToJsonString();

    private static IEnumerable<string> Names(JsonObject copy) =>
        copy["feature"]!["properties"]!["coordinatesMeta"]!.AsArray().Select(m => (string)m!["name"]!);

    [Test]
    public async Task It_Ends_At_The_Waypoint_And_Has_Everything_Before_It()
    {
        var copy = Copy(Route(DaySail), end: 1, next: 1);

        await Assert.That((string)copy["name"]!).IsEqualTo("Day sail → Buoy A");
        await Assert.That((string)copy["description"]!).IsEqualTo("With the tide");
        await Assert.That((double)copy["distance"]!).IsEqualTo(GeoMath.HaversineMeters(47, 8, 47.1, 8)).Within(0.01);
        await Assert.That(Points(copy)).IsEqualTo("[[8,47,1.5],[8,47.1]]");
        await Assert.That(copy["feature"]!["properties"]!["coordinatesMeta"]![1]!.ToJsonString())
            .IsEqualTo("""{"name":"Buoy A","description":"Leave to port","x":1}""");
    }

    [Test]
    public async Task A_Route_With_Nothing_But_Its_Line_Can_End_Early()
    {
        var copy = Copy(Route("""{"feature":{"type":"Feature","geometry":{"type":"LineString","coordinates":[[8,47],[8,47.1],[8,47.2]]}}}"""),
            end: 1, next: 1);

        await Assert.That((string)copy["name"]!).IsEqualTo("Route → WP 2");
        await Assert.That((string)copy["description"]!).IsEqualTo("");
        await Assert.That((string)copy["feature"]!["type"]!).IsEqualTo("Feature");
        await Assert.That(Names(copy)).IsEquivalentTo(["WP1", "WP2"]);
    }

    /// <summary>The names are those the server tells an autopilot, which takes
    /// another name for another waypoint.</summary>
    [Test]
    [Arguments(false, 3, "WP1,Buoy A,WP3,WP4", "Day sail → WP 4")]
    [Arguments(true, 2, "WP5,WP4,WP3", "Day sail → WP 3")]
    public async Task Its_Waypoints_Are_In_The_Order_They_Are_Followed_And_Keep_Their_Names(
        bool reverse, int end, string names, string name)
    {
        var copy = Copy(Route(DaySail), end, next: 1, reverse);

        await Assert.That(string.Join(',', Names(copy))).IsEqualTo(names);
        await Assert.That((string)copy["name"]!).IsEqualTo(name);
        await Assert.That(Points(copy)).StartsWith(reverse ? "[[8,47],[8,47.1],[8,47.2]" : "[[8,47,1.5],[8,47.1]");
    }

    /// <summary>Every waypoint ahead keeps its number.</summary>
    [Test]
    [Arguments(0, "WP1,Buoy A,WP3")]                // the server starts the first leg at the boat
    [Arguments(1, "Rejoin,Buoy A,WP3")]
    [Arguments(2, "WP1,Rejoin,WP3")]
    public async Task A_Leg_That_Began_Elsewhere_Has_Its_Start_In_Place_Of_The_Waypoint_Passed(int next, string names)
    {
        var copy = Copy(Route(DaySail), end: 2, next, legStart: (47.05, 8.3));

        await Assert.That(string.Join(',', Names(copy))).IsEqualTo(names);
        var points = copy["feature"]!["geometry"]!["coordinates"]!.AsArray().Select(p => p!.ToJsonString()).ToArray();
        await Assert.That(points[^1]).IsEqualTo("[8,47.2]");
        if (next > 0) await Assert.That(points[next - 1]).IsEqualTo("[8.3,47.05]");
        else await Assert.That(points).DoesNotContain("[8.3,47.05]");
    }

    [Test]
    public async Task A_Leg_From_The_Waypoint_Before_Keeps_That_Waypoint()
    {
        await Assert.That(string.Join(',', Names(Copy(Route(DaySail), end: 2, next: 2, legStart: (47.1, 8)))))
            .IsEqualTo("WP1,Buoy A,WP3");
    }

    /// <summary>Freeboard would count it as its newest temporary route, and
    /// delete the one its user drew.</summary>
    [Test]
    public async Task It_Has_This_Apps_Mark_And_Not_Freeboards()
    {
        var copy = Copy(Route(DaySail), end: 2, next: 1);

        await Assert.That(copy["feature"]!["properties"]!.AsObject().Select(p => p.Key))
            .IsEquivalentTo(["name", "description", "coordinatesMeta", "onaPlotter"]);
        await Assert.That(Route(copy.ToJsonString()).IsTemporary).IsTrue();
        await Assert.That(Route(DaySail).IsTemporary).IsFalse();
    }

    [Test]
    public async Task A_Copy_Of_A_Copy_Is_Named_After_The_Saved_Route()
    {
        var first = Route(Copy(Route(DaySail), end: 3, next: 1, legStart: (47.05, 8.3)).ToJsonString(), "c1");

        await Assert.That((string)Copy(first, end: 2, next: 1)["name"]!).IsEqualTo("Day sail → WP 3");
    }

    [Test]
    public async Task A_Copy_The_Helm_Made_Their_Own_Is_Copied_Under_Its_Own_Name()
    {
        var mine = Copy(Route(DaySail), end: 3, next: 1);
        mine["name"] = "Mine";

        var copy = Route(Copy(Route(mine.ToJsonString(), "c1"), end: 2, next: 1).ToJsonString(), "c2");

        await Assert.That((TemporaryRoute.SourceNameOf(copy), TemporaryRoute.SourceIdOf(copy))).IsEqualTo(("Mine", "c1"));
    }

    /// <summary>Written anew by a server or a client, but not changed.</summary>
    [Test]
    public async Task It_Is_The_Copy_However_Its_Json_Is_Spelled()
    {
        var copy = Copy(Route(DaySail), end: 2, next: 1);
        var turned = new JsonObject { ["$source"] = "resources-provider", ["timestamp"] = "2026-06-01T10:00:00Z" };
        foreach (var (key, value) in copy.Reverse()) turned[key] = value?.DeepClone();

        await Assert.That(Route(turned.ToJsonString().Replace("[8,47.1]", "[8.0,47.10]")).IsTemporary).IsTrue();
    }

    /// <summary>What somebody has made of it, in any app, is theirs.</summary>
    [Test]
    [Arguments("renamed")]
    [Arguments("described")]
    [Arguments("a point moved")]
    [Arguments("a point named")]
    [Arguments("marked by another app")]
    public async Task It_Is_An_Ordinary_Route_Once_Anybody_Changed_It(string how)
    {
        var copy = Copy(Route(DaySail), end: 2, next: 1);
        var feature = copy["feature"]!;
        switch (how)
        {
            case "renamed": copy["name"] = "Tonight"; break;
            case "described": copy["description"] = "Anchor there"; break;
            case "a point moved": feature["geometry"]!["coordinates"]![2]![1] = 47.21; break;
            case "a point named": feature["properties"]!["coordinatesMeta"]![2]!["name"] = "Bay"; break;
            default: feature["properties"]!["skIcon"] = "anchor"; break;
        }

        await Assert.That(Route(copy.ToJsonString()).IsTemporary).IsFalse();
    }

    [Test]
    [Arguments("""{"temporary":{"created":"2026-06-01T10:00:00Z"}}""")]     // Freeboard's
    [Arguments("""{"onaPlotter":{"copyOf":"a"}}""")]
    [Arguments("""{"onaPlotter":{"copyOf":"a","content":"0123456789ABCDEF"}}""")]
    [Arguments("""{"onaPlotter":1}""")]
    public async Task No_Other_Route_Counts_As_One(string properties)
    {
        var json = JsonNode.Parse(DaySail)!;
        json["feature"]!["properties"] = JsonNode.Parse(properties);

        await Assert.That(Route(json.ToJsonString()).IsTemporary).IsFalse();
    }

    [Test]
    public async Task A_Waypoint_With_A_Broken_Name_Gets_One_Of_Its_Place()
    {
        var route = Route(DaySail.Replace("\"name\": \"WP1\"", "\"name\": \"\\ud800\""));

        var copy = Copy(route, end: 2, next: 1);

        await Assert.That(Names(copy).First()).IsEqualTo("WP1");
    }

    [Test]
    [Arguments("""{"copyOf":"\ud800","copyOfId":"\ud800","content":"0123456789ABCDEF"}, "plannedBy": "\ud800" """)]
    [Arguments("""{"content":"\ud800"}""")]
    public async Task A_Broken_Text_In_The_Mark_Is_As_If_Not_Told(string mark)
    {
        var route = Route(DaySail.Replace("\"coordinatesMeta\"", $"\"onaPlotter\": {mark}, \"coordinatesMeta\""));

        await Assert.That((route.IsTemporary, TemporaryRoute.SourceNameOf(route), TemporaryRoute.SourceIdOf(route)))
            .IsEqualTo((false, (string?)null, (string?)null));
    }
}
