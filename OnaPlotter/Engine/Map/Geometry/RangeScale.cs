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
/// The range-scale chip's "nice round" distance picker, in the helm's units,
/// and the ground distance it picks for. Short of the smallest step in
/// <see cref="UnitSystem.Distance"/> (a marina, an anchorage) it counts in
/// <see cref="UnitSystem.Length"/>. Steps are at most 2.5 apart, so the bar
/// spans from two fifths of the sample to all of it, and names exactly what it
/// spans; only past the top step it gets shorter. It runs on every zoom
/// animation frame, so a pick allocates nothing: the labels are built with it,
/// one per ladder step.
/// </summary>
public sealed class RangeScale
{
    /// <summary>Pixels each side of the viewport centre the chart samples.</summary>
    public const double SampleHalfPx = 100.0;

    /// <summary>The bar of a sample there is no step for.</summary>
    public const double MinPx = 8.0;

    // The "nice round" values a dedicated chartplotter's range scale uses,
    // ascending: in the length unit up to where the distance unit takes over,
    // then in that one.
    private static readonly double[] LengthLadder = [0.1, 0.2, 0.5, 1, 2, 5, 10, 20, 50, 100];
    private static readonly double[] DistanceLadder =
        [0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 20, 50, 100, 200, 500, 1000, 2000, 5000, 10000];

    private readonly (double Meters, string Label)[] _steps;

    /// <param name="units">The helm's units.</param>
    public RangeScale(UnitSystem units)
    {
        Units = units;
        double takesOver = units.Distance.ToSi(DistanceLadder[0]);
        _steps =
        [
            .. LengthLadder.Where(step => units.Length.ToSi(step) < takesOver).Select(step => Step(step, units.Length)),
            .. DistanceLadder.Select(step => Step(step, units.Distance)),
        ];
    }

    /// <summary>The units of the ladder.</summary>
    public UnitSystem Units { get; }

    /// <summary>
    /// Picks the largest ladder step at or below the sampled ground distance
    /// and the width that step spans. A sample that is not positive and finite,
    /// or below the first step, shows the first step at <see cref="MinPx"/>.
    /// Example, in nm: Pick(3148.4, 200) (1.7 nm) -> "1 nm", 118 px.
    /// </summary>
    /// <param name="sampleMeters">Ground distance the sample covers.</param>
    /// <param name="sampleWidthPx">Pixels the sample spans.</param>
    public RangeScalePick Pick(double sampleMeters, double sampleWidthPx)
    {
        var steps = _steps;
        if (!(sampleMeters >= steps[0].Meters) || !double.IsFinite(sampleMeters))
            return new RangeScalePick(steps[0].Label, MinPx);
        int step = 0;
        for (int i = 1; i < steps.Length && steps[i].Meters <= sampleMeters; i++) step = i;
        return new RangeScalePick(steps[step].Label,
            Rounding.HalfUp(sampleWidthPx * (steps[step].Meters / sampleMeters)));
    }

    /// <summary>
    /// The chip's reading for the camera: the ground distance across
    /// <see cref="SampleHalfPx"/> either side of the viewport centre. It
    /// depends only on the centre and the scale, so a caller reads it again
    /// only when <see cref="MapCamera.Version"/> moved.
    /// </summary>
    public RangeScalePick ForCamera(MapCamera camera)
    {
        ArgumentNullException.ThrowIfNull(camera);
        return Pick(SampleMeters(camera.Center, camera.Scale, SampleHalfPx), 2 * SampleHalfPx);
    }

    /// <summary>
    /// The ground length (m) of <paramref name="halfWidthPx"/> either side of
    /// <paramref name="center"/> along its parallel, at
    /// <paramref name="scale"/> CSS pixels per world unit: what a level bar
    /// spans, east on the map, whatever its rotation. Zoomed far out this is
    /// much longer than the great circle between its ends.
    /// </summary>
    public static double SampleMeters(WorldPoint center, double scale, double halfWidthPx)
    {
        var (lat, _) = Projection.ToLatLon(center);
        return 2 * halfWidthPx / scale * Projection.MetersPerWorldUnit(lat);
    }

    private static (double Meters, string Label) Step(double step, Unit unit) => (unit.ToSi(step), Label(step, unit));

    // Steps of 1 and above are integers; below 1
    // trailing zeros and an orphaned dot go ("0.50" reads as false
    // precision, a chartplotter shows "0.5 nm").
    // Input: 0.5 -> "0.5 nm"; 0.05 -> "0.05 nm"; 5 -> "5 nm"
    internal static string Label(double step, Unit unit) =>
        step.ToString("0.##", CultureInfo.InvariantCulture) + " " + unit.Symbol;
}
