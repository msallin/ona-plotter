using OnaPlotter.Tests.Services.Routes;
using OnaPlotter.Services.Routes;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Tests.Services.Resources;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The Resources page: its lists tell a failed load from an empty server, an
/// import says what was refused and can be repeated, and a rename (a row's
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
    public async Task TheRoutesLengths_TheTemporaryOnesToo_AreInTheHelmsDistances()
    {
        var server = new FakeResourceServer("routes");
        foreach (var id in new[] { "saved", "copy" })
        {
            var route = JsonNode.Parse("""
                {"name":"R","distance":18520,"feature":{"type":"Feature","properties":{},
                 "geometry":{"type":"LineString","coordinates":[[8,47],[8,47.1]]} } }
                """)!.AsObject();
            if (id == "copy") TemporaryRoute.Set(route, "Day sail", "r1");
            server.Server[id] = route;
        }
        var routes = new RouteApi(new HttpClient(server), ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);
        using var f = new Fixture(new FakeWaypointApi(), new FakeNoteApi(), "", routes);
        f.ShowIn(OnaPlotter.Utilities.UnitSystem.ImperialUs);

        var cut = await f.RenderAsync();

        var lengths = cut.FindAll("td").Select(d => d.TextContent).Where(t => t.EndsWith(" mi") || t.EndsWith(" nm"));
        await Assert.That(lengths).IsEquivalentTo(["11.51 mi", "11.51 mi"]);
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
    public async Task ANoteRename_KeepsTheDescription()
    {
        var server = new FakeResourceServer("notes")
        {
            Server =
            {
                ["n1"] = JsonNode.Parse("""
                    { "title": "Fuel", "description": "Diesel until 18:00", "position": { "latitude": 47.4, "longitude": 8.5 } }
                    """)!,
            },
        };
        var notes = new NoteApi(new HttpClient(server), ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<NoteApi>.Instance);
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
    public async Task Import_ThatTheServerRefusesInPart_SaysWhatAndWhy()
    {
        var waypoints = new FakeWaypointApi
        {
            CreateHook = wp => wp.Name == "Buoy" ? ResourceWriteResult<SignalkWaypoint>.Stored(new() { Id = wp.Id })
                : wp.Name == "Wreck" ? throw new InvalidOperationException("no JSON")
                : ResourceWriteResult<SignalkWaypoint>.Refused("not logged in"),
        };
        using var f = new Fixture(waypoints, new FakeNoteApi(), "");
        var cut = await f.RenderAsync();

        await ImportAsync(cut, ("""
            <gpx xmlns="http://www.topografix.com/GPX/1/1">
              <wpt lat="47.1" lon="8.1"><name>Rock</name></wpt>
              <wpt lat="47.2" lon="8.2"><name>Buoy</name></wpt>
              <wpt lat="47.3" lon="8.3"><name>Wreck</name></wpt>
              <wpt lat="47.4" lon="8.4"><name>Pier</name></wpt>
              <wpt lat="147.4" lon="8.4"><name>Star</name></wpt>
            </gpx>
            """, "marks.gpx"));

        await Assert.That(f.Toasts.Active.Single().Message).IsEqualTo(
            "Imported 0 routes, 1 waypoint, 0 notes, 0 regions. 4 failed: "
            + "its position is missing or not on the chart (waypoint 'Star'); not logged in (waypoint 'Rock', waypoint 'Pier'); no JSON (waypoint 'Wreck')");
    }

    [Test]
    public async Task Import_TellsWhatWasRefusedFromWhatGotNoAnswer_AndKeepsTheHazardMark()
    {
        var sent = new List<string>();
        var regions = new FakeRegionApi
        {
            CreateHook = region =>
            {
                sent.Add($"{region.Name}:{region.IsHazard}");
                var stored = new SignalkRegion { Id = region.Id, Name = region.Name };
                return region.Name switch
                {
                    "Reef" => ResourceWriteResult<SignalkRegion>.Refused("disk full"),
                    "Bank" => ResourceWriteResult<SignalkRegion>.Failed(stored, "timeout", null),
                    _ => ResourceWriteResult<SignalkRegion>.Stored(stored),
                };
            },
        };
        var waypoints = new FakeWaypointApi { CreateHook = wp => ResourceWriteResult<SignalkWaypoint>.Failed(new() { Id = wp.Id }, "HTTP 504", 504) };
        using var f = new Fixture(waypoints, new FakeNoteApi(), "", regions: regions);
        var cut = await f.RenderAsync();
        const string Buoy = """
            { "type": "Feature", "properties": { "name": "Buoy" }, "geometry": { "type": "Point", "coordinates": [8.5,47.4] } }
            """;
        string Region(string name, bool isHazard) => $$"""
            { "type": "Feature", "properties": { "name": "{{name}}", "isHazard": {{(isHazard ? "true" : "false")}} },
              "geometry": { "type": "Polygon", "coordinates": [[[8.5,47.4],[8.6,47.4],[8.6,47.5],[8.5,47.4]]] } }
            """;

        await ImportAsync(cut, (
            $$"""{ "type": "FeatureCollection", "features": [{{Buoy}}, {{Region("Reef", true)}}, {{Region("Bank", false)}}, {{Region("Bay", true)}}] }""",
            "regions.geojson"));

        await Assert.That(string.Join(" ", sent)).IsEqualTo("Reef:True Bank:False Bay:True");
        var told = f.Toasts.Active.Single().Message;
        await Assert.That(told).Contains("no answer for 1 waypoint, 1 region, which may have been saved");
        await Assert.That(told).Contains("Importing the file again from this page does not double them. 1 failed: disk full (");
    }

    [Test]
    public async Task Import_CancelledInAnItem_SaysThatItMayHaveBeenSaved_AndReadsTheLists()
    {
        var waypoints = new FakeWaypointApi { CreateHook = _ => throw new OperationCanceledException() };
        var regions = new FakeRegionApi();
        using var f = new Fixture(waypoints, new FakeNoteApi(), "", regions: regions);
        var cut = await f.RenderAsync();
        waypoints.Waypoints.Add(new SignalkWaypoint { Id = "w1", Name = "Rock from the server" });

        await ImportAsync(cut, ("""
            <gpx xmlns="http://www.topografix.com/GPX/1/1">
              <wpt lat="47.1" lon="8.1"><name>Rock</name></wpt>
              <wpt lat="47.2" lon="8.2"><name>Buoy</name></wpt>
            </gpx>
            """, "marks.gpx"));

        await Assert.That(f.Toasts.Active.Single().Message).IsEqualTo(
            "Imported 0 routes, 0 waypoints, 0 notes, 0 regions; no answer for 1 waypoint, which may have been saved"
            + " (cancelled at 0 of 2). Importing the file again from this page does not double them.");
        await Assert.That(f.StoredWaypoints).IsEquivalentTo(["Rock from the server"]);
    }

    [Test]
    public async Task AnImportRepeated_AfterALostAnswer_LeavesEachItemOnce()
    {
        var server = new FakeResourceServer("waypoints") { BeforeAnswer = () => throw new HttpRequestException("reset") };
        using var f = new Fixture(WaypointsOf(server), new FakeNoteApi(), "");
        var cut = await f.RenderAsync();
        var file = ("""
            <gpx xmlns="http://www.topografix.com/GPX/1/1">
              <wpt lat="47.1" lon="8.1"><name>Rock</name></wpt>
              <wpt lat="47.2" lon="8.2"><name>Buoy</name></wpt>
            </gpx>
            """, "marks.gpx");

        await ImportAsync(cut, file);
        await Assert.That(f.Toasts.Active.Single().Message).Contains("no answer for 2 waypoints");
        server.BeforeAnswer = null;
        await ImportAsync(cut, file);
        await Assert.That(f.Toasts.Active.Any(t => t.Message.Contains("Imported 0 routes, 2 waypoints"))).IsTrue();

        await Assert.That(server.Server.Count).IsEqualTo(2);
        // Once all of it is stored, the file imported again is a new import.
        await ImportAsync(cut, file);
        await Assert.That(server.Server.Count).IsEqualTo(4);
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

    /// <summary>Picks a file and waits until the page is done with it.</summary>
    private static Task ImportAsync(IRenderedComponent<Resources> cut, (string Text, string Name) file) =>
        cut.InvokeAsync(() => cut.FindComponent<InputFile>().Instance.OnChange.InvokeAsync(
            new InputFileChangeEventArgs([new TextFile(file.Text, file.Name)])));

    private sealed class TextFile(string text, string name) : IBrowserFile
    {
        private readonly byte[] _content = Encoding.UTF8.GetBytes(text);
        public string Name => name;
        public DateTimeOffset LastModified => default;
        public long Size => _content.Length;
        public string ContentType => "";
        public Stream OpenReadStream(long maxAllowedSize, CancellationToken cancellationToken = default) => new MemoryStream(_content);
    }

    private static WaypointApi WaypointsOf(FakeResourceServer server) =>
        new(new HttpClient(server), ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<WaypointApi>.Instance);

    private static void OpenTab(IRenderedComponent<Resources> cut, string name) =>
        cut.FindAll(".resources-tabs button").Single(b => b.TextContent.Contains(name)).Click();

    private static void Click(IRenderedComponent<Resources> cut, string button) =>
        cut.FindAll("button").Single(b => b.TextContent == button).Click();

    /// <summary>The Resources page over the shared resource fakes, with the
    /// rename prompt answering <c>promptAnswer</c>.</summary>
    private sealed class Fixture : IDisposable
    {
        private readonly BunitContext _ctx = new();
        private readonly ResourceStore _store;

        /// <summary>Stands still: a second store event right after the first
        /// shows once the test moves it on.</summary>
        public FakeTimeProvider Time { get; } = new();
        public ToastService Toasts { get; } = new();
        public FakeConfirmationService Confirmations { get; } = new();
        public FakeSignalkClient Client { get; } = new();
        public ResourceStore Store => _store;
        public ServerNotificationStore Notifications { get; } = new();
        public IEnumerable<string> StoredWaypoints => _store.Waypoints.Select(w => w.Name ?? "");

        public Fixture(IWaypointApi waypoints, INoteApi notes, string promptAnswer, IRouteApi? routes = null,
            FakeRegionApi? regions = null, ICourseApi? course = null)
        {
            _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
            var settings = new FakeSettings();
            var client = Client;
            routes ??= new FakeRouteApi();
            regions ??= new FakeRegionApi();
            _store = new ResourceStore(routes, waypoints, notes, regions, client, NullLogger<ResourceStore>.Instance,
                TimeProvider.System);
            _ctx.Services.AddSingleton(Plotter.StopOf(new NoCourseApi(), client, _ => { }, Time));
            _ctx.Services.AddSingleton(new RouteRequests(new CourseQueue(course ?? new NoCourseApi(), client), routes, _store, client));
            _ctx.Services.AddSingleton<IToastService>(Toasts);
            _ctx.Services.AddSingleton(new ShareService(_ctx.JSInterop.JSRuntime, Toasts));
            _ctx.Services.AddSingleton(new FileDownload(_ctx.JSInterop.JSRuntime));
            _ctx.Services.AddSingleton<ISignalkClient>(client);
            _ctx.Services.AddSingleton<TimeProvider>(Time);
            _ctx.Services.AddSingleton(_store);
            _ctx.Services.AddSingleton(Notifications);
            _ctx.Services.AddSingleton<IAppSettings>(settings);
            _ctx.Services.AddSingleton<IConfirmationService>(Confirmations);
            Confirmations.AutoPromptValue = promptAnswer;
        }

        public void ShowIn(OnaPlotter.Utilities.UnitSystem units) => _ctx.ShowIn(units);

        public async Task<IRenderedComponent<Resources>> RenderAsync()
        {
            await _store.RefreshAllAsync();
            return _ctx.Render<Resources>();
        }

        public void Dispose() => _ctx.Dispose();
    }

    /// <summary>The page's Stop button is not under test.</summary>
    private sealed class NoCourseApi : ICourseApi
    {
        public Task<ApiResult> SetAutoAdvanceAsync(RouteAdvanceMode mode, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult<ServerCourse>> GetCourseAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> ClearAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetDestinationAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetDestinationPositionAsync(double lat, double lon, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetActiveRouteAsync(string routeId, int p = 0, bool r = false, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> ReplaceActiveRouteAsync(string routeId, int pointIndex, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> RestartAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetPointIndexAsync(int p, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
