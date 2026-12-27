using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Render;

/// <summary>
/// The tiles of the vector layers (<see cref="TileLayer.IsVector"/>), from the
/// file to the picture: per frame it decodes for a while what waits in the
/// <see cref="VectorTileStore"/> (<see cref="Run"/>), hands each finished tile
/// to the scene and the <see cref="MapFrame"/>, and draws a layer's selection
/// (<see cref="Draw"/>). What a tile looks like is its layer's
/// <see cref="VectorChartStyle"/>. Pan, zoom and rotation move the camera alone.
///
/// <para><b>Time.</b> <see cref="StillBudgetMs"/> of a frame, or
/// <see cref="BusyBudgetMs"/> under a gesture or an animated move; a step runs
/// a little over. A tile stopped at a large polygon goes on in the first frame
/// the camera is still.</para>
///
/// <para><b>Memory.</b> A tile's records are in the scene and on the GPU; the
/// frame's budget counts both, but not the tile's names, marks or soundings, some
/// kilobytes. Its rings are planned with what the tiles in view take: tiles run
/// from kilobytes to megabytes. Until a view is complete that is <see cref="HeaviestTileBytes"/>, so no ring is asked for on a
/// guess.</para>
///
/// <para><b>Failures.</b> A tile that cannot be decoded, or whose decoding
/// throws, is logged and left out; the frame goes on.</para>
///
/// <para><b>A lost context.</b> The scene has the records and the store the
/// files not decoded yet, so <see cref="OnContextRestored"/> gives the frame
/// both back and nothing is fetched.</para>
/// </summary>
public sealed class VectorTiles
{
    public const double StillBudgetMs = 10;
    public const double BusyBudgetMs = 3;

    /// <summary>What the heaviest tiles known take, in both copies.</summary>
    public const long HeaviestTileBytes = 4_400_000;

    /// <summary>So many tiles in view missing within
    /// <see cref="MissingWindowMs"/> are a sign that the address is an old one
    /// (<see cref="AddressDoubted"/>).</summary>
    public const int MissingTiles = 5;
    public const double MissingWindowMs = 30_000;

    /// <summary>The least time between two such signs.</summary>
    public const double DoubtIntervalMs = 600_000;

    // The rings are planned anew when the tiles in view take this much more or
    // less than at the last plan.
    private const double PriceTolerance = 0.25;

    private readonly MapFrame _frame;
    private readonly SceneBuffers _scene;
    private readonly VectorTileStore _store;
    private readonly ChartTheme _theme;
    private readonly ILogger _logger;
    private readonly Action _requestFrame;
    private readonly TimeProvider _budgetClock;
    // One per style, made with its first tile: most maps need one or none.
    private readonly Dictionary<VectorChartStyle, VectorTileDecoder> _decoders = [];
    private readonly Dictionary<TileKey, VectorTileBatches> _tiles = [];
    private readonly List<TileKey> _held = [];
    private int _missing;
    private double _missingFromMs = double.NegativeInfinity;
    private double _doubtFromMs = double.NegativeInfinity;

    /// <param name="budgetClock">The tick source of the time budget (tests);
    /// the system clock when null.</param>
    public VectorTiles(MapFrame frame, SceneBuffers scene, VectorTileStore store, ChartTheme theme, ILogger logger,
        Action requestFrame, TimeProvider? budgetClock = null)
    {
        _frame = frame ?? throw new ArgumentNullException(nameof(frame));
        _scene = scene ?? throw new ArgumentNullException(nameof(scene));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _theme = theme ?? throw new ArgumentNullException(nameof(theme));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _requestFrame = requestFrame ?? throw new ArgumentNullException(nameof(requestFrame));
        _budgetClock = budgetClock ?? TimeProvider.System;
    }

    /// <summary>Tiles in view are missing at the server one after another: its
    /// data may have moved to another address.</summary>
    public event Action? AddressDoubted;

    /// <summary>The pyramid of a chart in this style, with data from
    /// <paramref name="minZoom"/> to <paramref name="maxZoom"/>, and drawn to
    /// the map's deepest zoom. Its edges stay crisp, drawn anew at every zoom,
    /// so this is not the helm's chart upscaling, which blurs. Tiles that may be
    /// stretched are not thinned (<see cref="BuilderOptions"/>), so their shapes
    /// are as exact as the data: those of the style's last zoom, and all of a
    /// chart whose coarser tiles stand in for missing ones, wherever that chart
    /// ends.</summary>
    public static ChartTileSource SourceOf(VectorChartStyle style, int minZoom, int maxZoom, GeoBounds? bounds) =>
        new(minZoom, maxZoom, ChartUpscale.MapMaxZoom + style.ZoomOffset - maxZoom, bounds, style.DisplayTilePx, style.ZoomOffset)
        {
            RingTileBytes = HeaviestTileBytes,
            Missing = style.Missing,
        };

    /// <summary>
    /// Decodes for this frame's share of time, before
    /// <see cref="MapFrame.Tick"/>, which then draws what is finished. While
    /// tiles wait it asks for the next frame. True when there was work or some
    /// is left: nothing has stalled then.
    /// </summary>
    public bool Run(TileLayers layers, double t, bool cameraBusy)
    {
        long start = _budgetClock.GetTimestamp();
        double budgetMs = cameraBusy ? BusyBudgetMs : StillBudgetMs;
        bool worked = false;
        while (layers.HasVector && _store.PickNext(cameraBusy) is { } entry)
        {
            worked = true;
            Work(entry, layers.OfSource(entry.Key.Source), t, cameraBusy);
            if (_budgetClock.GetElapsedTime(start).TotalMilliseconds >= budgetMs) break;
        }
        // A parked tile too: the first still frame may come without another
        // event.
        bool left = layers.HasVector && _store.PickNext(cameraBusy: false) is not null;
        if (left) _requestFrame();
        return worked || left;
    }

    private void Work(VectorTileEntry entry, TileLayer? layer, double t, bool cameraBusy)
    {
        var (key, id) = (entry.Key, entry.Id);
        VectorTileDecoder decoder;
        try
        {
            // The frame cancels the tiles of a source with the source.
            if (layer?.Style is not { } style) throw new InvalidOperationException($"no vector layer draws source {key.Source}");
            decoder = DecoderFor(style);
            if (!decoder.Step(entry, PaletteOf(layer, style), cameraBusy)) return;
            if (decoder.Failure == DecodeFailure.None)
            {
                var tile = new VectorTileBatches(_scene, layer.Slot);
                _tiles.Add(key, tile);
                tile.Fill(key.Tile, decoder.Tile, layer.Order, decoder.Palette);
                tile.Names = decoder.Names.ToArray();
                tile.Marks = decoder.Marks.ToArray();
                tile.Soundings = decoder.Soundings.ToArray();
                tile.Facts = decoder.Facts.ToArray();
                if (style.EnlargedLine is not null) tile.Gaps = decoder.Tile.Gaps();
                tile.LacksMarks = decoder.LacksMarks;
                tile.LacksAreas = decoder.Tile.LostPolygons > 0;
                if (decoder.Tile.LostPolygons > 0)
                    _logger.LogWarning("[gl] vector tile {Z}/{X}/{Y} is drawn without {Count} areas too large or tangled",
                        key.Tile.Z, key.Tile.X, key.Tile.Y, decoder.Tile.LostPolygons);
                if (tile.LacksMarks)
                    _logger.LogWarning("[gl] vector tile {Z}/{X}/{Y} is drawn without some of its marks, which do not read",
                        key.Tile.Z, key.Tile.X, key.Tile.Y);
            }
            else _logger.LogWarning("[gl] vector tile {Z}/{X}/{Y} is left out: {Failure}", key.Tile.Z, key.Tile.X, key.Tile.Y, decoder.Failure);
        }
        catch (Exception ex)
        {
            _logger.LogHandledError($"[gl] vector tile {key.Tile.Z}/{key.Tile.X}/{key.Tile.Y} is left out: its decoding failed", ex);
            Drop(key);
            _frame.OnTileFailed(id, TileReply.Unusable, t);
            return;
        }
        if (decoder.Failure == DecodeFailure.None)
        {
            _store.MarkReady(key, decoder.Tile.RecordBytes, decoder.Tile.HasGaps);
            _frame.OnTileLoaded(id, HeldBytes(decoder.Tile.RecordBytes), t, decoder.Tile.HasGaps);
            return;
        }
        Drop(key);
        _frame.OnTileFailed(id, TileReply.Unusable, t);
    }

    // The scene's copy and the GPU's.
    private static long HeldBytes(long recordBytes) => 2 * recordBytes;

    private VectorTileDecoder DecoderFor(VectorChartStyle style)
    {
        if (!_decoders.TryGetValue(style, out var decoder)) _decoders.Add(style, decoder = new VectorTileDecoder(_store, style));
        return decoder;
    }

    /// <summary>The last layer in this style is gone: its decoder, which keeps
    /// buffers as large as the heaviest tile needed, goes too.</summary>
    internal void ReleaseDecoder(VectorChartStyle style) => _decoders.Remove(style);

    /// <summary>The styles with a decoder (tests).</summary>
    internal int DecoderCount => _decoders.Count;

    /// <summary>The colours a layer has on the page's theme.</summary>
    internal StylePalette PaletteOf(TileLayer layer, VectorChartStyle style)
    {
        var full = _theme.IsNight ? style.Night : _theme.IsLight ? style.Light : style.Dark;
        if (!style.MayFade || layer.Opacity == 1) return full;
        // Kept until one of the two changes: this is asked for every step of the
        // decoding.
        if (layer.Faded is not { } faded || faded.Of != full || faded.Opacity != layer.Opacity)
            layer.Faded = faded = (full, layer.Opacity, full.WithOpacity(layer.Opacity));
        return faded.Palette;
    }

    /// <summary>Draws the layer's selection in its opacity, order and the
    /// page's theme, and hides its other tiles.</summary>
    internal void Draw(TileLayer layer)
    {
        if (layer.Style is not { } style) return;
        int source = layer.Source;
        var palette = PaletteOf(layer, style);
        foreach (var place in layer.Tiles.Selection.Draw)
            if (_tiles.TryGetValue(new TileKey(source, place.Id), out var tile)) tile.DrawAt(place, layer.Order, palette);
        foreach (var (key, tile) in _tiles)
            if (key.Source == source) tile.EndPass();
        PlanRings(layer);
    }

    /// <summary>Whether tiles in view are here and still being decoded.</summary>
    internal bool IsDecodingView => _store.HasWantedUndecoded;

    /// <summary>The names on a tile; none for one that is not
    /// decoded.</summary>
    internal ReadOnlySpan<TileName> NamesOf(TileKey key) => _tiles.TryGetValue(key, out var tile) ? tile.Names : [];

    /// <summary>The marks of a tile; none for one that is not
    /// decoded.</summary>
    internal ReadOnlySpan<S57Mark> MarksOf(TileKey key) => _tiles.TryGetValue(key, out var tile) ? tile.Marks : [];

    /// <summary>The soundings of a tile; none for one that is not
    /// decoded.</summary>
    internal ReadOnlySpan<S57Sounding> SoundingsOf(TileKey key) => _tiles.TryGetValue(key, out var tile) ? tile.Soundings : [];

    /// <summary>The facts of a tile's marks (<see cref="S57Mark.Facts"/>); none
    /// for one that is not decoded.</summary>
    internal ReadOnlySpan<byte> FactsOf(TileKey key) => _tiles.TryGetValue(key, out var tile) ? tile.Facts : [];

    /// <summary>Whether some of a tile's marks could not be read.</summary>
    internal bool LacksMarks(TileKey key) => _tiles.TryGetValue(key, out var tile) && tile.LacksMarks;

    /// <summary>Whether a tile that is here has an area at a place, in shares of
    /// its side: not in a gap (<see cref="GapsOf"/>), and not for a tile that is
    /// not here.</summary>
    internal bool HasAreaAt(TileKey key, double x, double y)
    {
        if (!_tiles.TryGetValue(key, out var tile)) return false;
        if (tile.Gaps.Length == 0) return true;
        int column = Math.Min((int)(x * TileCoverage.Side), TileCoverage.Side - 1);
        int row = Math.Min((int)(y * TileCoverage.Side), TileCoverage.Side - 1);
        return ((tile.Gaps[row] >> column) & 1) == 0;
    }

    /// <summary>Where a tile that is here has no area
    /// (<see cref="TileCoverage.CopyGapsTo"/>); empty for one without gaps, and
    /// for a style that does not tell what is enlarged.</summary>
    internal ReadOnlySpan<ulong> GapsOf(TileKey key) => _tiles.TryGetValue(key, out var tile) ? tile.Gaps : [];

    /// <summary>How far south of a place in a tile, both in shares of its side,
    /// it has no gap (<see cref="GapsOf"/>): 1 for down to its edge, and
    /// <paramref name="y"/> itself for a place in a gap.</summary>
    internal double AreaTo(TileKey key, double x, double y)
    {
        var gaps = GapsOf(key);
        if (gaps.IsEmpty) return 1;
        int column = (int)(x * TileCoverage.Side), first = (int)(y * TileCoverage.Side), row = first;
        while (row < TileCoverage.Side && ((gaps[row] >> column) & 1) == 0) row++;
        return row == first ? y : (double)row / TileCoverage.Side;
    }

    /// <summary>Whether a tile that is here is drawn without some of its
    /// areas.</summary>
    internal bool LacksAreas(TileKey key) => _tiles.TryGetValue(key, out var tile) && tile.LacksAreas;

    // Prices the chart's rings by the tiles in view; a view at the same zoom
    // that is not complete yet keeps the price of the last. The new metadata
    // makes TileLayers plan them.
    private void PlanRings(TileLayer layer)
    {
        var chart = layer.Tiles;
        if (chart.Selection.TileZoom is not { } zoom) return;
        long bytes = 0;
        int tiles = 0;
        foreach (var place in chart.Selection.Visible)
        {
            var key = new TileKey(chart.Source, place.Id);
            if (_store.TryGet(key, out var entry) && entry.State == VectorTileState.Ready)
            {
                bytes += HeldBytes(entry.RecordBytes);
                tiles++;
            }
            else if (_frame.StateOf(key) != TileState.Failed)
            {
                tiles = 0;
                break;
            }
        }
        if (tiles == 0 && layer.RingsPricedAtZoom == zoom) return;
        layer.RingsPricedAtZoom = zoom;
        long price = tiles > 0 ? bytes / tiles : HeaviestTileBytes;
        long planned = chart.Chart.RingTileBytes;
        if (Math.Abs(price - planned) <= PriceTolerance * planned) return;
        chart.Chart = chart.Chart with { RingTileBytes = price };
        _requestFrame();
    }

    /// <summary>The frame cancelled or freed these requests or tiles, of any
    /// source.</summary>
    internal void Forget(ReadOnlySpan<int> ids)
    {
        if (_store.Count == 0) return;
        foreach (int id in ids)
            if (_store.TryGetById(id, out var entry)) Drop(entry.Key);
    }

    /// <summary>Lets go of a tile, whatever became of it.</summary>
    internal void Drop(TileKey key)
    {
        _store.Free(key);
        if (_tiles.Remove(key, out var tile)) tile.Destroy();
    }

    /// <summary>The frame forgot its tiles (<see cref="MapFrame.Invalidate"/>)
    /// and the scene uploads its batches again: gives the frame back every tile
    /// held.</summary>
    internal void OnContextRestored()
    {
        if (_store.Count == 0) return;
        _store.ForgetIds();
        _held.AddRange(_store.Keys);
        foreach (var key in _held)
        {
            // One restored before may have been evicted for this one.
            if (!_store.TryGet(key, out var entry)) continue;
            long? bytes = entry.State == VectorTileState.Ready ? HeldBytes(entry.RecordBytes) : null;
            if (_frame.Restore(key, bytes, out int id, entry.HasGaps)) _store.Rekey(key, id);
            else Drop(key);
        }
        _held.Clear();
    }

    /// <summary>The server does not have a tile, which is still
    /// requested. That a chart has holes, and fills them, says nothing about
    /// its address.</summary>
    internal void OnNotFound(TileKey key, VectorChartStyle style, double nowMs)
    {
        if (style.Missing == MissingTile.Coarser || !_frame.IsWanted(key)) return;
        if (nowMs - _missingFromMs > MissingWindowMs)
        {
            _missingFromMs = nowMs;
            _missing = 0;
        }
        if (++_missing < MissingTiles || nowMs < _doubtFromMs) return;
        _doubtFromMs = nowMs + DoubtIntervalMs;
        AddressDoubted?.Invoke();
    }
}
