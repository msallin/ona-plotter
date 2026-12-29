using OnaPlotter.Models;

namespace OnaPlotter.Services;

/// <summary>
/// The type codes of an AIS aid to navigation (message 21, ITU-R M.1371
/// table 74) as the symbols the chart has for them. A code says what the mark
/// is and whether it is fixed or floating, never that it is virtual: that is
/// <see cref="Aton.Virtual"/>.
/// <para>
/// The codes are the same all over the world: a port hand mark is one in both
/// buoyage regions, though its colour is not (<see cref="Utilities.IalaRegion"/>).
/// </para>
/// </summary>
public static class AtonTypeCatalog
{
    /// <summary>What the chart draws a mark as.</summary>
    public enum AtonSymbol
    {
        /// <summary>No type yet, or one without a symbol of its own.</summary>
        Unknown,
        Cardinal,
        Lateral,
        IsolatedDanger,
        SafeWater,
        Special,
        /// <summary>An AIS base station: no mark, but drawn among
        /// them.</summary>
        BaseStation,
    }

    /// <summary>The quarter of a cardinal mark or the side of a lateral
    /// one.</summary>
    public enum AtonSide
    {
        None,
        North, East, South, West,
        Port, Starboard,
    }

    /// <summary>A mark's symbol and its side.</summary>
    public readonly record struct AtonTypeInfo(AtonSymbol Symbol, AtonSide Side);

    /// <summary>The symbol of <paramref name="aton"/>: a base station's by
    /// its AIS class, any other's by its type.</summary>
    public static AtonTypeInfo For(Aton aton) => Lookup(aton.IsBaseStation ? BaseStationTypeId : aton.TypeId);

    private const int BaseStationTypeId = -1;

    /// <summary>Whether a mark of this type stands on the ground: it cannot
    /// leave its station, and table 73 has the off-position flag count for
    /// floating marks only.</summary>
    public static bool IsFixed(int? typeId) => typeId is 3 or (>= 5 and <= 19);

    /// <summary>The symbol of a type code. Codes 9 to 19 are beacons, 20 to
    /// 30 the same marks afloat. A preferred channel mark is drawn as the
    /// lateral mark it is a form of.</summary>
    public static AtonTypeInfo Lookup(int? typeId) => typeId switch
    {
        BaseStationTypeId => new(AtonSymbol.BaseStation, AtonSide.None),
        9 or 20 => new(AtonSymbol.Cardinal, AtonSide.North),
        10 or 21 => new(AtonSymbol.Cardinal, AtonSide.East),
        11 or 22 => new(AtonSymbol.Cardinal, AtonSide.South),
        12 or 23 => new(AtonSymbol.Cardinal, AtonSide.West),
        13 or 24 or 15 or 26 => new(AtonSymbol.Lateral, AtonSide.Port),
        14 or 25 or 16 or 27 => new(AtonSymbol.Lateral, AtonSide.Starboard),
        17 or 28 => new(AtonSymbol.IsolatedDanger, AtonSide.None),
        18 or 29 => new(AtonSymbol.SafeWater, AtonSide.None),
        19 or 30 => new(AtonSymbol.Special, AtonSide.None),
        _ => new(AtonSymbol.Unknown, AtonSide.None),
    };
}
