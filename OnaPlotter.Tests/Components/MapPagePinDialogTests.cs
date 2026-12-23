using Bunit;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests.Components;

/// <summary>The dialog for a new waypoint or note, from the chart's context
/// menu to the server.</summary>
public class MapPagePinDialogTests
{
    private const string Dialog = ".waypoint-dialog";

    [Test]
    public async Task A_Waypoint_Is_Saved_As_Entered_Where_The_Chart_Was_Pressed()
    {
        await using var page = await new MapPageFixture(MapEngineKind.Leaflet).RenderAsync();
        NewWaypoint? saved = null;
        page.Waypoints.CreateHook = wp =>
        {
            saved = wp;
            return ResourceWriteResult<SignalkWaypoint>.Stored(new() { Id = wp.Id, Name = wp.Name, Latitude = wp.Latitude, Longitude = wp.Longitude });
        };
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Create Waypoint");

        await page.Cut.Find("[aria-label='Waypoint name']").InputAsync(new() { Value = "Hanko" });
        await page.Cut.Find("[aria-label='Waypoint description']").InputAsync(new() { Value = "Fuel berth" });
        await page.ClickAsync("Save", Dialog);

        await Assert.That(saved).IsEqualTo(new NewWaypoint(saved!.Id, "Hanko", 47, 8, "Fuel berth"));
        await Assert.That(page.Cut.FindAll(Dialog)).IsEmpty();
    }

    [Test]
    public async Task A_Refused_Save_Keeps_The_Dialog_And_Cancel_Closes_It()
    {
        await using var page = await new MapPageFixture(MapEngineKind.Leaflet).RenderAsync();
        page.Waypoints.CreateHook = _ => ResourceWriteResult<SignalkWaypoint>.Refused("read only");
        await page.OpenContextMenuAsync();
        await page.ClickAsync("Create Waypoint");
        await page.Cut.Find("[aria-label='Waypoint name']").InputAsync(new() { Value = "Hanko" });

        await page.ClickAsync("Save", Dialog);
        await Assert.That(page.Cut.Find("[aria-label='Waypoint name']").GetAttribute("value")).IsEqualTo("Hanko");
        await Assert.That(page.Toasts.Active.Single().Level).IsEqualTo(ToastLevel.Error);

        await page.ClickAsync("Cancel", Dialog);
        await Assert.That(page.Cut.FindAll(Dialog)).IsEmpty();
    }

    [Test]
    public async Task A_Note_Asks_For_A_Title()
    {
        await using var page = await new MapPageFixture(MapEngineKind.Leaflet).RenderAsync();
        await page.OpenContextMenuAsync();

        await page.ClickAsync("Add Note");

        await Assert.That(page.Cut.Find($"{Dialog} .hud-label").TextContent).IsEqualTo("Add Note");
        await Assert.That(page.Cut.FindAll("[aria-label='Note title'], [aria-label='Note description']")).Count().IsEqualTo(2);
    }
}
