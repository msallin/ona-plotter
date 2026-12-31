using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

public class AtonStoreTests
{
    private static JsonElement Parse(string json)
        => JsonDocument.Parse(json).RootElement;

    [Test]
    public async Task Apply_UnseenContext_AddsToStore()
    {
        var s = TestAis.Atons();
        s.Apply("atons.urn:mrn:imo:mmsi:992111234", "name", Parse("\"BUOY\""));
        await Assert.That(s.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Version_AdvancesWithAChange_NotWithARepeat()
    {
        const string buoy = "atons.urn:mrn:imo:mmsi:992111234";
        var s = TestAis.Atons();
        int empty = s.Version;
        s.Apply(buoy, "name", Parse("\"BUOY\""));
        int named = s.Version;
        await Assert.That(named).IsNotEqualTo(empty);

        s.Apply(buoy, "name", Parse("\"BUOY\""));
        await Assert.That(s.Version).IsEqualTo(named);
    }

    [Test]
    public async Task GetAtons_OnlyReturnsEntriesWithPosition()
    {
        // Store keeps every context that ever had a delta, but the
        // map only renders the ones with a position. GetAtons filters
        // to render-ready entries.
        var s = TestAis.Atons();
        s.Apply("atons.urn:mrn:imo:mmsi:1", "name", Parse("\"NO_POS\""));
        s.Apply("atons.urn:mrn:imo:mmsi:2", "navigation.position",
            Parse("{\"latitude\":1.0, \"longitude\":2.0}"));

        var result = s.GetAtons();
        await Assert.That(result.Length).IsEqualTo(1);
        await Assert.That(result[0].Mmsi).IsEqualTo("2");
    }

    [Test]
    public async Task GetAtons_CachesUntilVersionBump()
    {
        // Snapshot is rebuilt only on version change. Two consecutive
        // calls without an Apply in between return the same array
        // reference.
        var s = TestAis.Atons();
        s.Apply("atons.urn:mrn:imo:mmsi:2", "navigation.position",
            Parse("{\"latitude\":1.0, \"longitude\":2.0}"));
        var first = s.GetAtons();
        var second = s.GetAtons();
        await Assert.That(ReferenceEquals(first, second)).IsTrue();
    }

    [Test]
    public async Task GetAtons_RebuildsAfterApply()
    {
        // Conversely, a new Apply that changes the underlying state
        // should bust the cache so GetAtons returns a fresh snapshot.
        var s = TestAis.Atons();
        s.Apply("atons.urn:mrn:imo:mmsi:2", "navigation.position",
            Parse("{\"latitude\":1.0, \"longitude\":2.0}"));
        var first = s.GetAtons();

        s.Apply("atons.urn:mrn:imo:mmsi:3", "navigation.position",
            Parse("{\"latitude\":3.0, \"longitude\":4.0}"));
        var second = s.GetAtons();

        await Assert.That(ReferenceEquals(first, second)).IsFalse();
        await Assert.That(second.Length).IsEqualTo(2);
    }

    [Test]
    public async Task Reset_ClearsAndAdvancesTheVersion_OnceOnly()
    {
        var (s, _) = StoreWithBuoy();
        int before = s.Version;

        s.Reset();
        int after = s.Version;
        await Assert.That(s.Count).IsEqualTo(0);
        await Assert.That(after).IsNotEqualTo(before);

        // Nothing left to clear, so nothing to draw anew.
        s.Reset();
        await Assert.That(s.Version).IsEqualTo(after);
    }

    private static (AtonStore store, FakeTimeProvider time) StoreWithBuoy()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var s = TestAis.Atons(time);
        const string ctx = "atons.urn:mrn:imo:mmsi:992111234";
        s.Apply(ctx, "name", Parse("\"BUOY\""));
        s.Apply(ctx, "navigation.position", Parse("""{"latitude":54.5,"longitude":10.2}"""));
        return (s, time);
    }

    [Test]
    public async Task GetAtons_SilentUnder24h_Kept()
    {
        // A buoy last heard 23 h ago is still on the chart: AIS Type 21
        // gaps of hours happen at the edge of receiver range.
        var (s, time) = StoreWithBuoy();
        time.Advance(TimeSpan.FromHours(23));

        await Assert.That(s.GetAtons().Length).IsEqualTo(1);
    }

    [Test]
    public async Task GetAtons_SilentOver24h_Pruned()
    {
        // Multi-day passage: a buoy seen at departure and silent for a
        // day is astern and out of range; the sweep drops it.
        var (s, time) = StoreWithBuoy();
        time.Advance(TimeSpan.FromHours(24) + TimeSpan.FromMinutes(1));

        await Assert.That(s.GetAtons().Length).IsEqualTo(0);
        await Assert.That(s.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ASilentMark_GoesADayAfterTheClockWasSetBack()
    {
        var clock = new SleepingTimeProvider();
        var s = TestAis.Atons(clock);
        s.Apply("atons.urn:mrn:imo:mmsi:992111234", "navigation.position", Parse("""{"latitude":54.5,"longitude":10.2}"""));
        s.GetAtons();

        clock.Sleeps(TimeSpan.FromDays(-30));
        await Assert.That(s.GetAtons().Single().LastSeen).IsEqualTo(clock.GetUtcNow().UtcDateTime);

        clock.Advance(TimeSpan.FromHours(23));
        await Assert.That(s.GetAtons().Length).IsEqualTo(1);
        clock.Advance(TimeSpan.FromMinutes(61));
        await Assert.That(s.GetAtons().Length).IsEqualTo(0);
    }

    // The server repeats every minute what it holds, with the time it was heard.
    [Test]
    public async Task AMark_GoesADayAfterItWasHeard_HoweverOftenItIsRepeated()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var s = TestAis.Atons(time);
        var heard = time.GetUtcNow().UtcDateTime.AddHours(-23);
        void Repeat() => s.Apply("atons.urn:mrn:imo:mmsi:992111234", "navigation.position",
            Parse("""{"latitude":54.5,"longitude":10.2}"""), heard);
        Repeat();
        await Assert.That(s.GetAtons().Length).IsEqualTo(1);

        time.Advance(TimeSpan.FromMinutes(61));
        Repeat();
        await Assert.That(s.GetAtons().Length).IsEqualTo(0);

        Repeat();
        await Assert.That(s.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AnOlderValueAfterANewerOne_DoesNotShortenTheMarksLife()
    {
        var (s, time) = StoreWithBuoy();
        s.Apply("atons.urn:mrn:imo:mmsi:992111234", "virtual", Parse("true"), time.GetUtcNow().UtcDateTime.AddHours(-20));
        time.Advance(TimeSpan.FromHours(23));

        await Assert.That(s.GetAtons().Length).IsEqualTo(1);
    }

    [Test]
    public async Task AMarkHeardExactlyADayAgo_IsTakenAndKept()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        var s = TestAis.Atons(time);
        s.Apply("atons.urn:mrn:imo:mmsi:992111234", "navigation.position",
            Parse("""{"latitude":54.5,"longitude":10.2}"""), TestClock.FixedUtcNow.AddHours(-24));

        await Assert.That(s.GetAtons().Length).IsEqualTo(1);
    }

    [Test]
    public async Task ThePruneSweep_IsNotRepeatedWithinAQuarterHour()
    {
        var (s, time) = StoreWithBuoy();
        time.Advance(TimeSpan.FromHours(23) + TimeSpan.FromMinutes(50));
        s.GetAtons();

        time.Advance(TimeSpan.FromMinutes(15));

        await Assert.That(s.GetAtons().Length).IsEqualTo(1);
    }

    [Test]
    public async Task Version_MovesForwardWithEveryChange_AndNotWithASweepThatFindsNothing()
    {
        var (s, time) = StoreWithBuoy();
        int held = s.Version;
        s.GetAtons();
        await Assert.That(s.Version).IsEqualTo(held);

        time.Advance(TimeSpan.FromHours(25));
        s.GetAtons();
        int pruned = s.Version;
        await Assert.That(pruned).IsGreaterThan(held);

        s.Apply("atons.urn:mrn:imo:mmsi:992111234", "name", Parse("\"BUOY\""));
        int again = s.Version;
        s.Reset();
        await Assert.That(again).IsGreaterThan(pruned);
        await Assert.That(s.Version).IsGreaterThan(again);
    }
}
