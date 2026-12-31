using OnaPlotter.Engine;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="TileRetryPolicy"/> on its own: the transient ladder and its
/// cap onto the grid, the Freshness refresh ladder, the wake grid's maths
/// (<see cref="TileRetryPolicy.GridDue"/>, <see cref="TileRetryPolicy.GridDueFrom"/>),
/// the due bound, the network-online pull-in and forgetting what left the
/// retained set. The behaviour through the frame is in
/// <see cref="MapFrameRetryTests"/>.
/// </summary>
public class TileRetryPolicyTests
{
    private const int Origin = 0;
    private static readonly TileKey A = new(1, new TileId(12, 2000, 1500));
    private static readonly TileKey B = new(1, new TileId(12, 2001, 1500));

    private static (TileRetryPolicy Policy, TileCache Cache) Make(double phase = 0)
    {
        var cache = new TileCache(new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 3));
        // Both tiles retained, so nothing is forgotten unless a test says so.
        cache.Retain([A, B]);
        return (new TileRetryPolicy(cache, phase), cache);
    }

    private static double DueOf(TileRetryPolicy policy, TileKey key) => policy.TryGet(key, out var r) ? r.DueMs : double.NaN;

    [Test]
    [Arguments(-1.0)]
    [Arguments(TileRetryPolicy.RefreshMaxMs)]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task GridPhase_OutsideZeroToRefreshMax_Throws(double phase)
    {
        var cache = new TileCache(new TileBudget(TileBudget.StandardTileBytes, 1.0, 3));
        await Assert.That(() => new TileRetryPolicy(cache, phase)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task GridPhase_Null_DrawsOneInRange()
    {
        var cache = new TileCache(new TileBudget(TileBudget.StandardTileBytes, 1.0, 3));
        var phases = Enumerable.Range(0, 8).Select(_ => new TileRetryPolicy(cache, null).GridPhaseMs).ToArray();
        await Assert.That(phases.All(p => p >= 0 && p < TileRetryPolicy.RefreshMaxMs)).IsTrue();
        await Assert.That(phases.Distinct().Count()).IsGreaterThan(1);
        // Over the whole range: devices reloaded together are seconds apart.
        await Assert.That(phases.Max()).IsGreaterThan(TileRetryPolicy.RetryBaseMs);
        await Assert.That(new TileRetryPolicy(cache, 0).GridPhaseMs).IsEqualTo(0.0);
    }

    [Test]
    public async Task Transient_DoublesFromItsOwnTime_ThenGoesOntoTheGrid()
    {
        // Failures at 100 ms each: 1, 2, 4, 8, 16 s after the failure, then
        // the next 30 s grid point (phase 7 s: 7 s, 37 s ...).
        var (policy, _) = Make(phase: 7000);
        double[] expected = [1100, 2100, 4100, 8100, 16_100, 7000, 7000];
        foreach (double due in expected)
        {
            policy.OnTransientFailure(A, Origin, 100);
            await Assert.That(DueOf(policy, A)).IsEqualTo(due);
        }
        policy.TryGet(A, out var retry);
        await Assert.That(policy.Count).IsEqualTo(1);
        await Assert.That(retry.Attempts).IsEqualTo(7);
        await Assert.That(retry.Refreshes).IsEqualTo(0);
        await Assert.That(retry.Origin).IsEqualTo(Origin);
    }

    [Test]
    public async Task NotFound_Visible_IsFailed_ARingOneIsPending_AndNeitherWaitsForACoverageSource()
    {
        var (policy, _) = Make();
        policy.OnTransientFailure(A, Origin, 100);
        policy.OnNotFound(A, visible: true, freshness: false, Origin, 200);
        policy.OnNotFound(B, visible: false, freshness: true, Origin, 200);
        await Assert.That(policy.StateOf(A)).IsEqualTo(TileState.Failed);
        await Assert.That(policy.StateOf(B)).IsEqualTo(TileState.Pending);
        await Assert.That(policy.TryGetNotFound(B, out bool visible) && !visible).IsTrue();
        // The 404 ended A's transient wait; a ring 404 gets no refresh.
        await Assert.That(policy.Count).IsEqualTo(0);
        policy.ForgetNotFound(B);
        await Assert.That(policy.TryGetNotFound(B, out _)).IsFalse();
    }

    [Test]
    public async Task Refresh_BacksOffPer404_ToEightMinutes_AndATransientFailureKeepsItsLevel()
    {
        // Phase 0, every 404 at 0: each is due one interval on (30, 60,
        // 120, 240, 480, 480 s), the first grid point of its interval.
        var (policy, _) = Make();
        const double now = 0;
        foreach (double interval in new double[] { 30_000, 60_000, 120_000, 240_000, 480_000, 480_000 })
        {
            policy.OnNotFound(A, visible: true, freshness: true, Origin, now);
            await Assert.That(DueOf(policy, A)).IsEqualTo(interval);
        }
        // A transient failure of the refresh: same level, same grid.
        policy.OnTransientFailure(A, Origin, now);
        policy.TryGet(A, out var retry);
        await Assert.That(retry.Refreshes).IsEqualTo(6);
        await Assert.That(retry.Attempts).IsEqualTo(1);
        await Assert.That(retry.DueMs).IsEqualTo(now + TileRetryPolicy.RefreshMaxMs);
        // A load resets it all.
        policy.OnLoaded(A);
        await Assert.That(policy.TryGet(A, out _)).IsFalse();
        await Assert.That(policy.TryGetNotFound(A, out _)).IsFalse();
        policy.OnNotFound(A, visible: true, freshness: true, Origin, now);
        await Assert.That(DueOf(policy, A)).IsEqualTo(now + TileRetryPolicy.RefreshBaseMs);
    }

    [Test]
    [Arguments(0.0, 100.0, 30_000.0, 30_000.0)]
    [Arguments(0.0, 30_000.0, 30_000.0, 60_000.0)]
    [Arguments(7000.0, 100.0, 30_000.0, 7000.0)]
    [Arguments(7000.0, 7000.0, 30_000.0, 37_000.0)]
    [Arguments(7000.0, -50_000.0, 30_000.0, -23_000.0)]
    [Arguments(250_000.0, 1_000_000.0, 480_000.0, 1_210_000.0)]
    public async Task GridDue_IsTheNextGridPointStrictlyAfterNow(double phase, double now, double interval, double expected)
    {
        var (policy, _) = Make(phase);
        await Assert.That(policy.GridDue(now, interval)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(30_000.0, 45_000.0, 60_000.0, 60_000.0)]
    [Arguments(61_000.0, 45_000.0, 60_000.0, 120_000.0)]
    [Arguments(30_000.0, 30_000.0, 30_000.0, 60_000.0)]
    [Arguments(10_000.0, 45_000.0, 30_000.0, 60_000.0)]
    // Within the rounding tolerance of a grid point that is now.
    [Arguments(60_000.00001, 60_000.0, 30_000.0, 90_000.0)]
    public async Task GridDueFrom_IsAtOrAfterTheEarliest_AndAfterNow(double earliest, double now, double interval, double expected)
    {
        var (policy, _) = Make();
        await Assert.That(policy.GridDueFrom(earliest, now, interval)).IsEqualTo(expected);
    }

    [Test]
    public async Task GridDueFrom_AnEarliestJustBelowAGridPoint_StaysOnIt()
    {
        // A probe sent at its grid point may round a hair below it.
        var (policy, _) = Make(phase: 0.1);
        double earliest = 0.1 + 2 * 30_000 - 1e-7;
        await Assert.That(policy.GridDueFrom(earliest, 40_000, 30_000)).IsEqualTo(0.1 + 2 * 30_000);
    }

    [Test]
    public async Task TakeDue_SkipsTheInFlight_AndMovesTheBoundToTheEarliestNotYetDue()
    {
        var (policy, _) = Make();
        await Assert.That(policy.MayBeDue(1e12)).IsFalse();
        policy.OnTransientFailure(A, Origin, 0);   // due 1 s
        policy.OnTransientFailure(B, Origin, 0);
        policy.OnTransientFailure(B, Origin, 0);   // due 2 s
        await Assert.That(policy.MayBeDue(999)).IsFalse();
        await Assert.That(policy.MayBeDue(1000)).IsTrue();
        var due = policy.TakeDue(1000, []).ToArray();
        await Assert.That(due).IsEquivalentTo([A]);
        await Assert.That(policy.MayBeDue(1999)).IsFalse();
        await Assert.That(policy.MayBeDue(2000)).IsTrue();
        // A probe in flight before it was due: not taken, but in the bound, so
        // it is asked again should the probe be lost.
        await Assert.That(policy.TakeDue(1500, [B]).ToArray()).IsEquivalentTo([A]);
        await Assert.That(policy.MayBeDue(2000)).IsTrue();
        // Due and in flight: neither taken nor in the bound.
        await Assert.That(policy.TakeDue(5000, [A, B]).Length).IsEqualTo(0);
        await Assert.That(policy.MayBeDue(1e12)).IsFalse();
    }

    [Test]
    public async Task PullTransientIn_MakesEveryTransientWaitDueNow_ButNotARefresh()
    {
        var (policy, _) = Make();
        policy.OnTransientFailure(A, Origin, 0);
        policy.OnNotFound(B, visible: true, freshness: true, Origin, 0);
        policy.PullTransientIn(500);
        await Assert.That(DueOf(policy, A)).IsEqualTo(500.0);
        await Assert.That(DueOf(policy, B)).IsEqualTo(30_000.0);
        await Assert.That(policy.MayBeDue(500)).IsTrue();
        // Nothing to pull in leaves the bound alone.
        var (idle, _) = Make();
        idle.PullTransientIn(500);
        await Assert.That(idle.MayBeDue(500)).IsFalse();
    }

    [Test]
    public async Task Forget_DropsWaitsAndMarksOfTilesThatLeft()
    {
        var (policy, cache) = Make();
        policy.OnTransientFailure(A, Origin, 0);
        policy.OnNotFound(B, visible: true, freshness: false, Origin, 0);
        cache.Retain([B]);
        policy.Forget(key => !cache.IsRetained(key));
        await Assert.That(policy.Count).IsEqualTo(0);
        await Assert.That(policy.StateOf(B)).IsEqualTo(TileState.Failed);
        cache.Retain([]);
        policy.Forget(key => !cache.IsRetained(key));
        await Assert.That(policy.StateOf(B)).IsEqualTo(TileState.Pending);
    }

    [Test]
    public async Task StateOf_ALoadedTileIsLoaded_WhateverItsMarks()
    {
        var (policy, cache) = Make();
        policy.OnNotFound(A, visible: true, freshness: false, Origin, 0);
        cache.Add(A, 256, 256);
        await Assert.That(policy.StateOf(A)).IsEqualTo(TileState.Loaded);
    }

    [Test]
    public async Task Forget_TakesWhatIsNamed_AndWithTheLastWaitTheBound()
    {
        var (policy, _) = Make();
        policy.OnTransientFailure(A, Origin, 0);
        policy.OnNotFound(B, visible: true, freshness: false, Origin, 0);
        policy.Forget(key => key == A);
        await Assert.That(policy.StateOf(B)).IsEqualTo(TileState.Failed);
        await Assert.That(policy.MayBeDue(1e12)).IsFalse();
        policy.Forget(_ => true);
        await Assert.That(policy.Count).IsEqualTo(0);
        await Assert.That(policy.NotFoundKeys.Count).IsEqualTo(0);
    }

    // A tile the server says it has not is no trouble; any other missing one is.
    [Test]
    public async Task HasTrouble_OfATileThatMayExist_UntilItIsAnswered()
    {
        var (policy, _) = Make();
        await Assert.That(policy.HasTrouble(A)).IsFalse();
        policy.OnTransientFailure(A, Origin, 0);
        await Assert.That(policy.HasTrouble(A)).IsTrue();
        await Assert.That(policy.HasTrouble(B)).IsFalse();
        // Its 404 brings a wait of its own.
        policy.OnNotFound(A, visible: true, freshness: true, Origin, 1000);
        await Assert.That(policy.HasTrouble(A)).IsFalse();
        policy.OnUnusable(B);
        await Assert.That(policy.HasTrouble(B)).IsTrue();
        await Assert.That(policy.StateOf(B)).IsEqualTo(TileState.Failed);
        await Assert.That(policy.TryGetNotFound(B, out bool visible) && visible).IsTrue();
    }
}
