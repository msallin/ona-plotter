using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Settings;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Tests.Components;

/// <summary>The line follows live data while the page is open.</summary>
public class AlarmReadinessNoteTests
{
    [Test]
    public async Task FollowsTheData_FromBlockedToMeasured()
    {
        using var ctx = new BunitContext();
        var (client, _) = AddServices(ctx);
        var cut = ctx.Render<AlarmReadinessNote>(p => p.Add(n => n.Rule, AlarmRuleId.Shallow));
        await Assert.That(cut.Find(".alarm-readiness-blocked").TextContent).Contains("no depth data");

        client.Data.Apply("environment.depth.belowKeel", 3.4);
        client.RaiseDataChanged();
        await Assert.That(cut.FindAll(".alarm-readiness-blocked").Count).IsEqualTo(0);
        await Assert.That(cut.Find(".alarm-readiness").TextContent).Contains("below the keel: now 3.4 m");
    }

    [Test]
    public async Task ShowsThatADismissedShallowStaysQuiet()
    {
        using var ctx = new BunitContext();
        var (client, rule) = AddServices(ctx);
        client.Data.Apply("environment.depth.belowKeel", 1.2);
        rule.OnDismissed(new AlarmInfo(rule.Id, rule.Title, "", AlarmSeverity.Danger), TestClock.FixedUtcNow);

        var cut = ctx.Render<AlarmReadinessNote>(p => p.Add(n => n.Rule, AlarmRuleId.Shallow));
        await Assert.That(cut.Find(".alarm-readiness-blocked").TextContent).StartsWith("Dismissed:");
    }

    private static (FakeSignalkClient Client, ShallowAlarmRule Rule) AddServices(BunitContext ctx)
    {
        var clock = new FakeTimeProvider(TestClock.FixedUtcNow);
        var settings = new FakeSettings { DepthAlarmThreshold = 2 };
        var client = new FakeSignalkClient();
        var rule = new ShallowAlarmRule();
        ctx.Services.AddSingleton<IAppSettings>(settings);
        ctx.Services.AddSingleton<ISignalkClient>(client);
        ctx.Services.AddSingleton<WeatherForecastStore>();
        ctx.Services.AddSingleton<IAlarmManager>(AlarmManagerFactory.Create([rule], clock, settings));
        ctx.Services.AddSingleton<TimeProvider>(clock);
        return (client, rule);
    }
}
