using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Components.Shared;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Models;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The Map page's part of following the boat: it tells the chart while the
/// helm is at something, so the chart holds still; it takes over what the chart
/// says of follow; and a look at something else ends a follow that was to come
/// back.
/// </summary>
public class MapPageFollowTests
{
    private static async Task<bool> BusyAsync(MapPageFixture page)
    {
        await page.Cut.InvokeAsync(() => { });
        return (bool)page.LastCall(nameof(ViewLayer.SetHelmBusy))![0]!;
    }

    [Test]
    [Arguments("the context menu")]
    [Arguments("Create Waypoint")]
    [Arguments("Add Region")]
    [Arguments("Add Route")]
    [Arguments("Measure from here")]
    [Arguments("Forecast here")]
    [Arguments("Layers panel")]
    [Arguments("Add")]
    [Arguments("More")]
    [Arguments("Legend")]
    [Arguments("Tips / Shortcuts")]
    [Arguments("the COLREGS help")]
    [Arguments("the anchor panel")]
    public async Task The_Chart_Hears_While_The_Helm_Is_At_Something(string what)
    {
        await using var page = await new MapPageFixture().RenderAsync();
        page.Weather.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo");
        await Assert.That(await BusyAsync(page)).IsFalse();
        Task Bar(string label) => page.Cut.InvokeAsync(() => page.Cut.FindComponent<MapControls>().FindAll("button.ctrl-btn")
            .First(b => b.TextContent.Contains(label)).ClickAsync(new()));

        switch (what)
        {
            case "Layers panel" or "Add" or "More": await Bar(what.Split(' ')[0]); break;
            case "Legend" or "Tips / Shortcuts":
                await Bar("More");
                await page.ClickAsync(what, ".ctrl-more-menu");
                // The menu has closed: it is the overlay that holds.
                await Assert.That(page.Cut.FindAll(".ctrl-more-menu")).IsEmpty();
                break;
            case "the COLREGS help": await page.Cut.InvokeAsync(page.Cut.Instance.OnShowColregsHelp); break;
            case "the anchor panel":
                await page.ReceiveAsync("vessels.self", ("navigation.position", """{"latitude":47,"longitude":8}"""));
                await page.ClickAsync("Drop anchor (A)"); break;
            default:
                await page.OpenContextMenuAsync();
                if (what != "the context menu") await page.ClickAsync(what, ".map-context-menu");
                break;
        }

        await Assert.That(await BusyAsync(page)).IsTrue();
    }

    [Test]
    public async Task The_Add_Menu_Closes_On_A_Map_Too_Small_For_Its_Button()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.Cut.InvokeAsync(() => page.Cut.FindComponent<MapControls>().FindAll("button.ctrl-btn")
            .First(b => b.TextContent.Contains("Add")).ClickAsync(new()));

        await page.Cut.InvokeAsync(() => page.Cut.FindComponent<HoldsChart>().Instance.OnShown(false));

        await Assert.That(await BusyAsync(page)).IsFalse();
        // Nor a backdrop that would take the next tap on the chart.
        await Assert.That(page.Cut.FindAll(".ctrl-more-menu, .menu-backdrop")).IsEmpty();
    }

    [Test]
    public async Task It_Hears_When_The_Helm_Is_Done()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.OpenContextMenuAsync();
        await page.Cut.InvokeAsync(() => page.Cut.Instance.OnDismissContextMenu());
        await Assert.That(await BusyAsync(page)).IsFalse();
    }

    [Test]
    [Arguments("hints.welcome.v1.dismissed")]
    [Arguments("hints.mapLongPress.v1.dismissed")]
    public async Task A_First_Visits_Card_Holds_The_Chart(string unread)
    {
        await using var page = new MapPageFixture();
        page.Storage.Values.Remove(unread);
        await page.RenderAsync();
        await page.Until(() => page.Cut.FindAll(".welcome-card, .touch-coachmark").Count == 1);
        await Assert.That(await BusyAsync(page)).IsTrue();
    }

    [Test]
    public async Task What_The_Layout_Has_Open_Holds_The_Chart_Until_The_Page_Leaves()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        // As the alarm log, the navigation, the search and a question do.
        await page.Cut.InvokeAsync(page.Hold.Hold);
        await Assert.That(await BusyAsync(page)).IsTrue();
        await page.Cut.InvokeAsync(page.Hold.Release);
        await Assert.That(await BusyAsync(page)).IsFalse();

        await page.OpenContextMenuAsync();
        await page.LeaveAsync();
        await Assert.That(page.Hold.IsHeld).IsFalse();
    }

    [Test]
    public async Task A_Follow_That_Came_Back_Shows_On_The_Button_And_Is_Kept()
    {
        await using var page = new MapPageFixture();
        page.Settings.FollowBoat = false;
        await page.RenderAsync();
        await page.Cut.InvokeAsync(() => page.Cut.Instance.SetFollowWaiting(true));
        await Assert.That(page.Cut.FindAll(".ctrl-btn-waiting").Count).IsEqualTo(1);

        await page.Cut.InvokeAsync(() => page.Cut.Instance.SetFollowWaiting(false));
        await page.Cut.InvokeAsync(() => page.Cut.Instance.SetFollowFromMap(true));

        await Assert.That(page.Cut.FindAll(".ctrl-btn-waiting")).IsEmpty();
        await Assert.That(page.Cut.Find("button.ctrl-btn[title='Follow boat (F)']").TextContent).Contains("Follow");
        await Assert.That(page.Settings.FollowBoat).IsTrue();
    }

    [Test]
    public async Task A_Look_At_A_Waypoint_Ends_A_Follow_That_Was_To_Come_Back()
    {
        await using var page = new MapPageFixture();
        page.Settings.FollowBoat = false;
        page.Waypoints.Waypoints.Add(new() { Id = "w1", Name = "Buoy", Latitude = 47, Longitude = 8 });
        await page.RenderAsync();
        await page.ClickInLayersAsync("Waypoints", "Buoy", "Center the map on this waypoint");

        await Assert.That(page.Calls[nameof(ViewLayer.LetGoOfBoat)]).IsEqualTo(1);
    }
}
