using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// What every map of the engine shares, whichever page it draws
/// (<see cref="GlHistoryMap"/>, <see cref="GlMapEngineSession"/>): its
/// renderer, the health it publishes, the context-loss test hooks, the label
/// atlas of a map that places labels (<see cref="Glyphs"/>), and the
/// engine's life.
/// <list type="bullet">
///   <item><see cref="Start"/> builds the <see cref="GlEngineHost"/> once,
///   mounts it and lets the facade attach its layers. A start without a
///   renderer, or one that throws (logged; the renderer goes), raises
///   <see cref="IMapEngineHealth.Failed"/>: the page says that the chart is
///   unavailable.</item>
///   <item>The engine hears whether the page is hidden
///   (<see cref="GlEngineHost.SetPageHidden"/>) from its start to its
///   release.</item>
///   <item><see cref="MarkDisposed"/> gates <see cref="Live"/>, so calls parked between awaits become no-ops while the page stops.</item>
///   <item><see cref="Dispose"/> releases the engine and its renderer (also
///   one that never started).</item>
/// </list>
/// <para>Never throws for a page that is going away.</para>
/// </summary>
public sealed class GlMapLifetime
{
    private readonly IGlBridge? _bridge;
    private readonly ILogger _logger;
    private readonly string _tag;
    private readonly double? _gridPhaseMs;
    private readonly IPageVisibility? _visibility;
    private readonly MapEngineFailure _loadFailure;
    private readonly MapEngineHealth _health = new();
    private GlEngineHost? _host;
    private GlyphAtlas? _glyphs;
    private IDisposable? _visibilityWatch;
    private bool _startAttempted;
    // The renderer was let go with a host whose start failed.
    private bool _released;
    private bool _gated;
    private bool _left;

    /// <param name="bridge">This map's renderer, created with its context;
    /// null when the browser could not load or create one.</param>
    /// <param name="tag">The log prefix of the page, as in
    /// <c>"[history]"</c>.</param>
    /// <param name="gridPhaseMs">The tile frame's wake-grid phase (tests).</param>
    /// <param name="visibility">Whether the page is hidden; null takes the
    /// browser's (<see cref="BrowserPage.Visibility"/>).</param>
    /// <param name="loadFailure">Why there is no
    /// <paramref name="bridge"/>; unused with one.</param>
    public GlMapLifetime(IGlBridge? bridge, ILogger logger, string tag,
        double? gridPhaseMs = null, IPageVisibility? visibility = null,
        MapEngineFailure loadFailure = MapEngineFailure.NotLoaded)
    {
        _bridge = bridge;
        _loadFailure = loadFailure;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _tag = tag ?? throw new ArgumentNullException(nameof(tag));
        _gridPhaseMs = gridPhaseMs;
        _visibility = visibility ?? BrowserPage.Visibility(logger);
        TestApi = new GlTestApi(bridge, _health);
    }

    /// <summary>Raised by the engine.</summary>
    public IMapEngineHealth Health => _health;

    /// <summary>The context-loss hooks (tests); each completes when
    /// the engine has reported the loss or the restore.</summary>
    public IMapTestApi TestApi { get; }

    /// <summary>The engine once it started, null before and after a failed
    /// start (tests, and the facade's frame stages).</summary>
    public GlEngineHost? Host => _host;

    /// <summary>The engine for a page call: null before it started, after a
    /// failed start and once the page marked it disposed.</summary>
    public GlEngineHost? Live => _gated ? null : _host;

    /// <summary>The tile budget the engine was started with (tests).</summary>
    public TileBudget? Budget { get; private set; }

    /// <summary>True once <see cref="MarkDisposed"/> (or a dispose) ran.</summary>
    public bool IsDisposed => _gated;

    /// <summary>The engine's label atlas and the host's label metrics, made
    /// with it by <see cref="Start"/> and released with it; null before, and
    /// on a map that places no labels.</summary>
    public GlyphAtlas? Glyphs => _glyphs;

    /// <summary>
    /// Builds the engine with <paramref name="budget"/> and the zoom range,
    /// with its label atlas (<see cref="Glyphs"/>) when
    /// <paramref name="placesLabels"/>, mounts it into
    /// <paramref name="elementId"/>, runs <paramref name="attach"/> (the
    /// facade's view, layers, stages and events) and asks for the first
    /// frame. Returns the engine, or null when there is no renderer or the
    /// start failed (logged, the renderer let go), both raising
    /// <see cref="IMapEngineHealth.Failed"/>, or when the page already left.
    /// </summary>
    /// <param name="placesLabels">Whether the map places labels (the chart:
    /// its layers add label sources to <see cref="GlEngineHost.Labels"/>);
    /// without, it has no placer and no atlas.</param>
    /// <exception cref="InvalidOperationException">Started twice.</exception>
    public GlEngineHost? Start(string elementId, TileBudget budget, double minZoom, double maxZoom,
        Action<GlEngineHost> attach, bool placesLabels = false)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(attach);
        if (_gated) return null;
        if (_startAttempted) throw new InvalidOperationException($"{_tag} the map is initialised already");
        _startAttempted = true;
        Budget = budget;
        if (_bridge is null)
        {
            _health.RaiseFailed(_loadFailure);
            return null;
        }
        GlEngineHost? host = null;
        try
        {
            var glyphs = placesLabels ? new GlyphAtlas(_bridge, _logger) : null;
            host = new GlEngineHost(_bridge, _health, budget, _logger, minZoom, maxZoom, _gridPhaseMs,
                labelMetrics: glyphs);
            _host = host;
            _glyphs = glyphs;
            glyphs?.Attach(host);
            host.Mount(elementId);
            attach(host);
            host.RequestFrame();
            // Last: a start that fails has no watch to end.
            _visibilityWatch = _visibility?.Watch(host.SetPageHidden);
            return host;
        }
        catch (Exception ex)
        {
            _logger.LogHandledError($"{_tag} the map failed to start", ex);
            _host = null;
            _released = true;
            // Off the health it listens to (which outlives the engine).
            _glyphs?.Dispose();
            _glyphs = null;
            // The renderer goes with the start: the host unmounts it once
            // its mount was tried, else it is unmounted here.
            try
            {
                if (host is { IsMountAttempted: true }) host.Dispose();
                else
                {
                    host?.Dispose();
                    _bridge.Unmount();
                }
            }
            catch (Exception release) { Logged("releasing the renderer", release); }
            _health.RaiseFailed(MapEngineFailure.Stopped);
            return null;
        }
    }

    /// <summary>Gates <see cref="Live"/>. Idempotent.</summary>
    public void MarkDisposed() => _gated = true;

    /// <summary>Gates, runs <paramref name="detach"/> on a started engine
    /// (the facade unhooks its events, stages and sources), then releases
    /// the engine and the renderer. Idempotent.</summary>
    public void Dispose(Action<GlEngineHost>? detach = null)
    {
        MarkDisposed();
        if (_left) return;
        _left = true;
        try { _visibilityWatch?.Dispose(); }
        catch (Exception ex) { Logged("the page visibility watch", ex); }
        if (_host is { } host)
        {
            if (detach is not null)
            {
                try { detach(host); }
                catch (Exception ex) { Logged("detaching", ex); }
            }
            _glyphs?.Dispose();
            try { host.Dispose(); }
            catch (Exception ex) { Logged("dispose", ex); }
        }
        else if (!_released)
        {
            try { _bridge?.Unmount(); }
            catch (Exception ex) { Logged("dispose", ex); }
        }
    }

    /// <summary>Logs a page call that failed on the map; the call
    /// returns, so nothing reaches Blazor's error UI.</summary>
    public void Logged(string entry, Exception ex) => _logger.LogHandledError($"{_tag} {entry} failed on the map", ex);
}
