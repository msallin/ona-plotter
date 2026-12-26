using OnaPlotter.Engine;

namespace OnaPlotter.Services.Weather;

/// <summary>
/// What the currents are asked for: a rectangle around a view with a margin,
/// so that a small pan or a turn of the chart asks nothing, and how many places
/// it may have.
/// </summary>
/// <param name="South">Decimal degrees.</param>
/// <param name="North">Decimal degrees.</param>
/// <param name="West">Decimal degrees, from -180 up to 180.</param>
/// <param name="Width">Degrees eastwards, up to 360: past 180 it lies over the
/// antimeridian.</param>
/// <param name="MaxPoints">The most places in it.</param>
public readonly record struct CurrentBox(double South, double North, double West, double Width, int MaxPoints)
{
    /// <summary>One place in so many CSS px on each side: room for an arrow
    /// and its figure.</summary>
    internal const double SpacingPx = 90;

    internal const int FewestPoints = 50;

    /// <summary>What a large screen needs, and a small server answers at
    /// once.</summary>
    internal const int MostPoints = 600;

    // On each side, of the extent of the view.
    private const double Margin = 0.25;

    // How much of the box a view must fill at least. After zooming in twofold
    // it fills a third; further in, the places would lie too far apart.
    private const double LeastFilled = 0.3;

    // Degrees on each side of the surroundings: the coarsest datasets have a
    // place every quarter of a degree or so.
    private const double SurroundingsMargin = 0.5;

    // Less than this many degrees are not worth a request, nor told apart in one.
    private const double Narrowest = 1e-5;

    /// <summary>The box around a view that is drawn at
    /// <paramref name="zoom"/>.</summary>
    public static CurrentBox Around(in ViewSpan view, double zoom)
    {
        double dLat = (view.North - view.South) * Margin;
        double south = Math.Max(view.South - dLat, -Projection.MaxLatitude);
        double north = Math.Min(view.North + dLat, Projection.MaxLatitude);
        double width = view.Width * (1 + 2 * Margin);
        bool world = width >= 360;
        if (world) width = 360;
        double west = world ? -180 : Projection.NormalizeLongitude(view.West - view.Width * Margin);

        double worldPx = MapCamera.TileSizePx * Math.Pow(2, zoom);
        double heightPx = (Projection.ToWorld(south, 0).Y - Projection.ToWorld(north, 0).Y) * worldPx;
        double places = width / 360 * worldPx * heightPx / (SpacingPx * SpacingPx);
        return new CurrentBox(south, north, west, width, (int)Math.Clamp(places, FewestPoints, MostPoints));
    }

    /// <summary>Whether it covers the view, at a density made for
    /// it.</summary>
    public bool Serves(in ViewSpan view)
    {
        if (view.South < South || view.North > North || view.Width < Width * LeastFilled) return false;
        if (Width >= 360) return true;
        double from = view.West - West;
        if (from < 0) from += 360;
        return from + view.Width <= Width;
    }

    /// <summary>
    /// The box and what lies around it, with few places: says whether an empty
    /// box lies between the places of a dataset or away from all of them. Null
    /// for a box that is itself wide enough to have one.
    /// </summary>
    public CurrentBox? Surroundings()
    {
        if (Width >= 2 * SurroundingsMargin) return null;
        return new CurrentBox(Math.Max(South - SurroundingsMargin, -Projection.MaxLatitude),
            Math.Min(North + SurroundingsMargin, Projection.MaxLatitude),
            Projection.NormalizeLongitude(West - SurroundingsMargin), Width + 2 * SurroundingsMargin, FewestPoints);
    }

    /// <summary>The box as rectangles a server can be asked for: two over the
    /// antimeridian, which share the places by their width.</summary>
    public IReadOnlyList<(GeoBounds Area, int MaxPoints)> Parts()
    {
        double east = West + Width;
        if (east <= 180) return [(new GeoBounds(South, West, North, east), MaxPoints)];
        var parts = new List<(GeoBounds, int)>(2);
        Add(West, 180, this);
        Add(-180, east - 360, this);
        return parts;

        void Add(double from, double to, in CurrentBox box)
        {
            if (to - from < Narrowest) return;
            int points = Math.Max(1, (int)Math.Round(box.MaxPoints * (to - from) / box.Width));
            parts.Add((new GeoBounds(box.South, from, box.North, to), points));
        }
    }
}
