using OnaPlotter.Services.Api;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bunit;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Auth;
using OnaPlotter.Services.Pois;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>A tick in the Layers panel reaches its own setting, and no other:
/// through the panel, its section and the Map page.</summary>
public class MapPageLayersPanelTests
{
    private static readonly PropertyInfo[] Switches =
        [.. typeof(FakeSettings).GetProperties().Where(p => p.PropertyType == typeof(bool))];

    private static Dictionary<string, bool> Read(FakeSettings settings) =>
        Switches.ToDictionary(p => p.Name, p => (bool)p.GetValue(settings)!);

    // Flips every row, one after another.
    private static async Task FlipAsync(string section, params (string Row, string Setting)[] rows)
    {
        await using var page = await new MapPageFixture().RenderAsync();
        foreach (var (row, setting) in rows)
        {
            var expected = Read(page.Settings);
            expected[setting] = !expected[setting];

            await page.ToggleLayerAsync(section, row, expected[setting]);

            await Assert.That(Read(page.Settings)).IsEquivalentTo(expected).Because(row);
        }
    }

    [Test]
    public Task Own_Ship() => FlipAsync("Own ship",
        ("Show ship lines", nameof(FakeSettings.ShipLinesVisible)),
        ("Show laylines", nameof(FakeSettings.LaylinesVisible)),
        ("Ship track", nameof(FakeSettings.ServerTrackVisible)),
        // Shown while the track is.
        ("Within current view", nameof(FakeSettings.ServerTrackWithinBounds)));

    [Test]
    public async Task Crows_Nest_Is_There_Only_With_The_Plugin_And_All_Off()
    {
        string providers = """["resources-provider"]""";
        int reads = 0;
        await using var page = new MapPageFixture();
        page.Answer = request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/notes/_providers", StringComparison.Ordinal)) return null;
            reads++;
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(providers) });
        };
        await page.RenderAsync();

        await page.ClickAsync("Layers panel");
        await page.Until(() => reads > 0);
        await Assert.That(page.Cut.FindAll(".section-toggle").Any(h => h.TextContent.Contains("Crow"))).IsFalse();

        providers = """["signalk-crows-nest"]""";
        await page.ClickAsync("Layers panel");
        await page.ClickAsync("Layers panel");
        await page.ToggleLayerAsync("Crow's Nest", "Marina", false);
        await Assert.That(page.Cut.FindAll(".chart-item").Where(r => r.TextContent.Contains("Boat ramp"))
            .Single().QuerySelector("input")!.HasAttribute("checked")).IsFalse();
        await Assert.That(page.Settings.EnabledCrowsNest).IsEmpty();

        await page.ToggleLayerAsync("Crow's Nest", "Boat ramp", true);

        await Assert.That(page.Settings.EnabledCrowsNest).IsEquivalentTo([CrowsNestType.BoatRamp]);
    }

    // On a boat that sends nothing new, too.
    [Test]
    public async Task Laylines_Are_Drawn_And_Taken_Off_With_Their_Row()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.ToggleLayerAsync("Own ship", "Show laylines", false);
        await page.ReceiveAsync("vessels.self",
            ("navigation.position", """{"latitude":48,"longitude":7.85}"""),
            ("environment.wind.directionTrue", "0.5"));
        await page.Until(() => Frame(page).Pos is not null);
        await Assert.That(Frame(page).Laylines).IsNull();

        await page.ToggleLayerAsync("Own ship", "Show laylines", true);
        page.PassDataTick();
        await page.Until(() => Frame(page).Laylines is not null);

        await page.ToggleLayerAsync("Own ship", "Show laylines", false);
        page.PassDataTick();
        await page.Until(() => Frame(page).Laylines is null);
    }

    private static FramePayload Frame(MapPageFixture page) =>
        (FramePayload?)page.LastCall("ApplyFrame")?[0] ?? default;

    // The waypoint and note counts are the filtered ones: a filter that leaves
    // few must not take away the box it is cleared in.
    [Test]
    public async Task The_Filter_Box_Stays_While_It_Has_Text()
    {
        using var ctx = new BunitContext();
        ctx.Services.AddSingleton<IConfirmationService>(new FakeConfirmationService());
        ctx.Services.AddSingleton<IAppSettings>(new FakeSettings());
        var time = new FakeTimeProvider();
        using var login = new LoginStatusPoller(new Startup.LoginStatusPollerTests.FakeAuthApi(), new FakeBaseUrl(), time,
            NullLogger<LoginStatusPoller>.Instance);
        ctx.Services.AddSingleton(new CrowsNestPresence(new FakeCrowsNestNotesApi(), new FakeSignalkClient(), login, time,
            NullLogger<CrowsNestPresence>.Instance));
        string? typed = null;
        var cut = ctx.Render<LayersPanel>(p => p
            .Add(x => x.AvailableCharts, [new SignalkChart(), new SignalkChart(), new SignalkChart()])
            .Add(x => x.AvailableRoutes, [new SignalkRoute()])
            .Add(x => x.LayerFilter, "x")
            .Add(x => x.LayerFilterChanged, text => typed = text));

        var box = cut.Find(".layer-search");
        await Assert.That(box.GetAttribute("value")).IsEqualTo("x");
        await box.InputAsync(new() { Value = "" });

        await Assert.That(typed).IsEqualTo("");
        await Assert.That(cut.FindAll(".layer-search")).IsEmpty();
    }

    [Test]
    public async Task The_Vessels_Are_Counted_On_Their_Header_And_Listed_Once_It_Is_Opened()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.ReceiveAsync("vessels.urn:mrn:imo:mmsi:211000001",
            ("navigation.position", """{"latitude":48,"longitude":7.85}"""));
        await page.ClickAsync("Layers panel");
        var header = () => page.Cut.FindAll(".section-toggle").Single(h => h.TextContent.Contains("Vessels"));
        await Assert.That(header().QuerySelector(".section-count")!.TextContent).IsEqualTo("1");

        await page.Cut.InvokeAsync(() => header().ClickAsync(new()));

        await Assert.That(page.Cut.Find(".vessel-row .chart-name").TextContent).Contains("MMSI 211000001");
    }

    [Test]
    public async Task The_Chart_Theme_Reaches_Its_Setting_And_The_Chart()
    {
        await using var page = new MapPageFixture();
        page.ChartsHook = () => Task.FromResult<ChartAnswer>([.. BuiltInCharts.All]);
        await page.RenderAsync();
        await OpenChartsAsync(page);

        await page.Cut.InvokeAsync(() => page.Cut.Find("[role=radiogroup][aria-label='Chart theme'] #chart-theme-Dark")
            .ChangeAsync(new() { Value = "on" }));
        await page.Cut.InvokeAsync(page.Settings.InvokeOnSettingsChanged);

        await Assert.That(page.Settings.ChartTheme).IsEqualTo(ChartThemeChoice.Dark);
        await Assert.That(page.LastCall("SetChartTheme")!).IsEquivalentTo(new object?[] { ChartThemeChoice.Dark });
    }

    [Test]
    public async Task The_Chart_Filter_Is_Previewed_On_The_Chart_And_Saved_On_Release()
    {
        await using var page = new MapPageFixture();
        page.ChartsHook = () => Task.FromResult<ChartAnswer>([.. BuiltInCharts.All]);
        await page.RenderAsync();
        await OpenChartsAsync(page);
        var contrast = () => page.Cut.Find("input[aria-label='Chart contrast']");
        ChartFilter Saved() => new(page.Settings.ChartContrastPercent,
            page.Settings.ChartSaturationPercent, page.Settings.ChartBrightnessPercent);

        await page.Cut.InvokeAsync(() => contrast().InputAsync(new() { Value = "120" }));
        await Assert.That(page.LastCall("SetChartFilter")!).IsEquivalentTo(new object?[] { new ChartFilter(120, 100, 100) });
        await Assert.That(Saved()).IsEqualTo(ChartFilter.None);

        await page.Cut.InvokeAsync(() => contrast().ChangeAsync(new() { Value = "120" }));
        await page.Cut.InvokeAsync(() => page.Cut.Find("input[aria-label='Chart saturation']").ChangeAsync(new() { Value = "80" }));
        await page.Cut.InvokeAsync(() => page.Cut.Find("input[aria-label='Chart brightness']").ChangeAsync(new() { Value = "90" }));
        await Assert.That(Saved()).IsEqualTo(new ChartFilter(120, 80, 90));

        await page.Cut.InvokeAsync(() => page.Cut.Find(".chart-filter-reset").ClickAsync(new()));
        await Assert.That(Saved()).IsEqualTo(ChartFilter.None);
        await Assert.That(contrast().GetAttribute("value")).IsEqualTo("100");
    }

    // A drag is many steps; each render of the page draws the HUD and the panel.
    [Test]
    [Arguments("Chart contrast")]
    [Arguments("Rain radar opacity")]
    public async Task A_Step_Of_A_Slider_Drag_Does_Not_Render_The_Page(string slider)
    {
        await using var page = new MapPageFixture();
        page.ChartsHook = () => Task.FromResult<ChartAnswer>([.. BuiltInCharts.All]);
        await page.RenderAsync();
        await OpenChartsAsync(page);
        await page.ToggleLayerAsync("Weather", "Rain radar", true);
        await page.Until(() => page.Told.Contains("Rain radar unavailable"));
        // Saved behind the page's back: a render of the page would show it.
        page.Settings.ChartSaturationPercent = 80;

        await page.Cut.InvokeAsync(() => page.Cut.Find($"input[aria-label='{slider}']").InputAsync(new() { Value = "70" }));

        await Assert.That(page.Cut.Find("input[aria-label='Chart saturation']").GetAttribute("value")).IsEqualTo("100");
    }

    private static async Task OpenChartsAsync(MapPageFixture page)
    {
        var header = () => page.Cut.FindAll(".section-toggle")
            .SingleOrDefault(h => h.ChildNodes.Any(n => n.TextContent.Trim() == "Charts"));
        await page.ClickAsync("Layers panel");
        await page.Until(() => header() is not null);
        await page.Cut.InvokeAsync(() => header()!.ClickAsync(new()));
    }

    [Test]
    public Task Huds() => FlipAsync("HUDs",
        ("Default cards", nameof(FakeSettings.ShowDefaultHud)),
        ("Autopilot card", nameof(FakeSettings.ShowAutopilotHud)),
        ("Radar card", nameof(FakeSettings.ShowRadarHud)),
        ("Weather card", nameof(FakeSettings.ShowWeatherHud)),
        ("Big screen mode", nameof(FakeSettings.BigType)),
        ("Expand all HUDs", nameof(FakeSettings.ExpandAllHud)));

    [Test]
    public async Task Marine_Services()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        var switches = Read(page.Settings);
        (MarinePoiCategory Category, string Row)[] rows =
        [
            (MarinePoiCategory.Fuel, "Fuel"),
            (MarinePoiCategory.Marina, "Marina"),
            (MarinePoiCategory.Harbour, "Harbour"),
            (MarinePoiCategory.Mooring, "Mooring"),
            (MarinePoiCategory.Slipway, "Slipway"),
            (MarinePoiCategory.Pier, "Pier / jetty"),
            (MarinePoiCategory.Chandlery, "Chandlery"),
            (MarinePoiCategory.DrinkingWater, "Drinking water"),
            (MarinePoiCategory.PumpOut, "Pump-out"),
        ];
        await Assert.That(rows.Select(r => r.Category)).IsEquivalentTo(Enum.GetValues<MarinePoiCategory>());

        var ticked = new List<MarinePoiCategory>();
        foreach (var (category, row) in rows)
        {
            ticked.Add(category);
            await page.ToggleLayerAsync("Marine services", row, true);
            await Assert.That(page.Settings.EnabledMarinePois).IsEquivalentTo(ticked).Because(row);
        }
        await page.ToggleLayerAsync("Marine services", "Fuel", false);

        await Assert.That(page.Settings.EnabledMarinePois).IsEquivalentTo(ticked.Skip(1));
        await Assert.That(Read(page.Settings)).IsEquivalentTo(switches);
    }

    [Test]
    public Task Misc() => FlipAsync("Misc",
        ("AtoNs (AIS)", nameof(FakeSettings.AtonsVisible)),
        ("AIS labels", nameof(FakeSettings.AisLabelsVisible)));

    [Test]
    public Task Weather() => FlipAsync("Weather",
        ("Wind forecast", nameof(FakeSettings.WindForecastVisible)),
        ("Forecast on route waypoints", nameof(FakeSettings.RouteForecastLabels)));

    [Test]
    public async Task The_Rain_Radar_Says_In_Its_Row_Of_When_The_Rain_On_The_Chart_Is()
    {
        await using var page = new MapPageFixture();
        page.Answer = request => request.RequestUri!.ToString() != RainRadarSource.IndexUrl ? null
            : Task.FromResult(new HttpResponseMessage
            {
                Content = new StringContent($$$"""
                    {"host":"https://tiles.example","radar":{"past":[{"time":{{{page.Time.GetUtcNow().ToUnixTimeSeconds() - 600}}},"path":"/v2/radar/a"}]}}
                    """),
            });
        await page.RenderAsync();

        await page.ToggleLayerAsync("Weather", "Rain radar", true);
        await page.Until(() =>
        {
            page.Bridge.LoadAll();
            if (page.Bridge.FrameRequested) page.Bridge.Frame();
            return page.Cut.FindAll(".rain-radar-status").SingleOrDefault()?.TextContent == "Rain at 11:50";
        });

        await page.ToggleLayerAsync("Weather", "Rain radar", false);
        await Assert.That(page.Cut.FindAll(".rain-radar-status")).IsEmpty();
        await Assert.That(page.Layers.RainRadar.Drawn).IsNull();
    }

    [Test]
    public async Task A_Rain_Radar_That_Cannot_Be_Had_Is_Said_While_The_Page_Is_There()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.ToggleLayerAsync("Weather", "Rain radar", true);
        await page.Until(() => page.Told.Contains("Rain radar unavailable"));

        await page.LeaveAsync();
        await Assert.That(page.Told).DoesNotContain("Rain radar unavailable");
    }

    [Test]
    public async Task The_Choices_Of_The_Ship_Track()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.ToggleLayerAsync("Own ship", "Ship track", true);

        await page.Cut.Find("select[aria-label='Ship track duration']").ChangeAsync(new() { Value = "3d" });
        await page.Cut.Find("select[aria-label='Ship track sampling resolution']").ChangeAsync(new() { Value = "5m" });

        await Assert.That((page.Settings.ServerTrackDuration, page.Settings.ServerTrackResolution)).IsEqualTo(("3d", "5m"));
    }

    // The sections write the settings themselves; the page's HUD reads them.
    [Test]
    public async Task A_Card_Switched_Off_While_The_Chart_Starts_Leaves_The_Page()
    {
        await using var page = new MapPageFixture();
        var engine = new TaskCompletionSource();
        page.EngineGate = engine.Task;
        await page.OpenAsync();
        var hud = () => page.Cut.FindComponent<MapHud>().Instance;
        await Assert.That(hud().ShowDefaultHud).IsTrue();

        await page.ToggleLayerAsync("HUDs", "Default cards", false);

        await Assert.That(hud().ShowDefaultHud).IsFalse();
        engine.SetResult();
        await page.ReadyAsync();
    }

    [Test]
    public async Task The_Ship_Track_Shows_The_Stored_Choices_While_The_Chart_Starts()
    {
        await using var page = new MapPageFixture();
        (page.Settings.ServerTrackVisible, page.Settings.ServerTrackWithinBounds) = (true, true);
        (page.Settings.ServerTrackDuration, page.Settings.ServerTrackResolution) = ("7d", "5m");
        var engine = new TaskCompletionSource();
        page.EngineGate = engine.Task;

        await page.OpenAsync();
        await page.ClickAsync("Layers panel");

        var panel = page.Cut.FindComponent<LayersPanel>().Instance;
        await Assert.That((panel.ServerTrackVisible, panel.ServerTrackWithinBounds, panel.ServerTrackDuration, panel.ServerTrackResolution))
            .IsEqualTo((true, true, "7d", "5m"));
        engine.SetResult();
        await page.ReadyAsync();
    }

    private static SignalkChart Tiles(string id, string name, bool drawable = true) => new()
    {
        Identifier = id, Name = name, Type = "tilelayer", Format = drawable ? "png" : "tiff", TilemapUrl = $"/{id}/{{z}}/{{x}}/{{y}}",
    };

    private static List<string> Chips(MapPageFixture page) =>
        [.. page.Cut.FindAll(".chart-quick-chip").Select(c => c.TextContent.Trim())];

    [Test]
    public async Task The_Filter_Leaves_The_Rows_With_Its_Text()
    {
        await using var page = new MapPageFixture();
        foreach (int i in Enumerable.Range(1, 8))
            page.Waypoints.Waypoints.Add(new() { Id = "w" + i, Name = "Buoy " + i, Latitude = 47, Longitude = 8 });
        await page.RenderAsync();
        await page.ClickAsync("Layers panel");

        await page.Cut.InvokeAsync(() => page.Cut.Find(".layer-search").InputAsync(new() { Value = "buoy 3" }));

        await Assert.That(page.Cut.FindComponent<LayersPanel>().Instance.FilteredWaypoints.Select(w => w.DisplayName)).IsEquivalentTo(["Buoy 3"]);
    }

    [Test]
    public async Task A_Chart_Of_Elsewhere_Is_Listed_Once_The_Helm_Asks_For_All()
    {
        await using var page = new MapPageFixture();
        await page.Settings.SetMapViewAsync(43, 5, 13);
        var far = Tiles("far", "Far away");
        far.Bounds = [20, 60, 21, 61];
        page.Charts.AddRange([Tiles("here", "Here"), far]);
        await page.RenderAsync();
        page.Bridge.Settle(100);
        await OpenChartsAsync(page);
        List<string> Listed() => [.. page.Cut.FindComponent<LayersPanel>().Instance.FilteredCharts.Select(c => c.Name)];
        await page.Until(() => !Listed().Contains("Far away"));

        await page.Cut.InvokeAsync(() => page.Cut.Find("label[title^='Show every chart'] input").ChangeAsync(new() { Value = true }));

        await Assert.That(Listed()).IsEquivalentTo(["Here", "Far away"]);
    }

    // Two charts may have one name, and one Ona cannot draw may be picked from
    // before.
    [Test]
    public async Task The_Chips_Under_The_Chart_Are_The_Picked_Charts_By_Name_And_Switch_Them()
    {
        await using var page = new MapPageFixture();
        page.Charts.AddRange([Tiles("z", "Harbour"), Tiles("b", "Bay"), Tiles("a", "harbour"), Tiles("t", "Scan", drawable: false), Tiles("x", "Unpicked")]);
        page.Settings.ChartsSeeded = true;
        page.Settings.EnabledChartIds = new HashSet<string> { "z", "b", "a", "t" };
        await page.RenderAsync();
        await page.Until(() => Chips(page).Count == 3);
        await Assert.That(Chips(page)).IsEquivalentTo(["Bay", "harbour", "Harbour"], TUnit.Assertions.Enums.CollectionOrdering.Matching);

        await page.ClickAsync("Bay - showing, tap to hide");
        await page.Until(() => page.Cut.FindAll(".chart-quick-chip.active").Count == 2);
        await page.ClickAsync("Bay - hidden, tap to show");
        await page.Until(() => page.Cut.FindAll(".chart-quick-chip.active").Count == 3);
    }

    [Test]
    public async Task A_Saved_Chart_The_Server_No_Longer_Has_Can_Be_Forgotten()
    {
        await using var page = new MapPageFixture();
        page.Charts.Add(Tiles("here", "Here"));
        page.Settings.ChartsSeeded = true;
        page.Settings.EnabledChartIds = new HashSet<string> { "gone" };
        await page.RenderAsync();
        await OpenChartsAsync(page);
        await page.Until(() => page.Cut.FindAll(".chart-saved-item").Count == 1);

        await page.ClickAsync("Forget this saved chart");

        await Assert.That(page.Cut.FindAll(".chart-saved-item")).IsEmpty();
    }

    [Test]
    public async Task The_Rain_Radars_Opacity_Is_Kept_On_Release()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.ToggleLayerAsync("Weather", "Rain radar", true);

        await page.Cut.InvokeAsync(() => page.Cut.Find("input[aria-label='Rain radar opacity']").ChangeAsync(new() { Value = "35" }));

        await Assert.That(page.Settings.RainRadarOpacity).IsEqualTo(0.35).Within(1e-9);
    }

    [Test]
    [Arguments("Notes", "Shop", "Delete", "notes")]
    [Arguments("Regions", "Reef", "Delete", "regions")]
    [Arguments("Routes", "Harbour", "Delete", "routes")]
    [Arguments("Waypoints", "Buoy", "Delete", "waypoints")]
    public async Task Delete_In_A_Row_Asks_And_Then_Deletes_It_On_The_Server(string section, string name, string button, string type)
    {
        await using var page = new MapPageFixture(keepsResources: true);
        const string line = """{"type":"Feature","properties":{},"geometry":{"type":"LineString","coordinates":[[8,47],[8,47.1]]}}""";
        const string point = """{"type":"Feature","properties":{},"geometry":{"type":"Point","coordinates":[8,47]}}""";
        const string area = """{"type":"Feature","properties":{},"geometry":{"type":"Polygon","coordinates":[[[8,47],[8.1,47],[8.1,47.1],[8,47]]]}}""";
        page.Kept("routes").Server["x"] = JsonNode.Parse($$"""{"name":"Harbour","feature":{{line}}}""")!;
        page.Kept("waypoints").Server["x"] = JsonNode.Parse($$"""{"name":"Buoy","feature":{{point}}}""")!;
        page.Kept("notes").Server["x"] = JsonNode.Parse("""{"title":"Shop","position":{"latitude":47,"longitude":8}}""")!;
        page.Kept("regions").Server["x"] = JsonNode.Parse($$"""{"name":"Reef","feature":{{area}}}""")!;
        await page.RenderAsync();
        page.Confirmations.AutoConfirm = false;
        await page.ClickInLayersAsync(section, name, button);
        await Assert.That(page.Kept(type).Server.Count).IsEqualTo(1);

        page.Confirmations.AutoConfirm = true;
        await page.ClickInLayersAsync(section, name, button);

        await page.Until(() => page.Kept(type).Server.Count == 0);
        // Once a press.
        await Assert.That(page.Confirmations.CallCount).IsEqualTo(2);
    }

    // The list can be older than the store.
    [Test]
    public async Task A_Route_That_Was_Just_Deleted_Is_Not_Switched_On()
    {
        await using var page = new MapPageFixture(keepsResources: true);
        page.Kept("routes").Server["r1"] = JsonNode.Parse("""{"name":"Harbour","feature":{"type":"Feature","properties":{},"geometry":{"type":"LineString","coordinates":[[8,47],[8,47.1]]}}}""")!;
        await page.RenderAsync();
        await page.ClickAsync("Layers panel");
        var panel = page.Cut.FindComponent<LayersPanel>().Instance;
        var listed = panel.FilteredRoutes.Single();
        var toggle = panel.OnToggleRoute;
        await page.Cut.InvokeAsync(() => page.Resources.HandleResourceDelta("routes", "r1", JsonDocument.Parse("null").RootElement));
        await page.Until(() => page.Cut.FindComponent<LayersPanel>().Instance.FilteredRoutes.Count == 0);

        await page.Cut.InvokeAsync(() => toggle.InvokeAsync((listed, true)));

        await Assert.That(page.Settings.EnabledRouteIds).IsEmpty();
        await Assert.That(page.CallsFor("r1")).DoesNotContain("UpdateRoute");
    }

    // The next fix would take the chart back to the boat.
    [Test]
    [Arguments("Notes", "Shop", "Show", "PanTo")]
    [Arguments("Regions", "Reef", "Show", "FocusRegion")]
    [Arguments("Routes", "Harbour", "Show", "FitBounds")]
    public async Task What_Is_Focused_From_The_Panel_Is_Left_In_View(string section, string name, string button, string shows)
    {
        await using var page = new MapPageFixture(keepsResources: true);
        page.Kept("notes").Server["n1"] = JsonNode.Parse("""{"title":"Shop","position":{"latitude":47.5,"longitude":8.5}}""")!;
        page.Kept("regions").Server["g1"] = JsonNode.Parse("""
            {"name":"Reef","feature":{"type":"Feature","properties":{},"geometry":{"type":"Polygon",
             "coordinates":[[[8.0,47.0],[8.1,47.0],[8.1,47.1],[8.0,47.0]]]}}}
            """)!;
        page.Kept("routes").Server["r1"] = JsonNode.Parse("""
            {"name":"Harbour","feature":{"type":"Feature","properties":{},"geometry":{"type":"LineString",
             "coordinates":[[8.0,47.0],[8.1,47.1]]}}}
            """)!;
        await page.RenderAsync();
        await Assert.That(page.Cut.FindAll(".map-controls button[title^='Follow boat'].active")).Count().IsEqualTo(1);

        await page.ClickInLayersAsync(section, name, button);

        await Assert.That(page.Cut.FindAll(".chart-panel")).IsEmpty();
        await Assert.That(page.Cut.FindAll(".map-controls button[title^='Follow boat'].active")).IsEmpty();
        await Assert.That(page.Calls).ContainsKey(shows);
        if (shows == "PanTo") await Assert.That(page.LastCall(shows)!).IsEquivalentTo(new object?[] { 47.5, 8.5 });
    }
}
