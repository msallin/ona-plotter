using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// ANCHOR NOT ARMED: anchor dropped, radius never set. Pins the window,
/// the Warn -> Danger escalation and the auto-clear on radius / raise.
/// </summary>
public class AnchorIncompleteAlarmRuleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 18, 0, 0, TimeSpan.Zero);

    private sealed class Rig
    {
        public FakeSignalkClient Client { get; } = new();
        public FakeTimeProvider Time { get; }
        public FakeSettings Settings { get; } = new();
        public ServerNotificationStore Store { get; } = new(TestClock.New());
        public AnchorIncompleteAlarmRule Rule { get; }

        public Rig(FakeTimeProvider? time = null)
        {
            Time = time ?? new FakeTimeProvider(T0);
            var tracker = new AnchorIncompleteTracker(Client, new InMemoryKv(), Time,
                NullLogger<AnchorIncompleteTracker>.Instance);
            Rule = new AnchorIncompleteAlarmRule(tracker, Store);
        }

        public void Drop()
        {
            Client.Data.ApplyAnchorPosition(54.0, 11.0);
            Client.RaiseDataChanged();
        }

        public void PluginAlarm(string state, string message = AnchorIncompleteAlarmRule.PluginIncompleteAnchorMessage,
            NotificationStatus? status = null, string? location = null) =>
            Store.Apply(AnchorIncompleteAlarmRule.PluginAnchorAlarmPath, state, message, id: "n1", status: status, location: location);

        public AlarmEvaluationContext CtxAfter(double minutes)
        {
            Time.SetUtcNow(T0.AddMinutes(minutes));
            return CtxNow();
        }

        public AlarmEvaluationContext CtxNow() =>
            new(Client.Data, [], Settings, Time.GetUtcNow().UtcDateTime, _ => false);
    }

    [Test]
    public async Task Silent_Before_The_Window()
    {
        var r = new Rig();
        r.Drop();
        await Assert.That(r.Rule.Check(r.CtxAfter(4.9))).IsNull();
    }

    [Test]
    public async Task Warn_At_The_Window()
    {
        // Helm dropped and walked away without setting the radius.
        var r = new Rig();
        r.Drop();
        var alarm = r.Rule.Check(r.CtxAfter(5));
        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.RuleId).IsEqualTo(AlarmRuleId.AnchorIncomplete);
        await Assert.That(alarm.Title).IsEqualTo("ANCHOR NOT ARMED");
        await Assert.That(alarm.Severity).IsEqualTo(AlarmSeverity.Warn);
        await Assert.That(alarm.TimeToEventMinutes).IsEqualTo(0);
        await Assert.That(alarm.Message).IsEqualTo("Anchor down 5 min, alarm radius not set - set it or raise");
    }

    [Test]
    public async Task Danger_At_Twice_The_Window()
    {
        var r = new Rig();
        r.Drop();
        await Assert.That(r.Rule.Check(r.CtxAfter(9.9))!.Severity).IsEqualTo(AlarmSeverity.Warn);
        await Assert.That(r.Rule.Check(r.CtxAfter(10))!.Severity).IsEqualTo(AlarmSeverity.Danger);
    }

    [Test]
    [Arguments(-3600, 299)]  // the clock was an hour ahead and is set right
    [Arguments(298, 1)]      // the tablet slept, and its running clock with it
    public async Task Counts_The_Time_That_Passed_Whatever_The_Clocks_Do(int wallStepSeconds, int runningSeconds)
    {
        var clock = new SleepingTimeProvider();
        var r = new Rig(clock);
        r.Drop();
        clock.Sleeps(TimeSpan.FromSeconds(wallStepSeconds));
        r.Time.Advance(TimeSpan.FromSeconds(runningSeconds));
        await Assert.That(r.Rule.Check(r.CtxNow())).IsNull();

        r.Time.Advance(TimeSpan.FromSeconds(2));

        await Assert.That(r.Rule.Check(r.CtxNow())).IsNotNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Clears_Once_The_Radius_Is_Set_Or_The_Anchor_Is_Up(bool radiusSet)
    {
        var r = new Rig();
        r.Drop();
        if (radiusSet) r.Client.Data.Apply("navigation.anchor.maxRadius", 40.0);
        else r.Client.Data.ClearAnchor();

        await Assert.That(r.Rule.Check(r.CtxAfter(20))).IsNull();
    }

    [Test]
    public async Task The_Banner_Goes_Once_The_Radius_Is_Set()
    {
        var r = new Rig();
        var alarms = AlarmManagerFactory.Create([r.Rule], r.Time);
        r.Drop();
        r.Time.Advance(TimeSpan.FromMinutes(5));
        alarms.Evaluate(r.Client.Data, []);
        await Assert.That(alarms.ActiveAlarms).HasSingleItem();

        r.Time.Advance(TimeSpan.FromSeconds(2));
        r.Client.Data.Apply("navigation.anchor.maxRadius", 40.0);
        alarms.Evaluate(r.Client.Data, []);

        await Assert.That(alarms.ActiveAlarms).IsEmpty();
    }

    [Test]
    public async Task No_Anchor_Never_Fires()
    {
        var r = new Rig();
        await Assert.That(r.Rule.Check(r.CtxAfter(60))).IsNull();
    }

    [Test]
    [Arguments(1.0)]
    [Arguments(60.0)]
    public async Task Minutes_Setting_Respected(double minutes)
    {
        var r = new Rig();
        r.Settings.AnchorIncompleteAlarmMinutes = minutes;
        r.Drop();
        await Assert.That(r.Rule.Check(r.CtxAfter(minutes - 0.1))).IsNull();
        await Assert.That(r.Rule.Check(r.CtxAfter(minutes))).IsNotNull();
    }

    [Test]
    public async Task Sees_A_Fresh_Pin_Even_Before_The_Tracker_Saw_The_Delta()
    {
        // The evaluation driver may run before the tracker on the delta
        // that re-drops elsewhere: the old pin's stamp must not fire.
        var r = new Rig();
        r.Drop();
        r.Time.SetUtcNow(T0.AddMinutes(20));
        r.Client.Data.ApplyAnchorPosition(54.001, 11.0);   // no RaiseDataChanged
        await Assert.That(r.Rule.Check(r.CtxAfter(20))).IsNull();
    }

    [Test]
    public async Task Does_Not_Publish()
    {
        // The plugin owns notifications.navigation.anchor.
        IAlarmRule rule = new Rig().Rule;
        var info = new AlarmInfo(AlarmRuleId.AnchorIncomplete, "ANCHOR NOT ARMED", "x", AlarmSeverity.Warn);
        await Assert.That(rule.GetPublishPath(info)).IsNull();
    }

    // - The plugin's own Incomplete Anchor Alarm -------------------------

    [Test]
    [Arguments(6.0, null)]
    [Arguments(20.0, null)]
    [Arguments(20.0, "Bow")]
    public async Task Yields_To_The_Plugins_Alarm_At_Same_Or_Higher_Severity(double minutes, string? location)
    {
        // The plugin raises it as alarm (Danger): its banner, with the
        // server's acknowledge / silence actions, is the one shown.
        var r = new Rig();
        r.Drop();
        r.PluginAlarm("alarm", location: location);
        await Assert.That(r.Rule.Check(r.CtxAfter(minutes))).IsNull();
    }

    [Test]
    public async Task Speaks_When_The_Plugins_Alarm_Is_Milder()
    {
        var r = new Rig();
        r.Drop();
        r.PluginAlarm("warn");
        await Assert.That(r.Rule.Check(r.CtxAfter(6))).IsNull();
        await Assert.That(r.Rule.Check(r.CtxAfter(10))!.Severity).IsEqualTo(AlarmSeverity.Danger);
    }

    /// <summary>A locally audible Danger must not undo what the helm did on the
    /// server.</summary>
    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task Stays_Quiet_When_The_Plugins_Alarm_Was_Dealt_With(bool silenced, bool acknowledged)
    {
        var r = new Rig();
        r.Drop();
        r.PluginAlarm("warn", status: new NotificationStatus(Silenced: silenced, Acknowledged: acknowledged,
            CanSilence: true, CanAcknowledge: true));
        await Assert.That(r.Rule.Check(r.CtxAfter(20))).IsNull();
    }

    [Test]
    public async Task Other_Plugin_Anchor_Alarms_Dont_Count()
    {
        // "No position received" is not the incomplete alarm.
        var r = new Rig();
        r.Drop();
        r.PluginAlarm("emergency", message: "No position received");
        await Assert.That(r.Rule.Check(r.CtxAfter(6))).IsNotNull();
    }

    [Test]
    public async Task Speaks_Again_Once_The_Plugins_Alarm_Clears()
    {
        var r = new Rig();
        r.Drop();
        r.PluginAlarm("alarm");
        await Assert.That(r.Rule.Check(r.CtxAfter(6))).IsNull();
        r.PluginAlarm("normal");
        await Assert.That(r.Rule.Check(r.CtxAfter(6))).IsNotNull();
    }
}
