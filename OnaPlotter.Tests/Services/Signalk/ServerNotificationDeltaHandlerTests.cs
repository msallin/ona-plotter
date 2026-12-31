using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests.Services.Signalk;

/// <summary>What <see cref="ServerNotificationDeltaHandler"/> makes of a
/// notification that is not the object with a state it should be.</summary>
public class ServerNotificationDeltaHandlerTests
{
    private const string Fire = "notifications.fire";
    private const string NmeaAlert = "notifications.nmea.alarm.technical.20.8196";
    private const string Approach = "notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567";
    private const string Plugin = ClosestApproachPublishers.CollisionAlertsSource;
    private const string Other = ClosestApproachPublishers.DerivedDataSource;

    private readonly ServerNotificationStore _store = new(TestClock.New());
    private readonly ServerNotificationDeltaHandler _handler;

    public ServerNotificationDeltaHandlerTests() =>
        _handler = new(_store, new FakeTimeProvider(TestClock.FixedUtcNow));

    private bool Tell(string path, string json, string source, int afterSeconds = 0) =>
        _handler.Route(path, JsonDocument.Parse(json).RootElement, source, TestClock.FixedUtcNow.AddSeconds(afterSeconds));

    [Test]
    [Arguments(Fire, "true")]
    [Arguments(NmeaAlert, "true")]
    [Arguments(NmeaAlert, """{"message":"Highwater"}""")]
    // As short as a position alone.
    [Arguments(Fire, """{"latitude":47.0,"longitude":8.0}""")]
    [Arguments(NmeaAlert, """{"latitude":47.0,"longitude":8.0}""")]
    public async Task AnAlarmWithoutAState_IsArmed_AndANumberEndsIt(string path, string value)
    {
        Tell(path, value, "can0.35");
        await Assert.That(_store.Active.Count).IsEqualTo(1);

        Tell(path, "0", "can0.35");
        await Assert.That(_store.Active.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ABareCollisionAlarm_IsOfTheOneThatSentIt()
    {
        Tell(Approach, "true", Plugin);
        Tell(Approach, "true", Other);
        await Assert.That(_store.Active.Select(n => n.Path)).IsEquivalentTo(
            [Approach, ClosestApproachPublishers.OtherPublisherKey(Approach, Other)]);

        Tell(Approach, "false", Other);
        await Assert.That(_store.Active.Select(n => n.Path)).IsEquivalentTo([Approach]);

        Tell(Approach, "false", Plugin);
        await Assert.That(_store.Active.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(Plugin)]
    [Arguments(Other)]
    [Arguments(ClosestApproachPublishers.NotificationsApiSource)]
    public async Task ANullOnACollisionAlarm_IsNewsOnlyWhereItEndsOne(string source)
    {
        await Assert.That(Tell(Approach, "null", source)).IsFalse();
        Tell(Approach, "true", source);

        await Assert.That(Tell(Approach, "null", source)).IsTrue();
        await Assert.That(_store.Active.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ANullThroughTheNotificationsApi_EndsThePluginsAlarmToo()
    {
        Tell(Approach, "true", Plugin);

        await Assert.That(Tell(Approach, "null", ClosestApproachPublishers.NotificationsApiSource)).IsTrue();
        await Assert.That(_store.Active.Count).IsEqualTo(0);
    }

    [Test]
    public async Task TheEndOfAnNmeaAlert_IsNewsOnlyWhereItEndsOne()
    {
        await Assert.That(Tell(NmeaAlert, "null", "can0.35")).IsFalse();
        Tell(NmeaAlert, "true", "can0.35");

        await Assert.That(Tell(NmeaAlert, "null", "can0.35")).IsTrue();
    }

    /// <summary>An alert stated once, as in a replay, is silent by its
    /// timestamp; what was stated before it was ended, or before the link
    /// dropped, does not count.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AnNmeaAlertStatedAnew_IsNotARepeatOfTheOneBefore(bool linkDropped)
    {
        const string ByName = "can0.c0788c00e7e04312";
        Tell(NmeaAlert, "true", ByName);
        if (linkDropped) _handler.Reset();
        else Tell(NmeaAlert, "null", ByName);
        Tell(NmeaAlert, "true", ByName);
        Tell(NmeaAlert, "true", "can0.35");

        Tell(NmeaAlert, "null", "can0.35", afterSeconds: 20);

        await Assert.That(_store.Active.Count).IsEqualTo(0);
    }

    [Test]
    public async Task TheTimeAnAlarmWasRaised_IsRead()
    {
        Tell(Fire, """{"state":"alarm","createdAt":"2025-01-01T11:00:00.000Z"}""", Other);

        await Assert.That(_store.Active.Single().CreatedAt)
            .IsEqualTo(new DateTime(2025, 1, 1, 11, 0, 0, DateTimeKind.Utc));
    }

    [Test]
    [Arguments("vessels.urn:mrn:imo:mmsi:211234567", true)]
    [Arguments("targets.radar:r1-7", true)]
    [Arguments("Unidentified", false)]
    [Arguments("targets. ahead", false)]
    public async Task TheOtherOfACollisionAlarm_IsATargetOnlyAsAPath(string other, bool isTarget)
    {
        Tell(Approach, $$"""{"state":"alarm","other":"{{other}}"}""", Plugin);

        await Assert.That(_store.Active.Single().TargetRef).IsEqualTo(isTarget ? other : null);
    }
}
