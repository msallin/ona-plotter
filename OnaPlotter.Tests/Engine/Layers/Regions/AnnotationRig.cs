using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Layers.Regions;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Tests.Engine.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Layers.Regions;

/// <summary>
/// A chart with the notes, regions, circle preview and search pin on it
/// (<see cref="NotesRegionsLayer"/>), through <see cref="FakeGlBridge"/>.
/// </summary>
internal sealed class AnnotationRig : ChartRig
{
    public const double Lat = 54.3233, Lon = 10.1394;
    public static readonly Rgba RegionColor = new(212, 168, 80, 255);
    public static readonly Rgba DangerInk = new(176, 0, 32, 255);
    public static readonly Rgba NoteFill = new(200, 137, 46, 255);
    public static readonly Rgba NoteStroke = new(122, 84, 24, 255);
    public static readonly Rgba PreviewColor = new(167, 139, 250, 255);

    public AnnotationRig(double lat = Lat, double lon = Lon, double zoom = 14, bool reducedMotion = false)
    {
        Bridge.Colors[RegionLayer.ColorToken] = RegionColor.Packed;
        Bridge.Colors[RegionLayer.TintToken] = RegionColor.Packed;
        Bridge.Colors[RegionLayer.HazardEdgeToken] = DangerInk.Packed;
        Bridge.Colors[NoteLayer.FillToken] = NoteFill.Packed;
        Bridge.Colors[NoteLayer.StrokeToken] = NoteStroke.Packed;
        Bridge.Colors[CirclePreviewLayer.ColorToken] = PreviewColor.Packed;
        Bridge.ReducedMotion = reducedMotion;
        Glyphs = new GlyphAtlas(Bridge, Log);
        Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
            Log, 0, ChartUpscale.MapMaxZoom, gridPhaseMs: 0, labelMetrics: Glyphs,
            labelBudgetClock: new SteppingTimeProvider(TimeSpan.FromMilliseconds(0.001)));
        Glyphs.Attach(Host);
        Host.Mount("map");
        Host.Camera.JumpTo(Projection.ToWorld(lat, lon), zoom, 0);
        View = new ViewLayer(Host, new FakeMapPageCallbacks(), Log, new FakeEditSession(), TimeProvider.System);
        Layer = new NotesRegionsLayer(Host, Glyphs, View, Log, Notices.Add);
        Bridge.Settle();
    }

    public RecordingLogger<AnnotationRig> Log { get; } = new();
    /// <summary>What the helm was told.</summary>
    public List<string> Notices { get; } = [];
    public GlyphAtlas Glyphs { get; }
    public override GlEngineHost Host { get; }
    public ViewLayer View { get; }
    public NotesRegionsLayer Layer { get; }
    public RegionLayer Regions => Layer.Regions;
    public NoteLayer Notes => Layer.Notes;

    public string[] Warnings => [.. Log.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message)];

    /// <summary>The [lat, lon] under a screen point.</summary>
    public double[] At(double x, double y)
    {
        var (lat, lon) = Projection.ToLatLon(Host.Camera.ScreenToWorld(new ScreenPoint(x, y)));
        return [lat, lon];
    }

    /// <summary>A ring through screen points.</summary>
    public double[][] Ring(params (double X, double Y)[] points) => [.. points.Select(p => At(p.X, p.Y))];

    public double[][] Box(double x, double y, double w, double h) => Ring((x, y), (x + w, y), (x + w, y + h), (x, y + h));

    /// <summary>A region of one ring.</summary>
    public void Add(string id, double[][] ring, bool hazard = false, string? title = "Area", string? description = null) =>
        Regions.Add(new RegionSpec(id, [ring], 1000, title, description, hazard));

    public ScreenPoint[] Corners(BatchHandle edge) => Points(edge, LineRecord.Floats, LineRecord.X0);

    /// <summary>How many of a fill batch's triangles cover a screen
    /// point.</summary>
    public int Cover(BatchHandle fill, double x, double y)
    {
        var t = Points(fill, TriangleVertex.Floats, TriangleVertex.X);
        int n = 0;
        for (int i = 0; i < t.Length; i += 3)
        {
            double Side(ScreenPoint a, ScreenPoint b) => (b.X - a.X) * (y - a.Y) - (b.Y - a.Y) * (x - a.X);
            double d1 = Side(t[i], t[i + 1]), d2 = Side(t[i + 1], t[i + 2]), d3 = Side(t[i + 2], t[i]);
            if (d1 > 0 && d2 > 0 && d3 > 0 || d1 < 0 && d2 < 0 && d3 < 0) n++;
        }
        return n;
    }

    /// <summary>The packed colour at float <paramref name="at"/> of a batch.</summary>
    public Rgba Color(BatchHandle batch, int at) => Rgba.FromPacked(MemoryMarshal.Cast<float, int>(Records(batch))[at]);

    public Rgba FillColor(string id, int ring = 0) => Color(Regions.Batches(id, ring).Fill, TriangleVertex.Color);

    public Rgba EdgeColor(string id, int ring = 0) => Color(Regions.Batches(id, ring).Edge, LineRecord.Color);

    public (SpriteShape Shape, Rgba Fill, Rgba Stroke) Sprite(BatchHandle batch, int q = 0)
    {
        var s = SpriteSpecOf(Quad(batch, q));
        return ((SpriteShape)s[0], Rgba.FromPacked((int)s[3]), Rgba.FromPacked((int)s[4]));
    }

    public HitResult Hit(double x, double y, PointerKind kind = PointerKind.Mouse) => Host.HitTest(new ScreenPoint(x, y), kind);

    /// <summary>The id of the region under a screen point.</summary>
    public string? RegionAt(double x, double y) =>
        Regions.TryResolveHit(Hit(x, y), out long key) && Regions.TryGetShown(key, out var popup) ? popup.Id : null;

    public void Jump(double lat, double lon, double zoom)
    {
        Host.MoveCamera(static (cam, to) => cam.JumpTo(Projection.ToWorld(to.lat, to.lon), to.zoom), (lat, lon, zoom));
        Bridge.Settle();
    }
}
