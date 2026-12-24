using System.Net;
using System.Text.Json;
using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The Map page's start: the chart list is asked for beside the
/// engine's start and drawn once the chart can take it, and neither it nor
/// the buddies hold up the rest.</summary>
public class MapPageStartTests
{
    private static SignalkChart Chart(string id) =>
        new() { Identifier = id, Name = "Chart " + id, Type = "tilelayer", Format = "png", TilemapUrl = $"/{id}/{{z}}/{{x}}/{{y}}" };

    private static SignalkRoute Route(string id)
    {
        var route = JsonSerializer.Deserialize<SignalkRoute>("""
            {"feature":{"type":"Feature","properties":{},
             "geometry":{"type":"LineString","coordinates":[[8.0,47.0],[8.1,47.1]]}}}
            """)!;
        (route.Id, route.Name) = (id, "Route " + id);
        return route;
    }

    private static List<SignalkChart> List(params string[] ids) => [.. BuiltInCharts.All, .. ids.Select(Chart)];

    // A returning helm with charts c1 and c2 and a waypoint.
    private static MapPageFixture Page(MapEngineKind engine)
    {
        var page = new MapPageFixture(engine);
        page.Settings.EnabledChartIds = new HashSet<string> { "c1", "c2" };
        page.Settings.ChartsSeeded = true;
        page.Waypoints.Waypoints.Add(new() { Id = "w1", Name = "Buoy", Latitude = 47, Longitude = 8 });
        return page;
    }

    // The server charts put on the chart, each as often as it was added.
    private static List<string> Drawn(MapPageFixture page, MapEngineKind engine) => engine == MapEngineKind.Gl
        ? [.. page.Bridge.Sources.Values.Where(u => u.Contains("/c1/") || u.Contains("/c2/")).Select(u => u.Contains("/c1/") ? "c1" : "c2").Order()]
        : [.. page.LeafletLog.Where(i => i.Identifier == "addChartLayer").Select(i => (string)i.Arguments[0]!)
            .Where(id => !BuiltInCharts.IsBuiltIn(id)).Order()];

    private static Task ReconnectAsync(MapPageFixture page) => page.Cut.InvokeAsync(() =>
    {
        page.Signalk.MarkConnectionClosed();
        page.Signalk.RaiseConnectionChanged();
        page.Signalk.MarkConnectionOpened();
        page.Signalk.RaiseConnectionChanged();
    });

    [Test]
    [Arguments(MapEngineKind.Gl)]
    [Arguments(MapEngineKind.Leaflet)]
    public async Task The_Chart_List_Is_Asked_For_While_The_Engine_Starts_And_Drawn_Once_It_Is_Up(MapEngineKind engine)
    {
        await using var page = Page(engine);
        var engineUp = new TaskCompletionSource();
        page.EngineGate = engineUp.Task;
        int asked = 0;
        page.ChartsHook = () => { asked++; return Task.FromResult(List("c1", "c2")); };

        await page.OpenAsync();
        await page.Cut.InvokeAsync(() => { });
        await Assert.That(asked).IsEqualTo(1);
        await Assert.That(Drawn(page, engine)).IsEmpty();

        engineUp.SetResult();
        await page.ReadyAsync();
        await page.Until(() => Drawn(page, engine).Count >= 2);
        await Assert.That(Drawn(page, engine)).IsEquivalentTo(["c1", "c2"]);
        await Assert.That(asked).IsEqualTo(1);
    }

    [Test]
    public async Task Charts_Come_After_The_Resources()
    {
        await using var page = Page(MapEngineKind.Leaflet);
        page.Charts.AddRange(List("c1", "c2"));

        var log = page.RecordLeaflet();

        await page.RenderAsync();

        var calls = log.Select(i => i.Identifier).ToList();
        await Assert.That(calls.IndexOf("addWaypointMarker")).IsGreaterThanOrEqualTo(0);
        await Assert.That(calls.IndexOf("addChartLayer")).IsGreaterThan(calls.LastIndexOf("addWaypointMarker"));
    }

    // The charts plugin comes up while the engine starts: the first answer
    // holds only the built-ins, the one after the reconnect all charts.
    [Test]
    [Arguments(MapEngineKind.Gl)]
    [Arguments(MapEngineKind.Leaflet)]
    public async Task A_List_That_Changes_While_The_Engine_Starts_Is_Drawn(MapEngineKind engine)
    {
        await using var page = Page(engine);
        var engineUp = new TaskCompletionSource();
        page.EngineGate = engineUp.Task;
        int asked = 0;
        page.ChartsHook = () => Task.FromResult(++asked == 1 ? List() : List("c1", "c2"));
        await page.OpenAsync();
        await ReconnectAsync(page);
        await Assert.That(asked).IsEqualTo(2);

        engineUp.SetResult();
        await page.ReadyAsync();
        await page.Until(() => Drawn(page, engine).Count >= 2);
        await Assert.That(Drawn(page, engine)).IsEquivalentTo(["c1", "c2"]);
    }

    [Test]
    public async Task A_List_That_Does_Not_Come_Holds_Up_Only_The_Charts()
    {
        await using var page = Page(MapEngineKind.Leaflet);
        page.Settings.EnabledRouteIds = new HashSet<string> { "r1" };
        page.Routes.Routes.Add(Route("r1"));
        var answer = new TaskCompletionSource<List<SignalkChart>>();
        page.ChartsHook = () => answer.Task;

        await page.OpenAsync();
        await page.Until(() => page.LeafletCalls.ContainsKey("updateRoute") && page.LeafletCalls.ContainsKey("setFollow"));
        await Assert.That(Drawn(page, MapEngineKind.Leaflet)).IsEmpty();

        answer.SetResult(List("c1", "c2"));
        await page.ReadyAsync();
        await page.Until(() => Drawn(page, MapEngineKind.Leaflet).Count >= 2);
        await Assert.That(Drawn(page, MapEngineKind.Leaflet)).IsEquivalentTo(["c1", "c2"]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Without_The_Servers_List_The_Page_Starts_And_The_Next_One_Is_Drawn(bool isThrown)
    {
        await using var page = Page(MapEngineKind.Leaflet);
        int asked = 0;
        page.ChartsHook = () => ++asked > 1 ? Task.FromResult(List("c1", "c2"))
            : isThrown ? Task.FromException<List<SignalkChart>>(new InvalidOperationException("broken list"))
            : Task.FromResult(List());

        await page.RenderAsync();
        await Assert.That(Drawn(page, MapEngineKind.Leaflet)).IsEmpty();
        if (!isThrown)
        {
            await page.ClickAsync("Layers panel");
            await page.Cut.FindAll(".section-toggle").Single(h => h.TextContent.Contains("Charts")).ClickAsync(new());
            await Assert.That(page.Cut.FindAll(".chart-saved-item")).Count().IsEqualTo(2);
        }

        await ReconnectAsync(page);
        await page.Until(() => Drawn(page, MapEngineKind.Leaflet).Count >= 2);
    }

    [Test]
    public async Task Buddies_That_Do_Not_Come_Hold_Up_Nothing_And_Count_Once_They_Do()
    {
        const string friend = "urn:mrn:imo:mmsi:123456789";
        await using var page = Page(MapEngineKind.Leaflet);
        page.Charts.AddRange(List("c1", "c2"));
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        page.Answer = request => request.RequestUri!.AbsolutePath == SignalKUrls.BuddiesPath ? answer.Task : null;

        await page.RenderAsync();
        await page.Until(() => Drawn(page, MapEngineKind.Leaflet).Count == 2);

        await page.ReceiveAsync("vessels." + friend, ("navigation.position", """{"latitude":47.01,"longitude":8}"""));
        await Assert.That(page.Ais.GetVessels().Single().IsBuddy).IsFalse();
        answer.SetResult(Json("{\"" + friend + "\":{}}"));
        await page.Until(() => page.Ais.GetVessels().Single().IsBuddy);
    }

    // The helm adds a buddy while the start's read is still out.
    [Test]
    public async Task An_Older_Buddy_List_Does_Not_Replace_A_Newer_One()
    {
        const string friend = "vessels.urn:mrn:imo:mmsi:123456789";
        await using var page = Page(MapEngineKind.Leaflet);
        var first = new TaskCompletionSource<HttpResponseMessage>();
        int reads = 0;
        page.Answer = request =>
            request.RequestUri!.AbsolutePath != SignalKUrls.BuddiesPath ? null
            : request.Method == HttpMethod.Get && ++reads == 1 ? first.Task
            : Task.FromResult(Json("{\"" + friend["vessels.".Length..] + "\":{}}"));
        await page.RenderAsync();
        await page.ReceiveAsync(friend, ("navigation.position", """{"latitude":47.01,"longitude":8}"""));
        await page.Cut.InvokeAsync(() => page.Cut.Instance.OnToggleBuddy(friend, "123456789", "Friend", currentlyBuddy: false));
        await Assert.That(page.Ais.GetVessels().Single().IsBuddy).IsTrue();

        first.SetResult(Json("{}"));
        await page.Cut.InvokeAsync(() => { });

        await Assert.That(reads).IsEqualTo(2);
        await Assert.That(page.Ais.GetVessels().Single().IsBuddy).IsTrue();
    }

    // The helm removes a buddy and leaves before the new list is there: its
    // collision alarm must not stay off.
    [Test]
    public async Task A_Buddy_Removed_Just_Before_The_Page_Is_Left_Is_No_Buddy_Any_More()
    {
        const string friend = "urn:mrn:imo:mmsi:123456789";
        await using var page = Page(MapEngineKind.Leaflet);
        var after = new TaskCompletionSource<HttpResponseMessage>();
        int reads = 0;
        page.Answer = request =>
            request.RequestUri!.AbsolutePath == SignalKUrls.BuddiesPath && ++reads > 1 ? after.Task
            : request.RequestUri.AbsolutePath.StartsWith(SignalKUrls.BuddiesPath) ? Task.FromResult(Json("{\"" + friend + "\":{}}"))
            : null;
        await page.RenderAsync();
        await page.ReceiveAsync("vessels." + friend, ("navigation.position", """{"latitude":47.01,"longitude":8}"""));
        await page.Until(() => page.Ais.GetVessels().Single().IsBuddy);
        var removing = page.Cut.InvokeAsync(() => page.Cut.Instance.OnToggleBuddy("vessels." + friend, "123456789", "Friend", currentlyBuddy: true));
        await page.Until(() => reads == 2);

        await page.Cut.InvokeAsync(async () => await page.Cut.Instance.DisposeAsync());
        after.SetResult(Json("{}"));
        await removing;

        await Assert.That(page.Ais.GetVessels().Single().IsBuddy).IsFalse();
    }

    [Test]
    public async Task A_Removed_Buddy_Is_None_Any_More_When_The_List_Cannot_Be_Read_Again()
    {
        const string friend = "urn:mrn:imo:mmsi:123456789";
        await using var page = Page(MapEngineKind.Leaflet);
        int reads = 0;
        page.Answer = request =>
            request.RequestUri!.AbsolutePath == SignalKUrls.BuddiesPath && ++reads > 1 ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway))
            : request.RequestUri.AbsolutePath.StartsWith(SignalKUrls.BuddiesPath) ? Task.FromResult(Json("{\"" + friend + "\":{}}"))
            : null;
        await page.RenderAsync();
        await page.ReceiveAsync("vessels." + friend, ("navigation.position", """{"latitude":47.01,"longitude":8}"""));
        await page.Until(() => page.Ais.GetVessels().Single().IsBuddy);

        await page.Cut.InvokeAsync(() => page.Cut.Instance.OnToggleBuddy("vessels." + friend, "123456789", "Friend", currentlyBuddy: true));

        await Assert.That(reads).IsGreaterThan(1);
        await page.ClickAsync("Layers panel");
        await Assert.That(page.Ais.GetVessels().Single().IsBuddy).IsFalse();
        await Assert.That(page.Cut.FindComponent<LayersPanel>().Instance.Buddies).IsEmpty();
    }

    // The page before this one sent a later read, and it answers first.
    [Test]
    public async Task A_Page_Whose_First_Buddy_List_Is_Outdated_Reads_It_Again()
    {
        const string friend = "urn:mrn:imo:mmsi:123456789";
        await using var page = Page(MapEngineKind.Leaflet);
        var first = new TaskCompletionSource<HttpResponseMessage>();
        int reads = 0;
        page.Answer = request =>
            request.RequestUri!.AbsolutePath != SignalKUrls.BuddiesPath ? null
            : ++reads == 1 ? first.Task
            : Task.FromResult(Json("{\"" + friend + "\":{}}"));
        await page.RenderAsync();
        page.Ais.UpdateBuddies(["vessels." + friend]);

        first.SetResult(Json("{}"));

        await page.ClickAsync("Layers panel");
        await page.Until(() => page.Cut.FindComponent<LayersPanel>().Instance.Buddies.Count == 1);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    [Test]
    [Arguments(MapEngineKind.Gl)]
    [Arguments(MapEngineKind.Leaflet)]
    public async Task On_A_New_Device_The_Defaults_Of_A_List_That_Came_Before_The_Engine_Are_Drawn(MapEngineKind engine)
    {
        await using var page = NewDevice(engine);
        var engineUp = new TaskCompletionSource();
        page.EngineGate = engineUp.Task;
        await page.OpenAsync();
        await Assert.That(page.Settings.ChartsSeeded).IsFalse();

        engineUp.SetResult();
        await page.ReadyAsync();

        await page.Until(() => Drawn(page, engine).Count > 0);
        await Assert.That(Drawn(page, engine)).IsEquivalentTo(["c1"]);
        await Assert.That(page.Settings.ChartsSeeded).IsTrue();
    }

    [Test]
    public async Task A_Fault_While_The_Defaults_Are_Seeded_Does_Not_Stop_The_Start()
    {
        await using var page = NewDevice(MapEngineKind.Leaflet);
        page.Settings.ChartsSeededFault = new InvalidOperationException("a subscriber threw");

        await page.RenderAsync();

        await page.Until(() => Drawn(page, MapEngineKind.Leaflet).Contains("c1"));
    }

    // Nothing saved yet; of the server's charts only c1 is a default.
    private static MapPageFixture NewDevice(MapEngineKind engine)
    {
        var page = new MapPageFixture(engine);
        page.Charts.AddRange(List("c1", "c2"));
        page.Charts.Single(c => c.Identifier == "c1").Name = "Seamap";
        return page;
    }

    [Test]
    [Arguments(MapEngineKind.Gl)]
    [Arguments(MapEngineKind.Leaflet)]
    public async Task A_Page_Left_While_The_Engine_Starts_Draws_And_Saves_None_Of_The_Charts_That_Came(MapEngineKind engine)
    {
        await using var page = NewDevice(engine);
        page.Settings.EnabledChartIds = new HashSet<string> { "c2" };
        var engineUp = new TaskCompletionSource();
        page.EngineGate = engineUp.Task;
        int answered = 0;
        page.ChartsHook = () => { answered++; return Task.FromResult<List<SignalkChart>>([.. page.Charts]); };
        await page.OpenAsync();
        await page.Until(() => answered == 1);

        await page.LeaveAsync();
        await page.Cut.InvokeAsync(engineUp.SetResult);
        await page.Cut.InvokeAsync(() => { });

        await Assert.That(Drawn(page, engine)).IsEmpty();
        await Assert.That(page.Settings.ChartsSeeded).IsFalse();
    }

    // The list lands and the helm leaves before the page has drawn it.
    [Test]
    public async Task A_Page_Left_As_Its_Charts_Arrive_Draws_And_Saves_None()
    {
        await using var page = NewDevice(MapEngineKind.Leaflet);
        page.Settings.EnabledChartIds = new HashSet<string> { "c2" };
        var answer = new TaskCompletionSource<List<SignalkChart>>();
        page.ChartsHook = () => answer.Task;
        await page.OpenAsync();
        await page.Until(() => page.LeafletCalls.ContainsKey("setFollow"));

        Task left = Task.CompletedTask;
        await page.Cut.InvokeAsync(() =>
        {
            answer.SetResult([.. page.Charts]);
            left = page.LeaveAsync();
        });
        await left;
        await page.Cut.InvokeAsync(() => { });

        await Assert.That(page.LeafletCalls.ContainsKey("addChartLayer")).IsFalse();
        await Assert.That(page.Settings.ChartsSeeded).IsFalse();
    }

    // A page with a route, a waypoint, a note and a region, opened while the
    // server has not answered yet for any of them.
    private static async Task<(MapPageFixture Page, TaskCompletionSource Lists)> OpenBeforeListsAsync(string link)
    {
        var page = Page(MapEngineKind.Leaflet);
        page.Routes.Routes.AddRange([Route("r1"), Route("r2")]);
        page.Notes.Notes.Add(new() { Id = "n1", Title = "Shop", Position = new() { Latitude = 47, Longitude = 8 } });
        page.Regions.Regions.Add(new() { Id = "g1", Name = "Reef", OuterRings = [[[47, 8], [47, 8.1], [47.1, 8.1]]] });
        var lists = new TaskCompletionSource();
        page.Routes.LoadHook = page.Waypoints.LoadHook = page.Notes.LoadHook = page.Regions.LoadHook = () => lists.Task;
        await page.OpenAsync(link, beforeResources: true);
        return (page, lists);
    }

    [Test]
    public async Task Routes_That_Come_After_The_Start_Are_Drawn_When_Switched_On_And_Stay_Switched_On()
    {
        await using var page = Page(MapEngineKind.Leaflet);
        page.Settings.EnabledRouteIds = new HashSet<string> { "r1" };
        page.Routes.Routes.AddRange([Route("r1"), Route("r2")]);
        var list = new TaskCompletionSource();
        page.Routes.LoadHook = () => list.Task;
        await page.OpenAsync(beforeResources: true);
        await page.ReadyAsync();

        list.SetResult();
        await page.Until(() => page.LeafletCallsFor("r1").Contains("updateRoute"));
        await Assert.That(page.LeafletCallsFor("r2")).IsEmpty();

        await page.ToggleLayerAsync("Routes", "Route r2", on: true);
        await Assert.That(page.Settings.EnabledRouteIds).IsEquivalentTo(["r1", "r2"]);
    }

    // The helm changes one route while the list is out: the others stay on.
    [Test]
    public async Task A_Route_Switched_On_Before_The_List_Is_Read_Leaves_The_Other_Choices()
    {
        await using var page = Page(MapEngineKind.Leaflet);
        page.Settings.EnabledRouteIds = new HashSet<string> { "r1" };
        var list = new TaskCompletionSource();
        page.Routes.LoadHook = () => list.Task;
        await page.OpenAsync(beforeResources: true);
        await page.ReadyAsync();
        await page.Cut.InvokeAsync(() => page.Resources.HandleResourceDelta("routes", "r2", JsonSerializer.SerializeToElement(Route("r2"))));
        await page.Until(() => page.Resources.GetRoute("r2") is not null);

        await page.ToggleLayerAsync("Routes", "Route r2", on: true);
        list.SetResult();

        await Assert.That(page.Settings.EnabledRouteIds).IsEquivalentTo(["r1", "r2"]);
    }

    [Test]
    [Arguments("focus=route:r1", "fitBounds", "updateRoute")]
    [Arguments("edit=route:r1", "loadRouteForEdit", null)]
    [Arguments("focus=waypoint:w1", "panTo", "addWaypointMarker")]
    [Arguments("focus=note:n1", "openNotePopup", "addNoteMarker")]
    [Arguments("focus=region:g1", "focusRegion", "addRegion")]
    public async Task A_Link_Waits_For_What_It_Is_About(string link, string shown, string? drawn)
    {
        var (page, lists) = await OpenBeforeListsAsync(link);
        await using var _ = page;
        await page.Until(() => page.LeafletCalls.ContainsKey("setFollow"));
        await Assert.That(page.LeafletCalls.ContainsKey(shown)).IsFalse();

        lists.SetResult();
        await page.Until(() => page.LeafletCalls.ContainsKey(shown));

        var calls = page.LeafletLog.Select(i => i.Identifier).ToList();
        if (drawn is not null) await Assert.That(calls.IndexOf(drawn)).IsBetween(0, calls.IndexOf(shown));
        await page.ReadyAsync();
        await Assert.That(page.Toasts.Active).IsEmpty();
        await Assert.That(page.Address).EndsWith("/map");
    }

    [Test]
    public async Task A_Link_Waits_For_No_Other_List()
    {
        await using var page = Page(MapEngineKind.Leaflet);
        page.Routes.Routes.Add(Route("r1"));
        var routes = new TaskCompletionSource();
        var notes = new TaskCompletionSource();
        page.Routes.LoadHook = () => routes.Task;
        page.Notes.LoadHook = () => notes.Task;
        await page.OpenAsync("focus=route:r1", beforeResources: true);

        routes.SetResult();
        await page.Until(() => page.LeafletCalls.ContainsKey("fitBounds"));
        await page.ReadyAsync();

        await Assert.That(page.Resources.IsLoaded).IsFalse();
        notes.SetResult();
    }

    [Test]
    [Arguments(false, "Route not found")]
    [Arguments(true, "The routes could not be read from the server")]
    public async Task A_Link_To_A_Route_That_Does_Not_Come_Says_Why(bool isFailed, string message)
    {
        var (page, lists) = await OpenBeforeListsAsync("focus=route:gone");
        await using var _ = page;

        if (isFailed) lists.SetException(new HttpRequestException("down"));
        else lists.SetResult();
        await page.ReadyAsync();

        await Assert.That(page.Toasts.Active.Select(t => t.Message)).Contains(message);
    }

    [Test]
    public async Task A_Link_That_Waits_Does_Not_Bring_Back_A_Helm_Who_Left()
    {
        var (page, lists) = await OpenBeforeListsAsync("focus=route:r1");
        await using var _ = page;
        await page.Until(() => page.LeafletCalls.ContainsKey("setFollow"));

        await page.LeaveAsync();
        page.GoTo("history");
        await page.Cut.InvokeAsync(lists.SetResult);
        await page.Until(() => page.Resources.IsLoaded);
        await page.Cut.InvokeAsync(() => { });

        await Assert.That(page.Address).EndsWith("/history");
        await Assert.That(page.Toasts.Active).IsEmpty();
    }
}
