using System.Text.Json;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Resources;
using OnaPlotter.Tests.Services.Resources;

namespace OnaPlotter.Tests.Services.Map;

public class LayerListsTests
{
    private static readonly GeoBounds View = new(South: 47, West: 8, North: 48, East: 9);

    private readonly ResourceStore _store = ResourceStoreTests.NewStore();
    private readonly LayerLists _lists;

    public LayerListsTests() => _lists = new(_store);

    private void Put(string type, string id, string json)
    {
        using var doc = JsonDocument.Parse(json);
        _store.HandleResourceDelta(type, id, doc.RootElement.Clone());
    }

    private void PutRoute(string id, string? name, string coordinates) => Put("routes", id, $$$"""
        {"name":{{{JsonSerializer.Serialize(name)}}},"feature":{"type":"Feature","properties":{},
         "geometry":{"type":"LineString","coordinates":{{{coordinates}}} } } }
        """);

    private void PutWaypoint(string id, string? name, double lat, double lon) => Put("waypoints", id, $$$"""
        {"name":{{{JsonSerializer.Serialize(name)}}},"feature":{"type":"Feature","properties":{},
         "geometry":{"type":"Point","coordinates":[{{{lon}}},{{{lat}}}] } } }
        """);

    private void PutNote(string id, string? title, string? text, double lat, double lon) => Put("notes", id, $$$"""
        {"title":{{{JsonSerializer.Serialize(title)}}},"description":{{{JsonSerializer.Serialize(text)}}},
         "position":{"latitude":{{{lat}}},"longitude":{{{lon}}} } }
        """);

    private void Update(GeoBounds? view = null, string filter = "", bool allCharts = false, params SignalkChart[] charts) =>
        _lists.Update(charts, view, filter, allCharts, activeRouteHref: null);

    private static SignalkChart Chart(string name, params double[]? bounds) => new() { Identifier = name, Name = name, Bounds = bounds };

    // Tablet keyboards add a space after a word.
    [Test]
    [Arguments("harbour ")]
    [Arguments(" harbour")]
    [Arguments(" ")]
    public async Task Spaces_Around_The_Filter_Do_Not_Count(string filter)
    {
        PutRoute("Harbour", "Harbour", "[[8.1,47.5],[8.2,47.5]]");
        PutWaypoint("w", "Harbour", 47.5, 8.5);
        PutNote("n", "Harbour", null, 47.5, 8.5);

        Update(View, filter, charts: Chart("Harbour"));

        await Assert.That(Charts).IsEquivalentTo(["Harbour"]);
        await Assert.That(Routes).IsEquivalentTo(["Harbour"]);
        await Assert.That(Waypoints).IsEquivalentTo(["w"]);
        await Assert.That(Notes).IsEquivalentTo(["n"]);
    }

    [Test]
    public async Task A_Temporary_Route_Is_Listed_Only_While_It_Is_Followed()
    {
        PutRoute("saved", "a", "[[8.1,47.5],[8.2,47.5]]");
        var copy = System.Text.Json.Nodes.JsonNode.Parse("""
            {"name":"a → WP 2","feature":{"type":"Feature","properties":{},
             "geometry":{"type":"LineString","coordinates":[[8.1,47.5],[8.2,47.5]]}}}
            """)!.AsObject();
        TemporaryRoute.Set(copy, "a", "r1");
        Put("routes", "copy", copy.ToJsonString());

        Update(View);
        await Assert.That(Routes).IsEquivalentTo(["saved"]);

        _lists.Update([], View, "", false, activeRouteHref: "/resources/routes/copy");
        await Assert.That(Routes).IsEquivalentTo(["saved", "copy"]);
    }

    private string[] Charts => [.. _lists.Charts.Select(c => c.Name)];
    private string[] Routes => [.. _lists.Routes.Select(r => r.Id)];
    private string[] Waypoints => [.. _lists.Waypoints.Select(w => w.Id)];
    private string[] Notes => [.. _lists.Notes.Select(n => n.Id)];

    [Test]
    [Arguments(47.5, 8.5, true)]
    [Arguments(48.0, 9.0, true)] // on the edge
    [Arguments(48.1, 8.5, false)]
    [Arguments(46.9, 8.5, false)]
    [Arguments(47.5, 7.9, false)]
    [Arguments(47.5, 9.1, false)]
    public async Task Lists_The_Waypoints_And_Notes_In_View(double lat, double lon, bool listed)
    {
        PutWaypoint("w", "Buoy", lat, lon);
        PutNote("n", "Reef", null, lat, lon);

        Update(View);

        await Assert.That(Waypoints).IsEquivalentTo(listed ? ["w"] : Array.Empty<string>());
        await Assert.That(Notes).IsEquivalentTo(listed ? ["n"] : Array.Empty<string>());
    }

    [Test]
    public async Task Lists_The_Charts_And_Routes_That_Reach_Into_The_View()
    {
        PutRoute("through", "a", "[[7,47.5],[10,47.5]]");
        PutRoute("beside", "b", "[[9.5,47.5],[10,47.5]]");
        PutRoute("no points", "c", "[]");
        PutRoute("unreadable point", "d", "[[9.5,47.5],[10,null]]");

        Update(View, charts: [Chart("around", 0, 40, 20, 60), Chart("north of it", 8, 49, 9, 50),
            Chart("no bounds", null), Chart("short bounds", 20, 10)]);

        await Assert.That(Charts).IsEquivalentTo(["around", "no bounds", "short bounds"]);
        await Assert.That(Routes).IsEquivalentTo(["through", "no points"]);
    }

    [Test]
    public async Task The_View_May_Lie_Across_The_Antimeridian()
    {
        PutWaypoint("east", null, -17.5, 179.5);
        PutWaypoint("west", null, -17.5, -179.5);
        PutWaypoint("far", null, -17.5, 0);

        Update(new GeoBounds(-18, 179, -17, 181));

        await Assert.That(Waypoints).IsEquivalentTo(["east", "west"]);
    }

    [Test]
    [Arguments(179.5, 179.7, true)]
    [Arguments(-180, -179.8, true)]
    [Arguments(-1, 1, false)]
    public async Task A_Route_Across_The_Antimeridian_Is_Listed_On_Both_Sides_Of_It_Only(double west, double east, bool listed)
    {
        PutRoute("r", null, "[[179.6,-17.5],[-179.9,-17.5]]");

        Update(new GeoBounds(-18, west, -17, east));

        await Assert.That(Routes).IsEquivalentTo(listed ? ["r"] : Array.Empty<string>());
    }

    [Test]
    public async Task Lists_Everything_Until_The_View_Is_Known()
    {
        PutRoute("r", null, "[[9.5,47.5],[10,47.5]]");
        PutWaypoint("w", null, 10, 10);
        PutNote("n", null, null, 10, 10);

        Update(charts: Chart("c", 1, 1, 2, 2));

        await Assert.That((Charts.Length, Routes.Length, Waypoints.Length, Notes.Length)).IsEqualTo((1, 1, 1, 1));
    }

    [Test]
    public async Task The_Text_Narrows_Every_List_In_Any_Case()
    {
        PutRoute("r1", "To Harbour", "[]");
        PutRoute("harbour-2", null, "[]");
        PutRoute("harbour-3", "Named", "[]");
        PutRoute("r4", "Named", "[]");
        PutWaypoint("w1", "Harbour mouth", 0, 0);
        PutWaypoint("harbour-w", "Buoy", 0, 0);
        PutWaypoint("w3", "Buoy", 0, 0);
        PutNote("n1", "HARBOUR", null, 0, 0);
        PutNote("n2", null, "the harbour office", 0, 0);
        PutNote("harbour-n", "Reef", null, 0, 0);

        Update(filter: "harbour", charts: [Chart("Harbours"), Chart("Coast")]);

        await Assert.That(Charts).IsEquivalentTo(["Harbours"]);
        await Assert.That(Routes).IsEquivalentTo(["r1", "harbour-2", "harbour-3"]);
        await Assert.That(Waypoints).IsEquivalentTo(["w1", "harbour-w"]);
        await Assert.That(Notes).IsEquivalentTo(["n1", "n2"]);
    }

    [Test]
    public async Task A_Route_With_A_Blank_Name_Is_Found_By_Its_Id()
    {
        PutRoute("3f2a9c1e", "  ", "[]");

        Update(filter: "2a9c");

        await Assert.That(Routes).IsEquivalentTo(["3f2a9c1e"]);
    }

    [Test]
    public async Task All_Charts_Lists_The_Ones_Out_Of_View_That_Have_The_Text()
    {
        SignalkChart[] charts = [Chart("Far harbour", 20, 10, 21, 11), Chart("Far coast", 20, 10, 21, 11)];
        Update(View, "harbour", allCharts: false, charts);
        await Assert.That(Charts).IsEmpty();

        _lists.Update(charts, View, "harbour", allCharts: true, activeRouteHref: null);

        await Assert.That(Charts).IsEquivalentTo(["Far harbour"]);
    }

    [Test]
    public async Task Follows_Every_Change_And_Keeps_The_Lists_Without_One()
    {
        PutWaypoint("w", "Buoy", 47.5, 8.5);
        SignalkChart[] charts = [Chart("a"), Chart("b")];
        _lists.Update(charts, View, "", false, activeRouteHref: null);
        var waypoints = _lists.Waypoints;

        // Less than the rows can tell apart.
        _lists.Update(charts, View with { East = 9.00001 }, "", false, activeRouteHref: null);
        await Assert.That(_lists.Waypoints).IsSameReferenceAs(waypoints);

        PutWaypoint("w2", "Buoy", 47.5, 8.5);
        _lists.Update(charts, View, "", false, activeRouteHref: null);
        await Assert.That(Waypoints).IsEquivalentTo(["w", "w2"]);

        _lists.Update([charts[1], charts[0]], View, "", false, activeRouteHref: null);
        await Assert.That(Charts).IsEquivalentTo(["b", "a"], TUnit.Assertions.Enums.CollectionOrdering.Matching);

        _lists.Update(charts, View with { West = 8.6 }, "", false, activeRouteHref: null);
        await Assert.That(Waypoints).IsEmpty();

        _lists.Update(charts, View, "", false, activeRouteHref: null);
        _lists.Update(charts, View, "a", false, activeRouteHref: null);
        await Assert.That(Charts).IsEquivalentTo(["a"]);

        var away = new SignalkChart { Identifier = "away", Name = "away", Bounds = [0, 0, 1, 1] };
        SignalkChart[] more = [away];
        _lists.Update(more, View, "", false, activeRouteHref: null);
        _lists.Update(more, View, "", true, activeRouteHref: null);
        await Assert.That(Charts).IsEquivalentTo(["away"]);

        // The view is no longer known: everything is listed again.
        _lists.Update(more, View, "", false, activeRouteHref: null);
        _lists.Update(more, null, "", false, activeRouteHref: null);
        await Assert.That(Charts).IsEquivalentTo(["away"]);
        var listed = _lists.Charts;
        _lists.Update(more, null, "", false, activeRouteHref: null);
        await Assert.That(_lists.Charts).IsSameReferenceAs(listed);
    }
}
