namespace OnaPlotter.Engine.Vector;

/// <summary>What the outline of a mark of an electronic chart is, in the order
/// in which marks lie over each other: the islets at the bottom, the dangerous
/// hazards on top (<see cref="S57Symbols.PriorityOf"/>).</summary>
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
/// compares and hashes for nothing: the shape in bits 0-7, the pattern in 8-11
/// and the colours, as IHO codes, in 12-15, 16-19 and 20-23.</summary>
public readonly record struct S57Symbol(int Packed)
{
    /// <summary>A colour nobody says; IHO codes are 1 to 13.</summary>
    public const int UnknownColor = 14;

    public static S57Symbol Of(S57Shape shape, S57Pattern pattern = default, int c1 = 0, int c2 = 0, int c3 = 0) =>
        new((int)shape | (int)pattern << 8 | c1 << 12 | c2 << 16 | c3 << 20);

    public S57Shape Shape => (S57Shape)(Packed & 0xFF);

    public S57Pattern Pattern => (S57Pattern)(Packed >> 8 & 0xF);

    /// <summary>Colour <paramref name="i"/> of 0 to 2; 0 for none.</summary>
    public int Color(int i) => Packed >> (12 + 4 * i) & 0xF;

    /// <summary>A wreck, a rock or an obstruction.</summary>
    public bool IsHazard => Shape >= S57Shape.WreckDeep;
}

/// <summary>A mark as its tile has it. X and Y are shares of the tile's side,
/// [0, 1), multiples of 1/extent and so exact in a float. DepthM is the depth
/// over a hazard (VALSOU), NaN for none.</summary>
public readonly record struct S57Mark(float X, float Y, S57Symbol Symbol, float DepthM);
