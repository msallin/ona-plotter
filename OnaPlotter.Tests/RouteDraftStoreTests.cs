using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="RouteDraftStore"/>'s round-trip + null-degrade
/// contract, and which drafts it offers. Backed by an in-memory
/// <see cref="IKeyValueStore"/> fake; the production wiring uses the localStorage-backed
/// implementation but the JS round-trip isn't part of this layer's
/// contract - it's a transparent passthrough for any string.
/// </summary>
public class RouteDraftStoreTests
{
    /// <summary>Two tabs may use it at once; like localStorage it does one
    /// step at a time.</summary>
    private sealed class TabStorage : IKeyValueStore
    {
        private readonly Lock _step = new();
        private readonly Dictionary<string, string> _d = [];
        /// <summary>When set, reads wait for it.</summary>
        public TaskCompletionSource? Answers { get; init; }
        public IReadOnlyCollection<string> Keys { get { lock (_step) return [.. _d.Keys]; } }
        public async Task<string?> GetAsync(string key, CancellationToken ct = default)
        {
            string? value;
            lock (_step) value = _d.GetValueOrDefault(key);
            if (Answers is { } answers) await answers.Task;
            return value;
        }
        public Task SetAsync(string key, string value, CancellationToken ct = default)
        { lock (_step) _d[key] = value; return Task.CompletedTask; }
        public Task RemoveAsync(string key, CancellationToken ct = default)
        { lock (_step) _d.Remove(key); return Task.CompletedTask; }
        public Task<bool> ReplaceIfEqualsAsync(string key, string? expected, string? value, CancellationToken ct = default)
        {
            lock (_step)
            {
                if (_d.GetValueOrDefault(key) != expected) return Task.FromResult(false);
                if (value is null) _d.Remove(key);
                else _d[key] = value;
                return Task.FromResult(true);
            }
        }
    }

    /// <summary>What two tabs know of each other.</summary>
    private sealed class Tabs : ITabHolds
    {
        public Tabs? Other { get; set; }
        private string[] _held = [];
        public Task SetHeldAsync(string[] ids) { _held = ids; return Task.CompletedTask; }
        public Task<string[]> HeldElsewhereAsync() => Task.FromResult(Other?._held ?? []);
    }

    private static RouteDraft NewDraft(int wpCount = 3) => new(
        RouteId: "route-abc",
        Name: "Test passage",
        Coords: Enumerable.Range(0, wpCount)
            .Select(i => new[] { 47.4 + i * 0.01, 8.5 + i * 0.01 })
            .ToArray(),
        SavedAtIso: "2026-04-25T12:00:00Z",
        Id: "edit-1");

    /// <summary>The only kept draft, or null when there is none.</summary>
    private static async Task<RouteDraft?> LoadOneAsync(RouteDraftStore store) => (await store.LoadAsync()).SingleOrDefault();

    [Test]
    public async Task WithoutADraft_ThereIsNone()
    {
        // Pristine localStorage: nothing to restore. The startup
        // prompt skips silently in this case.
        var store = new RouteDraftStore(new TabStorage(), new Tabs());
        await Assert.That(await LoadOneAsync(store)).IsNull();
    }

    [Test]
    public async Task SaveThenLoad_Roundtrips_AllFields()
    {
        // Round-trip every field on the record. JsonPropertyName
        // attributes pin the wire format; this catches a future
        // rename that would silently break drafts saved by older
        // builds.
        var store = new RouteDraftStore(new TabStorage(), new Tabs());
        var draft = NewDraft();
        await store.SaveAsync(draft);

        var loaded = await LoadOneAsync(store);

        await Assert.That(loaded).IsNotNull();
        await Assert.That(loaded!.RouteId).IsEqualTo("route-abc");
        await Assert.That(loaded.Name).IsEqualTo("Test passage");
        await Assert.That(loaded.Coords.Length).IsEqualTo(3);
        await Assert.That(loaded.Coords[0][0]).IsEqualTo(47.4);
        await Assert.That(loaded.Coords[0][1]).IsEqualTo(8.5);
        await Assert.That(loaded.SavedAtIso).IsEqualTo("2026-04-25T12:00:00Z");
        await Assert.That(loaded.Id).IsEqualTo("edit-1");
    }

    [Test]
    public async Task SaveThenLoad_Roundtrips_PointMetaAndDescription()
    {
        // An imported PredictWind route mid-edit: the per-point
        // descriptions and the route description must survive a
        // failed save + reload.
        var store = new RouteDraftStore(new TabStorage(), new Tabs());
        var draft = NewDraft() with
        {
            PointMeta = [new RoutePointMeta(null, "2026-12-15 16:00"), null, new RoutePointMeta("Buoy A", null)],
            Description = "ECMWF route",
        };
        await store.SaveAsync(draft);

        var loaded = await LoadOneAsync(store);

        await Assert.That(loaded!.Description).IsEqualTo("ECMWF route");
        await Assert.That(loaded.PointMeta!.Length).IsEqualTo(3);
        await Assert.That(loaded.PointMeta[0]!.Name).IsNull();
        await Assert.That(loaded.PointMeta[0]!.Description).IsEqualTo("2026-12-15 16:00");
        await Assert.That(loaded.PointMeta[1]).IsNull();
        await Assert.That(loaded.PointMeta[2]!.Name).IsEqualTo("Buoy A");
    }

    [Test]
    public async Task LoadAsync_PointMetaLengthMismatch_DropsMetaKeepsCoords()
    {
        var store = new RouteDraftStore(new TabStorage(), new Tabs());
        await store.SaveAsync(NewDraft(3) with { PointMeta = [new RoutePointMeta(null, "x")] });

        var loaded = await LoadOneAsync(store);

        await Assert.That(loaded!.Coords.Length).IsEqualTo(3);
        await Assert.That(loaded.PointMeta).IsNull();
    }

    [Test]
    public async Task ClearAsync_AfterSave_RemovesEntry()
    {
        var store = new RouteDraftStore(new TabStorage(), new Tabs());
        await store.SaveAsync(NewDraft());
        await Assert.That(await LoadOneAsync(store)).IsNotNull();

        await store.ClearAsync("edit-1");

        await Assert.That(await LoadOneAsync(store)).IsNull();
    }

    [Test]
    public async Task SaveAsync_TwiceForOneEdit_LatestWins()
    {
        var store = new RouteDraftStore(new TabStorage(), new Tabs());
        await store.SaveAsync(NewDraft());
        await store.SaveAsync(NewDraft() with { Name = "Updated" });

        await Assert.That((await LoadOneAsync(store))!.Name).IsEqualTo("Updated");
    }

    [Test]
    public async Task DraftsOfTwoEdits_AreBothKept_AndClearingOneLeavesTheOther()
    {
        var store = new RouteDraftStore(new TabStorage(), new Tabs());
        await store.SaveAsync(NewDraft());
        await store.SaveAsync(NewDraft() with { Id = "edit-2" });
        await store.ClearAsync("edit-3");

        string?[] kept = [.. (await store.LoadAsync()).Select(d => d.Id)];
        await Assert.That(kept.SequenceEqual(["edit-1", "edit-2"])).IsTrue();

        await store.ClearAsync("edit-1");
        await Assert.That((await LoadOneAsync(store))!.Id).IsEqualTo("edit-2");
    }

    [Test]
    public async Task ADraftStoredAlone_LoadsBesideANewOne_AndCanBeCleared()
    {
        // Written by a build that kept one draft and gave it no id, point
        // names or description. Such a build must not find the list where it
        // looks: it would take it for a malformed draft and write over it.
        var kv = new TabStorage();
        await kv.SetAsync(RouteDraftStore.SingleDraftKey,
            """{"routeId":"r1","name":"Old","coords":[[47.4,8.5],[47.5,8.6]],"savedAt":"2026-04-25T12:00:00Z"}""");
        var store = new RouteDraftStore(kv, new Tabs());
        await store.SaveAsync(NewDraft());

        await Assert.That(kv.Keys).IsEquivalentTo(new[] { "route.drafts.v2" });
        var loaded = await store.LoadAsync();
        string?[] kept = [.. loaded.Select(d => d.Name)];
        await Assert.That(kept.SequenceEqual(["Old", "Test passage"])).IsTrue();
        await Assert.That((loaded[0].PointMeta, loaded[0].Description, loaded[0].SentCoords)).IsEqualTo((null, null, null));

        await store.ClearAsync(null);
        await Assert.That((await LoadOneAsync(store))!.Name).IsEqualTo("Test passage");
    }

    [Test]
    public async Task AMalformedDraft_DoesNotTakeTheOthersWithIt()
    {
        var kv = new TabStorage();
        await kv.SetAsync(RouteDraftStore.StorageKey, """
            [{"name":"Bad","coords":"none","savedAt":""},
             {"name":"Good","coords":[[47.4,8.5],[47.5,8.6]],"savedAt":"2026-04-25T12:00:00Z","id":"g"}]
            """);

        await Assert.That((await LoadOneAsync(new RouteDraftStore(kv, new Tabs())))!.Name).IsEqualTo("Good");
        await Assert.That((await kv.GetAsync(RouteDraftStore.StorageKey))!).DoesNotContain("Bad");
    }

    [Test]
    public async Task MalformedJson_IsDropped()
    {
        // localStorage tampering, browser-extension corruption, or
        // a future schema bump that broke backward compat. Don't
        // crash; treat as "no draft".
        var kv = new TabStorage();
        await kv.SetAsync(RouteDraftStore.StorageKey, "{ this is not valid json");
        var store = new RouteDraftStore(kv, new Tabs());

        await Assert.That(await LoadOneAsync(store)).IsNull();
        await Assert.That(kv.Keys).IsEmpty();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    public async Task ADraftWithoutALine_IsDropped(int points)
    {
        var store = new RouteDraftStore(new TabStorage(), new Tabs());
        await store.SaveAsync(NewDraft(points));

        await Assert.That(await LoadOneAsync(store)).IsNull();
    }

    [Test]
    public async Task TheOpenedRoute_Roundtrips_AndOneThatCannotBeDrawnReadsAsUnknown()
    {
        var store = new RouteDraftStore(new TabStorage(), new Tabs());
        await store.SaveAsync(NewDraft() with
        {
            OpenedName = "Run",
            OpenedCoords = [[47.4, 8.5], [47.5, 8.6]],
            SentCoords = [[[91, 8.5]], [[47.4, 8.5], [47.5, 8.7]]],
            WritesName = true,
            WritesCoords = true,
            NewRoute = new NewRouteDraft("n1", [new SentRoute("Dash", [[91, 8.5]]), new SentRoute("Run", [[47.4, 8.5], [47.5, 8.7]])], true),
        });
        var kept = (await LoadOneAsync(store))!;
        await Assert.That((kept.OpenedName, kept.OpenedCoords![1][1])).IsEqualTo(("Run", 8.6));
        await Assert.That((kept.SentCoords!.Length, kept.SentCoords[0][1][1], kept.WritesName, kept.WritesCoords))
            .IsEqualTo((1, 8.7, true, true));
        await Assert.That((kept.NewRoute!.Id, kept.NewRoute.Sent.Single().Name, kept.NewRoute.Sent[0].Coords[1][1], kept.NewRoute.IsOriginalLost))
            .IsEqualTo(("n1", "Run", 8.7, true));

        await store.SaveAsync(NewDraft() with { OpenedCoords = [[91, 8.5]] });
        await Assert.That((await LoadOneAsync(store))!.OpenedCoords).IsNull();
    }

    [Test]
    public async Task ADraftWhoseSaveIsUnderWay_IsNotOffered_ButKept()
    {
        var store = new RouteDraftStore(new TabStorage(), new Tabs());
        await store.SaveAsync(NewDraft());
        var first = store.Hold("edit-1");
        using (store.Hold("edit-1"))
        {
            first.Dispose();
            first.Dispose();
            await Assert.That(await store.LoadAsync()).IsEmpty();
        }

        await Assert.That((await LoadOneAsync(store))!.Id).IsEqualTo("edit-1");
    }

    [Test]
    [Arguments("edit-1")]
    [Arguments(null)]
    public async Task ADraftWhoseEditIsOpenInAnotherTab_IsNotOffered_UntilItCloses(string? id)
    {
        var kv = new TabStorage();
        Tabs first = new(), second = new() { Other = first };
        RouteDraftStore opened = new(kv, first), starting = new(kv, second);
        await opened.SaveAsync(NewDraft() with { Id = id });
        await opened.SaveAsync(NewDraft() with { Id = "edit-2" });

        using (opened.Hold(id))
            await Assert.That((await LoadOneAsync(starting))!.Id).IsEqualTo("edit-2");

        await Assert.That((await starting.LoadAsync()).Count).IsEqualTo(2);
    }

    [Test]
    public async Task ChangesFromTwoTabsAtOnce_AreAllKept()
    {
        var kv = new TabStorage { Answers = new() };
        RouteDraftStore store = new(kv, new Tabs()), other = new(kv, new Tabs());
        Task[] changes = [store.SaveAsync(NewDraft()), other.SaveAsync(NewDraft() with { Id = "edit-2" }), store.ClearAsync("edit-1")];
        kv.Answers.SetResult();
        await Task.WhenAll(changes);

        await Assert.That((await LoadOneAsync(store))!.Id).IsEqualTo("edit-2");
    }

    [Test]
    public async Task OfTwoTabsThatOfferADraft_OneGetsIt()
    {
        var kv = new TabStorage();
        Tabs first = new(), second = new() { Other = first };
        RouteDraftStore a = new(kv, first), b = new(kv, second);
        await a.SaveAsync(NewDraft());
        RouteDraft offeredByA = (await LoadOneAsync(a))!, offeredByB = (await LoadOneAsync(b))!;

        using (var taken = await a.TakeAsync(offeredByA))
        {
            await Assert.That(taken).IsNotNull();
            await Assert.That(await b.TakeAsync(offeredByB)).IsNull();
            await Assert.That(await b.LoadAsync()).IsEmpty();
        }

        // Kept after all, it is offered again, and can be taken.
        using var later = await b.TakeAsync((await LoadOneAsync(b))!);
        await Assert.That(later).IsNotNull();
    }

    [Test]
    [Arguments(91.0, 8.5)]
    [Arguments(47.4, 541.0)]
    public async Task ADraftWithAPointOffTheChart_IsDropped(double lat, double lon)
    {
        // Restored it would leave the helm with a route that is not drawn.
        var store = new RouteDraftStore(new TabStorage(), new Tabs());
        await store.SaveAsync(NewDraft() with { Coords = [[47.4, 8.5], [lat, lon]] });

        await Assert.That(await LoadOneAsync(store)).IsNull();
    }

    [Test]
    // 1e400 reads as infinity: the line would vanish or lose its shape
    [Arguments("""{"routeId":"r","name":"n","coords":[[1e400,8.5],[47.4,8.5]],"savedAt":"2026-04-25T12:00:00Z"}""")]
    // one value instead of two
    [Arguments("""{"routeId":"r","name":"n","coords":[[47.4],[47.5,8.6]],"savedAt":"2026-04-25T12:00:00Z"}""")]
    public async Task ADraftWithAnUnusablePoint_IsDropped(string stored)
    {
        var kv = new TabStorage();
        await kv.SetAsync(RouteDraftStore.SingleDraftKey, stored);
        var store = new RouteDraftStore(kv, new Tabs());
        await Assert.That(await LoadOneAsync(store)).IsNull();
    }

    /// <summary>The storage may hold anything.</summary>
    [Test]
    [Arguments("null")]
    [Arguments("""{"name":"n","savedAt":"2026-04-25T12:00:00Z","id":"e"}""")]
    public async Task ADraftWithoutPoints_IsDropped(string stored)
    {
        var kv = new TabStorage();
        await kv.SetAsync(RouteDraftStore.SingleDraftKey, stored);

        await Assert.That(await LoadOneAsync(new RouteDraftStore(kv, new Tabs()))).IsNull();
    }

    [Test]
    [Arguments("""{"id":"","sent":[]}""", null)]
    [Arguments("""{"id":"made"}""", null)]
    [Arguments("""{"id":"made","sent":[null,{"coords":[[1,2],[3,4]]},{"name":"a"},{"name":"b","coords":[[1,2],[3,400000]]},{"name":"c","coords":[[1,2],[3,4]]}]}""", "c")]
    public async Task OfTheSavesADraftRemembers_OnlyWholeOnesComeBack(string newRoute, string? names)
    {
        var kv = new TabStorage();
        await kv.SetAsync(RouteDraftStore.SingleDraftKey,
            $$"""{"name":"n","coords":[[47,8],[47.1,8]],"savedAt":"2026-04-25T12:00:00Z","id":"e","sentCoords":[null,[[1,2],[3,4]]],"newRoute":{{newRoute}}}""");

        var loaded = await LoadOneAsync(new RouteDraftStore(kv, new Tabs()));

        await Assert.That(loaded!.SentCoords!.Length).IsEqualTo(1);
        await Assert.That(loaded.NewRoute is { } made ? string.Join(',', made.Sent.Select(s => s.Name)) : null).IsEqualTo(names);
    }

    [Test]
    public async Task ADraftAtThePolesOrOverTheDateline_Loads()
    {
        // The longitude goes on beyond 180 on a chart that was panned over
        // the dateline.
        var store = new RouteDraftStore(new TabStorage(), new Tabs());
        var ok = NewDraft() with
        {
            Coords = [[-90.0, -181.0], [90.0, 200.0]],
        };
        await store.SaveAsync(ok);
        var loaded = await LoadOneAsync(store);
        await Assert.That(loaded).IsNotNull();
        await Assert.That(loaded!.Coords.Length).IsEqualTo(2);
    }

    [Test]
    public async Task LoadAsync_NewRouteDraft_WithNullRouteId_Roundtrips()
    {
        // Fresh-route drafts (never-saved-before) carry null
        // RouteId. JsonPropertyName + nullable ref must round-trip
        // null cleanly so the restore path can decide between
        // "edit existing" and "create new".
        var store = new RouteDraftStore(new TabStorage(), new Tabs());
        await store.SaveAsync(NewDraft() with { RouteId = null });

        var loaded = await LoadOneAsync(store);

        await Assert.That(loaded).IsNotNull();
        await Assert.That(loaded!.RouteId).IsNull();
    }
}
