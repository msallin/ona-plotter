using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the drop-without-radius clock behind ANCHOR NOT ARMED: stamped on
/// the first sighting of a pin without a radius, cleared when the gap
/// ends, and carried across a reload for the same pin only.
/// </summary>
public class AnchorIncompleteTrackerTests
{
    private const double Lat = 54.0;
    private const double Lon = 11.0;
    // ~0.000045 deg of latitude is ~5 m.
    private const double Lat5m = 54.000045;
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 18, 0, 0, TimeSpan.Zero);

    private sealed class Rig
    {
        public FakeSignalkClient Client { get; } = new();
        public InMemoryKv Kv { get; init; } = new();
        public FakeTimeProvider Time { get; init; } = new(T0);
        public AnchorIncompleteTracker Tracker { get; private set; } = null!;

        public async Task<Rig> StartAsync()
        {
            Tracker = new AnchorIncompleteTracker(Client, Kv, Time, NullLogger<AnchorIncompleteTracker>.Instance);
            await Tracker.Loaded;
            return this;
        }

        public void Drop(double lat = Lat, double lon = Lon)
        {
            Client.Data.ApplyAnchorPosition(lat, lon);
            Client.RaiseDataChanged();
        }

        public void SetRadius(double r)
        {
            Client.Data.Apply("navigation.anchor.maxRadius", r);
            Client.RaiseDataChanged();
        }

        public void Raise()
        {
            Client.Data.ClearAnchor();
            Client.RaiseDataChanged();
        }

        public async Task<AnchorIncompleteRecord?> StoredAsync()
        {
            var json = await Kv.GetAsync(AnchorIncompleteTracker.StorageKey);
            return json is null ? null
                : JsonSerializer.Deserialize(json, OnaPlotter.Services.Json.OnaJsonContext.Default.AnchorIncompleteRecord);
        }
    }

    private static Task<Rig> NewRig(InMemoryKv? kv = null) =>
        new Rig { Kv = kv ?? new InMemoryKv() }.StartAsync();

    /// <summary>Reloaded at minute 4 of a gap, on a clock that can be
    /// set.</summary>
    private static async Task<(Rig Rig, SleepingTimeProvider Clock)> ReloadedAsync()
    {
        var clock = new SleepingTimeProvider();
        var kv = await KvWith(Lat, Lon, clock.GetUtcNow().AddMinutes(-4));
        return (await new Rig { Kv = kv, Time = clock }.StartAsync(), clock);
    }

    private static async Task<InMemoryKv> KvWith(double lat, double lon, DateTimeOffset since)
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(AnchorIncompleteTracker.StorageKey, JsonSerializer.Serialize(
            new AnchorIncompleteRecord(lat, lon, since.UtcDateTime),
            OnaPlotter.Services.Json.OnaJsonContext.Default.AnchorIncompleteRecord));
        return kv;
    }

    [Test]
    public async Task Stamps_On_The_Edge()
    {
        var r = await NewRig();
        await Assert.That(r.Tracker.IncompleteFor).IsNull();

        r.Drop();
        await Assert.That(r.Tracker.IncompleteFor).IsEqualTo(TimeSpan.Zero);

        // Later ticks of the same state keep the first stamp.
        r.Time.Advance(TimeSpan.FromMinutes(3));
        r.Client.RaiseDataChanged();
        await Assert.That(r.Tracker.IncompleteFor).IsEqualTo(TimeSpan.FromMinutes(3));
    }

    [Test]
    public async Task Clears_When_Radius_Arrives()
    {
        var r = await NewRig();
        r.Drop();
        r.SetRadius(40);
        await Assert.That(r.Tracker.IncompleteFor).IsNull();
    }

    [Test]
    public async Task Clears_When_Pin_Goes()
    {
        var r = await NewRig();
        r.Drop();
        r.Raise();
        await Assert.That(r.Tracker.IncompleteFor).IsNull();
    }

    [Test]
    public async Task Persists_On_Edge_And_Removes_On_Clear()
    {
        var r = await NewRig();
        r.Drop();
        var stored = await r.StoredAsync();
        await Assert.That(stored).IsEqualTo(new AnchorIncompleteRecord(Lat, Lon, T0.UtcDateTime));

        r.SetRadius(40);
        await Assert.That(await r.StoredAsync()).IsNull();
    }

    [Test]
    public async Task Reload_Adopts_Earlier_Stamp_For_The_Same_Pin()
    {
        // Helm reloads at minute 4 of the gap: the clock keeps running
        // from the drop, not from the reload.
        var kv = await KvWith(Lat, Lon, T0.AddMinutes(-4));
        var r = await NewRig(kv);
        r.Drop();
        await Assert.That(r.Tracker.IncompleteFor).IsEqualTo(TimeSpan.FromMinutes(4));
        await Assert.That((await r.StoredAsync())!.SinceUtc).IsEqualTo(T0.AddMinutes(-4).UtcDateTime);
    }

    [Test]
    public async Task A_Clock_Set_Back_After_A_Reload_Holds_Up_Nothing()
    {
        // Set right between the read and the pin, which comes a minute later,
        // and once more after it.
        var (r, clock) = await ReloadedAsync();
        clock.Sleeps(TimeSpan.FromHours(-1));
        r.Time.Advance(TimeSpan.FromMinutes(1));
        r.Drop();
        await Assert.That(r.Tracker.IncompleteFor).IsEqualTo(TimeSpan.FromMinutes(5));

        clock.Sleeps(TimeSpan.FromHours(-1));
        r.Time.Advance(TimeSpan.FromMinutes(1));
        await Assert.That(r.Tracker.IncompleteFor).IsEqualTo(TimeSpan.FromMinutes(6));
    }

    [Test]
    public async Task Startup_Without_Anchor_Data_Keeps_The_Stored_Stamp()
    {
        // Other deltas arrive before the anchor pin after a reload: the
        // stored stamp must survive until the pin shows up.
        var kv = await KvWith(Lat, Lon, T0.AddMinutes(-4));
        var r = await NewRig(kv);
        r.Client.RaiseDataChanged();
        r.Drop();
        await Assert.That(r.Tracker.IncompleteFor).IsEqualTo(TimeSpan.FromMinutes(4));
    }

    [Test]
    public async Task Ignores_Stored_Stamp_For_A_Pin_5m_Away()
    {
        var kv = await KvWith(Lat5m, Lon, T0.AddMinutes(-4));
        var r = await NewRig(kv);
        r.Drop();
        await Assert.That(r.Tracker.IncompleteFor).IsEqualTo(TimeSpan.Zero);
        await Assert.That((await r.StoredAsync())!.Latitude).IsEqualTo(Lat);
    }

    [Test]
    public async Task Ignores_A_Future_Stamp()
    {
        // Clock moved back since the stamp was written.
        var kv = await KvWith(Lat, Lon, T0.AddMinutes(30));
        var r = await NewRig(kv);
        r.Drop();
        await Assert.That(r.Tracker.IncompleteFor).IsEqualTo(TimeSpan.Zero);
    }

    [Test]
    public async Task Armed_Anchor_Drops_A_Stale_Stored_Stamp()
    {
        // Radius was set on another plotter while this one was closed.
        var kv = await KvWith(Lat, Lon, T0.AddMinutes(-30));
        var r = await NewRig(kv);
        r.Client.Data.ApplyAnchorPosition(Lat, Lon);
        r.SetRadius(40);
        await Assert.That(await r.StoredAsync()).IsNull();

        r.Raise();
        r.Drop();
        await Assert.That(r.Tracker.IncompleteFor).IsEqualTo(TimeSpan.Zero);
    }

    [Test]
    public async Task Corrupt_Json_Treated_As_Empty()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(AnchorIncompleteTracker.StorageKey, "{not json");
        var r = await NewRig(kv);
        r.Drop();
        await Assert.That(r.Tracker.IncompleteFor).IsEqualTo(TimeSpan.Zero);
    }

    /// <summary>The browser refuses every read.</summary>
    private sealed class UnreadableKv : InMemoryKv
    {
        public override Task<string?> GetAsync(string key, CancellationToken ct = default) =>
            Task.FromException<string?>(new InvalidOperationException("storage is blocked"));
    }

    [Test]
    public async Task A_Failing_Read_Treated_As_Empty()
    {
        var kv = new UnreadableKv();
        var r = await NewRig(kv);
        r.Drop();
        await Assert.That(r.Tracker.IncompleteFor).IsEqualTo(TimeSpan.Zero);
        await Assert.That(kv.Values.Keys).Contains(AnchorIncompleteTracker.StorageKey);
    }

    [Test]
    public async Task ReDrop_At_A_New_Position_Restamps()
    {
        // Re-drop elsewhere without a radius in between.
        var r = await NewRig();
        r.Drop();
        r.Time.Advance(TimeSpan.FromMinutes(7));
        r.Drop(Lat5m);
        await Assert.That(r.Tracker.IncompleteFor).IsEqualTo(TimeSpan.Zero);
    }

    [Test]
    public async Task Data_Before_Load_Is_Reconciled_After_It()
    {
        // The pin arrives while the stored stamp is still being read: the
        // earlier stamp still wins and nothing overwrote it in between.
        var kv = new GatedKv(await KvWith(Lat, Lon, T0.AddMinutes(-4)));
        var client = new FakeSignalkClient();
        var tracker = new AnchorIncompleteTracker(client, kv, new FakeTimeProvider(T0),
            NullLogger<AnchorIncompleteTracker>.Instance);
        client.Data.ApplyAnchorPosition(Lat, Lon);
        client.RaiseDataChanged();
        await Assert.That(kv.Writes).IsEqualTo(0);

        kv.Release();
        await tracker.Loaded;
        await Assert.That(tracker.IncompleteFor).IsEqualTo(TimeSpan.FromMinutes(4));
    }

    [Test]
    public async Task A_Pin_Gone_Before_The_Read_Ends_Leaves_The_Stored_Stamp_To_The_Next_One()
    {
        // Nothing is known of the stored gap yet, so nothing is removed.
        var kv = new GatedKv(await KvWith(Lat, Lon, T0.AddMinutes(-4)));
        var client = new FakeSignalkClient();
        var tracker = new AnchorIncompleteTracker(client, kv, new FakeTimeProvider(T0),
            NullLogger<AnchorIncompleteTracker>.Instance);
        client.Data.ApplyAnchorPosition(Lat, Lon);
        client.RaiseDataChanged();
        client.Data.ClearAnchor();
        client.RaiseDataChanged();
        await Assert.That(tracker.IncompleteFor).IsNull();
        await Assert.That(kv.Writes).IsEqualTo(0);

        kv.Release();
        await tracker.Loaded;
        client.Data.ApplyAnchorPosition(Lat, Lon);
        client.RaiseDataChanged();
        await Assert.That(tracker.IncompleteFor).IsEqualTo(TimeSpan.FromMinutes(4));
    }

    [Test]
    [Arguments(119.0, true)]
    [Arguments(120.0, true)]
    [Arguments(121.0, false)]
    public async Task Adopts_A_Stored_Stamp_Only_Up_To_120_Min_Old(double ageMinutes, bool adopted)
    {
        // App closed during an earlier gap, anchor raised elsewhere, new
        // drop at the same spot hours later: no instant Danger.
        var kv = await KvWith(Lat, Lon, T0.AddMinutes(-ageMinutes));
        var r = await NewRig(kv);
        r.Drop();
        await Assert.That(r.Tracker.IncompleteFor).IsEqualTo(TimeSpan.FromMinutes(adopted ? ageMinutes : 0));
    }

    [Test]
    public async Task Settled_Data_Without_Anchor_Drops_The_Stored_Stamp()
    {
        // Opened after the anchor was raised while this plotter was closed:
        // the stored gap is over, and a later drop at the same spot starts
        // a fresh clock.
        var kv = await KvWith(Lat, Lon, T0.AddMinutes(-4));
        var r = await NewRig(kv);
        r.Client.Connect();
        r.Client.Data.ApplyPosition(Lat, Lon);
        r.Time.Advance(AnchorIncompleteTracker.SettleAfterConnect);
        r.Client.RaiseDataChanged();
        await Assert.That(await r.StoredAsync()).IsNull();

        r.Drop();
        await Assert.That(r.Tracker.IncompleteFor).IsEqualTo(TimeSpan.Zero);
    }

    [Test]
    public async Task A_Link_That_Stood_Before_The_Tracker_Settles_Too()
    {
        var r = new Rig { Kv = await KvWith(Lat, Lon, T0.AddMinutes(-4)) };
        r.Client.Connect();
        await r.StartAsync();
        r.Client.Data.ApplyPosition(Lat, Lon);

        r.Time.Advance(AnchorIncompleteTracker.SettleAfterConnect);
        r.Client.RaiseDataChanged();

        await Assert.That(await r.StoredAsync()).IsNull();
    }

    [Test]
    public async Task Unsettled_Data_Without_Anchor_Keeps_The_Stored_Stamp()
    {
        // Own position arrived but the replay may still be landing.
        var kv = await KvWith(Lat, Lon, T0.AddMinutes(-4));
        var r = await NewRig(kv);
        r.Client.Connect();
        r.Client.Data.ApplyPosition(Lat, Lon);
        r.Time.Advance(TimeSpan.FromSeconds(2));
        r.Client.RaiseDataChanged();
        await Assert.That(await r.StoredAsync()).IsNotNull();
    }

    [Test]
    public async Task A_Clock_Set_Forward_Does_Not_Settle_The_Data()
    {
        var (r, clock) = await ReloadedAsync();
        r.Client.Connect();
        r.Client.Data.ApplyPosition(Lat, Lon);
        clock.Sleeps(TimeSpan.FromHours(1));
        r.Client.RaiseDataChanged();
        await Assert.That(await r.StoredAsync()).IsNotNull();
    }

    [Test]
    public async Task Settled_Without_Own_Fix_Keeps_The_Stored_Stamp()
    {
        // Connected but no self data at all yet: nothing says "no anchor".
        var kv = await KvWith(Lat, Lon, T0.AddMinutes(-4));
        var r = await NewRig(kv);
        r.Client.Connect();
        r.Time.Advance(TimeSpan.FromMinutes(1));
        r.Client.RaiseDataChanged();
        await Assert.That(await r.StoredAsync()).IsNotNull();
    }

    [Test]
    public async Task Disconnected_Never_Counts_As_Settled()
    {
        var kv = await KvWith(Lat, Lon, T0.AddMinutes(-4));
        var r = await NewRig(kv);
        r.Client.Connect();
        r.Client.Data.ApplyPosition(Lat, Lon);
        r.Client.Disconnect();
        r.Time.Advance(TimeSpan.FromMinutes(1));
        r.Client.RaiseDataChanged();
        await Assert.That(await r.StoredAsync()).IsNotNull();
    }

    [Test]
    public async Task Pin_During_An_Empty_Read_Is_Persisted_After_It()
    {
        // The pin arrives while the (empty) stored record is being read:
        // once the read completes the live stamp is saved, so a reload
        // keeps counting from it.
        var kv = new GatedKv(new InMemoryKv());
        var client = new FakeSignalkClient();
        var tracker = new AnchorIncompleteTracker(client, kv, new FakeTimeProvider(T0),
            NullLogger<AnchorIncompleteTracker>.Instance);
        client.Data.ApplyAnchorPosition(Lat, Lon);
        client.RaiseDataChanged();

        kv.Release();
        await tracker.Loaded;
        var json = await kv.GetAsync(AnchorIncompleteTracker.StorageKey);
        var stored = JsonSerializer.Deserialize(json!, OnaPlotter.Services.Json.OnaJsonContext.Default.AnchorIncompleteRecord);
        await Assert.That(stored).IsEqualTo(new AnchorIncompleteRecord(Lat, Lon, T0.UtcDateTime));
    }

    [Test]
    public async Task Ending_A_Gap_Keeps_Another_Tabs_Newer_Record()
    {
        // Two tabs share the key. Tab B saved a newer drop; tab A then sees
        // its own older gap end and must not erase B's record.
        var r = await NewRig();
        r.Drop();
        var newer = new AnchorIncompleteRecord(Lat5m, Lon, T0.AddMinutes(3).UtcDateTime);
        await r.Kv.SetAsync(AnchorIncompleteTracker.StorageKey,
            JsonSerializer.Serialize(newer, OnaPlotter.Services.Json.OnaJsonContext.Default.AnchorIncompleteRecord));

        r.Raise();
        await Assert.That(await r.StoredAsync()).IsEqualTo(newer);
    }

    [Test]
    public async Task Dropping_A_Stale_Stored_Record_Keeps_A_Replaced_One()
    {
        // Settled without an anchor: this tab drops the record it loaded,
        // but not one another tab wrote in the meantime.
        var kv = await KvWith(Lat, Lon, T0.AddMinutes(-4));
        var r = await NewRig(kv);
        var newer = new AnchorIncompleteRecord(Lat5m, Lon, T0.UtcDateTime);
        await kv.SetAsync(AnchorIncompleteTracker.StorageKey,
            JsonSerializer.Serialize(newer, OnaPlotter.Services.Json.OnaJsonContext.Default.AnchorIncompleteRecord));
        r.Client.Connect();
        r.Client.Data.ApplyPosition(Lat, Lon);
        r.Time.Advance(AnchorIncompleteTracker.SettleAfterConnect);
        r.Client.RaiseDataChanged();
        await Assert.That(await r.StoredAsync()).IsEqualTo(newer);
    }

    [Test]
    public async Task Ending_A_Gap_Uses_The_Stores_Compare_And_Remove()
    {
        // The removal is one store call with the exact text this tracker
        // wrote, never a bare remove: the store compares and removes in one
        // step so another tab's write in between survives.
        var kv = new ConditionalKv();
        var client = new FakeSignalkClient();
        var tracker = new AnchorIncompleteTracker(client, kv, new FakeTimeProvider(T0),
            NullLogger<AnchorIncompleteTracker>.Instance);
        await tracker.Loaded;
        client.Data.ApplyAnchorPosition(Lat, Lon);
        client.RaiseDataChanged();
        string written = kv.Values[AnchorIncompleteTracker.StorageKey];

        client.Data.ClearAnchor();
        client.RaiseDataChanged();

        await Assert.That(kv.PlainRemoves).IsEqualTo(0);
        await Assert.That(kv.ConditionalRemoves).IsEquivalentTo([written]);
    }

    /// <summary>Tells conditional removes from plain ones.</summary>
    private sealed class ConditionalKv : InMemoryKv, OnaPlotter.Services.IKeyValueStore
    {
        public int PlainRemoves { get; private set; }
        public List<string> ConditionalRemoves { get; } = [];
        public override Task RemoveAsync(string key, CancellationToken ct = default)
        {
            PlainRemoves++;
            return base.RemoveAsync(key, ct);
        }
        public Task<bool> ReplaceIfEqualsAsync(string key, string? expected, string? value, CancellationToken ct = default)
        {
            if (value is null) ConditionalRemoves.Add(expected!);
            bool match = Values.TryGetValue(key, out var v) && v == expected;
            if (match && value is null) Values.Remove(key);
            else if (match) Values[key] = value!;
            return Task.FromResult(match);
        }
    }

    /// <summary>KV whose first read waits for <see cref="Release"/>.</summary>
    private sealed class GatedKv(InMemoryKv inner) : OnaPlotter.Services.IKeyValueStore
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Writes { get; private set; }
        public void Release() => _gate.SetResult();
        public async Task<string?> GetAsync(string key, CancellationToken ct = default)
        {
            await _gate.Task;
            return await inner.GetAsync(key, ct);
        }
        public Task SetAsync(string key, string value, CancellationToken ct = default)
        {
            Writes++;
            return inner.SetAsync(key, value, ct);
        }
        public Task RemoveAsync(string key, CancellationToken ct = default)
        {
            Writes++;
            return inner.RemoveAsync(key, ct);
        }
    }
}
