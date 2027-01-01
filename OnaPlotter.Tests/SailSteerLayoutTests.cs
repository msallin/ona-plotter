using OnaPlotter.Utilities;
using static OnaPlotter.Utilities.DialLabel;
using static OnaPlotter.Utilities.SailSteerLayout;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins where SailSteer's ring labels stand: each at the screen angle of the
/// compass bearing, tick or arrow it names, and clear of every other text and
/// of the wind marks that are not its own.
/// </summary>
public class SailSteerLayoutTests
{
    // Port tack close-hauled: TWA 45° port, apparent 26° port.
    private const double Heading = 85;
    private const double Twa = -45;
    private const double Awa = -26;

    private const string Notice = "North up · no true heading";

    /// <summary>The corner texts under way, or with every sensor of theirs
    /// silent: "No live ..." is wider than what it stands for.</summary>
    private static Readout[] Corners(bool stale = false)
    {
        var label = stale ? ReadoutKind.StaleLabel : ReadoutKind.Label;
        return
        [
            new(ReadoutLeftX, TopLabelY, stale ? "No live TW" : "TWA", label),
            new(ReadoutLeftX, TopValueY, "135° S", ReadoutKind.Value),
            new(ReadoutLeftX, TopSpeedY, stale ? "--" : "18.0", stale ? ReadoutKind.MissingValue : ReadoutKind.Value),
            new(ReadoutLeftX, TopUnitY, "TWS knots", ReadoutKind.Unit),
            new(ReadoutRightX, TopLabelY, stale ? "No live AW" : "AWA", label),
            new(ReadoutRightX, TopValueY, "122° S", ReadoutKind.Value),
            new(ReadoutRightX, TopSpeedY, stale ? "--" : "10.0", stale ? ReadoutKind.MissingValue : ReadoutKind.Value),
            new(ReadoutRightX, TopUnitY, "AWS knots", ReadoutKind.Unit),
            new(ReadoutLeftX, BottomLabelY, stale ? "No live SOG" : "SOG", label),
            new(ReadoutLeftX, BottomValueY, stale ? "--" : "15.0", stale ? ReadoutKind.MissingValue : ReadoutKind.Value),
            new(ReadoutLeftX, BottomUnitY, "knots", ReadoutKind.Unit),
            new(ReadoutRightX, BottomLabelY, stale ? "No live COG" : "COG", label),
            new(ReadoutRightX, BottomValueY, stale ? "--" : "110°M", stale ? ReadoutKind.MissingValue : ReadoutKind.Value),
            new(ReadoutRightX, BottomUnitY, stale ? "" : "magnetic", ReadoutKind.Unit),
        ];
    }

    /// <summary>A dial with all its marks. Without a heading the card is north
    /// up and the notice shows; without <paramref name="twd"/> the wind is
    /// where the heading and the angle put it. The polar's targets are there
    /// but on a reach.</summary>
    private sealed class Scene(double? heading, double twa, double awa, double? twd = null, bool stale = false)
    {
        private readonly Readout[] _corners = Corners(stale);

        public Angles Angles { get; } = new(heading ?? 0, twd ?? (heading ?? 0) + twa, twa,
            Math.Abs(twa) switch { < 75 => 45, > 105 => 170, _ => null }, awa);

        public List<RingLabel> Labels => field ??= Place(Angles, _corners, heading is null ? Notice : null);

        public RingLabel this[LabelKind kind] => Labels.Single(l => l.Face.Kind == kind);

        /// <summary>The boxes the ring labels keep clear of.</summary>
        private IEnumerable<(string Text, Box Box)> Chrome() =>
        [
            ("the HDG pill", HdgPill),
            ("the VMG meter", VmgBox),
            .. heading is null ? [(Notice, BoxOnBaseline(Cx, NorthUpNoticeY, Notice, 12, bold: true))] : Array.Empty<(string, Box)>(),
            .. _corners.Select(c => (c.Text, c.Box)),
        ];

        public List<string> Overlaps()
        {
            var failures = new List<string>();
            var chrome = Chrome().ToList();
            for (int i = 0; i < Labels.Count; i++)
            {
                var (label, box) = (Labels[i], Labels[i].Box);
                void Fail(string what) => failures.Add($"{Angles}: {label.Face.Text} {what}");
                if (box.Left < 0 || box.Top < 0 || box.Right > 500 || box.Bottom > 500) Fail("leaves the SVG");
                foreach (var c in chrome.Where(c => box.Intersects(c.Box, 0))) Fail($"meets {c.Text}");
                foreach (var other in Labels.Skip(i + 1).Where(o => box.Intersects(o.Box, 0))) Fail($"meets {other.Face.Text}");
            }
            return failures;
        }
    }

    /// <summary>A heading that differs from scene to scene.</summary>
    private static double Spread(double twa, int factor) => (twa * factor % 360 + 360) % 360;

    /// <summary>Screen angle of a label, degrees clockwise from up.</summary>
    private static double ScreenDeg(RingLabel label) => Math.Atan2(label.X - Cx, Cy - label.Y) * GeoMath.RadToDeg;

    private static double Radius(RingLabel label) => Math.Sqrt(Math.Pow(label.X - Cx, 2) + Math.Pow(label.Y - Cy, 2));

    private static double AngleGap(double a, double b) => Math.Abs(Angle.Wrap180(a - b));

    private static Box AwdArrow(double awa) => RayBox(Cx, Cy, awa, AwdArrowTipR, AwdArrowBaseR, AwdArrowHalfWidth);

    [Test]
    [Arguments(Heading)]
    [Arguments(0.0)]
    [Arguments(359.0)]
    public async Task CardLabels_StandAtTheirBearingLessTheHeading(double heading)
    {
        string[] card = ["N", "030", "060", "E", "120", "150", "S", "210", "240", "W", "300", "330"];
        var labels = new Scene(heading, Twa, Awa).Labels
            .Where(l => l.Face.Kind is LabelKind.North or LabelKind.Cardinal or LabelKind.Bearing).ToList();

        await Assert.That(labels.Select(l => l.Face.Text)).IsEquivalentTo(card, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        for (int i = 0; i < card.Length; i++)
            await Assert.That(AngleGap(ScreenDeg(labels[i]), i * 30 - heading)).IsLessThan(1e-9);
    }

    [Test]
    public async Task WindLabels_StandAtTheirArrowsAndTicks()
    {
        var scene = new Scene(Heading, Twa, Awa);

        // TWD: compass bearing less heading = TWA on screen.
        await Assert.That(AngleGap(ScreenDeg(scene[LabelKind.Twd]), Twa)).IsLessThan(1e-9);
        // AWD is boat-relative: the apparent angle itself.
        await Assert.That(AngleGap(ScreenDeg(scene[LabelKind.Awd]), Awa)).IsLessThan(1e-9);
        // On port tack a tack goes through 90 degrees to port, onto S.
        await Assert.That(AngleGap(ScreenDeg(scene[LabelKind.Starboard]), 270)).IsLessThan(1e-9);
        // P is at the bow, where the HDG pill moves its label aside.
        await Assert.That(scene[LabelKind.Port].Box.Left).IsGreaterThan(HdgPill.Right);
        // The polar's angle is the one sailed: tgt is on the rays of S and P.
        await Assert.That(AngleGap(ScreenDeg(scene[LabelKind.TargetStarboard]), 270)).IsLessThan(1e-9);
        await Assert.That(AngleGap(ScreenDeg(scene[LabelKind.TargetPort]), 0)).IsLessThan(1e-9);
    }

    /// <summary>A mark without its angle has no label; the laylines need the
    /// wind's direction and its angle.</summary>
    [Test]
    [Arguments(null, null, null, null, "")]
    [Arguments(40.0, null, null, null, "TWD")]
    [Arguments(null, -45.0, 45.0, null, "")]
    [Arguments(40.0, -45.0, null, null, "S P TWD")]
    [Arguments(40.0, null, 45.0, null, "tgt tgt TWD")]
    [Arguments(null, null, null, -26.0, "AWD")]
    public async Task OnlyWhatIsKnown_HasALabel(double? twd, double? twa, double? target, double? awa, string expected)
    {
        var labels = Place(new Angles(Heading, twd, twa, target, awa), Corners(), null);

        await Assert.That(string.Join(' ', labels.Skip(12).Select(l => l.Face.Text))).IsEqualTo(expected);
    }

    /// <summary>The label of the tack sailed stays on one side of the HDG
    /// pill while the heading swings about the tick.</summary>
    [Test]
    [Arguments(45.0, LabelKind.Starboard)]
    [Arguments(-45.0, LabelKind.Port)]
    public async Task LabelAtTheBow_KeepsItsSideOfThePill(double twa, LabelKind kind)
    {
        foreach (double swing in (double[])[-0.5, 0.5])
        {
            var box = new Scene(100 + swing, twa, twa * 0.7, twd: 100 + twa)[kind].Box;
            await Assert.That(kind == LabelKind.Starboard ? box.Right < HdgPill.Left : box.Left > HdgPill.Right).IsTrue();
        }
    }

    /// <summary>With no heading the card shows north-up while TWD keeps
    /// its compass bearing, so head to wind TWD and both layline labels can
    /// share any ray, at the top under the HDG pill or at the dial's side where an
    /// outward stack would leave the SVG.</summary>
    [Test]
    [Arguments(180.0)]
    [Arguments(90.0)]
    [Arguments(45.0)]
    [Arguments(0.0)]
    [Arguments(-135.0)]
    public async Task NoLabels_Overlap_WithNoHeading_AnyTwd(double twa)
    {
        var failures = Enumerable.Range(0, 72).SelectMany(i => new Scene(null, twa, twa * 0.9, twd: i * 5).Overlaps());

        await Assert.That(failures).IsEmpty();
    }

    /// <summary>All three on the right or left ray: S and P line up beside
    /// each other and the TWD arrow, and TWD, which would leave the SVG beside
    /// them, moves along the ring above or below them.</summary>
    [Test]
    [Arguments(90.0)]
    [Arguments(270.0)]
    public async Task HeadToWind_NoHeading_AtTheSide_TwdMovesAlongTheRing(double twd)
    {
        var scene = new Scene(null, 0, 0, twd);

        var t = scene[LabelKind.Twd].Box;
        foreach (var b in (Box[])[scene[LabelKind.Starboard].Box, scene[LabelKind.Port].Box])
            await Assert.That(t.Top >= b.Bottom + ClearanceGap || t.Bottom <= b.Top - ClearanceGap).IsTrue();
    }

    /// <summary>All three on the top ray: each moves sideways beside the HDG
    /// pill, at the pill's height, rather than under it or down the
    /// dial.</summary>
    [Test]
    public async Task HeadToWind_NoHeading_UnderThePill_LinesUpBesideIt()
    {
        var scene = new Scene(null, 0, 0, twd: 0);

        foreach (var kind in (LabelKind[])[LabelKind.Starboard, LabelKind.Port, LabelKind.Twd])
        {
            var box = scene[kind].Box;
            await Assert.That(box.Right < HdgPill.Left || box.Left > HdgPill.Right).IsTrue();
            await Assert.That(box.Top < HdgPill.Bottom && box.Bottom > HdgPill.Top).IsTrue();
        }
    }

    /// <summary>S, P and TWD share the bow: S and P keep off the TWD arrow
    /// there, S to port of the HDG pill and P to starboard.</summary>
    [Test]
    public async Task HeadToWind_LaylineLabels_KeepOffTheTwdArrow()
    {
        var scene = new Scene(Heading, 1, 1);

        // TWD's screen angle is the TWA.
        var arrow = RayBox(Cx, Cy, 1, TwdArrowInnerR, TwdArrowOuterR, TwdArrowHalfWidth);
        var (s, p) = (scene[LabelKind.Starboard].Box, scene[LabelKind.Port].Box);
        await Assert.That(s.Intersects(arrow, 0)).IsFalse();
        await Assert.That(p.Intersects(arrow, 0)).IsFalse();
        await Assert.That(s.Right).IsLessThan(HdgPill.Left);
        await Assert.That(p.Left).IsGreaterThan(HdgPill.Right);
    }

    /// <summary>A layline tick as it is drawn, round caps and all.</summary>
    private static Box Tick(double screenDeg) => RayBox(Cx, Cy, screenDeg,
        LaylineTickInnerR - LaylineTickWidth / 2, LaylineTickOuterR + LaylineTickWidth / 2, LaylineTickWidth / 2);

    private static List<RingLabel> Downwind(double twd, double twa) => Place(new Angles(0, twd, twa, null, null), [], null);

    /// <summary>Head to wind and dead downwind the marks crowd each other,
    /// wherever on the dial that is.</summary>
    [Test]
    [Arguments(-180.0)]
    [Arguments(-3.0)]
    public async Task LaylineAndWindLabels_KeepOffTheDrawnTicks(double twa)
    {
        var failures = new List<string>();
        for (int twd = 0; twd < 360; twd++)
        {
            var tacks = new Angles(0, twd, twa, null, null).Tacks!.Value;
            foreach (var label in Downwind(twd, twa))
            {
                Box[] others = label.Face.Kind switch
                {
                    LabelKind.Starboard => [Tick(tacks.Port)],
                    LabelKind.Port => [Tick(tacks.Starboard)],
                    LabelKind.Twd => [Tick(tacks.Starboard), Tick(tacks.Port)],
                    _ => [],
                };
                if (others.Any(o => label.Box.Intersects(o, ClearanceGap))) failures.Add($"TWD {twd}: {label.Face.Text}");
            }
        }

        await Assert.That(failures).IsEmpty();
    }

    /// <summary>Dead downwind both tacks are on one tick, here down and to
    /// the left: S stands beside it, no further than it takes, and P beside
    /// S.</summary>
    [Test]
    public async Task DeadDownwind_SAndP_StandJustBesideTheSharedTick()
    {
        var labels = Downwind(37, -180);
        var s = labels.Single(l => l.Face.Kind == LabelKind.Starboard).Box;
        var p = labels.Single(l => l.Face.Kind == LabelKind.Port).Box;

        await Assert.That(Tick(217).Left - s.Right).IsBetween(ClearanceGap, ClearanceGap + 0.02);
        await Assert.That(p.Left - s.Right).IsBetween(ClearanceGap, ClearanceGap + 0.02);
    }

    /// <summary>The same up and to the right, where the labels end up above
    /// the tick's outer end.</summary>
    [Test]
    public async Task DeadDownwind_SAndP_StandJustPastTheTicksEnd()
    {
        var labels = Downwind(224, -180);

        await Assert.That(labels.Single(l => l.Face.Kind == LabelKind.Starboard).Y).IsEqualTo(98.15).Within(0.01);
        await Assert.That(labels.Single(l => l.Face.Kind == LabelKind.Port).Y).IsEqualTo(99.59).Within(0.01);
    }

    /// <summary>A wind direction that is off from heading + TWA, as two
    /// instruments give it. Besides every 15° of TWA it samples the two that
    /// put TWD on screen at ±40°, where it meets the top corner
    /// readouts.</summary>
    [Test]
    [Arguments(15.0)]
    [Arguments(-25.0)]
    public async Task NoLabels_Overlap_WithTwdOffFromHeadingPlusTwa(double offset)
    {
        var failures = Enumerable.Range(0, 25).Select(i => -180.0 + i * 15)
            .Concat([40 - offset, -40 - offset])
            .SelectMany(twa => new Scene(Spread(twa, 53), twa, twa * 0.75, Spread(twa, 53) + twa + offset).Overlaps());

        await Assert.That(failures).IsEmpty();
    }

    /// <summary>The wider labels of silent sensors in the corners, while the
    /// wind goes round.</summary>
    [Test]
    public async Task NoLabels_Overlap_WithStaleReadouts()
    {
        var failures = Enumerable.Range(-36, 73).Select(i => i * 5.0)
            .SelectMany(twa => new Scene(Spread(twa, 37), twa, twa * 0.9, stale: true).Overlaps());

        await Assert.That(failures).IsEmpty();
    }

    /// <summary>
    /// Sweeps the wind round the boat (apparent a little forward of true as on
    /// a moving boat) at a spread of headings: close-hauled (AWD over "060"),
    /// TWD beside the "TWS knots" / "AWS knots" rows in the upwind groove,
    /// broad reaches where a downwind tgt meets AWD, deep runs where TWD nears
    /// the VMG meter and S and P close in at the bow, and head to wind, where
    /// TWD, S and P share one angle. Each tgt sits just inside its tick unless
    /// a card label, the AWD label or the AWD arrow is in the way, and then on
    /// the same ray, further in, clear of all of them. Both cases occur.
    /// </summary>
    [Test]
    public async Task AnyPointOfSail_NoLabelsOverlap_AndTgtSitsAtItsTickOrStepsInward()
    {
        int atTick = 0, stepped = 0;
        var failures = new List<string>();
        for (int twa = -180; twa <= 180; twa += 5)
        {
            var scene = new Scene(Spread(twa, 37), twa, twa * 0.9);
            failures.AddRange(scene.Overlaps());
            Box[] obstacles =
            [
                .. scene.Labels.Where(l => l.Face.Kind is LabelKind.North or LabelKind.Cardinal or LabelKind.Bearing or LabelKind.Awd)
                    .Select(l => l.Box),
                AwdArrow(twa * 0.9),
            ];
            foreach (var tgt in scene.Labels.Where(l => l.Face.Text == "tgt"))
            {
                var touching = AtItsTick(tgt);
                if (!obstacles.Any(o => touching.Box.Intersects(o, ClearanceGap)))
                {
                    atTick++;
                    if (Math.Abs(tgt.X - touching.X) > 1e-9 || Math.Abs(tgt.Y - touching.Y) > 1e-9)
                        failures.Add($"TWA {twa}: {tgt}, not at its tick {touching}");
                    continue;
                }
                stepped++;
                if (obstacles.Any(o => tgt.Box.Intersects(o, 0)))
                    failures.Add($"TWA {twa}: stepped tgt still meets a card label or AWD");
                if (Radius(tgt) >= Radius(touching))
                    failures.Add($"TWA {twa}: stepped tgt not inward");
            }
        }

        await Assert.That(failures).IsEmpty();
        await Assert.That(atTick).IsGreaterThan(0);
        await Assert.That(stepped).IsGreaterThan(0);
    }

    /// <summary>The label on the same ray, touching its tick's inner end.</summary>
    private static RingLabel AtItsTick(RingLabel tgt)
    {
        var (x, y) = DialLabel.Place(Cx, Cy, ScreenDeg(tgt), TgtLabelEdge, "tgt", 8, bold: true, inside: true);
        return tgt with { X = x, Y = y };
    }

    /// <summary>Sailed deeper than the best upwind angle, the target tick of the
    /// tack sailed lies between the bow and the wind, where the AWD arrow
    /// reaches in across the card labels: the tgt label steps inward along its
    /// ray until it is clear of it. The AWD label is not in its way here.</summary>
    [Test]
    [Arguments(-69.0, -27.0, LabelKind.TargetPort)]
    [Arguments(69.0, 27.0, LabelKind.TargetStarboard)]
    public async Task Tgt_StepsInwardOffTheAwdArrow_WhereTheyMeet(double twa, double awa, LabelKind kind)
    {
        var scene = new Scene(Heading, twa, awa);
        var tgt = scene[kind];
        var touching = AtItsTick(tgt);

        await Assert.That(touching.Box.Intersects(AwdArrow(awa), ClearanceGap)).IsTrue();
        await Assert.That(touching.Box.Intersects(scene[LabelKind.Awd].Box, ClearanceGap)).IsFalse();
        await Assert.That(tgt.Box.Intersects(AwdArrow(awa), 0)).IsFalse();
        await Assert.That(Radius(tgt)).IsLessThan(Radius(touching));
    }

    /// <summary>For one apparent wind the AWD label stays put whatever the
    /// heading: it does not dodge the card labels, which turn under
    /// it.</summary>
    [Test]
    public async Task Awd_StaysPut_WhateverTheHeading()
    {
        var expected = DialLabel.Place(Cx, Cy, Awa, AwdLabelEdge, "AWD", 10, bold: true, inside: true);
        foreach (double heading in (double[])[0, 85, 200, 359])
        {
            var awd = new Scene(heading, Twa, Awa)[LabelKind.Awd];
            await Assert.That((awd.X, awd.Y)).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task VmgMeter_SitsUnderTheRing_BetweenTheBottomReadouts()
    {
        await Assert.That(VmgBox.Bottom).IsLessThanOrEqualTo(500);
        // Below the lowest ring mark, the TWD arrow's base.
        await Assert.That(VmgBox.Top).IsGreaterThanOrEqualTo(Cy + TwdArrowOuterR + ClearanceGap);
        foreach (var readout in Corners().Concat(Corners(stale: true)))
            await Assert.That(VmgBox.Intersects(readout.Box, ClearanceGap)).IsFalse();
    }
}
