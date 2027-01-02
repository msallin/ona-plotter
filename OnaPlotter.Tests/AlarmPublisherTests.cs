using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the cross-plotter publish flow. Tests use a
/// fake <see cref="INotificationsApi"/> + a stub
/// <see cref="IAlarmManager"/> rather than driving the full alarm
/// pipeline so the assertions focus on the publisher's behaviour
/// (raise on add, clear on remove, skip server-emitted echoes, retry
/// on failure, etc.) without entangling the rule + manager logic.
/// The fake answers at once or when a test completes its task source, and
/// the publisher continues inside that call, so nothing waits.
/// The end-to-end "alarm on plotter A surfaces as a banner on
/// plotter B" lives in <see cref="MultiInstancePlotterTests"/>.
/// </summary>
public class AlarmPublisherTests
{
    /// <summary>Stub manager that exposes a mutable active list and
    /// fires <c>OnAlarmsChanged</c> on demand. Lets tests script the
    /// state transitions the publisher reacts to without needing the
    /// real AlarmManager + a rule list to pull a particular alarm
    /// shape into existence.</summary>
    private sealed class StubAlarmManager : IAlarmManager
    {
        private List<AlarmInfo> _active = [];
        // Optional rule pairing for AllActiveEntries. Defaults to a
        // title-based mapping that mirrors the production rules'
        // GetPublishPath overrides so publisher tests assert the
        // production paths. Tests that need
        // null-path or different paths can override via RuleFor.
        private Func<AlarmInfo, IAlarmRule> _ruleFor = DefaultRuleFor;

        private static IAlarmRule DefaultRuleFor(AlarmInfo a)
        {
            // Mirror the production rules' published paths. Mapping
            // matches each rule's IAlarmRule.GetPublishPath override
            // so the publisher tests assert the same paths the live
            // rules emit.
            string? path = a.Title switch
            {
                "SHALLOW" => "notifications.environment.depth.belowSurface",
                "CPA" when !string.IsNullOrEmpty(a.TargetKey)
                    => CpaAlarmRule.PublishPathFor(a.TargetKey!),
                "WIND SHIFT" => "notifications.environment.wind.shift",
                "ANCHOR DRAG" => "notifications.navigation.anchor.dragging",
                "ANCHOR TIDE" => "notifications.navigation.anchor.tide",
                "DEADMAN" => "notifications.helm.deadman",
                _ => null,
            };
            return new PassThroughRule(path);
        }

        public AlarmInfo? ActiveAlarm => _active.Count > 0 ? _active[0] : null;
        public IReadOnlyList<AlarmInfo> ActiveAlarms => _active;
        // Stub uses the same list for both: pile-up beyond
        // MaxActiveAlarms is exercised by the pile-up test
        // which inserts 4+ alarms and asserts the publisher reads from
        // the uncapped collection.
        public IReadOnlyList<AlarmInfo> AllActiveAlarms => _active;
        public IReadOnlyList<(AlarmInfo Info, IAlarmRule Rule)> AllActiveEntries =>
            _active.Select(a => (a, _ruleFor(a))).ToList();
        public int HiddenAlarmsCount => 0;
        public IReadOnlyList<SnoozedTarget> SnoozedTargets => [];
        public int SnoozeVersion => 0;
        public int DismissVersion => 0;
        public bool IsCpaDismissed(string targetKey) => false;
        public DateTime? SnoozedUntil(string targetKey) => null;
        public bool IsSnoozed(string targetKey) => false;
        public IReadOnlyList<DismissedAlarm> DismissedHistory => [];
        public int SnoozeDurationMinutes => 10;
        public IReadOnlyList<AlarmRuleId> RegisteredRuleIds => [];
        public bool IsWaitingToRearm(AlarmRuleId id) => false;
        public event Action<AlarmInfo?>? OnAlarmChanged;
        public event Action? OnAlarmsChanged;

        /// <summary>Override the rule pairing - e.g. to return null
        /// from GetPublishPath for some alarms.</summary>
        public void RuleFor(Func<AlarmInfo, IAlarmRule> selector)
        {
            _ruleFor = selector;
        }

        public void Set(params AlarmInfo[] alarms)
        {
            _active = alarms.ToList();
            OnAlarmsChanged?.Invoke();
            OnAlarmChanged?.Invoke(ActiveAlarm);
        }

        public void Evaluate(NavigationData data, Func<IReadOnlyCollection<AisVessel>> vessels) { }
        public Task DismissAsync(AlarmInfo a)
        {
            Clear(a);
            return Task.CompletedTask;
        }
        public void Clear(AlarmInfo a)
        {
            _active.RemoveAll(x => x.Title == a.Title && x.TargetKey == a.TargetKey);
            OnAlarmsChanged?.Invoke();
        }
        public Task SnoozeAsync(AlarmInfo a) => Task.CompletedTask;
        public List<AlarmInfo> Muted { get; } = [];
        /// <summary>When set, a mute throws it.</summary>
        public Exception? MuteFault { get; set; }
        public Task MuteAsync(AlarmInfo a)
        {
            if (MuteFault is { } fault) throw fault;
            Muted.Add(a);
            return Task.CompletedTask;
        }
        public Task UnsnoozeAsync(string targetKey) => Task.CompletedTask;
        public Task InitializeAsync() => Task.CompletedTask;
    }

    /// <summary>Stub rule used by StubAlarmManager.AllActiveEntries.
    /// Has a configurable PublishPath so tests can drive the publisher
    /// down both branches of the GetPublishPath check.</summary>
    private sealed class PassThroughRule : SingleAlarmRule
    {
        private readonly string? _publishPath;
        public PassThroughRule(string? publishPath = null) { _publishPath = publishPath; }
        public override AlarmRuleId Id => AlarmRuleId.ServerNotification;
        public override int Priority => 999;
        public override bool AutoClear => true;
        public override AlarmInfo? Check(AlarmEvaluationContext ctx) => null;
        public override string? GetPublishPath(AlarmInfo alarm) => _publishPath;
    }

    private sealed class FakeApi : INotificationsApi
    {
        public List<(string Path, NotificationPayload Body)> Raised { get; } = [];
        public List<string> Cleared { get; } = [];
        /// <summary>The raises and clears in the order they were sent.</summary>
        public string Requests { get; private set; } = "";
        private void Sent(string request) => Requests += Requests.Length == 0 ? request : $", {request}";
        public Func<string, NotificationPayload, ApiResult<string>>? RaiseHandler { get; set; }
        public Func<string, NotificationPayload, Task<ApiResult<string>>>? AsyncRaiseHandler { get; set; }

        public Task<ApiResult> AcknowledgeAsync(string id, CancellationToken ct = default)
            => Task.FromResult(ApiResult.Ok);
        public List<string> Silenced { get; } = [];
        public Func<Task<ApiResult>> SilenceHandler { get; set; } = () => Task.FromResult(ApiResult.Ok);
        public Task<ApiResult> SilenceAsync(string id, CancellationToken ct = default)
        {
            Silenced.Add(id);
            return SilenceHandler();
        }
        public Task<ApiResult<string>> RaiseAsync(string path, NotificationPayload body, CancellationToken ct = default)
        {
            Raised.Add((path, body));
            Sent($"raise {body.State}");
            // Async handler wins when set; lets tests defer completion
            // via TaskCompletionSource without blocking the calling
            // thread synchronously (which would deadlock the test
            // because Blazor WASM is single-threaded).
            if (AsyncRaiseHandler is not null) return AsyncRaiseHandler(path, body);
            var result = RaiseHandler?.Invoke(path, body)
                ?? ApiResult<string>.Ok($"id-{Raised.Count}");
            return Task.FromResult(result);
        }
        /// <summary>When set, ClearAsync returns this task instead of
        /// completing synchronously, so tests can hold a clear in flight.</summary>
        public Func<string, Task<ApiResult>>? AsyncClearHandler { get; set; }

        public Task<ApiResult> ClearAsync(string id, CancellationToken ct = default)
        {
            Cleared.Add(id);
            Active.Remove(id);
            Sent($"clear {id}");
            return AsyncClearHandler?.Invoke(id) ?? Task.FromResult(ApiResult.Ok);
        }

        // MOB-specific verbs: not exercised by AlarmPublisher tests
        // (the publisher only uses RaiseAsync / ClearAsync for path-
        // keyed notifications). Stubbed for interface compliance.
        public Task<ApiResult<string>> RaiseMobAsync(string? message, CancellationToken ct = default)
            => Task.FromResult(ApiResult<string>.Ok("mob-stub"));
        public Task<ApiResult<string>> ReadStateAsync(string path, CancellationToken ct = default) =>
            Task.FromResult(ApiResult<string>.Fail("not found", 404));

        /// <summary>What the server lists. A raise is in it only with
        /// <see cref="Land"/>.</summary>
        public Dictionary<string, ServerNotificationEnvelope> Active { get; } = [];

        /// <summary>The server takes the raise, as <c>landed-1</c> and on, and
        /// its answer is lost.</summary>
        public ApiResult<string> Land(string path, NotificationPayload body)
        {
            Active[$"landed-{Raised.Count}"] = new(null, path, new ServerNotificationDto(null, body.State, body.Message,
                null, null, null, JsonSerializer.SerializeToElement(new { tag = body.Tag })));
            return ApiResult<string>.Fail("timed out");
        }

        /// <summary>How often the list was asked for.</summary>
        public int Listed { get; private set; }

        /// <summary>Answers instead of <see cref="Active"/>.</summary>
        public Func<Task<ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>>>? ListHandler { get; set; }

        public Task<ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>> ListActiveAsync(CancellationToken ct = default)
        {
            Listed++;
            return ListHandler?.Invoke() ?? Task.FromResult(ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>.Ok(Active));
        }
    }

    /// <summary>What an alarm of the server's carries.</summary>
    private sealed class StubAcknowledger : IAlarmAcknowledger
    {
        public bool CanAcknowledge => true;
        public bool CanSilence => true;
        public Task AcknowledgeAsync() => Task.CompletedTask;
        public Task SilenceAsync() => Task.CompletedTask;
    }

    private static AlarmPublisher NewPublisher(IAlarmManager manager, INotificationsApi api,
        PublishedAlarmTracker? tracker = null, ServerNotificationStore? store = null,
        FakeSignalkClient? client = null, TimeProvider? time = null, IKeyValueStore? storage = null,
        ClientErrorRelay? relay = null, FakeTabHolds? tabs = null)
    {
        time ??= TestClock.New();
        if (client is null)
        {
            client = new FakeSignalkClient();
            client.Connect();
        }
        return new AlarmPublisher(manager, api, tracker ?? new PublishedAlarmTracker(time),
            store ?? new ServerNotificationStore(time), client, relay ?? new ClientErrorRelay(new NoPageRuntime()),
            storage ?? new InMemoryKv(), tabs ?? new FakeTabHolds(), time);
    }

    private const string ShallowPath = "notifications.environment.depth.belowSurface";
    private const string WindShiftPath = "notifications.environment.wind.shift";

    private static AlarmInfo WindShift() =>
        new(AlarmRuleId.WindShift, "WIND SHIFT", "Wind veered 30°", AlarmSeverity.Warn);

    // -----------------------------------------------------------------
    // Title -> Path mapping. Pin every supported title so a refactor
    // that drops a case fails the build instead of silently making the
    // alarm un-publishable.
    // -----------------------------------------------------------------

    // Each rule owns its own GetPublishPath; the per-rule unit
    // coverage lives in AlarmRulePublishPathTests.cs. These tests
    // stay focused on the
    // publisher's diff/raise/clear behaviour given a rule that returns
    // some path.

    // -----------------------------------------------------------------
    // Diff-based reaction to OnAlarmsChanged.
    // -----------------------------------------------------------------

    [Test]
    public async Task NewLocalAlarm_FiresRaiseAndOwnsThePath()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var tracker = new PublishedAlarmTracker(TestClock.New());
        await using var pub = NewPublisher(mgr, api, tracker);

        mgr.Set(new AlarmInfo(AlarmRuleId.Shallow, "SHALLOW", "Depth 1.8m", AlarmSeverity.Danger));

        await Assert.That(api.Raised.Count).IsEqualTo(1);
        await Assert.That(api.Raised[0].Path).IsEqualTo("notifications.environment.depth.belowSurface");
        await Assert.That(api.Raised[0].Body.State).IsEqualTo("alarm");
        await Assert.That(api.Raised[0].Body.Method!).IsEquivalentTo(["visual", "sound"]);
        await Assert.That(api.Raised[0].Body.Message).IsEqualTo("Depth 1.8m");
        await Assert.That(tracker.IsOwnedPath("notifications.environment.depth.belowSurface")).IsTrue();
    }

    [Test]
    public async Task AlarmEndedWhileDisconnected_ClearedOnReconnect()
    {
        // SHALLOW published, wifi drops, depth recovers during the blip.
        // Other plotters must lose the banner once we are back.
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var client = new FakeSignalkClient();
        client.Connect();
        await using var pub = NewPublisher(mgr, api, client: client);
        mgr.Set(new AlarmInfo(AlarmRuleId.Shallow, "SHALLOW", "Depth 1.8m", AlarmSeverity.Danger));

        client.Disconnect();
        mgr.Set();
        await Assert.That(api.Cleared).IsEmpty();

        client.Connect();

        await Assert.That(api.Cleared).IsEquivalentTo(["id-1"]);
    }

    [Test]
    public async Task AlarmStillActiveAfterReconnect_IsRaisedAgainOnceItsOldIdIsCleared()
    {
        // The server may have restarted and lost it. The other way round the
        // clear would end the new one on the other plotters.
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var client = new FakeSignalkClient();
        client.Connect();
        await using var pub = NewPublisher(mgr, api, client: client);
        mgr.Set(Shallow());

        client.Disconnect();
        client.Connect();

        await Assert.That(api.Requests).IsEqualTo("raise alarm, clear id-1, raise alarm");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ARaiseAnsweredOverTheNextLink_IsMadeAgain(bool hasLanded)
    {
        var mgr = new StubAlarmManager();
        var answer = new TaskCompletionSource<ApiResult<string>>();
        var api = new FakeApi { AsyncRaiseHandler = (_, _) => answer.Task };
        var client = new FakeSignalkClient();
        client.Connect();
        await using var pub = NewPublisher(mgr, api, client: client);
        mgr.Set(Shallow());

        client.Disconnect();
        client.Connect();
        // One request at a time, whatever the link does.
        await Assert.That(api.Raised.Count).IsEqualTo(1);
        api.AsyncRaiseHandler = null;
        answer.SetResult(hasLanded ? ApiResult<string>.Ok("late") : ApiResult<string>.Fail("timed out"));

        await Assert.That(api.Requests).IsEqualTo(
            hasLanded ? "raise alarm, clear late, raise alarm" : "raise alarm, raise alarm");
    }

    [Test]
    public async Task WithoutALink_NothingIsSentUntilItIsBack()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var client = new FakeSignalkClient();
        await using var pub = NewPublisher(mgr, api, client: client);

        mgr.Set(Shallow());
        await Assert.That(api.Requests).IsEmpty();
        client.Connect();

        await Assert.That(api.Requests).IsEqualTo("raise alarm");
    }

    [Test]
    [Arguments(59, true)]
    [Arguments(60, false)]
    public async Task ADisconnect_LeavesThePathOwnedForAMinute(int seconds, bool isOwned)
    {
        // The server's replay of the own alarm is not another plotter's;
        // what another plotter raises there later is.
        var mgr = new StubAlarmManager();
        var time = TestClock.New();
        var tracker = new PublishedAlarmTracker(time);
        var client = new FakeSignalkClient();
        client.Connect();
        await using var pub = NewPublisher(mgr, new FakeApi(), tracker, time: time, client: client);
        mgr.Set(Shallow());

        client.Disconnect();
        time.Advance(TimeSpan.FromSeconds(seconds));

        await Assert.That(tracker.IsOwnedPath(ShallowPath)).IsEqualTo(isOwned);
    }

    [Test]
    public async Task TwoDisconnectsWithinAMinute_ReleaseEveryPath()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var time = TestClock.New();
        var tracker = new PublishedAlarmTracker(time);
        var client = new FakeSignalkClient();
        client.Connect();
        await using var pub = NewPublisher(mgr, api, tracker, time: time, client: client);
        mgr.Set(Shallow(), WindShift());

        client.Disconnect();
        mgr.Set(WindShift());
        client.Connect();
        time.Advance(TimeSpan.FromSeconds(30));
        client.Disconnect();
        time.Advance(TimeSpan.FromSeconds(60));

        await Assert.That(tracker.IsOwnedPath(ShallowPath)).IsFalse();
        await Assert.That(tracker.IsOwnedPath(WindShiftPath)).IsFalse();
    }

    [Test]
    public async Task APathRaisedAgainAfterADisconnect_StaysOwned()
    {
        var mgr = new StubAlarmManager();
        var time = TestClock.New();
        var tracker = new PublishedAlarmTracker(time);
        var client = new FakeSignalkClient();
        client.Connect();
        await using var pub = NewPublisher(mgr, new FakeApi(), tracker, time: time, client: client);
        mgr.Set(Shallow());

        client.Disconnect();
        client.Connect();
        time.Advance(TimeSpan.FromMinutes(5));

        await Assert.That(tracker.IsOwnedPath(ShallowPath)).IsTrue();
    }

    [Test]
    public async Task AnAlarmOfTheServers_IsNotRaisedAgain_WhateverPathItsRuleNames()
    {
        // Its delta would come back as another alarm to raise, for ever.
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        await using var pub = NewPublisher(mgr, api);

        mgr.Set(new AlarmInfo(AlarmRuleId.Shallow, "SHALLOW", "Depth 1.8m", AlarmSeverity.Danger,
            Acknowledger: new StubAcknowledger()));

        await Assert.That(api.Raised.Count).IsEqualTo(0);
    }

    [Test]
    public async Task UnsupportedTitle_DoesNotRaise()
    {
        // SART, APPROACH, and unknown titles have no publish path
        // (IAlarmRule.GetPublishPath) - the publisher must not POST
        // anything.
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var tracker = new PublishedAlarmTracker(TestClock.New());
        await using var pub = NewPublisher(mgr, api, tracker);

        mgr.Set(
            new AlarmInfo(AlarmRuleId.Sart, "SART", "Beacon", AlarmSeverity.Danger),
            new AlarmInfo(AlarmRuleId.Approach, "APPROACH", "100m to WP", AlarmSeverity.Warn),
            new AlarmInfo(AlarmRuleId.ServerNotification, "FUTURE_RULE", "msg", AlarmSeverity.Warn));

        await Assert.That(api.Raised.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(null)] // no answer
    [Arguments(500)]
    public async Task AFailedRaise_IsTriedAgainUntilItIsAnswered(int? status)
    {
        // WIND SHIFT keeps its text: no change of an alarm would bring
        // another try.
        var mgr = new StubAlarmManager();
        var api = new FakeApi { RaiseHandler = (_, _) => ApiResult<string>.Fail("busy", status) };
        var time = TestClock.New();
        var tracker = new PublishedAlarmTracker(time);
        await using var pub = NewPublisher(mgr, api, tracker, time: time);
        mgr.Set(WindShift());
        // Without an answer it may have landed, and its echo is not another
        // plotter's.
        await Assert.That(tracker.IsOwnedPath(WindShiftPath)).IsEqualTo(status is null);

        await Assert.That(api.Raised[0].Body.Method!).IsEquivalentTo(["visual"]);

        // 5, then 10 seconds; a new text does not hurry it.
        time.Advance(TimeSpan.FromSeconds(4.9));
        mgr.Set(WindShift() with { Message = "Wind veered 31°" });
        await Assert.That(api.Raised.Count).IsEqualTo(1);
        time.Advance(TimeSpan.FromSeconds(0.1));
        await Assert.That(api.Raised.Count).IsEqualTo(2);
        await Assert.That(api.Raised[1].Body.Message).IsEqualTo("Wind veered 31°");
        time.Advance(TimeSpan.FromSeconds(9.9));
        await Assert.That(api.Raised.Count).IsEqualTo(2);
        api.RaiseHandler = null;
        time.Advance(TimeSpan.FromSeconds(0.1));

        await Assert.That(api.Raised.Count).IsEqualTo(3);
        await Assert.That(tracker.IsOwnedPath(WindShiftPath)).IsTrue();
        time.Advance(TimeSpan.FromHours(1));
        await Assert.That(api.Requests).IsEqualTo("raise warn, raise warn, raise warn");
        // Only a raise without an answer is looked for.
        await Assert.That(api.Listed).IsEqualTo(status is null ? 2 : 0);
    }

    [Test]
    public async Task ARaiseThatKeepsFailing_IsTriedEveryMinute()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi { RaiseHandler = (_, _) => ApiResult<string>.Fail("timed out") };
        var time = TestClock.New();
        await using var pub = NewPublisher(mgr, api, time: time);
        mgr.Set(WindShift());
        foreach (int wait in new[] { 5, 10, 20, 40 }) time.Advance(TimeSpan.FromSeconds(wait));
        await Assert.That(api.Raised.Count).IsEqualTo(5);

        time.Advance(TimeSpan.FromSeconds(59));
        await Assert.That(api.Raised.Count).IsEqualTo(5);
        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(api.Raised.Count).IsEqualTo(6);
        time.Advance(TimeSpan.FromSeconds(60));

        await Assert.That(api.Raised.Count).IsEqualTo(7);
    }

    [Test]
    [Arguments(400)]
    [Arguments(401)]
    [Arguments(403)]
    [Arguments(404)] // an older server
    [Arguments(501)]
    public async Task ARefusedRaise_IsTriedAgainOnlyForAnotherAlarmOrLink(int status)
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi { RaiseHandler = (_, _) => ApiResult<string>.Fail("no", status) };
        var time = TestClock.New();
        var client = new FakeSignalkClient();
        client.Connect();
        var storage = new InMemoryKv();
        await using var pub = NewPublisher(mgr, api, client: client, time: time, storage: storage);
        mgr.Set(Shallow(AlarmSeverity.Warn));
        // The server took nothing, so there is nothing to clear another time.
        await Assert.That(storage.Values).IsEmpty();

        time.Advance(TimeSpan.FromHours(1));
        mgr.Set(Shallow(AlarmSeverity.Warn) with { Message = "Depth 1.7m" });
        await Assert.That(api.Requests).IsEqualTo("raise warn");

        mgr.Set(Shallow(AlarmSeverity.Danger));
        await Assert.That(api.Requests).IsEqualTo("raise warn, raise alarm");
        client.Disconnect();
        client.Connect();
        await Assert.That(api.Requests).IsEqualTo("raise warn, raise alarm, raise alarm");
    }

    [Test]
    public async Task AnAlarmThatGotWorseDuringARefusedRaise_IsRaisedAtOnce()
    {
        var mgr = new StubAlarmManager();
        var answer = new TaskCompletionSource<ApiResult<string>>();
        var api = new FakeApi { AsyncRaiseHandler = (_, _) => answer.Task };
        await using var pub = NewPublisher(mgr, api);
        mgr.Set(Shallow(AlarmSeverity.Warn));
        mgr.Set(Shallow(AlarmSeverity.Danger));

        api.AsyncRaiseHandler = null;
        answer.SetResult(ApiResult<string>.Fail("no", 403));

        await Assert.That(api.Requests).IsEqualTo("raise warn, raise alarm");
    }

    [Test]
    public async Task AnAlarmThatEndsBeforeItsRaiseLands_IsNotRaised()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi { RaiseHandler = (_, _) => ApiResult<string>.Fail("timed out") };
        var time = TestClock.New();
        await using var pub = NewPublisher(mgr, api, time: time);
        mgr.Set(Shallow());

        mgr.Set();
        time.Advance(TimeSpan.FromHours(1));

        await Assert.That(api.Requests).IsEqualTo("raise alarm");
    }

    [Test]
    public async Task AFailedClear_IsTriedAgainUntilItIsAnswered()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi { AsyncClearHandler = _ => Task.FromResult(ApiResult.Fail("bad gateway", 502)) };
        var time = TestClock.New();
        var tracker = new PublishedAlarmTracker(time);
        await using var pub = NewPublisher(mgr, api, tracker, time: time);
        mgr.Set(Shallow());
        mgr.Set();
        // Still ours, so it does not show here as another plotter's.
        await Assert.That(tracker.IsOwnedPath(ShallowPath)).IsTrue();

        api.AsyncClearHandler = null;
        time.Advance(TimeSpan.FromSeconds(5));

        await Assert.That(api.Cleared).IsEquivalentTo(["id-1", "id-1"]);
        await Assert.That(tracker.IsOwnedPath(ShallowPath)).IsFalse();
        time.Advance(TimeSpan.FromHours(1));
        await Assert.That(api.Cleared.Count).IsEqualTo(2);
    }

    [Test]
    public async Task AClearThatKeepsFailing_HidesAnotherPlottersAlarmForAMinuteOnly()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi { AsyncClearHandler = _ => Task.FromResult(ApiResult.Fail("timed out")) };
        var time = TestClock.New();
        var tracker = new PublishedAlarmTracker(time);
        await using var pub = NewPublisher(mgr, api, tracker, time: time);
        mgr.Set(Shallow());
        mgr.Set();

        time.Advance(TimeSpan.FromSeconds(59));
        await Assert.That(tracker.IsOwnedPath(ShallowPath)).IsTrue();
        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(tracker.IsOwnedPath(ShallowPath)).IsFalse();
        // Nor does the next try take it back.
        time.Advance(TimeSpan.FromSeconds(30));
        await Assert.That(tracker.IsOwnedPath(ShallowPath)).IsFalse();

        // An alarm of our own does.
        mgr.Set(Shallow());
        await Assert.That(tracker.IsOwnedPath(ShallowPath)).IsTrue();
    }

    [Test]
    public async Task WhatFailed_WaitsForTheLink_AndGoesOnWithIt()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi { AsyncClearHandler = _ => Task.FromResult(ApiResult.Fail("timed out")) };
        var time = TestClock.New();
        var client = new FakeSignalkClient();
        client.Connect();
        await using var pub = NewPublisher(mgr, api, client: client, time: time);
        mgr.Set(Shallow());
        mgr.Set();

        client.Disconnect();
        time.Advance(TimeSpan.FromMinutes(10));
        await Assert.That(api.Cleared.Count).IsEqualTo(1);
        client.Connect();

        await Assert.That(api.Cleared.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)] // the first raise is answered at its second try
    [Arguments(true)] // or its answer is lost, and it is found on the server
    public async Task AfterASuccess_TheNextFailureIsRetriedAsSoonAsAFirstOne(bool isFound)
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        api.RaiseHandler = isFound ? api.Land : (_, _) => ApiResult<string>.Fail("busy", 500);
        var time = TestClock.New();
        var store = new ServerNotificationStore(time);
        await using var pub = NewPublisher(mgr, api, store: store, time: time);
        mgr.Set(Shallow());
        api.RaiseHandler = null;
        time.Advance(TimeSpan.FromSeconds(5));
        string id = isFound ? "landed-1" : "id-2";

        // Another plotter ends its alarm at the path, and ours with it.
        store.Apply(ShallowPath, "alarm", "Depth 1.8m", id: id);
        store.Apply(ShallowPath, "normal", "Depth 1.8m", id: id);
        api.AsyncClearHandler = _ => Task.FromResult(ApiResult.Fail("timed out"));
        time.Advance(TimeSpan.FromSeconds(5));
        await Assert.That(api.Cleared.Count).IsEqualTo(1);
        api.AsyncClearHandler = null;
        api.RaiseHandler = (_, _) => ApiResult<string>.Fail("busy", 500);
        time.Advance(TimeSpan.FromSeconds(5));
        await Assert.That(api.Cleared.Count).IsEqualTo(2);

        // Nor does the clear that failed count against the raise.
        int raised = api.Raised.Count;
        time.Advance(TimeSpan.FromSeconds(5));

        await Assert.That(api.Raised.Count).IsEqualTo(raised + 1);
    }

    [Test]
    public async Task AHangingRequest_HoldsNoRetryOfAnotherPathBack()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi { SilenceHandler = () => new TaskCompletionSource<ApiResult>().Task };
        var time = TestClock.New();
        var store = new ServerNotificationStore(time);
        // Never disposed: that would wait for the hanging request.
        _ = NewPublisher(mgr, api, store: store, time: time);
        mgr.Set(Shallow());
        store.Apply(ShallowPath, "alarm", "Depth 1.8m", id: "id-1");
        mgr.Set(Shallow(audible: false));
        // The emptied depth path is looked at before the wind's retry is due.
        store.Apply(ShallowPath, "normal", "Depth 1.8m", id: "id-1");
        time.Advance(TimeSpan.FromSeconds(1));
        api.RaiseHandler = (_, _) => ApiResult<string>.Fail("busy", 500);
        mgr.Set(Shallow(audible: false), WindShift());
        api.RaiseHandler = null;

        time.Advance(TimeSpan.FromSeconds(4));
        time.Advance(TimeSpan.FromSeconds(1));

        await Assert.That(api.Requests).IsEqualTo("raise alarm, raise warn, raise warn");
    }

    // --- A raise whose answer was lost ----------------------------------

    [Test]
    public async Task AClearThatFailsOverTheNextLink_IsMadeAgainAtOnce()
    {
        var mgr = new StubAlarmManager();
        var answer = new TaskCompletionSource<ApiResult>();
        var api = new FakeApi { AsyncClearHandler = _ => answer.Task };
        var client = new FakeSignalkClient();
        client.Connect();
        await using var pub = NewPublisher(mgr, api, client: client);
        mgr.Set(Shallow());
        mgr.Set();

        client.Disconnect();
        client.Connect();
        api.AsyncClearHandler = null;
        answer.SetResult(ApiResult.Fail("timed out"));

        await Assert.That(api.Requests).IsEqualTo("raise alarm, clear id-1, clear id-1");
    }

    [Test]
    public async Task ATimerThatComesLate_TriesAllThatIsDue()
    {
        // The page slept past the retries of both paths.
        var mgr = new StubAlarmManager();
        var api = new FakeApi { RaiseHandler = (_, _) => ApiResult<string>.Fail("busy", 500) };
        var time = TestClock.New();
        var pub = NewPublisher(mgr, api, time: time);
        mgr.Set(Shallow());
        time.Advance(TimeSpan.FromSeconds(2));
        mgr.Set(Shallow(), WindShift());

        api.RaiseHandler = null;
        time.Advance(TimeSpan.FromSeconds(30));

        await Assert.That(api.Requests).IsEqualTo("raise alarm, raise warn, raise alarm, raise warn");
        await pub.DisposeAsync();
    }

    [Test]
    public async Task ARaiseWhoseAnswerWasLost_IsFoundOnTheServer_AndNotMadeTwice()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        api.RaiseHandler = api.Land;
        // Another plotter's at the same path, and an entry that says nothing.
        api.Active["theirs"] = new(null, ShallowPath, new ServerNotificationDto(null, "alarm", "Depth 1.8m", null, null, null));
        api.Active["empty"] = new(null, null, null);
        var time = TestClock.New();
        var tracker = new PublishedAlarmTracker(time);
        var storage = new InMemoryKv();
        var store = new ServerNotificationStore(time);
        await using var pub = NewPublisher(mgr, api, tracker, store, time: time, storage: storage);
        mgr.Set(Shallow());
        store.Apply(ShallowPath, "alarm", "Depth 1.8m", id: "landed-1");

        time.Advance(TimeSpan.FromSeconds(5));
        await Assert.That(storage.Values[AlarmPublisher.StorageKey]).IsEqualTo(Record(ShallowPath, "landed-1"));
        time.Advance(TimeSpan.FromHours(1));
        await Assert.That(api.Requests).IsEqualTo("raise alarm");
        await Assert.That(tracker.IsOwnedPath(ShallowPath)).IsTrue();

        mgr.Set();
        await Assert.That(api.Requests).IsEqualTo("raise alarm, clear landed-1");
    }

    [Test]
    [Arguments(false, "raise warn, clear landed-1")]
    [Arguments(true, "raise warn, clear landed-1, raise alarm")]
    public async Task ARaiseWhoseAnswerWasLost_IsClearedOnceTheAlarmIsOverOrWorse(bool isWorse, string requests)
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        api.RaiseHandler = api.Land;
        await using var pub = NewPublisher(mgr, api);
        mgr.Set(Shallow(AlarmSeverity.Warn));

        api.RaiseHandler = null;
        mgr.Set(isWorse ? [Shallow(AlarmSeverity.Danger)] : []);

        await Assert.That(api.Requests).IsEqualTo(requests);
        await Assert.That(api.Active).IsEmpty();
    }

    [Test]
    [Arguments(false, "raise alarm, clear landed-1")]
    [Arguments(true, "raise alarm, clear landed-1, raise alarm")]
    public async Task ARaiseThatWasOutWhenThePageClosed_IsClearedWhenItOpensAgain(bool isStillOn, string requests)
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var storage = new InMemoryKv();
        api.AsyncRaiseHandler = (path, body) =>
        {
            api.Land(path, body);
            return new TaskCompletionSource<ApiResult<string>>().Task;
        };
        // Never disposed, as a page that is closed.
        _ = NewPublisher(mgr, api, storage: storage);
        mgr.Set(Shallow());
        api.AsyncRaiseHandler = null;

        var next = new StubAlarmManager();
        if (isStillOn) next.Set(Shallow());
        await using var pub = NewPublisher(next, api, storage: storage);

        await Assert.That(api.Requests).IsEqualTo(requests);
        await Assert.That(api.Active).IsEmpty();
        await Assert.That(storage.Values.Count).IsEqualTo(isStillOn ? 1 : 0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task WhileTheServersListFails_ThePathWaits(bool throws)
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi
        {
            ListHandler = () => throws
                ? throw new InvalidOperationException("boom")
                : Task.FromResult(ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>.Fail("timed out")),
        };
        api.RaiseHandler = api.Land;
        var time = TestClock.New();
        await using var pub = NewPublisher(mgr, api, time: time);
        mgr.Set(Shallow());

        time.Advance(TimeSpan.FromSeconds(5));
        await Assert.That(api.Listed).IsEqualTo(1);
        api.ListHandler = null;
        time.Advance(TimeSpan.FromSeconds(9.9));
        await Assert.That(api.Listed).IsEqualTo(1);
        time.Advance(TimeSpan.FromSeconds(0.1));
        await Assert.That(api.Listed).IsEqualTo(2);

        mgr.Set();
        await Assert.That(api.Requests).IsEqualTo("raise alarm, clear landed-1");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)] // left by the last session
    [Arguments(true, true)]
    public async Task ALostRaiseThatCannotBeLookedFor_HidesAnotherPlottersAlarmForAMinuteOnly(bool isLeft, bool isAnswerFaulty)
    {
        var mgr = new StubAlarmManager();
        var list = new TaskCompletionSource<ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>>();
        var api = new FakeApi { ListHandler = () => list.Task };
        var time = TestClock.New();
        var tracker = new PublishedAlarmTracker(time);
        var storage = new InMemoryKv();
        if (isLeft) storage.Values[AlarmPublisher.StorageKey] = JsonSerializer.Serialize(new[] { new { Path = ShallowPath, Tag = "t-1" } });
        await using var pub = NewPublisher(mgr, api, tracker, time: time, storage: storage);
        if (!isLeft)
        {
            var raise = new TaskCompletionSource<ApiResult<string>>();
            api.AsyncRaiseHandler = (_, _) => raise.Task;
            mgr.Set(Shallow());
            // Over before its answer is given up.
            mgr.Set();
            raise.SetResult(ApiResult<string>.Fail("timed out"));
        }
        await Assert.That(api.Listed).IsEqualTo(1);
        await Assert.That(tracker.IsOwnedPath(ShallowPath)).IsTrue();

        list.SetResult(isAnswerFaulty
            ? ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>.Ok(
                new Dictionary<string, ServerNotificationEnvelope> { ["no entry"] = null! })
            : ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>.Fail("timed out"));
        time.Advance(TimeSpan.FromSeconds(59));
        await Assert.That(tracker.IsOwnedPath(ShallowPath)).IsTrue();
        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(tracker.IsOwnedPath(ShallowPath)).IsFalse();
    }

    [Test]
    public async Task ASearchThatIsNeverAnswered_HidesAnotherPlottersAlarmForAMinuteOnly()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi
        {
            RaiseHandler = (_, _) => ApiResult<string>.Fail("timed out"),
            ListHandler = () => new TaskCompletionSource<ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>>().Task,
        };
        var time = TestClock.New();
        var tracker = new PublishedAlarmTracker(time);
        // Never disposed: that would wait for the hanging search.
        _ = NewPublisher(mgr, api, tracker, time: time);
        mgr.Set(Shallow());

        time.Advance(TimeSpan.FromSeconds(60));

        await Assert.That(api.Listed).IsEqualTo(1);
        await Assert.That(tracker.IsOwnedPath(ShallowPath)).IsFalse();
    }

    [Test]
    public async Task AListFromTheLinkBefore_IsAskedForAgain()
    {
        // The server may have restarted since, and lost the alarm.
        var mgr = new StubAlarmManager();
        var answer = new TaskCompletionSource<ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>>();
        var api = new FakeApi { ListHandler = () => answer.Task };
        api.RaiseHandler = api.Land;
        var time = TestClock.New();
        var client = new FakeSignalkClient();
        client.Connect();
        await using var pub = NewPublisher(mgr, api, client: client, time: time);
        mgr.Set(Shallow());
        time.Advance(TimeSpan.FromSeconds(5));
        var before = api.Active.ToDictionary();

        client.Disconnect();
        client.Connect();
        api.Active.Clear();
        api.ListHandler = null;
        api.RaiseHandler = null;
        answer.SetResult(ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>>.Ok(before));

        await Assert.That(api.Listed).IsEqualTo(2);
        await Assert.That(api.Requests).IsEqualTo("raise alarm, raise alarm");
    }

    [Test]
    public async Task ARaiseThatLandedAndWasCleared_IsMadeAgain()
    {
        // The server lists a cleared notification as normal for a while.
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        api.RaiseHandler = (path, body) => api.Land(path, body with { State = "normal" });
        var time = TestClock.New();
        await using var pub = NewPublisher(mgr, api, time: time);
        mgr.Set(Shallow());

        api.RaiseHandler = null;
        time.Advance(TimeSpan.FromSeconds(5));

        await Assert.That(api.Requests).IsEqualTo("raise alarm, raise alarm");
    }

    [Test]
    public async Task ARaiseSilencedElsewhereBeforeItIsFound_MutesTheAlarmHere()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        api.RaiseHandler = api.Land;
        var time = TestClock.New();
        var store = new ServerNotificationStore(time);
        await using var pub = NewPublisher(mgr, api, store: store, time: time);
        mgr.Set(Shallow());
        store.Apply(ShallowPath, "alarm", "Depth 1.8m", id: "landed-1", status: SilencedStatus());
        await Assert.That(mgr.Muted).IsEmpty();

        time.Advance(TimeSpan.FromSeconds(5));

        await Assert.That(mgr.Muted.Count).IsEqualTo(1);
    }

    // --- A page that was closed ----------------------------------------

    private static string Record(params string[] pathsAndIds) => JsonSerializer.Serialize(
        pathsAndIds.Chunk(2).Select(x => new { Path = x[0], Id = x[1], Tag = (string?)null }));

    [Test]
    public async Task WhatThisPlotterHasOnTheServer_IsRecorded()
    {
        var mgr = new StubAlarmManager();
        var storage = new InMemoryKv();
        await using var pub = NewPublisher(mgr, new FakeApi(), storage: storage);

        mgr.Set(Shallow(), WindShift());
        await Assert.That(storage.Values[AlarmPublisher.StorageKey]).IsEqualTo(Record(ShallowPath, "id-1", WindShiftPath, "id-2"));
        mgr.Set(WindShift());
        await Assert.That(storage.Values[AlarmPublisher.StorageKey]).IsEqualTo(Record(WindShiftPath, "id-2"));
        mgr.Set();

        await Assert.That(storage.Values).IsEmpty();
    }

    [Test]
    public async Task WhatAClosedPageLeft_IsClearedOnTheFirstLink_AndBeforeTheAlarmIsRaised()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var client = new FakeSignalkClient();
        var storage = new InMemoryKv();
        storage.Values[AlarmPublisher.StorageKey] = Record(WindShiftPath, "old-wind", ShallowPath, "old-shallow");
        mgr.Set(Shallow());
        await using var pub = NewPublisher(mgr, api, client: client, storage: storage);
        await Assert.That(api.Requests).IsEmpty();

        client.Connect();

        await Assert.That(api.Requests).IsEqualTo("clear old-wind, clear old-shallow, raise alarm");
        await Assert.That(storage.Values[AlarmPublisher.StorageKey]).IsEqualTo(Record(ShallowPath, "id-1"));
    }

    [Test]
    [Arguments("{")]
    [Arguments("null")]
    [Arguments("""[null, {"Id":"x"}, {"Path":"notifications.a","Id":"","Tag":""}, {"Path":"notifications.b"}]""")]
    public async Task AnUnreadableRecord_HoldsNoAlarmBack(string record)
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var storage = new InMemoryKv();
        storage.Values[AlarmPublisher.StorageKey] = record;
        await using var pub = NewPublisher(mgr, api, storage: storage);

        mgr.Set(Shallow());

        await Assert.That(api.Requests).IsEqualTo("raise alarm");
    }

    [Test]
    public async Task ASecondTab_LeavesTheAlarmsOfTheFirst_AndClearsThoseOfAGoneOne()
    {
        FakeTabHolds first = new(), second = new() { Other = first };
        var api = new FakeApi();
        var storage = new InMemoryKv();
        storage.Values[AlarmPublisher.StorageKey] = Record(WindShiftPath, "of-a-gone-tab");
        var client = new FakeSignalkClient();
        StubAlarmManager mgrOfFirst = new(), mgrOfSecond = new();
        // Has not reached the server yet, so what the gone tab left is its to clear.
        await using var pubOfFirst = NewPublisher(mgrOfFirst, api, client: client, storage: storage, tabs: first);
        await using var pubOfSecond = NewPublisher(mgrOfSecond, api, storage: storage, tabs: second);
        await Assert.That(api.Requests).IsEmpty();
        client.Connect();
        mgrOfFirst.Set(Shallow());
        await Assert.That(api.Requests).IsEqualTo("clear of-a-gone-tab, raise alarm");

        // Both are in the record, and neither takes out the other's.
        mgrOfSecond.Set(WindShift());
        await Assert.That(storage.Values[AlarmPublisher.StorageKey]).IsEqualTo(Record(ShallowPath, "id-1", WindShiftPath, "id-2"));
        mgrOfFirst.Set();
        await Assert.That(storage.Values[AlarmPublisher.StorageKey]).IsEqualTo(Record(WindShiftPath, "id-2"));
        mgrOfSecond.Set();
        await Assert.That(storage.Values).IsEmpty();
    }

    [Test]
    public async Task ASecondTab_LeavesARaiseOfTheFirstThatIsAnsweredWhileItAsks()
    {
        FakeTabHolds first = new(), second = new() { Other = first };
        var asked = new TaskCompletionSource();
        second.Answers = asked.Task;
        var api = new FakeApi();
        var storage = new InMemoryKv();
        var answer = new TaskCompletionSource<ApiResult<string>>();
        api.AsyncRaiseHandler = (path, body) =>
        {
            api.Land(path, body);
            return answer.Task;
        };
        var mgr = new StubAlarmManager();
        await using var pubOfFirst = NewPublisher(mgr, api, storage: storage, tabs: first);
        mgr.Set(Shallow());
        await using var pubOfSecond = NewPublisher(new StubAlarmManager(), api, storage: storage, tabs: second);

        answer.SetResult(ApiResult<string>.Ok("landed-1"));
        asked.SetResult();

        await Assert.That(api.Requests).IsEqualTo("raise alarm");
        await Assert.That(api.Active.Keys).IsEquivalentTo(["landed-1"]);
    }

    [Test, TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
    public async Task TabsThatCannotBeAskedInTime_HoldNoClearBack()
    {
        var api = new FakeApi();
        var time = TestClock.New();
        var storage = new InMemoryKv();
        storage.Values[AlarmPublisher.StorageKey] = Record(ShallowPath, "old");
        await using var pub = NewPublisher(new StubAlarmManager(), api, time: time, storage: storage,
            tabs: new FakeTabHolds { Answers = new TaskCompletionSource().Task });

        time.Advance(TimeSpan.FromSeconds(1.9));
        await Task.Yield();
        await Assert.That(api.Requests).IsEmpty();
        time.Advance(TimeSpan.FromSeconds(0.1));
        for (int i = 0; i < 100 && api.Requests.Length == 0; i++) await Task.Yield();

        await Assert.That(api.Requests).IsEqualTo("clear old");
    }

    [Test]
    public async Task TwoLostRaisesAtOnePath_AreClearedOneSessionEach()
    {
        // Two tabs that closed while their raises were out.
        var api = new FakeApi();
        foreach (string tag in new[] { "t-1", "t-2" })
        {
            api.Active[$"id-of-{tag}"] = new(null, ShallowPath, new ServerNotificationDto(null, "alarm", "Depth 1.8m",
                null, null, null, JsonSerializer.SerializeToElement(new { tag })));
        }
        var storage = new InMemoryKv();
        storage.Values[AlarmPublisher.StorageKey] =
            JsonSerializer.Serialize(new[] { new { Path = ShallowPath, Tag = "t-1" }, new { Path = ShallowPath, Tag = "t-2" } });

        await using (NewPublisher(new StubAlarmManager(), api, storage: storage))
            await Assert.That(api.Requests).IsEqualTo("clear id-of-t-1");
        await using (NewPublisher(new StubAlarmManager(), api, storage: storage))
            await Assert.That(api.Requests).IsEqualTo("clear id-of-t-1, clear id-of-t-2");

        await Assert.That(storage.Values).IsEmpty();
    }

    /// <summary>A storage that another tab writes to between a read and the
    /// write that follows it.</summary>
    private sealed class ContendedKv : InMemoryKv, IKeyValueStore
    {
        /// <summary>What the other tab writes before the next write here.</summary>
        public string? Meanwhile { get; set; }

        Task<bool> IKeyValueStore.ReplaceIfEqualsAsync(string key, string? expected, string? value, CancellationToken ct)
        {
            if (Meanwhile is { } other) Values[key] = other;
            Meanwhile = null;
            bool isSame = Values.GetValueOrDefault(key) == expected;
            if (isSame)
            {
                if (value is null) Values.Remove(key);
                else Values[key] = value;
            }
            return Task.FromResult(isSame);
        }
    }

    [Test]
    public async Task WhatAnotherTabRecordsMeanwhile_IsKept()
    {
        var mgr = new StubAlarmManager();
        var storage = new ContendedKv { Meanwhile = Record(WindShiftPath, "theirs") };
        await using var pub = NewPublisher(mgr, new FakeApi(), storage: storage);

        mgr.Set(Shallow());

        await Assert.That(storage.Values[AlarmPublisher.StorageKey])
            .IsEqualTo(Record(WindShiftPath, "theirs", ShallowPath, "id-1"));
    }

    [Test]
    public async Task AnAlarmThatEndsWhileAnotherTabWrites_LeavesTheRecord()
    {
        var mgr = new StubAlarmManager();
        var storage = new ContendedKv();
        await using var pub = NewPublisher(mgr, new FakeApi(), storage: storage);
        mgr.Set(Shallow());

        storage.Meanwhile = Record(ShallowPath, "id-1", WindShiftPath, "theirs");
        mgr.Set();

        await Assert.That(storage.Values[AlarmPublisher.StorageKey]).IsEqualTo(Record(WindShiftPath, "theirs"));
    }

    [Test]
    public async Task WhatAnotherTabTookOver_StaysInTheRecord()
    {
        // This tab slept, and another one has taken its alarm to clear.
        var mgr = new StubAlarmManager();
        var storage = new InMemoryKv();
        await using var pub = NewPublisher(mgr, new FakeApi(), storage: storage);
        mgr.Set(Shallow());
        mgr.Set();

        storage.Values[AlarmPublisher.StorageKey] = Record(ShallowPath, "id-1");
        mgr.Set(WindShift());

        await Assert.That(storage.Values[AlarmPublisher.StorageKey])
            .IsEqualTo(Record(ShallowPath, "id-1", WindShiftPath, "id-2"));
    }

    /// <summary>A storage that answers its reads when told to.</summary>
    private sealed class SlowKv : InMemoryKv
    {
        public bool IsSlow { get; set; }
        public List<TaskCompletionSource<string?>> Reads { get; } = [];

        public override Task<string?> GetAsync(string key, CancellationToken ct = default)
        {
            if (!IsSlow) return base.GetAsync(key, ct);
            var read = new TaskCompletionSource<string?>();
            Reads.Add(read);
            return read.Task;
        }
    }

    [Test]
    public async Task ASlowStorage_GetsOneWriteAtATime_AndEndsWithTheNewestState()
    {
        var mgr = new StubAlarmManager();
        var storage = new SlowKv();
        await using var pub = NewPublisher(mgr, new FakeApi(), storage: storage);
        storage.IsSlow = true;

        mgr.Set(Shallow());
        mgr.Set(Shallow(), WindShift());
        await Assert.That(storage.Reads.Count).IsEqualTo(1);
        storage.IsSlow = false;
        storage.Reads[0].SetResult(null);

        await Assert.That(storage.Values[AlarmPublisher.StorageKey])
            .IsEqualTo(Record(ShallowPath, "id-1", WindShiftPath, "id-2"));
    }

    /// <summary>A storage whose reads never end.</summary>
    private sealed class StuckKv : InMemoryKv
    {
        public override Task<string?> GetAsync(string key, CancellationToken ct = default) =>
            new TaskCompletionSource<string?>().Task;
    }

    [Test, TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
    public async Task AStorageThatDoesNotAnswer_HoldsNoAlarmBackForLong()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var time = TestClock.New();
        await using var pub = NewPublisher(mgr, api, storage: new StuckKv(), time: time);
        mgr.Set(Shallow());
        await Assert.That(api.Requests).IsEmpty();

        time.Advance(TimeSpan.FromSeconds(2));
        for (int i = 0; i < 100 && api.Requests.Length == 0; i++) await Task.Yield();

        await Assert.That(api.Requests).IsEqualTo("raise alarm");
    }

    [Test, TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
    public async Task AStorageThatAnswersAfterThePageWasLeft_RaisesNothing()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var time = TestClock.New();
        var pub = NewPublisher(mgr, api, storage: new StuckKv(), time: time);
        mgr.Set(Shallow());
        await pub.DisposeAsync();

        time.Advance(TimeSpan.FromSeconds(2));
        for (int i = 0; i < 100; i++) await Task.Yield();

        await Assert.That(api.Requests).IsEmpty();
    }

    [Test]
    public async Task AFullStorage_DoesNotKeepAnAlarmFromTheServer()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        await using var pub = NewPublisher(mgr, api, storage: new FullKv());

        mgr.Set(Shallow());
        mgr.Set();

        await Assert.That(api.Requests).IsEqualTo("raise alarm, clear id-1");
    }

    [Test]
    public async Task Dispose_DoesNotWaitForAStuckServer_AndLeavesTheClearToTheNextSession()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi { AsyncClearHandler = _ => new TaskCompletionSource<ApiResult>().Task };
        var time = TestClock.New();
        var storage = new InMemoryKv();
        var pub = NewPublisher(mgr, api, time: time, storage: storage);
        mgr.Set(Shallow());

        var disposed = pub.DisposeAsync().AsTask();
        await Assert.That(disposed.IsCompleted).IsFalse();
        time.Advance(AlarmPublisher.DisposeBudget);
        await disposed.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(storage.Values[AlarmPublisher.StorageKey]).IsEqualTo(Record(ShallowPath, "id-1"));
    }

    [Test]
    public async Task Dispose_DoesNotWaitForTheRetryOfAClear()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi { AsyncClearHandler = _ => Task.FromResult(ApiResult.Fail("timed out")) };
        var pub = NewPublisher(mgr, api);
        mgr.Set(Shallow());
        mgr.Set();
        api.AsyncClearHandler = null;

        await pub.DisposeAsync();

        await Assert.That(api.Requests).IsEqualTo("raise alarm, clear id-1, clear id-1");
    }

    [Test]
    public async Task CpaPerTarget_RaisesOneNotificationPerVessel()
    {
        // Three vessels triggering CPA simultaneously - three
        // distinct paths, three raises. Independent ack semantics:
        // dismissing target A on plotter B doesn't silence B's
        // banner for target B (each path has its own server id).
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var tracker = new PublishedAlarmTracker(TestClock.New());
        await using var pub = NewPublisher(mgr, api, tracker);

        mgr.Set(
            new AlarmInfo(AlarmRuleId.Cpa, "CPA", "Aurora", AlarmSeverity.Danger,
                TargetKey: "vessels.urn:mrn:imo:mmsi:111"),
            new AlarmInfo(AlarmRuleId.Cpa, "CPA", "Beluga", AlarmSeverity.Danger,
                TargetKey: "vessels.urn:mrn:imo:mmsi:222"),
            new AlarmInfo(AlarmRuleId.Cpa, "CPA", "Calypso", AlarmSeverity.Warn,
                TargetKey: "vessels.urn:mrn:imo:mmsi:333"));

        await Assert.That(api.Raised.Count).IsEqualTo(3);
        await Assert.That(api.Raised.Select(r => r.Path)).IsEquivalentTo([
            "notifications.security.collision.urn_mrn_imo_mmsi_111",
            "notifications.security.collision.urn_mrn_imo_mmsi_222",
            "notifications.security.collision.urn_mrn_imo_mmsi_333",
        ]);
        // Severity reflected per-payload.
        var aurora = api.Raised.Single(r => r.Path.EndsWith("111"));
        var calypso = api.Raised.Single(r => r.Path.EndsWith("333"));
        await Assert.That(aurora.Body.State).IsEqualTo("alarm");
        await Assert.That(calypso.Body.State).IsEqualTo("warn");
    }

    [Test]
    public async Task DispatchedClearOnDispose_FiresClearForEachRaised()
    {
        // The server keeps an alarm until somebody clears it.
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var tracker = new PublishedAlarmTracker(TestClock.New());
        var pub = NewPublisher(mgr, api, tracker);
        mgr.Set(
            new AlarmInfo(AlarmRuleId.Shallow, "SHALLOW", "x", AlarmSeverity.Danger),
            new AlarmInfo(AlarmRuleId.WindShift, "WIND SHIFT", "y", AlarmSeverity.Warn));
        await Assert.That(api.Raised.Count).IsEqualTo(2);

        await pub.DisposeAsync();

        await Assert.That(api.Cleared.Count).IsEqualTo(2);
        await Assert.That(api.Raised.Any(r => tracker.IsOwnedPath(r.Path))).IsFalse();
    }

    [Test]
    public async Task DisposedPublisher_IgnoresFurtherChanges()
    {
        // OnAlarmsChanged firing after DisposeAsync (e.g. one last
        // tick during teardown) raises nothing.
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var tracker = new PublishedAlarmTracker(TestClock.New());
        var pub = NewPublisher(mgr, api, tracker);
        await pub.DisposeAsync();

        // Should be a no-op; the publisher unsubscribed in DisposeAsync,
        // but defensive guard inside Reconcile covers the
        // race where an event fires between the unsubscribe and the
        // subscriber-list update.
        mgr.Set(new AlarmInfo(AlarmRuleId.Shallow, "SHALLOW", "x", AlarmSeverity.Danger));

        await Assert.That(api.Raised.Count).IsEqualTo(0);
    }

    [Test]
    public async Task PartialClear_OnlyRemovesNoLongerActiveAlarms()
    {
        // Two alarms active; one clears. The remaining one stays
        // raised. The diff logic must NOT clear the survivor on a
        // change that only added/removed others.
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var tracker = new PublishedAlarmTracker(TestClock.New());
        await using var pub = NewPublisher(mgr, api, tracker);

        var shallow = new AlarmInfo(AlarmRuleId.Shallow, "SHALLOW", "x", AlarmSeverity.Danger);
        var wind = new AlarmInfo(AlarmRuleId.WindShift, "WIND SHIFT", "y", AlarmSeverity.Warn);
        mgr.Set(shallow, wind);
        await Assert.That(api.Raised.Count).IsEqualTo(2);
        await Assert.That(api.Cleared.Count).IsEqualTo(0);

        mgr.Set(wind);    // shallow gone, wind stays

        await Assert.That(api.Cleared).IsEquivalentTo(["id-1"]);
        // Wind shift's path is still tracked.
        await Assert.That(tracker.IsOwnedPath("notifications.environment.wind.shift")).IsTrue();
        // Shallow's path was released.
        await Assert.That(tracker.IsOwnedPath("notifications.environment.depth.belowSurface")).IsFalse();
    }

    [Test]
    public async Task LateClearRace_ClearsAfterRaiseResolves()
    {
        // The alarm ends while its raise is in flight: it is cleared as
        // soon as its id is known.
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var tracker = new PublishedAlarmTracker(TestClock.New());
        var raiseTcs = new TaskCompletionSource<ApiResult<string>>();
        api.AsyncRaiseHandler = (_, _) => raiseTcs.Task;
        await using var pub = NewPublisher(mgr, api, tracker);

        mgr.Set(new AlarmInfo(AlarmRuleId.Shallow, "SHALLOW", "x", AlarmSeverity.Danger));
        mgr.Set();
        raiseTcs.SetResult(ApiResult<string>.Ok("late-id"));

        await Assert.That(api.Cleared).Contains("late-id");
    }

    [Test]
    public async Task SeverityEscalation_ClearsTheOldIdBeforeTheNewRaise()
    {
        // A cleared id states normal at the path: after the raise it would
        // take the alarm off every other plotter just when it got worse.
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        await using var pub = NewPublisher(mgr, api);
        mgr.Set(Shallow(AlarmSeverity.Warn));
        var cleared = new TaskCompletionSource<ApiResult>();
        api.AsyncClearHandler = _ => cleared.Task;

        mgr.Set(Shallow(AlarmSeverity.Danger));
        await Assert.That(api.Requests).IsEqualTo("raise warn, clear id-1");
        cleared.SetResult(ApiResult.Ok);

        await Assert.That(api.Requests).IsEqualTo("raise warn, clear id-1, raise alarm");
        await Assert.That(api.Raised[1].Body.Method).Contains("sound");
        api.AsyncClearHandler = null;
        mgr.Set();
        await Assert.That(api.Cleared).IsEquivalentTo(["id-1", "id-2"]);
    }

    [Test]
    public async Task AClearWithoutAnAnswer_HoldsTheRaiseBack()
    {
        // The clear may still land, after the raise.
        var mgr = new StubAlarmManager();
        var api = new FakeApi { AsyncClearHandler = _ => Task.FromResult(ApiResult.Fail("timed out")) };
        var time = TestClock.New();
        await using var pub = NewPublisher(mgr, api, time: time);
        mgr.Set(Shallow(AlarmSeverity.Warn));

        mgr.Set(Shallow(AlarmSeverity.Danger));
        await Assert.That(api.Requests).IsEqualTo("raise warn, clear id-1");
        api.AsyncClearHandler = null;
        time.Advance(TimeSpan.FromSeconds(5));

        await Assert.That(api.Requests).IsEqualTo("raise warn, clear id-1, clear id-1, raise alarm");
    }

    [Test]
    [Arguments(400)] // the server does not know the id: it restarted
    [Arguments(403)]
    [Arguments(501)]
    public async Task AClearThatIsRefused_LetsTheRaiseGo(int status)
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi { AsyncClearHandler = _ => Task.FromResult(ApiResult.Fail("no", status)) };
        await using var pub = NewPublisher(mgr, api);
        mgr.Set(Shallow(AlarmSeverity.Warn));

        mgr.Set(Shallow(AlarmSeverity.Danger));

        await Assert.That(api.Requests).IsEqualTo("raise warn, clear id-1, raise alarm");
    }

    [Test]
    [Arguments(401)]
    [Arguments(403)]
    [Arguments(500)]
    public async Task ARefusedClear_IsMadeAgainOverTheNextLink(int status)
    {
        // A new login brings a new link.
        var mgr = new StubAlarmManager();
        var api = new FakeApi { AsyncClearHandler = _ => Task.FromResult(ApiResult.Fail("no", status)) };
        var client = new FakeSignalkClient();
        client.Connect();
        var storage = new InMemoryKv();
        await using var pub = NewPublisher(mgr, api, client: client, storage: storage);
        mgr.Set(Shallow());
        mgr.Set();
        await Assert.That(api.Requests).IsEqualTo("raise alarm, clear id-1");

        client.Disconnect();
        client.Connect();
        await Assert.That(api.Requests).IsEqualTo("raise alarm, clear id-1, clear id-1");
        await Assert.That(storage.Values[AlarmPublisher.StorageKey]).IsEqualTo(Record(ShallowPath, "id-1"));
        client.Disconnect();
        api.AsyncClearHandler = null;
        client.Connect();
        client.Disconnect();
        client.Connect();

        await Assert.That(api.Cleared.Count).IsEqualTo(3);
        await Assert.That(storage.Values).IsEmpty();
    }

    [Test]
    public async Task ARefusedClear_IsMadeAgainByTheNextSession()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi { AsyncClearHandler = _ => Task.FromResult(ApiResult.Fail("no", 403)) };
        var storage = new InMemoryKv();
        // Never disposed, as a page that is closed.
        _ = NewPublisher(mgr, api, storage: storage);
        mgr.Set(Shallow());
        mgr.Set();

        api.AsyncClearHandler = null;
        await using var pub = NewPublisher(new StubAlarmManager(), api, storage: storage);

        await Assert.That(api.Requests).IsEqualTo("raise alarm, clear id-1, clear id-1");
        await Assert.That(storage.Values).IsEmpty();
    }

    [Test]
    [Arguments(400)]
    [Arguments(404)]
    [Arguments(501)]
    public async Task AClearOfAnAlarmTheServerDoesNotHave_IsNotMadeAgain(int status)
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi { AsyncClearHandler = _ => Task.FromResult(ApiResult.Fail("no", status)) };
        var client = new FakeSignalkClient();
        client.Connect();
        var storage = new InMemoryKv();
        await using var pub = NewPublisher(mgr, api, client: client, storage: storage);
        mgr.Set(Shallow());
        mgr.Set();

        client.Disconnect();
        client.Connect();

        await Assert.That(api.Requests).IsEqualTo("raise alarm, clear id-1");
        await Assert.That(storage.Values).IsEmpty();
    }

    [Test]
    public async Task AnAlarmWhoseClearIsRefused_ShowsHereAfterAMinute()
    {
        // It stands on the server, and with it on every other plotter.
        var mgr = new StubAlarmManager();
        var api = new FakeApi { AsyncClearHandler = _ => Task.FromResult(ApiResult.Fail("no", 403)) };
        var time = TestClock.New();
        var tracker = new PublishedAlarmTracker(time);
        await using var pub = NewPublisher(mgr, api, tracker, time: time);
        mgr.Set(Shallow());
        mgr.Set();

        time.Advance(TimeSpan.FromSeconds(59));
        await Assert.That(tracker.IsOwnedPath(ShallowPath)).IsTrue();
        time.Advance(TimeSpan.FromSeconds(1));

        await Assert.That(tracker.IsOwnedPath(ShallowPath)).IsFalse();
        await Assert.That(api.Cleared.Count).IsEqualTo(1);
    }

    [Test]
    public async Task AClearRefusedOverTheLinkBefore_IsMadeAgainAtOnce()
    {
        // The new link may be that of a new login.
        var mgr = new StubAlarmManager();
        var answer = new TaskCompletionSource<ApiResult>();
        var api = new FakeApi { AsyncClearHandler = _ => answer.Task };
        var client = new FakeSignalkClient();
        client.Connect();
        await using var pub = NewPublisher(mgr, api, client: client);
        mgr.Set(Shallow());
        mgr.Set();

        client.Disconnect();
        client.Connect();
        api.AsyncClearHandler = null;
        answer.SetResult(ApiResult.Fail("no", 403));

        await Assert.That(api.Requests).IsEqualTo("raise alarm, clear id-1, clear id-1");
    }

    [Test]
    public async Task AClearThatFailsOnTheServer_IsTriedAgainOnceNoAlarmWaits_AndHoldsNoOtherBack()
    {
        var mgr = new StubAlarmManager();
        bool isBroken = true;
        var api = new FakeApi
        {
            AsyncClearHandler = id => Task.FromResult(isBroken && id == "id-1" ? ApiResult.Fail("boom", 500) : ApiResult.Ok),
        };
        var time = TestClock.New();
        await using var pub = NewPublisher(mgr, api, time: time);
        mgr.Set(Shallow(AlarmSeverity.Warn));
        mgr.Set(Shallow(AlarmSeverity.Danger));
        time.Advance(TimeSpan.FromHours(1));
        await Assert.That(api.Requests).IsEqualTo("raise warn, clear id-1, raise alarm");

        mgr.Set();
        time.Advance(TimeSpan.FromSeconds(5));
        await Assert.That(api.Cleared).Contains("id-2");
        isBroken = false;
        time.Advance(TimeSpan.FromMinutes(1));
        int cleared = api.Cleared.Count;
        time.Advance(TimeSpan.FromHours(1));

        await Assert.That(api.Cleared[^1]).IsEqualTo("id-1");
        await Assert.That(api.Cleared.Count).IsEqualTo(cleared);
    }

    [Test]
    public async Task TwoAlarmsAtOnePath_TheHigherRankedIsPublished()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        await using var pub = NewPublisher(mgr, api);

        mgr.Set(Shallow(AlarmSeverity.Danger), Shallow(AlarmSeverity.Warn) with { TargetKey = "other" });

        await Assert.That(api.Requests).IsEqualTo("raise alarm");
    }

    [Test]
    public async Task SameSeverity_MessageChange_DoesNotRepublish()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        await using var pub = NewPublisher(mgr, api);

        var a = new AlarmInfo(AlarmRuleId.Shallow, "SHALLOW", "Depth 1.8m", AlarmSeverity.Danger);
        mgr.Set(a);
        mgr.Set(a with { Message = "Depth 1.7m" });

        await Assert.That(api.Raised.Count).IsEqualTo(1);
    }

    [Test]
    public async Task RaiseInFlight_ClearThenReRaise_LeavesNoOrphanedId()
    {
        // Raise in flight, alarm clears, alarm re-raises, then the first
        // raise resolves. Every id the server handed out must end up
        // cleared once the alarm finally goes away.
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var pending = new Queue<TaskCompletionSource<ApiResult<string>>>();
        api.AsyncRaiseHandler = (_, _) =>
        {
            var tcs = new TaskCompletionSource<ApiResult<string>>();
            pending.Enqueue(tcs);
            return tcs.Task;
        };
        var tracker = new PublishedAlarmTracker(TestClock.New());
        await using var pub = NewPublisher(mgr, api, tracker);
        var a = new AlarmInfo(AlarmRuleId.Shallow, "SHALLOW", "x", AlarmSeverity.Danger);

        mgr.Set(a);
        mgr.Set();
        mgr.Set(a);
        int n = 0;
        var issued = new List<string>();
        while (pending.Count > 0)
        {
            var id = $"id-{++n}";
            issued.Add(id);
            pending.Dequeue().SetResult(ApiResult<string>.Ok(id));
        }
        mgr.Set();

        await Assert.That(api.Cleared).IsEquivalentTo(issued);
        await Assert.That(tracker.IsOwnedPath("notifications.environment.depth.belowSurface")).IsFalse();
    }

    [Test]
    public async Task ClearInFlight_ReRaiseWaitsForClearToComplete()
    {
        // A DELETE still in flight could land after a fresh POST for the
        // same path and wipe it on the server. Operations on one alarm
        // key are serialised: the re-raise goes out after the clear.
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var clearTcs = new TaskCompletionSource<ApiResult>();
        await using var pub = NewPublisher(mgr, api);
        var a = new AlarmInfo(AlarmRuleId.Shallow, "SHALLOW", "x", AlarmSeverity.Danger);

        mgr.Set(a);
        api.AsyncClearHandler = _ => clearTcs.Task;
        mgr.Set();
        mgr.Set(a);
        await Assert.That(api.Raised.Count).IsEqualTo(1);

        clearTcs.SetResult(ApiResult.Ok);

        await Assert.That(api.Raised.Count).IsEqualTo(2);
    }

    // --- A call that throws what no one expects ------------------------

    [Test]
    public async Task ARaiseThatThrows_IsTriedAgain()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi { RaiseHandler = (_, _) => throw new InvalidOperationException("boom") };
        var time = TestClock.New();
        await using var pub = NewPublisher(mgr, api, time: time);
        mgr.Set(Shallow());

        api.RaiseHandler = null;
        time.Advance(TimeSpan.FromSeconds(5));

        await Assert.That(api.Raised.Count).IsEqualTo(2);
    }

    [Test]
    public async Task AClearThatThrows_LeavesTheAlarmFreeToBeRaisedAgain()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi { AsyncClearHandler = _ => throw new InvalidOperationException("boom") };
        await using var pub = NewPublisher(mgr, api);
        mgr.Set(Shallow());
        mgr.Set();

        api.AsyncClearHandler = null;
        mgr.Set(Shallow());

        await Assert.That(api.Raised.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ASilenceThatThrows_LeavesTheAlarmFreeToBeCleared()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi { SilenceHandler = () => throw new InvalidOperationException("boom") };
        await using var pub = NewPublisher(mgr, api);
        mgr.Set(Shallow());
        mgr.Set(Shallow(audible: false));

        mgr.Set();

        await Assert.That(api.Cleared).IsEquivalentTo(["id-1"]);
    }

    [Test]
    [Arguments(false, "raise alarm, raise warn, clear landed-1")]
    [Arguments(true, "raise alarm, raise warn, clear landed-1, raise warn")]
    public async Task AFaultWhileAPathIsWorkedOn_IsLogged_AndThePathGoesOn(bool isWorse, string requests)
    {
        // The lost raise is found silenced, and the mute here fails.
        var mgr = new StubAlarmManager { MuteFault = new InvalidOperationException("boom") };
        var api = new FakeApi();
        api.RaiseHandler = api.Land;
        var time = TestClock.New();
        var store = new ServerNotificationStore(time);
        var logged = new List<string>();
        var page = new ScriptedJs((_, args) => { logged.Add(args[0]!.ToString()!); return null; });
        await using var pub = NewPublisher(mgr, api, store: store, time: time, relay: new ClientErrorRelay(page.Runtime));
        mgr.Set(Shallow());
        store.Apply(ShallowPath, "alarm", "Depth 1.8m", id: "landed-1", status: SilencedStatus());
        time.Advance(TimeSpan.FromSeconds(5));
        await Assert.That(logged.Count(l => l.Contains(ShallowPath) && l.Contains("boom"))).IsEqualTo(1);

        // Another path is not held up by it.
        api.RaiseHandler = null;
        mgr.Set(Shallow(), WindShift());
        await Assert.That(api.Requests).IsEqualTo("raise alarm, raise warn");

        // Nor is this one, when its time has come and there is nothing to do.
        time.Advance(TimeSpan.FromHours(1));
        mgr.Set(isWorse ? [Shallow(AlarmSeverity.Warn), WindShift()] : [WindShift()]);
        await Assert.That(api.Requests).IsEqualTo(requests);
    }

    // --- Mute sync -----------------------------------------------------
    // Muting a locally raised alarm silences our own server notification
    // so the other plotters' speakers stop too.

    private static AlarmInfo Shallow(AlarmSeverity sev = AlarmSeverity.Danger, bool audible = true) =>
        new(AlarmRuleId.Shallow, "SHALLOW", "Depth 1.8m", sev, Audible: audible);

    [Test]
    public async Task MutedLocalAlarm_SilencesOwnNotificationOnce()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        await using var pub = NewPublisher(mgr, api);

        mgr.Set(Shallow());
        await Assert.That(api.Silenced).IsEmpty();

        mgr.Set(Shallow(audible: false));
        await Assert.That(api.Silenced).IsEquivalentTo(new[] { "id-1" });

        // Later ticks (message updates) don't repeat the silence, and
        // the mute is not a reason to raise again.
        mgr.Set(Shallow(audible: false) with { Message = "Depth 1.7m" });
        await Assert.That(api.Silenced.Count).IsEqualTo(1);
        await Assert.That(api.Raised.Count).IsEqualTo(1);
    }

    [Test]
    public async Task MutedLocalAlarm_RejectedSilence_NotRetried()
    {
        // A read-only login gets 403 on every write; retrying on each
        // CPA tick would hammer the server for nothing.
        var mgr = new StubAlarmManager();
        var api = new FakeApi { SilenceHandler = () => Task.FromResult(ApiResult.Fail("Unauthorized", 403)) };
        await using var pub = NewPublisher(mgr, api);

        mgr.Set(Shallow());
        mgr.Set(Shallow(audible: false));
        mgr.Set(Shallow(audible: false) with { Message = "Depth 1.7m" });

        await Assert.That(api.Silenced.Count).IsEqualTo(1);
    }

    [Test]
    public async Task MutedThenEscalated_ReRaisesUnsilenced_AndSilencesNewIdIfMutedAgain()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        await using var pub = NewPublisher(mgr, api);

        mgr.Set(Shallow(AlarmSeverity.Warn));
        mgr.Set(Shallow(AlarmSeverity.Warn, audible: false));
        await Assert.That(api.Silenced).IsEquivalentTo(new[] { "id-1" });

        // Escalation lifts the mute: a fresh raise, which the server
        // mints as a new, sounding notification.
        mgr.Set(Shallow(AlarmSeverity.Danger));
        await Assert.That(api.Raised.Count).IsEqualTo(2);
        await Assert.That(api.Silenced.Count).IsEqualTo(1);

        mgr.Set(Shallow(AlarmSeverity.Danger, audible: false));
        await Assert.That(api.Silenced).IsEquivalentTo(new[] { "id-1", "id-2" });
    }

    [Test]
    public async Task MutedBeforeRaiseCompletes_SilencesOnceIdKnown()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var gate = new TaskCompletionSource<ApiResult<string>>();
        api.AsyncRaiseHandler = (_, _) => gate.Task;
        await using var pub = NewPublisher(mgr, api);

        mgr.Set(Shallow());
        mgr.Set(Shallow(audible: false));
        await Assert.That(api.Silenced).IsEmpty();

        gate.SetResult(ApiResult<string>.Ok("id-late"));
        await Assert.That(api.Silenced).IsEquivalentTo(new[] { "id-late" });
    }

    // --- The path emptied while an alarm of ours stands there ----------

    [Test]
    public async Task ThePathClearedByAnotherPlotter_IsRaisedAgainOnce()
    {
        // Both plotters have a SHALLOW. The other one's ends, and with it the
        // alarm on every plotter that had heard of ours before it.
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var time = TestClock.New();
        var store = new ServerNotificationStore(time);
        await using var pub = NewPublisher(mgr, api, store: store, time: time);
        mgr.Set(Shallow());
        store.Apply(ShallowPath, "alarm", "Depth 1.8m", id: "id-1");
        store.Apply(ShallowPath, "alarm", "Depth 1.8m", id: "theirs");

        store.Apply(ShallowPath, "normal", "Depth 1.8m", id: "theirs");
        time.Advance(TimeSpan.FromSeconds(4.9));
        await Assert.That(api.Requests).IsEqualTo("raise alarm");
        time.Advance(TimeSpan.FromSeconds(0.1));
        await Assert.That(api.Requests).IsEqualTo("raise alarm, clear id-1, raise alarm");

        time.Advance(TimeSpan.FromHours(1));
        await Assert.That(api.Raised.Count).IsEqualTo(2);
    }

    [Test]
    public async Task TheOwnEscalation_EmptiesThePathOnlyForAMoment()
    {
        // The echoes come after the answers.
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var time = TestClock.New();
        var store = new ServerNotificationStore(time);
        await using var pub = NewPublisher(mgr, api, store: store, time: time);
        mgr.Set(Shallow(AlarmSeverity.Warn));
        store.Apply(ShallowPath, "warn", "Depth 1.8m", id: "id-1");
        mgr.Set(Shallow(AlarmSeverity.Danger));

        store.Apply(ShallowPath, "normal", "Depth 1.8m", id: "id-1");
        store.Apply(ShallowPath, "alarm", "Depth 1.8m", id: "id-2");
        time.Advance(TimeSpan.FromHours(1));

        await Assert.That(api.Requests).IsEqualTo("raise warn, clear id-1, raise alarm");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AnEmptiedPath_WhoseAlarmEndsOrWhoseLinkDrops_IsNotCheckedAnyMore(bool hasEnded)
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var time = TestClock.New();
        var store = new ServerNotificationStore(time);
        var client = new FakeSignalkClient();
        client.Connect();
        await using var pub = NewPublisher(mgr, api, store: store, client: client, time: time);
        mgr.Set(Shallow());
        store.Apply(ShallowPath, "alarm", "Depth 1.8m", id: "id-1");
        store.Apply(ShallowPath, "normal", "Depth 1.8m", id: "id-1");

        if (hasEnded) mgr.Set();
        else client.Disconnect();
        time.Advance(TimeSpan.FromHours(1));

        await Assert.That(api.Requests).IsEqualTo(hasEnded ? "raise alarm, clear id-1" : "raise alarm");
    }

    // --- Silence from another plotter ---------------------------------

    private static NotificationStatus SilencedStatus() =>
        new(Silenced: true, Acknowledged: false, CanSilence: true, CanAcknowledge: true);

    [Test]
    public async Task OwnNotificationSilencedElsewhere_MutesLocalAlarm()
    {
        // Plotter B muted the SHALLOW alarm this plotter raised: the
        // server echo arrives with status.silenced on our id.
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        var store = new ServerNotificationStore(TestClock.New());
        await using var pub = NewPublisher(mgr, api, store: store);

        mgr.Set(Shallow());
        store.Apply("notifications.environment.depth.belowSurface", "alarm", "Depth 1.8m",
            id: "id-1", status: SilencedStatus(), methodIncludesSound: false);

        await Assert.That(mgr.Muted.Count).IsEqualTo(1);
        await Assert.That(mgr.Muted[0].RuleId).IsEqualTo(AlarmRuleId.Shallow);

        // The manager now reports it muted; the server already holds the
        // silence, so the publisher must not send it again.
        mgr.Set(Shallow(audible: false));
        await Assert.That(api.Silenced).IsEmpty();
    }

    [Test]
    // A stale silenced one (an id from before an escalation, or another
    // plotter's alarm on the same path) must not mute the alarm owned now.
    [Arguments("someone-else", true)]
    [Arguments("id-1", false)] // the echo of the own alarm
    public async Task ANotification_ThatDoesNotSilenceTheOwnAlarm_IsIgnored(string id, bool silenced)
    {
        var mgr = new StubAlarmManager();
        var store = new ServerNotificationStore(TestClock.New());
        await using var pub = NewPublisher(mgr, new FakeApi(), store: store);
        mgr.Set(Shallow());

        store.Apply("notifications.environment.depth.belowSurface", "alarm", "Depth 1.8m",
            id: id, status: SilencedStatus() with { Silenced = silenced });

        await Assert.That(mgr.Muted).IsEmpty();
    }

    [Test]
    public async Task TheEchoOfTheOwnSilence_MutesNothing()
    {
        var mgr = new StubAlarmManager();
        var store = new ServerNotificationStore(TestClock.New());
        await using var pub = NewPublisher(mgr, new FakeApi(), store: store);
        mgr.Set(Shallow());
        mgr.Set(Shallow(audible: false));

        store.Apply(ShallowPath, "alarm", "Depth 1.8m", id: "id-1", status: SilencedStatus());

        await Assert.That(mgr.Muted).IsEmpty();
    }

    [Test]
    public async Task AnAlarmThatEndedWhileItsSilenceIsOut_IsNotMutedByTheEcho_AndIsCleared()
    {
        var mgr = new StubAlarmManager();
        var store = new ServerNotificationStore(TestClock.New());
        var answer = new TaskCompletionSource<ApiResult>();
        var api = new FakeApi { SilenceHandler = () => answer.Task };
        await using var pub = NewPublisher(mgr, api, store: store);
        mgr.Set(Shallow());
        mgr.Set(Shallow(audible: false));
        mgr.Set();

        store.Apply(ShallowPath, "alarm", "Depth 1.8m", id: "id-1", status: SilencedStatus());
        answer.SetResult(ApiResult.Ok);

        await Assert.That(mgr.Muted).IsEmpty();
        await Assert.That(api.Cleared).IsEquivalentTo(["id-1"]);
    }

    [Test]
    public async Task ASilenceOfTheWarning_DoesNotMuteTheDangerItHasBecome()
    {
        var mgr = new StubAlarmManager();
        var store = new ServerNotificationStore(TestClock.New());
        var answer = new TaskCompletionSource<ApiResult>();
        var api = new FakeApi { SilenceHandler = () => answer.Task };
        await using var pub = NewPublisher(mgr, api, store: store);
        mgr.Set(Shallow(AlarmSeverity.Warn));
        mgr.Set(Shallow(AlarmSeverity.Warn, audible: false));
        mgr.Set(Shallow(AlarmSeverity.Danger));

        store.Apply(ShallowPath, "warn", "Depth 1.8m", id: "id-1", status: SilencedStatus());
        await Assert.That(mgr.Muted).IsEmpty();
        answer.SetResult(ApiResult.Ok);

        await Assert.That(api.Requests).IsEqualTo("raise warn, clear id-1, raise alarm");
    }

    [Test]
    public async Task ALostWarningFoundSilenced_DoesNotMuteTheDangerItHasBecome()
    {
        var mgr = new StubAlarmManager();
        var api = new FakeApi();
        api.RaiseHandler = api.Land;
        var store = new ServerNotificationStore(TestClock.New());
        await using var pub = NewPublisher(mgr, api, store: store);
        mgr.Set(Shallow(AlarmSeverity.Warn));
        store.Apply(ShallowPath, "warn", "Depth 1.8m", id: "landed-1", status: SilencedStatus());
        api.RaiseHandler = null;

        mgr.Set(Shallow(AlarmSeverity.Danger));

        await Assert.That(mgr.Muted).IsEmpty();
        await Assert.That(api.Requests).IsEqualTo("raise warn, clear landed-1, raise alarm");
    }

    [Test]
    public async Task Dispose_StopsWatchingStore()
    {
        var mgr = new StubAlarmManager();
        var store = new ServerNotificationStore(TestClock.New());
        var pub = NewPublisher(mgr, new FakeApi(), store: store);
        mgr.Set(Shallow());
        await pub.DisposeAsync();

        store.Apply("notifications.environment.depth.belowSurface", "alarm", "Depth 1.8m",
            id: "id-1", status: SilencedStatus());
        await Assert.That(mgr.Muted).IsEmpty();
    }
}
