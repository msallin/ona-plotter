using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Bench;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// What every Engine A map shares, whichever page it draws
/// (<see cref="GlHistoryMap"/>, <see cref="GlMapEngineSession"/>): its
/// renderer, the health it publishes, the context-loss test hooks, the label
/// atlas (<see cref="Glyphs"/>), the bench (its scene is created by the
/// first bench call), and the engine's life.
/// <list type="bullet">
///   <item><see cref="Start"/> builds the <see cref="GlEngineHost"/> once,
///   mounts it and lets the facade attach its layers. A start that throws
///   is logged, lets the renderer go and raises
///   <see cref="IMapEngineHealth.Failed"/>: the page shows an empty map and
///   the boot stays counted.</item>
///   <item>The engine hears whether the page is hidden
///   (<see cref="GlEngineHost.SetPageHidden"/>) from its start to its
///   release.</item>
///   <item><see cref="IMapEngineHealth.Settled"/> is raised
///   <see cref="SettleTime"/> after the first frame, or as soon as the page
///   is hidden or left after it.</item>
///   <item><see cref="MarkDisposed"/> gates <see cref="Live"/> and the bench,
///   so calls parked between awaits become no-ops while the page stops.</item>
///   <item><see cref="Dispose"/> releases the engine and its renderer (also
///   one that never started), and takes the boot attempt back only when the
///   engine never had its chance to draw: disposed before it started, or
///   never shown. One that was shown and never drew, or that failed, keeps
///   its attempt. <see cref="Release"/> lets go the same way and never takes
///   an attempt back (the factory does, for a page that left during its
///   import).</item>
/// </list>
/// <para>Never throws for a page that is going away.</para>
/// </summary>
public sealed class GlMapLifetime
{
    /// <summary>How long the engine has to go on after its first frame for
    /// the boot to count as a good one: the memory a device runs out of
    /// fills with the first charts.</summary>
    public static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(20);

    private readonly IGlBridge _bridge;
    private readonly ILogger _logger;
    private readonly string _tag;
    private readonly Action? _onAbandoned;
    private readonly double? _gridPhaseMs;
    private readonly IPageVisibility? _visibility;
    private readonly MapEngineHealth _health = new();
    private GlEngineHost? _host;
    private int _benchOrder;
    private GlBench? _bench;
    private GlyphAtlas? _glyphs;
    private IDisposable? _visibilityWatch;
    private ITimer? _settleTimer;
    private bool _startAttempted;
    // The renderer was let go with a host whose start failed.
    private bool _released;
    private bool _gated;
    private bool _left;

    /// <param name="bridge">This map's renderer, created with its context.</param>
    /// <param name="tag">The log prefix of the page, as in <c>"[history]"</c>.</param>
    /// <param name="onAbandoned">Called when the page leaves before the
    /// engine had its chance to draw: the factory takes the boot attempt
    /// back.</param>
    /// <param name="gridPhaseMs">The tile frame's wake-grid phase (tests).</param>
    /// <param name="visibility">Whether the page is hidden; null takes the
    /// browser's (<see cref="BrowserPage.Visibility"/>).</param>
    /// <param name="time">The clock of <see cref="SettleTime"/>; the
    /// system's when null.</param>
    public GlMapLifetime(IGlBridge bridge, ILogger logger, string tag, Action? onAbandoned = null,
        double? gridPhaseMs = null, IPageVisibility? visibility = null, TimeProvider? time = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _tag = tag ?? throw new ArgumentNullException(nameof(tag));
        _onAbandoned = onAbandoned;
        _gridPhaseMs = gridPhaseMs;
        _visibility = visibility ?? BrowserPage.Visibility(logger);
        var clock = time ?? TimeProvider.System;
        _health.FirstFrame += () => _settleTimer =
            clock.CreateTimer(_ => _health.RaiseSettled(), null, SettleTime, Timeout.InfiniteTimeSpan);
        TestApi = new GlTestApi(bridge, _health);
        Bench = new BenchGate(this);
    }

    public IGlBridge Bridge => _bridge;

    /// <summary>Raised by the engine; the factory counts boots on it.</summary>
    public IMapEngineHealth Health => _health;

    /// <summary>The context-loss hooks (bench, tests); each completes when
    /// the engine has reported the loss or the restore.</summary>
    public IMapTestApi TestApi { get; }

    /// <summary>The bench scene; calls before <see cref="Start"/> (or after
    /// <see cref="MarkDisposed"/>) do nothing.</summary>
    public IBenchApi Bench { get; }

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

    /// <summary>The engine's label atlas, made with it by <see cref="Start"/>
    /// and released with it; null before. The bench draws its names from
    /// it, and a map that places labels has it as the host's label
    /// metrics.</summary>
    public GlyphAtlas? Glyphs => _glyphs;

    /// <summary>
    /// Builds the engine with <paramref name="budget"/> and the zoom range,
    /// and its label atlas (<see cref="Glyphs"/>, the host's label metrics
    /// when <paramref name="placesLabels"/>), mounts it into
    /// <paramref name="elementId"/>, runs <paramref name="attach"/> (the
    /// facade's view, layers, stages and events) and asks for the first
    /// frame. Returns the engine, or null when the start failed (logged, the
    /// renderer let go, <see cref="IMapEngineHealth.Failed"/> raised) or the
    /// page already left.
    /// </summary>
    /// <param name="benchOrder">Draw order of the bench scene's batches in
    /// their slots.</param>
    /// <param name="placesLabels">Whether the map places labels (the chart:
    /// its layers add label sources to <see cref="GlEngineHost.Labels"/>);
    /// without, it has no placer, and the atlas serves the bench alone.</param>
    /// <exception cref="InvalidOperationException">Started twice.</exception>
    public GlEngineHost? Start(string elementId, TileBudget budget, double minZoom, double maxZoom, int benchOrder,
        Action<GlEngineHost> attach, bool placesLabels = false)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(attach);
        if (_gated) return null;
        if (_startAttempted) throw new InvalidOperationException($"{_tag} the GL map is initialised already");
        _startAttempted = true;
        Budget = budget;
        _benchOrder = benchOrder;
        GlEngineHost? host = null;
        try
        {
            var glyphs = new GlyphAtlas(_bridge, _logger);
            host = new GlEngineHost(_bridge, _health, budget, _logger, minZoom, maxZoom, _gridPhaseMs,
                labelMetrics: placesLabels ? glyphs : null);
            _host = host;
            _glyphs = glyphs;
            glyphs.Attach(host);
            host.Mount(elementId);
            attach(host);
            host.RequestFrame();
            // Last: a start that fails has no watch to end.
            _visibilityWatch = _visibility?.Watch(hidden =>
            {
                host.SetPageHidden(hidden);
                // The system may end a page in the background any time.
                if (hidden) _health.RaiseSettled();
            });
            return host;
        }
        catch (Exception ex)
        {
            _logger.LogHandledError($"{_tag} the GL map failed to start", ex);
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
            _health.RaiseFailed();
            return null;
        }
    }

    /// <summary>Gates <see cref="Live"/> and the bench, and settles an
    /// engine that drew: before the next page counts its own boot.
    /// Idempotent.</summary>
    public void MarkDisposed()
    {
        _gated = true;
        _settleTimer?.Dispose();
        _health.RaiseSettled();
    }

    /// <summary>Gates, runs <paramref name="detach"/> on a started engine
    /// (the facade unhooks its events, stages and sources), then releases
    /// the engine and the renderer; takes the boot attempt back when the
    /// engine never had its chance. Idempotent.</summary>
    public void Dispose(Action<GlEngineHost>? detach = null) => Leave(detach, mayAbandon: true);

    /// <summary>Gates and releases like <see cref="Dispose"/>, and never
    /// takes the boot attempt back. Idempotent.</summary>
    public void Release() => Leave(null, mayAbandon: false);

    private void Leave(Action<GlEngineHost>? detach, bool mayAbandon)
    {
        MarkDisposed();
        if (_left) return;
        _left = true;
        bool hadChance = _host is { HasBeenVisible: true };
        try { _visibilityWatch?.Dispose(); }
        catch (Exception ex) { Logged("the page visibility watch", ex); }
        if (_host is { } host)
        {
            if (detach is not null)
            {
                try { detach(host); }
                catch (Exception ex) { Logged("detaching", ex); }
            }
            try { _glyphs?.Dispose(); }
            catch (Exception ex) { Logged("disposing the label atlas", ex); }
            try { host.Dispose(); }
            catch (Exception ex) { Logged("dispose", ex); }
        }
        else if (!_released)
        {
            try { _bridge.Unmount(); }
            catch (Exception ex) { Logged("dispose", ex); }
        }
        if (mayAbandon && !_health.HasDrawnFirstFrame && !_health.HasFailed && !hadChance) _onAbandoned?.Invoke();
    }

    /// <summary>Logs a page call that failed on the GL map; the call
    /// returns, so nothing reaches Blazor's error UI.</summary>
    public void Logged(string entry, Exception ex) => _logger.LogHandledError($"{_tag} {entry} failed on the GL map", ex);

    // The page holds Bench from the start; the scene is made by the first
    // call on a started engine, so a map without a bench run has none.
    private sealed class BenchGate(GlMapLifetime life) : IBenchApi
    {
        private IBenchApi? Live => life is { Live: { } host, Glyphs: { } glyphs }
            ? life._bench ??= new GlBench(host, glyphs, life._benchOrder)
            : null;

        public Task SetBearingAsync(double deg) => Live?.SetBearingAsync(deg) ?? Task.CompletedTask;
        public Task SetIconsAsync(double[] packedLatLonHeadingLabelIdx) => Live?.SetIconsAsync(packedLatLonHeadingLabelIdx) ?? Task.CompletedTask;
        public Task SetLabelsAsync(string[] labels) => Live?.SetLabelsAsync(labels) ?? Task.CompletedTask;
        public Task SetTrackAsync(double[] lonLat, byte[] bucket) => Live?.SetTrackAsync(lonLat, bucket) ?? Task.CompletedTask;
    }
}
