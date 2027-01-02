using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Map;
using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for the map's Collision Alerts quiet chip: it shows only
/// while the plugin is quiet, names the reason, says truthfully what this
/// plotter's CPA alarm does meanwhile, and offers Resume (after a
/// confirm) only for a paused plugin.
/// </summary>
public class CollisionAlertsQuietChipTests
{
    private static (IRenderedComponent<CollisionAlertsQuietChip> cut, FakeConfirmationService confirm, Func<int> resumes)
        Render(BunitContext ctx, CollisionAlertsQuiet quiet, bool harbor = false, bool cpaOff = false,
            bool confirm = true)
    {
        var confirmations = new FakeConfirmationService { AutoConfirm = confirm };
        ctx.Services.AddSingleton<IConfirmationService>(confirmations);
        int resumes = 0;
        var cut = ctx.Render<CollisionAlertsQuietChip>(p => p
            .Add(x => x.Quiet, quiet)
            .Add(x => x.HarborMode, harbor)
            .Add(x => x.LocalCpaOff, cpaOff)
            .Add(x => x.OnResume, EventCallback.Factory.Create(new object(), () => resumes++)));
        return (cut, confirmations, () => resumes);
    }

    [Test]
    public async Task NotQuiet_RendersNothing()
    {
        using var ctx = new BunitContext();
        var (cut, _, _) = Render(ctx, CollisionAlertsQuiet.None);
        await Assert.That(cut.Markup.Trim()).IsEmpty();
    }

    [Test]
    [Arguments(CollisionAlertsQuiet.Paused, "Server collision alarms off: paused")]
    [Arguments(CollisionAlertsQuiet.Region, "Server collision alarms off: inside a silent region")]
    [Arguments(CollisionAlertsQuiet.Moored, "Server collision alarms off: moored")]
    [Arguments(CollisionAlertsQuiet.Anchored, "Server collision alarms off: at anchor")]
    [Arguments(CollisionAlertsQuiet.Other, "Server collision alarms off")]
    public async Task Headline_NamesTheReason(CollisionAlertsQuiet quiet, string expected)
    {
        using var ctx = new BunitContext();
        var (cut, _, _) = Render(ctx, quiet);
        await Assert.That(cut.Find(".collision-quiet-headline").TextContent).IsEqualTo(expected);
        await Assert.That(cut.Find(".harbor-chip-detail").TextContent).IsEqualTo("this plotter's CPA alarm is active");
    }

    [Test]
    [Arguments(false, false, "this plotter's CPA alarm is active")]
    [Arguments(true, false, "this plotter's CPA alarm is muted (Harbour mode)")]
    [Arguments(false, true, "this plotter's CPA alarm is switched off")]
    [Arguments(true, true, "this plotter's CPA alarm is switched off")]
    public async Task LocalLine_SaysWhatThisPlotterDoes(bool harbor, bool cpaOff, string expected)
    {
        await Assert.That(CollisionAlertsQuietChip.LocalLine(harbor, cpaOff)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(CollisionAlertsQuiet.Paused, false, false, false)]
    [Arguments(CollisionAlertsQuiet.Paused, false, true, true)]
    [Arguments(CollisionAlertsQuiet.Region, true, false, false)]
    [Arguments(CollisionAlertsQuiet.Region, true, true, true)]
    public async Task CpaOffClass_MarksBothAlarmsOff(CollisionAlertsQuiet quiet, bool harbor, bool cpaOff, bool marked)
    {
        // With the server quiet and the local CPA alarm switched off no
        // alarm judges any boat; the class keeps that second line on a
        // compact map (app.css), for the button and the status variant.
        using var ctx = new BunitContext();
        var (cut, _, _) = Render(ctx, quiet, harbor: harbor, cpaOff: cpaOff);
        await Assert.That(cut.Find(".collision-quiet-chip").ClassList.Contains("collision-quiet-cpa-off")).IsEqualTo(marked);
    }

    [Test]
    public async Task Paused_TapConfirmed_Resumes()
    {
        using var ctx = new BunitContext();
        var (cut, confirm, resumes) = Render(ctx, CollisionAlertsQuiet.Paused);

        cut.Find("button.collision-quiet-chip").Click();

        await Assert.That(confirm.LastMessage).IsEqualTo(CollisionAlertsQuietChip.ResumePrompt);
        await Assert.That(resumes()).IsEqualTo(1);
    }

    [Test]
    public async Task Paused_TapDeclined_KeepsPaused()
    {
        using var ctx = new BunitContext();
        var (cut, _, resumes) = Render(ctx, CollisionAlertsQuiet.Paused, confirm: false);

        cut.Find("button.collision-quiet-chip").Click();

        await Assert.That(resumes()).IsEqualTo(0);
    }

    [Test]
    [Arguments(CollisionAlertsQuiet.Region)]
    [Arguments(CollisionAlertsQuiet.Moored)]
    [Arguments(CollisionAlertsQuiet.Anchored)]
    [Arguments(CollisionAlertsQuiet.Other)]
    public async Task OtherReasons_AreStatusOnly(CollisionAlertsQuiet quiet)
    {
        // The plugin's own settings: nothing to resume from here.
        using var ctx = new BunitContext();
        var (cut, _, _) = Render(ctx, quiet, harbor: true);
        await Assert.That(cut.FindAll("button").Count).IsEqualTo(0);
        await Assert.That(cut.Find(".collision-quiet-chip").GetAttribute("role")).IsEqualTo("status");
        await Assert.That(cut.Find(".harbor-chip-detail").TextContent)
            .IsEqualTo("this plotter's CPA alarm is muted (Harbour mode)");
    }

    [Test]
    [Arguments(CollisionAlertsQuiet.Paused, "button",
        "Server collision alarms off: paused (last reported); this plotter's CPA alarm is active. Tap to resume the server's alarms.")]
    [Arguments(CollisionAlertsQuiet.Region, "div",
        "Server collision alarms off: inside a silent region (last reported); this plotter's CPA alarm is active.")]
    public async Task StaleHeartbeat_SaysLastReported(CollisionAlertsQuiet quiet, string element, string title)
    {
        using var ctx = new BunitContext();
        ctx.Services.AddSingleton<IConfirmationService>(new FakeConfirmationService());
        var cut = ctx.Render<CollisionAlertsQuietChip>(p => p
            .Add(x => x.Quiet, quiet)
            .Add(x => x.Stale, true));

        await Assert.That(cut.Find(".collision-quiet-headline").TextContent).EndsWith("(last reported)");
        await Assert.That(cut.Find(element + ".collision-quiet-chip").GetAttribute("title")).IsEqualTo(title);
        await Assert.That(CollisionAlertsQuietChip.Headline(CollisionAlertsQuiet.None, stale: true)).IsNull();
    }

    [Test]
    public async Task Headline_EveryReasonHasText()
    {
        foreach (var q in Enum.GetValues<CollisionAlertsQuiet>())
        {
            if (q == CollisionAlertsQuiet.None) continue;
            await Assert.That(CollisionAlertsQuietChip.Headline(q)).StartsWith("Server collision alarms off");
        }
    }
}
