using System.Globalization;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// Waypoint pins on the chart, MOB pins included (<see cref="IWaypointLayer"/>):
/// <list type="bullet">
/// <item><b>A waypoint</b> is a 12 px disc with a 2 px edge in
/// <c>--ann-waypoint</c>. Its name is a <see cref="LabelPriority.Poi"/> pill
/// to its right: a touch screen has no hover to show it on, and a tap target
/// the helm cannot name is no use at the helm.</item>
/// <item><b>A cleared MOB</b> (the alarm is over, the pin stays as history)
/// is a solid 20 px disc in <c>--map-mob</c> above the waypoints and the
/// other icons, with its name.</item>
/// <item><b>An active MOB</b> is the same disc with its ping, the alarm
/// circle and the dashed line from the boat (<see cref="MobOverlay"/>), and
/// two labels (<see cref="MobText"/>): when it was raised, how long ago and
/// where, beside the disc; the bearing and distance from the boat, halfway
/// along the line, once the boat's position is known
/// (<see cref="SetBoatPosition"/>). They are
/// <see cref="LabelPriority.Distress"/>: placed before every other label,
/// never hidden, and with the disc a hard obstacle for the other labels.
/// Both are the alarm chip (<see cref="LabelLook.CpaDanger"/>, a red
/// border, the first line bold), the look of a label the helm must read.
/// The disc stays drawn under the ping, so the casualty never blinks out. A
/// device set to reduced motion (read each frame with an active MOB) shows no ping.</item>
/// </list>
///
/// <para><b>Slots.</b> An active MOB's disc is drawn, and hit, in
/// <see cref="SceneSlot.Labels"/> above every label (<see cref="MobOrder"/>):
/// a higher slot than any icon, so a tap within reach of a MOB and of a
/// waypoint, an AIS target or a marker picks the MOB (contract §7: the top
/// slot wins first). Its ping and the cleared MOBs are on top of
/// <see cref="SceneSlot.Icons"/>, under the labels; the waypoints are in
/// <see cref="SceneSlot.Icons"/> at <see cref="WaypointOrder"/>.</para>
///
/// <para><b>Per frame</b> (the <see cref="FramePhase.Layers"/> stage): a
/// camera change re-resolves each pin's world copy
/// (<see cref="WorldWrap.NearView"/>) and the batches' shared origin, a point
/// near the camera, moved only when float offsets from it would err by a
/// quarter pixel on screen; the batches are rewritten only when a copy or
/// the origin moved, the sprite atlas was rebuilt or the pins changed. While
/// an active MOB's ping reaches the screen it is rewritten and its next step
/// asked for (<see cref="GlEngineHost.RequestPulseFrame"/>); with every ping
/// off screen (or the chart hidden) the loop rests. The <see cref="FramePhase.Labels"/> stage draws what the
/// placer placed (<see cref="PlacedLabelBatch"/>). A steady frame, the ping
/// included, allocates nothing; a boat fix rewrites the boat lines only and
/// allocates only a line label whose text changed.</para>
///
/// <para><b>Elapsed time</b> is the age of data, so it is read on the UTC
/// clock (<see cref="TimeProvider"/>), never in the frame: a timer due when
/// the shown value next steps updates the pin label and asks for a frame.</para>
///
/// <para><b>A lost context.</b> The pins are the layer's own state, so a lost and
/// restored context brings every one back (the scene re-uploads, the atlases
/// rebuild and the pins are rewritten on their new versions), and a pin
/// added or removed while the context is lost is drawn as it stands in the
/// first frame after the restore. Adding an id that is drawn replaces it.
/// An active MOB without a raise time keeps the one its id first had, also
/// across the page's remove-then-add re-push, so a peer's MOB does not
/// restart at T+0s on every update.</para>
///
/// <para><b>Colours</b> follow the theme (<see cref="ThemeColors"/>), so
/// the pins take <c>--sev-danger</c> as the labels do.</para>
///
/// <para>Popups and the hover tooltip are the popup host's: a hit
/// resolves to its waypoint (<see cref="TryResolveHit"/>), which the popup
/// follows by its key (<see cref="TryGet"/>). Not thread safe; the
/// frame loop, the page's calls and the timer share the one WASM thread.</para>
/// </summary>
public sealed class WaypointLayer : IWaypointLayer, ILabelSource, IFrameStage, IOwnPositionListener, IDisposable
{
    /// <summary>A waypoint's disc, CSS px.</summary>
    public const float WaypointDiameterPx = 12;

    /// <summary>The waypoint disc's edge, CSS px.</summary>
    public const float WaypointStrokePx = 2;

    /// <summary>A MOB's disc, CSS px.</summary>
    public const float MobDiameterPx = 20;

    /// <summary>A moved MOB label's leader, CSS px.</summary>
    public const float LeaderWidthPx = 1.5f;

    /// <summary>The pin label's left edge right of the MOB's centre, CSS
    /// px.</summary>
    public const float PinOffsetPx = 12;

    /// <summary>Clear CSS px between a pin's edge and its name.</summary>
    public const float NameGapPx = 4;

    /// <summary>Draw order of the waypoints in <see cref="SceneSlot.Icons"/>.</summary>
    public const int WaypointOrder = 100;

    /// <summary>Draw order of the names and MOB labels in
    /// <see cref="SceneSlot.Labels"/>.</summary>
    public const int LabelOrder = 100;

    /// <summary>Draw order of an active MOB's disc in
    /// <see cref="SceneSlot.Labels"/>, above every label, and of the cleared
    /// MOBs and the pings in <see cref="SceneSlot.Icons"/>, above every icon.</summary>
    public const int MobOrder = 1000;

    /// <summary>Draw order of the alarm circles and the boat lines in
    /// <see cref="SceneSlot.CpaOverlays"/>.</summary>
    public const int OverlayOrder = 100;

    /// <summary>The MOB colour.</summary>
    public const string MobColor = "var(--map-mob, #ef4444)";

    /// <summary>The waypoint colour.</summary>
    public const string WaypointColor = "var(--ann-waypoint, #c76f51)";

    // A label's key is its pin's key times KeyKinds plus its kind.
    private const int KeyKinds = 4;
    private const int NameLabel = 0;
    private const int PinLabel = 1;
    private const int LineLabel = 2;

    private static readonly TimeSpan MaxElapsedStep = TimeSpan.FromDays(1);

    private readonly GlEngineHost _host;
    private readonly TimeProvider _clock;
    private readonly LabelStage _labelStage;
    private readonly Hits _hits;
    private readonly MobOverlay _overlay;
    private readonly PlacedLabelBatch _labels;
    // The MOB's and the waypoints'.
    private readonly ThemeColors _colors;
    private readonly ITimer _elapsedTimer;

    private readonly BatchHandle _waypoints;
    private readonly BatchHandle _cleared;
    private readonly BatchHandle _mobs;

    private readonly Dictionary<string, WaypointPin> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<long, WaypointPin> _byKey = [];
    // Pins by kind (PinKind), each pin in the list of its kind.
    private readonly List<WaypointPin>[] _pins = [[], [], []];
    // The raise time of each active MOB id, kept across a remove and add.
    private readonly Dictionary<string, DateTimeOffset> _raisedAt = new(StringComparer.Ordinal);
    private long _lastKey;

    private CoordinateFormat _positionFormat = CoordinateFormats.Default;
    private Unit _distanceUnit = Unit.NauticalMiles;
    private (double Lat, double Lon)? _boat;
    private WorldPoint? _boatWorld;
    private readonly char[] _text = new char[MobText.MaxBearingChars];
    // Recent line texts, shared by the pins: a figure flipping back costs no string.
    private readonly RecentTexts _lineTexts = new();

    private readonly AtlasSprite _waypointSprite;
    private readonly AtlasSprite _mobSprite;
    private readonly AtlasSprite _pulseSprite;

    private LabelCandidate[] _candidates = [];
    private int _candidateCount;
    private int _dangerCount;
    private long _labelVersion;

    private float[] _iconRecords = [];

    private readonly CameraOrigin _cameraOrigin = new();
    private DrawnCopies _copies;
    private bool _pinsDirty = true;
    private bool _circlesDirty = true;
    private bool _linesDirty = true;
    private bool _candidatesDirty = true;
    private long _cameraVersion = -1;
    private long _atlasVersion = -1;
    private bool _disposed;

    /// <param name="host">The chart's engine, which places labels.</param>
    /// <param name="glyphs">The label atlas attached to it (its label metrics).</param>
    /// <param name="clock">The UTC clock, its timers and the local time zone
    /// of a MOB's raise time and the time since (the system's when null).</param>
    /// <exception cref="InvalidOperationException">The host places no
    /// labels.</exception>
    public WaypointLayer(GlEngineHost host, GlyphAtlas glyphs, TimeProvider? clock = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _clock = clock ?? TimeProvider.System;
        _labelStage = new LabelStage(this);
        _copies.Clear();
        _hits = new Hits(this);
        _elapsedTimer = _clock.CreateTimer(static layer => ((WaypointLayer)layer!).OnElapsedDue(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        var scene = host.Scene;
        _overlay = new MobOverlay(scene, OverlayOrder, MobOrder);
        _waypoints = scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads);
        _cleared = scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads);
        _mobs = scene.Create(SceneSlot.Labels, BatchKind.TexturedQuads);
        _waypointSprite = new AtlasSprite(host.Atlas);
        _mobSprite = new AtlasSprite(host.Atlas);
        _pulseSprite = new AtlasSprite(host.Atlas);
        // The sprites are in the atlas before any pin needs them, so a MOB
        // raised later is drawn in the frame it arrives, not after a rebuild.
        _colors = new ThemeColors(host, OnColors, MobColor, WaypointColor);
        ApplyColors();
        _labels = new PlacedLabelBatch(host, glyphs, this, LabelOrder, LeaderWidthPx, _overlay.Color);

        host.AddLabelSource(this);
        host.AddStage(FramePhase.Layers, this);
        host.AddStage(FramePhase.Labels, _labelStage);
        host.AddHitSource(_hits);
    }

    /// <summary>Pins drawn (tests).</summary>
    internal int Count => _byId.Count;

    /// <summary>The pin batches: waypoints, cleared MOBs, active MOBs'
    /// discs (tests).</summary>
    internal (BatchHandle Waypoints, BatchHandle Cleared, BatchHandle Mobs) Batches => (_waypoints, _cleared, _mobs);

    /// <summary>The active MOBs' overlays (tests).</summary>
    internal MobOverlay Overlay => _overlay;

    /// <summary>The label and leader batches (tests).</summary>
    internal PlacedLabelBatch Labels => _labels;

    long ILabelSource.LabelVersion => _labelVersion;

    ReadOnlySpan<LabelCandidate> ILabelSource.LabelCandidates => _candidates.AsSpan(0, _candidateCount);

    int ILabelSource.DangerCount => _dangerCount;

    private List<WaypointPin> ActiveMobs => _pins[(int)PinKind.ActiveMob];

    /// <summary>
    /// Draws the waypoint <paramref name="id"/>, or redraws it as given when
    /// it is drawn. A pin without a finite position is not drawn (one that
    /// was stays as it was). <paramref name="createdAtIso"/> is an active
    /// MOB's raise time (ISO 8601, UTC unless it says otherwise); without
    /// one it is the time this id was first raised, else now.
    /// </summary>
    public void AddWaypointMarker(string id, double lat, double lon, string? name, string? createdAtIso, bool isMob,
        bool isActive)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (_disposed || !double.IsFinite(lat) || !double.IsFinite(lon)) return;
        if (_byId.TryGetValue(id, out var pin)) Unlist(pin);
        else
        {
            pin = new WaypointPin(id, ++_lastKey);
            _byId.Add(id, pin);
            _byKey.Add(pin.Key, pin);
        }
        pin.Kind = !isMob ? PinKind.Waypoint : isActive ? PinKind.ActiveMob : PinKind.ClearedMob;
        pin.Lat = lat;
        pin.Lon = lon;
        var world = Projection.ToWorld(lat, lon);
        pin.World = new WorldPoint(Projection.WrapX(world.X), world.Y);
        pin.Drawn = WorldWrap.NearView(pin.World, _host.Camera);
        _copies.Add(pin.Drawn.X);
        pin.Name = name ?? "";
        pin.CreatedAtIso = createdAtIso;
        if (pin.Kind == PinKind.ActiveMob)
        {
            if (!TryParseUtc(createdAtIso, out var raised) && !_raisedAt.TryGetValue(id, out raised)) raised = _clock.GetUtcNow();
            _raisedAt[id] = raised;
            var now = _clock.GetUtcNow();
            pin.RaisedAt = raised;
            pin.Clock = MobText.ClockOf(raised, _clock.LocalTimeZone);
            pin.Position = CoordinateText.Position(lat, lon, _positionFormat);
            pin.ShownSeconds = ShownSeconds(pin, now);
            pin.PinText = MobText.Pin(pin.Clock, pin.ShownSeconds, pin.Position);
            UpdateLineText(pin);
        }
        else if (isMob) _raisedAt.Remove(id);
        List(pin);
        Changed();
    }

    /// <summary>Writes the active MOBs' positions in another format, those
    /// drawn already too.</summary>
    public void SetPositionFormat(CoordinateFormat format)
    {
        if (_disposed || format == _positionFormat) return;
        _positionFormat = format;
        var mobs = ActiveMobs;
        if (mobs.Count == 0) return;
        for (int i = 0; i < mobs.Count; i++)
        {
            var pin = mobs[i];
            pin.Position = CoordinateText.Position(pin.Lat, pin.Lon, format);
            pin.PinText = MobText.Pin(pin.Clock, pin.ShownSeconds, pin.Position);
        }
        _candidatesDirty = true;
        _host.RequestFrame();
    }

    /// <summary>The unit of the distance to the active MOBs.</summary>
    public void SetUnits(UnitSystem units)
    {
        if (_disposed || units.Distance == _distanceUnit) return;
        _distanceUnit = units.Distance;
        var mobs = ActiveMobs;
        if (mobs.Count == 0) return;
        for (int i = 0; i < mobs.Count; i++) UpdateLineText(mobs[i]);
        _candidatesDirty = true;
        _host.RequestFrame();
    }

    /// <summary>Takes the waypoint <paramref name="id"/> off the chart; an
    /// id not drawn is ignored.</summary>
    public void RemoveWaypointMarker(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (_disposed || !_byId.Remove(id, out var pin)) return;
        _byKey.Remove(pin.Key);
        Unlist(pin);
        Changed();
    }

    /// <summary>
    /// The own boat's position, the near end of each active MOB's line and
    /// the origin of its bearing and distance; null (no fix) takes the lines
    /// and their labels off. The own-ship layer feeds it with every fix. An
    /// unchanged fix costs nothing; a new one rewrites the boat lines and
    /// offers the labels again, allocating only a line label whose text
    /// changed.
    /// </summary>
    public void SetBoatPosition(double? lat, double? lon)
    {
        (double, double)? boat = lat is double la && lon is double lo && double.IsFinite(la) && double.IsFinite(lo)
            ? (la, lo)
            : null;
        if (_disposed || boat == _boat) return;
        _boat = boat;
        _boatWorld = boat is { } b ? Projection.ToWorld(b.Item1, b.Item2) : null;
        var mobs = ActiveMobs;
        if (mobs.Count == 0) return;
        for (int i = 0; i < mobs.Count; i++) UpdateLineText(mobs[i]);
        _linesDirty = true;
        _candidatesDirty = true;
        _host.RequestFrame();
    }

    /// <summary>The waypoint id a hit on this layer landed on, or null for
    /// a hit on anything else.</summary>
    public string? IdOf(in HitResult hit)
    {
        if (!hit.IsHit) return null;
        var batch = hit.Target.Batch;
        if (batch != _mobs && batch != _cleared && batch != _waypoints) return null;
        return _byKey.TryGetValue(hit.Target.Key, out var pin) ? pin.Id : null;
    }

    /// <summary>The waypoint a hit on this layer landed on; false for a hit
    /// on anything else.</summary>
    public bool TryResolveHit(in HitResult hit, out WaypointInfo info)
    {
        info = default;
        if (IdOf(hit) is null) return false;
        return TryGet(hit.Target.Key, out info, out _);
    }

    /// <summary>The waypoint drawn under <paramref name="key"/> now, and
    /// where; false once it left. Allocates nothing.</summary>
    public bool TryGet(long key, out WaypointInfo info, out WorldPoint world)
    {
        if (_disposed || !_byKey.TryGetValue(key, out var pin))
        {
            info = default;
            world = default;
            return false;
        }
        info = new WaypointInfo(pin.Key, pin.Id, pin.Name, pin.Lat, pin.Lon, pin.CreatedAtIso,
            pin.Kind != PinKind.Waypoint, pin.Kind == PinKind.ActiveMob,
            pin.Kind == PinKind.ActiveMob ? pin.RaisedAt : default);
        world = pin.World;
        return true;
    }

    // The Layers phase.
    void IFrameStage.Run(double t)
    {
        var camera = _host.Camera;
        if (camera.Version != _cameraVersion)
        {
            if (ResolveCopies(camera) | _cameraOrigin.Update(camera)) _pinsDirty = _circlesDirty = _linesDirty = true;
            _cameraVersion = camera.Version;
        }
        if (_host.Atlas.Version != _atlasVersion)
        {
            _atlasVersion = _host.Atlas.Version;
            _pinsDirty = true;
        }
        if (_candidatesDirty) OfferLabels();
        if (_pinsDirty) WritePins();
        if (_circlesDirty)
        {
            _overlay.WriteCircles(ActiveMobs, _cameraOrigin.Value);
            _circlesDirty = false;
        }
        if (_linesDirty)
        {
            _overlay.WriteLines(ActiveMobs, _boatWorld, _cameraOrigin.Value);
            _linesDirty = false;
        }
        // The ping runs while it can be seen; a camera move or resize that
        // brings it back asks for a frame of its own. Under reduced motion it
        // has no sprite, so none is drawn. The device's setting can change at
        // any time, so it is read while there is an alarm.
        var ping = ActiveMobs.Count > 0 && _host.Bridge.PrefersReducedMotion() ? default : _pulseSprite.Rect;
        if (_overlay.WritePulses(ActiveMobs, ping, t, _cameraOrigin.Value, camera, MobDiameterPx))
            _host.RequestPulseFrame(t);
    }

    private void Changed()
    {
        _pinsDirty = _circlesDirty = _linesDirty = _candidatesDirty = true;
        ArmElapsed(_clock.GetUtcNow());
        _host.RequestFrame();
    }

    private void List(WaypointPin pin)
    {
        var list = _pins[(int)pin.Kind];
        pin.Index = list.Count;
        list.Add(pin);
    }

    // Swap-removal from the list of its kind.
    private void Unlist(WaypointPin pin)
    {
        var list = _pins[(int)pin.Kind];
        int last = list.Count - 1;
        var moved = list[last];
        list[pin.Index] = moved;
        moved.Index = pin.Index;
        list.RemoveAt(last);
    }

    // Each pin's world copy for this camera; true when one moved.
    private bool ResolveCopies(MapCamera camera)
    {
        if (!_copies.MayMove(camera)) return false;
        bool moved = false;
        _copies.Clear();
        foreach (var pins in _pins)
        {
            for (int i = 0; i < pins.Count; i++)
            {
                var pin = pins[i];
                var drawn = WorldWrap.NearView(pin.World, camera);
                _copies.Add(drawn.X);
                if (drawn == pin.Drawn) continue;
                pin.Drawn = drawn;
                moved = true;
            }
        }
        return moved;
    }

    // The elapsed times shown, on the UTC clock, then the timer for the next
    // step, and a frame for the labels.
    private void OnElapsedDue()
    {
        if (_disposed) return;
        var now = _clock.GetUtcNow();
        var mobs = ActiveMobs;
        for (int i = 0; i < mobs.Count; i++)
        {
            var pin = mobs[i];
            long shown = ShownSeconds(pin, now);
            if (shown == pin.ShownSeconds) continue;
            pin.ShownSeconds = shown;
            pin.PinText = MobText.Pin(pin.Clock, shown, pin.Position);
            _candidatesDirty = true;
        }
        ArmElapsed(now);
        if (_candidatesDirty) _host.RequestFrame();
    }

    // The timer, due when the first active MOB's shown time next steps. At
    // most a day ahead: this device's clock may be months behind the one that
    // raised the alarm, and a timer takes 49 days at most.
    private void ArmElapsed(DateTimeOffset now)
    {
        var mobs = ActiveMobs;
        var due = Timeout.InfiniteTimeSpan;
        for (int i = 0; i < mobs.Count; i++)
        {
            var pin = mobs[i];
            var step = pin.RaisedAt.AddSeconds(MobText.NextStepSeconds(pin.ShownSeconds)) - now;
            if (step < TimeSpan.Zero) step = TimeSpan.Zero;
            if (step > MaxElapsedStep) step = MaxElapsedStep;
            if (due == Timeout.InfiniteTimeSpan || step < due) due = step;
        }
        _elapsedTimer.Change(due, Timeout.InfiniteTimeSpan);
    }

    private static long ShownSeconds(WaypointPin pin, DateTimeOffset now) =>
        MobText.ShownSeconds((now - pin.RaisedAt).TotalSeconds);

    // The line label's text for the boat's fix, a new string only for
    // characters none of the recent texts holds.
    private void UpdateLineText(WaypointPin pin)
    {
        if (_boat is not { } boat)
        {
            pin.LineText = "";
            return;
        }
        double bearing = GeoMath.BearingDeg(boat.Lat, boat.Lon, pin.Lat, pin.Lon);
        double meters = GeoMath.HaversineMeters(boat.Lat, boat.Lon, pin.Lat, pin.Lon);
        if (!MobText.TryWriteBearing(_text, bearing, meters, _distanceUnit, out int written)) return;
        var text = _text.AsSpan(0, written);
        if (!text.SequenceEqual(pin.LineText)) pin.LineText = _lineTexts.Get(text);
    }

    // The candidates: the active MOBs' labels (the Danger prefix), then the
    // names of the waypoints and the cleared MOBs.
    private void OfferLabels()
    {
        _candidatesDirty = false;
        var mobs = ActiveMobs;
        var waypoints = _pins[(int)PinKind.Waypoint];
        var cleared = _pins[(int)PinKind.ClearedMob];
        int need = 2 * mobs.Count + waypoints.Count + cleared.Count;
        Buffers.EnsureCapacityDiscarding(ref _candidates, need);
        int n = 0;
        for (int i = 0; i < mobs.Count; i++)
        {
            var pin = mobs[i];
            _candidates[n++] = new LabelCandidate(pin.Key * KeyKinds + PinLabel, pin.World, PinOffsetPx, 0, LabelAlign.Right,
                LabelPriority.Distress, LabelLook.CpaDanger, pin.PinText, MobDiameterPx);
            if (pin.LineText.Length == 0 || _boatWorld is not { } boatWorld) continue;
            var boat = MobOverlay.BoatNear(boatWorld, pin.World);
            var middle = new WorldPoint((boat.X + pin.World.X) / 2, (boat.Y + pin.World.Y) / 2);
            _candidates[n++] = new LabelCandidate(pin.Key * KeyKinds + LineLabel, middle, 0, 0, LabelAlign.Center,
                LabelPriority.Distress, LabelLook.CpaDanger, pin.LineText, 0);
        }
        _dangerCount = n;
        n = OfferNames(waypoints, n);
        n = OfferNames(cleared, n);
        // Drop the strings of candidates that left, so they can go.
        if (_candidateCount > n) Array.Clear(_candidates, n, _candidateCount - n);
        _candidateCount = n;
        _labelVersion++;
    }

    private int OfferNames(List<WaypointPin> pins, int n)
    {
        for (int i = 0; i < pins.Count; i++)
        {
            var pin = pins[i];
            if (pin.Name.Length == 0) continue;
            float size = SizeOf(pin);
            _candidates[n++] = new LabelCandidate(pin.Key * KeyKinds + NameLabel, pin.World, size / 2 + NameGapPx, 0,
                LabelAlign.Right, LabelPriority.Poi, LabelLook.Name, pin.Name, size);
        }
        return n;
    }

    // A pin's drawn diameter, edge included.
    private static float SizeOf(WaypointPin pin) =>
        pin.Kind == PinKind.Waypoint ? WaypointDiameterPx + WaypointStrokePx : MobDiameterPx;

    private void WritePins()
    {
        var mob = _mobSprite.Rect;
        WriteDiscs(_waypoints, _pins[(int)PinKind.Waypoint], _waypointSprite.Rect, WaypointOrder);
        WriteDiscs(_cleared, _pins[(int)PinKind.ClearedMob], mob, MobOrder);
        WriteDiscs(_mobs, ActiveMobs, mob, MobOrder);
        _pinsDirty = false;
    }

    private void WriteDiscs(BatchHandle batch, List<WaypointPin> pins, in AtlasRect rect, int order)
    {
        int n = rect.IsEmpty ? 0 : pins.Count;
        Buffers.EnsureCapacityDiscarding(ref _iconRecords, n * QuadRecord.Floats);
        for (int i = 0; i < n; i++)
        {
            var pin = pins[i];
            QuadRecord.WriteSprite(_iconRecords.AsSpan(i * QuadRecord.Floats), (float)(pin.Drawn.X - _cameraOrigin.Value.X),
                (float)(pin.Drawn.Y - _cameraOrigin.Value.Y), rect, 0, 0, 0, northUp: false, Rgba.White);
        }
        _host.Scene.SetOrRemove(batch, _cameraOrigin.Value, _iconRecords.AsSpan(0, n * QuadRecord.Floats), order);
    }

    // The sprites and the overlay in the colours of the theme.
    private void ApplyColors()
    {
        Rgba m = _colors[0], w = _colors[1];
        _waypointSprite.Ask(new SpriteSpec(SpriteShape.Circle, WaypointDiameterPx, WaypointStrokePx, w, w));
        _mobSprite.Ask(new SpriteSpec(SpriteShape.Circle, MobDiameterPx, 0, m, m));
        // The ping at its largest, drawn smaller, so it is never upscaled.
        _pulseSprite.Ask(new SpriteSpec(SpriteShape.Circle, MobDiameterPx * MobPulse.MaxScale, 0, m, m));
        _overlay.Color = m;
    }

    // The theme changed: the pins and overlays are redrawn in the next frame,
    // once the sprite atlas has the new sprites.
    private void OnColors()
    {
        ApplyColors();
        _labels.LeaderColor = _overlay.Color;
        _pinsDirty = _circlesDirty = _linesDirty = true;
    }

    private static bool TryParseUtc(string? iso, out DateTimeOffset at)
    {
        at = default;
        return !string.IsNullOrEmpty(iso)
            && DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out at);
    }

    /// <summary>Takes the layer off the engine: its stages, hit and label
    /// source, timer and batches. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _elapsedTimer.Dispose();
        _host.RemoveStage(FramePhase.Layers, this);
        _host.RemoveStage(FramePhase.Labels, _labelStage);
        _host.RemoveHitSource(_hits);
        _host.RemoveLabelSource(this);
        _colors.Dispose();
        _labels.Dispose();
        _overlay.Dispose();
        var scene = _host.Scene;
        scene.Destroy(_waypoints);
        scene.Destroy(_cleared);
        scene.Destroy(_mobs);
        // The removals reach the renderer in the next frame.
        _host.RequestFrame();
    }

    private sealed class LabelStage(WaypointLayer layer) : IFrameStage
    {
        public void Run(double t) => layer._labels.Write(layer._cameraOrigin.Value);
    }

    // Active MOBs first in the top slot, then the cleared MOBs over the
    // waypoints: each a dot of its drawn diameter, rejected by the tester's
    // reach first.
    private sealed class Hits(WaypointLayer layer) : IHitSource
    {
        public void Test(HitTester tester)
        {
            Offer(tester, layer.ActiveMobs, SceneSlot.Labels, MobOrder, layer._mobs);
            Offer(tester, layer._pins[(int)PinKind.ClearedMob], SceneSlot.Icons, MobOrder, layer._cleared);
            Offer(tester, layer._pins[(int)PinKind.Waypoint], SceneSlot.Icons, WaypointOrder, layer._waypoints);
        }

        private static void Offer(HitTester tester, List<WaypointPin> pins, SceneSlot slot, int order, BatchHandle batch)
        {
            if (pins.Count == 0) return;
            var touch = tester.World;
            float diameter = SizeOf(pins[0]);
            double reach = tester.ReachPx(diameter / 2.0) / tester.Camera.Scale;
            for (int i = 0; i < pins.Count; i++)
            {
                var at = pins[i].World;
                if (Math.Abs(WorldWrap.Near(at.X, touch.X) - touch.X) > reach || Math.Abs(at.Y - touch.Y) > reach) continue;
                tester.TestPolyline(new HitTarget(slot, order, batch, pins[i].Key), new ReadOnlySpan<WorldPoint>(in at), diameter);
            }
        }
    }
}
