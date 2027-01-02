using Bunit;
using OnaPlotter.Components.Map;

namespace OnaPlotter.Tests.Components;

/// <summary>What Escape and the other shortcuts do on the Map page with a
/// question or a card open.</summary>
public class MapPageEscapeTests
{
    private const string EditBar = ".route-edit-bar";

    private static Task PressAsync(MapPageFixture page, string key) =>
        page.Cut.InvokeAsync(() => page.Cut.Instance.OnKeyShortcut(key));

    /// <summary>The page with a route of one point being drawn, and the
    /// question Escape asks before it is thrown away left open.</summary>
    private static async Task<(MapPageFixture Page, Task Asking)> AskedAsync()
    {
        var page = await new MapPageFixture().RenderAsync();
        await page.ClickAsync("Add", ".map-controls");
        await page.ClickAsync("Start a new route - tap the chart to add waypoints");
        await page.TapChartAsync(300, 300);
        page.PassDataTick();
        await page.Until(() => page.Layers.Edit.GetEditRouteState()!.Coords.Length == 1);
        page.Confirmations.Holds = true;
        Task asking = null!;
        await page.Cut.InvokeAsync(() => { asking = page.Cut.Instance.OnKeyShortcut("escape"); });
        await Assert.That(page.Confirmations.IsPending).IsTrue();
        return (page, asking);
    }

    [Test]
    public async Task A_Second_Escape_Answers_The_Discard_Question_And_Keeps_The_Edit()
    {
        var (page, asking) = await AskedAsync();
        await using var _ = page;

        await PressAsync(page, "escape");

        await asking;
        await Assert.That((page.Confirmations.IsPending, page.Confirmations.CallCount)).IsEqualTo((false, 1));
        await Assert.That(page.Cut.FindAll(EditBar)).Count().IsEqualTo(1);
    }

    [Test]
    public async Task With_A_Question_Open_A_Mob_Can_Be_Raised_And_The_Other_Keys_Wait()
    {
        var (page, asking) = await AskedAsync();
        await using var _ = page;

        await PressAsync(page, "d");
        await Assert.That(page.Layers.Edit.GetEditRouteState()!.Coords.Length).IsEqualTo(1);
        await Assert.That(page.Cut.FindAll(".map-controls button.active[title^='Measure']")).IsEmpty();
        await PressAsync(page, "m");

        await Assert.That(await page.Cut.InvokeAsync(() => page.Notifications.Count)).IsEqualTo(1);
        await Assert.That(page.Confirmations.IsPending).IsTrue();
        await PressAsync(page, "escape");
        await asking;
    }

    [Test]
    public async Task Escape_Closes_The_Colregs_Card()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.Cut.InvokeAsync(page.Cut.Instance.OnShowColregsHelp);
        await Assert.That(page.Cut.FindComponents<ColregsHelpOverlay>()).Count().IsEqualTo(1);

        await PressAsync(page, "escape");

        await Assert.That(page.Cut.FindComponents<ColregsHelpOverlay>()).IsEmpty();
    }

    [Test]
    public async Task Measure_Before_The_Chart_Is_There_Says_So_And_Stays_Off()
    {
        var engine = new TaskCompletionSource();
        await using var page = new MapPageFixture { EngineGate = engine.Task };
        await page.OpenAsync();

        await page.ClickAsync("Measure distance + bearing (D)", ".map-controls");

        await Assert.That(page.Cut.Find(".map-controls button[title^='Measure']").ClassList.Contains("active")).IsFalse();
        await Assert.That(page.Told).IsEquivalentTo(["The chart is not ready yet; try again in a moment"]);
        engine.SetResult();
        await page.ReadyAsync();
    }

    [Test]
    public async Task Escape_Ends_Measuring()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await PressAsync(page, "d");
        await Assert.That((bool)page.LastCall("SetMeasureMode")![0]!).IsTrue();

        await PressAsync(page, "escape");

        await Assert.That((bool)page.LastCall("SetMeasureMode")![0]!).IsFalse();
        await Assert.That(page.Cut.Find(".map-controls button[title^='Measure']").ClassList.Contains("active")).IsFalse();
    }

    [Test]
    public async Task Undo_Takes_The_Last_Corner_Of_A_Region_And_Escape_Ends_The_Drawing()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Add region");
        await page.Cut.ChooseAsync("Polygon");
        await page.ClickAsync("Start drawing");
        await page.TapChartAsync(300, 300);
        await page.TapChartAsync(500, 300);
        await page.Until(() => page.Layers.Edit.GetPolygonEditCoords()!.Length == 2);

        await PressAsync(page, "mod+z");
        await Assert.That(page.Layers.Edit.GetPolygonEditCoords()!).Count().IsEqualTo(1);

        await PressAsync(page, "escape");
        await Assert.That(page.Cut.FindAll(EditBar)).IsEmpty();
        await PressAsync(page, "mod+z");
        await Assert.That(page.Told).IsEmpty();
    }

    [Test]
    [Arguments("Tips / shortcuts", ".shortcuts-overlay")]
    [Arguments("Legend", ".shortcuts-overlay")]
    [Arguments("COLREGS", ".shortcuts-overlay")]
    [Arguments("Forecast here", ".shortcuts-overlay")]
    [Arguments("Layers", ".panel-backdrop")]
    [Arguments("Add", ".menu-backdrop")]
    [Arguments("More", ".menu-backdrop")]
    public async Task A_Tap_Beside_A_Card_Or_A_Menu_Closes_It(string card, string beside)
    {
        await using var page = await new MapPageFixture().RenderAsync();
        page.Weather.ApplyAvailability(OnaPlotter.Models.WeatherAvailability.Available, "OpenMeteo");
        Task Bar(string label) => page.Cut.InvokeAsync(() => page.Cut.FindComponent<MapControls>().FindAll("button.ctrl-btn")
            .First(b => b.TextContent.Contains(label)).ClickAsync(new()));
        switch (card)
        {
            case "Layers" or "Add" or "More": await Bar(card); break;
            case "COLREGS": await page.Cut.InvokeAsync(page.Cut.Instance.OnShowColregsHelp); break;
            case "Forecast here":
                await page.OpenContextMenuAsync();
                await page.ClickAsync(card);
                break;
            default:
                await Bar("More");
                await page.ClickAsync(card, ".ctrl-more-menu");
                break;
        }

        await page.ClickElementAsync(beside);

        await Assert.That(page.Cut.FindAll(".shortcuts-overlay, .chart-panel, .panel-backdrop, .menu-backdrop, .ctrl-more-menu")).IsEmpty();
    }

    [Test]
    public async Task Measure_To_Here_Measures_From_The_Boat_To_The_Pressed_Place()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.OpenContextMenuAsync();

        await page.ClickAsync("Measure to here");

        await Assert.That(page.LastCall("MeasureFromVesselTo")!).IsEquivalentTo(new object?[] { 47.0, 8.0 });
        await Assert.That(page.Cut.FindAll(".map-context-menu")).IsEmpty();
        await Assert.That(page.Cut.Find(".map-controls button[title^='Measure']").ClassList.Contains("active")).IsTrue();
    }
}
