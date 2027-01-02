using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for MapHud click-to-expand. At most one of the four corner
/// panels is open; clicking a panel toggles it and flips the
/// hud-panel-expanded class. Also pins the leeway / Beaufort / DMS
/// helpers since they show up in the expanded markup.
/// </summary>
public class MapHudTests
{
    private sealed class FakeAutopilot : IAutopilotApi
    {
        public Task<ApiResult> SetStateAsync(string state, CancellationToken ct = default) => Task.FromResult(ApiResult.Ok);
        public Task<ApiResult> AdjustHeadingAsync(double deltaDeg, CancellationToken ct = default) => Task.FromResult(ApiResult.Ok);
        public Task<bool> HasNoProviderAsync(CancellationToken ct = default) => Task.FromResult(false);
    }

    /// <summary>Stub <see cref="INavigationAverages"/>: empty buffers,
    /// every mean returns null unless given. The HUD renders the live numbers
    /// without the smoothed parenthetical, which is what these tests
    /// assert.</summary>
    private sealed class StubNavigationAverages : INavigationAverages
    {
        public RollingScalarSeries Tws { get; } = new(TimeSpan.FromMinutes(180), TestClock.New());
        public RollingScalarSeries Aws { get; } = new(TimeSpan.FromMinutes(180), TestClock.New());
        public RollingDirectionSeries Twd { get; } = new(TimeSpan.FromMinutes(180), TestClock.New());
        public RollingDirectionSeries Awa { get; } = new(TimeSpan.FromMinutes(5), TestClock.New());
        public ApparentWindBuffer ApparentWind { get; } = new(TimeSpan.FromMinutes(180), TestClock.New());
        public double? TwsMean1Min { get; init; }
        public double? AwsMean1Min { get; init; }
        public double? SogMean30Sec { get; init; }
        public double? StwMean30Sec { get; init; }
        public double? CogTrueMean30Sec { get; init; }
        public double? CogMagneticMean30Sec { get; init; }
        public double? CogTrueSettled => null;
        public double? CogMagneticSettled => null;
        public double? AwaMean30Sec { get; init; }
        public double? TwaMean30Sec { get; init; }

        // HUD tests don't exercise the seed surface; satisfy the
        // interface with a no-op that returns false (no data seeded).
        public Task<bool> SeedWindAsync(TimeSpan window, CancellationToken ct = default)
            => Task.FromResult(false);
    }

    private static NavigationAverages AveragesOf(NavigationData data, TimeProvider time) =>
        new(new FakeSignalkClient { Data = data }, new FakeTrackApi(), time);

    private static IRenderedComponent<MapHud> Render(
        Bunit.BunitContext ctx, NavigationData data, TimeProvider? time = null, bool editing = false,
        INavigationAverages? averages = null)
    {
        // MapHud now @injects IToastService for the autopilot
        // heading-nudge audit toast; supply a real ToastService rather
        // than a fake since the assertions never read its state.
        ctx.Services.AddSingleton<IToastService, ToastService>();
        ctx.Services.AddSingleton(time ?? TestClock.New());
        ctx.Services.AddSingleton(averages ?? new StubNavigationAverages());
        return ctx.Render<MapHud>(p => p
            .Add(x => x.Data, data)
            .Add(x => x.Autopilot, new FakeAutopilot())
            .Add(x => x.Live, Live())
            .Add(x => x.Editing, editing));
    }

    [Test]
    public async Task Clicking_TopLeft_Flips_Expanded_Class()
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        var cut = Render(ctx, data);

        var panel = cut.Find(".hud-stack-tl .hud-card");
        await Assert.That(cut.FindAll(".hud-panel-expanded").Count).IsEqualTo(0);
        panel.Click();

        await Assert.That(panel.ClassList).Contains("hud-panel-expanded");

        // Clicking again collapses.
        panel.Click();
        await Assert.That(panel.ClassList.Contains("hud-panel-expanded")).IsFalse();
    }

    [Test]
    public async Task Clicking_A_Different_Corner_Switches_Expansion()
    {
        // Only one panel can be expanded at a time; switching corners
        // should close the previous and open the new one.
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        var cut = Render(ctx, data);

        cut.Find(".hud-stack-tl .hud-card").Click();
        cut.Find(".hud-stack-tr .hud-card").Click();

        await Assert.That(cut.Find(".hud-stack-tl .hud-card").ClassList.Contains("hud-panel-expanded")).IsFalse();
        await Assert.That(cut.Find(".hud-stack-tr .hud-card").ClassList).Contains("hud-panel-expanded");
    }

    private static AngleSharp.Dom.IElement HdgExtraValue(IRenderedComponent<MapHud> cut, string key) =>
        cut.FindAll(".hud-stack-br .hud-extra .hud-extra-row")
            .Single(r => r.QuerySelector(".hud-extra-k")!.TextContent.Trim() == key)
            .QuerySelector(".hud-extra-v")!;

    [Test]
    public async Task HeadingError_Degree_Sign_Inline_At_Value_Size()
    {
        // Every HUD angle carries its degree sign at value size (the
        // DirectionValue form, Drift, rudder): no dimmed unit span.
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.ApplyString("steering.autopilot.state", "auto");
        data.Apply("steering.autopilot.target.headingTrue", 110.0 * System.Math.PI / 180);
        data.Apply("navigation.headingTrue", 100.0 * System.Math.PI / 180);
        var cut = Render(ctx, data);
        cut.Find(".hud-stack-br .hud-card").Click();

        var err = HdgExtraValue(cut, "HDG err");
        await Assert.That(err.TextContent.Trim()).IsEqualTo("+10°");
        await Assert.That(err.QuerySelector(".hud-unit")).IsNull();
    }

    [Test]
    public async Task AutopilotWindTarget_Degree_Sign_Inline_At_Value_Size()
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.ApplyString("steering.autopilot.state", "wind");
        data.Apply("steering.autopilot.target.windAngleApparent", 40.0 * System.Math.PI / 180);
        var cut = Render(ctx, data);
        cut.Find(".hud-stack-br .hud-card").Click();

        var twa = HdgExtraValue(cut, "AP TWA");
        await Assert.That(twa.TextContent.Trim()).EndsWith("°");
        await Assert.That(twa.QuerySelector(".hud-unit")).IsNull();
    }

    [Test]
    public async Task WindLabel_Names_Dial_And_Number()
    {
        // The label carries both names; app.css shows "AW/TW" next to the
        // two-arrow dial and "AWS" on a compact map, where the dial is
        // hidden and the label must name the single AWS number.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, new NavigationData(TestClock.New()));

        var label = cut.Find(".hud-stack-tr .hud-label");
        await Assert.That(label.QuerySelector(".wind-label-dial")!.TextContent).IsEqualTo("AW/TW");
        await Assert.That(label.QuerySelector(".wind-label-aws")!.TextContent).IsEqualTo("AWS");
    }

    [Test]
    public async Task Expanded_TopRight_Shows_SignedAwa_And_Beaufort()
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        // 35° starboard (positive radians) at ~10 m/s = F5 Fresh.
        data.Apply("environment.wind.angleApparent", 35.0 * System.Math.PI / 180);
        data.Apply("environment.wind.speedApparent", 10.2);
        data.Apply("environment.wind.angleTrueWater", 60.0 * System.Math.PI / 180);
        data.Apply("environment.wind.speedTrue", 9.0);
        var cut = Render(ctx, data);

        cut.Find(".hud-stack-tr .hud-card").Click();

        var extras = cut.Find(".hud-stack-tr .hud-extra").TextContent;
        await Assert.That(extras).Contains("35\u00B0 STBD");   // AWA
        await Assert.That(extras).Contains("60\u00B0 STBD");   // TWA
        await Assert.That(extras).Contains("F5");              // Beaufort
    }

    [Test]
    [Arguments(5.0, "F3 Gentle")]   // live true wind, while its mean warms up
    [Arguments(null, null)]         // apparent wind only
    public async Task Beaufort_IsTakenFromTrueWindOnly(double? trueSpeed, string? force)
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("environment.wind.speedApparent", 9.0);
        if (trueSpeed is double t) data.Apply("environment.wind.speedTrue", t);
        var cut = Render(ctx, data, averages: new StubNavigationAverages { AwsMean1Min = 9.0 });

        cut.Find(".hud-stack-tr .hud-card").Click();

        var shown = cut.FindAll(".hud-stack-tr .hud-extra-row")
            .SingleOrDefault(r => r.QuerySelector(".hud-extra-k")!.TextContent == "Bft")
            ?.QuerySelector(".hud-extra-v")!.TextContent;
        await Assert.That(shown).IsEqualTo(force);
    }

    [Test]
    public async Task Expanded_TopRight_Port_Side_Negative_Angle()
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("environment.wind.angleApparent", -45.0 * System.Math.PI / 180);
        data.Apply("environment.wind.speedApparent", 5.0);
        var cut = Render(ctx, data);

        cut.Find(".hud-stack-tr .hud-card").Click();

        var extras = cut.Find(".hud-stack-tr .hud-extra").TextContent;
        await Assert.That(extras).Contains("45\u00B0 PORT");
    }

    [Test]
    public async Task Expanded_BottomLeft_Hides_Data_Rows_Without_Tide_Plugin()
    {
        // Vessel sitting in a marina with no tide data should expand to
        // a nearly-empty expanded panel - the compact view shows Depth,
        // the expanded view has no extra rows to render.
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("environment.depth.belowTransducer", 8.5);
        var cut = Render(ctx, data);

        cut.Find(".hud-stack-bl .hud-card").Click();

        // Expanded block renders, but should have no rows inside.
        var extras = cut.FindAll(".hud-stack-bl .hud-extra-row");
        await Assert.That(extras.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Panel_Has_Button_Role_And_Aria_Expanded_For_Keyboard_Users()
    {
        // The four corner panels are plain divs with @onclick; explicit
        // role="button" + tabindex + aria-expanded is what tells screen
        // readers and Tab navigation this is an actionable element.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, new NavigationData(TestClock.New()));
        var panel = cut.Find(".hud-stack-tl .hud-card");

        await Assert.That(panel.GetAttribute("role")).IsEqualTo("button");
        await Assert.That(panel.GetAttribute("tabindex")).IsEqualTo("0");
        await Assert.That(panel.GetAttribute("aria-expanded")).IsEqualTo("false");

        panel.Click();
        await Assert.That(panel.GetAttribute("aria-expanded")).IsEqualTo("true");
    }

    [Test]
    public async Task Enter_Key_Toggles_Panel()
    {
        // Keyboard parity with mouse click. Enter / Space match implicit
        // button behaviour.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, new NavigationData(TestClock.New()));
        var panel = cut.Find(".hud-stack-tl .hud-card");

        panel.KeyDown("Enter");
        await Assert.That(panel.ClassList).Contains("hud-panel-expanded");

        panel.KeyDown("Escape");
        await Assert.That(panel.ClassList.Contains("hud-panel-expanded")).IsFalse();
    }

    [Test]
    public async Task Escape_Leaves_A_Closed_Panel_Closed()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, new NavigationData(TestClock.New()));
        cut.Find(".hud-stack-tl .hud-card").KeyDown(" ");

        cut.Find(".hud-stack-tr .hud-card").KeyDown("Escape");
        cut.Find(".hud-stack-tr .hud-card").KeyDown("Tab");

        await Assert.That(cut.FindAll(".hud-panel-expanded").Count).IsEqualTo(1);
        await Assert.That(cut.Find(".hud-stack-tl .hud-card").ClassList).Contains("hud-panel-expanded");
    }

    [Test]
    public async Task ExpandAll_Opens_Every_Corner_And_A_Click_Leaves_Nothing_Behind()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, new NavigationData(TestClock.New()));
        cut.Render(p => p.Add(x => x.ExpandAllHud, true));
        cut.Find(".hud-stack-tl .hud-card").Click();
        await Assert.That(cut.FindAll(".hud-panel-expanded").Count).IsEqualTo(4);

        cut.Render(p => p.Add(x => x.ExpandAllHud, false));
        await Assert.That(cut.FindAll(".hud-panel-expanded")).IsEmpty();
    }

    [Test]
    public async Task Expanded_BottomRight_Shows_Leeway_When_Cog_And_Hdg_Differ()
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        // HDG = 090° (east), COG = 100° (10° starboard of HDG).
        data.Apply("navigation.headingTrue", 90.0 * System.Math.PI / 180);
        data.Apply("navigation.courseOverGroundTrue", 100.0 * System.Math.PI / 180);
        var cut = Render(ctx, data);

        cut.Find(".hud-stack-br .hud-card").Click();

        var extras = cut.Find(".hud-stack-br .hud-extra").TextContent;
        // Drift of +10° should be visible. COG itself is intentionally
        // not duplicated in BR's extras - it lives on the TL card.
        await Assert.That(extras).Contains("+10");
    }

    // --- Heading T / M suffix ---

    [Test]
    [Arguments("navigation.headingTrue", false, "T")]
    [Arguments("navigation.headingMagnetic", true, "M")]
    public async Task Heading_ShowsItsReference(string path, bool magnetic, string reference)
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply(path, 45.0 * System.Math.PI / 180);
        data.PreferMagneticHeading = magnetic;
        var cut = Render(ctx, data);

        var heading = cut.Find(".hud-stack-br .hud-value").TextContent;
        await Assert.That(heading).Contains(reference);
    }

    // --- Depth shape cue (colour-blind affordance) ---

    [Test]
    [Arguments(2.5)]   // danger (< 3 m)
    [Arguments(6.0)]   // warn (< 8 m)
    public async Task Depth_Shallow_ShowsWarnGlyph(double depth)
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("environment.depth.belowTransducer", depth);
        var cut = Render(ctx, data);

        var glyph = cut.Find(".hud-stack-bl .hud-value .depth-warn-glyph");
        await Assert.That(glyph.GetAttribute("aria-label")).IsEqualTo("Shallow water");
    }

    [Test]
    [Arguments(8.0)]
    [Arguments(null)]
    public async Task Depth_DeepOrUnknown_NoWarnGlyph(double? depth)
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        if (depth is double metres) data.Apply("environment.depth.belowTransducer", metres);
        var cut = Render(ctx, data);

        await Assert.That(cut.FindAll(".depth-warn-glyph").Count).IsEqualTo(0);
    }

    [Test]
    public async Task Depth_PrefersBelowKeelForTheGlyph()
    {
        // 9 m under the transducer but 2 m under the keel: shallow.
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("environment.depth.belowTransducer", 9.0);
        data.Apply("environment.depth.belowKeel", 2.0);
        var cut = Render(ctx, data);

        await Assert.That(cut.FindAll(".depth-warn-glyph").Count).IsEqualTo(1);
    }

    // --- Instrument staleness ---
    // A dead sensor's number turns to dashes with a "stale" badge; a stale
    // fix stays readable but struck through; a silent compass dims the
    // needle. A fresh reading restores the live HUD.

    private static (NavigationData Data, Microsoft.Extensions.Time.Testing.FakeTimeProvider Time) LiveBoat()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow);
        var data = new NavigationData(time);
        data.ApplyPosition(54.0, 11.0);
        data.Apply("navigation.speedOverGround", 3.0);
        data.Apply("navigation.courseOverGroundTrue", 0.8);
        data.Apply("navigation.headingTrue", 0.7);
        data.Apply("environment.wind.angleApparent", 0.6);
        data.Apply("environment.wind.speedApparent", 7.0);
        data.Apply("environment.wind.angleTrueWater", 0.9);
        data.Apply("environment.wind.speedTrue", 6.0);
        data.Apply("environment.wind.directionTrue", 1.6);
        data.Apply("environment.current.setTrue", 1.57);
        data.Apply("environment.current.drift", 0.5);
        return (data, time);
    }

    private static void Age(NavigationData data, Microsoft.Extensions.Time.Testing.FakeTimeProvider time, TimeSpan by)
    {
        time.Advance(by);
        data.RefreshFreshness();
    }

    [Test]
    public async Task LiveInstruments_ShowNoStaleBadge()
    {
        using var ctx = new Bunit.BunitContext();
        var (data, time) = LiveBoat();
        var cut = Render(ctx, data, time);
        await Assert.That(cut.FindAll(".hud-stale-badge").Count).IsEqualTo(0);
        await Assert.That(cut.Find(".hud-position").ClassList.Contains("hud-value-dead")).IsFalse();
    }

    [Test]
    [Arguments("trueSmoothed", "069°T", "30 s mean COG (true)")]
    [Arguments("magneticSmoothed", "080°M", "30 s mean COG (magnetic)")]
    [Arguments("trueRealtime", "046°T", "Live COG (true)")]
    public async Task OnceThereAreMeans_TheCardsShowThem_AndTheCogAsPicked(string cogSource, string cog, string cogTitle)
    {
        using var ctx = new Bunit.BunitContext();
        var (data, time) = LiveBoat();
        var cut = Render(ctx, data, time, averages: new StubNavigationAverages
        {
            SogMean30Sec = Unit.Knots.ToSi(4.0), CogTrueMean30Sec = 1.2, CogMagneticMean30Sec = 1.4,
            AwsMean1Min = Unit.Knots.ToSi(11.0), AwaMean30Sec = 30 * GeoMath.DegToRad,
            TwsMean1Min = Unit.Knots.ToSi(9.0), TwaMean30Sec = -50 * GeoMath.DegToRad,
        });
        cut.Render(p => p.Add(x => x.ExpandAllHud, true).Add(x => x.CogReadoutSource, cogSource).Add(x => x.Editing, true));

        var speeds = cut.Find(".hud-stack-tl");
        await Assert.That(speeds.QuerySelector(".hud-primary")!.TextContent.Trim()).IsEqualTo("4.0kn");
        await Assert.That(speeds.QuerySelector(".hud-primary")!.GetAttribute("title")).IsEqualTo("30s mean SOG");
        await Assert.That(cut.Find(".hud-safety-sog").TextContent).IsEqualTo("4.0kn");
        var course = speeds.QuerySelectorAll(".hud-value")[1];
        await Assert.That((course.TextContent.Trim(), course.GetAttribute("title"))).IsEqualTo((cog, cogTitle));

        string wind = string.Join(" ", cut.FindAll(".hud-stack-tr .hud-extra-v").Select(v => v.TextContent));
        await Assert.That(wind).IsEqualTo("30° STBD 11.0kn 50° PORT 9.0kn 092°T F3 Gentle");
        await Assert.That(cut.Find(".hud-stack-tr .hud-value").TextContent.Trim()).IsEqualTo("11.0kn");
        await Assert.That(cut.FindAll(".wind-dial g").Select(g => g.GetAttribute("style")!))
            .IsEquivalentTo(new[] { "transform: rotate(-50deg);", "transform: rotate(30deg);" });
    }

    [Test]
    public async Task DeadWindSensor_ShowsDashesAndStale_NotItsLastNumbers()
    {
        using var ctx = new Bunit.BunitContext();
        var (data, time) = LiveBoat();
        Age(data, time, OnaPlotter.Models.InstrumentFreshness.WindStaleAfter);
        data.ApplyPosition(54.0, 11.0001);
        data.Apply("navigation.speedOverGround", 3.0);
        data.Apply("navigation.headingTrue", 0.7);
        var cut = Render(ctx, data, time);
        cut.Find(".hud-stack-tr .hud-card").Click();

        var wind = cut.Find(".hud-stack-tr .hud-card");
        await Assert.That(wind.QuerySelector(".hud-label")!.TextContent).Contains("No live");
        await Assert.That(wind.TextContent).DoesNotContain("13.6");   // 7 m/s AWS in kn
        foreach (var row in wind.QuerySelectorAll(".hud-extra-row").Where(r => !r.TextContent.Contains("Bft")))
            await Assert.That(row.QuerySelector(".hud-extra-v")!.TextContent).Contains("--");
        // The dial draws no arrow for a stale wind.
        await Assert.That(wind.QuerySelectorAll(".wind-dial polygon").Length).IsEqualTo(0);

        // The sensor comes back.
        data.Apply("environment.wind.speedApparent", 7.0);
        data.Apply("environment.wind.angleApparent", 0.6);
        data.Apply("environment.wind.speedTrue", 6.0);
        data.Apply("environment.wind.angleTrueWater", 0.9);
        data.Apply("environment.wind.directionTrue", 1.6);
        cut.Render();
        await Assert.That(cut.Find(".hud-stack-tr .hud-label").TextContent).DoesNotContain("No live");
        await Assert.That(cut.Find(".hud-stack-tr .hud-card").TextContent).Contains("13.6");
    }

    [Test]
    public async Task DeadGps_StrikesThroughTheLastFix_AndDashesSogCog()
    {
        using var ctx = new Bunit.BunitContext();
        var (data, time) = LiveBoat();
        Age(data, time, OnaPlotter.Models.InstrumentFreshness.PositionStaleAfter);
        var cut = Render(ctx, data, time);

        var tl = cut.Find(".hud-stack-tl .hud-card");
        await Assert.That(tl.QuerySelectorAll(".hud-stale-badge").Length).IsEqualTo(3);   // SOG, COG, position
        await Assert.That(cut.Find(".hud-position").ClassList).Contains("hud-value-dead");
        await Assert.That(cut.Find(".hud-position").TextContent).Contains("54");
        await Assert.That(tl.QuerySelector(".hud-primary")!.TextContent).Contains("--");

        data.ApplyPosition(54.0, 11.0001);
        data.Apply("navigation.speedOverGround", 3.0);
        data.Apply("navigation.courseOverGroundTrue", 0.8);
        cut.Render();
        await Assert.That(cut.Find(".hud-stack-tl .hud-card").QuerySelectorAll(".hud-stale-badge").Length).IsEqualTo(0);
        await Assert.That(cut.Find(".hud-position").ClassList.Contains("hud-value-dead")).IsFalse();
    }

    [Test]
    public async Task SilentCompass_DimsTheNeedle_AndBadgesHdg()
    {
        using var ctx = new Bunit.BunitContext();
        var (data, time) = LiveBoat();
        Age(data, time, OnaPlotter.Models.InstrumentFreshness.HeadingStaleAfter);
        var cut = Render(ctx, data, time);

        var hdgLabel = cut.FindAll(".hud-label").First(l => l.TextContent.StartsWith("HDG"));
        await Assert.That(hdgLabel.TextContent).Contains("No live");
        await Assert.That(cut.Find(".compass-dial").ClassList).Contains("hud-value-dead");

        data.Apply("navigation.headingTrue", 0.7);
        cut.Render();
        await Assert.That(cut.Find(".compass-dial").ClassList.Contains("hud-value-dead")).IsFalse();
    }

    [Test]
    public async Task StaleCurrent_ShowsDashesAndStale()
    {
        using var ctx = new Bunit.BunitContext();
        var (data, time) = LiveBoat();
        Age(data, time, OnaPlotter.Models.InstrumentFreshness.CurrentStaleAfter);
        var cut = Render(ctx, data, time);
        cut.Find(".hud-stack-bl .hud-card").Click();

        var row = cut.FindAll(".hud-stack-bl .hud-extra-row").First(r => r.TextContent.Contains("Current"));
        await Assert.That(row.TextContent).Contains("--");
        await Assert.That(row.TextContent).Contains("No live");
    }

    [Test]
    public async Task StaleFix_HidesTheBearingToTheAnchor()
    {
        // At anchor with the GPS dead: a bearing back to the anchor from where
        // the boat was would point the helm the wrong way.
        using var ctx = new Bunit.BunitContext();
        var (data, time) = LiveBoat();
        data.ApplyAnchorPosition(54.001, 11.0);
        data.Apply("navigation.anchor.maxRadius", 40.0);
        data.Apply("navigation.anchor.currentRadius", 20.0);
        var cut = Render(ctx, data, time);
        await Assert.That(cut.FindAll(".anchor-bearing").Count).IsEqualTo(1);

        Age(data, time, OnaPlotter.Models.InstrumentFreshness.PositionStaleAfter);
        data.Apply("navigation.anchor.currentRadius", 20.0);
        cut.Render();
        await Assert.That(cut.FindAll(".anchor-bearing").Count).IsEqualTo(0);
    }

    [Test]
    public async Task SilentAnchorPlugin_ShowsOnTheCard_UntilItSpeaksAgain()
    {
        using var ctx = new Bunit.BunitContext();
        var (data, time) = LiveBoat();
        data.ApplyAnchorPosition(54.001, 11.0);
        data.Apply("navigation.anchor.maxRadius", 40.0);
        data.Apply("navigation.anchor.currentRadius", 20.0);
        var cut = Render(ctx, data, time);
        using var avg = AveragesOf(data, time);
        HudSnapshot.AnchorPart Part() =>
            HudSnapshot.From(data, avg, Live(), TestClock.FixedUtcNow).Anchor;

        void Age30(bool gps)
        {
            for (int i = 0; i < 30; i++)
            {
                time.Advance(TimeSpan.FromSeconds(1));
                if (gps) data.ApplyPosition(54.0, 11.0);
                data.RefreshFreshness();
            }
            cut.Render();
        }
        Age30(gps: true);
        await Assert.That(cut.FindAll(".anchor-plugin-silent").Count).IsEqualTo(1);
        await Assert.That(Part().PluginSilent).IsTrue();

        data.Apply("navigation.anchor.currentRadius", 20.0);
        cut.Render();
        await Assert.That(cut.FindAll(".anchor-plugin-silent").Count).IsEqualTo(0);

        // Without GPS the plugin has nothing to say either.
        Age30(gps: false);
        await Assert.That(cut.FindAll(".anchor-plugin-silent").Count).IsEqualTo(0);
        // The GPS is back: the plugin gets its time to follow.
        data.ApplyPosition(54.0, 11.0);
        cut.Render();
        await Assert.That(cut.FindAll(".anchor-plugin-silent").Count).IsEqualTo(0);
        Age30(gps: true);
        await Assert.That(cut.FindAll(".anchor-plugin-silent").Count).IsEqualTo(1);

        // Armed late: the plugin may start measuring only now.
        data.ClearAnchorRadius();
        Age30(gps: true);
        data.Apply("navigation.anchor.maxRadius", 40.0);
        cut.Render();
        await Assert.That(cut.FindAll(".anchor-plugin-silent").Count).IsEqualTo(0);

        // An anchor moved meanwhile starts anew, and still says so.
        data.ApplyAnchorPosition(54.0005, 11.0);
        cut.Render();
        await Assert.That(cut.FindAll(".anchor-plugin-silent").Count).IsEqualTo(0);
        Age30(gps: true);
        await Assert.That(cut.FindAll(".anchor-plugin-silent").Count).IsEqualTo(1);
    }

    [Test]
    public async Task The_Expanded_Card_Offers_The_Next_Position_Format_Without_Closing()
    {
        using var ctx = new Bunit.BunitContext();
        var (data, time) = LiveBoat();
        var cut = Render(ctx, data, time);
        int asked = 0;
        cut.Render(p => p.Add(x => x.Live, Live(format: CoordinateFormat.Dd)).Add(x => x.OnNextPositionFormat, () => asked++));
        await Assert.That(cut.Find(".hud-position").TextContent)
            .IsEqualTo(CoordinateText.Position(data.Latitude, data.Longitude, CoordinateFormat.Dd));
        cut.Find(".hud-stack-tl .hud-card").Click();

        var button = cut.Find(".hud-position-format");
        await Assert.That(button.GetAttribute("title")).IsEqualTo("Show positions as DDM");
        button.Click();

        await Assert.That(asked).IsEqualTo(1);
        await Assert.That(cut.Find(".hud-stack-tl .hud-card").ClassList).Contains("hud-panel-expanded");
    }

    [Test]
    public async Task A_Move_Repaints_The_Hud_Once_The_Format_Shows_It()
    {
        // 1.1 m north: a step of decimal degrees, none of decimal minutes.
        var (data, time) = LiveBoat();
        using var avg = AveragesOf(data, time);
        HudSnapshot Shown(CoordinateFormat format) => HudSnapshot.From(data, avg,
            Live(format: format), TestClock.FixedUtcNow);
        data.ApplyPosition(54.00001, 11);
        var (dd, ddm) = (Shown(CoordinateFormat.Dd), Shown(CoordinateFormat.Ddm));
        data.ApplyPosition(54.00002, 11);

        await Assert.That(Shown(CoordinateFormat.Dd)).IsNotEqualTo(dd);
        await Assert.That(Shown(CoordinateFormat.Ddm)).IsEqualTo(ddm);
    }

    [Test]
    public async Task WindDial_DrawsNoArrow_ForASpeedWithoutALiveAngle()
    {
        // TWS still comes, TWA was withdrawn: an arrow at 0 deg would show
        // a head wind nobody measured. The apparent arrow stays.
        using var ctx = new Bunit.BunitContext();
        var (data, time) = LiveBoat();
        data.Apply("environment.wind.angleTrueWater", OnaPlotter.Models.DeltaValue.Null);
        var cut = Render(ctx, data, time);
        await Assert.That(cut.FindAll(".wind-dial g").Count).IsEqualTo(1);
    }

    [Test]
    public async Task StaleFix_RepaintsTheHud_ThoughNoValueChanged()
    {
        // The last fix stays the same number; only the staleness in the
        // snapshot can tell the HUD to strike it through.
        var (data, time) = LiveBoat();
        var live = Live();
        using var avg = AveragesOf(data, time);
        var before = HudSnapshot.From(data, avg, live, TestClock.FixedUtcNow);
        Age(data, time, OnaPlotter.Models.InstrumentFreshness.PositionStaleAfter);
        data.Apply("navigation.speedOverGround", 3.0);
        data.Apply("navigation.courseOverGroundTrue", 0.8);
        data.Apply("navigation.headingTrue", 0.7);
        data.Apply("environment.wind.angleApparent", 0.6);
        data.Apply("environment.wind.speedApparent", 7.0);
        data.Apply("environment.wind.angleTrueWater", 0.9);
        data.Apply("environment.wind.speedTrue", 6.0);
        data.Apply("environment.wind.directionTrue", 1.6);
        var after = HudSnapshot.From(data, avg, live, TestClock.FixedUtcNow);
        await Assert.That(after).IsNotEqualTo(before);
        await Assert.That(after with
        {
            StaleInstruments = before.StaleInstruments,
            Motion = after.Motion with { PositionStale = false },
        }).IsEqualTo(before);
    }

    [Test]
    public async Task FirstLiveFix_ClearsTheStaleMark_ThoughTheBoatHasNotMoved()
    {
        // The server replays its cached fix after a subscribe; the first live
        // one of a boat lying still has the same coordinates.
        using var ctx = new Bunit.BunitContext();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow);
        var data = new NavigationData(time);
        data.BeginSubscription();
        data.ApplyPosition(54.0, 11.0, TestClock.FixedUtcNow.Ticks, "gps");
        var cut = Render(ctx, data, time);
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));
        await Assert.That(cut.Find(".hud-position").ClassList).Contains("hud-value-dead");

        data.ApplyPosition(54.0, 11.0, TestClock.FixedUtcNow.AddSeconds(1).Ticks, "gps");
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));

        await Assert.That(cut.Find(".hud-position").ClassList).DoesNotContain("hud-value-dead");
    }

    [Test]
    public async Task HeadingNotConfirmedYet_ShowsTheStaleMark()
    {
        using var ctx = new Bunit.BunitContext();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow);
        var data = new NavigationData(time);
        data.BeginSubscription();
        var cut = Render(ctx, data, time);
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));
        await Assert.That(cut.Find(".compass-dial").ClassList).DoesNotContain("hud-value-dead");

        data.Apply("navigation.headingTrue", 0.7, TestClock.FixedUtcNow.Ticks, "compass");
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));

        await Assert.That(cut.Find(".compass-dial").ClassList).Contains("hud-value-dead");
    }

    [Test]
    public async Task RouteTurnedRound_ChangesTheSnapshot()
    {
        // The direction decides whether the next waypoint's forecast shows.
        var data = new NavigationData(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow));
        using var avg = AveragesOf(data, TestClock.New());
        data.ApplyBool("navigation.course.activeRoute.reverse", false);
        var before = HudSnapshot.From(data, avg, Live(), TestClock.FixedUtcNow);

        data.ApplyBool("navigation.course.activeRoute.reverse", true);

        await Assert.That(HudSnapshot.From(data, avg, Live(), TestClock.FixedUtcNow)).IsNotEqualTo(before);
    }

    // --- Depth staleness ---

    [Test]
    [Arguments(20, "No live depth")]
    [Arguments(60, "Depth lost")]
    public async Task Depth_WithoutRecentUpdates_SaysSo(int ageSeconds, string badge)
    {
        using var ctx = new Bunit.BunitContext();
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var clock = new ClockHolder(now);
        var data = new NavigationData(new DelegateTimeProvider(clock.Get));
        data.Apply("environment.depth.belowTransducer", 3.2);
        clock.Now = now.AddSeconds(ageSeconds);
        data.RefreshFreshness();
        var cut = Render(ctx, data);

        var depthLabel = cut.Find(".hud-stack-bl .hud-label").TextContent;
        await Assert.That(depthLabel).Contains(badge);
    }

    private sealed class ClockHolder
    {
        public DateTime Now { get; set; }
        public ClockHolder(DateTime now) { Now = now; }
        public DateTime Get() => Now;
    }

    // ---- SOG card: STW row + Drift/VMG/XTE removal ----

    [Test]
    public async Task Expanded_TopLeft_Shows_Stw_Row_When_Published()
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        // 5.4 kn = ~2.78 m/s. Format.Speed renders with 1 decimal so
        // we assert on the digit pair the helm actually reads.
        data.Apply("navigation.speedThroughWater", 2.78);
        var cut = Render(ctx, data);

        cut.Find(".hud-stack-tl .hud-card").Click();

        var extras = cut.Find(".hud-stack-tl .hud-extra").TextContent;
        await Assert.That(extras).Contains("STW");
        await Assert.That(extras).Contains("5.4");
    }

    [Test]
    public async Task Expanded_TopLeft_Hides_Stw_Row_When_Absent()
    {
        // Installs without a paddlewheel / sonic-log leave the STW row
        // dormant rather than rendering a "--" placeholder.
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        var cut = Render(ctx, data);

        cut.Find(".hud-stack-tl .hud-card").Click();

        var extras = cut.Find(".hud-stack-tl .hud-extra").TextContent;
        await Assert.That(extras.Contains("STW")).IsFalse();
    }

    [Test]
    public async Task Expanded_TopLeft_Does_Not_Show_Vmg_Drift_Xte()
    {
        // VMG lives on the Route detail card (single source of truth),
        // Drift lives on the HDG card, XTE lives on the HDG card next to
        // the heading reference it relates to. The SOG card stays focused
        // on speed + position.
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("navigation.headingTrue", 90.0 * System.Math.PI / 180);
        data.Apply("navigation.courseOverGroundTrue", 100.0 * System.Math.PI / 180);
        data.Apply("navigation.course.calcValues.velocityMadeGood", 2.5);
        data.Apply("navigation.course.calcValues.crossTrackError", 35.0);
        var cut = Render(ctx, data);

        cut.Find(".hud-stack-tl .hud-card").Click();

        var extras = cut.Find(".hud-stack-tl .hud-extra").TextContent;
        await Assert.That(extras.Contains("VMG")).IsFalse();
        await Assert.That(extras.Contains("Drift")).IsFalse();
        await Assert.That(extras.Contains("XTE")).IsFalse();
    }

    // ---- HDG card: alternate heading reference, AP target ----

    [Test]
    [Arguments("navigation.headingMagnetic", 80.0, "navigation.headingTrue", 88.0, true, "88", "T")]
    [Arguments("navigation.headingTrue", 100.0, "navigation.headingMagnetic", 108.0, false, "108", "M")]
    public async Task Expanded_BottomRight_Shows_The_Other_Heading(
        string primaryPath, double primaryDeg, string otherPath, double otherDeg, bool magnetic, string value, string reference)
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply(primaryPath, primaryDeg * System.Math.PI / 180);
        data.Apply(otherPath, otherDeg * System.Math.PI / 180);
        data.PreferMagneticHeading = magnetic;
        var cut = Render(ctx, data);

        cut.Find(".hud-stack-br .hud-card").Click();

        var altRow = cut.FindAll(".hud-stack-br .hud-extra .hud-extra-row")[0];
        await Assert.That(altRow.QuerySelector(".hud-extra-k")!.TextContent.Trim()).IsEqualTo("HDG");
        var altValue = altRow.QuerySelector(".hud-extra-v")!;
        await Assert.That(altValue.TextContent).Contains(value);
        await Assert.That(altValue.QuerySelector(".hud-unit")!.TextContent.Trim()).IsEqualTo(reference);
    }

    [Test]
    public async Task Expanded_BottomRight_Does_Not_Show_Xte()
    {
        // XTE lives on the route card alongside DTW / BRG / VMG
        // (single source of truth for active-course numbers), not on
        // the HDG card. Pin it so a change can't silently add it here
        // and duplicate the readout.
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("navigation.course.calcValues.crossTrackError", 42.0);
        var cut = Render(ctx, data);

        cut.Find(".hud-stack-br .hud-card").Click();

        var extras = cut.Find(".hud-stack-br .hud-extra").TextContent;
        await Assert.That(extras.Contains("XTE")).IsFalse();
    }

    [Test]
    public async Task Expanded_BottomRight_Shows_Ap_Target_Magnetic_When_Published()
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.ApplyString("steering.autopilot.state", "auto");
        // 90 deg magnetic target.
        data.Apply("steering.autopilot.target.headingMagnetic", 90.0 * System.Math.PI / 180);
        var cut = Render(ctx, data);

        cut.Find(".hud-stack-br .hud-card").Click();

        // Label drops the T/M suffix; the .hud-unit chip after the
        // value carries the reference (so the degree sign stays white
        // while the M dims to muted unit colour).
        var rows = cut.FindAll(".hud-stack-br .hud-extra .hud-extra-row");
        AngleSharp.Dom.IElement? apTgt = null;
        foreach (var r in rows)
        {
            var k = r.QuerySelector(".hud-extra-k")?.TextContent.Trim();
            var u = r.QuerySelector(".hud-extra-v .hud-unit")?.TextContent.Trim();
            if (k == "AP tgt" && u == "M") { apTgt = r; break; }
        }
        await Assert.That(apTgt).IsNotNull();
        await Assert.That(apTgt!.QuerySelector(".hud-extra-v")!.TextContent).Contains("90");
    }

    // ---- Anchor bearing source ----
    // BuildAnchorSnapshot computes the bearing client-side via
    // GeoMath.BearingDeg from anchor + own-ship lat/lon. Pin the
    // happy path (renders) and the no-GPS case (hides) so a refactor
    // that swaps the source can't silently regress.

    [Test]
    public async Task BuildAnchorSnapshot_RendersBearingNeedle_WhenLatLonAvailable()
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.ApplyAnchorPosition(0.0, 0.0);
        data.Apply("navigation.anchor.maxRadius", 30.0);
        data.ApplyPosition(0.001, 0.0);     // boat slightly north of anchor

        var cut = Render(ctx, data);

        await Assert.That(cut.FindAll(".anchor-bearing").Count).IsEqualTo(1);
        // Boat due north of the anchor: the bearing back to it is due south.
        await Assert.That(cut.Find(".anchor-bearing-value").TextContent).Contains("180");
    }

    [Test]
    public async Task BuildAnchorSnapshot_HidesNeedle_WhenOwnShipPositionMissing()
    {
        // No GPS fix on own-ship - the HUD gives a null bearing and
        // the needle hides.
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.ApplyAnchorPosition(0.0, 0.0);
        data.Apply("navigation.anchor.maxRadius", 30.0);
        // No ApplyPosition for own-ship - the HUD gives a null bearing.

        var cut = Render(ctx, data);

        await Assert.That(cut.FindAll(".anchor-panel").Count).IsEqualTo(1);
        await Assert.That(cut.FindAll(".anchor-incomplete").Count).IsEqualTo(0);
        await Assert.That(cut.FindAll(".anchor-bearing").Count).IsEqualTo(0);
    }

    [Test]
    public async Task BuildAnchorSnapshot_IncompleteCard_WhenPinWithoutRadius()
    {
        // Dropped, radius not set (step 2 forgotten): the HUD must show
        // the amber "NOT active" card, not hide the anchor entirely.
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.ApplyAnchorPosition(0.0, 0.0);
        data.ApplyPosition(0.001, 0.0);

        var cut = Render(ctx, data);

        await Assert.That(cut.FindAll(".anchor-panel.anchor-incomplete").Count).IsEqualTo(1);
        await Assert.That(cut.Find(".anchor-incomplete-hint").TextContent).Contains("NOT active");
        await Assert.That(cut.FindAll(".anchor-info-row").Count).IsEqualTo(0);
    }

    [Test]
    public async Task BuildAnchorSnapshot_NoCard_WithoutPin()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, new NavigationData(TestClock.New()));
        await Assert.That(cut.FindAll(".anchor-panel").Count).IsEqualTo(0);
    }

    // --- ANCHOR TIDE hint ---

    [Test]
    [Arguments("environment.tide.heightNow", "No tide data")]
    [Arguments("environment.tide.heightLow", "No low water ahead")]
    [Arguments("environment.depth.belowTransducer", "No depth on Signal K")]
    [Arguments("design.draft.current", "No boat draught on Signal K")]
    [Arguments(null, null)]
    public async Task AnchorCard_SaysWhatAnchorTideLacks(string? lacking, string? hint)
    {
        // "Show tide" is off: that hides the tide readouts, not the alarm.
        using var ctx = new Bunit.BunitContext();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow);
        var data = new NavigationData(time);
        data.ApplyAnchorPosition(54.0, 11.0);
        data.Apply("navigation.anchor.maxRadius", 40.0);
        foreach (var (path, value) in new[]
        {
            ("environment.tide.heightNow", 0.8), ("environment.tide.heightLow", 0.1),
            ("environment.depth.belowTransducer", 4.0), ("design.draft.current", 1.5),
        })
        {
            if (path != lacking) data.Apply(path, value);
        }
        data.ApplyString("environment.tide.timeLow",
            TestClock.FixedUtcNow.AddHours(2).ToString("o", System.Globalization.CultureInfo.InvariantCulture));

        var cut = Render(ctx, data, time);
        cut.Render(p => p.Add(x => x.TideVisible, false));

        var hints = cut.FindAll(".anchor-panel .rule-dormant-hint");
        if (hint is null) await Assert.That(hints).IsEmpty();
        else await Assert.That(hints.Single().TextContent).Contains(hint);
    }

    // --- Tide turn ---

    [Test]
    [Arguments(3.0, 9.0, "flooding")]
    [Arguments(9.0, 3.0, "ebbing")]
    [Arguments(null, null, null)]   // a server that sends only the height
    [Arguments(-8.0, -2.0, null)]   // both turns passed
    public async Task TidePhase_IsNamedOnlyWithATurnAhead(double? hoursToHigh, double? hoursToLow, string? phase)
    {
        using var ctx = new Bunit.BunitContext();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow);
        var data = new NavigationData(time);
        data.Apply("environment.tide.heightNow", 0.8);
        foreach (var (path, hours) in new[] { ("timeHigh", hoursToHigh), ("timeLow", hoursToLow) })
        {
            if (hours is double h)
                data.ApplyString("environment.tide." + path,
                    TestClock.FixedUtcNow.AddHours(h).ToString("o", System.Globalization.CultureInfo.InvariantCulture));
        }
        var cut = Render(ctx, data, time);
        cut.Find(".hud-stack-bl .hud-card").Click();

        var shown = cut.FindAll(".hud-stack-bl .hud-extra-row")
            .SingleOrDefault(r => r.QuerySelector(".hud-extra-k")!.TextContent == "Phase")
            ?.QuerySelector(".hud-extra-v")!.TextContent;
        await Assert.That(shown).IsEqualTo(phase);
        await Assert.That(cut.FindAll(".depth-tide-arrow").SingleOrDefault()?.GetAttribute("aria-label"))
            .IsEqualTo(phase);
    }

    // --- Depth threshold tint ---

    [Test]
    [Arguments(null, null, 2.0, true)]    // only below-surface: SHALLOW reads it
    [Arguments(5.0, 2.0, null, false)]    // keel above the threshold: the transducer is not judged
    public async Task DepthThreshold_IsTintedByTheDepthShallowReads(
        double? belowKeel, double? belowTransducer, double? belowSurface, bool tinted)
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        if (belowKeel is double k) data.Apply("environment.depth.belowKeel", k);
        if (belowTransducer is double t) data.Apply("environment.depth.belowTransducer", t);
        if (belowSurface is double s) data.Apply("environment.depth.belowSurface", s);

        var cut = Render(ctx, data);
        cut.Render(p => p.Add(x => x.DepthAlarmThreshold, 3));

        await Assert.That(cut.Find(".hud-threshold").ClassList.Contains("threshold-active")).IsEqualTo(tinted);
    }

    [Test]
    public async Task Refresh_BelowSurfaceOnlyDepthChange_Repaints()
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("environment.depth.belowSurface", 4.0);
        var cut = Render(ctx, data);
        cut.Render(p => p.Add(x => x.DepthAlarmThreshold, 3));
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));

        data.Apply("environment.depth.belowSurface", 2.0);
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));

        await Assert.That(cut.FindAll(".threshold-active").Count).IsEqualTo(1);
    }

    // - RefreshAsync (page-independent repaint) -----------------------

    /// <summary>The page's values on a plain tick: nothing under way, no
    /// arrival circle, the default format and units.</summary>
    internal static HudLiveInputs Live(
        double? heading = null, UnitSystem? units = null, CoordinateFormat format = CoordinateFormat.Ddm) => new(
        LastHeading: heading is double h ? new DirectionReading(h, NorthReference.True) : null, AnchorDragging: false, DepthTrendMetersPerMinute: null,
        WaypointArrivalRadiusMeters: 0, CourseStopping: false, ActiveRouteDistanceTotal: null,
        PositionFormat: format, Units: units ?? UnitSystem.NauticalMetric);

    [Test]
    public async Task Refresh_SnapshotUnchanged_DoesNotRepaint()
    {
        // Sensor noise below the HUD's display precision must not cost
        // a render (0.03 kn of SOG jitter, 0.1 deg of heading wobble).
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("navigation.speedOverGround", 2.50);
        var cut = Render(ctx, data);
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live(1.000)));
        int before = cut.RenderCount;

        data.Apply("navigation.speedOverGround", 2.51);
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live(1.002)));

        await Assert.That(cut.RenderCount).IsEqualTo(before);
    }

    [Test]
    public async Task Refresh_VisibleChange_Repaints()
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("navigation.speedOverGround", 2.5);
        var cut = Render(ctx, data);
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));
        int before = cut.RenderCount;

        data.Apply("navigation.speedOverGround", 3.5);
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));

        await Assert.That(cut.RenderCount).IsGreaterThan(before);
    }

    [Test]
    public async Task HudSnapshot_QuantisesNullAndNonFiniteToSentinel()
    {
        await Assert.That(HudSnapshot.Q(null, 2)).IsEqualTo(long.MinValue);
        await Assert.That(HudSnapshot.Q(double.NaN, 2)).IsEqualTo(long.MinValue);
        await Assert.That(HudSnapshot.Q(1.004, 2)).IsEqualTo(HudSnapshot.Q(1.0, 2));
        await Assert.That(HudSnapshot.Q(1.006, 2)).IsNotEqualTo(HudSnapshot.Q(1.0, 2));
    }

    [Test]
    public async Task Refresh_BelowKeelOnlyDepthChange_Repaints()
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.Apply("environment.depth.belowKeel", 4.0);
        var cut = Render(ctx, data);
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));

        data.Apply("environment.depth.belowKeel", 2.0);
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));

        await Assert.That(cut.Markup).Contains("2.0");
    }

    [Test]
    public async Task Refresh_SilentDepthSensor_ShowsDeadBadge()
    {
        using var ctx = new Bunit.BunitContext();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow);
        var data = new NavigationData(time);
        data.Apply("environment.depth.belowTransducer", 4.0);
        var cut = Render(ctx, data, time);
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));

        time.Advance(TimeSpan.FromSeconds(31));
        data.RefreshFreshness();
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));

        await Assert.That(cut.FindAll(".hud-dead-badge").Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("navigation.position", "pos")]
    [Arguments("navigation.speedThroughWater", "stw")]
    [Arguments("steering.rudderAngle", "rudder")]
    [Arguments("environment.tide.stationDistance", "dist")]
    [Arguments("environment.tide.timeHigh", "time")]
    public async Task HudSnapshot_ChangesWithFieldsOutsideTheOldGate(string path, string kind)
    {
        var data = new NavigationData(TestClock.New());
        var avg = new StubNavigationAverages();
        var now = TestClock.FixedUtcNow;
        var before = HudSnapshot.From(data, avg, Live(), now);

        if (kind == "pos")
            data.ApplyPosition(47.0, 8.0);
        else if (kind == "dist")
            data.Apply(path, 42_000.0);
        else if (kind == "time")
            data.ApplyString(path, "2030-01-01T12:00:00Z");
        else
            data.Apply(path, 0.5);

        await Assert.That(HudSnapshot.From(data, avg, Live(), now)).IsNotEqualTo(before);
    }

    // Another tide of the same day: only the time, or the height, tells.
    [Test]
    public async Task HudSnapshot_ChangesWhenTheTideDoes()
    {
        var data = new NavigationData(TestClock.New());
        var avg = new StubNavigationAverages();
        HudSnapshot Shown() => HudSnapshot.From(data, avg, Live(), TestClock.FixedUtcNow);
        data.ApplyString("environment.tide.timeHigh", "2030-01-01T12:00:00Z");
        data.Apply("environment.tide.heightHigh", 3.0);
        var first = Shown();

        data.ApplyString("environment.tide.timeHigh", "2030-01-01T18:00:00Z");
        var later = Shown();
        data.Apply("environment.tide.heightHigh", 4.0);

        await Assert.That(later).IsNotEqualTo(first);
        await Assert.That(Shown()).IsNotEqualTo(later);
    }

    [Test]
    public async Task HudSnapshot_MinuteBucket_OnlyTicksWhileClockDrivenContentShows()
    {
        var data = new NavigationData(TestClock.New());
        var avg = new StubNavigationAverages();
        var t0 = TestClock.FixedUtcNow;
        var t1 = t0.AddMinutes(1);

        await Assert.That(HudSnapshot.From(data, avg, Live(), t1))
            .IsEqualTo(HudSnapshot.From(data, avg, Live(), t0));

        data.Apply("environment.tide.heightNow", 1.2);
        await Assert.That(HudSnapshot.From(data, avg, Live(), t1))
            .IsNotEqualTo(HudSnapshot.From(data, avg, Live(), t0));
        // Within a minute nothing of it moves.
        await Assert.That(HudSnapshot.From(data, avg, Live(), t0.AddSeconds(59)))
            .IsEqualTo(HudSnapshot.From(data, avg, Live(), t0));
    }

    /// <summary>The race card shows the smoothed log, and which speed it is as
    /// soon as the boat is known to have a log.</summary>
    [Test]
    public async Task HudSnapshot_ChangesWithTheSpeedOfTheRaceCard()
    {
        var data = new NavigationData(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow));
        var now = TestClock.FixedUtcNow;
        var before = HudSnapshot.From(data, new StubNavigationAverages(), Live(), now);
        await Assert.That(HudSnapshot.From(data, new StubNavigationAverages { StwMean30Sec = 3 }, Live(), now)).IsNotEqualTo(before);

        data.BeginSubscription();
        data.Apply("navigation.speedThroughWater", 3.0, now.Ticks, "log");
        await Assert.That(data.SpeedThroughWater).IsNull();
        await Assert.That(HudSnapshot.From(data, new StubNavigationAverages(), Live(), now)).IsNotEqualTo(before);
    }

    // --- Race card ---

    private static async Task<IRenderedComponent<MapHud>> RenderRaceAsync(Bunit.BunitContext ctx, NavigationData data,
        TimeProvider time, INavigationAverages? averages = null)
    {
        // 10 kn at every angle.
        var polar = new PolarService(new InMemoryKv(), Microsoft.Extensions.Logging.Abstractions.NullLogger<PolarService>.Instance);
        await polar.ImportAsync("TWA,10\n40,10\n150,10");
        var cut = Render(ctx, data, time, averages: averages);
        cut.Render(p => p.Add(x => x.Polar, polar).Add(x => x.SailingMode, "race"));
        return cut;
    }

    private static string RaceRow(IRenderedComponent<MapHud> cut, string key) =>
        cut.FindAll(".race-panel .race-row, .race-panel .race-opt")
            .Single(r => r.QuerySelector(".race-k")!.TextContent.Trim().StartsWith(key, StringComparison.Ordinal))
            .TextContent;

    [Test]
    public async Task RaceCard_ComparesTheSmoothedLogWithThePolar_AndASilentOneGivesDashes()
    {
        using var ctx = new Bunit.BunitContext();
        var (data, time) = LiveBoat();
        data.Apply("navigation.speedThroughWater", 1.0);
        var cut = await RenderRaceAsync(ctx, data, time,
            new StubNavigationAverages { StwMean30Sec = Unit.Knots.ToSi(9.6) });

        await Assert.That(RaceRow(cut, "TWA")).Contains("52");
        await Assert.That(RaceRow(cut, "Target")).Contains("10.0kn");
        await Assert.That(RaceRow(cut, "BSP")).Contains("9.6kn").And.Contains("96%");
        await Assert.That(cut.FindAll(".race-panel .race-row.depth-ok").Count).IsEqualTo(1);
        await Assert.That(RaceRow(cut, "Opt TWA")).Contains("40").And.Contains("-12");

        data.Apply("navigation.speedThroughWater", OnaPlotter.Models.DeltaValue.Null);
        cut.Render();
        await Assert.That(RaceRow(cut, "BSP")).Contains("--").And.Contains("No live STW").And.DoesNotContain("%");
        await Assert.That(RaceRow(cut, "Target")).Contains("10.0kn");
    }

    [Test]
    public async Task RaceCard_WithoutALog_NamesSog()
    {
        using var ctx = new Bunit.BunitContext();
        var (data, time) = LiveBoat();
        var cut = await RenderRaceAsync(ctx, data, time);

        await Assert.That(RaceRow(cut, "SOG")).Contains("5.8kn").And.Contains("58%");
    }

    [Test]
    public async Task RaceCard_SteersBySmoothedWind()
    {
        using var ctx = new Bunit.BunitContext();
        var (data, time) = LiveBoat();
        var cut = await RenderRaceAsync(ctx, data, time, new StubNavigationAverages
        {
            TwaMean30Sec = 100 * GeoMath.DegToRad,
            TwsMean1Min = Unit.Knots.ToSi(10),
        });

        await Assert.That(RaceRow(cut, "TWA")).Contains("100");
    }

    [Test]
    public async Task RaceCard_NeedsRaceModeAndAPolar()
    {
        using var ctx = new Bunit.BunitContext();
        var (data, time) = LiveBoat();
        var cut = await RenderRaceAsync(ctx, data, time);
        await Assert.That(cut.FindAll(".hud-stack-br > .race-panel").Count).IsEqualTo(1);

        cut.Render(p => p.Add(x => x.SailingMode, "cruise"));
        await Assert.That(cut.FindAll(".race-panel")).IsEmpty();

        cut.Render(p => p.Add(x => x.SailingMode, "race").Add(x => x.Polar, new PolarService(
            new InMemoryKv(), Microsoft.Extensions.Logging.Abstractions.NullLogger<PolarService>.Instance)));
        await Assert.That(cut.FindAll(".race-panel")).IsEmpty();
    }

    // --- Tide station distance ---

    [Test]
    [Arguments(10_490.0, 10_510.0, true)]    // "10 km" -> "11 km": repaint
    [Arguments(10_510.0, 10_590.0, false)]   // both "11 km": no repaint
    [Arguments(4_240.0, 4_260.0, true)]      // "4.2 km" -> "4.3 km"
    [Arguments(9_990.0, 10_000.0, true)]     // "10.0 km" -> "10 km"
    public async Task HudSnapshot_StationDistance_FollowsDisplayedText(double from, double to, bool changes)
    {
        var data = new NavigationData(TestClock.New());
        var avg = new StubNavigationAverages();
        var now = TestClock.FixedUtcNow;
        data.Apply("environment.tide.stationDistance", from);
        var before = HudSnapshot.From(data, avg, Live(), now);
        data.Apply("environment.tide.stationDistance", to);
        var after = HudSnapshot.From(data, avg, Live(), now);
        await Assert.That(after.Equals(before)).IsEqualTo(!changes);
    }

    private static (NavigationData Data, Microsoft.Extensions.Time.Testing.FakeTimeProvider Time) TideData(double? stationDistance)
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow);
        var data = new NavigationData(time);
        data.Apply("environment.depth.belowTransducer", 4.0);
        data.Apply("environment.tide.heightNow", 0.8);
        data.Apply("environment.tide.heightLow", 0.1);
        data.ApplyString("environment.tide.timeLow",
            TestClock.FixedUtcNow.AddHours(2).ToString("o", System.Globalization.CultureInfo.InvariantCulture));
        data.ApplyString("environment.tide.stationName", "Eleuthera Island, east coast");
        if (stationDistance is double d) data.Apply("environment.tide.stationDistance", d);
        return (data, time);
    }

    [Test]
    public async Task Tide_FarStation_FlagsRowAndShowsDistance()
    {
        // Boat in the Exumas, prediction from a station 42 km away.
        using var ctx = new Bunit.BunitContext();
        var (data, time) = TideData(42_000);
        var cut = Render(ctx, data, time);

        var row = cut.Find(".depth-tide-row");
        await Assert.That(row.ClassList.Contains("tide-far")).IsTrue();
        await Assert.That(cut.FindAll(".depth-tide-far").Count).IsEqualTo(1);
        await Assert.That(row.GetAttribute("title"))
            .IsEqualTo("Tide - Eleuthera Island, east coast \u00B7 42 km (far station, less reliable)");

        cut.Find(".hud-stack-bl .hud-card").Click();
        var extras = cut.Find(".hud-stack-bl .hud-extra").TextContent;
        await Assert.That(extras).Contains("Station dist");
        await Assert.That(extras).Contains("42 km");
    }

    [Test]
    public async Task Tide_NearStation_DistanceWithoutFlag()
    {
        using var ctx = new Bunit.BunitContext();
        var (data, time) = TideData(4_200);
        var cut = Render(ctx, data, time);

        await Assert.That(cut.Find(".depth-tide-row").ClassList.Contains("tide-far")).IsFalse();
        await Assert.That(cut.FindAll(".depth-tide-far").Count).IsEqualTo(0);
        cut.Find(".hud-stack-bl .hud-card").Click();
        await Assert.That(cut.Find(".hud-stack-bl .hud-extra").TextContent).Contains("4.2 km");
    }

    [Test]
    public async Task Tide_NoStationDistance_NoDistanceNoFlag()
    {
        // signalk-tides-api publishes no distance: the HUD looks as before.
        using var ctx = new Bunit.BunitContext();
        var (data, time) = TideData(null);
        var cut = Render(ctx, data, time);

        var row = cut.Find(".depth-tide-row");
        await Assert.That(row.ClassList.Contains("tide-far")).IsFalse();
        await Assert.That(row.GetAttribute("title")).IsEqualTo("Tide - Eleuthera Island, east coast");
        cut.Find(".hud-stack-bl .hud-card").Click();
        await Assert.That(cut.Find(".hud-stack-bl .hud-extra").TextContent).DoesNotContain("Station dist");
    }

    // - Editing (route / polygon edit mode) ---------------------------
    // MapHud.Editing only brings in the depth + SOG strip; hiding the
    // stacks is app.css keyed on .map-container.editing (covered by
    // hud-layout.spec.js). These tests pin the strip and the markup the
    // CSS exemptions select on.

    private static NavigationData DataAtSog(double? sogMs)
    {
        var data = new NavigationData(TestClock.New());
        if (sogMs is double sog) data.Apply("navigation.speedOverGround", sog);
        data.Apply("environment.depth.belowTransducer", 6.4);
        return data;
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(2.5)]
    public async Task Editing_ShowsDepthAndSogStrip_AtRestAndUnderway(double sogMs)
    {
        // Planning at the dock or re-planning the next leg at ~5 kn: the
        // corner cards step aside, depth and SOG stay on screen.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, DataAtSog(sogMs), editing: true);

        var depth = cut.Find(".hud-safety-strip .hud-safety-depth");
        await Assert.That(depth.TextContent).Contains("6.4");
        // Same 3-8 m warning tint as the depth card.
        await Assert.That(depth.ClassList).Contains("depth-warn");
        await Assert.That(cut.Find(".hud-safety-strip .hud-safety-sog").TextContent)
            .Contains(Unit.Knots.Text(sogMs));
    }

    [Test]
    public async Task Editing_NoData_ShowsStripWithPlaceholders()
    {
        // No fix, no sounder yet: the strip still shows, with the same
        // placeholders as the cards.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, new NavigationData(TestClock.New()), editing: true);

        await Assert.That(cut.Find(".hud-safety-depth").TextContent).Contains(Unit.Missing);
        await Assert.That(cut.Find(".hud-safety-sog").TextContent).Contains(Unit.Knots.Text(null));
    }

    [Test]
    public async Task Editing_Strip_IsALabelledGroup_NotALiveRegion()
    {
        // A status / live region would announce every SOG tick; a group
        // gives the aria-label a role to attach to.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, DataAtSog(2.5), editing: true);

        var strip = cut.Find(".hud-safety-strip");
        await Assert.That(strip.GetAttribute("role")).IsEqualTo("group");
        await Assert.That(strip.GetAttribute("aria-live")).IsNull();
        await Assert.That(strip.GetAttribute("aria-label")).IsEqualTo("Depth and speed over ground");
    }

    [Test]
    public async Task Editing_DefaultHudOff_ShowsNoStrip()
    {
        // A helm who switched the default cards off reads depth from an
        // external display; editing doesn't add a readout they opted out of.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, DataAtSog(2.5), editing: true);
        cut.Render(p => p.Add(x => x.ShowDefaultHud, false));

        await Assert.That(cut.FindAll(".hud-safety-strip").Count).IsEqualTo(0);
    }

    [Test]
    public async Task Editing_DeadDepthSensor_StripShowsDeadBadge()
    {
        using var ctx = new Bunit.BunitContext();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow);
        var data = new NavigationData(time);
        data.Apply("navigation.speedOverGround", 2.5);
        data.Apply("environment.depth.belowTransducer", 4.0);
        time.Advance(TimeSpan.FromSeconds(31));
        data.RefreshFreshness();

        var cut = Render(ctx, data, time, editing: true);

        await Assert.That(cut.FindAll(".hud-safety-strip .hud-dead-badge").Count).IsEqualTo(1);
        await Assert.That(cut.Find(".hud-safety-depth").ClassList).Contains("hud-value-dead");
    }

    [Test]
    public async Task Editing_Ends_RemovesStrip_AndKeepsExpandedCard()
    {
        // Save / Cancel: the HUD comes back exactly as it was, including
        // the card the helm had expanded before editing.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, DataAtSog(2.5));
        cut.Find(".hud-stack-bl .hud-card").Click();
        await Assert.That(cut.FindAll(".hud-safety-strip").Count).IsEqualTo(0);

        cut.Render(p => p.Add(x => x.Editing, true));
        await Assert.That(cut.FindAll(".hud-safety-strip").Count).IsEqualTo(1);

        cut.Render(p => p.Add(x => x.Editing, false));
        await Assert.That(cut.FindAll(".hud-safety-strip").Count).IsEqualTo(0);
        await Assert.That(cut.Find(".hud-stack-bl .hud-card").ClassList).Contains("hud-panel-expanded");
    }

    [Test]
    public async Task Editing_Refresh_UpdatesStripSog()
    {
        // The per-tick refresh (no page re-render) keeps the strip live.
        using var ctx = new Bunit.BunitContext();
        var data = DataAtSog(0.0);
        var cut = Render(ctx, data, editing: true);
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));

        data.Apply("navigation.speedOverGround", 2.5);
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));

        await Assert.That(cut.Find(".hud-safety-sog").TextContent).Contains(Unit.Knots.Text(2.5));
    }

    [Test]
    public async Task AnchorDragging_AlarmCardIsDirectStackChild()
    {
        // app.css keeps a direct stack child carrying .anchor-alarm
        // visible while editing; pin that the drag alarm card matches.
        using var ctx = new Bunit.BunitContext();
        var data = DataAtSog(0.0);
        data.ApplyAnchorPosition(0.0, 0.0);
        data.Apply("navigation.anchor.maxRadius", 30.0);
        var cut = Render(ctx, data, editing: true);
        cut.Render(p => p.Add(x => x.Live, Live() with { AnchorDragging = true }));

        var stack = cut.Find(".hud-stack-bc");
        await Assert.That(stack.Children.Count(c => c.ClassList.Contains("anchor-alarm"))).IsEqualTo(1);
    }

    [Test]
    [Arguments("auto", true)]
    [Arguments("wind", true)]
    [Arguments("standby", false)]
    public async Task Autopilot_EngagedCardIsDirectStackChild(string state, bool engaged)
    {
        // app.css keeps an engaged autopilot card (.autopilot-panel.ap-engaged,
        // a direct stack child) visible while editing, so STANDBY stays on
        // screen when the boat is steering itself. A standby card hides.
        using var ctx = new Bunit.BunitContext();
        var data = DataAtSog(2.5);
        data.ApplyString("steering.autopilot.state", state);
        var cut = Render(ctx, data, editing: true);
        cut.Render(p => p.Add(x => x.ShowAutopilotHud, true));

        var stack = cut.Find(".hud-stack-br");
        var panels = stack.Children.Where(c => c.ClassList.Contains("autopilot-panel")).ToList();
        await Assert.That(panels.Count).IsEqualTo(1);
        await Assert.That(panels[0].ClassList.Contains("ap-engaged")).IsEqualTo(engaged);
        await Assert.That(panels[0].QuerySelector(".ap-mode-btn")!.TextContent.Trim()).IsEqualTo("Stby");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Autopilot_Editing_CompactCardKeepsOnlyStby(bool editing)
    {
        // While editing, the engaged card is lifted over the chart the helm
        // taps for waypoints: only state, target and Stby remain, so a
        // stray tap can't nudge the heading or change mode. Normal use
        // keeps the full card.
        using var ctx = new Bunit.BunitContext();
        var data = DataAtSog(2.5);
        data.ApplyString("steering.autopilot.state", "auto");
        data.Apply("steering.autopilot.target.headingTrue", 140.0 * System.Math.PI / 180);
        var cut = Render(ctx, data, editing: editing);
        cut.Render(p => p.Add(x => x.ShowAutopilotHud, true));

        var panel = cut.Find(".autopilot-panel");
        await Assert.That(panel.ClassList.Contains("ap-compact")).IsEqualTo(editing);
        await Assert.That(panel.QuerySelector(".ap-state")!.TextContent).IsEqualTo("AUTO");
        await Assert.That(panel.QuerySelector(".route-value")!.TextContent).Contains("140");
        var buttons = panel.QuerySelectorAll("button").Select(b => b.TextContent.Trim()).ToList();
        if (editing)
            await Assert.That(buttons).IsEquivalentTo(new[] { "Stby" });
        else
            await Assert.That(buttons).Contains("Auto");
    }

    // - Autopilot that fell silent ----------------------------------------

    private static (IRenderedComponent<MapHud> cut, NavigationData data, Microsoft.Extensions.Time.Testing.FakeTimeProvider time)
        RenderAutopilot(Bunit.BunitContext ctx, Action<NavigationData, Microsoft.Extensions.Time.Testing.FakeTimeProvider> feed,
            bool editing = false)
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow);
        var data = new NavigationData(time);
        feed(data, time);
        data.RefreshFreshness();
        var cut = Render(ctx, data, time, editing);
        cut.Render(p => p.Add(x => x.ShowAutopilotHud, true));
        return (cut, data, time);
    }

    /// <summary>"auto", 120 degrees and 5 degrees of rudder every second
    /// for 20 s, then nothing for 20.</summary>
    private static void AutoThenDead(NavigationData data, Microsoft.Extensions.Time.Testing.FakeTimeProvider time)
    {
        for (int i = 0; i < 20; i++)
        {
            long now = time.GetUtcNow().UtcTicks;
            data.ApplyString("steering.autopilot.state", "auto", now, "pilot");
            data.Apply("steering.autopilot.target.headingTrue", 120 * Math.PI / 180, now, "pilot");
            data.Apply("steering.rudderAngle", 5 * Math.PI / 180, now, "pilot");
            time.Advance(TimeSpan.FromSeconds(1));
        }
        time.Advance(TimeSpan.FromSeconds(20));
    }

    /// <summary>"auto" and 120 degrees said once, a minute ago.</summary>
    private static void AutoSaidOnce(NavigationData data, Microsoft.Extensions.Time.Testing.FakeTimeProvider time)
    {
        long now = time.GetUtcNow().UtcTicks;
        data.ApplyString("steering.autopilot.state", "auto", now, "pilot");
        data.Apply("steering.autopilot.target.headingTrue", 120 * Math.PI / 180, now, "pilot");
        time.Advance(TimeSpan.FromMinutes(1));
    }

    [Test]
    public async Task Autopilot_Dead_ShowsNoStateAndNoTarget_ButKeepsStby()
    {
        using var ctx = new Bunit.BunitContext();
        var (cut, _, _) = RenderAutopilot(ctx, AutoThenDead);
        var panel = cut.Find(".autopilot-panel");
        await Assert.That(panel.QuerySelector(".ap-state")!.TextContent).IsEqualTo("--");
        await Assert.That(panel.QuerySelector(".hud-stale-badge")!.TextContent).IsEqualTo("No live AP");
        await Assert.That(panel.QuerySelector(".route-value")).IsNull();
        await Assert.That(panel.ClassList.Contains("ap-engaged")).IsFalse();
        await Assert.That(panel.QuerySelectorAll(".ap-btn").All(b => b.HasAttribute("disabled"))).IsTrue();
        await Assert.That(panel.QuerySelectorAll(".ap-mode-btn").Select(b => b.TextContent.Trim()))
            .IsEquivalentTo(new[] { "Stby" });

        cut.Find(".hud-stack-br > .hud-card:not(.autopilot-panel)").Click();
        await Assert.That(HdgExtraValue(cut, "AP").TextContent).IsEqualTo("--");
        await Assert.That(HdgExtraValue(cut, "Rudder").TextContent).IsEqualTo("--");
    }

    [Test]
    public async Task Autopilot_LastReported_IsMarked_AndNotEngaged()
    {
        using var ctx = new Bunit.BunitContext();
        var (cut, data, _) = RenderAutopilot(ctx, AutoSaidOnce);
        var panel = cut.Find(".autopilot-panel");
        await Assert.That(panel.QuerySelector(".ap-state")!.TextContent).IsEqualTo("AUTO");
        await Assert.That(panel.QuerySelector(".hud-stale-badge")!.TextContent).IsEqualTo("Last reported");
        await Assert.That(panel.QuerySelector(".route-value")!.ClassList).Contains("hud-last-reported");
        await Assert.That(panel.ClassList.Contains("ap-engaged")).IsFalse();
        await Assert.That(panel.QuerySelectorAll(".active").Length).IsEqualTo(0);
        // The pilot may well be steering: it takes a nudge.
        await Assert.That(panel.QuerySelectorAll(".ap-btn").Any(b => b.HasAttribute("disabled"))).IsFalse();

        // It speaks again.
        data.ApplyString("steering.autopilot.state", "auto");
        data.Apply("steering.autopilot.target.headingTrue", 2.0);
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));
        panel = cut.Find(".autopilot-panel");
        await Assert.That(panel.ClassList).Contains("ap-engaged");
        await Assert.That(panel.QuerySelector(".hud-stale-badge")).IsNull();
        await Assert.That(panel.QuerySelector(".hud-last-reported")).IsNull();
    }

    // In auto the pilot holds what it last said; elsewhere only what it says now.
    [Test]
    [Arguments("auto", true)]
    [Arguments("route", false)]
    public async Task The_Compass_Card_Shows_The_Heading_Target_The_Pilot_Holds_Or_Says_Now(string mode, bool isOld)
    {
        using var ctx = new Bunit.BunitContext();
        var (cut, _, _) = RenderAutopilot(ctx, (data, time) =>
        {
            long now = time.GetUtcNow().UtcTicks;
            data.ApplyString("steering.autopilot.state", mode, now, "pilot");
            data.Apply("steering.autopilot.target.headingTrue", 120 * Math.PI / 180, now, "pilot");
            if (isOld) time.Advance(TimeSpan.FromMinutes(1));
        });

        cut.Find(".hud-stack-br > .hud-card:not(.autopilot-panel)").Click();

        var target = HdgExtraValue(cut, "AP tgt");
        await Assert.That(target.TextContent).Contains("120");
        await Assert.That(target.ClassList.Contains("hud-last-reported")).IsEqualTo(isOld);
    }

    [Test]
    [Arguments("wind")]
    [Arguments("route")]
    [Arguments("standby")]
    public async Task Autopilot_InAnotherMode_ShowsNoLastReportedHeadingTarget(string mode)
    {
        // The 120 degrees belong to the auto leg before.
        using var ctx = new Bunit.BunitContext();
        var (cut, _, _) = RenderAutopilot(ctx, (data, time) =>
        {
            AutoSaidOnce(data, time);
            data.ApplyString("steering.autopilot.state", mode, time.GetUtcNow().UtcTicks, "pilot");
        });
        await Assert.That(cut.Find(".autopilot-panel .ap-state").TextContent).IsEqualTo(mode.ToUpperInvariant());
        await Assert.That(cut.FindAll(".autopilot-panel .route-value").Count).IsEqualTo(0);
        cut.Find(".hud-stack-br > .hud-card:not(.autopilot-panel)").Click();
        await Assert.That(cut.FindAll(".hud-extra-k").Any(k => k.TextContent.Trim() is "AP tgt" or "HDG err")).IsFalse();
    }

    [Test]
    [Arguments("auto", true)]
    [Arguments("off-line", true)]
    [Arguments("standby", false)]
    public async Task Autopilot_ThatMaySteer_KeepsItsCardWhileEditing(string state, bool kept)
    {
        // app.css hides every card but .ap-engaged and .ap-unconfirmed.
        using var ctx = new Bunit.BunitContext();
        var (cut, _, _) = RenderAutopilot(ctx, (data, time) =>
        {
            data.ApplyString("steering.autopilot.state", state, time.GetUtcNow().UtcTicks, "pilot");
            time.Advance(TimeSpan.FromMinutes(1));
        }, editing: true);
        await Assert.That(cut.Find(".autopilot-panel").ClassList.Contains("ap-unconfirmed")).IsEqualTo(kept);
    }

    [Test]
    public async Task Autopilot_ThatRepeatedStandbyAndDied_KeepsItsCardWhileEditing()
    {
        // Nobody knows what it does now.
        using var ctx = new Bunit.BunitContext();
        var (cut, _, _) = RenderAutopilot(ctx, (data, time) =>
        {
            for (int i = 0; i < 20; i++)
            {
                data.ApplyString("steering.autopilot.state", "standby", time.GetUtcNow().UtcTicks, "pilot");
                time.Advance(TimeSpan.FromSeconds(1));
            }
            time.Advance(TimeSpan.FromMinutes(1));
        }, editing: true);
        await Assert.That(cut.Find(".autopilot-panel").ClassList).Contains("ap-unconfirmed");
    }

    // - Autopilot hold-to-engage ----------------------------------------

    /// <summary>Records every state and nudge the HUD asks the autopilot
    /// for.</summary>
    private sealed class RecordingAutopilot : IAutopilotApi
    {
        public List<string> States { get; } = [];
        public List<double> Nudges { get; } = [];
        public ApiResult Answer { get; set; } = ApiResult.Ok;
        /// <summary>Thrown instead of an <see cref="Answer"/>.</summary>
        public Exception? Fault { get; set; }
        public bool NoProvider { get; set; }
        public int ProviderQuestions { get; private set; }
        public Task<bool> HasNoProviderAsync(CancellationToken ct = default)
        {
            ProviderQuestions++;
            return Task.FromResult(NoProvider);
        }
        public Task<ApiResult> SetStateAsync(string state, CancellationToken ct = default)
        {
            lock (States) States.Add(state);
            return AnswerAsync();
        }
        public Task<ApiResult> AdjustHeadingAsync(double deltaDeg, CancellationToken ct = default)
        {
            Nudges.Add(deltaDeg);
            return AnswerAsync();
        }
        private Task<ApiResult> AnswerAsync() =>
            Fault is { } fault ? Task.FromException<ApiResult>(fault) : Task.FromResult(Answer);
    }

    private static (IRenderedComponent<MapHud> cut, RecordingAutopilot ap, Microsoft.Extensions.Time.Testing.FakeTimeProvider time)
        RenderStandbyAutopilot(Bunit.BunitContext ctx)
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow);
        ctx.Services.AddSingleton<IToastService, ToastService>();
        ctx.Services.AddSingleton<TimeProvider>(time);
        ctx.Services.AddSingleton<INavigationAverages, StubNavigationAverages>();
        var data = DataAtSog(2.5);
        data.ApplyString("steering.autopilot.state", "standby");
        var ap = new RecordingAutopilot();
        var cut = ctx.Render<MapHud>(p => p
            .Add(x => x.Data, data)
            .Add(x => x.Autopilot, ap)
            .Add(x => x.Live, Live())
            .Add(x => x.ShowAutopilotHud, true));
        return (cut, ap, time);
    }

    /// <summary>Lets a hold whose 600 ms passed run on. The fake clock
    /// posts it to the renderer's dispatcher while it advances, and the
    /// dispatcher works in order.</summary>
    private static Task SettleAsync(Bunit.BunitContext ctx) =>
        ctx.Renderer.Dispatcher.InvokeAsync(() => { });

    [Test]
    public async Task ApHold_HeldPastThreshold_EngagesMode()
    {
        // Control case for the test below: a 600 ms hold on Auto engages.
        using var ctx = new Bunit.BunitContext();
        var (cut, ap, time) = RenderStandbyAutopilot(ctx);

        await cut.InvokeAsync(() => cut.Find(".ap-engage-btn").PointerDown());
        time.Advance(TimeSpan.FromMilliseconds(700));
        await SettleAsync(ctx);

        await Assert.That(ap.States).IsEquivalentTo(new[] { "auto" });
    }

    [Test]
    public async Task ApHold_The_Bar_Fills_In_The_Time_The_Hold_Takes()
    {
        using var ctx = new Bunit.BunitContext();
        var (cut, ap, time) = RenderStandbyAutopilot(ctx);
        await Assert.That(cut.FindAll(".ap-engage-btn").Select(b => b.GetAttribute("style")!))
            .IsEquivalentTo(Enumerable.Repeat("--hold-ms: 600ms", 3));

        await cut.InvokeAsync(() => cut.Find(".ap-engage-btn").PointerDown());
        time.Advance(TimeSpan.FromMilliseconds(599));
        await SettleAsync(ctx);
        await Assert.That(ap.States).IsEmpty();
        time.Advance(TimeSpan.FromMilliseconds(1));
        await SettleAsync(ctx);

        await Assert.That(ap.States).IsEquivalentTo(new[] { "auto" });
    }

    [Test]
    [Arguments("Stby", 403, "Autopilot refused standby: no")]
    [Arguments("Stby", null, "Autopilot: no answer to standby. Check the pilot")]
    [Arguments("Stby while editing", 403, "Autopilot refused standby: no")]
    [Arguments("Auto", 403, "Autopilot refused auto: no")]
    [Arguments("+10", 403, "Autopilot refused +10°: no")]
    [Arguments("-1", null, "Autopilot: no answer to -1°. Check the pilot")]
    public async Task A_Command_The_Autopilot_Did_Not_Take_Is_Told_As_An_Error(string command, int? status, string told)
    {
        using var ctx = new Bunit.BunitContext();
        var (cut, ap, time) = RenderStandbyAutopilot(ctx);
        ap.Answer = ApiResult.Fail("no", status);
        if (command != "Auto") cut.Instance.Data.ApplyString("steering.autopilot.state", "auto");
        cut.Render(p => p.Add(x => x.Editing, command.EndsWith("editing")));

        await CommandAsync(ctx, cut, time, command.Split(' ')[0]);

        var toast = ctx.Services.GetRequiredService<IToastService>().Active.Single();
        await Assert.That((toast.Level, toast.Message)).IsEqualTo((ToastLevel.Error, told));
    }

    /// <summary>Holds "Auto" until it engages, or taps the button of that
    /// name.</summary>
    private static async Task CommandAsync(Bunit.BunitContext ctx, IRenderedComponent<MapHud> cut,
        Microsoft.Extensions.Time.Testing.FakeTimeProvider time, string label)
    {
        if (label != "Auto")
        {
            await cut.InvokeAsync(() => cut.FindAll(".ap-btn, .ap-mode-btn").Single(b => b.TextContent == label).Click());
            return;
        }
        await cut.InvokeAsync(() => cut.Find(".ap-engage-btn").PointerDown());
        time.Advance(TimeSpan.FromMilliseconds(700));
        await SettleAsync(ctx);
    }

    [Test]
    [Arguments("Auto", "auto")]
    [Arguments("Stby", "standby")]
    [Arguments("-1", "-1\u00B0")]
    public async Task A_Command_That_Fails_Unexpectedly_Is_Told_Like_One_Without_An_Answer(string label, string command)
    {
        using var ctx = new Bunit.BunitContext();
        var logs = new RecordingLoggerFactory();
        ctx.Services.AddSingleton<ILoggerFactory>(logs);
        var (cut, ap, time) = RenderStandbyAutopilot(ctx);
        if (label != "Auto") cut.Instance.Data.ApplyString("steering.autopilot.state", "auto");
        cut.Render(p => p.Add(x => x.Editing, false));
        ap.Fault = new InvalidOperationException("broken");

        await CommandAsync(ctx, cut, time, label);

        var toast = ctx.Services.GetRequiredService<IToastService>().Active.Single();
        await Assert.That((toast.Level, toast.Message))
            .IsEqualTo((ToastLevel.Error, $"Autopilot: no answer to {command}. Check the pilot"));
        await Assert.That(logs.Entries.Where(e => e.Level == LogLevel.Error).Select(e => e.Exception)).IsEquivalentTo([(Exception?)ap.Fault]);
    }

    [Test]
    [Arguments(500, "The server has no autopilot plugin", 1)]
    // It may have been carried out: the warning does not wait for a question.
    [Arguments(null, "Autopilot: no answer to standby. Check the pilot", 0)]
    public async Task A_Refusal_Of_A_Server_Without_A_Pilot_Plugin_Says_That(int? status, string told, int asked)
    {
        using var ctx = new Bunit.BunitContext();
        var (cut, ap, _) = RenderStandbyAutopilot(ctx);
        ap.Answer = ApiResult.Fail("Invalid Data supplied.", status);
        ap.NoProvider = true;

        await cut.InvokeAsync(() => cut.Find(".ap-mode-btn").Click());

        var toast = ctx.Services.GetRequiredService<IToastService>().Active.Single();
        await Assert.That((toast.Level, toast.Message, ap.ProviderQuestions)).IsEqualTo((ToastLevel.Error, told, asked));
    }

    [Test]
    public async Task ApHold_EditingStartsMidHold_DoesNotEngage()
    {
        // The helm presses Auto, then a route edit starts before 600 ms
        // (e.g. via the keyboard or a context-menu route). The compact card
        // drops the button, so its pointerup never arrives; the pending
        // hold must not engage the autopilot from a press that has ended.
        using var ctx = new Bunit.BunitContext();
        var (cut, ap, time) = RenderStandbyAutopilot(ctx);

        await cut.InvokeAsync(() => cut.Find(".ap-engage-btn").PointerDown());
        time.Advance(TimeSpan.FromMilliseconds(300));
        cut.Render(p => p.Add(x => x.Editing, true));
        time.Advance(TimeSpan.FromMilliseconds(400));
        await SettleAsync(ctx);

        await Assert.That(ap.States).IsEmpty();
        await Assert.That(cut.FindAll(".ap-engage-btn.holding").Count).IsEqualTo(0);
    }

    [Test]
    public async Task ApHold_AutopilotHudTurnedOffMidHold_DoesNotEngage()
    {
        // The helm presses Auto, then the autopilot card is switched off
        // in Settings (another tab or device) before 600 ms. The card and
        // its button leave, so the pointerup never reaches the hold.
        using var ctx = new Bunit.BunitContext();
        var (cut, ap, time) = RenderStandbyAutopilot(ctx);

        await cut.InvokeAsync(() => cut.Find(".ap-engage-btn").PointerDown());
        time.Advance(TimeSpan.FromMilliseconds(300));
        cut.Render(p => p.Add(x => x.ShowAutopilotHud, false));
        time.Advance(TimeSpan.FromMilliseconds(400));
        await SettleAsync(ctx);

        await Assert.That(ap.States).IsEmpty();
    }

    [Test]
    public async Task ApHold_AutopilotStateLostMidHold_DoesNotEngage()
    {
        // The autopilot's state path drops out (pilot powered down, its
        // NMEA source lost) while the helm holds Auto. The data tick
        // repaints the HUD without the card; nothing may engage.
        using var ctx = new Bunit.BunitContext();
        var (cut, ap, time) = RenderStandbyAutopilot(ctx);

        await cut.InvokeAsync(() => cut.Find(".ap-engage-btn").PointerDown());
        time.Advance(TimeSpan.FromMilliseconds(300));
        cut.Instance.Data.ApplyString("steering.autopilot.state", null);
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));
        await Assert.That(cut.FindAll(".ap-engage-btn").Count).IsEqualTo(0);
        time.Advance(TimeSpan.FromMilliseconds(400));
        await SettleAsync(ctx);

        await Assert.That(ap.States).IsEmpty();
    }

    [Test]
    public async Task ApHold_AutopilotStateBlipsMidHold_DoesNotEngage()
    {
        // The state drops out for one tick and comes back before 600 ms.
        // The helm's release landed while the card was gone, so the
        // re-rendered button never saw it: the old press must not engage.
        using var ctx = new Bunit.BunitContext();
        var (cut, ap, time) = RenderStandbyAutopilot(ctx);

        await cut.InvokeAsync(() => cut.Find(".ap-engage-btn").PointerDown());
        time.Advance(TimeSpan.FromMilliseconds(200));
        cut.Instance.Data.ApplyString("steering.autopilot.state", null);
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));
        time.Advance(TimeSpan.FromMilliseconds(100));
        cut.Instance.Data.ApplyString("steering.autopilot.state", "standby");
        await cut.InvokeAsync(() => cut.Instance.RefreshAsync(Live()));
        await Assert.That(cut.FindAll(".ap-engage-btn").Count).IsEqualTo(3);
        time.Advance(TimeSpan.FromMilliseconds(400));
        await SettleAsync(ctx);

        await Assert.That(ap.States).IsEmpty();
        await Assert.That(cut.FindAll(".ap-engage-btn.holding").Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("onpointerup")]
    [Arguments("onpointerleave")]
    [Arguments("onpointercancel")]
    public async Task ApHold_ReleasedTooSoon_DoesNotEngage(string release)
    {
        using var ctx = new Bunit.BunitContext();
        var (cut, ap, time) = RenderStandbyAutopilot(ctx);

        await cut.InvokeAsync(() => cut.Find(".ap-engage-btn").PointerDown());
        await Assert.That(cut.FindAll(".ap-engage-btn.holding").Count).IsEqualTo(1);
        time.Advance(TimeSpan.FromMilliseconds(599));
        await cut.InvokeAsync(() => cut.Find(".ap-engage-btn")
            .TriggerEventAsync(release, new PointerEventArgs()));
        await Assert.That(cut.FindAll(".ap-engage-btn.holding").Count).IsEqualTo(0);
        time.Advance(TimeSpan.FromMilliseconds(100));
        await SettleAsync(ctx);

        await Assert.That(ap.States).IsEmpty();
    }

    [Test]
    public async Task ApHold_ReleasedJustAsTheTimeIsUp_DoesNotEngage()
    {
        // The timer has fired, but the renderer is busy and handles the
        // release first.
        using var ctx = new Bunit.BunitContext();
        var (cut, ap, time) = RenderStandbyAutopilot(ctx);
        await cut.InvokeAsync(() => cut.Find(".ap-engage-btn").PointerDown());

        await cut.InvokeAsync(() =>
        {
            var clock = new Thread(() => time.Advance(TimeSpan.FromMilliseconds(600)));
            clock.Start();
            clock.Join();
            cut.Find(".ap-engage-btn").PointerUp();
        });
        await SettleAsync(ctx);

        await Assert.That(ap.States).IsEmpty();
    }

    [Test]
    public async Task ApHold_StateLostButNotDrawnYet_DoesNotEngage()
    {
        using var ctx = new Bunit.BunitContext();
        var (cut, ap, time) = RenderStandbyAutopilot(ctx);

        await cut.InvokeAsync(() => cut.Find(".ap-engage-btn").PointerDown());
        cut.Instance.Data.ApplyString("steering.autopilot.state", null);
        time.Advance(TimeSpan.FromMilliseconds(600));
        await SettleAsync(ctx);

        await Assert.That(ap.States).IsEmpty();
    }

    [Test]
    public async Task ApHold_OnAnotherMode_EngagesOnlyThatOne()
    {
        using var ctx = new Bunit.BunitContext();
        var (cut, ap, time) = RenderStandbyAutopilot(ctx);

        await cut.InvokeAsync(() => cut.FindAll(".ap-engage-btn")[0].PointerDown());
        time.Advance(TimeSpan.FromMilliseconds(300));
        await cut.InvokeAsync(() => cut.FindAll(".ap-engage-btn")[1].PointerDown());
        time.Advance(TimeSpan.FromMilliseconds(600));
        await SettleAsync(ctx);

        await Assert.That(ap.States).IsEquivalentTo(new[] { "wind" });
        await Assert.That(cut.FindAll(".ap-engage-btn.holding").Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("-10", "10 degrees to port", -10.0)]
    [Arguments("-1", "1 degree to port", -1.0)]
    [Arguments("+1", "1 degree to starboard", 1.0)]
    [Arguments("+10", "10 degrees to starboard", 10.0)]
    public async Task ANudge_IsToldToTheHelm_AndNotSentToAPilotThatJustStoppedSteering(string label, string name, double sent)
    {
        using var ctx = new Bunit.BunitContext();
        var (cut, ap, _) = RenderStandbyAutopilot(ctx);
        cut.Instance.Data.ApplyString("steering.autopilot.state", "auto");
        cut.Render();
        var button = cut.FindAll(".ap-btn").Single(b => b.TextContent == label);
        await Assert.That(button.GetAttribute("aria-label")).IsEqualTo(name);

        await cut.InvokeAsync(() => button.Click());
        await Assert.That(ap.Nudges).IsEquivalentTo(new[] { sent });
        var toast = ctx.Services.GetRequiredService<IToastService>().Active.Single();
        await Assert.That((toast.Level, toast.Message)).IsEqualTo((ToastLevel.Info, $"Autopilot {label}°"));

        // The button is still enabled: the HUD has not drawn the standby yet.
        cut.Instance.Data.ApplyString("steering.autopilot.state", "standby");
        await cut.InvokeAsync(() => button.Click());
        await Assert.That(ap.Nudges.Count).IsEqualTo(1);
    }

    private static AngleSharp.Dom.IElement EngageButton(IRenderedComponent<MapHud> cut, string label) =>
        cut.FindAll(".ap-engage-btn").Single(b => b.TextContent == label);

    private static KeyboardEventArgs Key(string key, bool repeat = false) => new() { Key = key, Repeat = repeat };

    [Test]
    [Arguments(" ", "Auto", "auto")]
    [Arguments("Enter", "Wind", "wind")]
    [Arguments(" ", "Route", "route")]
    public async Task ApHold_AHeldKey_EngagesWhenTheTimeIsUp(string key, string label, string mode)
    {
        using var ctx = new Bunit.BunitContext();
        var (cut, ap, time) = RenderStandbyAutopilot(ctx);

        await cut.InvokeAsync(() => EngageButton(cut, label).KeyDown(Key(key)));
        await Assert.That(EngageButton(cut, label).ClassList).Contains("holding");
        time.Advance(TimeSpan.FromMilliseconds(500));
        // The repeats of the held key neither start the time again nor, once
        // it is up, a second hold.
        await cut.InvokeAsync(() => EngageButton(cut, label).KeyDown(Key(key, repeat: true)));
        await Assert.That(ap.States).IsEmpty();
        time.Advance(TimeSpan.FromMilliseconds(100));
        await SettleAsync(ctx);
        await Assert.That(ap.States).IsEquivalentTo(new[] { mode });
        await cut.InvokeAsync(() => EngageButton(cut, label).KeyDown(Key(key, repeat: true)));
        time.Advance(TimeSpan.FromMilliseconds(600));
        await SettleAsync(ctx);

        await Assert.That(ap.States).IsEquivalentTo(new[] { mode });
    }

    [Test]
    [Arguments("keyup")]
    [Arguments("blur")]
    public async Task ApHold_AKeyReleasedOrTheFocusGone_DoesNotEngage(string end)
    {
        using var ctx = new Bunit.BunitContext();
        var (cut, ap, time) = RenderStandbyAutopilot(ctx);

        await cut.InvokeAsync(() => EngageButton(cut, "Auto").KeyDown(Key(" ")));
        time.Advance(TimeSpan.FromMilliseconds(599));
        await cut.InvokeAsync(() =>
        {
            if (end == "keyup") EngageButton(cut, "Auto").KeyUp(Key(" "));
            else EngageButton(cut, "Auto").Blur();
        });
        await Assert.That(cut.FindAll(".ap-engage-btn.holding").Count).IsEqualTo(0);
        time.Advance(TimeSpan.FromMilliseconds(600));
        await SettleAsync(ctx);

        await Assert.That(ap.States).IsEmpty();
    }

    [Test]
    public async Task ApHold_OtherKeysAndTheBlurOfAnotherButton_DoNotTouchIt()
    {
        using var ctx = new Bunit.BunitContext();
        var (cut, ap, time) = RenderStandbyAutopilot(ctx);
        await cut.InvokeAsync(() => EngageButton(cut, "Auto").KeyDown(Key("Tab")));
        await Assert.That(cut.FindAll(".ap-engage-btn.holding").Count).IsEqualTo(0);

        // Auto has the focus from an earlier press; the press on Wind takes it.
        await cut.InvokeAsync(() => EngageButton(cut, "Wind").PointerDown());
        await cut.InvokeAsync(() => EngageButton(cut, "Auto").Blur());
        await cut.InvokeAsync(() => EngageButton(cut, "Wind").KeyUp(Key("Shift")));
        time.Advance(TimeSpan.FromMilliseconds(600));
        await SettleAsync(ctx);

        await Assert.That(ap.States).IsEquivalentTo(new[] { "wind" });
    }

    [Test]
    public async Task ApHold_DisposedMidHold_DoesNotEngage()
    {
        // The helm presses Auto and navigates away from the chart before
        // 600 ms: the HUD is torn down with the hold still pending.
        using var ctx = new Bunit.BunitContext();
        var (cut, ap, time) = RenderStandbyAutopilot(ctx);

        await cut.InvokeAsync(() => cut.Find(".ap-engage-btn").PointerDown());
        time.Advance(TimeSpan.FromMilliseconds(300));
        await ctx.DisposeComponentsAsync();
        time.Advance(TimeSpan.FromMilliseconds(400));
        await SettleAsync(ctx);

        await Assert.That(ap.States).IsEmpty();
    }

    [Test]
    public async Task WeatherCard_TopsTheBottomRightStack_WhenSwitchedOnAndAProviderIsThere()
    {
        using var ctx = new Bunit.BunitContext();
        var store = new OnaPlotter.Services.Weather.WeatherForecastStore();
        store.ApplyAvailability(WeatherAvailability.Available, "OpenMeteo");
        ctx.Services.AddSingleton(store);
        ctx.Services.AddSingleton<ISignalkClient>(new FakeSignalkClient());
        ctx.Services.AddSingleton<IToastService, ToastService>();
        ctx.Services.AddSingleton<TimeProvider>(TestClock.New());
        ctx.Services.AddSingleton<INavigationAverages, StubNavigationAverages>();
        var cut = ctx.Render<MapHud>(p => p
            .Add(x => x.Data, new NavigationData(TestClock.New()))
            .Add(x => x.Autopilot, new FakeAutopilot())
            .Add(x => x.Live, Live())
            .Add(x => x.ShowWeatherHud, true));

        var first = cut.Find(".hud-stack-br > .hud-card");
        await Assert.That(first.ClassList.Contains("hud-wx-card")).IsTrue();

        cut.Render(p => p.Add(x => x.ShowWeatherHud, false));
        await Assert.That(cut.FindAll(".hud-wx-card").Count).IsEqualTo(0);
    }

    [Test]
    public async Task NextWpForecast_HiddenOnceTheLegAdvances_WithoutANewForecast()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.Services.AddSingleton<IToastService, ToastService>();
        ctx.Services.AddSingleton<TimeProvider>(TestClock.New());
        ctx.Services.AddSingleton<INavigationAverages, StubNavigationAverages>();
        var data = new NavigationData(TestClock.New());
        data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r1");
        data.Apply("navigation.course.activeRoute.pointIndex", 1);
        data.ApplyCourseNextPointPosition(54.6, 11.3);
        var cut = ctx.Render<MapHud>(p => p
            .Add(x => x.Data, data)
            .Add(x => x.Autopilot, new FakeAutopilot())
            .Add(x => x.Live, Live())
            .Add(x => x.BigType, true));
        await cut.InvokeAsync(() => cut.Instance.SetNextWpForecast("/resources/routes/r1", false, 1, "Next WP 14:20"));
        await Assert.That(cut.Find(".route-wx-row").TextContent).IsEqualTo("Next WP 14:20");

        // Leg advance; the replacement forecast fetch failed, so nothing new
        // was pushed.
        data.Apply("navigation.course.activeRoute.pointIndex", 2);
        data.ApplyCourseNextPointPosition(54.7, 11.4);
        cut.Render();
        await Assert.That(cut.FindAll(".route-wx-row").Count).IsEqualTo(0);

        // Back on the leg, then turned round at the same index.
        data.Apply("navigation.course.activeRoute.pointIndex", 1);
        cut.Render();
        await Assert.That(cut.FindAll(".route-wx-row").Count).IsEqualTo(1);
        data.ApplyBool("navigation.course.activeRoute.reverse", true);
        cut.Render();
        await Assert.That(cut.FindAll(".route-wx-row").Count).IsEqualTo(0);
        data.ApplyBool("navigation.course.activeRoute.reverse", false);

        // Another route activated at the same index.
        data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r2");
        data.Apply("navigation.course.activeRoute.pointIndex", 1);
        cut.Render();
        await Assert.That(cut.FindAll(".route-wx-row").Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(null, "Next WP 14:20")]
    [Arguments("/resources/routes/r1", null)]
    public async Task NextWpForecast_WithoutARouteOrALine_IsTakenOff(string? href, string? line)
    {
        using var ctx = new Bunit.BunitContext();
        var data = new NavigationData(TestClock.New());
        data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/r1");
        data.ApplyCourseNextPointPosition(54.6, 11.3);
        var cut = Render(ctx, data);
        cut.Render(p => p.Add(x => x.BigType, true));
        await cut.InvokeAsync(() => cut.Instance.SetNextWpForecast("/resources/routes/r1", false, 1, "Next WP 14:20"));
        await Assert.That(cut.FindAll(".route-wx-row").Count).IsEqualTo(1);

        await cut.InvokeAsync(() => cut.Instance.SetNextWpForecast(href, false, 1, line));

        await Assert.That(cut.FindAll(".route-wx-row")).IsEmpty();
    }

    [Test]
    public async Task NextWpForecast_DrawsWhenAnyPartOfItIsNew()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, new NavigationData(TestClock.New()));
        Task Push(string href, bool reverse, int index, string line) =>
            cut.InvokeAsync(() => cut.Instance.SetNextWpForecast(href, reverse, index, line));
        await Push("/resources/routes/r1", false, 1, "Next WP 14:20");
        int drawn = cut.RenderCount;

        await Push("/resources/routes/r1", false, 1, "Next WP 14:20");
        await Assert.That(cut.RenderCount).IsEqualTo(drawn).Because("nothing is new");

        await Push("/resources/routes/r1", false, 1, "Next WP 14:30");
        await Assert.That(cut.RenderCount).IsGreaterThan(drawn).Because("another line");
        drawn = cut.RenderCount;
        await Push("/resources/routes/r1", false, 2, "Next WP 14:30");
        await Assert.That(cut.RenderCount).IsGreaterThan(drawn).Because("another waypoint");
        drawn = cut.RenderCount;
        await Push("/resources/routes/r1", true, 2, "Next WP 14:30");
        await Assert.That(cut.RenderCount).IsGreaterThan(drawn).Because("turned round");
        drawn = cut.RenderCount;
        await Push("/resources/routes/r2", true, 2, "Next WP 14:30");
        await Assert.That(cut.RenderCount).IsGreaterThan(drawn).Because("another route");
    }

    // --- The helm's units ------------------------------------------------------------

    [Test]
    public async Task InFeetAndMiles_NoFigureOfTheHudStaysInOnasOwnUnits()
    {
        using var ctx = new Bunit.BunitContext();
        var units = ctx.ShowIn(UnitSystem.ImperialUs);
        var (data, time) = LiveBoat();
        data.Apply("environment.depth.belowKeel", 3.0);
        data.Apply("navigation.speedThroughWater", 2.8);
        data.Apply("environment.tide.heightNow", 1.5);
        data.Apply("environment.tide.heightHigh", 3.0);
        data.ApplyString("environment.tide.timeHigh", TestClock.FixedUtcNow.AddHours(2).ToString("o"));
        data.Apply("environment.tide.stationDistance", 42_000);
        var cut = Render(ctx, data, time);
        cut.Render(p => p.Add(x => x.ExpandAllHud, true).Add(x => x.DepthAlarmThreshold, 3).Add(x => x.TideVisible, true)
            .Add(x => x.Live, Live() with { DepthTrendMetersPerMinute = -0.5 }));
        string text = cut.Find(".hud-stack-bl").TextContent;

        await Assert.That(text).Contains("9.8ft");
        await Assert.That(text).Contains("alarm <9.8ft");
        await Assert.That(text).Contains("1.6ft/min");
        await Assert.That(text).Contains("26 mi");
        await Assert.That(cut.Find(".hud-stack-tl").TextContent).Contains("6.7mph");
        await Assert.That(ShownUnits.InOnasOwnUnits(cut.Markup.Replace("30 s", ""))).IsEmpty();

        units.Set(UnitSystem.NauticalMetric);
        await Assert.That(cut.Find(".hud-stack-bl").TextContent).Contains("alarm <3.0m");
    }

    [Test]
    public async Task ADepthThatShowsAnotherTenthOfAFoot_Repaints_AndAChangeOfUnitsDoes()
    {
        var (data, time) = LiveBoat();
        using var avg = AveragesOf(data, time);
        HudSnapshot Shown(UnitSystem units) => HudSnapshot.From(data, avg, Live(units: units), TestClock.FixedUtcNow);
        data.Apply("environment.depth.belowKeel", 3.00);
        var (metres, feet) = (Shown(UnitSystem.NauticalMetric), Shown(UnitSystem.NauticalImperialUs));
        await Assert.That(metres).IsNotEqualTo(feet);

        data.Apply("environment.depth.belowKeel", 3.04);
        await Assert.That(Shown(UnitSystem.NauticalMetric)).IsEqualTo(metres);
        await Assert.That(Shown(UnitSystem.NauticalImperialUs)).IsNotEqualTo(feet).Because("9.8 ft has become 10.0 ft");
    }
}
