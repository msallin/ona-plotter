using System.Runtime.InteropServices;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Engine.Render;

/// <summary>What <see cref="TileLayers.SettleSwap"/> found.</summary>
public enum SwapState
{
    /// <summary>Nothing staged: any replacement took over.</summary>
    Done,
    /// <summary>Still loading.</summary>
    Pending,
    /// <summary>It stalled and is cancelled.</summary>
    Cancelled,
}

/// <summary>
/// The tile layers in the scene (base maps, charts, rain radar): one
/// <see cref="MapFrame"/> chart and one <see cref="BatchKind.TexturedQuads"/>
/// batch each. A vector layer is one too, but its batch is only its key: its
/// tiles have batches of their own (<see cref="VectorTiles"/>). This is the one place that handles the frame's source
/// events: it builds a layer's batch on <see cref="OnDrawChanged"/>,
/// re-keys the layer on <see cref="OnSourceSwapped"/> (same chart, new
/// handle, same batch) and drops it on <see cref="OnSourceRemoved"/>.
///
/// <para><b>Batch.</b> One quad per draw tile, written highest zoom first:
/// the batch draws with single coverage, so loaded children cover their
/// pending parent's borrowed ancestor and the ancestor fills only the gaps.
/// Every pixel then takes one tile, so the layer's opacity (the records'
/// tint alpha) is exactly a layer opacity, never a per-tile one doubling
/// up where an ancestor shows under its children. Positions are relative
/// to the corner of the finest draw tile, which makes every tile edge an
/// exact dyadic fraction in float32: two neighbours compute bit-identical
/// edge vertices and the GPU leaves no seam between them.</para>
///
/// <para><b>Rings and the active chart.</b> Rings follow
/// <see cref="TileBudget.RingsFor"/> on <see cref="MarkRingsStale"/>
/// (settle, resize), a layer list change and a downshift; the active
/// chart is the top base chart, re-picked on a list change.</para>
/// </summary>
public sealed class TileLayers
{
    private readonly MapFrame _frame;
    private readonly SceneBuffers _scene;
    private readonly MapCamera _camera;
    private readonly TileBudget _budget;
    private readonly Action _requestFrame;
    private readonly VectorTiles _vectors;
    private readonly List<TileLayer> _layers = [];
    private float[] _records = NewRecords();
    private int _lastSource;
    private bool _ringsStale;
    private bool _activeStale;

    /// <param name="vectors">Draws the vector layers.</param>
    /// <param name="requestFrame">Asks the host for a frame; every mutator
    /// calls it, so a facade cannot forget to.</param>
    public TileLayers(MapFrame frame, SceneBuffers scene, MapCamera camera, TileBudget budget, VectorTiles vectors, Action requestFrame)
    {
        _vectors = vectors ?? throw new ArgumentNullException(nameof(vectors));
        _requestFrame = requestFrame ?? throw new ArgumentNullException(nameof(requestFrame));
        _frame = frame ?? throw new ArgumentNullException(nameof(frame));
        _scene = scene ?? throw new ArgumentNullException(nameof(scene));
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _budget = budget ?? throw new ArgumentNullException(nameof(budget));
    }

    public int Count => _layers.Count;

    /// <summary>The layers, in the order they were added.</summary>
    internal ReadOnlySpan<TileLayer> Layers => CollectionsMarshal.AsSpan(_layers);

    /// <summary>Another number whenever a vector layer or a base chart may draw
    /// other tiles, or lie elsewhere in the stack.</summary>
    internal long BaseVersion { get; private set; }

    /// <summary>Another number whenever what is seen of an electronic chart may
    /// be another: with its own tiles, with those of a base chart above it, and
    /// with the stack. Not with the tiles of the map below.</summary>
    internal long MarksVersion { get; private set; }

    // What is drawn over a vector layer changed after the layers' turn of this
    // frame: they get another.
    private void BaseChanged(bool bearsOnMarks)
    {
        BaseVersion++;
        if (bearsOnMarks) MarksVersion++;
        if (HasVector) _requestFrame();
    }

    // Whether the tiles of a layer are an electronic chart's or may cover one's
    // (IsCovered).
    private bool BearsOnMarks(TileLayer layer)
    {
        if (layer.IsElectronic) return true;
        foreach (var other in _layers)
            if (other.IsElectronic && other.Order < layer.Order) return true;
        return false;
    }

    /// <summary>Whether a base chart above <paramref name="layer"/>, of images
    /// or of vector tiles, draws a tile at <paramref name="point"/>. The chart's
    /// bounds do not tell: where it has no tiles the layer below shows, and so it
    /// does in the gaps of an electronic chart's tiles. A tile standing in for
    /// others while they load counts, so a hole in the chart is known as one only
    /// once its tiles are in.</summary>
    /// <param name="byOpaque">Only a chart that lets nothing through
    /// counts.</param>
    internal bool IsCovered(TileLayer layer, WorldPoint point, bool byOpaque = false) => CoveredTo(layer, point, byOpaque) > point.Y;

    /// <summary>How far south of <paramref name="point"/> one of the charts of
    /// <see cref="IsCovered"/> surely goes on, as a world Y: at least to the end of
    /// a tile or to a gap in it. The point's own for one that is not
    /// covered.</summary>
    internal double CoveredTo(TileLayer layer, WorldPoint point, bool byOpaque)
    {
        foreach (var other in _layers)
        {
            if (other.Slot != SceneSlot.BaseCharts || other.Order <= layer.Order) continue;
            if (byOpaque && other.Opacity < 1 && other.Style is not { MayFade: false }) continue;
            if (DrawnTo(other, point) is var to && to > point.Y) return to;
        }
        return point.Y;
    }

    /// <summary><see cref="CoveredTo"/> for what <paramref name="layer"/> itself
    /// draws.</summary>
    internal double DrawnTo(TileLayer layer, WorldPoint point)
    {
        double x = point.X - Math.Floor(point.X);
        foreach (var place in layer.Tiles.Selection.Draw)
        {
            int n = place.Id.Dimension;
            double inX = x * n - place.Id.X, inY = point.Y * n - place.Id.Y;
            if (inX is < 0 or >= 1 || inY is < 0 or >= 1) continue;
            if (_vectors.FeaturesOf(new TileKey(layer.Tiles.Source, place.Id)).AreaTo(inX, inY) is var end && end > inY) return (place.Id.Y + end) / n;
        }
        return point.Y;
    }

    /// <summary>Whether any layer is a vector one.</summary>
    internal bool HasVector { get; private set; }

    /// <summary>
    /// Adds a tile layer and returns its batch, the key the layer keeps
    /// across source swaps.
    /// </summary>
    /// <param name="slot">A tile slot (<see cref="SceneBuffers.IsTileSlot"/>).</param>
    /// <param name="order">Paint order within the slot, lower first.</param>
    /// <param name="opacity">Layer opacity, 0..1.</param>
    /// <param name="policy">When its replacements may take over
    /// (<see cref="SwapPolicy.Coverage"/> for charts,
    /// <see cref="SwapPolicy.Freshness"/> for rain radar frames).</param>
    public BatchHandle Add(string urlTemplate, double minZoom, double maxNativeZoom, int upscaleLevels, GeoBounds? bounds,
        SceneSlot slot, int order, double opacity, int tileSizePx = ChartTileSource.StandardTileSizePx,
        SwapPolicy policy = SwapPolicy.Coverage) =>
        Add(urlTemplate, new ChartTileSource(minZoom, maxNativeZoom, upscaleLevels, bounds, tileSizePx), slot, order, opacity, policy: policy);

    /// <summary><see cref="Add(string, double, double, int, GeoBounds?, SceneSlot, int, double, int, SwapPolicy)"/>
    /// for a pyramid of any kind.</summary>
    /// <param name="style">What the tiles of a vector layer are drawn in; its
    /// pyramid is of <see cref="VectorTiles.SourceOf"/>. Null for
    /// images.</param>
    public BatchHandle Add(string urlTemplate, ChartTileSource source, SceneSlot slot, int order, double opacity,
        VectorChartStyle? style = null, SwapPolicy policy = SwapPolicy.Coverage)
    {
        ArgumentNullException.ThrowIfNull(urlTemplate);
        if (!SceneBuffers.IsTileSlot(slot)) throw new ArgumentOutOfRangeException(nameof(slot), slot, "not a tile slot");
        // First, as it may throw: a caller without the batch could never
        // remove the layer.
        _requestFrame();
        int handle = ++_lastSource;
        var tiles = _frame.AddChart(handle, source, rings: 0, urlTemplate, policy, style is null ? TileSourceKind.Texture : TileSourceKind.Bytes);
        var batch = _scene.Create(slot, BatchKind.TexturedQuads);
        _layers.Add(new TileLayer
        {
            Batch = batch, Source = handle, Slot = slot, Order = order,
            Opacity = opacity, Tint = Rgba.White.WithOpacity(opacity), Tiles = tiles, Style = style,
        });
        HasVector |= style is not null;
        _ringsStale = true;
        _activeStale = true;
        return batch;
    }

    /// <summary>Removes a layer; its batch goes with the frame's
    /// <see cref="IMapFrameSink.SourceRemoved"/> in the same call.</summary>
    public bool Remove(BatchHandle batch)
    {
        var layer = Find(batch);
        if (layer is null) return false;
        _frame.RemoveChart(layer.Source);
        _requestFrame();
        return true;
    }

    /// <summary>Points a layer at new tile URLs (a forecast step, a
    /// republished chart): the frame stages the new source behind the drawn
    /// one and swaps when it is complete (contract §8.4). With
    /// <paramref name="chart"/> the new source also takes new metadata (a
    /// new edition's zooms or bounds); without, it keeps the drawn one's.</summary>
    public bool ReplaceUrl(BatchHandle batch, string urlTemplate, double nowMs, ChartTileSource? chart = null)
    {
        var layer = Find(batch);
        if (layer is null) return false;
        // First, as it may throw: the caller then takes nothing for staged.
        _requestFrame();
        _frame.ReplaceSource(layer.Source, ++_lastSource, urlTemplate, nowMs, chart);
        return true;
    }

    /// <summary>The layer with this batch, or null.</summary>
    public TileLayer? Find(BatchHandle batch)
    {
        foreach (var layer in _layers)
            if (layer.Batch == batch) return layer;
        return null;
    }

    /// <summary>The layer a source is drawn in, or will be once it takes over;
    /// null for none.</summary>
    internal TileLayer? OfSource(int source)
    {
        foreach (var layer in _layers)
            if (layer.Source == source || layer.Tiles.ReplacedBy?.Source == source) return layer;
        return null;
    }

    /// <summary>The page's theme changed, whose colours the vector layers
    /// have.</summary>
    internal void OnThemeChanged()
    {
        foreach (var layer in _layers)
            if (layer.IsVector) _vectors.Draw(layer);
    }

    /// <summary>The drawn source handle of a layer, or null.</summary>
    internal int? SourceOf(BatchHandle batch) => Find(batch)?.Source;

    /// <summary>Changes a layer's opacity; its batch is rewritten now.</summary>
    public bool SetOpacity(BatchHandle batch, double opacity)
    {
        var layer = Find(batch);
        if (layer is null) return false;
        layer.Opacity = opacity;
        layer.Tint = Rgba.White.WithOpacity(opacity);
        Redraw(layer, bearsOnMarks: true);
        _requestFrame();
        return true;
    }

    /// <summary>Changes a layer's paint order within its slot; its batch is
    /// rewritten now and the active chart re-picked.</summary>
    public bool SetOrder(BatchHandle batch, int order)
    {
        var layer = Find(batch);
        if (layer is null) return false;
        layer.Order = order;
        _activeStale = true;
        // Also when it went below: it covers the chart no more.
        Redraw(layer, bearsOnMarks: true);
        _requestFrame();
        return true;
    }

    /// <summary>Drops a layer's staged and queued replacements
    /// (<see cref="MapFrame.CancelReplacement"/>); false with none.</summary>
    public bool CancelReplacement(BatchHandle batch)
    {
        if (Find(batch) is not { } layer || !_frame.CancelReplacement(layer.Source)) return false;
        _requestFrame();
        return true;
    }

    /// <summary>Whether a replacement of the layer is loading behind it.</summary>
    public bool IsSwapPending(BatchHandle batch) => Find(batch)?.Tiles.ReplacedBy is not null;

    /// <summary><see cref="MapFrame.IsSwapStalled"/> for the layer.</summary>
    public bool IsSwapStalled(BatchHandle batch) => Find(batch) is { } layer && _frame.IsSwapStalled(layer.Source);

    /// <summary>What became of the layer's staged replacement. A stalled one
    /// is cancelled here, so the drawn chart stays; the caller says so and
    /// stages it again when there is a sign that it may load
    /// (<see cref="StalledSwapRetry"/>).</summary>
    public SwapState SettleSwap(BatchHandle batch)
    {
        if (!IsSwapPending(batch)) return SwapState.Done;
        if (!IsSwapStalled(batch)) return SwapState.Pending;
        CancelReplacement(batch);
        return SwapState.Cancelled;
    }

    /// <summary>Whether the link to these tiles' origin is down, so that
    /// staging them now would only stall (contract §8.4).</summary>
    public bool IsOffline(string urlTemplate) => _frame.IsOriginOffline(urlTemplate);

    /// <summary>The share of the layer's staged replacement that is loaded
    /// (progress for a rain radar step), or of the drawn chart when nothing is
    /// staged; null for an unknown layer.</summary>
    public double? CoverageOf(BatchHandle batch)
    {
        var layer = Find(batch);
        if (layer is null) return null;
        return _frame.CoverageOf(layer.Tiles.ReplacedBy?.Source ?? layer.Source);
    }

    /// <summary><see cref="MapFrame.CoversView"/> for the layer.</summary>
    public bool CoversView(BatchHandle batch) => Find(batch) is { } layer && _frame.CoversView(layer.Source);

    /// <summary>Recompute every layer's rings at the next
    /// <see cref="Update"/> (the camera settled, the viewport resized).</summary>
    public void MarkRingsStale() => _ringsStale = true;

    /// <summary>Applies pending ring and active-chart changes. Per frame,
    /// before <see cref="MapFrame.Tick"/>; with nothing pending it only
    /// checks each layer for a downshift.</summary>
    public void Update()
    {
        foreach (var layer in _layers)
            if (!ReferenceEquals(layer.RingsFor, layer.Tiles.Chart)) _ringsStale = true;
        if (_ringsStale)
        {
            _ringsStale = false;
            int count = Math.Max(1, _layers.Count);
            foreach (var layer in _layers)
            {
                layer.RingsFor = layer.Tiles.Chart;
                layer.Tiles.Rings = _budget.RingsFor(count, _camera, layer.Tiles.Chart);
            }
        }
        if (_activeStale)
        {
            _activeStale = false;
            TileLayer? top = null;
            foreach (var layer in _layers)
                if (layer.Slot == SceneSlot.BaseCharts && (top is null || layer.Order >= top.Order)) top = layer;
            _frame.SetActiveChart(top?.Source);
        }
    }

    /// <summary><see cref="IMapFrameSink.DrawChanged"/>: rebuild the layer's
    /// batch. A layer with nothing to draw for now (no tile of the view
    /// loaded yet, out of its zoom range) keeps its batch, empty: a zoom
    /// past the loaded tiles and back would otherwise remove and re-add it
    /// (a new scene entry, handle and GPU buffer each time). Only a layer
    /// that never drew has none.</summary>
    public void OnDrawChanged(ChartTiles chart)
    {
        var layer = BySource(chart.Source);
        if (layer is null) return;
        layer.Tiles = chart;
        Redraw(layer, BearsOnMarks(layer));
    }

    private void Redraw(TileLayer layer, bool bearsOnMarks)
    {
        if (layer.IsVector || layer.Slot == SceneSlot.BaseCharts) BaseChanged(bearsOnMarks);
        if (layer.IsVector)
        {
            _vectors.Draw(layer);
            return;
        }
        var draw = layer.Tiles.Selection.Draw;
        if (draw.Length == 0)
        {
            SetEmpty(layer);
            return;
        }
        int need = draw.Length * QuadRecord.Floats;
        if (_records.Length < need) _records = new float[Math.Max(need, _records.Length * 2)];
        // The finest tile's corner: every other draw tile's edges are whole
        // multiples of its size from there.
        var originTile = draw[^1];
        var origin = originTile.Origin;
        int n = 0;
        for (int i = draw.Length - 1; i >= 0; i--)
        {
            var t = draw[i];
            if (!_frame.TryGetTextureId(new TileKey(layer.Tiles.Source, t.Id), out int texture)) continue;
            var o = t.Origin;
            QuadRecord.WriteTile(_records.AsSpan(n * QuadRecord.Floats), texture,
                (float)(o.X - origin.X), (float)(o.Y - origin.Y), (float)t.Size, layer.Tint);
            n++;
        }
        if (n == 0) SetEmpty(layer);
        else _scene.Set(layer.Batch, origin, _records.AsSpan(0, n * QuadRecord.Floats), ChartOrder.Of(layer.Order));
    }

    private void SetEmpty(TileLayer layer)
    {
        if (_scene.Contains(layer.Batch)) _scene.Set(layer.Batch, default, [], ChartOrder.Of(layer.Order));
    }

    /// <summary><see cref="IMapFrameSink.SourceSwapped"/>: the layer and its
    /// batch stay; only the handle changes.</summary>
    public void OnSourceSwapped(int old, int next)
    {
        var layer = BySource(old);
        if (layer is null) return;
        layer.Source = next;
        // Indexed: a foreach over the IReadOnlyList would box its enumerator.
        var charts = _frame.Charts;
        for (int i = 0; i < charts.Count; i++)
            if (charts[i].Source == next) layer.Tiles = charts[i];
    }

    /// <summary><see cref="IMapFrameSink.SourceRemoved"/>: a real removal
    /// of a drawn layer drops it and its batch; a staged or queued source
    /// that never drew has no layer of its own.</summary>
    public void OnSourceRemoved(int source)
    {
        var layer = BySource(source);
        if (layer is null) return;
        _layers.Remove(layer);
        _scene.Destroy(layer.Batch);
        BaseChanged(bearsOnMarks: true);
        if (_layers.Count == 0) _records = NewRecords();
        HasVector = false;
        bool isStyleUsed = false;
        foreach (var other in _layers)
        {
            HasVector |= other.IsVector;
            isStyleUsed |= other.Style == layer.Style;
        }
        if (layer.Style is { } style && !isStyleUsed) _vectors.ReleaseDecoder(style);
        _ringsStale = true;
        _activeStale = true;
    }

    // Room for a screen's usual tiles; it grows for more and is let go
    // with the last layer.
    private static float[] NewRecords() => new float[64 * QuadRecord.Floats];

    private TileLayer? BySource(int source)
    {
        foreach (var layer in _layers)
            if (layer.Source == source) return layer;
        return null;
    }
}

/// <summary>
/// A tile layer as <see cref="TileLayers"/> keeps it, read-only to
/// everyone else: its batch (the key that survives source swaps), the
/// drawn source handle, its slot,
/// paint order and opacity, and the drawn chart.
/// </summary>
public sealed class TileLayer
{
    internal TileLayer() { }

    // The chart metadata the rings were last computed for (a downshift
    // replaces it).
    internal ChartTileSource? RingsFor;

    // The tile zoom a vector layer's rings were last priced at
    // (VectorTiles).
    internal int? RingsPricedAtZoom;

    // The colours of the style last faded to this opacity (VectorTiles).
    internal (StylePalette Of, double Opacity, StylePalette Palette)? Faded;

    public BatchHandle Batch { get; internal set; }

    /// <summary>What its tiles are drawn in, where they are data; null for
    /// images.</summary>
    public VectorChartStyle? Style { get; internal init; }

    /// <summary>Its tiles are data, drawn by <see cref="VectorTiles"/>;
    /// <see cref="Batch"/> then only names the layer.</summary>
    public bool IsVector => Style is not null;

    /// <summary>It has marks, or tells where it is enlarged.</summary>
    internal bool IsElectronic => Style is { } style && (style.HasMarks || style.EnlargedLine is not null);

    /// <summary>The drawn source handle; changes on a swap.</summary>
    public int Source { get; internal set; }

    public SceneSlot Slot { get; internal set; }

    /// <summary>Paint order within the slot, lower first.</summary>
    public int Order { get; internal set; }

    /// <summary>Layer opacity, 0..1.</summary>
    public double Opacity { get; internal set; }

    /// <summary>The records' tint: white at <see cref="Opacity"/>.</summary>
    public Rgba Tint { get; internal set; }

    /// <summary>The drawn chart's tiles (replaced on a swap).</summary>
    public ChartTiles Tiles { get; internal set; } = null!;
}
