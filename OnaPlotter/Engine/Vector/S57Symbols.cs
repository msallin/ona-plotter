using System.Buffers.Text;

namespace OnaPlotter.Engine.Vector;

/// <summary>The kinds of S-57 objects that are marks.</summary>
internal enum S57Layer : byte
{
    Buoy,
    /// <summary>BOYINB, which without a shape is a super-buoy.</summary>
    InstallationBuoy,
    /// <summary>MORFAC, of which only mooring buoys are marks.</summary>
    Mooring,
    /// <summary>LITFLT and LITVES.</summary>
    LightFloat,
    Beacon,
    /// <summary>DAYMAR and TOPMAR.</summary>
    Top,
    Light,
    Wreck,
    Obstruction,
    Rock,
    /// <summary>LNDARE: an islet.</summary>
    Land,
    /// <summary>SOUNDG, whose points are soundings, not marks.</summary>
    Sounding,
}

/// <summary>The attributes of a feature that its symbol depends on: 0 and NaN
/// for none, the lists as the tile has them ("3,4,3").</summary>
internal ref struct S57Attributes
{
    /// <summary>BOYSHP, BCNSHP or TOPSHP, by the layer.</summary>
    public int Shape;
    public ReadOnlySpan<byte> Colours, Patterns;
    public int WaterLevel, Wreck, Mooring;
    public float DepthM;
}

/// <summary>
/// Which symbol a mark of an electronic chart gets, from its attributes. A
/// value nobody knows gives a generic symbol and never nothing, and a wreck,
/// rock or obstruction looks harmless only with proof: a known depth of
/// <see cref="DeepFromM"/> or more, or a wreck the chart calls not dangerous.
/// </summary>
internal static class S57Symbols
{
    /// <summary>The least depth over a hazard that needs no warning, the limit
    /// INT 1 has for a dangerous wreck. Ona does not know the boat's draught, so
    /// this is one for all.</summary>
    internal const float DeepFromM = 20;

    /// <summary>The priorities there are, 0 to 7: islet, deep hazard, a hazard
    /// that covers, is awash, shows or is dry, dangerous hazard, beacon, buoy,
    /// topmark, flare. The aids lie over the hazards: a hazard's disc would hide
    /// the small symbol of an aid, while it shows round one.</summary>
    internal const int Priorities = 8;

    /// <summary>The lowest priority of the hazards, and the lowest of the aids,
    /// above all hazards.</summary>
    internal const int DeepHazard = 1, FirstAid = 4;

    /// <summary>Which marks lie over which: the higher on top.</summary>
    internal static int PriorityOf(S57Shape shape) => shape.Family() switch
    {
        S57Family.Islet => 0,
        S57Family.Beacon => FirstAid,
        S57Family.Buoy => 5,
        S57Family.Topmark => 6,
        S57Family.Flare => 7,
        _ => shape.State() switch
        {
            S57HazardState.Deep => DeepHazard,
            S57HazardState.Dangerous => 3,
            S57HazardState.None or S57HazardState.Covers or S57HazardState.Awash or S57HazardState.Showing => 2,
        },
    };

    // S-57 codes of the attributes used here.
    private const int Cone = 1, Can = 2, Sphere = 3, Pillar = 4, Spar = 5, Barrel = 6, SuperBuoy = 7;
    private const int Tower = 3, Lattice = 4, Cairn = 6, Buoyant = 7;
    private const int WreckNotDangerous = 1, WreckDangerous = 2, WreckMast = 4, WreckShowingHull = 5;
    private const int DryAtHighWater = 1, AlwaysDry = 2, Underwater = 3, CoversAndUncovers = 4, Awash = 5;
    private const int MooringBuoy = 7;
    private const int White = 1, Red = 3, Green = 4, Yellow = 6, Magenta = 12;

    /// <summary>The symbol, or null for a mooring facility that is no mooring
    /// buoy and for a sounding, which is drawn without one.</summary>
    public static S57Symbol? Of(S57Layer layer, in S57Attributes a)
    {
        var symbol = SymbolOf(layer, a);
        return symbol is { IsHazard: true } hazard && !float.IsNaN(a.DepthM) ? hazard.WithDepth() : symbol;
    }

    /// <summary>Whether a mark is drawn with its depth on it: a hazard of known
    /// depth that does not show above the water, and the depth of a hazard's
    /// area.</summary>
    internal static bool ShowsDepth(S57Symbol symbol) => symbol.Shape.Family() == S57Family.Area
        || (symbol.HasDepth && symbol.Shape.State() is not (S57HazardState.None or S57HazardState.Showing));

    private static S57Symbol? SymbolOf(S57Layer layer, in S57Attributes a) => layer switch
    {
        S57Layer.Buoy => Colored(BuoyShape(a.Shape), a),
        S57Layer.InstallationBuoy => Colored(a.Shape == 0 ? S57Shape.BuoySuper : BuoyShape(a.Shape), a),
        S57Layer.Mooring => a.Mooring == MooringBuoy ? Colored(BuoyShape(a.Shape), a) : null,
        S57Layer.LightFloat => Colored(S57Shape.BuoySuper, a),
        S57Layer.Beacon => Colored(BeaconShape(a.Shape), a),
        S57Layer.Top => Colored(TopShape(a.Shape), a),
        S57Layer.Light => Flare(a.Colours),
        S57Layer.Wreck or S57Layer.Obstruction or S57Layer.Rock => S57Symbol.Of(Hazard(layer, a)),
        S57Layer.Land => S57Symbol.Of(S57Shape.Islet),
        S57Layer.Sounding => null,
    };

    // The first of these that fits; a row further up is a mark that lies higher
    // over the water, and whatever is not proved deep is a danger.
    private static S57Shape Hazard(S57Layer layer, in S57Attributes a)
    {
        float depth = a.DepthM;
        bool hasDepth = !float.IsNaN(depth), noDepthAbove = !hasDepth || depth <= 0;
        int level = a.WaterLevel;
        bool wreck = layer == S57Layer.Wreck;
        if (level is DryAtHighWater or AlwaysDry && noDepthAbove)
            return Of(layer, S57Shape.WreckShowing, S57Shape.ObstructionDry, S57Shape.RockDry);
        if (wreck && a.Wreck is WreckMast or WreckShowingHull && level != Underwater && noDepthAbove) return S57Shape.WreckShowing;
        if (level == CoversAndUncovers || (hasDepth && depth <= 0))
            return Of(layer, S57Shape.WreckDanger, S57Shape.ObstructionCovers, S57Shape.RockCovers);
        if (level == Awash) return Of(layer, S57Shape.WreckDanger, S57Shape.ObstructionDanger, S57Shape.RockAwash);
        bool isUnder = level is 0 or Underwater;
        // A wreck the chart calls dangerous, or that shows, is not made harmless
        // by a depth.
        bool isCalledDangerous = wreck && a.Wreck is WreckDangerous or WreckMast or WreckShowingHull;
        if (isUnder && !isCalledDangerous && depth >= DeepFromM)
            return Of(layer, S57Shape.WreckDeep, S57Shape.ObstructionDeep, S57Shape.RockDeep);
        if (isUnder && !hasDepth && wreck && a.Wreck == WreckNotDangerous) return S57Shape.WreckDeep;
        return Of(layer, S57Shape.WreckDanger, S57Shape.ObstructionDanger, S57Shape.RockDanger);

        static S57Shape Of(S57Layer layer, S57Shape wreck, S57Shape obstruction, S57Shape rock) =>
            layer == S57Layer.Wreck ? wreck : layer == S57Layer.Obstruction ? obstruction : rock;
    }

    private static S57Shape BuoyShape(int code) => code switch
    {
        Cone => S57Shape.BuoyCone,
        Can => S57Shape.BuoyCan,
        Sphere => S57Shape.BuoySphere,
        Pillar => S57Shape.BuoyPillar,
        Spar => S57Shape.BuoySpar,
        Barrel => S57Shape.BuoyBarrel,
        SuperBuoy => S57Shape.BuoySuper,
        _ => S57Shape.Buoy,
    };

    private static S57Shape BeaconShape(int code) => code switch
    {
        Tower or Lattice or Cairn => S57Shape.Tower,
        Buoyant => S57Shape.BuoySpar,
        _ => S57Shape.Stake,
    };

    private static S57Shape TopShape(int code) => code switch
    {
        1 or 15 or 24 or 29 => S57Shape.TopTriangleUp,
        2 or 16 or 25 => S57Shape.TopTriangleDown,
        3 or 26 or 32 => S57Shape.TopSphere,
        4 => S57Shape.TopTwoSpheres,
        5 => S57Shape.TopCan,
        7 => S57Shape.TopX,
        8 or 27 or 30 => S57Shape.TopCross,
        10 => S57Shape.TopConesPoint,
        11 => S57Shape.TopConesBase,
        12 or 18 or 31 => S57Shape.TopDiamond,
        9 or 19 => S57Shape.TopSquare,
        13 => S57Shape.TopConesUp,
        14 => S57Shape.TopConesDown,
        _ => S57Shape.TopBoard,
    };

    // The colours of a buoy, a beacon or a topmark: codes without equal
    // neighbours, the first three of them, and how they lie in the outline.
    private static S57Symbol Colored(S57Shape shape, in S57Attributes a)
    {
        Span<int> colors = stackalloc int[3];
        int count = 0;
        var rest = a.Colours;
        while (count < colors.Length && TryNext(ref rest, out int code))
        {
            if (count == 0 || colors[count - 1] != code) colors[count++] = code;
        }
        if (count == 0) return S57Symbol.Of(shape, c1: S57Symbol.UnknownColor);
        if (count == 1) return S57Symbol.Of(shape, c1: colors[0]);
        // A third there is none of is 0.
        return S57Symbol.Of(shape, PatternOf(a.Patterns), colors[0], colors[1], colors[2]);
    }

    private static S57Pattern PatternOf(ReadOnlySpan<byte> list)
    {
        bool squares = false, border = false;
        S57Pattern? first = null;
        while (TryNext(ref list, out int code))
        {
            squares |= code == 4;
            border |= code == 6;
            first ??= code switch { 1 => S57Pattern.Horizontal, 2 => S57Pattern.Vertical, 3 => S57Pattern.Diagonal, _ => null };
        }
        if (squares) return border ? S57Pattern.BorderedSquares : S57Pattern.Squares;
        if (border && first is null) return S57Pattern.Border;
        return first ?? S57Pattern.Horizontal;
    }

    // White and yellow lights flare yellow, red ones red, green ones green,
    // everything else magenta; of several colours the first two that differ
    // then.
    private static S57Symbol Flare(ReadOnlySpan<byte> colours)
    {
        Span<int> colors = stackalloc int[2];
        int count = 0;
        while (count < colors.Length && TryNext(ref colours, out int code))
        {
            int flare = code is White or Yellow ? Yellow : code is Red or Green ? code : Magenta;
            if (count == 0 || colors[0] != flare) colors[count++] = flare;
        }
        if (count == 0) colors[0] = Magenta;
        var shape = colors[0] switch
        {
            Yellow => S57Shape.FlareWhite,
            Red => S57Shape.FlareRed,
            Green => S57Shape.FlareGreen,
            _ => S57Shape.FlareOther,
        };
        return S57Symbol.Of(shape, c1: colors[0], c2: colors[1]);
    }

    // The next code of a list such as "3,4,3"; a part that is no code is the
    // unknown colour. False at the end, also of an empty list.
    private static bool TryNext(ref ReadOnlySpan<byte> list, out int code)
    {
        code = 0;
        if (list.IsEmpty) return false;
        int comma = list.IndexOf((byte)',');
        var part = comma < 0 ? list : list[..comma];
        list = comma < 0 ? default : list[(comma + 1)..];
        code = Utf8Parser.TryParse(part, out int number, out int read) && read == part.Length && number is >= 1 and <= 13
            ? number : S57Symbol.UnknownColor;
        return true;
    }
}
