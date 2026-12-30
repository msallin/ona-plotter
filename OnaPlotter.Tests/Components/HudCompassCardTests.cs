using Bunit;
using OnaPlotter.Components.Map.Hud;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>What the expanded compass card says about the pilot. Its headings
/// and references are tested on the whole HUD
/// (<see cref="MapHudNorthReferenceTests"/>).</summary>
public class HudCompassCardTests
{
    private static NavigationData Pilot(string state, params (string Path, double Deg)[] angles)
    {
        var data = new NavigationData(TestClock.New());
        data.ApplyString("steering.autopilot.state", state);
        foreach (var (path, deg) in angles) data.Apply(path, deg * GeoMath.DegToRad);
        return data;
    }

    private static string? Row(IRenderedComponent<HudCompassCard> cut, string key) =>
        cut.FindAll(".hud-extra-row").SingleOrDefault(r => r.QuerySelector(".hud-extra-k")!.TextContent == key)?.TextContent.Trim();

    private static IRenderedComponent<HudCompassCard> Render(Bunit.BunitContext ctx, NavigationData data) =>
        ctx.Render<HudCompassCard>(p => p.Add(x => x.Data, data).Add(x => x.Expanded, true));

    [Test]
    [Arguments(4.96, "+5.0°")]
    [Arguments(-0.5, "-0.5°")]
    [Arguments(0.0, "0°")]
    public async Task TheRudder_HasItsSide(double deg, string shown)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, Pilot("auto", ("steering.rudderAngle", deg)));
        await Assert.That(Row(cut, "Rudder")).EndsWith(shown);
    }

    [Test]
    [Arguments("auto", 109.6, null)]
    [Arguments("auto", 111.0, "+1°")]
    [Arguments("auto", 100.0, "-10°")]
    [Arguments("wind", 100.0, null)]   // it holds a wind angle, not this heading
    public async Task TheHeadingError_IsLeftOutUnderADegreeAndInWindMode(string mode, double targetDeg, string? shown)
    {
        using var ctx = new Bunit.BunitContext();
        var row = Row(Render(ctx, Pilot(mode,
            ("navigation.headingTrue", 110), ("steering.autopilot.target.headingTrue", targetDeg))), "HDG err");
        await Assert.That(row?["HDG err".Length..].Trim()).IsEqualTo(shown);
    }

    [Test]
    public async Task ATargetThatFellSilent_IsDashesWithTheReason()
    {
        using var ctx = new Bunit.BunitContext();
        var data = Pilot("auto", ("steering.autopilot.target.headingTrue", 120));
        data.Apply("steering.autopilot.target.headingTrue", DeltaValue.Null);

        await Assert.That(Row(Render(ctx, data), "AP tgt")).Contains("--").And.Contains("No live AP target");
    }

    [Test]
    [Arguments("navigation.headingTrue")]
    [Arguments("navigation.headingMagnetic")]
    public async Task ACompassWithOneHeading_HasNoRowForTheOther(string path)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, Pilot("auto", (path, 110)));

        await Assert.That(Row(cut, "HDG")).IsNull();
    }

    [Test]
    public async Task AHeadingError_NeedsAHeadingInTheTargetsReference()
    {
        using var ctx = new Bunit.BunitContext();
        // No variation: a magnetic target says nothing about a true heading.
        var cut = Render(ctx, Pilot("auto",
            ("navigation.headingTrue", 110), ("steering.autopilot.target.headingMagnetic", 130)));

        await Assert.That(Row(cut, "AP tgt")).IsNotNull();
        await Assert.That(Row(cut, "HDG err")).IsNull();
    }

    [Test]
    public async Task WithoutAHeading_ThereIsNoHeadingError()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, Pilot("auto", ("steering.autopilot.target.headingTrue", 130)));

        await Assert.That(Row(cut, "HDG err")).IsNull();
    }
}
