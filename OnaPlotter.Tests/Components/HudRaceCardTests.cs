using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Components.Map.Hud;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The race card's advice on the angle. Its figures are
/// <see cref="PolarFiguresTests"/>', its speed is tested on the whole HUD
/// (<see cref="MapHudTests"/>).</summary>
public class HudRaceCardTests
{
    private static async Task<IRenderedComponent<HudRaceCard>> RenderAsync(Bunit.BunitContext ctx, double? twaDeg, double? twsMs,
        string table = "TWA,10\n40,10\n150,10")
    {
        var data = new NavigationData(TestClock.New());
        if (twaDeg is double twa) data.Apply("environment.wind.angleTrueWater", twa * GeoMath.DegToRad);
        if (twsMs is double tws) data.Apply("environment.wind.speedTrue", tws);
        // By default 10 kn at every angle: the best VMG is at 40 degrees upwind.
        var polar = new PolarService(new InMemoryKv(), NullLogger<PolarService>.Instance);
        await polar.ImportAsync(table);
        ctx.Services.AddSingleton<INavigationAverages>(
            new NavigationAverages(new FakeSignalkClient { Data = data }, new FakeTrackApi(), TestClock.New()));
        return ctx.Render<HudRaceCard>(p => p.Add(x => x.Data, data).Add(x => x.Polar, polar));
    }

    [Test]
    [Arguments(40, "on", "race-opt-on")]
    [Arguments(42, "-2\u00B0", "race-opt-on")]
    [Arguments(43, "-3\u00B0", "race-opt-near")]
    [Arguments(46, "-6\u00B0", "race-opt-near")]
    [Arguments(47, "-7\u00B0", "race-opt-far")]
    [Arguments(-33, "+7\u00B0", "race-opt-far")]
    public async Task TheBestAngle_SaysHowFarToTurn(double twaDeg, string delta, string cssClass)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = await RenderAsync(ctx, twaDeg, 5);

        var shown = cut.Find(".race-opt-delta");
        await Assert.That(shown.TextContent).IsEqualTo(delta);
        await Assert.That(shown.ClassList).Contains(cssClass);
        await Assert.That(cut.Find(".race-opt").GetAttribute("title")).IsEqualTo("VMG 7.7kn @ 10.0kn BSP");
    }

    [Test]
    [Arguments(null, 5.0)]
    [Arguments(45.0, null)]
    public async Task WithoutALiveTrueWind_ThereIsNoCard(double? twaDeg, double? twsMs)
    {
        using var ctx = new Bunit.BunitContext();
        await Assert.That((await RenderAsync(ctx, twaDeg, twsMs)).Markup.Trim()).IsEmpty();
    }

    [Test]
    public async Task APolarWithoutAnUpwindAngle_AdvisesNone()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = await RenderAsync(ctx, 120, 5, "TWA,10\n150,10");

        await Assert.That(cut.FindAll(".race-panel").Count).IsEqualTo(1);
        await Assert.That(cut.FindAll(".race-opt")).IsEmpty();
    }
}
