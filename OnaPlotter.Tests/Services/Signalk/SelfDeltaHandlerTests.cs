using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Signalk;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Signalk;

/// <summary>What <see cref="SelfDeltaHandler"/> makes of values of own boat
/// that are not of the kind their path has.</summary>
public class SelfDeltaHandlerTests
{
    private readonly FakeTimeProvider _clock = new(TestClock.FixedUtcNow);
    private readonly NavigationData _data = new(TestClock.New());
    private readonly SignalkDeltaDispatcher _dispatcher;

    public SelfDeltaHandlerTests() =>
        _dispatcher = new(_data, new TrackBuffer(_clock), TestAis.Store(_clock), TestAis.Atons(_clock),
            new ServerNotificationStore(TestClock.New()), new RadarStateStore(_clock, new FakeBaseUrl()), _clock, NullLogger.Instance, () => { });

    private void Tell(string path, string value, DateTimeOffset? at = null) => _dispatcher.Dispatch(Encoding.UTF8.GetBytes($$"""
        {"context":"vessels.self","updates":[{"timestamp":"{{at ?? _clock.GetUtcNow():O}}","values":[{"path":"{{path}}","value":{{value}}}]}]}
        """));

    [Test]
    [Arguments("name", "42")]
    [Arguments("mmsi", "244000001")]
    [Arguments("communication.callsignVhf", "true")]
    [Arguments("", "\"ALMA\"")]
    public async Task AnIdentityThatIsNoText_LeavesTheOneHeld(string path, string value)
    {
        Tell("", """{"name":"Alma","mmsi":"244111111","communication":{"callsignVhf":"PA1234"}}""");

        Tell(path, value);

        await Assert.That(_dispatcher.OwnIdentity).IsEqualTo(new VesselIdentity("Alma", "244111111", "PA1234"));
    }

    [Test]
    public async Task ANullIdentity_IsNoneAnyMore()
    {
        Tell("", """{"name":"Alma","mmsi":"244111111","communication":{"callsignVhf":"PA1234"}}""");

        foreach (var path in new[] { "name", "mmsi", "communication.callsignVhf" }) Tell(path, "null");

        await Assert.That(_dispatcher.OwnIdentity).IsEqualTo(new VesselIdentity(null, null, null));
    }

    [Test]
    public async Task ARead_Identity_IsTaken_AndReplacesWhatTheLastConnectionTold()
    {
        _dispatcher.SeedOwnIdentity(new("Alma", "244111111", null));
        await Assert.That(_dispatcher.OwnIdentity).IsEqualTo(new VesselIdentity("Alma", "244111111", null));

        Tell("", """{"name":"Alma","mmsi":"244111111"}""");
        _dispatcher.ResetOnDisconnect();
        _dispatcher.SeedOwnIdentity(new("Berta", "244222222", null));

        await Assert.That(_dispatcher.OwnIdentity).IsEqualTo(new VesselIdentity("Berta", "244222222", null));
    }

    [Test]
    public async Task APauseFlagThatIsNone_IsNewsOnlyAsTheFirstWordOfThePlugin()
    {
        bool Pause(string source) => _dispatcher.Dispatch(Encoding.UTF8.GetBytes($$"""
            {"context":"vessels.self","updates":[{"$source":"{{source}}","values":[{"path":"{{SkPaths.Navigation.CollisionAlerts.Paused}}","value":"?"}]}]}
            """));

        await Assert.That(Pause("derived-data")).IsFalse();
        await Assert.That(Pause(ClosestApproachPublishers.CollisionAlertsSource)).IsTrue();
        await Assert.That(Pause(ClosestApproachPublishers.CollisionAlertsSource)).IsFalse();
    }

    [Test]
    public async Task AStartOfTheLegWithoutCoordinates_LeavesTheOneHeld()
    {
        Tell("navigation.course.previousPoint.position", """{"latitude":47.0,"longitude":8.0}""");

        Tell("navigation.course.previousPoint.position", """{"name":"Harbour"}""");

        await Assert.That((_data.CoursePreviousPointLatitude, _data.CoursePreviousPointLongitude)).IsEqualTo((47.0, 8.0));
    }

    [Test]
    [Arguments("""{"latitude":47.0,"longitude":8.0}""", true)]
    [Arguments("1", false)]
    public async Task AnArrivalWithoutAState_IsOne_AndANumberIsNone(string value, bool arrived)
    {
        Tell(SkPaths.Notifications.ArrivalCircleEntered, value);

        await Assert.That(_data.ArrivalCircleEntered).IsEqualTo(arrived);
    }

    [Test]
    public async Task AFirstCollisionAlertsHeartbeat_FromTheFuture_HasNoAge_AndTheNextCounts()
    {
        // Past the time a hello's replay takes, so the server's clock was set.
        _dispatcher.Dispatch(Encoding.UTF8.GetBytes(
            $$"""{"version":"2.13.0","self":"vessels.self","timestamp":"{{_clock.GetUtcNow():O}}"}"""));
        _clock.Advance(TimeSpan.FromSeconds(30));

        Tell(SkPaths.Navigation.CollisionAlerts.Status, """{"evaluating":true}""", _clock.GetUtcNow().AddMinutes(5));
        await Assert.That(_data.CollisionAlertsStatus!.ReceivedUtc).IsEqualTo(DateTime.MinValue);

        Tell(SkPaths.Navigation.CollisionAlerts.Status, """{"evaluating":true}""", _clock.GetUtcNow().AddMinutes(5));
        await Assert.That(_data.CollisionAlertsStatus!.ReceivedUtc).IsEqualTo(_clock.GetUtcNow().UtcDateTime);
    }
}
