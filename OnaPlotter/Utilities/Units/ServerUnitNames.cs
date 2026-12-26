namespace OnaPlotter.Utilities;

/// <summary>
/// The units of a Signal K unit preset. A preset names one per category,
/// <c>"depth": { "baseUnit": "m", "targetUnit": "foot", ... }</c>. Only the name
/// is taken, never the preset's formula or symbol: what Ona shows and reads
/// back is converted by <see cref="Unit"/> alone.
/// <para>A unit Ona does not know (Beaufort, psi, yards) and a category the
/// preset leaves out get Ona's own of <see cref="UnitSystem.NauticalMetric"/>,
/// under that unit's symbol.</para>
/// </summary>
public static class ServerUnitNames
{
    /// <summary>The unit system of a preset.</summary>
    /// <param name="targetUnit">The preset's unit for a category ("depth" to
    /// "foot"), null when it has none.</param>
    /// <param name="unknown">Takes what could not be shown as asked: "psi for
    /// pressure".</param>
    public static UnitSystem Read(Func<string, string?> targetUnit, ICollection<string> unknown)
    {
        var own = UnitSystem.NauticalMetric;
        return new UnitSystem(
            Of("speed", Speed, own.Speed),
            Of("depth", Depth, own.Depth),
            Of("length", Length, own.Length),
            Of("distance", Distance, own.Distance),
            Of("pressure", Pressure, own.Pressure));

        Unit Of(string category, Func<string, Unit?> known, Unit fallback)
        {
            if (targetUnit(category) is not { Length: > 0 } name) return fallback;
            if (known(name) is { } unit) return unit;
            unknown.Add($"{name} for {category}");
            return fallback;
        }
    }

    private static Unit? Speed(string name) => name switch
    {
        "kn" => Unit.Knots,
        "m/s" => Unit.MetersPerSecond,
        "km/h" => Unit.KilometersPerHour,
        "mph" => Unit.MilesPerHour,
        _ => null,
    };

    // The shipped presets say "m", the server's list of units "meter".
    private static Unit? Length(string name) => name switch
    {
        "m" or "meter" => Unit.Meters,
        "foot" => Unit.Feet,
        _ => null,
    };

    private static Unit? Depth(string name) => name == "fathom" ? Unit.Fathoms : Length(name);

    private static Unit? Distance(string name) => name switch
    {
        "naut-mile" => Unit.NauticalMiles,
        "kilometer" => Unit.Kilometers,
        "mile" => Unit.Miles,
        _ => null,
    };

    // A millibar is a hectopascal by its older name.
    private static Unit? Pressure(string name) => name switch
    {
        "hPa" or "mbar" => Unit.Hectopascals,
        "inHg" => Unit.InchesOfMercury,
        "mmHg" => Unit.MillimetersOfMercury,
        _ => null,
    };
}
