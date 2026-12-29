using System.Diagnostics;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine;

/// <summary>
/// The engine's frame loop: owns the camera, the gesture recognizer, the
/// scene, the tile frame, the tile layers and the sprite atlas of one map,
/// and drives them from the renderer's events over an
/// <see cref="IGlBridge"/>. Facades build on it; they set batches, move the
/// camera and call <see cref="RequestFrame"/>.
///
/// <para><b>Composition.</b> A layer does not edit the host; it registers
/// an <see cref="IFrameStage"/> for a <see cref="FramePhase"/>
/// (<see cref="AddStage"/>), its features as an <see cref="IHitSource"/>
/// (<see cref="AddHitSource"/>) and its labels as an
/// <see cref="ILabelSource"/> (<see cref="AddLabelSource"/>).</para>
///
/// <para><b>Per frame</b> (<see cref="OnFrame"/>, the phases of
/// <see cref="FramePhase"/>; host work first, then the stages):
/// <list type="number">
///   <item>Input: the pointer records gathered since the last frame go to
///   the gestures (<see cref="GestureRecognizer.Process"/>), then
///   <see cref="GestureRecognizer.Tick"/>; hover is taken from the same
///   records and reported (<see cref="HoverChanged"/>);</item>
///   <item>Layers: the sprite atlas is rebuilt if stale, then the layer
///   stages set their batches;</item>
///   <item>Glyphs: the glyph atlas stage rasterises what the layers asked
///   for;</item>
///   <item>Labels: <see cref="LabelPlacer.Tick"/> over the label sources,
///   then the label stages;</item>
///   <item>Tiles: the tile layers apply rings and the active chart, the tile
///   stages, the decoding of vector tiles (<see cref="VectorTiles.Run"/>), then
///   <see cref="MapFrame.Tick"/>, whose sink callbacks this
///   class implements (tile layers rebuild, remove and re-key their batches
///   in the same frame), and directly after it the camera export when the
///   camera moved (<see cref="CameraExporter"/>);</item>
///   <item>Upload: <see cref="SceneBuffers.TakeChanges"/> and the uploads;</item>
///   <item>Draw: <see cref="IGlBridge.Draw"/>, only when something changed;</item>
///   <item>the one wake timer, set from <see cref="MapFrame.NextWakeMs"/>
///   (and the tile-stall deadline, the label pass the placer's interval
///   holds back, <see cref="LabelPlacer.NextWorkMs"/>, and the next step of
///   a pulse, <see cref="RequestPulseFrame"/>).</item>
/// </list>
/// A frame in which nothing changed crosses nothing to JS. By design, kept
/// in review rather than by test: an idle frame and steady pan, pinch, wheel
/// and coast frames allocate nothing on the .NET heap once the working
/// buffers have grown.
/// The loop runs while the gestures are busy (a press waiting for
/// its long-press, a coast) or the label placer has work for the next frame
/// (a pass its interval holds back is a wake, not frames), and stops at
/// rest; anything else that needs a
/// frame asks for one (<see cref="RequestFrame"/>, every JS reply, every
/// pointer event, the wake timer).</para>
///
/// <para><b>Health</b> (<see cref="IMapEngineHealth"/>): the first draw
/// with a visible viewport is <see cref="IMapEngineHealth.FirstFrame"/>;
/// the context events are passed on after the engine has stopped or
/// restored itself; <see cref="IMapEngineHealth.TilesStalled"/> fires once
/// when requests are in flight and none has completed for
/// <see cref="StallTimeoutMs"/> (whether the network is up is the
/// listener's question).</para>
///
/// <para><b>The page hidden</b> (<see cref="SetPageHidden"/>): the browser
/// runs no frames and may freeze the page or hold a lost context back, so
/// neither deadline counts that time. Nothing is reported while hidden; the
/// tiles' stall window and a lost context's restore deadline start again
/// when the page shows.</para>
///
/// <para><b>Context loss</b> (contract §9): while lost nothing ticks, the
/// wake timer only holds the restore deadline
/// (<see cref="ContextRestoreTimeoutMs"/>), pointer records and tile replies
/// are dropped. A context still lost at the deadline gets one restore
/// request, and one still lost a deadline later is
/// <see cref="IMapEngineHealth.Failed"/>; it can still come back. On restore the scene is marked
/// dirty, the frame invalidated, the bounds reported at once and a frame
/// requested; the timer is re-armed after it.</para>
/// </summary>
public sealed class GlEngineHost : IMapFrameSink, IGlRendererEvents, IDisposable
{
    /// <summary>No tile completed for this long with requests in flight:
    /// <see cref="IMapEngineHealth.TilesStalled"/>.</summary>
    public const double StallTimeoutMs = 20_000;

    /// <summary>Pointer records kept between two frames; more (a frame
    /// that never comes) are dropped rather than grown into.</summary>
    public const int MaxPendingPointerRecords = 1024;

    /// <summary>Frames in a row that throw before the engine reports
    /// <see cref="IMapEngineHealth.Failed"/>: one is a glitch, three is an
    /// engine that does not draw.</summary>
    public const int MaxFailedFrames = 3;

    /// <summary>Frames in a row a failed engine must draw before it reports
    /// <see cref="IMapEngineHealth.Recovered"/>. The host asks for them
    /// itself, and one that throws starts the count again, so an engine that
    /// only draws now and then does not make the chart blink.</summary>
    public const int RecoveryDraws = 3;

    /// <summary>How long a lost context may stay lost, in frame time: at
    /// this deadline the host asks the renderer to restore it once, and
    /// when it is still lost one deadline later the engine reports
    /// <see cref="IMapEngineHealth.Failed"/>.</summary>
    public const double ContextRestoreTimeoutMs = 10_000;

    /// <summary>The least time between two frames that only move a pulse
    /// (<see cref="RequestPulseFrame"/>): each draws the whole chart, and a
    /// slow pulse looks no better at the screen's full rate. The timer and
    /// the wait for the next refresh make it 15 to 20 frames a second.</summary>
    public const double PulseIntervalMs = 50;

    private readonly IGlBridge _bridge;
    private readonly MapEngineHealth _health;
    private readonly ILogger _logger;
    private readonly double[] _pointers = new double[MaxPendingPointerRecords * PointerBatch.Stride];
    private readonly double[] _viewport = new double[3];
    private readonly FrameStages _stages = new();
    private readonly List<IHitSource> _hitSources = [];
    private readonly List<IWakeSource> _wakeSources = [];
    private readonly HitTester _hits = new();
    private readonly Render.SlotColorChains _colorChains = new();
    private LogGate _hitFailure = LogGate.UntilRecovered();
    private int[] _drawOrder = new int[64];
    private int _pointerLength;
    // The records before this offset no longer hover: the pointer left after them.
    private int _hoverFrom;
    private double _clockMs;
    // When a frame is next wanted though nothing asks for one, and what the
    // timer is set to: never later, and earlier when the deadline moved away
    // since (the timer is then set again when it fires, without a frame).
    private double? _wakeDueMs;
    private double? _armedWakeMs;
    // When a pulse on screen takes its next step: asked for anew in each frame.
    private double? _pulseDueMs;
    private double _progressMs;
    private bool _stallReported;
    private ScreenPoint? _hover;
    private bool _hoverChanged;

    // An input event is being raised, and the hit test its handlers asked
    // (HitTest answers the same one again from _hits).
    private bool _raising;
    private (ScreenPoint, PointerKind, long)? _eventQuery;
    private bool _mountAttempted;
    private bool _mounted;
    private bool _lost;
    private bool _disposed;
    private bool _frameRequested;
    private bool _dirty;
    // A frame is running and its draw is still to come (Redraw).
    private bool _drawAhead;
    private int _failedFrames;
    // Drawn in a row by an engine that failed (RecoveryDraws).
    private int _recoveryDraws;
    // The lost context's restore deadline (frame time), and whether the
    // one restore attempt was made.
    private double? _restoreDueMs;
    private bool _restoreAttempted;
    private bool _pageHidden;
    private readonly CameraExporter _cameraExport;
    // MapFrame.SwapOutcomes as last seen, and whether the frame running saw it change.
    private long _swapOutcomesSeen;
    private bool _swapFrame;

    /// <param name="health">Raised by this host; owned by the facade that
    /// publishes it.</param>
    /// <param name="minZoom">The camera's lowest zoom.</param>
    /// <param name="maxZoom">The camera's highest zoom.</param>
    /// <param name="gridPhaseMs">The tile frame's wake-grid phase; null
    /// for a random one (tests pin it).</param>
    /// <param name="labelMetrics">The label sizes (a <see cref="GlyphAtlas"/>,
    /// attached to this host): with them the host places labels
    /// (<see cref="Labels"/>); without, a map with no labels, and
    /// <see cref="AddLabelSource"/> throws.</param>
    /// <param name="labelBudgetClock">The tick source of the placer's
    /// budget (tests); the system clock when null.</param>
    /// <param name="tileBudgetClock">The same for the decoding of vector
    /// tiles.</param>
    public GlEngineHost(IGlBridge bridge, MapEngineHealth health, TileBudget budget, ILogger logger,
        double minZoom = 0, double maxZoom = ChartUpscale.MapMaxZoom, double? gridPhaseMs = null,
        ILabelMetrics? labelMetrics = null, TimeProvider? labelBudgetClock = null, TimeProvider? tileBudgetClock = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ArgumentNullException.ThrowIfNull(budget);
        Camera = new MapCamera(0, 0, 1, minZoom, maxZoom);
        Gestures = new GestureRecognizer(Camera);
        Scene = new SceneBuffers();
        Theme = new ChartTheme(bridge);
        Theme.Changed += OnThemeChanged;
        Frame = new MapFrame(Camera, budget, this, gridPhaseMs);
        _cameraExport = new CameraExporter(Camera);
        Vectors = new VectorTileStore(Frame.IsWanted);
        VectorTiles = new VectorTiles(Frame, Scene, Vectors, Theme, logger, RequestFrame, tileBudgetClock);
        Tiles = new TileLayers(Frame, Scene, Camera, budget, VectorTiles, RequestFrame);
        if (labelMetrics is not null) Labels = new LabelPlacer(Camera, labelMetrics, labelBudgetClock);
        Gestures.Recognized += OnRecognized;
        Camera.BoundsChanged += OnBoundsChanged;
    }

    public MapCamera Camera { get; }

    public GestureRecognizer Gestures { get; }

    public SceneBuffers Scene { get; }

    public MapFrame Frame { get; }

    public TileLayers Tiles { get; }

    /// <summary>The tiles of <see cref="TileSourceKind.Bytes"/> sources,
    /// from their arrival on; the host takes them in and drops those the frame
    /// cancels or frees.</summary>
    public VectorTileStore Vectors { get; }

    /// <summary>What decodes those tiles and draws them.</summary>
    public VectorTiles VectorTiles { get; }

    public SpriteAtlas Atlas { get; } = new();

    /// <summary>The page's theme, which everything drawn follows.</summary>
    public ChartTheme Theme { get; }

    /// <summary>The label placer, ticked in <see cref="FramePhase.Labels"/>;
    /// null for a map built without label metrics.</summary>
    public LabelPlacer? Labels { get; }

    /// <summary>The tester of the last <see cref="HitTest"/>: its point,
    /// pointer and camera, for a source that resolves the hit.</summary>
    public HitTester Hits => _hits;

    public IMapEngineHealth Health => _health;

    /// <summary>The renderer, for facades that need its page chrome
    /// (tooltip, attribution, zoom buttons, colours).</summary>
    public IGlBridge Bridge => _bridge;

    /// <summary>Whether <see cref="Mount"/> was called (it may have thrown):
    /// from then on <see cref="Dispose"/> releases the renderer.</summary>
    public bool IsMountAttempted => _mountAttempted;

    public bool IsContextLost => _lost;

    /// <summary>Whether the system asks for less motion: the chart's pulses
    /// then hold still. False before the mount.</summary>
    public bool ReducedMotion { get; private set; }

    /// <summary>Frames drawn (tests).</summary>
    public long DrawCount { get; private set; }

    /// <summary>A recognised gesture (tap, long-press, interaction start
    /// and end), during step 1 of the frame.</summary>
    public event Action<GestureEvent>? Gesture;

    /// <summary>The hovering pointer moved (a position) or left or pressed
    /// (null); at the end of the <see cref="FramePhase.Input"/> host work,
    /// with this frame's camera.</summary>
    public event Action<ScreenPoint?>? HoverChanged;

    /// <summary>The network may be back: the browser said so, or the page is
    /// shown again.</summary>
    public event Action? NetworkOnline;

    /// <summary>A zoom button: +1 in, -1 out.</summary>
    public event Action<double>? ZoomButton;

    /// <summary>A program is about to place the camera itself
    /// (<see cref="MoveCamera"/>, a test camera step, which passes true: it sets
    /// the bearing too): what animates it stops, or its next step would undo
    /// this. The caller settles the camera.</summary>
    public event Action<bool>? CameraTaken;

    /// <summary>Whether an animated move (a pan, zoom, fit or fly, not a
    /// turn) runs, from what animates the camera. As with a gesture, ring
    /// tiles wait for its end (<see cref="MapFrame.Tick"/>).</summary>
    public Func<bool>? IsCameraAnimated { get; set; }

    /// <summary>Whether a gesture or an animated move
    /// (<see cref="IsCameraAnimated"/>) runs: what can wait for its end
    /// does.</summary>
    internal bool IsCameraBusy => !Gestures.IsIdle || IsCameraAnimated?.Invoke() == true;

    /// <summary>Registers <paramref name="stage"/> to run in every frame's
    /// <paramref name="phase"/>, after the host's own work and the stages
    /// registered before it.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="FramePhase.Upload"/>
    /// or <see cref="FramePhase.Draw"/>, the host's alone.</exception>
    /// <exception cref="InvalidOperationException">Registered already, or
    /// called from a running stage.</exception>
    public void AddStage(FramePhase phase, IFrameStage stage)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _stages.Add(phase, stage);
        RequestFrame();
    }

    /// <summary>Unregisters a stage; false when it was not registered.</summary>
    public bool RemoveStage(FramePhase phase, IFrameStage stage) => _stages.Remove(phase, stage);

    /// <summary>Adds a source to every <see cref="HitTest"/>.</summary>
    /// <exception cref="InvalidOperationException">It was added already.</exception>
    public void AddHitSource(IHitSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (_hitSources.Contains(source)) throw new InvalidOperationException("the hit source was added already");
        _hitSources.Add(source);
        _eventQuery = null;
    }

    public bool RemoveHitSource(IHitSource source)
    {
        _eventQuery = null;
        return _hitSources.Remove(source);
    }

    /// <summary>Adds a source whose due time the wake timer is armed for
    /// once no frame follows.</summary>
    /// <exception cref="InvalidOperationException">It was added already.</exception>
    public void AddWakeSource(IWakeSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (_wakeSources.Contains(source)) throw new InvalidOperationException("the wake source was added already");
        _wakeSources.Add(source);
    }

    public bool RemoveWakeSource(IWakeSource source) => _wakeSources.Remove(source);

    /// <summary>
    /// The earliest frame time after <paramref name="t"/> the label placer
    /// (a pass its interval holds back, <see cref="LabelPlacer.NextWorkMs"/>),
    /// a pulse (<see cref="RequestPulseFrame"/>) or a wake source has work
    /// due at; null with none. What the wake timer is armed for besides the
    /// tile frame once no frame follows.
    /// </summary>
    internal double? NextStageWakeMs(double t) => StageWake(t, Labels?.NextWorkMs(t));

    // NextStageWakeMs with the placer's answer for t already read.
    private double? StageWake(double t, double? labelsAt)
    {
        double? due = labelsAt > t ? labelsAt : null;
        if (_pulseDueMs is { } p && p > t) due = due is { } l ? Math.Min(l, p) : p;
        for (int i = 0; i < _wakeSources.Count; i++)
        {
            if (_wakeSources[i].NextWakeMs is { } w && w > t) due = due is { } d ? Math.Min(d, w) : w;
        }
        return due;
    }

    /// <summary>
    /// What <paramref name="pointer"/> at <paramref name="point"/> is on, by
    /// <see cref="HitResult.Beats"/> over every hit source and this frame's
    /// camera; <see cref="HitResult.Miss"/> for nothing. <see cref="Hits"/>
    /// holds the query until the next. Allocation free.
    /// <para>While one <see cref="Gesture"/> or <see cref="HoverChanged"/> is
    /// raised, its handlers asking the same question share one test: the
    /// answer is what the event hit, also after an earlier handler changed a
    /// layer's data. A camera move or a hit source added or removed inside
    /// the event asks anew.</para>
    /// <para>A source that throws is logged and passed over: a broken layer
    /// costs its own hits, not every tap on the chart.</para>
    /// </summary>
    public HitResult HitTest(ScreenPoint point, PointerKind pointer)
    {
        var query = (point, pointer, Camera.Version);
        if (_raising && _eventQuery == query) return _hits.Result;
        _hits.Begin(Camera, point, pointer);
        bool failed = false;
        for (int i = 0; i < _hitSources.Count; i++)
        {
            try { _hitSources[i].Test(_hits); }
            catch (Exception ex)
            {
                failed = true;
                if (_hitFailure.ShouldLog()) _logger.LogHandledError("[gl] a layer failed its hit test and is passed over", ex);
            }
        }
        if (!failed) _hitFailure.Recover();
        _eventQuery = _raising ? query : null;
        return _hits.Result;
    }

    /// <summary>Adds a label source to the placer; its labels rank after
    /// those of the sources added earlier, priority for priority.</summary>
    /// <exception cref="InvalidOperationException">The host has no label
    /// metrics, or the source was added already.</exception>
    public void AddLabelSource(ILabelSource source)
    {
        var labels = Labels ?? throw new InvalidOperationException("this map was built without label metrics");
        labels.AddSource(source);
        RequestFrame();
    }

    public bool RemoveLabelSource(ILabelSource source)
    {
        if (Labels?.RemoveSource(source) != true) return false;
        RequestFrame();
        return true;
    }

    /// <summary>Puts the renderer into the element and starts the loop.</summary>
    public void Mount(string elementId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_mountAttempted) throw new InvalidOperationException("the engine is mounted already");
        _mountAttempted = true;
        _bridge.Connect(this);
        _bridge.Mount(elementId);
        _mounted = true;
        Measure();
        ReducedMotion = _bridge.PrefersReducedMotion();
    }

    /// <summary>Reads the canvas size now (after a layout change the
    /// resize observer has not reported yet).</summary>
    public void Measure()
    {
        if (!_mounted) return;
        _bridge.MeasureViewport(_viewport);
        OnResize(_viewport[0], _viewport[1], _viewport[2]);
    }

    /// <summary>Asks for one animation frame; free when one is pending.</summary>
    public void RequestFrame()
    {
        if (_frameRequested || !_mounted || _lost || _disposed) return;
        // Marked only once the renderer took it: a request that throws
        // must not leave the host waiting for a frame that never comes.
        _bridge.RequestFrame();
        _frameRequested = true;
    }

    /// <summary>
    /// Asks, from a stage run at frame time <paramref name="t"/>, for the
    /// frame of a pulse's next step: <see cref="PulseIntervalMs"/> later and
    /// not at once. It holds for one frame: a stage asks again while its pulse
    /// can be seen. A frame that runs earlier for another reason (a gesture,
    /// new data) is not held back, and the pulse steps in it too.
    /// </summary>
    public void RequestPulseFrame(double t) => _pulseDueMs = t + PulseIntervalMs;

    /// <summary>
    /// Has the picture drawn again though no batch, camera or slot chain
    /// changed: a texture a batch names has new content, the backing store
    /// is new. From a stage it is this frame's draw, else a frame is asked
    /// for. A layer whose stage only rewrites batches needs
    /// <see cref="RequestFrame"/> alone: a changed batch is drawn by itself.
    /// A call while lost or before the mount draws with the first frame.
    /// </summary>
    public void Redraw()
    {
        _dirty = true;
        if (!_drawAhead) RequestFrame();
    }

    /// <summary>
    /// Sets the colour chain of every batch in <paramref name="slot"/>
    /// (<see cref="IGlBridge.SetSlotColorMatrix"/>, <see cref="Render.ColorMatrixLayout"/>)
    /// and redraws: the picture changes though no batch did. The chain is
    /// the renderer's state, so a lost context keeps it and a call while
    /// lost draws at the restore. Allocates nothing.
    /// </summary>
    /// <exception cref="ArgumentException">No such slot, or not one to
    /// <see cref="Render.ColorMatrixLayout.MaxStages"/> whole stages.</exception>
    public void SetSlotColorMatrix(SceneSlot slot, ReadOnlySpan<float> chain)
    {
        Render.SlotColorChains.Validate(slot, chain);
        if (!_mounted || _disposed) return;
        var uniforms = _colorChains.Set(slot, chain, out int stages, out int stamp);
        _bridge.SetSlotColorMatrix(slot, uniforms, stages, stamp);
        Redraw();
    }

    /// <summary>
    /// Moves the camera for the page (a set view, a fit, a zoom button):
    /// stops a coast and an animated move (<see cref="CameraTaken"/>),
    /// applies <paramref name="move"/>, then settles, which reports the
    /// bounds, and asks for a frame. A running turn goes on, so the move leaves the
    /// bearing alone.
    /// </summary>
    public void MoveCamera<TArg>(Action<MapCamera, TArg> move, TArg arg)
    {
        ArgumentNullException.ThrowIfNull(move);
        TakeCamera(bearing: false);
        move(Camera, arg);
        Camera.Settle();
        RequestFrame();
    }

    private void TakeCamera(bool bearing)
    {
        Gestures.CancelMotion();
        CameraTaken?.Invoke(bearing);
    }

    public void OnFrame(double nowMs)
    {
        _frameRequested = false;
        if (!_mounted || _lost || _disposed) return;
        if (double.IsFinite(nowMs) && nowMs > _clockMs) _clockMs = nowMs;
        double t = _clockMs;
        _pulseDueMs = null;
        try
        {
            RunFrame(t);
            _failedFrames = 0;
        }
        catch
        {
            _recoveryDraws = 0;
            if (++_failedFrames == MaxFailedFrames) _health.RaiseFailed(MapEngineFailure.Stopped);
            throw;
        }
        finally
        {
            // 6. The wake timer, and the next frame while the gestures are
            // busy, even after a frame that threw: a broken layer must not
            // also stop retries and inertia. Labels want the next frame, or,
            // once no frame follows, a wake for a pass the interval holds back
            // (and for a pulse's next step and the wake sources' due work).
            // Not once the frames keep failing: an atlas that will not build
            // would otherwise spin at 60 fps. The next event, reply or wake
            // tries again. A handler that disposed the host (health, a
            // gesture) left nothing to run for.
            _drawAhead = false;
            if (!_disposed) ScheduleNext(t);
        }
    }

    private void OnThemeChanged()
    {
        Atlas.ThemeChanged();
        Tiles.OnThemeChanged();
        RequestFrame();
    }

    private void ScheduleNext(double t)
    {
        double? labelsAt = Labels?.NextWorkMs(t);
        bool swapFrame = _swapFrame;
        _swapFrame = false;
        // Dirty after a frame that threw: a stage's Redraw() whose draw never came.
        bool next = _failedFrames < MaxFailedFrames
            && (swapFrame || (_dirty && _failedFrames > 0) || !Gestures.IsIdle || Atlas.NeedsBuild(Camera.PixelRatioVersion) || labelsAt <= t);
        ArmWake(t, next ? null : StageWake(t, labelsAt));
        if (next) RequestFrame();
    }

    // The phases of the frame (FramePhase), the host's work then the stages.
    private void RunFrame(double t)
    {
        _drawAhead = true;
        // Input: the records gathered since the last frame, the tick, hover.
        ProcessInput();
        Gestures.Tick(t);
        if (_hoverChanged)
        {
            _hoverChanged = false;
            Raise(HoverChanged, _hover);
        }
        _stages.Run(FramePhase.Input, t);

        // Layers: the sprite rects they read are this frame's.
        if (Atlas.EnsureBuilt(_bridge, Camera.DevicePixelRatio, Camera.PixelRatioVersion)) _dirty = true;
        _stages.Run(FramePhase.Layers, t);

        // Glyphs: what the layers asked for, before the placer measures it.
        _stages.Run(FramePhase.Glyphs, t);

        // Labels.
        Labels?.Tick(t);
        _stages.Run(FramePhase.Labels, t);

        // Tiles (sink callbacks below), then directly the camera export. The stall
        // window of requests sent now starts now.
        Tiles.Update();
        _stages.Run(FramePhase.Tiles, t);
        bool cameraBusy = IsCameraBusy;
        // Tiles being decoded are in flight, but not stalled.
        bool decoding = VectorTiles.Run(Tiles, t, cameraBusy);
        if (decoding || Frame.InFlightTiles == 0) _progressMs = t;
        Frame.Tick(t, cameraBusy);
        // A swap that took over or stalled in this tick: the Layers stages
        // that staged it see it in the next frame, which nothing else may
        // ask for.
        if (Frame.SwapOutcomes != _swapOutcomesSeen)
        {
            _swapOutcomesSeen = Frame.SwapOutcomes;
            _swapFrame = true;
        }
        if (_cameraExport.TryExport(out var export))
        {
            _bridge.SetCamera(export);
            _dirty = true;
        }

        // Upload.
        Upload();

        // Draw.
        _drawAhead = false;
        if (!Camera.IsVisible) return;
        // A failed engine draws also what has not changed: only a frame
        // really drawn proves that it draws again.
        bool failed = _health.HasFailed;
        if (!_dirty && !failed) return;
        _dirty = false;
        _bridge.Draw();
        DrawCount++;
        _health.RaiseFirstFrame();
        if (failed) CountRecoveryDraw();
    }

    private void CountRecoveryDraw()
    {
        if (++_recoveryDraws < RecoveryDraws)
        {
            RequestFrame();
            return;
        }
        _recoveryDraws = 0;
        _health.RaiseRecovered();
    }

    /// <summary>Takes the pointer records gathered since the last frame now
    /// instead of in the next one. A page call that reads or sets what a
    /// drag moves asks for it first: the helm's drag came before the call,
    /// and would otherwise be missing from it or be played over it. A gesture
    /// handler that throws is logged: the call goes on with what the input
    /// did until then.</summary>
    public void TakeInput()
    {
        try { ProcessInput(); }
        catch (Exception ex) { _logger.LogHandledError("[gl] a gesture handler failed on the input before a page call", ex); }
    }

    private void ProcessInput()
    {
        var batch = _pointers.AsSpan(0, _pointerLength);
        var hovers = batch[_hoverFrom..];
        // Emptied first: a handler's own page call finds nothing to take.
        _pointerLength = 0;
        _hoverFrom = 0;
        TrackHover(hovers);
        Gestures.Process(batch);
    }

    // Only a mouse hovers: a finger never does, and a pen held over the glass
    // is about to draw or drag.
    private void TrackHover(ReadOnlySpan<double> batch)
    {
        for (int i = 0; i + PointerBatch.Stride <= batch.Length; i += PointerBatch.Stride)
        {
            var r = batch.Slice(i, PointerBatch.Stride);
            if (r[PointerBatch.Kind] != (double)PointerKind.Mouse) continue;
            double type = r[PointerBatch.Type];
            ScreenPoint? hover = _hover;
            if (type == (double)PointerEventType.Move && r[PointerBatch.Buttons] == 0) hover = new ScreenPoint(r[PointerBatch.X], r[PointerBatch.Y]);
            else if (type == (double)PointerEventType.Down) hover = null;
            if (hover != _hover)
            {
                _hover = hover;
                _hoverChanged = true;
            }
        }
    }

    private void Upload()
    {
        var changes = Scene.TakeChanges();
        if (changes.IsEmpty) return;
        var removals = changes.Removals;
        int removed = 0;
        try
        {
            // Removals first (they never share a handle with an upsert).
            for (; removed < removals.Length; removed++) _bridge.RemoveBatch(removals[removed].Value);
            foreach (var b in changes.Upserts)
                _bridge.UploadBatch(b.Handle.Value, b.Kind, b.Slot, b.CoverageGroup, b.Origin, b.VertexBytes);
            foreach (var b in changes.Moves) _bridge.MoveBatch(b.Handle.Value, b.Origin);
            if (changes.DrawOrderChanged)
            {
                var order = Scene.InDrawOrder();
                if (_drawOrder.Length < order.Length) _drawOrder = new int[Math.Max(order.Length, _drawOrder.Length * 2)];
                for (int i = 0; i < order.Length; i++) _drawOrder[i] = order[i].Handle.Value;
                Debug.Assert(GroupsAreContiguous(order), "a coverage group is split in the draw order (FakeGlBridge checks it in every test build)");
                _bridge.SetDrawOrder(_drawOrder.AsSpan(0, order.Length));
            }
        }
        catch
        {
            // The changes were taken: what did not reach the renderer goes
            // again on the next frame, every batch and the draw order
            // (MarkAllDirty) and the removals not yet made, so nothing is
            // lost and no GPU buffer leaks.
            Scene.RequeueRemovals(removals[removed..]);
            Scene.MarkAllDirty();
            _dirty = true;
            RequestFrame();
            throw;
        }
        _dirty = true;
    }

    // Each coverage group draws as one run (glDraw.js gives a new group
    // the next depth slice, so a group split by another batch would
    // compete with itself): the draw order sorts a path's chunks together.
    internal static bool GroupsAreContiguous(ReadOnlySpan<SceneBatch> order)
    {
        int previous = SceneBatch.NoCoverage;
        for (int i = 0; i < order.Length; i++)
        {
            int group = order[i].CoverageGroup;
            if (group == SceneBatch.NoCoverage || group == previous)
            {
                previous = group;
                continue;
            }
            for (int j = 0; j < i; j++)
                if (order[j].CoverageGroup == group) return false;
            previous = group;
        }
        return true;
    }

    /// <summary>Arms the one wake timer for the earliest of the frame's
    /// <see cref="MapFrame.NextWakeMs"/>, the stages' due work and the tile
    /// stall deadline (raising <see cref="IMapEngineHealth.TilesStalled"/>
    /// once it has passed). The timer is set only for a deadline earlier than
    /// the one it is armed for, from <see cref="IGlBridge.Now"/>, never with a
    /// zero delay; one that fires early is set again for the rest, without a
    /// frame (<see cref="OnWake"/>). No deadline clears it.</summary>
    private void ArmWake(double t, double? stagesAt)
    {
        double? wake = Frame.NextWakeMs;
        if (stagesAt is { } l) wake = wake is { } f ? Math.Min(f, l) : l;
        if (Frame.InFlightTiles == 0 || _pageHidden)
        {
            _progressMs = t;
            _stallReported = false;
        }
        else if (!_stallReported)
        {
            double stallAt = _progressMs + StallTimeoutMs;
            if (t >= stallAt)
            {
                _stallReported = true;
                _health.RaiseTilesStalled();
            }
            else wake = wake is { } w ? Math.Min(w, stallAt) : stallAt;
        }
        _wakeDueMs = wake;
        if (wake is { } due)
        {
            if (!(_armedWakeMs <= due)) SetTimer(due);
        }
        else if (_armedWakeMs is not null)
        {
            _armedWakeMs = null;
            _bridge.ClearWake();
        }
    }

    /// <summary>The deadline the last frame left; the timer may fire
    /// before it (tests).</summary>
    internal double? WakeDueMs => _wakeDueMs;

    // From the clock now, not a frame's timestamp, which trails it by up to
    // a frame. Never zero: a deadline the tick just served must not spin.
    private void SetTimer(double due)
    {
        _armedWakeMs = due;
        _bridge.ArmWake(Math.Max(1, due - _bridge.Now()));
    }

    /// <summary>The wake timer fired: a frame is wanted, or, before the
    /// deadline (it moved away since, or the browser ran the timer early),
    /// the timer again for the rest.</summary>
    public void OnWake(double nowMs)
    {
        if (_disposed) return;
        _armedWakeMs = null;
        if (double.IsFinite(nowMs) && nowMs > _clockMs) _clockMs = nowMs;
        if (_lost)
        {
            OnRestoreDeadline(_clockMs);
            return;
        }
        if (_wakeDueMs is { } due && _clockMs < due) SetTimer(due);
        else RequestFrame();
    }

    // The one wake a lost context keeps: its restore deadline.
    private void ArmRestoreDeadline(double t)
    {
        _restoreDueMs = t + ContextRestoreTimeoutMs;
        _armedWakeMs = _restoreDueMs;
        _bridge.ArmWake(ContextRestoreTimeoutMs);
    }

    // Still lost at the deadline: ask the renderer to restore once, then,
    // a deadline later, give up (the page says so and keeps its instruments).
    private void OnRestoreDeadline(double t)
    {
        // Hidden, the browser may hold the restore back: SetPageHidden
        // starts the deadline again when the page shows.
        if (_pageHidden || _restoreDueMs is not { } due) return;
        if (t < due)
        {
            // A timer the browser ran early.
            _armedWakeMs = due;
            _bridge.ArmWake(Math.Max(1, due - t));
            return;
        }
        if (!_restoreAttempted)
        {
            _restoreAttempted = true;
            _logger.LogWarning("[gl] the WebGL context is still lost after {TimeoutMs} ms; asking for a restore", ContextRestoreTimeoutMs);
            try { _bridge.RestoreContext(); }
            catch (Exception ex) { _logger.LogHandledError("[gl] asking for a context restore failed", ex); }
            if (_lost && !_disposed) ArmRestoreDeadline(t);
            return;
        }
        _restoreDueMs = null;
        _logger.LogHandledError($"[gl] the WebGL context did not come back in {2 * ContextRestoreTimeoutMs:F0} ms");
        _health.RaiseFailed(MapEngineFailure.Stopped);
    }

    public void OnPointer(double type, double pointerId, double x, double y, double dx, double dy,
        double timeMs, double buttons, double kind)
    {
        if (!_mounted || _lost || _disposed) return;
        if (_pointerLength + PointerBatch.Stride > _pointers.Length) return;
        var r = _pointers.AsSpan(_pointerLength, PointerBatch.Stride);
        r[PointerBatch.Type] = type;
        r[PointerBatch.PointerId] = pointerId;
        r[PointerBatch.X] = x;
        r[PointerBatch.Y] = y;
        r[PointerBatch.Dx] = dx;
        r[PointerBatch.Dy] = dy;
        r[PointerBatch.Time] = timeMs;
        r[PointerBatch.Buttons] = buttons;
        r[PointerBatch.Kind] = kind;
        _pointerLength += PointerBatch.Stride;
        RequestFrame();
    }

    public void OnPointerLeave(double nowMs)
    {
        // The moves still waiting for their frame came before it.
        _hoverFrom = _pointerLength;
        if (_hover is null) return;
        _hover = null;
        _hoverChanged = true;
        RequestFrame();
    }

    public void OnCancelInput(double nowMs)
    {
        if (!_mounted || _lost || _disposed) return;
        try { CancelGestures(nowMs); }
        finally
        {
            OnPointerLeave(nowMs);
            RequestFrame();
        }
    }

    // The records before the cancel happened before it; then every pointer
    // goes, ending the interaction (settle, InteractionEnd).
    private void CancelGestures(double nowMs)
    {
        try { ProcessInput(); }
        finally { Gestures.CancelAll(nowMs); }
    }

    public void OnResize(double width, double height, double devicePixelRatio)
    {
        if (_disposed) return;
        Camera.SetViewport(width, height, devicePixelRatio);
        Tiles.MarkRingsStale();
        // A resize moves the bounds; a gesture in progress settles when it
        // ends.
        if (Gestures.IsIdle) Camera.Settle();
        // The backing store changed even when the CSS size did not.
        Redraw();
    }

    public void OnReducedMotion(bool reduced)
    {
        if (_disposed || reduced == ReducedMotion) return;
        ReducedMotion = reduced;
        RequestFrame();
    }

    public void OnZoomButton(double direction)
    {
        if (!_mounted || _lost || _disposed || !double.IsFinite(direction) || direction == 0) return;
        Gestures.CancelMotion();
        ZoomButton?.Invoke(Math.Sign(direction));
        RequestFrame();
    }

    public void OnTileLoaded(int id, int widthPx, int heightPx, int page, int pageLayers, double nowMs)
    {
        if (_lost || _disposed) return;
        Frame.OnTileLoaded(id, widthPx, heightPx, page, pageLayers, nowMs);
        _progressMs = Math.Max(_progressMs, nowMs);
        RequestFrame();
    }

    public void OnTileFailed(int id, int httpStatus, double nowMs)
    {
        if (_lost || _disposed) return;
        // From the renderer it means one thing. Once per tile: it is not
        // asked for again.
        if (httpStatus == TileReply.Unusable)
        {
            if (Frame.TryGetRequested(id, out _)) _logger.LogWarning("[gl] a tile of data over {MaxBytes} bytes is left out", DecodeLimits.MaxBytes);
        }
        else if (httpStatus == 404 && Tiles.HasVector && Frame.TryGetRequested(id, out var key) && Tiles.OfSource(key.Source) is { Style: { } style })
            VectorTiles.OnNotFound(key, style, nowMs);
        Frame.OnTileFailed(id, httpStatus, nowMs);
        _progressMs = Math.Max(_progressMs, nowMs);
        RequestFrame();
    }

    public void OnTileBytesReady(int id, int length, double nowMs)
    {
        if (_lost || _disposed) return;
        if (!Frame.OnTileArrived(id, out var key, nowMs))
        {
            // Nobody wants it: the renderer lets it go.
            _bridge.TakeTileBytes(id, []);
            return;
        }
        byte[] bytes = Vectors.Rent(length);
        bool taken = false;
        try { taken = _bridge.TakeTileBytes(id, bytes.AsSpan(0, length)); }
        finally
        {
            // Asked for again after a while, or it would be in flight for ever.
            if (!taken)
            {
                Vectors.Return(bytes);
                Frame.OnTileFailed(id, 0, nowMs);
            }
            _progressMs = Math.Max(_progressMs, nowMs);
            RequestFrame();
        }
        if (!taken) return;
        // The frame asked for it, so whatever the store has of it is out of date.
        VectorTiles.Drop(key);
        Vectors.Enqueue(key, id, bytes, length);
    }

    public void OnNetworkOnline(double nowMs)
    {
        if (_lost || _disposed) return;
        Frame.OnNetworkOnline(nowMs);
        RequestFrame();
        NetworkOnline?.Invoke();
    }

    /// <summary>
    /// The page was hidden or shown (<c>MapLifetime</c> passes the
    /// browser's <c>visibilitychange</c> on). Shown again, a context still
    /// lost gets a full restore deadline, restore request included; else the
    /// tiles get a full stall window, and the waits after requests that
    /// failed in the background end and those in flight start anew (as on
    /// <see cref="OnNetworkOnline"/>), so the picture sits out neither a
    /// backoff nor a request that hangs. The same state again does
    /// nothing.
    /// </summary>
    public void SetPageHidden(bool hidden)
    {
        if (_disposed || hidden == _pageHidden) return;
        _pageHidden = hidden;
        if (hidden) return;
        _clockMs = Math.Max(_clockMs, _bridge.Now());
        if (_lost)
        {
            _restoreAttempted = false;
            ArmRestoreDeadline(_clockMs);
            return;
        }
        _progressMs = _clockMs;
        _stallReported = false;
        OnNetworkOnline(_clockMs);
    }

    /// <summary>
    /// Rebuilds every GPU resource from the engine's state: the renderer
    /// drops its context on purpose and restores it after the loss event, so
    /// the one restore path (contract §9) runs and the context events are
    /// raised as for a real loss. Returns false when the renderer cannot
    /// (no <c>WEBGL_lose_context</c>) and nothing happened. No-op while lost.
    /// <para>The Map page calls it on <see cref="IMapEngineHealth.TilesStalled"/>
    /// (through <c>MapSession.Reinit</c>; <c>MapEngineRestart</c> checks
    /// the link, the cooldown and edits in progress).</para>
    /// </summary>
    public bool Reinit() => _mounted && !_lost && !_disposed && _bridge.Reinit();

    public void OnContextLost(double nowMs)
    {
        if (_lost || _disposed) return;
        _lost = true;
        _recoveryDraws = 0;
        // The renderer drops a pending animation frame with the context.
        _frameRequested = false;
        _logger.LogWarning("[gl] WebGL context lost at {NowMs} ms; the chart is blank until it is restored", nowMs);
        // Before any handler: one that throws must not cost the chart its
        // way back. It takes the place of the wake armed for a frame.
        ArmRestoreDeadline(Math.Max(_clockMs, double.IsFinite(nowMs) ? nowMs : _clockMs));
        Exception? gestureFailure = null;
        try
        {
            // Fingers on the glass when the context went: the gesture ends and
            // settles (a pinch lands on the zoom step) rather than vanishing.
            CancelGestures(nowMs);
        }
        catch (Exception ex)
        {
            gestureFailure = ex;
            throw;
        }
        finally
        {
            try { EndHover(); }
            catch when (gestureFailure is not null)
            {
                // This one takes its place on the way to the bridge's log.
                _logger.LogHandledError("[gl] a gesture handler failed on the lost WebGL context", gestureFailure);
                throw;
            }
            finally
            {
                if (!_disposed) _health.RaiseContextLost();
            }
        }
    }

    // Ends the hover now: what it opened must not stay on a blank chart.
    private void EndHover()
    {
        bool ends = _hover is not null || _hoverChanged;
        _hover = null;
        _hoverChanged = false;
        if (ends && !_disposed) Raise(HoverChanged, _hover);
    }

    public void OnContextRestored(double nowMs)
    {
        if (!_lost || _disposed) return;
        _lost = false;
        if (_restoreDueMs is not null)
        {
            _restoreDueMs = null;
            _armedWakeMs = null;
            _bridge.ClearWake();
        }
        _restoreAttempted = false;
        if (double.IsFinite(nowMs) && nowMs > _clockMs) _clockMs = nowMs;
        Atlas.Invalidate();
        Scene.MarkAllDirty();
        Frame.Invalidate();
        VectorTiles.OnContextRestored();
        _cameraExport.Invalidate();
        // A bounds handler that throws must cost neither the picture nor the
        // page's word that the chart is back.
        try { Camera.ReportBounds(); }
        finally
        {
            try { Redraw(); }
            finally
            {
                if (!_disposed) _health.RaiseContextRestored();
            }
        }
    }

    public void OnCameraStep(double lat, double lon, double zoom, double bearingDeg)
    {
        if (!_mounted || _disposed || !double.IsFinite(lat) || !double.IsFinite(lon)
            || !double.IsFinite(zoom) || !double.IsFinite(bearingDeg)) return;
        TakeCamera(bearing: true);
        var p = Projection.ToWorld(lat, lon);
        Camera.JumpTo(new WorldPoint(Projection.UnwrapNear(p.X, Camera.Center.X), p.Y), zoom, bearingDeg);
        RequestFrame();
    }

    public void OnCameraEnd()
    {
        if (!_mounted || _disposed) return;
        Camera.Settle();
        RequestFrame();
    }

    // From the camera, not the last drawn frame, so a second move before
    // the next frame adds to the first. A jump, as a program's pan: it
    // leaves follow as it is (MapCamera.JumpTo), unlike a drag.
    public void OnCameraPanBy(double dx, double dy)
    {
        if (!_mounted || _disposed || !double.IsFinite(dx) || !double.IsFinite(dy)) return;
        MoveCamera(static (c, d) => c.JumpTo(c.ScreenToWorld(
            new ScreenPoint(c.ViewportWidth / 2.0 + d.Dx, c.ViewportHeight / 2.0 + d.Dy))), (Dx: dx, Dy: dy));
    }

    public void OnCameraJump(double lat, double lon, double zoom)
    {
        if (!_mounted || _disposed || !double.IsFinite(lat) || !double.IsFinite(lon) || !double.IsFinite(zoom)) return;
        var p = Projection.ToWorld(lat, lon);
        MoveCamera(static (c, v) => c.JumpTo(new WorldPoint(Projection.UnwrapNear(v.P.X, c.Center.X), v.P.Y), v.Zoom),
            (P: p, Zoom: zoom));
    }

    /// <summary>The renderer could not rebuild itself (a restore whose
    /// programs did not compile): the engine draws nothing until a later
    /// restore can.</summary>
    public void OnRendererFailed(double nowMs)
    {
        if (_disposed) return;
        _logger.LogHandledError($"[gl] the renderer failed at {nowMs:F0} ms and cannot draw");
        _health.RaiseFailed(MapEngineFailure.Stopped);
    }

    void IMapFrameSink.SourceAdded(int source, string urlTemplate, TileSourceKind kind) => _bridge.AddSource(source, urlTemplate, kind);

    void IMapFrameSink.SourceRemoved(int source)
    {
        _bridge.RemoveSource(source);
        Tiles.OnSourceRemoved(source);
    }

    void IMapFrameSink.SourceSwapped(int old, int next)
    {
        _bridge.RemoveSource(old);
        Tiles.OnSourceSwapped(old, next);
    }

    void IMapFrameSink.RequestTiles(ReadOnlySpan<int> requests) => _bridge.RequestTiles(requests);

    void IMapFrameSink.CancelTiles(ReadOnlySpan<int> ids)
    {
        VectorTiles.Forget(ids);
        _bridge.CancelTiles(ids);
    }

    void IMapFrameSink.FreeTiles(ReadOnlySpan<int> ids)
    {
        VectorTiles.Forget(ids);
        _bridge.FreeTiles(ids);
    }

    void IMapFrameSink.DrawChanged(ChartTiles chart) => Tiles.OnDrawChanged(chart);

    private void OnRecognized(GestureEvent e) => Raise(Gesture, e);

    // Raises an input event, its handlers' equal hit tests shared (HitTest).
    // An event raised inside another's handler keeps its own shared test; the
    // outer one asks anew afterwards.
    private void Raise<T>(Action<T>? handlers, T e)
    {
        if (handlers is null) return;
        bool outer = _raising;
        _raising = true;
        _eventQuery = null;
        try { handlers(e); }
        finally
        {
            _raising = outer;
            _eventQuery = null;
        }
    }

    private void OnBoundsChanged(GeoBounds bounds) => Tiles.MarkRingsStale();

    /// <summary>Stops the loop, disconnects the renderer's events and
    /// releases the renderer, also when the mount threw. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Labels?.Dispose();
        Gestures.Recognized -= OnRecognized;
        Camera.BoundsChanged -= OnBoundsChanged;
        _mounted = false;
        if (!_mountAttempted) return;
        _bridge.ClearWake();
        _bridge.Disconnect();
        _bridge.Unmount();
    }
}
