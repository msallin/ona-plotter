using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Components.Layout;
using OnaPlotter.Models;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests.Components;

/// <summary>The dialog and its two lists. What each alarm offers is in
/// <see cref="AlarmActionsTests"/>, the grouping in
/// <see cref="AlarmLogGroupsTests"/>.</summary>
public class AlarmLogTests
{
    private const string Viewport = "./js/platform/viewport.js";

    /// <summary>As the layout hands it over.</summary>
    private static JsModule ViewportOf(BunitContext page) => new(page.Services.GetRequiredService<IJSRuntime>(), Viewport);

    private static readonly AlarmInfo Danger = AlarmFixture.Alarm(AlarmSeverity.Danger);

    private static DismissedAlarm Past(DismissReason reason) =>
        new(AlarmFixture.Alarm(AlarmSeverity.Warn), TestClock.FixedUtcNow, reason);

    [Test]
    [Arguments(false, false, "No active or recent notifications.")]
    [Arguments(true, false, "Active, No recent notifications.")]
    [Arguments(false, true, "")]
    [Arguments(true, true, "Active, Recent")]
    public async Task It_Says_What_Is_On_And_What_Was(bool active, bool past, string headings)
    {
        await using var page = new AlarmFixture();
        var cut = page.Render<AlarmLog>(p => p.Add(l => l.Viewport, ViewportOf(page))
            .Add(l => l.Active, active ? [Danger] : [])
            .Add(l => l.History, past ? [Past(DismissReason.AutoCleared)] : []));

        await Assert.That(string.Join(", ", cut.FindAll(".alarm-log-section-title, .alarm-log-empty").Select(e => e.TextContent)))
            .IsEqualTo(headings);
        await Assert.That(cut.FindAll(".alarm-log-active .alarm-log-item")).Count().IsEqualTo(active ? 1 : 0);
        await Assert.That(cut.FindAll(".alarm-log-recent .alarm-log-item")).Count().IsEqualTo(past ? 1 : 0);
    }

    [Test]
    [Arguments(DismissReason.UserDismissed, "dismissed")]
    [Arguments(DismissReason.UserSnoozed, "snoozed")]
    [Arguments(DismissReason.AutoCleared, "cleared")]
    public async Task A_Past_Alarm_Says_How_It_Ended(DismissReason reason, string text)
    {
        await using var page = new AlarmFixture();

        var cut = page.Render<AlarmLog>(p => p.Add(l => l.Viewport, ViewportOf(page)).Add(l => l.Active, []).Add(l => l.History, [Past(reason)]));

        await Assert.That(cut.Find(".alarm-log-reason").TextContent).IsEqualTo(text);
        // app.css colours the row by it.
        await Assert.That(cut.Find(".alarm-log-item").ClassList).Contains($"alarm-log-{reason.ToString().ToLowerInvariant()}");
    }

    [Test]
    public async Task A_Muted_Alarm_Says_So_And_A_Warning_Looks_Like_One()
    {
        await using var page = new AlarmFixture();

        var cut = page.Render<AlarmLog>(p => p.Add(l => l.Viewport, ViewportOf(page))
            .Add(l => l.Active, [Danger, AlarmFixture.Alarm(AlarmSeverity.Warn, "urn:b") with { Audible = false }])
            .Add(l => l.History, []));

        await Assert.That(cut.FindAll(".alarm-log-active-danger .alarm-muted")).IsEmpty();
        await Assert.That(cut.FindAll(".alarm-log-active-warn .alarm-muted")).Count().IsEqualTo(1);
    }

    [Test]
    [Arguments("Escape", 1)]
    [Arguments("Tab", 0)]
    [Arguments(".alarm-log-close", 1)]
    [Arguments(".alarm-log-backdrop", 1)]
    public async Task Escape_And_A_Tap_On_The_Cross_Or_Beside_The_Panel_Close_It(string by, int closed)
    {
        await using var page = new AlarmFixture();
        int closings = 0;
        var cut = page.Render<AlarmLog>(p => p.Add(l => l.Viewport, ViewportOf(page))
            .Add(l => l.Active, []).Add(l => l.History, []).Add(l => l.OnClose, () => closings++));

        if (by.StartsWith('.')) await cut.Find(by).ClickAsync(new());
        else await cut.Find("[role=dialog]").KeyDownAsync(new KeyboardEventArgs { Key = by });

        await Assert.That(closings).IsEqualTo(closed);
    }

    [Test]
    public async Task The_Focus_Goes_Into_The_Dialog_Once_And_Stays_There()
    {
        await using var page = new AlarmFixture();
        var viewport = page.JSInterop.SetupModule(Viewport);
        viewport.Mode = JSRuntimeMode.Loose;
        var cut = page.Render<AlarmLog>(p => p.Add(l => l.Viewport, ViewportOf(page)).Add(l => l.Active, []).Add(l => l.History, []));

        // An alarm that comes leaves the focus where the helm put it.
        cut.Render(p => p.Add(l => l.Active, [Danger]));

        await Assert.That(page.JSInterop.Invocations["Blazor._internal.domWrapper.focus"].Count).IsEqualTo(1);
        await Assert.That(viewport.Invocations["attachFocusTrap"].Count).IsEqualTo(1);
    }

    [Test]
    public async Task The_Focus_Is_Held_From_The_Moment_The_Dialog_Has_It()
    {
        await using var page = new AlarmFixture();
        var viewport = page.JSInterop.SetupModule(Viewport);
        viewport.Mode = JSRuntimeMode.Loose;
        var focus = page.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true);

        // The call is still out.
        page.Render<AlarmLog>(p => p.Add(l => l.Viewport, ViewportOf(page)).Add(l => l.Active, []).Add(l => l.History, []));

        await Assert.That(focus.Invocations.Count).IsEqualTo(1);
        await Assert.That(viewport.Invocations["attachFocusTrap"].Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Closing_It_While_The_Script_Loads_Is_No_Fault(bool appLeaves)
    {
        await using var page = new AlarmFixture();
        var log = new RecordingLogger<AlarmLog>();
        page.Services.AddSingleton<ILogger<AlarmLog>>(log);
        var held = new HeldImport(Viewport);
        page.Services.AddSingleton(held.Around(page.JSInterop.JSRuntime));
        var viewport = ViewportOf(page);
        var cut = page.Render<AlarmLog>(p => p.Add(l => l.Viewport, viewport).Add(l => l.Active, []).Add(l => l.History, []));

        await page.DisposeComponentsAsync();
        if (appLeaves) await viewport.DisposeAsync();
        await cut.InvokeAsync(held.Arrive.SetResult);

        await Assert.That(log.Entries).IsEmpty();
        await Assert.That(page.Renderer.UnhandledException.IsCompleted).IsFalse();
    }

    [Test]
    public async Task Without_The_Script_The_Log_Opens_All_The_Same()
    {
        await using var page = new AlarmFixture();
        var log = new RecordingLogger<AlarmLog>();
        page.Services.AddSingleton<ILogger<AlarmLog>>(log);
        page.JSInterop.SetupModule(Viewport).SetupVoid("attachFocusTrap", _ => true).SetException(new JSException("offline"));

        var cut = page.Render<AlarmLog>(p => p.Add(l => l.Viewport, ViewportOf(page)).Add(l => l.Active, [Danger]).Add(l => l.History, []));

        await Assert.That(cut.FindAll(".alarm-log-active-item")).Count().IsEqualTo(1);
        await Assert.That(log.Entries.Single().Level).IsEqualTo(LogLevel.Warning);
    }

    [Test]
    public async Task A_Page_That_Goes_As_It_Opens_Is_No_Fault()
    {
        await using var page = new AlarmFixture();
        var log = new RecordingLogger<AlarmLog>();
        page.Services.AddSingleton<ILogger<AlarmLog>>(log);
        page.JSInterop.SetupModule(Viewport).SetupVoid("attachFocusTrap", _ => true).SetException(new JSDisconnectedException("gone"));

        page.Render<AlarmLog>(p => p.Add(l => l.Viewport, ViewportOf(page)).Add(l => l.Active, [Danger]).Add(l => l.History, []));

        await Assert.That(log.Entries).IsEmpty();
        await Assert.That(page.Renderer.UnhandledException.IsCompleted).IsFalse();
    }
}
