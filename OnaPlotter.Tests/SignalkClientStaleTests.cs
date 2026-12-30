using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the IsDataStale behavior across the connection lifecycle.
/// Guards against the connection chip rendering "Stale" on first load
/// even though dashboard cards are updating, flipping to "Live" only
/// on the next navigation. If _lastMessageTicks defaults to 0 (Unix
/// epoch), IsDataStale returns true the instant IsConnected becomes
/// true and stays there until the chip's parent re-renders for an
/// unrelated reason.
/// </summary>
public class SignalkClientStaleTests
{
    private static SignalkClient NewClient()
    {
        var time = TestClock.New();
        return new(
            baseUrl: new FakeBaseUrl(),
            loggerFactory: NullLoggerFactory.Instance,
            data: new OnaPlotter.Models.NavigationData(TestClock.New()),
            track: new TrackBuffer(time),
            ais: TestAis.Store(time),
            http: new HttpClient(),
            settings: new FakeSettings(),
            serverNotifs: new OnaPlotter.Services.ServerNotifications.ServerNotificationStore(TestClock.New()),
            atons: TestAis.Atons(time),
            radarState: new OnaPlotter.Services.Radar.RadarStateStore(time, new FakeBaseUrl()),
            time: time,
            tokens: new FakeTokens());
    }

    [Test]
    public async Task IsDataStale_BeforeConnect_IsFalse()
    {
        // Disconnected client: IsDataStale guards on IsConnected so a
        // never-connected instance shouldn't report stale either.
        var c = NewClient();

        await Assert.That(c.IsConnected).IsFalse();
        await Assert.That(c.IsDataStale).IsFalse();
    }

    [Test]
    public async Task IsDataStale_RightAfterConnect_IsFalse()
    {
        // First-load scenario: connection just opened, no deltas
        // yet, IsDataStale must return false.
        // Without the MarkConnectionOpened seed, _lastMessageTicks
        // is 0 and the assertion below fails (IsDataStale=true).
        var c = NewClient();
        c.MarkConnectionOpened();

        await Assert.That(c.IsConnected).IsTrue();
        await Assert.That(c.IsDataStale).IsFalse();
    }

    [Test]
    public async Task IsDataStale_AfterProcessMessage_IsFalse()
    {
        // Once a delta has arrived, IsDataStale stays false (the
        // ProcessMessage-side seed was already in place; this test
        // makes sure the new connect-time seed doesn't disturb the
        // existing path).
        var c = NewClient();
        c.MarkConnectionOpened();
        c.ProcessMessage("{}");

        await Assert.That(c.IsDataStale).IsFalse();
    }
}
