using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// The precipitation radar tiles of the GL chart (<see cref="IWeatherLayer"/>),
/// as <c>weatherLayer.js</c> draws them: one <see cref="SceneSlot.WeatherTiles"/>
/// layer above the base charts and under the overlay charts, native to
/// zoom <see cref="MaxNativeZoom"/> (RainViewer's) and stretched up to
/// <see cref="MaxZoom"/>, at the helm's opacity clamped to
/// <see cref="MinOpacity"/>..<see cref="MaxOpacity"/> as a whole-layer tint,
/// with RainViewer's credit on the attribution line while it shows.
/// <para><b>Frames.</b> A new frame's URL never blanks the picture: it is
/// staged behind the drawn frame under <see cref="SwapPolicy.Freshness"/>
/// (<see cref="TileLayers.ReplaceUrl"/>) and takes over once at least as
/// much of it is in (loaded, or a 404, which is "no rain data") as of the
/// drawn one. One frame is staged at a time (contract §8.4: step only
/// while no swap is pending): a URL that comes meanwhile is held, and the
/// newest held one is staged once the staged frame took over or was
/// dropped. A frame with holes (tiles that fail) never takes over: once it
/// stalls (the host runs a frame for it) it is cancelled and the previous
/// frame stays, with one log line until a frame takes over again.
/// <see cref="Coverage"/> is the staged frame's progress. The same URL
/// again changes nothing but the opacity.</para>
/// <para><b>Age.</b> RainViewer's URL names no time ("nowcast"), and the
/// engine keeps loaded tiles while its budget allows, where Leaflet drops
/// a tile that leaves the view. So the drawn frame is fetched again every
/// <see cref="RefreshInterval"/>, RainViewer's update step, on the
/// <see cref="TimeProvider"/> (the age of data, not frame time), staged
/// as any new frame, so the picture never blanks.</para>
/// <para>Night mode filters the slot (<see cref="SlotColorFilters"/>); the
/// chart filter does not, as on Leaflet. The frame stage costs one check
/// while no frame is staged and allocates nothing. Not thread safe; the
/// page's calls, the timer and the frame share the one WASM thread.</para>
/// </summary>
public sealed class GlWeatherLayer : IWeatherLayer, IFrameStage, IDisposable
{
    /// <summary>RainViewer's native zoom (<c>maxNativeZoom</c>).</summary>
    public const int MaxNativeZoom = 12;

    /// <summary>The highest zoom the frame is drawn at (<c>maxZoom</c>).</summary>
    public const int MaxZoom = 22;

    public const double DefaultOpacity = 0.5;
    public const double MinOpacity = 0.05;
    public const double MaxOpacity = 0.95;

    /// <summary>The credit, as Leaflet's layer gives it.</summary>
    public const string Attribution = "&copy; RainViewer";

    /// <summary>How often the drawn frame is fetched again.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(10);

    private readonly GlEngineHost _host;
    private readonly MapAttribution _attribution;
    private readonly ILogger _logger;
    private readonly ITimer _refresh;
    private BatchHandle _batch;
    // The newest URL asked for, the one staged (null: none) and the one the
    // drawn frame shows.
    private string? _url;
    private string? _stagedUrl;
    private string? _drawnUrl;
    private double _opacity = DefaultOpacity;
    private LogGate _stalled = LogGate.UntilRecovered();
    private bool _disposed;

    /// <param name="clock">The clock of the refresh timer (the system's when null).</param>
    public GlWeatherLayer(GlEngineHost host, MapAttribution attribution, ILogger logger, TimeProvider? clock = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _attribution = attribution ?? throw new ArgumentNullException(nameof(attribution));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _refresh = (clock ?? TimeProvider.System).CreateTimer(static layer => ((GlWeatherLayer)layer!).Refresh(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        host.AddStage(FramePhase.Layers, this);
    }

    /// <summary>The layer's batch, none while cleared (tests).</summary>
    internal BatchHandle Batch => _batch;

    /// <summary>The opacity the next frame is drawn at.</summary>
    public double Opacity => _opacity;

    /// <summary>The loaded share of the staged frame's visible tiles, or of
    /// the drawn one when none is staged; null while cleared.</summary>
    public double? Coverage => _batch.IsNone ? null : _host.Tiles.CoverageOf(_batch);

    public Task SetWeatherOverlayAsync(string tileUrl, double opacity)
    {
        if (_disposed) return Task.CompletedTask;
        if (string.IsNullOrEmpty(tileUrl)) return ClearWeatherOverlayAsync();
        if (double.IsFinite(opacity)) _opacity = Math.Clamp(opacity, MinOpacity, MaxOpacity);
        _url = tileUrl;
        if (_batch.IsNone)
        {
            _batch = _host.Tiles.Add(tileUrl, 0, MaxNativeZoom, MaxZoom - MaxNativeZoom, null, SceneSlot.WeatherTiles, 0,
                _opacity, policy: SwapPolicy.Freshness);
            _attribution.Add(Attribution);
            _drawnUrl = tileUrl;
            _refresh.Change(RefreshInterval, RefreshInterval);
            return Task.CompletedTask;
        }
        if (_stagedUrl is null) StageIfNew();
        ApplyOpacity();
        return Task.CompletedTask;
    }

    public Task SetWeatherOverlayOpacityAsync(double opacity)
    {
        if (_disposed || !double.IsFinite(opacity)) return Task.CompletedTask;
        _opacity = Math.Clamp(opacity, MinOpacity, MaxOpacity);
        if (!_batch.IsNone) ApplyOpacity();
        return Task.CompletedTask;
    }

    public Task ClearWeatherOverlayAsync()
    {
        if (_disposed || _batch.IsNone) return Task.CompletedTask;
        _refresh.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _host.Tiles.Remove(_batch);
        _attribution.Remove(Attribution);
        _batch = BatchHandle.None;
        _url = _stagedUrl = _drawnUrl = null;
        return Task.CompletedTask;
    }

    /// <summary>The <see cref="FramePhase.Layers"/> stage: a staged frame
    /// that took over, or stalled and is dropped; then the newest URL held.</summary>
    public void Run(double t)
    {
        if (_stagedUrl is null) return;
        var tiles = _host.Tiles;
        if (!tiles.IsSwapPending(_batch))
        {
            _drawnUrl = _stagedUrl;
            _stagedUrl = null;
            _stalled.Recover();
        }
        else if (tiles.IsSwapStalled(_batch))
        {
            tiles.CancelReplacement(_batch);
            // The newest URL asked for is that frame: it is not staged
            // again until it is asked for again.
            if (string.Equals(_url, _stagedUrl, StringComparison.Ordinal)) _url = _drawnUrl;
            _stagedUrl = null;
            if (_stalled.ShouldLog())
                _logger.LogInformation("[weather] a radar frame did not load in full; the previous frame stays");
        }
        else return;
        StageIfNew();
    }

    // Stages the newest URL when it is not the one drawn.
    private void StageIfNew()
    {
        if (_url is null || string.Equals(_url, _drawnUrl, StringComparison.Ordinal)) return;
        Stage(_url);
    }

    private void Stage(string url)
    {
        _host.Tiles.ReplaceUrl(_batch, url, _host.Bridge.Now());
        _stagedUrl = url;
    }

    // The drawn frame again, fetched afresh, unless a frame is staged.
    private void Refresh()
    {
        if (_disposed || _batch.IsNone || _stagedUrl is not null || _drawnUrl is null) return;
        Stage(_drawnUrl);
    }

    private void ApplyOpacity()
    {
        if (_host.Tiles.Find(_batch) is { } layer && layer.Opacity != _opacity) _host.Tiles.SetOpacity(_batch, _opacity);
    }

    public void Dispose()
    {
        if (_disposed) return;
        ClearWeatherOverlayAsync();
        _disposed = true;
        _refresh.Dispose();
        _host.RemoveStage(FramePhase.Layers, this);
    }
}
