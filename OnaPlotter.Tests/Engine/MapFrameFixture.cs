using OnaPlotter.Engine;
using OnaPlotter.Engine.Tiles;
using static OnaPlotter.Tests.Engine.MapFrameFixture;

namespace OnaPlotter.Tests.Engine;

/// <summary>Records every call a frame makes; answers nothing itself.</summary>
internal sealed class RecordingSink : IMapFrameSink
{
    public int Exports { get; private set; }
    public double[] LastExport { get; } = new double[CameraExport.Length];
    public List<int> Draws { get; } = [];
    public List<(int Source, string Template)> SourcesAdded { get; } = [];
    public Dictionary<int, TileSourceKind> Kinds { get; } = [];
    public List<int> SourcesRemoved { get; } = [];
    /// <summary>Every request in the order sent.</summary>
    public List<(int Id, TileKey Key)> Requests { get; } = [];
    private readonly Dictionary<TileKey, int> _latestId = [];
    public List<int> Cancelled { get; } = [];
    public List<int> Freed { get; } = [];
    public int RequestCalls { get; private set; }
    /// <summary>Runs inside each callback (re-entrancy tests).</summary>
    public Action? During { get; set; }
    /// <summary>Every callback in order, by kind ("swapped", "cancel", ...).</summary>
    public List<string> Log { get; } = [];

    public void SourceAdded(int source, string urlTemplate, TileSourceKind kind) { SourcesAdded.Add((source, urlTemplate)); Kinds[source] = kind; Log.Add("added"); During?.Invoke(); }
    public void SourceRemoved(int source) { SourcesRemoved.Add(source); Log.Add("removed"); During?.Invoke(); }
    public List<(int Old, int Next)> Swaps { get; } = [];
    public void SourceSwapped(int old, int next) { Swaps.Add((old, next)); Log.Add("swapped"); During?.Invoke(); }

    public void RequestTiles(ReadOnlySpan<int> requests)
    {
        if (requests.Length % TileRequest.Stride != 0) throw new InvalidOperationException("partial request record");
        RequestCalls++;
        for (int i = 0; i < requests.Length; i += TileRequest.Stride)
        {
            var r = requests.Slice(i, TileRequest.Stride);
            var key = new TileKey(r[TileRequest.Source], new TileId(r[TileRequest.Z], r[TileRequest.X], r[TileRequest.Y]));
            Requests.Add((r[TileRequest.Id], key));
            _latestId[key] = r[TileRequest.Id];
        }
        During?.Invoke();
    }

    public void CancelTiles(ReadOnlySpan<int> ids) { Cancelled.AddRange(ids); Log.Add("cancel"); During?.Invoke(); }
    public void FreeTiles(ReadOnlySpan<int> ids) { Freed.AddRange(ids); Log.Add("free"); During?.Invoke(); }
    public void DrawChanged(ChartTiles chart) { Draws.Add(chart.Source); Log.Add("draw"); During?.Invoke(); }

    /// <summary>What the host sends after a tick when the camera moved
    /// (<see cref="FrameRig.Tick"/>, as <see cref="CameraExporter"/> hands it
    /// over); not a sink callback.</summary>
    public void Export(ReadOnlySpan<double> export)
    {
        Exports++;
        export.CopyTo(LastExport);
    }

    /// <summary>The id of the latest request for a tile, across Clear.</summary>
    public int IdOf(TileKey key) => _latestId[key];

    public bool WasRequested(TileKey key) => Requests.Any(r => r.Key == key);

    public void Clear()
    {
        Exports = 0;
        RequestCalls = 0;
        Draws.Clear();
        SourcesAdded.Clear();
        SourcesRemoved.Clear();
        Swaps.Clear();
        Log.Clear();
        Requests.Clear();
        Cancelled.Clear();
        Freed.Clear();
    }
}

/// <summary>A frame over two charts (<see cref="MapFrameFixture.Osm"/> and
/// <see cref="MapFrameFixture.Seamark"/>, one origin) at Kiel, z12, with a
/// frame clock the test advances.</summary>
internal sealed class FrameRig
{
    public FrameRig(int cacheTiles = 400, double gridPhaseMs = 0)
    {
        Cam = new MapCamera(1024, 768);
        Cam.JumpTo(Projection.ToWorld(54.3233, 10.1394), 12, 0);
        Frame = new MapFrame(Cam, new TileBudget(cacheTiles * TileBudget.StandardTileBytes, 1.0, 3), Sink, gridPhaseMs);
        Exporter = new CameraExporter(Cam);
        Frame.AddChart(Osm, new ChartTileSource(1, 18, 0), 1, "osm/{z}/{x}/{y}.png");
        Frame.AddChart(Seamark, new ChartTileSource(1, 18, 0), 1, "seamark/{z}/{x}/{y}.png");
    }

    public MapCamera Cam { get; }
    public RecordingSink Sink { get; } = new();
    public MapFrame Frame { get; }
    /// <summary>The host's camera export, run after every tick.</summary>
    public CameraExporter Exporter { get; }

    /// <summary>Frame clock in ms (performance.now()); Tick advances it a frame.</summary>
    public double Now { get; set; }

    /// <summary>A frame as the host runs it: the tile tick, then the
    /// camera export.</summary>
    public void Tick()
    {
        Now += 16;
        Frame.Tick(Now);
        if (Exporter.TryExport(out var export)) Sink.Export(export);
    }

    /// <summary>The host's context restore: the frame and the export.</summary>
    public void Restore()
    {
        Frame.Invalidate();
        Exporter.Invalidate();
    }

    public ChartTiles Chart(int source) => Frame.Charts.Single(c => c.Source == source);

    public TileKey Visible(int source, int i = 0) => new(source, Chart(source).Selection.Visible[i].Id);

    /// <summary>Answers the latest request for a tile as JS would.</summary>
    public void Load(TileKey key) => Frame.OnTileLoaded(Sink.IdOf(key), 256, 256, Now);

    public void LoadVisible(int source)
    {
        foreach (var t in Chart(source).Selection.Visible.ToArray()) Load(new TileKey(source, t.Id));
    }

    /// <summary>Loads every tile the frame asked for and asks for in the
    /// ticks that follow: the visible ones, then the rings.</summary>
    public void LoadAll()
    {
        for (int next = 0; next < Sink.Requests.Count; Tick())
            for (; next < Sink.Requests.Count; next++)
                if (Frame.StateOf(Sink.Requests[next].Key) == TileState.Pending) Load(Sink.Requests[next].Key);
    }
}

/// <summary>Handles, URL templates and the rigs the <see cref="MapFrame"/>
/// test classes share.</summary>
internal static class MapFrameFixture
{
    internal const int Osm = 1, Seamark = 2;

    internal const int OsmV2 = 10, OsmV3 = 11;

    internal static (MapCamera Cam, RecordingSink Sink, MapFrame Frame, ChartTiles Chart) Layer(
        SwapPolicy policy, int maxNativeZoom = 18, double zoom = 12)
    {
        var cam = new MapCamera(1024, 768);
        cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), zoom, 0);
        var sink = new RecordingSink();
        var frame = new MapFrame(cam, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3), sink, gridPhaseMs: 0);
        var chart = frame.AddChart(Osm, new ChartTileSource(1, maxNativeZoom, 0), 1, "layer", policy);
        return (cam, sink, frame, chart);
    }

    // A frame with every requested tile (the visible ones) failed with
    // status 0 at `at`: the link is down. Waiting: those tiles.
    // At most FetchesPerOrigin of them, so none is cancelled as queued.
    internal static (FrameRig R, HashSet<TileKey> Waiting) Offline(double at)
    {
        var r = new FrameRig();
        r.Cam.SetViewport(768, 512, 1);
        r.Tick();
        var waiting = r.Sink.Requests.Select(q => q.Key).ToHashSet();
        foreach (var (id, _) in r.Sink.Requests.ToList()) r.Frame.OnTileFailed(id, 0, at);
        r.Sink.Clear();
        return (r, waiting);
    }

    // Answers every open request (loaded, unless `answer` does it), then
    // those of the frames that follow, until a frame sends none: how the
    // rings come in, portion by portion.
    internal static void Drain(RecordingSink sink, MapFrame frame, double at, Action<int, TileKey>? answer = null)
    {
        answer ??= (id, _) => frame.OnTileLoaded(id, 256, 256, at);
        for (int done = 0; done < sink.Requests.Count; frame.Tick(at))
            for (; done < sink.Requests.Count; done++)
                if (frame.StateOf(sink.Requests[done].Key) == TileState.Pending) answer(sink.Requests[done].Id, sink.Requests[done].Key);
    }

    internal const string LocalCharts = "http://signalk.local:3000/charts/{z}/{x}/{y}.png";
    internal const string InternetWeather = "https://weather.example.com/{z}/{x}/{y}.png";

    // The boat's Signal K serves the chart (Osm), the internet the weather
    // (Seamark, Freshness), both over one view.
    internal static (MapCamera Cam, RecordingSink Sink, MapFrame Frame) TwoOrigins()
    {
        var cam = new MapCamera(1024, 768);
        cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        var sink = new RecordingSink();
        var frame = new MapFrame(cam, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3), sink, gridPhaseMs: 0);
        frame.AddChart(Osm, new ChartTileSource(1, 18, 0), 1, LocalCharts);
        frame.AddChart(Seamark, new ChartTileSource(1, 18, 0), 1, InternetWeather, SwapPolicy.Freshness);
        frame.Tick(16);
        return (cam, sink, frame);
    }

    // Answers every open request: chart tiles load (or fail with 0 when
    // the local link is down too), rain radar tiles fail with 0.
    internal static void Answer(RecordingSink sink, MapFrame frame, double at, bool localDown = false)
    {
        foreach (var (id, key) in sink.Requests.ToList())
        {
            if (key.Source == Osm && !localDown) frame.OnTileLoaded(id, 256, 256, at);
            else frame.OnTileFailed(id, 0, at);
        }
        sink.Requests.Clear();
    }
}
