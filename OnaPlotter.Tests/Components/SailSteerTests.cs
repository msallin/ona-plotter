using System.Net.WebSockets;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for the SailSteer dial's north references: the rose turns
/// by the chart's head-up rule (a true heading), so the true wind, the
/// laylines and the waypoint bearing on it sit where they are; without a
/// true heading it shows north up and says so; the readouts carry the
/// T / M of the value shown.
/// </summary>
public class SailSteerTests
{
    private const double Deg = Math.PI / 180;

    private sealed class NoPolar : IPolarService
    {
        public bool HasPolar => false;
        public double[] TwsValues => [];
        public double[] TwaValues => [];
        public Task InitializeAsync() => Task.CompletedTask;
        public Task ImportAsync(string csv) => Task.CompletedTask;
        public Task ClearAsync() => Task.CompletedTask;
        public double? GetTargetSpeed(double twaDeg, double twsKn) => null;
        public (double Twa, double Speed)[] GetPolarCurve(double twsKn) => [];
        public OptimalPoint? GetOptimalUpwind(double twsKn) => null;
        public OptimalPoint? GetOptimalDownwind(double twsKn) => null;
    }

    private static IRenderedComponent<SailSteer> Render(BunitContext ctx, NavigationData data) =>
        Render(ctx, Client(data));

    private static SignalkClient Client(NavigationData data)
    {
        var client = new SignalkClient(
            baseUrl: new FakeBaseUrl(),
            loggerFactory: NullLoggerFactory.Instance,
            data: data,
            track: new TrackBuffer(TestClock.New()),
            ais: TestAis.Store(),
            http: new HttpClient(),
            settings: new FakeSettings(),
            serverNotifs: new OnaPlotter.Services.ServerNotifications.ServerNotificationStore(TestClock.New()),
            atons: TestAis.Atons(),
            radarState: new OnaPlotter.Services.Radar.RadarStateStore(TestClock.New(), new FakeBaseUrl()),
            time: TestClock.New(),
            tokens: new FakeTokens(),
            connect: (_, _) => Task.FromResult<WebSocket>(new FakeStreamSocket()));
        return client;
    }

    private static IRenderedComponent<SailSteer> Render(BunitContext ctx, SignalkClient client, IPolarService? polar = null)
    {
        ctx.Services.AddSingleton(client);
        ctx.Services.AddSingleton<IPolarService>(polar ?? new NoPolar());
        ctx.Services.AddSingleton<TimeProvider>(TestClock.New());
        return ctx.Render<SailSteer>();
    }

    private static List<string> Texts(IRenderedComponent<SailSteer> cut) =>
        cut.FindAll("text").Select(t => t.TextContent.Trim()).ToList();

    private static string RoseTransform(IRenderedComponent<SailSteer> cut) =>
        cut.Find(".sailsteer-compass").GetAttribute("transform")!;

    [Test, TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
    [Arguments(false, "Awaiting first sample")]
    [Arguments(true, "No wind / heading sensor")]
    public async Task WithoutWindAndHeading_AConnectedFeedSaysWhatIsMissing(bool otherData, string title)
    {
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New());
        if (otherData) data.Apply("navigation.speedOverGround", 3.0);
        await using var client = Client(data);
        await client.StartAsync();

        var cut = Render(ctx, client);

        await Assert.That(cut.Find(".instrument-empty-state strong").TextContent).IsEqualTo(title);
    }

    [Test]
    [Arguments(40, "40° S")]
    [Arguments(-40, "40° P")]
    public async Task AWindAngle_NamesItsSide(double deg, string shown)
    {
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("environment.wind.angleTrueWater", deg * Deg);

        var cut = Render(ctx, data);

        await Assert.That(Texts(cut)).Contains(shown);
    }

    [Test]
    public async Task AWindAngleThatIsNoNumber_ReadsAsMissing()
    {
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("environment.wind.angleTrueWater", double.NaN);

        var cut = Render(ctx, data);

        await Assert.That(Texts(cut).Any(t => t.Contains("NaN", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task WithoutAPolar_TheNoGoBandReaches35DegreesEitherSideOfTheWind()
    {
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("environment.wind.directionTrue", 90 * Deg);

        var cut = Render(ctx, data);

        // "M x y ...": where each half's outer arc starts.
        string[] starts = [.. cut.FindAll("g.sailsteer-compass path").Select(p => string.Join(' ', p.GetAttribute("d")!.Split(' ')[1..3]))];
        string At(double deg)
        {
            var (x, y) = Dial.Point(SailSteerLayout.Cx, SailSteerLayout.Cy, deg, SailSteerLayout.OuterR);
            return $"{x:F1} {y:F1}";
        }
        await Assert.That(starts.SequenceEqual([At(55), At(90)])).IsTrue();
        var (endX, endY) = Dial.Point(SailSteerLayout.Cx, SailSteerLayout.Cy, 125, SailSteerLayout.OuterR);
        await Assert.That(cut.FindAll("g.sailsteer-compass path")[1].GetAttribute("d")).Contains($"0 0 1 {endX:F1} {endY:F1}");
    }

    [Test]
    public async Task Rose_FluxgateWithVariation_TurnsByTheTrueHeading()
    {
        // headingMagnetic 100°, +10° variation: the bow is 110° true. The
        // rose turned by the magnetic 100 put true wind and the waypoint
        // bearing 10° off where they are.
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New()) { PreferMagneticHeading = true };
        data.Apply("navigation.headingMagnetic", 100 * Deg);
        data.Apply("navigation.magneticVariation", 10 * Deg);
        var cut = Render(ctx, data);

        await Assert.That(RoseTransform(cut)).IsEqualTo("rotate(-110.0, 250, 250)");
        // The pill reads the helm's magnetic heading, labelled M.
        await Assert.That(Texts(cut)).Contains("100°M");
        await Assert.That(cut.FindAll(".sailsteer-north-up").Count).IsEqualTo(0);
    }

    [Test]
    public async Task Rose_NoTrueHeading_IsNorthUpAndSaysSo()
    {
        // Magnetic heading without a variation: no true heading. The rose
        // stays north up, the lubber line and the hull go (both would read
        // as a heading of north), and the chart's words explain it.
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New()) { PreferMagneticHeading = true };
        data.Apply("navigation.headingMagnetic", 100 * Deg);
        var cut = Render(ctx, data);

        await Assert.That(RoseTransform(cut)).IsEqualTo("rotate(0.0, 250, 250)");
        var north = cut.Find("text.sailsteer-cardinal-north");
        await Assert.That(north.GetAttribute("x")).IsEqualTo("250.0");
        await Assert.That(double.Parse(north.GetAttribute("y")!, System.Globalization.CultureInfo.InvariantCulture)).IsLessThan(250);
        await Assert.That(cut.Find(".sailsteer-north-up").TextContent).IsEqualTo("North up · no true heading");
        await Assert.That(cut.FindAll(".sailsteer-no-heading").Count).IsEqualTo(1);
        await Assert.That(cut.Markup).DoesNotContain("y2=\"56\"");
        await Assert.That(Texts(cut)).Contains("100°M");
    }

    [Test]
    public async Task Rose_TrueHeading_HasLubberAndHull()
    {
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("navigation.headingTrue", 45 * Deg);
        var cut = Render(ctx, data);

        await Assert.That(RoseTransform(cut)).IsEqualTo("rotate(-45.0, 250, 250)");
        await Assert.That(cut.Markup).Contains("y2=\"56\"");
        await Assert.That(cut.FindAll(".sailsteer-no-heading").Count).IsEqualTo(0);
        await Assert.That(Texts(cut)).Contains("045°T");
    }

    [Test]
    public async Task CogReadout_CarriesTheReferenceShown()
    {
        // Helm on magnetic COG, server publishes true only: the number is
        // true and both the suffix and the unit line say so (the dial
        // printed "true" under whatever it showed).
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New()) { PreferMagneticCourse = true };
        data.Apply("navigation.headingTrue", 45 * Deg);
        data.Apply("navigation.courseOverGroundTrue", 50 * Deg);
        var cut = Render(ctx, data);
        await Assert.That(Texts(cut)).Contains("050°T");

        using var ctx2 = new BunitContext();
        var mag = new NavigationData(TestClock.New()) { PreferMagneticCourse = true };
        mag.Apply("navigation.headingTrue", 45 * Deg);
        mag.Apply("navigation.courseOverGroundMagnetic", 40 * Deg);
        var cut2 = Render(ctx2, mag);
        await Assert.That(Texts(cut2)).Contains("040°M");
        await Assert.That(Texts(cut2)).Contains("magnetic");
    }

    [Test]
    public async Task CogLine_DrawnFromTheTrueCog()
    {
        // COG 0°M with +90° variation is 90° true: the line on the true
        // rose points east (x grows, y stays), not north.
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New()) { PreferMagneticCourse = true };
        data.Apply("navigation.headingTrue", 0.0);
        data.Apply("navigation.courseOverGroundMagnetic", 0.0);
        data.Apply("navigation.magneticVariation", 90 * Deg);
        var cut = Render(ctx, data);

        var line = cut.FindAll("line").First(l => l.GetAttribute("stroke-dasharray") == "6,4");
        await Assert.That(double.Parse(line.GetAttribute("x2")!, System.Globalization.CultureInfo.InvariantCulture))
            .IsEqualTo(400.0).Within(0.1);
        await Assert.That(double.Parse(line.GetAttribute("y2")!, System.Globalization.CultureInfo.InvariantCulture))
            .IsEqualTo(250.0).Within(0.1);
    }

    [Test]
    public async Task CogLine_MagneticWithoutVariation_IsNotDrawn()
    {
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("navigation.headingTrue", 0.0);
        data.Apply("navigation.courseOverGroundMagnetic", 0.0);
        var cut = Render(ctx, data);
        await Assert.That(cut.FindAll("line").Count(l => l.GetAttribute("stroke-dasharray") == "6,4")).IsEqualTo(0);
    }

    private const string WaypointTitle = "Bearing to the active waypoint";

    [Test]
    public async Task TheWaypoint_IsMarkedAtItsBearing_WhileACourseHasOne()
    {
        var data = new NavigationData(TestClock.New());
        data.ApplyCourseNextPointPosition(54, 11);
        using var without = new BunitContext();
        await Assert.That(Render(without, data).Markup).DoesNotContain(WaypointTitle);

        data.Apply("navigation.course.calcValues.bearingTrue", 90 * Deg);
        using var with = new BunitContext();
        var cut = Render(with, data);

        var line = cut.FindAll("g.sailsteer-compass g").Single(g => g.QuerySelector("title")!.TextContent == WaypointTitle)
            .QuerySelector("line")!;
        // Due east of the middle: as high as the middle.
        await Assert.That(line.GetAttribute("y2")).IsEqualTo("250.0");
        await Assert.That(cut.Markup).Contains("rotate(90.0, 250, 250)");
    }

    [Test]
    public async Task TheLegend_OpensAndShuts_OnTheDialsButton()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, new NavigationData(TestClock.New()));
        await Assert.That(cut.FindAll(".sailsteer-legend")).IsEmpty();

        cut.Find(".sailsteer-help-toggle").Click();

        await Assert.That(cut.Find(".sailsteer-legend").TextContent).Contains("Lubber line").And.Contains("35° fallback");

        cut.Find(".sailsteer-help-toggle").Click();

        await Assert.That(cut.FindAll(".sailsteer-legend")).IsEmpty();
    }

    [Test]
    [Arguments("navigation.speedThroughWater", "No live STW")]
    [Arguments("navigation.speedOverGround", "No live SOG")]
    public async Task TheVmgBar_NamesTheSpeedThatFellSilent(string path, string words)
    {
        var clock = TestClock.New();
        var data = new NavigationData(clock);
        data.Apply(path, 3.0);
        clock.Advance(TimeSpan.FromMinutes(1));
        data.RefreshFreshness();
        // Fresh wind for a beat: the bar is there for the polar's target.
        data.Apply("environment.wind.angleTrueWater", 45 * Deg);
        data.Apply("environment.wind.speedTrue", 5.0);
        var polar = new PolarService(new InMemoryKv(), NullLogger<PolarService>.Instance);
        await polar.ImportAsync("TWA,10\n40,5\n90,6\n150,5");
        using var ctx = new BunitContext();

        var cut = Render(ctx, Client(data), polar);

        await Assert.That(cut.Find(".sailsteer-vmg-bar-label").TextContent).Contains(words).And.Contains("--");
    }

    [Test]
    public async Task InKilometres_TheSpeedsAndTheirUnitsAre()
    {
        using var ctx = new BunitContext();
        ctx.ShowIn(UnitSystem.Metric);
        var data = new NavigationData(TestClock.New());
        data.Apply("navigation.speedOverGround", 3.0);
        data.Apply("environment.wind.speedTrue", 6.0);
        var texts = Texts(Render(ctx, data));
        await Assert.That(texts).Contains("10.8");
        await Assert.That(texts).Contains("21.6");
        await Assert.That(texts).Contains("TWS km/h");
        await Assert.That(texts).Contains("AWS km/h");
        await Assert.That(texts).Contains("km/h");
    }
}
