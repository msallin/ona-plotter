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
        await page.ClickAsync("Start a new route - tap the map to add waypoints");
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
}
