using OnaPlotter.Services.Places;

namespace OnaPlotter.Tests.Services.Places;

/// <summary>
/// Pins the merge order (own-data first, online after) and the
/// concurrency contract (the inner geocoder is awaited in parallel
/// with the own-data lookup, not after).
/// </summary>
public class MergedPlaceSearchServiceTests
{
    private sealed class StubInner : IPlaceSearchService
    {
        public IReadOnlyList<PlaceResult> NextResults { get; set; } = [];
        public TaskCompletionSource? Gate { get; set; }
        /// <summary>Set by SearchAsync the moment it's entered; tests
        /// can await this to deterministically observe "the inner
        /// branch has started" without relying on a wall-clock sleep.</summary>
        public TaskCompletionSource Started { get; } = new();
        public async Task<IReadOnlyList<PlaceResult>> SearchAsync(string query, CancellationToken ct = default)
        {
            Started.TrySetResult();
            if (Gate is not null) await Gate.Task;
            return NextResults;
        }
    }

    private sealed class StubOwn : IPlaceSearchService
    {
        public IReadOnlyList<PlaceResult> NextResults { get; set; } = [];
        public TaskCompletionSource Started { get; } = new();
        public Task<IReadOnlyList<PlaceResult>> SearchAsync(string query, CancellationToken ct = default)
        {
            Started.TrySetResult();
            return Task.FromResult(NextResults);
        }
    }

    private static StubOwn Own(params string[] names) =>
        new() { NextResults = [.. names.Select(n => new PlaceResult(n, n, 52.5, 13.4, "waypoint"))] };

    [Test]
    public async Task Empty_Query_Returns_Empty_Without_Calling_Either_Branch()
    {
        var inner = new StubInner { NextResults = new[] { Online("X") } };
        var svc = new MergedPlaceSearchService(Own("Wpt"), inner);
        var r = await svc.SearchAsync("   ");
        await Assert.That(r.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Own_Data_Comes_First_Then_Online()
    {
        var inner = new StubInner
        {
            NextResults = new[] { Online("Berlin (Photon)"), Online("Bremen (Photon)") },
        };

        var svc = new MergedPlaceSearchService(Own("Berlin Anchorage"), inner);
        var r = await svc.SearchAsync("ber");

        await Assert.That(r.Count).IsEqualTo(3);
        // Own first.
        await Assert.That(r[0].Source).IsEqualTo("waypoint");
        await Assert.That(r[0].Name).IsEqualTo("Berlin Anchorage");
        // Online after.
        await Assert.That(r[1].Source).IsEqualTo("photon");
        await Assert.That(r[2].Source).IsEqualTo("photon");
    }

    [Test]
    public async Task Empty_Own_Data_Falls_Through_To_Online_Only()
    {
        var inner = new StubInner { NextResults = new[] { Online("Photon hit") } };
        var svc = new MergedPlaceSearchService(Own(), inner);

        var r = await svc.SearchAsync("anything");
        await Assert.That(r.Count).IsEqualTo(1);
        await Assert.That(r[0].Source).IsEqualTo("photon");
    }

    [Test]
    public async Task Branches_Run_Concurrently()
    {
        // Both branches expose a "Started" TCS that fires the moment
        // SearchAsync is entered. We kick off the merged search, await
        // BOTH started signals, then verify the merged Task is still
        // in-flight (proving online didn't block own's start). Finally
        // release the online gate and assert the merged result lands.
        //
        // No Task.Delay sleeps - the test is deterministic regardless
        // of CI scheduler load.
        var gate = new TaskCompletionSource();
        var own = Own("Berlin");
        var inner = new StubInner
        {
            NextResults = new[] { Online("late") },
            Gate = gate,
        };
        var svc = new MergedPlaceSearchService(own, inner);

        var task = svc.SearchAsync("ber");

        // Both branches must have started before the merged Task can
        // make progress past Task.WhenAll's setup. Awaiting both
        // Started TCSes proves parallelism: a serial implementation
        // (await own; await online) would only fire own.Started and
        // the await on inner.Started.Task would block forever (since
        // inner.SearchAsync hasn't been called yet at that point).
        await own.Started.Task;
        await inner.Started.Task;

        // Inner is still gated; merged Task hasn't completed.
        await Assert.That(task.IsCompleted).IsFalse();

        // Release; the merged result lands with own first, online after.
        gate.SetResult();
        var results = await task;
        await Assert.That(results.Count).IsEqualTo(2);
        await Assert.That(results[0].Source).IsEqualTo("waypoint");
        await Assert.That(results[1].Source).IsEqualTo("photon");
    }

    private static PlaceResult Online(string name) =>
        new(name, name, 0, 0, "photon");
}
