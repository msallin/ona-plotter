using OnaPlotter.Engine;
using OnaPlotter.Engine.Tiles;
using TUnit.Assertions.Enums;
using static OnaPlotter.Tests.Engine.MapFrameFixture;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="MapFrame"/>'s failures through the facade: 404s (Failed,
/// ring prefetches, the downshift), the transient retry ladder, the
/// Freshness refresh ladder, the wake grid and <see cref="MapFrame.NextWakeMs"/>.
/// </summary>
public class MapFrameRetryTests
{
    [Test]
    [Arguments(SwapPolicy.Coverage, true)]
    [Arguments(SwapPolicy.Freshness, false)]
    public async Task A404Burst_DownshiftsAChart_NeverAWeatherLayer(SwapPolicy policy, bool downshifts)
    {
        // Native 12, viewed at 12, a burst of visible 404s for 3 s. For a
        // chart that is evidence about the pyramid; for weather it is "no
        // data" for a moment, and lowering the cap would stretch every later
        // frame 8x for the session.
        var (_, sink, frame, chart) = Layer(policy, maxNativeZoom: 12);
        double now = 16;
        frame.Tick(now);
        for (; now < 3000; now += 16)
        {
            foreach (var q in sink.Requests.ToList()) frame.OnTileFailed(q.Id, 404, now);
            sink.Requests.Clear();
            frame.Tick(now);
        }
        int cap = chart.Chart.MaxNativeZoom;
        await Assert.That(cap < 12).IsEqualTo(downshifts);
        // A replacement starts from the chart as it stands: the declared
        // cap for weather.
        var next = frame.ReplaceSource(Osm, OsmV2, "layer-next", now);
        await Assert.That(next.Chart.MaxNativeZoom).IsEqualTo(cap);
    }

    [Test]
    public async Task WeatherGlitchFrame_FillsInOnceTheServerRecovers()
    {
        // Every visible tile of a weather frame 404s (a server glitch). The
        // tiles are asked again at the next 30 s grid point (here 30 s after
        // the 404s, at most 30 s for any), through NextWakeMs, and the frame
        // fills in once the server answers again.
        var (_, sink, frame, chart) = Layer(SwapPolicy.Freshness);
        frame.Tick(16);
        var visible = chart.Selection.Visible.ToArray();
        foreach (var t in visible) frame.OnTileFailed(sink.IdOf(new TileKey(Osm, t.Id)), 404, 100);
        frame.Tick(116);
        await Assert.That(frame.StateOf(new TileKey(Osm, visible[0].Id))).IsEqualTo(TileState.Failed);
        await Assert.That(frame.NextWakeMs).IsEqualTo(MapFrame.RefreshBaseMs);
        sink.Requests.Clear();
        frame.Tick(MapFrame.RefreshBaseMs - 1);
        await Assert.That(sink.Requests.Count).IsEqualTo(0);
        frame.Tick(MapFrame.RefreshBaseMs);
        await Assert.That(sink.Requests.Count).IsEqualTo(visible.Length);
        // Still Failed (draws nothing) until the answers come.
        await Assert.That(frame.StateOf(new TileKey(Osm, visible[0].Id))).IsEqualTo(TileState.Failed);
        foreach (var q in sink.Requests.ToList()) frame.OnTileLoaded(q.Id, 256, 256, MapFrame.RefreshBaseMs + 50);
        frame.Tick(MapFrame.RefreshBaseMs + 66);
        await Assert.That(frame.CoverageOf(Osm)).IsEqualTo(1.0);
        await Assert.That(chart.Selection.Draw.Length).IsEqualTo(visible.Length);
        await Assert.That(frame.NextWakeMs).IsNull();
    }

    [Test]
    public async Task WeatherRefresh_BacksOff_ToEightMinutes_OnTheSharedGrid()
    {
        // A no-data area: every refresh 404s again. 30 s, 60, 120 ... 600 s,
        // each due time the next multiple of its interval.
        var (_, sink, frame, chart) = Layer(SwapPolicy.Freshness);
        frame.Tick(16);
        var key = new TileKey(Osm, chart.Selection.Visible[0].Id);
        double now = 100;
        frame.OnTileFailed(sink.IdOf(key), 404, now);
        var dues = new List<double>();
        for (int i = 0; i < 8; i++)
        {
            double due = frame.NextWakeMs!.Value;
            dues.Add(due);
            frame.Tick(due);
            if (!sink.WasRequested(key)) throw new InvalidOperationException($"refresh {i} not sent at {due}");
            now = due + 200;
            frame.OnTileFailed(sink.IdOf(key), 404, now);
            sink.Requests.Clear();
        }
        double[] intervals = [30_000, 60_000, 120_000, 240_000, 480_000, 480_000, 480_000, 480_000];
        for (int i = 0; i < dues.Count; i++)
        {
            double failedAt = i == 0 ? 100 : dues[i - 1] + 200;
            double expected = (Math.Floor(failedAt / intervals[i]) + 1) * intervals[i];
            if (dues[i] != expected) throw new InvalidOperationException($"refresh {i} due {dues[i]}, expected {expected}");
        }
        await Assert.That(dues[^1] - dues[^2]).IsLessThanOrEqualTo(MapFrame.RefreshMaxMs);
    }

    [Test]
    public async Task WeatherRefresh_ManyTiles_OneWake()
    {
        // Twenty tiles 404 at different moments within one interval: they
        // share one grid point, so the host wakes once for all of them.
        var (_, sink, frame, chart) = Layer(SwapPolicy.Freshness);
        frame.Tick(16);
        var visible = chart.Selection.Visible.ToArray();
        for (int i = 0; i < visible.Length; i++)
            frame.OnTileFailed(sink.IdOf(new TileKey(Osm, visible[i].Id)), 404, 1000 + 1000 * i);
        await Assert.That(frame.NextWakeMs).IsEqualTo(MapFrame.RefreshBaseMs);
        sink.Clear();
        frame.Tick(MapFrame.RefreshBaseMs);
        await Assert.That(sink.Requests.Count).IsEqualTo(visible.Length);
        await Assert.That(sink.RequestCalls).IsEqualTo(1);
    }

    [Test]
    public async Task WeatherRefresh_ALoadResetsTheBackoff()
    {
        var (_, sink, frame, chart) = Layer(SwapPolicy.Freshness);
        frame.Tick(16);
        var key = new TileKey(Osm, chart.Selection.Visible[0].Id);
        // Two 404s in a row: the next refresh is a 60 s one.
        frame.OnTileFailed(sink.IdOf(key), 404, 100);
        frame.Tick(30_000);
        frame.OnTileFailed(sink.IdOf(key), 404, 30_100);
        await Assert.That(frame.NextWakeMs).IsEqualTo(60_000);
        // Then a load, then a 404 again: back to 30 s.
        frame.Tick(60_000);
        frame.OnTileLoaded(sink.IdOf(key), 256, 256, 60_100);
        frame.Tick(60_116);
        await Assert.That(frame.NextWakeMs).IsNull();
        frame.OnTileLost(sink.IdOf(key), 61_000);
        frame.Tick(61_016);
        frame.OnTileFailed(sink.IdOf(key), 404, 62_000);
        await Assert.That(frame.NextWakeMs).IsEqualTo(90_000);
    }

    [Test]
    public async Task WeatherRefresh_ThenLoad_ThenLost_IsRequestedAgain()
    {
        // A load clears the failure: when that texture is later lost, the
        // tile is pending again and requested, not left Failed.
        var (_, sink, frame, chart) = Layer(SwapPolicy.Freshness);
        frame.Tick(16);
        var key = new TileKey(Osm, chart.Selection.Visible[0].Id);
        frame.OnTileFailed(sink.IdOf(key), 404, 100);
        frame.Tick(MapFrame.RefreshBaseMs);
        frame.OnTileLoaded(sink.IdOf(key), 256, 256, MapFrame.RefreshBaseMs + 50);
        frame.Tick(MapFrame.RefreshBaseMs + 66);
        int id = sink.IdOf(key);
        frame.OnTileLost(id, MapFrame.RefreshBaseMs + 100);
        sink.Requests.Clear();
        frame.Tick(MapFrame.RefreshBaseMs + 116);
        await Assert.That(frame.StateOf(key)).IsNotEqualTo(TileState.Failed);
        await Assert.That(sink.WasRequested(key)).IsTrue();
    }

    [Test]
    public async Task WeatherRefresh_ATilePannedIntoTheRing_IsStillServed()
    {
        // The refreshing tile moves into the ring (still retained): its due
        // refresh must still go out, or NextWakeMs would stay in the past
        // and the host would wake every frame.
        var (cam, sink, frame, chart) = Layer(SwapPolicy.Freshness);
        frame.Tick(16);
        // The left column of the view.
        var key = new TileKey(Osm, chart.Selection.Visible.ToArray().OrderBy(t => t.Id.X).First().Id);
        frame.OnTileFailed(sink.IdOf(key), 404, 100);
        cam.PanByScreen(-0.8 * 256, 0);
        frame.Tick(200);
        await Assert.That(chart.Selection.IsVisible(key.Tile)).IsFalse();
        await Assert.That(chart.Selection.Ring.ToArray().Any(t => t.Id == key.Tile)).IsTrue();
        sink.Requests.Clear();
        frame.Tick(frame.NextWakeMs!.Value);
        await Assert.That(sink.WasRequested(key)).IsTrue();
        await Assert.That(frame.NextWakeMs is null || frame.NextWakeMs > MapFrame.RefreshBaseMs).IsTrue();
    }

    [Test]
    public async Task ChartNotFound_IsNotAskedAgainWhileRetained()
    {
        // The same 404s on a chart stand: no refresh, nothing to wake for.
        var (_, sink, frame, chart) = Layer(SwapPolicy.Coverage);
        frame.Tick(16);
        foreach (var t in chart.Selection.Visible.ToArray()) frame.OnTileFailed(sink.IdOf(new TileKey(Osm, t.Id)), 404, 100);
        frame.Tick(116);
        await Assert.That(frame.NextWakeMs).IsNull();
        sink.Requests.Clear();
        frame.Tick(100 + 10 * MapFrame.RetryMaxMs);
        await Assert.That(sink.Requests.Count).IsEqualTo(0);
    }

    [Test]
    public async Task FailedTile_StaysFailedWhileRetained_AndIsForgottenOffScreen()
    {
        var r = new FrameRig();
        r.Tick();
        var key = r.Visible(Osm);
        r.Frame.OnTileFailed(r.Sink.IdOf(key), 404, r.Now);
        r.Tick();
        await Assert.That(r.Frame.StateOf(key)).IsEqualTo(TileState.Failed);
        await Assert.That(r.Chart(Osm).Selection.Draw.ToArray().Any(t => t.Id == key.Tile)).IsFalse();
        // Far away: the tile leaves the retained set and its failure is
        // forgotten, so it is requested again when it comes back.
        r.Cam.PanByScreen(20_000, 0);
        r.Tick();
        await Assert.That(r.Frame.StateOf(key)).IsEqualTo(TileState.Pending);
        r.Sink.Clear();
        r.Cam.PanByScreen(-20_000, 0);
        r.Tick();
        await Assert.That(r.Sink.WasRequested(key)).IsTrue();
    }

    [Test]
    [Arguments(0)]
    [Arguments(503)]
    [Arguments(429)]
    public async Task TransientFailure_StaysPending_AndRetriesWithADoublingBackoff(int status)
    {
        var r = new FrameRig();
        r.Tick();
        var key = r.Visible(Osm);
        long generation = r.Chart(Osm).TileGeneration;
        r.Frame.OnTileFailed(r.Sink.IdOf(key), status, r.Now);
        await Assert.That(r.Frame.StateOf(key)).IsEqualTo(TileState.Pending);
        await Assert.That(r.Chart(Osm).TileGeneration).IsEqualTo(generation);
        double failedAt = r.Now;
        // Each retry waits twice as long: 1, 2, 4, 8 s. Four failures in a
        // row: one short of the link counting as down, even for status 0.
        double expected = MapFrame.RetryBaseMs;
        for (int attempt = 1; attempt < MapFrame.OfflineAfterFailures; attempt++)
        {
            r.Sink.Clear();
            r.Now = failedAt + expected - 17;
            r.Tick(); // 1 ms before due
            await Assert.That(r.Sink.WasRequested(key)).IsFalse();
            r.Tick(); // due
            await Assert.That(r.Sink.WasRequested(key)).IsTrue();
            await Assert.That(r.Sink.Requests.Count).IsEqualTo(1);
            if (attempt == MapFrame.OfflineAfterFailures - 1) break;
            failedAt = r.Now;
            r.Frame.OnTileFailed(r.Sink.IdOf(key), status, r.Now);
            expected *= 2;
        }
        await Assert.That(expected).IsEqualTo(8 * MapFrame.RetryBaseMs);
        await Assert.That(r.Frame.IsOffline(Osm)).IsFalse();
        // A success ends the backoff.
        r.Load(key);
        await Assert.That(r.Frame.StateOf(key)).IsEqualTo(TileState.Loaded);
        await Assert.That(r.Frame.NextWakeMs).IsNull();
    }

    [Test]
    [Arguments(503, 0.0)]
    [Arguments(429, 12_345.5)]
    public async Task TransientFailure_OnceCapped_IsDueOnTheWakeGrid(int status, double phase)
    {
        // An HTTP error (the link works): 1, 2, 4, 8, 16 s, then the next
        // point of the 30 s grid, every time.
        var r = new FrameRig(gridPhaseMs: phase);
        r.Tick();
        var key = r.Visible(Osm);
        double failedAt = r.Now + 3;
        r.Frame.OnTileFailed(r.Sink.IdOf(key), status, failedAt);
        double[] delays = [1000, 2000, 4000, 8000, 16_000];
        for (int attempt = 1; attempt <= 9; attempt++)
        {
            double due = r.Frame.NextWakeMs!.Value;
            double expected = attempt <= delays.Length ? failedAt + delays[attempt - 1]
                : phase + (Math.Floor((failedAt - phase) / MapFrame.RetryMaxMs) + 1) * MapFrame.RetryMaxMs;
            if (due != expected) throw new InvalidOperationException($"attempt {attempt}: due {due}, expected {expected}");
            r.Sink.Clear();
            r.Now = due;
            r.Frame.Tick(due);
            if (!r.Sink.WasRequested(key)) throw new InvalidOperationException($"attempt {attempt} not sent at {due}");
            // The reply takes a while (up to a fetch timeout).
            failedAt = due + 100 + 1500 * attempt;
            r.Frame.OnTileFailed(r.Sink.IdOf(key), status, failedAt);
        }
        // Steady state: one request per 30 s grid point, on the phase.
        double last = r.Frame.NextWakeMs!.Value;
        await Assert.That(((last - phase) % MapFrame.RetryMaxMs + MapFrame.RetryMaxMs) % MapFrame.RetryMaxMs).IsLessThan(1e-6);
        await Assert.That(r.Frame.IsOffline(Osm)).IsFalse();
    }

    [Test]
    public async Task OnNetworkOnline_PullsEveryTransientWaitIn_ButNotA404Refresh()
    {
        // A weather view: one tile has no data (404, refresh at 30 s), the
        // rest failed with status 0 (offline). The browser's online event
        // ends it and every transient wait is due at once.
        var (_, sink, frame, chart) = Layer(SwapPolicy.Freshness);
        frame.Tick(16);
        var noData = new TileKey(Osm, chart.Selection.Visible[0].Id);
        frame.OnTileFailed(sink.IdOf(noData), 404, 50);
        int failed = 0;
        foreach (var (id, key) in sink.Requests.ToList())
        {
            if (key == noData) continue;
            frame.OnTileFailed(id, 0, 100);
            failed++;
        }
        sink.Clear();
        await Assert.That(frame.IsOffline(Osm)).IsTrue();
        // Before the waits' own time (1 100): pulled in to now.
        frame.OnNetworkOnline(500);
        await Assert.That(frame.IsOffline(Osm)).IsFalse();
        await Assert.That(frame.NextWakeMs).IsEqualTo(500.0);
        frame.Tick(500);
        await Assert.That(sink.Requests.Count).IsEqualTo(failed);
        await Assert.That(sink.WasRequested(noData)).IsFalse();
        await Assert.That(frame.NextWakeMs).IsEqualTo(MapFrame.RefreshBaseMs);
    }

    [Test]
    public async Task OnNetworkOnline_PullsInARetry_WhenNotOffline()
    {
        // A 503 retry waiting 2 s: the online event is reason enough to
        // ask now.
        var r = new FrameRig();
        r.Tick();
        var key = r.Visible(Osm);
        r.Frame.OnTileFailed(r.Sink.IdOf(key), 503, 100);
        r.Now = 1100;
        r.Frame.Tick(r.Now);
        r.Frame.OnTileFailed(r.Sink.IdOf(key), 503, 1200);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(3200.0);
        r.Frame.OnNetworkOnline(2000);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(2000.0);
        r.Sink.Clear();
        r.Frame.Tick(2000);
        await Assert.That(r.Sink.WasRequested(key)).IsTrue();
    }

    [Test]
    public async Task OnNetworkOnline_AsksAnewForWhatIsInFlight_AndALateReplyCountsForNothing()
    {
        // The requests hang in a link that died. Left alone they would time
        // out later and take the origin offline again.
        var r = new FrameRig();
        r.Tick();
        var hanging = r.Sink.Requests.ToList();
        r.Sink.Clear();

        r.Frame.OnNetworkOnline(5000);
        await Assert.That(r.Sink.Cancelled).IsEquivalentTo(hanging.Select(q => q.Id));
        r.Frame.Tick(5016);
        await Assert.That(r.Sink.Requests.Select(q => q.Key)).IsEquivalentTo(hanging.Select(q => q.Key));
        await Assert.That(r.Sink.Requests.Select(q => q.Id).Intersect(hanging.Select(q => q.Id))).IsEmpty();

        foreach (var (id, _) in hanging) r.Frame.OnTileFailed(id, 0, 15_000);
        await Assert.That(r.Frame.IsOffline(Osm)).IsFalse();
        await Assert.That(r.Frame.InFlightTiles).IsEqualTo(hanging.Count);
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(7_777.7)]
    public async Task ARefresh404_OnAGridPoint_IsDueAtTheNextOne(double phase)
    {
        // A 404 landing exactly on a grid point is due one interval later,
        // never at its own time. (With phase 7 777.7 the rounding of
        // (now - phase) / interval lands just below 1: the naive formula
        // would give "now".)
        var cam = new MapCamera(1024, 768);
        cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        var sink = new RecordingSink();
        var frame = new MapFrame(cam, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3), sink, phase);
        var chart = frame.AddChart(Osm, new ChartTileSource("layer", 1, 18, 0), 1, "layer", SwapPolicy.Freshness);
        frame.Tick(16);
        var key = new TileKey(Osm, chart.Selection.Visible[0].Id);
        double onPoint = phase + MapFrame.RefreshBaseMs;
        frame.OnTileFailed(sink.IdOf(key), 404, onPoint);
        await Assert.That(frame.NextWakeMs).IsEqualTo(onPoint + MapFrame.RefreshBaseMs);
        await Assert.That(frame.GridPhaseMs).IsEqualTo(phase);
    }

    [Test]
    public async Task ARefresh_ThatFailsTransiently_KeepsItsLevel_NeitherResetNorBumped()
    {
        // Three 404s: a 120 s refresh. It fails with 503 twice: each time
        // the next is due on the 120 s grid (reset would be 30 s, bumped
        // 240 s). A 404 then moves it to the fourth level, 240 s.
        var (_, sink, frame, chart) = Layer(SwapPolicy.Freshness);
        frame.Tick(16);
        var key = new TileKey(Osm, chart.Selection.Visible[0].Id);
        frame.OnTileFailed(sink.IdOf(key), 404, 100);       // due 30 000
        frame.Tick(30_000);
        frame.OnTileFailed(sink.IdOf(key), 404, 30_100);    // due 60 000
        frame.Tick(60_000);
        frame.OnTileFailed(sink.IdOf(key), 404, 60_100);    // due 120 000
        await Assert.That(frame.NextWakeMs).IsEqualTo(120_000.0);
        frame.Tick(120_000);
        frame.OnTileFailed(sink.IdOf(key), 503, 120_100);
        await Assert.That(frame.NextWakeMs).IsEqualTo(240_000.0);
        frame.Tick(240_000);
        frame.OnTileFailed(sink.IdOf(key), 503, 250_000);
        await Assert.That(frame.NextWakeMs).IsEqualTo(360_000.0);
        frame.Tick(360_000);
        frame.OnTileFailed(sink.IdOf(key), 404, 400_000);
        await Assert.That(frame.NextWakeMs).IsEqualTo(480_000.0);
        frame.Tick(480_000);
        frame.OnTileFailed(sink.IdOf(key), 404, 490_000);
        // Fifth level: 480 s, the cap.
        await Assert.That(frame.NextWakeMs).IsEqualTo(960_000.0);
    }

    [Test]
    public async Task TheGridPhase_IsPerFrame_AndChecked()
    {
        var cam = new MapCamera(1024, 768);
        var budget = new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3);
        var phases = Enumerable.Range(0, 8).Select(_ => new MapFrame(cam, budget, new RecordingSink()).GridPhaseMs).ToArray();
        await Assert.That(phases.Distinct().Count()).IsGreaterThan(1);
        await Assert.That(phases.All(p => p >= 0 && p < MapFrame.RefreshMaxMs)).IsTrue();
        await Assert.That(() => new MapFrame(cam, budget, new RecordingSink(), -1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new MapFrame(cam, budget, new RecordingSink(), MapFrame.RefreshMaxMs)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new MapFrame(cam, budget, new RecordingSink(), double.NaN)).Throws<ArgumentOutOfRangeException>();
        // A 404 at 100 ms on a frame with phase 7 s is due at 7 s.
        var sink = new RecordingSink();
        cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        var frame = new MapFrame(cam, budget, sink, 7000);
        var chart = frame.AddChart(Osm, new ChartTileSource("layer", 1, 18, 0), 1, "layer", SwapPolicy.Freshness);
        frame.Tick(16);
        frame.OnTileFailed(sink.IdOf(new TileKey(Osm, chart.Selection.Visible[0].Id)), 404, 100);
        await Assert.That(frame.NextWakeMs).IsEqualTo(7000.0);
    }

    [Test]
    public async Task NextWakeMs_NamesTheNextDueRetry_UntilItIsSentOrLoads()
    {
        // At anchor with the wifi down nothing touches the screen: the
        // host's one timer, armed from NextWakeMs, is what retries.
        var r = new FrameRig();
        r.Tick();
        await Assert.That(r.Frame.NextWakeMs).IsNull();
        var key = r.Visible(Osm);
        r.Frame.OnTileFailed(r.Sink.IdOf(key), 0, 5000);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(5000 + MapFrame.RetryBaseMs);
        r.Now = 6000 - 16;
        r.Tick();
        await Assert.That(r.Sink.WasRequested(key)).IsTrue();
        // Retried and waiting for the reply: nothing to wake for.
        await Assert.That(r.Frame.NextWakeMs).IsNull();
        r.Frame.OnTileFailed(r.Sink.IdOf(key), 503, 7000);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(7000 + 2 * MapFrame.RetryBaseMs);
        // A load clears the pending retry: no wake, and no later re-request.
        r.Now = 9000 - 16;
        r.Tick();
        r.Frame.OnTileLoaded(r.Sink.IdOf(key), 256, 256, 9100);
        await Assert.That(r.Frame.NextWakeMs).IsNull();
        r.Sink.Clear();
        r.Now = 60_000;
        r.Tick();
        await Assert.That(r.Sink.WasRequested(key)).IsFalse();
        await Assert.That(r.Frame.StateOf(key)).IsEqualTo(TileState.Loaded);
    }

    [Test]
    public async Task NextWakeMs_IsTheEarliestOfSeveralRetries()
    {
        var r = new FrameRig();
        r.Tick();
        var a = r.Visible(Osm, 0);
        var b = r.Visible(Osm, 1);
        r.Frame.OnTileFailed(r.Sink.IdOf(a), 0, 1000);   // due 2000
        r.Frame.OnTileFailed(r.Sink.IdOf(b), 0, 1100);   // due 2100
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(2000.0);
        r.Now = 2000 - 16;
        r.Tick();
        r.Frame.OnTileFailed(r.Sink.IdOf(a), 0, 2050);   // second failure: due 4050
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(2100.0);
    }

    [Test]
    public async Task NextWakeMs_IsNullFromInvalidateUntilTheNextTick()
    {
        // Context restore: the host arms its timer after the first frame.
        var r = new FrameRig();
        r.Tick();
        r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        await Assert.That(r.Frame.NextWakeMs).IsNotNull();
        r.Frame.Invalidate();
        await Assert.That(r.Frame.NextWakeMs).IsNull();
        r.Tick();
        await Assert.That(r.Frame.NextWakeMs).IsNotNull();
    }

    [Test]
    public async Task Backoff_RunsFromTheFailure_NotFromTheLastFrame()
    {
        // The last frame was at 16 ms; the failure is reported at 5000 ms
        // (no frames in between). The retry is due at 6000, not 1016.
        var r = new FrameRig();
        r.Tick();
        var key = r.Visible(Osm);
        r.Frame.OnTileFailed(r.Sink.IdOf(key), 0, 5000);
        r.Sink.Clear();
        r.Now = 5100;
        r.Tick();
        await Assert.That(r.Sink.WasRequested(key)).IsFalse();
        r.Now = 6000 - 16;
        r.Tick();
        await Assert.That(r.Sink.WasRequested(key)).IsTrue();
    }

    [Test]
    public async Task TransientFailure_ARequestPassBeforeItIsDue_DoesNotRetryEarly()
    {
        // A pan across a tile edge re-requests what is missing; a tile in
        // backoff stays out of it until its retry is due.
        var r = new FrameRig();
        r.Cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        r.Tick();
        var key = new TileKey(Osm, new TileId(12, 2000, 1500));
        r.Frame.OnTileFailed(r.Sink.IdOf(key), 0, r.Now);
        double due = r.Now + MapFrame.RetryBaseMs;
        r.Sink.Clear();
        r.Cam.PanByScreen(0.4 * 256, 0);
        r.Tick();
        await Assert.That(r.Sink.RequestCalls).IsEqualTo(1);
        await Assert.That(r.Chart(Osm).Selection.IsVisible(key.Tile)).IsTrue();
        await Assert.That(r.Sink.WasRequested(key)).IsFalse();
        r.Now = due;
        r.Tick();
        await Assert.That(r.Sink.WasRequested(key)).IsTrue();
    }

    [Test]
    public async Task TransientFailure_ForgottenWhenTheTileLeaves_RequestedAtOnceOnReturn()
    {
        var r = new FrameRig();
        r.Tick();
        var key = r.Visible(Osm);
        r.Frame.OnTileFailed(r.Sink.IdOf(key), 0, r.Now);
        r.Cam.PanByScreen(20_000, 0);
        r.Tick();
        r.Sink.Clear();
        r.Cam.PanByScreen(-20_000, 0);
        r.Tick();
        await Assert.That(r.Sink.WasRequested(key)).IsTrue();
    }

    [Test]
    public async Task RingPrefetch404_IsNotDrawnAsFailed_AndIsRetriedOnceVisible()
    {
        var r = new FrameRig();
        r.Cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        r.Tick();
        // The ring tile just right of the visible block.
        var ringTile = r.Chart(Osm).Selection.Ring.ToArray().First(t => t.Id.X == 2003 && t.Id.Y == 1500).Id;
        var key = new TileKey(Osm, ringTile);
        long generation = r.Chart(Osm).TileGeneration;
        r.Frame.OnTileFailed(r.Sink.IdOf(key), 404, r.Now);
        await Assert.That(r.Frame.StateOf(key)).IsEqualTo(TileState.Pending);
        await Assert.That(r.Chart(Osm).TileGeneration).IsEqualTo(generation);
        // Still a ring tile after a small pan that re-selects: not re-requested.
        r.Sink.Clear();
        r.Cam.PanByScreen(0, 256);
        r.Tick();
        await Assert.That(r.Sink.RequestCalls).IsEqualTo(1);
        await Assert.That(r.Sink.WasRequested(key)).IsFalse();
        // On screen: requested again.
        r.Cam.PanByScreen(-1.0 * 256, 0);
        r.Tick();
        await Assert.That(r.Chart(Osm).Selection.IsVisible(ringTile)).IsTrue();
        await Assert.That(r.Sink.WasRequested(key)).IsTrue();
    }

    [Test]
    public async Task VisibleNotFoundAtTheCap_DownshiftsTheChart_OthersNever()
    {
        // The chart claims native z12 but has no z12 tiles: two visible
        // 404s at the cap lower it to 11, applied by the frame itself.
        var cam = new MapCamera(1024, 768);
        cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        var sink = new RecordingSink();
        var frame = new MapFrame(cam, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3), sink, gridPhaseMs: 0);
        var chart = frame.AddChart(Osm, new ChartTileSource("survey", 1, 12, 2), 1, "survey");
        frame.Tick(16);
        var sel = chart.Selection;
        var ring = new TileKey(Osm, sel.Ring[0].Id);
        frame.OnTileFailed(sink.IdOf(ring), 404, 16);           // ring: does not count
        frame.OnTileFailed(sink.IdOf(new TileKey(Osm, sel.Visible[0].Id)), 0, 16);   // network: does not count
        frame.OnTileFailed(sink.IdOf(new TileKey(Osm, sel.Visible[1].Id)), 404, 16);
        await Assert.That(chart.Chart.MaxNativeZoom).IsEqualTo(12);
        frame.OnTileFailed(sink.IdOf(new TileKey(Osm, sel.Visible[2].Id)), 404, 16);
        await Assert.That(chart.Chart.MaxNativeZoom).IsEqualTo(11);
        await Assert.That(chart.Chart.MaxZoom).IsEqualTo(14);
        sink.Clear();
        frame.Tick(32);
        await Assert.That(chart.Selection.TileZoom).IsEqualTo(11);
        await Assert.That(sink.Requests.All(q => q.Key.Tile.Z == 11)).IsTrue();
        // A z11 tile that loads proves the new cap: the count restarts.
        frame.OnTileLoaded(sink.Requests[0].Id, 256, 256, 16);
        frame.OnTileFailed(sink.Requests[1].Id, 404, 16);
        await Assert.That(chart.Chart.MaxNativeZoom).IsEqualTo(11);
    }

    [Test]
    public async Task DownshiftCount_IsResetByALoadAtTheCap()
    {
        // Two visible 404s at the cap, but a tile at the cap loads between
        // them: the cap is proven, so no downshift.
        var cam = new MapCamera(1024, 768);
        cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        var sink = new RecordingSink();
        var frame = new MapFrame(cam, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3), sink, gridPhaseMs: 0);
        var chart = frame.AddChart(Osm, new ChartTileSource("survey", 1, 12, 2), 1, "survey");
        frame.Tick(16);
        var visible = chart.Selection.Visible.ToArray();
        frame.OnTileFailed(sink.IdOf(new TileKey(Osm, visible[0].Id)), 404, 16);
        frame.OnTileLoaded(sink.IdOf(new TileKey(Osm, visible[1].Id)), 256, 256, 16);
        frame.OnTileFailed(sink.IdOf(new TileKey(Osm, visible[2].Id)), 404, 16);
        await Assert.That(chart.Chart.MaxNativeZoom).IsEqualTo(12);
        frame.OnTileFailed(sink.IdOf(new TileKey(Osm, visible[3].Id)), 404, 16);
        await Assert.That(chart.Chart.MaxNativeZoom).IsEqualTo(11);
    }

    [Test]
    public async Task FailureArrivingAfterTheTileLeftTheView_IsNotRecorded()
    {
        // Zoom in and back out on flaky wifi: the z12 request fails while
        // the view is at z13 (a reply that raced its cancel). Recorded, the
        // failure would survive the return and blank the tile for good.
        var r = new FrameRig();
        r.Tick();
        var key = r.Visible(Osm);
        int id = r.Sink.IdOf(key);
        r.Cam.SetZoom(13);
        r.Tick();
        r.Frame.OnTileFailed(id, 404, r.Now);
        r.Cam.SetZoom(12);
        r.Tick();
        await Assert.That(r.Frame.StateOf(key)).IsEqualTo(TileState.Pending);
    }
}
