using OnaPlotter.Engine;
using OnaPlotter.Engine.Tiles;
using TUnit.Assertions.Enums;
using static OnaPlotter.Tests.Engine.MapFrameFixture;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="MapFrame"/>'s link state per origin through the facade:
/// going offline after five status 0 failures, the probe and its grid,
/// demands, lost probes, and one origin's outage leaving the
/// others alone. <see cref="MapFrameProbeTests"/> covers what makes a demand.
/// </summary>
public class MapFrameLinkTests
{
    [Test]
    public async Task Offline_FiveZeroFailuresInARow_OneProbeOnTheGrid_BackingOffToFourMinutes()
    {
        // The link is down: every visible tile of both charts failed
        // with status 0. Instead of each retrying every 30 s, one
        // probe goes out at 30 s, then 60, 120, 240, 240 ... on the grid.
        var (r, _) = Offline(100);
        await Assert.That(r.Frame.IsOffline(Osm)).IsTrue();
        var dues = new List<double>();
        double now = 100;
        for (int probe = 0; probe < 7; probe++)
        {
            double due = r.Frame.NextWakeMs!.Value;
            dues.Add(due);
            // Nothing before the probe's time.
            r.Frame.Tick(due - 1);
            if (r.Sink.Requests.Count != 0) throw new InvalidOperationException($"probe {probe}: {r.Sink.Requests.Count} requests before {due}");
            r.Frame.Tick(due);
            if (r.Sink.Requests.Count != 1) throw new InvalidOperationException($"probe {probe}: {r.Sink.Requests.Count} requests at {due}");
            // The probe in flight: nothing to wake for.
            if (r.Frame.NextWakeMs is not null) throw new InvalidOperationException($"probe {probe}: a wake while it is in flight");
            now = due + 200;
            r.Frame.OnTileFailed(r.Sink.Requests[0].Id, 0, now);
            r.Sink.Clear();
        }
        await Assert.That(dues).IsEquivalentTo([30_000.0, 60_000, 120_000, 240_000, 480_000, 720_000, 960_000], CollectionOrdering.Matching);
        await Assert.That(r.Frame.IsOffline(Osm)).IsTrue();
    }

    [Test]
    public async Task Offline_ALoadOrAnHttpAnswerInBetween_ResetsTheCount()
    {
        var r = new FrameRig();
        r.Tick();
        var ids = r.Sink.Requests.Select(q => q.Id).ToList();
        for (int i = 0; i < OriginLinks.OfflineAfterFailures - 1; i++) r.Frame.OnTileFailed(ids[i], 0, 100);
        r.Frame.OnTileFailed(ids[4], 503, 100);
        for (int i = 0; i < OriginLinks.OfflineAfterFailures - 1; i++) r.Frame.OnTileFailed(ids[5 + i], 0, 100);
        r.Frame.OnTileLoaded(ids[9], 256, 256, 100);
        for (int i = 0; i < OriginLinks.OfflineAfterFailures - 1; i++) r.Frame.OnTileFailed(ids[10 + i], 0, 100);
        await Assert.That(r.Frame.IsOffline(Osm)).IsFalse();
        r.Frame.OnTileFailed(ids[14], 0, 100);
        await Assert.That(r.Frame.IsOffline(Osm)).IsTrue();
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(404)]
    [Arguments(503)]
    public async Task Offline_TheProbeAnswering_EndsIt_AndTheWaitsGoOutAtOnce(int answer)
    {
        // A load, or any HTTP answer, proves the link: every wait that came
        // due goes out on the next tick; a status 0 keeps it down.
        var (r, waiting) = Offline(100);
        r.Frame.Tick(30_000);
        var probe = r.Sink.Requests.Single();
        r.Sink.Clear();
        if (answer == -1) r.Frame.OnTileLoaded(probe.Id, 256, 256, 30_100);
        else r.Frame.OnTileFailed(probe.Id, answer, 30_100);
        await Assert.That(r.Frame.IsOffline(Osm)).IsEqualTo(answer == 0);
        r.Frame.Tick(30_116);
        if (answer == 0)
        {
            await Assert.That(r.Sink.Requests.Count).IsEqualTo(0);
            return;
        }
        waiting.Remove(probe.Key);
        await Assert.That(r.Sink.Requests.Take(waiting.Count).Select(q => q.Key)).IsEquivalentTo(waiting);
    }

    [Test]
    public async Task Offline_TilesComingIntoView_AreHeld_TheProbeIsTheNearestNewTile()
    {
        // Panning while the origin is offline: nothing of it goes out, the
        // new tiles neither. The probe is the nearest of the tiles the pan
        // brought (a demand probe), not an old wait nearer the centre; once
        // it loads, everything held goes out.
        var (r, waiting) = Offline(100);
        r.Cam.PanByScreen(256, 0);
        r.Frame.Tick(1000);
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(0);
        var visible = r.Chart(Osm).Selection.Visible.ToArray();
        var fresh = visible.Where(t => !waiting.Contains(new TileKey(Osm, t.Id))).ToArray();
        await Assert.That(fresh.Length).IsGreaterThan(0);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(30_000.0);
        r.Frame.Tick(30_000);
        var probe = r.Sink.Requests.Single();
        double dim = 4096, cx = r.Cam.Center.X * dim, cy = r.Cam.Center.Y * dim;
        double Distance(PlacedTile t) => Math.Pow(t.UnwrappedX + 0.5 - cx, 2) + Math.Pow(t.Id.Y + 0.5 - cy, 2);
        await Assert.That(probe.Key.Source).IsEqualTo(Osm);
        await Assert.That(fresh.Any(t => t.Id == probe.Key.Tile)).IsTrue();
        await Assert.That(Distance(fresh.Single(t => t.Id == probe.Key.Tile))).IsEqualTo(fresh.Min(Distance));
        await Assert.That(fresh.Min(Distance)).IsGreaterThan(visible.Min(Distance));
        r.Sink.Clear();
        r.Frame.OnTileLoaded(probe.Id, 256, 256, 30_100);
        r.Frame.Tick(30_116);
        await Assert.That(fresh.Where(t => t.Id != probe.Key.Tile).All(t => r.Sink.WasRequested(new TileKey(Osm, t.Id)))).IsTrue();
        await Assert.That(visible.Where(t => t.Id != probe.Key.Tile).All(t => r.Sink.WasRequested(new TileKey(Osm, t.Id)))).IsTrue();
    }

    [Test]
    public async Task Offline_ACancelledProbe_IsFollowedByAnotherAtTheNext30sPoint()
    {
        // The probe's chart is removed: its request is cancelled, and the
        // next probe, with a tile of the other chart, comes at the next
        // 30 s point, not at once.
        var (r, _) = Offline(100);
        r.Frame.Tick(30_000);
        var probe = r.Sink.Requests.Single();
        r.Sink.Clear();
        r.Frame.RemoveChart(probe.Key.Source);
        await Assert.That(r.Sink.Cancelled).Contains(probe.Id);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(60_000.0);
        r.Frame.Tick(30_016);
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(0);
        r.Frame.Tick(60_000);
        var again = r.Sink.Requests.Single();
        await Assert.That(again.Key.Source).IsNotEqualTo(probe.Key.Source);
        await Assert.That(r.Frame.NextWakeMs).IsNull();
    }

    [Test]
    public async Task Origins_TheLocalServerAnswering_KeepsTheInternetOneOffline_NoExtraWeatherRequests()
    {
        // At sea with the internet down: every pan loads local chart tiles,
        // which says nothing about the weather server. It stays offline and
        // costs one probe per probe interval, pans or no pans.
        var (cam, sink, frame) = TwoOrigins();
        Answer(sink, frame, 100);
        await Assert.That(frame.IsOffline(Seamark)).IsTrue();
        await Assert.That(frame.IsOffline(Osm)).IsFalse();
        int chartLoads = 0;
        for (int pan = 0; pan < 4; pan++)
        {
            cam.PanByScreen(600, 0);
            double at = 1000 + 5000 * pan;
            frame.Tick(at);
            chartLoads += sink.Requests.Count(q => q.Key.Source == Osm);
            if (sink.Requests.Any(q => q.Key.Source == Seamark))
                throw new InvalidOperationException($"pan {pan}: weather requested while its origin is offline");
            // The chart's rings follow its visible tiles.
            Drain(sink, frame, at + 50);
            if (sink.Requests.Any(q => q.Key.Source == Seamark))
                throw new InvalidOperationException($"pan {pan}: weather requested with the chart's rings");
            sink.Requests.Clear();
            frame.Tick(at + 116);
            if (sink.Requests.Count != 0) throw new InvalidOperationException($"pan {pan}: {sink.Requests.Count} requests after the chart loads");
        }
        await Assert.That(chartLoads).IsGreaterThan(0);
        await Assert.That(frame.IsOffline(Seamark)).IsTrue();
        // The weather's probe, on the grid.
        await Assert.That(frame.NextWakeMs).IsEqualTo(30_000.0);
        frame.Tick(30_000);
        var probe = sink.Requests.Single();
        await Assert.That(probe.Key.Source).IsEqualTo(Seamark);
    }

    [Test]
    public async Task Origins_BothDown_OneProbeEach_InOneWake()
    {
        var (_, sink, frame) = TwoOrigins();
        Answer(sink, frame, 100, localDown: true);
        await Assert.That(frame.IsOffline(Osm)).IsTrue();
        await Assert.That(frame.IsOffline(Seamark)).IsTrue();
        await Assert.That(frame.NextWakeMs).IsEqualTo(30_000.0);
        sink.Clear();
        frame.Tick(30_000);
        await Assert.That(sink.Requests.Select(q => q.Key.Source).Order()).IsEquivalentTo([Osm, Seamark], CollectionOrdering.Matching);
        await Assert.That(sink.RequestCalls).IsEqualTo(1);
        // Both probes in flight: nothing to wake for.
        await Assert.That(frame.NextWakeMs).IsNull();
        // The browser's online event ends both.
        frame.OnNetworkOnline(30_050);
        await Assert.That(frame.IsOffline(Osm)).IsFalse();
        await Assert.That(frame.IsOffline(Seamark)).IsFalse();
    }

    [Test]
    public async Task Offline_TheProbe_MayBeAWaitNotYetDue()
    {
        // The only pending weather tile is a no-data refresh due at 120 s;
        // the link drops at 61 s. The probe at 90 s is that tile: a probe
        // asks about the link, not about the tile's own schedule.
        var (cam, sink, frame, chart) = Layer(SwapPolicy.Freshness);
        frame.Tick(16);
        var a = new TileKey(Osm, chart.Selection.Visible[0].Id);
        foreach (var (id, key) in sink.Requests.ToList())
        {
            if (key == a) frame.OnTileFailed(id, 404, 100);
            else frame.OnTileLoaded(id, 256, 256, 100);
        }
        sink.Requests.Clear();
        frame.Tick(116);
        Drain(sink, frame, 200);
        frame.Tick(30_000);
        frame.OnTileFailed(sink.IdOf(a), 404, 30_100);
        frame.Tick(60_000);
        frame.OnTileFailed(sink.IdOf(a), 404, 60_100);       // due 120 000
        sink.Clear();
        // A pan brings in new ring tiles; they fail with status 0.
        cam.PanByScreen(256, 0);
        frame.Tick(61_000);
        await Assert.That(sink.Requests.Count).IsGreaterThanOrEqualTo(OriginLinks.OfflineAfterFailures);
        foreach (var (id, _) in sink.Requests.ToList()) frame.OnTileFailed(id, 0, 61_100);
        await Assert.That(frame.IsOffline(Osm)).IsTrue();
        // Panned back: those leave the retained set and are forgotten.
        cam.PanByScreen(-256, 0);
        frame.Tick(62_000);
        sink.Clear();
        await Assert.That(frame.NextWakeMs).IsEqualTo(90_000.0);
        frame.Tick(90_000);
        await Assert.That(sink.Requests.Select(q => q.Key)).IsEquivalentTo([a], CollectionOrdering.Matching);
    }

    // Fails the one probe in flight (status 0) at `at` and returns its time.
    private static void FailProbe(FrameRig r, double due, double at)
    {
        r.Sink.Clear();
        r.Frame.Tick(due);
        var probe = r.Sink.Requests.Single();
        r.Frame.OnTileFailed(probe.Id, 0, at);
        r.Sink.Clear();
    }

    [Test]
    public async Task Offline_InternetBackWithoutAnOnlineEvent_ANewAreaLoadsWithin30s()
    {
        // The router regains the internet; the iPad's wifi never dropped,
        // so no online event. The probes had backed off to 240 s, but a
        // pan brings new tiles: the next probe is one of them at the next
        // 30 s point, it loads, and the whole new area follows.
        var (r, _) = Offline(100);
        FailProbe(r, 30_000, 30_100);
        FailProbe(r, 60_000, 60_100);
        FailProbe(r, 120_000, 120_100);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(240_000.0);
        // Back at 125 s; the helmsman pans at 130 s.
        r.Cam.PanByScreen(20_000, 0);
        r.Frame.Tick(130_000);
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(0);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(150_000.0);
        r.Frame.Tick(150_000);
        var probe = r.Sink.Requests.Single();
        r.Sink.Clear();
        r.Frame.OnTileLoaded(probe.Id, 256, 256, 150_100);
        r.Frame.Tick(150_116);
        foreach (var (id, _) in r.Sink.Requests.ToList()) r.Frame.OnTileLoaded(id, 256, 256, 150_300);
        foreach (var chart in r.Frame.Charts)
            foreach (var t in chart.Selection.Visible)
                if (r.Frame.StateOf(new TileKey(chart.Source, t.Id)) != TileState.Loaded)
                    throw new InvalidOperationException($"tile {t.Id} of {chart.Source} not loaded 20 s after the pan");
        await Assert.That(r.Frame.IsOffline(Osm)).IsFalse();
    }

    [Test]
    public async Task Offline_ADemandWhileTheProbeIsInFlight_IsNotBackedOff()
    {
        // Probes at 240 s; one is in flight when a pan brings new tiles.
        // It fails: the next probe is at the next 30 s point, not 480 s.
        var (r, _) = Offline(100);
        FailProbe(r, 30_000, 30_100);
        FailProbe(r, 60_000, 60_100);
        FailProbe(r, 120_000, 120_100);
        r.Frame.Tick(240_000);
        var probe = r.Sink.Requests.Single();
        r.Cam.PanByScreen(3 * 256, 0);
        r.Frame.Tick(240_500);
        r.Frame.OnTileFailed(probe.Id, 0, 241_000);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(270_000.0);
    }

    [Test]
    public async Task GoingOffline_CancelsTheQueuedRequests_SoTheProbeGoesAlone_AndNothingIsLost()
    {
        var r = new FrameRig();
        r.Cam.SetViewport(2048, 1536, 1);
        r.Tick();
        var sent = r.Sink.Requests.ToList();
        r.Sink.Clear();
        for (int i = 0; i < 5; i++) r.Frame.OnTileFailed(sent[i].Id, 0, 100);
        await Assert.That(r.Frame.IsOffline(Osm)).IsTrue();
        // What JS fetches now stays, the queue behind it goes.
        var fetching = sent.Skip(5).Take(MapFrame.FetchesPerOrigin).ToList();
        var queued = sent.Skip(5 + MapFrame.FetchesPerOrigin).ToList();
        await Assert.That(queued.Count).IsGreaterThan(0);
        await Assert.That(r.Sink.Cancelled).IsEquivalentTo(queued.Select(q => q.Id));
        r.Frame.Tick(116);
        foreach (var (id, _) in fetching) r.Frame.OnTileFailed(id, 0, 15_100);
        r.Frame.Tick(15_116);
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(0);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(30_000.0);
        // The cancelled tiles are no new demand: the probes back off.
        FailProbe(r, 30_000, 30_100);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(60_000.0);
        FailProbe(r, 60_000, 60_100);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(120_000.0);

        r.Sink.Clear();
        r.Frame.Tick(120_000);
        var probe = r.Sink.Requests.Single();
        r.Frame.OnTileLoaded(probe.Id, 256, 256, 120_100);
        r.Frame.Tick(120_116);
        await Assert.That(r.Sink.Requests.Select(q => q.Key)).IsEquivalentTo(sent.Select(q => q.Key));
    }

    [Test]
    public async Task Offline_ContinuousPanning_AtMostOneProbePer30s()
    {
        // Five minutes of panning, offline, with fetches that hang until
        // the 15 s timeout: probes are cancelled as their tile leaves, and
        // each pan brings new tiles. Still at most one probe per 30 s grid
        // interval, and one in each (the new area keeps being asked for).
        var (r, _) = Offline(100);
        var open = new List<(int Id, double SentAt)>();
        var probeCells = new List<long>();
        for (double now = 1000; now <= 300_000; now += 1000)
        {
            foreach (var (id, sentAt) in open.Where(o => o.SentAt + MapFrame.FetchTimeoutMs <= now).ToList())
            {
                open.RemoveAll(o => o.Id == id);
                r.Frame.OnTileFailed(id, 0, now);
            }
            r.Cam.PanByScreen(200, 0);
            r.Frame.Tick(now);
            foreach (var cancelled in r.Sink.Cancelled) open.RemoveAll(o => o.Id == cancelled);
            foreach (var (id, _) in r.Sink.Requests)
            {
                open.Add((id, now));
                probeCells.Add((long)Math.Floor(now / TileRetryPolicy.RetryMaxMs));
            }
            r.Sink.Clear();
        }
        await Assert.That(probeCells.Distinct().Count()).IsEqualTo(probeCells.Count);
        await Assert.That(probeCells.Count).IsGreaterThanOrEqualTo(9);
        await Assert.That(r.Frame.IsOffline(Osm)).IsTrue();
    }

    [Test]
    public async Task Offline_AViewOfHeldTilesOnly_StillWakesForItsProbe()
    {
        // Panned to a new area while offline: the old waits are forgotten,
        // the new tiles never failed (no retry entry), and they hold. The
        // probe still comes due.
        var (r, _) = Offline(100);
        r.Cam.PanByScreen(20_000, 0);
        r.Frame.Tick(1000);
        await Assert.That(r.Frame.WaitingTiles).IsEqualTo(0);
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(0);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(30_000.0);
        r.Frame.Tick(30_000);
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(1);
        // The view then stays still: the tiles still held are no new
        // demand, so the probes back off as usual (60, 120 s).
        r.Frame.OnTileFailed(r.Sink.Requests[0].Id, 0, 30_100);
        FailProbe(r, 60_000, 60_100);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(120_000.0);
    }

    [Test]
    public async Task Offline_AContextLoss_KeepsTheProbeOnTheGrid()
    {
        // A probe in flight when the GPU context is lost: after the restore
        // the next probe comes at the next 30 s point, not on the first tick.
        var (r, _) = Offline(100);
        r.Frame.Tick(30_000);
        r.Sink.Requests.Single();
        r.Sink.Clear();
        r.Frame.Invalidate();
        r.Frame.Tick(31_000);
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(0);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(60_000.0);
    }

    [Test]
    public async Task Offline_NothingLeftToProbe_NoWake()
    {
        // Held tiles, then the map is hidden: the probe time comes, finds
        // nothing pending, and the frame stops waking.
        var (r, _) = Offline(100);
        r.Cam.PanByScreen(20_000, 0);
        r.Frame.Tick(1000);
        r.Cam.SetViewport(0, 768, 1);
        r.Frame.Tick(2000);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(30_000.0);
        r.Frame.Tick(30_000);
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(0);
        await Assert.That(r.Frame.NextWakeMs).IsNull();
    }

    [Test]
    public async Task Origins_OneComesBack_TheOtherStaysOffline()
    {
        // Both down; the local probe loads, the internet one fails. The
        // chart's held tiles all go out, the weather waits for its next
        // probe at 60 s.
        var (_, sink, frame) = TwoOrigins();
        var chartTiles = sink.Requests.Select(q => q.Key).Where(k => k.Source == Osm).ToHashSet();
        Answer(sink, frame, 100, localDown: true);
        frame.Tick(30_000);
        chartTiles.Remove(sink.Requests.Single(q => q.Key.Source == Osm).Key);
        Answer(sink, frame, 30_100);
        await Assert.That(frame.IsOffline(Osm)).IsFalse();
        await Assert.That(frame.IsOffline(Seamark)).IsTrue();
        frame.Tick(30_116);
        await Assert.That(sink.Requests.Take(chartTiles.Count).Select(q => q.Key)).IsEquivalentTo(chartTiles);
        await Assert.That(sink.Requests.Count(q => q.Key.Source == Seamark)).IsEqualTo(0);
        Answer(sink, frame, 30_200);
        frame.Tick(30_216);
        await Assert.That(frame.NextWakeMs).IsEqualTo(60_000.0);
    }

    [Test]
    public async Task GoingOffline_IsNewsOfTrouble_ForWhatIsPending()
    {
        var r = new FrameRig();
        r.Tick();
        var sent = r.Sink.Requests.ToList();
        r.Frame.OnTileLoaded(sent[0].Id, 256, 256, 100);
        for (int i = 1; i < OriginLinks.OfflineAfterFailures; i++) r.Frame.OnTileFailed(sent[i].Id, 0, 100);
        long version = r.Frame.TroubleVersion;
        r.Frame.OnTileFailed(sent[OriginLinks.OfflineAfterFailures].Id, 0, 100);

        await Assert.That(r.Frame.TroubleVersion).IsNotEqualTo(version);
        await Assert.That(r.Frame.WaitingTiles).IsEqualTo(OriginLinks.OfflineAfterFailures);
        // A tile that is here has none; one never asked in vain may not come.
        await Assert.That(r.Frame.HasTrouble(sent[0].Key)).IsFalse();
        await Assert.That(r.Frame.HasTrouble(sent[^1].Key)).IsTrue();
    }

    [Test]
    public async Task Offline_NoRingIsOwed_SoNoneIsWaitedFor()
    {
        var (r, _) = Offline(100);
        r.Cam.PanByScreen(20_000, 0);
        r.Frame.Tick(1000, cameraBusy: true);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(30_000.0);
    }
}
