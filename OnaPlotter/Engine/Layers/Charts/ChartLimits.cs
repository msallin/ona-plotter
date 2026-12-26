using System.Numerics;
using System.Runtime.InteropServices;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// Says where an electronic chart (one whose style has a
/// <see cref="VectorChartStyle.EnlargedLine"/>) shows less than it seems to: thin
/// vertical lines lie over what is drawn from tiles coarser than the view's, so
/// about twice as large as its data are made for or more, and one
/// <see cref="ChartNotice"/> goes to the page. A server that cuts its missing tiles
/// from coarser ones itself (charts-provider-simple) says nothing of it, so what it
/// enlarged is not told.
///
/// <para><b>What is seen.</b> The view is cut into squares, the tiles of its
/// zoom, and each square into columns of points. From the finest tile down to
/// the coarsest, the first one with an area at a point is what is seen there; a
/// coarse tile that only lies under a finer one does not count. A
/// tile that is still coming leaves the points below it undecided: no line, and
/// a notice that was there stays. One that failed for another reason than that the
/// server has none (<see cref="MapFrame.HasTrouble"/>) makes its points
/// missing, and so does one that is drawn without some of its areas.</para>
///
/// <para><b>When.</b> The lines are written anew when the squares in view, their
/// tiles or the theme change, also during a gesture. The notice follows in a
/// frame at rest and only counts what is on screen and not hidden by an opaque
/// chart above; one that lets it through hides nothing.</para>
///
/// <para><b>A failure</b> of any of this is logged and costs the lines, not the
/// chart, and the page hears that nothing was checked, until every such chart was
/// off.</para>
/// </summary>
public sealed class ChartLimits : IFrameStage, IDisposable
{
    // Lines in a square, which is 180 to 360 CSS px wide.
    private const int Columns = 8;
    private const int Rows = TileCoverage.Side;
    private const float LineWidth = 1;
    // From the middle of a column to just inside its sides, in its widths.
    private const double NearSide = 7.0 / 16;
    // Along each side of what the view and a chart's bounds share.
    private const int PlacesAcross = 8;

    // The points of one column from Top on, in world units and drawn 2^Levels
    // times too large; Missing for those nobody knows.
    private readonly record struct Piece(WorldPoint Top, double Length, int Levels)
    {
        public const int Missing = -1;
    }

    private sealed class Chart(TileLayer layer, BatchHandle lines)
    {
        public TileLayer Layer { get; } = layer;
        public BatchHandle Lines { get; } = lines;
        // The squares in view, and those of the frame that runs.
        public List<PlacedTile> Squares = [];
        public List<PlacedTile> Next = [];
        public List<Piece> Pieces = [];
        // Those of the look before.
        public List<Piece> Last = [];
        public bool IsUndecided { get; set; }
        // What the pieces were made for besides the squares.
        public (ChartTiles? Tiles, long Generation, long Trouble) Seen { get; set; }
        // How the lines were written.
        public (int Order, StylePalette? Palette) Look { get; set; }
    }

    private readonly GlEngineHost _host;
    private readonly PageCalls _page;
    private readonly ILogger _logger;
    private readonly List<Chart> _charts = [];
    private float[] _records = [];
    private long _cameraSeen = -1, _baseSeen = -1;
    private bool _noticeIsStale;
    private bool _failed;
    private bool _disposed;

    /// <param name="host">The chart's engine.</param>
    /// <param name="page">Told the notice whenever it is another one.</param>
    /// <param name="logger">The page's logger.</param>
    public ChartLimits(GlEngineHost host, IMapPageCallbacks page, ILogger logger)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _page = new PageCalls(page, logger);
        host.AddStage(FramePhase.Layers, this);
    }

    /// <summary>The last one told.</summary>
    public ChartNotice Notice { get; private set; } = ChartNotice.None;

    /// <summary>Completes when the page was told (tests).</summary>
    internal Task CallbacksRun => _page.Run;

    /// <summary>The batch of a layer's lines, or none (tests).</summary>
    internal BatchHandle LinesOf(BatchHandle layer) =>
        _charts.Find(chart => chart.Layer.Batch == layer)?.Lines ?? BatchHandle.None;

    /// <summary>The <see cref="FramePhase.Layers"/> stage: what the tiles of the
    /// last frame show.</summary>
    public void Run(double t)
    {
        if (!_host.Tiles.HasVector && _charts.Count == 0 && !_failed) return;
        if (_failed)
        {
            foreach (var layer in _host.Tiles.Layers) if (layer.Style?.EnlargedLine is not null) return;
            _failed = false;
            _noticeIsStale = true;
        }
        try
        {
            FollowLayers();
            bool moved = _host.Camera.Version != _cameraSeen;
            _cameraSeen = _host.Camera.Version;
            _noticeIsStale |= moved || _host.Tiles.BaseVersion != _baseSeen;
            _baseSeen = _host.Tiles.BaseVersion;
            foreach (var chart in _charts) Follow(chart, moved);
            if (!_noticeIsStale) return;
            if (_host.IsCameraBusy)
            {
                // The first frame at rest may come without another event.
                _host.RequestFrame();
                return;
            }
            _noticeIsStale = false;
            Tell(NoticeOfView());
        }
        catch (Exception ex)
        {
            // First: whatever else fails, this does not run again.
            _failed = true;
            _logger.LogHandledError("[chart] what is enlarged or missing is not shown until the vector charts are switched on again", ex);
            Clear();
            Tell(new ChartNotice(ChartNoticeKind.Unchecked));
        }
    }

    private void Tell(ChartNotice notice)
    {
        if (notice == Notice) return;
        Notice = notice;
        _page.Post(static (page, said) => page.OnChartNotice(said), notice, "chart notice");
    }

    // One entry for each layer that is on the map.
    private void FollowLayers()
    {
        var layers = _host.Tiles.Layers;
        for (int i = _charts.Count - 1; i >= 0; i--)
        {
            if (Contains(layers, _charts[i].Layer)) continue;
            _host.Scene.Destroy(_charts[i].Lines);
            _charts.RemoveAt(i);
            _noticeIsStale = true;
        }
        foreach (var layer in layers)
        {
            if (layer.Style?.EnlargedLine is null || IsFollowed(layer)) continue;
            _charts.Add(new Chart(layer, _host.Scene.Create(layer.Slot, BatchKind.Lines)));
            _noticeIsStale = true;
        }
    }

    private static bool Contains(ReadOnlySpan<TileLayer> layers, TileLayer layer)
    {
        foreach (var other in layers) if (other == layer) return true;
        return false;
    }

    private bool IsFollowed(TileLayer layer)
    {
        foreach (var chart in _charts) if (chart.Layer == layer) return true;
        return false;
    }

    private void Clear()
    {
        foreach (var chart in _charts) _host.Scene.Destroy(chart.Lines);
        _charts.Clear();
    }

    // Brings the lines of a chart up to date.
    private void Follow(Chart chart, bool moved)
    {
        var tiles = chart.Layer.Tiles;
        var seen = (tiles, tiles.TileGeneration, _host.Frame.TroubleVersion);
        bool isStale = seen != chart.Seen;
        if (moved || isStale)
        {
            chart.Next.Clear();
            // Nothing is drawn outside the chart's zooms.
            if (_host.Camera.IsVisible && TilePyramid.TileZoomFor(_host.Camera.Zoom, tiles.Chart) is not null)
                TilePyramid.Cover(_host.Camera, ViewZoom(tiles.Chart), rings: 0, tiles.Chart, chart.Next, ring: null);
            if (!CollectionsMarshal.AsSpan(chart.Next).SequenceEqual(CollectionsMarshal.AsSpan(chart.Squares)))
            {
                (chart.Squares, chart.Next) = (chart.Next, chart.Squares);
                isStale = true;
            }
        }
        if (isStale)
        {
            chart.Seen = seen;
            _noticeIsStale = true;
            (chart.Pieces, chart.Last) = (chart.Last, chart.Pieces);
            chart.Pieces.Clear();
            chart.IsUndecided = false;
            foreach (var square in chart.Squares) Look(chart, square);
        }
        // An answer for another chart, or of a tile that is not in view, changes
        // nothing.
        var look = (chart.Layer.Order, _host.VectorTiles.PaletteOf(chart.Layer, chart.Layer.Style!));
        if (look == chart.Look && (!isStale || CollectionsMarshal.AsSpan(chart.Pieces).SequenceEqual(CollectionsMarshal.AsSpan(chart.Last)))) return;
        chart.Look = look;
        Write(chart);
    }

    // The zoom whose tiles would be as large on screen as this chart's are made
    // to be. The chart may end before it.
    private int ViewZoom(ChartTileSource source) =>
        Math.Clamp((int)Math.Floor(_host.Camera.Zoom + 0.5) + source.ZoomOffset, 0, TilePyramid.MaxTileZoom);

    // Finds what is seen in a square, from its finest tile down.
    private void Look(Chart chart, PlacedTile square)
    {
        var tiles = chart.Layer.Tiles;
        // A column each: the points nothing was found for yet, the northernmost
        // the lowest bit.
        Span<ulong> open = stackalloc ulong[Columns];
        open.Fill(ulong.MaxValue);
        for (int zoom = Math.Min(square.Id.Z, tiles.Chart.MaxNativeZoom); zoom >= tiles.Chart.MinZoom; zoom--)
        {
            int levels = square.Id.Z - zoom;
            var key = new TileKey(tiles.Source, new TileId(zoom, square.Id.X >> levels, square.Id.Y >> levels));
            var state = _host.Frame.StateOf(key);
            if (state is TileState.Loaded or TileState.Gapped)
            {
                if (_host.VectorTiles.LacksAreas(key)) AddMissing(chart, square, open);
                if (TakeAreas(chart, square, levels, state == TileState.Gapped ? _host.VectorTiles.GapsOf(key) : [], open)) return;
            }
            // Whatever is found below, this one may show more.
            else if (_host.Frame.HasTrouble(key)) AddMissing(chart, square, open);
            else if (state == TileState.Pending)
            {
                chart.IsUndecided = true;
                return;
            }
        }
    }

    private static void AddMissing(Chart chart, PlacedTile square, ReadOnlySpan<ulong> open)
    {
        for (int column = 0; column < Columns; column++) AddPieces(chart, square, column, open[column], Piece.Missing);
    }

    // Takes the points a tile has an area at; true when none is left.
    private static bool TakeAreas(Chart chart, PlacedTile square, int levels, ReadOnlySpan<ulong> gaps, Span<ulong> open)
    {
        // Where the square lies in the tile, in squares.
        int across = 1 << levels;
        long x = square.Id.X & (across - 1), y = square.Id.Y & (across - 1);
        ulong left = 0;
        for (int column = 0; column < Columns; column++)
        {
            ulong isGap = 0;
            if (!gaps.IsEmpty)
            {
                // The middles of the column and of the row, in the tile's points.
                int point = (int)((2 * (x * Columns + column) + 1) * TileCoverage.Side / (2 * Columns) >> levels);
                for (int row = 0; row < Rows; row++)
                    isGap |= ((gaps[(int)((2 * (y * Rows + row) + 1) * TileCoverage.Side / (2 * Rows) >> levels)] >> point) & 1) << row;
            }
            if (levels > 0) AddPieces(chart, square, column, open[column] & ~isGap, levels);
            left |= open[column] &= isGap;
        }
        return left == 0;
    }

    // A piece for each run of points.
    private static void AddPieces(Chart chart, PlacedTile square, int column, ulong points, int levels)
    {
        var corner = square.Origin;
        double size = square.Size, x = corner.X + size * (column + 0.5) / Columns;
        int row = 0;
        while (points != 0)
        {
            int skipped = BitOperations.TrailingZeroCount(points);
            points >>= skipped;
            row += skipped;
            int run = BitOperations.TrailingZeroCount(~points);
            chart.Pieces.Add(new Piece(new WorldPoint(x, corner.Y + size * row / Rows), size * run / Rows, levels));
            // A shift by 64 is none.
            points = run == Rows ? 0 : points >> run;
            row += run;
        }
    }

    // Over all of the chart, and under the one above it.
    private void Write(Chart chart)
    {
        var origin = chart.Squares.Count > 0 ? chart.Squares[0].Origin : default;
        var color = chart.Look.Palette![chart.Layer.Style!.EnlargedLine!.Value];
        Buffers.EnsureCapacityDiscarding(ref _records, chart.Pieces.Count * LineRecord.Floats);
        int n = 0;
        foreach (var piece in chart.Pieces)
        {
            if (piece.Levels == Piece.Missing) continue;
            float x = (float)(piece.Top.X - origin.X), y = (float)(piece.Top.Y - origin.Y);
            LineRecord.Write(_records.AsSpan(n++ * LineRecord.Floats), x, y, x, y + (float)piece.Length, 0, LineWidth, 0, 0, color);
        }
        _host.Scene.SetOrRemove(chart.Lines, origin, _records.AsSpan(0, n * LineRecord.Floats),
            ChartOrder.Of(chart.Look.Order, TilePyramid.MaxTileZoom, ChartTilePart.Lines));
    }

    private ChartNotice NoticeOfView()
    {
        var notice = ChartNotice.None;
        bool isUndecided = false;
        foreach (var chart in _charts)
        {
            isUndecided |= chart.IsUndecided;
            double columnWidth = chart.Squares.Count > 0 ? chart.Squares[0].Size / Columns : 0;
            foreach (var piece in chart.Pieces)
            {
                var says = piece.Levels == Piece.Missing ? new ChartNotice(ChartNoticeKind.PartsMissing) : new ChartNotice(ChartNoticeKind.Enlarged, 1 << piece.Levels);
                if (says.CompareTo(notice) > 0 && IsSeen(chart.Layer, piece, columnWidth)) notice = says;
            }
        }
        // Another chart on its way may show the place.
        if (notice == ChartNotice.None && !isUndecided)
        {
            foreach (var chart in _charts)
                if (IsMissedBelowFirstZoom(chart)) return new ChartNotice(ChartNoticeKind.BelowFirstZoom);
        }
        // What tiles said before may still be so, until the others are in.
        return isUndecided && Notice.Kind is ChartNoticeKind.Enlarged or ChartNoticeKind.PartsMissing ? ChartNotice.Worse(notice, Notice) : notice;
    }

    // Whether any of a piece is on screen and not hidden. It stands for the width
    // of its column, so both sides of that count too.
    private bool IsSeen(TileLayer layer, Piece piece, double columnWidth) =>
        IsSeenAt(layer, piece, piece.Top.X) || IsSeenAt(layer, piece, piece.Top.X - columnWidth * NearSide) || IsSeenAt(layer, piece, piece.Top.X + columnWidth * NearSide);

    private bool IsSeenAt(TileLayer layer, Piece piece, double x)
    {
        var camera = _host.Camera;
        ScreenPoint top = camera.WorldToScreen(piece.Top with { X = x }), bottom = camera.WorldToScreen(new(x, piece.Top.Y + piece.Length));
        double from = 0, to = 1;
        ClipTo(top.X, bottom.X, camera.ViewportWidth, ref from, ref to);
        ClipTo(top.Y, bottom.Y, camera.ViewportHeight, ref from, ref to);
        double y = piece.Top.Y + piece.Length * from, end = piece.Top.Y + piece.Length * to;
        // From one tile above it, or gap in one, to the next.
        while (y < end)
        {
            double covered = _host.Tiles.CoveredTo(layer, new(x, y), byOpaque: true);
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
    private bool IsMissedBelowFirstZoom(Chart chart)
    {
        var camera = _host.Camera;
        var source = chart.Layer.Tiles.Chart;
        if (!camera.IsVisible || ViewZoom(source) >= source.MinZoom) return false;
        double width = camera.ViewportWidth, height = camera.ViewportHeight;
        WorldPoint a = camera.ScreenToWorld(new(0, 0)), b = camera.ScreenToWorld(new(width, 0)),
            c = camera.ScreenToWorld(new(0, height)), d = camera.ScreenToWorld(new(width, height));
        double west = Math.Min(Math.Min(a.X, b.X), Math.Min(c.X, d.X)), east = Math.Max(Math.Max(a.X, b.X), Math.Max(c.X, d.X));
        double north = Math.Min(Math.Min(a.Y, b.Y), Math.Min(c.Y, d.Y)), south = Math.Max(Math.Max(a.Y, b.Y), Math.Max(c.Y, d.Y));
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
            var at = _host.Camera.WorldToScreen(place);
            if (at.X > 0 && at.Y > 0 && at.X < _host.Camera.ViewportWidth && at.Y < _host.Camera.ViewportHeight
                && !IsAnyDrawnAt(place) && !_host.Tiles.IsCovered(layer, place, byOpaque: true)) return true;
        }
        return false;
    }

    private bool IsAnyDrawnAt(WorldPoint place)
    {
        foreach (var chart in _charts) if (_host.Tiles.DrawnTo(chart.Layer, place) > place.Y) return true;
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _page.Close();
        _host.RemoveStage(FramePhase.Layers, this);
        Clear();
    }
}
