using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.State;
using OnaPlotter.Tests.Services.Routes;

namespace OnaPlotter.Tests.Components;

/// <summary>A page with a real alarm manager, whose alarms the test names.</summary>
internal sealed class AlarmFixture : BunitContext
{
    private readonly NamedAlarms _rule = new();

    public FakeTimeProvider Time { get; } = new(TestClock.FixedUtcNow);
    public AlarmManager Alarms { get; }

    public AlarmFixture()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Alarms = AlarmManagerFactory.Create([_rule], Time);
        var signalk = new FakeSignalkClient();
        Services.AddSingleton<TimeProvider>(Time);
        Services.AddSingleton<IAlarmManager>(Alarms);
        Services.AddSingleton(new ChartHold());
        Services.AddSingleton(new NextWaypointOffers(signalk, new CourseQueue(new CourseServer().Course, signalk),
            new PassedWaypointBanners(signalk, Alarms, Time), new ServerNotificationStore(TestClock.New()), new FakeToastService(), Time));
    }

    /// <summary>These are the alarms that stand from now on.</summary>
    public void Raise(params AlarmInfo[] alarms)
    {
        _rule.Standing = alarms;
        Time.Advance(TimeSpan.FromMilliseconds(AlarmManager.EvaluationIntervalMs));
        Alarms.Evaluate(new NavigationData(TestClock.New()), []);
    }

    /// <summary>An alarm of a boat, or of the boat itself without a
    /// <paramref name="target"/>.</summary>
    public static AlarmInfo Alarm(AlarmSeverity severity, string? target = "urn:a", bool lifeSafety = false) =>
        new(AlarmRuleId.Cpa, "CPA", "Aurora 0.1 NM", severity, target, "Aurora", Snoozeable: !lifeSafety);

    private sealed class NamedAlarms : IAlarmRule
    {
        public IReadOnlyList<AlarmInfo> Standing { get; set; } = [];
        public AlarmRuleId Id => AlarmRuleId.Cpa;
        public int Priority => 0;
        public bool AutoClear => true;
        public IEnumerable<AlarmInfo> CheckMany(AlarmEvaluationContext ctx) => Standing;
    }
}
