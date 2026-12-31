using OnaPlotter.Engine;
using OnaPlotter.Engine.Tiles;
using TUnit.Assertions.Enums;
using static OnaPlotter.Tests.Engine.MapFrameFixture;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="MapFrame"/> as a whole and <see cref="ChartTiles"/>: the
/// caching rule (selection, retain, requests and the camera export run
/// only when an input changed), request ids owned by the frame (requests, frees, cancels,
/// stale replies), cancelling, the frame clock, the re-entrancy guard and
/// the context restore. The swaps, the failures and the link state have
/// their own classes (<see cref="MapFrameSwapTests"/>,
/// <see cref="MapFrameRetryTests"/>, <see cref="MapFrameLinkTests"/>).
/// </summary>
public class MapFrameTests
{
    [Test]
    public async Task A_Loaded_Tile_Names_Its_Texture_By_The_Request_Id_Readable_From_DrawChanged()
    {
        var rig = new FrameRig();
        rig.Tick();
        var key = rig.Visible(Osm);
        await Assert.That(rig.Frame.TryGetTextureId(key, out _)).IsFalse();

        // The host builds the draw batch inside DrawChanged.
        var seen = new List<int>();
        rig.Sink.During = () =>
        {
            if (rig.Frame.TryGetTextureId(key, out int texture)) seen.Add(texture);
        };
        rig.Load(key);
        rig.Tick();

        await Assert.That(rig.Frame.TryGetTextureId(key, out int id)).IsTrue();
        await Assert.That(id).IsEqualTo(rig.Sink.IdOf(key));
        await Assert.That(seen).Contains(id);
        rig.Sink.During = null;
        rig.Frame.RemoveChart(Osm);
        await Assert.That(rig.Frame.TryGetTextureId(key, out _)).IsFalse();
    }

    [Test]
    public async Task FirstTick_DrawsEveryChart_RetainsOnce_RequestsOnce_ExportsOnce()
    {
        var r = new FrameRig();
        await Assert.That(r.Sink.SourcesAdded).IsEquivalentTo([(Osm, "osm/{z}/{x}/{y}.png"), (Seamark, "seamark/{z}/{x}/{y}.png")], CollectionOrdering.Matching);
        r.Tick();
        await Assert.That(r.Sink.Draws).IsEquivalentTo([Osm, Seamark], CollectionOrdering.Matching);
        await Assert.That(r.Frame.RetainCount).IsEqualTo(1L);
        await Assert.That(r.Sink.RequestCalls).IsEqualTo(1);
        await Assert.That(r.Sink.Exports).IsEqualTo(1);
        var expected = new double[CameraExport.Length];
        r.Cam.WriteExport(expected);
        await Assert.That(r.Sink.LastExport).IsEquivalentTo(expected, CollectionOrdering.Matching);
        var osm = r.Chart(Osm).Selection;
        await Assert.That(r.Sink.Requests.Count(q => q.Key.Source == Osm)).IsEqualTo(osm.Visible.Length);
        await Assert.That(r.Frame.InFlightTiles).IsEqualTo(r.Sink.Requests.Count);
    }

    [Test]
    public async Task Requests_VisibleTilesOfEveryChartFirst_RingsOnceTheyAreIn_NearestTheCentreFirst()
    {
        var r = new FrameRig();
        double Distance(TileId t) => Math.Pow(t.X + 0.5 - r.Cam.Center.X * 4096, 2) + Math.Pow(t.Y + 0.5 - r.Cam.Center.Y * 4096, 2);
        // What was sent: one record per tile, chart by chart in order.
        async Task Sent(Func<ChartTiles, PlacedTile[]> expected)
        {
            await Assert.That(r.Sink.Requests.Select(q => q.Id).Distinct().Count()).IsEqualTo(r.Sink.Requests.Count);
            await Assert.That(r.Sink.Requests.Count).IsEqualTo(r.Frame.Charts.Sum(c => expected(c).Length));
            foreach (var chart in r.Frame.Charts)
            {
                var tiles = r.Sink.Requests.Where(q => q.Key.Source == chart.Source).Select(q => q.Key.Tile).ToList();
                await Assert.That(tiles).IsEquivalentTo(expected(chart).Select(t => t.Id));
                var distances = tiles.Select(Distance).ToList();
                await Assert.That(distances).IsEquivalentTo(distances.Order().ToList(), CollectionOrdering.Matching);
            }
        }
        r.Tick();
        await Sent(c => c.Selection.Visible.ToArray());
        // All in but one tile of one chart: the rings of both still wait,
        // with nothing to wake for before its reply.
        var last = r.Visible(Seamark);
        r.LoadVisible(Osm);
        foreach (var t in r.Chart(Seamark).Selection.Visible.ToArray())
            if (t.Id != last.Tile) r.Load(new TileKey(Seamark, t.Id));
        r.Sink.Clear();
        r.Tick();
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(0);
        await Assert.That(r.Frame.NextWakeMs).IsNull();
        r.Load(last);
        r.Tick();
        Drain(r.Sink, r.Frame, r.Now);
        await Sent(c => c.Selection.Ring.ToArray());
    }

    [Test]
    public async Task Requests_AWorldShownTwice_IsOneRequestPerTile()
    {
        // Zoom 0 on a wide screen: the single z0 tile appears in several
        // world copies but is fetched once.
        var r = new FrameRig();
        r.Cam.SetViewport(2000, 600, 1);
        r.Cam.JumpTo(new WorldPoint(0.5, 0.5), 1, 0);
        r.Tick();
        var keys = r.Sink.Requests.Where(q => q.Key.Source == Osm).Select(q => q.Key).ToList();
        await Assert.That(keys.Count).IsEqualTo(keys.Distinct().Count());
        await Assert.That(r.Chart(Osm).Selection.Visible.Length).IsGreaterThan(keys.Count(k => k.Tile.Z == 1) - 1);
    }

    [Test]
    public async Task Tick_UnchangedCameraAndNoTileEvents_DoesNoSelectNoRetainNoRequestNoExport()
    {
        var r = new FrameRig();
        r.Tick();
        r.LoadVisible(Osm);
        r.Tick();
        r.Sink.Clear();
        long selects = r.Frame.SelectCount, retains = r.Frame.RetainCount;
        for (int i = 0; i < 100; i++) r.Tick();
        await Assert.That(r.Sink.Draws.Count).IsEqualTo(0);
        await Assert.That(r.Sink.Exports).IsEqualTo(0);
        await Assert.That(r.Sink.RequestCalls).IsEqualTo(0);
        await Assert.That(r.Sink.Freed.Count + r.Sink.Cancelled.Count).IsEqualTo(0);
        await Assert.That(r.Frame.SelectCount).IsEqualTo(selects);
        await Assert.That(r.Frame.RetainCount).IsEqualTo(retains);
    }

    /// <summary>Counts what crosses, without keeping it.</summary>
    private sealed class CountingSink : IMapFrameSink
    {
        public int Draws, Requests, Frees, Cancels;
        public void SourceAdded(int source, string urlTemplate, TileSourceKind kind) { }
        public void SourceRemoved(int source) { }
        public void SourceSwapped(int old, int next) { }
        public void RequestTiles(ReadOnlySpan<int> requests) => Requests += requests.Length / TileRequest.Stride;
        public void CancelTiles(ReadOnlySpan<int> ids) => Cancels += ids.Length;
        public void FreeTiles(ReadOnlySpan<int> ids) => Frees += ids.Length;
        public void DrawChanged(ChartTiles chart) => Draws++;
    }

    [Test]
    public async Task PanningAndIdleTicks_RequestAndCancelTiles_AndExportTheCameraOncePerPan()
    {
        // Panning back and forth over tile edges: selections, retains,
        // cancels, requests and the host's camera export all run.
        var cam = new MapCamera(1024, 768);
        cam.JumpTo(Projection.ToWorld(54.3233, 10.1394), 12, 0);
        var sink = new CountingSink();
        var frame = new MapFrame(cam, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3), sink, gridPhaseMs: 0);
        var exporter = new CameraExporter(cam);
        int exports = 0;
        frame.AddChart(Osm, new ChartTileSource(1, 18, 0), 1, "osm");
        frame.AddChart(Seamark, new ChartTileSource(1, 18, 0), 1, "seamark");
        void Frame()
        {
            frame.Tick(0);
            if (exporter.TryExport(out _)) exports++;
        }
        for (int i = 0; i < 10; i++)
        {
            cam.PanByScreen(i % 2 == 0 ? 700 : -700, 0);
            Frame();
        }
        exports = 0;
        int requests = sink.Requests, cancels = sink.Cancels;
        const int Pans = 10;
        for (int i = 0; i < Pans; i++)
        {
            // An idle frame, a pan, a moving frame.
            Frame();
            cam.PanByScreen(i % 2 == 0 ? 700 : -700, 0);
            Frame();
        }
        // One export per pan; the idle frame between pans sends nothing.
        await Assert.That(exports).IsEqualTo(Pans);
        await Assert.That(sink.Requests).IsGreaterThan(requests);
        await Assert.That(sink.Cancels).IsGreaterThan(cancels);
    }

    [Test]
    public async Task PanInsideTheCoveredTiles_KeepsTheSelection_NoRetainNoRequest()
    {
        // The viewport's edges sit 0.37 / 0.41 tile into their tiles, so a
        // pixel of pan (1/256 tile) crosses no tile edge: the camera moved
        // (one export per frame) but no tile set changed.
        var r = new FrameRig();
        r.Cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        r.Tick();
        r.LoadVisible(Osm);
        r.Tick();
        r.Sink.Clear();
        long selects = r.Frame.SelectCount, retains = r.Frame.RetainCount;
        var draw = r.Chart(Osm).Selection.Draw.ToArray();
        for (int i = 0; i < 20; i++)
        {
            r.Cam.PanByScreen(i % 2 == 0 ? 1 : -1, i % 3 == 0 ? 1 : 0);
            r.Tick();
        }
        await Assert.That(r.Sink.Draws.Count).IsEqualTo(0);
        await Assert.That(r.Frame.SelectCount).IsEqualTo(selects);
        await Assert.That(r.Frame.RetainCount).IsEqualTo(retains);
        await Assert.That(r.Sink.RequestCalls).IsEqualTo(0);
        await Assert.That(r.Sink.Exports).IsEqualTo(20);
        await Assert.That(r.Chart(Osm).Selection.Draw.ToArray()).IsEquivalentTo(draw, CollectionOrdering.Matching);
        // Crossing a tile edge changes the sets: both charts re-select.
        r.Cam.PanByScreen(0.4 * 256, 0);
        r.Tick();
        await Assert.That(r.Sink.Draws).IsEquivalentTo([Osm, Seamark], CollectionOrdering.Matching);
        await Assert.That(r.Frame.RetainCount).IsEqualTo(retains + 1);
        await Assert.That(r.Sink.RequestCalls).IsEqualTo(1);
    }

    [Test]
    public async Task PanInsideTheCoveredTiles_WithATileEvent_StillRebuildsThatChart()
    {
        var r = new FrameRig();
        r.Cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        r.Tick();
        r.Sink.Clear();
        var tile = r.Visible(Osm);
        r.Load(tile);
        r.Cam.PanByScreen(1, 0);
        r.Tick();
        await Assert.That(r.Sink.Draws).IsEquivalentTo([Osm], CollectionOrdering.Matching);
        await Assert.That(r.Chart(Osm).Selection.Draw.ToArray().Any(t => t.Id == tile.Tile)).IsTrue();
    }

    [Test]
    public async Task CameraBurst_BetweenFrames_CostsOneSelectionAndOneExport()
    {
        var r = new FrameRig();
        r.Tick();
        r.Sink.Clear();
        for (int i = 0; i < 10; i++) r.Cam.PanByScreen(3, 1);
        r.Cam.SetZoom(12.5);
        r.Tick();
        await Assert.That(r.Sink.Draws).IsEquivalentTo([Osm, Seamark], CollectionOrdering.Matching);
        await Assert.That(r.Sink.Exports).IsEqualTo(1);
        await Assert.That(r.Frame.RetainCount).IsEqualTo(2L);
    }

    [Test]
    public async Task TileEvents_ReselectOnlyTheirChart_AndNeverExport()
    {
        var r = new FrameRig();
        r.Tick();
        r.Sink.Clear();
        var tile = r.Visible(Osm);
        r.Load(tile);
        r.Load(r.Visible(Osm, 1));
        r.Tick();
        await Assert.That(r.Sink.Draws).IsEquivalentTo([Osm], CollectionOrdering.Matching);
        await Assert.That(r.Sink.Exports).IsEqualTo(0);
        await Assert.That(r.Chart(Osm).Selection.Draw.ToArray().Select(t => t.Id)).Contains(tile.Tile);

        r.Sink.Clear();
        int failing = r.Sink.IdOf(r.Visible(Seamark));
        r.Frame.OnTileFailed(failing, 404, r.Now);
        r.Frame.OnTileFailed(failing, 404, r.Now); // retired: ignored
        r.Tick();
        await Assert.That(r.Sink.Draws).IsEquivalentTo([Seamark], CollectionOrdering.Matching);
    }

    [Test]
    public async Task RingPrefetchLoading_ReselectsNothing()
    {
        // During a pan the ring prefetches land: they cannot change the
        // draw list, so they must not cost a re-selection.
        var r = new FrameRig();
        var c = r.Cam.Center;
        var parent = new TileKey(Osm, new TileId(11, (int)(c.X * 2048), (int)(c.Y * 2048)));
        r.Cam.SetZoom(11);
        r.Tick();
        r.Load(parent);
        r.Cam.SetZoom(12);
        r.Tick();
        var osm = r.Chart(Osm);
        await Assert.That(osm.Selection.Draw.ToArray().Any(t => t.Id == parent.Tile)).IsTrue();
        // The server fails the visible tiles: the parent stands in, and the
        // rings go out.
        foreach (var (id, key) in r.Sink.Requests.Where(q => q.Key.Tile.Z == 12).ToList()) r.Frame.OnTileFailed(id, 503, r.Now);
        r.Sink.Clear();
        r.Tick();
        await Assert.That(osm.Selection.Draw.ToArray().Any(t => t.Id == parent.Tile)).IsTrue();
        r.Sink.Draws.Clear();
        Drain(r.Sink, r.Frame, r.Now);
        await Assert.That(osm.Selection.Ring.ToArray().All(t => r.Frame.StateOf(new TileKey(Osm, t.Id)) == TileState.Loaded)).IsTrue();
        await Assert.That(r.Sink.Draws.Count).IsEqualTo(0);
    }

    [Test]
    public async Task RingsOrChartChange_ReselectsThatChart()
    {
        var r = new FrameRig();
        r.Tick();
        r.Sink.Clear();
        r.Chart(Seamark).Rings = 2;
        r.Tick();
        await Assert.That(r.Sink.Draws).IsEquivalentTo([Seamark], CollectionOrdering.Matching);
        r.Sink.Clear();
        var osm = r.Chart(Osm);
        osm.Chart = osm.Chart.WithMaxNativeZoom(11);
        r.Tick();
        await Assert.That(r.Sink.Draws).IsEquivalentTo([Osm], CollectionOrdering.Matching);
        await Assert.That(osm.Selection.TileZoom).IsEqualTo(11);
    }

    [Test]
    public async Task SetActiveChart_RetainsOnceWithoutReselecting()
    {
        var r = new FrameRig();
        r.Tick();
        long retains = r.Frame.RetainCount;
        r.Frame.SetActiveChart(Osm);
        r.Frame.SetActiveChart(Osm);
        r.Tick();
        r.Tick();
        await Assert.That(r.Frame.RetainCount).IsEqualTo(retains + 1);
        await Assert.That(r.Frame.SelectCount).IsEqualTo(2L);
    }

    [Test]
    public async Task AddChart_SelectsWithoutAForcedRetain()
    {
        // A new chart retains through its own first selection, once.
        var r = new FrameRig();
        r.Tick();
        long retains = r.Frame.RetainCount;
        r.Frame.AddChart(3, new ChartTileSource(1, 18, 0), 1, "grid");
        r.Tick();
        r.Tick();
        await Assert.That(r.Frame.RetainCount).IsEqualTo(retains + 1);
        await Assert.That(() => r.Frame.AddChart(Osm, new ChartTileSource(1, 18, 0), 0, "x")).Throws<ArgumentException>();
    }

    [Test]
    public async Task Eviction_FreesTheIdTheTextureWasLoadedUnder_AndRetiresIt()
    {
        // A budget of 120 tiles: one view of two charts fits (retained),
        // the next view's loads evict the first view's textures, each under
        // the id it was loaded with.
        var r = new FrameRig(cacheTiles: 120);
        r.Tick();
        r.LoadAll();
        var first = r.Sink.Requests.ToList();
        await Assert.That(r.Sink.Freed.Count).IsEqualTo(0);
        r.Cam.PanByScreen(20_000, 0);
        r.Tick();
        r.Sink.Freed.Clear();
        foreach (var q in r.Sink.Requests.Skip(first.Count).ToList()) r.Frame.OnTileLoaded(q.Id, 256, 256, r.Now);
        var firstIds = first.Select(q => q.Id).ToHashSet();
        await Assert.That(r.Sink.Freed.Count).IsGreaterThan(0);
        await Assert.That(r.Sink.Freed.All(firstIds.Contains)).IsTrue();
        await Assert.That(r.Frame.TextureBytes).IsLessThanOrEqualTo(120 * TileBudget.StandardTileBytes);
    }

    [Test]
    public async Task StaleLoadedReply_IsFreedAtOnce_DuplicateIsIgnored()
    {
        var r = new FrameRig();
        r.Tick();
        r.Sink.Clear();
        r.Frame.OnTileLoaded(987_654, 256, 256, r.Now);
        await Assert.That(r.Sink.Freed).IsEquivalentTo([987_654], CollectionOrdering.Matching);
        var key = r.Visible(Osm);
        r.Load(key);
        r.Sink.Clear();
        r.Load(key); // a second reply for a resident texture
        await Assert.That(r.Sink.Freed.Count).IsEqualTo(0);
        await Assert.That(r.Frame.ResidentTiles).IsEqualTo(1);
        r.Frame.OnTileFailed(987_654, 404, r.Now); // unknown failure: nothing to do
    }

    [Test]
    public async Task PanningAway_CancelsTheRequestsNoLongerRetained_AndTheirRepliesAreStale()
    {
        var r = new FrameRig();
        r.Tick();
        var before = r.Sink.Requests.ToList();
        r.Sink.Clear();
        r.Cam.PanByScreen(20_000, 0);
        r.Tick();
        await Assert.That(r.Sink.Cancelled.Order().ToList()).IsEquivalentTo(before.Select(q => q.Id).Order().ToList(), CollectionOrdering.Matching);
        await Assert.That(r.Frame.InFlightTiles).IsEqualTo(r.Sink.Requests.Count);
        r.Sink.Freed.Clear();
        r.Frame.OnTileLoaded(before[0].Id, 256, 256, r.Now);
        await Assert.That(r.Sink.Freed).IsEquivalentTo([before[0].Id], CollectionOrdering.Matching);
        await Assert.That(r.Frame.StateOf(before[0].Key)).IsEqualTo(TileState.Pending);
    }

    [Test]
    public async Task TileZoomChange_CancelsTheOldZoomsRequests_KeepsWhatIsStillRetained()
    {
        var r = new FrameRig();
        r.Tick();
        var z12 = r.Sink.Requests.ToList();
        r.Sink.Clear();
        r.Cam.SetZoom(13);
        r.Tick();
        // Nothing at z12 was loaded, so nothing of it stands in: all cancelled.
        await Assert.That(r.Sink.Cancelled.Count).IsEqualTo(z12.Count);
        await Assert.That(r.Sink.Requests.All(q => q.Key.Tile.Z == 13)).IsTrue();
        // A small pan keeps most z13 requests: only those that left go.
        var z13 = r.Sink.Requests.Select(q => q.Id).ToHashSet();
        r.Sink.Clear();
        r.Cam.PanByScreen(2 * 256, 0);
        r.Tick();
        await Assert.That(r.Sink.Cancelled.Count).IsGreaterThan(0);
        await Assert.That(r.Sink.Cancelled.Count).IsLessThan(z13.Count / 2);
        await Assert.That(r.Sink.Cancelled.All(z13.Contains)).IsTrue();
    }

    [Test]
    public async Task RemoveChart_FreesItsTextures_CancelsItsRequests_AndRemovesTheSource()
    {
        var r = new FrameRig();
        r.Tick();
        r.LoadVisible(Osm);
        r.LoadVisible(Seamark);
        int resident = r.Chart(Seamark).Selection.Visible.Length;
        // Ring tiles of both in flight: the second portion.
        r.Sink.Clear();
        r.Tick();
        foreach (var (_, key) in r.Sink.Requests.ToList()) r.Load(key);
        r.Sink.Clear();
        r.Tick();
        var ringInFlight = r.Sink.Requests.Where(q => q.Key.Source == Seamark).Select(q => q.Id).ToList();
        int otherInFlight = r.Sink.Requests.Count - ringInFlight.Count;
        await Assert.That(ringInFlight.Count).IsGreaterThan(0);
        await Assert.That(otherInFlight).IsGreaterThan(0);
        r.Sink.Clear();
        r.Frame.SetActiveChart(Osm);
        r.Tick();
        r.Sink.Clear();
        long retains = r.Frame.RetainCount;
        await Assert.That(r.Frame.RemoveChart(Seamark)).IsTrue();
        await Assert.That(r.Frame.RemoveChart(Seamark)).IsFalse();
        await Assert.That(r.Frame.InFlightTiles).IsEqualTo(otherInFlight);
        await Assert.That(r.Frame.ActiveSource).IsEqualTo(Osm);
        await Assert.That(r.Sink.Freed.Count).IsEqualTo(resident);
        await Assert.That(r.Sink.Cancelled).IsEquivalentTo(ringInFlight);
        await Assert.That(r.Sink.SourcesRemoved).IsEquivalentTo([Seamark], CollectionOrdering.Matching);
        r.Tick();
        await Assert.That(r.Sink.Draws.Count).IsEqualTo(0);
        await Assert.That(r.Frame.RetainCount).IsEqualTo(retains + 1);
        // A late upload of the removed chart is freed straight away.
        r.Sink.Freed.Clear();
        int late = r.Sink.Cancelled[0];
        r.Frame.OnTileLoaded(late, 256, 256, r.Now);
        await Assert.That(r.Sink.Freed).IsEquivalentTo([late], CollectionOrdering.Matching);
        await Assert.That(r.Frame.InFlightTiles).IsEqualTo(otherInFlight);
    }

    [Test]
    public async Task FrameClock_NeverRunsBackwards()
    {
        // A reply stamped earlier than the last frame (JS queued it) does
        // not move the clock back, so its backoff starts no earlier than now.
        var r = new FrameRig();
        r.Now = 10_000;
        r.Tick();
        var key = r.Visible(Osm);
        r.Frame.OnTileFailed(r.Sink.IdOf(key), 0, 3000);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(10_016 + TileRetryPolicy.RetryBaseMs);
        r.Sink.Clear();
        r.Frame.Tick(4000); // a stale frame time changes nothing either
        r.Now = 10_500;
        r.Tick();
        await Assert.That(r.Sink.WasRequested(key)).IsFalse();
        r.Now = 11_016 - 16;
        r.Tick();
        await Assert.That(r.Sink.WasRequested(key)).IsTrue();
        // A reply later than the last frame moves it on.
        r.Frame.OnTileLoaded(r.Sink.IdOf(r.Visible(Osm, 1)), 256, 256, 20_000);
        r.Frame.OnTileFailed(r.Sink.IdOf(r.Visible(Osm, 2)), 0, 3000);
        r.Frame.OnTileLoaded(r.Sink.IdOf(key), 256, 256, 3000);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(20_000 + TileRetryPolicy.RetryBaseMs);
    }

    [Test]
    public async Task FrameClock_AFilesArrivalMovesItOn()
    {
        var r = new FrameRig();
        r.Tick();
        r.Frame.OnTileArrived(r.Sink.IdOf(r.Visible(Osm)), out _, 20_000);
        r.Frame.OnTileFailed(r.Sink.IdOf(r.Visible(Osm, 1)), 0, 3000);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(20_000 + TileRetryPolicy.RetryBaseMs);
    }

    [Test]
    public async Task Rings_GoOnceTheViewHasSettled_WithNothingElseToDo()
    {
        var r = new FrameRig();
        // A gesture, which the rings wait out.
        r.Frame.Tick(r.Now, cameraBusy: true);
        r.LoadVisible(Osm);
        r.LoadVisible(Seamark);
        r.Tick();
        int visible = r.Sink.Requests.Count;

        r.Now += MapFrame.RingSettleMs;
        r.Tick();

        await Assert.That(r.Sink.Requests.Count).IsGreaterThan(visible);
    }

    [Test]
    public async Task Frees_And_Cancels_Name_Each_Request_Once()
    {
        // The lists handed to JS are reused: nothing of one call may stay for
        // the next. A request is freed or cancelled once, as its id is retired.
        var r = new FrameRig();
        r.Cam.SetViewport(2048, 1536, 1);
        r.Tick();
        r.Frame.OnTileLoaded(999_999, 256, 256, r.Now);
        r.Cam.PanByScreen(20_000, 0);
        r.Tick();
        var sent = r.Sink.Requests.Where(q => r.Frame.TryGetRequested(q.Id, out _)).ToList();
        for (int i = 0; i < OriginLinks.OfflineAfterFailures; i++) r.Frame.OnTileFailed(sent[i].Id, 0, r.Now);
        r.Frame.OnNetworkOnline(r.Now);
        r.Tick();
        var again = r.Sink.Requests.Where(q => r.Frame.TryGetRequested(q.Id, out _)).ToList();
        r.Frame.OnTileLoaded(again[0].Id, 256, 256, r.Now);
        r.Frame.OnTileLoaded(888_888, 256, 256, r.Now);
        r.Frame.RemoveChart(Seamark);

        await Assert.That(r.Sink.Cancelled.Count).IsGreaterThan(MapFrame.FetchesPerOrigin);
        await Assert.That(r.Sink.Cancelled.Distinct().Count()).IsEqualTo(r.Sink.Cancelled.Count);
        await Assert.That(r.Sink.Freed.Distinct().Count()).IsEqualTo(r.Sink.Freed.Count);
    }

    [Test]
    public async Task Requests_EquallyFarFromTheCentre_GoByRowThenColumn()
    {
        // The camera on a tile corner.
        var r = new FrameRig();
        r.Cam.JumpTo(new WorldPoint(2000.0 / 4096, 1500.0 / 4096), 12, 0);
        r.Tick();
        await Assert.That(r.Sink.Requests.Take(4).Select(q => (q.Key.Tile.X, q.Key.Tile.Y)))
            .IsEquivalentTo([(1999, 1499), (2000, 1499), (1999, 1500), (2000, 1500)], CollectionOrdering.Matching);
    }

    [Test]
    public async Task WorldRebase_SameTilesInAnotherWorldCopy_IsAChange()
    {
        // Settle moves the centre back by whole worlds: the same tile ids
        // now sit at other unwrapped X, so every draw list moves.
        var r = new FrameRig();
        r.Cam.JumpTo(new WorldPoint(3 + (2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        r.Tick();
        var before = r.Chart(Osm).Selection.Visible.ToArray();
        r.Cam.Settle();
        r.Sink.Clear();
        r.Tick();
        var after = r.Chart(Osm).Selection.Visible.ToArray();
        await Assert.That(after.Select(t => t.Id)).IsEquivalentTo(before.Select(t => t.Id), CollectionOrdering.Matching);
        await Assert.That(after[0].UnwrappedX).IsNotEqualTo(before[0].UnwrappedX);
        await Assert.That(r.Sink.Draws).IsEquivalentTo([Osm, Seamark], CollectionOrdering.Matching);
    }

    [Test]
    public async Task TileSelection_Compare_SeesAChangeInVisibleOnlyRingOnlyOrZoomOnly()
    {
        var cam = new MapCamera(800, 600);
        cam.JumpTo(new WorldPoint(0.5, 0.5), 10, 0);
        var sel = TilePyramid.Select(cam, new ChartTileSource(1, 18, 0), 1, _ => TileState.Pending, new TileSelection());
        void Next(Action<List<PlacedTile>, List<PlacedTile>>? change = null)
        {
            sel.NextVisible.Clear();
            sel.NextVisible.AddRange(sel.Visible.ToArray());
            sel.NextRing.Clear();
            sel.NextRing.AddRange(sel.Ring.ToArray());
            change?.Invoke(sel.NextVisible, sel.NextRing);
        }
        Next();
        await Assert.That(sel.NextEqualsCurrent(10)).IsTrue();
        await Assert.That(sel.NextEqualsCurrent(11)).IsFalse();
        Next((v, _) => v[0] = v[0] with { UnwrappedX = v[0].UnwrappedX + 1024 });
        await Assert.That(sel.NextEqualsCurrent(10)).IsFalse();
        Next((_, g) => g[^1] = g[^1] with { UnwrappedX = g[^1].UnwrappedX + 1024 });
        await Assert.That(sel.NextEqualsCurrent(10)).IsFalse();
        Next((v, _) => v.RemoveAt(v.Count - 1));
        await Assert.That(sel.NextEqualsCurrent(10)).IsFalse();
        Next((_, g) => g.RemoveAt(0));
        await Assert.That(sel.NextEqualsCurrent(10)).IsFalse();
    }

    [Test]
    public async Task ACallbackCallingBackIntoTheFrame_Throws()
    {
        var r = new FrameRig();
        MapFrame frame = r.Frame;
        r.Tick();
        var key = r.Visible(Osm);
        int id = r.Sink.IdOf(key);
        Action[] entries =
        [
            () => frame.Tick(r.Now),
            () => frame.OnTileLoaded(id, 256, 256, r.Now),
            () => frame.OnTileArrived(id, out _, r.Now),
            () => frame.OnTileFailed(id, 404, r.Now),
            () => frame.OnNetworkOnline(r.Now),
            () => frame.AddChart(100, new ChartTileSource(1, 18, 0), 0, "other"),
            () => frame.RemoveChart(Osm),
            () => frame.ReplaceSource(Osm, OsmV3, "v3", r.Now),
            () => frame.CancelReplacement(Osm),
            () => frame.SetActiveChart(Osm),
            () => frame.Restore(key, 1000, out _),
            () => frame.Invalidate(),
        ];
        var accepted = new List<int>();
        int refused = 0;
        r.Sink.During = () =>
        {
            for (int i = 0; i < entries.Length; i++)
            {
                try
                {
                    entries[i]();
                    accepted.Add(i);
                }
                catch (InvalidOperationException) { refused++; }
            }
        };
        // After a restore, so that Restore is refused for the callback alone.
        frame.Invalidate();
        frame.AddChart(OsmV2, new ChartTileSource(1, 18, 0), 0, "v2");
        await Assert.That(accepted).IsEmpty();
        await Assert.That(refused).IsEqualTo(entries.Length);
        // Reading during a callback is fine, and the guard resets.
        r.Sink.During = () => frame.StateOf(new TileKey(Osm, new TileId(12, 0, 0)));
        frame.Invalidate();
        await Assert.That(() => r.Tick()).ThrowsNothing();
    }

    [Test]
    public async Task Invalidate_RedoesEverything_AndPreLossRepliesAreStale()
    {
        var r = new FrameRig();
        r.Tick();
        var osmKey = r.Visible(Osm);
        int preLoss = r.Sink.IdOf(osmKey);
        r.LoadVisible(Osm);
        var failed = r.Visible(Seamark);
        r.Frame.OnTileFailed(r.Sink.IdOf(failed), 404, r.Now);
        r.Tick();
        r.Sink.Clear();
        r.Restore();
        await Assert.That(r.Frame.ResidentTiles).IsEqualTo(0);
        await Assert.That(r.Frame.InFlightTiles).IsEqualTo(0);
        await Assert.That(r.Frame.StateOf(failed)).IsEqualTo(TileState.Pending);
        r.Tick();
        await Assert.That(r.Sink.Draws).IsEquivalentTo([Osm, Seamark], CollectionOrdering.Matching);
        await Assert.That(r.Sink.Exports).IsEqualTo(1);
        await Assert.That(r.Sink.WasRequested(osmKey)).IsTrue();
        await Assert.That(r.Sink.IdOf(osmKey)).IsNotEqualTo(preLoss);
        r.Sink.Freed.Clear();
        r.Frame.OnTileLoaded(preLoss, 256, 256, r.Now);
        await Assert.That(r.Sink.Freed).IsEquivalentTo([preLoss], CollectionOrdering.Matching);
    }

    [Test]
    public async Task ChartTiles_Update_SkipsUntilAnInputChanges()
    {
        var cam = new MapCamera(800, 600);
        cam.JumpTo(new WorldPoint(0.5, 0.5), 10, 0);
        var chart = new ChartTiles(Osm, new ChartTileSource(1, 18, 0), 0);
        int reads = 0;
        Func<TileId, TileState> stateOf = _ => { reads++; return TileState.Pending; };
        await Assert.That(chart.ComputedForVersion).IsEqualTo(-1L);
        await Assert.That(chart.Update(cam, stateOf)).IsTrue();
        int afterFirst = reads;
        await Assert.That(chart.Update(cam, stateOf)).IsFalse();
        await Assert.That(reads).IsEqualTo(afterFirst);
        chart.MarkTileChanged(chart.Selection.Visible[0].Id);
        await Assert.That(chart.Update(cam, stateOf)).IsTrue();
        await Assert.That(chart.ComputedForTileGeneration).IsEqualTo(chart.TileGeneration);
        chart.Invalidate();
        await Assert.That(chart.Update(cam, stateOf)).IsTrue();
        await Assert.That(() => chart.Rings = -1).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task TileSelection_DependsOn_ExactlyWhatTheDrawListReads()
    {
        var cam = new MapCamera(800, 600);
        cam.JumpTo(new WorldPoint(0.5, 0.5), 10, 0);
        var sel = TilePyramid.Select(cam, new ChartTileSource(1, 18, 0), 1, _ => TileState.Pending, new TileSelection());
        var visible = sel.Visible[0].Id;
        var ring = sel.Ring[0].Id;
        await Assert.That(sel.IsVisible(visible)).IsTrue();
        await Assert.That(sel.IsVisible(ring)).IsFalse();
        await Assert.That(sel.DependsOn(visible)).IsTrue();
        await Assert.That(sel.DependsOn(ring)).IsFalse();
        // Children of a visible tile stand in; children of a ring tile do not.
        await Assert.That(sel.DependsOn(new TileId(11, visible.X * 2 + 1, visible.Y * 2))).IsTrue();
        await Assert.That(sel.DependsOn(new TileId(11, ring.X * 2, ring.Y * 2))).IsFalse();
        // Ancestors within the fallback depth stand in; deeper ones and
        // grandchildren never do.
        await Assert.That(sel.DependsOn(new TileId(10 - TilePyramid.MaxFallbackLevels,
            visible.X >> TilePyramid.MaxFallbackLevels, visible.Y >> TilePyramid.MaxFallbackLevels))).IsTrue();
        await Assert.That(sel.DependsOn(new TileId(10 - TilePyramid.MaxFallbackLevels - 1,
            visible.X >> (TilePyramid.MaxFallbackLevels + 1), visible.Y >> (TilePyramid.MaxFallbackLevels + 1)))).IsFalse();
        await Assert.That(sel.DependsOn(new TileId(12, visible.X * 4, visible.Y * 4))).IsFalse();
        await Assert.That(sel.DependsOn(new TileId(9, 0, 0))).IsFalse();
        // Beside a visible tile's ancestor, in its column or its row.
        await Assert.That(sel.DependsOn(new TileId(9, visible.X >> 1, (visible.Y >> 1) + 20))).IsFalse();
        await Assert.That(sel.DependsOn(new TileId(9, (visible.X >> 1) + 20, visible.Y >> 1))).IsFalse();
        await Assert.That(sel.IsWanted(new TileId(0, 0, 0))).IsFalse();
        // A hidden chart depends on nothing.
        cam.SetViewport(0, 0, 1);
        TilePyramid.Select(cam, new ChartTileSource(1, 18, 0), 1, _ => TileState.Pending, sel);
        await Assert.That(sel.DependsOn(visible)).IsFalse();
    }
}
