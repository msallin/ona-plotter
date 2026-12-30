using System.Globalization;

namespace OnaPlotter.Utilities;

/// <summary>
/// The units the helm reads and enters, one per kind of value. For display and
/// input only: settings, alarm rules, the server and the exports know nothing
/// of it.
/// </summary>
/// <param name="Speed">Boat and wind speed, set and drift.</param>
/// <param name="Depth">Water: the sounder, the clearance under the keel.</param>
/// <param name="Length">What is measured on and around the boat: hulls, chain,
/// the anchor circle, the last metres to a waypoint.</param>
/// <param name="Distance">What is sailed.</param>
/// <param name="Pressure">The barometer.</param>
public sealed record UnitSystem(Unit Speed, Unit Depth, Unit Length, Unit Distance, Unit Pressure)
{
    /// <summary>Knots, nautical miles, metres and hPa: Ona's own units, for a
    /// server that has no preference.</summary>
    public static readonly UnitSystem NauticalMetric =
        new(Unit.Knots, Unit.Meters, Unit.Meters, Unit.NauticalMiles, Unit.Hectopascals);

    public static readonly UnitSystem NauticalImperialUs =
        new(Unit.Knots, Unit.Feet, Unit.Feet, Unit.NauticalMiles, Unit.InchesOfMercury);

    public static readonly UnitSystem NauticalImperialUk =
        new(Unit.Knots, Unit.Feet, Unit.Feet, Unit.NauticalMiles, Unit.Hectopascals);

    public static readonly UnitSystem Metric =
        new(Unit.KilometersPerHour, Unit.Meters, Unit.Meters, Unit.Kilometers, Unit.Hectopascals);

    public static readonly UnitSystem ImperialUs =
        new(Unit.MilesPerHour, Unit.Feet, Unit.Feet, Unit.Miles, Unit.InchesOfMercury);

    public static readonly UnitSystem ImperialUk =
        new(Unit.MilesPerHour, Unit.Feet, Unit.Feet, Unit.Miles, Unit.Hectopascals);

    private const double HectareSqM = 10_000, AcreSqM = 4046.8564224, SquareKilometerSqM = 1_000_000;

    /// <summary>Tide and wave heights: the unit of the depth, but nobody reads
    /// a wave in fathoms.</summary>
    public Unit Height => Depth == Unit.Fathoms ? Length : Depth;

    /// <summary>How far away something ashore is (a tide station). Beside
    /// nautical miles and metres that is kilometres.</summary>
    public Unit Ashore => Distance == Unit.NauticalMiles && Length == Unit.Meters ? Unit.Kilometers : Distance;

    /// <summary>
    /// A distance split into magnitude and unit, so that markup can dim the
    /// unit (<c>.hud-unit</c>): whole <see cref="Length"/> units under 1000 m,
    /// <see cref="Distance"/> with two decimals from what rounds to 1000 m.
    /// Null or not finite gives "--" and no unit.
    /// <code>
    /// 500 -> ("500", "m")    1852 -> ("1.00", "nm")    null -> ("--", "")
    /// in feet: 500 -> ("1640", "ft")
    /// </code>
    /// </summary>
    public DistanceText NearOrFar(double? meters)
    {
        if (meters is not double v || !double.IsFinite(v)) return DistanceText.Missing;
        return IsNear(v) ? new(Length.Text(v, 0), Length.Symbol) : new(Distance.Text(v, 2), Distance.Symbol);
    }

    /// <summary>A CPA limit, which is set in nautical miles: in
    /// <see cref="Distance"/>, or in <see cref="Length"/> below a tenth of a
    /// nautical mile, as harbour limits are.
    /// <code>463 -> "0.25 nm"    50 -> "50 m"</code></summary>
    public string CpaLimit(double meters) => IsShortCpaLimit(meters)
        ? $"{Length.Text(meters, 0)} {Length.Symbol}"
        : $"{Distance.Brief(meters)} {Distance.Symbol}";

    /// <summary>Whether a CPA limit is read as a length.</summary>
    public static bool IsShortCpaLimit(double meters) => meters < 0.1 * Unit.MetersPerNm;

    /// <summary>An anchor's alarm radius in <see cref="Length"/> units: whole
    /// ones, with a decimal below ten.
    /// <code>50 -> "50"    0.4 -> "0.4"    in feet: 50 -> "164"</code></summary>
    public string Radius(double meters) =>
        Length.Text(meters, Math.Round(Length.FromSi(meters), 1) < 10 ? 1 : 0);

    /// <summary>Whether a distance is read in the <see cref="Length"/> unit.
    /// The metres are rounded first: 999.6 m is "0.54 nm", never "1000 m".</summary>
    public static bool IsNear(double meters) => Math.Round(meters) < 1000;

    /// <summary>
    /// Cross-track error as magnitude, unit and side, the side spelled the way
    /// the HUD names sides elsewhere ("35° STBD"), so it can't be read as
    /// South. Signal K convention: positive = starboard. No side when the shown
    /// magnitude is zero; null or not finite gives "--".
    /// <code>
    /// 296 -> ("296", "m", "STBD")    -50 -> ("50", "m", "PORT")
    /// 1852 -> ("1.00", "nm", "STBD")    0.3 -> ("0", "m", "")
    /// </code>
    /// </summary>
    public XteText Xte(double? meters)
    {
        if (meters is not double v || !double.IsFinite(v)) return XteText.Missing;
        var d = NearOrFar(Math.Abs(v));
        string side = d.Magnitude == "0" ? "" : v > 0 ? "STBD" : "PORT";
        return new XteText(d.Magnitude, d.Unit, side);
    }

    /// <summary>An area: "1,234 m²" under a hectare, "2.4 ha" under a square
    /// kilometre, then "3.21 km²"; on a boat that reads feet "13,283 ft²", "5.9
    /// ac", then square miles of its kind.</summary>
    public string Area(double squareMeters)
    {
        bool metric = Length == Unit.Meters;
        if (squareMeters < HectareSqM)
            return Math.Round(Squared(Length, squareMeters), MidpointRounding.AwayFromZero)
                .ToString("#,0", CultureInfo.InvariantCulture) + " " + Length.Symbol + "²";
        if (squareMeters < SquareKilometerSqM)
            return (squareMeters / (metric ? HectareSqM : AcreSqM)).ToString("F1", CultureInfo.InvariantCulture)
                + (metric ? " ha" : " ac");
        var far = metric ? Unit.Kilometers : Distance;
        return Squared(far, squareMeters).ToString("F2", CultureInfo.InvariantCulture) + " " + far.Symbol + "²";
    }

    private static double Squared(Unit unit, double squareMeters) => unit.FromSi(unit.FromSi(squareMeters));
}

/// <summary>A formatted distance: magnitude and unit apart, so markup can
/// dim the unit. <see cref="ToString"/> gives the plain-text form
/// ("500 m", "1.00 nm", "--").</summary>
public readonly record struct DistanceText(string Magnitude, string Unit)
{
    /// <summary>No distance: "--", no unit.</summary>
    public static readonly DistanceText Missing = new("--", "");

    public override string ToString() => Unit.Length == 0 ? Magnitude : Magnitude + " " + Unit;
}

/// <summary>A formatted cross-track error: magnitude, unit and side
/// ("STBD" / "PORT" / ""). <see cref="ToString"/> gives the plain-text
/// form ("296 m STBD", "0 m", "--").</summary>
public readonly record struct XteText(string Magnitude, string Unit, string Side)
{
    /// <summary>No XTE: "--", no unit, no side.</summary>
    public static readonly XteText Missing = new("--", "", "");

    public override string ToString() =>
        Unit.Length == 0 ? Magnitude
        : Side.Length == 0 ? Magnitude + " " + Unit
        : Magnitude + " " + Unit + " " + Side;
}
