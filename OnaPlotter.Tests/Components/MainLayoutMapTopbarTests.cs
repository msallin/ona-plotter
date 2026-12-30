using TUnit.Assertions.Enums;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using OnaPlotter.Components.Layout;
using OnaPlotter.Components.Shared;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;
using OnaPlotter.Services.Places;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Signalk;
using OnaPlotter.Services.State;
using OnaPlotter.Tests.Engine;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins how the layout reaches the Map page's map: a theme or night-mode
/// change refreshes the map palette once (no topbar use needed), so does
/// an OS dark / light flip while the theme is "system", any other change
/// pushes nothing, and the topbar zoom and search act on
/// <see cref="IMapSessionHolder.Current"/> and send nothing to a map
/// that is not published. Also that "Next WP" on a banner of the server
/// comes and goes with the leg, that banner and log say where aboard an
/// alarm comes from, and that a return from the background
/// (never the state the page boots in) ages the instruments.
/// </summary>
public class MainLayoutMapTopbarTests
{
    private sealed class NoAuthApi : IAuthApi
    {
        public int StatusProbes { get; private set; }
        public Task<LoginStatus?> GetLoginStatusAsync(CancellationToken ct = default)
        {
            StatusProbes++;
            return Task.FromResult<LoginStatus?>(null);
        }
        public Task<LoginResult?> LoginAsync(string server, string username, string password, CancellationToken ct = default)
            => Task.FromResult<LoginResult?>(null);
        public Task LogoutAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>A server without a course, or on <see cref="ActiveRoute"/>.</summary>
    private sealed class FakeCourseApi : ICourseApi
    {
        public ActiveRoutePoint? ActiveRoute { get; set; }
        public Task<ApiResult> SetAutoAdvanceAsync(RouteAdvanceMode mode, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult<ServerCourse>> GetCourseAsync(CancellationToken ct = default)
            => Task.FromResult(ApiResult<ServerCourse>.Ok(new(ActiveRoute, ServerAutoAdvance.Absent)));
        private static readonly Task<ApiResult> Ok = Task.FromResult(ApiResult.Ok);
        public Task<ApiResult> SetDestinationAsync(string waypointId, CancellationToken ct = default) => Ok;
        public Task<ApiResult> SetDestinationPositionAsync(double latitude, double longitude, CancellationToken ct = default) => Ok;
        public Task<ApiResult> SetActiveRouteAsync(string routeId, int pointIndex = 0, bool reverse = false, CancellationToken ct = default) => Ok;
        /// <summary>The next waypoints asked for, oldest first.</summary>
        public List<int> PointIndexes { get; } = [];
        public Task<ApiResult> ReplaceActiveRouteAsync(string routeId, int pointIndex, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> RestartAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ApiResult> SetPointIndexAsync(int pointIndex, CancellationToken ct = default)
        {
            PointIndexes.Add(pointIndex);
            return Ok;
        }
        public Task<ApiResult> ClearAsync(CancellationToken ct = default) => Ok;
    }

    private sealed class Rig : IAsyncDisposable
    {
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
        /// <summary>How often the server was asked who is logged in.</summary>
        public required NoAuthApi Auth { get; init; }
        /// <summary>For each announcement of the theme, how often the classes
        /// had been set by then.</summary>
        public required IReadOnlyList<int> Announced { get; init; }

        public IEnumerable<string> MapCalls(string function)
            => Map.Calls.Where(c => c.Function == function).Select(c => c.Function);

        public int ThemeCalls(string id) => Theme.Invocations[id].Count;

        public ValueTask DisposeAsync() => Ctx.DisposeAsync();
    }

    private static async Task<Rig> MakeAsync(bool withMap, string theme = "dark", bool osDark = false,
        bool observeThrows = false, bool hidden = false, bool keepAwake = false, Action<BunitJSModuleInterop>? wakeLockSetup = null,
        Func<IJSRuntime, IJSRuntime>? runtime = null)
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
        var log = new RecordingLogger<MainLayout>();
        ctx.ComponentFactories.AddStub<NavMenu>();
        ctx.ComponentFactories.AddStub<SearchBox>();
        ctx.ComponentFactories.AddStub<ConfirmationDialog>();

        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var settings = new FakeSettings { Theme = theme, KeepScreenAwake = keepAwake };
        var toasts = new FakeToastService();
        var course = new FakeCourseApi();
        var notifications = new ServerNotificationStore();
        var alarms = AlarmManagerFactory.Create([new ServerNotificationsAlarmRule(notifications, NoopNotificationsApi.Instance,
            NoopPublishedAlarmTracker.Instance, TestNotificationMonitor.Create())], time, settings);
        var baseUrl = new FakeBaseUrl();
        var signalk = new SignalkClient(baseUrl, NullLoggerFactory.Instance, new NavigationData(), new TrackBuffer(TimeProvider.System),
            TestAis.Store(time), new HttpClient(), settings, notifications, TestAis.Atons(time), new RadarStateStore(time, new FakeBaseUrl()), time);
        // As in the app, where the alarms hear of a notification first.
        notifications.OnPathChanged += _ => alarms.Evaluate(signalk.Data, []);
        var holder = new MapSessionHolder();
        var auth = new NoAuthApi();
        var page = new FakePageVisibility { Initially = hidden };
        var map = new ChartCallRecorder();

        ctx.Services.AddSingleton<TimeProvider>(time);
        ctx.Services.AddSingleton(signalk);
        ctx.Services.AddSingleton<IAppSettings>(settings);
        ctx.Services.AddSingleton<IToastService>(toasts);
        ctx.Services.AddSingleton<IAlarmManager>(alarms);
        ctx.Services.AddSingleton(new AutoAdvanceService(signalk, settings, new CourseQueue(course, signalk), alarms, notifications, toasts,
            OnaPlotter.Tests.Services.Resources.ResourceStoreTests.NewStore(), time));
        ctx.Services.AddSingleton(new UpdateChecker(new HttpClient(), new FakeNav("http://localhost/"), time));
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
            new ClientCapabilitiesService(ctx.JSInterop.JSRuntime), TimeProvider.System, ApiTestHelpers.VectorAddress(),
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
        return new Rig
        {
            Ctx = ctx, Settings = settings, Cut = cut,
            Map = map, Theme = themeModule, WakeLock = wakeLock, Log = log,
            Toasts = toasts, Signalk = signalk, Notifications = notifications, Alarms = alarms, Time = time, Course = course, Page = page, Announced = announced,
            Auth = auth,
        };
    }

    /// <summary>The page's runtime, but for one import that lands when the
    /// test says.</summary>
    private sealed class HeldImport(string path)
    {
        public TaskCompletionSource Arrive { get; } = new();

        public IJSRuntime Around(IJSRuntime inner) => new Runtime(this, inner);

        private async ValueTask<T> Answer<T>(IJSRuntime inner, string identifier, CancellationToken ct, object?[]? args)
        {
            if (identifier == "import" && (string?)args?[0] == path) await Arrive.Task;
            // The analyser (BL0016) wants every interop call in a try.
            try { return await inner.InvokeAsync<T>(identifier, ct, args); }
            catch (JSDisconnectedException) { throw; }
        }

        private sealed class Runtime(HeldImport held, IJSRuntime inner) : IJSRuntime
        {
            public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) =>
                held.Answer<T>(inner, identifier, default, args);

            public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
                held.Answer<T>(inner, identifier, cancellationToken, args);
        }
    }

    [Test]
    public async Task A_Layout_That_Leaves_While_A_Script_Loads_Wires_Nothing_And_Raises_Nothing()
    {
        var held = new HeldImport("./js/platform/viewport.js");
        await using var rig = await MakeAsync(withMap: false, runtime: held.Around);

        await rig.Cut.InvokeAsync(async () => await rig.Cut.Instance.DisposeAsync());
        await rig.Cut.InvokeAsync(held.Arrive.SetResult);

        await Assert.That(rig.Ctx.Renderer.UnhandledException.IsCompleted).IsFalse();
        await Assert.That(rig.Theme.Invocations).IsEmpty();
    }

    [Test]
    public async Task A_Layout_That_Leaves_While_The_Last_Script_Loads_Logs_No_Error()
    {
        var held = new HeldImport("./js/alarmBannerLayout.js");
        await using var rig = await MakeAsync(withMap: false, runtime: held.Around);

        await rig.Cut.InvokeAsync(async () => await rig.Cut.Instance.DisposeAsync());
        await rig.Cut.InvokeAsync(held.Arrive.SetResult);

        await Assert.That(rig.Log.Entries.Where(e => e.Level >= LogLevel.Warning)).IsEmpty();
    }

    private static Task RaiseSettingsChangedAsync(Rig rig)
        => rig.Cut.InvokeAsync(rig.Settings.InvokeOnSettingsChanged);

    private static Task FlipOsSchemeAsync(Rig rig, bool dark)
        => rig.Cut.InvokeAsync(() => rig.Cut.Instance.OnSystemColorSchemeChanged(dark));

    [Test]
    [Arguments(".topbar-menu-btn", ".nav-drawer-backdrop")]
    [Arguments(".alarm-log-btn", ".alarm-log-backdrop")]
    public async Task An_Open_Drawer_Holds_The_Chart(string opens, string closes)
    {
        await using var rig = await MakeAsync(withMap: false);
        var chart = rig.Ctx.Services.GetRequiredService<ChartHold>();
        await rig.Cut.InvokeAsync(() => rig.Cut.Find(opens).ClickAsync(new()));
        await Assert.That(chart.IsHeld).IsTrue();
        await rig.Cut.InvokeAsync(() => rig.Cut.Find(closes).ClickAsync(new()));
        await Assert.That(chart.IsHeld).IsFalse();
    }

    [Test]
    public async Task The_Navigation_Drawer_Closes_When_The_Window_Leaves_Its_Layout()
    {
        // A tablet turned on its side: CSS hides the drawer's backdrop.
        await using var rig = await MakeAsync(withMap: false);
        await rig.Cut.InvokeAsync(() => rig.Cut.Find(".topbar-menu-btn").ClickAsync(new()));

        await rig.Cut.InvokeAsync(() => rig.Cut.FindComponent<HoldsChart>().Instance.OnShown(false));

        await Assert.That(rig.Ctx.Services.GetRequiredService<ChartHold>().IsHeld).IsFalse();
        await Assert.That(rig.Cut.FindAll(".nav-drawer-open, .nav-drawer-backdrop")).IsEmpty();
        await Assert.That(rig.Cut.Find(".topbar-menu-btn").GetAttribute("aria-expanded")).IsEqualTo("false");
    }

    [Test]
    public async Task Next_WP_On_The_Arrival_Banner_Moves_The_Route_On_And_Takes_The_Banner_Away()
    {
        await using var rig = await MakeAsync(withMap: false);
        rig.Settings.AutoAdvanceWaypoints = false;
        rig.Course.ActiveRoute = new("/resources/routes/a", 3, false);
        rig.Signalk.Data.ApplyCourseNextPointPosition(47.0, 8.0);
        rig.Signalk.Data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/a");
        rig.Signalk.Data.Apply("navigation.course.activeRoute.pointTotal", 9);
        rig.Signalk.Data.Apply("navigation.course.activeRoute.pointIndex", 3);
        await rig.Cut.InvokeAsync(rig.Ctx.Services.GetRequiredService<AutoAdvanceService>().OnDataChanged);
        await rig.Cut.InvokeAsync(() =>
            rig.Notifications.Apply("notifications.navigation.arrivalCircleEntered", "alert", "arrived"));
        await Assert.That(rig.Course.PointIndexes).IsEmpty();

        await rig.Cut.Find("button.alarm-action").ClickAsync(new());

        await Assert.That(rig.Course.PointIndexes).IsEquivalentTo([4]);
        await Assert.That(rig.Cut.FindAll(".alarm-body")).IsEmpty();
    }

    [Test]
    public async Task Next_WP_On_A_Server_Banner_Is_Redrawn_With_The_Leg()
    {
        const string path = "notifications.navigation.arrivalCircleEntered";
        await using var rig = await MakeAsync(withMap: false);
        var advance = rig.Ctx.Services.GetRequiredService<AutoAdvanceService>();
        int Buttons() => rig.Cut.FindAll("button.alarm-action").Count(b => b.TextContent.Trim() == "Next WP");
        Task OnLeg(int index)
        {
            rig.Signalk.Data.Apply("navigation.course.activeRoute.pointIndex", index);
            return rig.Cut.InvokeAsync(advance.OnDataChanged);
        }
        rig.Signalk.Data.ApplyCourseNextPointPosition(47.0, 8.0);
        rig.Signalk.Data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/a");
        rig.Signalk.Data.Apply("navigation.course.activeRoute.pointTotal", 9);
        await OnLeg(3);

        await rig.Cut.InvokeAsync(() => rig.Notifications.Apply(path, "alert", "arrived"));
        await Assert.That(Buttons()).IsEqualTo(1);
        await OnLeg(4);
        await Assert.That(Buttons()).IsEqualTo(0);
        // Too soon for another evaluation, and the same text.
        await rig.Cut.InvokeAsync(() => rig.Notifications.Clear(path));
        await rig.Cut.InvokeAsync(() => rig.Notifications.Apply(path, "alert", "arrived"));
        await Assert.That(Buttons()).IsEqualTo(1);
    }

    [Test]
    public async Task The_Banner_At_The_Last_Waypoint_Offers_No_Next_One()
    {
        await using var rig = await MakeAsync(withMap: false);
        rig.Signalk.Data.ApplyCourseNextPointPosition(47.0, 8.0);
        rig.Signalk.Data.ApplyString("navigation.course.activeRoute.href", "/resources/routes/a");
        rig.Signalk.Data.Apply("navigation.course.activeRoute.pointTotal", 9);
        rig.Signalk.Data.Apply("navigation.course.activeRoute.pointIndex", 8);
        await rig.Cut.InvokeAsync(rig.Ctx.Services.GetRequiredService<AutoAdvanceService>().OnDataChanged);

        await rig.Cut.InvokeAsync(() =>
            rig.Notifications.Apply("notifications.navigation.arrivalCircleEntered", "alert", "arrived"));

        await Assert.That(rig.Cut.FindAll(".alarm-body")).Count().IsEqualTo(1);
        await Assert.That(rig.Cut.FindAll("button.alarm-action").Select(b => b.TextContent.Trim())).DoesNotContain("Next WP");
    }

    [Test]
    [Arguments("alarm", "Engine Room", "Highwater · Engine Room")]
    [Arguments("warn", "Engine Room", "Highwater · Engine Room")]
    [Arguments("alarm", null, "Highwater")]
    public async Task Banner_And_Log_Say_Where_Aboard_An_Alarm_Comes_From(string state, string? location, string text)
    {
        const string path = "notifications.electrical.bilge";
        await using var rig = await MakeAsync(withMap: false);
        await rig.Cut.InvokeAsync(() => rig.Notifications.Apply(path, state, "Highwater", location: location));
        await rig.Cut.Find("button.alarm-log-btn").ClickAsync(new());

        await Assert.That(rig.Cut.Find(".alarm-body").TextContent).Contains($"BILGE {text}");
        await Assert.That(rig.Cut.Find(".alarm-log-active .alarm-log-msg").TextContent.Trim()).IsEqualTo(text);
        await Assert.That(rig.Cut.FindAll(".alarm-place").Select(p => p.TextContent).Distinct())
            .IsEquivalentTo(location is null ? Array.Empty<string>() : [$"· {location}"]);

        await rig.Cut.InvokeAsync(() => rig.Alarms.DismissAsync(rig.Alarms.ActiveAlarms.Single()));
        await Assert.That(rig.Cut.Find(".alarm-log-recent .alarm-log-msg").TextContent.Trim()).IsEqualTo(text);
    }

    [Test]
    public async Task A_Snooze_Chip_Counts_Down_The_Minutes_Left()
    {
        await using var rig = await MakeAsync(withMap: false);
        await rig.Cut.InvokeAsync(() => rig.Notifications.Apply("notifications.electrical.bilge", "warn", "Highwater"));
        await rig.Cut.InvokeAsync(() => rig.Alarms.SnoozeAsync(rig.Alarms.ActiveAlarms.Single()));
        string Left() => rig.Cut.Find(".snooze-chip-time").TextContent;
        await Assert.That(Left()).IsEqualTo($"{rig.Alarms.SnoozeDurationMinutes}m");

        // 90 s left: a started minute counts.
        rig.Time.Advance(TimeSpan.FromSeconds(rig.Alarms.SnoozeDurationMinutes * 60 - 90));
        await rig.Cut.InvokeAsync(() => { });
        await Assert.That(Left()).IsEqualTo("2m");

        rig.Time.Advance(TimeSpan.FromSeconds(60));
        await rig.Cut.InvokeAsync(() => { });
        await Assert.That(Left()).IsEqualTo("1m");
    }

    [Test]
    public async Task A_Server_Still_Unreachable_After_Five_Seconds_Is_Told_Once()
    {
        await using var rig = await MakeAsync(withMap: false);
        rig.Time.Advance(TimeSpan.FromMilliseconds(4999));
        await rig.Cut.InvokeAsync(() => { });
        await Assert.That(rig.Toasts.Warnings).IsEmpty();

        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await rig.Cut.InvokeAsync(() => { });

        await Assert.That(rig.Toasts.Warnings).Count().IsEqualTo(1);
    }

    [Test]
    [Arguments(".alarm-body-hold")]
    [Arguments(".alarm-action-danger")]
    public async Task A_Danger_Alarm_Is_Dismissed_By_A_Hold_As_Long_As_Its_Bar(string holds)
    {
        await using var rig = await MakeAsync(withMap: false);
        await rig.Cut.InvokeAsync(() => rig.Notifications.Apply("notifications.electrical.bilge", "alarm", "Highwater"));
        await rig.Cut.Find("button.alarm-log-btn").ClickAsync(new());
        await Assert.That(rig.Cut.Find(holds).GetAttribute("style")).IsEqualTo("--hold-ms: 600ms");

        await rig.Cut.InvokeAsync(() => rig.Cut.Find(holds).PointerDownAsync(new()));
        rig.Time.Advance(TimeSpan.FromMilliseconds(599));
        await rig.Cut.InvokeAsync(() => { });
        await Assert.That(rig.Alarms.ActiveAlarms).Count().IsEqualTo(1);

        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await rig.Cut.InvokeAsync(() => { });
        await Assert.That(rig.Alarms.ActiveAlarms).IsEmpty();
    }

    [Test]
    public async Task The_Log_Counts_Alarms_Of_Two_Places_Apart()
    {
        const string path = "notifications.electrical.bilge";
        await using var rig = await MakeAsync(withMap: false);
        await rig.Cut.Find("button.alarm-log-btn").ClickAsync(new());
        foreach (var location in (string[])["ER Port", "Engine Room", "Engine Room"])
        {
            await rig.Cut.InvokeAsync(() => rig.Notifications.Apply(path, "alarm", "Highwater", location: location));
            rig.Time.Advance(TimeSpan.FromMinutes(1));
            await rig.Cut.InvokeAsync(() => rig.Notifications.Clear(path));
            rig.Time.Advance(TimeSpan.FromMinutes(1));
        }

        var rows = rig.Cut.FindAll(".alarm-log-recent .alarm-log-item").Select(row =>
            row.QuerySelector(".alarm-place")!.TextContent + " " + row.QuerySelector(".alarm-log-count")?.TextContent);
        await Assert.That(string.Join(", ", rows)).IsEqualTo("· Engine Room x2, · ER Port ");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Only_A_Return_From_The_Background_Ages_The_Instruments_And_Asks_For_The_Login(bool bootsHidden)
    {
        await using var rig = await MakeAsync(withMap: false, hidden: bootsHidden);
        var data = rig.Signalk.Data;
        data.Apply(SkPaths.Environment.Wind.SpeedTrue, 4.2);
        int probes = rig.Auth.StatusProbes;
        await Assert.That(data.WindSpeedTrue).IsNotNull();

        // Showing, or hidden, all along.
        rig.Page.OnHidden!(bootsHidden);
        await Assert.That(data.WindSpeedTrue).IsNotNull();
        rig.Page.OnHidden(true);
        await Assert.That(data.WindSpeedTrue).IsNotNull();
        await Assert.That(rig.Auth.StatusProbes).IsEqualTo(probes);

        rig.Page.OnHidden(false);
        await Assert.That(data.WindSpeedTrue).IsNull();
        await Assert.That(rig.Auth.StatusProbes).IsEqualTo(probes + 1);

        // Told again that it shows: no second return.
        data.Apply(SkPaths.Environment.Wind.SpeedTrue, 4.3);
        rig.Page.OnHidden(false);
        await Assert.That(data.WindSpeedTrue).IsNotNull();
        await Assert.That(rig.Auth.StatusProbes).IsEqualTo(probes + 1);
    }

    [Test]
    public async Task Theme_Change_Refreshes_The_Palette_Once_Without_Topbar_Use()
    {
        await using var rig = await MakeAsync(withMap: true);

        rig.Settings.Theme = "light";
        await RaiseSettingsChangedAsync(rig);
        await RaiseSettingsChangedAsync(rig);

        await Assert.That(rig.MapCalls("RefreshPalette").Count()).IsEqualTo(1);
        // First render, then this one change: once each per pair.
        await Assert.That(rig.ThemeCalls("setTheme")).IsEqualTo(2);
        await Assert.That(rig.ThemeCalls("setNightMode")).IsEqualTo(2);
    }

    [Test]
    public async Task The_Theme_Is_Announced_After_Its_Classes_Are_Set()
    {
        await using var rig = await MakeAsync(withMap: false);

        rig.Settings.NightMode = true;
        await RaiseSettingsChangedAsync(rig);
        await RaiseSettingsChangedAsync(rig);

        // At the start, then once for the one change.
        await Assert.That(rig.Announced).IsEquivalentTo([1, 2], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Chart_That_Cannot_Take_The_Theme_Does_Not_Keep_The_Page_From_It()
    {
        await using var rig = await MakeAsync(withMap: true);
        rig.Map.Answers["RefreshPalette"] = () => throw new InvalidOperationException("chart broke");

        rig.Settings.NightMode = true;
        await RaiseSettingsChangedAsync(rig);

        await Assert.That(rig.Cut.FindAll(".page.night-mode-global")).Count().IsEqualTo(1);
    }

    [Test]
    public async Task Night_Mode_Change_Refreshes_The_Palette_Once()
    {
        await using var rig = await MakeAsync(withMap: true);

        rig.Settings.NightMode = true;
        await RaiseSettingsChangedAsync(rig);

        await Assert.That(rig.MapCalls("RefreshPalette").Count()).IsEqualTo(1);
    }

    [Test]
    public async Task Night_Mode_On_A_Dark_Theme_Still_Refreshes()
    {
        // Effective theme stays "dark"; the night flag alone changes the palette.
        await using var rig = await MakeAsync(withMap: true);
        rig.Settings.Theme = "dark";
        await RaiseSettingsChangedAsync(rig);
        rig.Map.Calls.Clear();

        rig.Settings.NightMode = true;
        await RaiseSettingsChangedAsync(rig);

        await Assert.That(rig.MapCalls("RefreshPalette").Count()).IsEqualTo(1);
    }

    [Test]
    public async Task Unrelated_Setting_Does_Not_Refresh()
    {
        await using var rig = await MakeAsync(withMap: true);
        await rig.Cut.Find("button[aria-label='Zoom in']").ClickAsync(new());

        rig.Settings.KeepScreenAwake = !rig.Settings.KeepScreenAwake;
        await RaiseSettingsChangedAsync(rig);

        await Assert.That(rig.MapCalls("RefreshPalette")).IsEmpty();
        await Assert.That(rig.ThemeCalls("setTheme")).IsEqualTo(1);
        await Assert.That(rig.ThemeCalls("setNightMode")).IsEqualTo(1);
    }

    private static bool[] WakeLockCalls(Rig rig)
        => [.. rig.WakeLock.Invocations["setWakeLock"].Select(call => (bool)call.Arguments[0]!)];

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_Wake_Lock_Is_Told_Only_Of_A_Change(bool keptAwake)
    {
        await using var rig = await MakeAsync(withMap: false, keepAwake: keptAwake);
        bool[] atStart = keptAwake ? [true] : [];
        await Assert.That(WakeLockCalls(rig)).IsEquivalentTo(atStart, CollectionOrdering.Matching);

        rig.Settings.NightMode = true;
        await RaiseSettingsChangedAsync(rig);
        await Assert.That(WakeLockCalls(rig)).IsEquivalentTo(atStart, CollectionOrdering.Matching);

        rig.Settings.KeepScreenAwake = !keptAwake;
        await RaiseSettingsChangedAsync(rig);
        await RaiseSettingsChangedAsync(rig);
        await Assert.That(WakeLockCalls(rig)).IsEquivalentTo(atStart.Append(!keptAwake), CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Wake_Lock_Call_That_Failed_Is_Made_Again()
    {
        await using var rig = await MakeAsync(withMap: false, keepAwake: true,
            wakeLockSetup: module => module.SetupVoid("setWakeLock", _ => true).SetException(new JSException("no lock")));

        await RaiseSettingsChangedAsync(rig);

        await Assert.That(WakeLockCalls(rig)).IsEquivalentTo([true, true]);
        await Assert.That(rig.Log.Entries.Select(e => e.Level)).IsEquivalentTo([LogLevel.Warning, LogLevel.Warning]);
    }

    [Test]
    public async Task Theme_Change_Without_A_Map_Restyles_The_Page_And_Calls_No_Map()
    {
        await using var rig = await MakeAsync(withMap: false);

        rig.Settings.Theme = "light";
        await RaiseSettingsChangedAsync(rig);

        await Assert.That(rig.ThemeCalls("setTheme")).IsEqualTo(2);
        await Assert.That(rig.Theme.Invocations["setTheme"][^1].Arguments[0]).IsEqualTo("light");
        await Assert.That(rig.Map.Calls).IsEmpty();
    }

    [Test]
    public async Task Os_Scheme_Flip_Under_The_System_Theme_Refreshes_Once_Per_Change()
    {
        await using var rig = await MakeAsync(withMap: true, theme: "system", osDark: false);

        await FlipOsSchemeAsync(rig, true);
        await FlipOsSchemeAsync(rig, true);
        await Assert.That(rig.MapCalls("RefreshPalette").Count()).IsEqualTo(1);
        await Assert.That(rig.ThemeCalls("setTheme")).IsEqualTo(2);

        await FlipOsSchemeAsync(rig, false);
        await Assert.That(rig.MapCalls("RefreshPalette").Count()).IsEqualTo(2);
        await Assert.That(rig.ThemeCalls("setTheme")).IsEqualTo(3);
        await Assert.That(rig.Theme.Invocations["setTheme"][^1].Arguments[0]).IsEqualTo("system");
    }

    [Test]
    public async Task A_Theme_The_Page_Cannot_Take_Is_Logged()
    {
        // The OS listener calls in from JS: nothing may come back thrown.
        await using var rig = await MakeAsync(withMap: false, theme: "system");
        var failure = new JSException("no document");
        rig.Theme.SetupVoid("setNightMode", _ => true).SetException(failure);
        rig.Settings.NightMode = true;

        await FlipOsSchemeAsync(rig, true);

        var warning = rig.Log.Entries.Single();
        await Assert.That((warning.Level, warning.Exception)).IsEqualTo((LogLevel.Warning, (Exception?)failure));
        // The map still reads its palette.
        await Assert.That(rig.Announced.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Os_Scheme_Flip_Under_A_Fixed_Theme_Changes_Nothing()
    {
        await using var rig = await MakeAsync(withMap: true, theme: "light");

        await FlipOsSchemeAsync(rig, true);

        await Assert.That(rig.MapCalls("RefreshPalette")).IsEmpty();
        await Assert.That(rig.ThemeCalls("setTheme")).IsEqualTo(1);
    }

    [Test]
    public async Task A_Failing_Scheme_Observer_Still_Applies_The_Boot_Theme()
    {
        await using var rig = await MakeAsync(withMap: true, theme: "light", observeThrows: true);

        await Assert.That(rig.ThemeCalls("setTheme")).IsEqualTo(1);
        await Assert.That(rig.Theme.Invocations["setTheme"][0].Arguments[0]).IsEqualTo("light");
        await Assert.That(rig.ThemeCalls("setNightMode")).IsEqualTo(1);

        // The gate still works off the boot pair: a settings change that
        // leaves it alone pushes nothing.
        await RaiseSettingsChangedAsync(rig);
        await Assert.That(rig.ThemeCalls("setTheme")).IsEqualTo(1);
    }

    [Test]
    public async Task Os_Scheme_Read_At_Boot_Is_No_Change()
    {
        // The OS was dark before the layout booted: observeSystemScheme
        // reported it, so a "dark" upcall afterwards is not a change.
        await using var rig = await MakeAsync(withMap: true, theme: "system", osDark: true);

        await FlipOsSchemeAsync(rig, true);

        await Assert.That(rig.MapCalls("RefreshPalette")).IsEmpty();
        await Assert.That(rig.ThemeCalls("observeSystemScheme")).IsEqualTo(1);
    }

    [Test]
    public async Task Zoom_Buttons_Zoom_The_Current_Map()
    {
        await using var rig = await MakeAsync(withMap: true);

        await rig.Cut.Find("button[aria-label='Zoom in']").ClickAsync(new());
        await rig.Cut.Find("button[aria-label='Zoom out']").ClickAsync(new());

        var zooms = rig.Map.Calls.Where(c => c.Function == "ZoomByLevels").Select(c => c.ToString());
        await Assert.That(zooms).IsEquivalentTo(["ZoomByLevels[true,1]", "ZoomByLevels[false,1]"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Zoom_Buttons_Without_A_Map_Do_Nothing()
    {
        await using var rig = await MakeAsync(withMap: false);

        await rig.Cut.Find("button[aria-label='Zoom in']").ClickAsync(new());
        await rig.Cut.Find("button[aria-label='Zoom out']").ClickAsync(new());

        await Assert.That(rig.Map.Calls).IsEmpty();
    }

    [Test]
    public async Task Search_Pick_And_Clear_Go_To_The_Current_Map()
    {
        await using var rig = await MakeAsync(withMap: true);
        var search = rig.Cut.FindComponent<Stub<SearchBox>>();

        await rig.Cut.InvokeAsync(() => search.Instance.Parameters.Get(x => x.OnPicked)
            .InvokeAsync(new PlaceResult("Hanko", "Hanko, Finland", 59.82, 22.97, PlaceSource.Photon)));
        await rig.Cut.InvokeAsync(() => search.Instance.Parameters.Get(x => x.OnCleared).InvokeAsync());

        var fly = rig.Map.Calls.Single(c => c.Function == "FlyToSearchResult");
        await Assert.That(fly.Arguments).IsEquivalentTo(new object?[] { 59.82, 22.97, null },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.MapCalls("ClearSearchPin").Count()).IsEqualTo(1);
    }

    [Test]
    public async Task A_Search_Left_Open_Does_Not_Keep_The_Chips_Hidden_On_The_Way_Back()
    {
        await using var rig = await MakeAsync(withMap: false);
        var nav = rig.Ctx.Services.GetRequiredService<NavigationManager>();
        var search = rig.Cut.FindComponent<Stub<SearchBox>>();
        await rig.Cut.InvokeAsync(() => search.Instance.Parameters.Get(x => x.OnExpandedChanged).InvokeAsync(true));
        await Assert.That(rig.Cut.FindAll(".topbar-search-active")).Count().IsEqualTo(1);

        // The map page's own query leaves it open.
        await rig.Cut.InvokeAsync(() => nav.NavigateTo("map?focus=route:r1"));
        await Assert.That(rig.Cut.FindAll(".topbar-search-active")).Count().IsEqualTo(1);

        await rig.Cut.InvokeAsync(() => nav.NavigateTo("settings"));
        await Assert.That(rig.Cut.FindAll(".topbar-search-active")).IsEmpty();
        await rig.Cut.InvokeAsync(() => nav.NavigateTo("map"));
        await Assert.That(rig.Cut.FindAll(".topbar-search-active")).IsEmpty();
    }

    [Test]
    public async Task Search_Without_A_Map_Does_Nothing()
    {
        await using var rig = await MakeAsync(withMap: false);
        var search = rig.Cut.FindComponent<Stub<SearchBox>>();

        await rig.Cut.InvokeAsync(() => search.Instance.Parameters.Get(x => x.OnPicked)
            .InvokeAsync(new PlaceResult("Hanko", "Hanko, Finland", 59.82, 22.97, PlaceSource.Photon)));
        await rig.Cut.InvokeAsync(() => search.Instance.Parameters.Get(x => x.OnCleared).InvokeAsync());

        await Assert.That(rig.Map.Calls).IsEmpty();
    }
}
