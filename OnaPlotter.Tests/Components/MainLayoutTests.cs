using System.Net.WebSockets;
using System.Text.Json;
using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Auth;
using OnaPlotter.Services.Signalk;
using OnaPlotter.Services.State;
using TUnit.Assertions.Enums;
using static OnaPlotter.Tests.Components.MainLayoutRig;
using Rig = OnaPlotter.Tests.Components.MainLayoutRig;

namespace OnaPlotter.Tests.Components;

/// <summary>What the frame around every page tells the helm and does for it:
/// the topbar's chips and buttons, the navigation drawer, the toasts and the
/// scripts it sets up. How it reaches the map, and its alarms, are in
/// <see cref="MainLayoutMapTopbarTests"/>.</summary>
public class MainLayoutTests
{
    private const string Fullscreen = "./js/platform/fullscreen.js";
    private const string Viewport = "./js/platform/viewport.js";
    private const string FocusCall = "Blazor._internal.domWrapper.focus";

    private static Task ConnectAsync(Rig rig) => rig.Cut.InvokeAsync(() =>
    {
        rig.Signalk.MarkConnectionOpened();
        rig.Signalk.RaiseConnectionChanged();
    });

    private static Task ClickAsync(Rig rig, string selector) =>
        rig.Cut.InvokeAsync(() => rig.Cut.Find(selector).ClickAsync(new()));

    private static string Chips(Rig rig) => rig.Cut.Find(".top-row").GetAttribute("data-status-chips")!;

    // --- The connection -----------------------------------------------------

    [Test]
    public async Task The_Chip_Tells_Offline_Live_And_Stale()
    {
        await using var rig = await MakeAsync(withMap: false);
        await rig.Ctx.Services.GetRequiredService<StaleDataMonitor>().StartAsync(default);
        string Shown()
        {
            var chip = rig.Cut.Find(".connection-status");
            string dot = rig.Cut.Find(".connection-dot").ClassName!.Trim();
            return $"{chip.TextContent.Trim()}|{chip.ClassName!.Trim()}|{dot}|{chip.GetAttribute("title")}";
        }
        await Assert.That(Shown()).IsEqualTo(
            "Offline|connection-status disconnected|connection-dot disconnected|WebSocket connection lost");

        await ConnectAsync(rig);
        await Assert.That(Shown()).IsEqualTo("Live|connection-status|connection-dot connected|Receiving data");

        rig.Time.Advance(TimeSpan.FromSeconds(6));
        await rig.Cut.InvokeAsync(() => { });
        await Assert.That(Shown()).IsEqualTo(
            "Stale|connection-status stale|connection-dot stale|Connected but no data received for 5+ seconds");
    }

    [Test]
    public async Task Retry_Is_There_While_Offline_And_Connects_At_Once()
    {
        int attempts = 0;
        await using var rig = await MakeAsync(withMap: false, connect: (_, _) =>
        {
            attempts++;
            return Task.FromException<WebSocket>(new WebSocketException("no server"));
        });
        await rig.Cut.InvokeAsync(() => rig.Signalk.StartAsync());
        await Assert.That(attempts).IsEqualTo(1);

        await ClickAsync(rig, ".connection-retry");
        await rig.Cut.InvokeAsync(() => { });

        await Assert.That(attempts).IsEqualTo(2);
        await Assert.That(rig.Toasts.Shown).IsEquivalentTo([(ToastLevel.Info, "Reconnecting...")]);
        await rig.Cut.InvokeAsync(async () => await rig.Signalk.DisposeAsync());
    }

    [Test]
    public async Task Without_A_Login_A_Chip_Leads_To_It_And_The_Tooltip_Says_Who_Came_In()
    {
        await using var rig = await MakeAsync(withMap: false);
        var login = rig.Ctx.Services.GetRequiredService<LoginStatusPoller>();
        await ConnectAsync(rig);
        await Assert.That(Chips(rig)).IsEqualTo("0");

        rig.Auth.Status = new() { AuthenticationRequired = true, Status = "notLoggedIn" };
        await rig.Cut.InvokeAsync(login.RefreshAsync);
        await Assert.That(rig.Cut.Find(".auth-warning-chip").GetAttribute("href")).IsEqualTo("http://test.local/admin/#/login");
        await Assert.That(Chips(rig)).IsEqualTo("1");
        await Assert.That(rig.Cut.Find(".connection-status").GetAttribute("title")).IsEqualTo("Receiving data");

        rig.Auth.Status = new() { AuthenticationRequired = true, Status = "loggedIn", Username = "skipper" };
        await rig.Cut.InvokeAsync(login.RefreshAsync);
        await Assert.That(rig.Cut.FindAll(".auth-warning-chip")).IsEmpty();
        await Assert.That(rig.Cut.Find(".connection-status").GetAttribute("title")).IsEqualTo("Receiving data - signed in as skipper");
    }

    [Test]
    public async Task A_Server_Reached_In_Time_Gets_No_Word_About_Its_Address()
    {
        await using var rig = await MakeAsync(withMap: false);
        await ConnectAsync(rig);

        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await rig.Cut.InvokeAsync(() => { });

        await Assert.That(rig.Toasts.Shown).IsEmpty();
    }

    // --- The buttons ----------------------------------------------------------

    // It stands beside the top bar's icon buttons and looks like them.
    [Test]
    public async Task The_Notifications_Button_Is_The_Apps_Button()
    {
        await using var rig = await MakeAsync(withMap: false);

        await Assert.That(rig.Cut.Find(".alarm-log-btn").ClassList).Contains("map-btn");
    }

    [Test]
    public async Task The_Notifications_Button_Counts_What_Stands_Or_What_Was()
    {
        await using var rig = await MakeAsync(withMap: false);
        async Task<string> ShownAsync(Func<Task>? after = null)
        {
            if (after is not null) await rig.Cut.InvokeAsync(after);
            var button = rig.Cut.Find(".alarm-log-btn");
            string badge = button.QuerySelector(".alarm-log-badge")?.TextContent ?? "-";
            string label = button.QuerySelector(".alarm-log-label-full")!.TextContent.Trim();
            return $"{label}|{badge}|{button.ClassList.Contains("alarm-log-btn-active")}|{button.GetAttribute("title")}";
        }
        Task RaiseAsync(string what)
        {
            rig.Time.Advance(TimeSpan.FromSeconds(5));
            rig.Notifications.Apply($"notifications.electrical.{what}", "warn", what);
            return Task.CompletedTask;
        }

        await Assert.That(await ShownAsync()).IsEqualTo("Notifications|-|False|Notifications - no recent events");
        await Assert.That(await ShownAsync(() => RaiseAsync("bilge")))
            .IsEqualTo("Notifications 1|1|True|1 active notification - tap to view");
        await Assert.That(await ShownAsync(() => RaiseAsync("shore")))
            .IsEqualTo("Notifications 2|2|True|2 active notifications - tap to view");
        await rig.Cut.InvokeAsync(() => rig.Alarms.DismissAsync(rig.Alarms.ActiveAlarms[0]));
        await Assert.That(await ShownAsync(() => rig.Alarms.DismissAsync(rig.Alarms.ActiveAlarms[0])))
            .IsEqualTo("Notifications 2|2|False|Notifications (2 recent)");
        await RaiseAsync("fridge");
        await Assert.That(await ShownAsync(() => rig.Alarms.SnoozeAsync(rig.Alarms.ActiveAlarms[0])))
            .IsEqualTo("Notifications 3|3|False|Notifications (3 recent, 1 snoozed)");
    }

    [Test]
    public async Task More_Alarms_Than_The_Banner_Has_Room_For_Are_All_Counted_And_Listed()
    {
        await using var rig = await MakeAsync(withMap: false);
        string[] stands = ["bilge", "shore", "fridge", "engine", "rudder"];
        await rig.Cut.InvokeAsync(() =>
        {
            foreach (string what in stands)
            {
                rig.Time.Advance(TimeSpan.FromSeconds(5));
                rig.Notifications.Apply($"notifications.electrical.{what}", "warn", what);
            }
        });

        await ClickAsync(rig, ".alarm-overflow-wide");

        await Assert.That(rig.Cut.FindAll(".alarm-banner")).Count().IsEqualTo(AlarmManager.MaxActiveAlarms);
        await Assert.That(rig.Cut.Find(".alarm-log-badge").TextContent).IsEqualTo("5");
        var rows = rig.Cut.FindAll(".alarm-log-active-item");
        await Assert.That(rows.Select(r => stands.Single(w => r.QuerySelector(".alarm-log-msg")!.TextContent.Contains(w))))
            .IsEquivalentTo(stands);
        await Assert.That(rows.All(r => r.QuerySelector(".alarm-log-active-actions button") is not null)).IsTrue();
    }

    [Test]
    public async Task The_Moon_Goes_To_Night_And_The_Sun_Back_To_Day()
    {
        await using var rig = await MakeAsync(withMap: false);
        string moon = rig.Cut.Find(".topbar-night-btn").InnerHtml;

        await ClickAsync(rig, "[aria-label='Enable night mode']");
        await Assert.That(rig.Settings.NightMode).IsTrue();
        await Assert.That(rig.Cut.FindAll(".page.night-mode-global")).Count().IsEqualTo(1);
        await Assert.That(rig.Cut.Find(".topbar-night-btn").InnerHtml).IsNotEqualTo(moon);

        await ClickAsync(rig, "[aria-label='Disable night mode']");
        await Assert.That(rig.Settings.NightMode).IsFalse();
        await Assert.That(rig.Cut.Find(".topbar-night-btn").InnerHtml).IsEqualTo(moon);
    }

    [Test]
    public async Task A_Browser_Without_Fullscreen_Has_No_Button_For_It()
    {
        await using var rig = await MakeAsync(withMap: false);

        await Assert.That(rig.Cut.Find(".topbar-fullscreen-btn").ClassList).Contains("d-none");
        await Assert.That(rig.Ctx.JSInterop.Invocations["attachTrigger"]).IsEmpty();
    }

    [Test]
    public async Task Fullscreen_Folds_The_Sidebar_And_Leaving_It_Brings_It_Back()
    {
        await using var rig = await MakeAsync(withMap: false, browser: js =>
        {
            var module = js.SetupModule(Fullscreen);
            module.Mode = JSRuntimeMode.Loose;
            module.Setup<bool>("isSupported").SetResult(true);
        });
        IElement Button() => rig.Cut.Find(".topbar-fullscreen-btn");
        await Assert.That(Button().ClassList).DoesNotContain("d-none");
        await Assert.That(rig.Ctx.JSInterop.Invocations["attachTrigger"].Count).IsEqualTo(1);
        await Assert.That(Button().GetAttribute("title")).IsEqualTo("Enter fullscreen");

        await rig.Cut.InvokeAsync(() => rig.Cut.Instance.OnFullscreenChanged(true));
        await Assert.That(Button().GetAttribute("title")).IsEqualTo("Exit fullscreen");
        await Assert.That(rig.Cut.FindAll(".page.sidebar-collapsed")).Count().IsEqualTo(1);

        // The helm unfolds it by hand: that stays.
        rig.Settings.SidebarCollapsed = false;
        await rig.Cut.InvokeAsync(() => rig.Cut.Instance.OnFullscreenChanged(false));
        await Assert.That(Button().GetAttribute("title")).IsEqualTo("Enter fullscreen");
        await Assert.That(rig.Cut.FindAll(".page.sidebar-collapsed")).IsEmpty();
    }

    // --- The update -------------------------------------------------------------

    private static void Worker(BunitJSInterop js)
    {
        var module = js.SetupModule(AppUpdateService.ModulePath);
        module.Mode = JSRuntimeMode.Loose;
        module.Setup<bool>("watchForUpdate", _ => true).SetResult(true);
        module.Setup<bool>("applyUpdate").SetResult(true);
    }

    private static BunitNavigationManager Navigation(Rig rig) => rig.Ctx.Services.GetRequiredService<BunitNavigationManager>();

    [Test]
    public async Task A_Build_That_Waits_Takes_Over_When_The_Helm_Taps()
    {
        await using var rig = await MakeAsync(withMap: false, browser: Worker);
        await rig.Cut.InvokeAsync(rig.Ctx.Services.GetRequiredService<UpdateChecker>().CheckAsync);
        // The host's build reaches the page through the worker only.
        await Assert.That(rig.Ctx.JSInterop.Invocations["poll"].Select(c => c.Arguments[0]))
            .IsEquivalentTo(new object?[] { null, HostBuild }, CollectionOrdering.Matching);
        await Assert.That(rig.Cut.FindAll(".update-available-chip")).IsEmpty();

        await rig.Cut.InvokeAsync(rig.Ctx.Services.GetRequiredService<AppUpdateService>().OnUpdateReady);
        // Offline, too.
        await Assert.That(Chips(rig)).IsEqualTo("2");
        int pages = Navigation(rig).History.Count;
        await ClickAsync(rig, ".update-available-chip");

        await Assert.That(rig.Ctx.JSInterop.Invocations["applyUpdate"].Count).IsEqualTo(1);
        await Assert.That(Navigation(rig).History.Count).IsEqualTo(pages);
    }

    [Test]
    public async Task Without_A_Worker_The_Tap_Loads_The_Hosts_Build()
    {
        await using var rig = await MakeAsync(withMap: false);
        await rig.Cut.InvokeAsync(rig.Ctx.Services.GetRequiredService<UpdateChecker>().CheckAsync);

        await ClickAsync(rig, ".update-available-chip");

        await Assert.That(rig.Ctx.JSInterop.Invocations["poll"]).IsEmpty();
        var load = Navigation(rig).History.First();
        await Assert.That((load.Uri, load.Options.ForceLoad)).IsEqualTo(("http://localhost/map", true));
    }

    // --- The page's look -----------------------------------------------------------

    [Test]
    [Arguments("map", false, false, false, "page-map")]
    [Arguments("signalk-onaplotter/map/", true, false, false, "page-map page-big-type")]
    [Arguments("map", false, true, false, "page-map page-map-bottom-panel")]
    [Arguments("map", false, false, true, "page-map page-map-anchor-dragging")]
    [Arguments("history", true, true, true, "page-history")]
    [Arguments("settings", true, true, true, "")]
    public async Task The_Page_Is_Marked_For_The_Style_Sheet(string page, bool big, bool panel, bool dragging, string marks)
    {
        await using var rig = await MakeAsync(withMap: false);
        rig.Settings.BigType = big;
        await rig.Cut.InvokeAsync(() => rig.Ctx.Services.GetRequiredService<MapChromeState>().Set(panel, dragging));

        await rig.Cut.InvokeAsync(() => rig.Ctx.Services.GetRequiredService<NavigationManager>().NavigateTo(page));

        await Assert.That(string.Join(' ', rig.Cut.Find(".page").ClassList.Where(c => c.StartsWith("page-", StringComparison.Ordinal))))
            .IsEqualTo(marks);
        // Only the map can be zoomed.
        await Assert.That(rig.Cut.FindAll(".topbar-zoom-btn").Count).IsEqualTo(marks.StartsWith("page-map", StringComparison.Ordinal) ? 2 : 0);
    }

    [Test]
    [Arguments("true", true)]
    [Arguments("false", false)]
    public async Task A_Narrow_Screen_Starts_With_The_Rail(string narrow, bool folded)
    {
        await using var rig = await MakeAsync(withMap: false, browser: js =>
        {
            var viewport = js.SetupModule(Viewport);
            viewport.Setup<bool>("prefersCollapsedRail").SetResult(bool.Parse(narrow));
            // A browser that says nothing of its screen.
            viewport.Setup<JsonElement>("screenProbe").SetResult(JsonElement.Parse("null"));
        });

        await Assert.That(rig.Cut.FindAll(".page.sidebar-collapsed").Count).IsEqualTo(folded ? 1 : 0);
        await Assert.That(rig.Log.Entries).IsEmpty();
    }

    // --- The navigation drawer -------------------------------------------------------

    private static string Focused(Rig rig) =>
        ((ElementReference)rig.Ctx.JSInterop.Invocations[FocusCall][^1].Arguments[0]!).Id;

    [Test]
    public async Task The_Focus_Goes_Into_The_Drawer_And_Escape_Brings_It_Back()
    {
        await using var rig = await MakeAsync(withMap: false);
        Task PressAsync(string key) =>
            rig.Cut.InvokeAsync(() => rig.Cut.Find(".sidebar").KeyDownAsync(new KeyboardEventArgs { Key = key }));
        // Without a drawer the rail has nothing to close.
        await PressAsync("Escape");
        await Assert.That(rig.Ctx.JSInterop.Invocations[FocusCall]).IsEmpty();

        await ClickAsync(rig, ".topbar-menu-btn");
        string drawer = Focused(rig);
        await PressAsync("Tab");
        await Assert.That(rig.Cut.FindAll(".nav-drawer-open")).Count().IsEqualTo(1);

        await PressAsync("Escape");
        await Assert.That(rig.Cut.FindAll(".nav-drawer-open")).IsEmpty();
        await Assert.That(rig.Ctx.JSInterop.Invocations[FocusCall].Count).IsEqualTo(2);
        await Assert.That(Focused(rig)).IsNotEqualTo(drawer);
    }

    [Test]
    public async Task Picking_A_Page_Closes_The_Drawer_And_Leaves_The_Focus_To_The_Page()
    {
        await using var rig = await MakeAsync(withMap: false);
        await ClickAsync(rig, ".topbar-menu-btn");

        await rig.Cut.InvokeAsync(() => rig.Ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("settings"));

        await Assert.That(rig.Cut.FindAll(".nav-drawer-open")).IsEmpty();
        await Assert.That(rig.Ctx.JSInterop.Invocations[FocusCall].Count).IsEqualTo(1);
    }

    public static IEnumerable<Func<Exception>> NoFocus() => [() => new JSException("no element"), () => new JSDisconnectedException("gone")];

    [Test]
    [MethodDataSource(nameof(NoFocus))]
    public async Task A_Drawer_That_Cannot_Take_The_Focus_Opens_All_The_Same(Exception fault)
    {
        await using var rig = await MakeAsync(withMap: false, browser: js => js.SetupVoid(FocusCall, _ => true).SetException(fault));

        await ClickAsync(rig, ".topbar-menu-btn");

        await Assert.That(rig.Cut.FindAll(".nav-drawer-open")).Count().IsEqualTo(1);
        await Assert.That(rig.Ctx.Renderer.UnhandledException.IsCompleted).IsFalse();
    }

    // --- The toasts ---------------------------------------------------------------------

    [Test]
    public async Task A_Toast_Stands_Below_The_Banner_And_Goes_With_A_Tap()
    {
        var cards = new ToastService(TestClock.New());
        await using var rig = await MakeAsync(withMap: false, cards: cards);
        await Assert.That(rig.Cut.FindAll(".toast-stack")).IsEmpty();

        await rig.Cut.InvokeAsync(() => cards.Success("Saved"));
        await rig.Cut.InvokeAsync(() => cards.Error("Save failed"));
        await Assert.That(rig.Cut.FindAll(".toast-item").Select(t => $"{t.ClassName} {t.GetAttribute("aria-live")} {t.TextContent.Trim()}"))
            .IsEquivalentTo(["toast-item toast-success polite Saved", "toast-item toast-error assertive Save failed"], CollectionOrdering.Matching);
        await Assert.That(rig.Cut.FindAll(".toast-stack-below-banner, .toast-action")).IsEmpty();

        await rig.Cut.InvokeAsync(() => rig.Notifications.Apply("notifications.electrical.bilge", "warn", "Highwater"));
        await Assert.That(rig.Cut.FindAll(".toast-stack-below-banner")).Count().IsEqualTo(1);

        await ClickAsync(rig, ".toast-success");
        await Assert.That(rig.Cut.FindAll(".toast-item").Select(t => t.TextContent.Trim())).IsEquivalentTo(["Save failed"]);
    }

    public static IEnumerable<Func<(Exception? Fault, string Left)>> Undos() =>
    [
        () => (null, ""),
        () => (new InvalidOperationException("server gone"), "Undo failed"),
        // The page has gone: nobody is there to tell.
        () => (new JSDisconnectedException("gone"), ""),
    ];

    [Test]
    [MethodDataSource(nameof(Undos))]
    public async Task A_Toasts_Button_Runs_Once_And_Says_When_It_Failed(Exception? fault, string left)
    {
        var cards = new ToastService(TestClock.New());
        await using var rig = await MakeAsync(withMap: false, cards: cards);
        int runs = 0;
        await rig.Cut.InvokeAsync(() => cards.ShowAction("Route deleted", "Undo", () =>
        {
            runs++;
            return fault is null ? Task.CompletedTask : Task.FromException(fault);
        }));

        await ClickAsync(rig, ".toast-action");

        await Assert.That(runs).IsEqualTo(1);
        await Assert.That(string.Join('|', rig.Cut.FindAll(".toast-message").Select(t => t.TextContent))).IsEqualTo(left);
        await Assert.That(rig.Ctx.Renderer.UnhandledException.IsCompleted).IsFalse();
    }

    // --- The scripts -----------------------------------------------------------------------

    [Test]
    [Arguments(Viewport, "Screen layout defaults")]
    [Arguments("./js/platform/themeApply.js", "Theme")]
    [Arguments(Fullscreen, "Fullscreen")]
    [Arguments("./js/platform/wakeLock.js", "Keep screen awake")]
    public async Task A_Script_That_Does_Not_Load_Costs_Its_Own_Feature_Only(string script, string feature)
    {
        var held = new HeldImport(script);
        held.Arrive.SetException(new JSException("Importing a module script failed."));
        await using var rig = await MakeAsync(withMap: false, keepAwake: true, runtime: held.Around);

        var warning = rig.Log.Entries.Single();
        await Assert.That((warning.Level, warning.Message)).IsEqualTo((LogLevel.Warning, $"[layout] {feature} unavailable: JS wiring failed"));
        string[] calls = ["prefersCollapsedRail", "setTheme", "attachDeadman", "subscribe", "setWakeLock", "watchForUpdate"];
        string lost = script switch
        {
            Viewport => "prefersCollapsedRail",
            Fullscreen => "subscribe",
            "./js/platform/themeApply.js" => "setTheme",
            _ => "setWakeLock",
        };
        await Assert.That(calls.Where(c => rig.Ctx.JSInterop.Invocations[c].Count == 0)).IsEquivalentTo([lost]);
    }

    [Test]
    public async Task A_Page_That_Goes_While_It_Starts_Wires_Nothing_More_And_Says_Nothing()
    {
        var held = new HeldImport(Viewport);
        held.Arrive.SetException(new JSDisconnectedException("gone"));
        await using var rig = await MakeAsync(withMap: false, runtime: held.Around);

        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await rig.Cut.InvokeAsync(() => { });

        await Assert.That(rig.Theme.Invocations).IsEmpty();
        await Assert.That(rig.Log.Entries).IsEmpty();
        await Assert.That(rig.Toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task A_Touch_Anywhere_Tells_The_Deadman_That_The_Helm_Is_There()
    {
        await using var rig = await MakeAsync(withMap: false);
        rig.Time.Advance(TimeSpan.FromMinutes(20));

        rig.Cut.Instance.OnDeadmanTouch();

        await Assert.That(rig.Ctx.Services.GetRequiredService<DeadmanTracker>().SinceLastInteraction)
            .IsEqualTo(TimeSpan.Zero);
    }

    public static IEnumerable<Func<(Exception Fault, bool Logged)>> WakeLockFaults() =>
    [
        () => (new JSDisconnectedException("gone"), false),
        () => (new ObjectDisposedException("module"), false),
        () => (new InvalidOperationException("broken"), true),
    ];

    [Test]
    [MethodDataSource(nameof(WakeLockFaults))]
    public async Task A_Setting_That_Changes_As_The_Page_Goes_Is_No_Fault_But_Any_Other_Is_Logged(Exception fault, bool logged)
    {
        await using var rig = await MakeAsync(withMap: false,
            wakeLockSetup: module => module.SetupVoid("setWakeLock", _ => true).SetException(fault));

        rig.Settings.KeepScreenAwake = true;
        await rig.Cut.InvokeAsync(rig.Settings.InvokeOnSettingsChanged);

        await Assert.That(rig.Log.Entries.Select(e => (e.Level, e.Exception)))
            .IsEquivalentTo(logged ? [(LogLevel.Error, (Exception?)fault)] : Array.Empty<(LogLevel, Exception?)>());
        await Assert.That(rig.Ctx.Renderer.UnhandledException.IsCompleted).IsFalse();
    }

    [Test]
    public async Task A_Layout_That_Leaves_Lets_Go_Of_The_Page()
    {
        await using var rig = await MakeAsync(withMap: false, keepAwake: true);

        await rig.Cut.InvokeAsync(async () => await rig.Cut.Instance.DisposeAsync());

        string[] ends = ["unsubscribe", "detachDeadman", "unobserveSystemScheme"];
        await Assert.That(ends.Select(e => rig.Ctx.JSInterop.Invocations[e].Count)).IsEquivalentTo([1, 1, 1]);
        await Assert.That(rig.WakeLock.Invocations["setWakeLock"].Select(c => c.Arguments[0])).IsEquivalentTo(new object?[] { true, false }, CollectionOrdering.Matching);
        int renders = rig.Cut.RenderCount;
        await ConnectAsync(rig);
        await rig.Cut.InvokeAsync(rig.Settings.InvokeOnSettingsChanged);
        await rig.Cut.InvokeAsync(() => rig.Toasts.Info("Saved"));
        await rig.Cut.InvokeAsync(() => rig.Notifications.Apply("notifications.electrical.bilge", "warn", "Highwater"));
        await rig.Cut.InvokeAsync(() => rig.Ctx.Services.GetRequiredService<MapChromeState>().Set(true, true));
        await rig.Cut.InvokeAsync(rig.Ctx.Services.GetRequiredService<UpdateChecker>().CheckAsync);
        await rig.Cut.InvokeAsync(() => Navigation(rig).NavigateTo("settings"));
        await Assert.That(rig.Cut.RenderCount).IsEqualTo(renders);
        await rig.Cut.InvokeAsync(() =>
        {
            rig.Signalk.MarkConnectionClosed();
            rig.Signalk.RaiseConnectionChanged();
        });
        // Nor does it speak of a server it no longer waits for.
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await Assert.That(rig.Toasts.Warnings).IsEmpty();
    }
}
