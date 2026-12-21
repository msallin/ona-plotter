using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Mob;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests.Services.Mob;

/// <summary>
/// Pins the MobService contract from both sides: the local-first
/// happy path (raise -> POST -> WS echo -> single canonical entry)
/// and the failure / recovery edges (offline retry, late sync,
/// duplicates, reload, dispose).
///
/// <para>Every test runs against a hand-rolled fake API + store +
/// in-memory KV + a <see cref="TimerAwareFakeTimeProvider"/> so the
/// retry-loop backoff is deterministic. The retry-loop Task is exposed
/// by <c>MobService.GetRaiseLoopForTest</c> and awaited explicitly
/// instead of polling on a wall-clock <c>Task.Delay</c>.</para>
///
/// <para>Advancing the clock: the loops record their API call and only
/// afterwards arm the backoff timer, so "the call happened" is not a
/// safe moment to advance - the advance can land first and the timer
/// then parks forever. Advance through
/// <see cref="TimerAwareFakeTimeProvider.AdvanceWhenArmedAsync"/>,
/// which waits for the timer itself.</para>
/// </summary>
public class MobServiceTests
{
    private const string MobPathPrefix = "notifications.mob.";

    /// <summary>Test harness wiring real MobService against fakes.
    /// Implements IDisposable so every test uses
    /// <c>using var f = NewFixture()</c> - guarantees the retry
    /// loop is cancelled at scope exit even if an assertion fails.
    /// Without this, a Task.Run loop suspended on FakeTimeProvider
    /// Delay or on the fake API's SuspendRaise gate would leak into
    /// the next test and the dotnet runner would hang at suite
    /// shutdown waiting for the parked tasks.</summary>
    private sealed class Fixture : IDisposable
    {
        public MobService Service { get; }
        public FakeNotificationsApi Api { get; }
        public ServerNotificationStore Store { get; }
        public InMemoryKv Kv { get; }
        public TimerAwareFakeTimeProvider Clock { get; }

        public Fixture(MobService svc, FakeNotificationsApi api,
            ServerNotificationStore store, InMemoryKv kv, TimerAwareFakeTimeProvider clock)
        {
            Service = svc;
            Api = api;
            Store = store;
            Kv = kv;
            Clock = clock;
        }

        public void Dispose() => Service.Dispose();
    }

    /// <summary>Builds the service exactly as production wires it:
    /// every collaborator present, defaulting to inert fakes.</summary>
    private static MobService NewService(
        FakeNotificationsApi api, ServerNotificationStore store, InMemoryKv kv,
        ResolvedPositionStore positions, TimeProvider clock,
        FakeWaypointApi? waypoints = null, FakeWaypointReader? reader = null,
        FakeToastService? toasts = null, FakeSignalkClient? signalk = null) =>
        new(api, store, kv, positions, clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MobService>.Instance,
            waypoints ?? new FakeWaypointApi(),
            reader ?? new FakeWaypointReader(),
            toasts ?? new FakeToastService(),
            signalk ?? new FakeSignalkClient());

    private static Fixture NewFixture()
    {
        var api = new FakeNotificationsApi();
        var store = new ServerNotificationStore();
        var kv = new InMemoryKv();
        var positions = new ResolvedPositionStore(kv);
        var clock = new TimerAwareFakeTimeProvider(new DateTimeOffset(2026, 5, 3, 12, 0, 0, TimeSpan.Zero));
        var svc = NewService(api, store, kv, positions, clock);
        return new Fixture(svc, api, store, kv, clock);
    }

    /// <summary>Fixture overload that hands back the fake waypoint API.
    /// Exercises the MOB-as-waypoint composition: every RaiseAsync also
    /// pins a paired waypoint with isMob/isActive metadata, and
    /// ClearAsync flips the waypoint to isActive=false. The waypoint
    /// API is the observable side; the waypoint cache is an empty
    /// fake.</summary>
    private static (Fixture f, FakeWaypointApi waypoints) NewFixtureWithWaypoints(
        TimeZoneInfo? localTimeZone = null)
    {
        var api = new FakeNotificationsApi();
        var store = new ServerNotificationStore();
        var kv = new InMemoryKv();
        var positions = new ResolvedPositionStore(kv);
        var clock = new TimerAwareFakeTimeProvider(new DateTimeOffset(2026, 5, 3, 12, 0, 0, TimeSpan.Zero));
        // Pin a non-UTC local zone by default so the local-vs-UTC
        // contract on the MOB waypoint name (helm watch, not UTC)
        // is observable from tests. CET (UTC+02:00 in May / DST) is
        // the codebase author's home zone and a recognisable +02
        // offset.
        clock.SetLocalTimeZone(localTimeZone ?? TimeZoneInfo.CreateCustomTimeZone(
            "Test+02", TimeSpan.FromHours(2), "Test+02", "Test+02"));
        var waypoints = new FakeWaypointApi();
        var svc = NewService(api, store, kv, positions, clock, waypoints: waypoints);
        return (new Fixture(svc, api, store, kv, clock), waypoints);
    }

    private static (Fixture f, FakeWaypointApi waypoints, FakeWaypointReader reader) NewFixtureWithWaypointsAndReader()
    {
        var api = new FakeNotificationsApi();
        var store = new ServerNotificationStore();
        var kv = new InMemoryKv();
        var positions = new ResolvedPositionStore(kv);
        var clock = new TimerAwareFakeTimeProvider(new DateTimeOffset(2026, 5, 3, 12, 0, 0, TimeSpan.Zero));
        clock.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone(
            "Test+02", TimeSpan.FromHours(2), "Test+02", "Test+02"));
        var waypoints = new FakeWaypointApi();
        var reader = new FakeWaypointReader();
        var svc = NewService(api, store, kv, positions, clock, waypoints: waypoints, reader: reader);
        return (new Fixture(svc, api, store, kv, clock), waypoints, reader);
    }

    /// <summary>Spin-wait until <paramref name="waypoints"/> has
    /// recorded at least <paramref name="target"/> CreateAsync calls.
    /// CreateMobWaypointAsync is fired-and-forgotten from RaiseAsync
    /// so the test can return before the POST lands; the wait gives
    /// the background continuation a deterministic observation window
    /// without a wall-clock sleep.</summary>
    private static Task WaitForWaypointCreateAsync(FakeWaypointApi waypoints, int target) =>
        WaitUntilAsync(() => waypoints.CreateCalls.Count >= target, $"{target} waypoint create call(s)");

    /// <summary>Awaits the background retry loop for a localId. Used
    /// in place of wall-clock Task.Delay so tests are deterministic.
    /// Returns immediately if the loop already exited (success or
    /// cancel); otherwise blocks until the Task.Run handle completes.
    /// Tests that expect the loop to PARK indefinitely (e.g. on a
    /// fake-clock backoff with no advance) wait for the parked timer
    /// instead - see <see cref="TimerAwareFakeTimeProvider.WaitForTimersCreatedAsync"/>.</summary>
    private static Task AwaitRaiseLoopAsync(MobService svc, string localId)
    {
        var t = svc.GetRaiseLoopForTest(localId);
        // Real-time safety net only: a loop parked on an un-advanced
        // fake timer fails the test instead of hanging the run.
        return t?.WaitAsync(LoopSafetyTimeout) ?? Task.CompletedTask;
    }

    /// <summary>Upper bound for awaiting a background loop or polling
    /// a fire-and-forget continuation. Only reached when the code under
    /// test is broken.</summary>
    private static readonly TimeSpan LoopSafetyTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Polls <paramref name="condition"/> until it holds and
    /// throws when <see cref="LoopSafetyTimeout"/> passes first. For
    /// fire-and-forget continuations with no task to await; the throw
    /// turns a missed condition into a named failure rather than a
    /// silent fall-through.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow + LoopSafetyTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Timed out waiting for: {description}");
            await Task.Delay(5);
        }
    }

    /// <summary>The writes the server applied to the MOB pin, in order.
    /// The pin is the waypoint the create PUT targets; writes to any
    /// other waypoint are left out, so "the last write" is per pin.</summary>
    private static List<FakeWaypointApi.ServerWrite> PinWrites(FakeWaypointApi waypoints)
    {
        var pinId = waypoints.PutCalls.First(p => p.IsActive != false).Id;
        return [.. waypoints.ServerWrites.Where(w => w.Id == pinId)];
    }

    /// <summary>Alarm-id rewrites sent: UpdateAsync calls that keep the pin
    /// active. A remote-clear deactivate also goes through UpdateAsync
    /// (with isActive=false) and is not counted.</summary>
    private static int RewriteCalls(FakeWaypointApi waypoints) =>
        waypoints.UpdateCalls.Count(u => u.IsActive == true);

    /// <summary>Waits until the server has applied at least
    /// <paramref name="count"/> deactivates to the MOB pin. A deactivate
    /// is recorded in PutCalls when sent and in ServerWrites only once
    /// applied, so assertions on the pin's final state wait for this.</summary>
    private static Task WaitForAppliedDeactivatesAsync(FakeWaypointApi waypoints, int count) =>
        WaitUntilAsync(() => PinWrites(waypoints).Count(w => w.IsActive == false) >= count,
            $"{count} applied deactivate(s) on the pin");

    // ------------------------------------------------------------
    // Local-first happy path
    // ------------------------------------------------------------

    [Test]
    public async Task RaiseAsync_Seeds_Store_Immediately_With_Local_Synthetic()
    {
        // Local-first contract: the alarm pipeline must see the
        // notification before the background POST returns.
        using var f = NewFixture();
        f.Api.SuspendRaise = true;   // POST never completes within the test

        var localId = await f.Service.RaiseAsync("Person Overboard!", 47.5, 8.5);

        var path = MobPathPrefix + localId;
        var entry = f.Store.Active.FirstOrDefault(n => n.Path == path);
        await Assert.That(entry).IsNotNull();
        await Assert.That(entry!.State).IsEqualTo("emergency");
        await Assert.That(entry.Latitude).IsEqualTo(47.5);
        await Assert.That(entry.Longitude).IsEqualTo(8.5);
        // canSilence must be false on emergency state per SK v2 spec.
        await Assert.That(entry.Status).IsNotNull();
        await Assert.That(entry.Status!.CanSilence).IsFalse();
    }

    [Test]
    public async Task RaiseAsync_With_Null_Message_Uses_Default_Banner_Copy()
    {
        // Covers the null half of the default-message branch.
        using var f = NewFixture();
        f.Api.SuspendRaise = true;

        var localId = await f.Service.RaiseAsync(null, 47.5, 8.5);

        var entry = f.Store.Active.First(n => n.Path == MobPathPrefix + localId);
        await Assert.That(entry.Message).IsEqualTo(MobService.DefaultRaiseMessage);
    }

    [Test]
    public async Task RaiseAsync_With_Whitespace_Message_Falls_Back_To_Default()
    {
        // Covers the IsNullOrWhiteSpace half of the
        // default-message branch.
        using var f = NewFixture();
        f.Api.SuspendRaise = true;

        var localId = await f.Service.RaiseAsync("   ", 47.5, 8.5);

        var entry = f.Store.Active.First(n => n.Path == MobPathPrefix + localId);
        await Assert.That(entry.Message).IsEqualTo(MobService.DefaultRaiseMessage);
    }

    [Test]
    public async Task RaiseAsync_With_Null_Position_Stores_Entry_Without_Coords()
    {
        // The SK MOB notification value's position block
        // is allowed to be null (no GPS at trigger time). Pin that
        // the service handles it without throwing.
        using var f = NewFixture();
        f.Api.SuspendRaise = true;

        var localId = await f.Service.RaiseAsync("MOB", latitude: null, longitude: null);

        var entry = f.Store.Active.First(n => n.Path == MobPathPrefix + localId);
        await Assert.That(entry.Latitude).IsNull();
        await Assert.That(entry.Longitude).IsNull();
    }

    [Test]
    public async Task RaiseAsync_Persists_Pending_Entry_To_Kv()
    {
        using var f = NewFixture();
        f.Api.SuspendRaise = true;

        var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);

        var stored = await f.Kv.GetAsync("mob.pendingRaise.v1");
        await Assert.That(stored).IsNotNull();
        await Assert.That(stored!).Contains(localId);
    }

    [Test]
    public async Task RaiseAsync_Posts_To_Api_With_Message()
    {
        using var f = NewFixture();

        var localId = await f.Service.RaiseAsync("Crew overboard portside", 47.5, 8.5);
        await AwaitRaiseLoopAsync(f.Service, localId);

        await Assert.That(f.Api.RaiseMobCalls.Count).IsEqualTo(1);
        await Assert.That(f.Api.RaiseMobCalls[0]).IsEqualTo("Crew overboard portside");
    }

    [Test]
    public async Task RaiseAsync_With_Waypoint_Api_Creates_Mob_Waypoint()
    {
        // MOB-as-waypoint composition: RaiseAsync must pair every
        // notification with a waypoint carrying isMob=true,
        // isActive=true, mobAlarmId=<localId>. The helm sees the
        // pulsing-red icon variant of the waypoint and any plotter
        // observing the corresponding notifications.mob.* delta can
        // correlate it via mobAlarmId.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            f.Api.SuspendRaise = true;   // keep the notification POST parked

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await WaitForWaypointCreateAsync(waypoints, target: 1);

            await Assert.That(waypoints.CreateCalls.Count).IsEqualTo(1);
            var call = waypoints.CreateCalls[0];
            await Assert.That(call.Latitude).IsEqualTo(47.5);
            await Assert.That(call.Longitude).IsEqualTo(8.5);
            await Assert.That(call.IsMob).IsTrue();
            await Assert.That(call.IsActive).IsTrue();
            await Assert.That(call.MobAlarmId).IsEqualTo(localId);
            // Name uses local time (helm watch), not UTC. Fixture
            // clock is UTC 12:00:00 with a UTC+02 local zone -> the
            // helm sees 14:00:00. This pin guards the helm-vs-UTC
            // contract; a refactor that swapped to DateTime.UtcNow
            // would render "MOB: 12:00:00" and fail here.
            await Assert.That(call.Name).IsEqualTo("MOB: 14:00:00");
            // Description is intentionally null - the casualty
            // position rides in geometry; duplicating it in a free-
            // text field would leak PII into log + support-bundle
            // surfaces and inflate the wire payload.
            await Assert.That(call.Description).IsNull();
        }
    }

    [Test]
    public async Task RaiseAsync_Mob_Waypoint_Name_Honours_Different_TimeZone()
    {
        // Cross-tz pin for the local-vs-UTC contract: a UTC+09 helm
        // (e.g. cruising in Japan) must see "MOB: 21:00:00" given
        // the fixture's UTC 12:00:00 clock. Flushes a regression
        // where the formatter uses GetUtcNow / DateTime.UtcNow,
        // which would always render 12:00:00 regardless of zone.
        var jpZone = TimeZoneInfo.CreateCustomTimeZone(
            "Test+09", TimeSpan.FromHours(9), "Test+09", "Test+09");
        var (f, waypoints) = NewFixtureWithWaypoints(jpZone);
        using (f)
        {
            f.Api.SuspendRaise = true;

            await f.Service.RaiseAsync("MOB", 35.0, 139.0);
            await WaitForWaypointCreateAsync(waypoints, target: 1);

            await Assert.That(waypoints.CreateCalls[0].Name).IsEqualTo("MOB: 21:00:00");
        }
    }

    [Test]
    public async Task RaiseAsync_Without_Position_Skips_Waypoint_Create()
    {
        // Helm flagged that hitting MOB without a GPS fix must still
        // raise the alarm (banner + audio) - the chart marker has no
        // coords to draw against and that's acceptable. The waypoint
        // is similarly skipped: a SK waypoint requires lat/lon, so a
        // null-coord raise stays notification-only.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            f.Api.SuspendRaise = true;

            var localId = await f.Service.RaiseAsync("MOB", latitude: null, longitude: null);

            // RaiseAsync decides synchronously whether to start the
            // waypoint create, so there is no continuation to wait for.
            await Assert.That(waypoints.CreateCalls.Count).IsEqualTo(0);
            // Notification side still landed - alarm pipeline armed.
            var entry = f.Store.Active.First(n => n.Path == MobPathPrefix + localId);
            await Assert.That(entry.Latitude).IsNull();
        }
    }

    [Test]
    public async Task RaiseAsync_With_5Arg_Ctor_Stores_Notification_Without_Throw()
    {
        // 5-arg ctor compat (no waypoint API): callers / test ctors
        // that omit it must not regress when the
        // optional waypoint dep is absent. Notification side must
        // still operate normally - the test name reflects what's
        // observable here (5-arg ctor + notification storage),
        // not the no-call-recorded contract that needs a fake
        // waypoint API to assert (covered by RaiseAsync_With_Waypoint_Api_Creates_Mob_Waypoint
        // for the inverse).
        using var f = NewFixture();
        f.Api.SuspendRaise = true;

        var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);

        var entry = f.Store.Active.First(n => n.Path == MobPathPrefix + localId);
        await Assert.That(entry.Latitude).IsEqualTo(47.5);
    }

    [Test]
    public async Task RaiseAsync_Notification_Side_Survives_Waypoint_Create_Failure()
    {
        // Best-effort waypoint contract: a waypoint POST failure
        // (offline, server reject, schema drift) must NOT abort the
        // alarm pipeline. Helm-critical guarantee: the audible alarm
        // and banner ALWAYS fire even when the resource API is down.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            waypoints.NextCreateResult = ApiResult<string>.Fail("simulated network error");
            f.Api.SuspendRaise = true;

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await WaitForWaypointCreateAsync(waypoints, target: 1);

            // Notification synthetic landed in the store regardless
            // of the failed waypoint POST.
            var entry = f.Store.Active.First(n => n.Path == MobPathPrefix + localId);
            await Assert.That(entry.Latitude).IsEqualTo(47.5);
            await Assert.That(entry.State).IsEqualTo("emergency");
        }
    }

    [Test]
    public async Task RaiseAsync_Failed_Waypoint_Create_Surfaces_Toast_Warning()
    {
        // The helm has no chart-pin signal beyond the toast,
        // so a failed waypoint POST that only logs and dissolves into
        // the WASM console is invisible. Pin that the toast delegate
        // is invoked with a helm-readable message.
        var clock = new TimerAwareFakeTimeProvider(new DateTimeOffset(2026, 5, 3, 12, 0, 0, TimeSpan.Zero));
        var api = new FakeNotificationsApi();
        var store = new ServerNotificationStore();
        var kv = new InMemoryKv();
        var positions = new ResolvedPositionStore(kv);
        var waypoints = new FakeWaypointApi();
        var toastService = new FakeToastService();
        using var svc = NewService(api, store, kv, positions, clock, waypoints: waypoints, toasts: toastService);
        waypoints.NextCreateResult = ApiResult<string>.Fail("server 500");
        api.SuspendRaise = true;

        await svc.RaiseAsync("MOB", 47.5, 8.5);
        await WaitForWaypointCreateAsync(waypoints, target: 1);
        await WaitUntilAsync(() => toastService.Warnings.Count > 0, "waypoint-failure toast");

        // The retry-loop wording reflects the new offline-resilient
        // behaviour: the create is queued for retry rather than
        // outright failing on the first attempt. Helm sees one toast
        // (suppressed on subsequent attempts to avoid spam) carrying
        // the underlying error so they know the network is the
        // problem, not the alarm pipeline.
        var toasts = toastService.Warnings;
        await Assert.That(toasts.Count).IsEqualTo(1);
        await Assert.That(toasts[0]).Contains("MOB chart pin queued");
        await Assert.That(toasts[0]).Contains("server 500");
    }

    [Test]
    public async Task RaiseAsync_Offline_Then_Online_Eventually_Persists_Waypoint()
    {
        // Helm-flagged scenario: helm presses MOB while offline; the
        // toast confirms the alarm + the queued state, then the
        // network returns and the chart pin appears without the helm
        // having to re-raise. Pin the contract: first PUT fails
        // (simulating offline), second succeeds (network back), the
        // pending raise's WaypointPostPending flips back to false,
        // and live.CreatedWaypoint is populated.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            waypoints.NextCreateResult = ApiResult<string>.Fail("offline");
            f.Api.SuspendRaise = true;   // notification side parked - irrelevant to this test

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);

            // Network returns: subsequent PUTs succeed (NextCreateResult
            // already drained on the first call). The failed first PUT
            // arms the 1 s backoff (timer 1, the notification side is
            // parked on its gate); step past it so the retry fires.
            await f.Clock.AdvanceWhenArmedAsync(1, TimeSpan.FromSeconds(2));
            await Assert.That(waypoints.PutCalls.Count).IsGreaterThanOrEqualTo(1);

            // Wait for the loop's success path to flip
            // WaypointPostPending back to false.
            await WaitUntilAsync(
                () => f.Service.GetPendingForTest(localId) is { WaypointPostPending: false },
                "waypoint retry to land");

            var pendingFinal = f.Service.GetPendingForTest(localId);
            await Assert.That(pendingFinal).IsNotNull();
            await Assert.That(pendingFinal!.WaypointPostPending).IsFalse();
            // Both attempts went out against the SAME client-generated
            // waypoint id - retries must be idempotent on the server
            // side, not duplicating pins.
            await Assert.That(waypoints.PutCalls.Count).IsGreaterThanOrEqualTo(2);
            await Assert.That(waypoints.PutCalls[0].Id)
                .IsEqualTo(waypoints.PutCalls[^1].Id);
        }
    }

    [Test]
    public async Task RaiseAsync_Offline_Seeds_Waypoint_Into_Resource_Cache_Before_First_Put()
    {
        // Helm-flagged scenario: when MOB is raised offline the chart
        // pin must be visible IMMEDIATELY - the helm can't wait for the
        // network to come back to see where the casualty went over.
        // The contract is "local-first" symmetric with the notification
        // side: the waypoint lands in the resource cache before the
        // first PUT goes out, so the chart's OnWaypointChanged
        // subscriber draws the marker regardless of network state.
        // CreateGate parks the PUT so we can observe the cache mid-
        // flight - a successful PUT would also seed the cache via the
        // WS echo, but the failing-PUT path is the one helm cares
        // about and the one that risks dropping the marker.
        var (f, waypoints, reader) = NewFixtureWithWaypointsAndReader();
        using (f)
        {
            waypoints.CreateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Api.SuspendRaise = true;

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);

            // Wait for the create call to ENTER the gate (so we know
            // MobService has progressed past the seed point); the PUT
            // is parked, simulating "request in flight forever" which
            // is observationally identical to "offline".
            await WaitForWaypointCreateAsync(waypoints, target: 1);

            // The chart-rendering contract: ApplyLocal was called with
            // a waypoint carrying the MOB metadata + the position the
            // helm passed. The waypoint id is the client-generated
            // resource id (NOT the notification localId) - that's what
            // the JS chart layer keys on.
            await Assert.That(reader.AppliedLocal.Count).IsEqualTo(1);
            var seeded = reader.AppliedLocal[0];
            await Assert.That(seeded.Latitude).IsEqualTo(47.5);
            await Assert.That(seeded.Longitude).IsEqualTo(8.5);
            await Assert.That(seeded.IsMob).IsTrue();
            await Assert.That(seeded.IsMobActive).IsTrue();
            await Assert.That(seeded.MobAlarmId).IsEqualTo(localId);
            // The seeded id must match the PUT's id - otherwise the
            // eventual WS echo lands at a different cache slot and the
            // helm sees two pins (the seeded one and the server's twin).
            await Assert.That(seeded.Id).IsEqualTo(waypoints.PutCalls[0].Id);

            waypoints.CreateGate.TrySetResult();
        }
    }

    [Test]
    public async Task RaiseAsync_Without_Position_Does_Not_Seed_Resource_Cache()
    {
        // Mirror of RaiseAsync_Without_Position_Skips_Waypoint_Create:
        // when no GPS fix is available there's nothing to render, so
        // the optimistic seed must also short-circuit (a waypoint
        // without lat/lon would render as a marker at (0, 0) on the
        // chart). The alarm side still fires - tested elsewhere.
        var (f, waypoints, reader) = NewFixtureWithWaypointsAndReader();
        using (f)
        {
            f.Api.SuspendRaise = true;

            await f.Service.RaiseAsync("MOB", latitude: null, longitude: null);

            // RaiseAsync decides synchronously whether to start the
            // waypoint create (and its cache seed), so there is no
            // continuation to wait for.
            await Assert.That(reader.AppliedLocal.Count).IsEqualTo(0);
            await Assert.That(waypoints.PutCalls.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Clear_Before_Waypoint_Exists_Seeds_No_Active_Pin()
    {
        // The helm clears while the waypoint create is still saving its
        // id, before it has seeded the pin or sent a PUT. The clear finds
        // no waypoint to deactivate, so the create must not seed an
        // active pin afterwards: nothing would ever flip it.
        var (f, waypoints, reader) = NewFixtureWithWaypointsAndReader();
        using (f)
        {
            f.Api.SuspendRaise = true;
            var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Kv.ParkWhen = value => value.Contains("\"WaypointPostPending\":true");
            f.Kv.ParkNextSet = parked;

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            var create = f.Service.GetWaypointCreateForTest(localId);
            await Assert.That(create).IsNotNull();
            await Assert.That(create!.IsCompleted).IsFalse();

            await f.Service.ClearAsync(localId);
            parked.SetResult();
            await create.WaitAsync(LoopSafetyTimeout);

            await Assert.That(reader.AppliedLocal.Any(w => w.IsMobActive)).IsFalse();
            await Assert.That(waypoints.PutCalls.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task ClearAsync_Offline_Applies_Local_Waypoint_Deactivate_Before_Server_Catches_Up()
    {
        // Helm-flagged scenario (companion of the offline-raise fix):
        // when the helm clears MOB while offline the chart pin must
        // visually deactivate IMMEDIATELY, not after the network
        // returns. The contract is mirror of the raise side - apply
        // a deactivated clone to the resource cache synchronously in
        // ClearAsync; let the retry loop converge the server. Without
        // this, an offline clear leaves the helm staring at a still-
        // pulsing red marker while the alarm banner has already gone.
        var (f, waypoints, reader) = NewFixtureWithWaypointsAndReader();
        using (f)
        {
            // Get a real MOB into the cache via RaiseAsync first.
            // SuspendRaise pins the notification side; the waypoint
            // create still lands so we have a wp in the reader.
            f.Api.SuspendRaise = true;
            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await WaitForWaypointCreateAsync(waypoints, target: 1);
            int appliedAfterRaise = reader.AppliedLocal.Count;

            // Park the deactivate PUT so the test observes the cache
            // before the server has applied (or answered) it.
            waypoints.DeactivateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleared = await f.Service.ClearAsync(localId);

            await Assert.That(cleared).IsTrue();
            // Local deactivate landed on the reader as a fresh
            // ApplyLocal call. The waypoint instance carries the new
            // IsMobActive=false flag - that's what the chart layer
            // reads to switch from pulsing to solid icon.
            await Assert.That(reader.AppliedLocal.Count).IsGreaterThan(appliedAfterRaise);
            var deactivated = reader.AppliedLocal[^1];
            await Assert.That(deactivated.IsMob).IsTrue();
            await Assert.That(deactivated.IsMobActive).IsFalse();
            await Assert.That(deactivated.MobAlarmId).IsEqualTo(localId);
            // The server has not applied the deactivate: the cache moved
            // on its own.
            await Assert.That(PinWrites(waypoints).Any(w => w.IsActive == false)).IsFalse();

            waypoints.DeactivateGate.TrySetResult();
            await WaitForAppliedDeactivatesAsync(waypoints, 1);
        }
    }

    [Test]
    public async Task ClearAsync_Offline_DELETE_Persists_And_Retries_Until_Server_Reachable()
    {
        // Full offline-clear contract: helm clears MOB while offline,
        // the local UX confirms instantly, the retry loop persists
        // the pending DELETE so a reload mid-retry continues the
        // convergence, and once the server is reachable the loop
        // drains and removes the pending entry. FailClearCount=2
        // simulates two failed attempts (first immediate, second
        // after 1s backoff), the third lands.
        using var f = NewFixture();
        f.Api.FailClearCount = 2;
        f.Store.Apply("notifications.mob.bar", "emergency", "MOB",
            id: "bar",
            status: new NotificationStatus(false, false, false, true, true));

        var ok = await f.Service.ClearAsync("bar");
        await Assert.That(ok).IsTrue();

        // First attempt fires immediately and fails; the loop then
        // parks on the 1s backoff (timer 1).
        await f.Clock.WaitForTimersCreatedAsync(1);
        // Pending entry is persisted to KV between attempts so a
        // reload mid-retry would replay it.
        var stored = await f.Kv.GetAsync("mob.pendingClear.v1");
        await Assert.That(stored).IsNotNull();
        await Assert.That(stored!).Contains("bar");

        // Drain the backoff schedule: attempt 2 fails and arms the 2s
        // backoff (timer 2), attempt 3 succeeds and the loop exits.
        var loop = f.Service.GetClearLoopForTest("bar");
        await Assert.That(loop).IsNotNull();
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await f.Clock.AdvanceWhenArmedAsync(2, TimeSpan.FromSeconds(2));
        await loop!.WaitAsync(LoopSafetyTimeout);
        await Assert.That(f.Service.GetPendingClearForTest("bar")).IsNull();
        // Storage key was wiped on the final drop.
        var storedAfter = await f.Kv.GetAsync("mob.pendingClear.v1");
        await Assert.That(storedAfter).IsNull();
        await Assert.That(f.Api.ClearCalls.Count).IsEqualTo(3);
    }

    [Test]
    public async Task ClearAsync_Treats_DELETE_404_As_Success_Not_Infinite_Retry()
    {
        // 404 on the DELETE means the server already forgot about
        // this notification (cross-plotter clear, server restart, or
        // never reached us). The clear loop must treat it as success
        // so it doesn't spin forever on a phantom id - otherwise a
        // disconnected-then-reconnected plotter would keep retrying
        // a notification that's been gone for hours.
        using var f = NewFixture();
        f.Api.NextClearStatusCode = 404;   // server says "not found"
        f.Store.Apply("notifications.mob.ghost", "emergency", "MOB",
            id: "ghost",
            status: new NotificationStatus(false, false, false, true, true));

        await f.Service.ClearAsync("ghost");
        var loop = f.Service.GetClearLoopForTest("ghost");
        if (loop is not null) await loop;

        // Loop exited after the 404 - pending entry is gone.
        await Assert.That(f.Service.GetPendingClearForTest("ghost")).IsNull();
        await Assert.That(f.Api.ClearCalls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task LoadSessionState_Replays_Persisted_PendingClear_And_Drains_On_Server_Reachable()
    {
        // Reload contract for offline clear: a PendingClear written
        // in a previous session must be replayed at startup so the
        // server-side convergence resumes without the helm having to
        // re-tap clear. Simulates the helm clearing MOB offline,
        // closing the app, reopening hours later with the server
        // back online.
        using var f = NewFixture();
        // Pre-seed the KV as if the previous session left a pending
        // clear behind. Shape matches PendingClear's JSON.
        var json = "[{\"NotificationId\":\"persisted-id\",\"NotificationDeletePending\":true," +
                   "\"WaypointId\":null,\"WaypointDeactivatePending\":false," +
                   "\"WaypointName\":null,\"WaypointLat\":null,\"WaypointLon\":null," +
                   "\"WaypointMobAlarmId\":null,\"WaypointCreatedAt\":null,\"AttemptCount\":0}]";
        await f.Kv.SetAsync("mob.pendingClear.v1", json);

        await f.Service.InitializeAsync();

        // The replay spawns a retry loop that fires DELETE on first
        // iteration.
        var loop = f.Service.GetClearLoopForTest("persisted-id");
        if (loop is not null) await loop;

        await Assert.That(f.Api.ClearCalls).Contains("persisted-id");
        // The persisted entry is drained from KV after the DELETE
        // landed so a future reload doesn't re-fire.
        await Assert.That(f.Service.GetPendingClearForTest("persisted-id")).IsNull();
    }

    [Test]
    public async Task RaiseAsync_With_Distinct_ServerId_Updates_Mob_Waypoint_AlarmId()
    {
        // Cross-plotter correlation contract. After the
        // notification REST returns a serverId different from the
        // localId, the paired waypoint's mobAlarmId must be rewritten
        // so OTHER plotters seeing notifications.mob.<serverId> can
        // find the waypoint via FindMobWaypoint's MobAlarmId scan.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            f.Api.NextServerId = "srv-distinct";

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await WaitForWaypointCreateAsync(waypoints, target: 1);
            await AwaitRaiseLoopAsync(f.Service, localId);
            // The Update is fire-and-forgotten from the retry loop's
            // success path; wait until it lands.
            await WaitUntilAsync(() => waypoints.UpdateCalls.Count > 0, "mobAlarmId waypoint update");

            await Assert.That(waypoints.UpdateCalls.Count).IsEqualTo(1);
            var update = waypoints.UpdateCalls[0];
            await Assert.That(update.IsMob).IsTrue();
            await Assert.That(update.IsActive).IsTrue();   // still active until clear
            await Assert.That(update.MobAlarmId).IsEqualTo("srv-distinct");
        }
    }

    [Test]
    public async Task RaiseAsync_Notification_Post_Before_Waypoint_Put_Still_Updates_AlarmId()
    {
        // Same cross-plotter contract when the notification POST lands
        // before the waypoint PUT - the usual order in production, as
        // both requests go to the same server and race. The alarm-id
        // rewrite must wait for the waypoint instead of skipping it.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            waypoints.CreateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Api.NextServerId = "srv-before-wp";

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await WaitForWaypointCreateAsync(waypoints, target: 1);
            // The POST succeeds while the waypoint PUT is still parked.
            await AwaitRaiseLoopAsync(f.Service, localId);
            await Assert.That(waypoints.UpdateCalls.Count).IsEqualTo(0);

            waypoints.CreateGate.TrySetResult();
            await WaitUntilAsync(() => waypoints.UpdateCalls.Count > 0, "mobAlarmId waypoint update");

            await Assert.That(waypoints.UpdateCalls.Count).IsEqualTo(1);
            await Assert.That(waypoints.UpdateCalls[0].MobAlarmId).IsEqualTo("srv-before-wp");
        }
    }

    [Test]
    public async Task Echo_Before_Post_Response_Leaves_Waypoint_Put_Running()
    {
        // The WS echo of the server twin beats the POST response, so the
        // raise loop retires the pending raise right after its success
        // path. The waypoint PUT still in flight must not be cancelled
        // with it: the pin has to reach the server and pick up the
        // server id for other plotters.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            waypoints.CreateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Api.NextServerId = "srv-echo-first";
            f.Api.BeforeRaiseSucceeds = serverId => f.Store.Apply(
                MobPathPrefix + serverId, "emergency", "MOB", id: serverId,
                status: new NotificationStatus(false, false, false, true, true));

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await WaitForWaypointCreateAsync(waypoints, target: 1);
            await AwaitRaiseLoopAsync(f.Service, localId);
            // One banner: the synthetic and the pending raise are gone.
            await Assert.That(f.Store.Active.Any(n => n.Path == MobPathPrefix + localId)).IsFalse();
            await Assert.That(f.Service.GetPendingForTest(localId)).IsNull();

            var rewrite = f.Service.GetAlarmIdRewriteForTest(localId);
            await Assert.That(rewrite).IsNotNull();
            waypoints.CreateGate.TrySetResult();
            await rewrite!.WaitAsync(LoopSafetyTimeout);

            await Assert.That(waypoints.PutCalls.Count).IsEqualTo(1);
            await Assert.That(waypoints.UpdateCalls.Count).IsEqualTo(1);
            await Assert.That(waypoints.UpdateCalls[0].MobAlarmId).IsEqualTo("srv-echo-first");
            await Assert.That(waypoints.UpdateCalls[0].IsActive).IsTrue();
        }
    }

    [Test]
    public async Task Echo_During_Waypoint_Put_Leaves_Waypoint_Put_Running()
    {
        // Usual order: POST response first, then the WS echo, which
        // reconciles and retires the pending raise - all while the
        // waypoint PUT is still in flight. The PUT and the alarm-id
        // rewrite must survive the reconcile.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            waypoints.CreateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Api.NextServerId = "srv-echo-later";

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await WaitForWaypointCreateAsync(waypoints, target: 1);
            await AwaitRaiseLoopAsync(f.Service, localId);
            await Assert.That(f.Service.GetPendingForTest(localId)).IsNotNull();

            f.Store.Apply(MobPathPrefix + "srv-echo-later", "emergency", "MOB",
                id: "srv-echo-later",
                status: new NotificationStatus(false, false, false, true, true));
            await Assert.That(f.Service.GetPendingForTest(localId)).IsNull();

            var rewrite = f.Service.GetAlarmIdRewriteForTest(localId);
            await Assert.That(rewrite).IsNotNull();
            waypoints.CreateGate.TrySetResult();
            await rewrite!.WaitAsync(LoopSafetyTimeout);

            await Assert.That(waypoints.PutCalls.Count).IsEqualTo(1);
            await Assert.That(waypoints.UpdateCalls.Count).IsEqualTo(1);
            await Assert.That(waypoints.UpdateCalls[0].MobAlarmId).IsEqualTo("srv-echo-later");
        }
    }

    [Test]
    public async Task Server_Twin_Cleared_Elsewhere_Skips_AlarmId_Rewrite()
    {
        // Another plotter clears the MOB (the server twin disappears)
        // while this plotter's waypoint PUT is still in flight. The MOB
        // is over: the late rewrite (isActive=true) must not go out and
        // re-activate the pin that plotter just deactivated.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            waypoints.CreateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Api.NextServerId = "srv-remote-clear";

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await WaitForWaypointCreateAsync(waypoints, target: 1);
            await AwaitRaiseLoopAsync(f.Service, localId);
            var rewrite = f.Service.GetAlarmIdRewriteForTest(localId);
            await Assert.That(rewrite).IsNotNull();

            f.Store.Apply(MobPathPrefix + "srv-remote-clear", "emergency", "MOB",
                id: "srv-remote-clear",
                status: new NotificationStatus(false, false, false, true, true));
            f.Store.Clear(MobPathPrefix + "srv-remote-clear");
            waypoints.CreateGate.TrySetResult();
            await rewrite!.WaitAsync(LoopSafetyTimeout);
            // The create PUT landed late, so this plotter deactivates it.
            await WaitForAppliedDeactivatesAsync(waypoints, 1);

            await Assert.That(RewriteCalls(waypoints)).IsEqualTo(0);
            await Assert.That(PinWrites(waypoints)[^1].IsActive == false).IsTrue();
        }
    }

    [Test]
    public async Task Clear_After_Echo_Cancels_Retrying_Waypoint_Put_By_Server_Id()
    {
        // The echo retired the pending raise while the waypoint PUT was
        // failing offline. The helm then clears by the server id: the
        // retry must stop (no pin re-created after the clear) and the
        // seeded pin, still tagged with the localId, must be deactivated.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            waypoints.NextCreateResult = ApiResult<string>.Fail("offline");
            f.Api.NextServerId = "srv-offline-wp";
            f.Api.BeforeRaiseSucceeds = serverId => f.Store.Apply(
                MobPathPrefix + serverId, "emergency", "MOB", id: serverId,
                status: new NotificationStatus(false, false, false, true, true));

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await AwaitRaiseLoopAsync(f.Service, localId);
            // The failed PUT parks the waypoint retry on its backoff.
            await f.Clock.WaitForTimersCreatedAsync(1);
            await Assert.That(f.Service.GetPendingForTest(localId)).IsNull();
            // Captured before the clear removes them: awaited below so the
            // counts see whatever a surviving retry or rewrite would send.
            var create = f.Service.GetWaypointCreateForTest(localId);
            var rewrite = f.Service.GetAlarmIdRewriteForTest(localId);
            await Assert.That(create).IsNotNull();
            await Assert.That(rewrite).IsNotNull();

            await f.Service.ClearAsync("srv-offline-wp");
            var clearLoop = f.Service.GetClearLoopForTest("srv-offline-wp");
            if (clearLoop is not null) await clearLoop.WaitAsync(LoopSafetyTimeout);
            // Well past every backoff: a surviving retry would PUT again.
            f.Clock.Advance(TimeSpan.FromMinutes(5));
            await create!.WaitAsync(LoopSafetyTimeout);
            await rewrite!.WaitAsync(LoopSafetyTimeout);

            var activePuts = waypoints.PutCalls.Where(p => p.IsActive == true).ToList();
            var deactivatePuts = waypoints.PutCalls.Where(p => p.IsActive == false).ToList();
            await Assert.That(activePuts.Count).IsEqualTo(1);
            await Assert.That(deactivatePuts.Count).IsEqualTo(1);
            await Assert.That(deactivatePuts[0].Id).IsEqualTo(activePuts[0].Id);
            await Assert.That(waypoints.UpdateCalls.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Echo_During_ServerId_Persist_Still_Lets_Clear_Stop_Waypoint_Retry()
    {
        // The WS echo lands while the raise loop is still persisting the
        // freshly recorded server id, so the reconcile cancels the loop
        // mid-write. The waypoint create (retrying offline) must still
        // learn the server id: the helm then clears by that id, and the
        // retry has to stop and the seeded pin be deactivated.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            waypoints.NextCreateResult = ApiResult<string>.Fail("offline");
            f.Api.NextServerId = "srv-persist";
            f.Kv.BeforeSetCompletes = (key, value) =>
            {
                if (key != "mob.pendingRaise.v1" || !value.Contains("srv-persist")) return false;
                f.Store.Apply(MobPathPrefix + "srv-persist", "emergency", "MOB",
                    id: "srv-persist",
                    status: new NotificationStatus(false, false, false, true, true));
                return true;
            };

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            var create = f.Service.GetWaypointCreateForTest(localId);
            await Assert.That(create).IsNotNull();
            await AwaitRaiseLoopAsync(f.Service, localId);
            await f.Clock.WaitForTimersCreatedAsync(1);
            await Assert.That(f.Service.GetPendingForTest(localId)).IsNull();

            await f.Service.ClearAsync("srv-persist");
            var clearLoop = f.Service.GetClearLoopForTest("srv-persist");
            if (clearLoop is not null) await clearLoop.WaitAsync(LoopSafetyTimeout);
            // Well past every backoff: a surviving retry would PUT again.
            f.Clock.Advance(TimeSpan.FromMinutes(5));
            await create!.WaitAsync(LoopSafetyTimeout);

            await Assert.That(waypoints.PutCalls.Count(p => p.IsActive == true)).IsEqualTo(1);
            await Assert.That(waypoints.PutCalls.Count(p => p.IsActive == false)).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Clear_During_AlarmId_Rewrite_Deactivates_After_It_Settles()
    {
        // The rewrite (isActive=true) is on the wire when the helm clears.
        // The server applies it late, after the clear started. The clear's
        // deactivate must wait for it and be the last write, otherwise the
        // pin ends up active everywhere once the clear loop has finished.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            waypoints.UpdateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Api.NextServerId = "srv-rewrite-late";

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await AwaitRaiseLoopAsync(f.Service, localId);
            await WaitUntilAsync(() => waypoints.UpdateCalls.Count == 1, "rewrite sent");
            var rewrite = f.Service.GetAlarmIdRewriteForTest(localId);
            await Assert.That(rewrite).IsNotNull();

            await f.Service.ClearAsync("srv-rewrite-late");
            var clearLoop = f.Service.GetClearLoopForTest("srv-rewrite-late");
            await Assert.That(clearLoop).IsNotNull();
            // Let the clear loop act: it either parks on the rewrite
            // (arming its settle bound, timer 1) or, wrongly, deactivates.
            await WaitUntilAsync(() => f.Clock.TimersCreated > 0 || waypoints.ServerWrites.Count > 1,
                "clear loop to wait or deactivate");
            await Assert.That(waypoints.ServerWrites.Count).IsEqualTo(1);   // the create only
            await Assert.That(f.Api.ClearCalls.Count).IsEqualTo(1);

            waypoints.UpdateGate.TrySetResult();
            await rewrite!.WaitAsync(LoopSafetyTimeout);
            await clearLoop.WaitAsync(LoopSafetyTimeout);

            var writes = PinWrites(waypoints);
            await Assert.That(writes.Count).IsEqualTo(3);   // create, rewrite, deactivate
            await Assert.That(writes[1].IsActive == true).IsTrue();
            await Assert.That(writes[^1].IsActive == false).IsTrue();
            // The deactivate keeps the server id the rewrite applied.
            await Assert.That(writes[^1].MobAlarmId).IsEqualTo("srv-rewrite-late");
        }
    }

    [Test]
    public async Task Clear_Redeactivates_When_Rewrite_Outlasts_The_Settle_Bound()
    {
        // The in-flight rewrite outlasts the clear's settle bound. The
        // clear deactivates anyway, keeps its entry, and once the late
        // rewrite has been applied deactivates again, ending inactive.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            waypoints.UpdateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Api.NextServerId = "srv-rewrite-stuck";

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await AwaitRaiseLoopAsync(f.Service, localId);
            await WaitUntilAsync(() => waypoints.UpdateCalls.Count == 1, "rewrite sent");
            var rewrite = f.Service.GetAlarmIdRewriteForTest(localId);
            await Assert.That(rewrite).IsNotNull();

            await f.Service.ClearAsync("srv-rewrite-stuck");
            var clearLoop = f.Service.GetClearLoopForTest("srv-rewrite-stuck");
            await Assert.That(clearLoop).IsNotNull();
            // Timer 1 is the clear's settle bound: let it expire.
            await f.Clock.AdvanceWhenArmedAsync(1, MobService.RewriteSettleBound + TimeSpan.FromSeconds(1));
            await WaitForAppliedDeactivatesAsync(waypoints, 1);
            await Assert.That(PinWrites(waypoints)[^1].IsActive == false).IsTrue();

            // The late rewrite lands, then the loop's 1 s retry (timer 2)
            // re-sends the deactivate.
            waypoints.UpdateGate.TrySetResult();
            await rewrite!.WaitAsync(LoopSafetyTimeout);
            await f.Clock.AdvanceWhenArmedAsync(2, TimeSpan.FromSeconds(1));
            await clearLoop!.WaitAsync(LoopSafetyTimeout);

            var writes = PinWrites(waypoints);
            await Assert.That(writes.Count).IsEqualTo(4);   // create, deactivate, rewrite, deactivate
            await Assert.That(writes[2].IsActive == true).IsTrue();
            await Assert.That(writes[^1].IsActive == false).IsTrue();
        }
    }

    [Test]
    public async Task Clear_After_AlarmId_Rewrite_Applied_Leaves_Pin_Inactive()
    {
        // Ordinary order: the rewrite has been applied before the helm
        // clears. The deactivate is the last write and carries the server
        // id.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            f.Api.NextServerId = "srv-rewrite-done";

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await AwaitRaiseLoopAsync(f.Service, localId);
            var rewrite = f.Service.GetAlarmIdRewriteForTest(localId);
            await Assert.That(rewrite).IsNotNull();
            await rewrite!.WaitAsync(LoopSafetyTimeout);

            await f.Service.ClearAsync("srv-rewrite-done");
            var clearLoop = f.Service.GetClearLoopForTest("srv-rewrite-done");
            if (clearLoop is not null) await clearLoop.WaitAsync(LoopSafetyTimeout);

            var writes = PinWrites(waypoints);
            await Assert.That(writes.Count).IsEqualTo(3);
            await Assert.That(writes[1].IsActive == true).IsTrue();
            await Assert.That(writes[^1].IsActive == false).IsTrue();
            await Assert.That(writes[^1].MobAlarmId).IsEqualTo("srv-rewrite-done");
        }
    }

    [Test]
    public async Task Remote_Clear_During_AlarmId_Rewrite_Deactivates_After_It_Settles()
    {
        // Another plotter clears (the server twin disappears) while this
        // plotter's rewrite is on the wire. That plotter's deactivate may
        // be applied before the late rewrite, so this plotter deactivates
        // again once its rewrite has settled.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            waypoints.UpdateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Api.NextServerId = "srv-remote-late";

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await AwaitRaiseLoopAsync(f.Service, localId);
            await WaitUntilAsync(() => waypoints.UpdateCalls.Count == 1, "rewrite sent");
            var rewrite = f.Service.GetAlarmIdRewriteForTest(localId);
            await Assert.That(rewrite).IsNotNull();

            f.Store.Apply(MobPathPrefix + "srv-remote-late", "emergency", "MOB",
                id: "srv-remote-late",
                status: new NotificationStatus(false, false, false, true, true));
            f.Store.Clear(MobPathPrefix + "srv-remote-late");
            Task? clearLoop = null;
            await WaitUntilAsync(() => (clearLoop = f.Service.GetClearLoopForTest("srv-remote-late")) is not null,
                "post-rewrite deactivate queued");

            waypoints.UpdateGate.TrySetResult();
            await rewrite!.WaitAsync(LoopSafetyTimeout);
            await clearLoop!.WaitAsync(LoopSafetyTimeout);

            var writes = PinWrites(waypoints);
            await Assert.That(writes.Count).IsEqualTo(3);   // create, rewrite, deactivate
            await Assert.That(writes[1].IsActive == true).IsTrue();
            await Assert.That(writes[^1].IsActive == false).IsTrue();
            await Assert.That(writes[^1].MobAlarmId).IsEqualTo("srv-remote-late");
            // Only the waypoint is ours to fix; the notification was
            // cleared by the other plotter.
            await Assert.That(f.Api.ClearCalls.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Remote_Clear_During_Create_Put_Deactivates_After_It_Settles()
    {
        // Another plotter clears (the server twin disappears) while this
        // plotter's create PUT (isActive=true) is still on the wire. The
        // server applies it late, possibly after that plotter's
        // deactivate, so this plotter deactivates the pin itself once the
        // PUT has settled - after the echo retired the pending raise that
        // also held the waypoint's details.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            waypoints.CreateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Api.NextServerId = "srv-remote-create";

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await WaitForWaypointCreateAsync(waypoints, target: 1);
            await AwaitRaiseLoopAsync(f.Service, localId);
            var create = f.Service.GetWaypointCreateForTest(localId);
            await Assert.That(create).IsNotNull();

            f.Store.Apply(MobPathPrefix + "srv-remote-create", "emergency", "MOB",
                id: "srv-remote-create",
                status: new NotificationStatus(false, false, false, true, true));
            await Assert.That(f.Service.GetPendingForTest(localId)).IsNull();
            f.Store.Clear(MobPathPrefix + "srv-remote-create");
            Task? clearLoop = null;
            await WaitUntilAsync(() => (clearLoop = f.Service.GetClearLoopForTest("srv-remote-create")) is not null,
                "post-create deactivate queued");
            // It waits for the PUT (arming its settle bound, timer 1)
            // rather than deactivating ahead of it.
            await WaitUntilAsync(() => f.Clock.TimersCreated > 0 || waypoints.ServerWrites.Count > 0,
                "clear loop to wait or deactivate");
            await Assert.That(waypoints.ServerWrites.Count).IsEqualTo(0);

            waypoints.CreateGate.TrySetResult();
            await create!.WaitAsync(LoopSafetyTimeout);
            await clearLoop!.WaitAsync(LoopSafetyTimeout);

            var writes = PinWrites(waypoints);
            await Assert.That(writes.Count).IsEqualTo(2);   // create, deactivate
            await Assert.That(writes[0].IsActive == true).IsTrue();
            await Assert.That(writes[^1].IsActive == false).IsTrue();
            await Assert.That(RewriteCalls(waypoints)).IsEqualTo(0);
            await Assert.That(f.Api.ClearCalls.Count).IsEqualTo(0);
        }
    }

    /// <summary>Raises a MOB whose create PUT and alarm-id rewrite both
    /// complete, then has another plotter clear it: the server twin
    /// arrives and disappears. Returns the pin's id once this plotter's
    /// follow-up for that clear has run (read the pin, then deactivate
    /// it or not) and its clear entry is gone.</summary>
    private static async Task<string> RaiseThenClearElsewhereAsync(
        Fixture f, FakeWaypointApi waypoints, string serverId,
        Func<FakeWaypointApi.ServerWrite, FakeWaypointApi.ServerWrite>? serverStateBeforeClear = null)
    {
        f.Api.NextServerId = serverId;
        var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
        await AwaitRaiseLoopAsync(f.Service, localId);
        var rewrite = f.Service.GetAlarmIdRewriteForTest(localId);
        await Assert.That(rewrite).IsNotNull();
        await rewrite!.WaitAsync(LoopSafetyTimeout);
        var pinId = waypoints.PutCalls[0].Id;
        if (serverStateBeforeClear is not null) waypoints.EditServerDoc(pinId, serverStateBeforeClear);

        f.Store.Apply(MobPathPrefix + serverId, "emergency", "MOB", id: serverId,
            status: new NotificationStatus(false, false, false, true, true));
        f.Store.Clear(MobPathPrefix + serverId);
        await WaitUntilAsync(
            () => Volatile.Read(ref waypoints.GetCalls) > 0 && f.Service.GetPendingClearForTest(serverId) is null,
            "remote-clear follow-up to finish");
        return pinId;
    }

    [Test]
    public async Task Remote_Clear_After_Writes_Completed_Deactivates_A_Still_Active_Pin()
    {
        // Our writes have all completed, yet the server's pin is active
        // when the other plotter's clear reaches us: e.g. a create retry
        // whose earlier response was lost landed after that plotter's
        // deactivate. This plotter deactivates it, from the server's copy
        // so the other plotter's edits (here a description) survive.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            var pinId = await RaiseThenClearElsewhereAsync(f, waypoints, "srv-late-retry",
                doc => doc with { IsActive = true, Description = "seen from the cockpit" });

            var doc = waypoints.ServerDoc(pinId)!;
            await Assert.That(doc.IsActive == false).IsTrue();
            await Assert.That(doc.Description).IsEqualTo("seen from the cockpit");
            await Assert.That(doc.MobAlarmId).IsEqualTo("srv-late-retry");
            await Assert.That(PinWrites(waypoints)[^1].IsActive == false).IsTrue();
        }
    }

    [Test]
    public async Task Remote_Clear_Leaves_An_Already_Inactive_Pin_Alone()
    {
        // The other plotter deactivated the pin and renamed it. Nothing of
        // ours landed after that, so this plotter must not write: a PUT
        // from its snapshot would undo the rename.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            var pinId = await RaiseThenClearElsewhereAsync(f, waypoints, "srv-already-off",
                doc => doc with { IsActive = false, Name = "MOB recovered 14:20", Description = "crew back aboard" });
            int writesBefore = waypoints.ServerWrites.Count;

            var doc = waypoints.ServerDoc(pinId)!;
            await Assert.That(doc.IsActive == false).IsTrue();
            await Assert.That(doc.Name).IsEqualTo("MOB recovered 14:20");
            await Assert.That(doc.Description).IsEqualTo("crew back aboard");
            await Assert.That(waypoints.ServerWrites.Count).IsEqualTo(writesBefore);
            await Assert.That(waypoints.PutCalls.Count(p => p.IsActive == false)).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Remote_Clear_Deactivates_When_The_Pin_Cannot_Be_Read()
    {
        // Without an answer from the server this plotter cannot tell
        // whether its writes landed last, so it deactivates from its own
        // copy: an active pin for a cleared MOB is the failure to avoid.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            waypoints.GetFails = true;
            var pinId = await RaiseThenClearElsewhereAsync(f, waypoints, "srv-unreadable",
                doc => doc with { IsActive = true });

            await Assert.That(waypoints.ServerDoc(pinId)!.IsActive == false).IsTrue();
            await Assert.That(waypoints.PutCalls.Count(p => p.IsActive == false)).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Clear_After_Waypoint_Put_Lands_Skips_AlarmId_Rewrite()
    {
        // The waypoint PUT reached the server, then the helm cleared
        // before the rewrite to the server id went out. The rewrite
        // carries isActive=true; sent after the clear's deactivate PUT it
        // would re-activate the pin, so it must be skipped.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            waypoints.CreateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Api.NextServerId = "srv-cleared";

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await WaitForWaypointCreateAsync(waypoints, target: 1);
            await AwaitRaiseLoopAsync(f.Service, localId);

            var rewrite = f.Service.GetAlarmIdRewriteForTest(localId);
            await Assert.That(rewrite).IsNotNull();
            waypoints.AfterNextPut = async () => await f.Service.ClearAsync("srv-cleared");
            waypoints.CreateGate.TrySetResult();
            await rewrite!.WaitAsync(LoopSafetyTimeout);
            await WaitForAppliedDeactivatesAsync(waypoints, 1);

            await Assert.That(waypoints.UpdateCalls.Count).IsEqualTo(0);
            var writes = PinWrites(waypoints);
            await Assert.That(writes.Count).IsEqualTo(2);   // create, deactivate
            await Assert.That(writes[^1].IsActive == false).IsTrue();
        }
    }

    // RaiseAsync_With_ServerId_Equal_To_LocalId_Skips_AlarmId_Update
    // was attempted but pulled: the FakeNotificationsApi cannot echo
    // the helm's localId (it's generated inside RaiseAsync after the
    // test sets up NextServerId), so there's no clean way to drive
    // the equal-id branch from the public test surface. The skip-
    // when-equal contract is enforced at the call site
    // (`!string.Equals(result.Value, pending.LocalId, StringComparison.Ordinal)`)
    // and verified by the inverse test
    // (Distinct_ServerId_Updates_Mob_Waypoint_AlarmId) which would
    // misfire if the inequality check inverted.

    [Test]
    public async Task RaiseAsync_Survives_UpdateMobAlarmId_Throw()
    {
        // A transient PUT failure on the mobAlarmId update
        // must NOT crash the retry loop. The notification side has
        // already succeeded; the cross-plotter correlation is a nice-
        // to-have, not a precondition for the helm-side alarm clearing.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            f.Api.NextServerId = "srv-distinct";
            // First Update throws; second succeeds (none expected here
            // - we just need the loop to survive the throw).
            waypoints.NextUpdateThrow = new InvalidOperationException("simulated PUT crash");

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await WaitForWaypointCreateAsync(waypoints, target: 1);
            await AwaitRaiseLoopAsync(f.Service, localId);

            // Notification side committed its serverId -> the loop
            // ran cleanly past the throw.
            var pending = f.Service.GetPendingForTest(localId);
            await Assert.That(pending?.ServerId).IsEqualTo("srv-distinct");
        }
    }

    [Test]
    public async Task ClearAsync_Flips_Mob_Waypoint_To_Inactive_Without_Deleting()
    {
        // Safety contract: cleared MOBs
        // MUST NOT be deleted - they stay on the chart as a permanent
        // history. A regression that swapped the deactivate PUT for
        // a DELETE would silently erase casualty fixes from the chart
        // and pass every other test in this suite.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            f.Api.NextServerId = "srv-clear-test";

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await WaitForWaypointCreateAsync(waypoints, target: 1);
            await AwaitRaiseLoopAsync(f.Service, localId);
            // Capture the post-create PutCalls baseline so the
            // assertion isolates the deactivate PUT from the create
            // one (both go through PutWithIdAsync).
            int putsBeforeClear = waypoints.PutCalls.Count;

            var cleared = await f.Service.ClearAsync(localId);
            // Await the clear loop's first attempt (no backoff on
            // attempt 0) so the deactivate PUT lands deterministically.
            var clearLoop = f.Service.GetClearLoopForTest(localId);
            if (clearLoop is not null) await clearLoop;

            await Assert.That(cleared).IsTrue();
            await Assert.That(waypoints.PutCalls.Count).IsGreaterThan(putsBeforeClear);
            // The last PUT is the deactivate; assert on its fields.
            var deactivate = waypoints.PutCalls[^1];
            await Assert.That(deactivate.IsMob).IsTrue();
            await Assert.That(deactivate.IsActive).IsFalse();   // <-- safety contract
            // Hard guarantee: NO delete call ever fires for MOB
            // waypoints, regardless of state transitions.
            await Assert.That(waypoints.DeleteCalls.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task ClearAsync_Survives_Put_Throw_On_Deactivate()
    {
        // Deactivate PUT failure must NOT abort the
        // notification-side clear. Helm-critical: a stuck PUT cannot
        // keep the audible alarm armed; ClearAsync still returns
        // success and the alarm pipeline still tears down. The clear-
        // retry loop catches the throw, logs at warning, and the next
        // iteration succeeds - so the deactivate eventually lands too.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            f.Api.NextServerId = "srv-clear-throw";

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await WaitForWaypointCreateAsync(waypoints, target: 1);
            await AwaitRaiseLoopAsync(f.Service, localId);
            // Arm the next PutWithIdAsync to throw (the deactivate PUT
            // goes through this verb now).
            waypoints.NextPutThrow = new InvalidOperationException("simulated PUT crash");

            var cleared = await f.Service.ClearAsync(localId);

            // Notification side cleared cleanly despite the waypoint
            // throw - the helm's audible alarm goes silent.
            await Assert.That(cleared).IsTrue();
            await Assert.That(f.Store.Active.Any(n => n.Path == MobPathPrefix + localId)).IsFalse();
        }
    }

    [Test]
    public async Task ClearAsync_From_ResourceCache_Falls_Back_To_Scan_By_MobAlarmId()
    {
        // Post-reload clear path. The pending entry has
        // been retired (previous session) and only the resource cache
        // survived. FindMobWaypoint's tier-3 scan walks the cache by
        // MobAlarmId. A regression here (typo in IsMob guard, wrong
        // field comparison) would never deactivate the chart marker
        // for a cleared-after-reload MOB.
        var (f, waypoints, reader) = NewFixtureWithWaypointsAndReader();
        using (f)
        {
            // Pre-seed the reader with a MOB waypoint as if reconciled
            // from the server in a previous session. No pending entry
            // for it - simulating the post-reload state.
            reader.WaypointsList.Add(new SignalkWaypoint
            {
                Id = "wp-cached",
                Name = "MOB: 14:00:00",
                Latitude = 47.5,
                Longitude = 8.5,
                IsMob = true,
                IsMobActive = true,
                MobAlarmId = "previous-session-id",
            });
            // Also seed a non-MOB waypoint that happens to share the
            // alarm id (defensive: scan must skip non-MOB rows).
            reader.WaypointsList.Add(new SignalkWaypoint
            {
                Id = "wp-decoy",
                Name = "Decoy",
                Latitude = 47.6,
                Longitude = 8.6,
                IsMob = false,
                MobAlarmId = "previous-session-id",
            });
            // Apply a server-twin notification at the canonical path
            // so ClearAsync has something to clear.
            f.Store.Apply("notifications.mob.previous-session-id", "emergency", "MOB",
                id: "previous-session-id",
                status: new NotificationStatus(false, false, false, true, true),
                latitude: 47.5, longitude: 8.5);

            var cleared = await f.Service.ClearAsync("previous-session-id");
            // The deactivate PUT fires from the clear-retry loop's
            // first iteration. Await the loop directly so the test
            // is deterministic across CI runners.
            var clearLoop = f.Service.GetClearLoopForTest("previous-session-id");
            if (clearLoop is not null) await clearLoop;

            await Assert.That(cleared).IsTrue();
            await Assert.That(waypoints.PutCalls.Count).IsEqualTo(1);
            // Scan picked the right waypoint - the MOB one, not the
            // decoy. Pinning by Id catches a regression where the
            // !IsMob guard inverts.
            await Assert.That(waypoints.PutCalls[0].Id).IsEqualTo("wp-cached");
            await Assert.That(waypoints.PutCalls[0].IsActive).IsFalse();
        }
    }

    [Test]
    public async Task ClearAsync_Of_A_Server_Pin_Deactivates_Over_The_Cached_Copy()
    {
        // The pin as the server last sent it carries fields another
        // plotter added (a description, its own keys). The deactivate is a
        // full-replacement PUT, so it must go over that copy instead of
        // rebuilding the pin from the snapshot.
        var (f, waypoints, reader) = NewFixtureWithWaypointsAndReader();
        using (f)
        {
            var cached = OnaPlotter.Tests.ResourceBodyMergeTests.Read<SignalkWaypoint>("""
                { "name": "MOB: 14:00:00", "description": "Crew: Anna, red jacket", "type": "MOB",
                  "feature": { "type": "Feature", "geometry": { "type": "Point", "coordinates": [8.5, 47.5] },
                    "properties": { "isMob": true, "isActive": true, "mobAlarmId": "previous-session-id" } } }
                """);
            reader.WaypointsList.Add(OnaPlotter.Services.Api.ResourceNormalizer.Waypoint("wp-cached", cached));
            f.Store.Apply("notifications.mob.previous-session-id", "emergency", "MOB",
                id: "previous-session-id",
                status: new NotificationStatus(false, false, false, true, true),
                latitude: 47.5, longitude: 8.5);

            var cleared = await f.Service.ClearAsync("previous-session-id");
            var clearLoop = f.Service.GetClearLoopForTest("previous-session-id");
            if (clearLoop is not null) await clearLoop;

            await Assert.That(cleared).IsTrue();
            await Assert.That(waypoints.PutCalls.Count).IsEqualTo(0);
            var deactivate = waypoints.UpdateCalls.Single();
            // The server's JSON (via the local deactivated copy of the pin).
            await Assert.That(deactivate.Waypoint.Stored?.GetRawText()).IsEqualTo(cached.Stored?.GetRawText());
            await Assert.That(deactivate.Description).IsEqualTo("Crew: Anna, red jacket");
            await Assert.That(deactivate.IsMob).IsTrue();
            await Assert.That(deactivate.IsActive).IsFalse();
            await Assert.That(deactivate.MobAlarmId).IsEqualTo("previous-session-id");
        }
    }

    [Test]
    public async Task ClearAsync_During_Waypoint_Create_Deactivates_After_The_Put_Settles()
    {
        // Helm clears MOB while the waypoint PUT (isActive=true) is on
        // the wire. Aborting it client-side would not stop the server
        // applying it, so the clear waits for it and deactivates after:
        // the deactivate is the last write and the pin ends inactive.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            waypoints.CreateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Api.SuspendRaise = true;

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await WaitForWaypointCreateAsync(waypoints, target: 1);
            var create = f.Service.GetWaypointCreateForTest(localId);
            await Assert.That(create).IsNotNull();

            var cleared = await f.Service.ClearAsync(localId);
            await Assert.That(cleared).IsTrue();
            // Notification side cleared at once.
            await Assert.That(f.Store.Active.Any(n => n.Path == MobPathPrefix + localId)).IsFalse();
            var clearLoop = f.Service.GetClearLoopForTest(localId);
            await Assert.That(clearLoop).IsNotNull();
            // Let the clear loop act: it either parks on the PUT (arming
            // its settle bound, timer 1) or, wrongly, deactivates now.
            await WaitUntilAsync(() => f.Clock.TimersCreated > 0 || waypoints.ServerWrites.Count > 0,
                "clear loop to wait or deactivate");
            await Assert.That(waypoints.ServerWrites.Count).IsEqualTo(0);

            // The server applies the PUT late; the deactivate follows it.
            waypoints.CreateGate.TrySetResult();
            await create!.WaitAsync(LoopSafetyTimeout);
            await WaitForAppliedDeactivatesAsync(waypoints, 1);

            var writes = PinWrites(waypoints);
            await Assert.That(writes.Count).IsEqualTo(2);   // create, deactivate
            await Assert.That(writes[0].IsActive == true).IsTrue();
            await Assert.That(writes[^1].IsActive == false).IsTrue();
        }
    }


    [Test]
    public async Task ServerEcho_With_Matching_ServerId_Removes_Local_Synthetic()
    {
        // Acceptance scenario 1 (happy path): REST returns serverId,
        // WS echo lands at the server-twin path, the local synthetic
        // is collapsed away so the helm sees one banner.
        using var f = NewFixture();
        f.Api.NextServerId = "server-foo";

        var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
        await AwaitRaiseLoopAsync(f.Service, localId);

        // Simulate the WS echo arriving via the standard WS path.
        f.Store.Apply("notifications.mob.server-foo", "emergency", "MOB",
            id: "server-foo",
            status: new NotificationStatus(false, false, false, true, true),
            latitude: 47.5, longitude: 8.5);

        var paths = f.Store.Active.Select(n => n.Path).ToList();
        await Assert.That(paths).DoesNotContain(MobPathPrefix + localId);
        await Assert.That(paths).Contains("notifications.mob.server-foo");
    }

    [Test]
    public async Task ServerEcho_Without_Position_Inherits_Position_From_Pending()
    {
        // signalk-server discards the position field from the /mob
        // POST body so the WS echo arrives at notifications.mob.<id>
        // with position=null. The local synthetic carried the helm's
        // recorded fix; the reconcile flow must transfer that fix
        // onto the server-twin store entry before clearing the
        // synthetic, otherwise the chart marker has no coords to
        // render.
        using var f = NewFixture();
        f.Api.NextServerId = "srv-no-pos";

        var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
        await AwaitRaiseLoopAsync(f.Service, localId);

        // WS echo arrives at the server-twin path WITHOUT position
        // (matches signalk-server's actual behaviour).
        f.Store.Apply("notifications.mob.srv-no-pos", "emergency", "MOB",
            id: "srv-no-pos",
            status: new NotificationStatus(false, false, false, true, true),
            latitude: null, longitude: null);

        var serverEntry = f.Store.Active.FirstOrDefault(
            n => n.Path == "notifications.mob.srv-no-pos");
        await Assert.That(serverEntry).IsNotNull();
        await Assert.That(serverEntry!.Latitude).IsEqualTo(47.5);
        await Assert.That(serverEntry.Longitude).IsEqualTo(8.5);
        // Local synthetic was torn down - single banner / single marker.
        await Assert.That(f.Store.Active.Any(n => n.Path == MobPathPrefix + localId)).IsFalse();
        // Resolved-position cache was persisted under the serverId
        // so a future reload / restart can recover the coords.
        var cached = await f.Kv.GetAsync("mob.resolvedPositions.v1");
        await Assert.That(cached).IsNotNull();
        await Assert.That(cached!).Contains("srv-no-pos");
        await Assert.That(cached).Contains("47.5");
    }

    [Test]
    public async Task ServerEcho_Arriving_Before_ServerId_Recorded_Still_Removes_Local_Synthetic()
    {
        // Race guard: the helm must not see TWO banners on the local
        // plotter (local synthetic + server twin). The SK server's WS
        // push of notifications.mob.<serverId> can arrive at the
        // SignalkClient BEFORE the REST POST reply returns to
        // MobService, so ReconcileMobPath runs with
        // pending.ServerId == null and misses the match. After
        // MobService records ServerId, it probes the store for the
        // server-twin path and tears the synthetic down if the WS
        // echo already landed.
        using var f = NewFixture();
        f.Api.SuspendRaise = true;
        f.Api.NextServerId = "race-srv";

        var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
        var localPath = MobPathPrefix + localId;
        await Assert.That(f.Store.Active.Any(n => n.Path == localPath)).IsTrue();
        // Wait for the loop to be parked at the gate.
        await f.Api.WaitForSuspendedRaiseAsync();

        // Server-twin WS echo arrives WHILE the REST POST is still
        // suspended - ServerId hasn't been written into pending yet.
        // OnPathChanged fires; ReconcileMobPath has nothing to match.
        f.Store.Apply("notifications.mob.race-srv", "emergency", "MOB",
            id: "race-srv",
            status: new NotificationStatus(false, false, false, true, true),
            latitude: 47.5, longitude: 8.5);
        // Both entries are in the store right now - this is the
        // duplicate-banner state.
        await Assert.That(f.Store.Active.Any(n => n.Path == localPath)).IsTrue();
        await Assert.That(f.Store.Active.Any(n => n.Path == "notifications.mob.race-srv")).IsTrue();

        // Release the gate so the REST POST returns. MobService
        // records ServerId, then probes the store and tears the
        // local synthetic down.
        f.Api.SuspendRaise = false;
        await AwaitRaiseLoopAsync(f.Service, localId);

        var paths = f.Store.Active.Select(n => n.Path).ToList();
        await Assert.That(paths).DoesNotContain(localPath);
        await Assert.That(paths).Contains("notifications.mob.race-srv");
    }

    [Test]
    public async Task ServerEcho_For_Unknown_ServerId_Treats_As_Remote_Mob()
    {
        // Acceptance scenario 4: another plotter raises a MOB; this
        // plotter receives the WS delta and shows it.
        using var f = NewFixture();

        f.Store.Apply("notifications.mob.someone-else", "emergency", "MOB from buddy",
            id: "someone-else",
            status: new NotificationStatus(false, false, false, true, true),
            latitude: 48.0, longitude: 9.0);

        var entry = f.Store.Active.FirstOrDefault(n => n.Path == "notifications.mob.someone-else");
        await Assert.That(entry).IsNotNull();
        await Assert.That(entry!.Latitude).IsEqualTo(48.0);
    }

    // ------------------------------------------------------------
    // Multi-MOB + late-sync (acceptance scenarios 6 + 3)
    // ------------------------------------------------------------

    [Test]
    public async Task RaiseAsync_Twice_Produces_Two_Distinct_Entries()
    {
        // Acceptance scenario 6: two casualties render as two
        // entries, never collapsed into one.
        using var f = NewFixture();
        f.Api.SuspendRaise = true;   // keep both locally pending so the assertion
                                     // observes the dual state directly.

        var id1 = await f.Service.RaiseAsync("MOB starboard", 47.5, 8.5);
        var id2 = await f.Service.RaiseAsync("MOB port", 48.0, 9.0);

        await Assert.That(id1).IsNotEqualTo(id2);
        var mobPaths = f.Store.Active
            .Where(n => n.Path.StartsWith(MobPathPrefix, StringComparison.Ordinal))
            .Select(n => n.Path)
            .ToList();
        await Assert.That(mobPaths.Count).IsEqualTo(2);
        await Assert.That(mobPaths).Contains(MobPathPrefix + id1);
        await Assert.That(mobPaths).Contains(MobPathPrefix + id2);
    }

    [Test]
    public async Task Late_Sync_After_Retry_Collapses_To_Single_Entry()
    {
        // Acceptance scenario 3: first 2 POSTs fail, third succeeds
        // (offline window healed); the WS echo of the server twin
        // then drops the synthetic so the helm still sees one entry.
        using var f = NewFixture();
        f.Api.FailRaiseCount = 2;
        f.Api.NextServerId = "after-retries";

        var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
        // Attempt 1 is unconditional and fails; the loop then arms
        // the 1s backoff (timer 1). Step past it for attempt 2.
        await f.Clock.AdvanceWhenArmedAsync(1, TimeSpan.FromSeconds(1));
        // Attempt 2 fails and arms the 2s backoff (timer 2). Step past
        // it for attempt 3 (success), then await the loop to unwind
        // through the success path.
        await f.Clock.AdvanceWhenArmedAsync(2, TimeSpan.FromSeconds(2));
        await AwaitRaiseLoopAsync(f.Service, localId);

        await Assert.That(f.Api.RaiseMobCalls.Count).IsEqualTo(3);

        // WS echo arrives at the server-twin path.
        f.Store.Apply("notifications.mob.after-retries", "emergency", "MOB",
            id: "after-retries",
            status: new NotificationStatus(false, false, false, true, true),
            latitude: 47.5, longitude: 8.5);

        var mobPaths = f.Store.Active
            .Where(n => n.Path.StartsWith(MobPathPrefix, StringComparison.Ordinal))
            .Select(n => n.Path)
            .ToList();
        await Assert.That(mobPaths).DoesNotContain(MobPathPrefix + localId);
        await Assert.That(mobPaths.Count).IsEqualTo(1);
        await Assert.That(mobPaths).Contains("notifications.mob.after-retries");
    }

    [Test]
    public async Task RaiseAsync_Survives_Rest_Failure_Synthetic_Stays()
    {
        // Per spec: "Never hide or block the alarm because of network
        // failure." After a REST failure the pending entry stays in
        // KV and the synthetic stays in the store; retry is the loop's
        // job.
        using var f = NewFixture();
        f.Api.FailRaiseCount = 100;   // never succeed; keep pending pinned

        var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
        // Let the first attempt complete (no backoff needed yet).
        // The loop pauses on the next backoff Delay; we don't advance
        // the clock so it stays parked and the assertions observe a
        // stable snapshot.

        var path = MobPathPrefix + localId;
        await Assert.That(f.Store.Active.Any(n => n.Path == path)).IsTrue();
        var stored = await f.Kv.GetAsync("mob.pendingRaise.v1");
        await Assert.That(stored).IsNotNull();
        await Assert.That(stored!).Contains(localId);
    }

    // ------------------------------------------------------------
    // Reload + restart recovery (acceptance scenario 7)
    // ------------------------------------------------------------

    [Test]
    public async Task InitializeAsync_Replays_Persisted_Pending_Raises()
    {
        // Reload survival: a pending raise persisted under
        // mob.pendingRaise.v1 must come back in the store + retry
        // loop on the next session.
        using var f = NewFixture();
        var saved = "[{\"LocalId\":\"preserved-id\","
                  + "\"Message\":\"MOB\","
                  + "\"Latitude\":47.5,\"Longitude\":8.5,"
                  + "\"AttemptCount\":2,\"ServerId\":null}]";
        await f.Kv.SetAsync("mob.pendingRaise.v1", saved);
        f.Api.SuspendRaise = true;

        await f.Service.InitializeAsync();

        var path = MobPathPrefix + "preserved-id";
        var entry = f.Store.Active.FirstOrDefault(n => n.Path == path);
        await Assert.That(entry).IsNotNull();
        await Assert.That(entry!.State).IsEqualTo("emergency");
    }

    [Test]
    public async Task Reload_Replayed_Waypoint_Put_Stops_When_Cleared_Elsewhere()
    {
        // Reload with a raise whose POST had landed (server id known)
        // but whose waypoint PUT had not: the replayed PUT retries
        // offline. When the MOB is then cleared on another plotter (the
        // server twin disappears), the replayed retry must stop - a PUT
        // landing afterwards would re-activate the pin that plotter just
        // deactivated.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            var saved = "[{\"LocalId\":\"replay-id\","
                      + "\"Message\":\"MOB\","
                      + "\"Latitude\":47.5,\"Longitude\":8.5,"
                      + "\"AttemptCount\":0,\"ServerId\":\"srv-replay\","
                      + "\"WaypointId\":\"wp-replay\",\"WaypointName\":\"MOB: 14:00:00\","
                      + "\"WaypointPostPending\":true}]";
            await f.Kv.SetAsync("mob.pendingRaise.v1", saved);
            f.Api.SuspendRaise = true;   // keep the replayed raise loop parked
            waypoints.NextCreateResult = ApiResult<string>.Fail("offline");

            await f.Service.InitializeAsync();
            // The replayed PUT fails and parks on its 1 s backoff.
            await f.Clock.WaitForTimersCreatedAsync(1);
            await Assert.That(waypoints.PutCalls.Count).IsEqualTo(1);
            var create = f.Service.GetWaypointCreateForTest("replay-id");
            await Assert.That(create).IsNotNull();

            // The server twin arrives (retiring the replayed raise), then
            // another plotter clears it.
            f.Store.Apply(MobPathPrefix + "srv-replay", "emergency", "MOB",
                id: "srv-replay",
                status: new NotificationStatus(false, false, false, true, true));
            f.Store.Clear(MobPathPrefix + "srv-replay");
            // Well past every backoff: a surviving retry would PUT again.
            f.Clock.Advance(TimeSpan.FromMinutes(5));
            // Either way the create ends: cancelled, or after a retry PUT.
            await create!.WaitAsync(LoopSafetyTimeout);

            await Assert.That(waypoints.PutCalls.Count(p => p.IsActive == true)).IsEqualTo(1);
            await Assert.That(waypoints.PutCalls[0].Id).IsEqualTo("wp-replay");
        }
    }

    [Test]
    public async Task InitializeAsync_Replays_With_Saved_AttemptCount_Backoff()
    {
        // Persisted AttemptCount=2 means "iteration 2 just
        // failed"; the next iteration's wait must therefore match
        // what iteration 3 would wait (idx = attempt - 1 = 1 -> 2s),
        // not the initial 1s. Pin the contract: a reload mid-retry
        // must not flood the server with 1s-spaced retries.
        using var f = NewFixture();
        var saved = "[{\"LocalId\":\"slow-id\","
                  + "\"Message\":\"MOB\","
                  + "\"Latitude\":47.5,\"Longitude\":8.5,"
                  + "\"AttemptCount\":2,\"ServerId\":null}]";
        await f.Kv.SetAsync("mob.pendingRaise.v1", saved);
        f.Api.NextServerId = "after-resume";

        await f.Service.InitializeAsync();
        // The replayed loop starts on a backoff wait (timer 1). Wait
        // for it to exist so the advances below reach it.
        await f.Clock.AdvanceWhenArmedAsync(1, TimeSpan.FromSeconds(1));

        // After 1s, the saved AttemptCount=2 wait of 2s hasn't
        // expired - no POST yet, and the loop is still on its first
        // timer (a 1s wait would have fired and armed timer 2).
        await Assert.That(f.Api.RaiseMobCalls.Count).IsEqualTo(0);
        await Assert.That(f.Clock.TimersCreated).IsEqualTo(1);

        // Step past the 2s backoff -> attempt fires and succeeds.
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await AwaitRaiseLoopAsync(f.Service, "slow-id");
        await Assert.That(f.Api.RaiseMobCalls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task InitializeAsync_With_Corrupt_Persisted_Json_Starts_Empty()
    {
        // A corrupt localStorage value falls back to "no
        // pending" instead of crashing on the first persist.
        using var f = NewFixture();
        await f.Kv.SetAsync("mob.pendingRaise.v1", "{not valid json");

        await f.Service.InitializeAsync();

        await Assert.That(f.Store.Active.Any(n => n.Path.StartsWith(MobPathPrefix))).IsFalse();
    }

    [Test]
    public async Task InitializeAsync_Pulls_Active_Server_List_For_Recovery()
    {
        // Acceptance scenario 7: a MOB raised pre-reload (or on
        // another plotter) lands via the list endpoint at startup.
        using var f = NewFixture();
        f.Api.ListReturn = new Dictionary<string, ServerNotificationEnvelope>
        {
            ["uuid-1"] = new(
                Context: "vessels.self",
                Path: "notifications.mob.uuid-1",
                Value: new ServerNotificationDto(
                    Id: "uuid-1", State: "emergency", Message: "MOB",
                    Method: ["visual", "sound"],
                    Status: new NotificationStatusDto(false, false, false, true, true),
                    Position: new NotificationPositionDto(48.5, 9.5),
                    CreatedAt: DateTime.UtcNow)),
        };

        await f.Service.InitializeAsync();

        var entry = f.Store.Active.FirstOrDefault(n => n.Path == MobPathPrefix + "uuid-1");
        await Assert.That(entry).IsNotNull();
        await Assert.That(entry!.Latitude).IsEqualTo(48.5);
    }

    [Test]
    public async Task InitializeAsync_Recovers_Position_From_Resolved_Cache()
    {
        // Helm regression: signalk-server discards the position
        // field from the /mob POST body, so the WS echo and the
        // /notifications GET both arrive with position=null. On
        // a clean restart (no persisted PendingRaise to fall back
        // on), downstream consumers needing coords (the alarm rule's
        // banner, the resolved-position store, the audit log) had no
        // position available. The resolved-position cache, written by
        // reconcile in the previous session, is the recovery path:
        // when ListActiveAsync's server twin lacks position,
        // MobService merges in the cached coords.
        using var f = NewFixture();
        // Pre-seed the KV with a resolved-position cache as if a
        // previous session had already raised + reconciled this MOB.
        var cacheJson = "[{\"ServerId\":\"recovered-id\","
                      + "\"Latitude\":47.5,\"Longitude\":8.5}]";
        await f.Kv.SetAsync("mob.resolvedPositions.v1", cacheJson);
        // The server's list returns the MOB but with no position
        // (the realistic shape - /mob discards POSt body position).
        f.Api.ListReturn = new Dictionary<string, ServerNotificationEnvelope>
        {
            ["recovered-id"] = new(
                Context: "vessels.self",
                Path: "notifications.mob.recovered-id",
                Value: new ServerNotificationDto(
                    Id: "recovered-id", State: "emergency", Message: "MOB",
                    Method: ["visual", "sound"],
                    Status: new NotificationStatusDto(false, false, false, true, true),
                    Position: null,
                    CreatedAt: DateTime.UtcNow)),
        };

        await f.Service.InitializeAsync();

        var entry = f.Store.Active.FirstOrDefault(n => n.Path == MobPathPrefix + "recovered-id");
        await Assert.That(entry).IsNotNull();
        await Assert.That(entry!.Latitude).IsEqualTo(47.5);
        await Assert.That(entry.Longitude).IsEqualTo(8.5);
    }

    [Test]
    public async Task InitializeAsync_Skips_Non_Emergency_Entries()
    {
        // The state-filter ("any state=emergency") is
        // coarse but documented. Pin that a low-battery alarm
        // returned by the list endpoint does NOT enter the MOB
        // pipeline.
        using var f = NewFixture();
        f.Api.ListReturn = new Dictionary<string, ServerNotificationEnvelope>
        {
            ["low-batt"] = new(
                Context: "vessels.self",
                Path: "notifications.environment.battery.low",
                Value: new ServerNotificationDto(
                    Id: "low-batt", State: "alarm", Message: "Battery low",
                    Method: ["visual"],
                    Status: new NotificationStatusDto(false, false, false, true, true),
                    Position: null, CreatedAt: DateTime.UtcNow)),
        };

        await f.Service.InitializeAsync();

        await Assert.That(f.Store.Active.Any(n => n.Path.StartsWith(MobPathPrefix))).IsFalse();
    }

    [Test]
    public async Task InitializeAsync_Skips_Non_Mob_Emergencies()
    {
        // The state-filter catches "alarm"/"alert" but not a non-MOB
        // emergency (e.g. fire, flooding, vessel-aground). Without a
        // path-filter, those would get re-pathed under
        // notifications.mob.<id> and the MOB chart pipeline would try
        // to render them as casualties. Filter by env.Path so the MOB
        // pipeline only picks up genuine notifications.mob.* entries.
        using var f = NewFixture();
        f.Api.ListReturn = new Dictionary<string, ServerNotificationEnvelope>
        {
            ["fire-1"] = new(
                Context: "vessels.self",
                Path: "notifications.environment.fire",
                Value: new ServerNotificationDto(
                    Id: "fire-1", State: "emergency", Message: "Fire in engine room",
                    Method: ["visual", "sound"],
                    Status: new NotificationStatusDto(false, false, false, true, true),
                    Position: new NotificationPositionDto(47.5, 8.5),
                    CreatedAt: DateTime.UtcNow)),
        };

        await f.Service.InitializeAsync();

        await Assert.That(f.Store.Active.Any(n => n.Path.StartsWith(MobPathPrefix))).IsFalse();
    }

    [Test]
    public async Task InitializeAsync_Skips_Entries_With_Empty_Id()
    {
        // An emergency entry with no canonical id can't
        // produce a "notifications.mob." path; skip rather than
        // synthesise a path-with-empty-suffix.
        using var f = NewFixture();
        f.Api.ListReturn = new Dictionary<string, ServerNotificationEnvelope>
        {
            ["x"] = new(
                Context: "vessels.self",
                Path: "notifications.mob.x",
                Value: new ServerNotificationDto(
                    Id: "", State: "emergency", Message: "MOB",
                    Method: ["visual", "sound"],
                    Status: new NotificationStatusDto(false, false, false, true, true),
                    Position: null, CreatedAt: DateTime.UtcNow)),
        };

        await f.Service.InitializeAsync();

        await Assert.That(f.Store.Active.Any(n => n.Path.StartsWith(MobPathPrefix))).IsFalse();
    }

    // ------------------------------------------------------------
    // Reconnect-edge reconcile (WS-driven)
    // ------------------------------------------------------------

    /// <summary>Fixture overload that hands back the fake SignalK
    /// connection so tests can drive its edges.
    /// Tests that exercise the reconnect reconcile path use this
    /// helper instead of <see cref="NewFixture"/>.</summary>
    private static (Fixture f, FakeSignalkClient signalk) NewFixtureWithSignalk()
    {
        var api = new FakeNotificationsApi();
        var store = new ServerNotificationStore();
        var kv = new InMemoryKv();
        var positions = new ResolvedPositionStore(kv);
        var clock = new TimerAwareFakeTimeProvider(new DateTimeOffset(2026, 5, 3, 12, 0, 0, TimeSpan.Zero));
        var signalk = new FakeSignalkClient();
        var svc = NewService(api, store, kv, positions, clock, signalk: signalk);
        return (new Fixture(svc, api, store, kv, clock), signalk);
    }

    [Test]
    public async Task ReconnectEdge_Pulls_Server_List_Without_Page_Mount()
    {
        // Safety scenario: helm reloads OnaPlotter while a MOB is
        // active on another plotter and lands on a non-Map page
        // (Wind, Settings, History). If recovery hangs off a page's
        // connection handler, the helm only sees the banner once
        // they navigate to /map. MobService owns its own
        // OnConnectionChanged subscription so the GET /notifications
        // fires regardless of which page mounted.
        var (f, signalk) = NewFixtureWithSignalk();
        using var _f = f;

        // Initial state: no MOBs on the server. Startup-init runs
        // here just like Program.cs would; ListReturn is empty so
        // nothing lands in the store.
        await f.Service.InitializeAsync();
        await Assert.That(f.Store.Active.Any(n => n.Path.StartsWith(MobPathPrefix))).IsFalse();

        // Another plotter raises a MOB during the helm's offline
        // window. The server's list now returns it; OnaPlotter's
        // local store is still empty because no delta arrived
        // (WS was down).
        f.Api.ListReturn = new Dictionary<string, ServerNotificationEnvelope>
        {
            ["uuid-recon"] = new(
                Context: "vessels.self",
                Path: "notifications.mob.uuid-recon",
                Value: new ServerNotificationDto(
                    Id: "uuid-recon", State: "emergency", Message: "MOB on plotter B",
                    Method: ["visual", "sound"],
                    Status: new NotificationStatusDto(false, false, false, true, true),
                    Position: new NotificationPositionDto(47.5, 8.5),
                    CreatedAt: DateTime.UtcNow)),
        };

        // WS reconnects. SignalkClient flips IsConnected false->true
        // and fires OnConnectionChanged; MobService's internal
        // handler detects the edge and kicks ReconcileFromServerAsync.
        // The Mark*+Raise pair mirrors the production WS-loop site.
        signalk.Connect();
        await Assert.That(f.Service.LastReconcileTask).IsNotNull();
        await f.Service.LastReconcileTask!;

        // MOB now in the local store; banner + chart marker can fire.
        var entry = f.Store.Active.FirstOrDefault(n => n.Path == MobPathPrefix + "uuid-recon");
        await Assert.That(entry).IsNotNull();
        await Assert.That(entry!.Latitude).IsEqualTo(47.5);
    }

    [Test]
    public async Task ReconnectEdge_Only_Fires_On_Disconnected_To_Connected_Transition()
    {
        // Edge guard pin: the disconnect side of OnConnectionChanged
        // must NOT re-pull. A WS that bounces every few seconds
        // would otherwise hammer the /notifications endpoint at
        // every drop. Mirrors ResourceStore's _wasConnected edge
        // tracking.
        var (f, signalk) = NewFixtureWithSignalk();
        using var _f = f;

        // Drive a full bounce: connect -> disconnect. Each step
        // calls Mark*+Raise to mirror production.
        signalk.Connect();
        var firstReconcile = f.Service.LastReconcileTask;
        await Assert.That(firstReconcile).IsNotNull();
        await firstReconcile!;

        signalk.Disconnect();

        // The disconnect raise must not have replaced LastReconcileTask;
        // it should still point at the first reconcile (completed).
        await Assert.That<Task?>(f.Service.LastReconcileTask).IsSameReferenceAs(firstReconcile);
    }

    // ------------------------------------------------------------
    // Clear paths (single + all)
    // ------------------------------------------------------------

    [Test]
    public async Task ClearAsync_Drops_Server_Side_Entry_And_Posts_Action_Verb()
    {
        // Server-twin entry (id known, no pending raise) clears via
        // DELETE /notifications/{id}. ClearAsync returns immediately
        // after the local synthetic is dropped; the DELETE is
        // dispatched from the clear-retry loop's first iteration
        // (no backoff on attempt 0), so the test awaits the loop
        // to observe the call.
        using var f = NewFixture();
        f.Store.Apply("notifications.mob.bar", "emergency", "MOB",
            id: "bar",
            status: new NotificationStatus(false, false, false, true, true));

        var ok = await f.Service.ClearAsync("bar");

        await Assert.That(ok).IsTrue();
        await Assert.That(f.Store.Active.Any(n => n.Path == "notifications.mob.bar")).IsFalse();
        // First DELETE attempt fires immediately; spin briefly until
        // it lands. Production path: NotificationsApi.ClearAsync.
        var clearLoop = f.Service.GetClearLoopForTest("bar");
        if (clearLoop is not null) await clearLoop;
        await Assert.That(f.Api.ClearCalls).Contains("bar");
    }

    [Test]
    public async Task ClearAsync_Retries_DELETE_When_First_Attempt_Fails()
    {
        // The clear is local-first: even when the DELETE fails on the
        // first try, ClearAsync returns true (the helm's local clear
        // has already taken effect) and a PendingClear retry loop
        // keeps trying. This is the inverse of the raise side's
        // resilience and the reason offline clears propagate to the
        // server once the link returns.
        //
        // FailClearCount=1 makes the first attempt fail; the second
        // succeeds. The retry loop's first attempt is immediate (no
        // backoff) and the second attempt comes after a 1s backoff
        // tick which the FakeTimeProvider advances inline.
        using var f = NewFixture();
        f.Api.FailClearCount = 1;
        f.Store.Apply("notifications.mob.bar", "emergency", "MOB",
            id: "bar",
            status: new NotificationStatus(false, false, false, true, true));

        var ok = await f.Service.ClearAsync("bar");
        await Assert.That(ok).IsTrue();

        // First attempt fires immediately and fails, then the loop
        // arms its 1s backoff (timer 1). Step past it; the retry
        // succeeds and retires the pending-clear entry.
        var loop = f.Service.GetClearLoopForTest("bar");
        await Assert.That(loop).IsNotNull();
        await f.Clock.AdvanceWhenArmedAsync(1, TimeSpan.FromSeconds(1));
        await loop!.WaitAsync(LoopSafetyTimeout);

        await Assert.That(f.Service.GetPendingClearForTest("bar")).IsNull();
        // Both calls hit the server-side DELETE - the loop retried.
        await Assert.That(f.Api.ClearCalls.Count).IsEqualTo(2);
        await Assert.That(f.Api.ClearCalls.All(c => c == "bar")).IsTrue();
    }

    [Test]
    public async Task ClearAsync_On_Pending_Local_Raise_Cancels_Retry_And_Skips_Post()
    {
        // Clearing a pending offline MOB must
        // cancel its retry loop so a subsequent successful POST
        // doesn't resurrect the MOB via the WS echo. Also skips the
        // REST POST (no serverId yet -> would 404).
        using var f = NewFixture();
        f.Api.SuspendRaise = true;   // POST is parked indefinitely

        var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
        var path = MobPathPrefix + localId;
        await Assert.That(f.Store.Active.Any(n => n.Path == path)).IsTrue();
        // Synchronize on the background Task.Run actually entering
        // the gate before we mutate service state - otherwise
        // ClearAsync cancels the CTS before the loop has even
        // executed its first line and no API call gets recorded.
        await f.Api.WaitForSuspendedRaiseAsync();
        var loop = f.Service.GetRaiseLoopForTest(localId);
        await Assert.That(loop).IsNotNull();

        var ok = await f.Service.ClearAsync(localId);

        await Assert.That(ok).IsTrue();
        await Assert.That(f.Store.Active.Any(n => n.Path == path)).IsFalse();
        // No REST clear fired - no serverId existed.
        await Assert.That(f.Api.ClearCalls.Count).IsEqualTo(0);
        // The in-flight POST is still parked on the gate. Releasing it
        // must end the loop without any clock advance (no retry is
        // scheduled); advancing afterwards then proves nothing else
        // fires.
        f.Api.SuspendRaise = false;
        await loop!.WaitAsync(LoopSafetyTimeout);
        f.Clock.Advance(TimeSpan.FromMinutes(2));
        await Assert.That(f.Api.RaiseMobCalls.Count).IsEqualTo(1);
        // The single call recorded is the one suspended at the time
        // of cancel; no successful follow-up.
    }

    [Test]
    public async Task ClearAllAsync_Tears_Down_Pending_And_Server_Mobs()
    {
        // The bar-button two-tap path. Pending + server entries
        // both cleared in one call. The pending one has no serverId,
        // so its DELETE is skipped (NotificationDeletePending=false
        // on the queued PendingClear); the server-twin entry's DELETE
        // is dispatched from the clear-retry loop.
        using var f = NewFixture();
        f.Api.SuspendRaise = true;
        var localId = await f.Service.RaiseAsync("MOB pending", 47.5, 8.5);
        f.Store.Apply("notifications.mob.server-foo", "emergency", "MOB server",
            id: "server-foo",
            status: new NotificationStatus(false, false, false, true, true));

        await f.Service.ClearAllAsync();

        var mobPaths = f.Store.Active
            .Where(n => n.Path.StartsWith(MobPathPrefix, StringComparison.Ordinal))
            .ToList();
        await Assert.That(mobPaths.Count).IsEqualTo(0);

        // The server entry's DELETE fires from the clear-retry loop's
        // first iteration; await the loop to observe the call.
        var serverLoop = f.Service.GetClearLoopForTest("server-foo");
        if (serverLoop is not null) await serverLoop;
        await Assert.That(f.Api.ClearCalls).Contains("server-foo");
        await Assert.That(f.Api.ClearCalls.Count).IsEqualTo(1);
    }

    // ------------------------------------------------------------
    // Dispose contract
    // ------------------------------------------------------------

    [Test]
    public async Task Dispose_Cancels_Pending_Retry_Loops()
    {
        // Leaks of Task.Run are silent in tests; pin that
        // dispose actually cancels.
        using var f = NewFixture();
        f.Api.FailRaiseCount = 1000;   // never succeed
        f.Api.SuspendRaise = false;     // let the first attempt fly
        var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
        var loop = f.Service.GetRaiseLoopForTest(localId);
        await Assert.That(loop).IsNotNull();
        // The first attempt is unconditional and fails; wait for the
        // loop to park on the 1s backoff (timer 1), which we never
        // advance before disposing.
        await f.Clock.WaitForTimersCreatedAsync(1);
        await Assert.That(f.Api.RaiseMobCalls.Count).IsEqualTo(1);

        f.Service.Dispose();

        // Dispose cancels the parked wait, so the loop finishes
        // without a clock advance. Advancing well past the backoff
        // schedule afterwards then proves no attempt follows.
        await loop!.WaitAsync(LoopSafetyTimeout);
        f.Clock.Advance(TimeSpan.FromMinutes(5));
        await Assert.That(f.Api.RaiseMobCalls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Dispose_During_Raise_Persist_Starts_No_Background_Work()
    {
        // The service is disposed while RaiseAsync is still writing the
        // pending raise. Dispose cancels only what it can see, so
        // RaiseAsync must not start the waypoint create or the retry loop
        // once that write returns: nothing would ever stop them.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Kv.ParkNextSet = parked;

            var raise = f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await Assert.That(raise.IsCompleted).IsFalse();
            f.Service.Dispose();
            parked.SetResult();
            var localId = await raise.WaitAsync(LoopSafetyTimeout);

            await Assert.That(waypoints.PutCalls.Count).IsEqualTo(0);
            await Assert.That(f.Service.GetWaypointCreateForTest(localId) is null).IsTrue();
            await Assert.That(f.Service.GetRaiseLoopForTest(localId) is null).IsTrue();
            // Nothing armed: no retry can fire however far time runs.
            f.Clock.Advance(TimeSpan.FromMinutes(5));
            await Assert.That(f.Clock.TimersCreated).IsEqualTo(0);
            await Assert.That(f.Api.RaiseMobCalls.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Dispose_Unsubscribes_From_Store_OnPathChanged()
    {
        // A disposed service should not respond to store
        // events. Asserts no exception + no resurrection of state.
        using var f = NewFixture();
        f.Service.Dispose();

        f.Store.Apply("notifications.mob.x", "emergency", "MOB",
            id: "x",
            status: new NotificationStatus(false, false, false, true, true));

        // No throw, no rehydrate. Store still has the entry (the
        // Apply itself works); we just check the service didn't
        // crash on a now-empty _pending dict.
        await Assert.That(f.Store.Active.Any(n => n.Path == "notifications.mob.x")).IsTrue();
    }

    // ------------------------------------------------------------
    // Raise time on the paired waypoint
    // ------------------------------------------------------------
    //
    // Every plotter's chart counts the MOB's elapsed time from the pin's
    // createdAt, so every write of the pin carries the instant the helm
    // pressed MOB, however late it gets through.

    [Test]
    public async Task Offline_Waypoint_Retry_Carries_The_Raise_Time()
    {
        // Helm presses MOB with no link; the pin gets through 10 minutes
        // later. Its createdAt must still be the press, or every chart
        // would read T+0s ten minutes into the search.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            var raisedUtc = f.Clock.GetUtcNow().UtcDateTime;
            waypoints.NextCreateResult = ApiResult<string>.Fail("offline");
            f.Api.SuspendRaise = true;

            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await f.Clock.AdvanceWhenArmedAsync(1, TimeSpan.FromMinutes(10));
            await WaitUntilAsync(
                () => f.Service.GetPendingForTest(localId) is { WaypointPostPending: false },
                "waypoint retry to land");

            await Assert.That(waypoints.PutCalls.Count).IsEqualTo(2);
            foreach (var put in waypoints.PutCalls)
                await Assert.That(put.CreatedAt).IsEqualTo(raisedUtc);
            await Assert.That(f.Service.GetPendingForTest(localId)!.RaisedAtUtc).IsEqualTo(raisedUtc);
        }
    }

    [Test]
    public async Task Reload_Replayed_Waypoint_Put_Carries_The_Persisted_Raise_Time()
    {
        // The app is reloaded 30 minutes after an offline raise whose pin
        // never got through: the replayed PUT carries the raise time
        // saved with the raise, not the reload time.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            var saved = "[{\"LocalId\":\"replay-id\","
                      + "\"Message\":\"MOB\","
                      + "\"Latitude\":47.5,\"Longitude\":8.5,"
                      + "\"AttemptCount\":0,"
                      + "\"WaypointId\":\"wp-replay\",\"WaypointName\":\"MOB: 13:30:00\","
                      + "\"WaypointPostPending\":true,"
                      + "\"RaisedAtUtc\":\"2026-05-03T11:30:00Z\"}]";
            await f.Kv.SetAsync("mob.pendingRaise.v1", saved);
            f.Api.SuspendRaise = true;

            await f.Service.InitializeAsync();
            await WaitUntilAsync(() => waypoints.PutCalls.Count >= 1, "replayed waypoint PUT");

            await Assert.That(waypoints.PutCalls[0].Id).IsEqualTo("wp-replay");
            await Assert.That(waypoints.PutCalls[0].CreatedAt)
                .IsEqualTo(new DateTime(2026, 5, 3, 11, 30, 0, DateTimeKind.Utc));
        }
    }

    [Test]
    public async Task Clear_Deactivate_Put_Keeps_The_Raise_Time()
    {
        // A cleared MOB stays on the chart as history; clearing it
        // 25 minutes in must not restamp when it happened.
        var (f, waypoints) = NewFixtureWithWaypoints();
        using (f)
        {
            var raisedUtc = f.Clock.GetUtcNow().UtcDateTime;
            var localId = await f.Service.RaiseAsync("MOB", 47.5, 8.5);
            await WaitForWaypointCreateAsync(waypoints, target: 1);
            await AwaitRaiseLoopAsync(f.Service, localId);
            f.Clock.Advance(TimeSpan.FromMinutes(25));

            await f.Service.ClearAsync(localId);
            if (f.Service.GetClearLoopForTest(localId) is { } clearLoop)
                await clearLoop.WaitAsync(LoopSafetyTimeout);

            var deactivate = waypoints.PutCalls[^1];
            await Assert.That(deactivate.IsActive).IsFalse();
            await Assert.That(deactivate.CreatedAt).IsEqualTo(raisedUtc);
        }
    }

    // ------------------------------------------------------------
    // Test fakes
    // ------------------------------------------------------------

    /// <summary>Shared in-memory KV fake.</summary>
    private sealed class InMemoryKv : IKeyValueStore
    {
        private readonly Dictionary<string, string> _s = [];
        public Task<string?> GetAsync(string k, CancellationToken ct = default)
            => Task.FromResult(_s.TryGetValue(k, out var v) ? v : null);
        public Task SetAsync(string k, string v, CancellationToken ct = default)
        {
            _s[k] = v;
            if (ParkNextSet is { } park && (ParkWhen is null || ParkWhen(v)))
            {
                // One-shot: the write stays in flight until released.
                ParkNextSet = null;
                return park.Task;
            }
            if (BeforeSetCompletes is { } hook && hook(k, v))
            {
                // One-shot: the hook may trigger further writes.
                BeforeSetCompletes = null;
                // A real store (JS interop) observes the token while the
                // write is in flight; cancelled by then, it throws.
                ct.ThrowIfCancellationRequested();
            }
            return Task.CompletedTask;
        }

        /// <summary>When set, the next write stores its value but does not
        /// complete until this is resolved.</summary>
        public TaskCompletionSource? ParkNextSet { get; set; }

        /// <summary>Limits <see cref="ParkNextSet"/> to the first write
        /// whose value matches; null parks the next write of any value.</summary>
        public Func<string, bool>? ParkWhen { get; set; }

        /// <summary>Runs on each write after storing it; returning true
        /// marks the hook as fired and makes the write then honour its
        /// token. Lets a test land other events while a write is still
        /// in flight.</summary>
        public Func<string, string, bool>? BeforeSetCompletes { get; set; }
        public Task RemoveAsync(string k, CancellationToken ct = default)
        { _s.Remove(k); return Task.CompletedTask; }
    }

    /// <summary>Recordable INotificationsApi fake. Each verb logs
    /// its argument; raise lets a test pre-load the server-issued
    /// id, suspend the response, or fail N times before succeeding.</summary>
    private sealed class FakeNotificationsApi : INotificationsApi
    {
        public List<string?> RaiseMobCalls { get; } = [];
        public List<string> AckCalls { get; } = [];
        public List<string> ClearCalls { get; } = [];
        public string NextServerId { get; set; } = "server-id-1";
        public int FailRaiseCount { get; set; } = 0;
        public int FailClearCount { get; set; } = 0;
        /// <summary>When non-null, RaiseMobAsync parks on this TCS
        /// until it's resolved or the call's CancellationToken
        /// cancels. Lets a test observe the local-first synthetic
        /// without racing the background POST. Fixture.Dispose
        /// cancels the call's ct so a still-parked attempt unwinds
        /// promptly without leaking a Task.Delay timer.</summary>
        private TaskCompletionSource? _suspendGate;
        /// <summary>Companion to <see cref="_suspendGate"/>: signals
        /// when the suspended call has actually entered the gate.
        /// Tests use <see cref="WaitForSuspendedRaiseAsync"/> to
        /// synchronize "the background Task.Run has reached the API
        /// call" before mutating service state. Without this the
        /// thread-pool scheduler can leave Task.Run unstarted and
        /// a subsequent ClearAsync cancels the CTS before the loop
        /// ever ran - making the call count off-by-one.</summary>
        private TaskCompletionSource? _raiseEnteredGate;
        public bool SuspendRaise
        {
            get => _suspendGate is not null;
            set
            {
                if (value)
                {
                    _suspendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _raiseEnteredGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                else
                {
                    // Release any parked call so its gate.Task.WaitAsync
                    // completes - otherwise the loop stays suspended
                    // forever even after a test sets SuspendRaise=false.
                    _suspendGate?.TrySetResult();
                    _suspendGate = null;
                    _raiseEnteredGate = null;
                }
            }
        }

        /// <summary>Awaitable that completes once the next
        /// RaiseMobAsync call has hit the suspend gate. Returns
        /// completed task when SuspendRaise is false.</summary>
        public Task WaitForSuspendedRaiseAsync() =>
            _raiseEnteredGate?.Task ?? Task.CompletedTask;
        public IReadOnlyDictionary<string, ServerNotificationEnvelope>? ListReturn { get; set; }

        public async Task<ApiResult<string>> RaiseMobAsync(string? message, CancellationToken ct = default)
        {
            RaiseMobCalls.Add(message);
            if (_suspendGate is { } gate)
            {
                // Signal that we've entered the gate so the test
                // can stop racing on Task.Run scheduling.
                _raiseEnteredGate?.TrySetResult();
                // WaitAsync(ct) throws OCE on cancellation - exactly
                // what the production retry loop needs to break out
                // when the service disposes.
                try { await gate.Task.WaitAsync(ct); }
                catch (OperationCanceledException) { return ApiResult<string>.Fail("cancelled"); }
            }
            if (FailRaiseCount > 0)
            {
                FailRaiseCount--;
                return ApiResult<string>.Fail("network");
            }
            // The server has created the notification; its WS echo can
            // reach the store before this response reaches the caller.
            BeforeRaiseSucceeds?.Invoke(NextServerId);
            return ApiResult<string>.Ok(NextServerId);
        }

        /// <summary>Runs with the server id just before a successful
        /// RaiseMobAsync returns. Lets a test land the WS echo of the
        /// server twin ahead of the HTTP response.</summary>
        public Action<string>? BeforeRaiseSucceeds { get; set; }

        public Task<ApiResult> AcknowledgeAsync(string id, CancellationToken ct = default)
        {
            AckCalls.Add(id);
            return Task.FromResult(ApiResult.Ok);
        }

        public Task<IReadOnlyDictionary<string, ServerNotificationEnvelope>?> ListActiveAsync(CancellationToken ct = default)
            => Task.FromResult(ListReturn);

        // Path-keyed verbs not exercised by MOB tests (alarm publisher
        // uses them); stubbed for interface compliance.
        public Task<ApiResult> SilenceAsync(string id, CancellationToken ct = default)
            => Task.FromResult(ApiResult.Ok);
        public Task<ApiResult<string>> RaiseAsync(string path, NotificationPayload body, CancellationToken ct = default)
            => Task.FromResult(ApiResult<string>.Ok("path-id"));
        // ClearAsync (DELETE /<id>) is the actual clear path the MOB
        // pipeline calls. Records the id and fails N times when
        // FailClearCount is set, so tests pin both the verb and the
        // surface for "POST returned 4xx" recovery.
        /// <summary>When non-null, ClearAsync returns a one-shot
        /// failure carrying this status code. Lets the 404-as-success
        /// path on the clear-retry loop be exercised explicitly.
        /// Drains after firing once.</summary>
        public int? NextClearStatusCode { get; set; }

        public Task<ApiResult> ClearAsync(string id, CancellationToken ct = default)
        {
            ClearCalls.Add(id);
            if (NextClearStatusCode is { } code)
            {
                NextClearStatusCode = null;
                return Task.FromResult(ApiResult.Fail("not found", code));
            }
            if (FailClearCount > 0)
            {
                FailClearCount--;
                return Task.FromResult(ApiResult.Fail("network"));
            }
            return Task.FromResult(ApiResult.Ok);
        }
    }

    /// <summary>List-backed <see cref="IWaypointReader"/> fake. Tests
    /// can pre-seed the cache to drive FindMobWaypoint's scan-fallback
    /// branch, or leave it empty to exercise the in-memory + pending
    /// fast paths. <see cref="ApplyLocal"/> records every optimistic
    /// seed call so the local-first contract on the chart-pin side
    /// (MobService injects the MOB waypoint into the cache before the
    /// first PUT) can be asserted from tests.</summary>
    private sealed class FakeWaypointReader : OnaPlotter.Services.Resources.IWaypointReader
    {
        public List<SignalkWaypoint> WaypointsList { get; } = [];
        public IReadOnlyList<SignalkWaypoint> Waypoints => WaypointsList;
        public SignalkWaypoint? GetWaypoint(string id) =>
            WaypointsList.FirstOrDefault(w => w.Id == id);

        /// <summary>Every optimistic seed call MobService makes. Tests
        /// assert on count + on the waypoint fields to verify the chart
        /// rendering contract for offline MOB.</summary>
        public List<SignalkWaypoint> AppliedLocal { get; } = [];

        public void ApplyLocal(SignalkWaypoint wp)
        {
            if (wp is null || string.IsNullOrEmpty(wp.Id)) return;
            AppliedLocal.Add(wp);
            // Mirror the production cache's upsert semantics: keep the
            // list consistent with what MobService just claimed is in
            // the cache, so subsequent FindMobWaypoint scans through
            // this fake observe the seeded entry.
            var idx = WaypointsList.FindIndex(w => w.Id == wp.Id);
            if (idx >= 0) WaypointsList[idx] = wp; else WaypointsList.Add(wp);
        }
    }

    /// <summary>Records every waypoint API call so MOB-composition
    /// tests can verify what MobService posted. Returns success by
    /// default; <see cref="NextCreateResult"/> overrides the outcome
    /// of the next CreateAsync (used by the resource-failure test to
    /// prove the notification path still fires when the waypoint POST
    /// fails). <see cref="NextUpdateThrow"/> arms a one-shot exception
    /// for the next UpdateAsync call, draining after firing once.
    /// <see cref="CreateGate"/> parks CreateAsync until released, so
    /// tests can drive the helm-clears-during-create race deterministically.
    /// Lightweight: only the verbs MobService actually calls are
    /// implemented.</summary>
    private sealed class FakeWaypointApi : IWaypointApi
    {
        public sealed record CreateCall(
            string Name, double Latitude, double Longitude,
            string? Description, bool? IsMob, bool? IsActive, string? MobAlarmId);

        public sealed record UpdateCall(
            SignalkWaypoint Waypoint, string Name, string? Description,
            bool? IsMob, bool? IsActive, string? MobAlarmId);

        public List<CreateCall> CreateCalls { get; } = [];
        public List<UpdateCall> UpdateCalls { get; } = [];
        public List<string> DeleteCalls { get; } = [];

        /// <summary>Override for the next CreateAsync result.
        /// Resets to null after the call so the failure stays
        /// scoped.</summary>
        public ApiResult<string>? NextCreateResult { get; set; }

        /// <summary>Server-assigned id returned on success when
        /// <see cref="NextCreateResult"/> is null. Tests can vary
        /// this to pin a specific waypoint id through the
        /// composition.</summary>
        public string NextCreateId { get; set; } = "wp-id-1";

        /// <summary>One-shot exception arming for the next UpdateAsync
        /// call. Drains after firing once. Used to drive the
        /// "PUT throws" failure path without leaving the fake in a
        /// permanently-throwing state.</summary>
        public Exception? NextUpdateThrow { get; set; }

        /// <summary>One-shot exception arming for the next
        /// <see cref="PutWithIdAsync"/> call. Drains after firing
        /// once. Used by clear-retry-loop tests to verify the loop
        /// continues across transient throws on the deactivate PUT.</summary>
        public Exception? NextPutThrow { get; set; }

        /// <summary>Optional gate on CreateAsync. When set, the call
        /// records itself in <see cref="CreateCalls"/>, then awaits
        /// the gate's Task before returning. Lets tests open and
        /// close the helm-clears-during-create race window
        /// deterministically.</summary>
        public TaskCompletionSource? CreateGate { get; set; }

        public Task<List<SignalkWaypoint>> GetAllAsync(CancellationToken ct = default)
            => Task.FromResult(new List<SignalkWaypoint>());

        public Task<ApiResult<string>> CreateAsync(
            string name, double lat, double lon, string? description = null,
            CancellationToken ct = default)
            => CreateAsync(name, lat, lon, description, null, null, null, ct);

        public async Task<ApiResult<string>> CreateAsync(
            string name, double lat, double lon, string? description,
            bool? isMob, bool? isActive, string? mobAlarmId,
            CancellationToken ct = default)
        {
            CreateCalls.Add(new CreateCall(name, lat, lon, description, isMob, isActive, mobAlarmId));
            if (CreateGate is { } gate)
            {
                try { await gate.Task.WaitAsync(ct); }
                catch (OperationCanceledException) { return ApiResult<string>.Fail("cancelled"); }
            }
            if (NextCreateResult is { } result)
            {
                NextCreateResult = null;
                return result;
            }
            return ApiResult<string>.Ok(NextCreateId);
        }

        public Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default)
        {
            DeleteCalls.Add(id);
            return Task.FromResult(ApiResult.Ok);
        }

        public Task<ApiResult> UpdateAsync(
            SignalkWaypoint waypoint, string name, string? description = null,
            CancellationToken ct = default)
            => UpdateAsync(waypoint, name, description, null, null, null, ct);

        public async Task<ApiResult> UpdateAsync(
            SignalkWaypoint waypoint, string name, string? description,
            bool? isMob, bool? isActive, string? mobAlarmId,
            CancellationToken ct = default)
        {
            UpdateCalls.Add(new UpdateCall(waypoint, name, description, isMob, isActive, mobAlarmId));
            if (NextUpdateThrow is { } ex)
            {
                NextUpdateThrow = null;
                throw ex;
            }
            var write = new ServerWrite(waypoint.Id, isActive, mobAlarmId, name, description,
                waypoint.Latitude, waypoint.Longitude, isMob);
            if (UpdateGate is { } gate)
            {
                try { await gate.Task.WaitAsync(ct); }
                catch (OperationCanceledException)
                {
                    // Abandoned client-side, but the request reached the
                    // server, which still applies it when the gate opens.
                    _ = gate.Task.ContinueWith(_ => RecordServerWrite(write), TaskScheduler.Default);
                    throw;
                }
            }
            // Applied before the response goes back, as on a real server.
            RecordServerWrite(write);
            return ApiResult.Ok;
        }

        /// <summary>When set, UpdateAsync requests are applied by the
        /// server, and answered, only once this is resolved.</summary>
        public TaskCompletionSource? UpdateGate { get; set; }

        /// <summary>Waypoint writes in the order the server applied them;
        /// the last one per id is the pin's server-side state.</summary>
        public sealed record ServerWrite(string? Id, bool? IsActive, string? MobAlarmId,
            string? Name = null, string? Description = null,
            double? Latitude = null, double? Longitude = null, bool? IsMob = null);
        private readonly List<ServerWrite> _serverWrites = [];
        private readonly Dictionary<string, ServerWrite> _serverDocs = [];
        public IReadOnlyList<ServerWrite> ServerWrites
        {
            get { lock (_serverWrites) return [.. _serverWrites]; }
        }
        private void RecordServerWrite(ServerWrite write)
        {
            lock (_serverWrites)
            {
                _serverWrites.Add(write);
                if (write.Id is { } id) _serverDocs[id] = write;
            }
        }

        /// <summary>Changes the server's copy of a waypoint without a
        /// recorded write, as another plotter would.</summary>
        public void EditServerDoc(string id, Func<ServerWrite, ServerWrite> edit)
        {
            lock (_serverWrites) _serverDocs[id] = edit(_serverDocs[id]);
        }

        /// <summary>The server's current copy of a waypoint.</summary>
        public ServerWrite? ServerDoc(string id)
        {
            lock (_serverWrites) return _serverDocs.GetValueOrDefault(id);
        }

        /// <summary>GetAsync fails like an unreachable server.</summary>
        public bool GetFails { get; set; }
        public int GetCalls;

        public Task<ApiResult<SignalkWaypoint>> GetAsync(string id, CancellationToken ct = default)
        {
            Interlocked.Increment(ref GetCalls);
            if (GetFails) return Task.FromResult(ApiResult<SignalkWaypoint>.Fail("network"));
            if (ServerDoc(id) is not { } doc)
                return Task.FromResult(ApiResult<SignalkWaypoint>.Fail("not found", 404));
            return Task.FromResult(ApiResult<SignalkWaypoint>.Ok(new SignalkWaypoint
            {
                Id = id,
                Name = doc.Name,
                Description = doc.Description,
                Latitude = doc.Latitude,
                Longitude = doc.Longitude,
                IsMob = doc.IsMob == true,
                IsMobActive = doc.IsActive == true,
                MobAlarmId = doc.MobAlarmId,
            }));
        }

        // PUT-with-id: the MOB-pipeline create path. Records the same
        // CreateCall shape so existing assertions on CreateCalls keep
        // working after the production switch from POST to idempotent
        // PUT-with-client-id. CreateGate gates this method too so the
        // race-during-create test still arms its window via the same
        // knob. NextCreateResult drives a one-shot failure per the
        // toast / retry tests.
        public sealed record PutCall(
            string Id, string Name, double Latitude, double Longitude,
            string? Description, bool? IsMob, bool? IsActive, string? MobAlarmId,
            DateTime? CreatedAt = null);
        public List<PutCall> PutCalls { get; } = [];

        /// <summary>When set, deactivate PUTs (isActive=false) are neither
        /// applied nor answered until this is resolved.</summary>
        public TaskCompletionSource? DeactivateGate { get; set; }

        /// <summary>One-shot hook run inside the next PutWithIdAsync after
        /// its gate, before it returns.</summary>
        public Func<Task>? AfterNextPut { get; set; }

        public async Task<ApiResult> PutWithIdAsync(
            string id, string name, double lat, double lon,
            string? description, bool? isMob, bool? isActive, string? mobAlarmId,
            DateTime? createdAt, CancellationToken ct = default)
        {
            PutCalls.Add(new PutCall(id, name, lat, lon, description, isMob, isActive, mobAlarmId, createdAt));
            // Mirror onto CreateCalls too so the existing
            // composition tests (which assert "MobService called
            // create with isMob=true" via CreateCalls) keep working
            // after the production switch from POST CreateAsync to
            // PUT-with-id. The id is captured in PutCalls when a
            // test specifically wants to pin it.
            CreateCalls.Add(new CreateCall(name, lat, lon, description, isMob, isActive, mobAlarmId));
            if (isActive == false && DeactivateGate is { } deactivateGate)
            {
                await deactivateGate.Task.WaitAsync(ct);
            }
            // Gates the create PUT only; a clear's deactivate PUT has its
            // own gate above.
            if (CreateGate is { } gate && isActive != false)
            {
                try { await gate.Task.WaitAsync(ct); }
                catch (OperationCanceledException)
                {
                    // Abandoned client-side, but the request reached the
                    // server, which still applies it when the gate opens.
                    _ = gate.Task.ContinueWith(
                        _ => RecordServerWrite(new ServerWrite(id, isActive, mobAlarmId, name, description, lat, lon, isMob)),
                        TaskScheduler.Default);
                    return ApiResult.Fail("cancelled");
                }
            }
            if (AfterNextPut is { } afterPut)
            {
                // One-shot: the server has applied this PUT, the
                // response has not reached the caller yet.
                AfterNextPut = null;
                await afterPut();
            }
            if (NextPutThrow is { } putEx)
            {
                NextPutThrow = null;
                throw putEx;
            }
            if (NextCreateResult is { } result)
            {
                NextCreateResult = null;
                if (!result.Success) return ApiResult.Fail(result.Error ?? "fail");
            }
            RecordServerWrite(new ServerWrite(id, isActive, mobAlarmId, name, description, lat, lon, isMob));
            return ApiResult.Ok;
        }
    }
}
