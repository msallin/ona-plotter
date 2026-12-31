using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// NMEA 2000 alerts from the stream to the alarm stack. The path names the
/// alert, not its device, so two like devices (a gateway on each engine)
/// raise at one path; the update's <c>$source</c> tells them apart.
/// </summary>
public class NmeaAlertsTests
{
    private const string Path = "notifications.nmea.alarm.technical.20.8196";
    private const string Port = "can0.35", Starboard = "can0.36";

    private sealed class Rig
    {
        private readonly FakeTimeProvider _time = new(TestClock.FixedUtcNow);
        private readonly ServerNotificationStore _store;
        private readonly SignalkClient _client;

        public Rig()
        {
            _store = new ServerNotificationStore(_time);
            _client = new SignalkClient(new FakeBaseUrl(), NullLoggerFactory.Instance, new NavigationData(TestClock.New()), new TrackBuffer(TestClock.New()),
                TestAis.Store(_time), new HttpClient(), new FakeSettings(), _store, TestAis.Atons(_time),
                new RadarStateStore(_time, new FakeBaseUrl()), _time, new FakeTokens());
            Alarms = AlarmManagerFactory.Create([new ServerNotificationsAlarmRule(_store, NoopNotificationsApi.Instance,
                NoopPublishedAlarmTracker.Instance, TestNotificationMonitor.Create())], _time);
            Alarms.OnAlarmChanged += sounding => Sounding = sounding?.Place;
        }

        public AlarmManager Alarms { get; }

        /// <summary>The place of the alarm the speaker plays.</summary>
        public string? Sounding { get; private set; }

        public IEnumerable<string> Shown => Alarms.ActiveAlarms.Select(a => a.Place ?? "").Order();

        public AlarmInfo Alarm(string place) => Alarms.ActiveAlarms.Single(a => a.Place == place);

        /// <summary>The server's word on the alert of <paramref name="source"/>,
        /// whose alarm id is its own.</summary>
        public void Send(string? source, string? place = null, string state = "alarm", bool acknowledged = false,
            int? secondsBefore = 0) =>
            SendValue(source, $$"""
                { "state": "{{state}}", "method": ["visual", "sound"], "message": "Highwater", "location": "{{place}}",
                  "id": "id-{{source}}",
                  "status": { "silenced": false, "acknowledged": {{(acknowledged ? "true" : "false")}}, "canSilence": true, "canAcknowledge": true } }
                """, secondsBefore);

        public void SendValue(string? source, string value, int? secondsBefore = 0)
        {
            string stamp = secondsBefore is { } s ? $"\"timestamp\": \"{_time.GetUtcNow().AddSeconds(-s):yyyy-MM-ddTHH:mm:ss.fffZ}\"," : "";
            _client.ProcessMessage($$"""
                { "context": "vessels.self", "updates": [{ {{(source is null ? "" : $"\"$source\": \"{source}\",")}}
                  {{stamp}} "values": [{ "path": "{{Path}}", "value": {{value}} }] }] }
                """);
            _time.Advance(TimeSpan.FromSeconds(2));
            Alarms.Evaluate(new NavigationData(TestClock.New()), []);
        }
    }

    private static Rig WithBoth()
    {
        var rig = new Rig();
        rig.Send(Port, "Port engine");
        rig.Send(Starboard, "Starboard engine");
        return rig;
    }

    [Test]
    public async Task Two_Devices_Are_Two_Alarms_With_Their_Own_Text_And_Acknowledge()
    {
        var rig = WithBoth();
        // Each says so again every second.
        rig.Send(Port, "Port engine");

        await Assert.That(rig.Shown).IsEquivalentTo(["Port engine", "Starboard engine"]);
        await Assert.That(((SignalKNotificationAcknowledger)rig.Alarm("Port engine").Acknowledger!).Id).IsEqualTo("id-" + Port);
        await Assert.That(((SignalKNotificationAcknowledger)rig.Alarm("Starboard engine").Acknowledger!).Id).IsEqualTo("id-" + Starboard);
    }

    [Test]
    [Arguments("""{ "state": "normal", "method": [], "message": "Highwater" }""")]
    [Arguments("null")]
    [Arguments("false")]
    public async Task One_That_Is_Over_Leaves_The_Other(string over)
    {
        var rig = WithBoth();
        rig.SendValue(Port, over);
        await Assert.That(rig.Shown).IsEquivalentTo(["Starboard engine"]);
        rig.SendValue(Starboard, over);
        await Assert.That(rig.Shown).IsEmpty();
    }

    [Test]
    public async Task One_Acknowledged_On_Another_Plotter_Stays_Down_While_The_Other_Repeats()
    {
        var rig = WithBoth();
        for (int i = 0; i < 2; i++)
        {
            rig.Send(Port, "Port engine", acknowledged: true);
            await Assert.That(rig.Shown).IsEquivalentTo(["Starboard engine"]);
            rig.Send(Starboard, "Starboard engine");
            await Assert.That(rig.Shown).IsEquivalentTo(["Starboard engine"]);
        }
    }

    [Test]
    public async Task One_Muted_Hands_The_Speaker_To_The_Other()
    {
        var rig = WithBoth();
        string first = rig.Sounding!;
        await rig.Alarms.MuteAsync(rig.Alarm(first));
        await Assert.That(rig.Sounding).IsNotEqualTo(first).And.IsNotNull();
        await rig.Alarms.MuteAsync(rig.Alarm(rig.Sounding!));
        await Assert.That(rig.Sounding).IsNull();
    }

    [Test]
    public async Task One_Snoozed_Has_A_Chip_That_Tells_Which()
    {
        var rig = WithBoth();
        await rig.Alarms.SnoozeAsync(rig.Alarm("Port engine"));
        rig.Send(Port, "Port engine");

        await Assert.That(rig.Shown).IsEquivalentTo(["Starboard engine"]);
        await Assert.That(rig.Alarms.SnoozedTargets.Single().Label).IsEqualTo("TECHNICAL · Port engine");
    }

    [Test]
    public async Task A_Device_At_A_New_Address_Leaves_Nothing_Of_The_Old_One()
    {
        // The server ends an alert its device no longer repeats, under the
        // address it had. The one from the new address is another alarm to it.
        var rig = new Rig();
        rig.Send(Port, "Port engine", acknowledged: true);
        await Assert.That(rig.Shown).IsEmpty();
        rig.Send("can0.77", "Port engine");
        await Assert.That(rig.Shown).IsEquivalentTo(["Port engine"]);
        rig.Send(Port, "Port engine", state: "normal");
        await Assert.That(rig.Shown).IsEquivalentTo(["Port engine"]);
        rig.Send("can0.77", "Port engine", state: "normal");
        await Assert.That(rig.Shown).IsEmpty();
    }

    private const string PortNamed = "can0.c0788c00e7e04312", StarboardNamed = "can0.c0788c00e7e04313";

    [Test]
    public async Task A_Device_Named_While_Its_Alert_Stands_Leaves_Nothing_Behind_And_Takes_No_Other_With_It()
    {
        // The server ends it under the address it was first heard at, 10 s
        // after the last word of the device.
        var rig = new Rig();
        rig.Send(Port, "Port engine");
        rig.Send(PortNamed, "Port engine");
        rig.Send(StarboardNamed, "Starboard engine");
        await rig.Alarms.MuteAsync(rig.Alarm("Starboard engine"));
        for (int i = 0; i < 5; i++)
        {
            rig.Send(StarboardNamed, "Starboard engine");
            await Assert.That(rig.Shown).Contains("Port engine");
        }

        rig.Send(Port, "Port engine", state: "normal");

        await Assert.That(rig.Shown).IsEquivalentTo(["Starboard engine"]);
        await Assert.That(rig.Alarm("Starboard engine").Audible).IsFalse();
    }

    [Test]
    // The server replays its last word on each, here the end 2 s after it.
    [Arguments(false, 8, false)]
    [Arguments(false, 7, true)]
    // A gateway's clock may be behind: the repeat counts.
    [Arguments(true, 3600, true)]
    public async Task On_Connect_The_Timestamps_Tell_What_Is_Left_Of_An_Alert(bool repeats, int secondsBefore, bool stays)
    {
        var rig = new Rig();
        rig.Send(PortNamed, "Port engine", secondsBefore: secondsBefore);
        if (repeats) rig.Send(PortNamed, "Port engine", secondsBefore: secondsBefore);

        rig.Send(Port, state: "normal");

        await Assert.That(rig.Shown.Any()).IsEqualTo(stays);
    }

    [Test]
    [Arguments(PortNamed, "can1.35")]
    // As long as a CAN name, and none.
    [Arguments("can0.port-engine-gate", Port)]
    public async Task An_End_On_Another_Connection_Or_Of_No_Can_Device_Leaves_A_Silent_Alert(string raisedBy, string ended)
    {
        var rig = new Rig();
        rig.Send(raisedBy, "Port engine", secondsBefore: 60);
        rig.Send(ended, state: "normal");
        await Assert.That(rig.Shown).IsEquivalentTo(["Port engine"]);
    }

    [Test]
    [Arguments(null, 0)]
    [Arguments(60, null)]
    public async Task Without_A_Timestamp_An_Alert_Is_Not_Taken_For_Silent(int? raised, int? ended)
    {
        var rig = new Rig();
        rig.Send(PortNamed, "Port engine", secondsBefore: raised);
        rig.Send(Port, state: "normal", secondsBefore: ended);
        await Assert.That(rig.Shown).IsEquivalentTo(["Port engine"]);
    }

    [Test]
    public async Task An_Alert_Without_A_Source_Is_One_Of_Its_Own()
    {
        var rig = new Rig();
        rig.Send(null, "Port engine");
        rig.Send(Starboard, "Starboard engine");
        rig.Send(null, state: "normal");
        await Assert.That(rig.Shown).IsEquivalentTo(["Starboard engine"]);
    }

    [Test]
    public async Task An_Alert_Without_A_Text_Is_Described_By_Its_Path_Alone()
    {
        var rig = new Rig();
        rig.SendValue(Port, """{ "state": "alarm" }""");
        await Assert.That(rig.Alarms.ActiveAlarms.Single().Message).IsEqualTo("alarm technical 20 8196");
    }

    [Test]
    public async Task An_Alert_Is_Silent_Once_The_Servers_Limit_Is_Up()
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var repeats = new NmeaAlertRepeats(time);
        repeats.Stated("key", null);
        time.Advance(NmeaAlertRepeats.Silence);

        await Assert.That(repeats.WasSilentAt("key", null)).IsTrue();
    }

    [Test]
    [Arguments("can0.c0788c00e7e04312", "can0.35", true)]
    [Arguments("can0.1a", "can0.35", false)]  // hex, but no CAN name
    public async Task A_Can_Name_May_Stand_For_An_Address_On_Its_Connection(string named, string addressed, bool mayBe)
    {
        await Assert.That(NmeaAlerts.MayBeNameBehind($"{Path}|{named}", $"{Path}|{addressed}")).IsEqualTo(mayBe);
    }

    [Test]
    [Arguments(null, Path)]
    [Arguments("", Path)]
    [Arguments("can0.35", Path + "|can0.35")]
    [Arguments("gate|way", Path + "|gate|way")]
    public async Task A_Key_Names_The_Source_And_Leads_Back_To_The_Path(string? source, string key)
    {
        await Assert.That(NmeaAlerts.KeyFor(Path, source)).IsEqualTo(key);
        await Assert.That(NmeaAlerts.PathOf(key)).IsEqualTo(Path);
    }
}
