using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

/// <summary>
/// Rule-level tests for <see cref="AnchorDragAlarmRule"/>. The anchor
/// drag condition is "currentRadius &gt; maxRadius" with a 2 m dead-band
/// on each side to prevent chatter on gust-driven swings.
/// </summary>
public class AnchorDragAlarmRuleTests
{
    private static NavigationData BuildNav(
        bool anchored, double? maxR = null, double? curR = null)
    {
        var nav = new NavigationData(TestClock.New());
        if (anchored) nav.ApplyAnchorPosition(47.4, 8.5);
        if (maxR is not null) nav.Apply("navigation.anchor.maxRadius", maxR);
        if (curR is not null) nav.Apply("navigation.anchor.currentRadius", curR);
        return nav;
    }

    private static AlarmEvaluationContext Ctx(NavigationData nav) =>
        new(nav, [], new FakeSettings(), TestClock.FixedUtcNow, _ => false);

    [Test]
    [Arguments(false, 30d, 40)] // not anchored
    [Arguments(true, 30d, 25)] // inside the circle
    [Arguments(true, 30d, 31)] // in the 2 m dead band: no gust chatter
    [Arguments(true, 30d, 32)] // on the edge of the band
    [Arguments(true, double.NaN, 50)] // no usable maximum
    [Arguments(true, double.NegativeInfinity, 50)]
    public async Task StaysSilent(bool anchored, double maxRadius, int currentRadius)
    {
        var rule = new AnchorDragAlarmRule();
        var nav = BuildNav(anchored: anchored, maxR: maxRadius, curR: currentRadius);
        await Assert.That(rule.Check(Ctx(nav))).IsNull();
    }

    [Test]
    public async Task Anchored_OverBandByMargin_Fires()
    {
        // 33 m > 30 + 2 = 32 m trip threshold.
        var rule = new AnchorDragAlarmRule();
        var nav = BuildNav(anchored: true, maxR: 30, curR: 33);
        var a = rule.Check(Ctx(nav));
        await Assert.That(a).IsNotNull();
        await Assert.That(a!.Title).IsEqualTo("ANCHOR DRAG");
        await Assert.That(a.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(a.Message).Contains("33");
        await Assert.That(a.Message).Contains("30");
    }

    [Test]
    public async Task Anchored_Alarmed_StaysAlarmed_UntilSafelyInside()
    {
        // Hysteresis clears only once current drops below max - band.
        var rule = new AnchorDragAlarmRule();
        // Trip
        var t1 = rule.Check(Ctx(BuildNav(true, 30, 35)));
        await Assert.That(t1).IsNotNull();
        // Gust-back to the lower edge of the band. Should stay alarmed.
        var t2 = rule.Check(Ctx(BuildNav(true, 30, 28)));
        await Assert.That(t2).IsNotNull();
        // Below the clear band (27 < 30 - 2). Alarm clears.
        var t3 = rule.Check(Ctx(BuildNav(true, 30, 27)));
        await Assert.That(t3).IsNull();
        // And stays clear in the band.
        await Assert.That(rule.Check(Ctx(BuildNav(true, 30, 31)))).IsNull();
    }

    [Test]
    public async Task MissingRadiusData_NoAlarm()
    {
        // Server-anchor active but radius fields haven't landed yet.
        var rule = new AnchorDragAlarmRule();
        var nav = BuildNav(anchored: true);  // no maxR / curR
        await Assert.That(rule.Check(Ctx(nav))).IsNull();
    }

    [Test]
    public async Task AnchorCleared_ResetsAlarmedLatch()
    {
        // After a trip, if the user raises anchor (AnchorActive becomes
        // false) the internal latch should clear so the next anchoring
        // starts fresh.
        var rule = new AnchorDragAlarmRule();
        rule.Check(Ctx(BuildNav(true, 30, 40)));    // trip
        rule.Check(Ctx(BuildNav(false)));            // raise anchor
        // Re-anchor, current in the dead band -> no alarm.
        await Assert.That(rule.Check(Ctx(BuildNav(true, 30, 31)))).IsNull();
    }

    [Test]
    public async Task RuleMetadata()
    {
        var rule = new AnchorDragAlarmRule();
        await Assert.That(rule.Priority).IsEqualTo(140);
        await Assert.That(rule.AutoClear).IsTrue();
    }

    // --- staleness gate: dying anchor sensor must not fire false positives ---

    [Test]
    public async Task StaleRadiusData_DoesNotFire()
    {
        // When neither the anchor-alarm plugin nor the GPS is heard
        // (server crash, network blip, GPS dead), the last currentRadius sticks on the
        // model forever. Raising a drag alarm off that frozen value
        // would be a false positive - the boat may not actually be
        // dragging. A radius silent for InstrumentFreshness.LostAfter
        // (30 s) raises nothing; the HUD card drops its Dist value.
        var nowProvider = new MutableNow { Value = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc) };
        var nav = new NavigationData(new DelegateTimeProvider(() => nowProvider.Value));
        nav.ApplyAnchorPosition(47.4, 8.5);
        nav.Apply("navigation.anchor.maxRadius", 30.0);
        // Apply a "dragging" current radius now, then advance the clock
        // past the lost threshold (>30s) without applying a fresh value.
        nav.Apply("navigation.anchor.currentRadius", 40.0);
        nowProvider.Value = nowProvider.Value.AddSeconds(45);
        nav.RefreshFreshness();

        var rule = new AnchorDragAlarmRule();
        var ctx = new AlarmEvaluationContext(nav, [], new FakeSettings(), nowProvider.Value, _ => false);
        await Assert.That(rule.Check(ctx)).IsNull();
    }

    [Test]
    public async Task StaleRadiusData_WhilePreviouslyAlarmed_PreservesLatch()
    {
        // The rule documents an explicit choice: when the data goes
        // stale mid-alarm, we don't clear the internal _alarmed latch.
        // That way, once a fresh delta lands again with cur > upper,
        // the existing alarm continues uninterrupted rather than
        // re-counting the hysteresis dead-band as if from scratch.
        // Pinning it so a refactor that "tidied up" the latch reset
        // doesn't silently change the post-recovery behaviour.
        var nowProvider = new MutableNow { Value = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc) };
        var nav = new NavigationData(new DelegateTimeProvider(() => nowProvider.Value));
        nav.ApplyAnchorPosition(47.4, 8.5);
        nav.Apply("navigation.anchor.maxRadius", 30.0);
        nav.Apply("navigation.anchor.currentRadius", 40.0);

        var rule = new AnchorDragAlarmRule();
        // First pass: fresh data, alarm trips.
        var first = rule.Check(new AlarmEvaluationContext(
            nav, [], new FakeSettings(), nowProvider.Value, _ => false));
        await Assert.That(first).IsNotNull();

        // Sensor goes stale.
        nowProvider.Value = nowProvider.Value.AddSeconds(45);
        nav.RefreshFreshness();
        var stale = rule.Check(new AlarmEvaluationContext(
            nav, [], new FakeSettings(), nowProvider.Value, _ => false));
        await Assert.That(stale).IsNull();

        // A fresh delta on the same dragging value: the alarm continues
        // (no need to punch through the upper band again).
        nav.Apply("navigation.anchor.currentRadius", 31.0);  // inside upper band
        var resumed = rule.Check(new AlarmEvaluationContext(
            nav, [], new FakeSettings(), nowProvider.Value, _ => false));
        await Assert.That(resumed).IsNotNull();
        await Assert.That(resumed!.Title).IsEqualTo("ANCHOR DRAG");
    }

    // --- the plugin goes silent, the GPS doesn't ---------------------------

    private const double PinLat = 54.0, PinLon = 11.0;
    private static double North(double meters) => PinLat + meters / 111_195.0;

    private sealed class Watch
    {
        public Microsoft.Extensions.Time.Testing.FakeTimeProvider Clock { get; } = TestClock.New();
        public NavigationData Nav { get; }
        public AlarmManager Alarms { get; }

        public Watch()
        {
            Nav = new NavigationData(Clock);
            Alarms = AlarmManagerFactory.Create([new AnchorDragAlarmRule()], Clock);
            Pin();
        }

        public void Pin()
        {
            Nav.ApplyAnchorPosition(PinLat, PinLon);
            Nav.Apply("navigation.anchor.maxRadius", 30.0);
        }

        /// <summary>The boat lies <paramref name="metres"/> off for so long;
        /// <paramref name="plugin"/>: the plugin says so too.</summary>
        public void Lie(double meters, int seconds, bool plugin = false, bool gps = true)
        {
            for (int i = 0; i < seconds; i++)
            {
                Clock.Advance(TimeSpan.FromSeconds(1));
                if (gps) Nav.ApplyPosition(North(meters), PinLon);
                if (plugin) Nav.Apply("navigation.anchor.currentRadius", meters);
                Nav.RefreshFreshness();
                Alarms.Evaluate(Nav, () => []);
                Sounded.Add(Alarms.ActiveAlarms.Count > 0);
            }
        }

        public List<bool> Sounded { get; } = [];
        public bool Sounds => Sounded[^1];
    }

    [Test]
    public async Task SilentPlugin_ASoundingAlarmGoesOn_UntilTheBoatIsBack()
    {
        var w = new Watch();
        w.Lie(40, 5, plugin: true);
        w.Sounded.Clear();
        w.Lie(45, 120);
        await Assert.That(w.Sounded).DoesNotContain(false);
        await Assert.That(w.Nav.AnchorDistance!.Value).IsEqualTo(45).Within(0.1);
        await Assert.That(w.Nav.AnchorPeakRadius!.Value).IsEqualTo(45).Within(0.1);

        w.Lie(20, 2);
        await Assert.That(w.Sounds).IsFalse();
    }

    [Test]
    public async Task SilentPlugin_ADragThatBeginsLaterSounds()
    {
        var w = new Watch();
        w.Lie(10, 5, plugin: true);
        w.Lie(10, 60);
        await Assert.That(w.Sounded).DoesNotContain(true);
        w.Lie(40, 1);
        await Assert.That(w.Sounds).IsTrue();
    }

    [Test]
    public async Task LivePlugin_ItsDistanceCounts()
    {
        var w = new Watch();
        w.Nav.ApplyPosition(North(40), PinLon);
        w.Nav.Apply("navigation.anchor.currentRadius", 10.0);
        await Assert.That(w.Nav.AnchorDistance).IsEqualTo(10.0);
    }

    [Test]
    public async Task SilentPlugin_TheAlarmRidesAShortGap_AndStopsWithTheFix()
    {
        var w = new Watch();
        w.Lie(40, 60);
        w.Nav.EndConnection();
        w.Sounded.Clear();
        w.Lie(40, 29, gps: false);
        await Assert.That(w.Sounded).DoesNotContain(false);
        w.Lie(40, 2, gps: false);
        await Assert.That(w.Sounds).IsFalse();
        await Assert.That(w.Nav.IsPositionFixLost).IsTrue();   // POSITION LOST has it
    }

    [Test]
    public async Task PinOfAnEarlierConnection_IsNotMeasuredWithANewFix()
    {
        // Raised while the link was down, and the boat sailed: the server
        // says nothing of an anchor it doesn't have.
        var w = new Watch();
        w.Lie(10, 5, plugin: true);
        w.Nav.EndConnection();
        w.Lie(10, 60, gps: false);
        w.Sounded.Clear();
        w.Lie(5000, 60);
        await Assert.That(w.Sounded).DoesNotContain(true);
        await Assert.That(w.Nav.AnchorDistance).IsNull();

        // Nor when the link goes again.
        w.Nav.EndConnection();
        w.Lie(5000, 10, gps: false);
        w.Lie(5000, 10);
        await Assert.That(w.Sounded).DoesNotContain(true);

        // The server has it after all.
        w.Pin();
        w.Lie(40, 1);
        await Assert.That(w.Sounds).IsTrue();
    }

    [Test]
    public async Task ShortGapWithASilentPlugin_TheSamePinSentAgain_TheAlarmGoesOn()
    {
        var w = new Watch();
        w.Lie(40, 60);
        w.Sounded.Clear();
        w.Nav.EndConnection();
        w.Lie(40, 5, gps: false);
        w.Pin();
        w.Lie(40, 2, gps: false);
        w.Lie(40, 5);
        await Assert.That(w.Sounded).DoesNotContain(false);
    }

    [Test]
    [Arguments(true)]    // another server's boat, anchored far away
    [Arguments(false)]   // the same boat, anchored elsewhere meanwhile
    public async Task ANewPin_IsNotMeasuredWithTheFixBeforeIt(bool otherServer)
    {
        var w = new Watch();
        w.Lie(10, 5, plugin: true);
        w.Nav.EndConnection();
        if (otherServer) w.Nav.ForgetLastAnchor();
        w.Sounded.Clear();
        w.Nav.ApplyAnchorPosition(PinLat + 5, PinLon);
        w.Nav.Apply("navigation.anchor.maxRadius", 30.0);
        w.Lie(10, 20, gps: false);
        await Assert.That(w.Sounded).DoesNotContain(true);

        w.Nav.ApplyPosition(PinLat + 5 + 40 / 111_195.0, PinLon);
        w.Lie(0, 1, gps: false);
        await Assert.That(w.Sounds).IsTrue();
    }

    [Test]
    public async Task BothSilent_TheOwnFixCounts_NotThePluginsOlderWord()
    {
        var w = new Watch();
        w.Lie(20, 1, plugin: true);
        w.Lie(50, 10);
        w.Lie(50, 5, gps: false);
        w.Sounded.Clear();
        w.Lie(50, 20, gps: false);
        await Assert.That(w.Sounded).DoesNotContain(false);
    }

    [Test]
    public async Task BothSilent_ACachedFixOfADeadSource_DoesNotOutweighThePlugin()
    {
        var w = new Watch();
        w.Lie(10, 5, plugin: true);
        w.Lie(10, 16, gps: false);
        w.Nav.BeginSubscription();
        w.Nav.ApplyPosition(North(8000), PinLon, sourceTicks: 1, source: "old-phone");
        w.Lie(0, 1, gps: false);
        await Assert.That(w.Sounds).IsFalse();
    }

    private sealed class MutableNow { public DateTime Value { get; set; } }
}
