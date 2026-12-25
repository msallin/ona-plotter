using OnaPlotter.Engine.Render;

namespace OnaPlotter.Utilities;

/// <summary>
/// Central AIS visual catalogue: ship-type -> colour, ship-type ->
/// coarse-category (for the inside glyph), for the chart's AIS markers
/// and vectors. The colours are fixed: no theme or night mode changes
/// them.
///
/// <para>Palette is tuned for blue water: all warm earth hues so every
/// vessel reads clearly against OSM/OpenSeaMap tiles.</para>
/// </summary>
public static class AisPalette
{
    public static readonly Rgba Cargo     = Hex(0x7d9b76);  // sage green - commercial bulk
    public static readonly Rgba Tanker    = Hex(0xc9a27e);  // warm tan - oil / liquid
    public static readonly Rgba Passenger = Hex(0xb589b0);  // muted plum - civilian
    public static readonly Rgba Fishing   = Hex(0xd4a850);  // muted gold - nets
    public static readonly Rgba Sailing   = Hex(0xe28862);  // warm coral
    public static readonly Rgba Pleasure  = Hex(0xf2b785);  // pale apricot
    public static readonly Rgba Tug       = Hex(0xc0a080);  // warm beige
    public static readonly Rgba Military  = Hex(0x8a7a7a);  // muted brown-gray
    public static readonly Rgba Sar       = Hex(0xd17056);  // terracotta ("rescue orange" toned down)
    public static readonly Rgba Default   = Hex(0xe0c9a6);  // warm cream for unclassified

    /// <summary>Maps a SignalK <c>design.aisShipType</c> string to the
    /// closest palette entry by substring match. Returns the Default
    /// cream for unrecognised or null types.
    /// <para>Per-vessel hot path on every AIS update (200+ vessels at
    /// ~3 Hz). Uses <see cref="StringComparison.OrdinalIgnoreCase"/>
    /// instead of allocating a lowercased copy + Contains chain so
    /// the loop's per-vessel string allocations drop from ~3 to 0.</para></summary>
    public static Rgba ShipTypeColor(string? shipType)
    {
        if (string.IsNullOrWhiteSpace(shipType)) return Default;
        const StringComparison Cmp = StringComparison.OrdinalIgnoreCase;
        if (shipType.Contains("cargo", Cmp))     return Cargo;
        if (shipType.Contains("tanker", Cmp))    return Tanker;
        if (shipType.Contains("passenger", Cmp)) return Passenger;
        if (shipType.Contains("fishing", Cmp))   return Fishing;
        if (shipType.Contains("sailing", Cmp))   return Sailing;
        if (shipType.Contains("pleasure", Cmp))  return Pleasure;
        if (shipType.Contains("tug", Cmp))       return Tug;
        if (shipType.Contains("military", Cmp))  return Military;
        if (shipType.Contains("sar", Cmp))       return Sar;
        return Default;
    }

    /// <summary>
    /// Coarse shape-glyph category used on the AIS chevron for colour-
    /// blind accessibility. Four buckets (sail / fish / commercial /
    /// service); unknown returns <see cref="ShipCategory.None"/> so the
    /// chevron renders plain. Same allocation-free OrdinalIgnoreCase
    /// contract as <see cref="ShipTypeColor"/>.
    /// </summary>
    public static ShipCategory ShipTypeCategory(string? shipType)
    {
        if (string.IsNullOrWhiteSpace(shipType)) return ShipCategory.None;
        const StringComparison Cmp = StringComparison.OrdinalIgnoreCase;
        if (shipType.Contains("sail", Cmp))     return ShipCategory.Sail;
        if (shipType.Contains("pleasure", Cmp)) return ShipCategory.Sail;
        if (shipType.Contains("fish", Cmp))     return ShipCategory.Fish;
        if (shipType.Contains("cargo", Cmp))    return ShipCategory.Commercial;
        if (shipType.Contains("tanker", Cmp))   return ShipCategory.Commercial;
        if (shipType.Contains("passenger", Cmp))return ShipCategory.Commercial;
        if (shipType.Contains("tug", Cmp))      return ShipCategory.Commercial;
        if (shipType.Contains("military", Cmp)) return ShipCategory.Service;
        if (shipType.Contains("sar", Cmp))      return ShipCategory.Service;
        return ShipCategory.None;
    }

    private static Rgba Hex(int rgb) => new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255);
}
