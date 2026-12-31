using Microsoft.Extensions.Logging;
using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

public class AisStoreTests
{
    [Test]
    public async Task A_New_Store_Holds_Nothing()
    {
        var store = TestAis.Store();
        await Assert.That(store.Count).IsEqualTo(0);
        await Assert.That(store.GetVessels()).IsEmpty();
    }

    [Test]
    public async Task Apply_NewContext_CreatesVessel()
    {
        var store = TestAis.Store();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:111111111", "navigation.position", pos);
        await Assert.That(store.Count).IsEqualTo(1);
    }

    [Test]
    public async Task UpdateBuddies_TagsExistingVessels()
    {
        var store = TestAis.Store();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:111", "navigation.position", pos);
        store.Apply("vessels.urn:mrn:imo:mmsi:222", "navigation.position", pos);

        store.UpdateBuddies(["vessels.urn:mrn:imo:mmsi:111"]);

        var vessels = store.GetVessels();
        var buddy = vessels.First(v => v.Context.EndsWith("111"));
        var other = vessels.First(v => v.Context.EndsWith("222"));
        await Assert.That(buddy.IsBuddy).IsTrue();
        await Assert.That(other.IsBuddy).IsFalse();
    }

    [Test]
    public async Task UpdateBuddies_SeedsVesselsCreatedLater()
    {
        var store = TestAis.Store();
        store.UpdateBuddies(["vessels.urn:mrn:imo:mmsi:333"]);

        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:333", "navigation.position", pos);
        store.Apply("vessels.urn:mrn:imo:mmsi:444", "navigation.position", pos);

        var vessels = store.GetVessels();
        await Assert.That(vessels.First(v => v.Context.EndsWith("333")).IsBuddy).IsTrue();
        await Assert.That(vessels.First(v => v.Context.EndsWith("444")).IsBuddy).IsFalse();
    }

    // The reads of two pages overlap, and the older one answers last.
    [Test]
    public async Task UpdateBuddies_AnOlderReadDoesNotReplaceANewerOne()
    {
        const string friend = "vessels.urn:mrn:imo:mmsi:444";
        var store = TestAis.Store();
        int older = store.BeginBuddyRead();
        int newer = store.BeginBuddyRead();

        await Assert.That(store.UpdateBuddies([], newer)).IsTrue();
        await Assert.That(store.UpdateBuddies([friend], older)).IsFalse();

        store.Apply(friend, "navigation.position", JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 }));
        await Assert.That(store.GetVessels().Single().IsBuddy).IsFalse();
    }

    [Test]
    public async Task UpdateBuddies_RemovesBuddyFlag()
    {
        var store = TestAis.Store();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:555", "navigation.position", pos);
        store.UpdateBuddies(["vessels.urn:mrn:imo:mmsi:555"]);
        await Assert.That(store.GetVessels()[0].IsBuddy).IsTrue();

        // User removed the buddy in the plugin UI; refreshing with an empty
        // list must un-tag the vessel.
        store.UpdateBuddies([]);
        await Assert.That(store.GetVessels()[0].IsBuddy).IsFalse();
    }

    [Test]
    public async Task RadarContext_SeedsRadarSource_AndRdrName()
    {
        var store = TestAis.Store();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("radar.1.T42", "position", pos);

        var v = store.GetVessels().Single();
        await Assert.That(v.Source).IsEqualTo(TargetSource.Radar);
        await Assert.That(v.Mmsi).IsNull();
        await Assert.That(v.Name).IsEqualTo("RDR-T42");
        await Assert.That(v.Latitude).IsEqualTo(47.0);
        await Assert.That(v.Longitude).IsEqualTo(8.0);
    }

    [Test]
    public async Task RadarTarget_AcceptsCourseAndSpeedShorthand()
    {
        var store = TestAis.Store();
        store.Apply("radar.1.T1", "position",
            JsonSerializer.SerializeToElement(new { latitude = 0.0, longitude = 0.0 }));
        store.Apply("radar.1.T1", "course", JsonSerializer.SerializeToElement(1.57));
        store.Apply("radar.1.T1", "speed", JsonSerializer.SerializeToElement(4.1));

        var v = store.GetVessels().Single();
        await Assert.That(v.CourseOverGround).IsEqualTo(1.57);
        await Assert.That(v.SpeedOverGround).IsEqualTo(4.1);
    }

    [Test]
    public async Task AisContext_KeepsAisSource()
    {
        var store = TestAis.Store();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 1.0, longitude = 2.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:777777777", "navigation.position", pos);

        var v = store.GetVessels().Single();
        await Assert.That(v.Source).IsEqualTo(TargetSource.Ais);
        await Assert.That(v.Mmsi).IsEqualTo("777777777");
    }

    [Test]
    public async Task EmptyPath_IdentityObject_ExtractsNameAndMmsi()
    {
        // SignalK servers publish AIS message type 5 (static vessel data)
        // as { path: "", value: { name, mmsi, ... } } - a bulk identity
        // snapshot. A flat-path switch that ignores empty paths leaves
        // those vessels with only an MMSI label on the chart ("ship
        // names sometimes missing"). This test pins the fan-out
        // behaviour so a flat lookup can't silently come back.
        var store = TestAis.Store();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:888", "navigation.position", pos);

        var identity = JsonSerializer.SerializeToElement(new
        {
            name = "SALTY BREEZE",
            mmsi = "888",
            communication = new { callsignVhf = "DEV01" }
        });
        store.Apply("vessels.urn:mrn:imo:mmsi:888", "", identity);

        var v = store.GetVessels().Single();
        await Assert.That(v.Name).IsEqualTo("SALTY BREEZE");
        await Assert.That(v.Mmsi).IsEqualTo("888");
        await Assert.That(v.Callsign).IsEqualTo("DEV01");
    }

    [Test]
    public async Task AisVessel_BuddyDelta_FromWire_IsIgnored_NotTrustedSource()
    {
        // Spoof guard. A wire-side `buddy: true` delta would let any
        // AIS context exempt itself from the CPA klaxon - an AIS
        // transmitter is uniquely positioned to forge its own deltas
        // (the SK server trusts the MMSI it receives). The trusted
        // source for the buddy flag is the REST seed of the
        // sbender9/signalk-buddylist-plugin, which lands here via
        // <see cref="AisStore.UpdateBuddies"/>; deltas on the `buddy`
        // path are dropped to close the spoof vector, and said once in
        // the log however often the vessel repeats them.
        var log = new RecordingLogger<AisStore>();
        var store = TestAis.Store(logger: log);
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:666", "navigation.position", pos);

        var buddyTrue = JsonSerializer.SerializeToElement(true);
        store.Apply("vessels.urn:mrn:imo:mmsi:666", "buddy", buddyTrue);
        store.Apply("vessels.urn:mrn:imo:mmsi:666", "buddy", buddyTrue);

        await Assert.That(store.GetVessels()[0].IsBuddy).IsFalse()
            .Because("wire-side buddy deltas must NOT toggle IsBuddy - REST seed only");
        await Assert.That(log.Entries.Count(e => e.Level == LogLevel.Warning
            && e.Message.Contains("mmsi:666", StringComparison.Ordinal))).IsEqualTo(1);
    }

    [Test]
    [Arguments("buddy", "false", true)]
    [Arguments("", """{"buddy":false}""", true)]
    [Arguments("buddy", "true", false)]
    [Arguments("buddy", "null", false)]
    public async Task ABuddyDelta_IsAHintOnlyWhenItSaysOtherThanTheList(string path, string json, bool hint)
    {
        const string friend = "vessels.urn:mrn:imo:mmsi:666";
        var store = TestAis.Store();
        store.UpdateBuddies([friend]);
        store.Apply(friend, "navigation.position", JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 }));

        store.Apply(friend, path, JsonDocument.Parse(json).RootElement);
        store.Apply(friend, "name", "ALMA");

        await Assert.That(store.BuddyHints).IsEqualTo(hint ? 1 : 0);
        await Assert.That(store.GetVessels().Single().IsBuddy).IsTrue();
    }

    [Test]
    public async Task AisVessel_BuddyFlag_HonouredFromRestSeed()
    {
        // Same context but the buddy flag comes from UpdateBuddies
        // (the trusted REST seed). This MUST flip the flag - the
        // existing buddy-list flow can't be a casualty of the spoof
        // fix.
        var store = TestAis.Store();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:666", "navigation.position", pos);

        store.UpdateBuddies(new[] { "vessels.urn:mrn:imo:mmsi:666" });

        await Assert.That(store.GetVessels()[0].IsBuddy).IsTrue();
    }

    [Test]
    public async Task Apply_SameContext_UpdatesExistingVessel()
    {
        var store = TestAis.Store();
        var ctx = "vessels.urn:mrn:imo:mmsi:222222222";
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply(ctx, "navigation.position", pos);

        var name = JsonSerializer.SerializeToElement("TestVessel");
        store.Apply(ctx, "name", name);

        await Assert.That(store.Count).IsEqualTo(1);
        var vessels = store.GetVessels();
        await Assert.That(vessels.Length).IsEqualTo(1);
        await Assert.That(vessels[0].Name).IsEqualTo("TestVessel");
    }

    [Test]
    public async Task GetVessels_OnlyReturnsVesselsWithPosition()
    {
        var store = TestAis.Store();
        var ctx1 = "vessels.urn:mrn:imo:mmsi:111111111";
        var ctx2 = "vessels.urn:mrn:imo:mmsi:222222222";

        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply(ctx1, "navigation.position", pos);

        var name = JsonSerializer.SerializeToElement("NoPosition");
        store.Apply(ctx2, "name", name);

        var vessels = store.GetVessels();
        await Assert.That(vessels.Length).IsEqualTo(1);
        await Assert.That(vessels[0].Context).IsEqualTo(ctx1);
    }

    [Test]
    public async Task Apply_ExtractsMmsiFromContext()
    {
        var store = TestAis.Store();
        var ctx = "vessels.urn:mrn:imo:mmsi:333333333";
        var pos = JsonSerializer.SerializeToElement(new { latitude = 1.0, longitude = 2.0 });
        store.Apply(ctx, "navigation.position", pos);

        var vessels = store.GetVessels();
        await Assert.That(vessels[0].Mmsi).IsEqualTo("333333333");
    }

    [Test]
    public async Task GetVessels_ReturnsCachedSnapshot()
    {
        var store = TestAis.Store();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:111111111", "navigation.position", pos);

        var snap1 = store.GetVessels();
        var snap2 = store.GetVessels();

        await Assert.That(snap2).IsSameReferenceAs(snap1);
    }

    [Test]
    public async Task GetVessels_RefreshesCacheAfterUpdate()
    {
        var store = TestAis.Store();
        var pos1 = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:111111111", "navigation.position", pos1);
        var snap1 = store.GetVessels();

        var sog = JsonSerializer.SerializeToElement(3.5);
        store.Apply("vessels.urn:mrn:imo:mmsi:111111111", "navigation.speedOverGround", sog);
        var snap2 = store.GetVessels();

        await Assert.That(snap2).IsNotSameReferenceAs(snap1);
    }

    [Test]
    public async Task GetVessels_AHeldSnapshotKeepsItsVessels_WhenTheNextHasFewer()
    {
        var store = TestAis.Store();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        const string stays = "vessels.urn:mrn:imo:mmsi:111111111";
        const string goes = "vessels.urn:mrn:imo:mmsi:222222222";
        store.Apply(stays, "navigation.position", pos);
        store.Apply(goes, "navigation.position", pos);
        var held = store.GetVessels();

        store.Evict(goes);
        var next = store.GetVessels();

        await Assert.That(held.Select(v => v.Context)).IsEquivalentTo(new[] { stays, goes });
        await Assert.That(next.Select(v => v.Context)).IsEquivalentTo(new[] { stays });
    }

    [Test]
    public async Task Evict_Removes_And_Blocks_Re_Add()
    {
        // The "self arrived late" scenario: own-boat was stored as AIS
        // before SignalkClient learned the self URN. Evict must drop the
        // entry AND ensure subsequent deltas on that context don't
        // re-create it.
        var store = TestAis.Store();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        const string self = "vessels.urn:mrn:imo:mmsi:999999999";

        store.Apply(self, "navigation.position", pos);
        await Assert.That(store.Count).IsEqualTo(1);

        store.Evict(self);
        await Assert.That(store.Count).IsEqualTo(0);

        // Further deltas on the evicted context must be ignored.
        store.Apply(self, "navigation.position", pos);
        store.Apply(self, "name", JsonSerializer.SerializeToElement("Own Boat"));
        await Assert.That(store.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Evict_Advances_Version_For_Map_Refresh()
    {
        // The Map page repaints the vessels when the version moved;
        // otherwise it keeps rendering the ghost marker for
        // own-boat-as-AIS until another vessel update lands.
        var store = TestAis.Store();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:foo", "navigation.position", pos);

        int before = store.Version;
        store.Evict("vessels.urn:foo");

        await Assert.That(store.Version).IsNotEqualTo(before);
    }

    [Test]
    public async Task RemoveContext_DoesNotBlocklist_ReAcceptsLaterDelta()
    {
        // Radar tracking ends and SignalkClient calls RemoveContext to
        // clear the target. The same target id can come back later (a
        // dropped contact reacquired) - unlike Evict, RemoveContext
        // must NOT add the context to the blocklist or the new delta
        // is silently dropped and the operator sees the target vanish
        // from the chart.
        var store = TestAis.Store();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        const string radarCtx = "radar.42.t7";

        store.Apply(radarCtx, "navigation.position", pos);
        await Assert.That(store.Count).IsEqualTo(1);

        store.RemoveContext(radarCtx);
        await Assert.That(store.Count).IsEqualTo(0);

        // Next delta on the same context must be accepted.
        store.Apply(radarCtx, "navigation.position", pos);
        await Assert.That(store.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ARadarTargetLostBeforeItWasEverSeen_IsNotBroughtUpByWhatIsOlder()
    {
        // A reconnect replays the cached paths in any order.
        const string target = "radar.42.t7";
        var store = TestAis.Store();
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        var lost = TestClock.FixedUtcNow.AddSeconds(-5);

        store.RemoveContext(target, lost);
        store.Apply(target, "position", pos, lost.AddSeconds(-1));
        await Assert.That(store.Count).IsEqualTo(0);

        store.Apply(target, "position", pos, lost.AddSeconds(1));
        await Assert.That(store.Count).IsEqualTo(1);
    }

    [Test]
    public async Task RemoveContext_OnUnknownContext_NoOp()
    {
        // Defensive: a stray cleanup call on a context that was never
        // tracked (or was already removed) must not throw or
        // make the map repaint.
        var store = TestAis.Store();
        int before = store.Version;

        store.RemoveContext("radar.99.unknown");

        await Assert.That(store.Count).IsEqualTo(0);
        await Assert.That(store.Version).IsEqualTo(before);
    }

    [Test]
    public async Task RemoveContext_NullOrEmpty_NoOp()
    {
        // Wire-protocol robustness: the dispatcher might pass an empty
        // context if a delta is malformed. Same expectation as the
        // Evict guard.
        var store = TestAis.Store();
        int before = store.Version;

        store.RemoveContext("");
        store.RemoveContext(null!);

        await Assert.That(store.Version).IsEqualTo(before);
    }

    [Test]
    public async Task GetVessels_AfterApplyWithoutPosition_FiltersToPositional()
    {
        // Snapshot rebuild must filter on .Latitude/.Longitude. A vessel
        // whose only delta was a name (AIS msg type 5 ahead of any 1/3/4)
        // should NOT appear in the rendered list - it would draw at
        // (0,0) off the African coast otherwise.
        var store = TestAis.Store();
        store.Apply("vessels.urn:mrn:imo:mmsi:1", "name",
            JsonSerializer.SerializeToElement("NAMED BUT NO POSITION"));
        store.Apply("vessels.urn:mrn:imo:mmsi:2", "navigation.position",
            JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 }));

        var snapshot = store.GetVessels();
        await Assert.That(snapshot.Length).IsEqualTo(1);
        await Assert.That(snapshot[0].Mmsi).IsEqualTo("2");
    }

    // --- Stale eviction: long-running session must not leak vessels ---

    [Test]
    public async Task HasUnnamedAisVessels_ReflectsResolutionState()
    {
        // Drives the periodic REST re-seed in SignalkClient: stays true
        // while any AIS-source vessel is still showing as MMSI-only,
        // flips to false once every vessel has a resolved name so the
        // re-seed loop can short-circuit and stop hammering the REST
        // endpoint. Radar targets get a synthesised "RDR-..." name on
        // creation, so they MUST NOT keep the flag stuck on true.
        var store = TestAis.Store();
        var pos = System.Text.Json.JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });

        // Empty store: nothing to chase.
        await Assert.That(store.HasUnnamedAisVessels()).IsFalse();

        // AIS vessel with no name yet: unresolved.
        store.Apply("vessels.urn:mrn:imo:mmsi:111", "navigation.position", pos);
        await Assert.That(store.HasUnnamedAisVessels()).IsTrue();

        // Name arrives: resolved.
        var name = System.Text.Json.JsonSerializer.SerializeToElement("Salty Breeze");
        store.Apply("vessels.urn:mrn:imo:mmsi:111", "name", name);
        await Assert.That(store.HasUnnamedAisVessels()).IsFalse();

        // Radar target with its synthetic RDR-xxx name must not flip the flag.
        store.Apply("radar.rdr1.target42", "position", pos);
        await Assert.That(store.HasUnnamedAisVessels()).IsFalse();
    }

    [Test]
    public async Task GetVessels_AfterLongIdle_PrunesStaleEntries()
    {
        // Boats sitting at anchor in port watch the AIS list grow for
        // hours. The store evicts entries whose LastAisSeen is older than
        // the AisRemoveMinutes setting (10 min here) during a throttled
        // prune (every 2 min). A vessel that hasn't been heard for 15 min
        // must drop off the snapshot while one heard a minute ago stays.
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(
            new DateTimeOffset(TestClock.FixedUtcNow));
        var store = TestAis.Store(clock, TenMinutes());
        var pos = System.Text.Json.JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:stale-1", "navigation.position", pos);
        store.Apply("vessels.urn:mrn:imo:mmsi:stale-2", "navigation.position", pos);
        await Assert.That(store.GetVessels().Length).IsEqualTo(2);

        clock.Advance(TimeSpan.FromMinutes(14));
        store.Apply("vessels.urn:mrn:imo:mmsi:fresh-1", "navigation.position", pos);
        clock.Advance(TimeSpan.FromMinutes(1));

        var snapshot = store.GetVessels();
        await Assert.That(snapshot.Length).IsEqualTo(1);
        await Assert.That(snapshot[0].Context).IsEqualTo("vessels.urn:mrn:imo:mmsi:fresh-1");
    }

    [Test]
    public async Task GetVessels_PruneIsThrottled_ToEveryTwoMinutes()
    {
        // The sweep runs at most once per 2 min, so a vessel that turns
        // stale between sweeps survives until the next one.
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(
            new DateTimeOffset(TestClock.FixedUtcNow));
        var store = TestAis.Store(clock, TenMinutes());
        var pos = System.Text.Json.JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:111", "navigation.position", pos);

        clock.Advance(TimeSpan.FromMinutes(9));
        await Assert.That(store.GetVessels().Length).IsEqualTo(1);   // sweep at t+9, still fresh

        clock.Advance(TimeSpan.FromMinutes(1.5));
        await Assert.That(store.GetVessels().Length).IsEqualTo(1);   // stale, but throttled

        clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.That(store.GetVessels().Length).IsEqualTo(0);   // next sweep drops it
    }

    [Test]
    public async Task Vessels_StampTimes_FromTheStoreClock()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(
            new DateTimeOffset(TestClock.FixedUtcNow));
        var store = TestAis.Store(clock);
        var pos = System.Text.Json.JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });

        store.Apply("vessels.urn:mrn:imo:mmsi:111", "navigation.position", pos);

        var v = store.GetVessels().Single();
        await Assert.That(v.LastAisSeen).IsEqualTo(TestClock.FixedUtcNow);
        await Assert.That(v.PositionUpdatedUtc).IsEqualTo(TestClock.FixedUtcNow);
    }

    [Test]
    public async Task UpdateBuddies_NoChange_KeepsVersion()
    {
        // Calling UpdateBuddies with the same set as last time must not
        // advance the version - the map would otherwise repaint
        // the entire vessel list on every settings tick. Boundary case
        // for the "if (changed)" guard.
        var store = TestAis.Store();
        var pos = System.Text.Json.JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:bud-1", "navigation.position", pos);
        store.UpdateBuddies(["vessels.urn:mrn:imo:mmsi:bud-1"]);

        int before = store.Version;

        // Same set again - the buddy flag for bud-1 is already true,
        // so no flip happens.
        store.UpdateBuddies(["vessels.urn:mrn:imo:mmsi:bud-1"]);
        await Assert.That(store.Version).IsEqualTo(before);
    }

    [Test]
    public async Task Evict_NullOrEmpty_NoOp()
    {
        // Wire-protocol robustness: a malformed delta could feed an
        // empty context here. The guard mirrors RemoveContext:
        // early-return so the map does not repaint and no spurious
        // blocklist entry is added.
        var store = TestAis.Store();
        int before = store.Version;

        store.Evict("");
        store.Evict(null!);

        await Assert.That(store.Version).IsEqualTo(before);
        await Assert.That(store.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-5)]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task ARemoveWindowThatIsNoPositiveNumber_CountsAsTenMinutes(double minutes)
    {
        var store = TestAis.Store(settings: new FakeSettings { AisRemoveMinutes = minutes });
        const string ctx = "vessels.urn:mrn:imo:mmsi:211000003";

        await Assert.That(store.ShouldSeed(ctx, TestClock.FixedUtcNow.AddMinutes(-10))).IsTrue();
        await Assert.That(store.ShouldSeed(ctx, TestClock.FixedUtcNow.AddMinutes(-11))).IsFalse();
    }

    private static FakeSettings TenMinutes() => new() { AisRemoveMinutes = 10 };

    // --- server clock offset ------------------------------------------

    private static (Microsoft.Extensions.Time.Testing.FakeTimeProvider clock, AisStore store) ClockedStore()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(
            new DateTimeOffset(TestClock.FixedUtcNow));
        return (clock, TestAis.Store(clock, TenMinutes()));
    }

    [Test]
    public async Task Place_NoHello_PassesThrough()
    {
        var (_, store) = ClockedStore();
        var stamp = TestClock.FixedUtcNow.AddSeconds(-30);
        await Assert.That(store.ServerTime.Place(stamp).Utc).IsEqualTo(stamp);
    }

    [Test]
    [Arguments(-15)]
    [Arguments(5)]
    public async Task Place_AppliesTheHelloOffset(int serverMinusClientMinutes)
    {
        // Server clock off by N minutes; a stamp 30 s before the server's
        // own now maps to 30 s before client now.
        var (_, store) = ClockedStore();
        var serverNow = TestClock.FixedUtcNow.AddMinutes(serverMinusClientMinutes);
        store.ObserveServerTime(serverNow);

        await Assert.That(store.ServerTime.Place(serverNow.AddSeconds(-30)).Utc)
            .IsEqualTo(TestClock.FixedUtcNow.AddSeconds(-30));
    }

    [Test]
    public async Task Place_FutureStamp_ClampedToNow()
    {
        var (_, store) = ClockedStore();
        await Assert.That(store.ServerTime.Place(TestClock.FixedUtcNow.AddMinutes(3)).Utc)
            .IsEqualTo(TestClock.FixedUtcNow);
    }

    [Test]
    public async Task Place_MinValue_DoesNotOverflow()
    {
        // Undated REST leaves arrive as MinValue; a server ahead of the
        // client gives a negative offset that would underflow.
        var (_, store) = ClockedStore();
        store.ObserveServerTime(TestClock.FixedUtcNow.AddHours(1));
        await Assert.That(store.ServerTime.Place(DateTime.MinValue).Utc).IsEqualTo(DateTime.MinValue);
    }

    [Test]
    public async Task Apply_ServerSlow_TargetIsNotPrunedAsStale()
    {
        // Pi without RTC, 15 min slow, remove window 10 min: a live
        // target must survive the prune sweep.
        var (clock, store) = ClockedStore();
        store.ObserveServerTime(TestClock.FixedUtcNow.AddMinutes(-15));
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply("vessels.urn:mrn:imo:mmsi:211000001", "navigation.position", pos,
            TestClock.FixedUtcNow.AddMinutes(-15));

        clock.Advance(TimeSpan.FromMinutes(3));

        await Assert.That(store.GetVessels().Length).IsEqualTo(1);
    }

    [Test]
    public async Task ShouldSeed_Boundaries()
    {
        var (_, store) = ClockedStore();
        const string ctx = "vessels.urn:mrn:imo:mmsi:211000002";
        await Assert.That(store.ShouldSeed(ctx, null)).IsTrue();
        await Assert.That(store.ShouldSeed(ctx, TestClock.FixedUtcNow.AddMinutes(-10))).IsTrue();
        await Assert.That(store.ShouldSeed(ctx, TestClock.FixedUtcNow.AddMinutes(-10).AddSeconds(-1))).IsFalse();

        // Already tracked: always fed, so names still fill in.
        var pos = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        store.Apply(ctx, "navigation.position", pos);
        await Assert.That(store.ShouldSeed(ctx, TestClock.FixedUtcNow.AddHours(-5))).IsTrue();
    }

    private const string Ship = "vessels.urn:mrn:imo:mmsi:211000004";
    private const string Blip = "radar.42.t7";
    private static readonly JsonElement Position = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });

    [Test]
    public async Task Version_MovesForwardWithEveryChange()
    {
        var (clock, store) = ClockedStore();
        var seen = new List<int> { store.Version };
        void Changed() => seen.Add(store.Version);

        store.Apply(Ship, "navigation.position", Position);
        Changed();
        store.Apply(Ship, "navigation.closestApproach",
            JsonSerializer.SerializeToElement(new { distance = 100, timeTo = 60 }));
        Changed();
        store.ClearServerCollisionData();
        Changed();
        store.UpdateBuddies([Ship]);
        Changed();
        store.SetBuddy(Ship, false);
        Changed();
        store.RemoveContext(Ship);
        Changed();
        store.Apply(Ship, "navigation.position", Position);
        Changed();
        clock.Advance(TimeSpan.FromMinutes(11));
        store.GetVessels();
        Changed();
        store.Apply(Blip, "position", Position);
        Changed();
        store.Evict(Blip);
        Changed();

        await Assert.That(seen.Zip(seen.Skip(1)).All(p => p.Second > p.First)).IsTrue()
            .Because(string.Join(",", seen));
    }

    [Test]
    public async Task ClearServerCollisionData_WithNone_KeepsTheVersion()
    {
        var store = TestAis.Store();
        store.Apply(Ship, "navigation.position", Position);
        int before = store.Version;

        store.ClearServerCollisionData();

        await Assert.That(store.Version).IsEqualTo(before);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SetBuddy_AlsoCountsForAVesselNotHeardYet(bool isBuddy)
    {
        var store = TestAis.Store();
        store.UpdateBuddies(isBuddy ? [] : [Ship]);

        store.SetBuddy(Ship, isBuddy);
        store.Apply(Ship, "navigation.position", Position);

        await Assert.That(store.GetVessels().Single().IsBuddy).IsEqualTo(isBuddy);
    }

    [Test]
    public async Task TheRemoveWindow_IsTheHelms()
    {
        var store = TestAis.Store(settings: new FakeSettings { AisRemoveMinutes = 30 });

        await Assert.That(store.ShouldSeed(Ship, TestClock.FixedUtcNow.AddMinutes(-30))).IsTrue();
        await Assert.That(store.ShouldSeed(Ship, TestClock.FixedUtcNow.AddMinutes(-31))).IsFalse();
    }

    [Test]
    public async Task ATargetAsOldAsTheRemoveWindow_IsStillKept()
    {
        var (clock, store) = ClockedStore();
        store.Apply(Ship, "navigation.position", Position);
        // Nothing of AIS: it is aged from when it was added.
        store.Apply("vessels.urn:mrn:imo:mmsi:211000005", "sensors.ais.class", "B");
        store.Apply("vessels.urn:mrn:imo:mmsi:972000001", "navigation.state", "ais-sart");
        clock.Advance(TimeSpan.FromMinutes(10));

        await Assert.That(store.GetAlarmTargets().Length).IsEqualTo(2);
        await Assert.That(store.Count).IsEqualTo(3);
    }

    [Test]
    public async Task ThePruneSweep_IsNotRepeatedWithinTwoMinutes()
    {
        var (clock, store) = ClockedStore();
        store.Apply(Ship, "navigation.position", Position);
        clock.Advance(TimeSpan.FromMinutes(9));
        store.GetVessels();

        clock.Advance(TimeSpan.FromMinutes(2));

        await Assert.That(store.GetVessels().Length).IsEqualTo(1);
    }

    [Test]
    public async Task ADeltaWithoutATimestamp_BringsALostRadarTargetBackAtOnce()
    {
        var (_, store) = ClockedStore();
        store.RemoveContext(Blip, TestClock.FixedUtcNow);

        store.Apply(Blip, "position", Position);

        await Assert.That(store.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(-5, -5)]
    [Arguments(0, -1)]
    [Arguments(1, 2)] // a server running ahead: both read as now
    public async Task ALostRadarTarget_IsNotBroughtUpByDataNoNewerThanItsLoss(int lostS, int dataS)
    {
        var (_, store) = ClockedStore();
        store.RemoveContext(Blip, TestClock.FixedUtcNow.AddSeconds(lostS));

        store.Apply(Blip, "position", Position, TestClock.FixedUtcNow.AddSeconds(dataS));

        await Assert.That(store.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ALossAsOldAsTheRemoveWindow_IsStillRemembered()
    {
        var (clock, store) = ClockedStore();
        store.RemoveContext(Blip, TestClock.FixedUtcNow);
        clock.Advance(TimeSpan.FromMinutes(10));
        store.GetVessels();

        store.Apply(Blip, "position", Position, TestClock.FixedUtcNow.AddSeconds(-1));

        await Assert.That(store.Count).IsEqualTo(0);
    }
}
