using System.Net.WebSockets;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// What a notification delta leaves in the
/// <see cref="OnaPlotter.Services.ServerNotifications.ServerNotificationStore"/>.
/// The course provider's flags are routed elsewhere
/// (<see cref="SignalkSelfDeltaRoutingTests"/>).
/// </summary>
public class SignalkClientNotificationTests
{
    private static (SignalkClient client, OnaPlotter.Services.ServerNotifications.ServerNotificationStore store) NewClientWithStore(HttpClient? http = null)
    {
        var store = new OnaPlotter.Services.ServerNotifications.ServerNotificationStore(TestClock.New());
        var c = new SignalkClient(
            baseUrl: new FakeBaseUrl(),
            loggerFactory: NullLoggerFactory.Instance,
            data: new OnaPlotter.Models.NavigationData(TestClock.New()),
            track: new TrackBuffer(TestClock.New()),
            ais: TestAis.Store(),
            http: http ?? new HttpClient(),
            settings: new FakeSettings(),
            serverNotifs: store,
            atons: TestAis.Atons(),
            radarState: new OnaPlotter.Services.Radar.RadarStateStore(TestClock.New(), new FakeBaseUrl()),
            time: TestClock.New(),
            tokens: new FakeTokens(),
            connect: (_, _) => Task.FromResult<WebSocket>(new FakeStreamSocket()));
        // Hello would normally set self-context; do it explicitly so
        // context-matching on the URN delta below is deterministic.
        c.SetSelfContext("vessels.urn:mrn:imo:mmsi:261006533");
        return (c, store);
    }

    [Test, TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
    public async Task OnConnect_AnAlarmOnlyTheServersListHas_LandsInStore_AndIsTold()
    {
        var (c, store) = NewClientWithStore(ApiTestHelpers.JsonClient(request =>
            request.RequestUri!.AbsolutePath != SignalKUrls.NotificationsPath ? "{}" : """
                {"b1":{"context":"","path":"notifications.bilge",
                       "value":{"state":"alarm","message":"Bilge","id":"b1"}}}
                """));
        await using var client = c;
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        c.OnDataChanged += () => { if (store.Contains("notifications.bilge")) told.TrySetResult(); };

        await c.StartAsync();

        await told.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task AnAlarmWhoseMessageIsNoText_StillArrivesWithItsState()
    {
        var (c, store) = NewClientWithStore();

        // Half a surrogate pair: a message cut in the middle of an emoji.
        c.ProcessMessage("""
            {"context":"vessels.urn:mrn:imo:mmsi:261006533","updates":[{"values":[
              {"path":"notifications.bilge","value":{"state":"alarm","message":"\ud800","location":"\ud800","method":["\ud800","sound"]}}
            ]}]}
            """);

        await Assert.That(store.TryGet("notifications.bilge", out var alarm)).IsTrue();
        await Assert.That((alarm.State, alarm.Message, alarm.Location, alarm.MethodIncludesSound))
            .IsEqualTo(("alarm", null, null, (bool?)true));
    }

    // The notifications.* wildcard delivers whatever a plugin armed; the store
    // takes it for the alarm rule.

    private static string GenericNotificationDelta(string path, string? state, string? message)
    {
        string value;
        if (state is null)
        {
            value = "null";
        }
        else
        {
            // Reflect the real plugin envelope shape (state + method
            // + message). message is optional; the server can omit it.
            string msgField = message is null ? "" : $@",""message"":""{message}""";
            value = $@"{{
              ""state"":""{state}"",
              ""method"":[""visual""]{msgField}
            }}";
        }
        return $@"{{
          ""context"":""vessels.urn:mrn:imo:mmsi:261006533"",
          ""updates"":[{{
            ""timestamp"":""2026-04-22T22:00:00.000Z"",
            ""values"":[{{ ""path"":""{path}"", ""value"":{value} }}]
          }}]
        }}";
    }

    [Test]
    public async Task ServerNotification_AlarmStateAndMessage_LandsInStore()
    {
        var (c, store) = NewClientWithStore();

        c.ProcessMessage(GenericNotificationDelta(
            "notifications.environment.depth.belowTransducer", "alarm", "Below 3m"));

        await Assert.That(store.Count).IsEqualTo(1);
        var n = store.Active.Single();
        await Assert.That(n.State).IsEqualTo("alarm");
        await Assert.That(n.Message).IsEqualTo("Below 3m");
    }

    [Test]
    [Arguments(@"""Engine Room""", "Engine Room")]
    [Arguments("7", null)]
    [Arguments("null", null)]
    public async Task ServerNotification_Location_IsReadWhenItIsText(string location, string? expected)
    {
        var (c, store) = NewClientWithStore();

        // An NMEA 2000 alert as n2k-signalk sends it.
        c.ProcessMessage($$"""
            {
              "context": "vessels.urn:mrn:imo:mmsi:261006533",
              "updates": [{
                "timestamp": "2026-04-22T22:00:00.000Z",
                "values": [{ "path": "notifications.nmea.alarm.navigational.20.8196", "value":
                  { "state": "alarm", "method": ["visual", "sound"], "message": "Highwater", "location": {{location}} } }]
              }]
            }
            """);

        await Assert.That(store.Active.Single().Message).IsEqualTo("Highwater");
        await Assert.That(store.Active.Single().Location).IsEqualTo(expected);
    }

    [Test]
    public async Task ServerNotification_NormalState_ClearsExisting()
    {
        var (c, store) = NewClientWithStore();
        c.ProcessMessage(GenericNotificationDelta(
            "notifications.navigation.anchor.position", "alarm", "dragging"));
        await Assert.That(store.Count).IsEqualTo(1);

        c.ProcessMessage(GenericNotificationDelta(
            "notifications.navigation.anchor.position", "normal", null));

        await Assert.That(store.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ServerNotification_NullValue_ClearsExisting()
    {
        // Some plugins clear by publishing JSON null on the value
        // rather than state="normal". Both shapes have to remove the
        // entry.
        var (c, store) = NewClientWithStore();
        c.ProcessMessage(GenericNotificationDelta(
            "notifications.navigation.anchor.position", "alarm", "dragging"));

        c.ProcessMessage(GenericNotificationDelta(
            "notifications.navigation.anchor.position", state: null, message: null));

        await Assert.That(store.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ServerNotification_MultiplePaths_AllStored()
    {
        // Concurrent depth + anchor + custom plugin: the store
        // accumulates one entry per path, all surface in the alarm
        // banner via ServerNotificationsAlarmRule.CheckMany.
        var (c, store) = NewClientWithStore();

        c.ProcessMessage(GenericNotificationDelta(
            "notifications.environment.depth.belowTransducer", "alarm", "shallow"));
        c.ProcessMessage(GenericNotificationDelta(
            "notifications.navigation.anchor.position", "alarm", "dragging"));
        c.ProcessMessage(GenericNotificationDelta(
            "notifications.plugin.custom.alarm", "warn", "custom"));

        await Assert.That(store.Count).IsEqualTo(3);
    }

    [Test]
    public async Task ServerNotification_FiresOnDataChanged()
    {
        // The receive loop's OnDataChanged drives
        // AlarmEvaluationDriver -> Alarms.Evaluate -> banner repaint.
        // If notifications routing didn't set changed=true the new
        // notification would sit in the store invisibly until the
        // next vessel position update.
        var (c, _) = NewClientWithStore();
        int fired = 0;
        c.OnDataChanged += () => fired++;

        c.ProcessMessage(GenericNotificationDelta(
            "notifications.navigation.anchor.position", "alarm", "dragging"));

        await Assert.That(fired).IsGreaterThanOrEqualTo(1);
    }

    // --- v2 id + status parsing ----------------------------------------
    //
    // The wire shape on signalk-server >= 2.21 (as 2.26.0 sends it) is:
    //   { state, method, message, id: "<uuid>",
    //     status: { silenced, acknowledged, canSilence, canAcknowledge, canClear } }
    // ParseNotificationStatus reads each flag with a fail-safe default
    // of false for missing / non-bool entries, so a server / plugin
    // emitting a partial block doesn't grant the helm an action the
    // server didn't actually authorise.

    private static string V2Delta(string path, string state, string id,
        bool acknowledged = false, bool canAcknowledge = true)
    {
        string ackJson = acknowledged ? "true" : "false";
        string canAckJson = canAcknowledge ? "true" : "false";
        return $@"{{
          ""context"":""vessels.urn:mrn:imo:mmsi:261006533"",
          ""updates"":[{{
            ""timestamp"":""2026-04-22T22:00:00.000Z"",
            ""values"":[{{ ""path"":""{path}"", ""value"":{{
              ""state"":""{state}"",
              ""method"":[""visual""],
              ""message"":""synthetic"",
              ""id"":""{id}"",
              ""status"":{{
                ""silenced"":false,
                ""acknowledged"":{ackJson},
                ""canSilence"":true,
                ""canAcknowledge"":{canAckJson},
                ""canClear"":true
              }}
            }} }}]
          }}]
        }}";
    }

    [Test]
    public async Task ServerNotification_V2Id_LandsInStore()
    {
        var (c, store) = NewClientWithStore();

        c.ProcessMessage(V2Delta(
            "notifications.navigation.anchor.position", "alarm",
            id: "550e8400-e29b-41d4-a716-446655440000"));

        var n = store.Active.Single();
        await Assert.That(n.Id).IsEqualTo("550e8400-e29b-41d4-a716-446655440000");
    }

    [Test]
    public async Task ServerNotification_V2Status_LandsInStore()
    {
        var (c, store) = NewClientWithStore();

        c.ProcessMessage(V2Delta(
            "notifications.environment.depth.belowSurface", "warn",
            id: "depth-1", canAcknowledge: true));

        var n = store.Active.Single();
        await Assert.That(n.Status).IsNotNull();
        await Assert.That(n.Status!.CanAcknowledge).IsTrue();
        await Assert.That(n.Status.CanSilence).IsTrue();
        await Assert.That(n.Status.Silenced).IsFalse();
        await Assert.That(n.Status.Acknowledged).IsFalse();
    }

    [Test]
    public async Task ServerNotification_V2AckedDelta_HidesExisting()
    {
        // Cross-plotter sync: when another plotter acks, our SignalkClient
        // sees a delta with status.acknowledged=true. The store keeps the
        // entry hidden, so the local banner drops but an escalation can
        // still show.
        var (c, store) = NewClientWithStore();
        c.ProcessMessage(V2Delta(
            "notifications.navigation.anchor.position", "alarm",
            id: "uuid-1", acknowledged: false));
        await Assert.That(store.Count).IsEqualTo(1);

        c.ProcessMessage(V2Delta(
            "notifications.navigation.anchor.position", "alarm",
            id: "uuid-1", acknowledged: true));

        await Assert.That(store.Active.Single().HiddenByAcknowledge).IsTrue();
    }

    [Test]
    public async Task ServerNotification_PreV2Server_StoresNullIdAndStatus()
    {
        // Pre-2.21 server (or non-v2-aware plugin): no id, no status.
        // The store still gets the entry; the Acknowledge button just
        // stays hidden because CanAcknowledge defaults to false.
        var (c, store) = NewClientWithStore();
        c.ProcessMessage(GenericNotificationDelta(
            "notifications.environment.depth.belowTransducer", "alarm", "shallow"));

        var n = store.Active.Single();
        await Assert.That(n.Id).IsNull();
        await Assert.That(n.Status).IsNull();
    }

    [Test]
    public async Task ServerNotification_PartialStatusBlock_FailsSafeFalse()
    {
        // Plugin that emits status but only fills in some fields. The
        // missing ones default to false (fail-safe: don't authorise an
        // action the server didn't say is supported). Otherwise a buggy
        // plugin could surface an Acknowledge button on an emergency
        // notification the spec forbids silencing.
        var (c, store) = NewClientWithStore();
        string payload = $@"{{
          ""context"":""vessels.urn:mrn:imo:mmsi:261006533"",
          ""updates"":[{{
            ""timestamp"":""2026-04-22T22:00:00.000Z"",
            ""values"":[{{ ""path"":""notifications.mob"",
              ""value"":{{
                ""state"":""emergency"",
                ""method"":[""visual"",""sound""],
                ""message"":""Man overboard"",
                ""id"":""mob-1"",
                ""status"":{{ ""silenced"":false }}
              }} }}]
          }}]
        }}";
        c.ProcessMessage(payload);

        var n = store.Active.Single();
        await Assert.That(n.Status).IsNotNull();
        await Assert.That(n.Status!.CanAcknowledge).IsFalse();
        await Assert.That(n.Status.CanSilence).IsFalse();
    }

    // --- method array -> MethodIncludesSound -------------------------
    // signalk-server sends ["visual","sound"] on a fresh alarm, drops
    // "sound" when any plotter silences it and empties the array on
    // acknowledge. Plugins may omit the array entirely.

    private static string DepthDelta(string methodJson)
    {
        var method = methodJson.Length == 0 ? "" : $@"""method"":{methodJson},";
        return $@"{{
          ""context"":""vessels.urn:mrn:imo:mmsi:261006533"",
          ""updates"":[{{
            ""timestamp"":""2026-04-22T22:00:00.000Z"",
            ""values"":[{{ ""path"":""notifications.environment.depth.belowKeel"",
                          ""value"":{{ ""state"":""alarm"", {method} ""message"":""Shallow"" }} }}]
          }}]
        }}";
    }

    [Test]
    [Arguments(@"[""visual"",""sound""]", true)]
    [Arguments(@"[""SOUND""]", true)]
    [Arguments(@"[1, ""sound""]", true)]
    [Arguments(@"[""visual""]", false)]
    [Arguments("[]", false)]
    [Arguments("", null)]
    [Arguments(@"""sound""", null)]
    [Arguments("null", null)]
    public async Task Method_SaysWhetherTheNotificationSounds_OrNothing(string methodJson, bool? expected)
    {
        var (c, store) = NewClientWithStore();
        c.ProcessMessage(DepthDelta(methodJson));
        await Assert.That(store.TryGet("notifications.environment.depth.belowKeel", out var n)).IsTrue();
        await Assert.That(n.MethodIncludesSound).IsEqualTo(expected);
    }

    [Test]
    public async Task Method_SilenceOnAnotherPlotter_UpdatesStoredEntry()
    {
        // Same notification re-emitted with "sound" dropped: the store
        // must see a change so the alarm pipeline stops the klaxon.
        var (c, store) = NewClientWithStore();
        c.ProcessMessage(DepthDelta(@"[""visual"",""sound""]"));
        c.ProcessMessage(DepthDelta(@"[""visual""]"));
        store.TryGet("notifications.environment.depth.belowKeel", out var n);
        await Assert.That(n.MethodIncludesSound).IsFalse();
    }
}
