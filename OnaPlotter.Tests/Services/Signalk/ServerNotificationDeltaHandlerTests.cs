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

    private void Tell(string path, string json, string source) =>
        _handler.Route(path, JsonDocument.Parse(json).RootElement, source, TestClock.FixedUtcNow);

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
}
