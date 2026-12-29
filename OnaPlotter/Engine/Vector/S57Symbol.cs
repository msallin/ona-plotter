namespace OnaPlotter.Engine.Vector;

/// <summary>The outline of a mark of an electronic chart. What it stands for is
/// <see cref="S57Shapes"/>'s.</summary>
// When adding a shape: add it before AreaDepth, its SpriteShape in the same
// place with its drawing in glChartSprites.js, what it stands for in S57Shapes,
// and its size and box in S57MarkLooks. The last two throw for one they lack.
public enum S57Shape : byte
{
    Islet,
    Stake, Tower,
    BuoyCan, BuoyCone, BuoySphere, BuoyPillar, BuoySpar, BuoyBarrel, BuoySuper, Buoy,
    TopTriangleUp, TopTriangleDown, TopSphere, TopTwoSpheres, TopCan, TopX, TopCross, TopConesPoint, TopConesBase,
    TopDiamond, TopSquare, TopConesUp, TopConesDown, TopBoard,
    FlareWhite, FlareRed, FlareGreen, FlareOther,
    WreckDeep, RockDeep, ObstructionDeep,
    WreckShowing, RockAwash, RockCovers, RockDry, ObstructionCovers, ObstructionDry,
    WreckDanger, RockDanger, ObstructionDanger,
    /// <summary>The depth over a wreck's or an obstruction's area, which is
    /// wide enough to see.</summary>
    AreaDepth,
}

/// <summary>What a mark stands for.</summary>
internal enum S57Family : byte
{
    Islet, Beacon, Buoy, Topmark, Flare, Wreck, Rock, Obstruction,
    /// <summary>The wide area of a wreck or an obstruction.</summary>
    Area,
}

/// <summary>What a hazard is to a boat; none for a mark that is no
/// hazard.</summary>
internal enum S57HazardState : byte
{
    None,
    /// <summary>Known to be deep enough, or called not dangerous by the
    /// chart.</summary>
    Deep,
    Covers,
    Awash,
    /// <summary>Above the water: dry, or a wreck that shows.</summary>
    Showing,
    /// <summary>None of the others: not known to be deep enough.</summary>
    Dangerous,
}

/// <summary>The one table of what each <see cref="S57Shape"/> stands for. Whoever
/// treats marks by their kind asks it, and lists no shapes.</summary>
internal static class S57Shapes
{
    /// <summary>How many shapes there are.</summary>
    internal const int Count = (int)S57Shape.AreaDepth + 1;

    private static readonly (S57Family Family, S57HazardState State)[] ByShape = Table();

    public static S57Family Family(this S57Shape shape) => ByShape[(int)shape].Family;

    public static S57HazardState State(this S57Shape shape) => ByShape[(int)shape].State;

    /// <summary>A wreck, a rock or an obstruction, or the area of one.</summary>
    public static bool IsHazard(this S57Shape shape) => shape.State() != S57HazardState.None;

    private static (S57Family, S57HazardState)[] Table()
    {
        var table = new (S57Family, S57HazardState)[Count];
        for (int i = 0; i < table.Length; i++) table[i] = Of((S57Shape)i);
        return table;
    }

    private static (S57Family, S57HazardState) Of(S57Shape shape) => shape switch
    {
        S57Shape.Islet => (S57Family.Islet, S57HazardState.None),
        S57Shape.Stake or S57Shape.Tower => (S57Family.Beacon, S57HazardState.None),
        S57Shape.BuoyCan or S57Shape.BuoyCone or S57Shape.BuoySphere or S57Shape.BuoyPillar or S57Shape.BuoySpar
            or S57Shape.BuoyBarrel or S57Shape.BuoySuper or S57Shape.Buoy => (S57Family.Buoy, S57HazardState.None),
        S57Shape.TopTriangleUp or S57Shape.TopTriangleDown or S57Shape.TopSphere or S57Shape.TopTwoSpheres or S57Shape.TopCan
            or S57Shape.TopX or S57Shape.TopCross or S57Shape.TopConesPoint or S57Shape.TopConesBase or S57Shape.TopDiamond
            or S57Shape.TopSquare or S57Shape.TopConesUp or S57Shape.TopConesDown or S57Shape.TopBoard
            => (S57Family.Topmark, S57HazardState.None),
        S57Shape.FlareWhite or S57Shape.FlareRed or S57Shape.FlareGreen or S57Shape.FlareOther => (S57Family.Flare, S57HazardState.None),
        S57Shape.WreckDeep => (S57Family.Wreck, S57HazardState.Deep),
        S57Shape.WreckShowing => (S57Family.Wreck, S57HazardState.Showing),
        S57Shape.WreckDanger => (S57Family.Wreck, S57HazardState.Dangerous),
        S57Shape.RockDeep => (S57Family.Rock, S57HazardState.Deep),
        S57Shape.RockCovers => (S57Family.Rock, S57HazardState.Covers),
        S57Shape.RockAwash => (S57Family.Rock, S57HazardState.Awash),
        S57Shape.RockDry => (S57Family.Rock, S57HazardState.Showing),
        S57Shape.RockDanger => (S57Family.Rock, S57HazardState.Dangerous),
        S57Shape.ObstructionDeep => (S57Family.Obstruction, S57HazardState.Deep),
        S57Shape.ObstructionCovers => (S57Family.Obstruction, S57HazardState.Covers),
        S57Shape.ObstructionDry => (S57Family.Obstruction, S57HazardState.Showing),
        S57Shape.ObstructionDanger => (S57Family.Obstruction, S57HazardState.Dangerous),
        // Whatever its depth: that is written on it.
        S57Shape.AreaDepth => (S57Family.Area, S57HazardState.Dangerous),
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "a shape without a kind"),
    };
}

/// <summary>How the colours of a mark lie in its outline; SpritePattern's
/// numbers.</summary>
public enum S57Pattern : byte
{
    Horizontal = 0,
    Vertical = 1,
    Diagonal = 2,
    Squares = 3,
    Border = 4,
    BorderedSquares = 5,
}

/// <summary>What a mark looks like, apart from the theme. One int, so it
/// compares and hashes for nothing: the shape in bits 0-7, the pattern in 8-11,
/// the colours, as IHO codes, in 12-15, 16-19 and 20-23, and whether the depth
/// over a hazard is known in bit 24.</summary>
public readonly record struct S57Symbol(int Packed)
{
    /// <summary>A colour nobody says; IHO codes are 1 to 13.</summary>
    public const int UnknownColor = 14;

    private const int DepthBit = 1 << 24;

    public static S57Symbol Of(S57Shape shape, S57Pattern pattern = default, int c1 = 0, int c2 = 0, int c3 = 0) =>
        new((int)shape | (int)pattern << 8 | c1 << 12 | c2 << 16 | c3 << 20);

    public S57Shape Shape => (S57Shape)(Packed & 0xFF);

    public S57Pattern Pattern => (S57Pattern)(Packed >> 8 & 0xF);

    /// <summary>Colour <paramref name="i"/> of 0 to 2; 0 for none.</summary>
    public int Color(int i) => Packed >> (12 + 4 * i) & 0xF;

    /// <summary>A wreck, a rock or an obstruction, or the area of one.</summary>
    public bool IsHazard => Shape.IsHazard();

    /// <summary>A hazard whose depth is known.</summary>
    public bool HasDepth => (Packed & DepthBit) != 0;

    /// <summary>The same symbol of a hazard whose depth is known.</summary>
    public S57Symbol WithDepth() => new(Packed | DepthBit);
}

/// <summary>A mark as its tile has it. X and Y are shares of the tile's side,
/// [0, 1), multiples of half of 1/extent and so exact in a float. DepthM is the
/// depth over a hazard (VALSOU), NaN for none. Facts is where its facts start
/// in the tile's (<see cref="S57FactReader"/>), -1 for none.</summary>
public readonly record struct S57Mark(float X, float Y, S57Symbol Symbol, float DepthM, int Facts = -1);

/// <summary>A sounding as its tile has it: X and Y as <see cref="S57Mark"/>'s,
/// DepthM the depth (DEPTH), negative where it dries.</summary>
internal readonly record struct S57Sounding(float X, float Y, float DepthM);
