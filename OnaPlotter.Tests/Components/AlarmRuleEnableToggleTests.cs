using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Settings;
using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for the per-rule alarm switch: it writes the rule's
/// persisted key and, for the CPA card, the server plugin's key too, so
/// one switch arms or hides both CPA sources.
/// </summary>
public class AlarmRuleEnableToggleTests
{
    [Test]
    public async Task CpaSwitch_WritesBothKeys()
    {
        using var ctx = new BunitContext();
        var settings = new FakeSettings();
        ctx.Services.AddSingleton<IAppSettings>(settings);
        var cut = ctx.Render<AlarmRuleEnableToggle>(p => p
            .Add(x => x.Rule, AlarmRuleId.Cpa)
            .Add(x => x.AlsoControls, AlarmRuleId.CollisionAlerts));

        cut.Find("input").Change(false);
        await Assert.That(settings.DisabledAlarmRules).IsEquivalentTo(new HashSet<string> { "CPA", "CPA SERVER" });

        cut.Find("input").Change(true);
        await Assert.That(settings.DisabledAlarmRules).IsEmpty();
    }

    [Test]
    public async Task Switch_FollowsTheSetting_UntilItIsGone()
    {
        using var ctx = new BunitContext();
        var settings = new FakeSettings();
        ctx.Services.AddSingleton<IAppSettings>(settings);
        var cut = ctx.Render<AlarmRuleEnableToggle>(p => p.Add(x => x.Rule, AlarmRuleId.Shallow));

        await cut.InvokeAsync(() => settings.SetAlarmRuleDisabledAsync("SHALLOW", disabled: true));
        await Assert.That(cut.Find("input").HasAttribute("checked")).IsFalse();

        await ctx.DisposeComponentsAsync();
        await Assert.That(settings.HasSettingsSubscribers).IsFalse();
    }

    [Test]
    public async Task PlainSwitch_WritesItsOwnKeyOnly()
    {
        using var ctx = new BunitContext();
        var settings = new FakeSettings();
        ctx.Services.AddSingleton<IAppSettings>(settings);
        var cut = ctx.Render<AlarmRuleEnableToggle>(p => p.Add(x => x.Rule, AlarmRuleId.Shallow));

        cut.Find("input").Change(false);

        await Assert.That(settings.DisabledAlarmRules).IsEquivalentTo(new HashSet<string> { "SHALLOW" });
        await Assert.That(cut.Find("label").TextContent.Trim()).IsEqualTo("SHALLOW");
    }
}
