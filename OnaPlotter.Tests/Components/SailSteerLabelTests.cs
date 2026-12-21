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
using OnaPlotter.Tests.Services.Resources;
using OnaPlotter.Utilities;
using static OnaPlotter.Utilities.DialLabel;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins SailSteer's dial text: every label is screen-upright (no text
/// inside the rotating card or any other turned group), and each one sits
/// at the screen angle of the compass bearing or arrow it names, so the
/// card labels follow the heading without turning with it.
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
        "135,4.8,5.8,6.2,6.5";

    private static readonly string[] CardLabels =
        ["N", "30", "60", "E", "120", "150", "S", "210", "240", "W", "300", "330"];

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
        double twaDeg = TwaDeg, double awaDeg = AwaDeg, double twdOffsetDeg = 0, double? twdDeg = null,
        bool staleReadouts = false)
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var data = new NavigationData(time);
        if (headingDeg is double h) data.Apply("navigation.headingTrue", Rad(h));
        double twd = twdDeg ?? (((headingDeg ?? HeadingDeg) + twaDeg + twdOffsetDeg) % 360 + 360) % 360;
        data.Apply("environment.wind.directionTrue", Rad(twd));
        data.Apply("environment.wind.angleTrueWater", Rad(twaDeg));
        data.Apply("environment.wind.speedTrue", 8 / Format.MsToKnots);
        data.Apply("environment.wind.angleApparent", Rad(awaDeg));
        data.Apply("navigation.speedOverGround", 5 / Format.MsToKnots);
        if (staleReadouts)
        {
            data.Apply("environment.wind.speedApparent", 10 / Format.MsToKnots);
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
            track: new TrackBuffer(),
            ais: new AisStore(),
            http: new HttpClient(),
            settings: new FakeSettings(),
            serverNotifs: new ServerNotificationStore(),
            atons: new AtonStore(),
            radarState: new RadarStateStore(time),
            time: time);
        var polar = new PolarService(new InMemoryKeyValueStore());
        await polar.ImportAsync(PolarCsv);

        ctx.Services.AddSingleton(signalk);
        ctx.Services.AddSingleton<IPolarService>(polar);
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

    private static IElement Label(IRenderedComponent<SailSteer> cut, string content) =>
        cut.FindAll("svg.sailsteer-dial text").Single(t => t.TextContent == content);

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
    [Arguments(HeadingDeg)]
    [Arguments(0.0)]
    [Arguments(200.0)]
    [Arguments(359.0)]
    public async Task CardLabels_SitAtTheirBearingMinusHeading(double headingDeg)
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, headingDeg);

        for (int i = 0; i < CardLabels.Length; i++)
        {
            var text = cut.FindAll("svg.sailsteer-dial text")
                .Single(t => t.TextContent == CardLabels[i] && t.ClassName?.StartsWith("sailsteer-cardinal") == true);
            double expected = i * 30 - headingDeg;
            // Anchors are rounded to 0.1 px at a radius of ~150 px.
            await Assert.That(AngleGap(ScreenDeg(Anchor(text)), expected)).IsLessThan(0.1);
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

    [Test]
    public async Task WindLabels_SitAtTheirArrowsAndTicks()
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, HeadingDeg);

        // TWD: compass bearing less heading = TWA on screen.
        await Assert.That(AngleGap(ScreenDeg(Anchor(Label(cut, "TWD"))), TwaDeg)).IsLessThan(0.1);
        // AWD is boat-relative: the apparent angle itself.
        await Assert.That(AngleGap(ScreenDeg(Anchor(Label(cut, "AWD"))), AwaDeg)).IsLessThan(0.1);
        // Laylines: TWD + 180 -/+ |TWA| on the card.
        double stbd = TwdDeg + 180 - Math.Abs(TwaDeg) - HeadingDeg;
        double port = TwdDeg + 180 + Math.Abs(TwaDeg) - HeadingDeg;
        var layline = cut.FindAll("svg.sailsteer-dial text")
            .Where(t => t.TextContent is "S" or "P" && !t.HasAttribute("class")).ToList();
        await Assert.That(layline.Count).IsEqualTo(2);
        await Assert.That(AngleGap(ScreenDeg(Anchor(layline.Single(t => t.TextContent == "S"))), stbd)).IsLessThan(0.1);
        await Assert.That(AngleGap(ScreenDeg(Anchor(layline.Single(t => t.TextContent == "P"))), port)).IsLessThan(0.1);
        // The polar's upwind target puts two tgt labels on the dial.
        await Assert.That(cut.FindAll("svg.sailsteer-dial text").Count(t => t.TextContent == "tgt")).IsEqualTo(2);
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

    /// <summary>Metrics app.css gives each class-sized readout text: font
    /// size, weight 600 and up (a stale label is 600), letter-spacing in
    /// ems.</summary>
    private static (double FontSize, bool Bold, double SpacingEm)? ReadoutMetrics(string? cls) =>
        cls?.Split(' ')[0] switch
        {
            "sailsteer-label" => (11, cls.Contains("sailsteer-label-stale", StringComparison.Ordinal), 0.05),
            "sailsteer-value" => (18, true, 0),
            "sailsteer-unit" => (10, false, 0),
            "sailsteer-value-lg" => (22, true, 0),
            "sailsteer-north-up" => (12, true, 0),
            _ => null,
        };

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
                string cls = t.GetAttribute("class") ?? "";
                var (rfs, rbold, spacing) = ReadoutMetrics(cls)
                    ?? throw new InvalidOperationException($"no metrics for text '{t.TextContent}'");
                // .sailsteer-label draws in capitals (text-transform).
                string drawn = cls.Split(' ')[0] == "sailsteer-label" ? t.TextContent.ToUpperInvariant() : t.TextContent;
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

    /// <summary>
    /// Sweeps the wind round the boat (TWA every 5°, apparent a little
    /// forward of it as on a moving boat) at a spread of headings, with the
    /// polar's targets showing: no two texts touch (ring labels and corner
    /// readouts alike) and no ring label sits under the HDG pill. Covers the
    /// reported close-hauled case (AWD over "60"), TWD beside the "TWS
    /// knots" / "AWS knots" rows in the upwind groove, broad reaches where
    /// a downwind tgt meets AWD, beam reaches where a layline label reaches
    /// the pill, deep runs whose S / P / TWD stack nears the VMG meter, and
    /// the dead run where TWD, S and P share one angle.
    /// </summary>
    [Test]
    public async Task NoLabels_Overlap_AnyPointOfSail()
    {
        var failures = new List<string>();
        int checkedRenders = 0;
        for (int twa = -180; twa <= 180; twa += 5)
        {
            double heading = (twa * 37 % 360 + 360) % 360;
            using var ctx = new BunitContext();
            var cut = await RenderAsync(ctx, heading, twa, twa * 0.9);
            failures.AddRange(Overlaps(cut, $"HDG {heading} TWA {twa}"));
            checkedRenders++;
        }

        await Assert.That(failures).IsEmpty();
        await Assert.That(checkedRenders).IsEqualTo(73);
    }

    /// <summary>With no heading the card shows north-up while TWD keeps
    /// its compass bearing, so TWD and both layline labels can share any
    /// ray, at the top under the HDG pill or at the dial's side where an
    /// outward stack would leave the SVG. Every combination still keeps
    /// every label clear and inside.</summary>
    [Test]
    [Arguments(180.0)]
    [Arguments(90.0)]
    [Arguments(45.0)]
    [Arguments(0.0)]
    [Arguments(-135.0)]
    public async Task NoLabels_Overlap_WithNoHeading_AnyTwd(double twa)
    {
        var failures = new List<string>();
        for (int twd = 0; twd < 360; twd += 15)
        {
            using var ctx = new BunitContext();
            var cut = await RenderAsync(ctx, headingDeg: null, twa, twa * 0.9, twdDeg: twd);
            failures.AddRange(Overlaps(cut, $"no HDG TWA {twa} TWD {twd}"));
        }

        await Assert.That(failures).IsEmpty();
    }

    /// <summary>Box of the TWD or layline S / P label: the colour-styled
    /// text (the card's "S" and the readouts carry a class).</summary>
    private static Box Outside(IRenderedComponent<SailSteer> cut, string text)
    {
        var t = cut.FindAll("svg.sailsteer-dial text").Single(e => e.TextContent == text && !e.HasAttribute("class"));
        var (x, y) = Anchor(t);
        return BoxAt(x, y, text, double.Parse(t.GetAttribute("font-size")!, CultureInfo.InvariantCulture), bold: true);
    }

    /// <summary>Dead run with no heading, all three on the right or left
    /// ray: S and P line up beside each other and the TWD arrow, and TWD,
    /// which would leave the SVG beside them, moves along the ring above or
    /// below them.</summary>
    [Test]
    [Arguments(90.0)]
    [Arguments(270.0)]
    public async Task DeadRun_NoHeading_AtTheSide_TwdMovesAlongTheRing(double twd)
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, headingDeg: null, 180, 175, twdDeg: twd);

        await Assert.That(Overlaps(cut, $"dead run TWD {twd}")).IsEmpty();
        var t = Outside(cut, "TWD");
        foreach (var b in (Box[])[Outside(cut, "S"), Outside(cut, "P")])
            await Assert.That(t.Top >= b.Bottom + ClearanceGap || t.Bottom <= b.Top - ClearanceGap).IsTrue();
    }

    /// <summary>Dead run with no heading, all three on the top ray: each
    /// moves sideways beside the HDG pill, at the pill's height, rather than
    /// under it or down the dial.</summary>
    [Test]
    public async Task DeadRun_NoHeading_UnderThePill_LinesUpBesideIt()
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, headingDeg: null, 180, 175, twdDeg: 0);

        await Assert.That(Overlaps(cut, "dead run TWD 0")).IsEmpty();
        var pill = Pill(cut);
        foreach (string text in (string[])["S", "P", "TWD"])
        {
            var box = Outside(cut, text);
            await Assert.That(box.Right < pill.Left || box.Left > pill.Right).IsTrue();
            await Assert.That(box.Top < pill.Bottom && box.Bottom > pill.Top).IsTrue();
        }
    }

    /// <summary>With a heading, a dead run puts S, P and TWD at the bottom:
    /// S and P keep off the TWD arrow there.</summary>
    [Test]
    public async Task DeadRun_LaylineLabels_KeepOffTheTwdArrow()
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, HeadingDeg, 179, 176);

        // TWD's screen angle is the TWA.
        var arrow = RayBox(Cx, Cy, 179, SailSteer.TwdArrowInnerR, SailSteer.TwdArrowOuterR, SailSteer.TwdArrowHalfWidth);
        await Assert.That(Overlaps(cut, "dead run")).IsEmpty();
        await Assert.That(Outside(cut, "S").Intersects(arrow, 0)).IsFalse();
        await Assert.That(Outside(cut, "P").Intersects(arrow, 0)).IsFalse();
    }

    /// <summary>A magnetic heading against a true TWD (the helm's
    /// PreferMagneticHeading) moves the wind labels off heading + TWA; the
    /// labels still keep clear of each other and of the readouts. Besides
    /// every 15° of TWA it samples the two TWAs that put TWD on screen at
    /// ±40°, where it meets the top corner readouts.</summary>
    [Test]
    [Arguments(15.0)]
    [Arguments(-25.0)]
    public async Task NoLabels_Overlap_WithTwdOffFromHeadingPlusTwa(double twdOffsetDeg)
    {
        var failures = new List<string>();
        var twas = Enumerable.Range(0, 25).Select(i => -180.0 + i * 15)
            .Concat([40 - twdOffsetDeg, -40 - twdOffsetDeg]);
        foreach (double twa in twas)
        {
            double heading = (twa * 53 % 360 + 360) % 360;
            using var ctx = new BunitContext();
            var cut = await RenderAsync(ctx, heading, twa, twa * 0.75, twdOffsetDeg);
            failures.AddRange(Overlaps(cut, $"HDG {heading} TWA {twa} TWD {twdOffsetDeg:+0;-0}"));
        }

        await Assert.That(failures).IsEmpty();
    }

    /// <summary>On a broad reach the downwind target tick lies under the
    /// AWD arrow, which now reaches in across the card labels: the tgt
    /// label, whose own spot would meet the arrow, steps inward along its
    /// ray until it is clear of it. The AWD label is not in its way here.</summary>
    [Test]
    [Arguments(-130.0, -117.0)] // port broad reach
    [Arguments(130.0, 117.0)]   // starboard broad reach
    public async Task Tgt_StepsInwardOffTheAwdArrow_WhereTheyMeet(double twa, double awa)
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, HeadingDeg, twa, awa);

        var arrow = RayBox(Cx, Cy, awa, SailSteer.AwdArrowTipR, SailSteer.AwdArrowBaseR, SailSteer.AwdArrowHalfWidth);
        var awdAnchor = Anchor(Label(cut, "AWD"));
        var awd = BoxAt(awdAnchor.X, awdAnchor.Y, "AWD", 10, bold: true);
        var tgts = cut.FindAll("svg.sailsteer-dial text").Where(t => t.TextContent == "tgt").ToList();
        await Assert.That(tgts.Count).IsEqualTo(2);

        int dodged = 0;
        foreach (var tgt in tgts)
        {
            var at = Anchor(tgt);
            var (ux, uy) = Place(Cx, Cy, ScreenDeg(at), SailSteer.TgtLabelEdge, "tgt", 8, bold: true, inside: true);
            var undodged = BoxAt(ux, uy, "tgt", 8, bold: true);
            if (!undodged.Intersects(arrow, ClearanceGap)) continue;
            dodged++;
            // The arrow, not the AWD label, is what it meets.
            await Assert.That(undodged.Intersects(awd, ClearanceGap)).IsFalse();
            var box = BoxAt(at.X, at.Y, "tgt", 8, bold: true);
            await Assert.That(box.Intersects(arrow, 0)).IsFalse();
            double radius = Math.Sqrt(Math.Pow(at.X - Cx, 2) + Math.Pow(at.Y - Cy, 2));
            double undodgedRadius = Math.Sqrt(Math.Pow(ux - Cx, 2) + Math.Pow(uy - Cy, 2));
            await Assert.That(radius).IsLessThan(undodgedRadius);
            await Assert.That(AngleGap(ScreenDeg(at), ScreenDeg((ux, uy)))).IsLessThan(0.1);
        }
        await Assert.That(dodged).IsEqualTo(1);
    }

    [Test]
    public async Task VmgMeter_SitsUnderTheRing_BetweenTheBottomReadouts()
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, HeadingDeg);

        var vmg = Vmg(cut);
        await Assert.That(vmg).IsNotNull();
        var box = vmg!.Value;
        await Assert.That(box.Left >= 0 && box.Right <= 500 && box.Bottom <= 500).IsTrue();
        // Below the lowest ring mark, the TWD arrow's base.
        await Assert.That(box.Top).IsGreaterThanOrEqualTo(Cy + SailSteer.TwdArrowOuterR + ClearanceGap);
        // Clear of the SOG / COG readouts beside it.
        foreach (var readout in LabelBoxes(cut).Where(l => l.Readout))
            await Assert.That(box.Intersects(readout.Box, ClearanceGap)).IsFalse();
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

    /// <summary>
    /// Sweeps the wind round the boat: each tgt label sits just inside its
    /// tick (box edge on <see cref="SailSteer.TgtLabelEdge"/>) unless a
    /// card label, the AWD label or the AWD arrow is in the way, and then
    /// on the same ray, further in, clear of all of them. Both cases occur.
    /// </summary>
    [Test]
    public async Task Tgt_SitsAtItsTick_OrStepsInwardAroundTheCardAndAwd()
    {
        int atTick = 0, stepped = 0;
        var failures = new List<string>();
        for (int twa = -180; twa <= 180; twa += 5)
        {
            double heading = (twa * 37 % 360 + 360) % 360;
            using var ctx = new BunitContext();
            var cut = await RenderAsync(ctx, heading, twa, twa * 0.9);
            var texts = cut.FindAll("svg.sailsteer-dial text").ToList();
            var obstacles = texts
                .Where(t => t.ClassName?.StartsWith("sailsteer-cardinal") == true || t.TextContent == "AWD")
                .Select(t =>
                {
                    var (x, y) = Anchor(t);
                    double fs = double.Parse(t.GetAttribute("font-size")!, CultureInfo.InvariantCulture);
                    return BoxAt(x, y, t.TextContent, fs, int.Parse(t.GetAttribute("font-weight")!, CultureInfo.InvariantCulture) >= 600);
                })
                .Append(RayBox(Cx, Cy, twa * 0.9, SailSteer.AwdArrowTipR, SailSteer.AwdArrowBaseR, SailSteer.AwdArrowHalfWidth))
                .ToList();
            foreach (var tgt in texts.Where(t => t.TextContent == "tgt"))
            {
                var at = Anchor(tgt);
                double deg = ScreenDeg(at);
                var (ux, uy) = Place(Cx, Cy, deg, SailSteer.TgtLabelEdge, "tgt", 8, bold: true, inside: true);
                bool blocked = obstacles.Any(o => BoxAt(ux, uy, "tgt", 8, bold: true).Intersects(o, ClearanceGap));
                if (!blocked)
                {
                    atTick++;
                    if (Math.Abs(at.X - ux) > 0.06 || Math.Abs(at.Y - uy) > 0.06)
                        failures.Add($"TWA {twa}: tgt at ({at.X}, {at.Y}), not at its tick ({ux:F2}, {uy:F2})");
                    continue;
                }
                stepped++;
                var box = BoxAt(at.X, at.Y, "tgt", 8, bold: true);
                if (obstacles.Any(o => box.Intersects(o, 0)))
                    failures.Add($"TWA {twa}: stepped tgt still meets a card label or AWD");
                double r = Math.Sqrt(Math.Pow(at.X - Cx, 2) + Math.Pow(at.Y - Cy, 2));
                double ru = Math.Sqrt(Math.Pow(ux - Cx, 2) + Math.Pow(uy - Cy, 2));
                if (r >= ru)
                    failures.Add($"TWA {twa}: stepped tgt not inward ({r:F1} vs {ru:F1})");
            }
        }

        await Assert.That(failures).IsEmpty();
        await Assert.That(atTick).IsGreaterThan(0);
        await Assert.That(stepped).IsGreaterThan(0);

        // The label edge is the dashed target tick's inner end, less the
        // gap: read the tick as drawn (unrotated, "y1" its inner end).
        using var tickCtx = new BunitContext();
        var tickCut = await RenderAsync(tickCtx, HeadingDeg);
        var tick = tickCut.FindAll("g.sailsteer-compass line[stroke-dasharray='3,3']").First();
        double tickInnerR = Cy - double.Parse(tick.GetAttribute("y1")!, CultureInfo.InvariantCulture);
        await Assert.That(tickInnerR - ClearanceGap).IsEqualTo(SailSteer.TgtLabelEdge).Within(0.06);
    }

    /// <summary>AWD turns with the boat: for one apparent wind its label
    /// stays put whatever the heading (no dodging the compass-frame card
    /// labels), and the arrow's tip ends 9 px above the label's box.</summary>
    [Test]
    public async Task Awd_KeepsOneRadius_JustUnderItsArrowTip()
    {
        (double X, double Y)? first = null;
        foreach (double heading in (double[])[0, 85, 200, 359])
        {
            using var ctx = new BunitContext();
            var cut = await RenderAsync(ctx, heading, TwaDeg, AwaDeg);
            var at = Anchor(Label(cut, "AWD"));
            first ??= at;
            await Assert.That(at).IsEqualTo(first.Value);
        }
        var expected = Place(Cx, Cy, AwaDeg, SailSteer.AwdLabelEdge, "AWD", 10, bold: true, inside: true);
        await Assert.That(first!.Value.X).IsEqualTo(expected.X).Within(0.06);
        await Assert.That(first.Value.Y).IsEqualTo(expected.Y).Within(0.06);

        using var ctx2 = new BunitContext();
        var cut2 = await RenderAsync(ctx2, HeadingDeg, TwaDeg, AwaDeg);
        // Tip of the unrotated arrow polygon: "250,y ...".
        string points = cut2.Find("polygon.sailsteer-awa-arrow").GetAttribute("points")!;
        double tipY = double.Parse(points.Split(' ')[0].Split(',')[1], CultureInfo.InvariantCulture);
        await Assert.That(Cy - tipY - SailSteer.AwdLabelEdge).IsEqualTo(9).Within(0.06);
    }

    /// <summary>The readout-only channels past their stale threshold, the
    /// wind labels' channels live: the corner readouts read "No live ..."
    /// (bold, upper case, wider than "TWA" / "SOG") beside TWD, S, P and
    /// AWD, and every label keeps clear of them as the wind goes round.</summary>
    [Test]
    public async Task NoLabels_Overlap_WithStaleReadouts()
    {
        var failures = new List<string>();
        for (int twa = -180; twa <= 180; twa += 5)
        {
            double heading = (twa * 37 % 360 + 360) % 360;
            using var ctx = new BunitContext();
            var cut = await RenderAsync(ctx, heading, twa, twa * 0.9, staleReadouts: true);
            var texts = cut.FindAll("svg.sailsteer-dial text").Select(t => t.TextContent).ToList();
            foreach (string stale in (string[])["No live TW", "No live AW", "No live SOG", "No live COG"])
                await Assert.That(texts).Contains(stale);
            await Assert.That(texts).Contains("TWD");
            await Assert.That(texts).Contains("AWD");
            await Assert.That(cut.FindAll("svg.sailsteer-dial text")
                .Count(t => t.TextContent is "S" or "P" && !t.HasAttribute("class"))).IsEqualTo(2);
            failures.AddRange(Overlaps(cut, $"stale HDG {heading} TWA {twa}"));
        }

        await Assert.That(failures).IsEmpty();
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
