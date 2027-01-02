using System.Runtime.InteropServices;

namespace OnaPlotter.Utilities;

/// <summary>
/// Where the SailSteer dial's marks and texts stand, in SVG user units, and
/// the placing of its ring labels: no label meets another, a corner readout,
/// the HDG pill or a wind mark that is not its own, whatever the angles. The
/// page draws what this gives and holds the colours.
/// </summary>
public static class SailSteerLayout
{
    /// <summary>The SVG's view box; outside labels stay within it.</summary>
    private static readonly DialLabel.Box ViewBox = new(0, 0, 500, 500);

    public const double Cx = 250;
    public const double Cy = 250;
    /// <summary>Radius of the outer ring.</summary>
    public const double OuterR = 195;
    /// <summary>Radius of the inner ring.</summary>
    public const double InnerR = OuterR - 20;

    // Ring-label edges: the radius the nearest edge of each label's box
    // touches (DialLabel.Place), so the gap stays even at every angle.
    /// <summary>Card labels sit inside the inner ring, clear of its stroke.</summary>
    private const double CardLabelEdge = InnerR - 3;
    /// <summary>AWD sits inward of the card labels at one fixed radius:
    /// the deepest card label, a 10 px three-digit number beside the
    /// dial, reaches 19.2 px in from <see cref="CardLabelEdge"/>. It does
    /// not step around the card labels the way tgt does: AWD's place on
    /// the card follows the apparent wind angle, which swings with every
    /// gust and change of boat speed, so a dodge would make the label hop
    /// in and out with every puff.</summary>
    internal const double AwdLabelEdge = CardLabelEdge - 23;

    // The AWD arrow: base just inside the outer ring, tip 9 px above its
    // label so the two read as one mark; 8 px wide at the base.
    public const double AwdArrowTipR = AwdLabelEdge + 9;
    public const double AwdArrowBaseR = OuterR - 6;
    public const double AwdArrowHalfWidth = 4;

    // The dashed ticks of the polar's target, inside those of the actual tacks.
    public const double TargetTickInnerR = OuterR - 32;
    public const double TargetTickOuterR = OuterR - 16;
    /// <summary>tgt sits just inside its dashed tick, stepping inward where
    /// a card label or AWD is in the way.</summary>
    internal const double TgtLabelEdge = TargetTickInnerR - DialLabel.ClearanceGap;

    // The wind marks the outside labels keep clear of: the TWD arrow, its tip
    // pointing inward, and the ticks of the actual tacks, whose round caps
    // reach half their width past either end.
    public const double TwdArrowInnerR = OuterR - 5;
    public const double TwdArrowOuterR = OuterR + 12;
    public const double TwdArrowHalfWidth = 6;
    public const double LaylineTickInnerR = OuterR - 16;
    public const double LaylineTickOuterR = OuterR + 4;
    public const double LaylineTickWidth = 3;

    /// <summary>Outside the TWD arrow, whose base corners reach 0.1 px past
    /// <see cref="TwdArrowOuterR"/>.</summary>
    private const double TwdLabelEdge = TwdArrowOuterR + 3;
    /// <summary>Outside the S / P ticks and their caps.</summary>
    private const double LaylineLabelEdge = LaylineTickOuterR + 4;

    /// <summary>Outside labels keep this far from the centre: clear of the
    /// outer ring's 2 px stroke.</summary>
    private const double OutsideLabelMinRadius = OuterR + 2;

    /// <summary>VMG meter at the bottom centre, under the ring: clear of
    /// the TWD arrow's base and of the label astern while there is a
    /// heading (TWD on a dead run reaches y 467.3), between the SOG and COG
    /// readouts.</summary>
    public static readonly DialLabel.Box VmgBox = new(205, 473, 295, 498);

    /// <summary>HDG pill at the top centre.</summary>
    public static readonly DialLabel.Box HdgPill = new(207, 2, 293, 44);

    /// <summary>Baseline of the north-up notice, under the pill.</summary>
    public const double NorthUpNoticeY = 60;

    // Corner readouts: centre x of each column and the text baselines
    // of each row (top: label, angle, speed, unit; bottom: label, value,
    // unit).
    public const double ReadoutLeftX = 70;
    public const double ReadoutRightX = 430;
    public const double TopLabelY = 22;
    public const double TopValueY = 44;
    public const double TopSpeedY = 70;
    public const double TopUnitY = 84;
    public const double BottomLabelY = 440;
    public const double BottomValueY = 462;
    public const double BottomUnitY = 478;

    public enum ReadoutKind { Label, StaleLabel, Value, MissingValue, Unit }

    /// <summary>One text of a corner readout, centred on <paramref name="X"/>
    /// and standing on <paramref name="BaselineY"/>.</summary>
    public readonly record struct Readout(double X, double BaselineY, string Text, ReadoutKind Kind)
    {
        /// <summary>From the metrics the kind's CSS class sets in sail-steer.css
        /// (.sailsteer-label 11 px, upper case, letter-spacing 0.05em, weight
        /// 600 with .sailsteer-label-stale; .sailsteer-value 18 px, weight 600;
        /// .sailsteer-unit 10 px). A label is boxed as drawn, in capitals
        /// ("No live TW" reads "NO LIVE TW").</summary>
        internal DialLabel.Box Box => Kind switch
        {
            ReadoutKind.Label or ReadoutKind.StaleLabel => DialLabel.BoxOnBaseline(X, BaselineY, Text.ToUpperInvariant(),
                11, bold: Kind == ReadoutKind.StaleLabel, letterSpacingEm: 0.05),
            ReadoutKind.Unit => DialLabel.BoxOnBaseline(X, BaselineY, Text, 10, bold: false),
            ReadoutKind.Value or ReadoutKind.MissingValue => DialLabel.BoxOnBaseline(X, BaselineY, Text, 18, bold: true),
        };
    }

    /// <summary>The angles the dial shows, in degrees. The heading (0 without
    /// one: the card is north up) and the true wind direction are compass
    /// angles, the wind angles are off the bow, and the target is the polar's
    /// best true wind angle, while there is one to steer for.</summary>
    public readonly record struct Angles(double HeadingDeg, double? TwdDeg, double? TwaDeg, double? TargetTwaDeg, double? AwaDeg)
    {
        /// <summary>Both tacks at the wind angle sailed.</summary>
        public TackHeadings? Tacks => TacksAt(TwaDeg);

        /// <summary>Both tacks at the polar's best angle.</summary>
        public TackHeadings? TargetTacks => TacksAt(TargetTwaDeg);

        private TackHeadings? TacksAt(double? twaDeg) =>
            TwdDeg is double twd && twaDeg is double twa ? TackHeadings.From(twd, twa) : null;
    }

    public enum LabelKind { North, Cardinal, Bearing, Starboard, Port, Twd, TargetStarboard, TargetPort, Awd }

    /// <summary>What a ring label says, in which size and weight.</summary>
    public readonly record struct Face(LabelKind Kind, string Text, int FontSize, int FontWeight)
    {
        internal bool Bold => FontWeight >= 600;
    }

    /// <summary>A ring label, upright and centred on its anchor.</summary>
    public readonly record struct RingLabel(Face Face, double X, double Y)
    {
        internal DialLabel.Box Box => DialLabel.BoxAt(X, Y, Face.Text, Face.FontSize, Face.Bold);
    }

    /// <summary>The compass card, every 30° from north.</summary>
    private static readonly Face[] Card =
    [
        new(LabelKind.North, "N", 13, 700), Bearing("030"), Bearing("060"),
        Cardinal("E"), Bearing("120"), Bearing("150"),
        Cardinal("S"), Bearing("210"), Bearing("240"),
        Cardinal("W"), Bearing("300"), Bearing("330"),
    ];

    private const double CardStepDeg = 30;

    private static Face Cardinal(string text) => new(LabelKind.Cardinal, text, 13, 700);
    private static Face Bearing(string text) => new(LabelKind.Bearing, text, 10, 400);

    private static readonly Face Starboard = new(LabelKind.Starboard, "S", 11, 700);
    private static readonly Face Port = new(LabelKind.Port, "P", 11, 700);
    private static readonly Face Twd = new(LabelKind.Twd, "TWD", 10, 700);
    private static readonly Face TargetStarboard = new(LabelKind.TargetStarboard, "tgt", 8, 600);
    private static readonly Face TargetPort = new(LabelKind.TargetPort, "tgt", 8, 600);
    private static readonly Face Awd = new(LabelKind.Awd, "AWD", 10, 700);

    /// <summary>
    /// The ring labels in the order they are drawn, each at the screen angle
    /// of the bearing, arrow or tick it names.
    /// </summary>
    /// <param name="angles">What the dial shows; a mark without its angle has no label.</param>
    /// <param name="readouts">The corner texts as drawn.</param>
    /// <param name="northUpNotice">The notice under the HDG pill, null while
    /// it does not show.</param>
    public static List<RingLabel> Place(in Angles angles, ReadOnlySpan<Readout> readouts, string? northUpNotice)
    {
        // Beside the card: S, P, TWD, two tgt and AWD.
        var labels = new List<RingLabel>(Card.Length + 6);
        PlaceInside(labels, angles);
        PlaceOutside(labels, angles, Chrome(readouts, northUpNotice));
        return labels;
    }

    /// <summary>The labels inside the ring: the card, tgt and AWD. tgt sits just
    /// inside its tick and steps inward along its ray where a card label, the
    /// AWD label or the AWD arrow is in the way; tgt and the card share the
    /// compass frame, so it moves only with the wind, not with the
    /// heading.</summary>
    private static void PlaceInside(List<RingLabel> labels, in Angles angles)
    {
        var obstacles = new List<DialLabel.Box>(Card.Length + 2);
        for (int i = 0; i < Card.Length; i++)
            Add(Inside(Card[i], i * CardStepDeg - angles.HeadingDeg, CardLabelEdge, []));
        if (angles.AwaDeg is double awa)
        {
            Add(Inside(Awd, awa, AwdLabelEdge, []));
            obstacles.Add(DialLabel.RayBox(Cx, Cy, awa, AwdArrowTipR, AwdArrowBaseR, AwdArrowHalfWidth));
        }
        if (angles.TargetTacks is { } target)
        {
            var avoid = CollectionsMarshal.AsSpan(obstacles);
            labels.Add(Inside(TargetStarboard, target.Starboard - angles.HeadingDeg, TgtLabelEdge, avoid));
            labels.Add(Inside(TargetPort, target.Port - angles.HeadingDeg, TgtLabelEdge, avoid));
        }

        void Add(RingLabel label)
        {
            labels.Add(label);
            obstacles.Add(label.Box);
        }
    }

    /// <summary>The labels outside the ring: S, P and TWD, each at the first
    /// position (<see cref="DialLabel.PlaceOutside"/>) clear of
    /// <paramref name="chrome"/>, of the labels placed before it and of the
    /// other wind marks (S / P keep off the TWD arrow and the other layline
    /// tick, TWD off both ticks). The label of the tack sailed is always at
    /// the pill, S to port of it and P to starboard. Head to wind the three
    /// share a ray, which can be anywhere on the dial: with no heading the
    /// card shows north-up while TWD keeps its compass bearing.</summary>
    private static void PlaceOutside(List<RingLabel> labels, in Angles angles, ReadOnlySpan<DialLabel.Box> chrome)
    {
        if (angles.TwdDeg is not double twd) return;
        double twdOnScreen = twd - angles.HeadingDeg;
        if (angles.Tacks is not { } tacks)
        {
            labels.Add(Outside(Twd, twdOnScreen, TwdLabelEdge, chrome, []));
            return;
        }
        double starboardDeg = tacks.Starboard - angles.HeadingDeg;
        double portDeg = tacks.Port - angles.HeadingDeg;
        var twdArrow = DialLabel.RayBox(Cx, Cy, twdOnScreen, TwdArrowInnerR, TwdArrowOuterR, TwdArrowHalfWidth);
        var starboardTick = LaylineTickBox(starboardDeg);
        var portTick = LaylineTickBox(portDeg);
        var starboard = Outside(Starboard, starboardDeg, LaylineLabelEdge, chrome,
            [twdArrow, portTick], DialLabel.Side.Left);
        var port = Outside(Port, portDeg, LaylineLabelEdge, chrome,
            [twdArrow, starboardTick, starboard.Box], DialLabel.Side.Right);
        labels.Add(starboard);
        labels.Add(port);
        labels.Add(Outside(Twd, twdOnScreen, TwdLabelEdge, chrome,
            [starboardTick, portTick, starboard.Box, port.Box]));
    }

    /// <summary>What the outside labels move beside rather than print over:
    /// the HDG pill, the VMG meter and the corner readouts. The meter's box is
    /// held whether or not the meter shows, so a label never moves when the
    /// polar loads.</summary>
    private static DialLabel.Box[] Chrome(ReadOnlySpan<Readout> readouts, string? northUpNotice)
    {
        var chrome = new DialLabel.Box[readouts.Length + 2];
        chrome[0] = VmgBox;
        chrome[1] = northUpNotice is null ? HdgPill : HdgPillWith(northUpNotice);
        for (int i = 0; i < readouts.Length; i++)
            chrome[i + 2] = readouts[i].Box;
        return chrome;
    }

    // The notice is 12 px bold (.sailsteer-north-up).
    private static DialLabel.Box HdgPillWith(string notice)
    {
        var box = DialLabel.BoxOnBaseline(Cx, NorthUpNoticeY, notice, 12, bold: true);
        return new(Math.Min(HdgPill.Left, box.Left), HdgPill.Top,
            Math.Max(HdgPill.Right, box.Right), box.Bottom);
    }

    /// <summary>Bounds of a layline tick on the screen, with its round caps.</summary>
    private static DialLabel.Box LaylineTickBox(double screenDeg) =>
        DialLabel.RayBox(Cx, Cy, screenDeg, LaylineTickInnerR - LaylineTickWidth / 2,
            LaylineTickOuterR + LaylineTickWidth / 2, LaylineTickWidth / 2);

    private static RingLabel Inside(Face face, double screenDeg, double edgeRadius, ReadOnlySpan<DialLabel.Box> avoid)
    {
        var (x, y) = DialLabel.Place(Cx, Cy, screenDeg, edgeRadius, face.Text, face.FontSize, face.Bold, inside: true, avoid);
        return new(face, x, y);
    }

    private static RingLabel Outside(Face face, double screenDeg, double edgeRadius,
        ReadOnlySpan<DialLabel.Box> chrome, ReadOnlySpan<DialLabel.Box> placed, DialLabel.Side side = DialLabel.Side.Nearer)
    {
        var (x, y) = DialLabel.PlaceOutside(Cx, Cy, screenDeg, edgeRadius, face.Text, face.FontSize, face.Bold,
            chrome, placed, ViewBox, OutsideLabelMinRadius, side);
        return new(face, x, y);
    }
}
