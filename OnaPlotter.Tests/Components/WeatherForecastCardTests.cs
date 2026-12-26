using Bunit;
using OnaPlotter.Components.Weather;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins the forecast table markup: the columns follow the view, gust
/// bands carry their class, the wind arrow (<see cref="WindArrow"/>) turns
/// with the direction beside the speed and the compact (HUD) form drops
/// title and footer.
/// </summary>
public class WeatherForecastCardTests
{
    private static WeatherForecastRow Row(string time = "12:00", string gustClass = "", string waves = "", string precip = "") =>
        new(time, "14", 230, "g20", gustClass, "1013", waves, precip);

    private static WeatherForecastView View(
        WeatherCardState state = WeatherCardState.Ok, bool waves = false, bool precip = false,
        string? message = null, params WeatherForecastRow[] rows) =>
        new("Forecast at the boat", state, rows, waves, precip, null, message, "OpenMeteo · 12:00", UnitSystem.NauticalMetric);

    [Test]
    public async Task Rows_RenderWithTheFourBaseColumns()
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<WeatherForecastCard>(p => p.Add(x => x.View, View(rows: [Row(), Row("15:00")])));

        await Assert.That(cut.FindAll(".wx-row").Count).IsEqualTo(2);
        await Assert.That(cut.FindAll(".wx-head [role=columnheader]").Count).IsEqualTo(4);
        await Assert.That(cut.Find(".wx-table").ClassList.Contains("wx-cols-4")).IsTrue();
        await Assert.That(cut.Find(".wx-row .wx-time").TextContent).IsEqualTo("12:00");
        await Assert.That(cut.Find(".wx-row .wx-wind .wx-kn").TextContent).IsEqualTo("14");
        await Assert.That(cut.Find(".wx-row .wx-wind svg.wx-arrow polygon").GetAttribute("transform")).IsEqualTo("rotate(230)");
        await Assert.That(cut.Find(".wx-card-title").TextContent).IsEqualTo("Forecast at the boat");
        await Assert.That(cut.Find(".wx-footer").TextContent).IsEqualTo("OpenMeteo · 12:00");
    }

    [Test]
    public async Task NoWindDirection_TheSpeedWithoutAnArrow()
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<WeatherForecastCard>(p => p.Add(x => x.View,
            View(rows: [Row() with { WindFromDeg = null }])));

        await Assert.That(cut.FindAll(".wx-arrow").Count).IsEqualTo(0);
        await Assert.That(cut.Find(".wx-row .wx-wind .wx-kn").TextContent).IsEqualTo("14");
    }

    [Test]
    public async Task WavesAndRainColumns_OnlyWhenTheViewSaysSo()
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<WeatherForecastCard>(p => p.Add(x => x.View,
            View(waves: true, precip: true, rows: [Row(waves: "1.2 m 7 s", precip: "0.4 mm")])));

        await Assert.That(cut.FindAll(".wx-head [role=columnheader]").Count).IsEqualTo(6);
        await Assert.That(cut.Find(".wx-table").ClassList.Contains("wx-cols-6")).IsTrue();
        await Assert.That(cut.Find(".wx-waves").TextContent).IsEqualTo("1.2 m 7 s");
        await Assert.That(cut.Find(".wx-precip").TextContent).IsEqualTo("0.4 mm");
    }

    [Test]
    public async Task GustBand_CarriesItsClass()
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<WeatherForecastCard>(p => p.Add(x => x.View, View(rows: [Row(gustClass: "wx-gale")])));

        await Assert.That(cut.Find(".wx-gust").ClassList.Contains("wx-gale")).IsTrue();
    }

    [Test]
    public async Task NoRows_ShowsTheMessageOnly()
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<WeatherForecastCard>(p => p.Add(x => x.View,
            View(WeatherCardState.Loading, message: "Loading forecast…")));

        await Assert.That(cut.Find(".wx-message").TextContent).IsEqualTo("Loading forecast…");
        await Assert.That(cut.FindAll(".wx-table").Count).IsEqualTo(0);
        await Assert.That(cut.Find(".wx-card").GetAttribute("data-state")).IsEqualTo("Loading");
    }

    [Test]
    public async Task Compact_DropsTitleAndFooter()
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<WeatherForecastCard>(p => p
            .Add(x => x.View, View(rows: [Row()]))
            .Add(x => x.Compact, true));

        await Assert.That(cut.FindAll(".wx-card-title").Count).IsEqualTo(0);
        await Assert.That(cut.FindAll(".wx-footer").Count).IsEqualTo(0);
        await Assert.That(cut.Find(".wx-card").ClassList.Contains("wx-card-compact")).IsTrue();
    }
}
