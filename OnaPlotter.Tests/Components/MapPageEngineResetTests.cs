using System.Text.Json;
using Bunit;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// What the Map page does when its chart engine loses the GPU context, stops
/// getting tiles or fails: what it draws again, what the helm is told, and
/// that an open edit and the instruments go on.
/// </summary>
public class MapPageEngineResetTests
{
    private const string Self = "vessels.self";
    private const string Restarting = "Chart tiles stopped loading: restarting the chart";
    private const string RestartsAfterEdit = "Chart tiles stopped loading: the chart restarts once you finish editing";
    private const string Stopped = "Chart tiles stopped loading";

    private static SignalkRoute Route(string id)
    {
        var route = JsonSerializer.Deserialize<SignalkRoute>("""
            {"name":"Coast","feature":{"type":"Feature","properties":{},
             "geometry":{"type":"LineString","coordinates":[[8.0,47.0],[8.1,47.1],[8.2,47.0]]}}}
            """)!;
        route.Id = id;
        return route;
    }

    private static Task<MapPageFixture> GlPageAsync()
    {
        var page = new MapPageFixture();
        page.Routes.Routes.Add(Route("r1"));
        return page.RenderAsync();
    }

    private static List<string> Messages(MapPageFixture page) => [.. page.Toasts.Active.Select(t => t.Message)];

    // Everything the page can put on the chart, one of each.
    private static async Task<MapPageFixture> FullPageAsync()
    {
        var page = new MapPageFixture();
        page.Routes.Routes.AddRange([Route("saved"), Route("active")]);
        page.Waypoints.Waypoints.Add(new() { Id = "w1", Name = "Buoy", Latitude = 47, Longitude = 8 });
        page.Waypoints.Waypoints.Add(new() { Id = "m1", Name = "MOB", Latitude = 47, Longitude = 8, IsMob = true, IsMobActive = true });
        page.Notes.Notes.Add(new() { Id = "n1", Title = "Reef", Position = new() { Latitude = 47, Longitude = 8 } });
        page.Regions.Regions.Add(new() { Id = "g1", Name = "Ground", OuterRings = [[[47, 8], [47.1, 8], [47.1, 8.1], [47, 8]]] });
        page.Charts.Add(new() { Identifier = "c1", Name = "Chart", Type = "tilelayer", Format = "png", TilemapUrl = "/t/{z}/{x}/{y}" });
        page.Settings.EnabledChartIds = new HashSet<string> { "c1" };
        page.Settings.EnabledRouteIds = new HashSet<string> { "saved" };
        page.Settings.ServerTrackVisible = true;
        page.Settings.MarinePoiFuelEnabled = true;
        page.Track.Points =
        [
            new(TestClock.FixedUtcNow, 47, 8, 1, null, null, null, null, null, null),
            new(TestClock.FixedUtcNow, 47.1, 8, 1, null, null, null, null, null, null),
        ];
        await page.RenderAsync();
        await page.ReceiveAsync("vessels.urn:mrn:imo:mmsi:123456789", ("navigation.position", """{"latitude":47.01,"longitude":8}"""));
        await page.ReceiveAsync("atons.urn:mrn:imo:mmsi:992111234", ("navigation.position", """{"latitude":47.01,"longitude":8}"""));
        await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":47,"longitude":8}"""),
            ("navigation.course.activeRoute", """{"href":"/resources/routes/active","pointIndex":0,"pointTotal":3,"reverse":false}"""));
        await page.ToggleLayerAsync("Misc", "Rain radar", true);
        // All of it is on the chart, the AIS targets with their next push.
        await page.Until(() =>
        {
            page.Time.Advance(TimeSpan.FromSeconds(1));
            return new[] { "SetActiveRoute", "SetWeatherOverlay", "UpdateAisTargets" }.All(page.Calls.ContainsKey);
        });
        return page;
    }

    // Ways an edit is opened and ended without a save.
    private static async Task OpenEditAsync(MapPageFixture page, string edit)
    {
        switch (edit)
        {
            case "route":
                await page.Cut.InvokeAsync(() => page.Cut.Instance.EditRouteById("r1"));
                break;
            case "region":
                await page.OpenContextMenuAsync();
                await page.ClickAsync("Add Region");
                await page.ClickAsync("Polygon");
                await page.ClickAsync("Start drawing");
                break;
            case "measure":
                await page.ClickAsync("Measure distance + bearing (D)", ".map-controls");
                break;
            case "anchor":
                await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":47,"longitude":8}"""),
                    ("navigation.anchor.position", """{"latitude":47,"longitude":8}"""), ("navigation.anchor.maxRadius", "30"));
                await page.Until(() => page.Cut.FindAll(".anchor-panel-tappable").Count == 1);
                await page.Cut.Find(".anchor-panel-tappable").ClickAsync(new());
                await page.Cut.Find(".anchor-edit-move").ClickAsync(new());
                break;
        }
    }

    private static Task EndEditAsync(MapPageFixture page, string edit) => edit switch
    {
        "measure" => page.ClickAsync("Measure distance + bearing (D)", ".map-controls"),
        "anchor" => page.Cut.Find(".anchor-edit-move").ClickAsync(new()),
        _ => page.ClickAsync("Cancel", ".route-edit-bar"),
    };

    private static async Task StallAsync(MapPageFixture page)
    {
        page.Health.RaiseTilesStalled();
        // The page answers on its dispatcher.
        await page.Cut.InvokeAsync(() => { });
    }

    private static async Task FailEngineAsync(MapPageFixture page)
    {
        page.Bridge.Events!.OnRendererFailed(page.Bridge.Clock);
        await page.Cut.InvokeAsync(() => { });
    }

    [Test]
    public async Task A_Restored_Context_Draws_Everything_On_The_Chart_Once_More()
    {
        await using var page = await FullPageAsync();
        var drawn = new Dictionary<string, int>
        {
            ["AddWaypointMarker"] = 2, ["AddNoteMarker"] = 1, ["AddRegion"] = 1, ["UpdateRoute"] = 1, ["SetActiveRoute"] = 1,
            ["UpdateAisTargets"] = 1, ["SetAtons"] = 1, ["ApplyFrame"] = 1, ["SetServerTrack"] = 1, ["AddChartLayer"] = 1,
            ["SetMarinePoisVisible"] = 1, ["SetWeatherOverlay"] = 1,
            // The display settings.
            ["SetFollow"] = 1, ["SetMapOrientation"] = 1, ["SetShipLinesVisible"] = 1, ["SetHarborMode"] = 1,
            ["SetCogVectorMinutes"] = 1, ["SetRadarRangeRings"] = 1, ["SetDistanceRings"] = 1, ["SetRadarUseWireBearing"] = 1,
            ["SetRadarClutterFilter"] = 1, ["SetRadarBearingCorrection"] = 1, ["SetAtonsVisible"] = 1, ["SetAisLabelsVisible"] = 1,
            ["SetChartFilter"] = 1,
        };
        var before = await page.Cut.InvokeAsync(() => page.Calls);

        page.Health.RaiseContextLost();
        page.Health.RaiseContextRestored();
        page.PassDataTick();

        Dictionary<string, int> now = [];
        int Again(string call) => now.GetValueOrDefault(call) - before.GetValueOrDefault(call);
        await page.Until(() =>
        {
            now = page.Calls;
            return Again("ApplyFrame") > 0 && Again("SetChartLayerOrder") > 0;
        });
        await Assert.That(drawn.Keys.ToDictionary(k => k, Again)).IsEquivalentTo(drawn);
        await Assert.That(Messages(page)).IsEmpty();
    }

    [Test]
    public async Task The_Relative_Plot_Stands_In_While_The_Context_Is_Lost()
    {
        await using var page = await GlPageAsync();
        await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":47,"longitude":8}"""));
        string? Plot() => page.Cut.Find("[data-ona-relative-plot]").GetAttribute("data-ona-relative-plot");
        bool IsMarked() => page.Cut.FindAll(".map-container.chart-engine-lost").Count == 1;
        await Assert.That((Plot(), IsMarked())).IsEqualTo(("hidden", false));

        page.Bridge.LoseContext();
        await page.Until(() => Plot() == "shown" && IsMarked());

        page.Bridge.RestoreContext();
        await page.Until(() => Plot() == "hidden" && !IsMarked());
        await Assert.That(Messages(page)).IsEmpty();
    }

    [Test]
    public async Task A_Tile_Stall_Restarts_The_Chart_And_Says_So()
    {
        await using var page = await GlPageAsync();

        await StallAsync(page);

        await Assert.That(page.Bridge.Reinits).IsEqualTo(1);
        await Assert.That(page.Toasts.Active.Select(t => (t.Message, t.Level))).IsEquivalentTo([(Restarting, ToastLevel.Warning)]);
    }

    [Test]
    public async Task A_Tile_Stall_Without_A_Server_Is_Left_Alone()
    {
        await using var page = await GlPageAsync();
        page.Signalk.MarkConnectionClosed();

        await StallAsync(page);

        await Assert.That(page.Bridge.Reinits).IsEqualTo(0);
        await Assert.That(Messages(page)).IsEmpty();
    }

    [Test]
    public async Task An_Engine_That_Cannot_Restart_Is_Told_Once()
    {
        await using var page = await GlPageAsync();
        page.Bridge.CanLoseContext = false;

        await StallAsync(page);
        await Assert.That(page.Toasts.Active.Select(t => (t.Message, t.Level))).IsEquivalentTo([(Stopped, ToastLevel.Warning)]);

        page.Toasts.Dismiss(page.Toasts.Active[0].Id);
        await StallAsync(page);
        await Assert.That(Messages(page)).IsEmpty();
    }

    [Test]
    [Arguments("route")]
    [Arguments("region")]
    [Arguments("measure")]
    [Arguments("anchor")]
    public async Task The_Restart_Waits_For_The_Open_Edit_And_Runs_Once(string edit)
    {
        await using var page = await GlPageAsync();
        await OpenEditAsync(page, edit);

        await StallAsync(page);
        page.Cut.Render();
        await Assert.That(page.Bridge.Reinits).IsEqualTo(0);
        await Assert.That(page.Toasts.Active.Select(t => (t.Message, t.Level)))
            .IsEquivalentTo([(RestartsAfterEdit, ToastLevel.Warning)]);

        await EndEditAsync(page, edit);
        await page.Until(() => page.Bridge.Reinits > 0);
        page.Cut.Render();
        await Assert.That(page.Bridge.Reinits).IsEqualTo(1);
        await Assert.That(Messages(page).Count(m => m == Restarting)).IsEqualTo(1);
    }

    private static string? Notice(MapPageFixture page) =>
        page.Cut.FindAll("[data-ona-chart-unavailable]").SingleOrDefault() is { } notice
            ? string.Join(' ', notice.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            : null;

    private static async Task InstrumentsReadAsync(MapPageFixture page)
    {
        await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":47,"longitude":8}"""),
            ("navigation.speedOverGround", "4"));
        await page.Until(() => page.Cut.Find("[data-ona-relative-plot]").GetAttribute("data-ona-relative-plot") == "shown");
        await page.Until(() => page.Cut.Find(".hud-stack-tl .hud-primary").TextContent.Contains("7.8"));
    }

    [Test]
    public async Task A_Failed_Engine_Says_So_On_The_Map_And_The_Page_Goes_On()
    {
        await using var page = await GlPageAsync();
        await Assert.That(Notice(page)).IsNull();

        await FailEngineAsync(page);
        await page.Until(() => Notice(page) is not null);

        await Assert.That(Notice(page)).Contains("The chart stopped.").And.Contains("Reload the page")
            .And.DoesNotContain("hardware acceleration");
        await InstrumentsReadAsync(page);
        await Assert.That(page.Cut.Markup).Contains("Chart unavailable: relative plot");
        await Assert.That(page.Reloads).IsEmpty();
    }

    // The context goes and comes back, and the chart draws its frames.
    private static async Task RecoverEngineAsync(MapPageFixture page)
    {
        page.Bridge.LoseContext();
        page.Bridge.RestoreContext();
        page.Bridge.Settle();
        await page.Cut.InvokeAsync(() => { });
    }

    [Test]
    public async Task A_Chart_That_Draws_Again_Takes_The_Place_Of_The_Notice_And_The_Relative_Plot()
    {
        await using var page = await GlPageAsync();
        string? Plot() => page.Cut.Find("[data-ona-relative-plot]").GetAttribute("data-ona-relative-plot");
        await FailEngineAsync(page);
        await page.Until(() => Notice(page) is not null && Plot() == "shown");
        await page.ClickAsync("Close", ".chart-unavailable");

        await RecoverEngineAsync(page);
        await page.Until(() => Notice(page) is null && Plot() == "hidden"
            && page.Cut.FindAll(".map-container.chart-engine-lost").Count == 0);

        // A notice closed before does not keep the next failure quiet.
        await FailEngineAsync(page);
        await page.Until(() => Notice(page) is not null && Plot() == "shown");
        await Assert.That(page.Reloads).IsEmpty();
    }

    [Test]
    [Arguments(false, "could not be loaded", "Check the connection")]
    [Arguments(true, "does not offer the WebGL2", "hardware acceleration")]
    public async Task An_Engine_That_Does_Not_Start_Says_Why_On_The_Map_And_The_Page_Goes_On(bool loaded, string why, string advice)
    {
        Exception cause = new InvalidOperationException("no such module");
        if (loaded) cause = new WebGlUnavailableException(cause);
        await using var page = new MapPageFixture { EngineGate = Task.FromException(cause) };
        await page.OpenAsync();
        await page.Until(() => Notice(page) is not null);

        await Assert.That(Notice(page)).Contains(why).And.Contains(advice);
        await InstrumentsReadAsync(page);
        await Assert.That(page.Reloads).IsEmpty();
    }

    [Test]
    public async Task The_Notice_Reloads_The_Same_Address_And_Can_Be_Closed()
    {
        await using var page = await GlPageAsync();
        await FailEngineAsync(page);
        await page.Until(() => Notice(page) is not null);

        await page.ClickAsync("Reload", ".chart-unavailable");
        await Assert.That(page.Reloads).IsEquivalentTo([page.Address]);

        await page.ClickAsync("Close", ".chart-unavailable");
        await Assert.That(Notice(page)).IsNull();
    }

    [Test]
    public async Task A_Route_Edit_Goes_On_And_Is_Saved_After_The_Engine_Failed()
    {
        await using var page = await GlPageAsync();
        string? saved = null;
        page.Routes.UpdateHook = changes => { saved = changes.Name; return Task.CompletedTask; };
        await OpenEditAsync(page, "route");
        await FailEngineAsync(page);

        await page.Cut.Find("[aria-label='Route name']").InputAsync(new() { Value = "Harbour" });
        await page.ClickAsync("Save route", ".route-edit-bar");

        await page.Until(() => saved is not null);
        await Assert.That(saved).IsEqualTo("Harbour");
        await Assert.That(page.Reloads).IsEmpty();
    }
}
