using OnaPlotter.Engine;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Weather;

/// <summary>A place on the chart that shows a forecast.</summary>
/// <param name="Lat">Decimal degrees.</param>
/// <param name="Lon">Decimal degrees, from -180 up to 180.</param>
/// <param name="Distance">How far from the middle of the view, squared, in
/// degrees of latitude: for an order only.</param>
public readonly record struct LatticePoint(double Lat, double Lon, double Distance);

/// <summary>
/// Where the chart shows a forecast: a lattice fixed to the globe, so a
/// symbol stays on its place while the chart is panned and a boat that is
/// followed brings in a new row only.
///
/// <para>The step is <see cref="CellDegrees"/> times a power of two: the
/// smallest at which a view of this size has at most
/// <see cref="MaxPoints"/> points. So a coarser lattice is part of the finer
/// one, and zooming adds or takes points but moves none. Its latitude step is
/// the rung of the same ladder that comes nearest to a square on the
/// chart.</para>
///
/// <para>Zoomed in, the points lie closer than the forecasts are asked for:
/// each takes the one of its cell (<see cref="CellOf"/>), so a harbour shows
/// the wind too, for a few requests.</para>
/// </summary>
public static class ForecastLattice
{
    /// <summary>The finest grid a forecast is asked for on, about 11 km: a
    /// weather model has little more to say in between.</summary>
    public const double CellDegrees = 0.1;

    /// <summary>The most points of a view, which bounds the requests of one
    /// that was never seen.</summary>
    public const int MaxPoints = 48;

    // Rungs of the ladder: 0.1 deg * 2^-14 is less than a metre, * 2^10 is
    // more than the world.
    private const int FinestRung = -14;
    private const int CoarsestRung = 10;
    // Up to here a step divides the 360 degrees, so the lattice goes on
    // evenly over the antimeridian.
    private const int EvenRung = 4;

    /// <summary>
    /// Fills <paramref name="into"/> with the points of
    /// <paramref name="view"/>, the ones nearest its middle first. An empty
    /// one for a view without an extent. The view may cross the antimeridian,
    /// unwrapped (West 170, East 190) or not (West 170, East -170).
    /// </summary>
    public static void Fill(GeoBounds view, List<LatticePoint> into)
    {
        into.Clear();
        double south = Math.Max(view.South, -Projection.MaxLatitude);
        double north = Math.Min(view.North, Projection.MaxLatitude);
        double width = view.East - view.West;
        if (width < 0) width += 360;
        width = Math.Min(width, 360);
        // Also false for a NaN.
        if (!(north > south && width > 0)) return;

        double west = Projection.NormalizeLongitude(view.West);
        double midLat = (south + north) / 2, midLon = west + width / 2;
        double squash = Math.Cos(midLat * GeoMath.DegToRad);
        // Not in a row: the finest one that fits, going up.
        int latRungs = (int)Math.Round(Math.Log2(squash));
        int rung = FinestRung;
        while (rung < CoarsestRung && Count(width, rung, west + width > 180) * Count(north - south, rung + latRungs, false) > MaxPoints) rung++;

        double lonStep = Step(rung), latStep = Step(rung + latRungs);
        // The part over the antimeridian starts again at -180, so that a
        // point is the same one from either side.
        AddColumns(west, Math.Min(west + width, 180), 0);
        if (west + width > 180) AddColumns(-180, west + width - 360, 360);
        into.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));

        void AddColumns(double from, double to, double unwrap)
        {
            for (long x = First(from, lonStep); x * lonStep <= to; x++)
            {
                double lon = x * lonStep;
                // The antimeridian itself is a column of the east side.
                if (lon >= 180) break;
                double dx = (lon + unwrap - midLon) * squash;
                for (long y = First(south, latStep); y * latStep <= north; y++)
                {
                    double lat = y * latStep;
                    into.Add(new LatticePoint(lat, lon, dx * dx + (lat - midLat) * (lat - midLat)));
                }
            }
        }
    }

    /// <summary>
    /// The place whose forecast a point shows: the nearest multiple of
    /// <see cref="CellDegrees"/> on each axis, as steps.
    /// <code>
    /// (54.3, 10.1) -> (543, 101)    (54.325, 10.0625) -> (543, 101)    (0, 179.99) -> (0, -1800)
    /// </code>
    /// </summary>
    public static (int Lat, int Lon) CellOf(in LatticePoint point)
    {
        int lon = Nearest(point.Lon);
        return (Nearest(point.Lat), lon == 1800 ? -1800 : lon);
    }

    /// <summary>The position of a cell.</summary>
    public static (double Lat, double Lon) PositionOf((int Lat, int Lon) cell) => (cell.Lat / 10.0, cell.Lon / 10.0);

    private static int Nearest(double degrees) => (int)Math.Round(degrees / CellDegrees, MidpointRounding.AwayFromZero);

    private static double Step(int rung) => Math.ScaleB(CellDegrees, rung);

    private static long First(double from, double step) => (long)Math.Ceiling(from / step);

    // The most points a span can have wherever it lies: the step must not
    // change with a pan. One more where the lattice starts again.
    private static double Count(double span, int rung, bool seam) =>
        Math.Floor(span / Step(rung)) + (seam && rung > EvenRung ? 2 : 1);
}
