using System.Text.Json;
using System.Text.Json.Nodes;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Routes;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Routes;

/// <summary>How far back a route that ends early can be followed, and where the
/// helm is sent instead. That each way to move asks is in
/// MapPageRouteFollowingTests.</summary>
public class RouteStepBackTests
{
    private const string Advice = ". Navigate 'Day sail' from WP 2 instead";

    private readonly Dictionary<string, SignalkRoute> _stored = [];

    private static SignalkRoute Read(string id, string json) =>
        ResourceNormalizer.Route(id, ResourceNormalizer.ReadRoute(JsonElement.Parse(json))!)!;

    private void Store(string id, string? name, params double[] latitudes) => _stored[id] = Read(id, $$$"""
        {"name":{{{JsonSerializer.Serialize(name)}}},"feature":{"type":"Feature","properties":{},"geometry":{"type":"LineString",
         "coordinates":[{{{string.Join(',', latitudes.Select(lat => FormattableString.Invariant($"[8,{lat}]")))}}}] } } }
        """);

    /// <summary>Shortens a route on the leg to <paramref name="next"/>, which
    /// began between two waypoints.</summary>
    private void Shorten(string from, string id, int end, int next, bool reverse = false)
    {
        var route = _stored[from];
        _stored[id] = Read(id, TemporaryRouteCopy.Of(route,
            RouteProgress.InTravelOrder(RouteGeometry.Of(route).Value!.Coords, reverse), reverse, end, next, (47.15, 8.1)).ToJsonString());
    }

    private string? Refusal(int to, string id = "copy", bool reverse = false) =>
        RouteStepBack.RefusalOf(new(id, reverse, null), to, _stored.GetValueOrDefault);

    // Day sail, on the leg to WP 4: the leg's start is in the place of WP 3.
    public RouteStepBackTests()
    {
        Store("r1", "Day sail", 47.0, 47.1, 47.2, 47.3, 47.4, 47.5);
        Shorten("r1", "copy", end: 4, next: 3);
    }

    [Test]
    [Arguments(0, "this shortened route does not go back to WP 1. Navigate 'Day sail' from WP 1 instead")]
    [Arguments(2, "this shortened route does not go back to WP 3. Navigate 'Day sail' from WP 3 instead")]
    [Arguments(3, null)]
    [Arguments(4, null)]
    public async Task It_Goes_Back_No_Further_Than_Where_The_Leg_Began(int to, string? refusal) =>
        await Assert.That(Refusal(to)).IsEqualTo(refusal);

    [Test]
    public async Task The_Stored_Route_Itself_Goes_Back_Anywhere() =>
        await Assert.That(Refusal(0, id: "r1")).IsNull();

    [Test]
    public async Task A_Route_That_Is_Not_Stored_Refuses_Nothing() =>
        await Assert.That(Refusal(1, id: "gone")).IsNull();

    /// <summary>The number would be another place, or lead another way.</summary>
    [Test]
    [Arguments("removed", "")]
    [Arguments("changed", "")]
    [Arguments("shorter", "")]
    [Arguments("turned round", "")]
    [Arguments("renamed", ". Navigate 'Evening sail' from WP 2 instead")]
    [Arguments("without a name", ". Navigate the stored route from WP 2 instead")]
    [Arguments("goes on", Advice)]
    [Arguments("ends where the copy does", Advice)]
    [Arguments("shortened twice", Advice)]
    public async Task The_Helm_Is_Sent_To_The_Stored_Route_Only_If_It_Leads_The_Same_Way(string stored, string advice)
    {
        switch (stored)
        {
            case "removed": _stored.Remove("r1"); break;
            case "changed": Store("r1", "Day sail", 47.0, 47.05, 47.1, 47.2, 47.3, 47.4, 47.5); break;
            case "shorter": Store("r1", "Day sail", 47.0, 47.1, 47.2); break;
            case "turned round": Shorten("r1", "copy", end: 4, next: 3, reverse: true); break;
            case "renamed": Store("r1", "Evening sail", 47.0, 47.1, 47.2, 47.3, 47.4, 47.5); break;
            case "without a name": Store("r1", null, 47.0, 47.1, 47.2, 47.3, 47.4, 47.5); break;
            case "goes on": Store("r1", "Day sail", 47.0, 47.1, 47.2, 47.3, 47.4, 47.6, 47.7); break;
            case "ends where the copy does": Store("r1", "Day sail", 47.0, 47.1, 47.2, 47.3, 47.4); break;
            case "shortened twice":
                Shorten("copy", "again", end: 3, next: 3);
                _stored["copy"] = _stored["again"];
                break;
        }
        await Assert.That(Refusal(1)).IsEqualTo("this shortened route does not go back to WP 2" + advice);
    }

    /// <summary>Such a place is no waypoint to go back to.</summary>
    [Test]
    [Arguments(false, 2)]
    [Arguments(true, 3)]
    public async Task Of_Two_Places_Where_A_Leg_Began_The_Later_One_Followed_Counts(bool reverse, int start)
    {
        const string Began = """{"onaPlotter":{"legStart":true}}""";
        _stored["mine"] = Read("mine", $$$$"""
            {"feature":{"type":"Feature","geometry":{"type":"LineString","coordinates":[[8,47],[8,47.1],[8,47.2],[8,47.3],[8,47.4]]},
             "properties":{"coordinatesMeta":[{},{{{{Began}}}},{{{{Began}}}},{},{}]}}}
            """);

        var refused = Enumerable.Range(0, 5).Where(to => Refusal(to, "mine", reverse) == RouteLegMoves.LegStart);

        await Assert.That(refused).IsEquivalentTo([start]);
    }

    /// <summary>It is an ordinary route then, which may well be started at its
    /// first waypoint.</summary>
    [Test]
    [Arguments(1, null)]
    [Arguments(2, RouteLegMoves.LegStart)]
    public async Task A_Copy_The_Helm_Renamed_Goes_Back_To_Any_Waypoint(int to, string? refusal)
    {
        var body = JsonNode.Parse(_stored["copy"].Stored!.Value.GetRawText())!;
        body["name"] = "Mine";
        _stored["copy"] = Read("copy", body.ToJsonString());
        await Assert.That(Refusal(to)).IsEqualTo(refusal);
    }
}
