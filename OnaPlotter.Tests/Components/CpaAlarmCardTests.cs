using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Settings;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Weather;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for the Settings CPA card: the sailing-area radio writes a
/// preset, a number edit makes it Custom, the help text names the passing
/// distance, and the warning sound switch defaults off.
/// </summary>
public class CpaAlarmCardTests
{
    private static (IRenderedComponent<CpaAlarmCard> cut, FakeSettings settings) Render(BunitContext ctx,
        FakeSettings? settings = null)
    {
        settings ??= new FakeSettings();
        ctx.Services.AddSingleton<IAppSettings>(settings);
        ctx.Services.AddSingleton<IToastService>(new FakeToastService());
        ctx.Services.AddSingleton<ICollisionAlertSource>(new FakeCollisionAlertSource());
        ctx.Services.AddSingleton<ISignalkClient>(new FakeSignalkClient());
        ctx.Services.AddSingleton<WeatherForecastStore>();
        ctx.Services.AddSingleton<TimeProvider>(TestClock.New());
        ctx.Services.AddSingleton<IAlarmManager>(AlarmManagerFactory.Create([], TestClock.New(), settings));
        return (ctx.Render<CpaAlarmCard>(), settings);
    }

    [Test]
    public async Task Default_CoastalChecked_ReadOnlySummary()
    {
        using var ctx = new BunitContext();
        var (cut, _) = Render(ctx);
        await Assert.That(cut.Find("#cpa-area-coastal").HasAttribute("checked")).IsTrue();
        await Assert.That(cut.Find("#cpa-area-harbour").HasAttribute("checked")).IsFalse();
        await Assert.That(cut.FindAll(".input-group").Count).IsEqualTo(0)
            .Because("a preset is read as words; Custom makes it editable");
        await Assert.That(cut.Find(".cpa-summary .cpa-tier-alarm").TextContent.Trim())
            .IsEqualTo("Alarm within 0.25 nm ahead in 6 min");
        await Assert.That(cut.Find(".cpa-summary .cpa-tier-warn").TextContent.Trim())
            .IsEqualTo("Warning within 0.5 nm ahead in 12 min");
    }

    [Test]
    public async Task MetricUnits_ReadTheLimitsInKilometres_ShortOnesInMetres()
    {
        using var ctx = new BunitContext();
        ctx.ShowIn(UnitSystem.Metric);
        var (cut, settings) = Render(ctx);
        await Assert.That(cut.Find(".cpa-summary .cpa-tier-alarm").TextContent.Trim())
            .IsEqualTo("Alarm within 0.46 km ahead in 6 min");

        cut.Find("#cpa-area-harbour").Change(true);
        settings.InvokeOnSettingsChanged();

        await Assert.That(cut.Find(".cpa-summary .cpa-tier-alarm").TextContent.Trim())
            .IsEqualTo("Alarm within 50 m ahead in 2 min");
    }

    [Test]
    public async Task Custom_ShowsTheNumbersAsInputs()
    {
        using var ctx = new BunitContext();
        var (cut, settings) = Render(ctx);
        cut.Find("#cpa-area-custom").Change(true);
        settings.InvokeOnSettingsChanged();
        await Assert.That(cut.Find("#cpa-alarm-nm").GetAttribute("value")).IsEqualTo("0.25");
        await Assert.That(cut.Find("#cpa-alarm-min").GetAttribute("value")).IsEqualTo("6");
        await Assert.That(cut.Find("#cpa-warn-nm").GetAttribute("value")).IsEqualTo("0.5");
        await Assert.That(cut.Find("#cpa-warn-min").GetAttribute("value")).IsEqualTo("12");
    }

    [Test]
    public async Task Custom_SmallDistance_ShowsMetresBeside()
    {
        using var ctx = new BunitContext();
        var (cut, _) = Render(ctx, new FakeSettings
        {
            CpaSailingArea = CpaSailingArea.Custom, CpaAlarmNm = 0.03, CpaWarnNm = 0.3,
        });
        await Assert.That(cut.Find("#cpa-alarm-nm + .input-group-text").TextContent.Trim()).IsEqualTo("nm (56 m)");
        await Assert.That(cut.Find(".cpa-tier-warn").TextContent).DoesNotContain(" m)");
    }

    [Test]
    public async Task Labels_AreTheHelmsWords()
    {
        using var ctx = new BunitContext();
        var (cut, _) = Render(ctx);
        var labels = cut.FindAll(".segmented label").Select(l => l.TextContent.Trim()).ToArray();
        await Assert.That(string.Join("|", labels)).IsEqualTo("In harbour|Along the coast|Offshore|Custom");
        await Assert.That(cut.Find(".cpa-tier-alarm").TextContent).Contains("Alarm within");
        await Assert.That(cut.Find(".cpa-tier-warn").TextContent).Contains("Warning within");
    }

    [Test]
    public async Task PickingHarbour_WritesThePreset_HelpNamesItsPassingDistance()
    {
        using var ctx = new BunitContext();
        var (cut, settings) = Render(ctx);
        cut.Find("#cpa-area-harbour").Change(true);
        settings.InvokeOnSettingsChanged();

        await Assert.That(settings.CpaSailingArea).IsEqualTo(CpaSailingArea.Harbour);
        await Assert.That(cut.Find(".cpa-summary .cpa-tier-alarm").TextContent.Trim())
            .IsEqualTo("Alarm within 50 m ahead in 2 min")
            .Because("below 0.1 nm the card speaks metres");
        await Assert.That(cut.Find(".cpa-summary .cpa-tier-warn").TextContent.Trim())
            .IsEqualTo("Warning within 100 m ahead in 5 min");
        await Assert.That(cut.Find(".cpa-help").TextContent).Contains("pass within 15 m");
    }

    [Test]
    public async Task EditingANumber_InCustom_Writes()
    {
        using var ctx = new BunitContext();
        var (cut, settings) = Render(ctx, new FakeSettings { CpaSailingArea = CpaSailingArea.Custom });
        cut.Find("#cpa-warn-nm").Change("0.7");
        await Assert.That(settings.CpaSailingArea).IsEqualTo(CpaSailingArea.Custom);
        await Assert.That(settings.CpaWarnNm).IsEqualTo(0.7);
    }

    [Test]
    public async Task NonNumericInput_KeepsTheValue()
    {
        using var ctx = new BunitContext();
        var (cut, settings) = Render(ctx, new FakeSettings { CpaSailingArea = CpaSailingArea.Custom });
        cut.Find("#cpa-alarm-min").Change("abc");
        await Assert.That(settings.TcpaAlarmMin).IsEqualTo(6.0);
    }

    [Test]
    public async Task HelpText_CoastalPassingFiftyMetres()
    {
        using var ctx = new BunitContext();
        var (cut, _) = Render(ctx);
        var help = cut.Find(".cpa-help").TextContent;
        await Assert.That(help).Contains("boats crossing ahead of you inside these limits");
        await Assert.That(help).Contains("pass within 50 m");
        await Assert.That(help).Contains("harbour limits").And.Contains("while you are stopped or at anchor");
    }

    [Test]
    public async Task TheDetails_NameTheSpeedsAndTheDistanceTheRuleGoesBy()
    {
        using var ctx = new BunitContext();
        var (cut, _) = Render(ctx);
        await Assert.That(cut.Markup).Contains("both boats are under 3 kn")
            .And.Contains("A boat making 6 kn or more towards you")
            .And.Contains("pass within 50 m alarms");
    }

    [Test]
    public async Task WarningSound_DefaultOff_SwitchWrites()
    {
        using var ctx = new BunitContext();
        var (cut, settings) = Render(ctx);
        await Assert.That(cut.Find("#cpa-warn-audible").HasAttribute("checked")).IsFalse();
        await Assert.That(cut.Find(".cpa-warn-audible-note").TextContent)
            .Contains("without sound");

        cut.Find("#cpa-warn-audible").Change(true);
        settings.InvokeOnSettingsChanged();

        await Assert.That(settings.CpaWarnAudible).IsTrue();
        await Assert.That(cut.Find(".cpa-warn-audible-note").TextContent).Contains("beeps every 3 s");
    }

    [Test]
    public async Task KeepsTheRuleSwitchAndPluginSwitch()
    {
        using var ctx = new BunitContext();
        var (cut, _) = Render(ctx);
        await Assert.That(cut.FindAll("#server-collision-alerts-switch").Count).IsEqualTo(1);
        await Assert.That(cut.Markup).Contains("CPA");
    }
}
