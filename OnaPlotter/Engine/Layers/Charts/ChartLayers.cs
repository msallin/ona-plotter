using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// The chart tile layers of the chart (<see cref="IChartLayers"/>), over
/// the engine's <see cref="TileLayers"/>; <c>ChartLayerController</c> decides
/// what is drawn and calls only these methods.
/// <list type="bullet">
/// <item><b>Slots and policy.</b> A base chart is a
/// <see cref="SceneSlot.BaseCharts"/> layer, an overlay chart
/// (<c>SignalkChart.IsOverlay</c>) a <see cref="SceneSlot.ChartOverlays"/>
/// layer above the weather. Both take the <see cref="SwapPolicy.Coverage"/>
/// policy: a 404 on a visible tile is a hole, not asked again while it is in
/// view, and two at the native cap downshift the chart
/// (<c>ChartNativeZoomCalibrator</c>). The tile pyramid, its zoom coercion,
/// bounds and antimeridian are <see cref="ChartTileSource"/>'s.</item>
/// <item><b>Vector charts.</b> A chart with a vector style
/// (<see cref="VectorStyles"/>, among them the reference map) is a layer like
/// the others whose tiles are drawn by <see cref="VectorTiles"/>. A style Ona
/// does not have draws nothing.</item>
/// <item><b>Order and opacity.</b> A new chart is at z 50; the draw order
/// sets 50 + its rank (ids not drawn are skipped), the paint order within the
/// slot, ties in add order. The opacities are <see cref="ChartStack"/>'s
/// (base charts ramp from 1.0 to 0.45, overlays stay 1.0), redone on every
/// add, removal and reorder, as a whole-layer tint: an ancestor under its
/// children never doubles up. The active chart (whose tiles the cache keeps
/// first) is the top base chart, <see cref="TileLayers"/>'s pick.</item>
/// <item><b>Rebuilds without a blank.</b> The controller rebuilds a chart
/// whose descriptor changed by removing it and adding it again in one run. A
/// removal takes effect in the next frame's <see cref="FramePhase.Layers"/>
/// stage, so an add of the same id before then keeps the layer: the same
/// descriptor keeps its tiles, new tile URLs or metadata stage the new
/// edition behind the drawn one (<see cref="TileLayers.ReplaceUrl"/>), which
/// keeps drawing until the new one covers it. At most one edition is staged: a newer one replaces it,
/// and asking for the drawn one again drops it, so what is drawn is always
/// known. The layer keeps its place and z: the engine paints ties in batch
/// order, so moving it in the ramp alone would ramp it as the top chart while
/// it paints below; the controller pushes the order after every rebuild,
/// which settles both. A rebuild into the other slot (base to overlay) is a
/// removal and an add. A staged edition that stalls (past its deadline,
/// nothing left to load; the host runs a frame for it) is cancelled with a
/// warning and the drawn edition, and its credit, stay; it is staged again
/// at a sign that it may load (<see cref="StalledSwapRetry"/>), its link up,
/// at a move only after a growing wait (<see cref="StalledAddress"/>).
/// An add of an id that is drawn, with no removal before it, is
/// ignored.</item>
/// <item><b>One chart in the place of another.</b> A removal that names the
/// chart taking over (<c>coveredBy</c>) waits until that one covers the view,
/// so a slow or dead link leaves the old chart, not a blank. Meanwhile the
/// old one lies right below its successor with the opacity of that one, so it
/// fills the holes (and shines through a successor that is translucent over
/// another chart), and keeps its credit. The ramp leaves it out: the others
/// look as they will without it.</item>
/// <item><b>Filter and night.</b> The chart filter and night mode are slot
/// colour chains (<see cref="SlotColorFilters"/>), told whether an
/// electronic chart is drawn.</item>
/// <item><b>Attribution.</b> Each chart's credit is on the map's
/// attribution line while the chart is (<see cref="MapAttribution"/>), and
/// while an electronic chart is, what its depths are in
/// (<see cref="DepthCredit"/>).</item>
/// <item><b>The legend's shades</b> (<see cref="DepthShades"/>) are made when
/// read, and again only when the theme or the filter changed.</item>
/// </list>
/// <para><b>Resets.</b> The layers are the engine's state: a lost and
/// restored context re-requests every chart's tiles and re-uploads every
/// batch (<see cref="MapFrame.Invalidate"/>, contract §9), and the slot
/// chains are the renderer's, so nothing is pushed again.</para>
/// <para><b>Costs.</b> The calls run when the helm or the chart list
/// changes something; the frame stage costs two checks when nothing is
/// pending and allocates nothing. Not thread safe; the page's calls and
/// the frame share the one WASM thread.</para>
/// </summary>
public sealed class ChartLayers : IChartLayers, IFrameStage, IWakeSource, IDisposable
{
    private readonly GlEngineHost _host;
    private readonly MapAttribution _attribution;
    private readonly ILogger _logger;
    private readonly IShowsUnits _depths;
    private readonly DepthCredit _depthCredit;
    private readonly SlotColorFilters _filters;
    private readonly StalledSwapRetry _retry;
    private readonly List<Chart> _charts = [];
    private readonly Dictionary<string, Chart> _byId = new(StringComparer.Ordinal);
    private (int? ZIndex, bool Overlay)[] _stack = new (int?, bool)[8];
    private double[] _opacities = new double[8];
    private int _removals;
    private double _ranAtMs;
    // The legend's shades, and the theme and filter they were made for; null when stale.
    private DepthShade[]? _shades;
    // What the shades were made from.
    private (long Theme, ChartFilter Filter, ChartFilterLimits Limits) _shadesOf;
    private bool _hasDepths, _hasPalettes;
    private bool _swapsPending;
    private bool _disposed;

    /// <param name="host">The chart's engine.</param>
    /// <param name="attribution">The map's attribution line, shared with the
    /// weather layer.</param>
    /// <param name="logger">The page's logger.</param>
    /// <param name="depths">What writes the depths of the charts, told the
    /// helm's units.</param>
    public ChartLayers(GlEngineHost host, MapAttribution attribution, ILogger logger, IShowsUnits depths)
    {
        _depths = depths ?? throw new ArgumentNullException(nameof(depths));
        _depthCredit = new DepthCredit(attribution);
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _attribution = attribution ?? throw new ArgumentNullException(nameof(attribution));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _filters = new SlotColorFilters(host, nightWash: true);
        _retry = new StalledSwapRetry(host);
        host.AddStage(FramePhase.Layers, this);
        host.AddWakeSource(this);
    }

    /// <summary>The batch of a drawn chart, or none (tests).</summary>
    internal BatchHandle BatchOf(string id) => _byId.TryGetValue(id, out var c) ? c.Batch : BatchHandle.None;

    /// <summary>Charts held, a pending removal included (tests).</summary>
    internal int Count => _charts.Count;

    /// <summary>Adds a chart (see the class remarks: an add after a removal
    /// of the same id in the same run keeps the layer).</summary>
    public void AddChartLayer(ChartSource source)
    {
        var (id, tileUrl, overlay) = (source.Id, source.TileUrl, source.Overlay);
        if (_disposed || string.IsNullOrEmpty(id) || string.IsNullOrEmpty(tileUrl)) return;
        var style = source.VectorStyle is { } named ? VectorStyles.Find(named) : null;
        if (style is null && source.VectorStyle is not null)
        {
            _logger.LogWarning("[chart] {Id} is not drawn: there is no vector style {Style}", id, source.VectorStyle);
            return;
        }
        var want = new Descriptor(tileUrl, source.MinZoom, source.MaxZoom,
            style is not null ? 0 : Math.Max(0, source.UpscaleLevels),
            BoundsOf(source.Bounds), source.Attribution, overlay, style);
        if (_byId.TryGetValue(id, out var held))
        {
            if (!held.Removing) return;
            if (held.Descriptor.Overlay == overlay && held.Descriptor.Style == style)
            {
                Rebuild(held, want);
                return;
            }
            RemoveNow(held);
        }
        var chart = new Chart(id, want);
        var slot = overlay ? SceneSlot.ChartOverlays : SceneSlot.BaseCharts;
        chart.Batch = _host.Tiles.Add(tileUrl, SourceOf(want), slot, chart.Order, chart.Opacity, style);
        _charts.Add(chart);
        _byId.Add(id, chart);
        try
        {
            _attribution.Add(want.Attribution);
            DepthsChanged();
            Restack();
        }
        catch
        {
            TakeBack(chart);
            throw;
        }
    }

    // The caller takes a chart whose add threw for not drawn, and the others
    // are ranked without it. What fails here must not hide why the add did.
    private void TakeBack(Chart chart)
    {
        try { RemoveNow(chart); }
        catch (Exception ex) { _logger.LogHandledError("[chart] taking a chart back failed", ex); }
        try { Restack(); }
        catch (Exception ex) { _logger.LogHandledError("[chart] setting the opacities again failed", ex); }
    }

    /// <summary>Removes chart <paramref name="id"/> in the next frame, or
    /// once <paramref name="coveredBy"/> covers the view, unless an add of it
    /// comes first.</summary>
    public void RemoveChartLayer(string id, string? coveredBy = null)
    {
        if (_disposed || id is null || !_byId.TryGetValue(id, out var chart) || chart.Removing) return;
        // First, as it may throw: the caller then takes the chart for drawn.
        _host.RequestFrame();
        chart.Removing = true;
        chart.CoveredBy = coveredBy;
        _removals++;
    }

    /// <summary>The draw order, bottom to top: each drawn id gets z
    /// 50 + its index; ids not drawn are skipped, and charts not named
    /// keep theirs.</summary>
    public void SetChartLayerOrder(string[] orderedIds)
    {
        if (_disposed || orderedIds is null) return;
        for (int i = 0; i < orderedIds.Length; i++)
        {
            if (orderedIds[i] is not { } id || !_byId.TryGetValue(id, out var chart)) continue;
            chart.Z = ChartStack.DefaultZIndex + i;
        }
        Restack();
    }

    public void SetUnits(UnitSystem units)
    {
        if (_disposed) return;
        _depths.SetUnits(units);
        _depthCredit.Set(units.Depth);
    }

    public void SetChartFilter(ChartFilter filter)
    {
        if (!_disposed) _filters.SetFilter(filter);
    }

    public event Action? DepthShadesChanged;

    public ChartThemeKind Look => _disposed ? ChartThemeKind.Dark : _host.Theme.Kind;

    public ChartFilterLimits BaseFilterLimits => _disposed ? ChartFilterLimits.None : _filters.Limits;

    public IReadOnlyList<DepthShade> DepthShades
    {
        get
        {
            if (_disposed || !HasDepths()) return [];
            var theme = _host.Theme;
            var of = (theme.Version, _filters.Filter, _filters.Limits);
            if (_shades is null || _shadesOf != of)
            {
                var palette = S57Style.Chart.PaletteOf(theme.Kind);
                bool night = theme.IsNight;
                DepthShade Shade(DepthShadeKind kind, S57Color color, double? fromM = null)
                {
                    var seen = _filters.OnBaseChart(palette[(byte)color], night);
                    return new(kind, fromM, $"#{seen.R:x2}{seen.G:x2}{seen.B:x2}");
                }
                _shades =
                [
                    Shade(DepthShadeKind.Dries, S57Color.Drying),
                    Shade(DepthShadeKind.Depth, S57Color.VeryShallow, 0),
                    Shade(DepthShadeKind.Depth, S57Color.Shallow, S57Style.ShallowFromM),
                    Shade(DepthShadeKind.Depth, S57Color.Medium, S57Style.MediumFromM),
                    Shade(DepthShadeKind.Depth, S57Color.Deep, S57Style.DeepFromM),
                    Shade(DepthShadeKind.Unsurveyed, S57Color.Unsurveyed),
                ];
                _shadesOf = of;
            }
            return _shades;
        }
    }

    /// <summary>The <see cref="FramePhase.Layers"/> stage: night mode, the
    /// removals that no add took back, and the stalled replacements.</summary>
    public void Run(double t)
    {
        _ranAtMs = t;
        _filters.FollowTheme();
        if (_removals > 0)
        {
            for (int i = _charts.Count - 1; i >= 0; i--)
                if (MayGo(_charts[i])) RemoveNow(_charts[i]);
            Restack();
        }
        if (_swapsPending) CheckSwaps();
        var sign = _retry.Take();
        if (sign != RetrySign.None) RetryStalled(sign, t);
    }

    private void RetryStalled(RetrySign sign, double t)
    {
        bool waiting = false;
        foreach (var chart in _charts)
        {
            if (chart.Stalled is not { } want || chart.Removing) continue;
            if (!chart.Stall.MayAsk(sign, t) || _host.Tiles.IsOffline(want.Url)) waiting = true;
            else Stage(chart, want);
        }
        _retry.Waiting = waiting;
    }

    /// <summary>The next frame, for a chart whose successor came to cover the
    /// view in this one: nothing else may ask for it.</summary>
    double? IWakeSource.NextWakeMs
    {
        get
        {
            if (_removals == 0) return null;
            foreach (var chart in _charts)
                if (MayGo(chart)) return _ranAtMs + 1;
            return null;
        }
    }

    // Its successor covers the view, or there is none, or that one leaves too.
    private bool MayGo(Chart chart) => chart.Removing
        && (SuccessorOf(chart) is not { } next || _host.Tiles.CoversView(next.Batch));

    // The chart that takes the place of a leaving one; null without one, or
    // when that one leaves too.
    private Chart? SuccessorOf(Chart chart) =>
        chart.CoveredBy is { } id && _byId.TryGetValue(id, out var next) && !next.Removing ? next : null;

    private void CheckSwaps()
    {
        var tiles = _host.Tiles;
        bool pending = false;
        foreach (var chart in _charts)
        {
            if (!chart.Staged) continue;
            var state = tiles.SettleSwap(chart.Batch);
            if (state == SwapState.Pending)
            {
                pending = true;
                continue;
            }
            if (state == SwapState.Done)
            {
                chart.Staged = false;
                chart.Drawn = chart.Descriptor;
                continue;
            }
            chart.Staged = false;
            // The drawn edition stays, and so does its credit.
            chart.Stalled = chart.Descriptor;
            _retry.Waiting = true;
            string url = chart.Descriptor.Url;
            bool logged = chart.Stall.Url == url;
            chart.Stall = chart.Stall.Stalled(url, _ranAtMs);
            SetDescriptor(chart, chart.Drawn);
            if (!logged) _logger.LogWarning("[chart] {Id}: the new edition's tiles did not load; the edition drawn stays", chart.Id);
        }
        _swapsPending = pending;
    }

    // The same slot: keep the layer, its place and z; stage what changed.
    // One that throws leaves the chart to the removal, which the caller
    // takes for done.
    private void Rebuild(Chart chart, Descriptor want)
    {
        Stage(chart, want);
        chart.Removing = false;
        _removals--;
    }

    private void Stage(Chart chart, Descriptor want)
    {
        var had = chart.Descriptor;
        if (had != want)
        {
            if (!had.TilesEqual(want)) StageTiles(chart, want);
            SetDescriptor(chart, want);
        }
        // What was asked for last is what counts; only now: a call that threw
        // leaves the stalled edition waiting.
        chart.Stalled = null;
    }

    private void StageTiles(Chart chart, Descriptor want)
    {
        // One edition staged at most: what the layer draws is then always
        // the edition before it.
        if (chart.Staged)
        {
            _host.Tiles.CancelReplacement(chart.Batch);
            chart.Staged = false;
        }
        if (chart.Drawn.TilesEqual(want)) return;
        _host.Tiles.ReplaceUrl(chart.Batch, want.Url, _host.Bridge.Now(), SourceOf(want));
        chart.Staged = true;
        _swapsPending = true;
    }

    private static ChartTileSource SourceOf(Descriptor want) => want.Style is { } style
        ? VectorTiles.SourceOf(style, want.MinZoom, want.MaxZoom, want.Bounds)
        : new ChartTileSource(want.MinZoom, want.MaxZoom, want.Upscale, want.Bounds);

    // The descriptor asked for, and its credit on the attribution line.
    private void SetDescriptor(Chart chart, Descriptor next)
    {
        var had = chart.Descriptor;
        chart.Descriptor = next;
        _attribution.Replace(had.Attribution, next.Attribution);
    }

    private void RemoveNow(Chart chart)
    {
        if (chart.Removing) _removals--;
        _charts.Remove(chart);
        _byId.Remove(chart.Id);
        try { _host.Tiles.Remove(chart.Batch); }
        finally
        {
            try { _attribution.Remove(chart.Descriptor.Attribution); }
            finally { DepthsChanged(); }
        }
    }

    // What follows from the charts having changed: the credit of the depths,
    // the casing of the lines, the shades they are drawn in, and how far the chart filter may go.
    private void DepthsChanged()
    {
        bool depths = HasDepths(), palettes = HasPalettes();
        _depthCredit.Set(depths);
        _host.Theme.SetRaster(HasRaster());
        _filters.SetContent(depths, palettes);
        if (depths == _hasDepths && palettes == _hasPalettes) return;
        (_hasDepths, _hasPalettes) = (depths, palettes);
        DepthShadesChanged?.Invoke();
    }

    // Whether a base chart is one of images, which can be pale under a dark
    // theme. An overlay is see-through: what is under it decides.
    private bool HasRaster()
    {
        foreach (var chart in _charts)
            if (chart.Descriptor is { Style: null, Overlay: false }) return true;
        return false;
    }

    // Whether a base chart is drawn in the look's colours.
    private bool HasPalettes()
    {
        foreach (var chart in _charts)
            if (chart.Descriptor is { Style: not null, Overlay: false }) return true;
        return false;
    }

    // Whether a chart with depths is held.
    private bool HasDepths()
    {
        foreach (var chart in _charts)
            if (chart.Descriptor.Style?.HasMarks == true) return true;
        return false;
    }

    // ChartStack over the held charts, in add order, but for one another
    // takes the place of, which goes right below that one.
    private void Restack()
    {
        if (_stack.Length < _charts.Count)
        {
            _stack = new (int?, bool)[Math.Max(_charts.Count, _stack.Length * 2)];
            _opacities = new double[_stack.Length];
        }
        int n = 0;
        foreach (var chart in _charts)
            if (!chart.IsReplaced) _stack[n++] = (chart.Z, chart.Descriptor.Overlay);
        if (n == 0) return;
        ChartStack.Opacities(_stack.AsSpan(0, n), _opacities);
        n = 0;
        foreach (var chart in _charts)
            if (!chart.IsReplaced) Place(chart, Chart.OrderAt(chart.Z), _opacities[n++]);
        foreach (var chart in _charts)
            if (chart.IsReplaced && SuccessorOf(chart) is { } next) Place(chart, next.Order - 1, next.Opacity);
    }

    // Only what changed rewrites the layer.
    private void Place(Chart chart, int order, double opacity)
    {
        if (chart.Order != order)
        {
            _host.Tiles.SetOrder(chart.Batch, order);
            chart.Order = order;
        }
        if (chart.Opacity == opacity) return;
        // First: a call that throws may have set the layer's.
        chart.Opacity = opacity;
        _host.Tiles.SetOpacity(chart.Batch, opacity);
    }

    /// <summary>A chart resource's <c>[west, south, east, north]</c>; null
    /// (the whole world) for anything else. <see cref="ChartTileSource"/>
    /// ignores bounds that are not on the globe.</summary>
    internal static GeoBounds? BoundsOf(double[]? b) => b is [var w, var s, var e, var n] ? new GeoBounds(s, w, n, e) : null;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.RemoveStage(FramePhase.Layers, this);
        _host.RemoveWakeSource(this);
        _retry.Dispose();
        for (int i = _charts.Count - 1; i >= 0; i--) RemoveNow(_charts[i]);
    }

    private readonly record struct Descriptor(string Url, int MinZoom, int MaxZoom, int Upscale, GeoBounds? Bounds,
        string Attribution, bool Overlay, VectorChartStyle? Style)
    {
        public bool TilesEqual(Descriptor o) => string.Equals(Url, o.Url, StringComparison.Ordinal) && MinZoom == o.MinZoom
            && MaxZoom == o.MaxZoom && Upscale == o.Upscale && Bounds == o.Bounds;
    }

    private sealed class Chart(string id, Descriptor descriptor)
    {
        public string Id { get; } = id;
        // What the controller last asked for, and what the layer draws: they
        // differ while a new edition is staged.
        public Descriptor Descriptor { get; set; } = descriptor;
        public Descriptor Drawn { get; set; } = descriptor;
        public bool Staged { get; set; }
        // A stalled edition, to stage again.
        public Descriptor? Stalled { get; set; }
        public StalledAddress Stall { get; set; }
        public BatchHandle Batch { get; set; }
        public int Z { get; set; } = ChartStack.DefaultZIndex;
        // The layer's paint order.
        public int Order { get; set; } = OrderAt(ChartStack.DefaultZIndex);
        public double Opacity { get; set; } = 1;
        public bool Removing { get; set; }
        // The chart that takes this one's place while it leaves; null for none.
        public string? CoveredBy { get; set; }
        public bool IsReplaced => Removing && CoveredBy is not null;

        // Leaves room below each z for the chart that one takes the place of.
        public static int OrderAt(int z) => 2 * z + 1;
    }
}
