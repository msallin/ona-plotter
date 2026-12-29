using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Radar;
using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Services.Radar;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Radar;

/// <summary>
/// The radar on the chart: the chart's <see cref="IRadarLayer"/> (the
/// helm's radar display settings) and its <see cref="IRadarOverlayHost"/>
/// (the overlays <see cref="RadarOverlayManager"/> opens, one
/// <see cref="RadarPicture"/> per radar, so a dual-range radar's two ranges
/// are two pictures):
/// <list type="bullet">
/// <item>The own boat (position, null while the fix is stale, and the true
/// heading) comes from the page's frame (<see cref="ApplyFrame"/>).</item>
/// <item>An overlay starts with its config's wire bearing and clutter
/// filter; the settings then apply to every picture at once: the range
/// rings (on, 4 by default, 1..8), the wire bearing, the clutter filter
/// (each picture's colour table), the bearing trim (turns every picture in
/// its next frame).</item>
/// <item>The page hidden (<see cref="IPageVisibility"/>) closes every spoke
/// socket; shown again, they reopen, each picture kept while its last
/// spoke is under <see cref="RadarStreamStateMachine.StaleAfter"/> old
/// (what no new spoke painted over goes at that age) and cleared
/// otherwise.</item>
/// <item>The rings' labels (<see cref="LabelLook.RadarRing"/>, the outer
/// one <see cref="LabelLook.RadarRingActive"/>) sit on each ring's top, the
/// box above it; offered again whenever a picture's rings or their place
/// change (a new range included).</item>
/// </list>
/// The pictures draw in a Layers stage, the labels in a Labels stage. A
/// steady frame and a spoke frame allocate nothing.
/// </summary>
public sealed class RadarLayer : IRadarLayer, IRadarOverlayHost, IOwnFrameListener, ILabelSource, IFrameStage, IDisposable
{
    /// <summary>The rings' colour.</summary>
    public const string RingToken = "var(--map-radar-ring, #94a3b8)";

    /// <summary>Draw order of the ring labels in <see cref="SceneSlot.Labels"/>.</summary>
    public const int LabelOrder = 40;

    private const int DefaultRingsCount = 4;

    private readonly GlEngineHost _host;
    private readonly ThemeColors _colors;
    private readonly ILogger _logger;
    private readonly IRadarSpokeTransport _transport;
    private readonly TimeProvider _time;
    private readonly List<RadarPicture> _pictures = [];
    private readonly PlacedLabelBatch _labels;
    private readonly CameraOrigin _origin = new();
    private readonly LabelsStage _labelsStage;
    private readonly IDisposable? _visibility;
    private int[] _offeredVersions = new int[2];
    private LabelCandidate[] _candidates = new LabelCandidate[2 * RadarRings.MaxCount];
    private int _candidateCount;
    private long _labelVersion;
    private bool _candidatesDirty;
    private long _nextKeyBase;
    private bool _paused;
    private bool _disposed;

    /// <param name="transport">Opens the spoke sockets; null for
    /// <see cref="RadarSpokeStream"/> (<c>ClientWebSocket</c>).</param>
    /// <param name="time">The streams' timers (reconnects, the stale
    /// watchdog); null for the system clock.</param>
    /// <param name="visibility">The page's visibility; null for a page that
    /// is always visible.</param>
    public RadarLayer(GlEngineHost host, GlyphAtlas glyphs, ILogger logger, IRadarSpokeTransport? transport = null,
        TimeProvider? time = null, IPageVisibility? visibility = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = time ?? TimeProvider.System;
        _transport = transport ?? new RadarSpokeStream(logger, _time);
        // Every picture reads its rings' colour in each frame.
        _colors = new ThemeColors(host, static () => { }, RingToken);
        // No leaders: ring labels are never Danger, the placer never moves them.
        _labels = new PlacedLabelBatch(host, glyphs, this, LabelOrder, 0, Rgba.Transparent);
        _labelsStage = new LabelsStage(this);
        host.AddStage(FramePhase.Layers, this);
        host.AddStage(FramePhase.Labels, _labelsStage);
        host.AddLabelSource(this);
        _visibility = visibility?.Watch(SetPaused);
    }

    /// <summary>Raised on every stream state change: (radarId, state).</summary>
    public event Action<string, RadarStreamState>? SpokeStreamStateChanged;

    public IRadarOverlayHost Overlays => this;

    /// <summary>Own boat, null while unknown or the fix is stale.</summary>
    public double? BoatLatitude { get; private set; }

    /// <inheritdoc cref="BoatLatitude"/>
    public double? BoatLongitude { get; private set; }

    /// <summary>Own true heading in radians; null when unknown.</summary>
    public double? HeadingRad { get; private set; }

    /// <summary>The helm's trim in degrees, as given:
    /// <see cref="RadarSpokeMath.BearingTrimSpokes"/> holds it to its range.</summary>
    public double BearingCorrectionDeg { get; private set; }

    public bool RingsEnabled { get; private set; } = true;

    public int RingsCount { get; private set; } = DefaultRingsCount;

    public Rgba RingColor => _colors[0];

    /// <summary>The open pictures, in the order they were started (tests).</summary>
    internal IReadOnlyList<RadarPicture> Pictures => _pictures;

    // --- The overlays (IRadarOverlayHost) ------------------------------------------------------

    /// <exception cref="RadarOverlayException">The spoke URL is not ws/wss,
    /// or the picture is one the chart cannot hold (its geometry, or this
    /// GPU's texture limit).</exception>
    public Task<bool> StartOverlayAsync(RadarOverlayStartConfig cfg, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        if (_disposed) return NotStarted;
        if (Find(cfg.RadarId) is { } existing)
        {
            // The manager forgets the stream state of a start it saw fail;
            // say again where this overlay stands.
            existing.Stream.ReportState();
            return Started;
        }
        if (!Uri.TryCreate(cfg.SpokeDataUrl, UriKind.Absolute, out var url) || url.Scheme is not ("ws" or "wss"))
            throw new RadarOverlayException("the spoke URL is not a WebSocket URL");
        if (!RadarPolarImage.TryCreate(cfg.SpokesPerRevolution, cfg.MaxSpokeLength, cfg.HasSparseSpokes, cfg.Legend,
                cfg.ClutterFilter, out var image))
            throw new RadarOverlayException($"{cfg.SpokesPerRevolution} spokes of {cfg.MaxSpokeLength} cells is no picture the chart can hold");
        // Known once mounted (0 before), and a lost context's limit is not
        // the restored one's: the picture then finds out when it makes its
        // textures and reports NoGpu.
        int max = _host.IsContextLost ? 0 : _host.Bridge.MaxTextureSize();
        if (max >= 1 && !RadarPictureTextures.Fits(image, max, out _))
            throw new RadarOverlayException($"{cfg.SpokesPerRevolution} spokes of {image.CellsPerSpoke} cells do not fit this device's {max} px GPU textures");
        var picture = new RadarPicture(this, _host, cfg, _nextKeyBase, url, image, _paused, _transport, _time, _logger);
        _nextKeyBase += RadarRings.MaxCount;
        _pictures.Add(picture);
        picture.Connect();
        _candidatesDirty = true;
        _host.RequestFrame();
        return Started;
    }

    public Task StopOverlayAsync(string radarId, CancellationToken ct = default)
    {
        if (Find(radarId) is { } picture)
        {
            _pictures.Remove(picture);
            picture.Dispose();
            _candidatesDirty = true;
            _host.RequestFrame();
        }
        return Task.CompletedTask;
    }

    public Task<bool> UpdateRangeAsync(string radarId, int range, CancellationToken ct = default)
    {
        // Taken whether or not the overlay is open.
        Find(radarId)?.SetControlRange(range);
        return Started;
    }

    public Task<bool> UpdateAntennaOffsetAsync(string radarId, RadarAntennaOffset offset, CancellationToken ct = default)
    {
        Find(radarId)?.SetAntennaOffset(offset);
        return Started;
    }

    private static readonly Task<bool> Started = Task.FromResult(true);
    private static readonly Task<bool> NotStarted = Task.FromResult(false);

    private RadarPicture? Find(string radarId)
    {
        foreach (var p in _pictures)
            if (p.RadarId == radarId) return p;
        return null;
    }

    internal void RaiseState(string radarId, RadarStreamState state) => SpokeStreamStateChanged?.Invoke(radarId, state);

    // --- The own boat and the page -------------------------------------------------------------

    /// <summary>The own boat from the page's frame (<see cref="SetBoat"/>);
    /// one without a position changes nothing.</summary>
    public void ApplyFrame(FramePayload frame)
    {
        if (frame.Pos is { } pos)
            SetBoat(pos.PositionStale ? null : pos.Lat, pos.PositionStale ? null : pos.Lon, pos.HeadingTrueRad);
    }

    /// <summary>The own boat: the fix (null while it is stale: from the next
    /// spoke frame on NO FIX rather than a picture placed where the boat was)
    /// and the true heading (null when unknown; never magnetic or COG). A
    /// position change re-places the pictures, a heading change only those
    /// whose antenna sits off the GPS.</summary>
    public void SetBoat(double? latitude, double? longitude, double? headingTrueRad)
    {
        double? heading = headingTrueRad is double h && double.IsFinite(h) ? h : null;
        if (!Nullable.Equals(heading, HeadingRad))
        {
            HeadingRad = heading;
            foreach (var p in _pictures) p.SetHeading(heading);
        }
        if (Nullable.Equals(latitude, BoatLatitude) && Nullable.Equals(longitude, BoatLongitude)) return;
        BoatLatitude = latitude;
        BoatLongitude = longitude;
        if (_pictures.Count > 0) _host.RequestFrame();
    }

    /// <summary>The page went hidden (true) or visible again: every spoke
    /// socket closes, and reopens with its picture if that is still fresh
    /// (<see cref="RadarStreamStateMachine.Resume"/>). A picture started
    /// while hidden opens no socket until shown.</summary>
    public void SetPaused(bool paused)
    {
        if (_disposed || paused == _paused) return;
        _paused = paused;
        foreach (var p in _pictures)
        {
            // Each on its own: after a failing one, the next must not stay
            // on the chart unjudged.
            try
            {
                p.SetPaused(paused);
            }
            catch (Exception ex)
            {
                _logger.LogHandledError($"Radar {p.RadarId}: the spoke stream failed to {(paused ? "pause" : "resume")}", ex);
            }
        }
    }

    // --- Settings (IRadarLayer) -----------------------------------------------------------------

    public void SetRadarRangeRings(bool enabled, int count)
    {
        RingsEnabled = enabled;
        RingsCount = Math.Clamp(count, 1, RadarRings.MaxCount);
        if (_pictures.Count > 0) _host.RequestFrame();
    }

    /// <summary>The unit of the rings' labels.</summary>
    internal Unit DistanceUnit { get; private set; } = Unit.NauticalMiles;

    public void SetUnits(UnitSystem units)
    {
        if (units.Distance == DistanceUnit) return;
        DistanceUnit = units.Distance;
        if (_pictures.Count == 0) return;
        _candidatesDirty = true;
        _host.RequestFrame();
    }

    public void SetRadarUseWireBearing(bool value)
    {
        foreach (var p in _pictures) p.SetUseWireBearing(value);
    }

    public void SetRadarClutterFilter(bool enabled)
    {
        foreach (var p in _pictures) p.Image.SetClutterFilter(enabled);
        if (_pictures.Count > 0) _host.RequestFrame();
    }

    public void SetRadarBearingCorrection(double degrees)
    {
        BearingCorrectionDeg = degrees;
        if (_pictures.Count > 0) _host.RequestFrame();
    }

    // --- The frame ---------------------------------------------------------------------------------

    /// <summary>The Layers stage: every picture places itself, uploads and
    /// writes its batches; labels follow any picture whose rings moved.</summary>
    public void Run(double t)
    {
        var camera = _host.Camera;
        Buffers.EnsureCapacityKeeping(ref _offeredVersions, _pictures.Count);
        for (int i = 0; i < _pictures.Count; i++)
        {
            var p = _pictures[i];
            p.Draw(camera);
            if (p.LabelVersion != _offeredVersions[i]) _candidatesDirty = true;
        }
        if (_candidatesDirty) OfferLabels();
    }

    // The ring labels of every placed picture, each on its ring's top.
    private void OfferLabels()
    {
        _candidatesDirty = false;
        int needed = _pictures.Count * RadarRings.MaxCount;
        Buffers.EnsureCapacityKeeping(ref _candidates, needed);
        int n = 0;
        for (int i = 0; i < _pictures.Count; i++)
        {
            var p = _pictures[i];
            _offeredVersions[i] = p.LabelVersion;
            int count = p.RingCount;
            for (int ring = 0; ring < count; ring++)
            {
                bool active = ring == count - 1;
                _candidates[n++] = new LabelCandidate(p.LabelKeyBase + ring, p.RingTop(ring), 0, 0, LabelAlign.Above,
                    LabelPriority.Poi, active ? LabelLook.RadarRingActive : LabelLook.RadarRing, p.RingText(ring), 0);
            }
        }
        if (_candidateCount > n) Array.Clear(_candidates, n, _candidateCount - n);
        _candidateCount = n;
        _labelVersion++;
    }

    long ILabelSource.LabelVersion => _labelVersion;

    ReadOnlySpan<LabelCandidate> ILabelSource.LabelCandidates => _candidates.AsSpan(0, _candidateCount);

    // Ring labels are never Danger.
    int ILabelSource.DangerCount => 0;

    // The Labels phase: the placed labels.
    private void WriteLabels()
    {
        _origin.Update(_host.Camera);
        _labels.Write(_origin.Value);
    }

    private sealed class LabelsStage(RadarLayer layer) : IFrameStage
    {
        public void Run(double t) => layer.WriteLabels();
    }

    /// <summary>Closes every stream and frees its textures and batches. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _visibility?.Dispose();
        foreach (var p in _pictures) p.Dispose();
        _pictures.Clear();
        _host.RemoveStage(FramePhase.Layers, this);
        _host.RemoveStage(FramePhase.Labels, _labelsStage);
        _host.RemoveLabelSource(this);
        _labels.Dispose();
        _colors.Dispose();
    }
}
