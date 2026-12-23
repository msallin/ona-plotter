using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Services.Js;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Anchor;

/// <summary>
/// The anchor watch on the GL chart (<see cref="IMapAnchorJs"/>), after the
/// Leaflet chart's <c>anchorLayer.js</c>: the pin, the alarm circle, the
/// rode line from the boat, the swing trail, the "Radius not set" label and
/// the move handle. How each looks in each state is <see cref="AnchorLook"/>;
/// what draws them is <see cref="AnchorFigures"/> and <see cref="TrailLines"/>.
///
/// <para><b>State, not commands.</b> The facade's calls set the layer's
/// state (the anchor, its radius, incomplete, previewing, raising, move
/// mode, the boat's fix) and the look follows from the state, written in
/// the next frame's <see cref="FramePhase.Layers"/> stage; each call marks
/// only the figures it changes. Leaflet restyles in place, so a sequence
/// can leave a look its state does not have (arming during a raise loses
/// its dim there); here the look is always the state's. A
/// <see cref="SetAnchorAsync"/> starts a new watch, as Leaflet's
/// <c>clearAnchor</c> then draw does: not raising, no preview, no move
/// mode, a new trail. An anchor without a usable radius (not finite, not
/// above 0) is drawn unarmed: the incomplete look and label, never an
/// armed pin without its circle.</para>
///
/// <para><b>The alarm look.</b> The armed circle turns
/// <c>--map-anchor-drag</c> when the boat's last fresh fix lies outside it
/// (great-circle distance over the radius drawn), measured whenever the
/// fix, the radius, the anchor or the armed state changes; an unarmed
/// anchor's placeholder radius is never measured against. A stale fix
/// (the own-ship layer sends null) takes the rode line off, as nothing
/// starts at a stale fix (contract §10.3), and the circle keeps its answer
/// for the last fresh fix, as Leaflet's does for its last fix. Before any
/// fresh fix the circle is drawn as inside, as Leaflet's is. The circle is
/// only the chart's picture: the anchor alarm itself is the app's and the
/// server's, whatever this layer draws.</para>
///
/// <para><b>Moving the anchor.</b> In move mode a primary press on the
/// drawn handle (the top of the hit test, <see cref="SceneSlot.EditHandles"/>)
/// takes the pointer (<see cref="GestureRecognizer.TryCapture"/>); from its
/// <see cref="GestureKind.DragStart"/> the anchor follows the pointer at the
/// screen offset it took the handle at, so on a turned chart it lands under
/// the finger. A camera move during the drag (follow, a turn) keeps the
/// anchor where it is on the chart until the pointer next moves, so a lost
/// lift never lets the camera carry it off. The moved position the page
/// reads (<see cref="GetAnchorMovedLatLngAsync"/>) is null until the helm
/// drags, then the anchor as drawn; reading it ends a drag under way, so
/// what the page commits is what stays drawn. A cancelled drag (blur, a lost context) keeps where it was
/// dragged to, as Leaflet's marker does. Leaving move mode ends a drag; a
/// drag the page never read is not left on the chart: the anchor goes back
/// where the page last placed it (<see cref="SetAnchorAsync"/>,
/// <see cref="SetAnchorPositionAsync"/>), while one it read (and committed)
/// stays until the page next places the anchor. A server move
/// under an open move (<see cref="SetAnchorPositionAsync"/>) takes the
/// handle along and drops the drag.</para>
///
/// <para><b>Resets.</b> Everything is the layer's state: a lost and
/// restored context re-uploads the scene and the rebuilt atlas rewrites the
/// pin and the handle, so the watch, a preview circle and a dragged anchor
/// come back as they were, and a call while the context is lost is drawn in
/// the first frame after it. The GL chart needs no re-push from the page
/// after a restore; one would start a new watch (a new trail, no move
/// mode).</para>
///
/// <para><b>Costs.</b> A fix rewrites the line, and the trail's newest
/// record when it changed; an unchanged fix costs a timestamp compare (and
/// asks for a frame only when the trail sampled or trimmed). Pans
/// write nothing; a change of world copy re-sets the batches at the new
/// origin; a drag move re-sets the pin, circle, line and handle and offers
/// the label again only when it has one. Nothing allocates per frame, per
/// fix or per drag move once the buffers have grown. Not thread safe: the
/// frame, the page's calls and the fixes share the one WASM thread.</para>
/// </summary>
public sealed class AnchorLayer : IMapAnchorJs, IFrameStage, ILabelSource, IOwnPositionListener, IDisposable
{
    /// <summary>Draw order of the "Radius not set" label in
    /// <see cref="SceneSlot.Labels"/>.</summary>
    public const int LabelOrder = 150;

    /// <summary>A moved label's leader, CSS px.</summary>
    public const float LeaderWidthPx = 1.5f;

    private const long IncompleteKey = 1;

    private readonly GlEngineHost _host;
    private readonly TimeProvider _clock;
    private readonly AnchorFigures _figures;
    private readonly PlacedLabelBatch _labels;
    private readonly LabelStage _labelStage;
    private readonly Hits _hits;
    private readonly SwingTrail _trail;
    private readonly Action<GestureEvent> _onGesture;
    private readonly LabelCandidate[] _candidates = new LabelCandidate[1];
    private int _candidateCount;
    private long _labelVersion;

    // The watch: where it is drawn, and where the page last placed it.
    private bool _set;
    private double _lat, _lon;
    private WorldPoint _world;
    private WorldPoint _drawn;
    private double _placedLat, _placedLon;
    private double _radiusMeters;
    private bool _incomplete;
    private bool _previewing;
    private bool _raising;
    private PinLook _pinEdge = PinLook.Fresh;
    private bool? _inside;

    // The boat's fresh fix (the rode line), and the last fresh one (the
    // alarm look).
    private (double Lat, double Lon)? _boat;
    private (double Lat, double Lon)? _lastFix;

    // Move mode and the drag.
    private bool _moveMode;
    // Dragged since the page last placed the anchor. Only in move mode.
    private bool _dragged;
    // Dragged, and the page has not read the moved position since: a drag
    // nobody committed.
    private bool _unread;
    private int _dragPointer;
    private bool _dragCaptured;
    private ScreenPoint _dragOffset;

    private readonly ThemeColors _colors;
    // By PinLook and whether it is being raised.
    private readonly AtlasSprite[] _pinSprites = new AtlasSprite[6];
    private readonly int _handleShadow, _handleDisc, _handleDot;

    private bool _pinDirty, _ringDirty, _lineDirty, _trailDirty, _handleDirty;
    private int _ringSegments = CircleFigure.MinSegments;
    private long _cameraVersion = -1;
    private long _atlasVersion = -1;
    private bool _disposed;

    /// <param name="host">The chart's engine, which places labels.</param>
    /// <param name="glyphs">The label atlas attached to it.</param>
    /// <param name="clock">The monotonic clock of the swing trail's samples
    /// (the system's when null).</param>
    /// <exception cref="InvalidOperationException">The host places no labels.</exception>
    public AnchorLayer(GlEngineHost host, GlyphAtlas glyphs, TimeProvider? clock = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _clock = clock ?? TimeProvider.System;
        _trail = new SwingTrail(_clock.TimestampFrequency);
        _figures = new AnchorFigures(host.Scene);
        _labelStage = new LabelStage(this);
        _hits = new Hits(this);
        _onGesture = OnGesture;
        // Every sprite is in the atlas before a watch needs it, so a state
        // change draws in its frame, not after a rebuild.
        _colors = new ThemeColors(host, OnColors, AnchorLook.OkToken, AnchorLook.DragToken);
        for (int i = 0; i < _pinSprites.Length; i++) _pinSprites[i] = new AtlasSprite(host.Atlas);
        AskPins();
        _handleShadow = host.Atlas.Sprite(AnchorLook.HandleShadow);
        _handleDisc = host.Atlas.Sprite(AnchorLook.HandleDisc);
        _handleDot = host.Atlas.Sprite(AnchorLook.HandleDot);
        _labels = new PlacedLabelBatch(host, glyphs, this, LabelOrder, LeaderWidthPx, AnchorLook.Amber);

        host.Gesture += _onGesture;
        host.AddLabelSource(this);
        host.AddStage(FramePhase.Layers, this);
        host.AddStage(FramePhase.Labels, _labelStage);
        host.AddHitSource(_hits);
    }

    /// <summary>The batches (tests).</summary>
    internal AnchorFigures Figures => _figures;

    /// <summary>The label batches (tests).</summary>
    internal PlacedLabelBatch Labels => _labels;

    /// <summary>The swing trail (tests).</summary>
    internal SwingTrail Trail => _trail;

    /// <summary>Whether a watch is drawn (tests).</summary>
    internal bool IsSet => _set;

    /// <summary>The anchor's position as drawn now (tests).</summary>
    internal (double Lat, double Lon) Position => (_lat, _lon);

    /// <summary>The circle as it is drawn now (tests).</summary>
    internal RingStyle RingLook => AnchorLook.Ring(Unarmed, _previewing, _raising, _inside, Ok, _colors[1]);

    long ILabelSource.LabelVersion => _labelVersion;

    ReadOnlySpan<LabelCandidate> ILabelSource.LabelCandidates => _candidates.AsSpan(0, _candidateCount);

    int ILabelSource.DangerCount => _candidateCount;

    // Not armed: marked incomplete, or without a radius to watch.
    private bool Unarmed => _incomplete || !IsRadius(_radiusMeters);

    private Rgba Ok => _colors[0];

    private static bool IsRadius(double meters) => double.IsFinite(meters) && meters > 0;

    // --- IMapAnchorJs -----------------------------------------------------------------------

    /// <summary>A new watch at the position with the radius, in the
    /// incomplete look when <paramref name="incomplete"/> (or without a
    /// usable radius). A position that is not finite clears the watch and
    /// draws none: no circle is better than one in the wrong place.</summary>
    public Task SetAnchorAsync(double lat, double lon, double radiusMeters, bool incomplete)
    {
        if (_disposed) return Task.CompletedTask;
        _host.TakeInput();
        Clear();
        if (double.IsFinite(lat) && double.IsFinite(lon))
        {
            _set = true;
            _radiusMeters = radiusMeters;
            _incomplete = incomplete;
            _pinEdge = incomplete ? PinLook.Incomplete : PinLook.Fresh;
            Place(lat, lon);
            _placedLat = lat;
            _placedLon = lon;
            if (_boat is { } b) _trail.Add(b.Lat, b.Lon, _clock.GetTimestamp());
            Measure();
        }
        _pinDirty = _ringDirty = _lineDirty = _trailDirty = _handleDirty = true;
        if (!_set) _figures.RemoveAll();
        OfferLabel();
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    public Task ClearAnchorAsync()
    {
        if (_disposed) return Task.CompletedTask;
        _host.TakeInput();
        Clear();
        _figures.RemoveAll();
        OfferLabel();
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    public Task SetAnchorRaisingAsync(bool raising)
    {
        if (_disposed || !_set || raising == _raising) return Task.CompletedTask;
        _raising = raising;
        _pinDirty = _ringDirty = _lineDirty = true;
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    /// <summary>The circle's radius; on an incomplete anchor a preview,
    /// which shows the amber circle. A radius that is not finite or not
    /// above 0 is ignored.</summary>
    public Task UpdateAnchorRadiusAsync(double radiusMeters)
    {
        if (_disposed || !_set || !IsRadius(radiusMeters)) return Task.CompletedTask;
        bool unarmed = Unarmed;
        _radiusMeters = radiusMeters;
        if (_incomplete) _previewing = true;
        _ringDirty = true;
        if (unarmed != Unarmed) ArmedChanged();
        Measure();
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    /// <summary>The incomplete look on or off; either ends a preview.</summary>
    public Task SetAnchorIncompleteAsync(bool incomplete)
    {
        if (_disposed || !_set) return Task.CompletedTask;
        _incomplete = incomplete;
        _previewing = false;
        _pinEdge = incomplete ? PinLook.Incomplete : PinLook.Armed;
        ArmedChanged();
        Measure();
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    /// <summary>Move mode: the handle on the pin. Off takes the handle away,
    /// ends a drag and puts a drag the page never read back where the page
    /// last placed the anchor. Idempotent.</summary>
    public Task SetAnchorMoveModeAsync(bool enable)
    {
        if (_disposed || !_set || enable == _moveMode) return Task.CompletedTask;
        _host.TakeInput();
        _moveMode = enable;
        if (!enable)
        {
            EndDrag();
            if (_unread) MoveTo(_placedLat, _placedLon);
            _dragged = false;
            _unread = false;
        }
        _handleDirty = true;
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    /// <summary>Moves the watch without starting a new one (the trail
    /// stays) and makes it where the page placed it. In move mode the handle
    /// follows and the drag is dropped, so a Set sends no position until the
    /// helm drags again; a drag under way takes over again at its next move.
    /// Ignored without a watch or for a position that is not finite.</summary>
    public Task SetAnchorPositionAsync(double lat, double lon)
    {
        if (_disposed || !_set || !double.IsFinite(lat) || !double.IsFinite(lon)) return Task.CompletedTask;
        _host.TakeInput();
        _placedLat = lat;
        _placedLon = lon;
        _dragged = false;
        _unread = false;
        MoveTo(lat, lon);
        return Task.CompletedTask;
    }

    /// <summary>The anchor as dragged in this move mode; null outside it, or
    /// when nothing was dragged since the page last placed the anchor.
    /// Reading it ends a drag under way, so what the page commits stays
    /// drawn (a later press takes the handle again).</summary>
    public Task<AnchorLatLng?> GetAnchorMovedLatLngAsync()
    {
        if (_disposed || !_set) return Task.FromResult<AnchorLatLng?>(null);
        _host.TakeInput();
        if (!_dragged) return Task.FromResult<AnchorLatLng?>(null);
        EndDrag();
        _unread = false;
        return Task.FromResult<AnchorLatLng?>(new AnchorLatLng(_lat, _lon));
    }

    // --- The boat ---------------------------------------------------------------------------

    /// <summary>The boat's fresh fix (null: none, or stale): the near end of
    /// the rode line, the alarm look's measure and the swing trail's sample.
    /// An unchanged fix only samples the trail.</summary>
    public void SetBoatPosition(double? lat, double? lon)
    {
        if (_disposed) return;
        (double Lat, double Lon)? boat = lat is double la && lon is double lo && double.IsFinite(la) && double.IsFinite(lo)
            ? (la, lo)
            : null;
        bool changed = boat != _boat;
        if (changed)
        {
            _boat = boat;
            if (boat is not null) _lastFix = boat;
        }
        if (!_set) return;
        if (boat is { } b && _trail.Add(b.Lat, b.Lon, _clock.GetTimestamp()))
        {
            _trailDirty = true;
            _host.RequestFrame();
        }
        if (!changed) return;
        _lineDirty = true;
        Measure();
        _host.RequestFrame();
    }

    // --- The frame --------------------------------------------------------------------------

    void IFrameStage.Run(double t)
    {
        if (!_set) return;
        var camera = _host.Camera;
        bool cameraChanged = camera.Version != _cameraVersion;
        if (cameraChanged)
        {
            var drawn = WorldWrap.NearView(_world, camera);
            if (drawn != _drawn)
            {
                _drawn = drawn;
                _pinDirty = _ringDirty = _lineDirty = _trailDirty = _handleDirty = true;
            }
            _cameraVersion = camera.Version;
        }
        // The chords for the circle's size on screen, after a zoom or a
        // change of radius or latitude.
        if (cameraChanged || _ringDirty)
        {
            int segments = CircleFigure.SegmentsFor(RadiusWorld * camera.Scale);
            if (segments != _ringSegments)
            {
                _ringSegments = segments;
                _ringDirty = true;
            }
        }
        if (_host.Atlas.Version != _atlasVersion)
        {
            _atlasVersion = _host.Atlas.Version;
            _pinDirty = _handleDirty = true;
        }
        if (_pinDirty)
        {
            _figures.WritePin(PinSprite().Rect, _drawn);
            _pinDirty = false;
        }
        if (_ringDirty)
        {
            _figures.Ring.Write(RingLook, RadiusWorld, _ringSegments, _drawn);
            _ringDirty = false;
        }
        if (_lineDirty)
        {
            var color = AnchorLook.OverlayColor(Unarmed, Ok)
                .WithOpacity(_raising ? AnchorLook.RaisingLineOpacity : AnchorLook.LineOpacity);
            _figures.WriteLine(_boat is { } b ? Projection.ToWorld(b.Lat, b.Lon) : null, _drawn, color);
            _lineDirty = false;
        }
        if (_trailDirty)
        {
            _figures.Trail.Write(_trail, _drawn.X, AnchorLook.OverlayColor(Unarmed, Ok).WithOpacity(AnchorLook.TrailOpacity));
            _trailDirty = false;
        }
        if (_handleDirty)
        {
            var atlas = _host.Atlas;
            _figures.WriteHandle(_moveMode, atlas.SpriteRect(_handleShadow), atlas.SpriteRect(_handleDisc),
                atlas.SpriteRect(_handleDot), _drawn);
            _handleDirty = false;
        }
    }

    private double RadiusWorld => CircleFigure.RadiusWorld(_radiusMeters, _lat);

    // The theme changed.
    private void OnColors()
    {
        AskPins();
        _pinDirty = _ringDirty = _lineDirty = _trailDirty = true;
    }

    // --- Gestures ---------------------------------------------------------------------------

    private void OnGesture(GestureEvent e)
    {
        switch (e.Kind)
        {
            case GestureKind.Press:
                TryTakeHandle(e);
                return;
            case GestureKind.DragStart:
            case GestureKind.DragMove:
                if (_dragCaptured && e.PointerId == _dragPointer) DragTo(e.Position);
                return;
            case GestureKind.DragEnd:
            case GestureKind.Tap:
                if (_dragCaptured && e.PointerId == _dragPointer) EndDrag();
                return;
            default:
                return;
        }
    }

    // A press on the drawn handle in move mode takes the pointer.
    private void TryTakeHandle(in GestureEvent e)
    {
        if (!_moveMode || !_set || _dragCaptured || !_figures.HandleShown) return;
        var hit = _host.HitTest(e.Position, e.Pointer);
        if (!hit.IsHit || hit.Target.Batch != _figures.Handle) return;
        if (!_host.Gestures.TryCapture(e.PointerId)) return;
        _dragCaptured = true;
        _dragPointer = e.PointerId;
        var camera = _host.Camera;
        _dragOffset = camera.WorldToScreen(WorldWrap.NearView(_world, camera)) - e.Position;
    }

    private void DragTo(ScreenPoint pointer)
    {
        _dragged = true;
        _unread = true;
        PlaceWorld(_host.Camera.ScreenToWorld(pointer + _dragOffset));
        Moved();
    }

    private void EndDrag() => _dragCaptured = false;

    // --- State ------------------------------------------------------------------------------

    private void Clear()
    {
        _set = false;
        _incomplete = false;
        _previewing = false;
        _raising = false;
        _pinEdge = PinLook.Fresh;
        _inside = null;
        _moveMode = false;
        _dragged = false;
        _unread = false;
        EndDrag();
        _trail.Clear();
    }

    private void Place(double lat, double lon) => PlaceWorld(Projection.ToWorld(lat, lon));

    // The anchor at a world point (any copy): its wrapped point, its copy on
    // screen and its latitude and longitude, the longitude in [-180, 180).
    private void PlaceWorld(WorldPoint w)
    {
        _world = new WorldPoint(Projection.WrapX(w.X), w.Y);
        var drawn = WorldWrap.NearView(_world, _host.Camera);
        // Another world copy: the trail continues from the new one.
        if (Math.Abs(drawn.X - _drawn.X) >= 0.5) _trailDirty = true;
        _drawn = drawn;
        var (lat, lon) = Projection.ToLatLon(_world);
        _lat = lat;
        _lon = Projection.NormalizeLongitude(lon);
    }

    private void MoveTo(double lat, double lon)
    {
        Place(lat, lon);
        Moved();
    }

    // The anchor moved: its figures, the line's anchor end, the circle's
    // answer and a label it has.
    private void Moved()
    {
        _pinDirty = _ringDirty = _lineDirty = _handleDirty = true;
        Measure();
        OfferLabel();
        _host.RequestFrame();
    }

    // Armed or not changed: the pin's colour, the circle, the line's and
    // the trail's colour and the label.
    private void ArmedChanged()
    {
        _pinDirty = _ringDirty = _lineDirty = _trailDirty = true;
        OfferLabel();
    }

    // Whether the last fresh fix lies inside the armed circle; an unarmed
    // anchor is not measured, and without a fix the last answer stands.
    private void Measure()
    {
        if (!_set || Unarmed || _lastFix is not { } b) return;
        bool inside = GeoMath.HaversineMeters(b.Lat, b.Lon, _lat, _lon) <= _radiusMeters;
        if (inside == _inside) return;
        _inside = inside;
        _ringDirty = true;
    }

    // The "Radius not set" label while unarmed, offered again (a new label
    // version) only when it changed.
    private void OfferLabel()
    {
        bool labelled = _set && Unarmed;
        var candidate = labelled
            ? new LabelCandidate(IncompleteKey, _world, 0, -AnchorLook.IncompleteLabelGapPx, LabelAlign.Above,
                LabelPriority.Danger, LabelLook.CpaWarn, AnchorLook.IncompleteText,
                AnchorLook.PinDiameterPx + AnchorLook.IncompletePinStrokePx)
            : default;
        int count = labelled ? 1 : 0;
        if (count == _candidateCount && candidate == _candidates[0]) return;
        _candidates[0] = candidate;
        _candidateCount = count;
        _labelVersion++;
    }

    private AtlasSprite PinSprite() => _pinSprites[(int)(Unarmed ? PinLook.Incomplete : _pinEdge) * 2 + (_raising ? 1 : 0)];

    // The pins in the colours of the theme.
    private void AskPins()
    {
        for (int look = 0; look < 3; look++)
        {
            _pinSprites[look * 2].Ask(AnchorLook.Pin((PinLook)look, raising: false, Ok));
            _pinSprites[look * 2 + 1].Ask(AnchorLook.Pin((PinLook)look, raising: true, Ok));
        }
    }

    /// <summary>Takes the layer off the engine: its stages, gesture handler,
    /// hit and label source and batches. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.Gesture -= _onGesture;
        _host.RemoveStage(FramePhase.Layers, this);
        _host.RemoveStage(FramePhase.Labels, _labelStage);
        _host.RemoveHitSource(_hits);
        _host.RemoveLabelSource(this);
        _colors.Dispose();
        _labels.Dispose();
        _figures.Dispose();
        _host.RequestFrame();
    }

    private sealed class LabelStage(AnchorLayer layer) : IFrameStage
    {
        public void Run(double t) => layer._labels.Write(layer._drawn);
    }

    // The move handle alone is hit, while it is drawn: a dot of its
    // diameter on top of the chart, so a press on it beats a marker under it.
    private sealed class Hits(AnchorLayer layer) : IHitSource
    {
        public void Test(HitTester tester)
        {
            if (!layer._set || !layer._moveMode || !layer._figures.HandleShown) return;
            var at = layer._world;
            var touch = tester.World;
            double reach = tester.ReachPx(AnchorLook.HandleDiameterPx / 2.0) / tester.Camera.Scale;
            if (Math.Abs(WorldWrap.Near(at.X, touch.X) - touch.X) > reach || Math.Abs(at.Y - touch.Y) > reach) return;
            tester.TestPolyline(new HitTarget(SceneSlot.EditHandles, AnchorFigures.HandleOrder, layer._figures.Handle, 0),
                new ReadOnlySpan<WorldPoint>(in at), AnchorLook.HandleDiameterPx);
        }
    }
}
