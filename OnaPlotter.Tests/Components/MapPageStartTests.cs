using System.Net;
using System.Text.Json;
using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Services.Pois;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The Map page's start: the chart list is asked for beside the
/// engine's start and drawn once the chart can take it, and does not hold up
/// the rest.</summary>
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

    private static ChartAnswer List(params string[] ids) => [.. BuiltInCharts.All, .. ids.Select(Chart)];

    // A returning helm with charts c1 and c2 and a waypoint.
    private static MapPageFixture Page()
    {
        var page = new MapPageFixture();
        page.Settings.EnabledChartIds = new HashSet<string> { "c1", "c2" };
        page.Settings.ChartsSeeded = true;
        page.Waypoints.Waypoints.Add(new() { Id = "w1", Name = "Buoy", Latitude = 47, Longitude = 8 });
        return page;
    }

    // The server charts put on the chart, each as often as it was added.
    // Read on the page's dispatcher.
    private static List<string> Drawn(MapPageFixture page) =>
        [.. page.Bridge.Sources.Values.Where(u => u.Contains("/c1/") || u.Contains("/c2/")).Select(u => u.Contains("/c1/") ? "c1" : "c2").Order()];

    private static Task<List<string>> DrawnAsync(MapPageFixture page) => page.Cut.InvokeAsync(() => Drawn(page));

    private static Task ReconnectAsync(MapPageFixture page) => page.Cut.InvokeAsync(() =>
    {
        page.Signalk.MarkConnectionClosed();
        page.Signalk.RaiseConnectionChanged();
        page.Signalk.MarkConnectionOpened();
        page.Signalk.RaiseConnectionChanged();
    });

    [Test]
    public async Task The_Chart_List_Is_Asked_For_While_The_Engine_Starts_And_Drawn_Once_It_Is_Up()
    {
        await using var page = Page();
        var engineUp = new TaskCompletionSource();
        page.EngineGate = engineUp.Task;
        int asked = 0;
        page.ChartsHook = () => { asked++; return Task.FromResult(List("c1", "c2")); };

        await page.OpenAsync();
        await page.Cut.InvokeAsync(() => { });
        await Assert.That(asked).IsEqualTo(1);
        await Assert.That(await DrawnAsync(page)).IsEmpty();

        engineUp.SetResult();
        await page.ReadyAsync();
        await page.Until(() => Drawn(page).Count >= 2);
        await Assert.That(await DrawnAsync(page)).IsEquivalentTo(["c1", "c2"]);
        await Assert.That(asked).IsEqualTo(1);
    }

    [Test]
    public async Task Charts_Come_After_The_Resources()
    {
        await using var page = Page();
        page.Charts.AddRange(List("c1", "c2"));

        await page.RenderAsync();

        var calls = page.Log.Select(c => c.Function).ToList();
        await Assert.That(calls.IndexOf("AddWaypointMarker")).IsGreaterThanOrEqualTo(0);
        await Assert.That(calls.IndexOf("AddChartLayer")).IsGreaterThan(calls.LastIndexOf("AddWaypointMarker"));
    }

    [Test]
    public async Task Without_A_Saved_View_Or_A_Position_The_World_Waits_Unsaved_For_The_First_Fix()
    {
        await using var page = new MapPageFixture();
        await page.RenderAsync();
        page.Bridge.Settle(100);
        page.PassDataTick();
        await Assert.That(page.Settings.MapViewZoom).IsNull();

        await FixAsync(page, 48.0);
        await page.Until(() => page.Calls.ContainsKey("ShowFirstFix"));
        page.Bridge.Settle(100);
        await page.Until(() => page.Settings.MapViewZoom == OpeningView.BoatZoom);
        await Assert.That(page.Settings.MapViewLat!.Value).IsEqualTo(48.0).Within(0.02);

        await FixAsync(page, 48.001);
        await page.Until(() => DrawnLatitude(page) == 48.001);
        await Assert.That(page.Calls["ShowFirstFix"]).IsEqualTo(1);
    }

    [Test]
    public async Task A_Saved_View_Does_Not_Wait_For_The_First_Fix()
    {
        await using var page = new MapPageFixture();
        await page.Settings.SetMapViewAsync(43, 5, 13);
        await page.RenderAsync();
        await FixAsync(page, 48.0);
        await page.Until(() => DrawnLatitude(page) == 48.0);
        await Assert.That(page.Calls).DoesNotContainKey("ShowFirstFix");
    }

    // What the chart took off by itself, such as the course line during a
    // route edit, comes back with it.
    [Test]
    public async Task A_Tick_That_Moves_Nothing_Reaches_The_Chart_Too()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await FixAsync(page, 48.0);
        await page.Until(() => DrawnLatitude(page) == 48.0);
        int frames = page.Calls["ApplyFrame"];

        await page.ReceiveAsync("vessels.self", ("environment.depth.belowKeel", "7.5"));

        await page.Until(() => page.Calls["ApplyFrame"] > frames);
    }

    [Test]
    public async Task A_Callsign_The_Server_Takes_Back_Leaves_The_Own_Boat()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.ReceiveAsync("vessels.self", ("communication.callsignVhf", "\"HB1234\""), ("environment.depth.belowKeel", "7.5"));
        await page.Until(() => page.LastCall("SetOwnCallsign") is ["HB1234"]);

        await page.ReceiveAsync("vessels.self", ("communication.callsignVhf", "null"), ("environment.depth.belowKeel", "7.6"));

        await page.Until(() => page.LastCall("SetOwnCallsign") is [""]);
    }

    [Test]
    public async Task Night_That_Falls_Reaches_The_Chart_And_The_Button_Once()
    {
        await using var page = new MapPageFixture { Settings = { NightModeAuto = true } };
        await page.RenderAsync();
        await page.ReceiveAsync("vessels.self", ("environment.sun", "\"dusk\""));
        await page.Until(() => page.Calls.ContainsKey("SetNightMode"));
        await page.ReceiveAsync("vessels.self", ("environment.sun", "\"night\""));

        await Assert.That(page.Log.Where(c => c.Function == "SetNightMode").Select(c => c.Arguments[0])).IsEquivalentTo([(object?)true]);
        await page.Until(() => page.Cut.FindComponent<OnaPlotter.Components.Map.MapControls>().Instance.NightMode);
    }

    [Test]
    public async Task The_Chart_Takes_The_Helms_Theme_Before_Its_First_Frame()
    {
        await using var page = Page();
        page.Settings.ChartTheme = ChartThemeChoice.HighContrast;

        await page.RenderAsync();
        await page.Until(() => page.Calls.ContainsKey("ApplyFrame"));

        // Ahead of what comes straight after the start, before the page
        // awaits anything the engine could paint in.
        var calls = page.Log.Select(c => c.Function).ToList();
        await Assert.That(calls.IndexOf("SetChartTheme")).IsBetween(0, calls.IndexOf("SetSignalKBaseUrl") - 1);
        await Assert.That(page.LastCall("SetChartTheme")!).IsEquivalentTo(new object?[] { ChartThemeChoice.HighContrast });
    }

    // Null while the last frame has no position.
    private static double? DrawnLatitude(MapPageFixture page) =>
        ((FramePayload?)page.LastCall("ApplyFrame")?[0])?.Pos?.Lat;

    private static Task FixAsync(MapPageFixture page, double latitude) =>
        page.ReceiveAsync("vessels.self", ("navigation.position", $$"""{"latitude":{{latitude}},"longitude":7.85}"""));

    // Each is a step of the start or of the first data tick that the boat, the
    // other vessels and the server's route do not need. Those of the start are
    // told to the helm by what they are.
    [Test]
    [Arguments("SetAtonsVisible", null)]
    [Arguments("SetNightMode", "Show night mode")]
    [Arguments("SetChartTheme", "Set the chart's theme")]
    [Arguments("SetFollow", "Follow the boat")]
    [Arguments("SetMapOrientation", "Turn the chart")]
    [Arguments("SetShipLinesVisible", "Show the ship lines")]
    [Arguments("SetHarborMode", "Show Harbour mode")]
    [Arguments("SetMarinePoisVisible", "Show the marine POIs")]
    [Arguments("AddWaypointMarker", null)]
    [Arguments("UpdateRoute", null)]
    [Arguments("EnableKeyboardShortcutsAsync", "Set up the keyboard shortcuts")]
    [Arguments("SetOwnMmsi", null)]
    [Arguments("ShowFirstFix", null)]
    [Arguments("SetSignalKBaseUrl", "Set the server's address for the flags")]
    public async Task One_Thing_That_Cannot_Be_Shown_Holds_Back_Neither_The_Boat_Nor_The_Others(string function, string? told)
    {
        await using var page = Page();
        page.Settings.NightMode = true;
        page.Settings.EnabledRouteIds = new HashSet<string> { "r1" };
        page.Routes.Routes.Add(Route("r1"));
        page.Fail(function);

        await page.RenderAsync();
        await FixAsync(page, 48.0);
        await page.ReceiveAsync("vessels.urn:mrn:imo:mmsi:123456789", ("navigation.position", """{"latitude":48.01,"longitude":7.85}"""));
        page.Time.Advance(TimeSpan.FromSeconds(2));

        await page.Until(() => DrawnLatitude(page) == 48.0);
        await page.Until(() => page.Calls.ContainsKey("UpdateAisTargets"));
        await Assert.That(page.Calls).ContainsKey(function);
        if (told is not null) await Assert.That(page.Told).Contains(m => m.StartsWith(told));
        // Every failure that is told names what failed.
        await Assert.That(page.Told).DoesNotContain(m => m.StartsWith(' '));
    }

    [Test]
    public async Task What_The_Chart_Shows_Is_On_It_When_The_Start_Is_Through()
    {
        await using var page = new MapPageFixture();
        var engineUp = new TaskCompletionSource();
        page.EngineGate = engineUp.Task;
        page.Settings.NightMode = true;
        await page.Settings.SetMarinePoiAsync(MarinePoiCategory.Fuel, true);
        await page.OpenAsync();
        await page.SendAsync("atons.urn:mrn:imo:mmsi:992111111", ("navigation.position", """{"latitude":47,"longitude":8}"""));

        engineUp.SetResult();
        await page.ReadyAsync();

        // The chart opens in day colours, and the clock stands still: no tick
        // has brought the marks.
        await Assert.That(page.LastCall("SetNightMode")!).IsEquivalentTo(new object?[] { true });
        await Assert.That(page.LastCall("SetMarinePoisVisible")!).IsEquivalentTo(new object?[] { true });
        await Assert.That(((Array)page.LastCall("SetAtons")![0]!).Length).IsEqualTo(1);
        await Assert.That(page.Calls).ContainsKey("SetHudBoxes");
    }

    [Test]
    public async Task Sea_Marks_The_Chart_Does_Not_Take_At_The_Start_Are_Told_Once_And_Drawn_By_A_Later_Tick()
    {
        await using var page = Page();
        page.Charts.AddRange(List("c1", "c2"));
        page.Fail("SetAtons");

        await page.RenderAsync();

        await Assert.That(await DrawnAsync(page)).IsEquivalentTo(["c1", "c2"]);
        await Assert.That(page.Calls).ContainsKey("SetMarinePoisVisible");
        await Assert.That(page.Told).IsEquivalentTo([TickFailureReporter.ToastMessage]);

        await TickAsync();
        await Assert.That(page.LoggedErrors.Count()).IsEqualTo(1);
        page.Mend("SetAtons");
        int refused = page.Calls["SetAtons"];
        await TickAsync();
        await TickAsync();
        await Assert.That(page.Calls["SetAtons"]).IsEqualTo(refused + 1);

        Task TickAsync()
        {
            page.Time.Advance(AisPushTimer.Interval);
            return page.Cut.InvokeAsync(() => { });
        }
    }

    [Test]
    public async Task An_Active_Route_The_Server_Does_Not_Give_Is_Told()
    {
        await using var page = new MapPageFixture();
        page.Routes.Missing.Add("/resources/routes/gone");
        await page.RenderAsync();

        await page.ReceiveAsync("vessels.self",
            ("navigation.position", """{"latitude":46.9,"longitude":8}"""),
            ("navigation.course.activeRoute", """{"href":"/resources/routes/gone","pointIndex":0,"pointTotal":3,"reverse":false}"""));

        await page.Until(() => page.Told.Contains(
            "The active route cannot be read from the server, so it is not drawn. The course to the next waypoint goes on."));
    }

    [Test]
    public async Task A_Link_That_Cannot_Be_Shown_Is_Told()
    {
        await using var page = Page();
        page.Routes.Routes.Add(Route("r1"));
        page.Fail("FitBounds");

        await page.OpenAsync("focus=route:r1");
        await page.ReadyAsync();

        await Assert.That(page.Told).Contains(m => m.StartsWith("Show what the link points at"));
    }

    [Test]
    public async Task The_Chart_Reads_Its_Colours_Again_Once_The_Theme_Is_Announced()
    {
        await using var page = await Page().RenderAsync();
        var theme = page.Theme;
        int Reads() => page.Calls.GetValueOrDefault("RefreshPalette");

        int before = Reads();
        await page.Cut.InvokeAsync(theme.Announce);
        await Assert.That(Reads()).IsEqualTo(before + 1);

        await page.LeaveAsync();
        theme.Announce();
        await Assert.That(Reads()).IsEqualTo(before + 1);
    }

    [Test]
    public async Task A_Setting_The_Chart_Does_Not_Take_Keeps_No_Other_One_Back()
    {
        await using var page = await Page().RenderAsync();
        page.Fail("SetAtonsVisible");
        page.Settings.AtonsVisible = false;

        await page.Cut.InvokeAsync(() => page.Settings.SetNightModeAsync(true));

        await Assert.That(page.LastCall("SetAtonsVisible")!).IsEquivalentTo(new object?[] { false });
        await Assert.That(page.LastCall("SetNightMode")!).IsEquivalentTo(new object?[] { true });
    }

    // The charts plugin comes up while the engine starts: the first answer
    // holds only the built-ins, the one after the reconnect all charts.
    [Test]
    public async Task A_List_That_Changes_While_The_Engine_Starts_Is_Drawn()
    {
        await using var page = Page();
        var engineUp = new TaskCompletionSource();
        page.EngineGate = engineUp.Task;
        int asked = 0;
        page.ChartsHook = () => Task.FromResult(++asked == 1 ? List() : List("c1", "c2"));
        await page.OpenAsync();
        await ReconnectAsync(page);
        await Assert.That(asked).IsEqualTo(2);

        engineUp.SetResult();
        await page.ReadyAsync();
        await page.Until(() => Drawn(page).Count >= 2);
        await Assert.That(await DrawnAsync(page)).IsEquivalentTo(["c1", "c2"]);
    }

    [Test]
    public async Task A_List_That_Does_Not_Come_Holds_Up_Only_The_Charts()
    {
        await using var page = Page();
        page.Settings.EnabledRouteIds = new HashSet<string> { "r1" };
        page.Routes.Routes.Add(Route("r1"));
        var answer = new TaskCompletionSource<ChartAnswer>();
        page.ChartsHook = () => answer.Task;

        await page.OpenAsync();
        await page.Until(() => page.Calls.ContainsKey("UpdateRoute") && page.Calls.ContainsKey("SetFollow"));
        await Assert.That(await DrawnAsync(page)).IsEmpty();

        answer.SetResult(List("c1", "c2"));
        await page.ReadyAsync();
        await page.Until(() => Drawn(page).Count >= 2);
        await Assert.That(await DrawnAsync(page)).IsEquivalentTo(["c1", "c2"]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Without_The_Servers_List_The_Page_Starts_And_The_Next_One_Is_Drawn(bool isThrown)
    {
        await using var page = Page();
        int asked = 0;
        page.ChartsHook = () => ++asked > 1 ? Task.FromResult(List("c1", "c2"))
            : isThrown ? Task.FromException<ChartAnswer>(new InvalidOperationException("broken list"))
            : Task.FromResult(List());

        await page.RenderAsync();
        await Assert.That(await DrawnAsync(page)).IsEmpty();
        if (!isThrown)
        {
            await page.ClickAsync("Layers panel");
            await page.Cut.FindAll(".section-toggle").Single(h => h.TextContent.Contains("Charts")).ClickAsync(new());
            await Assert.That(page.Cut.FindAll(".chart-saved-item")).Count().IsEqualTo(2);
        }

        await ReconnectAsync(page);
        await page.Until(() => Drawn(page).Count >= 2);
    }

    // No other page has read it yet.
    [Test]
    public async Task The_Stored_Polar_Is_There_For_The_Race_Card()
    {
        await using var page = Page();
        page.Settings.SailingMode = "race";
        page.Storage.Values[SettingKeys.Polar] = "TWA,10\n40,10\n150,10";
        await page.RenderAsync();

        await page.ReceiveAsync("vessels.self",
            ("environment.wind.angleTrueWater", "1"), ("environment.wind.speedTrue", "5"));

        await page.Until(() => page.Cut.FindAll(".race-panel").Count == 1);
    }

    [Test]
    public async Task A_Buddy_The_Helm_Removes_Is_None_On_The_Chart_And_In_The_List_At_Once()
    {
        const string friend = "urn:mrn:imo:mmsi:123456789";
        await using var page = Page();
        var after = new TaskCompletionSource<HttpResponseMessage>();
        bool isRemoved = false;
        page.Answer = request =>
        {
            if (!request.RequestUri!.AbsolutePath.StartsWith(SignalKUrls.BuddiesPath)) return null;
            if (isRemoved) return after.Task;
            isRemoved = request.Method == HttpMethod.Delete;
            return Task.FromResult(Json("{\"" + friend + "\":{\"name\":\"Friend\"}}"));
        };
        await page.RenderAsync();
        await page.ReceiveAsync("vessels." + friend, ("navigation.position", """{"latitude":47.01,"longitude":8}"""));
        await page.ClickAsync("Layers panel");
        await page.Until(() => page.Cut.FindComponent<LayersPanel>().Instance.Buddies.Count == 1);
        int pushes = await page.Cut.InvokeAsync(() => page.Calls.GetValueOrDefault("UpdateAisTargets"));

        var removing = page.Cut.InvokeAsync(() => page.Cut.Instance.OnToggleBuddy("vessels." + friend, "123456789", "Friend", currentlyBuddy: true));

        await page.Until(() => page.Calls.GetValueOrDefault("UpdateAisTargets") > pushes);
        await Assert.That(page.Cut.FindComponent<LayersPanel>().Instance.Buddies).IsEmpty();

        // The new list comes once the helm has left the page.
        await page.LeaveAsync();
        after.SetResult(Json("{}"));
        await removing;
        await Assert.That(page.Ais.GetVessels().Single().IsBuddy).IsFalse();
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    [Test]
    public async Task On_A_New_Device_The_Defaults_Of_A_List_That_Came_Before_The_Engine_Are_Drawn()
    {
        await using var page = NewDevice();
        var engineUp = new TaskCompletionSource();
        page.EngineGate = engineUp.Task;
        await page.OpenAsync();
        await Assert.That(page.Settings.ChartsSeeded).IsFalse();

        engineUp.SetResult();
        await page.ReadyAsync();

        await page.Until(() => Drawn(page).Count > 0);
        await Assert.That(await DrawnAsync(page)).IsEquivalentTo(["c1"]);
        await Assert.That(page.Settings.ChartsSeeded).IsTrue();
    }

    [Test]
    public async Task A_Fault_While_The_Defaults_Are_Seeded_Does_Not_Stop_The_Start()
    {
        await using var page = NewDevice();
        page.Settings.ChartsSeededFault = new InvalidOperationException("a subscriber threw");

        await page.RenderAsync();

        await page.Until(() => Drawn(page).Contains("c1"));
    }

    // Nothing saved yet; of the server's charts only c1 is a default.
    private static MapPageFixture NewDevice()
    {
        var page = new MapPageFixture();
        page.Charts.AddRange(List("c1", "c2"));
        page.Charts.Single(c => c.Identifier == "c1").Name = "Seamap";
        return page;
    }

    [Test]
    public async Task A_Page_Left_While_The_Engine_Starts_Draws_And_Saves_None_Of_The_Charts_That_Came()
    {
        await using var page = NewDevice();
        page.Settings.EnabledChartIds = new HashSet<string> { "c2" };
        var engineUp = new TaskCompletionSource();
        page.EngineGate = engineUp.Task;
        int answered = 0;
        page.ChartsHook = () => { answered++; return Task.FromResult<ChartAnswer>([.. page.Charts]); };
        await page.OpenAsync();
        await page.Until(() => answered == 1);

        await page.LeaveAsync();
        await page.Cut.InvokeAsync(engineUp.SetResult);
        await page.Cut.InvokeAsync(() => { });

        await Assert.That(await DrawnAsync(page)).IsEmpty();
        await Assert.That(page.Settings.ChartsSeeded).IsFalse();
    }

    // The list lands and the helm leaves before the page has drawn it.
    [Test]
    public async Task A_Page_Left_As_Its_Charts_Arrive_Draws_And_Saves_None()
    {
        await using var page = NewDevice();
        page.Settings.EnabledChartIds = new HashSet<string> { "c2" };
        var answer = new TaskCompletionSource<ChartAnswer>();
        page.ChartsHook = () => answer.Task;
        await page.OpenAsync();
        await page.Until(() => page.Calls.ContainsKey("SetFollow"));

        Task left = Task.CompletedTask;
        await page.Cut.InvokeAsync(() =>
        {
            answer.SetResult([.. page.Charts]);
            left = page.LeaveAsync();
        });
        await left;
        await page.Cut.InvokeAsync(() => { });

        await Assert.That(page.Calls.ContainsKey("AddChartLayer")).IsFalse();
        await Assert.That(page.Settings.ChartsSeeded).IsFalse();
    }

    [Test]
    [Arguments(false, "Chart Chart c1: ", ToastLevel.Info)]
    [Arguments(true, "Chart Chart c1: could not enable", ToastLevel.Error)]
    public async Task A_Chart_That_Cannot_Be_Shown_Says_Why_Under_Its_Name(bool isRefused, string told, ToastLevel level)
    {
        await using var page = new MapPageFixture();
        page.Settings.ChartsSeeded = true;
        page.Charts.Add(Chart("c1"));
        if (isRefused) page.Fail("AddChartLayer");
        else page.Charts[0].TilemapUrl = null;
        await page.RenderAsync();

        await page.ToggleLayerAsync("Charts", "Chart c1", on: true);

        var toast = page.Toasts.Active.Single();
        await Assert.That((toast.Message.StartsWith(told), toast.Level)).IsEqualTo((true, level));
    }

    // The helm leaves as the resources are drawn, or as the keys are set up.
    [Test]
    [Arguments("AddWaypointMarker")]
    [Arguments("EnableKeyboardShortcutsAsync")]
    public async Task A_Page_Left_During_Its_Start_Goes_No_Further(string during)
    {
        var storage = new RecordingKv { Values = { ["hints.welcome.v1.dismissed"] = "1" } };
        // Held until the page is up: bUnit cannot open one that is left before.
        var engine = new TaskCompletionSource();
        await using var page = new MapPageFixture { Storage = storage, EngineGate = engine.Task };
        page.Waypoints.Waypoints.Add(new() { Id = "w1", Name = "Buoy", Latitude = 47, Longitude = 8 });
        int requests = 0;
        page.Answer = _ => { requests++; return null; };
        (int, int) Asked() => (requests, storage.Reads.Count);
        var left = new TaskCompletionSource<(Task, (int, int))>();
        page.During(during, () => left.SetResult((page.LeaveAsync(), Asked())));

        await page.OpenAsync();
        engine.SetResult();
        var (leaving, before) = await left.Task;
        await leaving;
        for (int i = 0; i < 5; i++) await page.Cut.InvokeAsync(async () => await Task.Yield());

        await Assert.That(await page.Cut.InvokeAsync(Asked)).IsEqualTo(before);
    }

    /// <summary>Answers a read of <paramref name="key"/> when the test
    /// says.</summary>
    private sealed class HeldKv(string key) : InMemoryKv
    {
        public TaskCompletionSource<string?> Answer { get; } = new();
        public bool IsAsked { get; private set; }

        public override Task<string?> GetAsync(string asked, CancellationToken ct = default)
        {
            if (asked != key) return base.GetAsync(asked, ct);
            IsAsked = true;
            return Answer.Task;
        }
    }

    [Test]
    public async Task A_Page_Left_While_The_Tip_Is_Looked_Up_Leaves_Its_Link_Alone()
    {
        var storage = new HeldKv("hints.mapLongPress.v1.dismissed") { Values = { ["hints.welcome.v1.dismissed"] = "1" } };
        await using var page = new MapPageFixture { Storage = storage };
        page.Routes.Routes.Add(Route("r1"));
        await page.OpenAsync("focus=route:r1");
        await page.Until(() => storage.IsAsked);

        await page.LeaveAsync();
        page.GoTo("history");
        await page.Cut.InvokeAsync(() => storage.Answer.SetResult(null));
        await page.Cut.InvokeAsync(() => { });

        await Assert.That(page.Address).EndsWith("/history");
        await Assert.That(page.Calls.ContainsKey("FitBounds")).IsFalse();
        await Assert.That(page.Told).IsEmpty();
    }

    [Test]
    public async Task A_Start_That_Fails_After_The_Page_Was_Left_Tells_Nothing_And_The_Next_Visit_Starts()
    {
        await using var page = Page();
        var navigator = page.JSInterop.Setup<JsonElement>("readNavigator");
        await page.OpenAsync();
        await page.Until(() => navigator.Invocations.Count == 1);

        await page.LeaveAsync();
        await page.Cut.InvokeAsync(() => navigator.SetException(new JsonException("cut off")));
        await Assert.That(page.Log).IsEmpty();

        page.JSInterop.Setup<JsonElement>("readNavigator").SetResult(default);
        await page.OpenAsync();
        await page.ReadyAsync();
        await Assert.That(page.Told).IsEmpty();
    }

    // A page with a route, a waypoint, a note and a region, opened while the
    // server has not answered yet for any of them.
    private static async Task<(MapPageFixture Page, TaskCompletionSource Lists)> OpenBeforeListsAsync(string link)
    {
        var page = Page();
        page.Routes.Routes.AddRange([Route("r1"), Route("r2")]);
        page.Notes.Notes.Add(new() { Id = "n1", Title = "Shop", Position = new() { Latitude = 47, Longitude = 8 } });
        page.Regions.Regions.Add(new() { Id = "g1", Name = "Reef", OuterRings = [[[47, 8], [47, 8.1], [47.1, 8.1]]] });
        var lists = new TaskCompletionSource();
        page.Routes.LoadHook = page.Waypoints.LoadHook = page.Notes.LoadHook = page.Regions.LoadHook = () => lists.Task;
        await page.OpenAsync(link, beforeResources: true);
        return (page, lists);
    }

    // The chart reports its view before the page listens to the settings.
    [Test]
    public async Task A_Crows_Nest_Type_Ticked_During_The_Start_Loads_Its_Points()
    {
        var engine = new TaskCompletionSource();
        await using var page = new MapPageFixture { EngineGate = engine.Task };
        int reads = 0;
        page.Answer = request =>
        {
            string url = request.RequestUri!.ToString();
            if (url.Contains("bbox") && url.Contains("signalk-crows-nest")) reads++;
            return url.EndsWith("/notes/_providers", StringComparison.Ordinal)
                ? Task.FromResult(new HttpResponseMessage { Content = new StringContent("""["signalk-crows-nest"]""") })
                : null;
        };
        page.During("SetHarborMode", () =>
        {
            page.Cut.Instance.OnMapBoundsChanged(8, 47, 8.1, 47.1, 47.05, 8.05, 13);
            _ = page.Settings.SetCrowsNestAsync(CrowsNestType.Marina, true);
        });
        await page.OpenAsync();
        engine.SetResult();
        await page.ReadyAsync();

        await page.Until(() =>
        {
            page.Time.Advance(TimeSpan.FromSeconds(1));
            return reads > 0;
        });
    }

    // The same for the marine services.
    [Test]
    public async Task A_Marine_Service_Ticked_During_The_Start_Loads_Its_Points()
    {
        var engine = new TaskCompletionSource();
        await using var page = new MapPageFixture { EngineGate = engine.Task };
        int reads = 0;
        page.Answer = request =>
        {
            if (request.RequestUri!.ToString() == OverpassPoiService.DefaultEndpoint) reads++;
            return null;
        };
        page.During("SetHarborMode", () =>
        {
            page.Cut.Instance.OnMapBoundsChanged(8, 47, 8.1, 47.1, 47.05, 8.05, 13);
            _ = page.Settings.SetMarinePoiAsync(MarinePoiCategory.Marina, true);
        });
        await page.OpenAsync();
        engine.SetResult();
        await page.ReadyAsync();

        await page.Until(() =>
        {
            page.Time.Advance(TimeSpan.FromSeconds(1));
            return reads > 0;
        });
    }

    [Test]
    public async Task Routes_That_Come_After_The_Start_Are_Drawn_When_Switched_On_And_Stay_Switched_On()
    {
        await using var page = Page();
        page.Settings.EnabledRouteIds = new HashSet<string> { "r1" };
        page.Routes.Routes.AddRange([Route("r1"), Route("r2")]);
        var list = new TaskCompletionSource();
        page.Routes.LoadHook = () => list.Task;
        await page.OpenAsync(beforeResources: true);
        await page.ReadyAsync();

        list.SetResult();
        await page.Until(() => page.CallsFor("r1").Contains("UpdateRoute"));
        await Assert.That(page.CallsFor("r2")).IsEmpty();

        await page.ToggleLayerAsync("Routes", "Route r2", on: true);
        await Assert.That(page.Settings.EnabledRouteIds).IsEquivalentTo(["r1", "r2"]);
    }

    // The helm changes one route while the list is out: the others stay on.
    [Test]
    public async Task A_Route_Switched_On_Before_The_List_Is_Read_Leaves_The_Other_Choices()
    {
        await using var page = Page();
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
    [Arguments("focus=route:r1", "FitBounds", "UpdateRoute")]
    [Arguments("edit=route:r1", "LoadRouteForEdit", null)]
    [Arguments("focus=waypoint:w1", "PanTo", "AddWaypointMarker")]
    [Arguments("focus=note:n1", "OpenNotePopup", "AddNoteMarker")]
    [Arguments("focus=region:g1", "FocusRegion", "AddRegion")]
    [Arguments("edit=region:g1", "LoadPolygonForEdit", null)]
    public async Task A_Link_Waits_For_What_It_Is_About(string link, string shown, string? drawn)
    {
        var (page, lists) = await OpenBeforeListsAsync(link);
        await using var _ = page;
        await page.Until(() => page.Calls.ContainsKey("SetFollow"));
        await Assert.That(page.Calls.ContainsKey(shown)).IsFalse();

        lists.SetResult();
        await page.Until(() => page.Calls.ContainsKey(shown));

        var calls = page.Log.Select(c => c.Function).ToList();
        if (drawn is not null) await Assert.That(calls.IndexOf(drawn)).IsBetween(0, calls.IndexOf(shown));
        await page.ReadyAsync();
        await Assert.That(page.Toasts.Active).IsEmpty();
        await Assert.That(page.Address).EndsWith("/map");
    }

    [Test]
    public async Task A_Link_That_Also_Asks_For_The_Welcome_Card_Does_Both()
    {
        var page = Page();
        await using var _ = page;
        page.Routes.Routes.Add(Route("r1"));

        await page.OpenAsync("welcome=1&focus=route:r1");
        await page.ReadyAsync();

        await Assert.That(page.Cut.FindAll(".welcome-card")).Count().IsEqualTo(1);
        await Assert.That(page.Calls.ContainsKey("FitBounds")).IsTrue();
        await Assert.That(page.Address).EndsWith("/map");
    }

    [Test]
    public async Task The_Link_To_The_Welcome_Card_Is_Dropped_Once_It_Is_Up()
    {
        await using var page = new MapPageFixture();

        await page.OpenAsync("welcome=1");
        await page.ReadyAsync();

        await Assert.That(page.Cut.FindAll(".welcome-card")).Count().IsEqualTo(1);
        await Assert.That(page.Address).EndsWith("/map");
    }

    [Test]
    public async Task A_Link_Waits_For_No_Other_List()
    {
        await using var page = Page();
        page.Routes.Routes.Add(Route("r1"));
        var routes = new TaskCompletionSource();
        var notes = new TaskCompletionSource();
        page.Routes.LoadHook = () => routes.Task;
        page.Notes.LoadHook = () => notes.Task;
        await page.OpenAsync("focus=route:r1", beforeResources: true);

        routes.SetResult();
        await page.Until(() => page.Calls.ContainsKey("FitBounds"));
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
        await page.Until(() => page.Calls.ContainsKey("SetFollow"));

        await page.LeaveAsync();
        page.GoTo("history");
        await page.Cut.InvokeAsync(lists.SetResult);
        await page.Until(() => page.Resources.IsLoaded);
        await page.Cut.InvokeAsync(() => { });

        await Assert.That(page.Address).EndsWith("/history");
        await Assert.That(page.Toasts.Active).IsEmpty();
    }

    [Test]
    public async Task While_Hidden_The_Page_Pushes_No_Targets_And_Leaving_It_Ends_The_Watch()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.Cut.InvokeAsync(() => page.Visibility.OnHidden!(true));
        await page.ReceiveAsync("vessels.urn:mrn:imo:mmsi:123456789",
            ("navigation.position", """{"latitude":47.01,"longitude":8}"""));
        int Pushes() => page.Calls.GetValueOrDefault("UpdateAisTargets");
        int before = await page.Cut.InvokeAsync(Pushes);
        page.Time.Advance(TimeSpan.FromMinutes(1));
        await Assert.That(await page.Cut.InvokeAsync(Pushes)).IsEqualTo(before);

        await page.Cut.InvokeAsync(() => page.Visibility.OnHidden!(false));
        page.Time.Advance(TimeSpan.FromSeconds(1));
        await page.Until(() => Pushes() > before);

        await page.LeaveAsync();
        await Assert.That(page.Visibility.Stopped).IsTrue();
    }

    [Test]
    public async Task The_Chart_Writes_In_The_Units_The_Helm_Switches_To()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        int pushes = page.Calls["SetUnits"];

        await page.Cut.InvokeAsync(() => page.Units.Set(UnitSystem.NauticalImperialUs));

        await page.Until(() => page.Calls["SetUnits"] > pushes);
    }
}
