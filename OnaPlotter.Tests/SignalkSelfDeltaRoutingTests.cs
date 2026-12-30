using OnaPlotter.Services.Signalk;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins how a self-context delta is routed: which path lands in which
/// store, which shapes are accepted, when <c>OnDataChanged</c> fires and
/// when the own track is sampled. Driven end-to-end through
/// <c>ProcessMessage</c> so it holds across any internal reshuffle of
/// the routing code.
/// </summary>
public class SignalkSelfDeltaRoutingTests
{
    private sealed class Rig
    {
        public required SignalkClient Client { get; init; }
        public required AisStore Ais { get; init; }
        public required TrackBuffer Track { get; init; }
        public required ServerNotificationStore Notifications { get; init; }
        public required RadarStateStore Radar { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public int DataChanged;
        public NavigationData Data => Client.Data;

        /// <summary>One self value stamped with the clock's time, as a live
        /// server stamps each reading; <paramref name="source"/> becomes
        /// the update's <c>$source</c> (none when null). Each call is a
        /// new reading: the stamp moves on by a millisecond when the
        /// clock didn't.</summary>
        public void Self(string path, string valueJson, string? source = null)
        {
            var stamp = Time.GetUtcNow().UtcDateTime;
            if (stamp <= _lastStamp) stamp = _lastStamp.AddMilliseconds(1);
            _lastStamp = stamp;
            SelfAt(stamp, path, valueJson, source);
        }

        private DateTime _lastStamp;

        /// <summary>One self value with an explicit update timestamp (a
        /// replay carries an old one).</summary>
        public void SelfAt(DateTime stamp, string path, string valueJson, string? source = null)
        {
            string ts = stamp.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
            Client.ProcessMessage(source is null
                ? $$"""{"context":"vessels.self","updates":[{"timestamp":"{{ts}}","values":[{"path":"{{path}}","value":{{valueJson}}}]}]}"""
                : $$"""{"context":"vessels.self","updates":[{"$source":"{{source}}","timestamp":"{{ts}}","values":[{"path":"{{path}}","value":{{valueJson}}}]}]}""");
        }

        public void SelfNoValue(string path) =>
            Client.ProcessMessage(
                $$"""{"context":"vessels.self","updates":[{"values":[{"path":"{{path}}"}]}]}""");
    }

    private static Rig NewRig()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        var ais = TestAis.Store(time);
        var track = new TrackBuffer(time);
        var notifs = new ServerNotificationStore(TestClock.New());
        var radar = new RadarStateStore(time, new FakeBaseUrl());
        var client = new SignalkClient(
            baseUrl: new FakeBaseUrl(),
            loggerFactory: NullLoggerFactory.Instance,
            data: new OnaPlotter.Models.NavigationData(time),
            track: track,
            ais: ais,
            http: new HttpClient(),
            settings: new FakeSettings(),
            serverNotifs: notifs,
            atons: TestAis.Atons(time),
            radarState: radar,
            time: time,
            tokens: new FakeTokens());
        var rig = new Rig { Client = client, Ais = ais, Track = track, Notifications = notifs, Radar = radar, Time = time };
        client.OnDataChanged += () => rig.DataChanged++;
        return rig;
    }

    // --- position -----------------------------------------------------

    [Test]
    public async Task Position_Object_AppliesAndFires()
    {
        var r = NewRig();
        r.Self("navigation.position", """{"latitude":59.91,"longitude":10.75}""");

        await Assert.That(r.Data.Latitude).IsEqualTo(59.91);
        await Assert.That(r.Data.Longitude).IsEqualTo(10.75);
        await Assert.That(r.DataChanged).IsEqualTo(1);
    }

    [Test]
    public async Task Position_Malformed_IgnoredWithoutEvent()
    {
        var r = NewRig();
        r.Self("navigation.position", """{"latitude":59.91}""");
        r.Self("navigation.position", "\"59.91,10.75\"");
        r.Self("navigation.position", "null");

        await Assert.That(r.Data.Latitude).IsNull();
        await Assert.That(r.DataChanged).IsEqualTo(0);
    }

    // 214.7 is what a gateway forwards as "not available".
    [Test]
    [Arguments("214.7")]
    [Arguments("90.1")]
    public async Task APositionOffTheWorld_IsNoFix_AndTheLastOneGoesStale(string latitude)
    {
        var r = NewRig();
        r.Self("navigation.position", """{"latitude":59.91,"longitude":10.75}""");

        r.Time.Advance(InstrumentFreshness.PositionStaleAfter / 2);
        r.Self("navigation.position", $$"""{"latitude":{{latitude}},"longitude":10.75}""");

        await Assert.That((r.Data.Latitude, r.Data.Longitude)).IsEqualTo((59.91, 10.75));
        await Assert.That(r.Data.IsPositionStale).IsFalse();
        await Assert.That(r.DataChanged).IsEqualTo(1);

        r.Time.Advance(InstrumentFreshness.PositionStaleAfter / 2);
        await Assert.That(r.Data.IsPositionStale).IsTrue();
    }

    // --- own track sampling --------------------------------------------

    [Test]
    public async Task Track_SampledOnFirstFix_ThenEveryFiveSeconds()
    {
        var r = NewRig();
        r.Self("navigation.position", """{"latitude":1,"longitude":2}""");
        await Assert.That(r.Track.GetSnapshot().Length).IsEqualTo(1);

        r.Time.Advance(TimeSpan.FromSeconds(4.9));
        r.Self("navigation.position", """{"latitude":1.1,"longitude":2}""");
        await Assert.That(r.Track.GetSnapshot().Length).IsEqualTo(1);

        r.Time.Advance(TimeSpan.FromSeconds(0.1));
        r.Self("navigation.speedOverGround", "3.5");
        await Assert.That(r.Track.GetSnapshot().Length).IsEqualTo(2);

        var last = r.Track.GetSnapshot()[^1];
        await Assert.That(last.Timestamp).IsEqualTo(TestClock.FixedUtcNow.AddSeconds(5));
        await Assert.That(last.Latitude).IsEqualTo(1.1);
        await Assert.That(last.SpeedOverGround).IsEqualTo(3.5);
    }

    [Test]
    public async Task Track_NotSampled_WithoutFix_OrWithoutChange()
    {
        var r = NewRig();
        r.Self("navigation.speedOverGround", "3.5");
        await Assert.That(r.Track.GetSnapshot().Length).IsEqualTo(0);

        r.Self("navigation.position", """{"latitude":1,"longitude":2}""");
        r.Time.Advance(TimeSpan.FromSeconds(10));
        r.Self("some.unknown.path", "1");
        await Assert.That(r.Track.GetSnapshot().Length).IsEqualTo(1);
    }

    [Test]
    public async Task Track_NotSampled_WhileTheFixIsStale()
    {
        // GPS dead, log still talking: the trail gets a gap, not a run of
        // points parked at the last fix.
        var r = NewRig();
        r.Self("navigation.position", """{"latitude":1,"longitude":2}""");
        r.Time.Advance(InstrumentFreshness.PositionStaleAfter);
        await Assert.That(r.Data.IsPositionStale).IsTrue();

        r.Self("navigation.speedThroughWater", "2.0");
        await Assert.That(r.Track.GetSnapshot().Length).IsEqualTo(1);
    }

    // --- instrument freshness --------------------------------------------

    [Test]
    public async Task NullInstrumentValue_WithdrawsIt_AndFires()
    {
        // signalk-derived-data publishes null true wind when it loses an
        // input: the last direction must not stay on screen.
        var r = NewRig();
        r.Self("environment.wind.directionTrue", "3.1");
        r.Self("environment.wind.directionTrue", "null");

        await Assert.That(r.Data.WindDirectionTrue).IsNull();
        await Assert.That(r.Data.IsStale(InstrumentChannel.WindDirectionTrue)).IsTrue();
        await Assert.That(r.DataChanged).IsEqualTo(2);
    }

    [Test]
    public async Task NullTimeToGo_TakesTheOldOneAway_AndFires()
    {
        // Tacking upwind the course provider has no time to go: the last one
        // must not stay on screen.
        var r = NewRig();
        r.Self("navigation.course.calcValues.timeToGo", "1200");
        r.Self("navigation.course.calcValues.timeToGo", "null");

        await Assert.That(r.Data.CourseNextPointTimeToGo).IsNull();
        await Assert.That(r.DataChanged).IsEqualTo(2);
    }

    [Test]
    public async Task NullPosition_AfterAFix_MarksItStale_KeepingTheLastFix()
    {
        var r = NewRig();
        r.Self("navigation.position", """{"latitude":59.91,"longitude":10.75}""");
        r.Self("navigation.position", "null");

        await Assert.That(r.Data.IsPositionStale).IsTrue();
        await Assert.That(r.Data.Latitude).IsEqualTo(59.91);
        await Assert.That(r.DataChanged).IsEqualTo(2);
    }

    [Test]
    public async Task ResubscribeReplay_DoesNotRevive_ADeadCompass()
    {
        // The compass died; the Wi-Fi drops and the server replays its
        // cached heading (same update timestamp) on the new subscription.
        // The chart must keep the heading stale.
        var r = NewRig();
        var sent = TestClock.FixedUtcNow;
        r.SelfAt(sent, "navigation.headingTrue", "1.2");
        r.Time.Advance(InstrumentFreshness.HeadingStaleAfter);
        await Assert.That(r.Data.HeadingTrue).IsNull();

        r.SelfAt(sent, "navigation.headingTrue", "1.2");
        await Assert.That(r.Data.HeadingTrue).IsNull();

        // A live reading carries the next timestamp and restores it.
        r.SelfAt(sent.AddSeconds(6), "navigation.headingTrue", "1.2");
        await Assert.That(r.Data.HeadingTrue).IsEqualTo(1.2);
    }

    // --- callsign -------------------------------------------------------

    [Test]
    public async Task Callsign_StoredWithoutDataChanged()
    {
        var r = NewRig();
        r.Self("communication.callsignVhf", "\"LA1234\"");

        await Assert.That(r.Client.OwnCallsign).IsEqualTo("LA1234");
        await Assert.That(r.DataChanged).IsEqualTo(0);
    }

    [Test]
    [Arguments(true)]     // "value": null
    [Arguments(false)]    // no value at all
    public async Task A_Callsign_Without_A_Value_Is_Taken_Back(bool withNull)
    {
        var r = NewRig();
        r.Self("communication.callsignVhf", "\"LA1234\"");

        if (withNull) r.Self("communication.callsignVhf", "null");
        else r.SelfNoValue("communication.callsignVhf");

        await Assert.That(r.Client.OwnCallsign).IsNull();
        await Assert.That(r.DataChanged).IsEqualTo(0);
    }

    // --- identity -------------------------------------------------------

    [Test]
    public async Task Who_The_Boat_Is_Comes_From_The_Root_Value_Or_Its_Paths_And_Wins_Over_The_Tree_Read()
    {
        var r = NewRig();
        r.Self("", """{"name":"Ona","communication":{"callsignVhf":"HE1234"}}""");
        r.Self("", """{"mmsi":"269123456"}""");
        await Assert.That(r.Client.OwnIdentity).IsEqualTo(new VesselIdentity("Ona", "269123456", "HE1234"));
        await Assert.That(r.DataChanged).IsEqualTo(0);

        r.Self("name", "\"Ona II\"");
        r.Client.SeedOwnIdentity(new("Old name", null, "OLD"));
        await Assert.That(r.Client.OwnIdentity).IsEqualTo(new VesselIdentity("Ona II", "269123456", "HE1234"));
    }

    [Test]
    public async Task A_Read_Fills_What_The_Stream_Never_Told()
    {
        var r = NewRig();
        r.Self("mmsi", "\"111111111\"");
        r.Client.SeedOwnIdentity(new("Ona", "269123456", "HE1234"));

        await Assert.That(r.Client.OwnIdentity).IsEqualTo(new VesselIdentity("Ona", "111111111", "HE1234"));
    }

    [Test]
    public async Task Half_A_Surrogate_Pair_Is_No_Part_Of_An_Identity()
    {
        var r = NewRig();
        r.Self("", """{"name":"\ud800","mmsi":"269123456"}""");

        await Assert.That(r.Client.OwnIdentity).IsEqualTo(new VesselIdentity(null, "269123456", null));
    }

    [Test]
    [Arguments("\"$source\":\"\\ud800\"")]
    [Arguments("\"timestamp\":\"\\ud800\"")]
    [Arguments("\"$source\":7")]
    public async Task A_Broken_Text_Beside_The_Values_Costs_None_Of_Them(string field)
    {
        var r = NewRig();
        r.Client.ProcessMessage($$"""
            {"context":"vessels.self","updates":[{ {{field}},"values":[
              {"path":"\ud800","value":1}, {"path":"navigation.speedOverGround","value":3.5} ]}]}
            """);

        await Assert.That(r.Data.SpeedOverGround).IsEqualTo(3.5);
    }

    // --- anchor ---------------------------------------------------------

    [Test]
    [Arguments(true)]     // "value": null
    [Arguments(false)]    // no value at all
    public async Task Anchor_Position_Sets_And_A_Position_Without_A_Value_Clears_The_Whole_Anchor(bool withNull)
    {
        var r = NewRig();
        r.Self("navigation.anchor.position", """{"latitude":50.1,"longitude":-1.2}""");
        await Assert.That(r.Data.AnchorLatitude).IsEqualTo(50.1);
        await Assert.That(r.Data.AnchorLongitude).IsEqualTo(-1.2);

        r.Self("navigation.anchor.maxRadius", "45");
        await Assert.That(r.Data.AnchorActive).IsTrue();

        if (withNull) r.Self("navigation.anchor.position", "null");
        else r.SelfNoValue("navigation.anchor.position");
        await Assert.That(r.Data.AnchorLatitude).IsNull();
        await Assert.That(r.Data.AnchorActive).IsFalse();
        await Assert.That(r.Data.AnchorMaxRadius).IsNull();
        await Assert.That(r.Data.AnchorIncomplete).IsFalse();
        await Assert.That(r.DataChanged).IsEqualTo(3);
    }

    [Test]
    public async Task Anchor_Position_String_IsIgnored()
    {
        var r = NewRig();
        r.Self("navigation.anchor.position", """{"latitude":50.1,"longitude":-1.2}""");
        r.Self("navigation.anchor.position", "\"weighed\"");

        await Assert.That(r.Data.AnchorLatitude).IsEqualTo(50.1);
        await Assert.That(r.DataChanged).IsEqualTo(1);
    }

    [Test]
    public async Task Anchor_MaxRadius_NumberApplies_NullKeepsPinClearsRadius()
    {
        // Reload between Drop and Set radius: the server replays the pin
        // and then the null maxRadius the previous raise left behind. The
        // pin must survive so the plotter shows "dropped, not armed".
        var r = NewRig();
        r.Self("navigation.anchor.position", """{"latitude":50.1,"longitude":-1.2}""");
        r.Self("navigation.anchor.maxRadius", "45");
        await Assert.That(r.Data.AnchorMaxRadius).IsEqualTo(45.0);
        await Assert.That(r.Data.AnchorIncomplete).IsFalse();

        r.Self("navigation.anchor.maxRadius", "null");
        await Assert.That(r.Data.AnchorLatitude).IsEqualTo(50.1);
        await Assert.That(r.Data.AnchorMaxRadius).IsNull();
        await Assert.That(r.Data.AnchorIncomplete).IsTrue();
    }

    // --- tide -----------------------------------------------------------

    [Test]
    public async Task TideStationDistance_NumberApplies_NullWithdraws()
    {
        // signalk-tides: metres while it picks the station by position,
        // null once the helm configures a station (no distance applies).
        var r = NewRig();
        r.Self("environment.tide.stationDistance", "42000");
        await Assert.That(r.Data.TideStationDistance).IsEqualTo(42000.0);

        r.Self("environment.tide.stationDistance", "null");
        await Assert.That(r.Data.TideStationDistance).IsNull();
    }

    [Test]
    public async Task TideStationDistance_NegativeOrNonNumber_Ignored()
    {
        var r = NewRig();
        r.Self("environment.tide.stationDistance", "1500");
        r.Self("environment.tide.stationDistance", "-1");
        r.Self("environment.tide.stationDistance", "\"far\"");
        await Assert.That(r.Data.TideStationDistance).IsEqualTo(1500.0);
    }

    // --- course ---------------------------------------------------------

    [Test]
    public async Task ActiveRoute_ParentObject_FansOutToLeaves()
    {
        var r = NewRig();
        r.Self("navigation.course.activeRoute",
            """{"href":"/resources/routes/abc","name":"Passage","reverse":false,"pointIndex":2,"pointTotal":7}""");

        await Assert.That(r.Data.ActiveRouteHref).IsEqualTo("/resources/routes/abc");
        await Assert.That(r.Data.ActiveRouteName).IsEqualTo("Passage");
        await Assert.That(r.Data.ActiveRoutePointIndex).IsEqualTo(2);
        await Assert.That(r.Data.ActiveRoutePointTotal).IsEqualTo(7);
        await Assert.That(r.DataChanged).IsEqualTo(1);
    }

    [Test]
    public async Task ActiveRoute_ParentObject_WithoutALeg_DropsTheOneHeld()
    {
        var r = NewRig();
        r.Self("navigation.course.activeRoute",
            """{"href":"/resources/routes/abc","pointIndex":2,"pointTotal":7}""");
        r.Self("navigation.course.activeRoute", """{"href":"/resources/routes/abc"}""");

        await Assert.That(r.Data.ActiveRouteHref).IsEqualTo("/resources/routes/abc");
        await Assert.That(r.Data.ActiveRoutePointIndex).IsNull();
        await Assert.That(r.Data.ActiveRoutePointTotal).IsNull();
    }

    [Test]
    public async Task ActiveRoute_ParentObject_WithoutFields_StillFires()
    {
        var r = NewRig();
        r.Self("navigation.course.activeRoute", """{"reverse":true}""");

        await Assert.That(r.Data.ActiveRouteHref).IsNull();
        await Assert.That(r.DataChanged).IsEqualTo(1);
    }

    [Test]
    public async Task ActiveRoute_ParentObject_SentAgain_IsNoNews()
    {
        var r = NewRig();
        const string route = """{"href":"/resources/routes/abc","pointIndex":2,"pointTotal":7}""";

        r.Self("navigation.course.activeRoute", route);
        r.Self("navigation.course.activeRoute", route);

        await Assert.That(r.DataChanged).IsEqualTo(1);
    }

    [Test]
    public async Task ActiveRoute_Direction_IsKept_AndForgottenWithTheRoute()
    {
        // Undo of a stopped route needs its direction.
        var r = NewRig();
        r.Self("navigation.course.activeRoute", """{"href":"/resources/routes/abc","reverse":true,"pointIndex":2}""");
        await Assert.That(r.Data.ActiveRouteReverse).IsTrue();

        r.Self("navigation.course.activeRoute", """{"href":"/resources/routes/abc","reverse":false,"pointIndex":2}""");
        await Assert.That(r.Data.ActiveRouteReverse).IsFalse();

        r.Self("navigation.course.activeRoute", "null");
        await Assert.That(r.Data.ActiveRouteReverse).IsNull();
    }

    [Test]
    public async Task ActiveRoute_ParentObject_WithoutReverse_IsForward()
    {
        var r = NewRig();
        r.Self("navigation.course.activeRoute.reverse", "true");
        await Assert.That(r.Data.ActiveRouteReverse).IsTrue();

        r.Self("navigation.course.activeRoute", """{"href":"/resources/routes/abc","pointIndex":0}""");

        await Assert.That(r.Data.ActiveRouteReverse).IsFalse();
    }

    [Test]
    public async Task NextPoint_ParentObject_And_PositionLeaf()
    {
        var r = NewRig();
        r.Self("navigation.course.nextPoint",
            """{"type":"RoutePoint","position":{"latitude":10,"longitude":20}}""");
        await Assert.That(r.Data.CourseNextPointLatitude).IsEqualTo(10.0);
        await Assert.That(r.Data.CourseNextPointLongitude).IsEqualTo(20.0);

        r.Self("navigation.course.nextPoint.position", """{"latitude":11,"longitude":21}""");
        await Assert.That(r.Data.CourseNextPointLatitude).IsEqualTo(11.0);
        await Assert.That(r.DataChanged).IsEqualTo(2);
    }

    [Test]
    public async Task PreviousPoint_ParentObject_And_PositionLeaf()
    {
        var r = NewRig();
        r.Self("navigation.course.previousPoint",
            """{"type":"Location","position":{"latitude":-10,"longitude":-20}}""");
        await Assert.That(r.Data.CoursePreviousPointLatitude).IsEqualTo(-10.0);

        r.Self("navigation.course.previousPoint.position", """{"latitude":-11,"longitude":-21}""");
        await Assert.That(r.Data.CoursePreviousPointLongitude).IsEqualTo(-21.0);
    }

    [Test]
    public async Task PreviousPoint_NullParent_ForgetsTheStartOfTheLeg_AndKeepsTheNextPoint()
    {
        var r = NewRig();
        r.Self("navigation.course.nextPoint", """{"position":{"latitude":1,"longitude":2}}""");
        r.Self("navigation.course.previousPoint", """{"position":{"latitude":-10,"longitude":-20}}""");

        r.Self("navigation.course.previousPoint", "null");
        await Assert.That(r.Data.HasPreviousPoint).IsFalse();
        await Assert.That(r.Data.CourseNextPointLatitude).IsEqualTo(1.0);
        await Assert.That(r.DataChanged).IsEqualTo(3);

        // Sent again, it is no news.
        r.Self("navigation.course.previousPoint", "null");
        await Assert.That(r.DataChanged).IsEqualTo(3);
    }

    [Test]
    [Arguments("navigation.course.activeRoute.href")]
    [Arguments("navigation.course.nextPoint")]
    public async Task Course_NullParentOrHref_ClearsCourse(string path)
    {
        var r = NewRig();
        r.Self("navigation.course.activeRoute",
            """{"href":"/resources/routes/abc","name":"Passage","pointIndex":0,"pointTotal":3}""");
        r.Self("navigation.course.nextPoint.position", """{"latitude":1,"longitude":2}""");

        r.Self(path, "null");

        await Assert.That(r.Data.ActiveRouteHref).IsNull();
        await Assert.That(r.Data.CourseNextPointLatitude).IsNull();
        await Assert.That(r.DataChanged).IsEqualTo(3);
    }

    [Test]
    public async Task Course_NullActiveRoute_EndsTheRoute_AndKeepsTheNextPoint()
    {
        // What the server sends, again and again, while a go-to is active.
        var r = NewRig();
        r.Self("navigation.course.activeRoute", """{"href":"/resources/routes/abc","pointIndex":0}""");
        r.Self("navigation.course.nextPoint.position", """{"latitude":1,"longitude":2}""");
        await Assert.That(r.Data.HasActiveCourse).IsTrue();

        r.Self("navigation.course.activeRoute", "null");

        await Assert.That(r.Data.ActiveRouteHref).IsNull();
        await Assert.That(r.Data.ActiveRoutePointIndex).IsNull();
        await Assert.That(r.Data.CourseNextPointLatitude).IsEqualTo(1.0);
    }

    [Test]
    public async Task Course_HrefString_AppliesThroughStringPath()
    {
        var r = NewRig();
        r.Self("navigation.course.activeRoute.href", "\"/resources/routes/xyz\"");

        await Assert.That(r.Data.ActiveRouteHref).IsEqualTo("/resources/routes/xyz");
        await Assert.That(r.DataChanged).IsEqualTo(1);
    }

    // --- course-provider notifications ----------------------------------

    [Test]
    [Arguments("""{"state":"alert","method":["visual"],"message":"Arrived"}""", true)]
    [Arguments("""{"state":"emergency"}""", true)]
    [Arguments("""{"state":"normal"}""", false)]
    [Arguments("""{"state":"cleared"}""", false)]
    [Arguments("""{"message":"no state"}""", true)]
    [Arguments("true", true)]
    [Arguments("false", false)]
    [Arguments("null", false)]
    [Arguments("\"alert\"", false)]
    public async Task CourseNotification_MapsToArmedFlag(string valueJson, bool armed)
    {
        foreach (var path in new[]
                 {
                     "notifications.navigation.course.arrivalCircleEntered",
                     "notifications.navigation.course.perpendicularPassed",
                 })
        {
            var r = NewRig();
            r.Self(path, valueJson);

            var flag = path.EndsWith("arrivalCircleEntered", StringComparison.Ordinal)
                ? r.Data.ArrivalCircleEntered
                : r.Data.PerpendicularPassed;
            await Assert.That(flag).IsEqualTo(armed);
            await Assert.That(r.DataChanged).IsEqualTo(1);
            // Course flags never reach the generic notification store.
            await Assert.That(r.Notifications.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task CourseNotification_ArmedThenCleared_Disarms()
    {
        // As the boat passes: the placeholder, the alert, the null.
        var r = NewRig();
        const string path = "notifications.navigation.course.perpendicularPassed";

        r.Self(path, """{"state":"normal"}""");
        r.Self(path, """{"state":"alert"}""");
        await Assert.That(r.Data.PerpendicularPassed).IsTrue();

        r.Self(path, "null");
        await Assert.That(r.Data.PerpendicularPassed).IsFalse();
    }

    // Servers without the course provider's notifications send plain booleans.
    [Test]
    [Arguments("navigation.course.calcValues.perpendicularPassed")]
    [Arguments("navigation.course.calcValues.arrivalCircleEntered")]
    public async Task CourseFlag_AsCalculatedValue_ArmsAndClears(string path)
    {
        var r = NewRig();
        bool? Flag() => path.EndsWith("arrivalCircleEntered", StringComparison.Ordinal)
            ? r.Data.ArrivalCircleEntered
            : r.Data.PerpendicularPassed;

        r.Self(path, "true");
        await Assert.That(Flag()).IsTrue();
        await Assert.That(r.DataChanged).IsEqualTo(1);

        r.Self(path, "false");
        await Assert.That(Flag()).IsFalse();
        await Assert.That(r.DataChanged).IsEqualTo(2);
    }

    // --- generic notifications ----------------------------------------

    [Test]
    public async Task ServerNotification_ArmsAndClears_FiringOnlyOnChange()
    {
        var r = NewRig();
        r.Self("notifications.mob", """{"state":"emergency","message":"MOB"}""");
        await Assert.That(r.Notifications.Contains("notifications.mob")).IsTrue();
        await Assert.That(r.DataChanged).IsEqualTo(1);

        r.Self("notifications.mob", "null");
        await Assert.That(r.Notifications.Contains("notifications.mob")).IsFalse();
        await Assert.That(r.DataChanged).IsEqualTo(2);

        // Clearing an unknown path is not a change.
        r.Self("notifications.other", "null");
        await Assert.That(r.DataChanged).IsEqualTo(2);
    }

    [Test]
    [Arguments("notifications.mob.a", 54.5)]
    [Arguments("notifications.mob", 54.5)]
    [Arguments("notifications.collision.a", 54.6)]
    public async Task Mob_IsWhereThePlotterThatRaisedItSays_NotWhereTheBoatWas(string path, double latitude)
    {
        var r = NewRig();
        r.Self(path, """
            {"state":"emergency","message":"A","position":{"latitude":54.6,"longitude":10.3},
             "data":{"position":{"latitude":54.5,"longitude":10.2}}}
            """);

        await Assert.That(r.Notifications.TryGet(path, out var entry)).IsTrue();
        await Assert.That(entry!.Latitude).IsEqualTo(latitude);
    }

    // --- radar ----------------------------------------------------------

    [Test]
    public async Task Radar_TargetUnderSelf_LandsInAisStore_WithoutDataChanged()
    {
        var r = NewRig();
        r.Self("radars.r1.targets.7",
            """{"position":{"latitude":1,"longitude":2},"motion":{"course":1.5,"speed":3}}""");

        var v = r.Ais.GetVessels().Single();
        await Assert.That(v.Context).IsEqualTo("radar.r1.7");
        await Assert.That(v.Latitude).IsEqualTo(1.0);
        await Assert.That(v.SpeedOverGround).IsEqualTo(3.0);
        await Assert.That(r.DataChanged).IsEqualTo(0);
    }

    [Test]
    [Arguments("radars.r1.targets.7", """{"position":{"latitude":1,"longitude":2}}""")]
    [Arguments("radars.r1.targets.7.position", """{"latitude":1,"longitude":2}""")]
    public async Task Radar_Target_AgesByTheUpdatesTimestamp(string path, string value)
    {
        // What the browser queued during a sleep arrives late.
        var r = NewRig();
        r.Time.Advance(TimeSpan.FromMinutes(10));
        r.SelfAt(TestClock.FixedUtcNow, path, value);

        await Assert.That(r.Ais.GetVessels().Single().PositionUpdatedUtc).IsEqualTo(TestClock.FixedUtcNow);
    }

    [Test]
    public async Task Radar_Target_AgesOnTheServersClock_OrByItsArrivalWithoutATimestamp()
    {
        var r = NewRig();
        r.Ais.ObserveServerTime(TestClock.FixedUtcNow.AddMinutes(-15));
        r.Time.Advance(TimeSpan.FromMinutes(1));
        r.SelfAt(TestClock.FixedUtcNow.AddMinutes(-15), "radars.r1.targets.7.position", """{"latitude":1,"longitude":2}""");
        await Assert.That(r.Ais.GetVessels().Single().PositionUpdatedUtc).IsEqualTo(TestClock.FixedUtcNow);

        r.Client.ProcessMessage(
            """{"context":"vessels.self","updates":[{"values":[{"path":"radars.r1.targets.7.position","value":{"latitude":1,"longitude":3}}]}]}""");
        await Assert.That(r.Ais.GetVessels().Single().PositionUpdatedUtc).IsEqualTo(TestClock.FixedUtcNow.AddMinutes(1));

        // Older than what is held: the target stays where it is.
        r.SelfAt(TestClock.FixedUtcNow.AddMinutes(-15), "radars.r1.targets.7.position", """{"latitude":1,"longitude":2}""");
        await Assert.That(r.Ais.GetVessels().Single().Longitude).IsEqualTo(3.0);
    }

    [Test]
    public async Task Radar_LostTarget_LeavesAisStore()
    {
        // ARPA gives a target up: the plugin sends it once more with
        // status "lost". The chart drops it instead of leaving a ghost
        // on its last position.
        var r = NewRig();
        r.Self("radars.r1.targets.7", """{"status":"tracking","position":{"latitude":1,"longitude":2}}""");
        r.Self("radars.r1.targets.8", """{"status":"tracking","position":{"latitude":3,"longitude":4}}""");
        await Assert.That(r.Ais.GetVessels().Count).IsEqualTo(2);

        r.Self("radars.r1.targets.7", """{"status":"lost","position":{"latitude":1,"longitude":2}}""");

        await Assert.That(r.Ais.GetVessels().Single().Context).IsEqualTo("radar.r1.8");
    }

    [Test]
    [Arguments("acquiring")]
    [Arguments("tracking")]
    [Arguments("LOST")]
    public async Task Radar_TargetNotLost_Stays(string status)
    {
        var r = NewRig();
        r.Self("radars.r1.targets.7", $$$"""{"status":"{{{status}}}","position":{"latitude":1,"longitude":2}}""");

        await Assert.That(r.Ais.GetVessels().Single().Latitude).IsEqualTo(1.0);
    }

    [Test]
    [Arguments("radars.r1.targets.7", "null")]
    [Arguments("radars.r1.targets.7", """{"status":"lost"}""")]
    [Arguments("radars.r1.targets.7.status", "\"lost\"")]
    public async Task Radar_LostTarget_FollowsTheTimestamps_NotTheArrival(string path, string lost)
    {
        // A reconnect replays the server's cached paths in any order.
        var r = NewRig();
        const string position = "radars.r1.targets.7.position";
        const string fix = """{"latitude":1,"longitude":2}""";
        r.Time.Advance(TimeSpan.FromMinutes(1));
        DateTime At(int seconds) => TestClock.FixedUtcNow.AddSeconds(seconds);
        r.SelfAt(At(10), position, fix);

        r.SelfAt(At(5), path, lost);
        await Assert.That(r.Ais.GetVessels().Count).IsEqualTo(1);

        r.SelfAt(At(20), path, lost);
        await Assert.That(r.Ais.GetVessels()).IsEmpty();

        r.SelfAt(At(10), position, fix);
        r.SelfAt(At(20), position, fix);
        await Assert.That(r.Ais.GetVessels()).IsEmpty();

        // Found again.
        r.SelfAt(At(21), position, fix);
        await Assert.That(r.Ais.GetVessels().Count).IsEqualTo(1);
    }

    [Test]
    public async Task Radar_PowerAndRange_LandInRadarStateStore_WithoutDataChanged()
    {
        // The mayara plugin relays mayara's control values onto the
        // host stream as bare numbers: power 2 = transmit, range metres.
        var r = NewRig();
        r.Self("radars.nav0231A.controls.power", "2");
        r.Self("radars.nav0231A.controls.range", "1852");

        var entry = r.Radar.Entries["nav0231A"];
        await Assert.That(entry.Status).IsEqualTo("transmit");
        await Assert.That(entry.Range).IsEqualTo(1852);
        await Assert.That(r.Ais.GetVessels()).IsEmpty();
        await Assert.That(r.DataChanged).IsEqualTo(0);
    }

    [Test]
    public async Task Radar_Control_StampedWithTheUpdatesTimestamp()
    {
        // signalk-server replays its cached values on resubscribe with
        // the timestamp it stamped on receipt: the store keeps that age
        // (mapped onto the client clock) instead of the arrival time.
        var r = NewRig();
        r.Time.Advance(TimeSpan.FromMinutes(10));
        r.SelfAt(TestClock.FixedUtcNow, "radars.nav0231A.controls.power", "2");

        await Assert.That(r.Radar.Entries["nav0231A"].StatusUtc).IsEqualTo(TestClock.FixedUtcNow);
        await Assert.That(r.Radar.Covers("nav0231A")).IsTrue();
    }

    [Test]
    public async Task Radar_OtherControl_LandsNowhere()
    {
        var r = NewRig();
        r.Self("radars.nav0231A.controls.gain", "50");

        await Assert.That(r.Radar.Entries).IsEmpty();
        await Assert.That(r.Radar.Covers("nav0231A")).IsFalse();
        await Assert.That(r.Ais.GetVessels()).IsEmpty();
    }

    // --- generic fallbacks ---------------------------------------------

    [Test]
    public async Task Bool_KnownPath_Applies()
    {
        var r = NewRig();
        r.Self("navigation.course.calcValues.arrivalCircleEntered", "true");

        await Assert.That(r.Data.ArrivalCircleEntered).IsTrue();
        await Assert.That(r.DataChanged).IsEqualTo(1);
    }

    [Test]
    public async Task String_KnownPath_Applies()
    {
        var r = NewRig();
        r.Self("steering.autopilot.state", "\"auto\"");

        await Assert.That(r.Data.AutopilotState).IsEqualTo("auto");
        await Assert.That(r.DataChanged).IsEqualTo(1);
    }

    [Test]
    public async Task AutoAdvance_IsTakenAsSent_AndANullTellsNothing()
    {
        var r = NewRig();
        r.Self("navigation.course.autoAdvance", "\"later\"");
        r.Self("navigation.course.autoAdvance", "null");

        await Assert.That(r.Data.ServerAutoAdvance?.Raw).IsEqualTo("later");
        await Assert.That(r.DataChanged).IsEqualTo(1);
    }

    [Test]
    public async Task Number_KnownPath_Applies()
    {
        var r = NewRig();
        r.Self("environment.depth.belowSurface", "12.5");
        r.Self("navigation.magneticVariation", "0.05");

        await Assert.That(r.Data.DepthBelowSurface).IsEqualTo(12.5);
        await Assert.That(r.Data.MagneticVariation).IsEqualTo(0.05);
        await Assert.That(r.DataChanged).IsEqualTo(2);
    }

    [Test]
    public async Task UnknownPath_OrWrongShape_NoEvent()
    {
        var r = NewRig();
        r.Self("some.unknown.path", "1");
        r.Self("some.unknown.flag", "true");
        r.Self("some.unknown.text", "\"x\"");
        r.Self("navigation.speedOverGround", "\"fast\"");
        r.Self("navigation.speedOverGround", """{"a":1}""");

        await Assert.That(r.DataChanged).IsEqualTo(0);
        await Assert.That(r.Data.SpeedOverGround).IsNull();
    }

    [Test]
    public async Task EveryUpdate_MarksDataReceived_EvenWithoutValues()
    {
        var r = NewRig();
        r.Client.ProcessMessage("""{"context":"vessels.self","updates":[{"timestamp":"2025-01-01T12:00:00.000Z"}]}""");

        await Assert.That(r.Data.LastReceivedUtc).IsNotNull();
        await Assert.That(r.DataChanged).IsEqualTo(0);
    }

    [Test]
    public async Task MultipleValues_InOneDelta_FireOnce()
    {
        var r = NewRig();
        r.Client.ProcessMessage("""
            {"context":"vessels.self","updates":[
              {"values":[
                {"path":"navigation.speedOverGround","value":3.1},
                {"path":"navigation.headingTrue","value":1.2}]},
              {"values":[
                {"path":"environment.wind.speedApparent","value":7.0}]}]}
            """);

        await Assert.That(r.Data.SpeedOverGround).IsEqualTo(3.1);
        await Assert.That(r.Data.HeadingTrue).IsEqualTo(1.2);
        await Assert.That(r.Data.WindSpeedApparent).IsEqualTo(7.0);
        await Assert.That(r.DataChanged).IsEqualTo(1);
    }

    [Test]
    public async Task UrnSelfContext_RoutesAsSelf_OnceKnown()
    {
        var r = NewRig();
        r.Client.SetSelfContext("urn:mrn:imo:mmsi:123456789");
        r.Client.ProcessMessage("""
            {"context":"vessels.urn:mrn:imo:mmsi:123456789","updates":[
              {"values":[{"path":"navigation.speedOverGround","value":2.0}]}]}
            """);

        await Assert.That(r.Data.SpeedOverGround).IsEqualTo(2.0);
        await Assert.That(r.Ais.GetVessels()).IsEmpty();
    }

    [Test]
    public async Task OtherVesselContext_GoesToAis_NotSelf()
    {
        var r = NewRig();
        r.Client.ProcessMessage("""
            {"context":"vessels.urn:mrn:imo:mmsi:987654321","updates":[
              {"timestamp":"2025-01-01T11:59:00.000Z","values":[
                {"path":"navigation.position","value":{"latitude":5,"longitude":6}},
                {"path":"navigation.speedOverGround","value":4.0}]}]}
            """);

        await Assert.That(r.Data.SpeedOverGround).IsNull();
        await Assert.That(r.DataChanged).IsEqualTo(0);
        var v = r.Ais.GetVessels().Single();
        await Assert.That(v.Mmsi).IsEqualTo("987654321");
        await Assert.That(v.SpeedOverGround).IsEqualTo(4.0);
        // The wire timestamp, not arrival time, drives AIS staleness.
        await Assert.That(v.LastAisSeen).IsEqualTo(TestClock.FixedUtcNow.AddMinutes(-1));
    }

    // --- Signal K Collision Alerts plugin ------------------------------

    [Test]
    public async Task CollisionAlertNotification_ParsesDataIntoStore()
    {
        var r = NewRig();
        r.Self("notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567", """
            {"state":"alarm","method":["visual","sound"],
             "message":"Collision risk: ALPHA, CPA 0.42 NM in 6 min",
             "id":"n1","status":{"silenced":false,"acknowledged":false,"canSilence":true,"canAcknowledge":true,"canClear":true},
             "data":{"targetRef":"vessels.urn:mrn:imo:mmsi:211234567","source":"ais","cpa":778,"tcpa":360,"range":4100,"targetCog":1.5,"targetSog":5}}
            """, "notificationsApi");

        var n = r.Notifications.Active.Single();
        await Assert.That(n.Path).IsEqualTo("notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567");
        await Assert.That(n.Source).IsEqualTo("notificationsApi");
        await Assert.That(n.Collision).IsEqualTo(new CollisionAlertData(
            "vessels.urn:mrn:imo:mmsi:211234567", "ais", 778, 360, 4100, 1.5, 5));
        await Assert.That(n.TargetRef).IsEqualTo("vessels.urn:mrn:imo:mmsi:211234567");
        await Assert.That(n.Message).IsEqualTo("Collision risk: ALPHA, CPA 0.42 NM in 6 min");
        await Assert.That(r.DataChanged).IsEqualTo(1);
    }

    [Test]
    public async Task CollisionAlertNotification_MalformedData_StoredWithoutCollision()
    {
        var r = NewRig();
        r.Self("notifications.navigation.closestApproach.radar:r1",
            """{"state":"warn","message":"Collision risk: r1","data":{"cpa":1}}""");

        var n = r.Notifications.Active.Single();
        await Assert.That(n.Collision).IsNull();
        await Assert.That(n.Severity).IsEqualTo(AlarmSeverity.Warn);
    }

    [Test]
    public async Task OtherNotification_DataBlockIgnored()
    {
        // Only the Collision Alerts prefix is read as collision data, so a
        // look-alike data block on another path can't masquerade as one.
        var r = NewRig();
        r.Self("notifications.security.collision.x",
            """{"state":"alarm","message":"m","data":{"targetRef":"vessels.x","cpa":1,"tcpa":2}}""");

        await Assert.That(r.Notifications.Active.Single().Collision).IsNull();
    }

    [Test]
    [Arguments("1", 1)]
    [Arguments("0", 0)]
    [Arguments("2", 1)]
    public async Task CollisionAlertsPaused_Applied(string wire, int expected)
    {
        var r = NewRig();
        r.Self("navigation.collisionAlerts.paused", wire);

        await Assert.That(r.Data.CollisionAlertsPaused).IsEqualTo(expected);
        await Assert.That(r.DataChanged).IsEqualTo(1);
    }

    [Test]
    public async Task CollisionAlertsStatus_StampedWithTheDeltaTimestamp_ThenUnknown()
    {
        // The rig's updates carry 12:00:00Z; the client clock is 3 s on.
        // A replayed cached heartbeat keeps its real age.
        var r = NewRig();
        r.Time.Advance(TimeSpan.FromSeconds(3));
        r.SelfAt(TestClock.FixedUtcNow, "navigation.collisionAlerts.status", """{"evaluating":true,"preset":"coastal","quiet":null}""");

        await Assert.That(r.Data.CollisionAlertsStatus).IsEqualTo(new CollisionAlertsStatus(
            true, CollisionAlertsPreset.Coastal, CollisionAlertsQuiet.None, TestClock.FixedUtcNow));

        r.Self("navigation.collisionAlerts.status", "null");
        await Assert.That(r.Data.CollisionAlertsStatus).IsNull();
        await Assert.That(r.DataChanged).IsEqualTo(2);
    }

    [Test]
    public async Task CollisionAlertsStatus_NoTimestamp_UsesArrival()
    {
        var r = NewRig();
        r.Time.Advance(TimeSpan.FromSeconds(3));
        r.Client.ProcessMessage("""
            {"context":"vessels.self","updates":[{"values":[
              {"path":"navigation.collisionAlerts.status","value":{"evaluating":true}}]}]}
            """);
        await Assert.That(r.Data.CollisionAlertsStatus!.ReceivedUtc).IsEqualTo(TestClock.FixedUtcNow.AddSeconds(3));
    }

    [Test]
    public async Task CollisionAlertsStatus_AnOlderHeartbeat_DoesNotReplaceTheNewer()
    {
        var r = NewRig();
        r.Time.Advance(TimeSpan.FromMinutes(1));
        r.SelfAt(TestClock.FixedUtcNow.AddSeconds(30), "navigation.collisionAlerts.status", """{"evaluating":true}""");
        r.SelfAt(TestClock.FixedUtcNow, "navigation.collisionAlerts.status", """{"evaluating":false}""");

        await Assert.That(r.Data.CollisionAlertsStatus!.Evaluating).IsTrue();
        await Assert.That(r.Data.CollisionAlertsStatus!.ReceivedUtc).IsEqualTo(TestClock.FixedUtcNow.AddSeconds(30));
    }

    [Test]
    [Arguments("""{"evaluating":"yes"}""")]
    [Arguments("""{"preset":"coastal"}""")]
    [Arguments("1")]
    [Arguments("\"on\"")]
    public async Task CollisionAlertsStatus_Malformed_ReadsAsNotEvaluating(string json)
    {
        var r = NewRig();
        r.Self("navigation.collisionAlerts.status", json);
        await Assert.That(r.Data.CollisionAlertsStatus!.Evaluating).IsFalse();
    }

    [Test]
    public async Task CollisionAlertNotification_WithoutData_TargetRefFromOther()
    {
        // Servers without notification management: DeltaAlarmSink puts
        // the target's path in `other`.
        var r = NewRig();
        r.Self("notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567",
            """{"state":"alarm","message":"m","other":"vessels.urn:mrn:imo:mmsi:211234567"}""", "collision-alerts");
        r.Self("notifications.navigation.closestApproach.radar:r1-7",
            """{"state":"alarm","message":"m","other":"free text, not a path"}""", "collision-alerts");
        r.Self("notifications.security.collision.x",
            """{"state":"alarm","message":"m","other":"vessels.urn:mrn:imo:mmsi:1"}""");

        var byPath = r.Notifications.Active.ToDictionary(n => n.Path, n => n.TargetRef);
        await Assert.That(byPath["notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567"])
            .IsEqualTo("vessels.urn:mrn:imo:mmsi:211234567");
        await Assert.That(byPath["notifications.navigation.closestApproach.radar:r1-7"]).IsNull();
        await Assert.That(byPath["notifications.security.collision.x"]).IsNull();
    }

    [Test]
    public async Task ClosestApproach_OnTargetContext_LandsOnTheVessel()
    {
        var r = NewRig();
        r.Client.ProcessMessage("""
            {"context":"vessels.urn:mrn:imo:mmsi:987654321","updates":[
              {"$source":"collision-alerts","timestamp":"2025-01-01T11:59:50.000Z","values":[
                {"path":"navigation.position","value":{"latitude":5,"longitude":6}},
                {"path":"navigation.state","value":"Restricted Manouverability"},
                {"path":"navigation.closestApproach","value":{"distance":778,"timeTo":360}}]}]}
            """);

        var v = r.Ais.GetVessels().Single();
        await Assert.That(v.ServerCpaMetres).IsEqualTo(778);
        await Assert.That(v.ServerTcpaSeconds).IsEqualTo(360);
        await Assert.That(v.ServerCpaUpdatedUtc).IsEqualTo(TestClock.FixedUtcNow.AddSeconds(-10));
        await Assert.That(v.NavigationState).IsEqualTo("restricted manouverability");
        await Assert.That(r.DataChanged).IsEqualTo(0);
    }

    [Test]
    public async Task CollisionAlertsStatus_GapIsTheShortestRecent()
    {
        // One heartbeat held up two minutes doesn't make the plugin look slow.
        var r = NewRig();
        r.Time.Advance(TimeSpan.FromMinutes(5));
        foreach (var t in new[] { "12:00:00", "12:00:30", "12:02:30", "12:03:00" })
            r.Client.ProcessMessage(
                $$$"""{"context":"vessels.self","updates":[{"timestamp":"2025-01-01T{{{t}}}.000Z","values":[{"path":"navigation.collisionAlerts.status","value":{"evaluating":true}}]}]}""");
        await Assert.That(r.Data.CollisionAlertsStatusGap).IsEqualTo(TimeSpan.FromSeconds(30));
    }
    // --- Collision Alerts vs other publishers of the same paths -------
    // Wire shapes as seen on signalk-server 2.31.0 / 2.38.0 with Collision
    // Alerts 0.10.1 and SK Derived Data 1.48.0.

    private const string CaPath = "notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567";
    private const string DdKey = "notifications.navigation.closestApproach|derived-data|urn:mrn:imo:mmsi:211234567";

    private const string PluginManaged = """
        {"state":"alarm","method":["visual","sound"],"message":"Collision risk: ALPHA, CPA 0.00 NM in 2 min",
         "id":"ca-1","status":{"silenced":false,"acknowledged":false,"canSilence":true,"canAcknowledge":true,"canClear":true},
         "data":{"targetRef":"vessels.urn:mrn:imo:mmsi:211234567","source":"ais","cpa":2,"tcpa":98}}
        """;

    private const string DerivedData = """
        {"state":"alarm","method":["visual","sound"],"message":"Crossing vessel ALPHA 2.51 m away in 1.56  minutes",
         "other":"vessels.urn:mrn:imo:mmsi:211234567","cpaPositions":{},"timestamp":"2026-12-05T09:21:18.075Z",
         "id":"dd-1","status":{"silenced":false,"acknowledged":false,"canSilence":true,"canAcknowledge":true,"canClear":false}}
        """;

    [Test]
    public async Task DerivedDataNotification_OnThePluginsPath_KeptApart()
    {
        // Both publish on the same path: neither may overwrite the other,
        // and Derived Data's must not pass for the plugin's.
        var r = NewRig();
        r.Self(CaPath, PluginManaged, "notificationsApi");
        r.Self(CaPath, DerivedData, "derived-data");

        await Assert.That(r.Notifications.TryGet(CaPath, out var plugin)).IsTrue();
        await Assert.That(plugin.Id).IsEqualTo("ca-1");
        await Assert.That(plugin.Collision).IsNotNull();
        await Assert.That(r.Notifications.TryGet(DdKey, out var dd)).IsTrue();
        await Assert.That(dd.Id).IsEqualTo("dd-1");
        await Assert.That(dd.Source).IsEqualTo("derived-data");
        await Assert.That(dd.TargetRef).IsEqualTo("vessels.urn:mrn:imo:mmsi:211234567");
        await Assert.That(dd.Collision).IsNull();
        await Assert.That(r.Notifications.AnyWithPrefix(CollisionAlertPaths.Prefix)).IsTrue();
    }

    [Test]
    public async Task DerivedDataOnly_NothingOnThePluginsPath()
    {
        var r = NewRig();
        r.Self(CaPath, DerivedData, "derived-data");

        await Assert.That(r.Notifications.Contains(CaPath)).IsFalse();
        await Assert.That(r.Notifications.AnyWithPrefix(CollisionAlertPaths.Prefix)).IsFalse();
        await Assert.That(r.Notifications.Contains(DdKey)).IsTrue();
    }

    [Test]
    public async Task DerivedDataClear_ClearsOnlyItsOwn()
    {
        var r = NewRig();
        r.Self(CaPath, PluginManaged, "notificationsApi");
        r.Self(CaPath, DerivedData, "derived-data");

        r.Self(CaPath, """{"state":"normal","timestamp":"2026-12-05T09:24:23.367Z","other":"vessels.urn:mrn:imo:mmsi:211234567","method":[]}""", "derived-data");

        await Assert.That(r.Notifications.Contains(DdKey)).IsFalse();
        await Assert.That(r.Notifications.Contains(CaPath)).IsTrue();
    }

    [Test]
    public async Task PluginClearThroughTheApi_ClearsThePlugins()
    {
        // Managed clear: state normal, data still attached.
        var r = NewRig();
        r.Self(CaPath, PluginManaged, "notificationsApi");
        r.Self(CaPath, DerivedData, "derived-data");

        r.Self(CaPath, PluginManaged.Replace("\"state\":\"alarm\"", "\"state\":\"normal\""), "notificationsApi");

        await Assert.That(r.Notifications.Contains(CaPath)).IsFalse();
        await Assert.That(r.Notifications.Contains(DdKey)).IsTrue();
    }

    [Test]
    public async Task ApiNotification_WithoutData_PluginsOnlyByItsId()
    {
        // Through the Notifications API $source names the server, so the
        // payload decides: a known plugin id is the plugin's, anything else
        // without the plugin's data block is not.
        var r = NewRig();
        r.Self(CaPath, PluginManaged, "notificationsApi");

        r.Self(CaPath, """{"state":"warn","message":"other","id":"x-9"}""", "notificationsApi");
        r.Self(CaPath, """{"state":"warn","message":"Collision risk: ALPHA","id":"ca-1"}""", "notificationsApi");

        await Assert.That(r.Notifications.TryGet(CaPath, out var plugin)).IsTrue();
        await Assert.That(plugin.Severity).IsEqualTo(AlarmSeverity.Warn);
        await Assert.That(r.Notifications.Contains(
            "notifications.navigation.closestApproach|notificationsApi|urn:mrn:imo:mmsi:211234567")).IsTrue();
    }

    [Test]
    public async Task ApiNotification_PluginDataWithUnusableNumbers_StillThePlugins()
    {
        // data.targetRef names the plugin's block; the banner falls back to
        // the message text.
        var r = NewRig();
        r.Self(CaPath, """{"state":"warn","message":"Collision risk: ALPHA","id":"ca-2","data":{"targetRef":"vessels.urn:mrn:imo:mmsi:211234567","cpa":"x"}}""",
            "notificationsApi");

        await Assert.That(r.Notifications.TryGet(CaPath, out var plugin)).IsTrue();
        await Assert.That(plugin.Collision).IsNull();
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("Collision-Alerts")]
    [Arguments("signalk-server")]
    public async Task ClosestApproachNotification_FromAnyoneButThePlugin_NotThePlugins(string? source)
    {
        // Even with the plugin's data block: only its $source, or the
        // Notifications API, speaks for it.
        var r = NewRig();
        r.Self(CaPath, PluginManaged, source);

        await Assert.That(r.Notifications.Contains(CaPath)).IsFalse();
        await Assert.That(r.Notifications.Active.Single().Collision).IsNull();
    }

    [Test]
    public async Task NullClear_GoesToThePublisherItCameFrom()
    {
        var r = NewRig();
        r.Self(CaPath, PluginManaged, "notificationsApi");
        r.Self(CaPath, DerivedData, "derived-data");

        r.Self(CaPath, "null", "derived-data");
        await Assert.That(r.Notifications.Contains(DdKey)).IsFalse();
        await Assert.That(r.Notifications.Contains(CaPath)).IsTrue();

        r.Self(CaPath, "null", "notificationsApi");
        await Assert.That(r.Notifications.Contains(CaPath)).IsFalse();
    }

    [Test]
    public async Task NullClearThroughTheApi_AlsoClearsAnotherApiPublishersAlarm()
    {
        // A null through the Notifications API carries nothing to tell
        // whose it was: both the plugin's and another API publisher's go.
        var r = NewRig();
        r.Self(CaPath, PluginManaged, "notificationsApi");
        r.Self(CaPath, """{"state":"warn","message":"other","id":"x-9"}""", "notificationsApi");
        r.Self(CaPath, DerivedData, "derived-data");
        string apiKey = "notifications.navigation.closestApproach|notificationsApi|urn:mrn:imo:mmsi:211234567";
        await Assert.That(r.Notifications.Contains(apiKey)).IsTrue();

        r.Self(CaPath, "null", "notificationsApi");

        await Assert.That(r.Notifications.Contains(CaPath)).IsFalse();
        await Assert.That(r.Notifications.Contains(apiKey)).IsFalse();
        await Assert.That(r.Notifications.Contains(DdKey)).IsTrue();
    }

    [Test]
    public async Task OtherNotificationPaths_UnaffectedBySource()
    {
        var r = NewRig();
        r.Self("notifications.environment.depth.belowKeel", """{"state":"alarm","message":"shallow"}""", "derived-data");
        await Assert.That(r.Notifications.Active.Single().Path).IsEqualTo("notifications.environment.depth.belowKeel");
    }

    [Test]
    [Arguments("derived-data")]
    [Arguments(null)]
    public async Task ClosestApproach_FromAnyoneButThePlugin_Dropped(string? source)
    {
        // SK Derived Data reports every vessel in range; it must not mark
        // targets as judged by the plugin.
        var r = NewRig();
        string update = source is null ? "{" : $"{{\"$source\":\"{source}\",";
        r.Client.ProcessMessage($$$"""
            {"context":"vessels.urn:mrn:imo:mmsi:987654321","updates":[
              {{{update}}}"timestamp":"2025-01-01T11:59:50.000Z","values":[
                {"path":"navigation.position","value":{"latitude":5,"longitude":6}},
                {"path":"navigation.closestApproach","value":{"distance":2.5,"timeTo":93}}]}]}
            """);

        var v = r.Ais.GetVessels().Single();
        await Assert.That(v.ServerCpaUpdatedUtc).IsNull();
        await Assert.That(v.Latitude).IsEqualTo(5);
    }

    [Test]
    public async Task ClosestApproach_DerivedDataNull_DoesNotClearThePlugins()
    {
        var r = NewRig();
        r.Client.ProcessMessage("""
            {"context":"vessels.urn:mrn:imo:mmsi:987654321","updates":[
              {"$source":"collision-alerts","values":[{"path":"navigation.position","value":{"latitude":5,"longitude":6}},
                {"path":"navigation.closestApproach","value":{"distance":778,"timeTo":360}}]},
              {"$source":"derived-data","values":[{"path":"navigation.closestApproach","value":null}]}]}
            """);

        await Assert.That(r.Ais.GetVessels().Single().ServerCpaMetres).IsEqualTo(778);
    }

    [Test]
    public async Task PausedFromThePlugin_ProvesItIsThere()
    {
        var r = NewRig();
        r.Self("navigation.collisionAlerts.paused", "0", "collision-alerts");

        await Assert.That(r.Data.CollisionAlertsSeen).IsTrue();
        await Assert.That(r.Data.CollisionAlertsPaused).IsEqualTo(0);
        await Assert.That(r.DataChanged).IsEqualTo(1);
    }

    [Test]
    [Arguments("derived-data")]
    [Arguments(null)]
    public async Task PausedFromAnyoneElse_AppliedButProvesNothing(string? source)
    {
        // The flag still counts (a pause only ever means more local
        // alarms), but it says nothing about who is on the server.
        var r = NewRig();
        r.Self("navigation.collisionAlerts.paused", "1", source);

        await Assert.That(r.Data.CollisionAlertsSeen).IsFalse();
        await Assert.That(r.Data.CollisionAlertsPaused).IsEqualTo(1);
    }

    [Test]
    public async Task StatusHeartbeatFromThePlugin_ProvesItIsThere()
    {
        var r = NewRig();
        r.Self("navigation.collisionAlerts.status", """{"evaluating":true}""", "derived-data");
        await Assert.That(r.Data.CollisionAlertsSeen).IsFalse();
        r.Self("navigation.collisionAlerts.status", """{"evaluating":true}""", "collision-alerts");
        await Assert.That(r.Data.CollisionAlertsSeen).IsTrue();
    }
}
