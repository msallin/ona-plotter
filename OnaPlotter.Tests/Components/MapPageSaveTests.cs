using System.Text.Json;
using Bunit;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// What the Map page tells the helm of a save that did not go through, and
/// that the edit stays open for the next one. What each save sends is in
/// RouteEditTests and RegionEditTests.
/// </summary>
public class MapPageSaveTests
{
    private const string Bar = ".route-edit-bar";
    private const string LostCopy =
        "The copy 'Night run' got no answer and may not have been saved: look for it in Layers";

    private static List<string> Messages(MapPageFixture page) => [.. page.Toasts.Active.Select(t => t.Message)];

    private static Task NameAsync(MapPageFixture page, string name) =>
        page.Cut.Find($"{Bar} .route-name-input").InputAsync(new() { Value = name });

    /// <summary>The page with a route open for editing, on a server that
    /// answers the first copy with nothing. <paramref name="copies"/> gets
    /// the id of every copy sent.</summary>
    private static async Task<MapPageFixture> EditingARouteAsync(List<string> copies)
    {
        var page = new MapPageFixture();
        var route = JsonSerializer.Deserialize<SignalkRoute>("""
            {"name":"Harbour run","feature":{"type":"Feature","properties":{},
             "geometry":{"type":"LineString","coordinates":[[8.0,47.0],[8.1,47.1]]}}}
            """)!;
        route.Id = "r1";
        page.Routes.Routes.Add(route);
        page.Routes.UpdateHook = _ => Task.CompletedTask;
        page.Routes.CreateHook = (id, name) =>
        {
            copies.Add(id);
            var sent = new SignalkRoute { Id = id, Name = name };
            return copies.Count == 1
                ? ResourceWriteResult<SignalkRoute>.Failed(sent, "connection reset", null)
                : ResourceWriteResult<SignalkRoute>.Stored(sent);
        };
        await page.RenderAsync();
        await page.Cut.InvokeAsync(() => page.Cut.Instance.EditRouteById("r1"));
        return page;
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Copy_Without_An_Answer_Is_Told_Of_Again_When_The_Edit_Goes_On_Without_It(bool isRouteGone)
    {
        List<string> copies = [];
        await using var page = await EditingARouteAsync(copies);
        await NameAsync(page, "Night run");
        await page.ClickAsync("Save copy", Bar);
        await Assert.That(Messages(page)).Contains(m => m.Contains("it may have been saved"));
        await Assert.That(page.Cut.FindAll(Bar)).Count().IsEqualTo(1);

        if (isRouteGone) page.Routes.Routes.Clear();
        await page.ClickAsync("Save", Bar);

        await Assert.That(Messages(page)).Contains(LostCopy);
        await Assert.That(page.Cut.FindAll(Bar)).Count().IsEqualTo(isRouteGone ? 1 : 0);
        await Assert.That(copies).Count().IsEqualTo(1);
    }

    [Test]
    public async Task Save_On_An_Unchanged_Route_Does_Not_End_The_Edit_Before_Its_Copy_Is_Stored()
    {
        List<string> copies = [];
        await using var page = await EditingARouteAsync(copies);
        await page.ClickAsync("Save copy", Bar);

        await page.ClickAsync("Save", Bar);
        await Assert.That(Messages(page)).Contains(m => m.Contains("the copy 'Harbour run (copy)' got no answer"));
        await Assert.That(page.Cut.FindAll(Bar)).Count().IsEqualTo(1);
        await page.ClickAsync("Save copy", Bar);

        await Assert.That(page.Cut.FindAll(Bar)).IsEmpty();
        await Assert.That(copies).Count().IsEqualTo(2);
        await Assert.That(copies[1]).IsEqualTo(copies[0]);
    }

    [Test]
    public async Task A_Region_That_Is_Gone_Is_Stored_As_A_New_One_By_The_Next_Save()
    {
        await using var page = new MapPageFixture();
        page.Regions.Regions.Add(new()
        {
            Id = "g1", Name = "Reef", Description = "Rocks", IsHazard = true,
            OuterRings = [[[47, 8], [47, 8.1], [47.1, 8.1], [47, 8]]],
        });
        List<NewRegion> created = [];
        page.Regions.CreateHook = region =>
        {
            created.Add(region);
            return ResourceWriteResult<SignalkRegion>.Stored(new() { Id = region.Id, Name = region.Name });
        };
        await page.RenderAsync();
        await page.ClickAsync("Layers panel");
        var regions = page.Cut.FindAll(".section-toggle").Single(h => h.TextContent.Contains("Regions"));
        if (regions.GetAttribute("aria-expanded") == "false") await regions.ClickAsync(new());
        await page.Cut.Find("button[title='Edit region']").ClickAsync(new());
        await NameAsync(page, "Reef, big");
        page.Regions.Regions.Clear();

        await page.ClickAsync("Save", Bar);
        await Assert.That(Messages(page)).Contains(m => m.EndsWith("Save again to store this outline as a new region"));
        await Assert.That(created).IsEmpty();
        await page.ClickAsync("Save", Bar);

        await Assert.That(page.Cut.FindAll(Bar)).IsEmpty();
        await Assert.That(created).Count().IsEqualTo(1);
        await Assert.That(created[0].Id).IsNotEqualTo("g1");
        await Assert.That((created[0].Name, created[0].Description, created[0].IsHazard)).IsEqualTo(("Reef, big", "Rocks", true));
    }
}
