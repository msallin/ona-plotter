using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// The precipitation radar tiles of the chart (<see cref="IWeatherLayer"/>):
/// one <see cref="SceneSlot.WeatherTiles"/>
/// layer above the base charts and under the overlay charts, native to
/// zoom <see cref="MaxNativeZoom"/> (RainViewer's last) and stretched up to
/// <see cref="MaxZoom"/>, at the helm's opacity clamped to
/// <see cref="MinOpacity"/>..<see cref="MaxOpacity"/> as a whole-layer tint,
/// with RainViewer's credit on the attribution line while it shows.
/// <para><b>Frames.</b> A new frame never blanks the picture: it is
/// staged behind the drawn frame under <see cref="SwapPolicy.Freshness"/>
/// (<see cref="TileLayers.ReplaceUrl"/>) and takes over once at least as
/// much of it is in (loaded, or a 404) as of the
/// drawn one. One frame is staged at a time (contract §8.4: step only
/// while no swap is pending): one that comes meanwhile is held, and the
/// newest held one is staged once the staged frame took over or was
/// dropped. A frame with holes (tiles that fail) never takes over: once it
/// stalls (the host runs a frame for it) it is cancelled and the previous
/// frame stays, with one log line until a frame takes over again.
/// <see cref="Coverage"/> is the staged frame's progress. The same frame
/// again changes nothing but the opacity.</para>
/// <para><b>What is on the chart</b> is <see cref="Drawn"/>, never the staged
/// frame, so its time is that of the rain shown. The service has a tile for
/// every place, dry ones too: a missing one, a 404 included, is no "no rain".
/// So <see cref="DrawnInFull"/> is of the view as it is: a pan to where no
/// tile comes ends it.</para>
/// <para>Night mode filters the slot (<see cref="SlotColorFilters"/>); the
/// chart filter does not. The frame stage looks at the tiles only once
/// the view or one of them changed, and allocates nothing. Not thread safe;
/// the page's calls and the frame share the one WASM thread.</para>
/// </summary>
public sealed class WeatherLayer : IWeatherLayer, IFrameStage, IWakeSource, IDisposable
{
    /// <summary>The last zoom RainViewer draws. For a higher one it answers
    /// with a picture that says "Zoom Level Not Supported", not with a
    /// failure, and that would be tiled over the chart.</summary>
    public const int MaxNativeZoom = 7;

    /// <summary>The highest zoom the frame is drawn at (<c>maxZoom</c>).</summary>
    public const int MaxZoom = 22;

    public const double DefaultOpacity = 0.5;
    public const double MinOpacity = 0.05;
    public const double MaxOpacity = 0.95;

    /// <summary>The credit.</summary>
    public const string Attribution = "&copy; RainViewer";

    private readonly GlEngineHost _host;
    private readonly MapAttribution _attribution;
    private readonly ILogger _logger;
    private BatchHandle _batch;
    // The newest frame asked for and the one staged (null: none).
    private WeatherFrame? _asked;
    private WeatherFrame? _staged;
    private double _opacity = DefaultOpacity;
    // Whether tiles cover the view, and what that was found of.
    private bool _covers;
    private (ChartTiles? Tiles, long View, long Generation) _coversOf;
    private double _frameMs;
    private LogGate _stalled = LogGate.UntilRecovered();
    private bool _disposed;

    public WeatherLayer(GlEngineHost host, MapAttribution attribution, ILogger logger)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _attribution = attribution ?? throw new ArgumentNullException(nameof(attribution));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        host.AddStage(FramePhase.Layers, this);
        host.AddWakeSource(this);
    }

    /// <summary>The layer's batch, none while cleared (tests).</summary>
    internal BatchHandle Batch => _batch;

    /// <summary>The opacity the next frame is drawn at.</summary>
    public double Opacity => _opacity;

    /// <summary>The loaded share of the staged frame's visible tiles, or of
    /// the drawn one when none is staged; null while cleared.</summary>
    public double? Coverage => _batch.IsNone ? null : _host.Tiles.CoverageOf(_batch);

    public WeatherFrame? Drawn { get; private set; }

    public bool DrawnInFull { get; private set; }

    public event Action? DrawnChanged;

    public void SetWeatherOverlay(WeatherFrame frame, double opacity)
    {
        if (_disposed) return;
        if (double.IsFinite(opacity)) _opacity = Math.Clamp(opacity, MinOpacity, MaxOpacity);
        _asked = frame;
        if (_batch.IsNone)
        {
            _batch = _host.Tiles.Add(frame.TileUrl, 0, MaxNativeZoom, MaxZoom - MaxNativeZoom, null, SceneSlot.WeatherTiles, 0,
                _opacity, policy: SwapPolicy.Freshness);
            Drawn = frame;
            _attribution.Add(Attribution);
            return;
        }
        if (_staged is null) StageIfNew();
        ApplyOpacity();
    }

    public void SetWeatherOverlayOpacity(double opacity)
    {
        if (_disposed || !double.IsFinite(opacity)) return;
        _opacity = Math.Clamp(opacity, MinOpacity, MaxOpacity);
        if (!_batch.IsNone) ApplyOpacity();
    }

    public void ClearWeatherOverlay()
    {
        if (_disposed || _batch.IsNone) return;
        var batch = _batch;
        _batch = BatchHandle.None;
        _asked = _staged = Drawn = null;
        DrawnInFull = false;
        _coversOf = default;
        try { _host.Tiles.Remove(batch); }
        finally { _attribution.Remove(Attribution); }
    }

    /// <summary>The <see cref="FramePhase.Layers"/> stage: a staged frame
    /// that took over, or stalled and is dropped, then the newest one held;
    /// and whether the drawn one is there in full, in the view of the frame
    /// before: the tiles of this one are chosen after it.</summary>
    public void Run(double t)
    {
        _frameMs = t;
        if (_batch.IsNone) return;
        bool changed = _staged is not null && SettleStaged();
        bool covers = CoversView();
        changed |= covers && !DrawnInFull;
        DrawnInFull = covers;
        if (changed) DrawnChanged?.Invoke();
    }

    /// <summary>A last frame that changed whether the drawn frame is there in
    /// full (the end of a pan) wants one more, which sees it.</summary>
    double? IWakeSource.NextWakeMs => !_batch.IsNone && CoversView() != DrawnInFull ? _frameMs + 1 : null;

    // Of the drawn frame, as its tiles were last chosen.
    private bool CoversView()
    {
        if (_host.Tiles.Find(_batch) is not { Tiles: var tiles }) return false;
        var of = (tiles, tiles.ComputedForVersion, tiles.TileGeneration);
        if (of == _coversOf) return _covers;
        _coversOf = of;
        return _covers = tiles.Selection.Visible.Length > 0 && _host.Frame.CoverageOf(tiles.Source) == 1;
    }

    // Whether the staged frame took over.
    private bool SettleStaged()
    {
        var state = _host.Tiles.SettleSwap(_batch);
        if (state == SwapState.Pending) return false;
        bool tookOver = state == SwapState.Done;
        if (tookOver)
        {
            Drawn = _staged;
            _stalled.Recover();
        }
        else
        {
            // The newest frame asked for is that one: it is not staged
            // again until it is asked for again.
            if (_asked == _staged) _asked = Drawn;
            if (_stalled.ShouldLog())
                _logger.LogInformation("[weather] a radar frame did not load in full; the previous frame stays");
        }
        _staged = null;
        StageIfNew();
        return tookOver;
    }

    // Stages the newest frame when it is not the one drawn.
    private void StageIfNew()
    {
        if (_asked is null || _asked == Drawn) return;
        _host.Tiles.ReplaceUrl(_batch, _asked.TileUrl, _host.Bridge.Now());
        _staged = _asked;
    }

    private void ApplyOpacity()
    {
        if (_host.Tiles.Find(_batch) is { } layer && layer.Opacity != _opacity) _host.Tiles.SetOpacity(_batch, _opacity);
    }

    public void Dispose()
    {
        if (_disposed) return;
        ClearWeatherOverlay();
        _disposed = true;
        _host.RemoveStage(FramePhase.Layers, this);
        _host.RemoveWakeSource(this);
    }
}
