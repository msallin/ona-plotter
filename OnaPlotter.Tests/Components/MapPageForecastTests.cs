using System.Net;
using System.Text;
using Bunit;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;

namespace OnaPlotter.Tests.Components;

/// <summary>The forecast wind on the Map page: switched in the Layers panel,
/// kept for the next visit, its time chosen in the bar over the chart.</summary>
public class MapPageForecastTests
{
    // A server whose forecast is n m/s in the nth hour from now.
    private static async Task<MapPageFixture> OpenAsync(bool on = false, WeatherAvailability availability = WeatherAvailability.Available)
    {
        var page = new MapPageFixture();
        page.Settings.WindForecastVisible = on;
        page.Weather.ApplyAvailability(availability, "OpenMeteo");
        page.Answer = request => request.RequestUri!.AbsolutePath.EndsWith("/forecasts/point", StringComparison.Ordinal)
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Hours(page), Encoding.UTF8, "application/json") })
            : null;
        return await page.RenderAsync();
    }

    private static string Hours(MapPageFixture page)
    {
        var now = page.Time.GetUtcNow();
        var from = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerHour));
        return "[" + string.Join(',', Enumerable.Range(0, 50).Select(h =>
            $$$"""{"date":"{{{from.AddHours(h):yyyy-MM-ddTHH:mm:ssZ}}}","wind":{"speedTrue":{{{h}}},"directionTrue":1}}""")) + "]";
    }

    private static IReadOnlyList<FlowSymbol> Shown(MapPageFixture page) =>
        (IReadOnlyList<FlowSymbol>?)page.Log.LastOrDefault(c => c.Function == "Set")?.Arguments[0] ?? [];

    private static (RangeScaleCover, bool) Covers(MapPageFixture page) =>
        page.LastCall("SetRangeScaleCovered") is [RangeScaleCover card, bool covered] ? (card, covered) : default;

    private static bool Bar(MapPageFixture page) => page.Cut.FindAll(".forecast-bar").Count == 1;

    [Test]
    public async Task The_Switch_Puts_The_Wind_And_Its_Time_On_The_Chart_And_Takes_Them_Off()
    {
        await using var page = await OpenAsync();
        await Assert.That(Bar(page)).IsFalse();

        await page.ToggleLayerAsync("Weather", "Wind forecast", true);
        await page.Until(() => Bar(page) && Shown(page).Count > 8);
        await Assert.That(Covers(page)).IsEqualTo((RangeScaleCover.ForecastBar, true));

        await page.Cut.InvokeAsync(() => page.Cut.Find(".forecast-bar input").Input("7"));
        await page.Until(() => Shown(page).All(s => s.SpeedMs == 7));

        await page.ToggleLayerAsync("Weather", "Wind forecast", false);
        await page.Until(() => !Bar(page));
        await Assert.That(page.Calls["Clear"]).IsEqualTo(1);
        await Assert.That(Covers(page)).IsEqualTo((RangeScaleCover.ForecastBar, false));
        await Assert.That(page.Told).IsEmpty();
    }

    [Test]
    public async Task Another_Time_Renders_The_Bar_But_Not_The_Page()
    {
        await using var page = await OpenAsync();
        await page.ToggleLayerAsync("Weather", "Wind forecast", true);
        await page.Until(() => Shown(page).Count > 8 && page.Cut.FindAll(".forecast-bar-loading").Count == 0);
        // The bar's render counts for the components around it too, so this asks
        // the open panel beside it, which renders whenever the page does.
        var panel = page.Cut.FindComponent<OnaPlotter.Components.Map.LayersPanel>();

        int renders = 0, rendersAfter = 0;
        await page.Cut.InvokeAsync(async () =>
        {
            renders = panel.RenderCount;
            await page.Cut.Find(".forecast-bar input").InputAsync("7");
            rendersAfter = panel.RenderCount;
        });

        await Assert.That(page.Cut.Find(".forecast-bar input").GetAttribute("value")).IsEqualTo("7");
        await Assert.That(rendersAfter).IsEqualTo(renders);
    }

    [Test]
    public async Task A_Visit_Starts_With_The_Wind_Of_The_Last_One()
    {
        await using var page = await OpenAsync(on: true);
        await page.Until(() => Bar(page) && Shown(page).Count > 8);
        await Assert.That(page.Cut.Find(".forecast-bar-time").TextContent).IsEqualTo("Now");
    }

    [Test]
    [Arguments(WeatherAvailability.NoProvider)]
    [Arguments(WeatherAvailability.NoWeatherApi)]
    public async Task Switched_On_Without_A_Provider_It_Names_The_Plugin(WeatherAvailability none)
    {
        await using var page = await OpenAsync(availability: none);

        await page.ToggleLayerAsync("Weather", "Wind forecast", true);

        await Assert.That(page.Told.Single()).Contains("@signalk/open-meteo-provider");
        await page.Until(() => page.Cut.FindAll(".forecast-bar-problem").Count == 1);
    }

    [Test]
    public async Task A_Chart_That_Cannot_Draw_It_Tells_The_Helm_And_The_Page_Goes_On()
    {
        await using var page = await OpenAsync();
        page.Fail("Set");

        await page.ToggleLayerAsync("Weather", "Wind forecast", true);

        await Assert.That(page.Told.Single()).Contains("Show the wind forecast");
    }

    [Test]
    public async Task A_Link_That_Goes_And_Comes_Shows_In_The_Bar()
    {
        await using var page = await OpenAsync(on: true);
        await page.Until(() => Shown(page).Count > 8 && page.Cut.FindAll(".forecast-bar-loading").Count == 0);

        await page.Cut.InvokeAsync(() =>
        {
            page.Signalk.MarkConnectionClosed();
            page.Signalk.RaiseConnectionChanged();
        });
        await page.Until(() => page.Cut.FindAll(".forecast-bar-problem").Count == 1);

        await page.Cut.InvokeAsync(() =>
        {
            page.Signalk.MarkConnectionOpened();
            page.Signalk.RaiseConnectionChanged();
        });
        await page.Until(() => page.Cut.FindAll(".forecast-bar-problem").Count == 0);
    }
}
