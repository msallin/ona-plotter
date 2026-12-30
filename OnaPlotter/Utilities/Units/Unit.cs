using System.Globalization;

namespace OnaPlotter.Utilities;

/// <summary>
/// A unit a value is shown and entered in: its symbol, its size in the SI unit
/// of its quantity (m/s, m, Pa) and the digits it is read with. The app works
/// in SI and in the stored units; a value becomes a number of another unit
/// here and nowhere else.
/// <para>Two units are the same when they are the same instance.</para>
/// </summary>
/// <remarks>A new unit needs an instance here, its name on the server in
/// <see cref="ServerUnitNames"/>, and a digit count that suits it.</remarks>
public sealed class Unit
{
    /// <summary>Knots in a meter per second. A speed is multiplied or divided
    /// by it where <see cref="Knots"/> could differ in the last digit, and in
    /// constants.</summary>
    public const double MsToKnots = 1.94384;

    /// <summary>Meters in a nautical mile, for constants.</summary>
    public const double MetersPerNm = 1852.0;

    public static readonly Unit Knots = new("kn", "knots", 1 / MsToKnots, 1);
    public static readonly Unit MetersPerSecond = new("m/s", "meters per second", 1, 1);
    public static readonly Unit KilometersPerHour = new("km/h", "kilometers per hour", 1 / 3.6, 1);
    public static readonly Unit MilesPerHour = new("mph", "miles per hour", 0.44704, 1);

    public static readonly Unit Meters = new("m", "meters", 1, 1);
    public static readonly Unit Feet = new("ft", "feet", 0.3048, 1);
    public static readonly Unit Fathoms = new("fm", "fathoms", 1.8288, 1);

    public static readonly Unit NauticalMiles = new("nm", "nautical miles", MetersPerNm, 1, 2);
    public static readonly Unit Kilometers = new("km", "kilometers", 1000, 1, 2);
    public static readonly Unit Miles = new("mi", "miles", 1609.344, 1, 2);

    public static readonly Unit Hectopascals = new("hPa", "hectopascals", 100, 0);
    public static readonly Unit InchesOfMercury = new("inHg", "inches of mercury", 3386.389, 2);
    public static readonly Unit MillimetersOfMercury = new("mmHg", "millimeters of mercury", 133.322387415, 0);

    private static readonly string[] Fixed = ["F0", "F1", "F2", "F3"];
    private static readonly string[] Trimmed = ["0", "0.#", "0.##"];

    private readonly double _si;
    private readonly int _decimals;
    private readonly int _decimalsBelowTen;

    private Unit(string symbol, string name, double si, int decimals, int? decimalsBelowTen = null)
    {
        Symbol = symbol;
        Name = name;
        _si = si;
        _decimals = decimals;
        _decimalsBelowTen = decimalsBelowTen ?? decimals;
    }

    /// <summary>What stands beside the number: "kn", "ft".</summary>
    public string Symbol { get; }

    /// <summary>The unit in words, for a label: "knots", "feet".</summary>
    public string Name { get; }

    /// <summary>A value of the SI unit in this one.
    /// <code>Feet.FromSi(3.048) -> 10    Knots.FromSi(1) -> 1.94384</code></summary>
    public double FromSi(double si) => si / _si;

    /// <summary>A value of this unit in the SI unit.
    /// <code>Feet.ToSi(10) -> 3.048</code></summary>
    public double ToSi(double value) => value * _si;

    /// <inheritdoc cref="ToSi(double)"/>
    public double? ToSi(double? value) => value is double v ? ToSi(v) : null;

    /// <summary><paramref name="value"/> of this unit in
    /// <paramref name="other"/>; the very same number when that is this unit.
    /// <code>NauticalMiles.To(Kilometers, 0.5) -> 0.926</code></summary>
    public double To(Unit other, double value) => ReferenceEquals(other, this) ? value : other.FromSi(ToSi(value));

    /// <summary>An SI value as the number the helm reads, "--" for none. A
    /// distance has two decimals below ten.
    /// <code>Knots.Text(2.6) -> "5.1"    Feet.Text(3) -> "9.8"    NauticalMiles.Text(20000) -> "10.8"</code></summary>
    public string Text(double? si)
    {
        if (si is not double v || !double.IsFinite(v)) return Missing;
        double shown = FromSi(v);
        return shown.ToString(Fixed[shown < 10 ? _decimalsBelowTen : _decimals], CultureInfo.InvariantCulture);
    }

    /// <summary>The same with <paramref name="decimals"/> decimals, 0 to 3.</summary>
    public string Text(double? si, int decimals) =>
        si is double v && double.IsFinite(v)
            ? FromSi(v).ToString(Fixed[decimals], CultureInfo.InvariantCulture)
            : Missing;

    /// <summary>A figure of a text rather than a reading, without trailing
    /// zeros: "under 3 kn", "within 0.25 nm".</summary>
    public string Brief(double si)
    {
        double shown = FromSi(si);
        return shown.ToString(Trimmed[shown < 10 ? _decimalsBelowTen : _decimals], CultureInfo.InvariantCulture);
    }

    /// <summary>A depth of a chart as its figure, never deeper than it is: cut
    /// off to a tenth, and to whole numbers from 31, never rounded. A depth
    /// gets less and a drying height (negative) more. Finite values only.
    /// <code>Feet.DepthFigure(1.8) -> 5.9    Meters.DepthFigure(31.4) -> 31</code></summary>
    public DepthFigure DepthFigure(double si)
    {
        // The tolerance, a tenth of a millimetre at most, takes 1.8f for 1.8.
        double tenths = Math.Floor(FromSi(si) * 10 + 1e-3);
        bool isDrying = tenths < 0;
        int size = (int)Math.Min(Math.Abs(tenths), MaxDepthTenths);
        if (size < WholeDepthsFromTenths) return new(size / 10, size % 10, isDrying);
        return new(isDrying ? (size + 9) / 10 : size / 10, -1, isDrying);
    }

    /// <summary><see cref="DepthFigure"/> as text: "5.9", "-1.0", "31"; "--" for
    /// none or not finite.</summary>
    public string DepthText(double? si)
    {
        if (si is not double v || !double.IsFinite(v)) return Missing;
        var figure = DepthFigure(v);
        string whole = (figure.IsDrying ? "-" : "") + figure.Whole.ToString(CultureInfo.InvariantCulture);
        return figure.Tenth < 0 ? whole : whole + "." + figure.Tenth.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Whether a chart writes the tenth of a depth as a small lowered
    /// digit. Not for fathoms, where a lowered 3 means 3 feet.</summary>
    public bool LowersTenths => ReferenceEquals(this, Meters) || ReferenceEquals(this, Feet);

    private const int WholeDepthsFromTenths = 310, MaxDepthTenths = 99_999;

    /// <summary>The digits a value from another unit is entered with: enough
    /// that what was typed stands there again.</summary>
    public string EntryFormat => _decimalsBelowTen == _decimals ? "0.##" : "0.###";

    /// <summary>What stands for a value that is not known.</summary>
    public const string Missing = "--";

    public override string ToString() => Symbol;
}
