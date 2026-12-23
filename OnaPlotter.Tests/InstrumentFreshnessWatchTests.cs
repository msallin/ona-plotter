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
        using var watch = new InstrumentFreshnessWatch(nav, clock, () => { }, () => changes++);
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
    [Arguments(0, 1.9, false)]
    [Arguments(0, 2, true)]
    [Arguments(0, 36000, true)]
    [Arguments(9.9, 0, false)]
    [Arguments(10, 0, true)]     // the monotonic clock ran on during the sleep
    [Arguments(1, -3600, false)] // the clock was set back
    public async Task ASleepIsSeenOnce_ByWhicheverClockTellsOfIt(double awake, double asleep, bool slept)
    {
        var clock = new SleepingTimeProvider();
        int sleeps = 0;
        using var watch = new InstrumentFreshnessWatch(new NavigationData(clock), clock, () => sleeps++, () => { });
        for (int i = 0; i < 100; i++) clock.Advance(InstrumentFreshnessWatch.CheckInterval);
        await Assert.That(sleeps).IsEqualTo(0);

        clock.Sleeps(TimeSpan.FromSeconds(asleep));
        if (awake > 0) clock.Advance(TimeSpan.FromSeconds(awake));
        watch.LookForSleep();
        await Assert.That(sleeps).IsEqualTo(slept ? 1 : 0);

        for (int i = 0; i < 100; i++) clock.Advance(InstrumentFreshnessWatch.CheckInterval);
        await Assert.That(sleeps).IsEqualTo(slept ? 1 : 0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AWakingThatBothTheClocksAndTheBrowserTellOf_IsOneResume(bool browserFirst)
    {
        var clock = new SleepingTimeProvider();
        int resumes = 0;
        using var watch = new InstrumentFreshnessWatch(new NavigationData(clock), clock, () => resumes++, () => { });
        clock.Sleeps(TimeSpan.FromMinutes(5));
        if (browserFirst) watch.Resumed();
        clock.Advance(InstrumentFreshnessWatch.CheckInterval);
        await Assert.That(resumes).IsEqualTo(1);
        if (!browserFirst) watch.Resumed();
        await Assert.That(resumes).IsEqualTo(1);

        clock.Advance(InstrumentFreshnessWatch.SameResume);
        watch.Resumed();
        await Assert.That(resumes).IsEqualTo(2);
    }

    [Test]
    public async Task StopsChecking_OnceDisposed()
    {
        var clock = NewClock();
        var nav = new NavigationData(clock);
        int changes = 0;
        var watch = new InstrumentFreshnessWatch(nav, clock, () => { }, () => changes++);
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

        // In steps, as awake: one jump would read as a sleep.
        clock.Advance(InstrumentFreshness.WindStaleAfter / 2);
        await Assert.That(changes).IsEqualTo(1);
        clock.Advance(InstrumentFreshness.WindStaleAfter / 2);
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
        clock.Advance(InstrumentFreshness.WindStaleAfter - InstrumentFreshness.HeadingStaleAfter);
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
}
