using System.Reflection;
using Bunit;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>A tick in the Layers panel reaches its own setting, and no other:
/// through the panel, its section and the Map page.</summary>
public class MapPageLayersPanelTests
{
    private static readonly PropertyInfo[] Switches =
        [.. typeof(FakeSettings).GetProperties().Where(p => p.PropertyType == typeof(bool))];

    private static Dictionary<string, bool> Read(FakeSettings settings) =>
        Switches.ToDictionary(p => p.Name, p => (bool)p.GetValue(settings)!);

    // Flips every row, one after another.
    private static async Task FlipAsync(string section, params (string Row, string Setting)[] rows)
    {
        await using var page = await new MapPageFixture().RenderAsync();
        foreach (var (row, setting) in rows)
        {
            var expected = Read(page.Settings);
            expected[setting] = !expected[setting];

            await page.ToggleLayerAsync(section, row, expected[setting]);

            await Assert.That(Read(page.Settings)).IsEquivalentTo(expected).Because(row);
        }
    }

    [Test]
    public Task Own_Ship() => FlipAsync("Own ship",
        ("Show ship lines", nameof(FakeSettings.ShipLinesVisible)),
        ("Show laylines", nameof(FakeSettings.LaylinesVisible)),
        ("Ship track", nameof(FakeSettings.ServerTrackVisible)),
        // Shown while the track is.
        ("Within current view", nameof(FakeSettings.ServerTrackWithinBounds)));

    // On a boat that sends nothing new, too.
    [Test]
    public async Task Laylines_Are_Drawn_And_Taken_Off_With_Their_Row()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.ToggleLayerAsync("Own ship", "Show laylines", false);
        await page.ReceiveAsync("vessels.self",
            ("navigation.position", """{"latitude":48,"longitude":7.85}"""),
            ("environment.wind.directionTrue", "0.5"));
        await page.Until(() => Frame(page).Pos is not null);
        await Assert.That(Frame(page).Laylines).IsNull();

        await page.ToggleLayerAsync("Own ship", "Show laylines", true);
        page.PassDataTick();
        await page.Until(() => Frame(page).Laylines is not null);

        await page.ToggleLayerAsync("Own ship", "Show laylines", false);
        page.PassDataTick();
        await page.Until(() => Frame(page).Laylines is null);
    }

    private static FramePayload Frame(MapPageFixture page) =>
        (FramePayload?)page.LastCall("ApplyFrame")?[0] ?? default;

    [Test]
    public async Task The_Chart_Theme_Reaches_Its_Setting_And_The_Chart()
    {
        await using var page = new MapPageFixture();
        page.ChartsHook = () => Task.FromResult<List<SignalkChart>>([.. BuiltInCharts.All]);
        await page.RenderAsync();
        await page.ClickAsync("Layers panel");
        await page.Until(() => page.Cut.FindAll(".section-toggle").Any(h => h.ChildNodes.Any(n => n.TextContent.Trim() == "Charts")));
        await page.Cut.InvokeAsync(() => page.Cut.FindAll(".section-toggle")
            .Single(h => h.ChildNodes.Any(n => n.TextContent.Trim() == "Charts")).ClickAsync(new()));

        await page.Cut.InvokeAsync(() => page.Cut.FindAll("[role=radiogroup][aria-label='Chart theme'] [role=radio]")
            .Single(c => c.TextContent == "Dark").ClickAsync(new()));
        await page.Cut.InvokeAsync(page.Settings.InvokeOnSettingsChanged);

        await Assert.That(page.Settings.ChartTheme).IsEqualTo(ChartThemeChoice.Dark);
        await Assert.That(page.LastCall("SetChartTheme")!).IsEquivalentTo(new object?[] { ChartThemeChoice.Dark });
    }

    [Test]
    public Task Huds() => FlipAsync("HUDs",
        ("Default cards", nameof(FakeSettings.ShowDefaultHud)),
        ("Autopilot card", nameof(FakeSettings.ShowAutopilotHud)),
        ("Radar card", nameof(FakeSettings.ShowRadarHud)),
        ("Weather card", nameof(FakeSettings.ShowWeatherHud)),
        ("Big screen mode", nameof(FakeSettings.BigType)),
        ("Expand all HUDs", nameof(FakeSettings.ExpandAllHud)));

    [Test]
    public Task Marine_Services() => FlipAsync("Marine services",
        ("Fuel", nameof(FakeSettings.MarinePoiFuelEnabled)),
        ("Marina", nameof(FakeSettings.MarinePoiMarinaEnabled)),
        ("Harbour", nameof(FakeSettings.MarinePoiHarbourEnabled)),
        ("Mooring", nameof(FakeSettings.MarinePoiMooringEnabled)),
        ("Slipway", nameof(FakeSettings.MarinePoiSlipwayEnabled)),
        ("Pier / jetty", nameof(FakeSettings.MarinePoiPierEnabled)),
        ("Chandlery", nameof(FakeSettings.MarinePoiChandleryEnabled)),
        ("Drinking water", nameof(FakeSettings.MarinePoiDrinkingWaterEnabled)),
        ("Pump-out", nameof(FakeSettings.MarinePoiPumpOutEnabled)));

    [Test]
    public Task Misc() => FlipAsync("Misc",
        ("AtoNs (AIS)", nameof(FakeSettings.AtonsVisible)),
        ("AIS labels", nameof(FakeSettings.AisLabelsVisible)));

    [Test]
    public Task Weather() => FlipAsync("Weather",
        ("Wind forecast", nameof(FakeSettings.WindForecastVisible)),
        ("Forecast on route waypoints", nameof(FakeSettings.RouteForecastLabels)));

    [Test]
    public async Task The_Choices_Of_The_Ship_Track()
    {
        await using var page = await new MapPageFixture().RenderAsync();
        await page.ToggleLayerAsync("Own ship", "Ship track", true);

        await page.Cut.Find("select[aria-label='Ship track duration']").ChangeAsync(new() { Value = "3d" });
        await page.Cut.Find("select[aria-label='Ship track sampling resolution']").ChangeAsync(new() { Value = "5m" });

        await Assert.That((page.Settings.ServerTrackDuration, page.Settings.ServerTrackResolution)).IsEqualTo(("3d", "5m"));
    }
}
