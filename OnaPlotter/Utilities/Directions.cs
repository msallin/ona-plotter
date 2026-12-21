using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// The one place that knows true north from magnetic north. Everything
/// that converts, compares, or labels a direction goes through here:
/// <list type="bullet">
///   <item>Geometry is true north (the chart, AIS, the radar):
///         <see cref="MagneticToTrue"/> brings a magnetic sensor value onto
///         it, never an uncorrected guess.</item>
///   <item>A readout shows the reference of the value it shows
///         (<see cref="DirectionReading"/>), whatever the preference asked
///         for, because the preferred path may be missing.</item>
///   <item>A direction the app derives in true north (a bearing, an AIS
///         course, the wind direction, the current's set) is shown in the
///         helm's course reference by <see cref="Show"/>: magnetic when the
///         helm prefers magnetic and a variation is known, true otherwise,
///         always with its T / M.</item>
///   <item>Two directions are compared (leeway, autopilot error) only in
///         one reference (<see cref="SignedDifference"/>).</item>
/// </list>
/// Variation is east-positive radians (SignalK
/// <c>navigation.magneticVariation</c>): true = magnetic + variation.
/// The chart's own rotation rule is <see cref="ChartRotation"/>; JS labels
/// apply the <see cref="ShownReference"/> C# resolves.
/// </summary>
public static class Directions
{
    private const double TwoPi = 2 * Math.PI;

    /// <summary>An angle in radians wrapped into 0..2π.
    /// <code>-0.1 -> 2π - 0.1    2π -> 0    -1e-17 -> 0</code></summary>
    public static double Normalize(double rad)
    {
        double r = rad % TwoPi;
        if (r >= 0) return r;
        // A remainder a hair below zero rounds up to exactly 2π when
        // shifted; that is north.
        r += TwoPi;
        return r < TwoPi ? r : 0;
    }

    /// <summary>Magnetic to true, in 0..2π.
    /// <code>magnetic 350°, variation +15° (east) -> 5°</code></summary>
    public static double MagneticToTrue(double magneticRad, double variationRad) =>
        Normalize(magneticRad + variationRad);

    /// <summary>True to magnetic, in 0..2π.
    /// <code>true 5°, variation +15° (east) -> 350°</code></summary>
    public static double TrueToMagnetic(double trueRad, double variationRad) =>
        Normalize(trueRad - variationRad);

    /// <summary>
    /// <paramref name="reading"/> in the <paramref name="to"/> reference.
    /// Null when that takes a variation and none is known.
    /// </summary>
    public static DirectionReading? Convert(DirectionReading reading, NorthReference to, double? variationRad) =>
        (reading.Reference, to) switch
        {
            _ when reading.Reference == to => reading,
            (NorthReference.Magnetic, NorthReference.True) when variationRad is double v =>
                new DirectionReading(MagneticToTrue(reading.Rad, v), NorthReference.True),
            (NorthReference.True, NorthReference.Magnetic) when variationRad is double v =>
                new DirectionReading(TrueToMagnetic(reading.Rad, v), NorthReference.Magnetic),
            _ => null,
        };

    /// <summary>
    /// <paramref name="a"/> minus <paramref name="b"/>, shortest way round,
    /// in radians (-π, π]. Compared in <paramref name="b"/>'s reference;
    /// null when the two are in different references and no variation
    /// is known: off by the variation is not a difference worth showing.
    /// <code>COG 105°T - HDG 100°M, variation +10° -> -5° (COG 105°T is 95°M)</code>
    /// </summary>
    public static double? SignedDifference(DirectionReading a, DirectionReading b, double? variationRad)
    {
        if (Convert(a, b.Reference, variationRad) is not { } inB) return null;
        double d = Normalize(inB.Rad - b.Rad);
        return d > Math.PI ? d - TwoPi : d;
    }

    /// <summary>
    /// A direction known in true north, as the helm reads it: magnetic
    /// when <paramref name="preferMagnetic"/> and a variation is known,
    /// true otherwise (a magnetic number without a variation would be a
    /// guess). Null for null or non-finite input.
    /// <code>
    /// 95° true, prefer magnetic, variation +10°  -> 85°M
    /// 95° true, prefer magnetic, no variation    -> 95°T
    /// </code>
    /// </summary>
    public static DirectionReading? Show(double? trueRad, bool preferMagnetic, double? variationRad) =>
        ShownReference(preferMagnetic, variationRad).Show(trueRad);

    /// <summary>
    /// The reference <see cref="Show"/> uses and the offset it adds to a
    /// true direction (minus the variation for magnetic, 0 for true). JS
    /// labels drawn from geometry (measure tool, MOB line, AIS popup) get
    /// this from C# and only apply it.
    /// </summary>
    public static ShownReference ShownReference(bool preferMagnetic, double? variationRad) =>
        preferMagnetic && variationRad is double v && double.IsFinite(v)
            ? new ShownReference(NorthReference.Magnetic, -QuantiseVariation(v))
            : new ShownReference(NorthReference.True, 0);

    // Variation to 0.01 deg: far below the whole degrees any label shows,
    // and steady, so a source publishing it with float noise every second
    // doesn't count as a new reference (every AIS popup would be rebuilt).
    private const double VariationQuantumRad = 0.01 * Math.PI / 180;

    private static double QuantiseVariation(double v) =>
        Math.Round(v / VariationQuantumRad) * VariationQuantumRad;

    /// <summary>
    /// A direction that is read in true north whatever the helm prefers:
    /// the wind direction and the current's set, which sensors, tidal
    /// atlases and forecasts all give true. Labelled T so it does not
    /// read as magnetic beside the helm's magnetic numbers. Null for
    /// null or non-finite input.
    /// </summary>
    public static DirectionReading? AsTrue(double? trueRad) =>
        trueRad is double t && double.IsFinite(t) ? new DirectionReading(Normalize(t), NorthReference.True) : null;

    /// <summary>Label text: whole degrees as <see cref="Format.Degrees"/>
    /// rounds them, the degree sign and the reference.
    /// <code>100°M    0°T (for 359.6°)    --° (null)</code></summary>
    /// <remarks>Allocation-free: every label is one of 721 interned
    /// strings (<c>"0°T".."359°T"</c>, <c>"0°M".."359°M"</c>, <c>"--°"</c>),
    /// so a frame or an AIS push with 200 targets builds no text.</remarks>
    public static string Text(DirectionReading? reading)
    {
        if (reading is not { } r || Format.WholeDegrees(r.Rad) is not int deg) return NoDirection;
        return r.Reference switch
        {
            NorthReference.True => TrueLabels[deg],
            NorthReference.Magnetic => MagneticLabels[deg],
            _ => throw new ArgumentOutOfRangeException(nameof(reading), r.Reference, null),
        };
    }

    /// <summary>A direction with its reference, or null for null input:
    /// for a value whose north is known from its path (an autopilot
    /// target published as headingTrue / headingMagnetic).</summary>
    public static DirectionReading? Reading(double? rad, NorthReference reference) =>
        rad is double r && double.IsFinite(r) ? new DirectionReading(r, reference) : null;

    private const string NoDirection = "--°";
    private static readonly string[] TrueLabels = Labels("T");
    private static readonly string[] MagneticLabels = Labels("M");

    private static string[] Labels(string suffix)
    {
        var labels = new string[360];
        for (int i = 0; i < 360; i++)
            labels[i] = string.Concat(i.ToString(System.Globalization.CultureInfo.InvariantCulture), "°", suffix);
        return labels;
    }
}

/// <summary>
/// The north a true-north direction is shown in, and what to add to it
/// to get there (radians; minus the variation for magnetic).
/// Serialised for JS as <c>{ suffix, offsetDeg }</c> by
/// <see cref="ToWire"/>.
/// </summary>
public readonly record struct ShownReference(NorthReference Reference, double OffsetRad)
{
    /// <summary>A true direction in this reference; null for null or
    /// non-finite input. Resolve the reference once
    /// (<see cref="Directions.ShownReference"/>) and apply it to many.</summary>
    public DirectionReading? Show(double? trueRad) =>
        trueRad is double t && double.IsFinite(t)
            ? new DirectionReading(Directions.Normalize(t + OffsetRad), Reference)
            : null;

    /// <summary><see cref="Show"/> as label text (<see cref="Directions.Text"/>).</summary>
    public string Text(double? trueRad) => Directions.Text(Show(trueRad));

    /// <summary>The wire form for the JS label helper (format.js
    /// <c>directionText</c>): the suffix and the offset in degrees.</summary>
    public ShownReferenceWire ToWire() =>
        new(new DirectionReading(0, Reference).Suffix, OffsetRad * 180.0 / Math.PI);
}

/// <summary>JS form of <see cref="ShownReference"/>.</summary>
/// <param name="Suffix"><c>"T"</c> or <c>"M"</c>.</param>
/// <param name="OffsetDeg">Degrees to add to a true bearing.</param>
public readonly record struct ShownReferenceWire(string Suffix, double OffsetDeg);
