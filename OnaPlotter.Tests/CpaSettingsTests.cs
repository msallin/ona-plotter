using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// The CPA sailing-area settings in <see cref="AppSettingsService"/>: load,
/// presets and numeric edits.
/// </summary>
public class CpaSettingsTests
{
    private static async Task<AppSettingsService> Load(InMemoryKv kv)
    {
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        return svc;
    }

    private static async Task<InMemoryKv> Kv(params (string Key, string Value)[] entries)
    {
        var kv = new InMemoryKv();
        foreach (var (k, v) in entries) await kv.SetAsync(k, v);
        return kv;
    }

    // --- load ----------------------------------------------------------------

    [Test]
    public async Task NothingStored_Coastal()
    {
        // A fresh install.
        var svc = await Load(await Kv());
        await Assert.That(svc.CpaSailingArea).IsEqualTo(CpaSailingArea.Coastal);
        await Assert.That(svc.CpaZoneSet).IsEqualTo(CpaZones.Coastal);
    }

    [Test]
    [Arguments(null)]
    [Arguments("lake")]
    public async Task NoKnownArea_CoastalWhateverNumbersAreStored(string? area)
    {
        var kv = await Kv((SettingKeys.CpaAlarmNm, "0.30"), (SettingKeys.TcpaAlarmMin, "20"));
        if (area is not null) await kv.SetAsync(SettingKeys.CpaSailingArea, area);
        var svc = await Load(kv);
        await Assert.That(svc.CpaSailingArea).IsEqualTo(CpaSailingArea.Coastal);
        await Assert.That(svc.CpaZoneSet).IsEqualTo(CpaZones.Coastal);
    }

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
    }

    [Test]
    public async Task StoredCustom_MissingNumbersTakeTheDefaults()
    {
        var kv = await Kv((SettingKeys.CpaSailingArea, "custom"), (SettingKeys.CpaWarnNm, "0.8"));
        var svc = await Load(kv);
        await Assert.That(svc.CpaZoneSet).IsEqualTo(CpaZones.Custom(0.8, 12, 0.25, 6));
    }

    [Test]
    public async Task StoredCustom_WarningBelowAlarm_RaisedToAlarm()
    {
        var kv = await Kv((SettingKeys.CpaSailingArea, "custom"),
            (SettingKeys.CpaAlarmNm, "0.40"), (SettingKeys.CpaWarnNm, "0.20"));
        var svc = await Load(kv);
        await Assert.That(svc.CpaWarnNm).IsEqualTo(0.4);
    }

    [Test]
    public async Task StoredCustom_CorruptNumbers_AreHeldToTheirRange()
    {
        var kv = await Kv((SettingKeys.CpaSailingArea, "custom"),
            (SettingKeys.CpaAlarmNm, "-3"), (SettingKeys.TcpaAlarmMin, "NaN"));
        var svc = await Load(kv);
        await Assert.That(svc.CpaSailingArea).IsEqualTo(CpaSailingArea.Custom);
        await Assert.That(svc.CpaAlarmNm).IsEqualTo(CpaZones.MinCpaNm);
        await Assert.That(svc.TcpaAlarmMin).IsEqualTo(6.0);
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
    public async Task NumericEdit_SwitchesToCustom_AndReloadsSo()
    {
        var kv = await Kv();
        var svc = await Load(kv);
        await svc.SetCpaSailingAreaAsync(CpaSailingArea.Offshore);
        await svc.SetTcpaWarnMinAsync(25);
        await Assert.That(svc.CpaSailingArea).IsEqualTo(CpaSailingArea.Custom);
        await Assert.That(svc.CpaZoneSet).IsEqualTo(CpaZones.Custom(1, 25, 0.5, 10));
        var reloaded = await Load(kv);
        await Assert.That(reloaded.CpaSailingArea).IsEqualTo(CpaSailingArea.Custom);
        await Assert.That(reloaded.CpaZoneSet).IsEqualTo(CpaZones.Custom(1, 25, 0.5, 10));
    }

    [Test]
    public async Task ATimeWithFractions_ComesBackAsEntered()
    {
        var kv = await Kv();
        var svc = await Load(kv);
        await svc.SetTcpaAlarmMinAsync(5.25);
        await svc.SetTcpaWarnMinAsync(10.75);

        var reloaded = await Load(kv);

        await Assert.That((reloaded.TcpaAlarmMin, reloaded.TcpaWarnMin)).IsEqualTo((5.25, 10.75));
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
