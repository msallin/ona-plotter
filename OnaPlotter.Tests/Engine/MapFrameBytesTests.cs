using OnaPlotter.Engine;
using OnaPlotter.Engine.Tiles;
using static OnaPlotter.Tests.Engine.MapFrameFixture;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="MapFrame"/> with a source of data
/// (<see cref="TileSourceKind.Bytes"/>): its tiles arrive, are decoded frames
/// later and count by the memory they take; one that cannot be used is a hole
/// for good; and the link hears from the file, not from the decoding.
/// </summary>
public class MapFrameBytesTests
{
    private const long Budget = 10_000_000;

    // Vector tiles over 1024 x 768 at z9, two z8 tiles across.
    private sealed class Rig
    {
        public Rig(int rings = 0)
        {
            Cam.JumpTo(new WorldPoint(132.5 / 256, 90.5 / 256), 9, 0);
            Frame = new MapFrame(Cam, new TileBudget(Budget, 1.0, 3), Sink, gridPhaseMs: 0);
            Chart = Frame.AddChart(Osm, new ChartTileSource(0, 14, 4, tileSizePx: 512, zoomOffset: -1), rings, "vector", kind: TileSourceKind.Bytes);
            Tick();
        }

        public MapCamera Cam { get; } = new(1024, 768);
        public RecordingSink Sink { get; } = new();
        public MapFrame Frame { get; }
        public ChartTiles Chart { get; }
        public double Now { get; set; }

        public void Tick(double ms = 16) => Frame.Tick(Now += ms);

        public List<(int Id, TileKey Key)> Take()
        {
            var requests = Sink.Requests.ToList();
            Sink.Clear();
            return requests;
        }
    }

    [Test]
    public async Task A_Source_And_Its_Replacement_Are_Announced_With_Their_Kind()
    {
        var r = new Rig();
        r.Frame.AddChart(Seamark, new ChartTileSource(1, 18, 0), 0, "images");
        r.Frame.ReplaceSource(Osm, OsmV2, "vector-2", r.Now);
        await Assert.That(r.Sink.Kinds[Osm]).IsEqualTo(TileSourceKind.Bytes);
        await Assert.That(r.Sink.Kinds[OsmV2]).IsEqualTo(TileSourceKind.Bytes);
        await Assert.That(r.Sink.Kinds[Seamark]).IsEqualTo(TileSourceKind.Texture);
    }

    [Test]
    public async Task An_Arrived_Tile_Is_Drawn_Once_It_Is_Decoded()
    {
        var r = new Rig(rings: 1);
        var requests = r.Take();
        await Assert.That(requests.All(q => q.Key.Tile.Z == 8)).IsTrue();
        foreach (var (id, key) in requests)
        {
            await Assert.That(r.Frame.OnTileArrived(id, out var named, r.Now)).IsTrue();
            await Assert.That(named).IsEqualTo(key);
        }
        // In flight still: nothing to draw, and the rings wait.
        r.Tick(1000);
        await Assert.That(r.Frame.InFlightTiles).IsEqualTo(requests.Count);
        await Assert.That(r.Chart.Selection.Draw.Length).IsEqualTo(0);
        await Assert.That(r.Sink.Requests).IsEmpty();

        foreach (var (id, _) in requests) r.Frame.OnTileLoaded(id, 1000, r.Now);
        r.Tick();
        await Assert.That(r.Chart.Selection.Draw.Length).IsEqualTo(requests.Count);
        await Assert.That(r.Frame.TextureBytes).IsEqualTo(1000L * requests.Count);
        await Assert.That(r.Sink.Requests).IsNotEmpty();
        await Assert.That(r.Frame.OnTileArrived(999, out _, r.Now)).IsFalse();
    }

    [Test]
    public async Task Tiles_Count_By_Their_Bytes_And_The_Least_Recently_Used_Go()
    {
        // Three views side by side, each four tenths of the budget but for
        // tiles with nothing to draw.
        var r = new Rig();
        var views = new List<List<(int Id, TileKey Key)>>();
        for (int view = 0; view < 3; view++)
        {
            var requests = r.Take();
            for (int i = 0; i < requests.Count; i++) r.Frame.OnTileLoaded(requests[i].Id, i < 2 ? 2 * Budget / 10 : 0, r.Now);
            views.Add(requests);
            if (view == 2) break;
            r.Cam.JumpTo(new WorldPoint(r.Cam.Center.X + 8.0 / 256, r.Cam.Center.Y), 9, 0);
            r.Tick();
        }
        r.Tick();

        await Assert.That(views[0].All(q => r.Frame.StateOf(q.Key) == TileState.Loaded)).IsFalse();
        await Assert.That(views[1].Concat(views[2]).All(q => r.Frame.StateOf(q.Key) == TileState.Loaded)).IsTrue();
        await Assert.That(r.Frame.TextureBytes).IsLessThanOrEqualTo(Budget);
        await Assert.That(r.Sink.Freed.All(id => views[0].Any(q => q.Id == id))).IsTrue();

        r.Frame.RemoveChart(Osm);
        await Assert.That(r.Frame.TextureBytes).IsEqualTo(0);
        await Assert.That(r.Frame.ResidentTiles).IsEqualTo(0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task An_Unusable_Tile_Is_A_Hole_And_Is_Not_Asked_For_Again(bool arrived)
    {
        // At the native zoom, where 404s would lower the cap, and more of
        // them than status 0 failures that take an origin offline.
        var r = new Rig();
        r.Cam.SetViewport(2048, 1536, 1);
        r.Cam.JumpTo(new WorldPoint(0.51234, 0.35678), 15, 0);
        r.Tick();
        var requests = r.Take().Where(q => q.Key.Tile.Z == 14).ToList();
        await Assert.That(requests.Count).IsGreaterThan(OriginLinks.OfflineAfterFailures);
        foreach (var (id, _) in requests)
        {
            if (arrived) r.Frame.OnTileArrived(id, out _, r.Now);
            r.Frame.OnTileFailed(id, TileReply.Unusable, r.Now);
        }
        for (int i = 0; i < 20; i++) r.Tick(30_000);

        await Assert.That(requests.All(q => r.Frame.StateOf(q.Key) == TileState.Failed)).IsTrue();
        await Assert.That(r.Sink.Requests).IsEmpty();
        await Assert.That(r.Chart.Chart.MaxNativeZoom).IsEqualTo(14);
        await Assert.That(r.Frame.IsOffline(Osm)).IsFalse();
        await Assert.That(r.Frame.NextWakeMs).IsNull();
    }

    [Test]
    public async Task Missing_Tiles_Do_Not_Lower_The_Known_Native_Zoom()
    {
        var r = new Rig();
        r.Cam.JumpTo(new WorldPoint(0.51234, 0.35678), 15, 0);
        r.Tick();
        var missing = r.Take().Where(q => q.Key.Tile.Z == 14).ToList();
        await Assert.That(missing.Count).IsGreaterThan(1);
        foreach (var (id, _) in missing) r.Frame.OnTileFailed(id, 404, r.Now);
        r.Tick();
        await Assert.That(r.Chart.Chart.MaxNativeZoom).IsEqualTo(14);
        await Assert.That(r.Chart.Selection.TileZoom).IsEqualTo(14);
    }

    [Test]
    public async Task An_Unusable_Ring_Tile_Is_Not_Asked_For_When_It_Comes_Into_View()
    {
        var r = new Rig(rings: 1);
        foreach (var (id, _) in r.Take()) r.Frame.OnTileLoaded(id, 1000, r.Now);
        r.Tick(1000);
        var ring = r.Take();
        foreach (var (id, _) in ring) r.Frame.OnTileFailed(id, TileReply.Unusable, r.Now);
        var east = r.Chart.Selection.Ring.ToArray().Where(t => t.Id.Y == 90).MaxBy(t => t.UnwrappedX);
        r.Cam.JumpTo(new WorldPoint(r.Cam.Center.X + 1.0 / 256, r.Cam.Center.Y), 9, 0);
        r.Tick();

        await Assert.That(r.Frame.IsWanted(new TileKey(Osm, east.Id))).IsTrue();
        await Assert.That(r.Frame.StateOf(new TileKey(Osm, east.Id))).IsEqualTo(TileState.Failed);
        await Assert.That(r.Sink.Requests.Select(q => q.Key).Intersect(ring.Select(q => q.Key))).IsEmpty();
    }

    [Test]
    public async Task An_Arrived_Tile_Outlives_The_Link_And_Its_Decoding_Does_Not_Revive_It()
    {
        var r = new Rig();
        r.Cam.SetViewport(2048, 1536, 1);
        r.Tick();
        var requests = r.Take();
        var arrived = requests.Take(3).ToList();
        foreach (var (id, _) in arrived) r.Frame.OnTileArrived(id, out _, r.Now);
        foreach (var (id, _) in requests.Skip(3)) r.Frame.OnTileFailed(id, 0, r.Now);
        await Assert.That(r.Frame.IsOffline(Osm)).IsTrue();

        r.Frame.OnTileLoaded(arrived[0].Id, 1000, r.Now);
        r.Frame.OnTileFailed(arrived[1].Id, TileReply.Unusable, r.Now);
        await Assert.That(r.Frame.IsOffline(Osm)).IsTrue();

        // The browser says the network is back: a request may hang, a file
        // that is here does not.
        r.Frame.OnNetworkOnline(r.Now);
        r.Tick();
        await Assert.That(r.Sink.Cancelled).DoesNotContain(arrived[2].Id);
        await Assert.That(r.Sink.Requests.Select(q => q.Key)).IsEquivalentTo(requests.Skip(3).Select(q => q.Key));
        r.Frame.OnTileLoaded(arrived[2].Id, 1000, r.Now);
        await Assert.That(r.Frame.StateOf(arrived[2].Key)).IsEqualTo(TileState.Loaded);
    }

    [Test]
    public async Task A_File_That_Arrives_Counts_As_An_Answer_Of_The_Origin()
    {
        var r = new Rig();
        r.Cam.SetViewport(2048, 1536, 1);
        r.Tick();
        var requests = r.Take();
        for (int i = 0; i < 4; i++) r.Frame.OnTileFailed(requests[i].Id, 0, r.Now);
        r.Frame.OnTileArrived(requests[4].Id, out _, r.Now);
        for (int i = 5; i < 9; i++) r.Frame.OnTileFailed(requests[i].Id, 0, r.Now);
        await Assert.That(r.Frame.IsOffline(Osm)).IsFalse();
        r.Frame.OnTileFailed(requests[9].Id, 0, r.Now);
        await Assert.That(r.Frame.IsOffline(Osm)).IsTrue();
    }

    [Test]
    public async Task A_Tile_Panned_Away_Between_Its_Arrival_And_Its_Decoding_Is_Cancelled()
    {
        var r = new Rig();
        var requests = r.Take();
        foreach (var (id, _) in requests) r.Frame.OnTileArrived(id, out _, r.Now);
        r.Cam.JumpTo(new WorldPoint(0.2, 0.4), 9, 0);
        r.Tick();
        await Assert.That(r.Sink.Cancelled).IsEquivalentTo(requests.Select(q => q.Id));
        await Assert.That(r.Frame.OnTileArrived(requests[0].Id, out _, r.Now)).IsFalse();
        // Decoded all the same: stale, so its records go.
        r.Frame.OnTileLoaded(requests[0].Id, 1000, r.Now);
        await Assert.That(r.Sink.Freed).IsEquivalentTo([requests[0].Id]);
        await Assert.That(r.Frame.TextureBytes).IsEqualTo(0);
    }

    [Test]
    public async Task A_Stale_Image_Is_Freed_Whatever_Its_Size()
    {
        var r = new Rig();
        r.Frame.OnTileLoaded(999, 0, 0, 1, 1, r.Now);
        await Assert.That(r.Sink.Freed).IsEquivalentTo([999]);
    }

    // --- Tiles taken back after a lost context ---------------------------------------------------

    [Test]
    public async Task Tiles_Taken_Back_After_A_Restore_Are_Drawn_Without_A_Request()
    {
        var r = new Rig();
        var requests = r.Take();
        foreach (var (id, _) in requests.Skip(2)) r.Frame.OnTileLoaded(id, 1000, r.Now);
        r.Tick();
        r.Frame.Invalidate();
        var ids = new List<int>();
        foreach (var (_, key) in requests.Skip(2))
        {
            await Assert.That(r.Frame.Restore(key, 1000, out int id)).IsTrue();
            ids.Add(id);
        }
        // One had come and was not decoded yet; the first had not come.
        await Assert.That(r.Frame.Restore(requests[1].Key, null, out int arrived)).IsTrue();
        r.Sink.Clear();
        r.Tick();

        await Assert.That(ids.Append(arrived).Intersect(requests.Select(q => q.Id))).IsEmpty();
        await Assert.That(r.Sink.Requests.Select(q => q.Key)).IsEquivalentTo([requests[0].Key]);
        await Assert.That(r.Chart.Selection.Draw.Length).IsEqualTo(requests.Count - 2);
        await Assert.That(r.Frame.TextureBytes).IsEqualTo(1000L * (requests.Count - 2));
        r.Frame.OnTileLoaded(arrived, 1000, r.Now);
        r.Tick();
        await Assert.That(r.Chart.Selection.Draw.Length).IsEqualTo(requests.Count - 1);

        r.Frame.RemoveChart(Osm);
        await Assert.That(r.Sink.Freed).IsEquivalentTo(ids.Append(arrived));
    }

    [Test]
    public async Task A_Tile_Taken_Back_Is_Not_Asked_For_By_An_Offline_Origin_Nor_By_A_Retry()
    {
        var r = new Rig();
        r.Cam.SetViewport(2048, 1536, 1);
        r.Tick();
        var requests = r.Take();
        foreach (var (id, _) in requests) r.Frame.OnTileFailed(id, 0, r.Now);
        r.Tick();
        await Assert.That(r.Frame.IsOffline(Osm)).IsTrue();
        r.Frame.Invalidate();
        foreach (var (_, key) in requests) r.Frame.Restore(key, 1000, out _);
        for (int i = 0; i < 20; i++) r.Tick(60_000);
        await Assert.That(r.Sink.Requests).IsEmpty();
        await Assert.That(r.Frame.NextWakeMs).IsNull();
        await Assert.That(r.Chart.Selection.Draw.Length).IsEqualTo(r.Chart.Selection.Visible.Length);
    }

    [Test]
    public async Task Only_What_Fits_And_Has_A_Source_Is_Taken_Back_And_Only_After_A_Restore()
    {
        var r = new Rig();
        var visible = r.Take()[0].Key;
        await Assert.That(() => r.Frame.Restore(visible, 1000, out _)).Throws<InvalidOperationException>();
        r.Frame.AddChart(Seamark, new ChartTileSource(1, 18, 0), 0, "images");
        r.Frame.OnTileLoaded(999, 1000, r.Now);
        r.Frame.Invalidate();
        await Assert.That(r.Frame.Restore(visible with { Source = OsmV2 }, 1000, out _)).IsFalse();
        await Assert.That(r.Frame.Restore(visible with { Source = Seamark }, 1000, out _)).IsFalse();
        await Assert.That(r.Frame.Restore(visible, Budget, out _)).IsTrue();
        // Out of view, and nothing left for it.
        await Assert.That(r.Frame.Restore(new TileKey(Osm, new TileId(8, 0, 0)), 1000, out int evicted)).IsFalse();
        await Assert.That(r.Sink.Freed).IsEquivalentTo([999, evicted]);
        await Assert.That(r.Frame.StateOf(visible)).IsEqualTo(TileState.Loaded);
        r.Tick();
        await Assert.That(() => r.Frame.Restore(visible, 1000, out _)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task A_File_That_Came_Before_A_Lost_Context_Says_Nothing_Of_The_Next_Request()
    {
        var r = new Rig();
        foreach (var (id, _) in r.Take()) r.Frame.OnTileArrived(id, out _, r.Now);
        r.Frame.Invalidate();
        r.Tick();
        var again = r.Take();
        r.Frame.OnNetworkOnline(r.Now);
        await Assert.That(r.Sink.Cancelled).IsEquivalentTo(again.Select(q => q.Id));
    }
}
