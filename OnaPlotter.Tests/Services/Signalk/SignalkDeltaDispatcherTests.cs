using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests.Services.Signalk;

/// <summary>
/// Context routing, self identity and resource fan-out of
/// <see cref="SignalkDeltaDispatcher"/>. Per-path self routing is pinned
/// end-to-end by <c>SignalkSelfDeltaRoutingTests</c>.
/// </summary>
public class SignalkDeltaDispatcherTests
{
    private sealed record Rig(
        SignalkDeltaDispatcher Dispatcher,
        NavigationData Data,
        AisStore Ais,
        AtonStore Atons,
        ServerNotificationStore Notifications,
        TrackBuffer Track,
        OnaPlotter.Services.Radar.RadarStateStore Radar);

    private static Rig NewRig()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        var data = new NavigationData();
        var ais = new AisStore(clock);
        var atons = new AtonStore();
        var notifs = new ServerNotificationStore();
        var track = new TrackBuffer();
        var radar = new OnaPlotter.Services.Radar.RadarStateStore(clock, new FakeBaseUrl());
        var d = new SignalkDeltaDispatcher(data, track, ais, atons, notifs, radar, clock, NullLogger.Instance, () => { });
        return new Rig(d, data, ais, atons, notifs, track, radar);
    }

    private static bool Dispatch(Rig r, string json) => r.Dispatcher.Dispatch(Encoding.UTF8.GetBytes(json));

    [Test]
    public async Task Hello_SetsSelfContext_AndEvictsOwnBoatFromAis()
    {
        var r = NewRig();
        Dispatch(r, """{"context":"vessels.urn:mrn:imo:mmsi:111111111","updates":[{"values":[{"path":"navigation.speedOverGround","value":1}]}]}""");
        await Assert.That(r.Ais.Count).IsEqualTo(1);

        bool changed = Dispatch(r, """{"name":"signalk-server","version":"2.13.0","self":"vessels.urn:mrn:imo:mmsi:111111111"}""");

        await Assert.That(changed).IsFalse();
        await Assert.That(r.Ais.Count).IsEqualTo(0);
        await Assert.That(r.Dispatcher.OwnMmsi).IsEqualTo("111111111");
        await Assert.That(r.Dispatcher.IsSelfContext("vessels.urn:mrn:imo:mmsi:111111111")).IsTrue();
    }

    [Test]
    public async Task Hello_Timestamp_SetsTheServerClockOffset()
    {
        // Pi 15 min slow: a fix stamped 11:45 server time is current.
        var r = NewRig();
        Dispatch(r, """{"name":"signalk-server","version":"2.13.0","self":"vessels.self","timestamp":"2025-01-01T11:45:00.000Z"}""");

        await Assert.That(r.Ais.Place(new DateTime(2025, 1, 1, 11, 44, 0, DateTimeKind.Utc)).Utc)
            .IsEqualTo(TestClock.FixedUtcNow.AddMinutes(-1));
    }

    [Test]
    public async Task UpdateLessFrameWithoutVersion_DoesNotTouchTheOffset()
    {
        // A PUT reply carries a timestamp of its own but is not a hello.
        var r = NewRig();
        Dispatch(r, """{"requestId":"1","state":"COMPLETED","statusCode":200,"timestamp":"2025-01-01T11:00:00.000Z"}""");

        var stamp = new DateTime(2025, 1, 1, 11, 59, 0, DateTimeKind.Utc);
        await Assert.That(r.Ais.Place(stamp).Utc).IsEqualTo(stamp);
    }

    [Test]
    [Arguments(null, true)]
    [Arguments("", true)]
    [Arguments("vessels.self", true)]
    [Arguments("vessels.urn:mrn:imo:mmsi:222222222", false)]
    [Arguments("atons.urn:mrn:imo:mmsi:992222222", false)]
    public async Task IsSelfContext_BeforeIdentityKnown(string? context, bool expected)
    {
        await Assert.That(NewRig().Dispatcher.IsSelfContext(context)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("urn:mrn:imo:mmsi:333333333")]
    [Arguments("vessels.urn:mrn:imo:mmsi:333333333")]
    public async Task SetSelfContext_NormalisesPrefix(string raw)
    {
        var r = NewRig();
        r.Dispatcher.SetSelfContext(raw);

        await Assert.That(r.Dispatcher.IsSelfContext("vessels.urn:mrn:imo:mmsi:333333333")).IsTrue();
        await Assert.That(r.Dispatcher.OwnMmsi).IsEqualTo("333333333");
    }

    [Test]
    public async Task SetSelfContext_Blank_ResetsIdentity()
    {
        var r = NewRig();
        r.Dispatcher.SetSelfContext("urn:mrn:imo:mmsi:333333333");
        r.Dispatcher.SetSelfContext("  ");

        await Assert.That(r.Dispatcher.OwnMmsi).IsNull();
        await Assert.That(r.Dispatcher.IsSelfContext("vessels.urn:mrn:imo:mmsi:333333333")).IsFalse();
    }

    [Test]
    [Arguments(null, null)]                              // another server, vessel not known yet
    [Arguments("urn:mrn:imo:mmsi:444444444", null)]      // another vessel
    [Arguments("urn:mrn:imo:mmsi:333333333", "LA1234")]  // the same one again
    public async Task The_Callsign_Goes_With_The_Vessel_It_Named(string? next, string? expected)
    {
        var r = NewRig();
        // The callsign may come before the server says which vessel is own.
        Dispatch(r, """{"context":"vessels.self","updates":[{"values":[{"path":"communication.callsignVhf","value":"LA1234"}]}]}""");
        r.Dispatcher.SetSelfContext("urn:mrn:imo:mmsi:333333333");
        await Assert.That(r.Dispatcher.OwnCallsign).IsEqualTo("LA1234");

        r.Dispatcher.SetSelfContext(next);

        await Assert.That(r.Dispatcher.OwnCallsign).IsEqualTo(expected);
    }

    [Test]
    public async Task AtonContext_RoutesToAtonStore_NotSelfOrAis()
    {
        var r = NewRig();
        bool changed = Dispatch(r, """
            {"context":"atons.urn:mrn:imo:mmsi:992351234","updates":[{"values":[
              {"path":"navigation.position","value":{"latitude":51.5,"longitude":1.0}},
              {"path":"virtual","value":true}]}]}
            """);

        await Assert.That(changed).IsFalse();
        await Assert.That(r.Atons.Count).IsEqualTo(1);
        await Assert.That(r.Ais.Count).IsEqualTo(0);
        await Assert.That(r.Data.Latitude).IsNull();
    }

    [Test]
    public async Task AtonVirtual_WireNull_ClearsFlag()
    {
        var r = NewRig();
        Dispatch(r, """{"context":"atons.urn:mrn:imo:mmsi:992351234","updates":[{"values":[{"path":"navigation.position","value":{"latitude":51.5,"longitude":1.0}},{"path":"virtual","value":true}]}]}""");
        Dispatch(r, """{"context":"atons.urn:mrn:imo:mmsi:992351234","updates":[{"values":[{"path":"virtual","value":null}]}]}""");

        await Assert.That(r.Atons.GetAtons().Single().Virtual).IsNull();
    }

    [Test]
    public async Task ResetOnDisconnect_DropsNotificationsAndAtons_KeepsAis()
    {
        var r = NewRig();
        Dispatch(r, """{"context":"vessels.self","updates":[{"values":[{"path":"notifications.fire","value":{"state":"emergency"}}]}]}""");
        Dispatch(r, """{"context":"atons.urn:mrn:imo:mmsi:992351234","updates":[{"values":[{"path":"name","value":"BUOY"}]}]}""");
        Dispatch(r, """{"context":"vessels.urn:mrn:imo:mmsi:444444444","updates":[{"values":[{"path":"name","value":"X"}]}]}""");

        r.Dispatcher.ResetOnDisconnect();

        await Assert.That(r.Notifications.Count).IsEqualTo(0);
        await Assert.That(r.Atons.Count).IsEqualTo(0);
        await Assert.That(r.Ais.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Resources_FanOut_TypeIdAndValue_AnyContext()
    {
        var r = NewRig();
        var seen = new List<(string Type, string Id, JsonValueKind Kind)>();
        r.Dispatcher.OnResourceDelta += (type, id, value) => seen.Add((type, id, value.ValueKind));

        Dispatch(r, """
            {"context":"vessels.urn:mrn:imo:mmsi:555555555","updates":[{"values":[
              {"path":"resources.routes.urn:mrn:signalk:uuid:1a2b","value":{"name":"R"}},
              {"path":"resources.notes.n1","value":null},
              {"path":"resources.routes","value":{}},
              {"path":"resources.routes.","value":{}},
              {"path":"navigation.speedOverGround","value":1}]}]}
            """);

        await Assert.That(seen).IsEquivalentTo(new[]
        {
            ("routes", "urn:mrn:signalk:uuid:1a2b", JsonValueKind.Object),
            ("notes", "n1", JsonValueKind.Null),
        });
    }

    [Test]
    public async Task Resources_ThrowingHandler_DoesNotStopRouting()
    {
        var r = NewRig();
        r.Dispatcher.OnResourceDelta += (_, _, _) => throw new InvalidOperationException("boom");

        bool changed = Dispatch(r, """
            {"context":"vessels.self","updates":[{"values":[
              {"path":"resources.routes.r1","value":{"name":"R"}},
              {"path":"navigation.speedOverGround","value":2.5}]}]}
            """);

        await Assert.That(changed).IsTrue();
        await Assert.That(r.Data.SpeedOverGround).IsEqualTo(2.5);
    }

    [Test]
    public async Task MalformedJson_Throws_ForCallerToHandle()
    {
        var r = NewRig();
        await Assert.That(() => Dispatch(r, "{not json")).Throws<JsonException>();
    }

    [Test]
    public async Task ResetOnDisconnect_ClearsTideStationDistance_KeepsForecast()
    {
        // The next server may not publish a distance; a stale one would
        // keep flagging the prediction. The forecast stays: it is only
        // used while it matches the published next low.
        var r = NewRig();
        Dispatch(r, """{"context":"vessels.self","updates":[{"values":[{"path":"environment.tide.stationDistance","value":42000}]}]}""");
        var forecast = new TideForecast("MLLW", "X", [new(TestClock.FixedUtcNow.AddHours(3), 0.3, IsLow: true)]);
        r.Data.ApplyTideForecast(forecast);

        r.Dispatcher.ResetOnDisconnect();

        await Assert.That(r.Data.TideStationDistance).IsNull();
        await Assert.That(r.Data.TideForecast).IsSameReferenceAs(forecast);
    }

    [Test]
    public async Task ACollisionAlertsHeartbeat_ReplayedAfterTheServersClockWasSetBack_HasNoAge()
    {
        var r = NewRig();
        void Heartbeat(string time) => Dispatch(r,
            $$$"""{"context":"vessels.self","updates":[{"timestamp":"2025-01-01T{{{time}}}Z","values":[{"path":"navigation.collisionAlerts.status","value":{"evaluating":true}}]}]}""");

        Dispatch(r, """{"name":"signalk-server","version":"2.13.0","self":"vessels.self","timestamp":"2025-01-01T11:40:00.000Z"}""");
        Heartbeat("11:52:00.000");
        await Assert.That(r.Data.CollisionAlertsStatus!.ReceivedUtc).IsEqualTo(DateTime.MinValue);

        Heartbeat("11:40:00.000");
        await Assert.That(r.Data.CollisionAlertsStatus!.ReceivedUtc).IsEqualTo(TestClock.FixedUtcNow);
        // The time to one of unknown age is no refresh rate.
        await Assert.That(r.Data.CollisionAlertsStatusGap).IsNull();
    }

    [Test]
    public async Task ResetOnDisconnect_ForgetsTheCollisionAlertsCoverageData()
    {
        // While offline nothing says the plugin still judges a target;
        // the server replays the current values on reconnect.
        var r = NewRig();
        Dispatch(r, """
            {"context":"vessels.urn:mrn:imo:mmsi:987654321","updates":[
              {"values":[{"path":"navigation.position","value":{"latitude":5,"longitude":6}}]},
              {"$source":"collision-alerts","values":[{"path":"navigation.closestApproach","value":{"distance":778,"timeTo":360}}]}]}
            """);
        Dispatch(r, """{"context":"vessels.self","updates":[{"$source":"collision-alerts","values":[{"path":"navigation.collisionAlerts.status","value":{"evaluating":true}}]}]}""");
        await Assert.That(r.Ais.GetVessels().Single().ServerCpaUpdatedUtc).IsNotNull();
        await Assert.That(r.Data.CollisionAlertsSeen).IsTrue();
        int version = r.Ais.Version;

        r.Dispatcher.ResetOnDisconnect();

        await Assert.That(r.Ais.GetVessels().Single().ServerCpaUpdatedUtc).IsNull();
        await Assert.That(r.Ais.Version).IsGreaterThan(version);
        await Assert.That(r.Data.CollisionAlertsStatus).IsNull();
        await Assert.That(r.Data.CollisionAlertsSeen).IsFalse();
    }

    [Test]
    public async Task ResetOnDisconnect_ForgetsWhichRadarsTheStreamCovers()
    {
        // While offline radar changes pass unseen: the manager polls REST
        // until the resubscribe replay covers each radar again. The
        // values themselves stay.
        var r = NewRig();
        Dispatch(r, """{"context":"vessels.self","updates":[{"values":[{"path":"radars.nav1.controls.power","value":2}]}]}""");
        await Assert.That(r.Radar.Covers("nav1")).IsTrue();

        r.Dispatcher.ResetOnDisconnect();

        await Assert.That(r.Radar.Covers("nav1")).IsFalse();
        await Assert.That(r.Radar.Entries["nav1"].Status).IsEqualTo("transmit");
    }

    /// <summary>As signalk-server 2.38 sends them.</summary>
    [Test]
    [Arguments("""{"state":"normal","method":[],"message":"","id":"70a8be31-0be7-4879-acbf-ad0c3e293b6d"}""")]
    [Arguments("null")]
    public async Task End_Of_One_Devices_Mob_Leaves_The_Others_At_The_Same_Path(string end)
    {
        const string self = "vessels.urn:mrn:signalk:uuid:14edec57-12e0-4865-9ec0-6613e8e39fb0";
        var r = NewRig();
        Dispatch(r, $$"""{"name":"signalk-server","version":"2.38.2","self":"{{self}}"}""");
        bool Mob(string source, string value) => Dispatch(r,
            $$$"""{"context":"{{{self}}}","updates":[{"$source":"{{{source}}}","values":[{"path":"notifications.mob","value":{{{value}}}}]}]}""");
        static string Raised(string id) =>
            $$$"""{"state":"emergency","method":["visual","sound"],"message":"MOB","id":"{{{id}}}","status":{"silenced":false,"acknowledged":false,"canSilence":true,"canAcknowledge":true,"canClear":false}}""";
        Mob("devA", Raised("70a8be31-0be7-4879-acbf-ad0c3e293b6d"));
        Mob("devB", Raised("0c15d4eb-af14-4c59-ae8a-ddfab123551c"));
        await Assert.That(r.Notifications.Active.Count()).IsEqualTo(2);

        Mob("devA", end);
        await Assert.That(r.Notifications.Active.Single().Source).IsEqualTo("devB");
    }
}
