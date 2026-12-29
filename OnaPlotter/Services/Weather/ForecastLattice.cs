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
    public const double CellDegrees = 1.0 / CellsPerDegree;
    private const int CellsPerDegree = 10;

    /// <summary>The most points of a view, which bounds the requests of one
    /// that was never seen.</summary>
    public const int MaxPoints = 48;

    // Rungs of the ladder: 0.1 deg * 2^-14 is less than a metre, * 2^10 is
    // over a quarter of the way round the world, where any view has a few
    // points.
    private const int FinestRung = -14;
    private const int CoarsestRung = 10;
    // Up to here a step divides the 360 degrees, so the lattice goes on
    // evenly over the antimeridian.
    private const int EvenRung = 4;
    // In steps: far above the rounding errors of degrees at the finest one.
    private const double RoundingSlack = 1e-6;

    /// <summary>
    /// Fills <paramref name="into"/> with the points of
    /// <paramref name="view"/>, the ones nearest its middle first. An empty
    /// one for a view without an extent (<see cref="ViewSpan"/>).
    /// </summary>
    public static void Fill(GeoBounds view, List<LatticePoint> into)
    {
        into.Clear();
        if (ViewSpan.Of(view) is not { } span) return;
        var (south, north, west, width) = span;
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
                // The antimeridian itself is a column of the east side, and
                // the west edge of a view round the world one of its start.
                if (lon >= 180 || lon + unwrap >= west + 360) break;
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
        return (Nearest(point.Lat), lon == 180 * CellsPerDegree ? -180 * CellsPerDegree : lon);
    }

    /// <summary>The position of a cell.</summary>
    public static (double Lat, double Lon) PositionOf((int Lat, int Lon) cell) => (cell.Lat / (double)CellsPerDegree, cell.Lon / (double)CellsPerDegree);

    private static int Nearest(double degrees) => (int)Math.Round(degrees / CellDegrees, MidpointRounding.AwayFromZero);

    private static double Step(int rung) => Math.ScaleB(CellDegrees, rung);

    private static long First(double from, double step) => (long)Math.Ceiling(from / step);

    // The most points a span can have wherever it lies: the step must not
    // change with a pan. One more where the lattice starts again. A span a
    // rounding error short of a whole step holds its end too.
    private static double Count(double span, int rung, bool seam) =>
        Math.Floor(span / Step(rung) + RoundingSlack) + (seam && rung > EvenRung ? 2 : 1);
}
