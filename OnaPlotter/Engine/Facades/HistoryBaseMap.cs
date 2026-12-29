using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// What the History map draws under everything else: its base layers in paint
/// order, each at its own opacity, and their credits. The vector one
/// comes with its names (<see cref="MapNames"/>) and follows its tiles'
/// address: a new one is staged behind the tiles drawn, and a stalled one is
/// asked for again at a sign that it may load
/// (<see cref="StalledSwapRetry"/>). Where the page starts with no known
/// address, a raster map stands in until the vector one covers the view.
/// </summary>
internal sealed class HistoryBaseMap : IWakeSource, IDisposable
{
    private readonly GlEngineHost _host;
    private readonly ILogger _logger;
    private readonly Action? _refreshVectorAddress;
    private readonly MapAttribution _credits;
    // Whether a base layer of images stays under everything.
    private readonly bool _hasRasterLayer;
    // The vector base layer, and its batch once it has an address. The address
    // asked for last and the one drawn differ while a new edition is staged.
    private readonly (HistoryBaseLayer Layer, int Order)? _vector;
    private BatchHandle _vectorBatch = BatchHandle.None;
    private string? _vectorUrl, _drawnUrl;
    private bool _swapPending;
    private MapStyleLayer? _style;
    // A stalled address, to stage again at the next sign that it may load.
    private StalledSwapRetry? _retry;
    private string? _stalledUrl;
    private StalledAddress _stall;
    // The raster map in its place, until the vector map covers the view.
    private (BatchHandle Batch, string Attribution)? _standIn;
    private double _ranAtMs;

    /// <summary>Draws the raster layers of <paramref name="layers"/>; the
    /// vector one waits for <see cref="StartVector"/>.</summary>
    /// <param name="refreshVectorAddress">Told when the vector tiles' address
    /// may be out of date.</param>
    public HistoryBaseMap(GlEngineHost host, IReadOnlyList<HistoryBaseLayer> layers, ILogger logger, Action? refreshVectorAddress)
    {
        _host = host;
        _logger = logger;
        _refreshVectorAddress = refreshVectorAddress;
        _credits = new MapAttribution(host.Bridge);
        bool vectorKnown = layers.Any(b => b.Vector && b.Url.Length > 0);
        for (int i = 0; i < layers.Count; i++)
        {
            var b = layers[i];
            // The vector map's batch comes with its address, and so does its
            // credit where the address comes later.
            if (b.Vector)
            {
                _vector = (b, i);
                if (b.Url.Length > 0) _credits.Add(b.Attribution);
            }
            else if (string.IsNullOrEmpty(b.Url) || (b.StandIn && vectorKnown)) continue;
            else
            {
                var batch = AddRaster(b, i);
                if (b.StandIn) _standIn = (batch, b.Attribution);
                _credits.Add(b.Attribution);
            }
        }
        _hasRasterLayer = layers.Any(b => b is { Vector: false, Overlay: false, StandIn: false, Url.Length: > 0 });
    }

    /// <summary>Whether a map of images lies under what is drawn.</summary>
    public bool HasImages => _hasRasterLayer || _standIn is not null;

    /// <summary>The vector map's names, once made (tests).</summary>
    internal MapNames? Names { get; private set; }

    /// <summary>Starts the vector layer, if there is one: its names, and its
    /// tiles where the address is known.</summary>
    public void StartVector()
    {
        if (_vector is not { } vector) return;
        Names = new MapNames(_host, _logger);
        try
        {
            // Keeps the names' looks in step with the theme and the big type,
            // for as long as the engine whose theme it follows.
            _style = new MapStyleLayer([Names.Glyphs], _host.Theme);
            _host.NetworkOnline += _refreshVectorAddress;
            _host.VectorTiles.AddressDoubted += _refreshVectorAddress;
            _host.AddWakeSource(this);
            _retry = new StalledSwapRetry(_host);
            SetUrl(vector.Layer.Url);
        }
        catch
        {
            // Its atlas listens to the health, which outlives a start that
            // failed.
            Names.Dispose();
            throw;
        }
    }

    /// <summary>Bigger names, as on the chart page.</summary>
    public void SetBigType(bool enabled) => _style?.SetBigType(enabled);

    /// <summary>Draws the vector layer from <paramref name="url"/>, the last
    /// address asked for; the old one's tiles stay until the new ones cover
    /// them. Nothing without such a layer, or for an empty address.</summary>
    public void SetUrl(string url)
    {
        if (_vector is not { } vector || string.IsNullOrEmpty(url)) return;
        // One that took over since the last frame is the drawn one.
        if (_swapPending && !_host.Tiles.IsSwapPending(_vectorBatch)) SettleSwap();
        if (url == _vectorUrl)
        {
            ForgetStalled();
            return;
        }
        var source = VectorTiles.SourceOf(OsmBaseStyle.Chart, 0, OsmBaseStyle.MaxZoom, null);
        if (_vectorBatch.IsNone)
        {
            _vectorBatch = _host.Tiles.Add(url, source, SceneSlot.BaseCharts, vector.Order, vector.Layer.Opacity, OsmBaseStyle.Chart);
            if (vector.Layer.Url.Length == 0) _credits.Add(vector.Layer.Attribution);
            _drawnUrl = url;
        }
        else
        {
            // One edition staged at most, as TileLayers wants it.
            if (_swapPending)
            {
                _host.Tiles.CancelReplacement(_vectorBatch);
                _vectorUrl = _drawnUrl;
                _swapPending = false;
            }
            if (url != _drawnUrl)
            {
                _host.Tiles.ReplaceUrl(_vectorBatch, url, _host.Bridge.Now(), source);
                _swapPending = true;
            }
        }
        _vectorUrl = url;
        // Only now: a call that threw leaves it waiting.
        ForgetStalled();
        _host.RequestFrame();
    }

    /// <summary>The map's part of the frame's Layers phase: what became of a
    /// staged address, and the end of the stand-in.</summary>
    public void Run(double t)
    {
        _ranAtMs = t;
        if (_swapPending) SettleSwap();
        if (_retry is { } retry && _stall.MayAsk(retry.Take(), t) && !_host.Tiles.IsOffline(_stalledUrl!)) SetUrl(_stalledUrl!);
        if (!StandInMayGo) return;
        var (batch, attribution) = _standIn!.Value;
        _standIn = null;
        _host.Tiles.Remove(batch);
        _credits.Remove(attribution);
    }

    /// <summary>The next frame, when the vector map came to cover the view in
    /// this one: nothing else may ask for it.</summary>
    public double? NextWakeMs => StandInMayGo ? _ranAtMs + 1 : null;

    private bool StandInMayGo => _standIn is not null && !_vectorBatch.IsNone && _host.Tiles.CoversView(_vectorBatch);

    // What was asked for last is what counts.
    private void ForgetStalled()
    {
        _stalledUrl = null;
        _retry!.Waiting = false;
    }

    // A replacement that took over is the drawn address; a stalled one is
    // dropped and waits for a sign that it may load.
    private void SettleSwap()
    {
        switch (_host.Tiles.SettleSwap(_vectorBatch))
        {
            case SwapState.Done:
                _drawnUrl = _vectorUrl;
                break;
            case SwapState.Cancelled:
                _stalledUrl = _vectorUrl;
                _retry!.Waiting = true;
                _vectorUrl = _drawnUrl;
                if (_stall.Url != _stalledUrl)
                    _logger.LogWarning("[history] the vector map's new tiles did not load; the ones drawn stay");
                _stall = _stall.Stalled(_stalledUrl!, _ranAtMs);
                break;
            default:
                return;
        }
        _swapPending = false;
    }

    // Native tiles up to maxZoom. The seamark overlay answers 404 for a tile
    // with no seamark on it, so it must not read 404s as a native-zoom cap
    // (the downshift would ratchet it down to its lowest zoom): it takes the
    // Freshness policy, under which a 404 is "no data", asked again in a long
    // backoff, never a cap.
    private BatchHandle AddRaster(HistoryBaseLayer b, int order) => b.Overlay
        ? _host.Tiles.Add(b.Url, 0, b.MaxZoom, 0, null, SceneSlot.ChartOverlays, order, b.Opacity, policy: SwapPolicy.Freshness)
        : _host.Tiles.Add(b.Url, 0, b.MaxZoom, 0, null, SceneSlot.BaseCharts, order, b.Opacity);

    /// <summary>Lets go of the engine's events and the names. The layers go
    /// with the engine.</summary>
    public void Dispose()
    {
        _host.NetworkOnline -= _refreshVectorAddress;
        _host.VectorTiles.AddressDoubted -= _refreshVectorAddress;
        _host.RemoveWakeSource(this);
        _retry?.Dispose();
        Names?.Dispose();
    }
}
