using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Ais;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Ais;

/// <summary>
/// The AIS targets on the chart (<see cref="IAisLayer"/>):
/// <see cref="OnaPlotter.Services.Map.AisLayerController"/>'s pushes go to an
/// <see cref="AisScene"/>, which keeps the protocol (a full
/// snapshot always applies, a delta only on the sequence held, and a refusal
/// answers false so the controller resends a snapshot), and the scene is
/// drawn:
/// <list type="bullet">
/// <item>trails (<see cref="AisTrails"/>), then COG vectors and CPA overlays
/// (<see cref="AisLines"/>), then crosses, markers and the animated beacons
/// and pulse rings (<see cref="AisMarkers"/>);</item>
/// <item>labels through the placer (<see cref="AisLabelCandidates"/>, an
/// <see cref="OnaPlotter.Engine.Map.Labels.ILabelSource"/> whose Danger prefix holds every distress
/// beacon and CPA alarm, so those are never hidden), drawn from the label
/// atlas with their leaders (<see cref="PlacedLabelBatch"/>): a name rides
/// on its marker as drawn this frame and fades with it
/// (<see cref="IPlacedLabelStyle"/>);</item>
/// <item>hits (<see cref="IHitSource"/>): a marker or cross in
/// <see cref="SceneSlot.Icons"/>, the closest-approach segment in
/// <see cref="SceneSlot.CpaOverlays"/>; <see cref="TryResolveHit"/> names
/// the vessel.</item>
/// </list>
/// Nothing is drawn above <see cref="SceneSlot.Icons"/> but the labels, which
/// stay under an active MOB (<c>WaypointLayer.MobOrder</c>).
/// <para><b>Frame.</b> A push only applies the payload and asks for a frame.
/// The Layers stage takes the scene's changes, brings the trails of the
/// vessels whose trail changed up to date, rebuilds the label candidates (for
/// the harbour mode, the labels toggle, the open warning chip and the zoom,
/// read while no gesture runs) and rewrites the markers and lines when a
/// target moved or changed, the sprites were rebuilt, the camera shows a
/// target in another world copy or the origin moved; the animated targets are
/// rewritten every frame while one is in view, unless the system asks for
/// less motion, and while every ring in view has faded out the engine rests
/// until the next one starts (<see cref="IWakeSource"/>). The Labels stage
/// draws what the placer placed. A frame with no push, no change and nothing
/// animating writes nothing.</para>
/// <para><b>Origin.</b> Every batch is written relative to one origin near
/// the camera (<see cref="CameraOrigin"/>), so a target stays exact on
/// screen at any zoom; when it moves, everything is written again.</para>
/// <para><b>Theme and motion.</b> The colours follow the theme
/// (<see cref="AisColors"/>). Whether the system asks for less motion is read
/// at start and with every push taken, so a change of the setting applies
/// within a push.</para>
/// <para><b>Warning chips.</b> A CPA-warning chip shows while the mouse
/// hovers the warning's segment or crosses, and from a tap on them until a
/// tap lands elsewhere; a hover never shuts a chip a tap opened, and a target
/// that leaves the warning band takes its chip with it. An alarm's chip
/// always shows.</para>
/// <para>Popups are the popup host's: a hit names its vessel
/// (<see cref="TryResolveHit"/>) and a focus raises
/// <see cref="VesselFocused"/>. Every per-frame and per-push path allocates
/// nothing in steady state.</para>
/// </summary>
public sealed class AisLayer : IAisLayer, IHitSource, IFrameStage, IWakeSource, IPlacedLabelStyle, IOwnPositionListener, IDisposable
{
    /// <summary>Draw order of the labels in <see cref="SceneSlot.Labels"/>
    /// (under an active MOB) and of the leaders in
    /// <see cref="SceneSlot.CpaOverlays"/> (over the lines).</summary>
    public const int LabelOrder = 2;

    /// <summary>A leader's width, CSS px.</summary>
    public const float LeaderWidthPx = 1.5f;

    private readonly GlEngineHost _host;
    private readonly CameraAnimator _animator;
    private readonly ILogger _logger;
    private readonly AisColors _colors;
    private readonly AisMarkers _markers;
    private readonly AisLines _lines;
    private readonly AisTrails _trails;
    private readonly PlacedLabelBatch _labels;
    private readonly CameraOrigin _origin = new();
    private readonly LabelsStage _labelsStage;
    private readonly Action<GestureEvent> _onGesture;
    private readonly Action<ScreenPoint?> _onHover;

    private LogGate _malformed = LogGate.UntilRecovered();
    private readonly IMarkNames[] _marks;
    private bool _harborMode;
    private bool _labelsVisible = true;
    private double _labelZoom;
    // What is due is marked done after it was done: a frame that fails is
    // run again.
    private bool _geometryDirty;
    // Every trail is to be written, not only what changed: a new origin, or
    // a frame that failed after it took the scene's changes.
    private bool _trailsDirty;
    // The own fix the own projections start at.
    private WorldPoint? _boat;
    // The lines alone need rewriting (a new own fix): the markers stand.
    private bool _linesDirty;
    private long _spriteVersion = -1;
    private long _cameraVersion = -1;
    // The warning target whose chip a tap opened, and the one the mouse is on.
    private string? _pinnedChip;
    private string? _hoveredChip;
    // When the next alarm ring starts, while those in view have faded out
    // and nothing else moves.
    private double? _nextPulse;
    private bool _disposed;

    /// <param name="host">The chart's engine.</param>
    /// <param name="glyphs">The engine's label atlas, which draws the labels.</param>
    /// <param name="animator">The chart's camera animations, which a focus glides by.</param>
    /// <param name="logger">Where refused pushes and skipped entries are reported.</param>
    /// <param name="time">The clock of the scene's data ages; the system
    /// clock when null.</param>
    /// <param name="marks">The marks whose names the labels toggle and harbour
    /// mode hide with the vessels'.</param>
    public AisLayer(GlEngineHost host, GlyphAtlas glyphs, CameraAnimator animator, ILogger logger, TimeProvider? time = null,
        IReadOnlyList<IMarkNames>? marks = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _animator = animator ?? throw new ArgumentNullException(nameof(animator));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _marks = marks is null ? [] : [.. marks];
        Scene = new AisScene(time ?? TimeProvider.System, logger);
        Candidates = new AisLabelCandidates(Scene);
        _colors = new AisColors(host, OnColors);
        _markers = new AisMarkers(host.Scene, host.Atlas);
        _markers.AddFixedSprites(_colors);
        _markers.ReducedMotion = host.Bridge.PrefersReducedMotion();
        _lines = new AisLines(host.Scene);
        _trails = new AisTrails(host.Scene);
        _labels = new PlacedLabelBatch(host, glyphs, Candidates, LabelOrder, LeaderWidthPx, _colors.AlarmLine, this);
        _labelsStage = new LabelsStage(this);
        _labelZoom = host.Camera.Zoom;
        _onGesture = OnGesture;
        _onHover = OnHover;

        host.Gesture += _onGesture;
        host.HoverChanged += _onHover;
        host.AddStage(FramePhase.Layers, this);
        host.AddStage(FramePhase.Labels, _labelsStage);
        host.AddWakeSource(this);
        host.AddHitSource(this);
        host.AddLabelSource(Candidates);
    }

    /// <summary>The AIS picture as the pushes left it.</summary>
    public AisScene Scene { get; }

    /// <summary>The labels the placer reads.</summary>
    public AisLabelCandidates Candidates { get; }

    /// <summary>The Signal K server the popups' flag images come
    /// from.</summary>
    public string? SignalKBaseUrl { get; private set; }

    /// <summary>The parts and their batches (tests).</summary>
    internal AisMarkers Markers => _markers;
    internal AisLines Lines => _lines;
    internal AisTrails Trails => _trails;
    internal PlacedLabelBatch Labels => _labels;
    internal WorldPoint Origin => _origin.Value;

    // --- IAisLayer -------------------------------------------------------------------------

    /// <summary>Applies the push to the scene (<see cref="AisScene.Apply"/>)
    /// and answers whether it was taken; false (a delta on a base the scene
    /// does not hold, a vessel unknown to it, a malformed update) makes the
    /// controller send a full snapshot. Never throws: a push that fails is
    /// logged once until one is taken again.</summary>
    public bool UpdateAisTargets(AisUpdatePayload update)
    {
        if (_disposed || update is null) return false;
        AisUpdateResult result;
        try
        {
            result = Scene.Apply(update);
        }
        catch (Exception ex)
        {
            // A push must never take the page down; the snapshot that
            // answers a refusal starts the picture afresh.
            if (_malformed.ShouldLog()) _logger.LogWarning(ex, "[map] AIS update {Seq} refused: {Reason}", update.Seq, ex.Message);
            return false;
        }
        if (result == AisUpdateResult.UnknownVessel && _malformed.ShouldLog())
            _logger.LogWarning("[map] AIS update {Seq} refused: a vessel the chart does not hold came without its identity", update.Seq);
        if (result != AisUpdateResult.Accepted) return false;
        _malformed.Recover();
        _markers.ReducedMotion = _host.Bridge.PrefersReducedMotion();
        _host.RequestFrame();
        return true;
    }

    public void SetAisLabelsVisible(bool visible)
    {
        _labelsVisible = visible;
        ShowMarkNames();
        _host.RequestFrame();
    }

    public void SetHarborMode(bool enabled)
    {
        _harborMode = enabled;
        ShowMarkNames();
        _host.RequestFrame();
    }

    private void ShowMarkNames()
    {
        foreach (var marks in _marks) marks.SetNamesShown(_labelsVisible && !_harborMode);
    }

    /// <summary>Centres the camera on the vessel and raises
    /// <see cref="VesselFocused"/> (its popup opens); false when the chart does not hold it.</summary>
    public bool FocusVessel(string context)
    {
        if (_disposed || context is null || !Scene.TryGetSlot(context, out int slot)) return false;
        // Through the animator: it eases to a near vessel, and lands on the
        // zoom a running move goes to, where a jump would stop between two
        // zoom steps.
        _animator.PanTo(WorldWrap.NearView(Scene.Positions[slot], _host.Camera));
        VesselFocused?.Invoke(context);
        return true;
    }

    /// <summary>A vessel was focused (<see cref="FocusVessel"/>): the
    /// popup host opens its popup.</summary>
    public event Action<string>? VesselFocused;

    /// <summary>The own fix, where every own CPA projection starts; null
    /// while there is none or it is stale, and then none is drawn. The own-ship layer feeds it with every fix.
    /// A new fix rewrites the lines alone, and only while an overlay has an
    /// own CPA point; an unchanged one costs nothing.</summary>
    public void SetBoatPosition(double? lat, double? lon)
    {
        WorldPoint? boat = lat is double la && lon is double lo && double.IsFinite(la) && double.IsFinite(lo)
            ? Projection.ToWorld(la, lo)
            : null;
        if (_disposed || boat == _boat) return;
        _boat = boat;
        // A drawn projection moves; an overlay with an own CPA point and
        // no projection yet (no fix before) gets one.
        if (!_lines.DrewOwnProjection && !HasOwnCpaOverlay()) return;
        _linesDirty = true;
        _host.RequestFrame();
    }

    private bool HasOwnCpaOverlay()
    {
        var overlays = Scene.CpaOverlays;
        var hasOwn = Scene.HasOwnCpaPoint;
        for (int slot = 0; slot < Scene.SlotCount; slot++)
            if (Scene.IsLive(slot) && overlays[slot] != AisCpaOverlay.None && hasOwn[slot]) return true;
        return false;
    }

    public void SetSignalKBaseUrl(string url)
    {
        SignalKBaseUrl = url;
    }

    // --- Hits --------------------------------------------------------------------------------

    public void Test(HitTester tester)
    {
        _markers.Test(tester, Scene);
        _lines.Test(tester, Scene, _markers.Generations);
    }

    /// <summary>The vessel and the part a hit landed on, or false when the
    /// hit is not this layer's or its vessel has left.</summary>
    public bool TryResolveHit(in HitResult hit, out string context, out AisHitPart part)
    {
        context = "";
        part = default;
        if (!hit.IsHit) return false;
        var batch = hit.Target.Batch;
        if (batch != _markers.Markers && batch != _markers.Animated && batch != _markers.Crosses && batch != _lines.Overlays)
            return false;
        if (!AisHitKey.TryResolve(Scene, hit.Target.Key, out int slot, out part)) return false;
        context = Scene.Context(slot);
        return true;
    }

    // --- Labels ------------------------------------------------------------------------------

    /// <summary>A name or a symbol rides on its marker as drawn this frame
    /// and a name fades with it; a CPA chip, anchored on its segment, stays
    /// as placed and opaque.</summary>
    void IPlacedLabelStyle.Style(in PlacedLabel label, ref WorldPoint anchor, ref Rgba tint)
    {
        if (!Candidates.TryResolve(label.Key, out int slot, out var kind) || kind == AisLabelKind.CpaChip) return;
        var generations = _markers.Generations;
        if (slot < generations.Length && generations[slot] == Scene.Generation(slot)) anchor = _markers.Drawn[slot];
        if (kind == AisLabelKind.Name) tint = Rgba.White.WithOpacity(Scene.Opacities[slot]);
    }

    /// <summary>When the next alarm ring starts, while no frame is due
    /// before it.</summary>
    double? IWakeSource.NextWakeMs => _nextPulse;

    // --- Frame -------------------------------------------------------------------------------

    // The Layers phase.
    void IFrameStage.Run(double t)
    {
        var camera = _host.Camera;
        // The origin first: the changes below are written relative to it.
        if (camera.Version != _cameraVersion)
        {
            if (_origin.Update(camera)) _geometryDirty = _trailsDirty = true;
            else if (_markers.CopiesMoved(Scene, camera)) _geometryDirty = true;
            _cameraVersion = camera.Version;
        }
        ApplyChanges();
        _trails.Cull(camera);
        // Names follow the zoom once it rests: no finger is on it and no
        // animated zoom is under way.
        if (_host.Gestures.IsIdle && _animator.TargetZoom == camera.Zoom) _labelZoom = camera.Zoom;
        Candidates.Rebuild(new AisLabelView(_harborMode, _labelsVisible, _labelZoom, _hoveredChip ?? _pinnedChip));
        long sprites = _host.Atlas.Version;
        if (_geometryDirty || sprites != _spriteVersion)
        {
            _markers.Write(Scene, Candidates, _colors, camera, _origin.Value);
            _lines.Write(Scene, _markers.Drawn, _colors, _origin.Value, _boat);
            // The labels ride on the markers just written.
            _labels.Invalidate();
            _geometryDirty = _linesDirty = false;
            _spriteVersion = sprites;
        }
        else if (_linesDirty)
        {
            _lines.Write(Scene, _markers.Drawn, _colors, _origin.Value, _boat);
            _linesDirty = false;
        }
        double? pulse = _markers.WriteAnimated(t, Scene, camera);
        if (pulse <= t) _host.RequestPulseFrame(t);
        _nextPulse = pulse > t ? pulse : null;
    }

    // The scene's changes since the last frame: removals, then the
    // vessels that changed.
    private void ApplyChanges()
    {
        var changes = Scene.TakeChanges();
        if (changes.IsEmpty && !_trailsDirty) return;
        foreach (ref readonly var removed in changes.Removed)
        {
            if (string.Equals(removed.Context, _pinnedChip, StringComparison.Ordinal)) _pinnedChip = null;
            if (string.Equals(removed.Context, _hoveredChip, StringComparison.Ordinal)) _hoveredChip = null;
        }
        const AisSceneChange drawn = AisSceneChange.Added | AisSceneChange.Position | AisSceneChange.Appearance
            | AisSceneChange.Cpa;
        bool geometry = !changes.Removed.IsEmpty;
        var overlays = Scene.CpaOverlays;
        foreach (ref readonly var c in changes.Changed)
        {
            if (c.What.Has(drawn)) geometry = true;
            // A chip opened on a warning shuts when the target leaves the band.
            if (c.What.Has(AisSceneChange.Cpa) && overlays[c.Slot] != AisCpaOverlay.Warn)
            {
                string context = Scene.Context(c.Slot);
                if (string.Equals(context, _pinnedChip, StringComparison.Ordinal)) _pinnedChip = null;
                if (string.Equals(context, _hoveredChip, StringComparison.Ordinal)) _hoveredChip = null;
            }
        }
        if (geometry) _geometryDirty = true;
        WriteTrails(changes);
    }

    // The trails that changed, or all of them.
    private void WriteTrails(in AisSceneChanges changes)
    {
        bool all = _trailsDirty;
        _trailsDirty = true;
        if (all)
        {
            for (int slot = 0; slot < Scene.SlotCount; slot++)
            {
                if (Scene.IsLive(slot)) _trails.Update(slot, Scene.Trail(slot), 0, _origin.Value);
                else _trails.Remove(slot);
            }
        }
        else
        {
            foreach (ref readonly var removed in changes.Removed) _trails.Remove(removed.Slot);
            foreach (ref readonly var c in changes.Changed)
                if (c.What.Has(AisSceneChange.Trail)) _trails.Update(c.Slot, Scene.Trail(c.Slot), c.TrailChangedFrom, _origin.Value);
        }
        _trailsDirty = false;
    }

    // The Labels phase: the labels the placer placed.
    private void RunLabels() => _labels.Write(_origin.Value);

    private void OnColors()
    {
        _markers.AddFixedSprites(_colors);
        _labels.LeaderColor = _colors.AlarmLine;
        _geometryDirty = true;
    }

    // A tap on a warning's segment or crosses opens its chip; a tap anywhere
    // else shuts the chip a tap opened.
    private void OnGesture(GestureEvent e)
    {
        if (e.Kind != GestureKind.Tap) return;
        var warning = WarningAt(e.Position, e.Pointer);
        if (string.Equals(warning, _pinnedChip, StringComparison.Ordinal)) return;
        _pinnedChip = warning;
        _host.RequestFrame();
    }

    // The mouse over a warning's segment or crosses opens its chip while it
    // stays there. The host raises this only when the hover moved.
    private void OnHover(ScreenPoint? at)
    {
        var warning = at is { } p ? WarningAt(p, PointerKind.Mouse) : null;
        if (string.Equals(warning, _hoveredChip, StringComparison.Ordinal)) return;
        _hoveredChip = warning;
        _host.RequestFrame();
    }

    // The warning target whose segment or crosses are under the pointer, or
    // null. The crosses count too: they sit at the segment's ends, in a
    // higher slot, and would otherwise take every tap on a short segment.
    private string? WarningAt(ScreenPoint at, PointerKind pointer)
    {
        var hit = _host.HitTest(at, pointer);
        return TryResolveHit(hit, out var context, out var part) && part != AisHitPart.Marker
            && Scene.TryGetSlot(context, out int slot) && Scene.CpaOverlays[slot] == AisCpaOverlay.Warn ? context : null;
    }

    /// <summary>Leaves the frame, the hits and the placer, and takes every
    /// batch out of the scene. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.Gesture -= _onGesture;
        _host.HoverChanged -= _onHover;
        _host.RemoveStage(FramePhase.Layers, this);
        _host.RemoveStage(FramePhase.Labels, _labelsStage);
        _host.RemoveWakeSource(this);
        _host.RemoveHitSource(this);
        _host.RemoveLabelSource(Candidates);
        _markers.Destroy();
        _lines.Destroy();
        _trails.Destroy();
        _labels.Dispose();
        _colors.Dispose();
    }

    private sealed class LabelsStage(AisLayer layer) : IFrameStage
    {
        public void Run(double t) => layer.RunLabels();
    }
}
