using Bunit;
using OnaPlotter.Components.Weather;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins the Dashboard's route forecast table: one row per upcoming
/// waypoint with its ETA, wind, gust band and waves, the slow-boat and
/// beyond-forecast forms, and the footnote.
/// </summary>
public class RouteForecastTableTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    private static IRenderedComponent<RouteForecastTable> Render(BunitContext ctx, params RouteLegForecast[] legs) =>
        ctx.Render<RouteForecastTable>(p => p
            .Add(x => x.Legs, legs)
            .Add(x => x.NowUtc, Now)
            .Add(x => x.Zone, TimeZoneInfo.Utc));

    [Test]
    public async Task Rows_WaypointEtaWindGustWaves()
    {
        using var ctx = new BunitContext();
        var point = new WeatherPoint(Now.AddHours(2), WindSpeedMs: 7.2, WindDirectionRad: Math.PI, GustMs: 18.0, WaveHeightM: 1.2, WavePeriodS: 7);

        var cut = Render(ctx, new RouteLegForecast(2, 54, 11, Now.AddMinutes(138), point, false, ""));

        var cells = cut.FindAll(".wx-row [role=cell]").Select(c => c.TextContent.Trim()).ToList();
        await Assert.That(cells[0]).IsEqualTo("WP 3");
        await Assert.That(cells[1]).IsEqualTo("14:18");
        await Assert.That(cut.Find(".wx-wind .wx-kn").TextContent).IsEqualTo("14");
        // Wind from the south (pi rad): the arrow points north.
        await Assert.That(cut.Find(".wx-wind svg.wx-arrow polygon").GetAttribute("transform")).IsEqualTo("rotate(180)");
        await Assert.That(cells[3]).IsEqualTo("g35");
        await Assert.That(cells[4]).IsEqualTo("1.2 m 7 s");
        await Assert.That(cut.Find(".wx-gust").ClassList.Contains("wx-strong")).IsTrue();
        await Assert.That(cut.Find(".wx-footer").TextContent).IsEqualTo("ETA at current SOG");
    }

    [Test]
    public async Task GustEqualToTheMean_EmptyGustCell()
    {
        // 35 kn mean with a 35 kn gust: an empty cell with no severity class.
        using var ctx = new BunitContext();
        var point = new WeatherPoint(Now.AddHours(2), WindSpeedMs: 18.0, WindDirectionRad: Math.PI, GustMs: 18.0);

        var cut = Render(ctx, new RouteLegForecast(2, 54, 11, Now.AddMinutes(138), point, false, ""));

        var cell = cut.Find(".wx-gust");
        await Assert.That(cell.TextContent.Trim()).IsEqualTo("");
        await Assert.That(cell.ClassList.Contains("wx-strong")).IsFalse();
        await Assert.That(cell.ClassList.Contains("wx-gale")).IsFalse();
    }

    [Test]
    public async Task NoEta_AndBeyondTheForecast()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx,
            new RouteLegForecast(1, 54, 11, null, new WeatherPoint(Now, WindSpeedMs: 5), false, ""),
            new RouteLegForecast(5, 55, 11, Now.AddHours(80), null, true, ""));

        var rows = cut.FindAll(".wx-row");
        await Assert.That(rows[0].QuerySelector(".route-wx-eta")!.TextContent).IsEqualTo("ETA --");
        // No direction in the record: the speed alone.
        await Assert.That(rows[0].QuerySelector(".wx-arrow")).IsNull();
        await Assert.That(rows[0].QuerySelector(".wx-kn")!.TextContent).IsEqualTo("10");
        await Assert.That(rows[1].QuerySelector(".wx-wind")!.TextContent).IsEqualTo("beyond forecast");
    }

    [Test]
    public async Task NoLegsYet_SaysSo()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx);

        await Assert.That(cut.Find(".wx-message").TextContent).Contains("Waiting for the route forecast");
        await Assert.That(cut.FindAll(".wx-row").Count).IsEqualTo(0);
    }

    [Test]
    public async Task Offline_TheFooterSaysFromWhenTheForecastIs()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, new RouteLegForecast(1, 54, 11, Now, new WeatherPoint(Now), false, ""));

        cut.Render(p => p.Add(x => x.OfflineSinceFetchUtc, Now.AddMinutes(-90)));

        await Assert.That(cut.Find(".wx-footer").TextContent)
            .IsEqualTo("ETA at current SOG · Offline, forecast from 10:30");
    }

    [Test]
    public async Task InImperialUnits_TheWindItsHeadAndTheWavesAre()
    {
        using var ctx = new BunitContext();
        ctx.ShowIn(UnitSystem.ImperialUs);
        var point = new WeatherPoint(Now.AddHours(2), WindSpeedMs: 7.2, WaveHeightM: 1.2);
        var cut = Render(ctx, new RouteLegForecast(2, 54, 11, Now.AddMinutes(138), point, false, ""));
        await Assert.That(cut.Find(".wx-head").TextContent).Contains("Wind mph");
        await Assert.That(cut.Find(".wx-kn").TextContent).IsEqualTo("16");
        await Assert.That(cut.Find(".wx-row .wx-waves").TextContent).IsEqualTo("3.9 ft");
    }
}
