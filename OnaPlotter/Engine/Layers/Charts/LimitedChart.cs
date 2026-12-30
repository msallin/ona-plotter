using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>A rectangle of a chart, drawn 2^<see cref="Levels"/> times too large,
/// or <see cref="Missing"/>. In world units; its points are
/// <see cref="Columns"/> wide.</summary>
internal readonly record struct LimitedPlace(WorldPoint NorthWest, int Columns, double ColumnWidth, double Height, int Levels)
{
    /// <summary>As <see cref="Levels"/>: nobody knows what is there.</summary>
    public const int Missing = -1;
}

/// <summary>A line over what is enlarged.</summary>
internal readonly record struct LimitStripe(WorldPoint Top, double Length);

/// <summary>An electronic chart on the map and where it shows less than it seems
/// to, as <see cref="ChartLimits"/> finds it and <see cref="ViewNotice"/> tells
/// it.</summary>
internal sealed class LimitedChart(TileLayer layer, BatchHandle lines)
{
    public TileLayer Layer { get; } = layer;
    public BatchHandle Lines { get; } = lines;

    /// <summary>The squares in view.</summary>
    public List<PlacedTile> Squares = [];
    /// <summary>Those of the frame that runs.</summary>
    public List<PlacedTile> Next = [];

    /// <summary>What there is to tell.</summary>
    public readonly List<LimitedPlace> Places = [];
    /// <summary>The lines drawn over it.</summary>
    public List<LimitStripe> Stripes = [];
    /// <summary>Those of the look before.</summary>
    public List<LimitStripe> Last = [];

    /// <summary>Tiles are still coming: there may be more to tell, or
    /// less.</summary>
    public bool IsUndecided { get; set; }

    /// <summary>What the places were found for besides the squares.</summary>
    public (ChartTiles? Tiles, long Generation, long Trouble) Seen { get; set; }

    /// <summary>How the lines were written.</summary>
    public (int Order, StylePalette? Palette) Look { get; set; }

    /// <summary>The zoom whose tiles would be as large on screen as this chart's
    /// are made to be. The chart may end before it.</summary>
    public int ViewZoom(MapCamera camera) =>
        Math.Clamp((int)TilePyramid.WholeZoom(camera.Zoom) + Layer.Tiles.Chart.ZoomOffset, 0, TilePyramid.MaxTileZoom);
}
