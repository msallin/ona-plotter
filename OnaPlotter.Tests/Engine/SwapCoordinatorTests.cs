using OnaPlotter.Engine;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="SwapCoordinator"/> on its own, over hand-set tile state: the
/// Coverage and Freshness rules, the deadline, the stall conditions, the
/// drawn / staged / queued chain, and that a check runs only when asked.
/// The swaps through the frame (sink order, cancels, queueing in time) are
/// in <see cref="MapFrameSwapTests"/>.
/// </summary>
public class SwapCoordinatorTests
{
    private const int Drawn = 1, Staged = 2, Queued = 3;

    private sealed class Rig
    {
        public MapCamera Cam { get; } = new(1024, 768);
        public TileCache Cache { get; } = new(new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3));
        public TileRetryPolicy Retries { get; }
        public OriginLinks Links { get; }
        public HashSet<TileKey> InFlight { get; } = [];
        public List<ChartTiles> Charts { get; } = [];
        public SwapCoordinator Swaps { get; }

        public Rig(SwapPolicy policy = SwapPolicy.Coverage)
        {
            Cam.JumpTo(new WorldPoint((2000 + 0.37) / 4096, (1500 + 0.41) / 4096), 12, 0);
            Retries = new TileRetryPolicy(Cache, 0);
            Links = new OriginLinks(Retries);
            Swaps = new SwapCoordinator(Charts, Cache, Retries, Links, InFlight);
            DrawnChart = Add(Drawn, policy);
            StagedChart = Add(Staged, policy);
            SwapCoordinator.Stage(DrawnChart, StagedChart, 0);
            Select();
        }

        public ChartTiles DrawnChart { get; }
        public ChartTiles StagedChart { get; }

        private ChartTiles Add(int source, SwapPolicy policy)
        {
            var chart = new ChartTiles(source, new ChartTileSource("c", 1, 18, 0), 1, "http://charts.local/{z}/{x}/{y}", policy)
            {
                Origin = Links.IdOf("http://charts.local/{z}/{x}/{y}"),
            };
            Charts.Add(chart);
            return chart;
        }

        public void Select()
        {
            foreach (var chart in Charts) chart.Update(Cam, id => Retries.StateOf(new TileKey(chart.Source, id)));
        }

        public TileKey[] Visible(ChartTiles chart) => chart.Selection.Visible.ToArray().Select(t => new TileKey(chart.Source, t.Id)).ToArray();

        public void Load(TileKey key) => Cache.Add(key, 256, 256);

        public void Load(ChartTiles chart) { foreach (var key in Visible(chart)) Load(key); }

        public void NotFound(TileKey key) => Retries.OnNotFound(key, visible: true, freshness: false, 0, 0);

        /// <summary>Asks for a check, as a reply would.</summary>
        public bool Check(double now)
        {
            StagedChart.SwapCheck = true;
            bool ready = Swaps.CheckStaged(now);
            Swaps.ClearReady();
            return ready;
        }
    }

    [Test]
    public async Task Coverage_CompleteAndCovering_IsReadyAtOnce()
    {
        var r = new Rig();
        r.Load(r.DrawnChart);
        r.Load(r.StagedChart);
        // Unasked, before the deadline: no check.
        await Assert.That(r.Swaps.CheckStaged(16)).IsFalse();
        SwapCoordinator.MarkCheck(r.StagedChart);
        await Assert.That(r.Swaps.CheckStaged(16)).IsTrue();
        await Assert.That(r.Swaps.Ready.Length).IsEqualTo(1);
        await Assert.That(ReferenceEquals(r.Swaps.Ready[0], r.StagedChart)).IsTrue();
        r.Swaps.ClearReady();
        await Assert.That(r.Swaps.Ready.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Coverage_Incomplete_WaitsForTheDeadline_ThenCoversWithFewerHoles()
    {
        // The drawn chart has half its tiles; the staged one all but one.
        var r = new Rig();
        var drawn = r.Visible(r.DrawnChart);
        var staged = r.Visible(r.StagedChart);
        for (int i = 0; i < drawn.Length / 2; i++) r.Load(drawn[i]);
        for (int i = 1; i < staged.Length; i++) r.Load(staged[i]);
        await Assert.That(r.Check(SwapCoordinator.SwapTimeoutMs - 1)).IsFalse();
        await Assert.That(r.StagedChart.Stalled).IsFalse();
        // Tile 0 is loaded on the drawn chart and pending on the staged one.
        await Assert.That(r.Check(SwapCoordinator.SwapTimeoutMs)).IsFalse();
        r.Cache.Remove(drawn[0]);
        await Assert.That(r.Check(SwapCoordinator.SwapTimeoutMs)).IsTrue();
    }

    [Test]
    public async Task Coverage_A404IsNoCoverage_FreshnessCountsItAsIn()
    {
        foreach (var policy in new[] { SwapPolicy.Coverage, SwapPolicy.Freshness })
        {
            var r = new Rig(policy);
            foreach (var key in r.Visible(r.StagedChart)) r.NotFound(key);
            await Assert.That(r.Check(16)).IsEqualTo(policy == SwapPolicy.Freshness);
            await Assert.That(r.Check(SwapCoordinator.SwapTimeoutMs)).IsEqualTo(policy == SwapPolicy.Freshness);
        }
    }

    [Test]
    public async Task Coverage_AHoleWhereTheDrawnOneHasATile_DoesNotCover_EvenWithMoreLoaded()
    {
        var r = new Rig();
        var drawn = r.Visible(r.DrawnChart);
        var staged = r.Visible(r.StagedChart);
        r.Load(drawn[0]);
        for (int i = 1; i < staged.Length; i++) r.Load(staged[i]);
        await Assert.That(r.Check(SwapCoordinator.SwapTimeoutMs)).IsFalse();
        // A 404 where the drawn one has a tile does count at one tile zoom.
        r.NotFound(staged[0]);
        await Assert.That(r.Check(SwapCoordinator.SwapTimeoutMs)).IsTrue();
    }

    [Test]
    public async Task Coverage_AtAnotherTileZoom_ComparesLoadedShares()
    {
        var r = new Rig();
        r.Load(r.DrawnChart);
        // The staged chart re-selects at z13; half its tiles load.
        r.Cam.SetZoom(13);
        r.StagedChart.Update(r.Cam, id => r.Retries.StateOf(new TileKey(Staged, id)));
        var staged = r.Visible(r.StagedChart);
        for (int i = 0; i < staged.Length / 2; i++) r.Load(staged[i]);
        await Assert.That(r.Swaps.Coverage(r.StagedChart)).IsLessThan(1.0);
        await Assert.That(r.Check(SwapCoordinator.SwapTimeoutMs)).IsFalse();
        foreach (var key in staged) r.Load(key);
        await Assert.That(r.Check(SwapCoordinator.SwapTimeoutMs)).IsTrue();
    }

    [Test]
    public async Task Coverage_OfAChartShowingNothing_IsOne()
    {
        var r = new Rig();
        r.Cam.SetViewport(0, 0, 1);
        r.Select();
        await Assert.That(r.Swaps.Coverage(r.DrawnChart)).IsEqualTo(1.0);
    }

    [Test]
    public async Task Stall_OnlyPastTheDeadline_WithNothingLeftThatCouldLoad()
    {
        var r = new Rig();
        r.Load(r.DrawnChart);
        var staged = r.Visible(r.StagedChart);
        for (int i = 1; i < staged.Length; i++) r.Load(staged[i]);
        var bad = staged[0];
        // Before the deadline: never stalled.
        r.Check(SwapCoordinator.SwapTimeoutMs - 1);
        await Assert.That(r.StagedChart.Stalled).IsFalse();
        // In flight: may still load.
        r.InFlight.Add(bad);
        r.Check(SwapCoordinator.SwapTimeoutMs);
        await Assert.That(r.StagedChart.Stalled).IsFalse();
        r.InFlight.Clear();
        // Waiting for a retry it has failed four times: may still load.
        for (int i = 0; i < SwapCoordinator.StallAfterFailures - 1; i++) r.Retries.OnTransientFailure(bad, 0, 0);
        r.Check(SwapCoordinator.SwapTimeoutMs);
        await Assert.That(r.StagedChart.Stalled).IsFalse();
        // The fifth failure: stalled.
        r.Retries.OnTransientFailure(bad, 0, 0);
        r.Check(SwapCoordinator.SwapTimeoutMs);
        await Assert.That(r.StagedChart.Stalled).IsTrue();
        await Assert.That(r.Swaps.IsStalled(Drawn)).IsTrue();
        await Assert.That(r.Swaps.IsStalled(Staged)).IsTrue();
        // It loads: the swap goes through instead.
        r.Load(bad);
        await Assert.That(r.Check(SwapCoordinator.SwapTimeoutMs)).IsTrue();
    }

    [Test]
    public async Task Stall_ByADeadLink_HoldsEveryTileNotInFlight()
    {
        var r = new Rig();
        r.Load(r.DrawnChart);
        var staged = r.Visible(r.StagedChart);
        for (int i = 0; i < OriginLinks.OfflineAfterFailures; i++) r.Links.OnZeroFailure(0, staged[0], 0);
        r.Check(SwapCoordinator.SwapTimeoutMs);
        await Assert.That(r.StagedChart.Stalled).IsTrue();
        // Its probe in flight may still answer.
        r.InFlight.Add(staged[0]);
        r.Check(SwapCoordinator.SwapTimeoutMs);
        await Assert.That(r.StagedChart.Stalled).IsFalse();
    }

    [Test]
    public async Task CheckStaged_RunsOnlyWhenAskedOrOnceAtTheDeadline()
    {
        var r = new Rig();
        r.StagedChart.SwapCheck = false;
        for (int i = 0; i < 10; i++) r.Swaps.CheckStaged(16 + i);
        await Assert.That(r.Swaps.CheckCount).IsEqualTo(0L);
        await Assert.That(r.Swaps.NextDeadlineMs()).IsEqualTo(SwapCoordinator.SwapTimeoutMs);
        r.Swaps.CheckStaged(SwapCoordinator.SwapTimeoutMs);
        r.Swaps.CheckStaged(SwapCoordinator.SwapTimeoutMs + 16);
        await Assert.That(r.Swaps.CheckCount).IsEqualTo(1L);
        await Assert.That(r.Swaps.NextDeadlineMs()).IsEqualTo(double.PositiveInfinity);
        // A reply for the drawn chart asks for one too.
        SwapCoordinator.MarkCheck(r.DrawnChart);
        r.Swaps.CheckStaged(SwapCoordinator.SwapTimeoutMs + 32);
        await Assert.That(r.Swaps.CheckCount).IsEqualTo(2L);
        r.Swaps.MarkStagedChecks();
        r.Swaps.CheckStaged(SwapCoordinator.SwapTimeoutMs + 48);
        await Assert.That(r.Swaps.CheckCount).IsEqualTo(3L);
    }

    [Test]
    public async Task TheChain_QueueStagePromoteDropUnlink()
    {
        var r = new Rig();
        await Assert.That(r.Swaps.IsPending).IsTrue();
        await Assert.That(r.Swaps.DrawnChartOf(Staged)).IsEqualTo(r.DrawnChart);
        await Assert.That(r.StagedChart.Rings).IsEqualTo(1);
        await Assert.That(r.StagedChart.Selection.Ring.Length).IsEqualTo(0);
        // A second replacement queues behind the staged one; a third takes its place.
        var queued = new ChartTiles(Queued, r.DrawnChart.Chart, 1);
        await Assert.That(SwapCoordinator.Queue(r.DrawnChart, queued)).IsTrue();
        await Assert.That(queued.IsQueued).IsTrue();
        await Assert.That(r.Swaps.DrawnChartOf(Queued)).IsEqualTo(r.DrawnChart);
        await Assert.That(SwapCoordinator.HasPending(r.DrawnChart)).IsTrue();
        // The swap: the staged chart is drawn, the queued one comes next.
        await Assert.That(SwapCoordinator.Promote(r.StagedChart)).IsEqualTo(queued);
        await Assert.That(r.StagedChart.IsStaged).IsFalse();
        await Assert.That(r.DrawnChart.ReplacedBy).IsNull();
        await Assert.That(r.DrawnChart.Queued).IsNull();
        r.Charts.Remove(r.DrawnChart);
        await Assert.That(SwapCoordinator.Queue(r.StagedChart, queued)).IsFalse();
        SwapCoordinator.Stage(r.StagedChart, queued, 500);
        r.Charts.Add(queued);
        await Assert.That(queued.IsQueued).IsFalse();
        await Assert.That(queued.SwapDeadlineMs).IsEqualTo(500 + SwapCoordinator.SwapTimeoutMs);
        // Dropping hands back the staged one; unlinking ends the chain.
        await Assert.That(SwapCoordinator.DropPending(r.StagedChart)).IsEqualTo(queued);
        SwapCoordinator.Unlink(queued);
        r.Charts.Remove(queued);
        await Assert.That(r.StagedChart.ReplacedBy).IsNull();
        await Assert.That(SwapCoordinator.HasPending(r.StagedChart)).IsFalse();
        await Assert.That(r.Swaps.IsPending).IsFalse();
        await Assert.That(r.Swaps.DrawnChartOf(99)).IsNull();
    }

    [Test]
    public async Task HotPath_ChecksAndCoverage_AllocateNothing()
    {
        var r = new Rig(SwapPolicy.Freshness);
        var staged = r.Visible(r.StagedChart);
        r.Load(staged[0]);
        void Round(double now)
        {
            r.StagedChart.SwapCheck = true;
            r.Swaps.CheckStaged(now);
            r.Swaps.ClearReady();
            r.Swaps.Coverage(r.StagedChart);
            r.Swaps.NextDeadlineMs();
            _ = r.Swaps.IsPending;
        }
        int round = 0;
        Action step = () => Round(SwapCoordinator.SwapTimeoutMs + round++);
        await Assert.That(Allocations.MinOf(step, iterations: 200)).IsEqualTo(0L);
    }
}
