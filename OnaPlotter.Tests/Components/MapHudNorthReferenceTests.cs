using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for the HUD's north references: every T / M comes from the
/// reference of the value shown (the preferred path may be missing), and
/// two directions are only compared or drawn against each other in one
/// reference (drift, autopilot error, the compass dial).
/// </summary>
public class MapHudNorthReferenceTests
{
    private const double Deg = Math.PI / 180;

    private sealed class FakeAutopilot : IAutopilotApi
    {
        public Task<ApiResult> SetStateAsync(string state, CancellationToken ct = default) => Task.FromResult(ApiResult.Ok);
        public Task<ApiResult> AdjustHeadingAsync(double deltaDeg, CancellationToken ct = default) => Task.FromResult(ApiResult.Ok);
        public Task<bool> HasNoProviderAsync(CancellationToken ct = default) => Task.FromResult(false);
    }

    private static IRenderedComponent<MapHud> Render(
        BunitContext ctx, NavigationData data, string cogSource = "trueSmoothed",
        DirectionReading? lastHeading = null, bool autopilotCard = false)
    {
        ctx.Services.AddSingleton<IToastService, ToastService>();
        ctx.Services.AddSingleton<TimeProvider>(TestClock.New());
        ctx.Services.AddSingleton<INavigationAverages>(new NavigationAverages(new FakeSignalkClient { Data = data }, new FakeTrackApi(), TestClock.New()));
        return ctx.Render<MapHud>(p => p
            .Add(x => x.Data, data)
            .Add(x => x.Autopilot, new FakeAutopilot())
            .Add(x => x.CogReadoutSource, cogSource)
            .Add(x => x.Live, MapHudTests.Live() with { LastHeading = lastHeading })
            .Add(x => x.ShowAutopilotHud, autopilotCard));
    }

    private static string? ExtraRow(IRenderedComponent<MapHud> cut, string key) =>
        cut.FindAll(".hud-stack-br .hud-extra .hud-extra-row")
            .FirstOrDefault(r => r.QuerySelector(".hud-extra-k")?.TextContent.Trim() == key)
            ?.QuerySelector(".hud-extra-v")?.TextContent.Trim();

    // - Suffix from the value shown ----------------------------------

    [Test]
    public async Task Heading_MagneticPreferred_TrueOnlyServer_SaysT()
    {
        // The helm reads magnetic, the server publishes headingTrue only:
        // the number is true and must not be labelled M.
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New()) { PreferMagneticHeading = true };
        data.Apply("navigation.headingTrue", 45 * Deg);
        var cut = Render(ctx, data);

        var value = cut.Find(".hud-stack-br .hud-value");
        await Assert.That(value.TextContent.Trim()).IsEqualTo("045°T");
        await Assert.That(value.QuerySelector(".hud-unit")!.TextContent).IsEqualTo("T");
    }

    [Test]
    public async Task Cog_MagneticPick_TrueOnlyServer_SaysTAndTooltipSaysTrue()
    {
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("navigation.courseOverGroundTrue", 95 * Deg);
        var cut = Render(ctx, data, cogSource: "magneticSmoothed");

        var cog = cut.FindAll(".hud-stack-tl .hud-value")[1];
        await Assert.That(cog.TextContent.Trim()).IsEqualTo("095°T");
        await Assert.That(cog.GetAttribute("title")).IsEqualTo("Live COG (true)");
    }

    [Test]
    public async Task Cog_MagneticPick_MagneticPublished_SaysM()
    {
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("navigation.courseOverGroundTrue", 95 * Deg);
        data.Apply("navigation.courseOverGroundMagnetic", 85 * Deg);
        var cut = Render(ctx, data, cogSource: "magneticRealtime");

        var cog = cut.FindAll(".hud-stack-tl .hud-value")[1];
        await Assert.That(cog.TextContent.Trim()).IsEqualTo("085°M");
        await Assert.That(cog.GetAttribute("title")).IsEqualTo("Live COG (magnetic)");
    }

    [Test]
    public async Task Cog_NotPublished_IsDashes()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, new NavigationData(TestClock.New()));
        var cog = cut.FindAll(".hud-stack-tl .hud-value")[1];
        await Assert.That(cog.TextContent.Trim()).IsEqualTo("--°");
        await Assert.That(cog.GetAttribute("title")).IsEqualTo("COG not published");
    }

    [Test]
    public async Task AlternateHeading_PrimaryAlreadyFellBack_IsNotRepeated()
    {
        // Primary fell back to true (no magnetic published): the
        // "companion" true heading would repeat it, labelled as if it
        // were the other reference.
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New()) { PreferMagneticHeading = true };
        data.Apply("navigation.headingTrue", 45 * Deg);
        var cut = Render(ctx, data);
        cut.Find(".hud-stack-br .hud-card").Click();

        await Assert.That(ExtraRow(cut, "HDG")).IsNull();
    }

    // - Compared in one reference ------------------------------------

    [Test]
    public async Task Drift_TrueCogAgainstMagneticHeading_IsComparedInOneReference()
    {
        // COG 110°T, heading 100°M, variation +10°: the boat tracks
        // straight down its heading. Subtracting the raw numbers showed
        // the variation as 10° of drift.
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New()) { PreferMagneticHeading = true };
        data.Apply("navigation.headingMagnetic", 100 * Deg);
        data.Apply("navigation.courseOverGroundTrue", 110 * Deg);
        data.Apply("navigation.magneticVariation", 10 * Deg);
        var cut = Render(ctx, data);
        cut.Find(".hud-stack-br .hud-card").Click();

        await Assert.That(ExtraRow(cut, "Drift")).IsEqualTo("0°");
    }

    [Test]
    public async Task Drift_DifferentReferencesWithoutVariation_IsHidden()
    {
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New()) { PreferMagneticHeading = true };
        data.Apply("navigation.headingMagnetic", 100 * Deg);
        data.Apply("navigation.courseOverGroundTrue", 110 * Deg);
        var cut = Render(ctx, data);
        cut.Find(".hud-stack-br .hud-card").Click();

        await Assert.That(ExtraRow(cut, "Drift")).IsNull();
    }

    [Test]
    public async Task HeadingError_TrueTargetAgainstMagneticHeading_IsComparedInOneReference()
    {
        // Autopilot holding 110°T, compass 100°M, variation +10°: on
        // course. The raw difference read as a 10° steering error.
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New()) { PreferMagneticHeading = true };
        data.ApplyString("steering.autopilot.state", "auto");
        data.Apply("steering.autopilot.target.headingTrue", 110 * Deg);
        data.Apply("navigation.headingMagnetic", 100 * Deg);
        data.Apply("navigation.magneticVariation", 10 * Deg);
        var cut = Render(ctx, data);
        cut.Find(".hud-stack-br .hud-card").Click();

        await Assert.That(ExtraRow(cut, "HDG err")).IsNull();
    }

    [Test]
    public async Task HeadingError_SameReference_IsShown()
    {
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New());
        data.ApplyString("steering.autopilot.state", "auto");
        data.Apply("steering.autopilot.target.headingTrue", 110 * Deg);
        data.Apply("navigation.headingTrue", 100 * Deg);
        var cut = Render(ctx, data);
        cut.Find(".hud-stack-br .hud-card").Click();

        await Assert.That(ExtraRow(cut, "HDG err")).IsEqualTo("+10°");
    }

    [Test]
    public async Task AutopilotTarget_ShownInTheHeadingReference()
    {
        // Helm on magnetic, pilot publishes both targets: the card's
        // target reads magnetic like the HDG beside it.
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New()) { PreferMagneticHeading = true };
        data.ApplyString("steering.autopilot.state", "auto");
        data.Apply("steering.autopilot.target.headingTrue", 110 * Deg);
        data.Apply("steering.autopilot.target.headingMagnetic", 100 * Deg);
        var cut = Render(ctx, data, autopilotCard: true);

        await Assert.That(cut.Find(".autopilot-panel .route-value").TextContent.Trim()).IsEqualTo("100°M");
    }

    // - Compass dial ---------------------------------------------------

    [Test]
    public async Task Compass_NoHeading_DrawsNoNeedle()
    {
        // A needle at 000 would read as a heading of north.
        using var ctx = new BunitContext();
        var cut = Render(ctx, new NavigationData(TestClock.New()), lastHeading: null);
        await Assert.That(cut.FindAll(".compass-rose").Count).IsEqualTo(0);
    }

    [Test]
    public async Task Compass_CogGhost_DrawnInTheNeedlesReference()
    {
        // Needle at 100°M; COG 110°T is 100°M with +10° variation, so the
        // ghost sits on the needle instead of 10° off it.
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New()) { PreferMagneticHeading = true };
        data.Apply("navigation.headingMagnetic", 100 * Deg);
        data.Apply("navigation.courseOverGroundTrue", 110 * Deg);
        data.Apply("navigation.magneticVariation", 10 * Deg);
        var cut = Render(ctx, data, lastHeading: new DirectionReading(100 * Deg, NorthReference.Magnetic));

        await Assert.That(cut.Find(".compass-rose").GetAttribute("style")).Contains("rotate(100deg)");
        await Assert.That(cut.Find(".compass-cog-ghost").GetAttribute("style")).Contains("rotate(100deg)");
    }

    [Test]
    public async Task Compass_CogGhost_OtherReferenceWithoutVariation_IsHidden()
    {
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New()) { PreferMagneticHeading = true };
        data.Apply("navigation.headingMagnetic", 100 * Deg);
        data.Apply("navigation.courseOverGroundTrue", 110 * Deg);
        var cut = Render(ctx, data, lastHeading: new DirectionReading(100 * Deg, NorthReference.Magnetic));

        await Assert.That(cut.FindAll(".compass-cog-ghost").Count).IsEqualTo(0);
    }

    // - Environmental directions stay true, labelled T ------------------

    [Test]
    public async Task Twd_HelmOnMagnetic_StaysTrueWithT()
    {
        // Wind direction is true from the sensor and in every forecast;
        // beside magnetic numbers it must say so.
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New()) { PreferMagneticCourse = true };
        data.Apply("environment.wind.directionTrue", 230 * Deg);
        data.Apply("environment.wind.speedTrue", 5.0);
        data.Apply("navigation.magneticVariation", 10 * Deg);
        var cut = Render(ctx, data);
        cut.Find(".hud-stack-tr .hud-card").Click();

        var row = cut.FindAll(".hud-stack-tr .hud-extra-row")
            .First(r => r.QuerySelector(".hud-extra-k")?.TextContent.Trim() == "TWD");
        await Assert.That(row.QuerySelector(".hud-extra-v")!.TextContent.Trim()).IsEqualTo("230°T");
    }

    // - Review round: ghost and drift read the COG the HUD shows ---------

    [Test]
    public async Task Compass_NoHeadingReading_HidesTheCogGhost()
    {
        // A ghost on a dial with no needle has nothing to be compared
        // with, and no north of its own to be drawn against.
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("navigation.courseOverGroundTrue", 110 * Deg);
        var cut = Render(ctx, data, lastHeading: null);
        await Assert.That(cut.FindAll(".compass-cog-ghost").Count).IsEqualTo(0);
    }

    [Test]
    public async Task Compass_TrueNeedle_GhostConvertedToTrue()
    {
        // Needle 110°T; the HUD shows COG 100°M with +10° variation, which
        // is 110°T: the ghost sits on the needle.
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("navigation.headingTrue", 110 * Deg);
        data.Apply("navigation.courseOverGroundMagnetic", 100 * Deg);
        data.Apply("navigation.magneticVariation", 10 * Deg);
        var cut = Render(ctx, data, cogSource: "magneticRealtime",
            lastHeading: new DirectionReading(110 * Deg, NorthReference.True));
        await Assert.That(cut.Find(".compass-cog-ghost").GetAttribute("style")).Contains("rotate(110deg)");
    }

    [Test]
    public async Task Drift_UsesTheCogTheHudShows()
    {
        // The readout shows the magnetic COG (100°M); the course preference
        // would pick the true one (95°T = 85°M). Drift against HDG 100°M
        // follows the number on screen: 0°, not -15°.
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New()) { PreferMagneticHeading = true };
        data.Apply("navigation.headingMagnetic", 100 * Deg);
        data.Apply("navigation.courseOverGroundTrue", 95 * Deg);
        data.Apply("navigation.courseOverGroundMagnetic", 100 * Deg);
        data.Apply("navigation.magneticVariation", 10 * Deg);
        var cut = Render(ctx, data, cogSource: "magneticRealtime");
        cut.Find(".hud-stack-br .hud-card").Click();

        await Assert.That(ExtraRow(cut, "Drift")).IsEqualTo("0°");
    }

    [Test]
    public async Task Drift_HalfDegree_RoundsAwayFromZero()
    {
        // 10.5° of drift reads +11 like every Format number, not banker's 10.
        using var ctx = new BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("navigation.headingTrue", 90 * Deg);
        data.Apply("navigation.courseOverGroundTrue", 100.5 * Deg);
        var cut = Render(ctx, data, cogSource: "trueRealtime");
        cut.Find(".hud-stack-br .hud-card").Click();

        await Assert.That(ExtraRow(cut, "Drift")).IsEqualTo("+11°");
    }
}
