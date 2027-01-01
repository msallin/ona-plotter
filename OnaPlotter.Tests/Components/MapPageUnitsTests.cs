using System.Text.Json;
using Bunit;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The helm changes the units while the Map page is open.</summary>
public class MapPageUnitsTests
{
    private static MapPageFixture Page()
    {
        var page = new MapPageFixture();
        var route = JsonSerializer.Deserialize<SignalkRoute>("""
            {"name":"Coast","feature":{"type":"Feature","properties":{},
             "geometry":{"type":"LineString","coordinates":[[8.0,47.0],[8.0,47.1]]}}}
            """)!;
        route.Id = "x1";
        page.Routes.Routes.Add(route);
        page.Regions.Regions.Add(new() { Id = "x1", Name = "Reef", OuterRings = [[[47, 8], [47, 8.1], [47.1, 8.1], [47, 8]]] });
        return page;
    }

    [Test]
    [Arguments("route", "2 WP / 6.00 nm", "2 WP / 6.91 mi")]
    [Arguments("region", "3 vertices / 42.16 km²", "3 vertices / 16.28 mi²")]
    public async Task An_Open_Edit_Tells_Its_Size_In_The_New_Units(string edit, string before, string after)
    {
        await using var page = await Page().RenderAsync();
        await page.Cut.InvokeAsync(() => edit == "route" ? page.Cut.Instance.EditRouteById("x1") : page.Cut.Instance.EditRegion("x1"));
        string Size() => page.Cut.Find(".route-edit-stats").TextContent;
        await Assert.That(Size()).IsEqualTo(before);

        await page.Cut.InvokeAsync(() => page.Units.Set(UnitSystem.ImperialUs));

        await Assert.That(Size()).IsEqualTo(after);
    }

    [Test]
    public async Task Units_Changed_While_The_Engine_Starts_Are_On_The_Chart_It_Opens()
    {
        var engine = new TaskCompletionSource();
        await using var page = Page();
        page.EngineGate = engine.Task;
        await page.OpenAsync();

        await page.Cut.InvokeAsync(() => page.Units.Set(UnitSystem.Metric));
        engine.SetResult();
        await page.ReadyAsync();

        await Assert.That(page.LastCall("SetUnits")!.Single()).IsEqualTo(UnitSystem.Metric);
    }
}
