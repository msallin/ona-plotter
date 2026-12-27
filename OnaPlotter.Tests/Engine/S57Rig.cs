using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Tests.Engine.Map;
using OnaPlotter.Tests.Engine.Vector;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// An electronic chart on the engine and <see cref="FakeGlBridge"/>, wired as
/// the page wires it: with <see cref="S57Marks"/> and
/// <see cref="ChartLimits"/>.
/// </summary>
internal sealed class S57Rig : ChartRig
{
    // The south-east quarter of a tile of zoom 10: at zoom 12 the view is well
    // inside one tile of zoom 9 and one of zoom 10.
    public static readonly WorldPoint Center = new((300 + 0.625) / 1024, (400 + 0.625) / 1024);
    public const double FirstZoom = 9, LastZoom = 13;

    /// <summary>Depths in a part of the tile's width, from the west.</summary>
    public static byte[] Depths(double share = 1) => new MvtWriter()
        .Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, (int)(4096 * share), 4096)], ("DRVAL1", 3.0))).ToArray();

    public readonly record struct ChartLine(WorldPoint Top, WorldPoint Bottom, Rgba Color);

    public S57Rig(double zoom = 12, bool chart = true, bool labels = false)
    {
        var glyphs = labels ? new GlyphAtlas(Bridge, NullLogger.Instance) : null;
        Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1), Log, 0, 22, gridPhaseMs: 0,
            tileBudgetClock: new SteppingTimeProvider(TimeSpan.Zero), labelMetrics: glyphs);
        glyphs?.Attach(Host);
        Glyphs = glyphs;
        Host.Mount("map");
        Host.Camera.JumpTo(Center, zoom, 0);
        Marks = new S57Marks(Host, Log);
        Limits = new ChartLimits(Host, Page, Marks, Log);
        Charts = new ChartLayers(Host, new MapAttribution(Bridge), Log, Marks);
        if (chart) Add("enc");
    }

    public FakeMapPageCallbacks Page { get; } = new();
    public RecordingLogger<S57Rig> Log { get; } = new();
    public override GlEngineHost Host { get; }
    /// <summary>The label atlas, for a rig that places labels.</summary>
    public GlyphAtlas? Glyphs { get; }
    public S57Marks Marks { get; }
    public ChartLimits Limits { get; }
    public ChartLayers Charts { get; }

    /// <summary>What the server has of a tile: a file, or the status it fails
    /// with.</summary>
    public Func<int, int, int, object> Server { get; set; } = (_, _, _) => Depths();

    /// <summary>A file instead of the server's, by the source's
    /// address.</summary>
    public Func<string, int, int, int, byte[]?> File { get; set; } = (_, _, _, _) => null;

    public void Add(string id, string style = S57Style.Id, double[]? bounds = null, int first = (int)FirstZoom, int last = (int)LastZoom) =>
        Charts.AddChartLayer(new ChartSource(id, "https://" + id + "/{z}/{x}/{y}", first, last, bounds, 0, "", false, style));

    /// <summary>Runs frames and answers requests until nothing is asked
    /// for.</summary>
    public S57Rig Settle()
    {
        Host.RequestFrame();
        for (int i = 0; i < 200; i++)
        {
            if (Bridge.FrameRequested) Bridge.Frame();
            else if (Bridge.Pending.Count > 0) Answer();
            else return this;
        }
        throw new InvalidOperationException("did not settle");
    }

    private void Answer()
    {
        foreach (var (id, tile) in Bridge.Pending.ToArray())
        {
            if (!Bridge.Pending.ContainsKey(id)) continue;
            switch (Bridge.SourceKinds.GetValueOrDefault(tile.Source) == TileSourceKind.Bytes
                ? File(Bridge.Sources[tile.Source], tile.Z, tile.X, tile.Y) ?? Server(tile.Z, tile.X, tile.Y) : null)
            {
                case byte[] file: Bridge.BringBytes(id, file); break;
                case int status:
                    Bridge.Pending.Remove(id);
                    Bridge.Events!.OnTileFailed(id, status, Bridge.Clock);
                    break;
                default: Bridge.Load(id); break;
            }
        }
    }

    public S57Rig Look(double zoom, double dx = 0)
    {
        Host.MoveCamera(static (camera, to) => camera.JumpTo(to.At, to.Zoom, 0), (At: Center with { X = Center.X + dx }, Zoom: zoom));
        return Settle();
    }

    public List<ChartLine> Lines(string id = "enc")
    {
        if (!Bridge.Batches.TryGetValue(Limits.LinesOf(Charts.BatchOf(id)).Value, out var batch)) return [];
        return [.. batch.Records.Chunk(LineRecord.Floats).Select(r => new ChartLine(
            new(batch.Origin.X + r[LineRecord.X0], batch.Origin.Y + r[LineRecord.Y0]), new(batch.Origin.X + r[LineRecord.X1], batch.Origin.Y + r[LineRecord.Y1]),
            Rgba.FromPacked(BitConverter.SingleToInt32Bits(r[LineRecord.Color]))))];
    }

    /// <summary>All the page was told so far.</summary>
    public async Task<List<ChartNotice>> Told()
    {
        await Limits.CallbacksRun;
        return Page.ChartNotices;
    }
}
