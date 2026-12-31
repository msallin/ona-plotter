using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Pois;

namespace OnaPlotter.Tests.Services.Pois;

/// <summary>
/// Cache contract: id-keyed merge, removal of what is gone, bbox + category query, FIFO trim,
/// hydrate-from-storage round-trip. localStorage is faked with an
/// in-memory dictionary so the cache logic can be exercised without
/// JS interop.
/// </summary>
public class MarinePoiCacheTests
{
    private static MarinePoi P(string id, double lat, double lon,
        MarinePoiCategory cat = MarinePoiCategory.Marina,
        DateTime? lastSeen = null)
        => new(
            Id: id,
            Lat: lat,
            Lon: lon,
            Categories: [cat],
            Name: id,
            Tags: new Dictionary<string, string>(),
            LastSeenUtc: lastSeen ?? new DateTime(2026, 5, 7, 12, 0, 0, DateTimeKind.Utc));

    private static IReadOnlySet<MarinePoiCategory> Cat(params MarinePoiCategory[] cats)
        => new HashSet<MarinePoiCategory>(cats);

    private static (MarinePoiCache cache, InMemoryKv kv) NewCache()
    {
        var kv = new InMemoryKv();
        return (NewCache(kv), kv);
    }

    private static MarinePoiCache NewCache(IKeyValueStore kv, TimeProvider? time = null) =>
        new(kv, NullLogger<MarinePoiCache>.Instance, time ?? TestClock.New());

    /// <summary>Merges POIs of an answer that removes nothing.</summary>
    private static Task<bool> Add(MarinePoiCache cache, IReadOnlyList<MarinePoi> pois) =>
        cache.MergeAsync(new(pois, Complete: false), Box, Cat());

    private static readonly GeoBounds Box = new(South: 40, West: -74, North: 41, East: -73);

    /// <summary>What the cache holds after a fetch of <paramref name="box"/>
    /// for marinas and harbours that found only "n-new".</summary>
    private static async Task<IEnumerable<string>> HeldAfterAFetchAsync(
        MarinePoiCache cache, GeoBounds box, bool complete = true)
    {
        await cache.MergeAsync(
            new([P("n-new", (box.South + box.North) / 2, box.West)], complete), box,
            Cat(MarinePoiCategory.Marina, MarinePoiCategory.Harbour));
        return (await cache.SnapshotAsync()).Keys.Where(id => id != "n-new");
    }

    [Test]
    [Arguments(true, new[] { "n-outside", "n-fuel", "n-marina-fuel" })]
    [Arguments(false, new[] { "n-marina", "n-both", "n-outside", "n-fuel", "n-marina-fuel" })]
    public async Task WhatACompleteAnswerNoLongerHas_IsGone(bool complete, string[] held)
    {
        var (cache, _) = NewCache();
        await Add(cache,
        [
            P("n-marina", 40.5, -73.5),
            P("n-both", 40.5, -73.5) with { Categories = [MarinePoiCategory.Marina, MarinePoiCategory.Harbour] },
            P("n-outside", 41.5, -73.5),
            // Not asked for, so not missing.
            P("n-fuel", 40.5, -73.5, MarinePoiCategory.Fuel),
            P("n-marina-fuel", 40.5, -73.5) with { Categories = [MarinePoiCategory.Fuel, MarinePoiCategory.Marina] },
        ]);

        await Assert.That(await HeldAfterAFetchAsync(cache, Box, complete)).IsEquivalentTo(held);
    }

    [Test]
    public async Task AnAreaWithNothingLeft_IsEmptied_AndThatIsStored()
    {
        var (cache, kv) = NewCache();
        await Add(cache, [P("n1", 40.5, -73.5)]);
        await cache.FlushAsync();

        await cache.MergeAsync(new([], Complete: true), Box, Cat(MarinePoiCategory.Marina));
        await cache.FlushAsync();

        await Assert.That(await NewCache(kv).SnapshotAsync()).IsEmpty();
    }

    // At 60 degrees north 0.02 degrees of latitude are 0.04 of longitude.
    [Test]
    [Arguments(60.03, 10.5, true)]
    [Arguments(60.01, 10.5, false)]
    [Arguments(60.99, 10.5, false)]
    [Arguments(60.5, 10.05, true)]
    [Arguments(60.5, 10.03, false)]
    [Arguments(60.5, 10.95, true)]
    [Arguments(60.5, 10.97, false)]
    public async Task AnOutlineNearTheEdge_IsKept_ForTheAnswerMayMissIt(double lat, double lon, bool gone)
    {
        // The box may lie inside a large marina and not touch its outline.
        var (cache, _) = NewCache();
        await Add(cache, [P("w1", lat, lon), P("r1", lat, lon), P("n1", lat, lon)]);

        var held = await HeldAfterAFetchAsync(cache, new(60, 10, 61, 11));

        await Assert.That(held).IsEquivalentTo(gone ? (string[])[] : ["w1", "r1"]);
    }

    [Test]
    public async Task ABoxTooSmallForAnyOutline_RemovesNodesOnly()
    {
        var (cache, _) = NewCache();
        await Add(cache, [P("w1", 40.5, -73.5), P("n1", 40.5, -73.5), P("w-far", 40.5, 100)]);

        var held = await HeldAfterAFetchAsync(cache, new(40, -73.51, 41, -73.49));

        await Assert.That(held).IsEquivalentTo(["w1", "w-far"]);
    }

    [Test]
    [Arguments(179, 181)]
    [Arguments(179, -179)]
    [Arguments(-181, -179)]
    public async Task ABoxAcrossTheAntimeridian_RemovesOnBothSides(double west, double east)
    {
        var (cache, _) = NewCache();
        await Add(cache,
        [
            P("w-west", 40.5, 179.5), P("w-east", 40.5, -179.5), P("w-on-it", 40.5, 180),
            P("n-far", 40.5, 0), P("n-before", 40.5, 178.9), P("n-after", 40.5, -178.9),
        ]);

        var held = await HeldAfterAFetchAsync(cache, new(40, west, 41, east));

        await Assert.That(held).IsEquivalentTo(["n-far", "n-before", "n-after"]);
    }

    [Test]
    public async Task Empty_Query_Returns_Empty()
    {
        var (cache, _) = NewCache();
        var hits = await cache.QueryAsync(0, 0, 90, 90, Cat(MarinePoiCategory.Marina));
        await Assert.That(hits.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Merge_Then_Query_Returns_Inside_Bbox()
    {
        var (cache, _) = NewCache();
        await Add(cache, new[]
        {
            P("n1", 40.5, -73.5, MarinePoiCategory.Marina),
            // Outside the test bbox: to the east, the north and the south.
            P("n2", 50.0, 10.0, MarinePoiCategory.Marina),
            P("n3", 41.5, -73.5, MarinePoiCategory.Marina),
            P("n4", 39.5, -73.5, MarinePoiCategory.Marina),
        });

        var hits = await cache.QueryAsync(40, -74, 41, -73, Cat(MarinePoiCategory.Marina));
        await Assert.That(hits.Count).IsEqualTo(1);
        await Assert.That(hits[0].Id).IsEqualTo("n1");
    }

    [Test]
    [Arguments(179, 181)]
    [Arguments(179, -179)]
    [Arguments(-181, -179)]
    public async Task Query_AcrossTheAntimeridian_FindsBothSides(double west, double east)
    {
        var (cache, _) = NewCache();
        await Add(cache,
            [
            P("w", 40, 179.5, MarinePoiCategory.Marina),
            P("e", 40, -179.5, MarinePoiCategory.Marina),
            P("far", 40, 0, MarinePoiCategory.Marina),
        ]);

        var hits = await cache.QueryAsync(39, west, 41, east, Cat(MarinePoiCategory.Marina));

        await Assert.That(hits.Select(p => p.Id)).IsEquivalentTo(["w", "e"]);
    }

    [Test]
    public async Task Query_FiltersByCategory()
    {
        // Cache holds two POIs in the same bbox but different
        // categories; query mask only includes one.
        var (cache, _) = NewCache();
        await Add(cache, new[]
        {
            P("n1", 40.5, -73.5, MarinePoiCategory.Marina),
            P("n2", 40.6, -73.6, MarinePoiCategory.Fuel),
        });

        var hits = await cache.QueryAsync(40, -74, 41, -73, Cat(MarinePoiCategory.Marina));
        await Assert.That(hits.Count).IsEqualTo(1);
        await Assert.That(hits[0].Id).IsEqualTo("n1");
    }

    [Test]
    [Arguments(new[] { MarinePoiCategory.Harbour }, 1)]
    [Arguments(new[] { MarinePoiCategory.Marina }, 1)]
    [Arguments(new[] { MarinePoiCategory.Marina, MarinePoiCategory.Harbour }, 1)]
    [Arguments(new[] { MarinePoiCategory.Fuel }, 0)]
    public async Task Query_FindsAPoiByAnyOfItsCategories(MarinePoiCategory[] ticked, int expected)
    {
        var (cache, _) = NewCache();
        await Add(cache,
            [P("n1", 40.5, -73.5) with { Categories = [MarinePoiCategory.Marina, MarinePoiCategory.Harbour] }]);

        var hits = await cache.QueryAsync(40, -74, 41, -73, Cat(ticked));

        await Assert.That(hits.Count).IsEqualTo(expected);
    }

    [Test]
    public async Task Query_NoCategories_Returns_Empty()
    {
        // Master gate: zero categories enabled = nothing to draw.
        var (cache, _) = NewCache();
        await Add(cache, [P("n1", 40.5, -73.5)]);
        var hits = await cache.QueryAsync(40, -74, 41, -73, Cat());
        await Assert.That(hits.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Merge_BumpsLastSeen_OnRevisit()
    {
        // Re-seeing a POI in a fresh fetch must bump LastSeenUtc;
        // otherwise FIFO eviction would drop popular haunts that
        // happen to have been first-seen long ago.
        var (cache, _) = NewCache();
        var t1 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 5, 7, 0, 0, 0, DateTimeKind.Utc);
        await Add(cache, [P("n1", 40.5, -73.5, lastSeen: t1)]);
        await Add(cache, [P("n1", 40.5, -73.5, lastSeen: t2)]);

        var snap = await cache.SnapshotAsync();
        await Assert.That(snap["n1"].LastSeenUtc).IsEqualTo(t2);
    }

    [Test]
    public async Task Persist_Then_Reload_Roundtrips()
    {
        // Cache is the offline lifeline. A fresh instance reading the
        // same KV store must recover the prior fetch's POIs.
        var kv = new InMemoryKv();
        {
            var cache = NewCache(kv);
            await Add(cache, new[]
            {
                P("n1", 40.5, -73.5, MarinePoiCategory.Marina),
                P("w2", 41.0, -73.0, MarinePoiCategory.Fuel),
            });
            await cache.FlushAsync();
        }
        // Second instance: simulates a page reload.
        var fresh = NewCache(kv);
        var hits = await fresh.QueryAsync(40, -74, 42, -73, Cat(
            MarinePoiCategory.Marina, MarinePoiCategory.Fuel));
        await Assert.That(hits.Count).IsEqualTo(2);
    }

    [Test]
    public async Task FifoTrim_DropsOldest()
    {
        // Force-evict by writing more than MaxEntries with distinct
        // LastSeenUtc; the oldest must be the casualty. Tested by
        // crafting a tiny synthetic overflow; production Cap is much
        // larger but the algorithm is the same.
        // Strategy: write exactly MaxEntries+1 entries, distinct ids
        // and ascending timestamps. The earliest-stamped one drops.
        var (cache, _) = NewCache();
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var batch = new List<MarinePoi>();
        for (int i = 0; i <= MarinePoiCache.MaxEntries; i++)
        {
            batch.Add(P($"n{i}", 40.0, -73.5, lastSeen: t0.AddSeconds(i)));
        }
        await Add(cache, batch);

        var snap = await cache.SnapshotAsync();
        await Assert.That(snap.Count).IsEqualTo(MarinePoiCache.MaxEntries);
        // n0 had the smallest timestamp; it must be the one evicted.
        await Assert.That(snap.ContainsKey("n0")).IsFalse();
        await Assert.That(snap.ContainsKey($"n{MarinePoiCache.MaxEntries}")).IsTrue();
    }

    [Test]
    public async Task SteadyMerges_AreWrittenTogether_AfterTheFirstOnesDelay()
    {
        var kv = new RecordingKv();
        var time = TestClock.New();
        var cache = NewCache(kv, time);
        for (int i = 0; i < 3; i++)
        {
            await Add(cache, [P($"n{i}", 40.5, -73.5)]);
            // In memory at once.
            await Assert.That((await cache.SnapshotAsync()).Count).IsEqualTo(i + 1);
            await Assert.That(kv.Writes).IsEmpty();
            time.Advance(MarinePoiCache.PersistDelay / 3);
        }

        await Assert.That(kv.Writes.Count).IsEqualTo(1);
        await Assert.That((await NewCache(kv).SnapshotAsync()).Count).IsEqualTo(3);

        // Nothing is left to write, until the next change.
        time.Advance(MarinePoiCache.PersistDelay);
        await Assert.That(kv.Writes.Count).IsEqualTo(1);
        await Add(cache, [P("n3", 40.5, -73.5)]);
        time.Advance(MarinePoiCache.PersistDelay);
        await Assert.That(kv.Writes.Count).IsEqualTo(2);
    }

    [Test]
    public async Task TheSamePoisAgain_AreNotWritten_UntilTheStoredSightingIsADayOld()
    {
        var kv = new RecordingKv();
        var cache = NewCache(kv);
        var first = new DateTime(2026, 5, 7, 12, 0, 0, DateTimeKind.Utc);
        await Add(cache, [Tagged(first)]);
        await cache.FlushAsync();

        // Every sighting is close to the one before it, not to the stored one.
        foreach (double hours in (double[])[0.1, 12, 24])
        {
            await Add(cache, [Tagged(first.AddHours(hours))]);
            await cache.FlushAsync();
            await Assert.That(kv.Writes.Count).IsEqualTo(1);
        }
        await Add(cache, [Tagged(first.AddHours(25))]);
        await cache.FlushAsync();
        await Assert.That(kv.Writes.Count).IsEqualTo(2);

        // That is the stored one now, also after a reload.
        var reloaded = NewCache(kv);
        foreach (var each in (MarinePoiCache[])[cache, reloaded])
        {
            await Add(each, [Tagged(first.AddHours(49))]);
            await each.FlushAsync();
        }
        await Assert.That(kv.Writes.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ACompleteAnswerThatChangesNothing_IsNotWritten()
    {
        var kv = new RecordingKv();
        var cache = NewCache(kv);
        var answer = new MarinePoiAnswer([P("n1", 40.5, -73.5)], Complete: true);
        await cache.MergeAsync(answer, Box, Cat(MarinePoiCategory.Marina));
        await cache.FlushAsync();

        await cache.MergeAsync(answer, Box, Cat(MarinePoiCategory.Marina));
        await cache.FlushAsync();

        await Assert.That(kv.Writes.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Query_FindsWhatLiesOnTheEdge()
    {
        var (cache, _) = NewCache();
        await Add(cache, [P("n-south", 40, -73.5), P("n-north", 41, -73.5)]);

        var hits = await cache.QueryAsync(40, -74, 41, -73, Cat(MarinePoiCategory.Marina));

        await Assert.That(hits.Select(poi => poi.Id)).IsEquivalentTo(["n-south", "n-north"]);
    }

    // The query writes the box with six decimals: no closer to it can a node be told gone.
    [Test]
    public async Task ANodeJustFarEnoughInsideTheBox_IsGone()
    {
        var (cache, _) = NewCache();
        await Add(cache, [P("n1", 40.5, -73.5)]);

        var held = await HeldAfterAFetchAsync(cache, new(40.5 - 1e-6, -74, 40.5 + 1e-6, -73));

        await Assert.That(held).IsEmpty();
    }

    private static MarinePoi Tagged(DateTime lastSeen) => P("n1", 40.5, -73.5, lastSeen: lastSeen) with
    {
        Tags = new Dictionary<string, string> { ["phone"] = "1", ["fee"] = "yes" },
    };

    public static IEnumerable<Func<MarinePoi>> Changes()
    {
        var poi = Tagged(TestClock.FixedUtcNow);
        yield return () => poi with { Lat = 40.6 };
        yield return () => poi with { Lon = -73.6 };
        yield return () => poi with { Name = "New name" };
        yield return () => poi with { Categories = [MarinePoiCategory.Marina, MarinePoiCategory.Pier] };
        yield return () => poi with { Tags = new Dictionary<string, string> { ["phone"] = "1" } };
        yield return () => poi with { Tags = new Dictionary<string, string> { ["phone"] = "2", ["fee"] = "yes" } };
        yield return () => poi with { Tags = new Dictionary<string, string> { ["phone"] = "1", ["name"] = "yes" } };
    }

    [Test]
    [MethodDataSource(nameof(Changes))]
    public async Task AChangedPoi_IsWritten(MarinePoi changed)
    {
        var kv = new RecordingKv();
        var cache = NewCache(kv);
        await Add(cache, [Tagged(changed.LastSeenUtc)]);
        await cache.FlushAsync();

        await Add(cache, [changed]);
        await cache.FlushAsync();

        await Assert.That(kv.Writes.Count).IsEqualTo(2);
    }

    [Test]
    public async Task WhatAFullStorageRefused_IsWrittenWithTheNextFlush()
    {
        var kv = new RefusingKv { Refuses = true };
        var cache = NewCache(kv);
        await Add(cache, [P("n1", 40.5, -73.5)]);
        await cache.FlushAsync();
        await Assert.That(kv.Values).IsEmpty();

        kv.Refuses = false;
        await cache.FlushAsync();

        await Assert.That((await NewCache(kv).SnapshotAsync()).Keys).IsEquivalentTo(["n1"]);
    }

    private sealed class RefusingKv : InMemoryKv
    {
        public bool Refuses { get; set; }

        public override Task SetAsync(string key, string value, CancellationToken ct = default) =>
            Refuses ? throw new JSException("QuotaExceededError") : base.SetAsync(key, value, ct);
    }

    [Test]
    public async Task FlushAsync_NoOpWhenNoDirtyData()
    {
        // Calling Flush without any prior merge shouldn't write.
        var kv = new RecordingKv();
        var cache = NewCache(kv);
        await cache.FlushAsync();
        await Assert.That(kv.Writes.Count).IsEqualTo(0);
    }

    [Test]
    public async Task DisposeAsync_WritesWhatIsPending_AndNothingAfterwards()
    {
        var kv = new RecordingKv();
        var time = TestClock.New();
        var cache = NewCache(kv, time);
        await Add(cache, [P("n1", 40.5, -73.5)]);

        await cache.DisposeAsync();
        await Assert.That(kv.Writes.Count).IsEqualTo(1);

        // The answer of a fetch that was on its way.
        await Add(cache, [P("n2", 40.5, -73.5)]);
        time.Advance(MarinePoiCache.PersistDelay);
        await cache.DisposeAsync();
        await Assert.That(kv.Writes.Count).IsEqualTo(1);
    }

    private sealed class FailingKv(Exception? onRead, Exception? onWrite) : InMemoryKv
    {
        public override Task<string?> GetAsync(string key, CancellationToken ct = default) =>
            onRead is null ? base.GetAsync(key, ct) : throw onRead;

        public override Task SetAsync(string key, string value, CancellationToken ct = default) =>
            onWrite is null ? base.SetAsync(key, value, ct) : throw onWrite;
    }

    [Test]
    public async Task AStorageThatCannotBeRead_StartsEmpty_AndTakesWhatComes()
    {
        var cache = NewCache(new FailingKv(new JSException("SecurityError"), null));

        await Add(cache, [P("n1", 40.5, -73.5)]);

        await Assert.That((await cache.SnapshotAsync()).Keys).IsEquivalentTo(["n1"]);
    }

    [Test]
    public async Task DisposeAsync_DoesNotThrow_WhenThePageIsGone()
    {
        var cache = NewCache(new FailingKv(null, new JSDisconnectedException("gone")));
        await Add(cache, [P("n1", 40.5, -73.5)]);

        await cache.DisposeAsync();

        await Assert.That((await cache.SnapshotAsync()).Keys).IsEquivalentTo(["n1"]);
    }

    [Test]
    public async Task Load_DropsWhatTheChartCouldNotDraw()
    {
        var (cache, kv) = NewCache();
        kv.Values[MarinePoiCache.StorageKey] = """
            [
              {"Id":"n1","Lat":40.5,"Lon":-73.5,"Categories":[1],"tags":{},"LastSeenUtc":"2026-05-07T12:00:00Z"},
              null,
              {"Id":" ","Lat":40.5,"Lon":-73.5,"Categories":[1],"tags":{},"LastSeenUtc":"2026-05-07T12:00:00Z"},
              {"Id":"n2","Lat":200.0,"Lon":-73.5,"Categories":[1],"tags":{},"LastSeenUtc":"2026-05-07T12:00:00Z"},
              {"Id":"n4","Lat":40.5,"Lon":-73.5,"tags":{},"LastSeenUtc":"2026-05-07T12:00:00Z"},
              {"Id":"n5","Lat":40.5,"Lon":-73.5,"Categories":[],"tags":{},"LastSeenUtc":"2026-05-07T12:00:00Z"},
              {"Id":"n6","Lat":40.5,"Lon":-73.5,"Categories":[1],"LastSeenUtc":"2026-05-07T12:00:00Z"}
            ]
            """;

        await Assert.That((await cache.SnapshotAsync()).Keys).IsEquivalentTo(["n1"]);
    }

    [Test]
    [Arguments("not json {{{")]
    [Arguments("null")]
    public async Task Load_OfAnUnreadableStore_StartsEmpty(string stored)
    {
        var (cache, kv) = NewCache();
        kv.Values[MarinePoiCache.StorageKey] = stored;
        await Assert.That(await cache.SnapshotAsync()).IsEmpty();
    }

    [Test]
    public async Task Load_RemovesTheEarlierVersionsStore()
    {
        var (cache, kv) = NewCache();
        kv.Values[MarinePoiCache.OutdatedStorageKey] = "[]";
        await cache.SnapshotAsync();
        await Assert.That(kv.Values).IsEmpty();
    }
}
