using System.Globalization;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.OwnShip;

/// <summary>
/// The helm's distance rings round the own boat: rings at
/// <c>baseNm * 1 .. count</c>, thin grey dashes (1 px, dashed 2 4, at 0.5)
/// that read as measuring scaffolding, each labelled at its north edge
/// (<see cref="LabelAnchor"/>). Off by default; independent of harbour mode.
///
/// <para><b>Settings</b> are coerced: a base that is not positive and finite
/// and a count below 1 keep the value held, and the count stops at
/// <see cref="MaxCount"/>. Labels are built once per change of the settings,
/// never per fix.</para>
///
/// <para><b>Geometry.</b> A ring is the circle on the Mercator plane at the
/// boat's latitude, <see cref="Segments"/> chords, so a fix moves the rings
/// with no great-circle work. Allocation free per fix.</para>
/// </summary>
internal sealed class DistanceRings
{
    /// <summary>The most rings the helm can ask for.</summary>
    public const int MaxCount = 8;

    /// <summary>Chords per ring: at a 1000 px radius a 128-gon's chords
    /// stray 0.3 px from the circle.</summary>
    public const int Segments = 128;

    public const float WidthPx = 1;
    public const float DashPx = 2;
    public const float GapPx = 4;
    public const double Opacity = 0.5;

    // Metres per degree of latitude, for the label's north offset.
    private const double MetersPerLatDegree = 111320;

    private static readonly double[] UnitCos = Around(Math.Cos);
    private static readonly double[] UnitSin = Around(Math.Sin);

    private readonly string[] _labels = new string[MaxCount];
    private int _labelsCount = -1;
    private double _labelsBaseNm;
    private Unit _labelsUnit = Unit.NauticalMiles;

    /// <summary>Whether the helm turned the rings on.</summary>
    public bool Enabled { get; private set; }

    /// <summary>The first ring's radius, nautical miles.</summary>
    public double BaseNm { get; private set; } = 0.5;

    /// <summary>The unit of the labels. The rings themselves stay where the
    /// helm put them.</summary>
    public Unit LabelUnit { get; set; } = Unit.NauticalMiles;

    /// <summary>How many rings the helm asked for (1 .. <see cref="MaxCount"/>).</summary>
    public int Count { get; private set; } = 4;

    /// <summary>The rings drawn now: <see cref="Count"/> while enabled, else 0.</summary>
    public int Drawn => Enabled ? Count : 0;

    /// <summary>Applies the helm's settings; true when what is drawn changed.</summary>
    public bool Set(bool enabled, double baseNm, int count)
    {
        double b = double.IsFinite(baseNm) && baseNm > 0 ? baseNm : BaseNm;
        int c = count >= 1 ? Math.Min(count, MaxCount) : Count;
        bool changed = enabled != Enabled || (enabled && (b != BaseNm || c != Count));
        Enabled = enabled;
        BaseNm = b;
        Count = c;
        return changed;
    }

    /// <summary>Ring <paramref name="ring"/>'s radius in metres (0 is the
    /// innermost).</summary>
    public double RadiusMeters(int ring) => BaseNm * (ring + 1) * Format.MetersPerNm;

    /// <summary>Ring <paramref name="ring"/>'s label ("0.5 nm"), built once
    /// per change of the settings and the unit.</summary>
    public string Label(int ring)
    {
        if (_labelsCount != Count || _labelsBaseNm != BaseNm || _labelsUnit != LabelUnit)
        {
            for (int i = 0; i < Count; i++) _labels[i] = LabelText(RadiusMeters(i), LabelUnit);
            _labelsCount = Count;
            _labelsBaseNm = BaseNm;
            _labelsUnit = LabelUnit;
        }
        return _labels[ring];
    }

    /// <summary>Where ring <paramref name="ring"/>'s label sits: its north
    /// edge above the boat at (<paramref name="lat"/>, <paramref name="lon"/>).</summary>
    public WorldPoint LabelAnchor(int ring, double lat, double lon) =>
        Projection.ToWorld(Math.Min(lat + RadiusMeters(ring) / MetersPerLatDegree, Projection.MaxLatitude), lon);

    /// <summary>
    /// Writes the drawn rings about <paramref name="centre"/> (the boat in
    /// the world copy it is drawn in, at <paramref name="lat"/>) relative to
    /// <paramref name="origin"/>, each ring's dashes from its own start;
    /// returns the records written (<see cref="Drawn"/> times
    /// <see cref="Segments"/>).
    /// </summary>
    public int Write(Span<float> destination, WorldPoint centre, double lat, WorldPoint origin, Rgba color)
    {
        var tint = color.WithOpacity(Opacity);
        double perWorld = Projection.MetersPerWorldUnit(lat);
        float cx = (float)(centre.X - origin.X), cy = (float)(centre.Y - origin.Y);
        int n = 0;
        for (int ring = 0; ring < Drawn; ring++)
        {
            double radius = RadiusMeters(ring) / perWorld;
            double chord = 2 * radius * Math.Sin(Math.PI / Segments);
            for (int s = 0; s < Segments; s++)
            {
                int e = s + 1 == Segments ? 0 : s + 1;
                LineRecord.Write(destination[(n++ * LineRecord.Floats)..],
                    cx + (float)(radius * UnitSin[s]), cy - (float)(radius * UnitCos[s]),
                    cx + (float)(radius * UnitSin[e]), cy - (float)(radius * UnitCos[e]),
                    (float)(s * chord), WidthPx, DashPx, GapPx, tint);
            }
        }
        return n;
    }

    /// <summary>
    /// The ring's reading in <paramref name="unit"/>: below 1 two decimals without trailing zeros,
    /// below 10 one decimal without a trailing ".0", else a whole number.
    /// Example, in nautical miles: 0.5 -> "0.5 nm"; 0.25 -> "0.25 nm"; 1.5 -> "1.5 nm"; 2 -> "2
    /// nm"; 12.4 -> "12 nm".
    /// </summary>
    internal static string LabelText(double meters, Unit unit)
    {
        double radius = unit.FromSi(meters);
        if (!double.IsFinite(radius) || radius <= 0) return "";
        string digits;
        if (radius < 1)
        {
            digits = CogVector.ToFixedValue(radius, 200).ToString("F2", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
        }
        else if (radius < 10)
        {
            digits = CogVector.ToFixedValue(radius, 20).ToString("F1", CultureInfo.InvariantCulture);
            if (digits.EndsWith(".0", StringComparison.Ordinal)) digits = digits[..^2];
        }
        else
        {
            digits = Math.Floor(radius + 0.5).ToString(CultureInfo.InvariantCulture);
        }
        return digits + " " + unit.Symbol;
    }

    // The unit circle, clockwise from north (sin east, cos north).
    private static double[] Around(Func<double, double> f)
    {
        var values = new double[Segments];
        for (int i = 0; i < Segments; i++) values[i] = f(2 * Math.PI * i / Segments);
        return values;
    }
}
