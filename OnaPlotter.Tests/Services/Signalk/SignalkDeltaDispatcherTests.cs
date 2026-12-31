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
        var data = new NavigationData(TestClock.New());
        var ais = TestAis.Store(clock);
        var atons = TestAis.Atons(clock);
        var notifs = new ServerNotificationStore(TestClock.New());
        var track = new TrackBuffer(TestClock.New());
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

        await Assert.That(r.Ais.ServerTime.Place(new DateTime(2025, 1, 1, 11, 44, 0, DateTimeKind.Utc)).Utc)
            .IsEqualTo(TestClock.FixedUtcNow.AddMinutes(-1));
    }

    [Test]
    [Arguments("vessels.self")]
    [Arguments("vessels.urn:mrn:imo:mmsi:222222222")]
    [Arguments("atons.urn:mrn:imo:mmsi:992351234")]
    public async Task AnUpdateWithoutValues_AndAValueWithoutAPath_CostTheirNeighboursNothing(string context)
    {
        // An update can carry only the units of its paths.
        var r = NewRig();
        var resources = new List<string>();
        r.Dispatcher.OnResourceDelta += (type, id, _) => resources.Add($"{type}/{id}");

        Dispatch(r, $$$"""
            {"context":"{{{context}}}","updates":[
              {"meta":[{"path":"navigation.position","value":{"description":"Where"}}]},
              {"values":[{"value":1},
                         {"path":"navigation.position","value":{"latitude":51.5,"longitude":1.0}},
                         {"path":"resources.notes.n1","value":null}]}]}
            """);

        double?[] latitudes = [r.Data.Latitude, .. r.Ais.GetVessels().Select(v => v.Latitude), .. r.Atons.GetAtons().Select(a => a.Latitude)];
        await Assert.That(latitudes.OfType<double>()).IsEquivalentTo([51.5]);
        await Assert.That(resources).IsEquivalentTo(["notes/n1"]);
    }

    [Test]
    public async Task UpdateLessFrameWithoutVersion_DoesNotTouchTheOffset()
    {
        // A PUT reply carries a timestamp of its own but is not a hello.
        var r = NewRig();
        Dispatch(r, """{"requestId":"1","state":"COMPLETED","statusCode":200,"timestamp":"2025-01-01T11:00:00.000Z"}""");

        var stamp = new DateTime(2025, 1, 1, 11, 59, 0, DateTimeKind.Utc);
        await Assert.That(r.Ais.ServerTime.Place(stamp).Utc).IsEqualTo(stamp);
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
    public async Task SetSelfContext_Null_ResetsIdentity()
    {
        var r = NewRig();
        r.Dispatcher.SetSelfContext("urn:mrn:imo:mmsi:333333333");
        r.Dispatcher.SetSelfContext(null);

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

        r.Dispatcher.ResetOnDisconnect();
        r.Dispatcher.SetSelfContext(next);

        await Assert.That(r.Dispatcher.OwnCallsign).IsEqualTo(expected);
    }

    [Test]
    public async Task Before_The_Server_Names_The_Boat_Another_Name_Is_Not_Known_To_Be_It()
    {
        var r = NewRig();

        await Assert.That(r.Dispatcher.IsOwnVessel("vessels.urn:mrn:imo:mmsi:333333333")).IsNull();
    }

    [Test]
    public async Task The_First_Name_Keeps_What_An_Unnamed_Connection_Told()
    {
        var r = NewRig();
        DispatchOwn(r, ("communication.callsignVhf", "LA1234"));
        r.Dispatcher.ResetOnDisconnect();

        r.Dispatcher.SetSelfContext(FirstBoat);

        await Assert.That(r.Dispatcher.OwnCallsign).IsEqualTo("LA1234");
    }

    [Test]
    public async Task At_Another_Address_The_Name_And_Mmsi_Told_Are_Gone_Too()
    {
        var r = NewRig();
        DispatchOwn(r, ("", new { name = "Alma", mmsi = "244111111" }));
        r.Dispatcher.ResetOnDisconnect();

        r.Dispatcher.SetSelfContext(null);

        await Assert.That(r.Dispatcher.OwnIdentity).IsEqualTo(new VesselIdentity(null, null, null));
    }

    private const string FirstBoat = "urn:mrn:imo:mmsi:333333333", SecondBoat = "urn:mrn:imo:mmsi:444444444";

    private static void DispatchOwn(Rig r, params (string Path, object? Value)[] values) =>
        Dispatch(r, System.Text.Json.JsonSerializer.Serialize(new
        {
            context = "vessels.self",
            updates = new[] { new { values = values.Select(v => new { path = v.Path, value = v.Value }) } },
        }));

    private static void DispatchHello(Rig r, string self) =>
        Dispatch(r, $$"""{"name":"s","version":"2.13.0","self":"{{self}}"}""");

    /// <summary>The first boat on its server, anchored with a radius of 30 m
    /// and a peak of 12 m, up to the moment its link is gone.</summary>
    private static Rig NewRigAfterTheFirstBoat()
    {
        var r = NewRig();
        DispatchHello(r, FirstBoat);
        DispatchOwn(r,
            ("design.draft.current", 1.2), ("design.draft.maximum", 1.4), ("navigation.magneticVariation", 0.05),
            ("environment.tide.heightNow", 1.0), ("environment.tide.heightHigh", 2.0), ("environment.tide.heightLow", 0.5),
            ("environment.tide.timeHigh", "2025-01-01T15:00:00Z"), ("environment.tide.timeLow", "2025-01-01T21:00:00Z"),
            ("environment.tide.stationName", "Kiel"), ("environment.sun", "night"),
            ("navigation.course.autoAdvance", "either"),
            ("navigation.anchor.position", new { latitude = 54.1, longitude = 11.2 }),
            ("navigation.anchor.maxRadius", 30), ("navigation.anchor.currentRadius", 12));
        r.Data.ApplyTideForecast(new TideForecast("MLLW", "Kiel", []));
        r.Dispatcher.ResetOnDisconnect();
        return r;
    }

    [Test]
    public async Task On_Another_Server_Nothing_Of_The_Last_Boat_Is_Left()
    {
        var r = NewRigAfterTheFirstBoat();

        r.Dispatcher.SetSelfContext(null);
        DispatchHello(r, SecondBoat);

        await Assert.That(r.Data.DraftFromSignalK).IsNull();
        await Assert.That(r.Data.MagneticVariation).IsNull();
        await Assert.That((r.Data.TideHeightNow, r.Data.TideHeightHigh, r.Data.TideHeightLow)).IsEqualTo((null, null, null));
        await Assert.That((r.Data.TideTimeHigh, r.Data.TideTimeLow)).IsEqualTo((null, null));
        await Assert.That(r.Data.TideStationName).IsNull();
        await Assert.That(r.Data.TideForecast).IsNull();
        await Assert.That(r.Data.SunState).IsNull();
        await Assert.That(r.Data.ServerAutoAdvance).IsNull();
        await Assert.That(r.Data.AnchorActive).IsFalse();
        await Assert.That(r.Data.AnchorMaxRadius).IsNull();
        await Assert.That(r.Data.AnchorPeakRadius).IsNull();
    }

    /// <summary>The new boat publishes only a maximum draft, and its values
    /// can come before the server says whose they are.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task What_The_New_Boat_Sent_Stays_Whenever_Its_Name_Comes(bool helloFirst)
    {
        var r = NewRigAfterTheFirstBoat();

        r.Dispatcher.SetSelfContext(null);
        if (helloFirst) DispatchHello(r, SecondBoat);
        DispatchOwn(r, ("communication.callsignVhf", "LB5678"), ("design.draft.maximum", 2.3),
            ("environment.tide.heightNow", 0.7), ("navigation.magneticVariation", -0.1),
            ("navigation.anchor.position", new { latitude = 47.3, longitude = 8.5 }), ("navigation.anchor.maxRadius", 25));
        if (!helloFirst) DispatchHello(r, SecondBoat);
        // The REST answer names it once more.
        r.Dispatcher.SetSelfContext(SecondBoat);

        await Assert.That(r.Dispatcher.OwnCallsign).IsEqualTo("LB5678");
        await Assert.That(r.Data.DraftFromSignalK).IsEqualTo(2.3);
        await Assert.That(r.Data.TideHeightNow).IsEqualTo(0.7);
        await Assert.That(r.Data.MagneticVariation).IsEqualTo(-0.1);
        await Assert.That((r.Data.AnchorLatitude, r.Data.AnchorMaxRadius)).IsEqualTo((47.3, 25.0));
        await Assert.That(r.Data.AnchorPeakRadius).IsNull();
    }

    [Test]
    public async Task An_Unchanged_Forecast_Asked_For_Again_Stays_When_The_Boat_Gets_Another_Name()
    {
        var r = NewRigAfterTheFirstBoat();
        var forecast = new TideForecast("MLLW", "Kiel", []);

        await Assert.That(r.Data.ApplyTideForecast(forecast)).IsFalse();
        r.Dispatcher.SetSelfContext(SecondBoat);

        await Assert.That(r.Data.TideForecast).IsEqualTo(forecast);
        await Assert.That(r.Data.TideStationName).IsNull();
    }

    private const string ByUuid = "urn:mrn:signalk:uuid:c0d79334-4e25-4245-8892-54e8ccc8021d",
        ByOtherUuid = "urn:mrn:signalk:uuid:6f1b2a90-0c3e-4d57-9a1c-2b7de0a45f13", Unnamed = "vessels.self";

    private static readonly (string, object?) AnchorPin =
        ("navigation.anchor.position", new { latitude = 54.1, longitude = 11.2 });

    private static async Task Watches(Rig r, bool isOn) =>
        await Assert.That((r.Data.AnchorLatitude, r.Data.AnchorMaxRadius, r.Data.AnchorPeakRadius))
            .IsEqualTo(isOn ? (54.1, 30.0, 12.0) : (null, null, null));

    /// <summary>The link of a boat anchored with 30 m and a peak of 12 m is
    /// gone.</summary>
    private static (Rig, FakeToastService) NewRigAfterAnAnchoredBoat(string self)
    {
        var r = NewRig();
        var toasts = new FakeToastService();
        _ = new LastAnchorNotice(r.Data, toasts, NullLogger<LastAnchorNotice>.Instance);
        DispatchHello(r, self);
        DispatchOwn(r, AnchorPin, ("navigation.anchor.maxRadius", 30), ("navigation.anchor.currentRadius", 12));
        r.Dispatcher.ResetOnDisconnect();
        return (r, toasts);
    }

    /// <summary>Whatever the servers call their boats: the same name can be
    /// left on two of them, and one without an anchor never says so.</summary>
    [Test]
    [Arguments(FirstBoat, SecondBoat)]
    [Arguments(FirstBoat, FirstBoat)]
    [Arguments(FirstBoat, ByUuid)]
    [Arguments(FirstBoat, Unnamed)]
    [Arguments(ByUuid, FirstBoat)]
    [Arguments(Unnamed, FirstBoat)]
    public async Task At_Another_Address_The_Last_Anchor_Watch_Is_Gone_And_The_Helm_Is_Told(string last, string next)
    {
        var (r, toasts) = NewRigAfterAnAnchoredBoat(last);

        r.Dispatcher.SetSelfContext(null);
        await Watches(r, false);
        await Assert.That(toasts.Warnings).IsEquivalentTo([LastAnchorNotice.Text]);

        // And back: that server sends the anchor again, if it is still down.
        DispatchHello(r, next);
        r.Dispatcher.ResetOnDisconnect();
        r.Dispatcher.SetSelfContext(null);
        DispatchHello(r, last);
        await Watches(r, false);
        await Assert.That(toasts.Shown.Count).IsEqualTo(1);
    }

    [Test]
    public async Task An_Anchor_Without_A_Radius_Is_Not_Armed_With_That_Of_The_Last_Server()
    {
        var (r, _) = NewRigAfterAnAnchoredBoat(FirstBoat);

        r.Dispatcher.SetSelfContext(null);
        DispatchHello(r, ByUuid);
        DispatchOwn(r, AnchorPin);

        await Assert.That(r.Data.AnchorIncomplete).IsTrue();
        await Assert.That(r.Data.AnchorPeakRadius).IsNull();
    }

    /// <summary>One server can name its boat by nothing, a uuid or an MMSI, as
    /// it is configured.</summary>
    [Test]
    [Arguments(FirstBoat, FirstBoat)]
    [Arguments(FirstBoat, ByUuid)]
    [Arguments(FirstBoat, Unnamed)]
    [Arguments(FirstBoat, "")]
    [Arguments(ByUuid, FirstBoat)]
    [Arguments(Unnamed, FirstBoat)]
    public async Task At_The_Same_Address_The_Anchor_Watch_Has_No_Gap(string last, string next)
    {
        var (r, toasts) = NewRigAfterAnAnchoredBoat(last);

        await Watches(r, true);
        DispatchHello(r, next);
        await Watches(r, true);
        r.Dispatcher.SetSelfContext(next);
        await Watches(r, true);
        DispatchOwn(r, AnchorPin);
        await Watches(r, true);
        r.Dispatcher.ResetOnDisconnect();
        r.Dispatcher.SetSelfContext(last);
        await Watches(r, true);
        await Assert.That(toasts.Shown).IsEmpty();
    }

    /// <summary>Two boats whose servers have the same address,
    /// "signalk.local".</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Another_Boat_At_The_Same_Address_Is_Told_By_Its_Mmsi(bool isUuidBetween)
    {
        var (r, toasts) = NewRigAfterAnAnchoredBoat(FirstBoat);

        if (isUuidBetween) r.Dispatcher.SetSelfContext(ByUuid);
        await Watches(r, true);
        DispatchOwn(r, ("design.draft.maximum", 2.3));
        r.Dispatcher.SetSelfContext(SecondBoat);
        r.Dispatcher.SetSelfContext(SecondBoat);

        await Assert.That(r.Data.DraftFromSignalK).IsEqualTo(2.3);
        await Watches(r, false);
        await Assert.That(toasts.Warnings).IsEquivalentTo([LastAnchorNotice.Text]);
    }

    /// <summary>The server sends its values right after the hello, under the
    /// boat's own name and not as "vessels.self".</summary>
    [Test]
    public async Task The_Hello_Of_Another_Boat_Makes_The_Values_After_It_Our_Own()
    {
        const string next = "vessels.urn:mrn:signalk:uuid:22222222-2222-4222-8222-222222222222";
        var (r, _) = NewRigAfterAnAnchoredBoat(ByUuid);

        DispatchHello(r, next);
        Dispatch(r, $$$"""
            {"context":"{{{next}}}","updates":[{"values":[
            {"path":"navigation.anchor.position","value":{"latitude":47.3,"longitude":8.5}},
            {"path":"navigation.anchor.maxRadius","value":40}]}]}
            """);

        await Assert.That(r.Data.AnchorLatitude).IsEqualTo(47.3);
        await Assert.That(r.Data.AnchorMaxRadius).IsEqualTo(40);
        await Assert.That(r.Ais.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Another_Boat_At_The_Same_Address_Is_Told_By_Its_Uuid(bool isPinFirst)
    {
        var (r, toasts) = NewRigAfterAnAnchoredBoat(ByUuid);
        var pin = ("navigation.anchor.position", (object?)new { latitude = 47.3, longitude = 8.5 });

        if (isPinFirst) DispatchOwn(r, pin);
        r.Dispatcher.SetSelfContext(ByOtherUuid);
        if (!isPinFirst) DispatchOwn(r, pin);

        await Assert.That(r.Data.AnchorLatitude).IsEqualTo(47.3);
        await Assert.That(r.Data.AnchorIncomplete).IsTrue();
        await Assert.That(r.Data.AnchorPeakRadius).IsNull();
        await Assert.That(toasts.Warnings).IsEquivalentTo([LastAnchorNotice.Text]);
    }

    [Test]
    public async Task A_Boat_By_Its_Uuid_And_Its_Mmsi_In_Turn_Is_One()
    {
        var (r, toasts) = NewRigAfterAnAnchoredBoat(ByUuid);

        foreach (string name in new[] { FirstBoat, ByUuid, Unnamed, FirstBoat })
        {
            r.Dispatcher.SetSelfContext(name);
            await Watches(r, true);
        }
        await Assert.That(toasts.Shown).IsEmpty();
    }

    /// <summary>The names of the boat before the last say nothing about the
    /// last one's.</summary>
    [Test]
    public async Task The_Next_Boat_Keeps_Its_Own_Anchor_When_Its_Other_Name_Comes()
    {
        var (r, toasts) = NewRigAfterAnAnchoredBoat(ByUuid);
        r.Dispatcher.SetSelfContext(FirstBoat);
        r.Dispatcher.SetSelfContext(ByOtherUuid);
        DispatchOwn(r, AnchorPin, ("navigation.anchor.maxRadius", 30), ("navigation.anchor.currentRadius", 12));
        r.Dispatcher.ResetOnDisconnect();

        r.Dispatcher.SetSelfContext(SecondBoat);

        await Watches(r, true);
        await Assert.That(toasts.Shown.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(30)]
    [Arguments(null)] // dropped, not armed yet
    public async Task An_Anchor_Of_This_Connection_Stays_When_The_Other_Boat_Is_Named(int? radius)
    {
        var (r, toasts) = NewRigAfterAnAnchoredBoat(FirstBoat);
        DispatchOwn(r, AnchorPin, ("navigation.anchor.maxRadius", radius));

        r.Dispatcher.SetSelfContext(SecondBoat);

        await Assert.That(r.Data.AnchorActive).IsTrue();
        await Assert.That(r.Data.AnchorMaxRadius).IsEqualTo(radius);
        await Assert.That(toasts.Shown).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Without_An_Anchor_Watch_The_Helm_Is_Told_Nothing(bool isOtherAddress)
    {
        var (r, toasts) = NewRigAfterAnAnchoredBoat(FirstBoat);
        DispatchOwn(r, ("navigation.anchor.position", null));
        r.Dispatcher.ResetOnDisconnect();

        r.Dispatcher.SetSelfContext(isOtherAddress ? null : SecondBoat);

        await Assert.That(toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task A_Reconnect_To_The_Same_Boat_Keeps_What_Is_Known_Of_It()
    {
        var r = NewRigAfterTheFirstBoat();

        DispatchHello(r, FirstBoat);
        r.Dispatcher.SetSelfContext(FirstBoat);

        await Assert.That(r.Data.DraftFromSignalK).IsEqualTo(1.2);
        await Assert.That(r.Data.MagneticVariation).IsEqualTo(0.05);
        await Assert.That(r.Data.TideStationName).IsEqualTo("Kiel");
        await Assert.That(r.Data.SunState).IsEqualTo("night");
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
              {"path":"resources..n1","value":{}},
              {"path":"environment.water.temperature","value":285}]}]}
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

    [Test]
    public async Task A_Hello_With_A_Broken_Name_Of_The_Boat_Keeps_The_One_Known_And_Tells_The_Time()
    {
        var r = NewRig();
        DispatchHello(r, "vessels.urn:mrn:imo:mmsi:111111111");

        Dispatch(r, """{"name":"s","version":"2.13.0","self":"\ud800","timestamp":"2025-01-01T11:45:00.000Z"}""");

        await Assert.That(r.Dispatcher.OwnMmsi).IsEqualTo("111111111");
        await Assert.That(r.Ais.ServerTime.Place(new DateTime(2025, 1, 1, 11, 44, 0, DateTimeKind.Utc)).Utc)
            .IsEqualTo(TestClock.FixedUtcNow.AddMinutes(-1));
    }

    [Test]
    public async Task A_Hello_With_A_Broken_Time_Still_Names_The_Boat()
    {
        var r = NewRig();

        Dispatch(r, """{"version":"2.13.0","self":"vessels.urn:mrn:imo:mmsi:111111111","timestamp":"\ud800"}""");

        await Assert.That(r.Dispatcher.OwnMmsi).IsEqualTo("111111111");
    }

    [Test]
    public async Task A_Radar_Target_With_A_Broken_Status_Does_Not_Cost_The_Values_After_It()
    {
        var r = NewRig();

        Dispatch(r, """
            {"context":"vessels.self","updates":[{"values":[
              {"path":"radars.r1.targets.1","value":{"status":"\ud800","position":{"latitude":51.5,"longitude":1.0}}},
              {"path":"navigation.speedOverGround","value":3}]}]}
            """);

        await Assert.That((r.Ais.Count, r.Data.SpeedOverGround)).IsEqualTo((1, 3.0));
    }
}
