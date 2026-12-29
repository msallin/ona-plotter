using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// What there is to say of the electronic charts in the view, the worst of it:
/// places missing or enlarged that are on screen and not hidden by an opaque chart
/// above, tiles whose marks do not all read, or a chart that is off below its first
/// zoom where no other one is drawn. While tiles are coming, what they said before
/// may still be so and stays.
/// </summary>
/// <param name="host">The chart's engine.</param>
/// <param name="charts">The charts followed, a live list of
/// <see cref="ChartLimits"/>.</param>
internal sealed class ViewNotice(GlEngineHost host, List<LimitedChart> charts)
{
    // Along each side of what the view and a chart's bounds share.
    private const int PlacesAcross = 8;

    /// <summary>The notice now.</summary>
    /// <param name="last">The one told last.</param>
    /// <param name="marksMissing">Marks could not be drawn
    /// (<see cref="S57Marks.AreMissing"/>).</param>
    public ChartNotice After(ChartNotice last, bool marksMissing)
    {
        var notice = marksMissing ? new ChartNotice(ChartNoticeKind.MarksMissing) : ChartNotice.None;
        bool isUndecided = false;
        foreach (var chart in charts)
        {
            isUndecided |= chart.IsUndecided;
            foreach (var place in chart.Places)
            {
                var says = place.Levels == LimitedPlace.Missing ? new ChartNotice(ChartNoticeKind.PartsMissing) : new ChartNotice(ChartNoticeKind.Enlarged, 1 << place.Levels);
                if (says.CompareTo(notice) > 0 && IsSeen(chart.Layer, place)) notice = says;
            }
        }
        if (LacksSeenMarks()) notice = ChartNotice.Worse(notice, new ChartNotice(ChartNoticeKind.PartsMissing));
        // Another chart on its way may show the place.
        if (notice == ChartNotice.None && !isUndecided)
        {
            foreach (var chart in charts)
                if (IsMissedBelowFirstZoom(chart)) return new ChartNotice(ChartNoticeKind.BelowFirstZoom);
        }
        // What tiles said before may still be so, until the others are in.
        return isUndecided && last.Kind is ChartNoticeKind.Enlarged or ChartNoticeKind.PartsMissing ? ChartNotice.Worse(notice, last) : notice;
    }

    // Whether a tile drawn on screen lacks marks. No chart or finer tile over it
    // hides hazards, so none makes up for one that does not read.
    private bool LacksSeenMarks()
    {
        foreach (var layer in host.Tiles.Layers)
        {
            if (layer.Style?.HasMarks != true) continue;
            foreach (var tile in layer.Tiles.Selection.Draw)
                if (host.VectorTiles.FeaturesOf(new TileKey(layer.Tiles.Source, tile.Id)).LacksMarks && IsOnScreen(tile)) return true;
        }
        return false;
    }

    // By the box around its corners on the screen.
    private bool IsOnScreen(PlacedTile tile)
    {
        var camera = host.Camera;
        var corner = tile.Origin;
        double size = tile.Size;
        ScreenPoint a = camera.WorldToScreen(corner), b = camera.WorldToScreen(new(corner.X + size, corner.Y)),
            c = camera.WorldToScreen(new(corner.X, corner.Y + size)), d = camera.WorldToScreen(new(corner.X + size, corner.Y + size));
        var (west, east) = Range(a.X, b.X, c.X, d.X);
        var (north, south) = Range(a.Y, b.Y, c.Y, d.Y);
        return east > 0 && west < camera.ViewportWidth && south > 0 && north < camera.ViewportHeight;
    }

    // One axis of the box around four corners.
    private static (double Least, double Most) Range(double a, double b, double c, double d) =>
        (Math.Min(Math.Min(a, b), Math.Min(c, d)), Math.Max(Math.Max(a, b), Math.Max(c, d)));

    // Whether any of a place is on screen and not hidden, by a line down each of its
    // columns of points.
    private bool IsSeen(TileLayer layer, LimitedPlace place)
    {
        for (int column = 0; column < place.Columns; column++)
            if (IsSeenAt(layer, place, place.NorthWest.X + place.ColumnWidth * (column + 0.5))) return true;
        return false;
    }

    private bool IsSeenAt(TileLayer layer, LimitedPlace place, double x)
    {
        var camera = host.Camera;
        double north = place.NorthWest.Y;
        ScreenPoint top = camera.WorldToScreen(new(x, north)), bottom = camera.WorldToScreen(new(x, north + place.Height));
        double from = 0, to = 1;
        ClipTo(top.X, bottom.X, camera.ViewportWidth, ref from, ref to);
        ClipTo(top.Y, bottom.Y, camera.ViewportHeight, ref from, ref to);
        double y = north + place.Height * from, end = north + place.Height * to;
        // From one tile above it, or gap in one, to the next.
        while (y < end)
        {
            double covered = host.Tiles.CoveredTo(layer, new(x, y), byOpaque: true);
            if (covered <= y) return true;
            y = covered;
        }
        return false;
    }

    // Narrows the shares of the way from a to b to those between 0 and most.
    private static void ClipTo(double a, double b, double most, ref double from, ref double to)
    {
        if (a == b)
        {
            if (a <= 0 || a >= most) to = from;
            return;
        }
        double at0 = -a / (b - a), atMost = (most - a) / (b - a);
        from = Math.Max(from, Math.Min(at0, atMost));
        to = Math.Min(to, Math.Max(at0, atMost));
    }

    // Whether the chart is off at this zoom and has a place in the view, going by
    // its bounds, where neither another electronic chart is drawn nor one lies over
    // it. The places are a grid over what the view and the bounds share.
    private bool IsMissedBelowFirstZoom(LimitedChart chart)
    {
        var camera = host.Camera;
        var source = chart.Layer.Tiles.Chart;
        if (!camera.IsVisible || chart.ViewZoom(camera) >= source.MinZoom) return false;
        double width = camera.ViewportWidth, height = camera.ViewportHeight;
        WorldPoint a = camera.ScreenToWorld(new(0, 0)), b = camera.ScreenToWorld(new(width, 0)),
            c = camera.ScreenToWorld(new(0, height)), d = camera.ScreenToWorld(new(width, height));
        var (west, east) = Range(a.X, b.X, c.X, d.X);
        var (north, south) = Range(a.Y, b.Y, c.Y, d.Y);
        if (source.WorldBounds is not var (northWest, southEast)) return HasMissedPlace(chart.Layer, new(west, north), new(east, south));
        // Each copy of the world.
        for (double shift = Math.Ceiling(west - southEast.X); northWest.X + shift <= east; shift++)
        {
            if (HasMissedPlace(chart.Layer, new(Math.Max(west, northWest.X + shift), Math.Max(north, northWest.Y)),
                new(Math.Min(east, southEast.X + shift), Math.Min(south, southEast.Y)))) return true;
        }
        return false;
    }

    private bool HasMissedPlace(TileLayer layer, WorldPoint northWest, WorldPoint southEast)
    {
        if (northWest.X >= southEast.X || northWest.Y >= southEast.Y) return false;
        for (int i = 0; i < PlacesAcross * PlacesAcross; i++)
        {
            var place = new WorldPoint(
                northWest.X + (southEast.X - northWest.X) * (i % PlacesAcross + 0.5) / PlacesAcross,
                northWest.Y + (southEast.Y - northWest.Y) * (i / PlacesAcross + 0.5) / PlacesAcross);
            var at = host.Camera.WorldToScreen(place);
            if (at.X > 0 && at.Y > 0 && at.X < host.Camera.ViewportWidth && at.Y < host.Camera.ViewportHeight
                && !IsAnyDrawnAt(place) && !host.Tiles.IsCovered(layer, place, byOpaque: true)) return true;
        }
        return false;
    }

    private bool IsAnyDrawnAt(WorldPoint place)
    {
        foreach (var chart in charts) if (host.Tiles.DrawnTo(chart.Layer, place) > place.Y) return true;
        return false;
    }
}
