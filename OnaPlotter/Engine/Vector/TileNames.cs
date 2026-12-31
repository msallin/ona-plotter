namespace OnaPlotter.Engine.Vector;

/// <summary>
/// What a name of the map names, the most important to a sailor first: where
/// two names have no room beside each other the earlier class stays, within one
/// class the lower <see cref="TileName.Rank"/>.
/// </summary>
// When adding a class: insert it at its importance, give it its rule and its
// look in OsmBaseNames.
public enum NameClass : byte
{
    Marina,
    /// <summary>Another harbour.</summary>
    Harbour,
    /// <summary>A city that is on small-scale charts too.</summary>
    MajorCity,
    City,
    Island,
    Town,
    /// <summary>A sea or an ocean.</summary>
    Sea,
    Bay,
    Strait,
    /// <summary>A national park or a nature reserve, where anchoring and
    /// fishing may have rules.</summary>
    Park,
    Airport,
    /// <summary>A dock, a quay, a harbour master or a place of sailing.</summary>
    Dock,
    /// <summary>A river with banks on the map.</summary>
    River,
    Village,
    /// <summary>A part of a town.</summary>
    Suburb,
    /// <summary>A canal, or a harbour basin mapped as one, with banks on the
    /// map.</summary>
    Canal,
    Hamlet,
    FerryTerminal,
    /// <summary>A river or a canal that is a mere line on the map
    /// (<see cref="RiverAreas"/>).</summary>
    Brook,
    /// <summary>A lake, a harbour basin or a pond: the tiles do not tell them
    /// apart.</summary>
    Lake,
}

/// <summary>One name of a tile.</summary>
/// <param name="Key">The same in the tiles of every zoom that have the name of
/// the same thing, and hardly ever another's. Two names of one text close
/// together share it.</param>
/// <param name="TextKey">The same for the same name, whatever the symbol before
/// it.</param>
/// <param name="Anchor">Where its middle belongs, in the world copy from
/// 0 to 1.</param>
/// <param name="Rank">The importance within the class, the lowest first; 0
/// where the tiles have none.</param>
/// <param name="Length">Of the line it names, in world units; 0 for a name of
/// a point.</param>
/// <param name="Text">What is drawn: the name, with what says its class before
/// it (<see cref="OsmBaseNames.SymbolOf"/>).</param>
public readonly record struct TileName(long Key, long TextKey, WorldPoint Anchor, NameClass Class, ushort Rank,
    float Length, string Text)
{
    /// <summary>A piece of a river or a canal, which has its name in every tile
    /// it runs through.</summary>
    public bool IsPiece => Class is NameClass.River or NameClass.Canal or NameClass.Brook;
}

/// <summary>The names of one tile layer.</summary>
/// <param name="Layer">The tile layer.</param>
/// <param name="Key">The tag that says what a feature is.</param>
/// <param name="Rules">Which of its values have a name worth showing.</param>
public sealed record NameLayer(string Layer, string Key, NameRule[] Rules)
{
    /// <summary>The lines of the layer come whole into every tile they touch,
    /// so that one tile alone can tell their middle; those of other layers end
    /// a little past the tile's edge.</summary>
    public bool HasWholeLines { get; init; }
}

/// <summary>Which features of a layer have a name worth showing.</summary>
/// <param name="Value">The value of the layer's tag.</param>
/// <param name="MaxRank">Only features of this rank or a lower one; the
/// others take the next rule that fits.</param>
public readonly record struct NameRule(string Value, NameClass Class, ushort MaxRank = ushort.MaxValue)
{
    /// <summary>The <see cref="Value"/> of a rule that takes every value but
    /// those in <see cref="Except"/>.</summary>
    public const string AnyValue = "";

    /// <summary>The values a rule for <see cref="AnyValue"/> leaves out.</summary>
    public string[] Except { get; init; } = [];
}
