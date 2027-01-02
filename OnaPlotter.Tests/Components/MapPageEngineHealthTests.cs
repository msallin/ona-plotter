using System.Text.Json;
using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// What the Map page does when its chart engine loses the GPU context, stops
/// getting tiles or fails: what it shows instead, what the helm is told, and
/// that an open edit and the instruments go on.
/// </summary>
public class MapPageEngineHealthTests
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
                await page.ClickAsync("Add region");
                await page.Cut.ChooseAsync("Polygon");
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

    private static void FailEngine(MapPageFixture page) => page.Bridge.Events!.OnRendererFailed(page.Bridge.Clock);

    private static async Task FailEngineAsync(MapPageFixture page)
    {
        FailEngine(page);
        await page.Cut.InvokeAsync(() => { });
    }

    // Whether the relative plot has the own ship as soon as the engine event
    // was handled: asked in the same turn of the page's dispatcher, where no
    // data tick can come between and fill the plot.
    private static Task<bool> PlotHasOwnShipAtOnceAsync(MapPageFixture page, Action engineEvent) =>
        page.Cut.InvokeAsync(() =>
        {
            engineEvent();
            return page.Cut.FindComponent<RelativePlotFallback>().Instance.Model.HasOwnPosition;
        });

    [Test]
    public async Task The_Relative_Plot_Stands_In_While_The_Context_Is_Lost()
    {
        await using var page = await GlPageAsync();
        await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":47,"longitude":8}"""));
        string? Plot() => page.Cut.Find("[data-ona-relative-plot]").GetAttribute("data-ona-relative-plot");
        bool IsMarked() => page.Cut.FindAll(".map-container.chart-engine-lost").Count == 1;
        await Assert.That((Plot(), IsMarked())).IsEqualTo(("hidden", false));

        await Assert.That(await PlotHasOwnShipAtOnceAsync(page, () => page.Bridge.LoseContext())).IsTrue();
        await page.Until(() => Plot() == "shown" && IsMarked());

        page.Bridge.RestoreContext();
        await page.Until(() => Plot() == "hidden" && !IsMarked());
        await Assert.That(Messages(page)).IsEmpty();
    }

    [Test]
    public async Task The_Relative_Plot_Ages_While_No_Data_Comes()
    {
        await using var page = await GlPageAsync();
        await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":47,"longitude":8}"""));
        await page.Cut.InvokeAsync(() => page.Cut.Instance.OnKeyShortcut("m"));
        await PlotHasOwnShipAtOnceAsync(page, () => page.Bridge.LoseContext());
        string? Mob() => page.Cut.FindAll(".relative-plot-mob").SingleOrDefault()?.TextContent;
        await page.Until(() => Mob() is not null);
        string? before = await page.Cut.InvokeAsync(Mob);

        page.Time.Advance(AisPushTimer.Interval);

        await page.Until(() => Mob() != before);
    }

    // No tick between the failure and the look at the picture.
    [Test]
    public async Task The_Picture_In_The_Charts_Place_Has_What_The_Chart_Showed()
    {
        await using var page = await GlPageAsync();
        await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":47,"longitude":8}"""),
            ("navigation.course.nextPoint.position", """{"latitude":47.01,"longitude":8}"""),
            ("navigation.course.previousPoint.position", """{"latitude":47,"longitude":8}"""));
        await page.ReceiveAsync("vessels.urn:mrn:imo:mmsi:123456789", ("navigation.position", """{"latitude":47.005,"longitude":8}"""));
        page.Time.Advance(AisPushTimer.Interval);
        await page.Cut.InvokeAsync(() => page.Cut.Instance.OnKeyShortcut("m"));

        var (targets, hasLeg, mobs) = await page.Cut.InvokeAsync(() =>
        {
            FailEngine(page);
            var model = page.Cut.FindComponent<RelativePlotFallback>().Instance.Model;
            return (model.Targets.Length, model.Leg is not null, page.Cut.FindAll(".relative-plot-mob").Count);
        });

        await Assert.That((targets, hasLeg, mobs)).IsEqualTo((1, true, 1));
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

    // The anchor's handle takes only its own drag; the others take every press.
    [Test]
    [Arguments("anchor", true)]
    [Arguments("route", false)]
    [Arguments("region", false)]
    [Arguments("measure", false)]
    public async Task The_Charts_Menu_Opens_During_An_Anchor_Move_But_No_Other_Edit(string edit, bool opens)
    {
        await using var page = await GlPageAsync();
        await OpenEditAsync(page, edit);

        await page.Cut.InvokeAsync(() =>
        {
            page.Bridge.Pointer(PointerEventType.Down, 1, 150, 150, PointerKind.Mouse, buttons: 2);
            page.Bridge.Pointer(PointerEventType.Up, 1, 150, 150, PointerKind.Mouse, buttons: 0, atMs: 50);
        });
        page.Bridge.Settle(200);
        await ((ViewLayer)page.Layers.View).CallbacksRun;

        await Assert.That(page.Cut.FindAll(".ctx-menu-item").Count > 0).IsEqualTo(opens);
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
        await page.ReceiveAsync(Self, ("navigation.position", """{"latitude":47,"longitude":8}"""));
        await Assert.That(Notice(page)).IsNull();

        await Assert.That(await PlotHasOwnShipAtOnceAsync(page, () => FailEngine(page))).IsTrue();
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
