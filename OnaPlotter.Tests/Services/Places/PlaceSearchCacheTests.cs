using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using OnaPlotter.Services.Places;

namespace OnaPlotter.Tests.Services.Places;

/// <summary>
/// Pins cache hit / miss / FIFO eviction. localStorage is faked
/// with an in-memory dictionary; the cache layer is then exercised
/// directly with PutAsync / TryGetAsync.
/// </summary>
public class PlaceSearchCacheTests
{
    private static (PlaceSearchCache cache, InMemoryKv kv) NewCache()
    {
        var kv = new InMemoryKv();
        var cache = new PlaceSearchCache(kv, NullLogger<PlaceSearchCache>.Instance);
        return (cache, kv);
    }

    private static PlaceResult Pl(string name, double lat = 0, double lon = 0) =>
        new(name, name, lat, lon, PlaceSource.Photon);

    [Test]
    public async Task Empty_Cache_Returns_Null_On_Miss()
    {
        var (cache, _) = NewCache();
        await Assert.That(await cache.TryGetAsync("anything", null)).IsNull();
    }

    [Test]
    public async Task Put_Then_Get_Roundtrips()
    {
        var (cache, _) = NewCache();
        await cache.PutAsync("Berlin", new[] { Pl("Berlin", 52.5, 13.4) }, null);

        var hit = await cache.TryGetAsync("Berlin", null);
        await Assert.That(hit).IsNotNull();
        var results = hit!.Value.Results;
        await Assert.That(results.Count).IsEqualTo(1);
        await Assert.That(results[0].Name).IsEqualTo("Berlin");
        await Assert.That(results[0].Lat).IsEqualTo(52.5);
    }

    [Test]
    public async Task Lookup_Is_Case_Insensitive_And_Trim_Tolerant()
    {
        var (cache, _) = NewCache();
        await cache.PutAsync("Fowl Cay", new[] { Pl("Fowl Cay") }, null);

        await Assert.That(await cache.TryGetAsync("fowl cay", null)).IsNotNull();
        await Assert.That(await cache.TryGetAsync("FOWL CAY", null)).IsNotNull();
        await Assert.That(await cache.TryGetAsync("  Fowl Cay  ", null)).IsNotNull();
    }

    [Test]
    public async Task Empty_Results_Are_Not_Cached()
    {
        // An empty hit (provider couldn't match a partial word) shouldn't
        // pin "no results" - the helm finishing the word should re-query
        // live, not return an empty cache entry.
        var (cache, kv) = NewCache();
        await cache.PutAsync("foo", Array.Empty<PlaceResult>(), null);

        await Assert.That(await cache.TryGetAsync("foo", null)).IsNull();
        await Assert.That(kv.Values.ContainsKey(PlaceSearchCache.StorageKey)).IsFalse();
    }

    [Test]
    public async Task Repeat_Put_Replaces_Same_Key()
    {
        var (cache, _) = NewCache();
        await cache.PutAsync("Berlin", new[] { Pl("Berlin v1") }, null);
        await cache.PutAsync("Berlin", new[] { Pl("Berlin v2") }, null);

        var hit = await cache.TryGetAsync("Berlin", null);
        await Assert.That(hit!.Value.Results.Single().Name).IsEqualTo("Berlin v2");
    }

    [Test]
    public async Task Eviction_Drops_Oldest_When_Cap_Exceeded()
    {
        var (cache, _) = NewCache();
        // Insert MaxEntries + 5 distinct queries; the first 5 should
        // be gone after the 25th insertion.
        for (int i = 0; i < PlaceSearchCache.MaxEntries + 5; i++)
        {
            await cache.PutAsync($"q{i}", new[] { Pl($"q{i}") }, null);
        }

        // The 5 oldest were evicted: q0..q4 should miss.
        for (int i = 0; i < 5; i++)
        {
            await Assert.That(await cache.TryGetAsync($"q{i}", null)).IsNull();
        }
        // q5..q24 should still hit.
        for (int i = 5; i < PlaceSearchCache.MaxEntries + 5; i++)
        {
            await Assert.That(await cache.TryGetAsync($"q{i}", null)).IsNotNull();
        }
    }

    [Test]
    public async Task AStoredResultOffTheGlobe_IsLeftOut()
    {
        var kv = new InMemoryKv();
        kv.Values[PlaceSearchCache.StorageKey] =
            """[{"Query":"hanko","Results":[{"Name":"Nowhere","DisplayLabel":"Nowhere","Lat":91,"Lon":22.9,"Source":"Photon"},{"Name":"Hanko","DisplayLabel":"Hanko","Lat":59.8,"Lon":22.9,"Source":"Photon"}]}]""";
        var cache = new PlaceSearchCache(kv, NullLogger<PlaceSearchCache>.Instance);

        await Assert.That((await cache.TryGetAsync("Hanko", null))!.Value.Results.Single().Name).IsEqualTo("Hanko");
    }

    [Test]
    [Arguments("1e999", "22.9")]
    [Arguments("59.8", "1e999")]
    public async Task AStoredPositionThatIsNone_CountsAsNotKnown(string lat, string lon)
    {
        var kv = new InMemoryKv();
        kv.Values[PlaceSearchCache.StorageKey] =
            """[{"Query":"hanko","Results":[{"Name":"Hanko","DisplayLabel":"Hanko","Lat":59.8,"Lon":22.9,"Source":"Photon"}],"Lat":"""
            + $"{lat},\"Lon\":{lon}}}]";
        var cache = new PlaceSearchCache(kv, NullLogger<PlaceSearchCache>.Instance);

        await Assert.That(await cache.TryGetAsync("Hanko", (0, 0))).IsNotNull();
        // The list it is in can still be written.
        await cache.PutAsync("Berlin", [Pl("Berlin")], null);
        await Assert.That(kv.Values[PlaceSearchCache.StorageKey]).Contains("hanko");
    }

    [Test]
    public async Task Persistence_Survives_New_Cache_Instance()
    {
        var kv = new InMemoryKv();
        var cache1 = new PlaceSearchCache(kv, NullLogger<PlaceSearchCache>.Instance);
        await cache1.PutAsync("Marathon", new[] { Pl("Marathon", 24.7, -81.1) }, (24.6, -81.0));

        // A second instance reading the same kv (= browser reload + same
        // localStorage) should see the entry.
        var cache2 = new PlaceSearchCache(kv, NullLogger<PlaceSearchCache>.Instance);
        var hit = await cache2.TryGetAsync("Marathon", null);
        await Assert.That(hit).IsNotNull();
        await Assert.That(hit!.Value.Results[0].Lat).IsEqualTo(24.7);
        // ... and where it was searched from.
        await Assert.That((await cache2.TryGetAsync("Marathon", (60.0, 25.0)))!.Value.IsFromFarAway).IsTrue();
    }

    [Test]
    [Arguments("photon")]
    [Arguments("Nominatim")]
    public async Task A_Stored_Source_Is_Read_By_Name_In_Either_Case(string stored)
    {
        var kv = new InMemoryKv();
        kv.Values[PlaceSearchCache.StorageKey] =
            $$$"""[{"Query":"hanko","Results":[{"Name":"Hanko","DisplayLabel":"Hanko","Lat":59.8,"Lon":22.9,"Source":"{{{stored}}}"}]}]""";
        var cache = new PlaceSearchCache(kv, NullLogger<PlaceSearchCache>.Instance);

        var hit = await cache.TryGetAsync("Hanko", null);

        await Assert.That(hit!.Value.Results.Single().Source).IsEqualTo(Enum.Parse<PlaceSource>(stored, ignoreCase: true));
    }

    [Test]
    public async Task TheEarlierVersionsAnswers_AreRemovedUnread()
    {
        var (cache, kv) = NewCache();
        kv.Values[PlaceSearchCache.OutdatedStorageKey] =
            """[{"Query":"hanko","Results":[{"Name":"Hanko","DisplayLabel":"Hanko","Lat":59.8,"Lon":22.9,"Source":"Photon"}]}]""";

        await Assert.That(await cache.TryGetAsync("Hanko", null)).IsNull();
        await Assert.That(kv.Values).IsEmpty();
    }

    private const string Hanko = """{"Name":"Hanko","DisplayLabel":"Hanko","Lat":59.8,"Lon":22.9,"Source":"Photon"}""";

    [Test]
    [Arguments("null", false)]
    [Arguments("[null]", false)]
    [Arguments("""[{"Query":" ","Results":[HANKO]}]""", false)]
    [Arguments("""[{"Query":"hanko","Results":null}]""", false)]
    [Arguments("""[{"Query":"hanko","Results":[]}]""", false)]
    [Arguments("""[{"Query":"hanko","Results":[null,HANKO]}]""", true)]
    [Arguments("""[{"Query":"hanko","Results":[{"Name":" ","DisplayLabel":"x","Lat":1,"Lon":1,"Source":"Photon"},HANKO]}]""", true)]
    [Arguments("""[{"Query":"hanko","Results":[{"Name":"x","DisplayLabel":"x","Lat":1,"Lon":1,"Source":99},HANKO]}]""", true)]
    public async Task WhatIsBrokenInTheStoredList_IsLeftOut(string stored, bool hasHanko)
    {
        var kv = new InMemoryKv();
        kv.Values[PlaceSearchCache.StorageKey] = stored.Replace("HANKO", Hanko);
        var cache = new PlaceSearchCache(kv, NullLogger<PlaceSearchCache>.Instance);

        var hit = await cache.TryGetAsync("hanko", null);

        await Assert.That(hit?.Results.Single().Name).IsEqualTo(hasHanko ? "Hanko" : null);
    }

    private sealed class BrokenKv(bool reads, bool writes) : InMemoryKv
    {
        public override Task<string?> GetAsync(string key, CancellationToken ct = default) =>
            reads ? throw new JSException("SecurityError") : base.GetAsync(key, ct);

        public override Task SetAsync(string key, string value, CancellationToken ct = default) =>
            writes ? throw new JSException("QuotaExceededError") : base.SetAsync(key, value, ct);
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task AStorageThatFails_LeavesTheCacheWorkingForThisVisit(bool reads, bool writes)
    {
        var log = new RecordingLogger<PlaceSearchCache>();
        var cache = new PlaceSearchCache(new BrokenKv(reads, writes), log);

        await cache.PutAsync("Berlin", [Pl("Berlin")], null);

        await Assert.That(await cache.TryGetAsync("Berlin", null)).IsNotNull();
        await Assert.That(log.Entries.Single().Exception).IsTypeOf<JSException>();
    }

    [Test]
    public async Task Corrupt_Storage_Degrades_To_Empty()
    {
        // localStorage tampering / schema skew shouldn't take down the
        // cache. Hydrate-time JsonException is swallowed; subsequent
        // PutAsync rebuilds the storage cleanly.
        var kv = new InMemoryKv();
        kv.Values[PlaceSearchCache.StorageKey] = "{not valid json";
        var cache = new PlaceSearchCache(kv, NullLogger<PlaceSearchCache>.Instance);

        await Assert.That(await cache.TryGetAsync("anything", null)).IsNull();

        // Subsequent put writes valid JSON.
        await cache.PutAsync("Berlin", new[] { Pl("Berlin") }, null);
        await Assert.That(await cache.TryGetAsync("Berlin", null)).IsNotNull();
        // The corrupt entry was overwritten with valid JSON.
        await Assert.That(kv.Values[PlaceSearchCache.StorageKey].StartsWith('['))
            .IsTrue();
    }
}
