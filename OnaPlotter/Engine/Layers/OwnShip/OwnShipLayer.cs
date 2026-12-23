using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.OwnShip;

/// <summary>
/// The own ship on the GL chart (<see cref="IOwnShipLayer"/>, behind the
/// view's <see cref="ViewFrameTap"/>), drawn from the page's per-tick
/// <see cref="FramePayload"/> as the Leaflet chart's <c>applyFrame</c> draws
/// it:
/// <list type="bullet">
/// <item><b>The boat</b> (<see cref="OwnShipMarkers"/>): the own chevron
/// turned by the frame's true icon angle, or the ring when it has none; a
/// stale fix keeps it at its last position, faded. No boat is drawn before
/// the first fix (Leaflet puts its ring at the map's start centre, which is
/// not a position).</item>
/// <item><b>Its lines</b> (<see cref="OwnShipLines"/>): the COG vector with
/// its tip and its "10min / 1.6nm" label, and the current arrow, both behind
/// the ship-lines toggle; the course line to the next waypoint with its
/// arrival ring and destination pulse, dimmed while a Stop Navigation is
/// pending (<see cref="FrameCourseLine.Stopping"/>); the laylines; the
/// distance rings with their labels.</item>
/// <item><b>The fix</b> goes to every <see cref="IOwnPositionListener"/>
/// (the MOB line, the AIS own CPA projection), none while it is stale, and
/// each frame's track segment to the trail (<see cref="OwnTrackLayer.AppendFix"/>).</item>
/// </list>
///
/// <para><b>Freshness.</b> The frame decides what is drawn
/// (<see cref="MapFrameBuilder"/>: a stale fix carries no COG or SOG, so no
/// vector; no course, current or laylines; true angles only), and this layer
/// draws exactly that: it never reads an angle the frame did not resolve.
/// A stale fix keeps the faded boat and draws nothing else from it: no
/// distance rings, no MOB line, no own CPA projection.
/// Each figure follows Leaflet's rule for a frame without it: the course line
/// clears on <see cref="FramePayload.ClearCourse"/>, the current arrow on
/// <see cref="FramePayload.ClearCurrent"/>, the laylines on
/// <see cref="FramePayload.ClearLaylines"/>; otherwise they stay as
/// drawn. A step of the frame that throws (a non-finite value) is logged once
/// until it succeeds again and does not stop the others.</para>
///
/// <para><b>Frame.</b> A page frame computes the figures (<see cref="CogVector"/>,
/// <see cref="CurrentArrow"/>, <see cref="CourseLineGeometry"/>,
/// <see cref="LaylineGeometry"/>), each skipping its work when its inputs are
/// unchanged, and marks what changed. The Layers stage resolves the boat's
/// world copy (<see cref="WorldWrap.NearView"/>; every figure is continuous
/// with the boat, so they all move with it) and the batches' origin near the
/// camera (<see cref="CameraOrigin"/>), and rewrites only what changed. The
/// destination pulse (<see cref="DestinationPulseMarker"/>) pings from when it
/// appeared, then rests.
/// The Labels stage draws what the placer placed (<see cref="PlacedLabelBatch"/>).</para>
///
/// <para><b>Labels</b> (an <see cref="ILabelSource"/>): the boat is a
/// protected <see cref="LabelPriority.OwnShip"/> symbol, its Danger prefix,
/// so no other label covers it; the COG vector's label is an
/// <see cref="LabelPriority.OwnShip"/> label 6 px right of the tip
/// (<c>.chart-label--right</c>); each distance ring's label is a
/// <see cref="LabelPriority.Poi"/> label centred on its north edge.</para>
///
/// <para><b>Rotation.</b> Lines are in world units and the chevron turns with
/// the chart (<see cref="QuadRecord.NorthUp"/>), so north-, course- and
/// head-up draw alike; labels stay upright.</para>
///
/// <para><b>Resets.</b> Everything drawn is the layer's own state: a context
/// restore re-uploads it and the atlases rebuild, and the page's re-push
/// after an engine reset (<see cref="MapFrameBuilder.InvalidateRenderer"/>,
/// then frames) lands on the same state. Colours are read again on
/// <see cref="RefreshPaletteAsync"/> and on every label-atlas rebuild (a
/// theme or night-mode change).</para>
///
/// <para>A steady 1 Hz frame and every frame allocate nothing; a vector
/// label whose text changes allocates its new string. The own-boat popup
/// reads <see cref="LastFix"/>, <see cref="OwnMmsi"/> and
/// <see cref="OwnCallsign"/>, and a hit on the boat (<see cref="IsOwnBoat"/>).</para>
/// </summary>
public sealed class OwnShipLayer : IOwnShipLayer, ILabelSource, IHitSource, IFrameStage, IDisposable
{
    /// <summary>Draw order of the labels in <see cref="SceneSlot.Labels"/>
    /// and of their leaders in <see cref="SceneSlot.CpaOverlays"/>.</summary>
    public const int LabelOrder = 50;

    /// <summary>A moved label's leader, CSS px.</summary>
    public const float LeaderWidthPx = 1.5f;

    /// <summary>The vector label's left edge right of the tip, CSS px
    /// (<c>.chart-label--right</c>'s 6 px).</summary>
    public const float VectorLabelOffsetPx = 6;

    /// <summary>The COG vector's look-ahead until the page sets one
    /// (<c>ownCogMinutes</c>).</summary>
    public const double DefaultCogMinutes = 10;

    private const long BoatKey = 1;
    private const long VectorKey = 2;
    private const long FirstRingKey = 16;

    // The frame's steps, each logged once until it succeeds again.
    private const int PosStep = 0, TrackStep = 1, CourseStep = 2, CurrentStep = 3, LaylinesStep = 4;
    private static readonly string[] StepNames = ["position", "track", "course line", "current arrow", "laylines"];

    private readonly GlEngineHost _host;
    private readonly OwnTrackLayer _track;
    private readonly ILogger _logger;
    private readonly IOwnPositionListener[] _listeners;
    private readonly OwnShipColors _colors;
    private readonly OwnShipMarkers _markers;
    private readonly DestinationPulseMarker _pulse;
    private readonly OwnShipLines _lines;
    private readonly PlacedLabelBatch _labels;
    private readonly LabelStage _labelStage;
    private readonly CameraOrigin _origin = new();
    private readonly LogGate[] _stepGates = new LogGate[StepNames.Length];

    private readonly CogVector _vector = new();
    private readonly CurrentArrow _current = new();
    private readonly CourseLineGeometry _course = new();
    private readonly LaylineGeometry _laylines = new();
    private readonly DistanceRings _rings = new();

    // The last fix: the boat and what the frame said of it.
    private bool _hasBoat;
    private GeoPosition _boat;
    private FramePos _pos;
    private FrameCurrentArrow? _currentRecord;
    // The boat's world copy on screen, and the whole worlds every figure
    // moves by to be drawn there.
    private WorldPoint _drawnBoat;
    private double _shift;

    private bool _shipLines = true;
    // Whether the rings were last offered for a stale fix (none drawn).
    private bool _ringsStale;
    private double _cogMinutes = DefaultCogMinutes;
    private bool _stopping;
    private bool _overlayHidden;

    private LabelCandidate[] _candidates = new LabelCandidate[2 + DistanceRings.MaxCount];
    private int _candidateCount;
    private int _dangerCount;
    private long _labelVersion;
    private string _vectorText = "";
    // The vector label's recent texts: a figure flipping back costs no string.
    private readonly RecentTexts _vectorTexts = new();

    private bool _boatDirty, _vectorDirty, _currentDirty, _courseDirty, _laylinesDirty, _ringsDirty;
    private bool _candidatesDirty;
    private long _cameraVersion = -1;
    private long _atlasVersion = -1;
    private bool _disposed;

    /// <param name="host">The chart's engine, which places labels.</param>
    /// <param name="glyphs">The label atlas attached to it.</param>
    /// <param name="track">The own trail, which takes each frame's segment.</param>
    /// <param name="logger">Where a failing frame step is reported.</param>
    /// <param name="listeners">The layers that draw from the own fix.</param>
    /// <exception cref="InvalidOperationException">The host places no labels.</exception>
    public OwnShipLayer(GlEngineHost host, GlyphAtlas glyphs, OwnTrackLayer track, ILogger logger,
        IReadOnlyList<IOwnPositionListener>? listeners = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _track = track ?? throw new ArgumentNullException(nameof(track));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _listeners = listeners is null ? [] : [.. listeners];
        _colors = new OwnShipColors(host, glyphs, OnColors);
        _markers = new OwnShipMarkers(host.Scene, host.Atlas);
        _pulse = new DestinationPulseMarker(host, OwnShipMarkers.PulseOrder);
        _lines = new OwnShipLines(host.Scene);
        _markers.AddSprites(_colors.Own);
        _pulse.SetColor(_colors.Bearing);
        _labels = new PlacedLabelBatch(host, glyphs, this, LabelOrder, LeaderWidthPx, _colors.Own);
        _labelStage = new LabelStage(this);

        host.AddLabelSource(this);
        host.AddStage(FramePhase.Layers, this);
        host.AddStage(FramePhase.Labels, _labelStage);
        host.AddHitSource(this);
    }

    /// <summary>The last frame's fix, or null before the first: the
    /// own-boat popup's numbers.</summary>
    public FramePos? LastFix => _hasBoat ? _pos : null;

    /// <summary>The own MMSI (the popup's flag and identity), or null until
    /// the page knows it.</summary>
    public string? OwnMmsi { get; private set; }

    /// <summary>The own VHF callsign, or null until the page knows it.</summary>
    public string? OwnCallsign { get; private set; }

    /// <summary>The batches (tests).</summary>
    internal OwnShipMarkers Markers => _markers;
    internal DestinationPulseMarker Pulse => _pulse;
    internal OwnShipLines Lines => _lines;
    internal PlacedLabelBatch Labels => _labels;

    /// <summary>The batches' shared origin (tests).</summary>
    internal WorldPoint Origin => _origin.Value;

    long ILabelSource.LabelVersion => _labelVersion;

    ReadOnlySpan<LabelCandidate> ILabelSource.LabelCandidates => _candidates.AsSpan(0, _candidateCount);

    int ILabelSource.DangerCount => _dangerCount;

    // --- IOwnShipLayer -----------------------------------------------------------------------

    public Task ApplyFrameAsync(object frame)
    {
        if (_disposed || frame is not FramePayload payload) return Task.CompletedTask;
        bool fix = Step(PosStep, payload) && payload.Pos is not null;
        Step(TrackStep, payload);
        if (fix || payload.Course is null) Step(CourseStep, payload);
        Step(CurrentStep, payload);
        Step(LaylinesStep, payload);
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    public Task ClearLaylinesAsync()
    {
        if (_disposed || !_laylines.IsDrawn) return Task.CompletedTask;
        _laylines.Clear();
        _laylinesDirty = true;
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    /// <summary>The ship-lines toggle: the COG vector (with its tip and
    /// label) and the current arrow. Off takes them off at once; on draws them
    /// again from the last frame.</summary>
    public Task SetShipLinesVisibleAsync(bool enabled)
    {
        if (_disposed || enabled == _shipLines) return Task.CompletedTask;
        _shipLines = enabled;
        if (enabled)
        {
            UpdateVector();
            if (_currentRecord is { } current) SetCurrent(current);
        }
        else
        {
            _vector.Clear();
            _current.Clear();
            _vectorText = "";
            _vectorDirty = _currentDirty = _candidatesDirty = true;
        }
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    public Task SetDistanceRingsAsync(bool enabled, double baseNm, int count)
    {
        if (_disposed || !_rings.Set(enabled, baseNm, count)) return Task.CompletedTask;
        _ringsDirty = _candidatesDirty = true;
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    /// <summary>The COG vector's look-ahead; a value that is not positive and
    /// finite keeps the last one (<c>setCogVectorMinutes</c>). The AIS
    /// vectors' is the AIS controller's.</summary>
    public Task SetCogVectorMinutesAsync(double ownMinutes, double aisMinutes)
    {
        if (_disposed || !double.IsFinite(ownMinutes) || ownMinutes <= 0 || ownMinutes == _cogMinutes) return Task.CompletedTask;
        _cogMinutes = ownMinutes;
        UpdateVector();
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    public Task ClearCourseLineAsync()
    {
        if (_disposed) return Task.CompletedTask;
        ClearCourse();
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    public Task SetOwnMmsiAsync(string mmsi)
    {
        OwnMmsi = string.IsNullOrEmpty(mmsi) ? null : mmsi;
        return Task.CompletedTask;
    }

    public Task SetOwnCallsignAsync(string callsign)
    {
        OwnCallsign = string.IsNullOrEmpty(callsign) ? null : callsign;
        return Task.CompletedTask;
    }

    public Task RefreshPaletteAsync()
    {
        if (!_disposed) _colors.Refresh();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Hides the course line while the active route is being edited
    /// (<c>activeRouteLayer.js</c> <c>setActiveOverlayHidden</c>, through
    /// <see cref="Routes.RouteLayer"/>): hiding takes it off and frames draw
    /// none; lifting it draws it again from the next frame.
    /// </summary>
    public void SetCourseOverlayHidden(bool hidden)
    {
        if (_disposed || hidden == _overlayHidden) return;
        _overlayHidden = hidden;
        if (hidden) ClearCourse();
        _host.RequestFrame();
    }

    /// <summary>Hides the destination pulse while the active route draws its
    /// own marker at the waypoint (<c>setCoursePulseSuppressed</c>);
    /// lifting it pings afresh at the next frame.</summary>
    public void SetCoursePulseSuppressed(bool suppressed)
    {
        if (_disposed) return;
        if (_course.SetPulseSuppressed(suppressed) != CourseLineChanges.None) _pulse.Invalidate();
        _host.RequestFrame();
    }

    /// <summary>Whether a hit landed on the own boat.</summary>
    public bool IsOwnBoat(in HitResult hit) => hit.IsHit && hit.Target.Batch == _markers.Boat && hit.Target.Key == BoatKey;

    // --- Frame steps -------------------------------------------------------------------------

    // Runs one step of the frame; false when it threw (logged once until it
    // succeeds again).
    private bool Step(int step, in FramePayload frame)
    {
        try
        {
            switch (step)
            {
                case PosStep: ApplyPosition(frame.Pos); break;
                case TrackStep: ApplyTrack(frame.Track); break;
                case CourseStep: ApplyCourse(frame); break;
                case CurrentStep: ApplyCurrent(frame); break;
                default: ApplyLaylines(frame); break;
            }
            _stepGates[step].Recover();
            return true;
        }
        catch (Exception ex)
        {
            if (_stepGates[step].ShouldLog())
                _logger.LogWarning(ex, "[map] own ship: the frame's {Step} failed (repeats are not logged until it succeeds again)",
                    StepNames[step]);
            return false;
        }
    }

    private void ApplyPosition(FramePos? frame)
    {
        if (frame is not { } pos) return;
        var boat = new GeoPosition(pos.Lat, pos.Lon);
        bool moved = !_hasBoat || !boat.Equals(_boat);
        if (moved || !Nullable.Equals(pos.IconTrueRad, _pos.IconTrueRad) || pos.PositionStale != _pos.PositionStale)
            _boatDirty = true;
        _hasBoat = true;
        _boat = boat;
        _pos = pos;
        if (moved)
        {
            // A boat that moved into another world copy takes its figures along.
            if (ResolveBoatCopy()) AllDirty();
        }
        // Nothing starts at a stale fix but the faded boat: the MOB line and
        // the own CPA projection go until a fresh one.
        if (pos.PositionStale) foreach (var listener in _listeners) listener.SetBoatPosition(null, null);
        else foreach (var listener in _listeners) listener.SetBoatPosition(pos.Lat, pos.Lon);
        if (moved || pos.PositionStale != _ringsStale) _ringsDirty = _candidatesDirty = true;
        _ringsStale = pos.PositionStale;
        UpdateVector();
    }

    private void ApplyTrack(double[]? track)
    {
        if (track is null) return;
        if (track.Length < 5) throw new ArgumentException("a track segment is [lat, lon, bucket, prevLat, prevLon]", nameof(track));
        _track.AppendFix(track[0], track[1], track[2], track[3], track[4]);
    }

    private void ApplyCourse(in FramePayload frame)
    {
        if (frame.Course is { } course)
        {
            // Not while the active route is edited: its overlay is hidden.
            if (_overlayHidden) return;
            var changes = _course.Update(_boat, course);
            if ((changes & CourseLineChanges.PulseStarted) != 0) _pulse.Start();
            if ((changes & (CourseLineChanges.Bearing | CourseLineChanges.Ring)) != 0) _courseDirty = true;
            if ((changes & CourseLineChanges.Pulse) != 0) _pulse.Invalidate();
            if (course.Stopping != _stopping)
            {
                _stopping = course.Stopping;
                _courseDirty = true;
                _pulse.Invalidate();
            }
        }
        else if (frame.ClearCourse) ClearCourse();
    }

    private void ApplyCurrent(in FramePayload frame)
    {
        if (frame.Current is { } current)
        {
            _currentRecord = current;
            if (_shipLines) SetCurrent(current);
            else if (_current.IsVisible)
            {
                _current.Clear();
                _currentDirty = true;
            }
        }
        else if (frame.ClearCurrent)
        {
            _currentRecord = null;
            if (!_current.IsVisible) return;
            _current.Clear();
            _currentDirty = true;
        }
    }

    private void ApplyLaylines(in FramePayload frame)
    {
        if (frame.Laylines is { } laylines)
        {
            if (_laylines.Update(At(laylines.Lat, laylines.Lon), laylines) != LaylineChanges.None) _laylinesDirty = true;
        }
        else if (frame.ClearLaylines && _laylines.IsDrawn)
        {
            _laylines.Clear();
            _laylinesDirty = true;
        }
    }

    private void SetCurrent(in FrameCurrentArrow current)
    {
        if (_current.Update(At(current.Lat, current.Lon), current)) _currentDirty = true;
    }

    // The projected boat when a record carries its fix (MapFrameBuilder
    // copies it), else that record's own point.
    private GeoPosition At(double lat, double lon) =>
        _hasBoat && lat.Equals(_boat.Lat) && lon.Equals(_boat.Lon) ? _boat : new GeoPosition(lat, lon);

    private void UpdateVector()
    {
        if (!_hasBoat || !_shipLines) return;
        var changes = _vector.Update(_boat, _pos, _cogMinutes);
        if (changes == CogVectorChanges.None) return;
        _vectorDirty = _candidatesDirty = true;
        if ((changes & CogVectorChanges.Label) == 0) return;
        _vectorText = _vectorTexts.Get(_vector.Label);
    }

    private void ClearCourse()
    {
        if (!_course.IsDrawn) return;
        _course.Clear();
        _courseDirty = true;
        _pulse.Invalidate();
    }

    private void AllDirty()
    {
        FiguresDirty();
        _candidatesDirty = true;
        _host.RequestFrame();
    }

    private void FiguresDirty()
    {
        _boatDirty = _vectorDirty = _currentDirty = _courseDirty = _laylinesDirty = _ringsDirty = true;
        _pulse.Invalidate();
    }

    // --- Frame -------------------------------------------------------------------------------

    // The Layers phase.
    void IFrameStage.Run(double t)
    {
        var camera = _host.Camera;
        if (camera.Version != _cameraVersion)
        {
            bool originMoved = _origin.Update(camera);
            if (ResolveBoatCopy() | originMoved) FiguresDirty();
            _cameraVersion = camera.Version;
        }
        if (_host.Atlas.Version != _atlasVersion)
        {
            _atlasVersion = _host.Atlas.Version;
            _boatDirty = true;
            _pulse.Invalidate();
        }
        if (_candidatesDirty) OfferLabels();
        var origin = _origin.Value;
        if (_boatDirty)
        {
            _markers.WriteBoat(_hasBoat ? _drawnBoat : null, _pos.IconTrueRad, _pos.PositionStale, origin);
            _boatDirty = false;
        }
        if (_vectorDirty)
        {
            _lines.WriteVector(_vector, _shift, origin, _colors.Own);
            _vectorDirty = false;
        }
        if (_currentDirty)
        {
            _lines.WriteCurrent(_current, _shift, origin, _colors.Current);
            _currentDirty = false;
        }
        if (_courseDirty)
        {
            _lines.WriteCourse(_course, _stopping, _shift, origin, _colors.Bearing);
            _courseDirty = false;
        }
        if (_laylinesDirty)
        {
            _lines.WriteLaylines(_laylines, _shift, origin, _colors.Starboard, _colors.Port);
            _laylinesDirty = false;
        }
        if (_ringsDirty)
        {
            _lines.WriteRings(_rings, _hasBoat && !_pos.PositionStale ? _drawnBoat : null, _boat.Lat, camera.Scale, _colors.Ring);
            _ringsDirty = false;
        }
        _pulse.Write(t, _course.HasPulse ? new WorldPoint(_course.Destination.X + _shift, _course.Destination.Y) : null,
            _stopping ? OwnShipLines.StoppingOpacity : 1, origin);
    }

    // The boat's world copy for this camera; true when the figures' shift
    // changed (they move with the boat).
    private bool ResolveBoatCopy()
    {
        if (!_hasBoat) return false;
        var world = _boat.World;
        _drawnBoat = WorldWrap.NearView(world, _host.Camera);
        double shift = _drawnBoat.X - world.X;
        if (shift == _shift) return false;
        _shift = shift;
        return true;
    }

    // The candidates: the boat (the Danger prefix), the vector label, the
    // ring labels.
    private void OfferLabels()
    {
        _candidatesDirty = false;
        int n = 0;
        if (_hasBoat)
            _candidates[n++] = LabelCandidate.SymbolOnly(BoatKey, _boat.World, LabelPriority.OwnShip, OwnShipMarkers.BoatSizePx);
        _dangerCount = n;
        if (_vector.IsVisible && _vectorText.Length > 0)
            _candidates[n++] = new LabelCandidate(VectorKey, _vector.Segment.End, VectorLabelOffsetPx, 0, LabelAlign.Right,
                LabelPriority.OwnShip, LabelLook.Vector, _vectorText, 0);
        if (_hasBoat && !_pos.PositionStale)
        {
            for (int ring = 0; ring < _rings.Drawn; ring++)
                _candidates[n++] = new LabelCandidate(FirstRingKey + ring, _rings.LabelAnchor(ring, _boat.Lat, _boat.Lon), 0, 0,
                    LabelAlign.Center, LabelPriority.Poi, LabelLook.RangeRing, _rings.Label(ring), 0);
        }
        // Drop the strings of candidates that left, so they can go.
        if (_candidateCount > n) Array.Clear(_candidates, n, _candidateCount - n);
        _candidateCount = n;
        _labelVersion++;
    }

    // The theme changed.
    private void OnColors()
    {
        _markers.AddSprites(_colors.Own);
        _pulse.SetColor(_colors.Bearing);
        _labels.LeaderColor = _colors.Own;
        AllDirty();
    }

    // --- Hits --------------------------------------------------------------------------------

    /// <summary>The boat, a dot of its box's size where it is drawn.</summary>
    public void Test(HitTester tester)
    {
        if (!_hasBoat) return;
        var touch = tester.World;
        double reach = tester.ReachPx(OwnShipMarkers.BoatSizePx / 2.0) / tester.Camera.Scale;
        var at = _boat.World;
        if (Math.Abs(WorldWrap.Near(at.X, touch.X) - touch.X) > reach || Math.Abs(at.Y - touch.Y) > reach) return;
        tester.TestPolyline(new HitTarget(SceneSlot.Icons, OwnShipMarkers.BoatOrder, _markers.Boat, BoatKey),
            new ReadOnlySpan<WorldPoint>(in at), OwnShipMarkers.BoatSizePx);
    }

    /// <summary>Takes the layer off the engine: its stages, hit and label
    /// source, and batches. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.RemoveStage(FramePhase.Layers, this);
        _host.RemoveStage(FramePhase.Labels, _labelStage);
        _host.RemoveHitSource(this);
        _host.RemoveLabelSource(this);
        _colors.Dispose();
        _labels.Dispose();
        _markers.Dispose();
        _pulse.Dispose();
        _lines.Dispose();
        // The removals reach the renderer in the next frame.
        _host.RequestFrame();
    }

    private sealed class LabelStage(OwnShipLayer layer) : IFrameStage
    {
        public void Run(double t) => layer._labels.Write(layer._origin.Value);
    }
}
