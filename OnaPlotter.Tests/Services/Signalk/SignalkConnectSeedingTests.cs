using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests.Services.Signalk;

/// <summary>
/// Pins that the connect-time seeders log through real category
/// loggers from the injected factory, so a failing REST seed is visible
/// in diagnostics under its own class name, how often the vessel
/// names are read again, and that the course and the standing alarms are asked
/// for until answered.
/// </summary>
public class SignalkConnectSeedingTests
{
    private static SignalkNotificationsSeeder Notifications(HttpClient? http = null, ServerNotificationStore? store = null)
    {
        store ??= new();
        return new(http is null ? NoopNotificationsApi.Instance
                : new NotificationsApi(http, ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance),
            store, new ServerNotificationDeltaHandler(store, TestClock.New()), _ => true, () => { });
    }

    [Test]
    public async Task Ctor_CreatesOneCategoryLoggerPerSeeder()
    {
        var factory = new RecordingLoggerFactory();

        _ = new SignalkConnectSeeding(new HttpClient(), ApiTestHelpers.FixedBaseUrl(),
            new NavigationData(), TestAis.Store(),
            setSelfContext: _ => { }, seedIdentity: _ => { }, onDataChanged: () => { }, Notifications(), factory, TestClock.New());

        await Assert.That(factory.Categories).Contains(typeof(SignalkConnectSeeding).FullName!);
        await Assert.That(factory.Categories).Contains(typeof(SignalkDraftSeeder).FullName!);
        await Assert.That(factory.Categories).Contains(typeof(SignalkSelfContextSeeder).FullName!);
        await Assert.That(factory.Categories).Contains(typeof(SignalkVesselsSeeder).FullName!);
        await Assert.That(factory.Categories).Contains(typeof(SignalkCourseSeeder).FullName!);
        await Assert.That(factory.Categories).Contains(typeof(SignalkIdentitySeeder).FullName!);
    }

    [Test]
    public async Task SeedCourse_TransportFailure_LogsThroughFactoryLogger()
    {
        // Dead network at connect time: the failure reaches the log
        // sink rather than a null logger.
        var factory = new RecordingLoggerFactory();
        var http = ApiTestHelpers.MockClient(_ => throw new HttpRequestException("unreachable"));
        var seeding = new SignalkConnectSeeding(http, ApiTestHelpers.FixedBaseUrl(),
            new NavigationData(), TestAis.Store(),
            setSelfContext: _ => { }, seedIdentity: _ => { }, onDataChanged: () => { }, Notifications(), factory, TestClock.New());

        await seeding.SeedCourseAsync(CancellationToken.None);

        await Assert.That(factory.Entries.Any(e =>
            e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
            && e.Message.Contains("unreachable"))).IsTrue();
    }

    /// <summary>A bad link on reconnect: a server that goes on moving the route on
    /// is still known to, and an older one that took its place is found
    /// out.</summary>
    [Test]
    public async Task Course_IsAskedForUntilTheServerAnswers_AndTheSettingStaysUntilThen()
    {
        using var cts = new CancellationTokenSource();
        var clock = new TimerAwareFakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        var data = new NavigationData(clock);
        data.ApplyString("navigation.course.autoAdvance", "either");
        data.EndConnection();
        int asked = 0;
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var http = ApiTestHelpers.MockClient(request =>
            request.RequestUri!.AbsolutePath != SignalKUrls.CoursePath ? new(HttpStatusCode.NotFound)
            : ++asked < 3 ? new(HttpStatusCode.GatewayTimeout)
            : new(HttpStatusCode.OK) { Content = new StringContent("{}") });
        var seeding = new SignalkConnectSeeding(http, ApiTestHelpers.FixedBaseUrl(), data, TestAis.Store(clock),
            setSelfContext: _ => { }, seedIdentity: _ => { }, onDataChanged: () => answered.TrySetResult(), Notifications(), NullLoggerFactory.Instance, clock);

        seeding.StartOnConnect(cts.Token);
        for (int wait = 1; wait <= 2; wait++)
        {
            await clock.WaitForTimerAsync(SignalkConnectSeeding.RetryWait, wait);
            await Assert.That(data.ServerAutoAdvance?.Mode).IsEqualTo(RouteAdvanceMode.Either);
            clock.Advance(SignalkConnectSeeding.RetryWait);
        }

        await answered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(data.ServerAutoAdvance).IsEqualTo(ServerAutoAdvance.Absent);
        await Assert.That(asked).IsEqualTo(3);
        await cts.CancelAsync();
    }

    [Test]
    public async Task StandingAlarms_AreAskedForUntilTheServerAnswers()
    {
        using var cts = new CancellationTokenSource();
        var clock = new TimerAwareFakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        var store = new ServerNotificationStore();
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.OnPathChanged += _ => shown.TrySetResult();
        int asked = 0;
        var http = ApiTestHelpers.MockClient(_ => ++asked < 3
            ? new(HttpStatusCode.GatewayTimeout)
            : new(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"b1":{"path":"notifications.bilge","value":{"state":"alarm","id":"b1"}}}"""),
            });
        // Everything else has its answer at once.
        var seeding = new SignalkConnectSeeding(ApiTestHelpers.MockClient(_ => new(HttpStatusCode.NotFound)),
            ApiTestHelpers.FixedBaseUrl(), new NavigationData(clock), TestAis.Store(clock),
            setSelfContext: _ => { }, seedIdentity: _ => { }, onDataChanged: () => { }, Notifications(http, store),
            NullLoggerFactory.Instance, clock);

        seeding.StartOnConnect(cts.Token);
        for (int wait = 1; wait <= 2; wait++)
        {
            await clock.WaitForTimerAsync(SignalkConnectSeeding.RetryWait, wait);
            clock.Advance(SignalkConnectSeeding.RetryWait);
        }

        await shown.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(asked).IsEqualTo(3);
        await cts.CancelAsync();
    }

    [Test]
    public async Task Identity_IsReadValueByValue_AndWhatCannotBeReadIsLeftOut()
    {
        var asked = new List<string>();
        var http = ApiTestHelpers.MockClient(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            asked.Add(path);
            string? body = path == SignalKUrls.SelfValue("name") ? "\"Ona\""
                : path == SignalKUrls.SelfValue("mmsi") ? "\"\\ud800\""
                : path == SignalKUrls.SelfValue("communication.callsignVhf") ? """{"value":"HE1234"}"""
                : null;
            return body is null ? new(HttpStatusCode.NotFound) : new(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        VesselIdentity? read = null;

        await new SignalkIdentitySeeder(http, ApiTestHelpers.FixedBaseUrl(),
            NullLogger<SignalkIdentitySeeder>.Instance, identity => read = identity).SeedAsync(CancellationToken.None);

        await Assert.That(read).IsEqualTo(new VesselIdentity("Ona", null, "HE1234"));
        await Assert.That(asked).IsEquivalentTo(["/signalk/v1/api/vessels/self/name", "/signalk/v1/api/vessels/self/mmsi",
            "/signalk/v1/api/vessels/self/communication/callsignVhf"]);
    }

    private const string Unnamed = "vessels.urn:mrn:imo:mmsi:111111111";

    [Test]
    public async Task VesselNames_AreReadLessOften_WhileReadsNameNobody()
    {
        using var cts = new CancellationTokenSource();
        var names = new NamesRead();
        names.Track(Unnamed);
        names.Seeding.StartOnConnect(cts.Token);

        // One read on connect, then one after each wait.
        await names.WaitOutAsync(minutes: 2, occurrence: 1);
        await names.WaitOutAsync(minutes: 4, occurrence: 1);
        await names.WaitOutAsync(minutes: 8, occurrence: 1);
        await names.WaitOutAsync(minutes: 16, occurrence: 1);
        await names.WaitOutAsync(minutes: 16, occurrence: 2);
        await names.Clock.WaitForTimerAsync(TimeSpan.FromMinutes(16), 3);

        await Assert.That(names.Reads).IsEqualTo(6);
        await cts.CancelAsync();
    }

    [Test]
    public async Task VesselNames_AreReadSoonAgain_AfterAReadNamedATarget()
    {
        using var cts = new CancellationTokenSource();
        var names = new NamesRead();
        names.Track(Unnamed);
        names.Track("vessels.urn:mrn:imo:mmsi:222222222");
        names.Seeding.StartOnConnect(cts.Token);
        await names.WaitOutAsync(minutes: 2, occurrence: 1);
        await names.Clock.WaitForTimerAsync(TimeSpan.FromMinutes(4), 1);

        names.Answer = """{"urn:mrn:imo:mmsi:111111111":{"name":"Salty Breeze"}}""";
        names.Clock.Advance(TimeSpan.FromMinutes(4));

        await names.Clock.WaitForTimerAsync(TimeSpan.FromMinutes(2), 2);
        // The same name again is no news.
        names.Clock.Advance(TimeSpan.FromMinutes(2));
        await names.Clock.WaitForTimerAsync(TimeSpan.FromMinutes(4), 2);
        await cts.CancelAsync();
    }

    [Test]
    public async Task VesselNames_WithNoUnnamedTarget_AreNotRead_AndTheNextOneIsReadSoon()
    {
        using var cts = new CancellationTokenSource();
        var names = new NamesRead();
        names.Track(Unnamed);
        names.Seeding.StartOnConnect(cts.Token);
        await names.WaitOutAsync(minutes: 2, occurrence: 1);
        await names.Clock.WaitForTimerAsync(TimeSpan.FromMinutes(4), 1);
        int readsBefore = names.Reads;

        names.Ais.Apply(Unnamed, "name", JsonSerializer.SerializeToElement("Salty Breeze"));
        names.Clock.Advance(TimeSpan.FromMinutes(4));
        await names.WaitOutAsync(minutes: 2, occurrence: 2);
        await names.Clock.WaitForTimerAsync(TimeSpan.FromMinutes(2), 3);

        await Assert.That(names.Reads).IsEqualTo(readsBefore);
        await cts.CancelAsync();
    }

    [Test]
    public async Task VesselNames_AFailedRead_LeavesTheWaitAsItIs()
    {
        using var cts = new CancellationTokenSource();
        var names = new NamesRead();
        names.Track(Unnamed);
        names.Seeding.StartOnConnect(cts.Token);
        await names.WaitOutAsync(minutes: 2, occurrence: 1);
        await names.Clock.WaitForTimerAsync(TimeSpan.FromMinutes(4), 1);

        // It says nothing about the names the server has.
        names.Answer = "not JSON";
        names.Clock.Advance(TimeSpan.FromMinutes(4));
        await names.Clock.WaitForTimerAsync(TimeSpan.FromMinutes(4), 2);

        names.Answer = "{}";
        names.Clock.Advance(TimeSpan.FromMinutes(4));
        await names.Clock.WaitForTimerAsync(TimeSpan.FromMinutes(8), 1);
        await cts.CancelAsync();
    }

    [Test]
    public async Task VesselNames_AreReadSoonAgain_AfterAReconnect()
    {
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var names = new NamesRead();
        names.Track(Unnamed);
        names.Seeding.StartOnConnect(first.Token);
        await names.WaitOutAsync(minutes: 2, occurrence: 1);
        await names.Clock.WaitForTimerAsync(TimeSpan.FromMinutes(4), 1);

        await first.CancelAsync();
        names.Seeding.StartOnConnect(second.Token);

        await names.Clock.WaitForTimerAsync(TimeSpan.FromMinutes(2), 2);
        await second.CancelAsync();
    }

    /// <summary>The seeding on a fake clock, with a server whose vessels
    /// tree is <see cref="Answer"/>.</summary>
    private sealed class NamesRead
    {
        public TimerAwareFakeTimeProvider Clock { get; } = new(new DateTimeOffset(TestClock.FixedUtcNow));
        public AisStore Ais { get; }
        public SignalkConnectSeeding Seeding { get; }
        public string Answer { get; set; } = "{}";
        public int Reads { get; private set; }

        public NamesRead()
        {
            Ais = TestAis.Store(Clock);
            var http = ApiTestHelpers.JsonClient(request =>
            {
                if (request.RequestUri!.AbsolutePath != "/signalk/v1/api/vessels") return "{}";
                Reads++;
                return Answer;
            });
            Seeding = new SignalkConnectSeeding(http, ApiTestHelpers.FixedBaseUrl(), new NavigationData(), Ais,
                setSelfContext: _ => { }, seedIdentity: _ => { }, onDataChanged: () => { }, Notifications(), NullLoggerFactory.Instance, Clock);
        }

        public void Track(string context) =>
            Ais.Apply(context, "navigation.speedOverGround", JsonSerializer.SerializeToElement(1.0));

        /// <summary>Lets the <paramref name="occurrence"/>-th wait of
        /// exactly this length pass.</summary>
        public async Task WaitOutAsync(int minutes, int occurrence)
        {
            await Clock.WaitForTimerAsync(TimeSpan.FromMinutes(minutes), occurrence);
            Clock.Advance(TimeSpan.FromMinutes(minutes));
        }
    }
}
