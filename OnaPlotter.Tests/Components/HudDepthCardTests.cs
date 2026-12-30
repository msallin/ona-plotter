using System.Globalization;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Map.Hud;
using OnaPlotter.Models;

namespace OnaPlotter.Tests.Components;

/// <summary>What the depth card shows beside the depth: its trend, the next
/// turn of the tide and the station it is predicted for. The rest is tested
/// on the whole HUD (<see cref="MapHudTests"/>).</summary>
public class HudDepthCardTests
{
    private static IRenderedComponent<HudDepthCard> Render(Bunit.BunitContext ctx, NavigationData data,
        Action<ComponentParameterCollectionBuilder<HudDepthCard>>? more = null)
    {
        ctx.Services.AddSingleton<TimeProvider>(
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow));
        return ctx.Render<HudDepthCard>(p =>
        {
            p.Add(x => x.Data, data).Add(x => x.Expanded, true);
            more?.Invoke(p);
        });
    }

    private static string InHours(double hours) =>
        TestClock.FixedUtcNow.AddHours(hours).ToString("o", CultureInfo.InvariantCulture);

    [Test]
    [Arguments(0.4, "\u2191\u20090.4m/min", false)]
    [Arguments(-0.29, "\u2193\u20090.3m/min", false)]
    [Arguments(-0.3, "\u2193\u20090.3m/min", true)]
    [Arguments(0.05, "\u2191\u20090.1m/min", false)]
    [Arguments(0.049, null, false)]
    [Arguments(double.NaN, null, false)]
    [Arguments(double.PositiveInfinity, null, false)]
    [Arguments(null, null, false)]
    public async Task TheTrend_SaysWhichWayTheBottomGoes_AndWarnsOfFastShoaling(double? perMinute, string? text, bool warns)
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("environment.depth.belowKeel", 5.0);
        var cut = Render(ctx, data, p => p.Add(x => x.TrendMetersPerMinute, perMinute));

        var trend = cut.FindAll(".depth-trend").SingleOrDefault();
        await Assert.That(trend?.TextContent.Trim()).IsEqualTo(text);
        await Assert.That(trend?.ClassList.Contains("depth-trend-warn") ?? false).IsEqualTo(warns);

        cut.Render(p => p.Add(x => x.Expanded, false));
        await Assert.That(cut.FindAll(".depth-trend")).IsEmpty();
    }

    [Test]
    [Arguments(3.0, 9.0, "HW", "1.9m")]
    [Arguments(9.0, 3.0, "LW", "0.2m")]
    [Arguments(3.0, null, "HW", "1.9m")]
    [Arguments(-1.0, 5.0, "LW", "0.2m")]
    public async Task TheTideRow_NamesTheNearerTurn(double hoursToHigh, double? hoursToLow, string turn, string height)
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("environment.tide.heightHigh", 1.9);
        data.Apply("environment.tide.heightLow", 0.2);
        data.ApplyString("environment.tide.timeHigh", InHours(hoursToHigh));
        if (hoursToLow is double low) data.ApplyString("environment.tide.timeLow", InHours(low));
        var cut = Render(ctx, data);

        await Assert.That(cut.Find(".depth-tide-label").TextContent).IsEqualTo(turn);
        await Assert.That(cut.Find(".depth-tide-height").TextContent.Trim()).IsEqualTo(height);
        await Assert.That(cut.Find(".depth-tide-row").GetAttribute("title")).IsEqualTo("Tide");
    }

    [Test]
    [Arguments("Eighteen character", "Eighteen character")]
    [Arguments("Nineteen characters", "Nineteen character...")]
    public async Task ALongStationName_IsShortened_AndWholeInItsTitle(string name, string shown)
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.ApplyString("environment.tide.stationName", name);
        var row = Render(ctx, data).FindAll(".hud-extra-row").Single();

        await Assert.That(row.QuerySelector(".hud-extra-v")!.TextContent).IsEqualTo(shown);
        await Assert.That(row.GetAttribute("title")).IsEqualTo(name);
    }

    [Test]
    public async Task ATideTheHelmHides_LeavesTheOpenCardToo_AndTheCurrentStays()
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("environment.tide.heightNow", 0.8);
        data.ApplyString("environment.tide.timeLow", InHours(2));
        data.ApplyString("environment.tide.stationName", "Vlissingen");
        data.Apply("environment.tide.stationDistance", 4_200);
        data.Apply("environment.current.drift", 0.5);
        data.Apply("environment.current.setTrue", 1.0);
        var cut = Render(ctx, data);
        string[] Rows() => [.. cut.FindAll(".hud-extra-k").Select(k => k.TextContent)];
        await Assert.That(Rows()).IsEquivalentTo(new[] { "Tide now", "Station", "Station dist", "Current", "Phase" });

        cut.Render(p => p.Add(x => x.TideVisible, false));

        await Assert.That(Rows()).IsEquivalentTo(new[] { "Current" });
        await Assert.That(cut.FindAll(".depth-tide-row")).IsEmpty();
    }

    [Test]
    [Arguments("environment.current.drift")]
    [Arguments("environment.current.setTrue")]
    public async Task HalfACurrent_IsNotShown(string path)
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply(path, 1.0);
        var cut = Render(ctx, data);

        await Assert.That(cut.FindAll(".hud-extra-k").Select(k => k.TextContent)).DoesNotContain("Current");
    }
}
