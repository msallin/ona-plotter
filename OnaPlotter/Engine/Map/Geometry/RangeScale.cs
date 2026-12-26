using System.Globalization;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>A range-scale reading: the ladder step shown, its label and
/// the bar width that step spans on screen.</summary>
/// <param name="Label">Its chip text, e.g. "0.5 nm"; one shared string
/// per ladder step.</param>
/// <param name="WidthPx">Bar width in CSS pixels.</param>
public readonly record struct RangeScalePick(string Label, double WidthPx);

/// <summary>
/// The range-scale chip's "nice round" distance picker, in the helm's
/// <see cref="UnitSystem.Distance"/> unit, and the ground distance it picks
/// for. It runs on every zoom animation frame, so a pick allocates nothing: the
/// labels are built with it, one per ladder step.
/// </summary>
/// <param name="unit">The unit of the ladder.</param>
public sealed class RangeScale(Unit unit)
{
    /// <summary>Pixels each side of the viewport centre the chart samples.</summary>
    public const double SampleHalfPx = 100.0;

    /// <summary>Narrowest bar, so it stays visible at very wide zooms.</summary>
    public const double MinPx = 8.0;

    // The "nice round" values a dedicated chartplotter's range scale
    // uses, ascending. A static array: a span property over a collection
    // expression of doubles builds a new array on every read.
    private static readonly double[] Ladder = [0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 20, 50, 100, 200, 500];

    private readonly string[] _labels = Array.ConvertAll(Ladder, step => Label(step, unit));

    /// <summary>The unit of the ladder.</summary>
    public Unit Unit => unit;

    /// <summary>
    /// Picks the largest ladder value at or below the sampled ground
    /// distance and the width that value spans. The bar is clamped to the
    /// sample width (it may never claim more distance than the sample it
    /// represents) and floored at <paramref name="minPx"/>. A sample that
    /// is not positive and finite shows the first step at
    /// <paramref name="minPx"/> instead of a NaN width.
    /// Example, in nm: Pick(3148.4, 200, 8) (1.7 nm) -> "1 nm", 118 px.
    /// </summary>
    /// <param name="sampleMeters">Ground distance the sample covers.</param>
    /// <param name="sampleWidthPx">Pixels the sample spans.</param>
    /// <param name="minPx">Floor for the bar width.</param>
    public RangeScalePick Pick(double sampleMeters, double sampleWidthPx, double minPx)
    {
        var ladder = Ladder;
        double sample = unit.FromSi(sampleMeters);
        if (!(sample > 0) || !double.IsFinite(sample)) return new RangeScalePick(_labels[0], minPx);
        int step = 0;
        for (int i = 1; i < ladder.Length && ladder[i] <= sample; i++) step = i;
        double nice = ladder[step];
        double rawWidth = JsRound(sampleWidthPx * (nice / sample));
        return new RangeScalePick(_labels[step], Math.Min(sampleWidthPx, Math.Max(minPx, rawWidth)));
    }

    /// <summary>
    /// The chip's reading for the camera: the ground distance across
    /// <see cref="SampleHalfPx"/> either side of the viewport centre,
    /// floored at <see cref="MinPx"/>. It depends only on the centre and
    /// the scale, so a caller reads it again only when
    /// <see cref="MapCamera.Version"/> moved.
    /// </summary>
    public RangeScalePick ForCamera(MapCamera camera)
    {
        ArgumentNullException.ThrowIfNull(camera);
        return Pick(SampleMeters(camera.Center, camera.Scale, SampleHalfPx), 2 * SampleHalfPx, MinPx);
    }

    /// <summary>
    /// Great-circle distance (m) between the points
    /// <paramref name="halfWidthPx"/> west and east of
    /// <paramref name="center"/> along its parallel, at
    /// <paramref name="scale"/> CSS pixels per world unit: east on the map,
    /// whatever its rotation.
    /// </summary>
    public static double SampleMeters(WorldPoint center, double scale, double halfWidthPx)
    {
        var (lat, lon) = Projection.ToLatLon(center);
        double halfLonDeg = halfWidthPx / scale * 360.0;
        return GeoMath.HaversineMeters(lat, lon - halfLonDeg, lat, lon + halfLonDeg);
    }

    // JS Math.round: the nearest integer, ties towards +infinity (so
    // -2.5 -> -2). x - floor(x) is exact for a double.
    private static double JsRound(double x)
    {
        double floor = Math.Floor(x);
        return x - floor >= 0.5 ? floor + 1 : floor;
    }

    // Steps of 1 and above are integers; below 1
    // trailing zeros and an orphaned dot go ("0.50" reads as false
    // precision, a chartplotter shows "0.5 nm").
    // Input: 0.5 -> "0.5 nm"; 0.05 -> "0.05 nm"; 5 -> "5 nm"
    internal static string Label(double step, Unit unit) =>
        step.ToString("0.##", CultureInfo.InvariantCulture) + " " + unit.Symbol;
}
