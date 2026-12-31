using OnaPlotter.Engine;
using OnaPlotter.Engine.Tiles;
using static OnaPlotter.Tests.Engine.MapFrameFixture;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="MapFrame"/> with a source that fills its holes
/// (<see cref="MissingTile.Coarser"/>): a chart whose detail is not
/// everywhere the same, as the server has it, so the nearest coarser tile lies
/// under every one.
/// </summary>
public class MapFrameHoleTests
{
    // A chart from z9 to z16 on a server that has only some of its tiles.
    private sealed class Rig
    {
        private readonly Func<TileId, bool> _has;
        private int _answered;

        public Rig(Func<TileId, bool> has, MissingTile missing = MissingTile.Coarser, double zoom = 16, int rings = 0, ChartTileSource? source = null)
        {
            _has = has;
            Cam.JumpTo(new WorldPoint((4704 + 0.27) / 16384, (6432 + 0.27) / 16384), zoom, 0);
            Frame = new MapFrame(Cam, new TileBudget(400_000_000, 1.0, 3), Sink, gridPhaseMs: 0);
            Chart = Frame.AddChart(Osm, source ?? Source(missing), rings, "chart", kind: TileSourceKind.Bytes);
        }

        public static ChartTileSource Source(MissingTile missing) => new(9, 16, 4) { Missing = missing };

        public MapCamera Cam { get; } = new(1024, 768);
        public RecordingSink Sink { get; } = new();
        public MapFrame Frame { get; }
        public ChartTiles Chart { get; }
        public HashSet<TileId> Gapped { get; } = [];
        public double Now { get; set; }

        public void Tick(double ms = 16) => Frame.Tick(Now += ms);

        public void Answer(int id, TileKey key)
        {
            if (_has(key.Tile)) Frame.OnTileLoaded(id, 1000, Now, hasGaps: Gapped.Contains(key.Tile));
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

        /// <summary>Stages another edition and answers for it until nothing is
        /// asked for, then lets the deadline pass.</summary>
        /// <param name="answer">The HTTP status for a tile.</param>
        public void Replace(Func<TileId, int> answer, ChartTileSource? source = null)
        {
            Frame.ReplaceSource(Osm, OsmV2, "edition-2", Now, source);
            Tick();
            Settle(answer);
            Tick(SwapCoordinator.SwapTimeoutMs);
        }

        /// <summary>Answers what <see cref="OsmV2"/> asks for, retries
        /// aside, until that is nothing.</summary>
        public void Settle(Func<TileId, int> answer)
        {
            while (Asked(OsmV2) is { Count: > 0 } asked)
            {
                foreach (var (id, key) in asked)
                {
                    if (answer(key.Tile) is var status && status == 200) Frame.OnTileLoaded(id, 1000, Now, hasGaps: Gapped.Contains(key.Tile));
                    else Frame.OnTileFailed(id, status, Now);
                }
                Tick();
            }
        }

        /// <summary>The requests of a source that wait for an answer.</summary>
        public List<(int Id, TileKey Key)> Asked(int source = Osm) =>
            [.. Sink.Requests.Where(q => q.Key.Source == source && Frame.TryGetRequested(q.Id, out _))];

        /// <summary>Runs to the next wake and answers what is asked for
        /// then.</summary>
        public void Wake(int source, Func<TileId, int> answer)
        {
            Frame.Tick(Now = Frame.NextWakeMs!.Value);
            foreach (var (id, key) in Asked(source))
            {
                if (answer(key.Tile) is var status && status == 200) Frame.OnTileLoaded(id, 1000, Now);
                else Frame.OnTileFailed(id, status, Now);
            }
            Tick();
        }

        public TileId[] Drawn => [.. Chart.Selection.Draw.ToArray().Select(t => t.Id)];
        public TileId[] Visible => [.. Chart.Selection.Visible.ToArray().Select(t => t.Id)];
    }

    private static TileId Up(TileId id, int zoom) => id.Z <= zoom ? id : Up(id.Parent(), zoom);

    private static TileId[] Up(IEnumerable<TileId> ids, int zoom) => [.. ids.Select(id => Up(id, zoom)).Distinct()];

    private const int Missing = 404, Broken = 500, Here = 200;

    [Test]
    public async Task Every_Tile_Lies_On_The_Next_Coarser_One_And_So_Does_A_Hole()
    {
        // One z15 tile's four children are missing, the others are there.
        var hole = new TileId(15, 9408, 12864);
        var r = new Rig(id => id.Z < 16 || id.Parent() != hole);
        var rounds = r.Run();
        await Assert.That(r.Visible.Count(id => id.Parent() == hole)).IsEqualTo(4);
        // With the view, each once, and the view first.
        await Assert.That(rounds.Count).IsEqualTo(1);
        await Assert.That(rounds[0].Take(r.Visible.Length)).IsEquivalentTo(r.Visible);
        await Assert.That(rounds[0].Skip(r.Visible.Length)).IsEquivalentTo(Up(r.Visible, 15));
        await Assert.That(r.Drawn).IsEquivalentTo([.. Up(r.Visible, 15), .. r.Visible.Where(id => id.Parent() != hole)]);
        await Assert.That(r.Frame.CoversView(Osm)).IsTrue();
        await Assert.That(r.Frame.CoverageOf(Osm)).IsEqualTo(1);
    }

    [Test]
    public async Task Only_A_Coarse_Chart_Is_Asked_For_Level_By_Level_And_Remembered()
    {
        var r = new Rig(id => id.Z <= 10);
        var rounds = r.Run();
        // Six levels up, more than a pending tile of another source borrows.
        await Assert.That(rounds.Skip(1).Select(round => round.Select(id => id.Z).Distinct().Single()).SequenceEqual([14, 13, 12, 11, 10])).IsTrue();
        await Assert.That(rounds.All(round => round.Distinct().Count() == round.Length)).IsTrue();
        await Assert.That(r.Drawn).IsEquivalentTo(Up(r.Visible, 10));

        // Panning within these tiles and waiting ask for nothing again.
        r.Sink.Clear();
        r.Cam.PanByScreen(3, 2);
        for (int i = 0; i < 20; i++) r.Tick(30_000);
        await Assert.That(r.Sink.Requests).IsEmpty();
        await Assert.That(r.Frame.NextWakeMs).IsNull();
    }

    [Test]
    [Arguments(MissingTile.Coarser, 9, 7)]
    [Arguments(MissingTile.Nothing, 16, 1)]
    public async Task Without_Any_Coarser_Tile_Nothing_Is_Drawn_And_The_Asking_Ends(MissingTile missing, int lastAsked, int expectedRounds)
    {
        var r = new Rig(_ => false, missing);
        var rounds = r.Run();
        await Assert.That(rounds[^1].All(id => id.Z == lastAsked)).IsTrue();
        await Assert.That(rounds.Count).IsEqualTo(expectedRounds);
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
        r.Cam.SetZoom(16);
        r.Tick();
        for (int guard = 0; r.Asked() is { Count: > 0 } asked; guard++)
        {
            if (guard > 200) throw new InvalidOperationException("the frame asks without end");
            await Assert.That(r.Drawn.Where(id => id.Z == 14)).IsNotEmpty();
            r.Answer(asked[0].Id, asked[0].Key);
            r.Tick();
        }
        await Assert.That(r.Drawn).IsEquivalentTo(Up(r.Visible, 15));
    }

    [Test]
    public async Task Under_A_Coarser_Tile_With_Gaps_Lies_The_Next_One()
    {
        var r = new Rig(_ => true);
        var gapped = new TileId(15, 9408, 12864);
        r.Gapped.Add(gapped);
        var rounds = r.Run();
        await Assert.That(rounds.Skip(1).Select(round => round.Single())).IsEquivalentTo([gapped.Parent()]);
        await Assert.That(r.Drawn).IsEquivalentTo([gapped.Parent(), .. Up(r.Visible, 15), .. r.Visible]);
        await Assert.That(r.Frame.StateOf(new TileKey(Osm, gapped))).IsEqualTo(TileState.Gapped);
        await Assert.That(r.Frame.CoversView(Osm)).IsTrue();
    }

    [Test]
    public async Task A_Tile_Shows_All_There_Is_Once_The_Coarser_One_Came_Or_None_Is_Left()
    {
        // Loaded, but it may have gaps: what is below must not go yet.
        var r = new Rig(_ => true);
        r.Tick();
        foreach (var (id, key) in r.Asked().Where(q => q.Key.Tile.Z == 16)) r.Answer(id, key);
        r.Tick();
        await Assert.That(r.Drawn).IsEquivalentTo(r.Visible);
        await Assert.That(r.Frame.CoversView(Osm)).IsFalse();
        await Assert.That(r.Frame.CoverageOf(Osm)).IsEqualTo(0);
        r.Run();
        await Assert.That(r.Frame.CoversView(Osm)).IsTrue();

        var alone = new Rig(id => id.Z == 16);
        alone.Run();
        await Assert.That(alone.Frame.CoversView(Osm)).IsTrue();
    }

    [Test]
    public async Task A_Coarser_Tile_The_Server_Fails_To_Give_Is_Passed_Over_And_Still_Asked_For()
    {
        var r = new Rig(id => id.Z == 16);
        r.Tick();
        int Answer(TileId id) => id.Z == 15 ? Broken : Here;
        foreach (var (id, key) in r.Asked())
        {
            if (key.Tile.Z == 16) r.Answer(id, key);
            else r.Frame.OnTileFailed(id, Broken, r.Now);
        }
        r.Tick();
        var broken = Up(r.Visible, 15);
        for (int failures = 1; failures < SwapCoordinator.StallAfterFailures; failures++)
        {
            await Assert.That(r.Asked()).IsEmpty();
            await Assert.That(r.Sink.Requests.All(q => q.Key.Tile.Z >= 15)).IsTrue();
            r.Wake(Osm, Answer);
        }
        // The next one up.
        await Assert.That(r.Asked().Select(q => q.Key.Tile)).IsEquivalentTo(Up(r.Visible, 14));
        foreach (var (id, _) in r.Asked()) r.Frame.OnTileLoaded(id, 1000, r.Now);
        r.Tick();
        await Assert.That(r.Drawn).IsEquivalentTo([.. Up(r.Visible, 14), .. r.Visible]);
        await Assert.That(r.Frame.CoversView(Osm)).IsTrue();

        // Mended, it takes its place.
        r.Sink.Clear();
        r.Wake(Osm, _ => Here);
        await Assert.That(r.Sink.Requests.Select(q => q.Key.Tile)).IsEquivalentTo(broken);
        await Assert.That(r.Drawn).IsEquivalentTo([.. broken, .. r.Visible]);
        await Assert.That(r.Frame.NextWakeMs).IsNull();
    }

    // --- A new edition ----------------------------------------------------------------------------

    [Test]
    public async Task A_New_Edition_Takes_Over_In_A_Hole_Once_It_Has_Filled_It()
    {
        var r = new Rig(id => id.Z <= 13);
        r.Run();
        var before = r.Drawn;
        r.Frame.ReplaceSource(Osm, OsmV2, "edition-2", r.Now);
        r.Tick();
        while (r.Asked(OsmV2) is { Count: > 0 } asked)
        {
            await Assert.That(r.Sink.Swaps).IsEmpty();
            foreach (var (id, key) in asked) r.Answer(id, key);
            r.Tick();
        }
        await Assert.That(r.Sink.Swaps).IsEquivalentTo([(Osm, OsmV2)]);
        await Assert.That(r.Frame.Charts.Single().Selection.Draw.ToArray().Select(t => t.Id)).IsEquivalentTo(before);
    }

    [Test]
    [Arguments(10, 13)]
    // One that lost its detail: a filled hole is no match for a tile.
    [Arguments(16, 10)]
    // The same with zooms of its own, by the shares.
    [Arguments(16, 10, 15)]
    // One without any tile.
    [Arguments(13, 8)]
    public async Task A_Shrunk_Edition_Takes_Over_Only_From_One_That_Has_No_More(int drawnTo, int nextTo, int nextMaxZoom = 16)
    {
        var r = new Rig(id => id.Z <= drawnTo);
        r.Run();
        r.Replace(id => id.Z <= nextTo ? Here : Missing, new ChartTileSource(9, nextMaxZoom, 4) { Missing = MissingTile.Coarser });
        bool mayTakeOver = drawnTo < 16 && nextTo >= 9;
        await Assert.That(r.Sink.Swaps.Count).IsEqualTo(mayTakeOver ? 1 : 0);
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsEqualTo(!mayTakeOver);
    }

    [Test]
    // The drawn one ends at z14; the next has a third of z16 as well.
    [Arguments(4, 15, true)]
    [Arguments(4, 14, true)]
    // What fills its holes is coarser than what is drawn.
    [Arguments(4, 13, false)]
    // The drawn one is not shown this far in: there is nothing to lose.
    [Arguments(1, 13, true)]
    public async Task An_Edition_With_Finer_Tiles_In_Places_Takes_Over_When_The_Rest_Is_As_Fine(int drawnUpscale, int nextTo, bool takesOver)
    {
        var r = new Rig(_ => true, source: new ChartTileSource(9, 14, drawnUpscale) { Missing = MissingTile.Coarser });
        r.Run();
        r.Replace(id => id.Z <= nextTo || (id.X + id.Y) % 3 == 0 ? Here : Missing, new ChartTileSource(9, 16, 4) { Missing = MissingTile.Coarser });
        await Assert.That(r.Sink.Swaps.Count).IsEqualTo(takesOver ? 1 : 0);
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsEqualTo(!takesOver);
    }

    [Test]
    public async Task An_Edition_Whose_Coarser_Tiles_Fail_Waits_For_Them_Past_The_Deadline()
    {
        // Its own tiles may have gaps, where areas would go from the screen.
        var r = new Rig(_ => true);
        r.Run();
        r.Gapped.UnionWith(r.Visible);
        r.Replace(id => id.Z == 16 ? Here : 503);
        await Assert.That(r.Sink.Swaps).IsEmpty();
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsFalse();
        await Assert.That(r.Asked(OsmV2).Select(q => q.Key.Tile)).IsEquivalentTo(Up(r.Visible, 15));
        r.Settle(_ => Here);
        await Assert.That(r.Sink.Swaps).IsEquivalentTo([(Osm, OsmV2)]);
    }

    // --- Rings, and a lost context ----------------------------------------------------------------

    [Test]
    public async Task Rings_Wait_For_The_Coarser_Tiles_Of_The_View()
    {
        var r = new Rig(id => id.Z <= 14, rings: 1);
        var rounds = r.Run();
        var ring = r.Chart.Selection.Ring.ToArray().Select(t => t.Id).ToHashSet();
        await Assert.That(ring).IsNotEmpty();
        await Assert.That(rounds[1]).IsEquivalentTo(Up(r.Visible, 14));
        await Assert.That(rounds.Take(2).SelectMany(round => round).Any(ring.Contains)).IsFalse();
        await Assert.That(rounds.Skip(2).SelectMany(round => round)).IsEquivalentTo(ring);
    }

    [Test]
    [Arguments(Missing)]
    [Arguments(Broken)]
    public async Task A_Coarser_Tile_Not_Decoded_Yet_Outlives_A_Lost_Context(int answerBelow)
    {
        // z14 has come, wanted because z15 is not to be had. Its place in the
        // chain must be known again without asking.
        var r = new Rig(id => id.Z == 16);
        r.Tick();
        foreach (var (id, key) in r.Asked())
        {
            if (key.Tile.Z == 16) r.Answer(id, key);
            else r.Frame.OnTileFailed(id, answerBelow, r.Now);
        }
        r.Tick();
        while (r.Asked().Count == 0 || r.Asked()[0].Key.Tile.Z == 15) r.Wake(Osm, id => id.Z == 15 ? answerBelow : throw new InvalidOperationException($"{id} came early"));
        var arrived = r.Asked().Where(q => q.Key.Tile.Z == 14).ToList();
        await Assert.That(arrived).IsNotEmpty();
        foreach (var (id, _) in arrived) r.Frame.OnTileArrived(id, out _, r.Now);

        r.Frame.Invalidate();
        foreach (var tile in r.Visible) r.Frame.Restore(new TileKey(Osm, tile), 1000, out _);
        var ids = new List<int>();
        foreach (var (_, key) in arrived)
        {
            await Assert.That(r.Frame.Restore(key, null, out int id)).IsTrue();
            ids.Add(id);
        }
        r.Sink.Clear();
        r.Tick();
        await Assert.That(r.Sink.Requests).IsEmpty();
        foreach (int id in ids) r.Frame.OnTileLoaded(id, 1000, r.Now);
        r.Tick();
        await Assert.That(r.Drawn).IsEquivalentTo([.. Up(r.Visible, 14), .. r.Visible]);
    }

    [Test]
    public async Task An_Unusable_Coarser_Tile_Asks_For_The_Next_One()
    {
        // The view's own tiles are missing, the coarser ones asked with them.
        var r = new Rig(_ => true);
        r.Tick();
        var asked = r.Asked();
        var unusable = asked.First(q => q.Key.Tile.Z == 15);
        foreach (var (id, key) in asked)
        {
            if (key.Tile.Z == 16) r.Frame.OnTileFailed(id, Missing, r.Now);
            else if (id != unusable.Id) r.Frame.OnTileLoaded(id, 1000, r.Now);
        }
        r.Tick();
        r.Frame.OnTileFailed(unusable.Id, TileReply.Unusable, r.Now);
        r.Tick();
        await Assert.That(r.Asked().Select(q => q.Key.Tile)).IsEquivalentTo([unusable.Key.Tile.Parent()]);
    }

    [Test]
    public async Task A_Coarser_Tile_That_Fails_Once_Redraws_Nothing()
    {
        var r = new Rig(_ => true);
        r.Tick();
        var coarser = r.Asked().First(q => q.Key.Tile.Z == 15);
        r.Sink.Clear();
        r.Frame.OnTileFailed(coarser.Id, Broken, r.Now);
        r.Tick();
        await Assert.That(r.Sink.Draws).IsEmpty();
    }

    [Test]
    public async Task The_Coarser_Tiles_Are_Asked_For_Nearest_The_Centre_First()
    {
        var r = new Rig(_ => true);
        r.Tick();
        var centre = r.Cam.Center;
        double Distance(TileId t) => Math.Pow((t.X + 0.5) / (1 << t.Z) - centre.X, 2) + Math.Pow((t.Y + 0.5) / (1 << t.Z) - centre.Y, 2);
        var coarser = r.Asked().Select(q => q.Key.Tile).Where(t => t.Z == 15).Select(Distance).ToList();
        await Assert.That(coarser.Count).IsGreaterThan(3);
        await Assert.That(coarser).IsInOrder();
    }

    [Test]
    public async Task A_Restored_Tile_Forgets_The_Failure_Before_It()
    {
        var r = new Rig(_ => true);
        r.Tick();
        var key = r.Asked()[0].Key;
        r.Frame.OnTileFailed(r.Sink.IdOf(key), Broken, r.Now);
        r.Tick(TileRetryPolicy.RetryBaseMs);
        r.Frame.OnTileArrived(r.Sink.IdOf(key), out _, r.Now);
        await Assert.That(r.Frame.HasTrouble(key)).IsTrue();
        r.Frame.Invalidate();
        r.Frame.Restore(key, null, out _);
        await Assert.That(r.Frame.HasTrouble(key)).IsFalse();
    }

    [Test]
    public async Task Offline_A_Coarser_Tile_The_View_Comes_To_Want_Is_A_Demand()
    {
        // The ring tiles right of the view have no tile, and no coarser one
        // was asked for them when the link dies.
        var r = new Rig(t => t.Z <= 15, rings: 1);
        r.Tick();
        foreach (var (id, key) in r.Asked()) r.Answer(id, key);
        r.Tick();
        foreach (var (id, key) in r.Asked()) r.Answer(id, key);
        var parents = r.Visible.Select(t => t.Parent()).ToHashSet();
        int right = r.Visible.Max(t => t.X) + 1;
        r.Tick(MapFrame.RingSettleMs);
        bool Beside(TileId t) => t.X == right && r.Visible.Any(v => v.Y == t.Y);
        foreach (var (id, key) in r.Asked().OrderByDescending(q => Beside(q.Key.Tile)))
            r.Frame.OnTileFailed(id, Beside(key.Tile) ? Missing : 0, r.Now);
        r.Tick();
        await Assert.That(r.Frame.IsOffline(Osm)).IsTrue();
        await Assert.That(r.Frame.Links.HasDemand(0)).IsFalse();

        r.Cam.PanByScreen(-256, 0);
        r.Tick();
        await Assert.That(r.Visible.Select(t => t.Parent()).Any(p => !parents.Contains(p))).IsTrue();
        await Assert.That(r.Frame.Links.HasDemand(0)).IsTrue();
    }

    [Test]
    public async Task Offline_A_Context_Loss_Brings_No_Demand_For_A_Coarser_Tile_That_Was_Asked_For()
    {
        // The coarser tiles are unanswered when the link dies.
        var r = new Rig(_ => true);
        r.Tick();
        foreach (var (id, key) in r.Asked().Where(q => q.Key.Tile.Z == 16)) r.Frame.OnTileFailed(id, 0, r.Now);
        r.Tick();
        await Assert.That(r.Frame.IsOffline(Osm)).IsTrue();
        r.Frame.Invalidate();
        r.Tick();
        await Assert.That(r.Frame.Links.HasDemand(0)).IsFalse();
    }
}
