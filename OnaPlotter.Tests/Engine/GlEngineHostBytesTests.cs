using OnaPlotter.Engine;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Tests.Engine.Vector;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="GlEngineHost"/> with a source of data on
/// <see cref="FakeGlBridge"/>: it takes a tile's file from the renderer into
/// the vector tile store, and drops it with the request.
/// </summary>
public class GlEngineHostBytesTests
{
    private const int Source = 1;

    private static readonly byte[] Sea = new MvtWriter()
        .Layer("water", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)], ("class", "ocean"))).ToArray();

    /// <summary>A clock a second on whenever it is read: decoding has used up
    /// its share of the frame after one tile.</summary>
    private sealed class OneTileAFrame : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => ++_now;
    }

    private sealed class Rig
    {
        public Rig()
        {
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), TileBudget.For(false), Logger, 0, 20, gridPhaseMs: 0,
                tileBudgetClock: new OneTileAFrame());
            Host.Mount("map");
            Host.Camera.JumpTo(new WorldPoint(132.5 / 256, 90.5 / 256), 9, 0);
            Host.Tiles.Add("https://t.example/{z}/{x}/{y}.pbf", VectorTiles.SourceOf(OsmBaseStyle.Chart, 0, 14, null), SceneSlot.BaseCharts, 0, 1, OsmBaseStyle.Chart);
            Host.RequestFrame();
            Bridge.Frame();
        }

        public FakeGlBridge Bridge { get; } = new();
        public RecordingLogger<GlEngineHostBytesTests> Logger { get; } = new();
        public GlEngineHost Host { get; }

        public TileKey Pending(int id) => Bridge.Pending[id] is var (source, z, x, y) ? new TileKey(source, new TileId(z, x, y)) : default;
    }

    [Test]
    public async Task A_File_Goes_From_The_Renderer_Into_The_Store()
    {
        var rig = new Rig();
        await Assert.That(rig.Bridge.SourceKinds[Source]).IsEqualTo(TileSourceKind.Bytes);
        int id = rig.Bridge.Pending.Keys.First();
        var key = rig.Pending(id);
        byte[] file = [1, 2, 3, 4, 5];

        rig.Bridge.BringBytes(id, file);

        await Assert.That(rig.Bridge.TileFileSpans.Single()).IsEqualTo(5);
        await Assert.That(rig.Bridge.TileFiles).IsEmpty();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        await Assert.That(rig.Host.Vectors.UndecodedBytes).IsEqualTo(5);
        var entry = rig.Host.Vectors.PickNext(cameraBusy: false)!;
        await Assert.That(entry.Key).IsEqualTo(key);
        await Assert.That(entry.Id).IsEqualTo(id);
        await Assert.That(entry.Bytes.AsSpan(0, entry.ByteLength).SequenceEqual(file)).IsTrue();

        // Decoded, it is loaded; freed with its source, it is forgotten.
        rig.Host.Vectors.MarkReady(key, 1000, hasGaps: false);
        rig.Host.Frame.OnTileLoaded(id, 2000, rig.Bridge.Clock);
        await Assert.That(rig.Host.Frame.TextureBytes).IsEqualTo(2000);
        rig.Host.Frame.RemoveChart(Source);
        await Assert.That(rig.Host.Vectors.Count).IsEqualTo(0);
        await Assert.That(rig.Host.Frame.TextureBytes).IsEqualTo(0);
    }

    [Test]
    public async Task A_Cancelled_Tile_Leaves_The_Store_And_A_File_Nobody_Wants_Is_Let_Go()
    {
        var rig = new Rig();
        int[] ids = [.. rig.Bridge.Pending.Keys];
        rig.Bridge.BringBytes(ids[0], Sea);
        rig.Bridge.BringBytes(ids[1], Sea);
        rig.Host.Camera.JumpTo(new WorldPoint(0.2, 0.4), 9, 0);
        rig.Bridge.Frame();
        await Assert.That(rig.Host.Vectors.Count).IsEqualTo(0);
        // The frame had time to decode one of them, which nobody wants either.
        await Assert.That(rig.Bridge.Cancelled).Contains(ids[1]);

        rig.Bridge.BringBytes(ids[2], Sea);
        await Assert.That(rig.Bridge.TileFiles).IsEmpty();
        await Assert.That(rig.Host.Vectors.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_File_The_Renderer_Does_Not_Hand_Over_Is_Asked_For_Again(bool throws)
    {
        var rig = new Rig();
        int id = rig.Bridge.Pending.Keys.First();
        var key = rig.Pending(id);
        rig.Bridge.Pending.Clear();
        rig.Bridge.ThrowOnTakeTileBytes = throws;
        double stallAt = rig.Bridge.WakeDueAt!.Value;
        rig.Bridge.Clock = stallAt - 100;
        if (throws) await Assert.That(() => rig.Bridge.Events!.OnTileBytesReady(id, 100, rig.Bridge.Clock)).Throws<InvalidOperationException>();
        else rig.Bridge.Events!.OnTileBytesReady(id, 100, rig.Bridge.Clock);
        await Assert.That(rig.Host.Vectors.Count).IsEqualTo(0);
        await Assert.That(rig.Host.Frame.StateOf(key)).IsEqualTo(TileState.Pending);
        rig.Bridge.Frame(0);
        // It was an answer too: at the old stall deadline nothing is due.
        rig.Bridge.FireWake();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        rig.Bridge.FireWake();
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Pending.Keys.Select(rig.Pending)).IsEquivalentTo([key]);
    }

    [Test]
    public async Task An_Unusable_Tile_Is_Logged_Once_And_A_Hole()
    {
        var rig = new Rig();
        int id = rig.Bridge.Pending.Keys.First();
        var key = rig.Pending(id);
        rig.Bridge.Events!.OnTileFailed(id, TileReply.Unusable, rig.Bridge.Clock);
        rig.Bridge.Frame();
        await Assert.That(rig.Host.Frame.StateOf(key)).IsEqualTo(TileState.Failed);
        await Assert.That(rig.Logger.Entries.Count(e => e.Message.Contains("left out"))).IsEqualTo(1);
    }

    [Test]
    public async Task An_Image_That_Did_Not_Decode_Is_Not_Called_Left_Out()
    {
        var rig = new Rig();
        int images = rig.Host.Tiles.SourceOf(rig.Host.Tiles.Add("https://t.example/{z}/{x}/{y}.png", new ChartTileSource(0, 14, 0), SceneSlot.BaseCharts, 1, 1))!.Value;
        rig.Bridge.Frame();
        int id = rig.Bridge.Pending.Keys.First(i => rig.Pending(i).Source == images);
        var key = rig.Pending(id);
        rig.Bridge.Events!.OnTileFailed(id, TileReply.Unusable, rig.Bridge.Clock);
        await Assert.That(rig.Host.Frame.StateOf(key)).IsEqualTo(TileState.Pending);
        await Assert.That(rig.Logger.Entries).IsEmpty();
    }

    [Test]
    public async Task After_A_Lost_Context_Only_What_Had_Not_Come_Is_Asked_For_Again()
    {
        var rig = new Rig();
        int[] ids = [.. rig.Bridge.Pending.Keys];
        var keys = ids.Select(rig.Pending).ToList();
        rig.Bridge.BringBytes(ids[0], Sea);
        rig.Bridge.LoseContext();
        rig.Bridge.RestoreContext();
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Pending.Keys.Select(rig.Pending)).IsEquivalentTo(keys.Skip(1));
        await Assert.That(rig.Bridge.Pending.Keys.Intersect(ids)).IsEmpty();
        foreach (int id in rig.Bridge.Pending.Keys.ToList()) rig.Bridge.BringBytes(id, Sea);
        await Assert.That(rig.Host.Vectors.Count).IsEqualTo(keys.Count);
    }
}
