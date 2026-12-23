using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.OwnShip;

/// <summary>
/// The own ship's tracks on the GL chart (<see cref="ITrackLayer"/>), in
/// <see cref="SceneSlot.Tracks"/>, coloured by speed as the Leaflet chart
/// colours them (2.5 px at 0.8, <see cref="SpeedColor.PaletteFor"/> indexed
/// by the bucket every segment carries, the night palette in night mode):
/// <list type="bullet">
/// <item><b>The own trail</b> (<c>trackRuns.js</c>): seeded from the page's
/// runs (<see cref="SetColoredTrackAsync"/>) and grown by one segment per
/// emitted frame track (<see cref="AppendFix"/>, from the own-ship layer),
/// capped at <see cref="TrackRuns.LeafletMaxSegments"/> by dropping the
/// oldest (<see cref="TrackRuns"/>). Its line records live in a ring
/// numbered like the trail's segments and go to a <see cref="ChunkedBatch"/>
/// as the ring's two halves, so a fix encodes one record and re-uploads the
/// one or two chunks it touches. Its extent is "zoom to track"
/// (<see cref="ITrackExtent"/>).</item>
/// <item><b>The server track</b> (<c>setServerTrack</c>): split into
/// same-bucket strokes (<see cref="TrackSplit"/>), clipped to the view padded
/// by half its size each way when the helm asks for it, and split again
/// only once the view leaves that box (checked on a camera change while no
/// gesture runs, so a follow pan counts and a drag does not until it rests:
/// Leaflet's <c>moveend</c>). Drawn over the trail, as Leaflet adds it later.</item>
/// </list>
/// Records are relative to an origin near the camera (<see cref="CameraOrigin"/>)
/// with every segment placed next to it; a new origin or palette re-encodes
/// both. A steady fix allocates nothing; a seed, a server track and a re-clip
/// grow their buffers once to the largest seen.
/// </summary>
public sealed class OwnTrackLayer : ITrackLayer, ITrackExtent, IFrameStage, IDisposable
{
    public const float WidthPx = 2.5f;
    public const double Opacity = 0.8;

    /// <summary>Draw orders in <see cref="SceneSlot.Tracks"/>: the trail, then
    /// the server track over it.</summary>
    public const int TrailOrder = 0;
    public const int ServerOrder = 1;

    /// <summary>Records per trail chunk: a fix re-uploads at most two chunks
    /// of this many segments.</summary>
    public const int TrailRecordsPerChunk = 128;

    private readonly GlEngineHost _host;
    private readonly ILogger _logger;
    private readonly TrackRuns _runs = new(TrackRuns.LeafletMaxSegments);
    private readonly ChunkedBatch _trail;
    private readonly ChunkedBatch _server;
    private readonly CameraOrigin _origin = new();
    private readonly float[] _trailRing = new float[TrackRuns.LeafletMaxSegments * LineRecord.Floats];
    private Rgba[] _palette = [];
    private bool _night;

    // The trail encoded in _trailRing: segments up to _encodedEnd, relative
    // to _encodedOrigin. A segment never changes once stored, so only the
    // ones from _encodedEnd on are new (all after a seed, a new origin or a
    // palette).
    private long _encodedEnd;
    private WorldPoint _encodedOrigin;
    private bool _trailReencode = true;
    private bool _trailDirty;

    private double[][]? _serverCoords;
    private bool _clipToBounds;
    private GeoBounds? _clip;
    private TrackSegment[] _serverSegments = [];
    private int _serverCount;
    private float[] _serverRecords = [];
    private bool _serverSplitDirty;
    private bool _serverEncodeDirty;

    private long _cameraVersion = -1;
    private bool _settled;
    private readonly Action<GeoBounds> _onBounds;
    private LogGate _seedFailed = LogGate.UntilRecovered();
    private LogGate _appendFailed = LogGate.UntilRecovered();
    private LogGate _serverFailed = LogGate.UntilRecovered();
    private bool _disposed;

    /// <param name="host">The chart's engine.</param>
    /// <param name="logger">Where a malformed track is reported, once until
    /// one is taken again.</param>
    public OwnTrackLayer(GlEngineHost host, ILogger logger)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _trail = new ChunkedBatch(host.Scene, SceneSlot.Tracks, BatchKind.Lines, LineRecord.Floats, TrailRecordsPerChunk);
        _server = new ChunkedBatch(host.Scene, SceneSlot.Tracks, BatchKind.Lines, LineRecord.Floats);
        ResolvePalette();
        _onBounds = OnBoundsChanged;
        host.Camera.BoundsChanged += _onBounds;
        host.AddStage(FramePhase.Layers, this);
    }

    /// <summary>The camera animations (the view's): a move they make is not
    /// a rest, so the server track's clip waits for them to settle.</summary>
    public CameraAnimator? Animator { get; set; }

    /// <summary>The trail's segments (tests).</summary>
    internal TrackRuns Trail => _runs;

    /// <summary>The trail and server-track streams (tests).</summary>
    internal ChunkedBatch TrailBatch => _trail;
    internal ChunkedBatch ServerBatch => _server;

    /// <summary>The server-track segments drawn (tests).</summary>
    internal int ServerSegments => _serverCount;

    /// <summary>Server-track splits done (tests).</summary>
    internal int SplitCount { get; private set; }

    /// <summary>The clip the server track was last split for, or null when it
    /// is not clipped (tests).</summary>
    internal GeoBounds? Clip => _clip;

    /// <summary>The batches' shared origin (tests).</summary>
    internal WorldPoint Origin => _origin.Value;

    // --- ITrackLayer -------------------------------------------------------------------------

    /// <summary>Replaces the trail with the page's runs; an empty seed clears
    /// it. A malformed seed leaves the trail empty and is logged.</summary>
    public Task SetColoredTrackAsync(TrackPolylineRun[] runs)
    {
        if (_disposed) return Task.CompletedTask;
        try
        {
            _runs.Seed(runs ?? []);
            _seedFailed.Recover();
        }
        catch (ArgumentException ex)
        {
            if (_seedFailed.ShouldLog()) _logger.LogWarning(ex, "[map] own track seed refused: {Reason}", ex.Message);
        }
        _trailReencode = true;
        TrailChanged();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Appends the frame's track segment <c>prev -> (lat, lon)</c> in speed
    /// bucket <paramref name="bucket"/> (<see cref="FramePayload.Track"/>);
    /// a malformed one is dropped and logged. Allocation free.
    /// </summary>
    public void AppendFix(double lat, double lon, double bucket, double prevLat, double prevLon)
    {
        if (_disposed) return;
        try
        {
            if (!(bucket >= 0 && bucket <= int.MaxValue) || bucket != Math.Floor(bucket))
                throw new ArgumentOutOfRangeException(nameof(bucket), bucket, "a speed bucket is a whole number from 0");
            _runs.Append(lat, lon, (int)bucket, prevLat, prevLon);
            _appendFailed.Recover();
            TrailChanged();
        }
        catch (ArgumentException ex)
        {
            if (_appendFailed.ShouldLog()) _logger.LogWarning(ex, "[map] own track fix refused: {Reason}", ex.Message);
        }
    }

    public Task SetServerTrackAsync(double[][] coords, bool clipToBounds)
    {
        if (_disposed) return Task.CompletedTask;
        _serverCoords = coords is { Length: > 0 } ? coords : null;
        _clipToBounds = clipToBounds;
        ServerChanged();
        return Task.CompletedTask;
    }

    public Task SetServerTrackClipToBoundsAsync(bool enabled)
    {
        if (_disposed) return Task.CompletedTask;
        _clipToBounds = enabled;
        ServerChanged();
        return Task.CompletedTask;
    }

    public Task ClearServerTrackAsync()
    {
        if (_disposed) return Task.CompletedTask;
        _serverCoords = null;
        _clipToBounds = false;
        ServerChanged();
        return Task.CompletedTask;
    }

    public Task SetNightModeAsync(bool enabled)
    {
        if (_disposed || enabled == _night) return Task.CompletedTask;
        _night = enabled;
        ResolvePalette();
        _trailReencode = true;
        _serverEncodeDirty = true;
        TrailChanged();
        return Task.CompletedTask;
    }

    // --- ITrackExtent ------------------------------------------------------------------------

    /// <summary>The trail's bounding box (Leaflet's <c>trackLayer.getBounds()</c>);
    /// false without a segment. Longitudes run on past ±180 for a trail
    /// across the antimeridian, so the box is the short one.</summary>
    public bool TryGetBounds(out GeoBounds bounds)
    {
        bounds = default;
        if (_runs.Count == 0) return false;
        double x0 = double.PositiveInfinity, y0 = double.PositiveInfinity;
        double x1 = double.NegativeInfinity, y1 = double.NegativeInfinity;
        // The trail is continuous fix to fix: one box in world units.
        Extend(_runs.Head, ref x0, ref y0, ref x1, ref y1);
        Extend(_runs.Tail, ref x0, ref y0, ref x1, ref y1);
        var (north, west) = Projection.ToLatLon(new WorldPoint(x0, y0));
        var (south, east) = Projection.ToLatLon(new WorldPoint(x1, y1));
        bounds = new GeoBounds(south, west, north, east);
        return true;
    }

    private static void Extend(ReadOnlySpan<TrackSegment> segments, ref double x0, ref double y0, ref double x1, ref double y1)
    {
        foreach (ref readonly var s in segments)
        {
            x0 = Math.Min(x0, Math.Min(s.Start.X, s.End.X));
            x1 = Math.Max(x1, Math.Max(s.Start.X, s.End.X));
            y0 = Math.Min(y0, Math.Min(s.Start.Y, s.End.Y));
            y1 = Math.Max(y1, Math.Max(s.Start.Y, s.End.Y));
        }
    }

    // --- Frame -------------------------------------------------------------------------------

    void IFrameStage.Run(double t)
    {
        var camera = _host.Camera;
        // A clipped track follows the view once it rests or a follow pan
        // moves it (Leaflet's moveend): split again when it left the clip.
        bool rested = _settled;
        _settled = false;
        if (camera.Version != _cameraVersion)
        {
            _cameraVersion = camera.Version;
            if (_origin.Update(camera))
            {
                _serverEncodeDirty = true;
                _trailDirty = true;
            }
            // A follow pan (no gesture, no animation) counts as a rest; a
            // drag, a fling or an animated move checks once it settles.
            if (_host.Gestures.IsIdle && Animator?.IsActive != true) rested = true;
        }
        if (rested && _clipToBounds && _serverCoords is not null && !_serverSplitDirty
            && (_clip is not { } clip || !TrackSplit.Covers(clip, camera.VisibleBounds())))
            _serverSplitDirty = true;
        if (_trailDirty) WriteTrail();
        if (_serverSplitDirty) SplitServer(camera);
        if (_serverEncodeDirty) WriteServer();
    }

    // The camera came to rest: the frame this asks for checks the clip.
    private void OnBoundsChanged(GeoBounds bounds)
    {
        if (!_clipToBounds || _serverCoords is null) return;
        _settled = true;
        _host.RequestFrame();
    }

    private void TrailChanged()
    {
        _trailDirty = true;
        _host.RequestFrame();
    }

    private void ServerChanged()
    {
        _serverSplitDirty = true;
        _host.RequestFrame();
    }

    // The trail's new segments (or all, after a seed, a new origin or a
    // palette) into the ring, then the ring to the batch.
    private void WriteTrail()
    {
        _trailDirty = false;
        if (_runs.Count == 0)
        {
            _trail.Remove();
            _encodedEnd = _runs.End;
            _trailReencode = false;
            return;
        }
        long first = _runs.First, end = _runs.End;
        var origin = _origin.Value;
        long from = _trailReencode || origin != _encodedOrigin || _encodedEnd < first ? first : _encodedEnd;
        for (long k = from; k < end; k++) Encode(_runs[k], _trailRing.AsSpan(Slot(k) * LineRecord.Floats), origin);
        _encodedEnd = end;
        _encodedOrigin = origin;
        _trailReencode = false;

        int count = (int)(end - first);
        int start = Slot(first);
        int headCount = Math.Min(count, TrackRuns.LeafletMaxSegments - start);
        var head = _trailRing.AsSpan(start * LineRecord.Floats, headCount * LineRecord.Floats);
        var tail = _trailRing.AsSpan(0, (count - headCount) * LineRecord.Floats);
        _trail.Set(origin, head, tail, first, from, TrailOrder);
    }

    private static int Slot(long segment) => (int)(segment % TrackRuns.LeafletMaxSegments);

    // The server track split for the current clip (or whole).
    private void SplitServer(MapCamera camera)
    {
        _serverSplitDirty = false;
        _serverEncodeDirty = true;
        SplitCount++;
        _clip = null;
        _serverCount = 0;
        if (_serverCoords is not { } coords) return;
        if (_serverSegments.Length < coords.Length - 1) _serverSegments = new TrackSegment[coords.Length - 1];
        try
        {
            if (_clipToBounds)
            {
                var clip = TrackSplit.ClipFor(camera.VisibleBounds());
                _clip = clip;
                _serverCount = TrackSplit.Split(coords, clip, _serverSegments);
            }
            else _serverCount = TrackSplit.Split(coords, _serverSegments);
            _serverFailed.Recover();
        }
        catch (ArgumentException ex)
        {
            _serverCount = 0;
            if (_serverFailed.ShouldLog()) _logger.LogWarning(ex, "[map] server track refused: {Reason}", ex.Message);
        }
    }

    private void WriteServer()
    {
        _serverEncodeDirty = false;
        if (_serverCount == 0)
        {
            _server.Remove();
            return;
        }
        int floats = _serverCount * LineRecord.Floats;
        if (_serverRecords.Length < floats) _serverRecords = new float[floats];
        var origin = _origin.Value;
        for (int i = 0; i < _serverCount; i++) Encode(_serverSegments[i], _serverRecords.AsSpan(i * LineRecord.Floats), origin);
        _server.Set(origin, _serverRecords.AsSpan(0, floats), order: ServerOrder);
    }

    // One segment relative to the origin, its start next to the origin and
    // its end continuing from the start.
    private void Encode(in TrackSegment s, Span<float> record, WorldPoint origin)
    {
        double startX = WorldWrap.Near(s.Start.X, origin.X);
        double endX = s.End.X + (startX - s.Start.X);
        var palette = _palette;
        var color = palette[Math.Min(s.Bucket, palette.Length - 1)];
        LineRecord.Write(record, (float)(startX - origin.X), (float)(s.Start.Y - origin.Y), (float)(endX - origin.X),
            (float)(s.End.Y - origin.Y), 0, WidthPx, 0, 0, color);
    }

    private void ResolvePalette()
    {
        var css = SpeedColor.PaletteFor(_night);
        if (_palette.Length != css.Length) _palette = new Rgba[css.Length];
        for (int i = 0; i < css.Length; i++) _palette[i] = Rgba.FromPacked(_host.Bridge.ResolveColor(css[i])).WithOpacity(Opacity);
    }

    /// <summary>Takes the layer off the engine and its batches out of the
    /// scene. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.Camera.BoundsChanged -= _onBounds;
        _host.RemoveStage(FramePhase.Layers, this);
        _trail.Destroy();
        _server.Destroy();
        _host.RequestFrame();
    }
}
