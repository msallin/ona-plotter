using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests.Services.Signalk;

/// <summary>
/// What a plotter that connects takes from the server's list of
/// notifications, beside what the stream tells it. The list is held back until
/// a test answers, so the stream can speak in between.
/// </summary>
public class SignalkNotificationsSeederTests
{
    private const string Dragging = "notifications.navigation.anchor.dragging";
    private const string OwnContext = "vessels.urn:mrn:imo:mmsi:261006533";
    private const string OddContext = "vessels.odd";
    private const string PluginCpa = "notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567";

    [Test]
    public async Task AnAlarmBehindAClearedOne_IsShown_AsItsDeltaWouldShowIt()
    {
        var boat = new Boat();
        boat.Lists("a1", Dragging, """{"state":"normal","message":"Anchor dragging","id":"a1"}""");
        const string standing = """
            {"state":"alarm","message":"Anchor dragging","id":"b1","method":["visual"],"location":"Bow",
             "status":{"silenced":true,"acknowledged":false,"canSilence":true,"canAcknowledge":true}}
            """;
        boat.Lists("b1", Dragging, standing);

        var seed = boat.SeedAsync();
        // The stream states the last write at the path only.
        boat.Hears(Dragging, """{"state":"normal","message":"Anchor dragging","id":"a1"}""");
        await Assert.That(boat.Store.Count).IsEqualTo(0);
        boat.Answers();

        await Assert.That(await seed).IsTrue();
        var shown = boat.Store.Active.Single();
        await Assert.That((shown.Path, shown.Severity, shown.Id, shown.Location, shown.MethodIncludesSound))
            .IsEqualTo((Dragging, AlarmSeverity.Danger, "b1", "Bow", (bool?)false));
        await Assert.That(shown.Status).IsEqualTo(new NotificationStatus(true, false, true, true));
        await Assert.That(boat.ChangesTold).IsEqualTo(1);
        // Stated by the stream after all, it is the same alarm.
        await Assert.That(boat.Hears(Dragging, standing)).IsFalse();
    }

    [Test]
    [Arguments("""{"state":"normal","id":"b1"}""")]
    // Without an id whatever stood there is over.
    [Arguments("null")]
    public async Task AnAlarmTheStreamEndsWhileTheListIsOnItsWay_IsNotShown(string ending)
    {
        var boat = new Boat();
        boat.Lists("b1", Dragging, """{"state":"alarm","message":"m","id":"b1"}""");

        var seed = boat.SeedAsync();
        boat.Hears(Dragging, ending);
        boat.Answers();

        await Assert.That(await seed).IsTrue();
        await Assert.That(boat.Store.Count).IsEqualTo(0);
        await Assert.That(boat.ChangesTold).IsEqualTo(0);
    }

    [Test]
    public async Task WhatThePathShowsAlready_IsNewerThanTheList()
    {
        var boat = new Boat();
        boat.Lists("b1", Dragging, """{"state":"alarm","message":"old","id":"b1"}""");

        var seed = boat.SeedAsync();
        boat.Hears(Dragging, """{"state":"warn","message":"new","id":"b1"}""");
        boat.Answers();
        await seed;

        await Assert.That(boat.Store.Active.Single().Message).IsEqualTo("new");
    }

    [Test]
    [Arguments("notifications.mob.b1", OwnContext)]
    // The $source in their store keys is not in the list.
    [Arguments("notifications.nmea.alarm.technical.20.8196", OwnContext)]
    [Arguments(PluginCpa, OwnContext)]
    // An arrival is the course's.
    [Arguments("notifications.navigation.course.arrivalCircleEntered", OwnContext)]
    [Arguments(Dragging, "vessels.urn:mrn:imo:mmsi:211000000")]
    [Arguments("navigation.anchor", OwnContext)]
    [Arguments(null, OwnContext)]
    public async Task WhatOthersRecoverOrAnotherVesselRaised_IsLeftAlone(string? path, string context)
    {
        var boat = new Boat();
        boat.Lists("b1", path, """{"state":"emergency","message":"m","id":"b1"}""", context);

        boat.Answers();

        await Assert.That(await boat.SeedAsync()).IsTrue();
        await Assert.That(boat.Store.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AnEntryWithoutAValue_CostsNoOther()
    {
        var boat = new Boat();
        boat.Lists("a1", "notifications.a", null);
        boat.Lists("b1", Dragging, """{"state":"alarm","message":"m","id":"b1"}""");

        boat.Answers();
        await boat.SeedAsync();

        await Assert.That(boat.Store.Active.Select(n => n.Path)).IsEquivalentTo([Dragging]);
    }

    [Test]
    public async Task EntriesThatCannotBeApplied_HideNoAlarmBehindThem_AndAreLoggedOnce()
    {
        var boat = new Boat();
        boat.Lists("a1", "notifications.a", """{"state":"alarm","message":"m","id":"a1"}""", OddContext);
        boat.Lists("a2", "notifications.b", """{"state":"alarm","message":"m","id":"a2"}""", OddContext);
        boat.Lists("b1", Dragging, """{"state":"alarm","message":"m","id":"b1"}""");

        boat.Answers();

        // The list would be the same the next time.
        await Assert.That(await boat.SeedAsync()).IsTrue();
        await Assert.That(boat.Store.Active.Select(n => n.Path)).IsEquivalentTo([Dragging]);
        await Assert.That(boat.ChangesTold).IsEqualTo(1);
        await Assert.That(boat.Log.Entries.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("")] // as the server names our own in the list
    [Arguments(OwnContext)]
    public async Task AnAlarmOfTheCollisionAlertsPlugin_IsShownAsThePlugins(string context)
    {
        var boat = new Boat();
        boat.Lists("c1", PluginCpa,
            """{"state":"alarm","message":"CPA","id":"c1","data":{"targetRef":"vessels.urn:mrn:imo:mmsi:211234567"}}""", context);

        boat.Answers();
        await boat.SeedAsync();

        await Assert.That(boat.Store.Contains(PluginCpa)).IsTrue();
    }

    [Test]
    [Arguments("alarm", false, "warn", false)]
    [Arguments("emergency", false, "alarm", false)]
    // What is acknowledged does not show, but for an emergency.
    [Arguments("warn", false, "alarm", true)]
    [Arguments("emergency", true, "alarm", false)]
    public async Task OfSeveralAtOnePath_TheOneTheHelmHasToSeeIsShown(
        string shown, bool isShownAcknowledged, string other, bool isOtherAcknowledged)
    {
        foreach (bool isShownFirst in new[] { true, false })
        {
            var boat = new Boat();
            (string Id, string State, bool IsAcknowledged)[] both = [("s", shown, isShownAcknowledged), ("o", other, isOtherAcknowledged)];
            foreach (var (id, state, isAcknowledged) in isShownFirst ? both : both.Reverse())
            {
                boat.Lists(id, Dragging, JsonSerializer.Serialize(
                    new { state, message = "m", id, status = new { acknowledged = isAcknowledged } }));
            }

            boat.Answers();
            await boat.SeedAsync();

            await Assert.That(boat.Store.Active.Single().Id).IsEqualTo("s");
        }
    }

    [Test]
    [Arguments(null, false)]
    [Arguments(504, false)]
    [Arguments(404, true)] // a server without the Notifications API
    public async Task AFailure_IsWorthAskingAgain_UnlessTheServerGaveIt(int? status, bool isAnswer)
    {
        var boat = new Boat();

        boat.Fails(status);

        await Assert.That(await boat.SeedAsync()).IsEqualTo(isAnswer);
    }

    [Test]
    public async Task WhileOurVesselIsNotKnown_TheListIsWorthAskingForAgain()
    {
        var boat = new Boat { IsVesselKnown = false };
        boat.Lists("a1", Dragging, """{"state":"alarm","message":"m","id":"a1"}""");
        boat.Lists("b1", "notifications.bilge", """{"state":"alarm","message":"m","id":"b1"}""", context: "");

        boat.Answers();

        await Assert.That(await boat.SeedAsync()).IsFalse();
        await Assert.That(boat.Store.Active.Select(n => n.Path)).IsEquivalentTo(["notifications.bilge"]);
    }

    [Test]
    public async Task AListThatComesAfterTheLinkWasLost_IsDropped()
    {
        var boat = new Boat();
        boat.Lists("b1", Dragging, """{"state":"alarm","message":"m","id":"b1"}""");
        using var link = new CancellationTokenSource();

        var seed = boat.SeedAsync(link.Token);
        await link.CancelAsync();
        boat.Answers();

        await Assert.That(await seed).IsFalse();
        await Assert.That(boat.Store.Count).IsEqualTo(0);
    }

    /// <summary>A plotter's store, its stream, and a server whose list is
    /// read through the real client.</summary>
    private sealed class Boat
    {
        private readonly TaskCompletionSource<HttpResponseMessage> _answer = new();
        private readonly Dictionary<string, object> _list = [];
        private readonly ServerNotificationDeltaHandler _handler;
        private readonly SignalkNotificationsSeeder _seeder;

        public Boat()
        {
            var clock = TestClock.New();
            Store = new ServerNotificationStore(clock);
            _handler = new ServerNotificationDeltaHandler(Store, clock);
            _seeder = new SignalkNotificationsSeeder(
                new NotificationsApi(new HttpClient(new HeldAnswer(_answer.Task)), ApiTestHelpers.FixedBaseUrl(),
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<NotificationsApi>.Instance),
                Store, _handler, IsOwnVessel, () => ChangesTold++, Log);
        }

        public ServerNotificationStore Store { get; }
        public bool IsVesselKnown { get; init; } = true;
        public int ChangesTold { get; private set; }
        public RecordingLogger<SignalkNotificationsSeeder> Log { get; } = new();

        private bool? IsOwnVessel(string? context) =>
            context == OddContext ? throw new InvalidOperationException("a fault of our own")
            : string.IsNullOrEmpty(context) ? true : IsVesselKnown ? context == OwnContext : null;

        public void Lists(string id, string? path, string? value, string context = OwnContext) =>
            _list[id] = new { context, path, value = value is null ? (JsonElement?)null : JsonElement.Parse(value) };

        public Task<bool> SeedAsync(CancellationToken ct = default) => _seeder.SeedAsync(ct);

        public bool Hears(string path, string value) => _handler.Route(path, JsonElement.Parse(value),
            ClosestApproachPublishers.NotificationsApiSource, stampedUtc: null);

        public void Answers() => _answer.SetResult(new(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(_list)),
        });

        public void Fails(int? status)
        {
            if (status is { } code) _answer.SetResult(new((System.Net.HttpStatusCode)code));
            else _answer.SetException(new HttpRequestException("unreachable"));
        }

        private sealed class HeldAnswer(Task<HttpResponseMessage> answer) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => answer;
        }
    }
}
