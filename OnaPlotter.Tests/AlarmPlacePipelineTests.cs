using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// A server notification from the store to the alarm stack while its
/// location comes, changes and goes: that only changes what the banner says.
/// </summary>
public class AlarmPlacePipelineTests
{
    private const string Bilge = "notifications.nmea.alarm.technical.20.8196";

    private static readonly string?[] Locations = ["ER Port", null, "Engine Room"];

    private sealed class Rig
    {
        private readonly FakeTimeProvider _time = new(TestClock.FixedUtcNow);
        private readonly ServerNotificationStore _store = new(TestClock.New());

        public Rig()
        {
            Alarms = AlarmManagerFactory.Create([new ServerNotificationsAlarmRule(_store, NoopNotificationsApi.Instance,
                NoopPublishedAlarmTracker.Instance, TestNotificationMonitor.Create())], _time);
            Alarms.OnAlarmChanged += _ => AudioChanges++;
        }

        public AlarmManager Alarms { get; }

        /// <summary>How often the speaker was told to start, change or
        /// stop.</summary>
        public int AudioChanges { get; private set; }

        public void Send(string? location, string path = Bilge, bool acknowledged = false)
        {
            _store.Apply(path, "alarm", "Highwater", id: path,
                status: new NotificationStatus(false, acknowledged, true, true), location: location);
            _time.Advance(TimeSpan.FromSeconds(2));
            Alarms.Evaluate(new NavigationData(TestClock.New()), []);
        }
    }

    [Test]
    public async Task A_Standing_Alarm_Shows_The_New_Place_Without_Sounding_Anew()
    {
        var rig = new Rig();
        rig.Send("Engine Room");
        foreach (var location in Locations)
        {
            rig.Send(location);
            await Assert.That(rig.Alarms.ActiveAlarms.Single().Place).IsEqualTo(location);
            await Assert.That(rig.Alarms.ActiveAlarms.Single().Message).IsEqualTo("Highwater");
        }
        await Assert.That(rig.AudioChanges).IsEqualTo(1);
        await Assert.That(rig.Alarms.DismissedHistory).IsEmpty();
    }

    [Test]
    public async Task A_Muted_Alarm_Stays_Up_And_Silent()
    {
        var rig = new Rig();
        rig.Send("Engine Room");
        await rig.Alarms.MuteAsync(rig.Alarms.ActiveAlarms.Single());
        int audio = rig.AudioChanges;
        foreach (var location in Locations)
        {
            rig.Send(location);
            await Assert.That(rig.Alarms.ActiveAlarms.Single().Audible).IsFalse();
        }
        await Assert.That(rig.AudioChanges).IsEqualTo(audio);
    }

    [Test]
    [Arguments("dismissed")]
    [Arguments("snoozed")]
    [Arguments("acknowledged on another plotter")]
    public async Task An_Alarm_The_Helm_Has_Dealt_With_Stays_Down(string how)
    {
        var rig = new Rig();
        rig.Send("Engine Room");
        if (how == "dismissed") await rig.Alarms.DismissAsync(rig.Alarms.ActiveAlarms.Single());
        else if (how == "snoozed") await rig.Alarms.SnoozeAsync(rig.Alarms.ActiveAlarms.Single());
        bool acknowledged = how == "acknowledged on another plotter";
        rig.Send("Engine Room", acknowledged: acknowledged);
        await Assert.That(rig.Alarms.ActiveAlarms).IsEmpty();
        int audio = rig.AudioChanges;
        foreach (var location in Locations)
        {
            rig.Send(location, acknowledged: acknowledged);
            await Assert.That(rig.Alarms.ActiveAlarms).IsEmpty();
        }
        await Assert.That(rig.AudioChanges).IsEqualTo(audio);
    }

    [Test]
    public async Task Two_Alarms_With_The_Same_Message_And_Place_Stay_Two()
    {
        const string other = "notifications.nmea.alarm.technical.21.8196";
        var rig = new Rig();
        rig.Send("Engine Room");
        rig.Send("ER Port", other);
        rig.Send("Engine Room", other);
        await Assert.That(rig.Alarms.ActiveAlarms.Select(a => a.TargetKey!)).IsEquivalentTo([Bilge, other]);
    }
}
