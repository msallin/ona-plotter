using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// The names of the vector base map on the chart: of harbours, towns, islands,
/// bays and rivers (<see cref="OsmBaseNames"/>), read from its tiles as those
/// are decoded (<see cref="NameReader"/>).
///
/// <para><b>Apart from the other labels.</b> The names of the map must never
/// cost a vessel, a mark or an alarm its label. They have an atlas of their own
/// (<see cref="Glyphs"/>), are placed after and around everything the
/// <see cref="LabelPlacer"/> has placed (<see cref="MapNamePlacer"/>), and are
/// drawn under all of it (<see cref="SceneSlot.MapNames"/>).</para>
///
/// <para><b>When.</b> Which names there are (<see cref="MapNameList"/>) is read
/// again in the first frame at rest after the tiles drawn, the zoom or the size
/// of the view changed, or the view moved some way; never during a gesture or an
/// animated move, when the names there are ride along, and no more often than
/// every <see cref="ListIntervalMs"/>, as tiles come in one after another.
/// Otherwise a frame costs
/// it a few comparisons, and with no vector map on the chart one.</para>
///
/// <para><b>A lost context</b> takes the texture; the atlas draws it again, and
/// the scene has the records.</para>
/// </summary>
public sealed class MapNames : IMapNamesLayer, IMarkNames, IFrameStage, IWakeSource, IDisposable
{
    /// <summary>New names drawn into the texture in one frame, so that a view
    /// full of them holds no frame up.</summary>
    internal const int NewPerFrame = 40;

    /// <summary>The least frame time between two lists: the placer's between two
    /// passes, so that a pass has the names of all tiles since the last.</summary>
    internal static readonly double ListIntervalMs = LabelPlacer.DefaultMinPassInterval.TotalMilliseconds;

    // What the list was made for; another value asks for another list.
    private readonly record struct Input(long Base, double Zoom, double Width, double Height, bool Harbours);

    private readonly GlEngineHost _host;
    private readonly MapNameList _list = new();
    private readonly MapNamePlacer _placer;
    private readonly DrawStage _drawStage;
    private readonly CameraOrigin _origin = new();
    private readonly BatchHandle _batch;
    private Input _input;
    private WorldPoint _center;
    private double _listedMs = double.NegativeInfinity;
    // When a list held back is due.
    private double? _listDueMs;
    private bool _shown = true;
    private bool _harbours = true;
    private float[] _records = [];
    private long _drawnSizes = -1;
    private bool _disposed;

    /// <param name="host">The chart's engine, which places labels.</param>
    /// <param name="logger">The page's logger.</param>
    /// <param name="budgetClock">What the time the names take is measured on;
    /// the system clock when null.</param>
    public MapNames(GlEngineHost host, ILogger logger, TimeProvider? budgetClock = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        if (host.Labels is not { } labels) throw new ArgumentException("the engine places no labels", nameof(host));
        Glyphs = new GlyphAtlas(host.Bridge, logger, texture: QuadRecord.MapNameTexture, newPerFrame: NewPerFrame);
        Glyphs.Attach(host);
        Glyphs.AddSource(_list);
        _placer = new MapNamePlacer(host.Camera, labels, _list, Glyphs, budgetClock);
        _batch = host.Scene.Create(SceneSlot.MapNames, BatchKind.TexturedQuads);
        _drawStage = new DrawStage(this);
        host.AddStage(FramePhase.Layers, this);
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

    /// <summary>Their batch (tests).</summary>
    internal BatchHandle Batch => _batch;

    /// <summary>Whether the chart shows names at all: the helm's switch for
    /// less text on it.</summary>
    public void SetNamesShown(bool shown)
    {
        _shown = shown;
        if (!_disposed) _host.RequestFrame();
    }

    public void SetHarboursNamed(bool named)
    {
        _harbours = named;
        if (!_disposed) _host.RequestFrame();
    }

    double? IWakeSource.NextWakeMs =>
        _listDueMs is { } list && _placer.NextWorkMs is { } labels ? Math.Min(list, labels) : _listDueMs ?? _placer.NextWorkMs;

    /// <summary>The <see cref="FramePhase.Layers"/> stage: the list of
    /// names.</summary>
    public void Run(double t)
    {
        var layers = _host.Tiles;
        var camera = _host.Camera;
        _listDueMs = null;
        if (!_shown || !layers.HasVector || !camera.IsVisible)
        {
            _input = default;
            _list.Clear();
            return;
        }
        var now = new Input(layers.BaseVersion, camera.Zoom, camera.ViewportWidth, camera.ViewportHeight, _harbours);
        double slack = MapNameList.Slack(camera);
        if (now == _input && Math.Abs(camera.Center.X - _center.X) <= slack && Math.Abs(camera.Center.Y - _center.Y) <= slack) return;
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
        _list.Rebuild(layers, _host.VectorTiles, camera, _harbours);
        _input = now;
        _center = camera.Center;
        _listedMs = t;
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
        _host.RemoveStage(FramePhase.Layers, this);
        _host.RemoveStage(FramePhase.Labels, _drawStage);
        _host.RemoveWakeSource(this);
        _host.Scene.Destroy(_batch);
        Glyphs.Dispose();
    }

    private sealed class DrawStage(MapNames names) : IFrameStage
    {
        public void Run(double t) => names.Draw(t);
    }
}
