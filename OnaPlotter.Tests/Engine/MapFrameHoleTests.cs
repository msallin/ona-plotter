using OnaPlotter.Engine;
using OnaPlotter.Engine.Tiles;
using static OnaPlotter.Tests.Engine.MapFrameFixture;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="MapFrame"/> with a source that fills its holes
/// (<see cref="MissingTile.Coarser"/>): a chart whose detail is not
/// everywhere the same, as the server has it.
/// </summary>
public class MapFrameHoleTests
{
    // A chart from z9 to z16 on a server that has only some of its tiles.
    private sealed class Rig
    {
        private readonly Func<TileId, bool> _has;
        private int _answered;

        public Rig(Func<TileId, bool> has, MissingTile missing = MissingTile.Coarser, double zoom = 16, int rings = 0)
        {
            _has = has;
            Cam.JumpTo(new WorldPoint((4704 + 0.27) / 16384, (6432 + 0.27) / 16384), zoom, 0);
            Frame = new MapFrame(Cam, new TileBudget(400_000_000, 1.0, 3), Sink, gridPhaseMs: 0);
            Chart = Frame.AddChart(Osm, Source(missing), rings, "chart", kind: TileSourceKind.Bytes);
        }

        public static ChartTileSource Source(MissingTile missing) => new(9, 16, 4) { Missing = missing };

        public MapCamera Cam { get; } = new(1024, 768);
        public RecordingSink Sink { get; } = new();
        public MapFrame Frame { get; }
        public ChartTiles Chart { get; }
        public HashSet<TileId> Bare { get; } = [];
        public double Now { get; set; }

        public void Tick(double ms = 16) => Frame.Tick(Now += ms);

        public void Answer(int id, TileKey key)
        {
            if (_has(key.Tile)) Frame.OnTileLoaded(id, 1000, Now, bare: Bare.Contains(key.Tile));
            else Frame.OnTileFailed(id, 404, Now);
        }

        /// <summary>Answers and ticks until nothing is asked for; the tiles
        /// asked for in each round.</summary>
        public List<TileId[]> Run()
        {
            var rounds = new List<TileId[]>();
            for (Tick(); _answered < Sink.Requests.Count; Tick(MapFrame.RingSettleMs))
            {
                if (rounds.Count > 50) throw new InvalidOperationException("the frame asks without end");
                var round = Sink.Requests.Skip(_answered).ToList();
                _answered = Sink.Requests.Count;
                foreach (var (id, key) in round) Answer(id, key);
                rounds.Add([.. round.Select(r => r.Key.Tile)]);
            }
            return rounds;
        }

        public TileId[] Drawn => [.. Chart.Selection.Draw.ToArray().Select(t => t.Id)];
    }

    [Test]
    public async Task A_Missing_Tile_Has_Its_Parent_Asked_For_Once_And_Drawn()
    {
        // One z15 tile's four children are missing, the others are there.
        var hole = new TileId(15, 9408, 12864);
        var r = new Rig(id => id.Z < 16 || id.Parent() != hole);
        var rounds = r.Run();
        var visible = r.Chart.Selection.Visible.ToArray().Select(t => t.Id).ToList();
        await Assert.That(visible.Count(id => id.Parent() == hole)).IsEqualTo(4);
        await Assert.That(rounds.Count).IsEqualTo(2);
        await Assert.That(rounds[1]).IsEquivalentTo([hole]);
        await Assert.That(r.Drawn).IsEquivalentTo([hole, .. visible.Where(id => id.Parent() != hole)]);
        await Assert.That(r.Frame.CoversView(Osm)).IsTrue();
        await Assert.That(r.Frame.CoverageOf(Osm)).IsEqualTo(1);
    }

    [Test]
    public async Task Only_A_Coarse_Chart_Is_Asked_For_Level_By_Level_And_Remembered()
    {
        var r = new Rig(id => id.Z <= 10);
        var rounds = r.Run();
        // Six levels up, more than a pending tile of another source borrows.
        await Assert.That(rounds.Select(round => round.Select(id => id.Z).Distinct().Single())).IsEquivalentTo([16, 15, 14, 13, 12, 11, 10]);
        await Assert.That(rounds.All(round => round.Distinct().Count() == round.Length)).IsTrue();
        await Assert.That(r.Drawn.All(id => id.Z == 10)).IsTrue();

        // Panning within these tiles and waiting ask for nothing again.
        r.Sink.Clear();
        r.Cam.PanByScreen(3, 2);
        for (int i = 0; i < 20; i++) r.Tick(30_000);
        await Assert.That(r.Sink.Requests).IsEmpty();
        await Assert.That(r.Frame.NextWakeMs).IsNull();
    }

    [Test]
    [Arguments(MissingTile.Coarser, 9)]
    [Arguments(MissingTile.Nothing, 16)]
    public async Task Without_Any_Coarser_Tile_Nothing_Is_Drawn_And_The_Asking_Ends(MissingTile missing, int lastAsked)
    {
        var r = new Rig(_ => false, missing);
        var rounds = r.Run();
        await Assert.That(rounds[^1].All(id => id.Z == lastAsked)).IsTrue();
        await Assert.That(rounds.Count).IsEqualTo(17 - lastAsked);
        await Assert.That(r.Drawn).IsEmpty();
        await Assert.That(r.Frame.CoversView(Osm)).IsFalse();
        await Assert.That(r.Frame.NextWakeMs).IsNull();
    }

    [Test]
    public async Task While_The_Coarser_Tile_Is_On_Its_Way_What_Is_There_Stays_Drawn()
    {
        // From z14, where the chart is complete, into its hole.
        var r = new Rig(id => id.Z <= 15, zoom: 14);
        r.Run();
        var before = r.Drawn;
        r.Cam.SetZoom(16);
        r.Tick();
        for (int guard = 0; r.Frame.InFlightTiles > 0; guard++)
        {
            if (guard > 200) throw new InvalidOperationException("the frame asks without end");
            await Assert.That(r.Drawn.Where(id => id.Z == 14)).IsNotEmpty();
            var (id, key) = r.Sink.Requests.First(q => r.Frame.TryGetRequested(q.Id, out _));
            r.Answer(id, key);
            r.Tick();
        }
        await Assert.That(before.All(id => id.Z == 14)).IsTrue();
        await Assert.That(r.Drawn.All(id => id.Z == 15)).IsTrue();
    }

    [Test]
    public async Task A_Bare_Tile_Is_Drawn_Over_The_Coarser_One()
    {
        var r = new Rig(_ => true);
        var bare = new TileId(16, 18816, 25728);
        r.Bare.Add(bare);
        r.Bare.Add(bare.Parent());
        var rounds = r.Run();
        await Assert.That(rounds.Skip(1).Select(round => round.Single())).IsEquivalentTo([bare.Parent(), bare.Parent().Parent()]);
        await Assert.That(r.Drawn).Contains(bare);
        await Assert.That(r.Drawn.Where(id => id.Z < 16)).IsEquivalentTo([bare.Parent().Parent(), bare.Parent()]);
        await Assert.That(r.Frame.StateOf(new TileKey(Osm, bare))).IsEqualTo(TileState.Bare);
    }

    [Test]
    public async Task A_Failing_Link_To_The_Coarser_Tile_Is_Tried_Again()
    {
        var r = new Rig(id => id.Z <= 15);
        r.Tick();
        foreach (var (id, _) in r.Sink.Requests.ToList()) r.Frame.OnTileFailed(id, 404, r.Now);
        r.Sink.Clear();
        r.Tick();
        var asked = r.Sink.Requests.ToList();
        await Assert.That(asked.All(q => q.Key.Tile.Z == 15)).IsTrue();
        foreach (var (id, _) in asked) r.Frame.OnTileFailed(id, 503, r.Now);
        r.Sink.Clear();
        r.Tick();
        await Assert.That(r.Sink.Requests).IsEmpty();
        r.Frame.Tick(r.Now = r.Frame.NextWakeMs!.Value);
        await Assert.That(r.Sink.Requests.Select(q => q.Key)).IsEquivalentTo(asked.Select(q => q.Key));
    }

    [Test]
    public async Task A_New_Edition_Takes_Over_In_A_Hole_Once_It_Has_Filled_It()
    {
        var r = new Rig(id => id.Z <= 13);
        r.Run();
        var before = r.Drawn;
        r.Frame.ReplaceSource(Osm, OsmV2, "edition-2", r.Now);
        for (int zoom = 16; zoom >= 13; zoom--)
        {
            r.Tick();
            await Assert.That(r.Sink.Swaps).IsEmpty();
            var asked = r.Sink.Requests.Where(q => q.Key.Source == OsmV2 && r.Frame.TryGetRequested(q.Id, out _)).ToList();
            await Assert.That(asked.All(q => q.Key.Tile.Z == zoom)).IsTrue();
            foreach (var (id, key) in asked) r.Answer(id, key);
        }
        r.Tick();
        await Assert.That(r.Sink.Swaps).IsEquivalentTo([(Osm, OsmV2)]);
        await Assert.That(r.Frame.Charts.Single().Selection.Draw.ToArray().Select(t => t.Id)).IsEquivalentTo(before);
    }

    [Test]
    public async Task An_Edition_Without_The_Coarser_Tiles_Does_Not_Take_Over_In_A_Hole()
    {
        var r = new Rig(id => id.Z <= 13);
        r.Run();
        r.Frame.ReplaceSource(Osm, OsmV2, "edition-2", r.Now);
        r.Tick();
        for (int zoom = 16; zoom >= 9; zoom--)
        {
            foreach (var (id, _) in r.Sink.Requests.Where(q => q.Key.Source == OsmV2 && r.Frame.TryGetRequested(q.Id, out _)).ToList())
                r.Frame.OnTileFailed(id, 404, r.Now);
            r.Tick();
        }
        r.Tick(SwapCoordinator.SwapTimeoutMs);
        await Assert.That(r.Sink.Swaps).IsEmpty();
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsTrue();
    }

    [Test]
    public async Task Rings_Wait_For_The_Coarser_Tiles_Of_The_View()
    {
        var r = new Rig(id => id.Z <= 15, rings: 1);
        var rounds = r.Run();
        var ring = r.Chart.Selection.Ring.ToArray().Select(t => t.Id).ToHashSet();
        await Assert.That(ring).IsNotEmpty();
        await Assert.That(rounds[1].All(id => id.Z == 15)).IsTrue();
        await Assert.That(rounds.Take(2).SelectMany(round => round).Any(ring.Contains)).IsFalse();
        await Assert.That(rounds.Skip(2).SelectMany(round => round)).IsEquivalentTo(ring);
    }
}
