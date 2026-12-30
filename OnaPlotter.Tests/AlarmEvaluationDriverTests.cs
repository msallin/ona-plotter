using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="AlarmEvaluationDriver"/>: alarms are evaluated on data
/// changes AND on a 1 Hz timer, so time-based rules (DEADMAN) fire and
/// stale server alarms clear while no data arrives. The AIS snapshot is
/// only built when an evaluation is actually due.
/// </summary>
public class AlarmEvaluationDriverTests
{
    /// <summary>Counts how often the manager pulled the vessels.</summary>
    private sealed class RecordingManager(AlarmManager inner) : ForwardingAlarmManager(inner)
    {
        public int ProviderCalls { get; private set; }
        public Exception? Throws { get; set; }

        public override void Evaluate(NavigationData data, Func<IReadOnlyCollection<AisVessel>> vessels)
        {
            if (Throws is not null) throw Throws;
            base.Evaluate(data, () => { ProviderCalls++; return vessels(); });
        }
    }

    private sealed record Fixture(
        AlarmEvaluationDriver Driver, RecordingManager Manager, FakeTimeProvider Time,
        ServerNotificationStore Notifications, DeadmanTracker Deadman, FakeSettings Settings,
        RecordingLogger<AlarmEvaluationDriver> Log) : IDisposable
    {
        public void Dispose() => Driver.Dispose();
    }

    private static Fixture NewFixture()
    {
        // DeadmanTracker stamps interactions with the system clock, so
        // the fake clock starts at that stamp.
        var deadman = new DeadmanTracker(TestClock.New());
        var time = new FakeTimeProvider(new DateTimeOffset(deadman.LastInteractionUtc));
        var settings = new FakeSettings();
        var notifications = new ServerNotificationStore(TestClock.New());
        var ais = TestAis.Store(time);
        IAlarmRule[] rules =
        [
            new DeadmanAlarmRule(deadman),
            new ServerNotificationsAlarmRule(notifications, NoopNotificationsApi.Instance, NoopPublishedAlarmTracker.Instance, TestNotificationMonitor.Create()),
        ];
        var manager = new RecordingManager(AlarmManagerFactory.Create(rules, time, settings));
        var signalk = new SignalkClient(
            baseUrl: new FakeBaseUrl(),
            loggerFactory: NullLoggerFactory.Instance,
            data: new OnaPlotter.Models.NavigationData(TestClock.New()),
            track: new TrackBuffer(TestClock.New()),
            ais: ais,
            http: new HttpClient(),
            settings: settings,
            serverNotifs: notifications,
            atons: TestAis.Atons(time),
            radarState: new OnaPlotter.Services.Radar.RadarStateStore(time, new FakeBaseUrl()),
            time: time,
            tokens: new FakeTokens());
        var log = new RecordingLogger<AlarmEvaluationDriver>();
        var driver = new AlarmEvaluationDriver(manager, signalk, ais, notifications, time, log);
        return new Fixture(driver, manager, time, notifications, deadman, settings, log);
    }

    [Test]
    public async Task Timer_FiresDeadman_WithNoDataArriving()
    {
        // Disconnected boat: no deltas at all. DEADMAN is purely
        // time-based and must still fire from the timer tick.
        using var f = NewFixture();
        f.Settings.DeadmanTimeoutMinutes = 1;

        f.Time.Advance(TimeSpan.FromSeconds(61));

        await Assert.That(f.Manager.ActiveAlarm?.RuleId).IsEqualTo(AlarmRuleId.Deadman);
    }

    [Test]
    public async Task Timer_ClearsServerAlarmDroppedWithoutEvent()
    {
        // ServerNotificationStore.Reset (WS disconnect) raises no event.
        // The banner must still clear on the next timer tick.
        using var f = NewFixture();
        f.Notifications.Apply("notifications.fire", "emergency", "Fire");
        await Assert.That(f.Manager.AllActiveAlarms.Count).IsEqualTo(1);

        f.Notifications.Reset();
        f.Time.Advance(AlarmEvaluationDriver.TickInterval);

        await Assert.That(f.Manager.AllActiveAlarms.Count).IsEqualTo(0);
    }

    [Test]
    public async Task NotificationChange_EvaluatesImmediately()
    {
        using var f = NewFixture();
        f.Notifications.Apply("notifications.mob", "emergency", "MOB");
        await Assert.That(f.Manager.ActiveAlarm?.Title).IsEqualTo("MOB");
    }

    [Test]
    public async Task ThrottledCalls_DoNotBuildAisSnapshot()
    {
        // A burst of data changes inside one evaluation interval only
        // pulls the vessel snapshot once.
        using var f = NewFixture();
        for (int i = 0; i < 30; i++) f.Driver.Evaluate();
        await Assert.That(f.Manager.ProviderCalls).IsEqualTo(1);

        f.Time.Advance(AlarmEvaluationDriver.TickInterval);
        await Assert.That(f.Manager.ProviderCalls).IsEqualTo(2);
    }

    [Test]
    public async Task Dispose_StopsTimerAndUnsubscribes()
    {
        var f = NewFixture();
        f.Driver.Evaluate();
        f.Dispose();
        int before = f.Manager.ProviderCalls;

        f.Time.Advance(TimeSpan.FromSeconds(5));
        f.Notifications.Apply("notifications.mob", "emergency", "MOB");

        await Assert.That(f.Manager.ProviderCalls).IsEqualTo(before);
    }

    [Test]
    public async Task AFailedEvaluation_IsLogged_AndTheNextTickTriesAgain()
    {
        using var f = NewFixture();
        f.Settings.DeadmanTimeoutMinutes = 1;
        f.Manager.Throws = new InvalidOperationException("evaluate");
        f.Time.Advance(TimeSpan.FromSeconds(61));
        await Assert.That(f.Manager.ActiveAlarm).IsNull();
        await Assert.That(f.Log.Entries).IsNotEmpty().And.All(e => e.Exception == f.Manager.Throws);

        f.Manager.Throws = null;
        f.Time.Advance(AlarmEvaluationDriver.TickInterval);

        await Assert.That(f.Manager.ActiveAlarm?.RuleId).IsEqualTo(AlarmRuleId.Deadman);
    }
}
