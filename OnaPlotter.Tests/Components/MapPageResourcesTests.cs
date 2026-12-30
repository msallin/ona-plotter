using OnaPlotter.Services.Api;
using System.Text.Json;
using Bunit;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Components;

/// <summary>What the Map page shows once a resource or a chart changed on the
/// server: its rows in the Layers panel and what it takes off the
/// chart.</summary>
public class MapPageResourcesTests
{
    private const string Self = "vessels.self";

    private static JsonElement RouteJson(string name, double lon) => JsonSerializer.SerializeToElement(new
    {
        name,
        feature = new
        {
            type = "Feature",
            properties = new { },
            geometry = new { type = "LineString", coordinates = new[] { new[] { lon, 47.0 }, new[] { lon, 47.1 } } },
        },
    });

    private static SignalkRoute Route(string id, string name, double lon)
    {
        var route = RouteJson(name, lon).Deserialize<SignalkRoute>()!;
        route.Id = id;
        return route;
    }

    private static void Delete(MapPageFixture page, string type, string id) =>
        page.Resources.HandleResourceDelta(type, id, JsonDocument.Parse("null").RootElement);

    // Shows 7.9 to 8.2 degrees east of the chart.
    private static void Pan(MapPageFixture page) => page.Cut.Instance.OnMapBoundsChanged(7.9, 46.9, 8.2, 47.2, 47.05, 8.05, 12);

    private static async Task OpenAsync(MapPageFixture page, string section)
    {
        if (await page.Cut.InvokeAsync(() => page.Cut.FindAll(".chart-panel").Count == 0)) await page.ClickAsync("Layers panel");
        await page.Cut.InvokeAsync(() =>
        {
            var header = page.Cut.FindAll(".section-toggle").Single(h => h.TextContent.Contains(section));
            return header.GetAttribute("aria-expanded") == "false" ? header.ClickAsync(new()) : Task.CompletedTask;
        });
    }

    private static List<string> Rows(MapPageFixture page, params string[] of) =>
        [.. page.Cut.FindAll(".chart-item .chart-name").Select(n => n.FirstChild!.TextContent.Trim()).Where(of.Contains)];

    [Test]
    public async Task A_Changed_Route_Is_Listed_As_It_Is_Now()
    {
        await using var page = new MapPageFixture();
        page.Routes.Routes.AddRange([Route("near", "Harbour", 8.0), Route("far", "Ocean", 20.0)]);
        await page.RenderAsync();
        await page.Cut.InvokeAsync(() => Pan(page));
        await OpenAsync(page, "Routes");
        await Assert.That(await page.Cut.InvokeAsync(() => Rows(page, "Harbour", "Ocean"))).IsEquivalentTo(["Harbour"]);

        await page.Cut.InvokeAsync(() => page.Resources.HandleResourceDelta("routes", "near", RouteJson("Marina", 8.0)));
        await page.Until(() => Rows(page, "Harbour", "Marina") is ["Marina"]);

        // The chart moves after the change came and before the page took it over.
        await page.Cut.InvokeAsync(() =>
        {
            page.Resources.HandleResourceDelta("routes", "far", RouteJson("Bay", 8.1));
            page.Cut.Instance.OnMapBoundsChanged(7.8, 46.9, 8.2, 47.2, 47.05, 8.0, 12);
        });
        await page.Until(() => Rows(page, "Marina", "Bay") is ["Marina", "Bay"]);
    }

    [Test]
    public async Task The_Panel_Opens_With_What_Is_In_View_Now()
    {
        await using var page = new MapPageFixture();
        page.Routes.Routes.AddRange([Route("near", "Harbour", 8.0), Route("far", "Ocean", 20.0)]);
        await page.RenderAsync();
        await page.Cut.InvokeAsync(() => Pan(page));
        await OpenAsync(page, "Routes");
        await Assert.That(await page.Cut.InvokeAsync(() => Rows(page, "Harbour", "Ocean"))).IsEquivalentTo(["Harbour"]);

        // While it is closed, the chart moves on and a route changes.
        await page.ClickAsync("Layers panel");
        await page.Cut.InvokeAsync(() =>
        {
            page.Cut.Instance.OnMapBoundsChanged(19.9, 46.9, 20.2, 47.2, 47.05, 20.05, 12);
            page.Resources.HandleResourceDelta("routes", "far", RouteJson("Atoll", 20.1));
        });
        await OpenAsync(page, "Routes");

        await Assert.That(await page.Cut.InvokeAsync(() => Rows(page, "Harbour", "Ocean", "Atoll"))).IsEquivalentTo(["Atoll"]);
    }

    [Test]
    public async Task A_Moved_Chart_Is_Listed_In_Its_New_Place()
    {
        await using var page = new MapPageFixture();
        foreach (var id in new[] { "A", "B" })
            page.Charts.Add(new() { Identifier = id, Name = $"Chart {id}", Type = "tilelayer", Format = "png", TilemapUrl = "/t/{z}/{x}/{y}" });
        page.Settings.EnabledChartIds = new HashSet<string> { "A", "B" };
        await page.RenderAsync();
        await OpenAsync(page, "Charts");
        // Both are drawn, so the first can move down.
        await page.Until(() => page.Cut.FindAll("button[title='Move down in list']").FirstOrDefault()?.HasAttribute("disabled") == false);
        var before = await page.Cut.InvokeAsync(() => Rows(page, "Chart A", "Chart B"));

        await page.ClickElementAsync($"button[aria-label='Move {before[0]} down']");

        await page.Until(() => Rows(page, "Chart A", "Chart B").SequenceEqual([before[1], before[0]]));
    }

    [Test]
    public async Task A_Deleted_Active_Route_Leaves_The_Chart_Without_Another_Position()
    {
        await using var page = new MapPageFixture();
        page.Routes.Routes.Add(Route("r1", "Harbour", 8.0));
        await page.RenderAsync();
        await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":47,"longitude":8}"""),
            ("navigation.course.activeRoute", """{"href":"/resources/routes/r1","pointIndex":0,"pointTotal":2,"reverse":false}"""));
        await page.Until(() => page.Calls.ContainsKey("SetActiveRoute"));
        int cleared = await page.Cut.InvokeAsync(() => page.Calls.GetValueOrDefault("ClearActiveRoute"));

        await page.Cut.InvokeAsync(() => Delete(page, "routes", "r1"));
        page.PassDataTick();

        await page.Until(() => page.Calls.GetValueOrDefault("ClearActiveRoute") > cleared);
    }

    [Test]
    public async Task A_Change_To_The_Active_Route_Draws_It_Once()
    {
        await using var page = new MapPageFixture();
        page.Routes.Routes.AddRange([Route("r1", "Harbour", 8.0), Route("r2", "Bay", 8.1)]);
        page.Settings.EnabledRouteIds = new HashSet<string> { "r1", "r2" };
        await page.RenderAsync();
        await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":47,"longitude":8}"""),
            ("navigation.course.activeRoute", """{"href":"/resources/routes/r1","pointIndex":0,"pointTotal":2,"reverse":false}"""));
        await page.Until(() => page.CallsFor("r1") is [.., "RemoveRoute"] && page.Calls.ContainsKey("SetActiveRoute"));
        var before = await page.Cut.InvokeAsync(() =>
            (Active: page.Calls["SetActiveRoute"], Saved: page.CallsFor("r1").Count, Other: page.CallsFor("r2").Count));

        // r2, which is not active, tells when both changes went through.
        await page.Cut.InvokeAsync(() =>
        {
            page.Resources.HandleResourceDelta("routes", "r1", RouteJson("Marina", 8.05));
            page.Resources.HandleResourceDelta("routes", "r2", RouteJson("Atoll", 8.15));
        });
        await page.Until(() => page.CallsFor("r2").Count > before.Other && page.Calls["SetActiveRoute"] > before.Active);

        await Assert.That(await page.Cut.InvokeAsync(() => page.CallsFor("r1").Skip(before.Saved).Contains("UpdateRoute"))).IsFalse();
    }

    [Test]
    public async Task A_Changed_Active_Route_Keeps_Its_New_Line_Also_Once_The_Course_Ends()
    {
        await using var page = new MapPageFixture();
        // The list and a read of the route give the former line throughout.
        page.Routes.Routes.Add(Route("r1", "Harbour", 8.0));
        page.Settings.EnabledRouteIds = new HashSet<string> { "r1" };
        await page.RenderAsync();
        await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":47,"longitude":8}"""),
            ("navigation.course.activeRoute", """{"href":"/resources/routes/r1","pointIndex":0,"pointTotal":2,"reverse":false}"""));
        await page.Until(() => page.CallsFor("r1") is [.., "RemoveRoute"] && page.Calls.ContainsKey("SetActiveRoute"));
        int drawn = await page.Cut.InvokeAsync(() => page.Calls["SetActiveRoute"]);

        await page.Cut.InvokeAsync(() => page.Resources.HandleResourceDelta("routes", "r1", RouteJson("Marina", 8.05)));
        await page.Until(() => page.Calls["SetActiveRoute"] > drawn);
        await Assert.That(await LastDrawAsync("SetActiveRoute")).Contains("8.05");

        await page.ReceiveAsync(Self, ("navigation.course.activeRoute", "null"), ("navigation.course.nextPoint", "null"));
        await page.Until(() => page.CallsFor("r1") is [.., "UpdateRoute"]);
        await Assert.That(await LastDrawAsync("UpdateRoute")).Contains("8.05");

        Task<string> LastDrawAsync(string function) =>
            page.Cut.InvokeAsync(() => page.Log.Last(c => c.Function == function).ToString());
    }

    private static async Task<MapPageFixture> WithOneOfEachAsync()
    {
        var page = new MapPageFixture();
        page.Routes.Routes.Add(Route("r1", "Harbour", 8.0));
        page.Routes.DeleteHook = _ => ApiResult.Ok;
        page.Settings.EnabledRouteIds = new HashSet<string> { "r1" };
        page.Waypoints.Waypoints.Add(new() { Id = "w1", Name = "Buoy", Latitude = 47, Longitude = 8 });
        page.Notes.Notes.Add(new() { Id = "n1", Title = "Shop", Position = new() { Latitude = 47, Longitude = 8 } });
        page.Regions.Regions.Add(new() { Id = "g1", Name = "Reef", OuterRings = [[[47, 8], [47, 8.1], [47.1, 8.1]]] });
        await page.RenderAsync();
        await page.Until(() => new[] { "r1", "w1", "n1", "g1" }.All(id => page.CallsFor(id).Count > 0));
        return page;
    }

    [Test]
    [Arguments("routes", "r1", "RemoveRoute")]
    [Arguments("waypoints", "w1", "RemoveWaypointMarker")]
    [Arguments("notes", "n1", "RemoveNoteMarker")]
    [Arguments("regions", "g1", "RemoveRegion")]
    public async Task What_Is_Deleted_Elsewhere_Leaves_The_Chart(string type, string id, string removal)
    {
        await using var page = await WithOneOfEachAsync();

        await page.Cut.InvokeAsync(() => Delete(page, type, id));

        await page.Until(() => page.CallsFor(id)[^1] == removal);
    }

    /// <summary>What another client deletes may only be missing for a
    /// while.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Only_A_Route_The_Helm_Deletes_Is_Switched_Off_For_Good(bool byHelm)
    {
        await using var page = await WithOneOfEachAsync();

        await page.Cut.InvokeAsync(() => byHelm ? page.Cut.Instance.DeleteRouteById("r1", isTemporary: false) : DeleteElsewhere());
        await page.Until(() => page.CallsFor("r1")[^1] == "RemoveRoute");

        await Assert.That(page.Settings.EnabledRouteIds.Contains("r1")).IsEqualTo(!byHelm);

        Task DeleteElsewhere()
        {
            Delete(page, "routes", "r1");
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task Focusing_A_Hidden_Region_Shows_The_Regions_Again()
    {
        await using var page = await WithOneOfEachAsync();
        await OpenAsync(page, "Regions");
        bool Shown() => page.Cut.Find(".notes-visible-toggle input").HasAttribute("checked");
        await page.Cut.InvokeAsync(() => page.Cut.Find(".notes-visible-toggle input").ChangeAsync(new() { Value = false }));
        await Assert.That(await page.Cut.InvokeAsync(Shown)).IsFalse();

        await page.ClickInLayersAsync("Regions", "Reef", "Zoom the map to this region");

        await Assert.That(page.CallsFor("g1").TakeLast(2)).IsEquivalentTo(["AddRegion", "FocusRegion"]);
        await OpenAsync(page, "Regions");
        await Assert.That(await page.Cut.InvokeAsync(Shown)).IsTrue();
    }

    [Test]
    public async Task A_Page_Left_Right_After_A_Deletion_Does_Not_Touch_The_Chart()
    {
        await using var page = await WithOneOfEachAsync();
        var left = Task.CompletedTask;
        int drawn = 0;

        await page.Cut.InvokeAsync(() =>
        {
            Delete(page, "routes", "r1");
            Delete(page, "waypoints", "w1");
            Delete(page, "notes", "n1");
            Delete(page, "regions", "g1");
            drawn = page.Log.Count;
            left = page.LeaveAsync();
        });
        await left;
        await page.Cut.InvokeAsync(() => { });

        await Assert.That(page.Log.Skip(drawn).Select(c => c.Function)).IsEmpty();
    }
}
