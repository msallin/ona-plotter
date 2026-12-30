using Bunit;
using OnaPlotter.Components.Map.Layers;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for WeatherSection: the "Rain radar" (RainViewer)
/// toggle with its status and its opacity slider, which is there only while
/// the radar is on.
/// </summary>
public class WeatherSectionTests
{
    private static IRenderedComponent<WeatherSection> RenderExpanded(
        Bunit.BunitContext ctx,
        bool radarVisible = false,
        int opacityPercent = 50,
        string? status = null,
        Action<int>? onPreview = null,
        Action<int>? onCommit = null)
    {
        var cut = ctx.Render<WeatherSection>(p =>
        {
            p.Add(x => x.RainRadarVisible, radarVisible);
            p.Add(x => x.RainRadarOpacityPercent, opacityPercent);
            p.Add(x => x.RainRadarStatus, status);
            if (onPreview is not null)
                p.Add(x => x.OnRainRadarOpacityPreview, onPreview);
            if (onCommit is not null)
                p.Add(x => x.OnRainRadarOpacityCommit, onCommit);
        });
        cut.Find(".section-toggle").Click();
        return cut;
    }

    [Test]
    [Arguments(false, 0)]
    [Arguments(true, 1)]
    public async Task OpacityRow_IsThereOnlyWithTheRadar(bool visible, int rows)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderExpanded(ctx, radarVisible: visible);
        await Assert.That(cut.FindAll(".rain-radar-opacity-row").Count).IsEqualTo(rows);
    }

    [Test]
    [Arguments(null, 0)]
    [Arguments("Rain at 14:20", 1)]
    public async Task TheRadarRow_SaysOfWhenTheRainIs(string? status, int lines)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderExpanded(ctx, radarVisible: status is not null, status: status);
        var said = cut.FindAll(".rain-radar-status");
        await Assert.That(said.Count).IsEqualTo(lines);
        if (lines == 1) await Assert.That(said[0].TextContent).IsEqualTo(status);
    }

    [Test]
    public async Task TheOpacitySlider_ShowsThePercent_PreviewsAndCommits()
    {
        using var ctx = new Bunit.BunitContext();
        List<int> previews = [], commits = [];
        var cut = RenderExpanded(ctx, radarVisible: true, opacityPercent: 35,
            onPreview: previews.Add, onCommit: commits.Add);
        await Assert.That(cut.Find(".slider-row-value").TextContent).IsEqualTo("35%");

        cut.Find(".slider-row-input").Input("65");
        cut.Find(".slider-row-input").Change("80");

        await Assert.That(previews).IsEquivalentTo([65]);
        await Assert.That(commits).IsEquivalentTo([80]);
    }
}
