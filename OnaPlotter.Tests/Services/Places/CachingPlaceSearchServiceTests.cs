using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services.Places;

namespace OnaPlotter.Tests.Services.Places;

/// <summary>
/// Pins the cache-then-fetch decorator: cache hit short-circuits
/// the inner provider, cache miss calls inner + populates, empty
/// queries are no-ops.
/// </summary>
public class CachingPlaceSearchServiceTests
{
    private sealed class CountingInner : IPlaceSearchService
    {
        public int CallCount { get; private set; }
        public IReadOnlyList<PlaceResult> NextResults { get; set; } = [];
        public Exception? Fail { get; set; }
        public Task<IReadOnlyList<PlaceResult>> SearchAsync(string query, CancellationToken ct = default)
        {
            CallCount++;
            return Fail is null ? Task.FromResult(NextResults) : Task.FromException<IReadOnlyList<PlaceResult>>(Fail);
        }
    }

    private static (CachingPlaceSearchService svc, CountingInner inner, PlaceSearchCache cache) New(
        Func<(double Lat, double Lon)?>? selfPosition = null)
    {
        var kv = new InMemoryKv();
        var cache = new PlaceSearchCache(kv, NullLogger<PlaceSearchCache>.Instance);
        var inner = new CountingInner();
        var svc = new CachingPlaceSearchService(inner, cache, selfPosition ?? (() => null));
        return (svc, inner, cache);
    }

    private static PlaceResult Pl(string name) => new(name, name, 0, 0, PlaceSource.Photon);

    [Test]
    public async Task Empty_Query_Short_Circuits()
    {
        var (svc, inner, _) = New();
        var results = await svc.SearchAsync("   ");
        await Assert.That(results.Count).IsEqualTo(0);
        await Assert.That(inner.CallCount).IsEqualTo(0);
    }

    [Test]
    public async Task First_Call_Hits_Inner_And_Populates_Cache()
    {
        var (svc, inner, cache) = New();
        inner.NextResults = new[] { Pl("Berlin"), Pl("Berlin Wall") };

        var first = await svc.SearchAsync("Berlin");
        await Assert.That(first.Count).IsEqualTo(2);
        await Assert.That(inner.CallCount).IsEqualTo(1);
        // Cache populated.
        await Assert.That(await cache.TryGetAsync("Berlin", null)).IsNotNull();
    }

    [Test]
    public async Task Repeat_Call_Hits_Cache_Not_Inner()
    {
        var (svc, inner, _) = New();
        inner.NextResults = new[] { Pl("Berlin") };

        await svc.SearchAsync("Berlin");
        await svc.SearchAsync("Berlin");
        await svc.SearchAsync("BERLIN");
        await svc.SearchAsync(" berlin ");

        await Assert.That(inner.CallCount).IsEqualTo(1);
    }

    [Test]
    public async Task Empty_Inner_Result_Does_Not_Populate_Cache()
    {
        var (svc, inner, cache) = New();
        inner.NextResults = Array.Empty<PlaceResult>();

        await svc.SearchAsync("zzzzz");
        await Assert.That(inner.CallCount).IsEqualTo(1);
        // Empty result not cached -> next call hits inner again.
        await svc.SearchAsync("zzzzz");
        await Assert.That(inner.CallCount).IsEqualTo(2);
        await Assert.That(await cache.TryGetAsync("zzzzz", null)).IsNull();
    }

    private sealed class GivingUpKv : InMemoryKv
    {
        public override Task SetAsync(string key, string value, CancellationToken ct = default) =>
            Task.FromCanceled(new CancellationToken(canceled: true));
    }

    [Test]
    public async Task AWriteThatTheStorageGivesUp_StillBringsTheAnswer()
    {
        var inner = new CountingInner { NextResults = [Pl("Berlin")] };
        var cache = new PlaceSearchCache(new GivingUpKv(), NullLogger<PlaceSearchCache>.Instance);
        var svc = new CachingPlaceSearchService(inner, cache, () => null);

        var found = await svc.SearchAsync("Berlin");

        await Assert.That(found.Single().Name).IsEqualTo("Berlin");
    }

    // A degree of latitude is 60 nautical miles.
    [Test]
    [Arguments(40.0, 40.8, 1)] // 48 nm
    [Arguments(40.0, 42.5, 2)] // 150 nm
    [Arguments(null, 42.5, 1)] // stored without a fix
    [Arguments(40.0, null, 1)] // asked without a fix
    public async Task AnAnswerFromFarAway_IsSearchedForAgain(double? searchedAt, double? askedAt, int searches)
    {
        double? boat = searchedAt;
        var (svc, inner, _) = New(() => boat is { } lat ? (lat, 3.0) : null);
        inner.NextResults = [Pl("San Juan")];
        await svc.SearchAsync("San Juan");

        boat = askedAt;
        await svc.SearchAsync("San Juan");

        await Assert.That(inner.CallCount).IsEqualTo(searches);
    }

    [Test]
    public async Task TheSearchFromFarAway_TakesTheOldAnswersPlace()
    {
        double lat = 40;
        var (svc, inner, _) = New(() => (lat, 3.0));
        inner.NextResults = [Pl("the old coast's")];
        await svc.SearchAsync("Port");
        lat = 45;
        inner.NextResults = [Pl("the new coast's")];
        await svc.SearchAsync("Port");

        var again = await svc.SearchAsync("Port");

        await Assert.That(again.Single().Name).IsEqualTo("the new coast's");
        await Assert.That(inner.CallCount).IsEqualTo(2);
    }

    // Offline, the online services find nothing.
    [Test]
    public async Task AnAnswerFromFarAway_StandsWhenNothingElseIsFound()
    {
        double lat = 40;
        var (svc, inner, cache) = New(() => (lat, 3.0));
        inner.NextResults = [Pl("Mindelo")];
        await svc.SearchAsync("Mindelo");
        lat = 42.5;
        inner.NextResults = [];

        var found = await svc.SearchAsync("Mindelo");

        await Assert.That(found.Single().Name).IsEqualTo("Mindelo");
        await Assert.That(inner.CallCount).IsEqualTo(2);
        await Assert.That((await cache.TryGetAsync("Mindelo", null))!.Value.Results.Single().Name).IsEqualTo("Mindelo");
    }

    [Test]
    public async Task AnAnswerFromFarAway_StandsWhenTheSearchFaults_AndTheFaultIsLogged()
    {
        double lat = 40;
        var log = new RecordingLogger<PlaceSearchCache>();
        var inner = new CountingInner { NextResults = [Pl("Mindelo")] };
        var svc = new CachingPlaceSearchService(inner, new PlaceSearchCache(new InMemoryKv(), log), () => (lat, 3.0));
        await svc.SearchAsync("Mindelo");
        lat = 42.5;
        inner.Fail = new InvalidOperationException("boom");

        var found = await svc.SearchAsync("Mindelo");

        await Assert.That(found.Single().Name).IsEqualTo("Mindelo");
        await Assert.That(log.Entries.Single().Exception).IsSameReferenceAs(inner.Fail);
    }

    [Test]
    public async Task ACancel_EndsTheSearch_ThoughAnAnswerFromFarAwayIsStored()
    {
        double lat = 40;
        var (svc, inner, _) = New(() => (lat, 3.0));
        inner.NextResults = [Pl("Mindelo")];
        await svc.SearchAsync("Mindelo");
        lat = 42.5;
        inner.Fail = new OperationCanceledException();

        await Assert.That(async () => await svc.SearchAsync("Mindelo", new CancellationToken(canceled: true)))
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task AFaultWithNothingStored_IsTheCallersToHandle()
    {
        var (svc, inner, _) = New();
        inner.Fail = new InvalidOperationException("boom");

        await Assert.That(async () => await svc.SearchAsync("Mindelo")).Throws<InvalidOperationException>();
    }
}
