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
/// zoom, and each square into points. From the finest tile down to
/// the coarsest, the first one with an area at a point is what is seen there; a
/// coarse tile that only lies under a finer one does not count. A
/// tile that is still coming leaves the points below it undecided: no line, and
/// a notice that was there stays (<see cref="ViewNotice"/>). One that failed for another reason than that the
/// server has none (<see cref="MapFrame.HasTrouble"/>) makes its points
/// missing, and so does one that is drawn without some of its areas. Marks that do
/// not read are told for every drawn tile on screen, whatever lies over it: the
/// hazards among them would be drawn over that too.</para>
///
/// <para><b>When.</b> The lines are written anew when the squares in view, their
/// tiles or the theme change, also during a gesture. The notice follows in a
/// frame at rest, goes by every point and not by the lines, so it also comes for
/// a strip between two of them, and only counts what is on screen and not hidden by an opaque
/// chart above; one that lets it through hides nothing.</para>
///
/// <para><b>A failure</b> of any of this is logged and costs the lines, not the
/// chart, and the page hears that nothing was checked, until every such chart was
/// off.</para>
///
/// <para>The notice also says that the marks of such a chart are not drawn
/// (<see cref="S57Marks.AreMissing"/>).</para>
/// </summary>
public sealed class ChartLimits : IFrameStage, IDisposable
{
    // Lines in a square, which is 180 to 360 CSS px wide.
    private const int Columns = 8;
    private const float LineWidth = 1;
    // The points of a square, as many as a tile's gaps are told by.
    private const int Side = TileCoverage.Side;

    private readonly GlEngineHost _host;
    private readonly S57Marks _marks;
    private readonly PageCalls<IMapPageCallbacks> _page;
    private readonly ILogger _logger;
    private readonly List<LimitedChart> _charts = [];
    private readonly ViewNotice _view;
    private float[] _records = [];
    private long _cameraSeen = -1, _tilesSeen = -1;
    private bool _noticeIsStale, _marksMissing;
    private bool _failed;
    private bool _disposed;

    /// <param name="host">The chart's engine.</param>
    /// <param name="page">Told the notice whenever it is another one.</param>
    /// <param name="marks">Draws the charts' marks, before this
    /// runs.</param>
    /// <param name="logger">The page's logger.</param>
    public ChartLimits(GlEngineHost host, IMapPageCallbacks page, S57Marks marks, ILogger logger)
    {
        _marks = marks ?? throw new ArgumentNullException(nameof(marks));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _page = new PageCalls<IMapPageCallbacks>(page, logger, "[map]");
        _view = new ViewNotice(host, _charts);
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
        if (_marks.AreMissing != _marksMissing)
        {
            _marksMissing = _marks.AreMissing;
            _noticeIsStale = true;
        }
        if (!_host.Tiles.HasVector && _charts.Count == 0 && !_failed && !_noticeIsStale) return;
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
            _noticeIsStale |= moved || _host.Tiles.MarksVersion != _tilesSeen;
            _tilesSeen = _host.Tiles.MarksVersion;
            foreach (var chart in _charts) Follow(chart, moved);
            if (!_noticeIsStale) return;
            if (_host.IsCameraBusy)
            {
                // The first frame at rest may come without another event.
                _host.RequestFrame();
                return;
            }
            _noticeIsStale = false;
            Tell(_view.After(Notice, _marksMissing));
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
            _charts.Add(new LimitedChart(layer, _host.Scene.Create(layer.Slot, BatchKind.Lines)));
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
    private void Follow(LimitedChart chart, bool moved)
    {
        var tiles = chart.Layer.Tiles;
        var seen = (tiles, tiles.TileGeneration, _host.Frame.TroubleVersion);
        bool isStale = seen != chart.Seen;
        if (moved || isStale)
        {
            chart.Next.Clear();
            // Nothing is drawn outside the chart's zooms.
            if (_host.Camera.IsVisible && TilePyramid.TileZoomFor(_host.Camera.Zoom, tiles.Chart) is not null)
                TilePyramid.Cover(_host.Camera, chart.ViewZoom(_host.Camera), rings: 0, tiles.Chart, chart.Next, ring: null);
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
            (chart.Stripes, chart.Last) = (chart.Last, chart.Stripes);
            chart.Stripes.Clear();
            chart.Places.Clear();
            chart.IsUndecided = false;
            foreach (var square in chart.Squares) Look(chart, square);
        }
        // An answer for another chart, or of a tile that is not in view, changes
        // nothing.
        var look = (chart.Layer.Order, _host.VectorTiles.PaletteOf(chart.Layer, chart.Layer.Style!));
        if (look == chart.Look && (!isStale || CollectionsMarshal.AsSpan(chart.Stripes).SequenceEqual(CollectionsMarshal.AsSpan(chart.Last)))) return;
        chart.Look = look;
        Write(chart);
    }

    // Finds what is seen in a square, from its finest tile down.
    private void Look(LimitedChart chart, PlacedTile square)
    {
        var tiles = chart.Layer.Tiles;
        // A row each: the points nothing was found for yet, the westernmost the
        // lowest bit.
        Span<ulong> open = stackalloc ulong[Side];
        open.Fill(ulong.MaxValue);
        Span<ulong> taken = stackalloc ulong[Side];
        for (int zoom = Math.Min(square.Id.Z, tiles.Chart.MaxNativeZoom); zoom >= tiles.Chart.MinZoom; zoom--)
        {
            int levels = square.Id.Z - zoom;
            var key = new TileKey(tiles.Source, new TileId(zoom, square.Id.X >> levels, square.Id.Y >> levels));
            var state = _host.Frame.StateOf(key);
            if (state is TileState.Loaded or TileState.Gapped)
            {
                var features = _host.VectorTiles.FeaturesOf(key);
                if (features.LacksAreas) AddPlaces(chart, square, open, LimitedPlace.Missing);
                int within = (1 << levels) - 1;
                bool isAll = PointRows.Take(features.Gaps, levels, square.Id.X & within, square.Id.Y & within, open, taken);
                if (levels > 0)
                {
                    AddPlaces(chart, square, taken, levels);
                    AddStripes(chart, square, taken);
                }
                if (isAll) return;
            }
            // Whatever is found below, this one may show more.
            else if (_host.Frame.HasTrouble(key)) AddPlaces(chart, square, open, LimitedPlace.Missing);
            else if (state == TileState.Pending)
            {
                chart.IsUndecided = true;
                return;
            }
        }
    }

    private static void AddPlaces(LimitedChart chart, PlacedTile square, ReadOnlySpan<ulong> points, int levels)
    {
        var corner = square.Origin;
        double point = square.Size / Side;
        foreach (var block in PointRows.BlocksOf(points))
            chart.Places.Add(new LimitedPlace(new WorldPoint(corner.X + point * block.Column, corner.Y + point * block.Row),
                block.Columns, point, point * block.Rows, levels));
    }

    // A stripe down the middle of each column, for each run of points.
    private static void AddStripes(LimitedChart chart, PlacedTile square, ReadOnlySpan<ulong> points)
    {
        var corner = square.Origin;
        double point = square.Size / Side;
        for (int at = Side / Columns / 2; at < Side; at += Side / Columns)
        {
            foreach (var run in PointRows.RunsOf(PointRows.Column(points, at)))
                chart.Stripes.Add(new LimitStripe(new WorldPoint(corner.X + point * at, corner.Y + point * run.From), point * run.Count));
        }
    }

    // Over all of the chart, and under the one above it.
    private void Write(LimitedChart chart)
    {
        var origin = chart.Squares.Count > 0 ? chart.Squares[0].Origin : default;
        var color = chart.Look.Palette![chart.Layer.Style!.EnlargedLine!.Value];
        Buffers.EnsureCapacityDiscarding(ref _records, chart.Stripes.Count * LineRecord.Floats);
        int n = 0;
        foreach (var stripe in chart.Stripes)
        {
            float x = (float)(stripe.Top.X - origin.X), y = (float)(stripe.Top.Y - origin.Y);
            LineRecord.Write(_records.AsSpan(n++ * LineRecord.Floats), x, y, x, y + (float)stripe.Length, 0, LineWidth, 0, 0, color);
        }
        _host.Scene.SetOrRemove(chart.Lines, origin, _records.AsSpan(0, n * LineRecord.Floats),
            ChartOrder.Of(chart.Look.Order, TilePyramid.MaxTileZoom, ChartTilePart.Lines));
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
