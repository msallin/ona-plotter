namespace OnaPlotter.Engine.Vector;

/// <summary>What the outline of a mark of an electronic chart is, declared in
/// groups of one kind each. Which marks lie over which is
/// <see cref="S57Symbols.PriorityOf"/>'s: the aids over the hazards.</summary>
// When adding a shape: add it in its group, its drawing in glChartSprites.js
// with its SpriteShape in the same place, and its box in S57MarkLooks.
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

    /// <summary>A wreck, a rock or an obstruction.</summary>
    public bool IsHazard => Shape >= S57Shape.WreckDeep;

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
