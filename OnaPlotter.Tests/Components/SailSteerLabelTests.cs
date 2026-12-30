using System.Globalization;
using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;
using static OnaPlotter.Utilities.DialLabel;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins what SailSteer draws around its layout (SailSteerLayoutTests): every
/// label is screen-upright (no text inside the rotating card or any other
/// turned group), stands at the mark it names in that mark's colour, and is
/// as wide as the layout takes it to be; the ticks, the no-go band and the
/// VMG meter.
/// </summary>
public class SailSteerLabelTests
{
    private const double Cx = 250;
    private const double Cy = 250;

    // Port tack close-hauled: TWA 45° port, apparent 26° port.
    private const double HeadingDeg = 85;
    private const double TwaDeg = -45;
    private const double AwaDeg = -26;
    private const double TwdDeg = HeadingDeg + TwaDeg;

    private const string PolarCsv =
        "TWA,6,8,10,12\n" +
        "45,4.0,5.0,5.5,5.8\n" +
        "60,4.5,5.5,6.0,6.3\n" +
        "90,5.0,6.0,6.5,6.8\n" +
        "135,4.8,5.8,6.2,6.5\n" +
        "170,4.8,5.8,6.2,6.5";

    private static readonly string[] CardLabels =
        ["N", "30", "60", "E", "120", "150", "S", "210", "240", "W", "300", "330"];

    /// <summary>True wind speed of every scene, in knots.</summary>
    private const double Tws = 8;

    private static double Rad(double deg) => deg * Math.PI / 180.0;

    /// <summary>Renders the page with heading, true and apparent wind,
    /// 5 kn SOG and the polar loaded, so the VMG meter and the tgt labels
    /// show. <paramref name="staleReadouts"/> lets the readout-only
    /// channels go past their stale threshold (TWS, AWS, SOG, COG: the
    /// corner readouts read "No live TW / AW / SOG / COG") while the
    /// direction and angle channels the wind labels are drawn from (TWD,
    /// TWA, AWA, heading) stay live. tgt and the VMG meter need a live TWS,
    /// so they are not drawn then.</summary>
    private static async Task<IRenderedComponent<SailSteer>> RenderAsync(BunitContext ctx, double? headingDeg,
        double twaDeg = TwaDeg, double awaDeg = AwaDeg, double? twdDeg = null,
        bool staleReadouts = false)
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var data = new NavigationData(time);
        if (headingDeg is double h) data.Apply("navigation.headingTrue", Rad(h));
        double twd = twdDeg ?? (((headingDeg ?? HeadingDeg) + twaDeg) % 360 + 360) % 360;
        data.Apply("environment.wind.directionTrue", Rad(twd));
        data.Apply("environment.wind.angleTrueWater", Rad(twaDeg));
        data.Apply("environment.wind.speedTrue", Tws / Unit.MsToKnots);
        data.Apply("environment.wind.angleApparent", Rad(awaDeg));
        data.Apply("navigation.speedOverGround", 5 / Unit.MsToKnots);
        if (staleReadouts)
        {
            data.Apply("environment.wind.speedApparent", 10 / Unit.MsToKnots);
            data.Apply("navigation.courseOverGroundTrue", Rad(110));
            time.Advance(InstrumentFreshness.WindStaleAfter + TimeSpan.FromSeconds(1));
            // Newer readings keep the label channels live.
            if (headingDeg is double hh) data.Apply("navigation.headingTrue", Rad(hh));
            data.Apply("environment.wind.directionTrue", Rad(twd));
            data.Apply("environment.wind.angleTrueWater", Rad(twaDeg));
            data.Apply("environment.wind.angleApparent", Rad(awaDeg));
            data.RefreshFreshness();
        }

        var signalk = new SignalkClient(
            baseUrl: new FakeBaseUrl(),
            loggerFactory: NullLoggerFactory.Instance,
            data: data,
            track: new TrackBuffer(TestClock.New()),
            ais: TestAis.Store(time),
            http: new HttpClient(),
            settings: new FakeSettings(),
            serverNotifs: new ServerNotificationStore(TestClock.New()),
            atons: TestAis.Atons(time),
            radarState: new RadarStateStore(time, new FakeBaseUrl()),
            time: time,
            tokens: new FakeTokens());
        var polar = new PolarService(new InMemoryKv(), NullLogger<PolarService>.Instance);
        await polar.ImportAsync(PolarCsv);

        ctx.Services.AddSingleton(signalk);
        ctx.Services.AddSingleton<IPolarService>(polar);
        ctx.Services.AddSingleton<TimeProvider>(TestClock.New());
        return ctx.Render<SailSteer>();
    }

    private static (double X, double Y) Anchor(IElement text) =>
        (double.Parse(text.GetAttribute("x")!, CultureInfo.InvariantCulture),
         double.Parse(text.GetAttribute("y")!, CultureInfo.InvariantCulture));

    /// <summary>Screen angle of a point, degrees clockwise from up, 0..360.</summary>
    private static double ScreenDeg((double X, double Y) p)
    {
        double deg = Math.Atan2(p.X - Cx, Cy - p.Y) * 180.0 / Math.PI;
        return (deg + 360) % 360;
    }

    private static double AngleGap(double a, double b)
    {
        double d = Math.Abs(((a - b) % 360 + 360) % 360);
        return Math.Min(d, 360 - d);
    }

    [Test]
    public async Task NoText_InsideATurnedGroup()
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, HeadingDeg);

        await Assert.That(cut.FindAll("g.sailsteer-compass text").Count).IsEqualTo(0);
        await Assert.That(cut.FindAll("svg.sailsteer-dial g[transform] text").Count).IsEqualTo(0);
        await Assert.That(cut.FindAll("svg.sailsteer-dial text[transform]").Count).IsEqualTo(0);
    }

    [Test]
    public async Task CardLabels_SitAtTheirBearingMinusHeading()
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, HeadingDeg);

        for (int i = 0; i < CardLabels.Length; i++)
        {
            var text = cut.FindAll("svg.sailsteer-dial text")
                .Single(t => t.TextContent == CardLabels[i] && t.ClassName?.StartsWith("sailsteer-cardinal") == true);
            // Anchors are rounded to 0.1 px at a radius of ~150 px.
            await Assert.That(AngleGap(ScreenDeg(Anchor(text)), i * 30 - HeadingDeg)).IsLessThan(0.1);
        }
    }

    [Test]
    public async Task NoHeading_ShowsTheCardNorthUp()
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, headingDeg: null);

        var north = Anchor(cut.Find("text.sailsteer-cardinal-north"));
        await Assert.That(north.X).IsEqualTo(Cx);
        await Assert.That(north.Y).IsLessThan(Cy);
        await Assert.That(cut.Find("g.sailsteer-compass").GetAttribute("transform"))
            .IsEqualTo("rotate(0.0, 250, 250)");
    }

    /// <summary>In the sharp wind of the scene the polar's angle is the one
    /// sailed: a tgt stands on the ray of each layline label.</summary>
    [Test]
    public async Task WindLabels_SitAtTheirMarks_InTheirColours()
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, HeadingDeg);
        async Task IsAt(string text, string colour, double deg)
        {
            var label = cut.FindAll("svg.sailsteer-dial text").Single(t =>
                t.TextContent == text && t.GetAttribute("style") == $"fill: var({colour});");
            await Assert.That(AngleGap(ScreenDeg(Anchor(label)), deg)).IsLessThan(0.1);
        }

        // TWD: compass bearing less heading = TWA on screen.
        await IsAt("TWD", "--sk-accent", TwaDeg);
        // AWD is boat-relative: the apparent angle itself.
        await IsAt("AWD", "--sev-warn", AwaDeg);
        // On port tack a tack goes through 90 degrees to port.
        await IsAt("S", "--sev-ok", 270);
        await IsAt("tgt", "--sev-ok", 270);
        await IsAt("tgt", "--sev-danger", 0);
        // P is at the bow, where the HDG pill moves its label aside.
        var p = cut.FindAll("svg.sailsteer-dial text").Single(t => t.TextContent == "P");
        await Assert.That(p.GetAttribute("style")).IsEqualTo("fill: var(--sev-danger);");
        await Assert.That(Anchor(p).X).IsGreaterThan(Pill(cut).Right);
    }

    /// <summary>Card angle of the tick whose tooltip starts with
    /// <paramref name="title"/>.</summary>
    private static double TickDeg(IRenderedComponent<SailSteer> cut, string title)
    {
        string transform = cut.FindAll("g.sailsteer-compass g > title")
            .Single(t => t.TextContent.StartsWith(title, StringComparison.Ordinal))
            .ParentElement!.GetAttribute("transform")!;
        return double.Parse(transform["rotate(".Length..transform.IndexOf(',')], CultureInfo.InvariantCulture);
    }

    /// <summary>The tick of the tack sailed is at the bow, and the other
    /// one where the boat heads after the tack or gybe; the target ticks
    /// are at the polar's angle either side of the wind.</summary>
    [Test]
    [Arguments(0.0, 45.0, 315.0, 0.0, 90.0)]       // close-hauled on starboard tack
    [Arguments(0.0, -45.0, 45.0, -90.0, 0.0)]      // and on port tack
    [Arguments(350.0, 135.0, 215.0, 0.0, 270.0)]   // broad reach on starboard tack
    public async Task Ticks_StandOnTheHeadingsOfTheirTacks(double twd, double twa, double heading,
        double starboardOnScreen, double portOnScreen)
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, heading, twa, twa * 0.7, twdDeg: twd);

        await Assert.That(AngleGap(TickDeg(cut, "Starboard layline") - heading, starboardOnScreen)).IsLessThan(0.1);
        await Assert.That(AngleGap(TickDeg(cut, "Port layline") - heading, portOnScreen)).IsLessThan(0.1);
        var polar = ctx.Services.GetRequiredService<IPolarService>();
        double target = (Math.Abs(twa) < 90 ? polar.GetOptimalUpwind(Tws) : polar.GetOptimalDownwind(Tws))!.Value.TwaDeg;
        await Assert.That(AngleGap(TickDeg(cut, "Starboard polar-target"), twd - target)).IsLessThan(0.1);
        await Assert.That(AngleGap(TickDeg(cut, "Port polar-target"), twd + target)).IsLessThan(0.1);
    }

    /// <summary>Wind from north: the green half of the no-go band runs from
    /// the starboard tack's closest heading to the wind, the red one on to
    /// the port tack's.</summary>
    [Test]
    [Arguments("var(--sev-ok)", -1, 0)]
    [Arguments("var(--sev-danger)", 0, 1)]
    public async Task NoGoBand_HasEachColourOnTheSideOfItsTack(string colour, int from, int to)
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, 315, 45, 30, twdDeg: 0);

        double half = ctx.Services.GetRequiredService<IPolarService>().GetOptimalUpwind(Tws)!.Value.TwaDeg;
        // "M x y A r r 0 0 1 x y L ...": the outer arc's two ends.
        string[] d = cut.FindAll("g.sailsteer-compass path")
            .Single(p => p.GetAttribute("style")!.Contains(colour, StringComparison.Ordinal))
            .GetAttribute("d")!.Split(' ');
        double N(int i) => double.Parse(d[i], CultureInfo.InvariantCulture);
        await Assert.That(AngleGap(ScreenDeg((N(1), N(2))), from * half)).IsLessThan(0.1);
        await Assert.That(AngleGap(ScreenDeg((N(9), N(10))), to * half)).IsLessThan(0.1);
    }

    /// <summary>The HDG pill as the page draws it.</summary>
    private static Box Pill(IRenderedComponent<SailSteer> cut)
    {
        var rect = cut.Find("rect.sailsteer-hdg-pill");
        double N(string name) => double.Parse(rect.GetAttribute(name)!, CultureInfo.InvariantCulture);
        return new Box(N("x"), N("y"), N("x") + N("width"), N("y") + N("height"));
    }

    /// <summary>The VMG meter's box as the page draws it, or null while
    /// the meter is hidden.</summary>
    private static Box? Vmg(IRenderedComponent<SailSteer> cut)
    {
        var fo = cut.FindAll("svg.sailsteer-dial foreignObject").SingleOrDefault();
        if (fo is null) return null;
        double N(string name) => double.Parse(fo.GetAttribute(name)!, CultureInfo.InvariantCulture);
        return new Box(N("x"), N("y"), N("x") + N("width"), N("y") + N("height"));
    }

    /// <summary>What app.css gives a class-sized readout text: font size,
    /// weight 600 and up, letter-spacing in ems and capitals.</summary>
    private static (double FontSize, bool Bold, double SpacingEm, bool Capitals) ReadoutMetrics(string classes)
    {
        var css = AppCss.Declarations([.. classes.Split(' ').Select(c => "." + c)]);
        // "11px", "0.05em" and "600" -> the number before the unit.
        double Number(string property, string otherwise) =>
            double.Parse(css.GetValueOrDefault(property, otherwise).TrimEnd('p', 'x', 'e', 'm'), CultureInfo.InvariantCulture);
        return (Number("font-size", ""), Number("font-weight", "400") >= 600,
            Number("letter-spacing", "0"), css.GetValueOrDefault("text-transform") == "uppercase");
    }

    private sealed record DialText(string Text, Box Box, bool Readout);

    /// <summary>Boxes of every dial text but the help button's "?": the
    /// ring labels (sized by attribute, centred on their anchor) and the
    /// corner readouts and HDG text (sized by CSS class, standing on their
    /// baseline), rebuilt with the placement's own width estimate.</summary>
    private static List<DialText> LabelBoxes(IRenderedComponent<SailSteer> cut) =>
        cut.FindAll("svg.sailsteer-dial text")
            .Where(t => t.TextContent != "?")
            .Select(t =>
            {
                var (x, y) = Anchor(t);
                if (t.GetAttribute("font-size") is string size)
                {
                    double fs = double.Parse(size, CultureInfo.InvariantCulture);
                    bool bold = int.Parse(t.GetAttribute("font-weight") ?? "400", CultureInfo.InvariantCulture) >= 600;
                    return new DialText(t.TextContent, BoxAt(x, y, t.TextContent, fs, bold), Readout: false);
                }
                var (rfs, rbold, spacing, capitals) = ReadoutMetrics(t.GetAttribute("class")!);
                string drawn = capitals ? t.TextContent.ToUpperInvariant() : t.TextContent;
                return new DialText(t.TextContent, BoxOnBaseline(x, y, drawn, rfs, rbold, spacing), Readout: true);
            })
            .ToList();

    private static List<string> Overlaps(IRenderedComponent<SailSteer> cut, string scene)
    {
        var failures = new List<string>();
        var pill = Pill(cut);
        var vmg = Vmg(cut);
        var labels = LabelBoxes(cut);
        for (int i = 0; i < labels.Count; i++)
        {
            var b = labels[i].Box;
            if (b.Left < 0 || b.Top < 0 || b.Right > 500 || b.Bottom > 500)
                failures.Add($"{scene}: {labels[i].Text} leaves the SVG");
            if (vmg is { } meter && b.Intersects(meter, 0))
                failures.Add($"{scene}: {labels[i].Text} on the VMG meter");
            // The HDG text lives in the pill; every other label keeps out.
            if (!labels[i].Readout && labels[i].Box.Intersects(pill, 0))
                failures.Add($"{scene}: {labels[i].Text} under the HDG pill");
            for (int j = i + 1; j < labels.Count; j++)
                if (labels[i].Box.Intersects(labels[j].Box, 0))
                    failures.Add($"{scene}: {labels[i].Text} meets {labels[j].Text}");
        }
        return failures;
    }

    /// <summary>The page's own texts and places, each as large as its CSS
    /// makes it: under way, and without a heading (the north-up notice shows)
    /// while the corners name their silent sensors, which is wider than "TWA"
    /// and "SOG". TWD at 40 degrees on the screen is beside a top
    /// corner; at 10 degrees P is beside the notice.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NoTexts_Overlap(bool silent)
    {
        var failures = new List<string>();
        foreach (double twd in (double[])[0, 10, 40, 90, 180, 320])
        {
            using var ctx = new BunitContext();
            var cut = await RenderAsync(ctx, silent ? null : 0, twd, twd * 0.9, twdDeg: twd, staleReadouts: silent);
            var texts = cut.FindAll("svg.sailsteer-dial text").Select(t => t.TextContent).ToList();
            foreach (string label in (string[])["No live TW", "No live AW", "No live SOG", "No live COG", SailSteer.NorthUpNotice])
                await Assert.That(texts.Contains(label)).IsEqualTo(silent);
            failures.AddRange(Overlaps(cut, $"TWD {twd}"));
        }

        await Assert.That(failures).IsEmpty();
    }

    /// <summary>The layout boxes a corner text by the metrics of the class it
    /// is drawn in.</summary>
    [Test]
    [Arguments(SailSteerLayout.ReadoutKind.Label)]
    [Arguments(SailSteerLayout.ReadoutKind.StaleLabel)]
    [Arguments(SailSteerLayout.ReadoutKind.Value)]
    [Arguments(SailSteerLayout.ReadoutKind.MissingValue)]
    [Arguments(SailSteerLayout.ReadoutKind.Unit)]
    public async Task ReadoutBox_IsThatOfItsCssClass(SailSteerLayout.ReadoutKind kind)
    {
        var (fontSize, bold, spacing, capitals) = ReadoutMetrics(SailSteer.ReadoutCls(kind));
        const string text = "No live TW";

        await Assert.That(new SailSteerLayout.Readout(70, 22, text, kind).Box)
            .IsEqualTo(BoxOnBaseline(70, 22, capitals ? text.ToUpperInvariant() : text, fontSize, bold, spacing));
    }

    /// <summary>The boat makes 5 kn over ground, of which the current gives one.
    /// A log that falls silent is named; SOG does not take its place.</summary>
    [Test]
    public async Task VmgMeter_GoesByTheLog_AndBySogOnlyWithoutOne()
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, HeadingDeg);
        IElement Meter() => cut.Find(".sailsteer-vmg-bar");
        await Assert.That(Meter().TextContent).Contains("VMG 3.5");
        await Assert.That(Meter().GetAttribute("title")!).Contains("by SOG");

        var data = ctx.Services.GetRequiredService<SignalkClient>().Data;
        data.Apply("navigation.speedThroughWater", 4 / Unit.MsToKnots);
        cut.Render();
        await Assert.That(Meter().TextContent).Contains("VMG 2.8");
        await Assert.That(Meter().GetAttribute("title")!).Contains("by log");
        await Assert.That(cut.Find(".perf-meter-fill").ClassList).Contains("off-polar");

        // The current turns: the log alone says she is as fast as the polar.
        data.Apply("navigation.speedThroughWater", 6 / Unit.MsToKnots);
        cut.Render();
        await Assert.That(cut.Find(".perf-meter-fill").ClassList).DoesNotContain("off-polar");
        await Assert.That(cut.Find(".perf-meter-fill").GetAttribute("style")!).Contains("scaleX(1.000)");

        data.Apply("navigation.speedThroughWater", DeltaValue.Null);
        cut.Render();
        await Assert.That(Meter().TextContent).Contains("No live STW").And.Contains("--");
        await Assert.That(cut.Find(".perf-meter-fill").GetAttribute("style")!).Contains("scaleX(0.000)");
    }

    /// <summary>On a reach the boat sails for speed: no VMG to match and no
    /// angle to steer for.</summary>
    [Test]
    [Arguments(69.0, true)]
    [Arguments(90.0, false)]
    [Arguments(-111.0, true)]
    public async Task VmgTarget_ShowsOnlyWhileBeatingOrRunning(double twa, bool shown)
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, HeadingDeg, twa, twa * 0.7);

        await Assert.That(Vmg(cut) is not null).IsEqualTo(shown);
        await Assert.That(cut.FindAll("svg.sailsteer-dial text").Count(t => t.TextContent == "tgt")).IsEqualTo(shown ? 2 : 0);
        await Assert.That(cut.FindAll("g.sailsteer-compass line[stroke-dasharray='3,3']").Count).IsEqualTo(shown ? 2 : 0);
        // The no-go band stays the polar's.
        await Assert.That(cut.FindAll("g.sailsteer-compass path").Count).IsEqualTo(2);
    }

    /// <summary>The halo goes on text drawn over the dial's marks (card
    /// labels, AWD, tgt) and on nothing drawn elsewhere: the outside
    /// labels and readouts sit on the page, the HDG text on the pill.</summary>
    [Test]
    public async Task Halo_OnTheInDialLabels_Only()
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, HeadingDeg);

        static bool HasHalo(IElement t) =>
            (t.GetAttribute("class") ?? "").Split(' ').Contains("sailsteer-halo");
        var texts = cut.FindAll("svg.sailsteer-dial text").ToList();
        var cards = texts.Where(t => t.ClassName?.StartsWith("sailsteer-cardinal") == true).ToList();
        await Assert.That(cards.Count).IsEqualTo(12);
        foreach (var t in cards)
            await Assert.That(HasHalo(t)).IsTrue();
        var inner = texts.Where(t => t.TextContent is "AWD" or "tgt").ToList();
        await Assert.That(inner.Count).IsEqualTo(3);
        foreach (var t in inner)
            await Assert.That(HasHalo(t)).IsTrue();
        var rest = texts.Except(cards).Except(inner).ToList();
        await Assert.That(rest.Any(t => t.TextContent == "TWD")).IsTrue();
        await Assert.That(rest.Any(t => t.ClassName?.StartsWith("sailsteer-value-lg") == true)).IsTrue();
        foreach (var t in rest)
            await Assert.That(HasHalo(t)).IsFalse();
    }

    /// <summary>The label edges against the marks as drawn (unrotated): tgt
    /// the gap inside the inner end of its dashed tick, AWD 9 px inside its
    /// arrow's tip.</summary>
    [Test]
    public async Task InnerLabels_StandOffTheirMarks()
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, HeadingDeg);

        var tick = cut.FindAll("g.sailsteer-compass line[stroke-dasharray='3,3']").First();
        double tickInnerR = Cy - double.Parse(tick.GetAttribute("y1")!, CultureInfo.InvariantCulture);
        await Assert.That(tickInnerR - ClearanceGap).IsEqualTo(SailSteerLayout.TgtLabelEdge).Within(0.06);
        // The tip leads the polygon: "250,y ...".
        string points = cut.Find("polygon.sailsteer-awa-arrow").GetAttribute("points")!;
        double tipR = Cy - double.Parse(points.Split(' ')[0].Split(',')[1], CultureInfo.InvariantCulture);
        await Assert.That(tipR - SailSteerLayout.AwdLabelEdge).IsEqualTo(9).Within(0.06);
    }

    /// <summary>Every mark that crosses the card band (the AWD arrow, the
    /// rotating group's ticks, markers and lines) is drawn before the card
    /// labels, so the labels and their halo paint over it: the AWD arrow
    /// polygon precedes every card label, and no line or polygon follows
    /// the first one.</summary>
    [Test]
    [Arguments(0.0, 0.0)]       // HDG 0, AWA 0: the arrow lies under "N"
    [Arguments(85.0, -26.0)]
    public async Task MarksCrossingTheCardBand_AreDrawnBeforeTheCardLabels(double heading, double awa)
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, heading, TwaDeg, awa);

        var all = cut.Find("svg.sailsteer-dial").QuerySelectorAll("*").ToList();
        int arrow = all.FindIndex(e => e.LocalName == "polygon" && e.ClassList.Contains("sailsteer-awa-arrow"));
        var cardIndices = all.Select((e, i) => (e, i))
            .Where(x => x.e.LocalName == "text" && x.e.ClassName?.StartsWith("sailsteer-cardinal") == true)
            .Select(x => x.i).ToList();
        await Assert.That(arrow).IsGreaterThanOrEqualTo(0);
        await Assert.That(cardIndices.Count).IsEqualTo(12);
        await Assert.That(arrow).IsLessThan(cardIndices.Min());
        var marksAfter = all.Skip(cardIndices.Min())
            .Where(e => e.LocalName is "line" or "polygon")
            .Select(e => e.OuterHtml).ToList();
        await Assert.That(marksAfter).IsEmpty();
    }
}
