using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Engine.Layers;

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
        // What the last render told.
        await page.Cut.InvokeAsync(() => { });
        return (bool)page.LastCall(nameof(ViewLayer.SetHelmBusy))![0]!;
    }

    [Test]
    [Arguments("menu")]
    [Arguments("dialog")]
    [Arguments("Layers panel")]
    [Arguments("Add")]
    [Arguments("More")]
    [Arguments("measure")]
    [Arguments("route")]
    public async Task The_Chart_Hears_While_The_Helm_Is_At_Something(string what)
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await Assert.That(await BusyAsync(page)).IsFalse();

        await page.OpenContextMenuAsync();
        switch (what)
        {
            case "menu": break;
            case "dialog": await page.ClickAsync("Create Waypoint", ".map-context-menu"); break;
            case "measure": await page.ClickAsync("Measure from here", ".map-context-menu"); break;
            case "route": await page.ClickAsync("Add Route", ".map-context-menu"); break;
            default:
                await page.Cut.InvokeAsync(() => page.Cut.Instance.OnDismissContextMenu());
                await Assert.That(await BusyAsync(page)).IsFalse();
                if (what == "Layers panel") await page.ClickAsync(what);
                else await page.Cut.InvokeAsync(() => page.Cut.FindComponent<MapControls>().FindAll("button.ctrl-btn")
                    .First(b => b.TextContent.Contains(what)).ClickAsync(new()));
                break;
        }

        await Assert.That(await BusyAsync(page)).IsTrue();
        if (what != "menu") return;
        await page.Cut.InvokeAsync(() => page.Cut.Instance.OnDismissContextMenu());
        await Assert.That(await BusyAsync(page)).IsFalse();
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
        int before = page.Calls[nameof(ViewLayer.SetFollow)];

        await page.ClickInLayersAsync("Waypoints", "Buoy", "Center the map on this waypoint");

        await Assert.That(page.Calls[nameof(ViewLayer.SetFollow)]).IsEqualTo(before + 1);
        await Assert.That((bool)page.LastCall(nameof(ViewLayer.SetFollow))![0]!).IsFalse();
    }
}
