using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Tests.Services.Radar;

/// <summary>
/// The stream-derived radar state: entries replaced (never mutated) on
/// every write, a timestamp per field (the update's own, so a replay
/// keeps its age), change events only for news, and the per-radar
/// coverage that pauses the REST poll fallback.
/// </summary>
public class RadarStateStoreTests
{
    private static readonly DateTime T0 = TestClock.FixedUtcNow;

    private static (RadarStateStore store, FakeTimeProvider time) NewStore()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        return (new RadarStateStore(time, new FakeBaseUrl()), time);
    }

    [Test]
    public async Task AnotherServer_ForgetsEveryRadar()
    {
        var baseUrl = new FakeBaseUrl("http://boat.local:3000");
        var store = new RadarStateStore(new FakeTimeProvider(new DateTimeOffset(T0)), baseUrl);
        store.ApplyAntennaForward("r1", -3);
        store.ApplyPower("r1", 2);

        baseUrl.BaseUrl = "http://other.local:3000";

        await Assert.That(store.Entries).IsEmpty();
        await Assert.That(store.Covers("r1")).IsFalse();
    }

    [Test]
    public async Task AntennaOffset_CoversNoRadar()
    {
        // How it is mounted does not confirm that it transmits.
        var (store, _) = NewStore();
        store.ApplyAntennaForward("r1", -3);
        store.ApplyAntennaStarboard("r1", 1);

        await Assert.That(store.Covers("r1")).IsFalse();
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
    public async Task PowerAndRange_MergeIntoOneEntry_EachWithItsOwnTime()
    {
        var (store, time) = NewStore();

        store.ApplyRange("r1", 1852);
        time.Advance(TimeSpan.FromSeconds(1));
        store.ApplyPower("r1", 3);

        await Assert.That(store.Entries["r1"]).IsEqualTo(
            new RadarLiveEntry("warming", T0.AddSeconds(1), 1852, T0));
    }

    [Test]
    public async Task ObservedTime_IsTheFieldsTime()
    {
        // The update's timestamp (mapped onto the client clock by the
        // caller) stamps the field, not the arrival time.
        var (store, time) = NewStore();
        time.Advance(TimeSpan.FromMinutes(10));

        store.ApplyPower("r1", 2, observedUtc: T0);
        store.ApplyRange("r1", 3704, observedUtc: T0.AddMinutes(1));

        await Assert.That(store.Entries["r1"]).IsEqualTo(
            new RadarLiveEntry("transmit", T0, 3704, T0.AddMinutes(1)));
    }

    [Test]
    public async Task OlderValue_IsIgnored()
    {
        // Out of order: a value stamped before the one held changes
        // nothing.
        var (store, _) = NewStore();
        store.ApplyPower("r1", 1, observedUtc: T0.AddSeconds(5));
        store.ApplyRange("r1", 1852, observedUtc: T0.AddSeconds(5));
        int changes = 0;
        store.OnChanged += () => changes++;

        store.ApplyPower("r1", 2, observedUtc: T0);
        store.ApplyRange("r1", 926, observedUtc: T0);

        await Assert.That(store.Entries["r1"].Status).IsEqualTo("standby");
        await Assert.That(store.Entries["r1"].Range).IsEqualTo(1852);
        await Assert.That(changes).IsEqualTo(0);
    }

    [Test]
    public async Task OnChanged_ForNewsOnly()
    {
        // A replay of the held value (same value, same stamp) is no news;
        // a changed value is, and so is the same value with a newer
        // stamp (it may now outrank a REST read).
        var (store, _) = NewStore();
        int changes = 0;
        store.OnChanged += () => changes++;

        store.ApplyPower("r1", 2, T0);
        store.ApplyPower("r1", 2, T0);            // replay
        store.ApplyRange("r1", 1852, T0);
        store.ApplyRange("r1", 1852, T0);         // replay
        store.ApplyPower("r1", 1, T0);            // changed, same instant
        store.ApplyPower("r1", 1, T0.AddSeconds(1));   // newer stamp
        store.ApplyPower("r2", 1, T0);

        await Assert.That(changes).IsEqualTo(5);
    }

    [Test]
    public async Task Power_OutsideEnum_CoversButStoresNothing()
    {
        var (store, _) = NewStore();
        int changes = 0;
        store.OnChanged += () => changes++;

        store.ApplyPower("r1", 9);

        await Assert.That(store.Entries).IsEmpty();
        await Assert.That(store.Covers("r1")).IsTrue();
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
    public async Task Forgetting_A_Radar_Never_Named_Leaves_The_Others()
    {
        var (store, _) = NewStore();
        store.ApplyRange("r1", 1852);
        var held = store.Entries;

        store.Forget("r2");

        await Assert.That(store.Entries).IsSameReferenceAs(held);
    }

    [Test]
    public async Task Coverage_PerRadar_UntilTheConnectionDrops()
    {
        // Any value names the radar on this connection, a replay of an
        // old one included; a drop forgets it until the next replay.
        var (store, _) = NewStore();
        await Assert.That(store.Covers("r1")).IsFalse();

        store.ApplyRange("r1", 1852, observedUtc: T0.AddHours(-3));
        await Assert.That(store.Covers("r1")).IsTrue();
        await Assert.That(store.Covers("r2")).IsFalse();

        store.ResetCoverage();
        await Assert.That(store.Covers("r1")).IsFalse();
        await Assert.That(store.Entries["r1"].Range).IsEqualTo(1852);   // values stay

        store.ApplyRange("r1", 1852, observedUtc: T0.AddHours(-3));      // the replay
        await Assert.That(store.Covers("r1")).IsTrue();
    }
}
