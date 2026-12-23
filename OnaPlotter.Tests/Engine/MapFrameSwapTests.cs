using OnaPlotter.Engine;
using OnaPlotter.Engine.Tiles;
using TUnit.Assertions.Enums;
using static OnaPlotter.Tests.Engine.MapFrameFixture;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="MapFrame.ReplaceSource"/> through the facade: staging,
/// queueing, the Coverage and Freshness rules, the deadline, stalls
/// (including a stall held by a dead link) and
/// <see cref="MapFrame.CancelReplacement"/>.
/// </summary>
public class MapFrameSwapTests
{
    [Test]
    public async Task ReplaceSource_OldKeepsDrawingUntilTheNewVisibleTilesAreIn_ThenSwapsInOneFrame()
    {
        // A weather step or a republished chart: new URLs, new handle.
        var r = new FrameRig();
        r.Tick();
        r.LoadVisible(Osm);
        r.Tick();
        r.Frame.SetActiveChart(Osm);
        r.Sink.Clear();
        var staged = r.Frame.ReplaceSource(Osm, OsmV2, "osm-v2/{z}/{x}/{y}.png", r.Now);
        await Assert.That(staged.IsStaged).IsTrue();
        await Assert.That(r.Sink.SourcesAdded).IsEquivalentTo([(OsmV2, "osm-v2/{z}/{x}/{y}.png")], CollectionOrdering.Matching);
        r.Tick();
        // The new source loads behind the old one, which still draws.
        await Assert.That(r.Sink.Draws.Count).IsEqualTo(0);
        // Visible tiles only: a staged source has no rings.
        await Assert.That(staged.Selection.Ring.Length).IsEqualTo(0);
        await Assert.That(r.Sink.Requests.Count(q => q.Key.Source == OsmV2)).IsEqualTo(staged.Selection.Visible.Length);
        await Assert.That(r.Frame.Charts.Select(c => c.Source)).IsEquivalentTo([Osm, OsmV2, Seamark], CollectionOrdering.Matching);
        // Half the visible tiles in: still the old one.
        var visible = staged.Selection.Visible.ToArray();
        for (int i = 0; i < visible.Length - 1; i++) r.Load(new TileKey(OsmV2, visible[i].Id));
        r.Tick();
        await Assert.That(r.Sink.Draws.Count).IsEqualTo(0);
        await Assert.That(r.Sink.SourcesRemoved.Count).IsEqualTo(0);
        // The last one: swap, in one frame.
        int residentOld = r.Chart(Osm).Selection.Visible.Length;
        int ringInFlightOld = r.Chart(Osm).Selection.Ring.Length;
        r.Load(new TileKey(OsmV2, visible[^1].Id));
        r.Tick();
        await Assert.That(r.Sink.Swaps).IsEquivalentTo([(Osm, OsmV2)], CollectionOrdering.Matching);
        // A swap is not a removal: the chart's layer stays, under the new handle.
        await Assert.That(r.Sink.SourcesRemoved.Count).IsEqualTo(0);
        await Assert.That(r.Sink.Draws).IsEquivalentTo([OsmV2], CollectionOrdering.Matching);
        await Assert.That(r.Sink.Freed.Count).IsEqualTo(residentOld);
        // In this order: the handle, then the old source's cancels and frees,
        // then the new draw list.
        await Assert.That(r.Sink.Log.Where(e => e is "swapped" or "cancel" or "free" or "draw").ToList())
            .IsEquivalentTo(["swapped", "cancel", "free", "draw"], CollectionOrdering.Matching);
        await Assert.That(staged.IsStaged).IsFalse();
        await Assert.That(r.Frame.Charts.Select(c => c.Source)).IsEquivalentTo([OsmV2, Seamark], CollectionOrdering.Matching);
        // The old source's ring requests were cancelled; the active share moved.
        await Assert.That(r.Sink.Cancelled.Count).IsEqualTo(ringInFlightOld);
        await Assert.That(() => r.Frame.ReplaceSource(Osm, 99, "x", r.Now)).Throws<ArgumentException>();
        // The active share followed the swap: the new source is trimmed to it.
        r.Sink.Clear();
        r.Tick();
        long retains = r.Frame.RetainCount;
        r.Frame.SetActiveChart(OsmV2);
        r.Frame.Tick(r.Now);
        await Assert.That(r.Frame.RetainCount).IsEqualTo(retains);
        // Its rings are back: that frame prefetches them.
        await Assert.That(staged.Rings).IsEqualTo(1);
        await Assert.That(staged.Selection.Ring.Length).IsGreaterThan(0);
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(staged.Selection.Ring.Length);
        await Assert.That(r.Frame.IsSwapPending).IsFalse();
    }

    [Test]
    public async Task ReplaceSource_AgainWhileStaged_QueuesIt_AndCancelsNothing()
    {
        var r = new FrameRig();
        r.Tick();
        var v2 = r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Tick();
        r.Sink.Clear();
        var v3 = r.Frame.ReplaceSource(Osm, OsmV3, "v3", r.Now);
        await Assert.That(v3.IsQueued).IsTrue();
        await Assert.That(v2.IsStaged).IsTrue();
        await Assert.That(r.Sink.Cancelled.Count + r.Sink.SourcesRemoved.Count + r.Sink.SourcesAdded.Count).IsEqualTo(0);
        // A newer step takes the queued one's place; the queued one never
        // requested anything, so nothing is cancelled either.
        var v4 = r.Frame.ReplaceSource(Osm, 12, "v4", r.Now);
        await Assert.That(v4.IsQueued).IsTrue();
        await Assert.That(r.Sink.Log.Count).IsEqualTo(0);
        await Assert.That(r.Frame.Charts.Select(c => c.Source)).IsEquivalentTo([Osm, OsmV2, Seamark], CollectionOrdering.Matching);
        await Assert.That(() => r.Frame.ReplaceSource(OsmV2, 13, "x", r.Now)).Throws<ArgumentException>();
        await Assert.That(() => r.Frame.ReplaceSource(Osm, Seamark, "x", r.Now)).Throws<ArgumentException>();
        await Assert.That(() => r.Frame.ReplaceSource(Osm, 12, "x", r.Now)).Throws<ArgumentException>();
        // v2 completes: it takes over, and v4 (not v3) is staged behind it.
        foreach (var t in v2.Selection.Visible.ToArray()) r.Load(new TileKey(OsmV2, t.Id));
        r.Tick();
        await Assert.That(r.Sink.Swaps).IsEquivalentTo([(Osm, OsmV2)], CollectionOrdering.Matching);
        await Assert.That(r.Sink.SourcesAdded).IsEquivalentTo([(12, "v4")], CollectionOrdering.Matching);
        await Assert.That(v4.IsStaged).IsTrue();
        await Assert.That(v4.IsQueued).IsFalse();
        await Assert.That(r.Frame.Charts.Select(c => c.Source)).IsEquivalentTo([OsmV2, 12, Seamark], CollectionOrdering.Matching);
        // Removing by the queued handle removes the whole chart.
        var v5 = r.Frame.ReplaceSource(OsmV2, 14, "v5", r.Now);
        r.Sink.Clear();
        await Assert.That(r.Frame.RemoveChart(14)).IsTrue();
        await Assert.That(r.Sink.SourcesRemoved).IsEquivalentTo([12, OsmV2], CollectionOrdering.Matching);
        await Assert.That(r.Frame.Charts.Select(c => c.Source)).IsEquivalentTo([Seamark], CollectionOrdering.Matching);
        await Assert.That(v5.IsQueued).IsTrue();
    }

    [Test]
    public async Task ReplaceSource_OnAnIdleMap_ArmsTheDeadlineFromItsOwnTime()
    {
        // No frame for ten minutes, then a republish: the deadline runs
        // from the call, not from the last frame ten minutes ago.
        var r = new FrameRig();
        r.Tick();
        double republish = r.Now + 10 * 60_000;
        r.Frame.ReplaceSource(Osm, OsmV2, "v2", republish);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(republish + MapFrame.SwapTimeoutMs);
        r.Now = republish;
        r.Tick();
        await Assert.That(r.Sink.Swaps.Count).IsEqualTo(0);
        await Assert.That(r.Frame.IsSwapPending).IsTrue();
    }

    [Test]
    public async Task ReplaceSource_BeforeTheFirstFrame_ArmsTheDeadlineFromItsOwnTime()
    {
        var r = new FrameRig();
        r.Frame.ReplaceSource(Osm, OsmV2, "v2", 50_000);
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(50_000 + MapFrame.SwapTimeoutMs);
        r.Now = 50_000;
        r.Tick();
        await Assert.That(r.Sink.Swaps.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ReplaceSource_Offline_KeepsTheDrawnChartForAsLongAsItLasts()
    {
        // The wifi drops after the drawn chart loaded: every staged tile
        // fails with status 0, retry after retry. The loaded chart must not
        // be swapped for a blank one, however long the outage.
        var r = new FrameRig();
        r.Tick();
        r.LoadVisible(Osm);
        r.Tick();
        var staged = r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Tick();
        double end = r.Now + 10 * 60_000;
        int requests = 0;
        for (int guard = 0; r.Now < end; guard++)
        {
            if (guard == 1000) throw new InvalidOperationException($"the outage loop did not reach its end ({r.Now} of {end})");
            foreach (var q in r.Sink.Requests.Where(q => q.Key.Source == OsmV2).ToList())
            {
                requests++;
                r.Frame.OnTileFailed(q.Id, 0, r.Now);
            }
            r.Sink.Requests.Clear();
            // The host's timer: wake at NextWakeMs.
            r.Now = r.Frame.NextWakeMs is { } wake ? Math.Max(wake, r.Now + 16) - 16 : end;
            r.Tick();
        }
        await Assert.That(r.Sink.Swaps.Count).IsEqualTo(0);
        await Assert.That(r.Frame.IsSwapPending).IsTrue();
        await Assert.That(r.Frame.CoverageOf(Osm)).IsEqualTo(1.0);
        await Assert.That(r.Frame.CoverageOf(OsmV2)).IsEqualTo(0.0);
        await Assert.That(staged.IsStaged).IsTrue();
        // Offline, one probe at a time: the outage costs a request every
        // few minutes, not one per tile every 30 s.
        await Assert.That(r.Frame.IsOffline(Osm)).IsTrue();
        await Assert.That(requests).IsLessThan(2 * staged.Selection.Visible.Length);
        // Back online: the next probe loads, the rest goes out on the next
        // frame, and the staged one completes and takes over. (The last
        // tick of the loop may have sent the probe already.)
        if (r.Sink.Requests.Count == 0)
        {
            r.Now = r.Frame.NextWakeMs!.Value - 16;
            r.Tick();
        }
        var probe = r.Sink.Requests.Single();
        r.Frame.OnTileLoaded(probe.Id, 256, 256, r.Now);
        await Assert.That(r.Frame.IsOffline(Osm)).IsFalse();
        r.Sink.Clear();
        r.Tick();
        await Assert.That(r.Sink.Requests.Count).IsEqualTo(staged.Selection.Visible.Length - 1);
        foreach (var q in r.Sink.Requests.ToList()) r.Frame.OnTileLoaded(q.Id, 256, 256, r.Now);
        r.Tick();
        await Assert.That(r.Sink.Swaps).IsEquivalentTo([(Osm, OsmV2)], CollectionOrdering.Matching);
    }

    [Test]
    public async Task ReplaceSource_OverABlankChart_TakesOverWithItsFirstLoadedTile()
    {
        // Nothing of the drawn chart loaded and the staged requests hang:
        // a chart replacement needs at least one loaded tile, so the
        // deadline alone swaps nothing; the first tile that loads does.
        var r = new FrameRig();
        r.Tick();
        double staged = r.Now;
        var v2 = r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Tick();
        await Assert.That(r.Frame.NextWakeMs).IsEqualTo(staged + MapFrame.SwapTimeoutMs);
        r.Now = staged + MapFrame.SwapTimeoutMs - 16;
        r.Tick();
        await Assert.That(r.Sink.Swaps.Count).IsEqualTo(0);
        await Assert.That(r.Frame.NextWakeMs).IsNull();
        r.Load(new TileKey(OsmV2, v2.Selection.Visible[0].Id));
        r.Tick();
        await Assert.That(r.Sink.Swaps).IsEquivalentTo([(Osm, OsmV2)], CollectionOrdering.Matching);
        await Assert.That(r.Sink.Draws).Contains(OsmV2);
    }

    [Test]
    public async Task ReplaceSource_StagingRetainsOneViewportMore_NotTheRings()
    {
        // Old source fully loaded with its rings; the staged one loading
        // its visible tiles: resident memory stays within one chart's
        // rings plus one viewport, inside the budget.
        var r = new FrameRig(cacheTiles: 160);
        r.Tick();
        foreach (var q in r.Sink.Requests.Where(q => q.Key.Source == Osm).ToList()) r.Frame.OnTileLoaded(q.Id, 256, 256, r.Now);
        r.Tick();
        var osm = r.Chart(Osm).Selection;
        int oldTiles = osm.Visible.Length + osm.Ring.Length;
        var staged = r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Tick();
        var visible = staged.Selection.Visible.ToArray();
        for (int i = 0; i < visible.Length - 1; i++) r.Load(new TileKey(OsmV2, visible[i].Id));
        await Assert.That(r.Frame.ResidentTiles).IsEqualTo(oldTiles + visible.Length - 1);
        await Assert.That(r.Frame.IsOverBudget).IsFalse();
        await Assert.That(r.Sink.Requests.Count(q => q.Key.Source == OsmV2)).IsEqualTo(visible.Length);
    }

    [Test]
    public async Task ReplaceSource_AFastAnimation_ShowsOnlyCompleteSteps()
    {
        // A weather animation steps every 2 s; every tile takes 3 s to
        // arrive. No step may be shown blank or partial: each swap brings
        // in a complete step, skipping the ones it outran.
        var r = new FrameRig();
        r.Tick();
        r.LoadVisible(Osm);
        r.Tick();
        var coverageAtSwap = new List<double>();
        r.Sink.During = () =>
        {
            if (r.Sink.Log[^1] == "swapped") coverageAtSwap.Add(r.Frame.CoverageOf(r.Sink.Swaps[^1].Next)!.Value);
        };
        var replies = new List<(double At, int Id)>();
        int seen = 0, handle = OsmV2, drawn = Osm;
        double nextStep = r.Now;
        for (double end = r.Now + 30_000; r.Now < end;)
        {
            if (r.Now >= nextStep)
            {
                r.Frame.ReplaceSource(drawn, handle++, "step" + handle, r.Now);
                nextStep += 2000;
            }
            r.Tick();
            if (r.Sink.Swaps.Count > 0) drawn = r.Sink.Swaps[^1].Next;
            for (; seen < r.Sink.Requests.Count; seen++) replies.Add((r.Now + 3000, r.Sink.Requests[seen].Id));
            foreach (var reply in replies.Where(x => x.At <= r.Now).ToList())
            {
                r.Frame.OnTileLoaded(reply.Id, 256, 256, r.Now);
                replies.Remove(reply);
            }
        }
        await Assert.That(coverageAtSwap.Count).IsGreaterThanOrEqualTo(5);
        await Assert.That(coverageAtSwap.All(c => c == 1.0)).IsTrue();
        await Assert.That(r.Sink.Cancelled.Count(id => r.Sink.Requests.Any(q => q.Id == id && q.Key.Source != Osm))).IsEqualTo(0);
    }

    [Test]
    public async Task ReplaceSource_AtTheDeadline_TakesOverOnlyWithCoverageAtLeastTheDrawnOnes()
    {
        // The drawn chart has 10 of 20 visible tiles; the staged one gets
        // fewer, then as many: it takes over only once it covers as much.
        var r = new FrameRig();
        r.Cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        r.Tick();
        var osm = r.Chart(Osm).Selection.Visible.ToArray();
        for (int i = 0; i < osm.Length / 2; i++) r.Load(new TileKey(Osm, osm[i].Id));
        r.Tick();
        double staged = r.Now;
        var v2 = r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Tick();
        var tiles = v2.Selection.Visible.ToArray();
        for (int i = 0; i < osm.Length / 2 - 1; i++) r.Load(new TileKey(OsmV2, tiles[i].Id));
        // Before the deadline even equal coverage does not do (not complete).
        r.Now = staged + MapFrame.SwapTimeoutMs - 17;
        r.Tick();
        await Assert.That(r.Sink.Swaps.Count).IsEqualTo(0);
        // At the deadline: one tile short, so the drawn chart stays. The
        // missing tiles are in flight, so it is not stalled, and nothing
        // is left to wake for: replies drive the next checks.
        r.Tick();
        await Assert.That(r.Sink.Swaps.Count).IsEqualTo(0);
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsFalse();
        await Assert.That(r.Frame.NextWakeMs).IsNull();
        // The next reply that evens the coverage swaps it in.
        r.Load(new TileKey(OsmV2, tiles[osm.Length / 2 - 1].Id));
        r.Tick();
        await Assert.That(r.Sink.Swaps).IsEquivalentTo([(Osm, OsmV2)], CollectionOrdering.Matching);
        await Assert.That(r.Frame.CoverageOf(OsmV2)!.Value).IsGreaterThanOrEqualTo(0.5);
    }

    [Test]
    public async Task ReplaceSource_PastTheDeadline_TheDrawnChartLosingCoverage_LetsItIn()
    {
        // A reply for the drawn chart re-checks too: once its coverage falls
        // to the staged one's (a texture lost), the swap goes through.
        var r = new FrameRig();
        r.Cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        r.Tick();
        var osm = r.Chart(Osm).Selection.Visible.ToArray();
        r.Load(new TileKey(Osm, osm[0].Id));
        r.Load(new TileKey(Osm, osm[1].Id));
        r.Tick();
        var v2 = r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Tick();
        // The staged chart has the drawn chart's tile 1, not its tile 0.
        r.Load(new TileKey(OsmV2, osm[1].Id));
        r.Now += MapFrame.SwapTimeoutMs;
        r.Tick();
        await Assert.That(r.Sink.Swaps.Count).IsEqualTo(0);
        r.Frame.OnTileLost(r.Sink.IdOf(new TileKey(Osm, osm[0].Id)), r.Now);
        r.Tick();
        await Assert.That(r.Sink.Swaps).IsEquivalentTo([(Osm, OsmV2)], CollectionOrdering.Matching);
    }

    [Test]
    public async Task ReplaceSource_ARepublishWhoseTilesAll404_KeepsTheDrawnChart()
    {
        // A broken path in a republish: every staged tile 404s. Complete,
        // but covering nothing: the full chart must stay, and the facade
        // can drop the replacement.
        var r = new FrameRig();
        r.Tick();
        r.LoadVisible(Osm);
        r.Tick();
        var v2 = r.Frame.ReplaceSource(Osm, OsmV2, "broken", r.Now);
        r.Tick();
        foreach (var t in v2.Selection.Visible.ToArray()) r.Frame.OnTileFailed(r.Sink.IdOf(new TileKey(OsmV2, t.Id)), 404, r.Now);
        r.Tick();
        await Assert.That(r.Sink.Swaps.Count).IsEqualTo(0);
        // Before the deadline it is not stalled; at it, with only 404s left,
        // nothing can change: stalled at once.
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsFalse();
        r.Now = r.Frame.NextWakeMs!.Value - 16;
        r.Tick();
        await Assert.That(r.Sink.Swaps.Count).IsEqualTo(0);
        await Assert.That(r.Frame.CoverageOf(OsmV2)).IsEqualTo(0.0);
        await Assert.That(r.Frame.CoverageOf(Osm)).IsEqualTo(1.0);
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsTrue();
        await Assert.That(r.Frame.IsSwapStalled(OsmV2)).IsTrue();
        await Assert.That(r.Frame.NextWakeMs).IsNull();
        // The facade gives up: the replacement goes, the drawn chart stays.
        r.Sink.Clear();
        await Assert.That(r.Frame.CancelReplacement(Osm)).IsTrue();
        await Assert.That(r.Sink.SourcesRemoved).IsEquivalentTo([OsmV2], CollectionOrdering.Matching);
        await Assert.That(r.Frame.IsSwapPending).IsFalse();
        await Assert.That(r.Frame.CoverageOf(Osm)).IsEqualTo(1.0);
        await Assert.That(r.Frame.CancelReplacement(Osm)).IsFalse();
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsFalse();
    }

    [Test]
    public async Task IsSwapStalled_ASlowTileIsNotAStall_ALoadThenSwaps()
    {
        // Slow cellular: the last staged tile takes 50 s. While its request
        // is in flight the swap may still complete, so it is never stalled.
        var r = new FrameRig();
        r.Tick();
        r.LoadVisible(Osm);
        r.Tick();
        var v2 = r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Tick();
        var tiles = v2.Selection.Visible.ToArray();
        for (int i = 1; i < tiles.Length; i++) r.Load(new TileKey(OsmV2, tiles[i].Id));
        for (double end = r.Now + 50_000; r.Now < end;)
        {
            r.Now += 1000;
            r.Tick();
            if (r.Frame.IsSwapStalled(Osm)) throw new InvalidOperationException($"stalled at {r.Now}");
        }
        r.Load(new TileKey(OsmV2, tiles[0].Id));
        r.Tick();
        await Assert.That(r.Sink.Swaps).IsEquivalentTo([(Osm, OsmV2)], CollectionOrdering.Matching);
    }

    [Test]
    public async Task IsSwapStalled_ATileFailingForGood_StallsAfterItsFifthFailure()
    {
        // One staged tile answers 503 every time: retries keep going, but
        // after StallAfterFailures in a row it no longer holds off the stall.
        var r = new FrameRig();
        r.Tick();
        r.LoadVisible(Osm);
        r.Tick();
        var v2 = r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Tick();
        var tiles = v2.Selection.Visible.ToArray();
        for (int i = 1; i < tiles.Length; i++) r.Load(new TileKey(OsmV2, tiles[i].Id));
        var bad = new TileKey(OsmV2, tiles[0].Id);
        void WaitForTheRetry()
        {
            r.Sink.Requests.Clear();
            for (int guard = 0; !r.Sink.WasRequested(bad); guard++)
            {
                if (guard == 20) throw new InvalidOperationException("the retry of the stuck tile never went out");
                r.Now = r.Frame.NextWakeMs!.Value - 16;
                r.Tick();
            }
        }
        // Past the deadline from the start, so only the failure count decides.
        r.Now += MapFrame.SwapTimeoutMs;
        r.Tick();
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsFalse();
        for (int failure = 1; failure <= MapFrame.StallAfterFailures; failure++)
        {
            r.Frame.OnTileFailed(r.Sink.IdOf(bad), 503, r.Now);
            r.Tick();
            if (failure == MapFrame.StallAfterFailures) break;
            if (r.Frame.IsSwapStalled(Osm)) throw new InvalidOperationException($"stalled after {failure} failures");
            WaitForTheRetry();
        }
        // Failing for good: stalled.
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsTrue();
        await Assert.That(r.Sink.Swaps.Count).IsEqualTo(0);
        // The retries go on; a success un-stalls and swaps.
        WaitForTheRetry();
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsTrue();
        r.Load(bad);
        r.Tick();
        await Assert.That(r.Sink.Swaps).IsEquivalentTo([(Osm, OsmV2)], CollectionOrdering.Matching);
    }

    [Test]
    public async Task CancelReplacement_DropsStagedAndQueued_ByAnyHandle_KeepsTheDrawnChart()
    {
        var r = new FrameRig();
        r.Tick();
        r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Tick();
        var ids = r.Sink.Requests.Where(q => q.Key.Source == OsmV2).Select(q => q.Id).ToList();
        r.Frame.ReplaceSource(Osm, OsmV3, "v3", r.Now);
        r.Sink.Clear();
        // By the queued handle.
        await Assert.That(r.Frame.CancelReplacement(OsmV3)).IsTrue();
        await Assert.That(r.Sink.SourcesRemoved).IsEquivalentTo([OsmV2], CollectionOrdering.Matching);
        await Assert.That(r.Sink.Cancelled.Order().ToList()).IsEquivalentTo(ids.Order().ToList(), CollectionOrdering.Matching);
        await Assert.That(r.Frame.Charts.Select(c => c.Source)).IsEquivalentTo([Osm, Seamark], CollectionOrdering.Matching);
        // By the staged handle; and nothing pending is false.
        r.Frame.ReplaceSource(Osm, 12, "v4", r.Now);
        await Assert.That(r.Frame.CancelReplacement(12)).IsTrue();
        await Assert.That(r.Frame.CancelReplacement(Osm)).IsFalse();
        await Assert.That(r.Frame.CancelReplacement(99)).IsFalse();
        await Assert.That(r.Frame.Charts.Select(c => c.Source)).IsEquivalentTo([Osm, Seamark], CollectionOrdering.Matching);
        r.Tick();
        await Assert.That(r.Sink.Swaps.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(SwapPolicy.Coverage, false)]
    [Arguments(SwapPolicy.Freshness, true)]
    public async Task ReplaceSource_AHoleWhereTheDrawnOneHadATile_SwapsOnlyForFreshness(SwapPolicy policy, bool swaps)
    {
        // A new weather frame with "no data" (404) where the old frame had
        // rain is a valid frame; a chart edition with a hole is not.
        var cam = new MapCamera(1024, 768);
        cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        var sink = new RecordingSink();
        var frame = new MapFrame(cam, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3), sink, gridPhaseMs: 0);
        var drawn = frame.AddChart(Osm, new ChartTileSource("layer", 1, 18, 0), 1, "layer", policy);
        frame.Tick(16);
        foreach (var t in drawn.Selection.Visible.ToArray()) frame.OnTileLoaded(sink.IdOf(new TileKey(Osm, t.Id)), 256, 256, 16);
        frame.Tick(32);
        var next = frame.ReplaceSource(Osm, OsmV2, "layer-next", 32);
        await Assert.That(next.Policy).IsEqualTo(policy);
        frame.Tick(48);
        var tiles = next.Selection.Visible.ToArray();
        frame.OnTileFailed(sink.IdOf(new TileKey(OsmV2, tiles[0].Id)), 404, 48);
        for (int i = 1; i < tiles.Length; i++) frame.OnTileLoaded(sink.IdOf(new TileKey(OsmV2, tiles[i].Id)), 256, 256, 48);
        frame.Tick(64);
        await Assert.That(sink.Swaps.Count).IsEqualTo(swaps ? 1 : 0);
        frame.Tick(64 + MapFrame.SwapTimeoutMs);
        await Assert.That(sink.Swaps.Count).IsEqualTo(swaps ? 1 : 0);
    }

    [Test]
    [Arguments(SwapPolicy.Coverage, false)]
    [Arguments(SwapPolicy.Freshness, true)]
    public async Task ReplaceSource_BootedOffline_ThenAnAll404Source_SwapsOnlyForFreshness(SwapPolicy policy, bool swaps)
    {
        // Nothing of the drawn source ever loaded (offline at boot). A
        // replacement whose tiles all 404 must not take a chart's good URLs
        // away for good; for weather, "no data in view" is a valid frame.
        var cam = new MapCamera(1024, 768);
        cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        var sink = new RecordingSink();
        var frame = new MapFrame(cam, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3), sink, gridPhaseMs: 0);
        var drawn = frame.AddChart(Osm, new ChartTileSource("layer", 1, 18, 0), 1, "layer", policy);
        frame.Tick(16);
        foreach (var t in drawn.Selection.Visible.ToArray()) frame.OnTileFailed(sink.IdOf(new TileKey(Osm, t.Id)), 0, 16);
        // The replacement is on another server, which answers.
        var next = frame.ReplaceSource(Osm, OsmV2, "https://other.example/broken/{z}/{x}/{y}.png", 32);
        frame.Tick(48);
        foreach (var t in next.Selection.Visible.ToArray()) frame.OnTileFailed(sink.IdOf(new TileKey(OsmV2, t.Id)), 404, 48);
        frame.Tick(64);
        frame.Tick(64 + MapFrame.SwapTimeoutMs);
        await Assert.That(sink.Swaps.Count).IsEqualTo(swaps ? 1 : 0);
        await Assert.That(frame.Charts.Any(c => c.Source == Osm && !c.IsStaged)).IsEqualTo(!swaps);
    }

    [Test]
    public async Task Freshness_AReplacementShowingNothingHere_CountsAsIn()
    {
        // The share of an empty visible set is 1: a frame that shows
        // nothing at this zoom replaces the drawn one at once.
        var (_, sink, frame, chart) = Layer(SwapPolicy.Freshness);
        frame.Tick(16);
        foreach (var t in chart.Selection.Visible.ToArray()) frame.OnTileLoaded(sink.IdOf(new TileKey(Osm, t.Id)), 256, 256, 16);
        frame.Tick(32);
        frame.ReplaceSource(Osm, OsmV2, "deep", 32, new ChartTileSource("layer", 14, 18, 0));
        frame.Tick(48);
        await Assert.That(sink.Swaps).IsEquivalentTo([(Osm, OsmV2)], CollectionOrdering.Matching);
    }

    // A staged replacement, past its deadline, whose visible tiles all
    // loaded but one that answers 503 every time; returns the rig and the
    // stuck tile, with `failures` failures of it reported.
    private static (FrameRig R, TileKey Bad) StuckSwap(int failures)
    {
        var r = new FrameRig();
        r.Cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        r.Tick();
        // The drawn chart has its rings too, so a pan keeps it ahead.
        foreach (var q in r.Sink.Requests.Where(q => q.Key.Source == Osm).ToList()) r.Frame.OnTileLoaded(q.Id, 256, 256, r.Now);
        r.Tick();
        var v2 = r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Tick();
        var tiles = v2.Selection.Visible.ToArray();
        // The stuck tile is the top-left one, so a pan right takes it out of view.
        var bad = new TileKey(OsmV2, tiles.OrderBy(t => t.Id.Y).ThenBy(t => t.Id.X).First().Id);
        foreach (var t in tiles) if (t.Id != bad.Tile) r.Load(new TileKey(OsmV2, t.Id));
        r.Now += MapFrame.SwapTimeoutMs;
        r.Tick();
        for (int failure = 1; failure <= failures; failure++)
        {
            r.Frame.OnTileFailed(r.Sink.IdOf(bad), 503, r.Now);
            r.Tick();
            if (failure == failures) break;
            r.Sink.Requests.Clear();
            for (int guard = 0; !r.Sink.WasRequested(bad); guard++)
            {
                if (guard == 20) throw new InvalidOperationException("the retry of the stuck tile never went out");
                r.Now = r.Frame.NextWakeMs!.Value - 16;
                r.Tick();
            }
        }
        return (r, bad);
    }

    [Test]
    public async Task IsSwapStalled_NotAfterTheFourthFailure_AfterTheFifth()
    {
        // The threshold is a contract value (Appendix E): pinned literally.
        var (four, _) = StuckSwap(4);
        await Assert.That(four.Frame.IsSwapStalled(Osm)).IsFalse();
        var (five, _) = StuckSwap(5);
        await Assert.That(five.Frame.IsSwapStalled(Osm)).IsTrue();
    }

    [Test]
    public async Task IsSwapStalled_ClearsWhenTheStuckTileFinallyLoads()
    {
        var (r, bad) = StuckSwap(MapFrame.StallAfterFailures);
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsTrue();
        r.Sink.Requests.Clear();
        for (int guard = 0; !r.Sink.WasRequested(bad); guard++)
        {
            if (guard == 20) throw new InvalidOperationException("the retry of the stuck tile never went out");
            r.Now = r.Frame.NextWakeMs!.Value - 16;
            r.Tick();
        }
        r.Load(bad);
        r.Tick();
        await Assert.That(r.Sink.Swaps).IsEquivalentTo([(Osm, OsmV2)], CollectionOrdering.Matching);
        await Assert.That(r.Frame.IsSwapStalled(OsmV2)).IsFalse();
    }

    [Test]
    public async Task IsSwapStalled_ClearsWhenAPanTakesTheStuckTileOutOfView()
    {
        // The stuck tile leaves the view (its failures are forgotten) and
        // the new column is in flight: the swap can complete again, so it
        // is no longer stalled, though still pending (the drawn chart has
        // the new column, the staged one not yet).
        var (r, bad) = StuckSwap(MapFrame.StallAfterFailures);
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsTrue();
        r.Cam.PanByScreen(-0.7 * 256, 0);
        r.Tick();
        await Assert.That(r.Chart(OsmV2).Selection.IsVisible(bad.Tile)).IsFalse();
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsFalse();
        await Assert.That(r.Frame.IsSwapPending).IsTrue();
    }

    [Test]
    public async Task ReplaceSource_SameCountDifferentHoles_DoesNotTakeOver()
    {
        // Drawn: half the view loaded. Staged: the other half. Same count,
        // but taking over would blank what the helm sees.
        var r = new FrameRig();
        r.Cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        r.Tick();
        var osm = r.Chart(Osm).Selection.Visible.ToArray();
        int half = osm.Length / 2;
        for (int i = 0; i < half; i++) r.Load(new TileKey(Osm, osm[i].Id));
        r.Tick();
        r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Tick();
        for (int i = half; i < 2 * half; i++) r.Load(new TileKey(OsmV2, osm[i].Id));
        r.Now += MapFrame.SwapTimeoutMs;
        r.Tick();
        await Assert.That(r.Frame.CoverageOf(OsmV2)).IsEqualTo(r.Frame.CoverageOf(Osm));
        await Assert.That(r.Sink.Swaps.Count).IsEqualTo(0);
        // Once the staged one also has the drawn one's tiles, it covers.
        for (int i = 0; i < half; i++) r.Load(new TileKey(OsmV2, osm[i].Id));
        r.Tick();
        await Assert.That(r.Sink.Swaps).IsEquivalentTo([(Osm, OsmV2)], CollectionOrdering.Matching);
    }

    [Test]
    public async Task ReplaceSource_AtAnotherTileZoom_ComparesLoadedShares()
    {
        // The drawn chart was downshifted to z11; its replacement starts
        // from the declared z12, so the tiles do not correspond: the loaded
        // shares decide.
        var cam = new MapCamera(1024, 768);
        cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        var sink = new RecordingSink();
        var frame = new MapFrame(cam, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3), sink, gridPhaseMs: 0);
        var chart = frame.AddChart(Osm, new ChartTileSource("survey", 1, 12, 2), 1, "survey");
        frame.Tick(16);
        frame.OnTileFailed(sink.IdOf(new TileKey(Osm, chart.Selection.Visible[0].Id)), 404, 16);
        frame.OnTileFailed(sink.IdOf(new TileKey(Osm, chart.Selection.Visible[1].Id)), 404, 16);
        frame.Tick(32);
        await Assert.That(chart.Selection.TileZoom).IsEqualTo(11);
        var drawn = chart.Selection.Visible.ToArray();
        for (int i = 0; i < drawn.Length / 2; i++) frame.OnTileLoaded(sink.IdOf(new TileKey(Osm, drawn[i].Id)), 256, 256, 32);
        // A new edition that does reach z12 (explicit metadata).
        var next = frame.ReplaceSource(Osm, OsmV2, "survey-v2", 48, new ChartTileSource("survey", 1, 12, 2));
        frame.Tick(48);
        await Assert.That(next.Selection.TileZoom).IsEqualTo(12);
        var staged = next.Selection.Visible.ToArray();
        int need = (int)Math.Ceiling(frame.CoverageOf(Osm)!.Value * staged.Length);
        for (int i = 0; i < need - 1; i++) frame.OnTileLoaded(sink.IdOf(new TileKey(OsmV2, staged[i].Id)), 256, 256, 60);
        frame.Tick(48 + MapFrame.SwapTimeoutMs);
        await Assert.That(sink.Swaps.Count).IsEqualTo(0);
        frame.OnTileLoaded(sink.IdOf(new TileKey(OsmV2, staged[need - 1].Id)), 256, 256, 48 + MapFrame.SwapTimeoutMs);
        frame.Tick(64 + MapFrame.SwapTimeoutMs);
        await Assert.That(sink.Swaps).IsEquivalentTo([(Osm, OsmV2)], CollectionOrdering.Matching);
    }

    [Test]
    public async Task CoverageOf_AChartShowingNothingHere_IsOne()
    {
        var r = new FrameRig();
        r.Frame.AddChart(3, new ChartTileSource("deep", 14, 18, 0), 1, "deep");
        r.Tick();
        await Assert.That(r.Chart(3).Selection.Visible.Length).IsEqualTo(0);
        await Assert.That(r.Frame.CoverageOf(3)).IsEqualTo(1.0);
        await Assert.That(r.Frame.CoverageOf(Osm)).IsEqualTo(0.0);
        await Assert.That(r.Frame.CoverageOf(99)).IsNull();
    }

    [Test]
    public async Task SwapChecks_RunOnRepliesAndOnceAtTheDeadline_NotPerFrame()
    {
        var r = new FrameRig();
        r.Tick();
        r.LoadVisible(Osm);
        r.Tick();
        var v2 = r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Tick(); // first selection: one check
        long checks = r.Frame.SwapCheckCount;
        for (int i = 0; i < 100; i++) r.Tick();
        await Assert.That(r.Frame.SwapCheckCount).IsEqualTo(checks);
        r.Load(new TileKey(OsmV2, v2.Selection.Visible[0].Id));
        r.Tick();
        await Assert.That(r.Frame.SwapCheckCount).IsEqualTo(checks + 1);
        r.Now += MapFrame.SwapTimeoutMs;
        for (int i = 0; i < 100; i++) r.Tick();
        await Assert.That(r.Frame.SwapCheckCount).IsEqualTo(checks + 2);
    }

    [Test]
    public async Task ReplaceSource_ARetryInFlightAgain_HoldsTheSwap()
    {
        // A staged tile in backoff, then retried: until it answers, the
        // staged chart is not complete.
        var r = new FrameRig();
        r.Tick();
        r.LoadVisible(Osm);
        r.Tick();
        var v2 = r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Tick();
        var tiles = v2.Selection.Visible.ToArray();
        for (int i = 1; i < tiles.Length; i++) r.Load(new TileKey(OsmV2, tiles[i].Id));
        var last = new TileKey(OsmV2, tiles[0].Id);
        r.Frame.OnTileFailed(r.Sink.IdOf(last), 503, r.Now);
        r.Now = r.Frame.NextWakeMs!.Value;
        r.Tick();
        await Assert.That(r.Frame.InFlightTiles).IsGreaterThan(0);
        r.Tick();
        await Assert.That(r.Sink.Swaps.Count).IsEqualTo(0);
        r.Load(last);
        r.Tick();
        await Assert.That(r.Sink.Swaps).IsEquivalentTo([(Osm, OsmV2)], CollectionOrdering.Matching);
    }

    [Test]
    public async Task RemoveChart_WithTheStagedHandle_RemovesBoth()
    {
        // The facade may already hold the new handle: removing by it must
        // not leave the old chart drawing.
        var r = new FrameRig();
        r.Tick();
        r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Sink.Clear();
        await Assert.That(r.Frame.RemoveChart(OsmV2)).IsTrue();
        await Assert.That(r.Sink.SourcesRemoved).IsEquivalentTo([OsmV2, Osm], CollectionOrdering.Matching);
        await Assert.That(r.Frame.Charts.Select(c => c.Source)).IsEquivalentTo([Seamark], CollectionOrdering.Matching);
        await Assert.That(r.Frame.IsSwapPending).IsFalse();
    }

    [Test]
    public async Task ReplaceSource_SameEdition_StartsFromTheDrawnChartsCap()
    {
        // The old URLs proved native z12 missing (cap 11). The same edition
        // at new URLs is asked for z11 again; new metadata is passed
        // explicitly when an edition's metadata changes.
        var cam = new MapCamera(1024, 768);
        cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        var sink = new RecordingSink();
        var frame = new MapFrame(cam, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3), sink, gridPhaseMs: 0);
        var chart = frame.AddChart(Osm, new ChartTileSource("survey", 1, 12, 2), 1, "survey");
        frame.Tick(16);
        frame.OnTileFailed(sink.IdOf(new TileKey(Osm, chart.Selection.Visible[0].Id)), 404, 16);
        frame.OnTileFailed(sink.IdOf(new TileKey(Osm, chart.Selection.Visible[1].Id)), 404, 16);
        await Assert.That(chart.Chart.MaxNativeZoom).IsEqualTo(11);
        var next = frame.ReplaceSource(Osm, OsmV2, "survey-v2", 16);
        await Assert.That(next.Chart.MaxNativeZoom).IsEqualTo(11);
        var edition = frame.ReplaceSource(Osm, OsmV3, "survey-2027", 16, new ChartTileSource("survey", 1, 14, 2));
        await Assert.That(edition.Chart.MaxNativeZoom).IsEqualTo(14);
        await Assert.That(next.Rings).IsEqualTo(1);
        // Rings set while staged are kept for the swap.
        next.Rings = 2;
        await Assert.That(next.Rings).IsEqualTo(2);
        frame.Tick(32);
        await Assert.That(next.Selection.Ring.Length).IsEqualTo(0);
    }

    [Test]
    public async Task ReplaceSource_ADownshiftedChartsRepublish_Swaps()
    {
        // The chart declares native z18; the server stops at z15; the view
        // is at z17. The drawn chart downshifted 18 -> 15 and is fully
        // loaded. A same-edition republish must ask for z15 and swap; from
        // the declared z18 it would ask for z17 (404s that its calibrator
        // never counts, z17 not being its cap) and stall.
        var cam = new MapCamera(1024, 768);
        cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 18, 0);
        var sink = new RecordingSink();
        var frame = new MapFrame(cam, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3), sink, gridPhaseMs: 0);
        var chart = frame.AddChart(Osm, new ChartTileSource("harbour", 1, 18, 3), 1, "harbour");
        double now = 16;
        frame.Tick(now);
        for (int guard = 0; chart.Selection.TileZoom > 15; guard++)
        {
            if (guard == 10) throw new InvalidOperationException($"no downshift below z{chart.Selection.TileZoom}");
            var v = chart.Selection.Visible.ToArray();
            frame.OnTileFailed(sink.IdOf(new TileKey(Osm, v[0].Id)), 404, now);
            frame.OnTileFailed(sink.IdOf(new TileKey(Osm, v[1].Id)), 404, now);
            frame.Tick(now += 16);
        }
        cam.SetZoom(17);
        frame.Tick(now += 16);
        await Assert.That(chart.Selection.TileZoom).IsEqualTo(15);
        foreach (var t in chart.Selection.Visible.ToArray()) frame.OnTileLoaded(sink.IdOf(new TileKey(Osm, t.Id)), 256, 256, now);
        frame.Tick(now += 16);
        await Assert.That(frame.CoverageOf(Osm)).IsEqualTo(1.0);
        var next = frame.ReplaceSource(Osm, OsmV2, "harbour-v2", now);
        frame.Tick(now += 16);
        await Assert.That(next.Selection.TileZoom).IsEqualTo(15);
        foreach (var t in next.Selection.Visible.ToArray()) frame.OnTileLoaded(sink.IdOf(new TileKey(OsmV2, t.Id)), 256, 256, now);
        frame.Tick(now += 16);
        await Assert.That(sink.Swaps).IsEquivalentTo([(Osm, OsmV2)], CollectionOrdering.Matching);
    }

    [Test]
    public async Task ReplaceSource_HiddenAtThisZoom_SwapsOnItsFirstSelection()
    {
        var r = new FrameRig();
        r.Tick();
        r.Sink.Clear();
        // The replacement only shows from z14: nothing to wait for here.
        r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now, new ChartTileSource("osm", 14, 18, 0));
        r.Tick();
        await Assert.That(r.Sink.Swaps).IsEquivalentTo([(Osm, OsmV2)], CollectionOrdering.Matching);
        await Assert.That(r.Sink.Draws).IsEquivalentTo([OsmV2], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Offline_AStagedSwap_StallsAtTheDeadline_AndNotOnceTheLinkIsBack()
    {
        // A forecast step staged as the link drops: every staged tile
        // fails once with status 0, which takes the frame offline. Nothing
        // can load until the link returns, so it is stalled at the
        // deadline, though no tile failed StallAfterFailures times.
        var r = new FrameRig();
        r.Tick();
        r.LoadVisible(Osm);
        r.LoadVisible(Seamark);
        r.Tick();
        var v2 = r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Sink.Clear();
        r.Tick();
        foreach (var (id, _) in r.Sink.Requests.ToList()) r.Frame.OnTileFailed(id, 0, r.Now);
        r.Tick();
        await Assert.That(r.Frame.IsOffline(Osm)).IsTrue();
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsFalse();
        r.Now += MapFrame.SwapTimeoutMs;
        r.Tick();
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsTrue();
        await Assert.That(r.Sink.Swaps.Count).IsEqualTo(0);
        // Back online: the waits are due again, so it may still complete.
        r.Frame.OnNetworkOnline(r.Now);
        r.Tick();
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsFalse();
        await Assert.That(r.Sink.Requests.Count(q => q.Key.Source == OsmV2)).IsGreaterThanOrEqualTo(2 * v2.Selection.Visible.Length);
    }

    [Test]
    public async Task Offline_EnteredThroughAnotherChart_StallsAStagedSwapPastItsDeadline()
    {
        // The staged tiles answer 503 (the server is up), and past the
        // deadline the swap is not stalled: they may still load. Then the
        // link drops, shown by the other chart's ring requests: nothing
        // can load any more, and the swap is stalled without a staged reply.
        var r = new FrameRig();
        r.Tick();
        r.LoadVisible(Osm);
        r.LoadVisible(Seamark);
        var ring = r.Sink.Requests.Where(q => q.Key.Source == Seamark && r.Frame.StateOf(q.Key) == TileState.Pending).ToList();
        r.Tick();
        r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Sink.Clear();
        r.Tick();
        void FailStaged()
        {
            foreach (var (id, _) in r.Sink.Requests.Where(q => q.Key.Source == OsmV2).ToList()) r.Frame.OnTileFailed(id, 503, r.Now);
            r.Sink.Clear();
        }
        FailStaged();
        r.Now += MapFrame.SwapTimeoutMs;
        r.Tick();
        FailStaged();
        r.Tick();
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsFalse();
        await Assert.That(ring.Count).IsGreaterThanOrEqualTo(MapFrame.OfflineAfterFailures);
        foreach (var (id, _) in ring.Take(MapFrame.OfflineAfterFailures)) r.Frame.OnTileFailed(id, 0, r.Now);
        await Assert.That(r.Frame.IsOffline(Osm)).IsTrue();
        r.Tick();
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsTrue();
    }

    [Test]
    public async Task Offline_AStagedTileStillInFlight_IsNotAStall()
    {
        // Five staged tiles fail with status 0 (the origin goes offline);
        // the others were sent before and are still in flight, so they may
        // load: past the deadline the swap is not stalled.
        var r = new FrameRig();
        r.Tick();
        r.LoadVisible(Osm);
        r.LoadVisible(Seamark);
        r.Tick();
        r.Frame.ReplaceSource(Osm, OsmV2, "v2", r.Now);
        r.Sink.Clear();
        r.Tick();
        var staged = r.Sink.Requests.Where(q => q.Key.Source == OsmV2).ToList();
        foreach (var (id, _) in staged.Take(MapFrame.OfflineAfterFailures)) r.Frame.OnTileFailed(id, 0, r.Now);
        await Assert.That(r.Frame.IsOffline(OsmV2)).IsTrue();
        r.Now += MapFrame.SwapTimeoutMs;
        r.Tick();
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsFalse();
        // Once those fail too, nothing can load: stalled.
        foreach (var (id, _) in staged.Skip(MapFrame.OfflineAfterFailures)) r.Frame.OnTileFailed(id, 0, r.Now);
        r.Tick();
        await Assert.That(r.Frame.IsSwapStalled(Osm)).IsTrue();
    }

    [Test]
    public async Task Origins_AStagedSwap_StallsOnlyByItsOwnOrigin()
    {
        // The drawn chart's server is offline; its republish is on another
        // server, which is up: its tiles are requested, and failing with
        // 503 past the deadline they are not a stall (they may still load).
        var cam = new MapCamera(1024, 768);
        cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
        var sink = new RecordingSink();
        var frame = new MapFrame(cam, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3), sink, gridPhaseMs: 0);
        frame.AddChart(Osm, new ChartTileSource("chart", 1, 18, 0), 1, "https://a.example/{z}/{x}/{y}.png");
        frame.Tick(16);
        foreach (var (id, _) in sink.Requests.ToList()) frame.OnTileFailed(id, 0, 20);
        sink.Clear();
        await Assert.That(frame.IsOffline(Osm)).IsTrue();
        var next = frame.ReplaceSource(Osm, OsmV2, "https://b.example/{z}/{x}/{y}.png", 32);
        frame.Tick(48);
        await Assert.That(frame.IsOffline(OsmV2)).IsFalse();
        await Assert.That(sink.Requests.Count(q => q.Key.Source == OsmV2)).IsEqualTo(next.Selection.Visible.Length);
        void Fail503()
        {
            foreach (var (id, _) in sink.Requests.Where(q => q.Key.Source == OsmV2).ToList()) frame.OnTileFailed(id, 503, 60);
            sink.Clear();
        }
        Fail503();
        frame.Tick(48 + MapFrame.SwapTimeoutMs);
        Fail503();
        frame.Tick(64 + MapFrame.SwapTimeoutMs);
        await Assert.That(frame.IsSwapStalled(Osm)).IsFalse();
        await Assert.That(frame.IsOffline(99)).IsFalse();
    }
}
