using System.Net.WebSockets;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using OnaPlotter.Components.Layout;
using OnaPlotter.Components.Shared;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Signalk;
using OnaPlotter.Services.State;
using OnaPlotter.Tests.Engine;

namespace OnaPlotter.Tests.Components;

/// <summary>The layout on the Map page, with real services behind it and
/// scripts that answer nothing, but for what a test sets up.</summary>
internal sealed class MainLayoutRig : IAsyncDisposable
{
    /// <summary>The build the host has, while "abc1234" runs.</summary>
    public const string HostBuild = "other99";

    /// <summary>The server's word on who is logged in.</summary>
    internal sealed class LoginApi : IAuthApi
    {
        public LoginStatus? Status { get; set; }
        public int StatusProbes { get; private set; }
        public Task<LoginStatus?> GetLoginStatusAsync(CancellationToken ct = default)
        {
            StatusProbes++;
            return Task.FromResult(Status);
        }
        public Task<LoginResult?> LoginAsync(string server, string username, string password, CancellationToken ct = default)
            => Task.FromResult<LoginResult?>(null);
        public Task LogoutAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    public required BunitContext Ctx { get; init; }
    public required FakeSettings Settings { get; init; }
    public required IRenderedComponent<MainLayout> Cut { get; init; }
    /// <summary>The calls to the map. Its surfaces are published only for
    /// a rig made with a map; otherwise nothing may reach it.</summary>
    public required ChartCallRecorder Map { get; init; }
    public required BunitJSModuleInterop Theme { get; init; }
    public required BunitJSModuleInterop WakeLock { get; init; }
    public required RecordingLogger<MainLayout> Log { get; init; }
    public required SignalkClient Signalk { get; init; }
    public required ServerNotificationStore Notifications { get; init; }
    public required AlarmManager Alarms { get; init; }
    public required FakeToastService Toasts { get; init; }
    public required FakeTimeProvider Time { get; init; }
    public required FakeCourseApi Course { get; init; }
    public required FakePageVisibility Page { get; init; }
    public required LoginApi Auth { get; init; }
    /// <summary>For each announcement of the theme, how often the classes
    /// had been set by then.</summary>
    public required IReadOnlyList<int> Announced { get; init; }

    public IEnumerable<string> MapCalls(string function)
        => Map.Calls.Where(c => c.Function == function).Select(c => c.Function);

    public int ThemeCalls(string id) => Theme.Invocations[id].Count;

    public ValueTask DisposeAsync() => Ctx.DisposeAsync();

    /// <param name="browser">Sets up what the page's scripts answer, over the
    /// defaults here.</param>
    /// <param name="cards">The toasts the layout shows, in place of
    /// <see cref="Toasts"/>, which only records them.</param>
    /// <param name="connect">Answers the stream's handshake; without it there is
    /// no server.</param>
    public static async Task<MainLayoutRig> MakeAsync(bool withMap, string theme = "dark", bool osDark = false,
        bool observeThrows = false, bool hidden = false, bool keepAwake = false, Action<BunitJSModuleInterop>? wakeLockSetup = null,
        Func<IJSRuntime, IJSRuntime>? runtime = null, Action<BunitJSInterop>? browser = null, IToastService? cards = null,
        Func<Uri, CancellationToken, Task<WebSocket>>? connect = null)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.SetupModule("./js/platform/viewport.js")
            .Setup<System.Text.Json.JsonElement>("screenProbe").SetResult(System.Text.Json.JsonElement.Parse(
                """{"width":1280,"height":800,"coarsePrimaryPointer":false}"""));
        var themeModule = ctx.JSInterop.SetupModule("./js/platform/themeApply.js");
        themeModule.Mode = JSRuntimeMode.Loose;
        var observe = themeModule.Setup<bool>("observeSystemScheme", _ => true);
        if (observeThrows) observe.SetException(new JSException("matchMedia unavailable"));
        else observe.SetResult(osDark);
        var wakeLock = ctx.JSInterop.SetupModule("./js/platform/wakeLock.js");
        wakeLock.Mode = JSRuntimeMode.Loose;
        wakeLockSetup?.Invoke(wakeLock);
        browser?.Invoke(ctx.JSInterop);
        var log = new RecordingLogger<MainLayout>();
        ctx.ComponentFactories.AddStub<NavMenu>();
        ctx.ComponentFactories.AddStub<SearchBox>();
        ctx.ComponentFactories.AddStub<ConfirmationDialog>();

        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var settings = new FakeSettings { Theme = theme, KeepScreenAwake = keepAwake };
        var toasts = new FakeToastService();
        var course = new FakeCourseApi
        {
            Course = FakeCourseApi.Answering(),
            Command = FakeCourseApi.Accepting("pointIndex"),
        };
        var notifications = new ServerNotificationStore(TestClock.New());
        var alarms = AlarmManagerFactory.Create([new ServerNotificationsAlarmRule(notifications, NoopNotificationsApi.Instance,
            NoopPublishedAlarmTracker.Instance, TestNotificationMonitor.Create())], time, settings);
        var baseUrl = new FakeBaseUrl();
        var signalk = new SignalkClient(baseUrl, NullLoggerFactory.Instance, new NavigationData(TestClock.New()), new TrackBuffer(TestClock.New()),
            TestAis.Store(time), new HttpClient(), settings, notifications, TestAis.Atons(time), new RadarStateStore(time, new FakeBaseUrl()), time, new FakeTokens(),
            connect ?? ((_, _) => Task.FromException<WebSocket>(new WebSocketException("no server"))));
        // As in the app, where the alarms hear of a notification first.
        notifications.OnPathChanged += _ => alarms.Evaluate(signalk.Data, []);
        var holder = new MapSessionHolder();
        var auth = new LoginApi();
        var page = new FakePageVisibility { Initially = hidden };
        var map = new ChartCallRecorder();

        ctx.Services.AddSingleton<TimeProvider>(time);
        ctx.Services.AddSingleton(signalk);
        ctx.Services.AddSingleton<IAppSettings>(settings);
        ctx.Services.AddSingleton<IToastService>(cards ?? toasts);
        ctx.Services.AddSingleton<IAlarmManager>(alarms);
        ctx.Services.AddSingleton(new AlarmSounder(ctx.JSInterop.JSRuntime, alarms, signalk, toasts, NullLogger<AlarmSounder>.Instance));
        var queue = new CourseQueue(course, signalk);
        var banners = new PassedWaypointBanners(signalk, alarms, time);
        var offers = new NextWaypointOffers(signalk, queue, banners, notifications, toasts, time);
        ctx.Services.AddSingleton(offers);
        ctx.Services.AddSingleton(new AutoAdvanceService(signalk, settings, queue, offers, banners, notifications, toasts,
            OnaPlotter.Tests.Services.Resources.ResourceStoreTests.NewStore(), time));
        ctx.Services.AddSingleton(new UpdateChecker(
            ApiTestHelpers.MockClient(_ => new() { Content = new StringContent($"window.OnaPlotterBuild = {{ hash: \"{HostBuild}\" }};") }),
            new FakeNav("http://localhost/"), time, embeddedHash: "abc1234"));
        ctx.Services.AddSingleton(new AppUpdateService(ctx.JSInterop.JSRuntime, NullLogger<AppUpdateService>.Instance));
        ctx.Services.AddSingleton(new StaleDataMonitor(signalk, time));
        ctx.Services.AddSingleton(new LoginStatusPoller(auth, baseUrl, time, NullLogger<LoginStatusPoller>.Instance));
        ctx.Services.AddSingleton<ISignalKBaseUrl>(baseUrl);
        ctx.Services.AddSingleton<ILogger<MainLayout>>(log);
        ctx.Services.AddSingleton(new DeadmanTracker(time));
        ctx.Services.AddSingleton(new MapChromeState());
        ctx.Services.AddSingleton<ChartHold>();
        ctx.Services.AddSingleton<IMapSessionHolder>(holder);
        var pageTheme = new PageTheme();
        var announced = new List<int>();
        pageTheme.Applied += () => announced.Add(themeModule.Invocations["setNightMode"].Count);
        ctx.Services.AddSingleton(pageTheme);
        ctx.Services.AddSingleton<IPageVisibility>(page);

        if (runtime is not null) ctx.Services.AddSingleton(runtime(ctx.JSInterop.JSRuntime));

        var nav = ctx.Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("map");

        var factory = new MapEngineFactory(toasts, NullLogger<MapEngineFactory>.Instance, nav,
            new RadarOverlayHost(), holder,
            new ClientCapabilitiesService(ctx.JSInterop.JSRuntime), time, ApiTestHelpers.VectorAddress(),
            _ => Task.FromResult<IGlBridge>(new FakeGlBridge()))
        {
            Wire = context => map.Around(MapSession.Wire(context)),
        };
        var session = await factory.CreateAsync(NullLogger.Instance);
        session.Start(TestMapInit.At(60.1, 24.9));
        if (withMap) factory.Publish(session);

        var cut = ctx.Render<MainLayout>(p => p.Add(l => l.Body, (RenderFragment)(_ => { })));
        // As the Map page does once it has its map.
        if (withMap) pageTheme.Applied += session.Layers.Style.RefreshPalette;
        return new MainLayoutRig
        {
            Ctx = ctx, Settings = settings, Cut = cut,
            Map = map, Theme = themeModule, WakeLock = wakeLock, Log = log,
            Toasts = toasts, Signalk = signalk, Notifications = notifications, Alarms = alarms, Time = time, Course = course, Page = page, Announced = announced,
            Auth = auth,
        };
    }
}
