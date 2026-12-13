using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Tests.Services.Radar;

/// <summary>
/// The stream-derived radar state: entries replaced (never mutated) on
/// every write, change events only for a changed status or range, and
/// the liveness window that pauses the REST poll fallback.
/// </summary>
public class RadarStateStoreTests
{
    private static (RadarStateStore store, FakeTimeProvider time) NewStore()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        return (new RadarStateStore(time), time);
    }

    [Test]
    public async Task Entries_ReplacedOnEveryWrite()
    {
        // A reader holding the previous dictionary (a render in flight)
        // never sees it change underneath.
        var (store, _) = NewStore();
        var before = store.Entries;

        store.ApplyPower("r1", 2);
        var afterPower = store.Entries;
        store.ApplyRange("r1", 1852);

        await Assert.That(ReferenceEquals(before, afterPower)).IsFalse();
        await Assert.That(ReferenceEquals(afterPower, store.Entries)).IsFalse();
        await Assert.That(before.Count).IsEqualTo(0);
        await Assert.That(afterPower["r1"].Range).IsNull();
    }

    [Test]
    public async Task PowerAndRange_MergeIntoOneEntry_StampedWithTheLastWrite()
    {
        var (store, time) = NewStore();

        store.ApplyRange("r1", 1852);
        time.Advance(TimeSpan.FromSeconds(1));
        store.ApplyPower("r1", 3);

        await Assert.That(store.Entries["r1"]).IsEqualTo(
            new RadarLiveEntry("warming", 1852, TestClock.FixedUtcNow.AddSeconds(1)));
    }

    [Test]
    public async Task OnChanged_FiresOnlyForAChangedValue()
    {
        // mayara repeats values; a repeat must not run the manager's
        // auto-toggle pass again.
        var (store, _) = NewStore();
        int changes = 0;
        store.OnChanged += () => changes++;

        store.ApplyPower("r1", 2);
        store.ApplyPower("r1", 2);
        store.ApplyRange("r1", 1852);
        store.ApplyRange("r1", 1852);
        store.ApplyPower("r1", 1);
        store.ApplyPower("r2", 1);

        await Assert.That(changes).IsEqualTo(4);
    }

    [Test]
    public async Task Power_OutsideEnum_TouchesLivenessOnly()
    {
        var (store, _) = NewStore();
        int changes = 0;
        store.OnChanged += () => changes++;

        store.ApplyPower("r1", 9);

        await Assert.That(store.Entries).IsEmpty();
        await Assert.That(store.LastUpdateUtc).IsEqualTo(TestClock.FixedUtcNow);
        await Assert.That(changes).IsEqualTo(0);
    }

    [Test]
    public async Task Fault_ReadsAsOff()
    {
        var (store, _) = NewStore();
        store.ApplyPower("r1", 4);
        await Assert.That(store.Entries["r1"].Status).IsEqualTo("off");
    }

    [Test]
    public async Task IsLive_WithinWindowOfTheLastValue()
    {
        var (store, time) = NewStore();
        var window = TimeSpan.FromSeconds(30);

        await Assert.That(store.IsLive(window)).IsFalse();   // nothing yet

        store.ApplyRange("r1", 1852);
        await Assert.That(store.IsLive(window)).IsTrue();

        time.Advance(window);
        await Assert.That(store.IsLive(window)).IsTrue();    // boundary is inclusive

        time.Advance(TimeSpan.FromMilliseconds(1));
        await Assert.That(store.IsLive(window)).IsFalse();

        store.ApplyRange("r1", 1852);                         // a repeat still proves liveness
        await Assert.That(store.IsLive(window)).IsTrue();
    }
}
