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
/// <item><b>Vector charts.</b> A chart with a vector style (the reference map,
/// <see cref="OsmBaseStyle"/>) is a layer like the others whose tiles are drawn
/// by <see cref="VectorTiles"/>. A style Ona does not have draws
/// nothing.</item>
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
/// descriptor keeps its tiles (an engine reset's remove-and-add fetches
/// nothing), new tile URLs or metadata stage the new edition behind the drawn
/// one (<see cref="TileLayers.ReplaceUrl"/>), which keeps drawing until the
/// new one covers it. At most one edition is staged: a newer one replaces it,
/// and asking for the drawn one again drops it, so what is drawn is always
/// known. The layer keeps its place and z: the engine paints ties in batch
/// order, so moving it in the ramp alone would ramp it as the top chart while
/// it paints below; the controller pushes the order after every rebuild,
/// which settles both. A rebuild into the other slot (base to overlay) is a
/// removal and an add. A staged edition that stalls (past its deadline,
/// nothing left to load; the host runs a frame for it) is cancelled with a
/// warning and the drawn edition, and its credit, stay. An add of an id that
/// is drawn, with no removal before it, is ignored.</item>
/// <item><b>Filter and night.</b> The chart filter (the CSS string
/// <see cref="ChartFilter.Format"/> builds, read back with
/// <see cref="ChartFilter.TryParse"/>) and night mode are slot colour
/// chains (<see cref="SlotColorFilters"/>); a string that does not parse is
/// no filter, as a browser drops a filter it cannot read, with one
/// warning.</item>
/// <item><b>Attribution.</b> Each chart's credit is on the map's
/// attribution line while the chart is (<see cref="MapAttribution"/>).</item>
/// </list>
/// <para><b>Resets.</b> The layers are the engine's state: a lost and
/// restored context re-requests every chart's tiles and re-uploads every
/// batch (<see cref="MapFrame.Invalidate"/>, contract §9), and the slot
/// chains are the renderer's, so nothing is pushed again; the controller's
/// <c>ResetAsync</c> re-adds every chart, which keeps each layer drawn.</para>
/// <para><b>Costs.</b> The calls run when the helm or the chart list
/// changes something; the frame stage costs two checks when nothing is
/// pending and allocates nothing. Not thread safe; the page's calls and
/// the frame share the one WASM thread.</para>
/// </summary>
public sealed class GlChartLayers : IChartLayers, IFrameStage, IDisposable
{
    private readonly GlEngineHost _host;
    private readonly MapAttribution _attribution;
    private readonly ILogger _logger;
    private readonly SlotColorFilters _filters;
    private readonly List<Chart> _charts = [];
    private readonly Dictionary<string, Chart> _byId = new(StringComparer.Ordinal);
    private (int? ZIndex, bool Overlay)[] _stack = new (int?, bool)[8];
    private double[] _opacities = new double[8];
    private int _removals;
    private bool _swapsPending;
    private LogGate _badFilter = LogGate.UntilRecovered();
    private bool _disposed;

    /// <param name="host">The chart's engine.</param>
    /// <param name="attribution">The map's attribution line, shared with the
    /// weather layer.</param>
    /// <param name="logger">The page's logger.</param>
    public GlChartLayers(GlEngineHost host, MapAttribution attribution, ILogger logger)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _attribution = attribution ?? throw new ArgumentNullException(nameof(attribution));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _filters = new SlotColorFilters(host, nightWash: true);
        host.AddStage(FramePhase.Layers, this);
    }

    /// <summary>The batch of a drawn chart, or none (tests).</summary>
    internal BatchHandle BatchOf(string id) => _byId.TryGetValue(id, out var c) ? c.Batch : BatchHandle.None;

    /// <summary>Charts held, a pending removal included (tests).</summary>
    internal int Count => _charts.Count;

    /// <summary>Adds chart <paramref name="id"/> (see the class remarks:
    /// an add after a removal of the same id in the same run keeps the
    /// layer). <paramref name="bounds"/> is <c>[west, south, east, north]</c>
    /// or null; <paramref name="opacity"/> is only the descriptor's start,
    /// which the stack ramp replaces at once.</summary>
    public Task AddChartLayerAsync(string id, string tileUrl, int minZoom, int maxZoom, double opacity, double[]? bounds,
        int upscaleLevels, string attribution, bool overlay, string? vectorStyle = null)
    {
        if (_disposed || string.IsNullOrEmpty(id) || string.IsNullOrEmpty(tileUrl)) return Task.CompletedTask;
        if (vectorStyle is not (null or OsmBaseStyle.Id))
        {
            _logger.LogWarning("[chart] {Id} is not drawn: there is no vector style {Style}", id, vectorStyle);
            return Task.CompletedTask;
        }
        bool vector = vectorStyle is not null;
        var want = new Descriptor(tileUrl, minZoom, maxZoom, vector ? VectorTiles.OverzoomLevels : Math.Max(0, upscaleLevels),
            BoundsOf(bounds), attribution ?? "", overlay, vector);
        if (_byId.TryGetValue(id, out var held))
        {
            if (!held.Removing) return Task.CompletedTask;
            if (held.Descriptor.Overlay == overlay && held.Descriptor.Vector == vector)
            {
                Rebuild(held, want);
                return Task.CompletedTask;
            }
            RemoveNow(held);
        }
        var chart = new Chart(id, want);
        var slot = overlay ? SceneSlot.ChartOverlays : SceneSlot.BaseCharts;
        chart.Batch = _host.Tiles.Add(tileUrl, SourceOf(want), slot, chart.Z, chart.Opacity,
            vector ? TileSourceKind.Bytes : TileSourceKind.Texture);
        _charts.Add(chart);
        _byId.Add(id, chart);
        _attribution.Add(want.Attribution);
        Restack();
        return Task.CompletedTask;
    }

    /// <summary>Removes chart <paramref name="id"/> in the next frame,
    /// unless an add of it comes first.</summary>
    public Task RemoveChartLayerAsync(string id)
    {
        if (_disposed || id is null || !_byId.TryGetValue(id, out var chart) || chart.Removing) return Task.CompletedTask;
        chart.Removing = true;
        _removals++;
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    /// <summary>The draw order, bottom to top: each drawn id gets z
    /// 50 + its index; ids not drawn are skipped, and charts not named
    /// keep theirs.</summary>
    public Task SetChartLayerOrderAsync(string[] orderedIds)
    {
        if (_disposed || orderedIds is null) return Task.CompletedTask;
        for (int i = 0; i < orderedIds.Length; i++)
        {
            if (orderedIds[i] is not { } id || !_byId.TryGetValue(id, out var chart)) continue;
            int z = ChartStack.DefaultZIndex + i;
            if (chart.Z == z) continue;
            chart.Z = z;
            _host.Tiles.SetOrder(chart.Batch, z);
        }
        Restack();
        return Task.CompletedTask;
    }

    /// <summary>The chart filter, as <see cref="ChartFilter.Format"/> wrote
    /// it; empty is none.</summary>
    public Task SetChartFilterAsync(string cssFilter)
    {
        if (_disposed) return Task.CompletedTask;
        if (ChartFilter.TryParse(cssFilter, out int c, out int s, out int b)) _badFilter.Recover();
        else if (_badFilter.ShouldLog())
            _logger.LogWarning("[chart] the chart filter {Filter} is not one ChartFilter.Format writes; the charts are drawn unfiltered", cssFilter);
        _filters.SetFilter(c, s, b);
        return Task.CompletedTask;
    }

    /// <summary>The <see cref="FramePhase.Layers"/> stage: night mode, the
    /// removals that no add took back, and the stalled replacements.</summary>
    public void Run(double t)
    {
        _filters.FollowTheme();
        if (_removals > 0)
        {
            for (int i = _charts.Count - 1; i >= 0; i--)
                if (_charts[i].Removing) RemoveNow(_charts[i]);
            Restack();
        }
        if (_swapsPending) CheckSwaps();
    }

    private void CheckSwaps()
    {
        var tiles = _host.Tiles;
        bool pending = false;
        foreach (var chart in _charts)
        {
            if (!chart.Staged) continue;
            if (!tiles.IsSwapPending(chart.Batch))
            {
                chart.Staged = false;
                chart.Drawn = chart.Descriptor;
                continue;
            }
            if (!tiles.IsSwapStalled(chart.Batch))
            {
                pending = true;
                continue;
            }
            tiles.CancelReplacement(chart.Batch);
            chart.Staged = false;
            // The drawn edition stays, and so does its credit; the same
            // descriptor asked again stages it again.
            SetDescriptor(chart, chart.Drawn);
            _logger.LogWarning("[chart] {Id}: the new edition's tiles did not load; the edition drawn stays", chart.Id);
        }
        _swapsPending = pending;
    }

    // The same slot: keep the layer, its place and z; stage what changed.
    private void Rebuild(Chart chart, Descriptor want)
    {
        chart.Removing = false;
        _removals--;
        Stage(chart, want);
    }

    private void Stage(Chart chart, Descriptor want)
    {
        var had = chart.Descriptor;
        if (had == want) return;
        SetDescriptor(chart, want);
        if (had.TilesEqual(want)) return;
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

    private static ChartTileSource SourceOf(Descriptor want) => want.Vector
        ? VectorTiles.SourceOf(want.MinZoom, want.MaxZoom, want.Bounds)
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
        _host.Tiles.Remove(chart.Batch);
        _charts.Remove(chart);
        _byId.Remove(chart.Id);
        _attribution.Remove(chart.Descriptor.Attribution);
    }

    // ChartStack over the held charts, in add order; only an opacity that
    // changed rewrites its layer.
    private void Restack()
    {
        int n = _charts.Count;
        if (n == 0) return;
        if (_stack.Length < n)
        {
            _stack = new (int?, bool)[Math.Max(n, _stack.Length * 2)];
            _opacities = new double[_stack.Length];
        }
        for (int i = 0; i < n; i++) _stack[i] = (_charts[i].Z, _charts[i].Descriptor.Overlay);
        ChartStack.Opacities(_stack.AsSpan(0, n), _opacities);
        for (int i = 0; i < n; i++)
        {
            var chart = _charts[i];
            if (chart.Opacity == _opacities[i]) continue;
            chart.Opacity = _opacities[i];
            _host.Tiles.SetOpacity(chart.Batch, chart.Opacity);
        }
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
        for (int i = _charts.Count - 1; i >= 0; i--) RemoveNow(_charts[i]);
    }

    private readonly record struct Descriptor(string Url, int MinZoom, int MaxZoom, int Upscale, GeoBounds? Bounds,
        string Attribution, bool Overlay, bool Vector)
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
        public BatchHandle Batch { get; set; }
        public int Z { get; set; } = ChartStack.DefaultZIndex;
        public double Opacity { get; set; } = 1;
        public bool Removing { get; set; }
    }
}
