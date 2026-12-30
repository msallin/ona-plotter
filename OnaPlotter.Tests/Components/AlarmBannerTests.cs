using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Components.Layout;
using OnaPlotter.Models;

namespace OnaPlotter.Tests.Components;

/// <summary>The banner's region, its count of the alarms without one, and its
/// height for the toasts. What an alarm says and offers is in
/// <see cref="AlarmActionsTests"/> and <see cref="MainLayoutMapTopbarTests"/>.</summary>
public class AlarmBannerTests
{
    private const string Module = "./js/alarmBannerLayout.js";

    private static readonly AlarmInfo Danger = AlarmFixture.Alarm(AlarmSeverity.Danger);
    private static readonly AlarmInfo Warning = AlarmFixture.Alarm(AlarmSeverity.Warn, "urn:b") with { Audible = false };

    private static IRenderedComponent<AlarmBanner> Render(AlarmFixture page, params AlarmInfo[] active) =>
        page.Render<AlarmBanner>(p => p.Add(b => b.Active, active));

    [Test]
    public async Task The_Region_Is_There_Before_Its_First_Alarm_And_Stays()
    {
        await using var page = new AlarmFixture();
        var cut = Render(page);
        var region = cut.Find("[role=alert][aria-live=assertive][aria-atomic=true]");
        await Assert.That(region.ChildElementCount).IsEqualTo(0);

        cut.Render(p => p.Add(b => b.Active, [Danger, Warning]));

        await Assert.That(region.QuerySelectorAll(".alarm-banner").Select(b => b.ClassName!))
            .IsEquivalentTo(["alarm-banner alarm-banner-danger", "alarm-banner alarm-banner-warn"]);
        await Assert.That(region.QuerySelectorAll(".alarm-muted")).Count().IsEqualTo(1);
    }

    [Test]
    [Arguments(1, 0, "")]
    [Arguments(2, 0, "+1 more (tap to open)")]
    [Arguments(2, 3, "+3 more (tap to open)|+4 more (tap to open)")]
    public async Task It_Counts_The_Alarms_Without_A_Banner(int shown, int hidden, string counts)
    {
        // The wide layout shows the first count, a phone the last.
        await using var page = new AlarmFixture();
        var cut = page.Render<AlarmBanner>(p => p
            .Add(b => b.Active, new[] { Danger, Warning }[..shown])
            .Add(b => b.HiddenCount, hidden));

        await Assert.That(string.Join('|', cut.FindAll(".alarm-overflow").Select(b => b.TextContent.Trim()))).IsEqualTo(counts);
    }

    [Test]
    [Arguments(".alarm-overflow-wide")]
    [Arguments(".alarm-overflow-compact")]
    public async Task A_Tap_On_A_Count_Asks_For_All(string count)
    {
        await using var page = new AlarmFixture();
        int asked = 0;
        var cut = page.Render<AlarmBanner>(p => p
            .Add(b => b.Active, [Danger]).Add(b => b.HiddenCount, 1).Add(b => b.OnShowAll, () => asked++));

        await cut.Find(count).ClickAsync(new());

        await Assert.That(asked).IsEqualTo(1);
        await Assert.That(cut.Find(count).GetAttribute("title")).IsEqualTo("Open notifications to see all 2 active");
    }

    [Test]
    public async Task A_Long_Press_Opens_No_Browser_Menu_And_Leaves_The_Alarm()
    {
        await using var page = new AlarmFixture();
        page.Raise(Danger);
        var cut = Render(page, Danger);

        await cut.Find(".alarm-banner").ContextMenuAsync(new());

        await Assert.That(page.Alarms.ActiveAlarms).Count().IsEqualTo(1);
    }

    [Test]
    public async Task Its_Height_Is_Watched_While_It_Is_There()
    {
        await using var page = new AlarmFixture();
        var module = page.JSInterop.SetupModule(Module);
        module.Mode = JSRuntimeMode.Loose;
        var cut = Render(page);
        cut.Render(p => p.Add(b => b.Active, [Danger]));
        await Assert.That(module.Invocations.Select(c => c.Identifier)).IsEquivalentTo(["observeAlarmBanner"]);

        await page.DisposeComponentsAsync();

        await Assert.That(module.Invocations.Select(c => c.Identifier)).IsEquivalentTo(["observeAlarmBanner", "detachAlarmBanner"]);
    }

    [Test]
    public async Task Leaving_While_The_Script_Loads_Is_No_Fault()
    {
        await using var page = new AlarmFixture();
        var log = new RecordingLogger<AlarmBanner>();
        page.Services.AddSingleton<ILogger<AlarmBanner>>(log);
        var held = new HeldImport(Module);
        page.Services.AddSingleton(held.Around(page.JSInterop.JSRuntime));
        var cut = Render(page);

        await page.DisposeComponentsAsync();
        await cut.InvokeAsync(held.Arrive.SetResult);

        await Assert.That(log.Entries).IsEmpty();
        await Assert.That(page.Renderer.UnhandledException.IsCompleted).IsFalse();
    }

    [Test]
    public async Task Without_The_Script_The_Alarms_Are_Shown_All_The_Same()
    {
        await using var page = new AlarmFixture();
        var log = new RecordingLogger<AlarmBanner>();
        page.Services.AddSingleton<ILogger<AlarmBanner>>(log);
        page.JSInterop.SetupModule(Module).SetupVoid("observeAlarmBanner", _ => true)
            .SetException(new JSException("no ResizeObserver"));

        var cut = Render(page, Danger);

        await Assert.That(cut.FindAll(".alarm-banner")).Count().IsEqualTo(1);
        await Assert.That(log.Entries.Single().Level).IsEqualTo(LogLevel.Warning);
    }

    [Test]
    public async Task A_Page_That_Goes_As_It_Opens_Is_No_Fault()
    {
        await using var page = new AlarmFixture();
        var log = new RecordingLogger<AlarmBanner>();
        page.Services.AddSingleton<ILogger<AlarmBanner>>(log);
        page.JSInterop.SetupModule(Module).SetupVoid("observeAlarmBanner", _ => true).SetException(new JSDisconnectedException("gone"));

        Render(page, Danger);

        await Assert.That(log.Entries).IsEmpty();
        await Assert.That(page.Renderer.UnhandledException.IsCompleted).IsFalse();
    }
}
