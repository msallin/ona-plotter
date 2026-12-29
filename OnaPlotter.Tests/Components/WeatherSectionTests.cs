using Bunit;
using OnaPlotter.Components.Map.Layers;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for WeatherSection: the "Rain radar" (RainViewer)
/// toggle with its attached opacity slider. Tests
/// pin:
///   - opacity slider only appears when the radar checkbox is on
///     (a slider for an inactive overlay reads as broken)
///   - the slider's preview vs commit split (drag fires preview,
///     release fires commit)
///   - parse + clamp on the slider input value
///   - slider value attribute matches the parameter
/// </summary>
public class WeatherSectionTests
{
    private static IRenderedComponent<WeatherSection> RenderExpanded(
        Bunit.BunitContext ctx,
        bool weatherVisible = false,
        int opacityPercent = 50,
        string? status = null,
        Action<int>? onPreview = null,
        Action<int>? onCommit = null)
    {
        var cut = ctx.Render<WeatherSection>(p =>
        {
            p.Add(x => x.WeatherVisible, weatherVisible);
            p.Add(x => x.WeatherOpacityPercent, opacityPercent);
            p.Add(x => x.WeatherStatus, status);
            if (onPreview is not null)
                p.Add(x => x.OnWeatherOpacityPreview, onPreview);
            if (onCommit is not null)
                p.Add(x => x.OnWeatherOpacityCommit, onCommit);
        });
        cut.Find(".section-toggle").Click();
        return cut;
    }

    [Test]
    [Arguments(false, 0)]
    [Arguments(true, 1)]
    public async Task OpacityRow_IsThereOnlyWithTheWeather(bool visible, int rows)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderExpanded(ctx, weatherVisible: visible);
        await Assert.That(cut.FindAll(".weather-opacity-row").Count).IsEqualTo(rows);
    }

    [Test]
    public async Task OpacitySlider_InitialValue_MatchesParameter()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderExpanded(ctx, weatherVisible: true, opacityPercent: 35);
        var input = cut.Find(".slider-row-input");
        await Assert.That(input.GetAttribute("value")).IsEqualTo("35");
    }

    [Test]
    public async Task OpacitySlider_ShowsPercentLabel()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderExpanded(ctx, weatherVisible: true, opacityPercent: 70);
        await Assert.That(cut.Find(".slider-row-value").TextContent).IsEqualTo("70%");
    }

    [Test]
    [Arguments(null, 0)]
    [Arguments("Rain at 14:20", 1)]
    public async Task TheRadarRow_SaysOfWhenTheRainIs(string? status, int lines)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderExpanded(ctx, weatherVisible: status is not null, status: status);
        var said = cut.FindAll(".weather-status");
        await Assert.That(said.Count).IsEqualTo(lines);
        if (lines == 1) await Assert.That(said[0].TextContent).IsEqualTo(status);
    }

    // === preview vs commit split ===

    [Test]
    public async Task OnInput_FiresPreview_NotCommit()
    {
        using var ctx = new Bunit.BunitContext();
        int previewCalls = 0, commitCalls = 0;
        int previewLast = -1;
        var cut = RenderExpanded(ctx, weatherVisible: true,
            onPreview: v => { previewCalls++; previewLast = v; },
            onCommit: _ => commitCalls++);

        cut.Find(".slider-row-input").Input("65");

        await Assert.That(previewCalls).IsEqualTo(1);
        await Assert.That(previewLast).IsEqualTo(65);
        await Assert.That(commitCalls).IsEqualTo(0);
    }

    [Test]
    public async Task OnChange_FiresCommit_NotPreview()
    {
        using var ctx = new Bunit.BunitContext();
        int previewCalls = 0, commitCalls = 0;
        int commitLast = -1;
        var cut = RenderExpanded(ctx, weatherVisible: true,
            onPreview: _ => previewCalls++,
            onCommit: v => { commitCalls++; commitLast = v; });

        cut.Find(".slider-row-input").Change("80");

        await Assert.That(commitCalls).IsEqualTo(1);
        await Assert.That(commitLast).IsEqualTo(80);
        await Assert.That(previewCalls).IsEqualTo(0);
    }

    // === clamp + parse ===

    [Test]
    [Arguments("0", 5)]
    [Arguments("200", 95)]
    [Arguments("42", 42)]
    public async Task OnInput_PreviewsTheClampedPercent(string input, int percent)
    {
        using var ctx = new Bunit.BunitContext();
        int got = -1;
        var cut = RenderExpanded(ctx, weatherVisible: true,
            onPreview: v => got = v);
        cut.Find(".slider-row-input").Input(input);
        await Assert.That(got).IsEqualTo(percent);
    }

    [Test]
    [Arguments("banana")]
    [Arguments("")]
    public async Task OnInput_NoNumber_NoCallback(string input)
    {
        using var ctx = new Bunit.BunitContext();
        int previewCalls = 0;
        var cut = RenderExpanded(ctx, weatherVisible: true,
            onPreview: _ => previewCalls++);
        cut.Find(".slider-row-input").Input(input);
        await Assert.That(previewCalls).IsEqualTo(0);
    }
}
