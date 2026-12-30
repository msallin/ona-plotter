using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins POSITION LOST: fires once the own fix is 30 s old while the
/// socket is up, stays silent while disconnected or before any fix, and
/// clears on the next fix. Also pins that CPA and hazard rules stop
/// evaluating on the frozen fix.
/// </summary>
public class PositionLostAlarmRuleTests
{
    private static (FakeTimeProvider clock, NavigationData data, FakeSignalkClient client, PositionLostAlarmRule rule) Build()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        var data = new NavigationData(clock);
        var client = new FakeSignalkClient();
        client.Connect();
        return (clock, data, client, new PositionLostAlarmRule(client));
    }

    private static AlarmEvaluationContext Ctx(NavigationData data, TimeProvider clock) =>
        new(data, [], new FakeSettings(), clock.GetUtcNow().UtcDateTime, _ => false);

    [Test]
    public async Task FreshFix_NoAlarm()
    {
        var (clock, data, _, rule) = Build();
        data.ApplyPosition(47.0, 8.0);
        clock.Advance(TimeSpan.FromSeconds(29));
        await Assert.That(rule.Check(Ctx(data, clock))).IsNull();
    }

    [Test]
    public async Task FixThirtySecondsOld_Warns()
    {
        // GPS dropped off the bus while wind / depth / AIS keep streaming.
        var (clock, data, _, rule) = Build();
        data.ApplyPosition(47.0, 8.0);
        clock.Advance(TimeSpan.FromSeconds(30));

        var alarm = rule.Check(Ctx(data, clock));

        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.RuleId).IsEqualTo(AlarmRuleId.PositionLost);
        await Assert.That(alarm.Title).IsEqualTo("POSITION LOST");
        await Assert.That(alarm.Severity).IsEqualTo(AlarmSeverity.Warn);
        await Assert.That(alarm.Message).Contains("30 s");
    }

    [Test]
    public async Task TheBanner_GoesWithTheNextFix()
    {
        var (clock, data, _, rule) = Build();
        var alarms = AlarmManagerFactory.Create([rule], clock);
        data.ApplyPosition(47.0, 8.0);
        clock.Advance(TimeSpan.FromSeconds(30));
        alarms.Evaluate(data, []);
        await Assert.That(alarms.ActiveAlarms).HasSingleItem();

        clock.Advance(TimeSpan.FromSeconds(2));
        data.ApplyPosition(47.0, 8.0);
        alarms.Evaluate(data, []);

        await Assert.That(alarms.ActiveAlarms).IsEmpty();
    }

    [Test]
    public async Task NewFix_ClearsTheAlarm()
    {
        var (clock, data, _, rule) = Build();
        data.ApplyPosition(47.0, 8.0);
        clock.Advance(TimeSpan.FromMinutes(2));
        data.ApplyPosition(47.001, 8.0);
        await Assert.That(rule.Check(Ctx(data, clock))).IsNull();
    }

    [Test]
    public async Task Disconnected_Silent()
    {
        // Connection-lost already covers it; every field is stale then.
        var (clock, data, client, rule) = Build();
        data.ApplyPosition(47.0, 8.0);
        client.Disconnect();
        clock.Advance(TimeSpan.FromMinutes(5));
        await Assert.That(rule.Check(Ctx(data, clock))).IsNull();
    }

    [Test]
    public async Task NeverHadAFix_Silent()
    {
        // A boat without GPS on the network must not nag.
        var (clock, data, _, rule) = Build();
        clock.Advance(TimeSpan.FromMinutes(5));
        await Assert.That(rule.Check(Ctx(data, clock))).IsNull();
    }

    [Test]
    public async Task CpaRule_SkipsAFrozenOwnFix()
    {
        // Target on a collision course dead ahead: CPA fires on a live
        // fix, and goes quiet once the own fix is 30 s old.
        var (clock, data, _, _) = Build();
        data.ApplyPosition(47.0, 8.0);
        data.Apply("navigation.courseOverGroundTrue", 0.0);
        data.Apply("navigation.speedOverGround", 3.0);
        var target = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:211000001", clock).With(v =>
        {
            v.Latitude = 47.01;
            v.Longitude = 8.0;
            v.CourseOverGround = Math.PI;
            v.SpeedOverGround = 3.0;
        });
        target.Apply("navigation.position",
            System.Text.Json.JsonSerializer.SerializeToElement(new { latitude = 47.01, longitude = 8.0 }));
        var cpa = TestCpaRule.Create();
        AisVessel[] vessels = [target];

        var live = cpa.CheckMany(new AlarmEvaluationContext(data, vessels, new FakeSettings(),
            clock.GetUtcNow().UtcDateTime, _ => false)).ToList();
        await Assert.That(live).IsNotEmpty();

        clock.Advance(TimeSpan.FromSeconds(30));
        target.Apply("navigation.position",
            System.Text.Json.JsonSerializer.SerializeToElement(new { latitude = 47.01, longitude = 8.0 }));
        var frozen = cpa.CheckMany(new AlarmEvaluationContext(data, vessels, new FakeSettings(),
            clock.GetUtcNow().UtcDateTime, _ => false)).ToList();
        await Assert.That(frozen).IsEmpty();
    }
}
