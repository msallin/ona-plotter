using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests;

/// <summary>
/// Cross-plotter sync coverage for SignalK v2 notifications. Models the
/// real-world scenario where two (or more) plotters share a single
/// SignalK server: helm at the chart table runs ona-plotter, helm at
/// the cockpit runs another SignalK client, both subscribed to the
/// same notifications.* feed. The contract under test:
/// <list type="bullet">
///   <item>An ack from ANY plotter clears the banner on EVERY plotter.</item>
///   <item>A locally-only dismiss (no v2 id, or canAcknowledge=false)
///         leaves the other plotters unchanged.</item>
///   <item>Concurrent acks from two plotters don't corrupt state - the
///         ack is idempotent on the server, and the second client sees
///         the already-cleared state.</item>
///   <item>Snoozes stay plotter-local: silencing a target on plotter A
///         does NOT silence it on plotter B (snooze is a UX preference,
///         not a system-wide silence).</item>
/// </list>
/// <para>
/// The fixture is purely in-memory - no HTTP, no WebSocket. The
/// <see cref="FakeServer"/> models the server's canonical state and
/// fans out deltas to every connected plotter. This lets us assert on
/// the convergence after a series of operations without flakiness from
/// real network timing.
/// </para>
/// </summary>
public class MultiInstancePlotterTests
{
    /// <summary>
    /// One plotter instance. Holds the alarm-stack pipeline (store ->
    /// rule -> manager) plus the AlarmManager-injected
    /// <see cref="INotificationsApi"/> - the latter routes acks +
    /// publish + clear through the shared <see cref="FakeServer"/>.
    /// <para>
    /// <see cref="PublishedAlarmTracker"/> +
    /// <see cref="AlarmPublisher"/> are wired automatically. The bridge
    /// rule consults the tracker so this plotter's own publication
    /// echoes don't double-banner. The publisher subscribes to
    /// OnAlarmsChanged and POSTs to FakeServer.RaiseFromPlotter when
    /// a local rule emits an alarm. Locally-evaluated alarms are
    /// surfaced via optional client-side rules passed to the
    /// constructor; tests use <see cref="LocalStubRule"/> to script
    /// when those fire.
    /// </para>
    /// </summary>
    private sealed class Plotter
    {
        public string Name { get; }
        public ServerNotificationStore Store { get; }
        public AlarmManager Manager { get; }
        public FakeTimeProvider Time { get; } = TestClock.New();
        public PublishedAlarmTracker Tracker { get; }
        public AlarmPublisher Publisher { get; }
        public FakeSignalkClient Client { get; } = new();
        public SignalkNotificationsSeeder Seeder { get; }

        public Plotter(string name, FakeServer server,
            params IAlarmRule[] localRules)
        {
            Name = name;
            Store = new ServerNotificationStore(TestClock.New());
            Client.Connect();
            Tracker = new PublishedAlarmTracker(Time);
            // Per-plotter API stub that delegates to the shared server.
            // Each plotter has its own instance so the server can tell
            // which plotter originated a call (for the "concurrent acks"
            // test) without inferring it from caller stack.
            var api = new ServerBackedApi(server, this);
            Seeder = new SignalkNotificationsSeeder(api, Store, new ServerNotificationDeltaHandler(Store, Time),
                Client.IsOwnVessel, () => { }, NullLogger<SignalkNotificationsSeeder>.Instance);
            // Bridge rule wires the API (so each emitted AlarmInfo carries
            // an IAlarmAcknowledger that points back at the FakeServer)
            // and the tracker (so it can suppress echoes of our own
            // publications). Both are optional in production tests; the
            // multi-instance fixture wants them both for the full
            // round-trip.
            var bridgeRule = new ServerNotificationsAlarmRule(Store, api, Tracker, TestNotificationMonitor.Create());
            // Compose: client-side local rules + bridge rule. The bridge
            // is last so its emissions overlay if a (Title, TargetKey)
            // collides - matches the production rule order.
            var allRules = new List<IAlarmRule>(localRules) { bridgeRule };
            Manager = AlarmManagerFactory.Create(allRules, Time);
            Publisher = new AlarmPublisher(Manager, api, Tracker, Store, Client,
                new ClientErrorRelay(new NoPageRuntime()), new InMemoryKv(), new FakeTabHolds(), Time);
        }

        /// <summary>Bumps the clock past AlarmManager.EvaluationIntervalMs
        /// and re-runs Evaluate so a freshly-fanned-out delta can take
        /// effect on the next tick.</summary>
        public void Tick()
        {
            Time.Advance(TimeSpan.FromSeconds(2));
            Manager.Evaluate(new NavigationData(TestClock.New()), []);
        }
    }

    /// <summary>Trivial client-side rule used by the publish-flow tests to
    /// script when local alarms fire. Mirrors the test stub in
    /// AlarmManagerTests but keeps the multi-instance fixture self-
    /// contained so the file can be read top-to-bottom.</summary>
    private sealed class LocalStubRule : SingleAlarmRule
    {
        public override AlarmRuleId Id => TestRuleIds.For(Title);
        public string Title { get; }
        public override int Priority { get; }
        public override bool AutoClear => true;
        public bool ShouldFire { get; set; } = true;
        public string Message { get; set; } = "msg";
        public AlarmSeverity Severity { get; set; }
        public string? TargetKey { get; set; }
        /// <summary>Optional cross-plotter publish path. Mirrors the
        /// per-rule GetPublishPath override on production rules. The
        /// multi-instance fixture passes the matching path so the
        /// publisher actually emits a notification for the alarms the
        /// test arranges.</summary>
        public string? PublishPath { get; set; }

        public LocalStubRule(string title, int priority,
            AlarmSeverity sev, string? targetKey = null,
            string? publishPath = null)
        {
            Title = title;
            Priority = priority;
            Severity = sev;
            TargetKey = targetKey;
            PublishPath = publishPath;
        }

        public override AlarmInfo? Check(AlarmEvaluationContext ctx)
            => ShouldFire
                ? new AlarmInfo(Id, Title, Message, Severity, TargetKey, TargetKey)
                : null;

        public override string? GetPublishPath(AlarmInfo alarm)
        {
            // Prefer the explicitly-set path; fall back to a title-
            // based default that mirrors the production rules so older
            // tests (which only set Title) continue to drive the
            // publisher down a real raise path.
            if (!string.IsNullOrEmpty(PublishPath)) return PublishPath;
            return Title switch
            {
                "SHALLOW" => "notifications.environment.depth.belowSurface",
                "CPA" when !string.IsNullOrEmpty(alarm.TargetKey)
                    => CpaAlarmRule.PublishPathFor(alarm.TargetKey!),
                "WIND SHIFT" => "notifications.environment.wind.shift",
                "ANCHOR DRAG" => "notifications.navigation.anchor.dragging",
                "ANCHOR TIDE" => "notifications.navigation.anchor.tide",
                "DEADMAN" => "notifications.helm.deadman",
                _ => null,
            };
        }
    }

    /// <summary>
    /// In-memory model of a SignalK server's notifications view. Holds
    /// the canonical state (id -> notification) and fans deltas out to
    /// every registered plotter's <see cref="ServerNotificationStore"/>
    /// in registration order. Mirrors what signalk-server does when it
    /// receives a POST /acknowledge: update the in-memory record, then
    /// emit a delta on the WebSocket to every subscriber.
    /// </summary>
    private sealed class FakeServer
    {
        // By id: every raise makes a new one, also at a path that has one.
        private readonly Dictionary<string, ServerNotification> _byId = new(StringComparer.Ordinal);
        /// <summary>What was stated last at each path, which is all a
        /// plotter that joins hears of it.</summary>
        private readonly Dictionary<string, ServerNotification> _lastByPath = new(StringComparer.Ordinal);
        private readonly List<Plotter> _plotters = new();
        /// <summary>The <c>data</c> each was raised with.</summary>
        private readonly Dictionary<string, JsonElement> _dataById = new(StringComparer.Ordinal);
        private int _idSeq;
        /// <summary>The answer to the next raise is lost on its way.</summary>
        public bool LosesNextAnswer { get; set; }
        public int AcknowledgeCallCount { get; private set; }
        public int RaiseCallCount { get; private set; }
        public int ClearCallCount { get; private set; }

        public void Connect(Plotter p)
        {
            _plotters.Add(p);
            // Replay the active set on connect (matches the SignalK
            // hello + initial-values behaviour). New plotter joining
            // mid-watch sees existing armed notifications.
            foreach (var n in _lastByPath.Values)
                p.Store.Apply(n.Path, n.State, n.Message, n.Id, n.Status);
        }

        /// <summary>Server-side: a plugin armed a new notification.
        /// Equivalent to a delta arriving over WS.</summary>
        public void Raise(string path, string state, string message,
            string id, NotificationStatus status)
        {
            var sev = ServerNotificationStore.MapSeverity(state)
                ?? throw new InvalidOperationException($"unmappable state {state}");
            State(new ServerNotification(path, state, message, sev, id, status));
        }

        /// <summary>Plotter-side raise: AlarmPublisher posted a
        /// notification via INotificationsApi.RaiseAsync. The delta goes to
        /// every connected plotter, the one that raised it included.</summary>
        public string RaiseFromPlotter(string path, NotificationPayload payload)
        {
            RaiseCallCount++;
            var id = $"server-{++_idSeq}";
            _dataById[id] = JsonSerializer.SerializeToElement(new { tag = payload.Tag });
            Raise(path, payload.State, payload.Message, id, FullPermissions);
            return id;
        }

        /// <summary>Server-side ack handler. Sets status.acknowledged=true
        /// on the canonical record and fans the updated delta out.
        /// Idempotent: a second ack on an already-acked id is a no-op
        /// (matches signalk-server behaviour).</summary>
        public void Acknowledge(string id)
        {
            AcknowledgeCallCount++;
            if (!_byId.TryGetValue(id, out var entry)) return;
            // Already acked: idempotent.
            if (entry.Status?.Acknowledged == true) return;
            var ackedStatus = entry.Status! with { Acknowledged = true };
            State(entry with { Status = ackedStatus });
        }

        /// <summary>Server-side clear: DELETE /notifications/{id}. States
        /// normal at the path, whatever else was raised there.</summary>
        public void ClearById(string id)
        {
            ClearCallCount++;
            if (_byId.TryGetValue(id, out var entry)) State(entry with { State = "normal" });
        }

        /// <summary>GET /notifications.</summary>
        public IReadOnlyDictionary<string, ServerNotificationEnvelope> List() =>
            _byId.ToDictionary(n => n.Key, n => new ServerNotificationEnvelope("", n.Value.Path,
                new ServerNotificationDto(n.Key, n.Value.State, n.Value.Message, null, null, null,
                    _dataById.TryGetValue(n.Key, out var data) ? data : null))
            {
                RawValue = JsonSerializer.SerializeToElement(
                    new { id = n.Key, state = n.Value.State, message = n.Value.Message }),
            });

        private void State(ServerNotification n)
        {
            _byId[n.Id!] = _lastByPath[n.Path] = n;
            foreach (var p in _plotters)
                p.Store.Apply(n.Path, n.State, n.Message, n.Id, n.Status);
        }
    }

    /// <summary>Routes per-plotter API calls back to the shared
    /// <see cref="FakeServer"/>. Acknowledge, Raise and Clear are all
    /// wired so AlarmPublisher's POSTs become real state changes on
    /// the canonical server view.</summary>
    private sealed class ServerBackedApi : INotificationsApi
    {
        private readonly FakeServer _server;
        private readonly Plotter _origin;

        public ServerBackedApi(FakeServer server, Plotter origin)
        {
            _server = server;
            _origin = origin;
        }

        public Task<ApiResult> AcknowledgeAsync(string id, CancellationToken ct = default)
        {
            _server.Acknowledge(id);
            return Task.FromResult(ApiResult.Ok);
        }

        public Task<ApiResult> SilenceAsync(string id, CancellationToken ct = default)
            => Task.FromResult(ApiResult.Ok);

        public Task<ApiResult<string>> RaiseAsync(string path, NotificationPayload body, CancellationToken ct = default)
        {
            var id = _server.RaiseFromPlotter(path, body);
            bool isLost = _server.LosesNextAnswer;
            _server.LosesNextAnswer = false;
            return Task.FromResult(isLost ? ApiResult<string>.Fail("timed out") : ApiResult<string>.Ok(id));
        }

        public Task<ApiResult> ClearAsync(string id, CancellationToken ct = default)
        {
            _server.ClearById(id);
            return Task.FromResult(ApiResult.Ok);
        }

        // MOB-specific verbs: this multi-plotter harness covers the
        // path-keyed publisher flow (CPA / wind / depth). The MOB
        // pipeline has its own dedicated tests (MobServiceTests);
        // stubs here are interface-compliance only.
        public Task<ApiResult<string>> RaiseMobAsync(string? message, CancellationToken ct = default)
            => Task.FromResult(ApiResult<string>.Ok("mob-stub"));
        public Task<ApiResult<string>> ReadStateAsync(string path, CancellationToken ct = default) =>
            Task.FromResult(ApiResult<string>.Fail("not found", 404));

        public Task<ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>> ListActiveAsync(CancellationToken ct = default)
            => Task.FromResult(ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>.Ok(_server.List()));
    }

    private static NotificationStatus FullPermissions =>
        new(Silenced: false, Acknowledged: false,
            CanSilence: true, CanAcknowledge: true);

    // -----------------------------------------------------------------
    // Cross-plotter ack: the headline behaviour the SK v2 spec promises.
    // -----------------------------------------------------------------

    [Test]
    public async Task LateJoiner_ReceivesCurrentNotificationsOnConnect()
    {
        // PlotterC (e.g. a phone the crew picks up mid-watch) joins
        // after the alarm has fired. The "hello" replay must surface
        // the same ANCHOR banner it would have seen had it been
        // connected earlier.
        var server = new FakeServer();
        var a = new Plotter("PlotterA", server);
        server.Connect(a);
        server.Raise("notifications.navigation.anchor.position", "alarm",
            "dragging", "anchor-1", FullPermissions);

        var c = new Plotter("PlotterC", server);
        server.Connect(c);
        c.Tick();

        await Assert.That(c.Manager.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(c.Manager.ActiveAlarms[0].Title).IsEqualTo("ANCHOR");
        // The replay carries the v2 acknowledger too, so the late
        // joiner can also ack across plotters from its banner.
        var ack = c.Manager.ActiveAlarms[0].Acknowledger
            as SignalKNotificationAcknowledger;
        await Assert.That(ack).IsNotNull();
        await Assert.That(ack!.Id).IsEqualTo("anchor-1");
        await Assert.That(ack.CanAcknowledge).IsTrue();
    }

    [Test]
    public async Task ConcurrentAck_FromTwoPlotters_LeavesBothCleared()
    {
        // Race condition coverage: helm at chart table AND helm at
        // cockpit press dismiss in the same second. Both clients fire
        // AcknowledgeAsync; the shared server gets two calls. The
        // second is idempotent and the local state ends up consistent
        // on both ends. Without the idempotency guarantee, the second
        // ack could re-fire a phantom delta or 500 the server.
        var server = new FakeServer();
        var a = new Plotter("PlotterA", server);
        var b = new Plotter("PlotterB", server);
        server.Connect(a); server.Connect(b);
        server.Raise("notifications.navigation.anchor.position", "alarm",
            "dragging", "anchor-1", FullPermissions);
        a.Tick(); b.Tick();

        // Simulate near-simultaneous dismiss: both helms tap before
        // either delta echoes. AlarmManager removes from local _active
        // synchronously, then fires the ack fire-and-forget; in
        // testland the ack runs synchronously through the FakeServer
        // so we can assert ordering directly.
        await a.Manager.DismissAsync(a.Manager.ActiveAlarms[0]);
        await b.Manager.DismissAsync(b.Manager.ActiveAlarms[0]);

        a.Tick(); b.Tick();
        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(0);
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(0);
        // Both plotters fired the ack (no client-side coordination);
        // the server saw two calls but the second was a no-op.
        await Assert.That(server.AcknowledgeCallCount).IsEqualTo(2);
    }

    [Test]
    public async Task DismissBeforeFanout_DoesNotResurrectOnDeltaEcho()
    {
        // PlotterA dismisses locally. The ack fans out, including back
        // to A's own store. A's bridge rule must NOT re-emit the alarm
        // on the next Evaluate tick (the store removed the entry on
        // status.acknowledged=true). Otherwise A's banner would flicker
        // back on for one tick before clearing again.
        var server = new FakeServer();
        var a = new Plotter("PlotterA", server);
        server.Connect(a);
        server.Raise("notifications.environment.depth.belowSurface", "warn",
            "Below 3m", "depth-1", FullPermissions);
        a.Tick();
        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(1);

        await a.Manager.DismissAsync(a.Manager.ActiveAlarms[0]);

        // Run several ticks to expose any flicker.
        for (int i = 0; i < 5; i++) a.Tick();
        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(0);
    }

    // -----------------------------------------------------------------
    // Server forbids ack: cross-plotter sync explicitly disabled.
    // -----------------------------------------------------------------

    [Test]
    public async Task ServerForbidsAck_LocalDismissDoesNotReachOtherPlotter()
    {
        // Emergency-state notification (MOB / SART): canAcknowledge=false.
        // Spec forbids silencing across plotters. PlotterA's helm can
        // dismiss locally (their own banner clears so they can keep
        // working) but PlotterB's banner stays up so the second helm
        // sees the alarm on their station too - that's the safety
        // property the spec is protecting.
        var server = new FakeServer();
        var a = new Plotter("PlotterA", server);
        var b = new Plotter("PlotterB", server);
        server.Connect(a); server.Connect(b);
        var emergencyStatus = new NotificationStatus(
            Silenced: false, Acknowledged: false,
            CanSilence: false, CanAcknowledge: false);
        server.Raise("notifications.mob", "emergency",
            "Man overboard", "mob-1", emergencyStatus);
        a.Tick(); b.Tick();
        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(1);

        await a.Manager.DismissAsync(a.Manager.ActiveAlarms[0]);

        a.Tick(); b.Tick();
        // PlotterA cleared locally; the cooldown suppresses re-emit.
        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(0);
        // PlotterB still sees the MOB - second helm hasn't seen it yet.
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(b.Manager.ActiveAlarms[0].Title).IsEqualTo("MOB");
        // Server received NO ack call (canAcknowledge=false, so the
        // AlarmManager never asks the acknowledger).
        await Assert.That(server.AcknowledgeCallCount).IsEqualTo(0);
    }

    // -----------------------------------------------------------------
    // Server-side clear (state -> normal): both plotters auto-drop.
    // -----------------------------------------------------------------

    [Test]
    public async Task ServerClearsNotification_BothPlottersDropBanner()
    {
        // Plugin resolves the underlying condition (anchor re-set,
        // depth recovered): server emits a state="normal" delta. The
        // store removes the path, the bridge rule stops emitting, the
        // alarm-manager auto-clears on every connected plotter.
        var server = new FakeServer();
        var a = new Plotter("PlotterA", server);
        var b = new Plotter("PlotterB", server);
        server.Connect(a); server.Connect(b);
        server.Raise("notifications.navigation.anchor.position", "alarm",
            "dragging", "anchor-1", FullPermissions);
        a.Tick(); b.Tick();
        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(1);

        // Server-side clear: emit the same path with state=normal.
        // Mirrors signalk-anchoralarm-plugin transitioning back to
        // "anchor set, position OK".
        a.Store.Apply("notifications.navigation.anchor.position", "normal", null);
        b.Store.Apply("notifications.navigation.anchor.position", "normal", null);

        a.Tick(); b.Tick();
        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(0);
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(0);
    }

    // -----------------------------------------------------------------
    // Snooze isolation: per-plotter UX, not system-wide silence.
    // -----------------------------------------------------------------

    [Test]
    public async Task SnoozeOnPlotterA_DoesNotAffectPlotterB()
    {
        // Snooze is intentionally a per-plotter affordance: helm at the
        // chart table doesn't want to keep being warned about a slow-
        // moving fishing fleet, so they snooze. The cockpit helm's
        // plotter still shows the alarm because they haven't made the
        // same call. Cross-plotter snooze would require persisting the
        // snooze list to the server (not in scope for v2 ack); we keep
        // it local on purpose.
        var server = new FakeServer();
        var a = new Plotter("PlotterA", server);
        var b = new Plotter("PlotterB", server);
        server.Connect(a); server.Connect(b);
        server.Raise("notifications.navigation.anchor.position", "alarm",
            "dragging", "anchor-1", FullPermissions);
        a.Tick(); b.Tick();

        await a.Manager.SnoozeAsync(a.Manager.ActiveAlarms[0]);

        a.Tick(); b.Tick();
        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(0);
        await Assert.That(a.Manager.SnoozedTargets.Count).IsEqualTo(1);
        // PlotterB unaffected.
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(b.Manager.SnoozedTargets.Count).IsEqualTo(0);
    }

    [Test]
    public async Task MultipleConcurrentNotifications_AckIsolatedPerId()
    {
        // Three independent server alarms armed simultaneously. PlotterA
        // acks ONE - the other two stay live on both plotters. Per-id
        // ack isolation is what makes the cross-plotter flow tractable
        // (no bulk-ack semantics to trip over).
        var server = new FakeServer();
        var a = new Plotter("PlotterA", server);
        var b = new Plotter("PlotterB", server);
        server.Connect(a); server.Connect(b);
        server.Raise("notifications.navigation.anchor.position", "alarm",
            "dragging", "anchor-1", FullPermissions);
        server.Raise("notifications.environment.depth.belowSurface", "warn",
            "shallow", "depth-1", FullPermissions);
        server.Raise("notifications.environment.wind.speed.high", "warn",
            "gusty", "wind-1", FullPermissions);
        a.Tick(); b.Tick();
        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(3);
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(3);

        // Dismiss only DEPTH on plotter A.
        var depthA = a.Manager.ActiveAlarms.Single(x => x.Title == "DEPTH");
        await a.Manager.DismissAsync(depthA);

        a.Tick(); b.Tick();
        // Both plotters: DEPTH gone, ANCHOR + WIND still active.
        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(2);
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(2);
        await Assert.That(a.Manager.ActiveAlarms.Any(x => x.Title == "DEPTH")).IsFalse();
        await Assert.That(b.Manager.ActiveAlarms.Any(x => x.Title == "DEPTH")).IsFalse();
        await Assert.That(a.Manager.ActiveAlarms.Any(x => x.Title == "ANCHOR")).IsTrue();
        await Assert.That(b.Manager.ActiveAlarms.Any(x => x.Title == "ANCHOR")).IsTrue();
    }

    [Test]
    public async Task ReArmAfterAck_FiresFreshAlarmOnBothPlotters()
    {
        // Helm acks an anchor drag at t=0. Server's 60s GC clears the
        // record; the plugin re-arms an hour later when the boat drifts
        // again - new id (server derives from context+path+$source but
        // a fresh "raise" cycle bumps the version). Both plotters must
        // see the fresh alarm: the dismiss-cooldown is keyed on
        // (Title, TargetKey) and the path is the TargetKey, so a
        // genuine re-arm on the same path within the cooldown window
        // would be silenced. To bypass, the cooldown must respect that
        // server-side ack already cleared this generation.
        //
        // Pin: re-raise after the cooldown window expires re-fires
        // cleanly. (The within-window case is documented as known
        // suppression; the helm-style fix is a longer rearm window
        // server-side, not a client-side bypass.)
        var server = new FakeServer();
        var a = new Plotter("PlotterA", server);
        var b = new Plotter("PlotterB", server);
        server.Connect(a); server.Connect(b);
        server.Raise("notifications.navigation.anchor.position", "alarm",
            "dragging", "anchor-1", FullPermissions);
        a.Tick(); b.Tick();
        await a.Manager.DismissAsync(a.Manager.ActiveAlarms[0]);
        a.Tick(); b.Tick();
        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(0);
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(0);

        // Step past the dismiss cooldown (default 30s for non-CPA).
        a.Time.Advance(TimeSpan.FromSeconds(AlarmManager.DismissCooldownSeconds + 5));
        b.Time.Advance(TimeSpan.FromSeconds(AlarmManager.DismissCooldownSeconds + 5));

        // Server re-arms the same path with a new id (fresh generation).
        server.Raise("notifications.navigation.anchor.position", "alarm",
            "Anchor dragging again", "anchor-2", FullPermissions);
        a.Tick(); b.Tick();

        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(1);
        var ackA = a.Manager.ActiveAlarms[0].Acknowledger
            as SignalKNotificationAcknowledger;
        var ackB = b.Manager.ActiveAlarms[0].Acknowledger
            as SignalKNotificationAcknowledger;
        await Assert.That(ackA?.Id).IsEqualTo("anchor-2");
        await Assert.That(ackB?.Id).IsEqualTo("anchor-2");
    }

    // -----------------------------------------------------------------
    // AlarmPublisher cross-plotter publish flow.
    // PlotterA evaluates a local rule (CPA/SHALLOW/...) -> publishes to
    // server -> server fans delta -> PlotterB sees a banner via the
    // bridge rule.
    // -----------------------------------------------------------------

    /// <summary>Yields control so fire-and-forget RaiseAsync /
    /// ClearAsync continuations queued by AlarmPublisher have a chance
    /// to run before assertions. Three yields covers the worst case:
    /// reserve-slot -> await api -> finalize-or-late-clear.</summary>
    private static async Task SettleAsync()
    {
        await Task.Yield();
        await Task.Yield();
        await Task.Yield();
    }

    [Test]
    public async Task LocalAlarmOnA_AppearsAsBannerOnB()
    {
        // Headline publish-flow test: a SHALLOW alarm fires on PlotterA's
        // local rule. AlarmPublisher posts /notifications. Server fans
        // the delta. PlotterB's bridge rule emits an AlarmInfo. PlotterB's
        // banner shows the alarm without B's helm needing to do anything.
        var server = new FakeServer();
        var localShallow = new LocalStubRule("SHALLOW", 100, AlarmSeverity.Danger)
        {
            Message = "Depth 1.8 m < 3.0 m",
        };
        var a = new Plotter("PlotterA", server, localShallow);
        var b = new Plotter("PlotterB", server);
        server.Connect(a); server.Connect(b);

        // Tick A -> local rule fires SHALLOW -> publisher raises ->
        // server fans delta -> B's store has the entry on next Tick.
        a.Tick();
        await SettleAsync();
        b.Tick();

        // PlotterA: shows the original "SHALLOW" banner from the local
        // rule. The bridge's echo on the same path is suppressed by the
        // PublishedAlarmTracker.
        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(a.Manager.ActiveAlarms[0].Title).IsEqualTo("SHALLOW");
        // PlotterB: bridge rule renders the path under its derived
        // title ("DEPTH" from the environment.depth.* prefix mapping).
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(b.Manager.ActiveAlarms[0].Title).IsEqualTo("DEPTH");
        await Assert.That(b.Manager.ActiveAlarms[0].Message).IsEqualTo("Depth 1.8 m < 3.0 m");
        // B's banner also carries the server's acknowledger so B's
        // helm can ack-clear cross-plotter via the regular dismiss
        // path.
        var bAck = b.Manager.ActiveAlarms[0].Acknowledger
            as SignalKNotificationAcknowledger;
        await Assert.That(bAck).IsNotNull();
        await Assert.That(bAck!.CanAcknowledge).IsTrue();
    }

    [Test]
    public async Task OriginPlotter_DoesNotDoubleBanner_WithLocalAndBridge()
    {
        // Critical correctness property: PlotterA must not show TWO
        // banners (one from the local rule, one from its own publish
        // echo). The PublishedAlarmTracker drives the suppression.
        var server = new FakeServer();
        var localShallow = new LocalStubRule("SHALLOW", 100, AlarmSeverity.Danger);
        var a = new Plotter("PlotterA", server, localShallow);
        server.Connect(a);

        a.Tick();
        await SettleAsync();
        a.Tick();    // second tick to let the echo arrive at the store

        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(a.Manager.ActiveAlarms[0].Title).IsEqualTo("SHALLOW");
        // Tracker remembers the path while the alarm is active.
        await Assert.That(a.Tracker.IsOwnedPath(
            "notifications.environment.depth.belowSurface")).IsTrue();
    }

    [Test]
    public async Task LocalAlarmClearsOnA_BannerClearsOnB()
    {
        // PlotterA's local rule stops firing (depth recovers) ->
        // alarm leaves A's active stack -> publisher fires DELETE ->
        // server emits state=normal -> B's store drops the entry,
        // bridge rule stops emitting, B's banner clears.
        var server = new FakeServer();
        var rule = new LocalStubRule("SHALLOW", 100, AlarmSeverity.Danger);
        var a = new Plotter("PlotterA", server, rule);
        var b = new Plotter("PlotterB", server);
        server.Connect(a); server.Connect(b);

        a.Tick();
        await SettleAsync();
        b.Tick();
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(1);

        // Local rule stops firing.
        rule.ShouldFire = false;
        a.Tick();
        await SettleAsync();
        b.Tick();

        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(0);
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(0);
        await Assert.That(server.ClearCallCount).IsEqualTo(1);
    }

    [Test]
    public async Task AnAlarmWhoseRaiseGotNoAnswer_StandsOnceOnB_AndEndsThereWithItsCause()
    {
        var server = new FakeServer { LosesNextAnswer = true };
        var rule = new LocalStubRule("SHALLOW", 100, AlarmSeverity.Danger);
        var a = new Plotter("PlotterA", server, rule);
        var b = new Plotter("PlotterB", server);
        server.Connect(a); server.Connect(b);

        a.Tick(); b.Tick();
        a.Time.Advance(TimeSpan.FromSeconds(5));
        a.Tick(); b.Tick();
        await Assert.That(server.RaiseCallCount).IsEqualTo(1);
        // Its own echo is no second alarm on A.
        await Assert.That(a.Manager.ActiveAlarms.Select(x => x.Title)).IsEquivalentTo(["SHALLOW"]);
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(1);

        rule.ShouldFire = false;
        a.Tick(); b.Tick();
        await Assert.That(a.Manager.ActiveAlarms).IsEmpty();
        await Assert.That(b.Manager.ActiveAlarms).IsEmpty();
    }

    [Test]
    public async Task PublishedAlarm_AckOnB_ClearsBridgeViewOnAButLocalRulePersists()
    {
        // PlotterB's helm acks A's published alarm. Server emits ack
        // delta. B's store drops, B's banner clears. A's store also
        // drops (bridge rule was suppressed anyway). A's LOCAL rule
        // keeps firing because the underlying threat hasn't gone away
        // - A's banner stays. The publisher tracker still holds the
        // path because A's local alarm is still active.
        //
        // This semantics is intentional: ack from B is "I see this on
        // my station", not "the threat is resolved". The threat-source
        // helm (A) still needs to clear when the condition resolves
        // or they decide to dismiss.
        var server = new FakeServer();
        var localShallow = new LocalStubRule("SHALLOW", 100, AlarmSeverity.Danger);
        var a = new Plotter("PlotterA", server, localShallow);
        var b = new Plotter("PlotterB", server);
        server.Connect(a); server.Connect(b);
        a.Tick();
        await SettleAsync();
        b.Tick();
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(1);

        // B's helm acks. AlarmManager.DismissAsync fires Acknowledge.
        await b.Manager.DismissAsync(b.Manager.ActiveAlarms[0]);

        a.Tick(); b.Tick();
        await SettleAsync();
        // B cleared.
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(0);
        // A's local SHALLOW banner still up.
        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(a.Manager.ActiveAlarms[0].Title).IsEqualTo("SHALLOW");
    }

    [Test]
    public async Task CpaPerTarget_TwoVesselsTwoBanners()
    {
        // CPA's per-target path scheme means two simultaneous threats
        // produce two distinct server notifications, two banners on B,
        // independent ack semantics.
        var server = new FakeServer();
        var aurora = new LocalStubRule("CPA", 200, AlarmSeverity.Danger,
            targetKey: "vessels.urn:mrn:imo:mmsi:111")
        { Message = "Aurora: CPA 0.20 nm in 4 min" };
        var beluga = new LocalStubRule("CPA", 200, AlarmSeverity.Danger,
            targetKey: "vessels.urn:mrn:imo:mmsi:222")
        { Message = "Beluga: CPA 0.10 nm in 2 min" };
        var a = new Plotter("PlotterA", server, aurora, beluga);
        var b = new Plotter("PlotterB", server);
        server.Connect(a); server.Connect(b);

        a.Tick();
        await SettleAsync();
        b.Tick();

        // B sees two distinct COLLISION banners (one per target path).
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(2);
        await Assert.That(b.Manager.ActiveAlarms.All(x => x.Title == "COLLISION")).IsTrue();
        var paths = b.Manager.ActiveAlarms.Select(x => x.TargetKey).ToList();
        await Assert.That(paths).Contains(
            "notifications.security.collision.urn_mrn_imo_mmsi_111");
        await Assert.That(paths).Contains(
            "notifications.security.collision.urn_mrn_imo_mmsi_222");
    }

    [Test]
    public async Task BothPlottersRaiseTheSameAlarm_EachShowsItsOwn()
    {
        // Both devices see 1.8 m. The server has two notifications at the
        // path, and neither plotter takes the other's for a second alarm.
        var server = new FakeServer();
        var a = new Plotter("PlotterA", server, new LocalStubRule("SHALLOW", 100, AlarmSeverity.Danger));
        var b = new Plotter("PlotterB", server, new LocalStubRule("SHALLOW", 100, AlarmSeverity.Danger));
        server.Connect(a); server.Connect(b);

        a.Tick(); b.Tick();
        a.Tick(); b.Tick();

        await Assert.That(server.RaiseCallCount).IsEqualTo(2);
        await Assert.That(a.Manager.ActiveAlarms.Select(x => x.Title)).IsEquivalentTo(["SHALLOW"]);
        await Assert.That(b.Manager.ActiveAlarms.Select(x => x.Title)).IsEquivalentTo(["SHALLOW"]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OneOfTwoEqualAlarmsEnds_TheOtherStaysOnAThirdPlotter(bool isTheLaterOne)
    {
        var server = new FakeServer();
        var ended = new LocalStubRule("DEADMAN", 100, AlarmSeverity.Danger);
        var a = new Plotter("PlotterA", server, ended);
        var b = new Plotter("PlotterB", server, new LocalStubRule("DEADMAN", 100, AlarmSeverity.Danger));
        var c = new Plotter("PlotterC", server);
        server.Connect(a); server.Connect(b); server.Connect(c);
        foreach (var p in isTheLaterOne ? new[] { b, a } : [a, b]) p.Tick();

        ended.ShouldFire = false;
        a.Tick();
        b.Time.Advance(TimeSpan.FromSeconds(5));
        c.Tick();

        await Assert.That(c.Store.Count).IsEqualTo(1);
        await Assert.That(c.Manager.ActiveAlarms.Count).IsEqualTo(1);
    }

    [Test]
    public async Task APlotterThatConnects_ShowsTheAlarmBehindAClearedOne_UntilItEnds()
    {
        var server = new FakeServer();
        var older = new LocalStubRule("DEADMAN", 100, AlarmSeverity.Danger);
        var newer = new LocalStubRule("DEADMAN", 100, AlarmSeverity.Danger);
        var a = new Plotter("PlotterA", server, older);
        var b = new Plotter("PlotterB", server, newer);
        server.Connect(a); server.Connect(b);
        a.Tick(); b.Tick();
        older.ShouldFire = false;
        a.Tick();

        var c = new Plotter("PlotterC", server);
        server.Connect(c);
        // The stream tells it of the clear only.
        await Assert.That(c.Store.Count).IsEqualTo(0);
        await c.Seeder.SeedAsync(CancellationToken.None);
        c.Tick();
        await Assert.That(c.Manager.ActiveAlarms.Count).IsEqualTo(1);

        newer.ShouldFire = false;
        b.Tick(); c.Tick();
        await Assert.That(c.Manager.ActiveAlarms).IsEmpty();
    }

    [Test]
    public async Task AnAlarmThatGetsWorseOnA_GetsWorseOnB()
    {
        var server = new FakeServer();
        var rule = new LocalStubRule("ANCHOR TIDE", 100, AlarmSeverity.Warn);
        var a = new Plotter("PlotterA", server, rule);
        var b = new Plotter("PlotterB", server);
        server.Connect(a); server.Connect(b);
        a.Tick(); b.Tick();

        rule.Severity = AlarmSeverity.Danger;
        a.Tick(); b.Tick();

        await Assert.That(b.Manager.ActiveAlarms.Select(x => x.Severity)).IsEquivalentTo([AlarmSeverity.Danger]);
    }

    [Test]
    public async Task ServerEmittedAlarm_NotRepublishedByOriginPlotter()
    {
        // The bridge rule emits AlarmInfo with NotificationId
        // for server-emitted alarms. The publisher must NOT republish
        // those (loop hazard). Verify by raising a server notification
        // directly and counting RaiseCallCount: it should remain at 0.
        var server = new FakeServer();
        var a = new Plotter("PlotterA", server);
        server.Connect(a);
        // Raise from server -> A's bridge rule emits with NotificationId.
        server.Raise("notifications.navigation.anchor.position", "alarm",
            "dragging", "external-anchor-1", FullPermissions);
        a.Tick();
        await SettleAsync();

        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(1);
        var ack = a.Manager.ActiveAlarms[0].Acknowledger
            as SignalKNotificationAcknowledger;
        await Assert.That(ack?.Id).IsEqualTo("external-anchor-1");
        // Publisher saw an acknowledger-bearing alarm and skipped it.
        await Assert.That(server.RaiseCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task DismissOnA_WithLocalRuleStillFiring_RaisesAgainOnNextTick()
    {
        // PlotterA dismisses a local SHALLOW alarm. AlarmManager's
        // 30s cooldown silences A's rule re-emit briefly, so the
        // alarm leaves the active set and the publisher fires DELETE.
        // Once the cooldown expires, the local rule re-fires (depth
        // is still shallow), publisher RAISEs again, B sees the
        // banner come back. End-state: A is showing again, B is
        // showing again, server has a single canonical record.
        var server = new FakeServer();
        var rule = new LocalStubRule("SHALLOW", 100, AlarmSeverity.Danger);
        var a = new Plotter("PlotterA", server, rule);
        var b = new Plotter("PlotterB", server);
        server.Connect(a); server.Connect(b);

        a.Tick();
        await SettleAsync();
        b.Tick();
        await Assert.That(server.RaiseCallCount).IsEqualTo(1);
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(1);

        // A dismisses.
        await a.Manager.DismissAsync(a.Manager.ActiveAlarms[0]);
        await SettleAsync();
        b.Tick();
        // Cleared on A locally, cleared on server, cleared on B.
        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(0);
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(0);
        await Assert.That(server.ClearCallCount).IsEqualTo(1);

        // Step past A's cooldown; A's rule re-fires.
        a.Time.Advance(TimeSpan.FromSeconds(AlarmManager.DismissCooldownSeconds + 5));
        a.Tick();
        await SettleAsync();
        b.Tick();
        await Assert.That(server.RaiseCallCount).IsEqualTo(2);
        await Assert.That(a.Manager.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(b.Manager.ActiveAlarms.Count).IsEqualTo(1);
    }
}
