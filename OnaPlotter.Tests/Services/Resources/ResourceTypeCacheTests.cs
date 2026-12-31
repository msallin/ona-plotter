using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services.Resources;

namespace OnaPlotter.Tests.Services.Resources;

/// <summary>
/// Direct tests for the generic <see cref="ResourceTypeCache{T}"/>
/// primitive that ResourceStore composes four instances of (one per
/// resource type). Pinning the primitive's behaviour separately gives
/// us early signal when a future change to the cache shape regresses
/// one of the four type-specific paths.
/// </summary>
public class ResourceTypeCacheTests
{
    private sealed record Entry(string Id, string Name);

    private static ResourceTypeCache<Entry> NewCache(string label = "test") =>
        new(label, NullLogger<ResourceTypeCache<Entry>>.Instance, (_, _) => false);

    [Test]
    public async Task Apply_Adds_Entry_And_Fires_Changed()
    {
        var cache = NewCache();
        var changed = new List<string>();
        cache.Changed += changed.Add;

        cache.Apply("a", new Entry("a", "Alpha"));

        await Assert.That(cache.Get("a")?.Name).IsEqualTo("Alpha");
        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(changed).Contains("a");
    }

    [Test]
    public async Task Apply_Updates_Existing_Entry_And_Fires_Changed_Again()
    {
        var cache = NewCache();
        cache.Apply("a", new Entry("a", "Alpha"));

        var changed = new List<string>();
        cache.Changed += changed.Add;

        cache.Apply("a", new Entry("a", "Alpha-prime"));

        await Assert.That(cache.Get("a")?.Name).IsEqualTo("Alpha-prime");
        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(changed).Contains("a");
    }

    [Test]
    public async Task Remove_Drops_Entry_And_Fires_Removed()
    {
        var cache = NewCache();
        cache.Apply("a", new Entry("a", "Alpha"));

        var removed = new List<string>();
        cache.Removed += removed.Add;

        var ok = cache.Remove("a");

        await Assert.That(ok).IsTrue();
        await Assert.That(cache.Get("a")).IsNull();
        await Assert.That(removed).Contains("a");
    }

    [Test]
    public async Task Remove_Unknown_Id_Returns_False_Without_Firing()
    {
        var cache = NewCache();
        var removed = new List<string>();
        cache.Removed += removed.Add;

        var ok = cache.Remove("ghost");

        await Assert.That(ok).IsFalse();
        await Assert.That(removed).IsEmpty();
    }

    [Test]
    public async Task Snapshot_Returns_Same_Reference_Until_Mutation()
    {
        var cache = NewCache();
        cache.Apply("a", new Entry("a", "Alpha"));

        var first = cache.Snapshot;
        var second = cache.Snapshot;
        await Assert.That(ReferenceEquals(first, second)).IsTrue();

        cache.Apply("b", new Entry("b", "Bravo"));
        var third = cache.Snapshot;
        await Assert.That(ReferenceEquals(first, third)).IsFalse();
        await Assert.That(third.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Replace_Reports_Added_Updated_Removed_Counts()
    {
        var cache = NewCache();
        cache.Apply("a", new Entry("a", "Alpha"));
        cache.Apply("b", new Entry("b", "Bravo"));

        // Fresh batch: a stays (updated), b drops (removed),
        // c is new (added).
        var fresh = new List<Entry>
        {
            new("a", "Alpha-prime"),
            new("c", "Charlie"),
        };

        var counts = cache.Replace(fresh, e => e.Id);

        await Assert.That(counts.Added).IsEqualTo(1);
        await Assert.That(counts.Updated).IsEqualTo(1);
        await Assert.That(counts.Removed).IsEqualTo(1);
        await Assert.That(cache.Get("a")?.Name).IsEqualTo("Alpha-prime");
        await Assert.That(cache.Get("b")).IsNull();
        await Assert.That(cache.Get("c")?.Name).IsEqualTo("Charlie");
    }

    [Test]
    public async Task Replace_Skips_Empty_Ids()
    {
        var cache = NewCache();
        var fresh = new List<Entry>
        {
            new("", "Nameless"),
            new("a", "Alpha"),
        };

        var counts = cache.Replace(fresh, e => e.Id);

        await Assert.That(counts.Added).IsEqualTo(1);
        await Assert.That(cache.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Subscriber_Throw_Is_Logged_And_Swallowed()
    {
        // The cache's contract is "subscriber-throw doesn't propagate
        // out to the WS dispatch loop". Verify by wiring a throwing
        // handler and checking that Apply still completes + the entry
        // is still in the cache.
        var cache = NewCache();
        cache.Changed += _ => throw new InvalidOperationException("subscriber boom");

        cache.Apply("a", new Entry("a", "Alpha"));

        await Assert.That(cache.Get("a")?.Name).IsEqualTo("Alpha");
    }

    // --- Content-equality dedup --------------------------------------
    //
    // These tests pin the "skip Changed when the incoming entry is
    // byte-identical to the cached one" behaviour that the route-storm
    // crash fix relies on. A regression here would let the per-handler
    // drains in Map.razor still receive N events on reconnect even
    // though the content didn't change.

    [Test]
    public async Task Apply_Skips_Changed_When_Content_Equal()
    {
        var cache = new ResourceTypeCache<Entry>(
            "test",
            NullLogger<ResourceTypeCache<Entry>>.Instance,
            (a, b) => a.Name == b.Name);
        var first = new Entry("a", "Alpha");
        cache.Apply("a", first);

        var changed = new List<string>();
        cache.Changed += changed.Add;

        // Same Name -> equality function returns true -> no Changed.
        cache.Apply("a", new Entry("a", "Alpha"));

        await Assert.That(changed).IsEmpty();
        await Assert.That(cache.Get("a")).IsSameReferenceAs(first);
    }

    [Test]
    public async Task Apply_Fires_Changed_When_Content_Differs()
    {
        var cache = new ResourceTypeCache<Entry>(
            "test",
            NullLogger<ResourceTypeCache<Entry>>.Instance,
            (a, b) => a.Name == b.Name);
        cache.Apply("a", new Entry("a", "Alpha"));

        var changed = new List<string>();
        cache.Changed += changed.Add;

        cache.Apply("a", new Entry("a", "Alpha-prime"));

        await Assert.That(changed).Contains("a");
        await Assert.That(cache.Get("a")?.Name).IsEqualTo("Alpha-prime");
    }

    [Test]
    public async Task Replace_Skips_Changed_For_Unchanged_Entries()
    {
        // The reconnect-edge use case: server returns the SAME entries
        // it already had cached. With dedup, Replace should not fire
        // Changed for any of them - the page-side drain receives no
        // events, so no fire-and-forget redraw tasks launch.
        var cache = new ResourceTypeCache<Entry>(
            "test",
            NullLogger<ResourceTypeCache<Entry>>.Instance,
            (a, b) => a.Name == b.Name);
        cache.Apply("a", new Entry("a", "Alpha"));
        cache.Apply("b", new Entry("b", "Bravo"));
        cache.Apply("c", new Entry("c", "Charlie"));

        var changed = new List<string>();
        cache.Changed += changed.Add;

        var fresh = new List<Entry>
        {
            new("a", "Alpha"),
            new("b", "Bravo"),
            new("c", "Charlie"),
        };
        var counts = cache.Replace(fresh, e => e.Id);

        await Assert.That(changed).IsEmpty();
        // All three are tracked as updated (they ARE in the fresh
        // snapshot) so the reconcile log still reports the right
        // total.
        await Assert.That(counts.Updated).IsEqualTo(3);
        await Assert.That(counts.Added).IsEqualTo(0);
        await Assert.That(counts.Removed).IsEqualTo(0);
    }

    [Test]
    public async Task Replace_Fires_Changed_Only_For_Genuine_Diffs()
    {
        // Mixed batch: some entries are unchanged, one mutated, one
        // is new. Changed should fire only for the mutated id and the
        // new id.
        var cache = new ResourceTypeCache<Entry>(
            "test",
            NullLogger<ResourceTypeCache<Entry>>.Instance,
            (a, b) => a.Name == b.Name);
        cache.Apply("a", new Entry("a", "Alpha"));
        cache.Apply("b", new Entry("b", "Bravo"));

        var changed = new List<string>();
        cache.Changed += changed.Add;

        var fresh = new List<Entry>
        {
            new("a", "Alpha"),         // unchanged - no Changed
            new("b", "Bravo-prime"),   // mutated - fires Changed
            new("c", "Charlie"),       // new - fires Changed
        };
        cache.Replace(fresh, e => e.Id);

        await Assert.That(changed).Contains("b");
        await Assert.That(changed).Contains("c");
        await Assert.That(changed).DoesNotContain("a");
        await Assert.That(changed.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Arrived_FiresForWhatCame_AlsoWhenNothingChanged_AndNotForAnOwnRead()
    {
        var cache = new ResourceTypeCache<Entry>(
            "test", NullLogger<ResourceTypeCache<Entry>>.Instance, (a, b) => a.Name == b.Name);
        cache.Apply("a", new Entry("a", "Alpha"));
        cache.Apply("b", new Entry("b", "Bravo"));
        var arrived = new List<string>();
        cache.Arrived += (id, a) => arrived.Add($"{id}:{(a.IsGone ? "gone" : a.Value?.Name)}");

        cache.Apply("a", new Entry("a", "Alpha"));
        cache.Replace([new Entry("a", "Alpha")], e => e.Id);
        cache.Remove("x");
        cache.ApplyRead("a", null, cache.CurrentRefresh);

        await Assert.That(string.Join(" ", arrived)).IsEqualTo("a:Alpha a:Alpha b:gone x:gone");
    }

    [Test]
    public async Task Arrived_FiresForAChangedField_AndForAnEntryOfNoUse()
    {
        var cache = NewCache();
        cache.Apply("a", new Entry("a", "Alpha"));
        cache.Apply("b", new Entry("b", "Bravo"));
        var arrived = new List<string>();
        cache.Arrived += (id, a) => arrived.Add($"{id}:{(a.IsGone ? "gone" : a.Value?.Name)}");
        var field = new ResourceField("name", default);

        cache.Change("a", field, (_, e, _) => e with { Name = "New" });
        cache.Change("b", field, (_, _, _) => null);
        cache.Refuse("c");
        cache.Replace([], e => e.Id, new HashSet<string> { "a" });

        await Assert.That(string.Join(" ", arrived)).IsEqualTo("a:New b: c: a:");
    }

    [Test]
    [Arguments(true, "read")]
    [Arguments(false, "list")]
    public async Task ARead_StandsOverTheListAskedForBeforeIt_AndNotOverALaterOne(bool listCameFirst, string stands)
    {
        var cache = NewCache();
        if (listCameFirst) cache.BeginRefresh();
        object? askedDuring = cache.CurrentRefresh;
        if (!listCameFirst) cache.BeginRefresh();
        cache.ApplyRead("a", new Entry("a", "read"), askedDuring);

        cache.Replace([new Entry("a", "list")], e => e.Id);

        await Assert.That(cache.Get("a")!.Name).IsEqualTo(stands);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AnOwnEntryTheServerAnswers_IsItsOwnFromThen_AlsoAfterTheListAskedBeforeEnded(bool listFailed)
    {
        var cache = NewCache();
        var entry = new Entry("own", "Bravo");
        cache.ApplyLocal("own", entry);
        cache.BeginRefresh();
        object? askedDuring = cache.CurrentRefresh;
        if (listFailed) cache.AbandonRefresh();
        else cache.Replace([], e => e.Id);
        cache.ApplyRead("own", entry, askedDuring);

        // Deleted on another plotter, and the delta was missed.
        cache.BeginRefresh();
        cache.Replace([], e => e.Id);

        await Assert.That(cache.Get("own")).IsNull();
    }

    // --- Changes while the list is read --------------------------------

    private static ResourceField Field(string path) => new(path, default);

    private static Func<string, Entry, IReadOnlyList<ResourceField>, Entry?> Appends =>
        (_, e, fields) => e with { Name = $"{e.Name} {string.Join(",", fields.Select(f => f.Path))}" };

    [Test]
    [Arguments("a.b", "a.b", "a.b")]
    [Arguments("a.b.c", "a.B", "a.B")] // the whole takes the place of its part
    [Arguments("a.b", "a.b.c", "a.b,a.b.c")]
    [Arguments("a.bc", "a.b", "a.bc,a.b")] // another field, not a part
    public async Task FieldsThatChangeWhileTheListIsRead_GoOverWhatItBrings(string first, string then, string applied)
    {
        var cache = NewCache();
        cache.Apply("a", new Entry("a", "cached"));
        cache.BeginRefresh();
        cache.Change("a", Field(first), Appends);
        cache.Change("a", Field(then), Appends);

        var counts = cache.Replace([new Entry("a", "read")], e => e.Id);

        await Assert.That((cache.Get("a")!.Name, counts.IsUncertain)).IsEqualTo(($"read {applied}", false));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AFieldThatDoesNotGoIntoWhatTheListHas_AsksForAnotherRead(bool makesItOfNoUse)
    {
        var cache = NewCache();
        cache.Apply("a", new Entry("a", "cached"));
        cache.BeginRefresh();
        cache.Change("a", Field("name"), (_, e, _) =>
            e.Name != "read" ? e with { Name = "changed" } : makesItOfNoUse ? null : e);

        var counts = cache.Replace([new Entry("a", "read")], e => e.Id);

        await Assert.That(counts.IsUncertain).IsTrue();
        await Assert.That(cache.Get("a")?.Name).IsEqualTo(makesItOfNoUse ? null : "read");
    }

    [Test]
    [Arguments("delta")]
    [Arguments("own")]
    public async Task AnEntrySetWholeWhileTheListIsRead_StaysAlsoAfterAFieldOfItChanged(string from)
    {
        var cache = NewCache();
        cache.Apply("a", new Entry("a", "cached"));
        cache.BeginRefresh();
        if (from == "own") cache.ApplyLocal("a", new Entry("a", "whole"));
        else cache.Apply("a", new Entry("a", "whole"));
        cache.Change("a", Field("name"), Appends);

        cache.Replace([new Entry("a", "read")], e => e.Id);

        await Assert.That(cache.Get("a")!.Name).IsEqualTo("whole name");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AnEntryTheListHasAsOfNoUse_GivesWayUnlessADeltaSetItWholeMeanwhile(bool isSetWhole)
    {
        var cache = NewCache();
        cache.Apply("a", new Entry("a", "cached"));
        cache.BeginRefresh();
        if (isSetWhole) cache.Apply("a", new Entry("a", "whole"));
        else cache.Change("a", Field("name"), Appends);

        var counts = cache.Replace([], e => e.Id, new HashSet<string> { "a" });

        // The field that changed may be what the entry lacked.
        await Assert.That((cache.Get("a")?.Name, counts.IsUncertain))
            .IsEqualTo((isSetWhole ? "whole" : null, !isSetWhole));
    }

    [Test]
    public async Task ASubscriberOfTheUnusableThatThrows_DoesNotKeepTheNewsFromTheNext()
    {
        var cache = NewCache();
        cache.Apply("a", new Entry("a", "Alpha"));
        int heard = 0;
        cache.UnusableChanged += () => throw new InvalidOperationException("boom");
        cache.UnusableChanged += () => heard++;

        cache.Refuse("a");

        await Assert.That(heard).IsEqualTo(1);
    }
}
