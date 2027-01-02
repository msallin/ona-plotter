using OnaPlotter.Utilities;
using OnaPlotter.Tests.Services.Routes;
using OnaPlotter.Services.Routes;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Tests.Services.Resources;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The Resources page: its lists tell a failed load from an empty server, an
/// import can be cancelled and repeated, and a rename (a row's
/// Edit button) and a delete reach the server and the list.
/// </summary>
public class ResourcesPageTests
{
    private const string Anchorage = """
        { "name": "WPT 14:02", "description": "Sand, 6 m, good holding", "feature": { "type": "Feature",
          "geometry": { "type": "Point", "coordinates": [8.5, 47.4] }, "properties": {} } }
        """;

    private const string ActiveMob = """
        { "name": "MOB: 14:02", "feature": { "type": "Feature", "properties": { "isMob": true, "isActive": true },
          "geometry": { "type": "Point", "coordinates": [8.5, 47.4] } } }
        """;
    private const string ClearedMob = """
        { "name": "MOB: 14:02", "feature": { "type": "Feature", "properties": { "isMob": true },
          "geometry": { "type": "Point", "coordinates": [8.5, 47.4] } } }
        """;

    [Test]
    public async Task ARename_AndADelete_ReachTheServerAndTheList()
    {
        var server = new FakeResourceServer("waypoints") { Server = { ["w1"] = JsonNode.Parse(Anchorage)! } };
        using var f = new Fixture(WaypointsOf(server), new FakeNoteApi(), "Anchorage");
        var cut = await f.RenderAsync();
        OpenTab(cut, "Waypoints");

        Click(cut, "Edit");

        await Assert.That(server.Server["w1"]["name"]!.GetValue<string>()).IsEqualTo("Anchorage");
        await Assert.That(server.Server["w1"]["description"]!.GetValue<string>()).IsEqualTo("Sand, 6 m, good holding");
        await Assert.That(cut.Find(".resources-body").TextContent).Contains("Anchorage");

        Click(cut, "Delete");

        await Assert.That(server.Server.Count).IsEqualTo(0);
        f.Time.Advance(TimeSpan.FromSeconds(1));
        cut.WaitForState(() => cut.Find(".resources-body").TextContent.Contains("No waypoints on the server."));
    }

    [Test]
    public async Task TheOpenTab_IsTheSelectedOne()
    {
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "");
        var cut = await f.RenderAsync();

        OpenTab(cut, "Waypoints");

        await Assert.That(cut.FindAll("[role=tab]").Select(t => t.GetAttribute("aria-selected") ?? ""))
            .IsEquivalentTo(["false", "true", "false", "false"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task ManyStoreChangesAtOnce_ShowTogether_WithTheLastState()
    {
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "");
        var cut = await f.RenderAsync();
        OpenTab(cut, "Waypoints");
        int renders = cut.RenderCount;

        await cut.InvokeAsync(async () =>
        {
            for (int i = 1; i <= 20; i++) await f.Store.CreateWaypointAsync(new NewWaypoint($"w{i}", $"Mark {i}", 54.0, 11.0));
        });
        await Assert.That(cut.RenderCount).IsEqualTo(renders + 1);

        f.Time.Advance(TimeSpan.FromSeconds(1));
        cut.WaitForState(() => cut.FindAll("tbody tr").Count == 20);
        await Assert.That(cut.RenderCount).IsEqualTo(renders + 2);
        await Assert.That(cut.Find(".resources-body").TextContent).Contains("Mark 20");
    }

    [Test]
    public async Task TemporaryRoutes_AreListedApart_AndKeptOrDeleted_ButNotWhileOneIsFollowed()
    {
        var server = new CourseServer();
        foreach (var id in new[] { "saved", "copy", "other", "resumed" })
        {
            var route = JsonNode.Parse($$$"""
                {"name":"{{{id}}}","feature":{"type":"Feature","properties":{},
                 "geometry":{"type":"LineString","coordinates":[[8,47],[8,47.1]]} } }
                """)!.AsObject();
            if (id != "saved") TemporaryRoute.Set(route, "Day sail", "r1");
            server.Routes[id] = route;
        }
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "", server.RouteApi, course: server.Course);
        f.Client.Data.ApplyString(OnaPlotter.Utilities.SkPaths.Navigation.Course.ActiveRouteHref, "/resources/routes/copy");
        var cut = await f.RenderAsync();
        await Assert.That(cut.Find(".resources-tab-count").TextContent).IsEqualTo("1");
        await Assert.That(cut.Find(".temporary-routes summary").TextContent).IsEqualTo("Temporary routes (3)");

        await ClickInAsync("copy", "Delete");
        await Assert.That(f.Toasts.Active.Single().Message).StartsWith("This route is being followed");
        await ClickInAsync("other", "Delete");
        // Another plotter undoes its Stop while the question is open.
        f.Confirmations.WhileAsked = () => server.Follow("resumed", 1);
        await ClickInAsync("resumed", "Delete");
        await Assert.That(f.Toasts.Active.Select(t => t.Message)).Contains("Delete route 'resumed' failed: it is being followed, stop the navigation first");
        await ClickInAsync("resumed", "Keep");
        // The same for a route of the helm's own.
        f.Confirmations.WhileAsked = () => server.Follow("saved", 1);
        await cut.InvokeAsync(() => cut.FindAll("button")
            .Single(b => b.TextContent == "Delete" && b.Closest(".temporary-routes") is null).ClickAsync(new()));
        cut.WaitForState(() => f.Toasts.Active.Any(t => t.Message.StartsWith("Delete route 'saved' failed: it is being followed")));
        await ClickInAsync("copy", "Keep");

        await Assert.That(server.Routes.Keys).IsEquivalentTo(["saved", "copy", "resumed"]);
        f.Time.Advance(TimeSpan.FromSeconds(1));
        cut.WaitForState(() => cut.FindAll(".temporary-routes").Count == 0);
        await Assert.That(cut.Find(".resources-tab-count").TextContent).IsEqualTo("3");

        Task ClickInAsync(string route, string button) => cut.InvokeAsync(() => cut.FindAll(".temporary-routes tbody tr")
            .Single(r => r.TextContent.Contains(route)).QuerySelectorAll("button").Single(b => b.TextContent == button).ClickAsync(new()));
    }

    [Test]
    public async Task TheRoutesLengths_TheTemporaryOnesToo_AreInTheHelmsDistances_TwoDecimalsBelowTen()
    {
        var server = new FakeResourceServer("routes");
        foreach (var id in new[] { "saved", "copy" })
        {
            var route = JsonNode.Parse("""
                {"name":"R","distance":18520,"feature":{"type":"Feature","properties":{},
                 "geometry":{"type":"LineString","coordinates":[[8,47],[8,47.1]]} } }
                """)!.AsObject();
            if (id == "copy")
            {
                route["distance"] = 9260;
                TemporaryRoute.Set(route, "Day sail", "r1");
            }
            server.Server[id] = route;
        }
        var routes = new RouteApi(new HttpClient(server), ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "", routes);
        f.ShowIn(OnaPlotter.Utilities.UnitSystem.ImperialUs);

        var cut = await f.RenderAsync();

        var lengths = cut.FindAll("td").Select(d => d.TextContent).Where(t => t.EndsWith(" mi") || t.EndsWith(" nm"));
        await Assert.That(lengths).IsEquivalentTo(["11.5 mi", "5.75 mi"]);
    }

    [Test]
    public async Task ARouteWithoutALength_ReadsDashes_InBothLists()
    {
        var server = new FakeResourceServer("routes");
        foreach (var id in new[] { "saved", "copy" })
        {
            var route = JsonNode.Parse("""
                {"name":"R","feature":{"type":"Feature","properties":{},
                 "geometry":{"type":"LineString","coordinates":[[8,47],[8,47.1]]} } }
                """)!.AsObject();
            if (id == "copy") TemporaryRoute.Set(route, "Day sail", "r1");
            server.Server[id] = route;
        }
        var routes = new RouteApi(new HttpClient(server), ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "", routes);

        var cut = await f.RenderAsync();

        await Assert.That(cut.FindAll("td").Count(d => d.TextContent == "--")).IsEqualTo(2);
    }

    [Test]
    public async Task TheFilter_ShowsTheMatchingRows()
    {
        var waypoints = new FakeWaypointApi();
        for (int i = 1; i <= 8; i++) waypoints.Waypoints.Add(new SignalkWaypoint { Id = $"w{i}", Name = $"Mark {i}" });
        using var f = new Fixture(waypoints, new FakeNoteApi(), "");
        var cut = await f.RenderAsync();
        OpenTab(cut, "Waypoints");

        cut.Find(".resources-filter").Input("mark 7");
        await Assert.That(cut.FindAll("tbody tr").Single().TextContent).Contains("Mark 7");

        cut.Find(".resources-filter").Input("buoy");
        await Assert.That(cut.Find(".resources-body").TextContent).Contains("No waypoints match the filter.");
    }

    // A route and a region go by their name, a note by its title.
    [Test]
    [Arguments("Routes")]
    [Arguments("Regions")]
    [Arguments("Notes")]
    public async Task TheFilter_GoesByWhatTheTabCallsARow(string tab)
    {
        var (routes, notes, regions) = (new FakeRouteApi(), new FakeNoteApi(), new FakeRegionApi());
        for (int i = 1; i <= 7; i++)
        {
            routes.Routes.Add(new SignalkRoute
            {
                Id = $"r{i}", Name = $"Mark {i}",
                Feature = new()
                {
                    Type = "Feature",
                    Geometry = new() { Type = "LineString", Coordinates = JsonElement.Parse("[[8,47],[8,47.1]]") },
                },
            });
            notes.Notes.Add(new SignalkNote { Id = $"n{i}", Title = $"Mark {i}", Position = new() { Latitude = 47, Longitude = 8 } });
            regions.Regions.Add(new SignalkRegion { Id = $"g{i}", Name = $"Mark {i}", OuterRings = [[[47, 8], [47.1, 8], [47.1, 8.1]]] });
        }
        // What has no name matches no filter.
        notes.Notes.Add(new SignalkNote { Id = "n8", Position = new() { Latitude = 47, Longitude = 8 } });
        using var f = new Fixture(new FakeWaypointApi(), notes, "", routes, regions);
        var cut = await f.RenderAsync();
        OpenTab(cut, tab);

        cut.Find(".resources-filter").Input("mark 7");

        await Assert.That(cut.FindAll("tbody tr").Single().TextContent).Contains("Mark 7");
    }

    [Test]
    public async Task TheFilterBox_StaysWhileItFilters_ThoughFewRowsAreLeft()
    {
        var waypoints = new FakeWaypointApi();
        for (int i = 1; i <= 7; i++) waypoints.Waypoints.Add(new SignalkWaypoint { Id = $"w{i}", Name = $"Mark {i}" });
        using var f = new Fixture(waypoints, new FakeNoteApi(), "");
        var cut = await f.RenderAsync();
        OpenTab(cut, "Waypoints");
        cut.Find(".resources-filter").Input("mark 1");

        await cut.InvokeAsync(() => f.Store.DeleteWaypointAsync("w7"));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        cut.WaitForState(() => cut.FindAll(".resources-tabs button")[1].TextContent.Contains('6'));

        cut.Find(".resources-filter").Input("");
        await Assert.That(cut.FindAll("tbody tr").Count).IsEqualTo(6);
        await Assert.That(cut.FindAll(".resources-filter")).IsEmpty();
    }

    [Test]
    [Arguments(HttpStatusCode.GatewayTimeout, "No answer to the delete of waypoint 'WPT 14:02'. It may have been deleted")]
    [Arguments(HttpStatusCode.InternalServerError, "Delete waypoint 'WPT 14:02' failed: HTTP 500")]
    public async Task ADeleteThatDidNotGoThrough_KeepsTheRow_AndTellsALostAnswerFromARefusal(HttpStatusCode answer, string told)
    {
        var server = new FakeResourceServer("waypoints") { Server = { ["w1"] = JsonNode.Parse(Anchorage)! }, Refuse = answer };
        using var f = new Fixture(WaypointsOf(server), new FakeNoteApi(), "");
        var cut = await f.RenderAsync();
        OpenTab(cut, "Waypoints");

        Click(cut, "Delete");

        cut.WaitForState(() => f.Toasts.Active.Count > 0);
        await Assert.That(f.Toasts.Active.Single().Message).StartsWith(told);
        await Assert.That(cut.Find(".resources-body").TextContent).Contains("WPT 14:02");
    }

    [Test]
    [Arguments(null, "0")]
    [Arguments("""{"type":"Feature"}""", "0")]
    [Arguments("""{"type":"Feature","geometry":{"type":"LineString"}}""", "0")]
    [Arguments("""{"type":"Feature","geometry":{"type":"LineString","coordinates":"none"}}""", "0")]
    [Arguments("""{"type":"Feature","geometry":{"type":"LineString","coordinates":[[8,47],[8,47.1]]}}""", "2")]
    public async Task ARoute_ShowsHowManyWaypointsItHas(string? feature, string count)
    {
        var routes = new FakeRouteApi();
        routes.Routes.Add(new SignalkRoute
        {
            Id = "r1",
            Name = "R",
            Feature = feature is null ? null : JsonSerializer.Deserialize<GeoJsonFeature>(feature, JsonSerializerOptions.Web),
        });
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "", routes);

        var cut = await f.RenderAsync();

        await Assert.That(cut.FindAll("tbody td").Select(d => d.TextContent)).Contains(count);
    }

    [Test]
    public async Task WhatHasNoName_IsListedAsOnTheChart()
    {
        var routes = new FakeRouteApi();
        routes.Routes.Add(new SignalkRoute { Id = "11111111-route", Name = " " });
        var waypoints = new FakeWaypointApi();
        waypoints.Waypoints.Add(new SignalkWaypoint { Id = "22222222-waypoint", Name = "" });
        var notes = new FakeNoteApi();
        notes.Notes.Add(new SignalkNote { Id = "33333333-note" });
        var regions = new FakeRegionApi();
        regions.Regions.Add(new SignalkRegion { Id = "44444444-region" });
        using var f = new Fixture(waypoints, notes, "", routes, regions);
        var cut = await f.RenderAsync();

        foreach (var (tab, name) in new[]
        {
            ("Routes", "11111111"), ("Waypoints", "22222222"), ("Notes", "(untitled)"), ("Regions", "(untitled)"),
        })
        {
            OpenTab(cut, tab);
            await Assert.That(cut.Find("tbody td").TextContent).IsEqualTo(name);
        }
    }

    [Test]
    [Arguments("\"title\": \"Fuel\", ")]
    [Arguments("")]
    public async Task ANoteRename_KeepsTheDescription(string title)
    {
        var server = new FakeResourceServer("notes")
        {
            Server =
            {
                ["n1"] = JsonNode.Parse($$"""
                    { {{title}}"description": "Diesel until 18:00", "position": { "latitude": 47.4, "longitude": 8.5 } }
                    """)!,
            },
        };
        var notes = new NoteApi(new HttpClient(server), ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<NoteApi>.Instance);
        using var f = new Fixture(new FakeWaypointApi(), notes, "Fuel dock");
        var cut = await f.RenderAsync();
        OpenTab(cut, "Notes");

        Click(cut, "Edit");

        await Assert.That(server.Server["n1"]["title"]!.GetValue<string>()).IsEqualTo("Fuel dock");
        await Assert.That(server.Server["n1"]["description"]!.GetValue<string>()).IsEqualTo("Diesel until 18:00");
    }

    [Test]
    public async Task AnActiveMob_IsNotDeleted_WhileAMobAlarmStands_NotEvenOneThatCameWithTheQuestion()
    {
        var server = new FakeResourceServer("waypoints") { Server = { ["m1"] = JsonNode.Parse(ActiveMob)! } };
        using var f = new Fixture(WaypointsOf(server), new FakeNoteApi(), "");
        var cut = await f.RenderAsync();
        OpenTab(cut, "Waypoints");

        f.Confirmations.WhileAsked = () => f.Notifications.Apply("notifications.mob.x", "emergency", "MOB");
        Click(cut, "Delete");
        Click(cut, "Delete");

        await Assert.That(server.Server.Count).IsEqualTo(1);
        await Assert.That(f.Confirmations.CallCount).IsEqualTo(1);
        await Assert.That(f.Toasts.Active.Single().Message).IsEqualTo("This MOB is still active. Clear it on the chart first.");
    }

    // The plain question was no yes to losing the position of a casualty.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AWaypointThatBecomesAnActiveMob_WhileTheHelmIsAsked_IsAskedAboutAgain(bool agrees)
    {
        var server = new FakeResourceServer("waypoints") { Server = { ["m1"] = JsonNode.Parse(ClearedMob.Replace("\"isMob\": true", "\"isMob\": false"))! } };
        using var f = new Fixture(WaypointsOf(server), new FakeNoteApi(), "");
        var cut = await f.RenderAsync();
        OpenTab(cut, "Waypoints");
        f.Confirmations.WhileAsked = () =>
        {
            if (f.Confirmations.CallCount == 1)
                f.Store.HandleResourceDelta("waypoints", "m1", JsonElement.Parse(ActiveMob));
            else f.Confirmations.AutoConfirm = agrees;
        };

        Click(cut, "Delete");

        await Assert.That(f.Confirmations.CallCount).IsEqualTo(2);
        await Assert.That(f.Confirmations.LastMessage).IsEqualTo("This MOB is still marked active. Delete 'MOB: 14:02' and its position?");
        await Assert.That(server.Server.Count).IsEqualTo(agrees ? 0 : 1);
    }

    [Test]
    public async Task ANoteWithoutATitle_IsAskedAboutByItsShortId()
    {
        using var f = OneOfEach();
        var cut = await f.RenderAsync();
        OpenTab(cut, "Notes");
        string id = f.Store.Notes[0].Id;
        await cut.InvokeAsync(() => f.Store.HandleResourceDelta("notes", id,
            JsonElement.Parse("""{"position":{"latitude":47,"longitude":8}}""")));
        f.Confirmations.AutoConfirm = false;

        Click(cut, "Delete");

        await Assert.That(f.Confirmations.LastMessage).IsEqualTo($"Delete note '{ShortId.Of(id)}'?");
    }

    [Test]
    public async Task AnActiveMob_WithoutAnAlarm_IsDeletedAfterAStrongerQuestion()
    {
        var server = new FakeResourceServer("waypoints") { Server = { ["m1"] = JsonNode.Parse(ActiveMob)! } };
        using var f = new Fixture(WaypointsOf(server), new FakeNoteApi(), "");
        var cut = await f.RenderAsync();
        OpenTab(cut, "Waypoints");

        Click(cut, "Delete");

        await Assert.That(f.Confirmations.LastMessage).IsEqualTo("This MOB is still marked active. Delete 'MOB: 14:02' and its position?");
        await Assert.That(server.Server.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AMobWaypoint_OffersDelete_ButNoEdit()
    {
        var server = new FakeResourceServer("waypoints") { Server = { ["m1"] = JsonNode.Parse(ClearedMob)! } };
        using var f = new Fixture(WaypointsOf(server), new FakeNoteApi(), "Buoy");
        // Another MOB's alarm stands: the cleared pin is history all the same.
        f.Notifications.Apply("notifications.mob.x", "emergency", "MOB");
        var cut = await f.RenderAsync();
        OpenTab(cut, "Waypoints");

        await Assert.That(cut.FindAll("button").Any(b => b.TextContent == "Edit")).IsFalse();
        Click(cut, "Delete");

        await Assert.That(f.Confirmations.LastMessage).IsEqualTo("Delete waypoint 'MOB: 14:02'?");
        await Assert.That(server.Server.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AMobTheStoreKnowsOfBeforeItsRow_IsNotRenamed()
    {
        var server = new FakeResourceServer("waypoints") { Server = { ["w1"] = JsonNode.Parse(Anchorage)! } };
        using var f = new Fixture(WaypointsOf(server), new FakeNoteApi(), "Buoy");
        var cut = await f.RenderAsync();
        OpenTab(cut, "Waypoints");
        // The first change shows at once, so that the next one is still held.
        await cut.InvokeAsync(() => f.Store.CreateWaypointAsync(new NewWaypoint("w2", "Mark", 54.0, 11.0)));
        server.Server["w1"] = JsonNode.Parse(ClearedMob)!;
        await cut.InvokeAsync(() => f.Store.RefreshAllAsync());

        cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("WPT 14:02"))
            .QuerySelectorAll("button").Single(b => b.TextContent == "Edit").Click();

        await Assert.That(f.Toasts.Active.Single().Message).StartsWith("MOB waypoint 'WPT 14:02' cannot be renamed");
        await Assert.That(f.Confirmations.CallCount).IsEqualTo(0);
    }

    [Test]
    [Arguments("Routes", "Show", "focus=route:r1")]
    [Arguments("Routes", "Edit", "edit=route:r1")]
    [Arguments("Waypoints", "Show", "focus=waypoint:w1")]
    [Arguments("Notes", "Show", "focus=note:n1")]
    [Arguments("Regions", "Show", "focus=region:g1")]
    [Arguments("Regions", "Edit", "edit=region:g1")]
    public async Task ARowOpensItsResourceOnTheChart(string tab, string button, string link)
    {
        using var f = OneOfEach();
        var cut = await f.RenderAsync();
        OpenTab(cut, tab);

        Click(cut, button);

        await Assert.That(Uri.UnescapeDataString(f.Uri)).EndsWith($"/map?{link}");
    }

    // The chart sets the course: the page only says that it was asked for.
    [Test]
    [Arguments("Routes", "focus=route:r1")]
    [Arguments("Waypoints", "focus=waypoint:w1")]
    [Arguments("Notes", "focus=note:n1")]
    public async Task ARowsNavigate_OpensTheChartAskingForACourse(string tab, string link)
    {
        using var f = OneOfEach();
        var cut = await f.RenderAsync();
        OpenTab(cut, tab);

        Click(cut, "Navigate");

        await Assert.That(Uri.UnescapeDataString(f.Uri)).EndsWith($"/map?{link}");
        await Assert.That(f.HistoryState).IsEqualTo(OnaPlotter.Utilities.MapDeepLink.NavigateState);
    }

    // One order wherever a stored item's actions stand (ItemActions).
    [Test]
    [Arguments("Routes", "Navigate|Show|Edit|Export|Delete")]
    [Arguments("Waypoints", "Navigate|Show|Edit|Share|Export|Delete")]
    [Arguments("Notes", "Navigate|Show|Edit|Share|Export|Delete")]
    [Arguments("Regions", "Show|Edit|Export|Delete")]
    public async Task ARowsActionsStandInTheAppsOrder(string tab, string actions)
    {
        using var f = OneOfEach();
        var cut = await f.RenderAsync();
        OpenTab(cut, tab);

        var read = cut.FindAll("tbody .item-actions button").Select(b => b.TextContent.Trim());

        await Assert.That(string.Join("|", read)).IsEqualTo(actions);
    }

    [Test]
    [Arguments("Routes", "Passage|2|--")]
    [Arguments("Regions", "Shoal|3|Rocks")]
    [Arguments("Notes", "Fuel|47.40000°N 008.50000°E|Diesel")]
    public async Task ARow_TellsWhatTheResourceHolds(string tab, string cells)
    {
        using var f = OneOfEach();
        f.Settings.PositionFormat = OnaPlotter.Utilities.CoordinateFormat.Dd;
        var cut = await f.RenderAsync();
        OpenTab(cut, tab);

        var shown = cut.FindAll("tbody td").Take(3).Select(d => d.TextContent.Trim());

        await Assert.That(string.Join("|", shown)).IsEqualTo(cells);
    }

    [Test]
    [Arguments(false, "3 (partial)")]
    [Arguments(true, "0 (no outline)")]
    public async Task ARegionThatCannotBeReadWhole_SaysSo(bool nothingRead, string vertices)
    {
        var regions = new FakeRegionApi();
        regions.Regions.Add(new SignalkRegion
        {
            Id = "g1", Name = "Shoal", UnreadOutlines = ["[]"],
            OuterRings = nothingRead ? [] : [[[47, 8], [47.1, 8], [47.1, 8.1], [47, 8]]],
        });
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "", regions: regions);
        var cut = await f.RenderAsync();
        OpenTab(cut, "Regions");

        await Assert.That(cut.FindAll("tbody td")[1].TextContent).IsEqualTo(vertices);
    }

    [Test]
    public async Task ARegionsVertices_AreCounted_WithoutTheClosingPoint()
    {
        var regions = new FakeRegionApi();
        regions.Regions.Add(new SignalkRegion
        {
            Id = "g1", Name = "Shoal", OuterRings = [[[47, 8], [47.1, 8], [47.1, 8.1], [47, 8.1], [47, 8]]],
        });
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "", regions: regions);
        var cut = await f.RenderAsync();
        OpenTab(cut, "Regions");

        await Assert.That(cut.FindAll("tbody td")[1].TextContent).IsEqualTo("4");
    }

    // The store logs the start of a read: a logger that throws is a store that does.
    private sealed class BreakingLog : ILogger<ResourceStore>
    {
        public bool Broken { get; set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (Broken) throw new InvalidOperationException("broken");
        }
    }

    [Test]
    public async Task AStoreThatThrows_IsTold_AndThePageStaysUsable()
    {
        var log = new BreakingLog { Broken = true };
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "", storeLog: log);
        var cut = f.RenderAtOnce();
        var refresh = () => cut.FindAll("button").Single(b => b.TextContent.Trim() == "Refresh");

        await Assert.That(f.Toasts.Active.Single().Message).IsEqualTo("Load resources failed");
        await Assert.That(cut.Find(".resources-body").TextContent).DoesNotContain("Loading");

        refresh().Click();
        await Assert.That(f.Toasts.Active.Single().Message).IsEqualTo("Load resources failed");
        await Assert.That(refresh().HasAttribute("disabled")).IsFalse();

        log.Broken = false;
        refresh().Click();
        await Assert.That(f.Toasts.Active.Select(t => t.Message)).Contains("Resources refreshed.");
    }

    [Test]
    public async Task What_Is_Deleted_While_The_Helm_Is_Asked_Is_Not_Found()
    {
        using var f = OneOfEach();
        var cut = await f.RenderAsync();
        OpenTab(cut, "Notes");
        f.Confirmations.WhileAsked = () => f.Store.HandleResourceDelta("notes", f.Store.Notes[0].Id, JsonElement.Parse("null"));

        Click(cut, "Delete");

        await Assert.That(f.Toasts.Active.Select(t => t.Message)).IsEquivalentTo(["Note not found"]);
    }

    [Test]
    [Arguments("Notes", "Delete note 'Fuel'?", "No notes on the server.")]
    [Arguments("Regions", "Delete region 'Shoal'?", "No regions on the server.")]
    public async Task ADelete_IsAskedFor_AndTakesTheRowAway(string tab, string question, string empty)
    {
        using var f = OneOfEach();
        var cut = await f.RenderAsync();
        OpenTab(cut, tab);

        Click(cut, "Delete");

        await Assert.That(f.Confirmations.LastMessage).IsEqualTo(question);
        f.Time.Advance(TimeSpan.FromSeconds(1));
        cut.WaitForState(() => cut.Find(".resources-body").TextContent.Contains(empty));
    }

    internal static Fixture OneOfEach()
    {
        var routes = new FakeRouteApi();
        routes.Routes.Add(new SignalkRoute
        {
            Id = "r1", Name = "Passage",
            Feature = new()
            {
                Type = "Feature",
                Geometry = new() { Type = "LineString", Coordinates = JsonElement.Parse("[[8,47],[8,47.1]]") },
            },
        });
        var waypoints = new FakeWaypointApi();
        waypoints.Waypoints.Add(new SignalkWaypoint { Id = "w1", Name = "Buoy 7", Latitude = 47.4, Longitude = 8.5 });
        var notes = new FakeNoteApi();
        notes.Notes.Add(new SignalkNote
        {
            Id = "n1", Title = "Fuel", Description = "Diesel", Position = new() { Latitude = 47.4, Longitude = 8.5 },
        });
        var regions = new FakeRegionApi();
        regions.Regions.Add(new SignalkRegion
        {
            Id = "g1", Name = "Shoal", Description = "Rocks", OuterRings = [[[47, 8], [47.1, 8], [47.1, 8.1], [47, 8]]],
        });
        return new Fixture(waypoints, notes, "", routes, regions);
    }

    [Test]
    public async Task FailedLoad_IsNotAnEmptyServer_UntilARefreshReadsIt()
    {
        var routes = new FakeRouteApi { LoadHook = () => throw new HttpRequestException("down") };
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "", routes);
        var cut = await f.RenderAsync();
        var body = () => cut.Find(".resources-body").TextContent;

        await Assert.That(body()).Contains("routes couldn't be loaded");
        cut.FindAll(".resources-tabs button").Single(b => b.TextContent.Contains("Notes")).Click();
        await Assert.That(body()).Contains("No notes on the server.");
        cut.FindAll(".resources-tabs button").Single(b => b.TextContent.Contains("Routes")).Click();

        cut.FindAll("button").Single(b => b.TextContent == "Refresh").Click();
        await Assert.That(f.Toasts.Active.Single().Message).Contains("Couldn't load routes");
        routes.LoadHook = null;
        cut.FindAll("button").Single(b => b.TextContent == "Refresh").Click();
        await Assert.That(body()).Contains("No routes on the server.");
    }

    [Test]
    public async Task FailedLoad_WithRowsFromBefore_SaysTheyMayBeOld()
    {
        var routes = new FakeRouteApi();
        routes.Routes.Add(new SignalkRoute { Id = "r1", Name = "Home" });
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "", routes);
        var cut = await f.RenderAsync();
        await Assert.That(cut.FindAll("[role=alert]").Count).IsEqualTo(0);

        routes.LoadHook = () => throw new HttpRequestException("down");
        cut.FindAll("button").Single(b => b.TextContent == "Refresh").Click();

        await Assert.That(cut.Find(".resources-body [role=alert]").TextContent).Contains("may be out of date");
        await Assert.That(cut.Find(".resources-body").TextContent).Contains("Home");
    }

    [Test]
    public async Task ALongImport_RendersThePageAtItsOwnPace_NotOncePerItem()
    {
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "");
        var cut = await f.RenderAsync();
        OpenTab(cut, "Waypoints");
        var marks = string.Concat(Enumerable.Range(1, 100).Select(i => $"<wpt lat='47' lon='8'><name>Mark {i}</name></wpt>"));
        int renders = cut.RenderCount;

        await ImportAsync(cut, ($"<gpx xmlns='http://www.topografix.com/GPX/1/1'>{marks}</gpx>", "marks.gpx"));

        await Assert.That(cut.RenderCount - renders).IsLessThan(20);
        await Assert.That(f.Toasts.Active.Single().Message).StartsWith("Imported 0 routes, 100 waypoints");
    }

    [Test]
    public async Task AnImportedRoute_GetsTheNameTheHelmGivesIt_AndShowsOnTheChartWithTheOthers()
    {
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "Home");
        f.Settings.EnabledRouteIds = new HashSet<string> { "r1" };
        var cut = await f.RenderAsync();

        await ImportAsync(cut, ("<?xml version='1.0' encoding='ISO-8859-1'?>" + GpxRoutes("Sète"), "route.gpx"), Encoding.Latin1);

        await Assert.That(f.Confirmations.LastMessage).IsEqualTo("Route name (from file: 'Sète')");
        await Assert.That(f.CreatedRoutes.Select(r => r.Name)).IsEquivalentTo(["Home"]);
        await Assert.That(f.Settings.EnabledRouteIds).IsEquivalentTo(["r1", f.CreatedRoutes.Single().Id]);
        await Assert.That(f.Toasts.Active.Single().Message).IsEqualTo("Imported 1 route, 0 waypoints, 0 notes, 0 regions.");
    }

    [Test]
    [Arguments("Import all", 1, "The file has 2 routes.", "Out Back", "Imported 2 routes")]
    [Arguments("Name each", 3, "Route name (from file: 'Back')", "Home Home", "Imported 2 routes")]
    [Arguments(null, 1, "The file has 2 routes.", "", "Import cancelled.")]
    public async Task AFileWithManyRoutes_AsksFirstWhetherToNameEach(
        string? choice, int questions, string lastQuestion, string created, string told)
    {
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "Home");
        f.Confirmations.AutoChooseValue = choice;
        var cut = await f.RenderAsync();

        await ImportAsync(cut, (GpxRoutes("Out", "Back"), "routes.gpx"));

        await Assert.That((f.Confirmations.CallCount, f.Confirmations.LastMessage)).IsEqualTo((questions, lastQuestion));
        await Assert.That(string.Join(" ", f.CreatedRoutes.Select(r => r.Name))).IsEqualTo(created);
        await Assert.That(f.Toasts.Active.Single().Message).StartsWith(told);
    }

    [Test]
    public async Task ACancelledImport_ListsWhatTheServerTook_AndTheFileAgainDoesNotDoubleIt()
    {
        var held = new TaskCompletionSource();
        var server = new FakeResourceServer("waypoints") { Gate = held.Task };
        using var f = new Fixture(WaypointsOf(server), new FakeNoteApi(), "");
        var cut = await f.RenderAsync();
        var file = ("""
            <gpx xmlns="http://www.topografix.com/GPX/1/1">
              <wpt lat="47.1" lon="8.1"><name>Rock</name></wpt>
              <wpt lat="47.2" lon="8.2"><name>Buoy</name></wpt>
            </gpx>
            """, "marks.gpx");

        var import = ImportAsync(cut, file);
        cut.WaitForState(() => server.Server.Count == 1 && cut.FindAll("button").Any(b => b.TextContent.Trim() == "Cancel"));
        await cut.InvokeAsync(() => cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cancel").Click());
        await import;

        await Assert.That(f.Toasts.Active.Single().Message).Contains("(cancelled at 0 of 2)");
        await Assert.That(f.StoredWaypoints).IsEquivalentTo(["Rock"]);

        held.SetResult();
        await ImportAsync(cut, file);
        await Assert.That(server.Server.Count).IsEqualTo(2);
    }

    // The framework's texts are bare resource keys in the published app, so the
    // message is the page's own, with the place the parser names.
    [Test]
    [Arguments("<gpx>\n<rte></gpx>", "Import failed: the GPX file is damaged at line 2, position 8.")]
    [Arguments("<!-- no root -->", "Import failed: the GPX file is damaged.")]
    [Arguments("{\n\"type\": }", "Import failed: the GeoJSON file is damaged at line 2.")]
    public async Task AnImportOfADamagedFile_SaysWhereItIsDamaged(string text, string told)
    {
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "");
        var cut = await f.RenderAsync();

        await ImportAsync(cut, (text, "damaged.gpx"));

        await Assert.That(f.Toasts.Active.Single().Message).IsEqualTo(told);
    }

    [Test]
    public async Task APageBeforeTheFirstRead_SaysItLoads_AndThenShowsTheLists()
    {
        var held = new TaskCompletionSource();
        var server = new FakeResourceServer("waypoints") { BeforeList = () => held.Task };
        server.Server["w1"] = JsonNode.Parse(Anchorage)!;
        using var f = new Fixture(WaypointsOf(server), new FakeNoteApi(), "");

        var cut = f.RenderAtOnce();

        await Assert.That(cut.Find(".resources-body").TextContent).Contains("Loading resources...");
        var refresh = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Refreshing...");
        await Assert.That(refresh.HasAttribute("disabled")).IsTrue();
        // While the page is at rest: a tap must not meet the render that ends the load.
        OpenTab(cut, "Waypoints");
        held.SetResult();
        cut.WaitForState(() => cut.FindAll("tbody tr").Count == 1);
    }

    [Test]
    public async Task ARefresh_SaysThatItWorked()
    {
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "");
        var cut = await f.RenderAsync();

        Click(cut, "Refresh");

        cut.WaitForState(() => f.Toasts.Active.Count == 1);
        await Assert.That(f.Toasts.Active.Single().Message).IsEqualTo("Resources refreshed.");
    }

    [Test]
    [Arguments("<gpx xmlns='http://www.topografix.com/GPX/1/1'/>", "No routes / waypoints / notes / regions found in the file.")]
    [Arguments("hello", "Import failed: Unrecognised import format. Expected GPX (XML) or GeoJSON (JSON).")]
    [Arguments("\"a\"", "Import failed: Unrecognised import format. Expected GPX (XML) or GeoJSON (JSON).")]
    public async Task AFileWithNothingToImport_SaysSo(string text, string told)
    {
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "");
        var cut = await f.RenderAsync();

        await ImportAsync(cut, (text, "nothing.gpx"));

        await Assert.That(f.Toasts.Active.Single().Message).IsEqualTo(told);
        await Assert.That(f.Confirmations.CallCount).IsEqualTo(0);
    }

    [Test]
    public async Task AFileThatCannotBeRead_IsReported_AndAnotherCanBePicked()
    {
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "");
        var cut = await f.RenderAsync();

        await cut.InvokeAsync(() => cut.FindComponent<InputFile>().Instance.OnChange.InvokeAsync(
            new InputFileChangeEventArgs([new BrokenFile()])));

        await Assert.That(f.Toasts.Active.Single().Message).StartsWith("Import failed");
        await Assert.That(cut.Find("input[type=file]").HasAttribute("disabled")).IsFalse();
    }

    [Test]
    public async Task AnImportCancelledWhileTheFileIsRead_StoresNothing()
    {
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "");
        var cut = await f.RenderAsync();

        var import = cut.InvokeAsync(() => cut.FindComponent<InputFile>().Instance.OnChange.InvokeAsync(
            new InputFileChangeEventArgs([new BrokenFile(new StalledStream())])));
        cut.WaitForState(() => cut.FindAll("button").Any(b => b.TextContent.Trim() == "Cancel"));
        await Assert.That(cut.Find("label.map-btn").TextContent.Trim()).IsEqualTo("Importing...");
        await cut.InvokeAsync(() => cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cancel").Click());
        await import;

        await Assert.That(f.Toasts.Active.Single().Message).IsEqualTo("Import cancelled.");
        await Assert.That(cut.Find("label.map-btn").TextContent.Trim()).IsEqualTo("Import...");
    }

    [Test]
    public async Task WhatTheServerRefuses_IsToldAsAnError_ForLonger()
    {
        var server = new FakeResourceServer("waypoints") { Refuse = HttpStatusCode.InternalServerError };
        using var f = new Fixture(WaypointsOf(server), new FakeNoteApi(), "");
        var cut = await f.RenderAsync();

        await ImportAsync(cut, ("<gpx xmlns='http://www.topografix.com/GPX/1/1'><wpt lat='47' lon='8'/></gpx>", "a.gpx"));

        var told = f.Toasts.Active.Single();
        await Assert.That(told.Message).Contains("1 failed");
        await Assert.That(told.ExpiresAt - TestClock.FixedUtcNow).IsEqualTo(TimeSpan.FromSeconds(15));
    }

    [Test]
    public async Task ImportedRoutesThatCannotBeSwitchedOn_AreStillReportedAsImported()
    {
        var settings = new AppSettingsService(new BrokenStorage(), NullLogger<AppSettingsService>.Instance);
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "Home", settings: settings);
        var cut = await f.RenderAsync();

        await ImportAsync(cut, (GpxRoutes("Out"), "route.gpx"));

        var told = f.Toasts.Active.Select(t => t.Message).ToList();
        await Assert.That(told.Any(m => m.StartsWith("Enable imported routes failed"))).IsTrue();
        await Assert.That(told.Any(m => m.StartsWith("Imported 1 route"))).IsTrue();
    }

    [Test]
    [Arguments(null)]
    [Arguments("WPT 14:02")]
    public async Task ARename_CancelledOrUnchanged_WritesNothing(string? answer)
    {
        var server = new FakeResourceServer("waypoints") { Server = { ["w1"] = JsonNode.Parse(Anchorage)! } };
        using var f = new Fixture(WaypointsOf(server), new FakeNoteApi(), "");
        f.Confirmations.AutoPromptValue = answer;
        var cut = await f.RenderAsync();
        OpenTab(cut, "Waypoints");
        var before = server.Server["w1"].ToJsonString();

        Click(cut, "Edit");

        await Assert.That(server.Server["w1"].ToJsonString()).IsEqualTo(before);
        await Assert.That(f.Toasts.Active).IsEmpty();
    }

    [Test]
    public async Task ARename_StartsFromTheNameThereIs_AnEmptyFieldWithoutOne()
    {
        var waypoints = new FakeWaypointApi();
        waypoints.Waypoints.Add(new SignalkWaypoint { Id = "w1", Latitude = 47.4, Longitude = 8.5 });
        using var f = new Fixture(waypoints, new FakeNoteApi(), "");
        var cut = await f.RenderAsync();
        OpenTab(cut, "Waypoints");

        Click(cut, "Edit");

        await Assert.That((f.Confirmations.PromptedWith, f.Confirmations.ConfirmLabel)).IsEqualTo(("", "Rename"));
    }

    [Test]
    public async Task ANoteWithoutAPosition_IsListedAllTheSame()
    {
        var notes = new FakeNoteApi();
        notes.Notes.Add(new SignalkNote { Id = "n1", Title = "Somewhere" });
        using var f = new Fixture(new FakeWaypointApi(), notes, "");
        var cut = await f.RenderAsync();
        OpenTab(cut, "Notes");
        await Assert.That(cut.FindAll("tbody td")[1].TextContent.Trim()).IsEqualTo("--");
    }

    [Test]
    public async Task ATemporaryRoute_IsDeleted_WhileNoCourseIsSet()
    {
        var server = new CourseServer();
        var route = JsonNode.Parse("""
            {"name":"copy","feature":{"type":"Feature","properties":{},
             "geometry":{"type":"LineString","coordinates":[[8,47],[8,47.1]]} } }
            """)!.AsObject();
        TemporaryRoute.Set(route, "Day sail", "r1");
        server.Routes["copy"] = route;
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "", server.RouteApi, course: server.Course);
        var cut = await f.RenderAsync();

        await cut.InvokeAsync(() => cut.FindAll(".temporary-routes button").Single(b => b.TextContent == "Delete").ClickAsync(new()));

        cut.WaitForState(() => server.Routes.Count == 0);
    }

    private sealed class BrokenFile(Stream? content = null) : IBrowserFile
    {
        public string Name => "broken.gpx";
        public DateTimeOffset LastModified => default;
        public long Size => 1;
        public string ContentType => "";
        public Stream OpenReadStream(long maxAllowedSize, CancellationToken cancellationToken = default) =>
            content ?? throw new IOException("the file is gone");
    }

    /// <summary>A file that never arrives.</summary>
    private sealed class StalledStream : MemoryStream
    {
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.Infinite, cancellationToken);
    }

    private sealed class BrokenStorage : IKeyValueStore
    {
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task SetAsync(string key, string value, CancellationToken ct = default) =>
            Task.FromException(new InvalidOperationException("no storage"));
        public Task RemoveAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Test]
    public async Task ARename_OfAWaypointThatIsGoneMeanwhile_IsReportedAsFailed()
    {
        var server = new FakeResourceServer("waypoints") { Server = { ["w1"] = JsonNode.Parse(Anchorage)! } };
        using var f = new Fixture(WaypointsOf(server), new FakeNoteApi(), "Buoy");
        var cut = await f.RenderAsync();
        OpenTab(cut, "Waypoints");
        // The first change shows at once, so that the next one is still held.
        await cut.InvokeAsync(() => f.Store.CreateWaypointAsync(new NewWaypoint("w2", "Mark", 54.0, 11.0)));
        await cut.InvokeAsync(() => f.Store.DeleteWaypointAsync("w1"));

        cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("WPT 14:02"))
            .QuerySelectorAll("button").Single(b => b.TextContent == "Edit").Click();

        await Assert.That(f.Toasts.Active.Single().Message).StartsWith("Rename failed");
        await Assert.That(server.Server.ContainsKey("w1")).IsFalse();
    }

    private static string GpxRoutes(params string[] names) =>
        $"<gpx xmlns='http://www.topografix.com/GPX/1/1'>{string.Concat(names.Select(n =>
            $"<rte><name>{n}</name><rtept lat='47' lon='8'/><rtept lat='47.1' lon='8'/></rte>"))}</gpx>";

    /// <summary>Picks a file and waits until the page is done with it.</summary>
    private static Task ImportAsync(IRenderedComponent<Resources> cut, (string Text, string Name) file, Encoding? encoding = null) =>
        cut.InvokeAsync(() => cut.FindComponent<InputFile>().Instance.OnChange.InvokeAsync(
            new InputFileChangeEventArgs([new TextFile((encoding ?? Encoding.UTF8).GetBytes(file.Text), file.Name)])));

    private sealed class TextFile(byte[] content, string name) : IBrowserFile
    {
        public string Name => name;
        public DateTimeOffset LastModified => default;
        public long Size => content.Length;
        public string ContentType => "";
        public Stream OpenReadStream(long maxAllowedSize, CancellationToken cancellationToken = default) => new MemoryStream(content);
    }

    private static WaypointApi WaypointsOf(FakeResourceServer server) =>
        new(new HttpClient(server), ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<WaypointApi>.Instance);

    internal static void OpenTab(IRenderedComponent<Resources> cut, string name) =>
        cut.FindAll(".resources-tabs button").Single(b => b.TextContent.Contains(name)).Click();

    internal static void Click(IRenderedComponent<Resources> cut, string button) =>
        cut.FindAll("button").Single(b => b.TextContent == button).Click();

    /// <summary>The Resources page over the shared resource fakes, with the
    /// rename prompt answering <c>promptAnswer</c>.</summary>
    internal sealed class Fixture : IDisposable
    {
        private readonly BunitContext _ctx = new();
        private readonly ResourceStore _store;

        /// <summary>Stands still: a second store event right after the first
        /// shows once the test moves it on.</summary>
        public FakeTimeProvider Time { get; } = new();
        public ToastService Toasts { get; } = new(TestClock.New());
        public FakeConfirmationService Confirmations { get; } = new();
        public FakeSignalkClient Client { get; } = new();
        public ResourceStore Store => _store;
        public ServerNotificationStore Notifications { get; } = new(TestClock.New());
        public FakeSettings Settings { get; } = new();
        /// <summary>The page's calls into <c>fileTransfer.js</c>.</summary>
        public BunitJSModuleInterop Files { get; }
        /// <summary>Where the page is.</summary>
        public string Uri => _ctx.Services.GetRequiredService<NavigationManager>().Uri;
        /// <summary>What the last navigation left with the history entry.</summary>
        public string? HistoryState => _ctx.Services.GetRequiredService<NavigationManager>().HistoryEntryState;
        /// <summary>The routes sent as new, unless a test brings its own
        /// server.</summary>
        public List<(string Id, string Name)> CreatedRoutes { get; } = [];
        public IEnumerable<string> StoredWaypoints => _store.Waypoints.Select(w => w.Name ?? "");

        public Fixture(IWaypointApi waypoints, INoteApi notes, string promptAnswer, IRouteApi? routes = null,
            FakeRegionApi? regions = null, ICourseApi? course = null, IAppSettings? settings = null,
            ILogger<ResourceStore>? storeLog = null)
        {
            _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
            Files = _ctx.JSInterop.SetupModule("./js/platform/fileTransfer.js");
            Files.Mode = JSRuntimeMode.Loose;
            var client = Client;
            routes ??= new FakeRouteApi
            {
                CreateHook = (id, name) =>
                {
                    CreatedRoutes.Add((id, name));
                    return ResourceWriteResult<SignalkRoute>.Stored(new SignalkRoute { Id = id, Name = name });
                },
            };
            regions ??= new FakeRegionApi();
            _store = new ResourceStore(routes, waypoints, notes, regions, client,
                storeLog ?? NullLogger<ResourceStore>.Instance,
                Time);
            _ctx.Services.AddSingleton(Plotter.StopOf(new FakeCourseApi(), client, _ => { }, Time));
            _ctx.Services.AddSingleton(new RouteRequests(new CourseQueue(course ?? new FakeCourseApi(), client), routes, _store, client));
            _ctx.Services.AddSingleton<IToastService>(Toasts);
            _ctx.Services.AddSingleton(new ShareService(_ctx.JSInterop.JSRuntime, Toasts));
            _ctx.Services.AddSingleton(new FileDownload(_ctx.JSInterop.JSRuntime));
            _ctx.Services.AddSingleton<ISignalkClient>(client);
            _ctx.Services.AddSingleton<TimeProvider>(Time);
            _ctx.Services.AddSingleton(_store);
            _ctx.Services.AddSingleton(Notifications);
            _ctx.Services.AddSingleton(settings ?? Settings);
            _ctx.Services.AddSingleton<IConfirmationService>(Confirmations);
            Confirmations.AutoPromptValue = promptAnswer;
        }

        public void ShowIn(OnaPlotter.Utilities.UnitSystem units) => _ctx.ShowIn(units);

        public async Task<IRenderedComponent<Resources>> RenderAsync()
        {
            await _store.RefreshAllAsync();
            return _ctx.Render<Resources>();
        }

        /// <summary>The page before the store has read anything.</summary>
        public IRenderedComponent<Resources> RenderAtOnce() => _ctx.Render<Resources>();

        public void Dispose() => _ctx.Dispose();
    }
}
