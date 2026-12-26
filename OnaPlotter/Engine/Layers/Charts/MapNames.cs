using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// The names of the vector base map on a map that draws it (the chart and the
/// History map): of harbours, airports, reserves, towns, islands, bays and
/// rivers (<see cref="OsmBaseNames"/>), read from its tiles as those are
/// decoded (<see cref="NameReader"/>).
///
/// <para><b>Apart from the other labels.</b> The names of the map must never
/// cost a vessel, a mark or an alarm its label. They have an atlas of their own
/// (<see cref="Glyphs"/>), are placed after and around everything the
/// <see cref="LabelPlacer"/> has placed (<see cref="MapNamePlacer"/>), and are
/// drawn under all of it (<see cref="SceneSlot.MapNames"/>).</para>
///
/// <para><b>When.</b> They are on the chart whenever the vector map is, drawn
/// opaque at any opacity of its layer; the AIS labels switch and harbour mode,
/// which hide the names of vessels and marks, leave them alone. Which ones
/// (<see cref="MapNameList"/>) is read again in the first frame at rest after the
/// tiles drawn, the zoom or the size of the view changed, or the view moved some
/// way; never during a gesture or an animated move, when the names there are ride
/// along. As long as tiles in view are being decoded the list waits for them, up
/// to <see cref="LongestWaitMs"/>. Otherwise a frame costs it a few comparisons,
/// and with no vector map on the chart one.</para>
///
/// <para><b>A failure</b> of any of this takes the names off, not the chart: it is
/// logged, and there are none until the vector map is switched on again.</para>
///
/// <para><b>A lost context</b> takes the texture; the atlas draws it again, and
/// the scene has the records.</para>
/// </summary>
public sealed class MapNames : IWakeSource, IDisposable
{
    /// <summary>New names added to the texture in one frame, so that a view full
    /// of them holds no frame up.</summary>
    internal const int NewPerFrame = 14;

    /// <summary>The tallest their texture gets, in device px: twice what a large
    /// screen full of names takes, 8 MB.</summary>
    internal const int MaxAtlasHeightPx = 1024;

    /// <summary>The least frame time between two lists: the placer's between two
    /// passes, so that a pass has the names of all tiles since the last.</summary>
    internal static readonly double ListIntervalMs = LabelPlacer.DefaultMinPassInterval.TotalMilliseconds;

    /// <summary>So long at most, in frame time, the names wait for tiles in view
    /// that are being decoded.</summary>
    internal const double LongestWaitMs = 1500;

    // What the list was made for besides the tiles; another value asks for
    // another list.
    private readonly record struct View(double Zoom, double Width, double Height, OthersNames Others);

    private readonly GlEngineHost _host;
    private readonly MapNameList _list = new();
    private readonly MapNamePlacer _placer;
    private readonly IHarbourNames? _others;
    private readonly ILogger _logger;
    private readonly Stage _listStage, _glyphStage, _drawStage;
    private readonly CameraOrigin _origin = new();
    private readonly BatchHandle _batch;
    private View _view;
    private long _base;
    private WorldPoint _center;
    private double _listedMs = double.NegativeInfinity;
    // When a list held back is due.
    private double? _listDueMs;
    // Since when the list waits for tiles; NaN while it does not.
    private double _waitsFromMs = double.NaN;
    private bool _failed;
    private float[] _records = [];
    private long _drawnSizes = -1;
    private bool _disposed;

    /// <param name="host">The chart's engine, which places labels.</param>
    /// <param name="logger">The page's logger.</param>
    /// <param name="others">A layer whose harbours are not named again.</param>
    /// <param name="budgetClock">What the time the names take is measured on;
    /// the system clock when null.</param>
    public MapNames(GlEngineHost host, ILogger logger, IHarbourNames? others = null, TimeProvider? budgetClock = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        if (host.Labels is not { } labels) throw new ArgumentException("the engine places no labels", nameof(host));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _others = others;
        _listStage = new Stage(this, List);
        _drawStage = new Stage(this, Draw);
        Glyphs = new GlyphAtlas(host.Bridge, logger, texture: QuadRecord.MapNameTexture, newPerFrame: NewPerFrame, maxHeightPx: MaxAtlasHeightPx);
        _glyphStage = new Stage(this, Glyphs.Update);
        Glyphs.Attach(host, _glyphStage);
        Glyphs.AddSource(_list);
        _placer = new MapNamePlacer(host.Camera, labels, _list, Glyphs, budgetClock);
        _batch = host.Scene.Create(SceneSlot.MapNames, BatchKind.TexturedQuads);
        host.AddStage(FramePhase.Layers, _listStage);
        host.AddStage(FramePhase.Labels, _drawStage);
        host.AddWakeSource(this);
    }

    /// <summary>The names' atlas, whose looks follow the page's like the other
    /// labels'.</summary>
    internal GlyphAtlas Glyphs { get; }

    /// <summary>The names there are for the view, placed or not
    /// (tests).</summary>
    internal ReadOnlySpan<LabelCandidate> Offered => _list.LabelCandidates;

    /// <summary>The names on the chart (tests).</summary>
    internal ReadOnlySpan<PlacedLabel> Placed => _placer.Placed;

    internal bool IsDisposed => _disposed;

    /// <summary>Their batch (tests).</summary>
    internal BatchHandle Batch => _batch;

    double? IWakeSource.NextWakeMs =>
        _listDueMs is { } list && _placer.NextWorkMs is { } labels ? Math.Min(list, labels) : _listDueMs ?? _placer.NextWorkMs;

    // The Layers stage: the list of names.
    private void List(double t)
    {
        var layers = _host.Tiles;
        var camera = _host.Camera;
        _listDueMs = null;
        if (!layers.HasVector || !camera.IsVisible)
        {
            _view = default;
            _waitsFromMs = double.NaN;
            _list.Clear();
            return;
        }
        var view = new View(camera.Zoom, camera.ViewportWidth, camera.ViewportHeight, new OthersNames(_others?.NamesMarinas == true, _others?.NamesHarbours == true));
        double slack = MapNameList.Slack(camera);
        bool moved = view != _view || Math.Abs(camera.Center.X - _center.X) > slack || Math.Abs(camera.Center.Y - _center.Y) > slack;
        if (!moved && layers.BaseVersion == _base) return;
        if (_host.IsCameraBusy)
        {
            // The first frame at rest may come without another event.
            _host.RequestFrame();
            return;
        }
        if (t < _listedMs + ListIntervalMs)
        {
            _listDueMs = _listedMs + ListIntervalMs;
            return;
        }
        if (!moved && WaitsForTiles(t)) return;
        _list.Rebuild(layers, _host.VectorTiles, camera, view.Others);
        _waitsFromMs = double.NaN;
        _view = view;
        _base = layers.BaseVersion;
        _center = camera.Center;
        _listedMs = t;
    }

    // One list for the tiles that come in together, not one for each: they ask
    // for the frames themselves.
    private bool WaitsForTiles(double t)
    {
        if (!_host.VectorTiles.IsDecodingView) return false;
        if (double.IsNaN(_waitsFromMs)) _waitsFromMs = t;
        if (t >= _waitsFromMs + LongestWaitMs) return false;
        _listDueMs = _waitsFromMs + LongestWaitMs;
        return true;
    }

    // Runs a part of the names. One that fails takes them all off until the
    // vector map is next switched on: the frame has the vessels and the alarms
    // to draw, and three that fail in a row would take the chart.
    private void Guard(Action<double> part, double t)
    {
        if (_failed)
        {
            _failed = _host.Tiles.HasVector;
            return;
        }
        try { part(t); }
        catch (Exception ex)
        {
            _failed = true;
            _logger.LogHandledError("[map names] the names of the map failed and are off until the map is switched on again", ex);
            _list.Clear();
            _placer.Clear();
            _host.Scene.Remove(_batch);
            _view = default;
            _listDueMs = null;
            _drawnSizes = -1;
        }
    }

    // The Labels stage: after the placer, whose labels it reads.
    private void Draw(double t)
    {
        if (_list.LabelCandidates.IsEmpty)
        {
            if (_drawnSizes < 0) return;
            _placer.Clear();
            _host.Scene.Remove(_batch);
            _drawnSizes = -1;
            return;
        }
        bool placed = _placer.Tick(t);
        if (_placer.NextWorkMs is 0) _host.RequestFrame();
        bool moved = _origin.Update(_host.Camera);
        if (!placed && !moved && Glyphs.MetricsVersion == _drawnSizes) return;
        Write();
        _drawnSizes = Glyphs.MetricsVersion;
    }

    private void Write()
    {
        var origin = _origin.Value;
        var names = _placer.Placed;
        Buffers.EnsureCapacityDiscarding(ref _records, names.Length * QuadRecord.Floats);
        int n = 0;
        foreach (ref readonly var name in names)
        {
            // One the texture lost since: the next pass leaves it out too.
            if (!Glyphs.TryGetRect(name.Text, name.Look, out var rect)) continue;
            QuadRecord.WriteSprite(_records.AsSpan(n++ * QuadRecord.Floats), (float)(name.Anchor.X - origin.X), (float)(name.Anchor.Y - origin.Y),
                rect, name.OffsetX + name.Width / 2, name.OffsetY + name.Height / 2, 0, northUp: false, Rgba.White, QuadRecord.MapNameTexture);
        }
        _host.Scene.SetOrRemove(_batch, origin, _records.AsSpan(0, n * QuadRecord.Floats), 0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.RemoveStage(FramePhase.Layers, _listStage);
        _host.RemoveStage(FramePhase.Labels, _drawStage);
        _host.RemoveWakeSource(this);
        _host.Scene.Destroy(_batch);
        Glyphs.Dispose();
    }

    private sealed class Stage(MapNames names, Action<double> part) : IFrameStage
    {
        public void Run(double t) => names.Guard(part, t);
    }
}
