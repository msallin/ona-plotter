using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Signalk;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// A dead sensor sends nothing, so only the watch notices it: the views
/// hear of a channel turning stale within one check interval, without any
/// delta, and once per change.
/// </summary>
public class InstrumentFreshnessWatchTests
{
    private static FakeTimeProvider NewClock() => new(new DateTimeOffset(TestClock.FixedUtcNow));

    [Test]
    public async Task ReportsAChannelTurningStale_OncePerChange()
    {
        var clock = NewClock();
        var nav = new NavigationData(clock);
        int changes = 0;
        using var watch = new InstrumentFreshnessWatch(nav, clock, () => changes++);
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.0);

        // Fresh: checks run every 250 ms, nothing to report up to the
        // last check before the threshold.
        clock.Advance(InstrumentFreshness.HeadingStaleAfter - InstrumentFreshnessWatch.CheckInterval);
        await Assert.That(changes).IsEqualTo(0);

        // The compass has been silent for its 5 s; that check says so.
        clock.Advance(InstrumentFreshnessWatch.CheckInterval);
        await Assert.That(changes).IsEqualTo(1);
        await Assert.That(nav.HeadingTrue).IsNull();

        // Still stale: no repeat.
        clock.Advance(TimeSpan.FromSeconds(10));
        await Assert.That(changes).IsEqualTo(1);

        // Back and gone again: one more.
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.1);
        clock.Advance(TimeSpan.FromSeconds(5) + InstrumentFreshnessWatch.CheckInterval);
        await Assert.That(changes).IsEqualTo(2);
    }

    [Test]
    public async Task StopsChecking_OnceDisposed()
    {
        var clock = NewClock();
        var nav = new NavigationData(clock);
        int changes = 0;
        var watch = new InstrumentFreshnessWatch(nav, clock, () => changes++);
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.0);
        watch.Dispose();
        clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.That(changes).IsEqualTo(0);
    }

    [Test]
    public async Task SignalkClient_RaisesDataChanged_WhenAnInstrumentDies_WithoutAnyDelta()
    {
        // The wind sensor dies on an otherwise silent bus: the chart and
        // the HUD still hear of it, from the client's own event.
        var clock = NewClock();
        var nav = new NavigationData(clock);
        await using var client = new SignalkClient(
            baseUrl: new FakeBaseUrl(),
            loggerFactory: NullLoggerFactory.Instance,
            data: nav,
            track: new TrackBuffer(clock),
            ais: new AisStore(clock),
            http: new HttpClient(),
            settings: new FakeSettings(),
            serverNotifs: new OnaPlotter.Services.ServerNotifications.ServerNotificationStore(),
            atons: new AtonStore(),
            radarState: new OnaPlotter.Services.Radar.RadarStateStore(clock),
            time: clock);
        int changes = 0;
        client.OnDataChanged += () => changes++;
        client.ProcessMessage("""{"context":"vessels.self","updates":[{"timestamp":"2025-01-01T12:00:00.000Z","values":[{"path":"environment.wind.directionTrue","value":3.1}]}]}""");
        await Assert.That(changes).IsEqualTo(1);

        clock.Advance(InstrumentFreshness.WindStaleAfter + InstrumentFreshnessWatch.CheckInterval);
        await Assert.That(changes).IsEqualTo(2);
        await Assert.That(nav.WindDirectionTrue).IsNull();
    }

    [Test]
    public async Task SignalkClient_LogsAThrowingSubscriber_AndKeepsWatching()
    {
        var clock = NewClock();
        var nav = new NavigationData(clock);
        await using var client = new SignalkClient(
            baseUrl: new FakeBaseUrl(),
            loggerFactory: NullLoggerFactory.Instance,
            data: nav,
            track: new TrackBuffer(clock),
            ais: new AisStore(clock),
            http: new HttpClient(),
            settings: new FakeSettings(),
            serverNotifs: new OnaPlotter.Services.ServerNotifications.ServerNotificationStore(),
            atons: new AtonStore(),
            radarState: new OnaPlotter.Services.Radar.RadarStateStore(clock),
            time: clock);
        int calls = 0;
        client.OnDataChanged += () => { calls++; throw new InvalidOperationException("subscriber bug"); };
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.0);
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 5.0);

        clock.Advance(InstrumentFreshness.HeadingStaleAfter + InstrumentFreshnessWatch.CheckInterval);
        clock.Advance(InstrumentFreshness.WindStaleAfter);
        await Assert.That(calls).IsEqualTo(2);
    }

    private sealed class FakeBaseUrl : ISignalKBaseUrl
    {
        public string BaseUrl => "http://test.local";
        public Uri StreamUri(string subscribe = "none") => new("ws://test.local");
        public event Action? OnBaseUrlChanged { add { } remove { } }
        public string Combine(string path) => BaseUrl + path;
    }

    [Test]
    public async Task Check_AndItsEvent_AllocateNothing()
    {
        // Four times a second for the whole voyage: the check and, on a
        // change, the event must not feed the WASM garbage collector.
        var clock = new SteppingClock();
        var nav = new NavigationData(clock);
        using var watch = new InstrumentFreshnessWatch(nav, TimeProvider.System, CountChange);
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.0);

        int n = 0;
        Action step = () =>
        {
            clock.Now += TimeSpan.FromSeconds(3);       // stale every other check
            watch.Check();
            if (n++ % 2 == 1) nav.Apply(SkPaths.Navigation.HeadingTrue, 1.0 + n);
        };

        int changesBefore = Changes;
        await Assert.That(Allocations.MinOf(step, iterations: 1000)).IsEqualTo(0L);
        await Assert.That(Changes - changesBefore).IsGreaterThan(0);
    }

    private static int Changes;
    private static void CountChange() => Changes++;

    [Test]
    public async Task SignalkClient_OnResumed_MarksEverythingStale_AndTellsTheViews()
    {
        var clock = NewClock();
        var nav = new NavigationData(clock);
        await using var client = new SignalkClient(
            baseUrl: new FakeBaseUrl(),
            loggerFactory: NullLoggerFactory.Instance,
            data: nav,
            track: new TrackBuffer(clock),
            ais: new AisStore(clock),
            http: new HttpClient(),
            settings: new FakeSettings(),
            serverNotifs: new OnaPlotter.Services.ServerNotifications.ServerNotificationStore(),
            atons: new AtonStore(),
            radarState: new OnaPlotter.Services.Radar.RadarStateStore(clock),
            time: clock);
        int changes = 0;
        client.OnDataChanged += () => changes++;
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 6.0);

        client.OnResumed();
        await Assert.That(nav.WindSpeedTrue).IsNull();
        await Assert.That(changes).IsEqualTo(1);
    }

    /// <summary>A clock the test steps by hand; reading it allocates nothing.</summary>
    private sealed class SteppingClock : TimeProvider
    {
        public TimeSpan Now = TimeSpan.FromHours(1);
        public override DateTimeOffset GetUtcNow() => new(TestClock.FixedUtcNow + Now);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;
    }
}
