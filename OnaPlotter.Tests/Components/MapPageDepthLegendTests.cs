using Bunit;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Models;

namespace OnaPlotter.Tests.Components;

/// <summary>The legend of the depth shades on the Map page: it follows the
/// chart's colours and charts without a click of the helm.</summary>
public class MapPageDepthLegendTests
{
    private static async Task<MapPageFixture> WithAnElectronicChartAsync()
    {
        var page = new MapPageFixture();
        page.Charts.Add(new SignalkChart
        {
            Identifier = "enc", Name = "ENC", Type = "S-57", Format = "pbf", Url = "https://tile.example/{z}/{x}/{y}",
        });
        await page.RenderAsync();
        await page.ToggleLayerAsync("Charts", "ENC", true);
        await page.Until(() => page.Cut.FindAll(".depth-swatch").Count > 0);
        return page;
    }

    private static string DeepSwatch(MapPageFixture page) =>
        page.Cut.FindAll(".chart-depth-legend .depth-swatch")[4].GetAttribute("style")!;

    [Test]
    public async Task It_Takes_The_Colours_Of_A_Theme_The_System_Switched_To()
    {
        await using var page = await WithAnElectronicChartAsync();
        string dark = await page.Cut.InvokeAsync(() => DeepSwatch(page));

        page.Bridge.LightTheme = true;
        await page.Cut.InvokeAsync(page.Theme.Announce);

        await page.Until(() => DeepSwatch(page) != dark);
    }

    [Test]
    public async Task The_Map_Legend_Drops_It_Once_The_Last_Electronic_Chart_Is_Gone()
    {
        await using var page = await WithAnElectronicChartAsync();
        await page.ClickElementAsync(".ctrl-btn[title^='More']");
        await page.ClickElementAsync(".ctrl-more-item:has(span:contains('Legend'))");
        await page.Until(() => page.Cut.FindAll(".legend-s57").Count == 1);

        // As a chart list without it does: the chart goes in a later frame.
        await page.Cut.InvokeAsync(() => page.Layers.Charts.RemoveChartLayer("enc"));

        await page.Until(() =>
        {
            if (page.Bridge.FrameRequested) page.Bridge.Frame();
            return page.Cut.FindAll(".legend-s57").Count == 0;
        });
    }

    [Test]
    public async Task What_An_Electronic_Chart_Lacks_Is_Said_On_The_Chart()
    {
        await using var page = await new MapPageFixture().RenderAsync();

        await page.Cut.InvokeAsync(() => page.Cut.Instance.OnChartNotice(new(ChartNoticeKind.PartsMissing)));
        await Assert.That(page.Cut.Find(".chart-notice-chip").TextContent).Contains("Parts missing");

        await page.Cut.InvokeAsync(() => page.Cut.Instance.OnChartNotice(ChartNotice.None));
        await Assert.That(page.Cut.FindAll(".chart-notice-chip")).IsEmpty();
    }
}
