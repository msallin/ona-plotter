using System.Net;
using System.Text.Json;
using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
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
    // other vessels and the server's route do not need.
    [Test]
    [Arguments("SetAtonsVisible")]
    [Arguments("SetNightMode")]
    [Arguments("SetChartTheme")]
    [Arguments("SetFollow")]
    [Arguments("SetMapOrientation")]
    [Arguments("SetShipLinesVisible")]
    [Arguments("SetHarborMode")]
    [Arguments("AddWaypointMarker")]
    [Arguments("UpdateRoute")]
    [Arguments("EnableKeyboardShortcutsAsync")]
    [Arguments("SetOwnMmsi")]
    [Arguments("ShowFirstFix")]
    public async Task One_Thing_That_Cannot_Be_Shown_Holds_Back_Neither_The_Boat_Nor_The_Others(string function)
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
        var answer = new TaskCompletionSource<List<SignalkChart>>();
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
            : isThrown ? Task.FromException<List<SignalkChart>>(new InvalidOperationException("broken list"))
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

    [Test]
    public async Task Buddies_That_Do_Not_Come_Hold_Up_Nothing_And_Count_Once_They_Do()
    {
        const string friend = "urn:mrn:imo:mmsi:123456789";
        await using var page = Page();
        page.Charts.AddRange(List("c1", "c2"));
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        page.Answer = request => request.RequestUri!.AbsolutePath == SignalKUrls.BuddiesPath ? answer.Task : null;

        await page.RenderAsync();
        await page.Until(() => Drawn(page).Count == 2);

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
        await using var page = Page();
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
        await using var page = Page();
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
        await using var page = Page();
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
        await using var page = Page();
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

    /// <summary>A boat the server's buddy list named at the page's start,
    /// and the plugin that answers from then on.</summary>
    private sealed class BuddyPlugin
    {
        public const string Friend = "urn:mrn:imo:mmsi:123456789";
        public const string Listed = "{\"" + Friend + "\":{\"name\":\"Friend\"}}";

        /// <summary>The list, null while it cannot be read.</summary>
        public string? List { get; set; } = Listed;
        public (HttpStatusCode Status, string Body) Write { get; set; } = (HttpStatusCode.OK, "{}");
        public int Reads { get; private set; }

        public async Task<MapPageFixture> OpenPageAsync()
        {
            var page = Page();
            page.Answer = Answer;
            await page.RenderAsync();
            await page.ReceiveAsync("vessels." + Friend, ("navigation.position", """{"latitude":47.01,"longitude":8}"""));
            await page.Until(() => Reads == 1);
            return page;
        }

        /// <summary>The plugin tells every plotter of a change of its list,
        /// and the page's next AIS tick comes.</summary>
        public static async Task TellAsync(MapPageFixture page, bool buddy)
        {
            await page.ReceiveAsync("vessels." + Friend, ("buddy", buddy ? "true" : "false"));
            page.Time.Advance(AisPushTimer.Interval);
        }

        public static bool IsBuddy(MapPageFixture page) => page.Ais.GetVessels().Single().IsBuddy;

        public static Task ToggleAsync(MapPageFixture page, bool remove) => page.Cut.InvokeAsync(() =>
            page.Cut.Instance.OnToggleBuddy("vessels." + Friend, "123456789", "Friend", currentlyBuddy: remove));

        private Task<HttpResponseMessage>? Answer(HttpRequestMessage request)
        {
            if (!request.RequestUri!.AbsolutePath.StartsWith(SignalKUrls.BuddiesPath)) return null;
            if (request.Method != HttpMethod.Get)
                return Task.FromResult(new HttpResponseMessage(Write.Status) { Content = new StringContent(Write.Body) });
            Reads++;
            return List is null ? null : Task.FromResult(Json(List));
        }
    }

    [Test]
    public async Task A_Buddy_Removed_On_Another_Plotter_Is_None_Any_More_Here_After_One_Read()
    {
        var plugin = new BuddyPlugin();
        await using var page = await plugin.OpenPageAsync();
        await page.Until(() => BuddyPlugin.IsBuddy(page));

        plugin.List = "{}";
        await page.ReceiveAsync("vessels." + BuddyPlugin.Friend, ("buddy", "false"));
        await Assert.That(BuddyPlugin.IsBuddy(page)).IsTrue().Because("a vessel could forge the delta; only the list counts");
        page.Time.Advance(AisPushTimer.Interval);

        await page.Until(() => !BuddyPlugin.IsBuddy(page));
        await Assert.That(plugin.Reads).IsEqualTo(2);
    }

    [Test]
    public async Task A_Vessel_That_Keeps_Calling_Itself_A_Buddy_Costs_One_Read_In_Half_A_Minute()
    {
        var plugin = new BuddyPlugin { List = "{}" };
        await using var page = await plugin.OpenPageAsync();

        for (int i = 0; i < 5; i++) await BuddyPlugin.TellAsync(page, buddy: true);
        await page.Cut.InvokeAsync(() => { });
        await Assert.That(plugin.Reads).IsEqualTo(2);
        await Assert.That(BuddyPlugin.IsBuddy(page)).IsFalse();

        page.Time.Advance(TimeSpan.FromSeconds(30));
        await page.Until(() => plugin.Reads == 3);
    }

    [Test]
    public async Task A_Buddy_Removed_Elsewhere_While_The_List_Cannot_Be_Read_Is_Asked_For_Again()
    {
        var plugin = new BuddyPlugin();
        await using var page = await plugin.OpenPageAsync();
        await page.Until(() => BuddyPlugin.IsBuddy(page));

        plugin.List = null;
        await BuddyPlugin.TellAsync(page, buddy: false);
        await page.Until(() => plugin.Reads == 2);
        await Assert.That(BuddyPlugin.IsBuddy(page)).IsTrue().Because("a failed read does not say that there are no buddies");

        plugin.List = "{}";
        page.Time.Advance(TimeSpan.FromSeconds(33));
        await page.Until(() => !BuddyPlugin.IsBuddy(page));
    }

    // A server started anew has forgotten that it told of the removal.
    [Test]
    public async Task A_Buddy_Removed_While_The_Link_Was_Down_Is_None_Any_More_Once_It_Is_Back()
    {
        var plugin = new BuddyPlugin();
        await using var page = await plugin.OpenPageAsync();
        await page.Until(() => BuddyPlugin.IsBuddy(page));

        plugin.List = "{}";
        await ReconnectAsync(page);

        await page.Until(() => !BuddyPlugin.IsBuddy(page));
    }

    // Another plotter was first: the plugin refuses with a 404 what is not
    // on its list, and with a 400 what is.
    [Test]
    [Arguments(true, HttpStatusCode.NotFound, "Removed Friend from buddies")]
    [Arguments(false, HttpStatusCode.BadRequest, "Added Friend to buddies")]
    public async Task A_Buddy_Changed_Elsewhere_Already_Is_Changed_Here_Too(bool remove, HttpStatusCode refusal, string told)
    {
        var plugin = new BuddyPlugin { List = remove ? BuddyPlugin.Listed : "{}" };
        await using var page = await plugin.OpenPageAsync();
        await page.Until(() => BuddyPlugin.IsBuddy(page) == remove);

        plugin.List = remove ? "{}" : BuddyPlugin.Listed;
        plugin.Write = (refusal, """{"message":"refused"}""");
        await BuddyPlugin.ToggleAsync(page, remove);

        await Assert.That(BuddyPlugin.IsBuddy(page)).IsEqualTo(!remove);
        await Assert.That(page.Told).IsEquivalentTo([told]);
    }

    [Test]
    [Arguments("{}", HttpStatusCode.Unauthorized, "Buddy update failed: refused")]
    [Arguments(null, HttpStatusCode.Unauthorized, "Buddy update failed: refused")]
    [Arguments("{}", HttpStatusCode.NotFound, "Buddy update failed: refused")]
    [Arguments(null, HttpStatusCode.NotFound, "Buddy update failed: buddy-list plugin not installed")]
    public async Task A_Buddy_That_Was_Not_Added_Is_Said_With_The_Reason(string? list, HttpStatusCode refusal, string told)
    {
        var plugin = new BuddyPlugin { List = list, Write = (refusal, """{"message":"refused"}""") };
        await using var page = await plugin.OpenPageAsync();

        await BuddyPlugin.ToggleAsync(page, remove: false);

        await Assert.That(BuddyPlugin.IsBuddy(page)).IsFalse();
        await Assert.That(page.Told).IsEquivalentTo([told]);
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
        page.ChartsHook = () => { answered++; return Task.FromResult<List<SignalkChart>>([.. page.Charts]); };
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
        var answer = new TaskCompletionSource<List<SignalkChart>>();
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
}
