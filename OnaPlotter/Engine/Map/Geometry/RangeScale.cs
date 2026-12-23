using System.Globalization;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>A range-scale reading: the ladder step shown, its label and
/// the bar width that step spans on screen.</summary>
/// <param name="NiceNm">The ladder value, in nautical miles.</param>
/// <param name="Label">Its chip text, e.g. "0.5 nm"; one shared string
/// per ladder step.</param>
/// <param name="WidthPx">Bar width in CSS pixels.</param>
public readonly record struct RangeScalePick(double NiceNm, string Label, double WidthPx);

/// <summary>
/// The range-scale chip's "nice round" nautical-mile picker, a port of
/// <c>rangeScale.js</c> (<c>pickRangeScale</c>) plus the ground sample
/// <c>computeNiceScale</c> in <c>leafletInterop.js</c> measures for it.
/// It runs on every zoom animation frame, so a pick allocates nothing:
/// the labels are built once, one per ladder step.
/// </summary>
public static class RangeScale
{
    /// <summary>Pixels each side of the viewport centre the chart samples.</summary>
    public const double SampleHalfPx = 100.0;

    /// <summary>Narrowest bar, so it stays visible at very wide zooms.</summary>
    public const double MinPx = 8.0;

    // A static array: a span property over a collection expression of
    // doubles builds a new array on every read.
    private static readonly double[] Ladder = [0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 20, 50, 100, 200, 500];

    private static readonly string[] Labels = BuildLabels();

    /// <summary>The steps, ascending: the "nice round" values (nm) a
    /// dedicated chartplotter's range scale uses.</summary>
    public static ReadOnlySpan<double> LadderNm => Ladder;

    /// <summary>
    /// Picks the largest ladder value at or below the sampled ground
    /// distance and the width that value spans. The bar is clamped to the
    /// sample width (it may never claim more distance than the sample it
    /// represents) and floored at <paramref name="minPx"/>. A sample that
    /// is not positive and finite shows the first step at
    /// <paramref name="minPx"/> instead of a NaN width.
    /// Example: Pick(1.7, 200, 8) -> 1 nm, "1 nm", 118 px.
    /// </summary>
    /// <param name="sampleNm">Ground distance the sample covers.</param>
    /// <param name="sampleWidthPx">Pixels the sample spans.</param>
    /// <param name="minPx">Floor for the bar width.</param>
    public static RangeScalePick Pick(double sampleNm, double sampleWidthPx, double minPx)
    {
        var ladder = Ladder;
        if (!(sampleNm > 0) || !double.IsFinite(sampleNm)) return new RangeScalePick(ladder[0], Labels[0], minPx);
        int step = 0;
        for (int i = 1; i < ladder.Length && ladder[i] <= sampleNm; i++) step = i;
        double nice = ladder[step];
        double rawWidth = JsRound(sampleWidthPx * (nice / sampleNm));
        return new RangeScalePick(nice, Labels[step], Math.Min(sampleWidthPx, Math.Max(minPx, rawWidth)));
    }

    /// <summary>
    /// The chip's reading for the camera: the ground distance across
    /// <see cref="SampleHalfPx"/> either side of the viewport centre,
    /// floored at <see cref="MinPx"/>. It depends only on the centre and
    /// the scale, so a caller reads it again only when
    /// <see cref="MapCamera.Version"/> moved.
    /// </summary>
    public static RangeScalePick ForCamera(MapCamera camera)
    {
        ArgumentNullException.ThrowIfNull(camera);
        return Pick(SampleNm(camera.Center, camera.Scale, SampleHalfPx), 2 * SampleHalfPx, MinPx);
    }

    /// <summary>
    /// Great-circle distance (nm) between the points
    /// <paramref name="halfWidthPx"/> west and east of
    /// <paramref name="center"/> along its parallel, at
    /// <paramref name="scale"/> CSS pixels per world unit. This is the
    /// Leaflet sample: the container's horizontal is the map's own east,
    /// whatever the rotation, and Leaflet's <c>distanceTo</c> is the same
    /// haversine as <see cref="GeoMath.HaversineMeters"/>. Leaflet rounds
    /// the centre to a whole pixel first; this samples the exact centre.
    /// </summary>
    public static double SampleNm(WorldPoint center, double scale, double halfWidthPx)
    {
        var (lat, lon) = Projection.ToLatLon(center);
        double halfLonDeg = halfWidthPx / scale * 360.0;
        return GeoMath.HaversineMeters(lat, lon - halfLonDeg, lat, lon + halfLonDeg) / Format.MetersPerNm;
    }

    // JS Math.round: the nearest integer, ties towards +infinity (so
    // -2.5 -> -2). x - floor(x) is exact for a double.
    private static double JsRound(double x)
    {
        double floor = Math.Floor(x);
        return x - floor >= 0.5 ? floor + 1 : floor;
    }

    private static string[] BuildLabels()
    {
        var labels = new string[Ladder.Length];
        for (int i = 0; i < Ladder.Length; i++) labels[i] = Label(Ladder[i]);
        return labels;
    }

    // rangeScaleLabel: steps of 1 nm and above are integers; below 1 nm
    // trailing zeros and an orphaned dot go ("0.50" reads as false
    // precision, a chartplotter shows "0.5 nm").
    // Input: 0.5 -> "0.5 nm"; 0.05 -> "0.05 nm"; 5 -> "5 nm"
    internal static string Label(double nm)
    {
        if (nm >= 1) return string.Create(CultureInfo.InvariantCulture, $"{nm} nm");
        string fixedTwo = nm.ToString("F2", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
        return fixedTwo + " nm";
    }
}
