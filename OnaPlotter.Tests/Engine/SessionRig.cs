using System.Globalization;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Services.Radar;
using OnaPlotter.Tests.Engine.Vector;

namespace OnaPlotter.Tests.Engine;

/// <summary>A whole <see cref="MapSession"/> on
/// <see cref="FakeGlBridge"/>, with tiles that name themselves, so that two
/// sessions can be compared (<see cref="SessionScene"/>).</summary>
internal sealed class SessionRig
{
    // A test keeps this address for a chart it puts here: of two editions
    // with holes the past decides which one is drawn.
    public const string DamagedTiles = "http://charts/chart3/damaged/{z}/{x}/{y}.pbf";

    public SessionRig(MapCamera? like, FakeGlBridge? bridgeLike, double lat, double lon, double zoom)
    {
        if (bridgeLike is { } b) (Bridge.Width, Bridge.Height, Bridge.Dpr) = (b.Width, b.Height, b.Dpr);
        Bridge.ReducedMotion = true;
        Bridge.TileFile = VectorTile;
        Session = new MapSession(Bridge, Log, new RadarOverlayHost(), Notices.Add, TimeProvider.System, gridPhaseMs: 0);
        Session.Start(TestMapInit.At(lat, lon, (int)zoom, callbacks: new FakeMapPageCallbacks(), edits: Edits, popups: Page));
        if (like is { } c) Host.MoveCamera(static (cam, l) => cam.JumpTo(l.Center, l.Zoom, l.BearingDeg), c);
    }

    public FakeGlBridge Bridge { get; } = new();
    public RecordingLogger<SessionRig> Log { get; } = new();
    public List<string> Notices { get; } = [];
    public FakePopupHost Page { get; } = new();
    public FakeEditSession Edits { get; } = new();
    public MapSession Session { get; }
    public Dictionary<int, string> Tiles { get; } = [];
    public GlEngineHost Host => Session.Host!;
    public MapPopupLayer Popups => Session.Layers.Disposables.OfType<MapPopupLayer>().Single();

    // The same for an address and a tile in every session: a coast or an
    // empty file; at DamagedTiles also one cut short, or rubbish.
    private byte[] VectorTile((int Source, int Z, int X, int Y) t)
    {
        int kind = t.X + 3 * t.Y + t.Z + Bridge.Sources[t.Source].Sum(c => c);
        byte[] coast = new MvtWriter()
            .Layer("water", l => l.Polygon([TestRings.Rect(100 * (kind % 7), 0, 4096, 2000 + 100 * (kind % 11))], ("class", "ocean")))
            .Layer("transportation", l => l.Line([[0, 3000, 4096, 3100]], ("class", "primary")))
            .Layer("place", l => l.Points([1000 + 100 * (kind % 5), 1500], ("class", "city"), ("name", "City " + kind), ("rank", 5)))
            // A mark for an electronic chart; the base map reads nothing of it.
            .Layer("BOYLAT", l => l.Points([1000, 1000], ("BOYSHP", 2), ("COLOUR", "3")))
            .ToArray();
        if (kind % 8 == 2) return [];
        return Bridge.Sources[t.Source] != DamagedTiles ? coast : (kind % 8) switch { 0 => coast[..^7], 1 => [0x1A, 99, 1], _ => coast };
    }

    /// <summary>Runs frames, answers tiles and fires the short wakes until
    /// nothing is left to do; false when it goes on. The ping of an active
    /// MOB never rests: with one on the chart it is a fixed run of frames,
    /// at the end of which no tile may be missing.</summary>
    public bool Settle()
    {
        for (int step = 0; step < (HasActiveMob ? 150 : 600); step++)
        {
            if (Bridge.Pending.Count > 0)
            {
                foreach (var (id, t) in Bridge.Pending)
                    Tiles[id] = string.Create(CultureInfo.InvariantCulture, $"{Bridge.Sources.GetValueOrDefault(t.Source)} {t.Z}/{t.X}/{t.Y}");
                Bridge.LoadAll();
            }
            else if (Bridge.FrameRequested) Bridge.Frame();
            else if (Bridge.WakeDueAt is { } due && due - Bridge.Clock <= 1000) Bridge.FireWake();
            else return true;
        }
        return HasActiveMob && Bridge.Pending.Count == 0;
    }

    private bool HasActiveMob => ((ILabelSource)Session.Layers.Waypoints).DangerCount > 0;
}
