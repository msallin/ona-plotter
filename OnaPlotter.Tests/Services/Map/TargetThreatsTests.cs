using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// The band, duty and CPA figures of a target, read where the helm sees them:
/// the chart's chip and the row of the vessel list, which must always agree.
/// Red exactly when a CPA alarm can be raised for the boat.
/// </summary>
public class TargetThreatsTests
{
    private static async Task ShowsAsync(TargetScene scene, Cpa.Threat expected)
    {
        var (chip, row) = scene.Show();
        await Assert.That((chip.CpaThreat, row.Threat)).IsEqualTo((expected, expected));
    }

    [Test]
    [Arguments(Cpa.Threat.None, null, false, Cpa.Threat.None)]
    [Arguments(Cpa.Threat.Warn, null, false, Cpa.Threat.Warn)]
    [Arguments(Cpa.Threat.Alarm, null, false, Cpa.Threat.Alarm)]
    // The plugin judges the boat and does not alarm: the local rule is silent.
    [Arguments(Cpa.Threat.Alarm, null, true, Cpa.Threat.Warn)]
    [Arguments(Cpa.Threat.Alarm, "warn", true, Cpa.Threat.Warn)]
    [Arguments(Cpa.Threat.Alarm, "warn", false, Cpa.Threat.Alarm)]
    [Arguments(Cpa.Threat.None, "warn", true, Cpa.Threat.Warn)]
    [Arguments(Cpa.Threat.None, "alarm", true, Cpa.Threat.Alarm)]
    [Arguments(Cpa.Threat.Warn, "alarm", false, Cpa.Threat.Alarm)]
    public async Task Band_IsTheMoreSevereOfTheRaisingSources(
        Cpa.Threat local, string? plugin, bool covered, Cpa.Threat expected)
    {
        var scene = new TargetScene(local);
        if (plugin is not null) scene.Plugin(plugin);
        if (covered) scene.Source.Covered.Add(scene.Target);

        await ShowsAsync(scene, expected);
    }

    [Test]
    [Arguments(Cpa.Threat.Alarm, null, Cpa.Threat.Warn)]
    [Arguments(Cpa.Threat.None, "alarm", Cpa.Threat.Warn)]
    [Arguments(Cpa.Threat.Warn, null, Cpa.Threat.Warn)]
    [Arguments(Cpa.Threat.None, null, Cpa.Threat.None)]
    public async Task Snoozed_IsAWarningAtMost(Cpa.Threat local, string? plugin, Cpa.Threat expected)
    {
        var scene = new TargetScene(local);
        if (plugin is not null) scene.Plugin(plugin);
        scene.Snooze();

        await ShowsAsync(scene, expected);
    }

    [Test]
    public async Task AnEmergencyOfTheServer_ComesThroughASnooze_AndTakesNone()
    {
        var scene = new TargetScene(Cpa.Threat.None);
        scene.Plugin("emergency");
        // Another alarm on the boat does not make it less of one.
        scene.DerivedData("warn");
        await Assert.That(scene.Show().Chip.Snoozable).IsFalse();

        scene.Snooze();

        await ShowsAsync(scene, Cpa.Threat.Alarm);
    }

    [Test]
    [Arguments(false, "warn", Cpa.Threat.None)]
    [Arguments(false, "alarm", Cpa.Threat.None)]
    [Arguments(false, "emergency", Cpa.Threat.Alarm)]
    [Arguments(true, "alarm", Cpa.Threat.None)]
    [Arguments(true, "emergency", Cpa.Threat.Alarm)]
    public async Task ABuddy_IsPaintedByAServerAlarm_OnlyInAnEmergency(
        bool derivedData, string state, Cpa.Threat expected)
    {
        var scene = new TargetScene(Cpa.Threat.Alarm);
        scene.Buddy();
        if (derivedData) scene.DerivedData(state);
        else scene.Plugin(state);

        await ShowsAsync(scene, expected);
        // Her hull too: in an emergency she looks like one, friend or not.
        await Assert.That(scene.Show().Chip.MarkerTone)
            .IsEqualTo(expected == Cpa.Threat.Alarm ? AisTone.Danger : AisTone.Buddy);
    }

    [Test]
    [Arguments("alarm", false)]
    [Arguments("emergency", true)]
    public async Task ABuddysServerAlarm_KeepsHerOnTheHarbourChart_OnlyAsAnEmergency(string state, bool kept)
    {
        var scene = new TargetScene(Cpa.Threat.None);
        scene.Buddy();
        scene.Plugin(state);

        var tick = scene.Threats.Begin(scene.Own, scene.Settings, scene.Now);

        await Assert.That(tick.HasServerAlarm!(scene.Ais.GetVessels().Single())).IsEqualTo(kept);
    }

    [Test]
    public async Task AServerAlarm_ShowsOnceTheBoatIsNoBuddy()
    {
        var scene = new TargetScene(Cpa.Threat.None);
        scene.Buddy();
        scene.Plugin("alarm");
        await ShowsAsync(scene, Cpa.Threat.None);

        scene.Buddy(false);
        // The vessel list is rebuilt on its 3 s bucket, not on a store change.
        scene.Pass(3);

        await ShowsAsync(scene, Cpa.Threat.Alarm);
    }

    [Test]
    [Arguments("warn", false, false, Cpa.Threat.Warn, AlarmSeverity.Warn)]
    [Arguments("alarm", false, false, Cpa.Threat.Alarm, AlarmSeverity.Danger)]
    [Arguments("emergency", false, false, Cpa.Threat.Alarm, AlarmSeverity.Danger)]
    [Arguments("alarm", true, false, Cpa.Threat.None, null)]
    [Arguments("emergency", true, false, Cpa.Threat.Alarm, AlarmSeverity.Danger)]
    // A snoozed boat: no banner, and no more than a warning on the chart.
    [Arguments("alarm", false, true, Cpa.Threat.Warn, null)]
    [Arguments("emergency", false, true, Cpa.Threat.Alarm, AlarmSeverity.Danger)]
    public async Task AnotherPlottersSharedAlarm_PaintsWhatTheBannerShows(
        string state, bool isBuddy, bool isSnoozed, Cpa.Threat chart, AlarmSeverity? banner)
    {
        var scene = new TargetScene(Cpa.Threat.None);
        scene.Buddy(isBuddy);
        scene.Shared(state);
        if (isSnoozed) scene.Snooze();

        await ShowsAsync(scene, chart);
        await Assert.That(scene.Banners().SingleOrDefault()?.Severity).IsEqualTo(banner);
    }

    [Test]
    [Arguments("acknowledged")]
    [Arguments("our own publication")]
    public async Task ASharedAlarmWithoutABanner_PaintsNothing(string why)
    {
        var scene = new TargetScene(Cpa.Threat.None);
        scene.Shared("alarm", acknowledged: why == "acknowledged");
        if (why == "our own publication") scene.Published.Add(TargetScene.SharedPath);

        await ShowsAsync(scene, Cpa.Threat.None);
        await Assert.That(scene.Banners()).IsEmpty();
    }

    [Test]
    [Arguments("alarm", Cpa.Threat.Warn, null)]
    [Arguments("emergency", Cpa.Threat.Alarm, AlarmSeverity.Danger)]
    public async Task ASharedAlarmSnoozedByItsPath_PaintsNoRed(string state, Cpa.Threat chart, AlarmSeverity? banner)
    {
        // Snoozed while the boat was not tracked yet.
        var scene = new TargetScene(Cpa.Threat.None);
        scene.Snoozes.Snooze(TargetScene.SharedPath, scene.Now.AddMinutes(10));
        scene.Shared(state);

        await ShowsAsync(scene, chart);
        await Assert.That(scene.Banners().SingleOrDefault()?.Severity).IsEqualTo(banner);
    }

    [Test]
    [Arguments(null, AlarmRuleId.Cpa)] // the local alarm
    [Arguments("alarm", AlarmRuleId.CollisionAlerts)]
    public async Task ASharedAlarmSnoozedByItsPath_LeavesTheBoatsOtherAlarm(string? plugin, AlarmRuleId shown)
    {
        var scene = new TargetScene(plugin is null ? Cpa.Threat.Alarm : Cpa.Threat.None);
        scene.Shared("alarm");
        // Snoozed while the boat was not tracked yet.
        scene.Manager.Evaluate(scene.Own, []);
        await scene.Manager.SnoozeAsync(scene.Manager.AllActiveAlarms.Single());
        scene.Snoozes.Snooze(TargetScene.SharedPath, scene.Now.AddMinutes(10));
        if (plugin is not null) scene.Plugin(plugin);

        var banner = scene.Evaluate().Single();

        await Assert.That((banner.RuleId, banner.Audible)).IsEqualTo((shown, true));
        await ShowsAsync(scene, Cpa.Threat.Alarm);
    }

    [Test]
    public async Task SnoozingTheSharedBanner_SnoozesTheBoat()
    {
        var scene = new TargetScene(Cpa.Threat.None);
        scene.Shared("alarm");

        scene.Snoozes.Snooze(scene.Banners().Single().TargetKey!, scene.Now.AddMinutes(10));

        await ShowsAsync(scene, Cpa.Threat.Warn);
        await Assert.That(scene.Banners()).IsEmpty();
    }

    [Test]
    [Arguments("warn", "warn", 1, Cpa.Threat.Warn)]
    [Arguments("alarm", "warn", 1, Cpa.Threat.Alarm)]
    [Arguments("alarm", "alarm", 1, Cpa.Threat.Alarm)]
    [Arguments("warn", "alarm", 2, Cpa.Threat.Alarm)]
    [Arguments("alarm", "emergency", 2, Cpa.Threat.Alarm)]
    [Arguments("emergency", "emergency", 1, Cpa.Threat.Alarm)]
    public async Task APluginAlarmAndASharedOne_PaintTheWorstBannerShowing(
        string plugin, string shared, int banners, Cpa.Threat chart)
    {
        var scene = new TargetScene(Cpa.Threat.None);
        scene.Plugin(plugin);
        scene.Shared(shared);

        await ShowsAsync(scene, chart);
        var showing = scene.Banners();
        await Assert.That(showing.Count).IsEqualTo(banners);
        await Assert.That(showing.Max(a => a.Severity))
            .IsEqualTo(chart == Cpa.Threat.Alarm ? AlarmSeverity.Danger : AlarmSeverity.Warn);
    }

    [Test]
    public async Task OurOwnPublicationForAnotherBoat_LeavesASharedAlarmAlone()
    {
        const string other = "notifications.security.collision.urn_mrn_imo_mmsi_222";
        var scene = new TargetScene(Cpa.Threat.None);
        scene.Published.Add(other);
        scene.Notifications.Apply(other, "alarm", "CPA");
        scene.Shared("alarm");

        await ShowsAsync(scene, Cpa.Threat.Alarm);
        await Assert.That(scene.Banners().Single().TargetKey).IsEqualTo(scene.Target);
    }

    [Test]
    [Arguments(null)] // the local alarm
    [Arguments("alarm")] // a server's
    public async Task ADismissedAlarm_LeavesAWarning_UntilItGetsWorseThanDismissed(string? plugin)
    {
        var scene = new TargetScene(plugin is null ? Cpa.Threat.Alarm : Cpa.Threat.None);
        if (plugin is not null) scene.Plugin(plugin);
        await ShowsAsync(scene, Cpa.Threat.Alarm);

        await scene.Manager.DismissAsync(scene.Evaluate().Single());

        await ShowsAsync(scene, Cpa.Threat.Warn);
        await Assert.That(scene.Evaluate()).IsEmpty();

        scene.Plugin("emergency");

        await Assert.That(scene.Evaluate().Single().IsLifeSafety).IsTrue();
        await ShowsAsync(scene, Cpa.Threat.Alarm);
    }

    [Test]
    public async Task ADismissedWarning_LeavesTheAlarmRed()
    {
        var scene = new TargetScene(Cpa.Threat.None);
        scene.Plugin("warn");
        await scene.Manager.DismissAsync(scene.Evaluate().Single());

        scene.Plugin("alarm");

        await Assert.That(scene.Evaluate().Single().Severity).IsEqualTo(AlarmSeverity.Danger);
        await ShowsAsync(scene, Cpa.Threat.Alarm);
    }

    [Test]
    public async Task ADismiss_HoldsTheChartForAsLongAsTheBanner()
    {
        var scene = new TargetScene(Cpa.Threat.None);
        scene.Plugin("alarm");
        await scene.Manager.DismissAsync(scene.Evaluate().Single());
        await ShowsAsync(scene, Cpa.Threat.Warn);

        scene.Time.Advance(TimeSpan.FromSeconds(AlarmManager.CpaDismissCooldownSeconds));

        await Assert.That(scene.Evaluate()).Count().IsEqualTo(1);
        await ShowsAsync(scene, Cpa.Threat.Alarm);
    }

    [Test]
    public async Task AcknowledgedServerAlarms_ShowNothing()
    {
        var scene = new TargetScene(Cpa.Threat.None);
        scene.Plugin("alarm", acknowledged: true);
        scene.DerivedData("alarm", acknowledged: true);

        await ShowsAsync(scene, Cpa.Threat.None);
    }

    [Test]
    [Arguments("alarm", "warn")]
    [Arguments("warn", "alarm")]
    public async Task TwoPublishers_TheMoreSevereShows(string plugin, string derivedData)
    {
        var scene = new TargetScene(Cpa.Threat.None);
        scene.Plugin(plugin);
        scene.DerivedData(derivedData);

        await ShowsAsync(scene, Cpa.Threat.Alarm);
    }

    [Test]
    public async Task CollisionAlertsSwitchedOff_HidesThePluginsAlarmOnly()
    {
        var scene = new TargetScene(Cpa.Threat.None);
        scene.SwitchOff(AlarmRuleId.CollisionAlerts);
        scene.Plugin("alarm");
        await ShowsAsync(scene, Cpa.Threat.None);

        scene.DerivedData("alarm");
        await ShowsAsync(scene, Cpa.Threat.Alarm);
    }

    /// <summary>Harbour mode or the CPA switch: the local rule raises
    /// nothing.</summary>
    private static TargetScene LocalAlarmsOff(Cpa.Threat local, bool harborMode)
    {
        var scene = new TargetScene(local);
        if (harborMode) scene.Settings.HarborMode = true;
        else scene.SwitchOff(AlarmRuleId.Cpa);
        return scene;
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task LocalAlarmsOff_NoLocalBand_FiguresStay(bool harborMode)
    {
        var (chip, row) = LocalAlarmsOff(Cpa.Threat.Alarm, harborMode).Show();

        await Assert.That((chip.CpaThreat, row.Threat)).IsEqualTo((Cpa.Threat.None, Cpa.Threat.None));
        await Assert.That((chip.ColregsRole, row.ColregsRole)).IsEqualTo(((string?)null, Colregs.Role.None));
        await Assert.That(chip.Cpa is not null && row.CpaNm is not null).IsTrue();
    }

    [Test]
    public async Task LocalAlarmsOff_AStoppedBoatWithoutACourse_KeepsItsFigures()
    {
        // Many transponders drop COG at rest; the hull is still in the way.
        var scene = new TargetScene(556, 0, sog: 0, cog: null);
        scene.Settings.HarborMode = true;

        var (chip, row) = scene.Show();

        await Assert.That(chip.Cpa is not null && row.CpaNm is not null).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task LocalAlarmsOff_AServerAlarmShows_WithItsDuty(bool harborMode)
    {
        var scene = LocalAlarmsOff(Cpa.Threat.Alarm, harborMode);
        scene.Plugin("alarm");

        var (chip, row) = scene.Show();

        await Assert.That((chip.CpaThreat, row.Threat)).IsEqualTo((Cpa.Threat.Alarm, Cpa.Threat.Alarm));
        await Assert.That((chip.ColregsLabel, row.ColregsLabel)).IsEqualTo(("Head-on", "Head-on"));
        await Assert.That((chip.ColregsRole, row.ColregsRole)).IsEqualTo(("Give way", Colregs.Role.GiveWay));
    }

    private static async Task ShowsRangeAsync(TargetScene scene, bool shown)
    {
        var (chip, row) = scene.Show();
        await Assert.That((chip.Range is not null, chip.BearingText is not null)).IsEqualTo((shown, shown));
        await Assert.That((row.DistanceNm is not null, row.Bearing is not null)).IsEqualTo((shown, shown));
    }

    [Test]
    public async Task StaleFix_NoRangeOrBearing_ButTheBandStays_UntilItReturns()
    {
        var scene = new TargetScene(Cpa.Threat.Alarm);
        await ShowsRangeAsync(scene, true);

        scene.Pass(16, fix: false);
        await ShowsRangeAsync(scene, false);
        await ShowsAsync(scene, Cpa.Threat.Alarm);

        // The same fix again, at once: nothing else has changed.
        scene.Own.ApplyPosition(47.0, 8.0);
        await ShowsRangeAsync(scene, true);
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, false)]
    public async Task OwnFixOrMotionLost_NoLocalBandOrFigures(bool fix, bool motion)
    {
        var scene = new TargetScene(Cpa.Threat.Alarm);
        scene.Pass(30, fix, motion);

        var (chip, row) = scene.Show();
        await Assert.That((chip.CpaThreat, row.Threat)).IsEqualTo((Cpa.Threat.None, Cpa.Threat.None));
        await Assert.That((chip.Cpa, chip.TcpaMin, row.CpaNm, row.TcpaMin)).IsEqualTo((null, null, null, null));

        // Neither does a duty rest on where the boat was.
        scene.Plugin("alarm");
        (chip, row) = scene.Show();
        await Assert.That((chip.CpaThreat, row.Threat)).IsEqualTo((Cpa.Threat.Alarm, Cpa.Threat.Alarm));
        await Assert.That((chip.ColregsRole, row.ColregsRole)).IsEqualTo(((string?)null, Colregs.Role.None));
    }

    [Test]
    public async Task TheFirstVariation_NamesTheDutyAtOnce()
    {
        // An uncorrected magnetic course is good for the band only.
        var scene = new TargetScene(Cpa.Threat.Alarm) { Own = new NavigationData(TestClock.New()) };
        scene.Own.ApplyPosition(47.0, 8.0);
        scene.Own.Apply("navigation.courseOverGroundMagnetic", 0.0);
        scene.Own.Apply("navigation.speedOverGround", 5.0);
        var (chip, row) = scene.Show();
        await Assert.That((chip.CpaThreat, chip.ColregsRole, row.ColregsRole)).IsEqualTo((Cpa.Threat.Alarm, (string?)null, Colregs.Role.None));

        scene.Own.Apply("navigation.magneticVariation", 0.0);

        (chip, row) = scene.Show();
        await Assert.That((chip.ColregsRole, row.ColregsRole)).IsEqualTo(("Give way", Colregs.Role.GiveWay));
    }

    [Test]
    public async Task AServerAlarmOfSomethingElse_ThatNamesTheTarget_RatesNothing()
    {
        var scene = new TargetScene(Cpa.Threat.None);
        scene.Notifications.Apply("notifications.environment.depth.belowKeel", "alarm", "Shallow", targetRef: scene.Target);

        await ShowsAsync(scene, Cpa.Threat.None);
    }

    [Test]
    public async Task RadarTarget_IsFoundByThePluginsNameForIt()
    {
        var scene = new TargetScene(0, 1852, sog: 5, cog: 0, "radar.nav1.17");
        scene.Notifications.Apply(CollisionAlertPaths.Prefix + "radar:nav1-17", "alarm", "m");

        await ShowsAsync(scene, Cpa.Threat.Alarm);
    }
}
