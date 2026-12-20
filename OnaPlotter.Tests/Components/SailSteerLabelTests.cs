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

    private static async Task<IRenderedComponent<SailSteer>> RenderAsync(BunitContext ctx, double? headingDeg,
        double twaDeg = TwaDeg, double awaDeg = AwaDeg)
    {
        var data = new NavigationData();
        if (headingDeg is double h) data.Apply("navigation.headingTrue", Rad(h));
        double twdDeg = ((headingDeg ?? HeadingDeg) + twaDeg + 360) % 360;
        data.Apply("environment.wind.directionTrue", Rad(twdDeg));
        data.Apply("environment.wind.angleTrueWater", Rad(twaDeg));
        data.Apply("environment.wind.speedTrue", 8 / Format.MsToKnots);
        data.Apply("environment.wind.angleApparent", Rad(awaDeg));

        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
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

    private static readonly Box HdgPill = new(207, 2, 293, 44);

    /// <summary>Boxes of the dial's sized labels (card, wind, layline, tgt;
    /// the corner readouts and the HDG pill text size by CSS class), rebuilt
    /// from their anchors with the placement's own width estimate.</summary>
    private static List<(string Text, Box Box)> LabelBoxes(IRenderedComponent<SailSteer> cut) =>
        cut.FindAll("svg.sailsteer-dial text")
            .Where(t => t.HasAttribute("font-size") && t.TextContent != "?")
            .Select(t =>
            {
                var (x, y) = Anchor(t);
                double fs = double.Parse(t.GetAttribute("font-size")!, CultureInfo.InvariantCulture);
                bool bold = int.Parse(t.GetAttribute("font-weight") ?? "400", CultureInfo.InvariantCulture) >= 600;
                return (t.TextContent, BoxAt(x, y, t.TextContent, fs, bold));
            })
            .ToList();

    /// <summary>
    /// Sweeps the wind round the boat (TWA every 5°, apparent a little
    /// forward of it as on a moving boat) at a spread of headings, with the
    /// polar's targets showing: no two labels touch and no label sits under
    /// the HDG pill. Covers the reported close-hauled case (AWD over "60"),
    /// a close reach and a deep run where tgt meets AWD, beam reaches where
    /// a layline label reaches the pill, and the dead run where TWD, S and
    /// P share one angle.
    /// </summary>
    [Test]
    public async Task NoLabels_Overlap_AnyPointOfSail()
    {
        var failures = new List<string>();
        int checkedLabels = 0;
        for (int twa = -180; twa <= 180; twa += 5)
        {
            double heading = (twa * 37 % 360 + 360) % 360;
            double awa = twa * 0.9;
            using var ctx = new BunitContext();
            var cut = await RenderAsync(ctx, heading, twa, awa);
            var boxes = LabelBoxes(cut);
            checkedLabels += boxes.Count;
            for (int i = 0; i < boxes.Count; i++)
            {
                if (boxes[i].Box.Intersects(HdgPill, 0))
                    failures.Add($"HDG {heading} TWA {twa}: {boxes[i].Text} under the HDG pill");
                for (int j = i + 1; j < boxes.Count; j++)
                    if (boxes[i].Box.Intersects(boxes[j].Box, 0))
                        failures.Add($"HDG {heading} TWA {twa}: {boxes[i].Text} meets {boxes[j].Text}");
            }
        }

        await Assert.That(failures).IsEmpty();
        // 12 card labels plus TWD, AWD, S and P on every render.
        await Assert.That(checkedLabels).IsGreaterThanOrEqualTo(73 * 16);
    }

    [Test]
    [Arguments(-70.0, -63.0)]   // port close reach: port tgt at AWD's angle
    [Arguments(170.0, 162.0)]   // starboard deep run: port tgt at AWD's angle
    public async Task Tgt_StacksInwardOfAwd_WhereTheyMeet(double twa, double awa)
    {
        using var ctx = new BunitContext();
        var cut = await RenderAsync(ctx, HeadingDeg, twa, awa);

        var boxes = LabelBoxes(cut);
        var awd = boxes.Single(b => b.Text == "AWD").Box;
        var tgts = boxes.Where(b => b.Text == "tgt").Select(b => b.Box).ToList();
        await Assert.That(tgts.Count).IsEqualTo(2);
        foreach (var tgt in tgts)
            await Assert.That(tgt.Intersects(awd, 0)).IsFalse();
    }
}
