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
/// zoom, and each square into points. From the finest tile down to
/// the coarsest, the first one with an area at a point is what is seen there; a
/// coarse tile that only lies under a finer one does not count. A
/// tile that is still coming leaves the points below it undecided: no line, and
/// a notice that was there stays. One that failed for another reason than that the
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
    private const int Side = TileCoverage.Side, SideBits = 6;
    // Along each side of what the view and a chart's bounds share.
    private const int PlacesAcross = 8;

    // A rectangle of points, in world units, drawn 2^Levels times too large;
    // Missing for those nobody knows.
    private readonly record struct Place(WorldPoint NorthWest, int Columns, double ColumnWidth, double Height, int Levels)
    {
        public const int Missing = -1;
    }

    // A line over what is enlarged.
    private readonly record struct Stripe(WorldPoint Top, double Length);

    private sealed class Chart(TileLayer layer, BatchHandle lines)
    {
        public TileLayer Layer { get; } = layer;
        public BatchHandle Lines { get; } = lines;
        // The squares in view, and those of the frame that runs.
        public List<PlacedTile> Squares = [];
        public List<PlacedTile> Next = [];
        // What there is to tell, and the lines drawn over it.
        public readonly List<Place> Places = [];
        public List<Stripe> Stripes = [];
        // Those of the look before.
        public List<Stripe> Last = [];
        public bool IsUndecided { get; set; }
        // What the places were found for besides the squares.
        public (ChartTiles? Tiles, long Generation, long Trouble) Seen { get; set; }
        // How the lines were written.
        public (int Order, StylePalette? Palette) Look { get; set; }
    }

    private readonly GlEngineHost _host;
    private readonly S57Marks _marks;
    private bool _marksMissing;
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
    /// <param name="marks">Draws the charts' marks, before this
    /// runs.</param>
    /// <param name="logger">The page's logger.</param>
    public ChartLimits(GlEngineHost host, IMapPageCallbacks page, S57Marks marks, ILogger logger)
    {
        _marks = marks ?? throw new ArgumentNullException(nameof(marks));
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

    // The zoom whose tiles would be as large on screen as this chart's are made
    // to be. The chart may end before it.
    private int ViewZoom(ChartTileSource source) =>
        Math.Clamp((int)Math.Floor(_host.Camera.Zoom + 0.5) + source.ZoomOffset, 0, TilePyramid.MaxTileZoom);

    // Finds what is seen in a square, from its finest tile down.
    private void Look(Chart chart, PlacedTile square)
    {
        var tiles = chart.Layer.Tiles;
        // A row each: the points nothing was found for yet, the westernmost the
        // lowest bit.
        Span<ulong> open = stackalloc ulong[Side];
        open.Fill(ulong.MaxValue);
        for (int zoom = Math.Min(square.Id.Z, tiles.Chart.MaxNativeZoom); zoom >= tiles.Chart.MinZoom; zoom--)
        {
            int levels = square.Id.Z - zoom;
            var key = new TileKey(tiles.Source, new TileId(zoom, square.Id.X >> levels, square.Id.Y >> levels));
            var state = _host.Frame.StateOf(key);
            if (state is TileState.Loaded or TileState.Gapped)
            {
                if (_host.VectorTiles.LacksAreas(key)) AddPlaces(chart, square, open, Place.Missing);
                if (TakeAreas(chart, square, levels, state == TileState.Gapped ? _host.VectorTiles.GapsOf(key) : [], open)) return;
            }
            // Whatever is found below, this one may show more.
            else if (_host.Frame.HasTrouble(key)) AddPlaces(chart, square, open, Place.Missing);
            else if (state == TileState.Pending)
            {
                chart.IsUndecided = true;
                return;
            }
        }
    }

    // Takes the points a tile has an area at; true when none is left.
    private static bool TakeAreas(Chart chart, PlacedTile square, int levels, ReadOnlySpan<ulong> gaps, Span<ulong> open)
    {
        // Where the square lies in the tile, in squares.
        int across = 1 << levels;
        long x = square.Id.X & (across - 1), y = square.Id.Y & (across - 1);
        Span<ulong> taken = stackalloc ulong[Side];
        ulong left = 0, isGap = 0;
        long stretched = -1;
        for (int row = 0; row < Side; row++)
        {
            long from = (y * Side + row) >> levels;
            if (!gaps.IsEmpty && from != stretched)
            {
                stretched = from;
                isGap = Stretch(gaps[(int)from] >> (int)(x * Side >> levels), levels);
            }
            taken[row] = open[row] & ~isGap;
            left |= open[row] &= isGap;
        }
        if (levels > 0)
        {
            AddPlaces(chart, square, taken, levels);
            AddStripes(chart, square, taken);
        }
        return left == 0;
    }

    // The lowest bits, as many as stay in the 64, each written 2^times times.
    // 0b101 once more: 0b110011.
    private static ulong Stretch(ulong bits, int times)
    {
        if (times >= SideBits) return (bits & 1) == 0 ? 0 : ulong.MaxValue;
        for (; times > 0; times--)
        {
            bits &= 0xFFFF_FFFF;
            bits = (bits | bits << 16) & 0x0000_FFFF_0000_FFFF;
            bits = (bits | bits << 8) & 0x00FF_00FF_00FF_00FF;
            bits = (bits | bits << 4) & 0x0F0F_0F0F_0F0F_0F0F;
            bits = (bits | bits << 2) & 0x3333_3333_3333_3333;
            bits = (bits | bits << 1) & 0x5555_5555_5555_5555;
            bits |= bits << 1;
        }
        return bits;
    }

    // A place for each run of points in a row, and in the rows below that are the
    // same.
    private static void AddPlaces(Chart chart, PlacedTile square, ReadOnlySpan<ulong> points, int levels)
    {
        var corner = square.Origin;
        double point = square.Size / Side;
        for (int row = 0, next; row < Side; row = next)
        {
            for (next = row + 1; next < Side && points[next] == points[row]; next++) { }
            for (int from = 0; NextRun(points[row], ref from, out int run); from += run)
                chart.Places.Add(new Place(new WorldPoint(corner.X + point * from, corner.Y + point * row), run, point, point * (next - row), levels));
        }
    }

    // A stripe down the middle of each column, for each run of points.
    private static void AddStripes(Chart chart, PlacedTile square, ReadOnlySpan<ulong> points)
    {
        var corner = square.Origin;
        double point = square.Size / Side;
        for (int at = Side / Columns / 2; at < Side; at += Side / Columns)
        {
            ulong column = 0;
            for (int row = 0; row < Side; row++) column |= ((points[row] >> at) & 1) << row;
            for (int from = 0; NextRun(column, ref from, out int run); from += run)
                chart.Stripes.Add(new Stripe(new WorldPoint(corner.X + point * at, corner.Y + point * from), point * run));
        }
    }

    // The next bits set in a row, from a bit on: where they start, and how many.
    private static bool NextRun(ulong bits, ref int from, out int run)
    {
        run = 0;
        // A shift by 64 is none.
        if (from >= Side || bits >> from == 0) return false;
        from += BitOperations.TrailingZeroCount(bits >> from);
        run = Math.Min(BitOperations.TrailingZeroCount(~(bits >> from)), Side - from);
        return true;
    }

    // Over all of the chart, and under the one above it.
    private void Write(Chart chart)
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

    private ChartNotice NoticeOfView()
    {
        var notice = _marksMissing ? new ChartNotice(ChartNoticeKind.MarksMissing) : ChartNotice.None;
        bool isUndecided = false;
        foreach (var chart in _charts)
        {
            isUndecided |= chart.IsUndecided;
            foreach (var place in chart.Places)
            {
                var says = place.Levels == Place.Missing ? new ChartNotice(ChartNoticeKind.PartsMissing) : new ChartNotice(ChartNoticeKind.Enlarged, 1 << place.Levels);
                if (says.CompareTo(notice) > 0 && IsSeen(chart.Layer, place)) notice = says;
            }
        }
        if (LacksSeenMarks()) notice = ChartNotice.Worse(notice, new ChartNotice(ChartNoticeKind.PartsMissing));
        // Another chart on its way may show the place.
        if (notice == ChartNotice.None && !isUndecided)
        {
            foreach (var chart in _charts)
                if (IsMissedBelowFirstZoom(chart)) return new ChartNotice(ChartNoticeKind.BelowFirstZoom);
        }
        // What tiles said before may still be so, until the others are in.
        return isUndecided && Notice.Kind is ChartNoticeKind.Enlarged or ChartNoticeKind.PartsMissing ? ChartNotice.Worse(notice, Notice) : notice;
    }

    // Whether a tile drawn on screen lacks marks. No chart or finer tile over it
    // hides hazards, so none makes up for one that does not read.
    private bool LacksSeenMarks()
    {
        foreach (var layer in _host.Tiles.Layers)
        {
            if (layer.Style?.HasMarks != true) continue;
            foreach (var tile in layer.Tiles.Selection.Draw)
                if (_host.VectorTiles.LacksMarks(new TileKey(layer.Tiles.Source, tile.Id)) && IsOnScreen(tile)) return true;
        }
        return false;
    }

    // By the box around its corners on the screen.
    private bool IsOnScreen(PlacedTile tile)
    {
        var camera = _host.Camera;
        var corner = tile.Origin;
        double size = tile.Size;
        ScreenPoint a = camera.WorldToScreen(corner), b = camera.WorldToScreen(new(corner.X + size, corner.Y)),
            c = camera.WorldToScreen(new(corner.X, corner.Y + size)), d = camera.WorldToScreen(new(corner.X + size, corner.Y + size));
        return Math.Max(Math.Max(a.X, b.X), Math.Max(c.X, d.X)) > 0 && Math.Min(Math.Min(a.X, b.X), Math.Min(c.X, d.X)) < camera.ViewportWidth
            && Math.Max(Math.Max(a.Y, b.Y), Math.Max(c.Y, d.Y)) > 0 && Math.Min(Math.Min(a.Y, b.Y), Math.Min(c.Y, d.Y)) < camera.ViewportHeight;
    }

    // Whether any of a place is on screen and not hidden, by a line down each of its
    // columns of points.
    private bool IsSeen(TileLayer layer, Place place)
    {
        for (int column = 0; column < place.Columns; column++)
            if (IsSeenAt(layer, place, place.NorthWest.X + place.ColumnWidth * (column + 0.5))) return true;
        return false;
    }

    private bool IsSeenAt(TileLayer layer, Place place, double x)
    {
        var camera = _host.Camera;
        double north = place.NorthWest.Y;
        ScreenPoint top = camera.WorldToScreen(new(x, north)), bottom = camera.WorldToScreen(new(x, north + place.Height));
        double from = 0, to = 1;
        ClipTo(top.X, bottom.X, camera.ViewportWidth, ref from, ref to);
        ClipTo(top.Y, bottom.Y, camera.ViewportHeight, ref from, ref to);
        double y = north + place.Height * from, end = north + place.Height * to;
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
