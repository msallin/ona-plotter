using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// The CPA sailing-area settings in <see cref="AppSettingsService"/>: the
/// one-time move from the two-tier model (alarm / awareness) to sailing
/// areas, presets, numeric edits, and the one-time notice.
/// </summary>
public class CpaSettingsTests
{
    private static async Task<AppSettingsService> Load(InMemoryKeyValueStore kv)
    {
        var svc = new AppSettingsService(kv);
        await svc.InitializeAsync();
        return svc;
    }

    private static async Task<InMemoryKeyValueStore> Kv(params (string Key, string Value)[] entries)
    {
        var kv = new InMemoryKeyValueStore();
        foreach (var (k, v) in entries) await kv.SetAsync(k, v);
        return kv;
    }

    // --- migration matrix ---------------------------------------------------

    [Test]
    public async Task Migration_NothingStored_Coastal_NoNotice()
    {
        // A fresh install.
        var kv = await Kv();
        var svc = await Load(kv);
        await Assert.That(svc.CpaSailingArea).IsEqualTo(CpaSailingArea.Coastal);
        await Assert.That(svc.CpaZoneSet).IsEqualTo(CpaZones.Coastal);
        await Assert.That(svc.CpaModelNoticePending).IsFalse();
        await Assert.That(await kv.GetAsync(SettingKeys.CpaSailingArea)).IsEqualTo("coastal");
    }

    [Test]
    public async Task Migration_OldDefaultsStored_Coastal_AwarenessKeysRemoved()
    {
        // The helm saved the Settings page once without changing CPA: the
        // stored text is exactly the two-tier defaults.
        var kv = await Kv(
            (SettingKeys.CpaAlarmNm, "0.10"), (SettingKeys.TcpaAlarmMin, "30.0"),
            (SettingKeys.LegacyCpaAwarenessNm, "1.00"), (SettingKeys.LegacyTcpaAwarenessMin, "30.0"));
        var svc = await Load(kv);
        await Assert.That(svc.CpaSailingArea).IsEqualTo(CpaSailingArea.Coastal);
        await Assert.That(svc.CpaAlarmNm).IsEqualTo(0.25);
        await Assert.That(svc.TcpaAlarmMin).IsEqualTo(6.0);
        await Assert.That(svc.CpaModelNoticePending).IsFalse();
        await Assert.That(await kv.GetAsync(SettingKeys.LegacyCpaAwarenessNm)).IsNull();
        await Assert.That(await kv.GetAsync(SettingKeys.LegacyTcpaAwarenessMin)).IsNull();
        await Assert.That(await kv.GetAsync(SettingKeys.CpaAlarmNm)).IsEqualTo("0.25");
    }

    [Test]
    public async Task Migration_SomeDefaultsStored_RestMissing_Coastal()
    {
        var kv = await Kv((SettingKeys.CpaAlarmNm, "0.10"), (SettingKeys.LegacyTcpaAwarenessMin, "30.0"));
        var svc = await Load(kv);
        await Assert.That(svc.CpaSailingArea).IsEqualTo(CpaSailingArea.Coastal);
        await Assert.That(svc.CpaModelNoticePending).IsFalse();
    }

    [Test]
    public async Task Migration_CustomLimits_KeptVerbatim_NoticeOnce()
    {
        // A helm who tuned alarm 0.2 nm / 20 min and awareness 0.8 nm.
        var kv = await Kv(
            (SettingKeys.CpaAlarmNm, "0.20"), (SettingKeys.TcpaAlarmMin, "20.0"),
            (SettingKeys.LegacyCpaAwarenessNm, "0.80"));
        var svc = await Load(kv);
        await Assert.That(svc.CpaSailingArea).IsEqualTo(CpaSailingArea.Custom);
        await Assert.That(svc.CpaAlarmNm).IsEqualTo(0.2);
        await Assert.That(svc.TcpaAlarmMin).IsEqualTo(20.0);
        await Assert.That(svc.CpaWarnNm).IsEqualTo(0.8);
        await Assert.That(svc.TcpaWarnMin).IsEqualTo(30.0)
            .Because("the missing awareness time takes the old default");
        await Assert.That(svc.CpaZoneSet).IsEqualTo(CpaZones.Custom(0.8, 30, 0.2, 20));
        await Assert.That(svc.CpaModelNoticePending).IsTrue();
        await Assert.That(await kv.GetAsync(SettingKeys.LegacyCpaAwarenessNm)).IsNull();

        await svc.AcknowledgeCpaModelNoticeAsync();
        await Assert.That(svc.CpaModelNoticePending).IsFalse();
        var reloaded = await Load(kv);
        await Assert.That(reloaded.CpaSailingArea).IsEqualTo(CpaSailingArea.Custom);
        await Assert.That(reloaded.CpaWarnNm).IsEqualTo(0.8);
        await Assert.That(reloaded.CpaModelNoticePending).IsFalse();
    }

    [Test]
    public async Task Migration_CustomNotAcknowledged_StillOnlyOnce()
    {
        // The area is written on the first start, so a reload before the
        // toast was acknowledged no longer migrates (and stays quiet).
        var kv = await Kv((SettingKeys.CpaAlarmNm, "0.30"));
        await Load(kv);
        var reloaded = await Load(kv);
        await Assert.That(reloaded.CpaSailingArea).IsEqualTo(CpaSailingArea.Custom);
        await Assert.That(reloaded.CpaModelNoticePending).IsFalse();
    }

    [Test]
    public async Task Migration_NoticeShownBefore_NoNotice()
    {
        var kv = await Kv((SettingKeys.CpaAlarmNm, "0.30"), (SettingKeys.CpaModelNoticeShown, "true"));
        var svc = await Load(kv);
        await Assert.That(svc.CpaSailingArea).IsEqualTo(CpaSailingArea.Custom);
        await Assert.That(svc.CpaModelNoticePending).IsFalse();
    }

    [Test]
    public async Task Migration_PreRenameAlarmKey_Seeds()
    {
        var kv = await Kv((SettingKeys.LegacyCpaAlarmThreshold, "0.3"), (SettingKeys.LegacyGuardZoneLookaheadMinutes, "15"));
        var svc = await Load(kv);
        await Assert.That(svc.CpaSailingArea).IsEqualTo(CpaSailingArea.Custom);
        await Assert.That(svc.CpaAlarmNm).IsEqualTo(0.3);
        await Assert.That(svc.TcpaAlarmMin).IsEqualTo(15.0);
    }

    [Test]
    public async Task Migration_AwarenessBelowAlarm_WarningRaisedToAlarm()
    {
        var kv = await Kv((SettingKeys.CpaAlarmNm, "0.40"), (SettingKeys.LegacyCpaAwarenessNm, "0.20"));
        var svc = await Load(kv);
        await Assert.That(svc.CpaWarnNm).IsEqualTo(0.4);
    }

    [Test]
    public async Task Migration_CorruptNumbers_Floored()
    {
        var kv = await Kv((SettingKeys.CpaAlarmNm, "-3"), (SettingKeys.TcpaAlarmMin, "NaN"));
        var svc = await Load(kv);
        await Assert.That(svc.CpaSailingArea).IsEqualTo(CpaSailingArea.Custom);
        await Assert.That(svc.CpaAlarmNm).IsEqualTo(CpaZones.MinCpaNm);
        await Assert.That(svc.TcpaAlarmMin).IsEqualTo(CpaZones.MinTcpaMin);
    }

    // --- stored area ------------------------------------------------------

    [Test]
    public async Task StoredPreset_UsesThePresetNumbers_WhateverIsStored()
    {
        var kv = await Kv((SettingKeys.CpaSailingArea, "harbour"), (SettingKeys.CpaAlarmNm, "4"));
        var svc = await Load(kv);
        await Assert.That(svc.CpaSailingArea).IsEqualTo(CpaSailingArea.Harbour);
        await Assert.That(svc.CpaZoneSet).IsEqualTo(CpaZones.Harbour);
        await Assert.That(svc.CpaAlarmNm).IsEqualTo(50 / 1852.0).Within(1e-12);
    }

    [Test]
    public async Task StoredCustom_LoadsTheNumbers()
    {
        var kv = await Kv((SettingKeys.CpaSailingArea, "custom"),
            (SettingKeys.CpaAlarmNm, "0.3"), (SettingKeys.TcpaAlarmMin, "8"),
            (SettingKeys.CpaWarnNm, "0.7"), (SettingKeys.TcpaWarnMin, "15"));
        var svc = await Load(kv);
        await Assert.That(svc.CpaZoneSet).IsEqualTo(CpaZones.Custom(0.7, 15, 0.3, 8));
        await Assert.That(svc.CpaModelNoticePending).IsFalse();
    }

    [Test]
    public async Task WarnAudible_DefaultOff_Persists()
    {
        var kv = await Kv();
        var svc = await Load(kv);
        await Assert.That(svc.CpaWarnAudible).IsFalse();
        await svc.SetCpaWarnAudibleAsync(true);
        await Assert.That((await Load(kv)).CpaWarnAudible).IsTrue();
    }

    // --- setters ------------------------------------------------------------

    [Test]
    [Arguments(CpaSailingArea.Harbour)]
    [Arguments(CpaSailingArea.Coastal)]
    [Arguments(CpaSailingArea.Offshore)]
    public async Task Preset_WritesItsFourNumbers(CpaSailingArea area)
    {
        var kv = await Kv();
        var svc = await Load(kv);
        await svc.SetCpaSailingAreaAsync(area);
        var n = CpaZones.PresetNumbers(area)!.Value;
        await Assert.That(svc.CpaSailingArea).IsEqualTo(area);
        await Assert.That(svc.CpaWarnNm).IsEqualTo(n.WarnNm);
        await Assert.That(svc.TcpaWarnMin).IsEqualTo(n.WarnMin);
        await Assert.That(svc.CpaAlarmNm).IsEqualTo(n.AlarmNm);
        await Assert.That(svc.TcpaAlarmMin).IsEqualTo(n.AlarmMin);
        await Assert.That(svc.CpaZoneSet).IsEqualTo(CpaZones.ForArea(area, 0, 0, 0, 0));
    }

    [Test]
    public async Task Custom_KeepsTheCurrentNumbers()
    {
        var svc = await Load(await Kv());
        await svc.SetCpaSailingAreaAsync(CpaSailingArea.Offshore);
        await svc.SetCpaSailingAreaAsync(CpaSailingArea.Custom);
        await Assert.That(svc.CpaZoneSet).IsEqualTo(CpaZones.Custom(1, 20, 0.5, 10));
    }

    [Test]
    public async Task NumericEdit_SwitchesToCustom()
    {
        var svc = await Load(await Kv());
        await svc.SetCpaSailingAreaAsync(CpaSailingArea.Offshore);
        await svc.SetTcpaWarnMinAsync(25);
        await Assert.That(svc.CpaSailingArea).IsEqualTo(CpaSailingArea.Custom);
        await Assert.That(svc.CpaZoneSet).IsEqualTo(CpaZones.Custom(1, 25, 0.5, 10));
    }

    [Test]
    public async Task AlarmRaisedPastWarning_DragsWarningAlong()
    {
        var svc = await Load(await Kv());
        await svc.SetCpaAlarmNmAsync(0.8);
        await Assert.That(svc.CpaWarnNm).IsEqualTo(0.8);
        await svc.SetTcpaAlarmMinAsync(20);
        await Assert.That(svc.TcpaWarnMin).IsEqualTo(20.0);
    }

    [Test]
    public async Task WarningLoweredBelowAlarm_StopsAtAlarm()
    {
        var svc = await Load(await Kv());
        await svc.SetCpaWarnNmAsync(0.1);
        await Assert.That(svc.CpaWarnNm).IsEqualTo(0.25);
        await svc.SetTcpaWarnMinAsync(2);
        await Assert.That(svc.TcpaWarnMin).IsEqualTo(6.0);
    }
}
