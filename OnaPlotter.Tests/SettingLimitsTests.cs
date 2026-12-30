using System.Globalization;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// Every number setting is held to its range, whether it comes from the store
/// or from a caller, and what is no finite number counts as the default: a
/// stored "NaN" as an alarm limit would never sound.
/// </summary>
public class SettingLimitsTests
{
    internal sealed record Case(string Key, double Default, double Min, double Max,
        Func<IAppSettings, double> Get, Func<IAppSettings, double, Task> Set, bool IsWhole = false,
        params (string Key, string Value)[] Given)
    {
        public override string ToString() => Key;
    }

    private static readonly (string, string)[] CustomCpa = [(SettingKeys.CpaSailingArea, "custom")];

    private static readonly Case[] Cases =
    [
        new(SettingKeys.FollowLookAheadPercent, 25, 0, 35, s => s.FollowLookAheadPercent, (s, v) => s.SetFollowLookAheadPercentAsync((int)v), IsWhole: true),
        new(SettingKeys.FollowResumeSeconds, 0, 0, 120, s => s.FollowResumeSeconds, (s, v) => s.SetFollowResumeSecondsAsync((int)v), IsWhole: true),
        new(SettingKeys.RainRadarOpacity, 0.5, 0.05, 0.95, s => s.RainRadarOpacity, (s, v) => s.SetRainRadarOpacityAsync(v)),
        new(SettingKeys.ChartContrastPercent, 100, 50, 150, s => s.ChartContrastPercent, (s, v) => s.SetChartContrastPercentAsync((int)v), IsWhole: true),
        new(SettingKeys.ChartSaturationPercent, 100, 50, 150, s => s.ChartSaturationPercent, (s, v) => s.SetChartSaturationPercentAsync((int)v), IsWhole: true),
        new(SettingKeys.ChartBrightnessPercent, 100, 50, 150, s => s.ChartBrightnessPercent, (s, v) => s.SetChartBrightnessPercentAsync((int)v), IsWhole: true),
        new(SettingKeys.ChartUpscaleLevels, 2, 0, 5, s => s.ChartUpscaleLevels, (s, v) => s.SetChartUpscaleLevelsAsync((int)v), IsWhole: true),
        new(SettingKeys.DepthAlarmThreshold, 2, 0, 200, s => s.DepthAlarmThreshold, (s, v) => s.SetDepthAlarmThresholdAsync(v)),
        new(SettingKeys.CpaAlarmNm, 0.25, 0.01, 20, s => s.CpaAlarmNm, (s, v) => s.SetCpaAlarmNmAsync(v),
            Given: [.. CustomCpa, (SettingKeys.CpaWarnNm, "0.01")]),
        new(SettingKeys.TcpaAlarmMin, 6, 1, 240, s => s.TcpaAlarmMin, (s, v) => s.SetTcpaAlarmMinAsync(v),
            Given: [.. CustomCpa, (SettingKeys.TcpaWarnMin, "1")]),
        new(SettingKeys.CpaWarnNm, 0.5, 0.01, 20, s => s.CpaWarnNm, (s, v) => s.SetCpaWarnNmAsync(v),
            Given: [.. CustomCpa, (SettingKeys.CpaAlarmNm, "0.01")]),
        new(SettingKeys.TcpaWarnMin, 12, 1, 240, s => s.TcpaWarnMin, (s, v) => s.SetTcpaWarnMinAsync(v),
            Given: [.. CustomCpa, (SettingKeys.TcpaAlarmMin, "1")]),
        new(SettingKeys.WindShiftAlarmThreshold, 30, 5, 90, s => s.WindShiftAlarmThreshold, (s, v) => s.SetWindShiftAlarmThresholdAsync(v)),
        new(SettingKeys.WindShiftLookbackMinutes, 10, 1, 30, s => s.WindShiftLookbackMinutes, (s, v) => s.SetWindShiftLookbackMinutesAsync(v)),
        new(SettingKeys.WindShiftMinTrueWindSpeed, 5, 0, 20, s => s.WindShiftMinTrueWindSpeed, (s, v) => s.SetWindShiftMinTrueWindSpeedAsync(v)),
        new(SettingKeys.AnchorTideSafetyMargin, 0.5, 0, 20, s => s.AnchorTideSafetyMargin, (s, v) => s.SetAnchorTideSafetyMarginAsync(v)),
        new(SettingKeys.AnchorTideHorizonHours, 24, 1, 168, s => s.AnchorTideHorizonHours, (s, v) => s.SetAnchorTideHorizonHoursAsync(v)),
        new(SettingKeys.AnchorIncompleteAlarmMinutes, 5, 1, 60, s => s.AnchorIncompleteAlarmMinutes, (s, v) => s.SetAnchorIncompleteAlarmMinutesAsync(v)),
        new(SettingKeys.AnchorAutoRadiusSafetyMargin, 5, 0, 20, s => s.AnchorAutoRadiusSafetyMargin, (s, v) => s.SetAnchorAutoRadiusSafetyMarginAsync(v)),
        new(SettingKeys.AnchorChainLengthMeters, 0, 0, 300, s => s.AnchorChainLengthMeters, (s, v) => s.SetAnchorChainLengthMetersAsync(v)),
        new(SettingKeys.DeadmanTimeoutMinutes, 0, 0, 120, s => s.DeadmanTimeoutMinutes, (s, v) => s.SetDeadmanTimeoutMinutesAsync(v)),
        new(SettingKeys.DeadmanNightMinutes, 15, 0, 120, s => s.DeadmanNightMinutes, (s, v) => s.SetDeadmanNightMinutesAsync(v)),
        new(SettingKeys.SnoozeDurationMinutes, 10, 1, 120, s => s.SnoozeDurationMinutes, (s, v) => s.SetSnoozeDurationMinutesAsync((int)v), IsWhole: true),
        new(SettingKeys.OwnCogVectorMinutes, 10, 1, 60, s => s.OwnCogVectorMinutes, (s, v) => s.SetOwnCogVectorMinutesAsync(v)),
        new(SettingKeys.AisCogVectorMinutes, 10, 1, 60, s => s.AisCogVectorMinutes, (s, v) => s.SetAisCogVectorMinutesAsync(v)),
        new(SettingKeys.AisInactiveMinutes, 10, 1, 240, s => s.AisInactiveMinutes, (s, v) => s.SetAisInactiveMinutesAsync(v)),
        new(SettingKeys.AisRemoveMinutes, 30, 1, 240, s => s.AisRemoveMinutes, (s, v) => s.SetAisRemoveMinutesAsync(v),
            Given: [(SettingKeys.AisInactiveMinutes, "1")]),
        new(SettingKeys.DistanceRingsBaseNm, 0.5, 0.05, 50, s => s.DistanceRingsBaseNm, (s, v) => s.SetDistanceRingsBaseNmAsync(v)),
        new(SettingKeys.DistanceRingsCount, 4, 1, 8, s => s.DistanceRingsCount, (s, v) => s.SetDistanceRingsCountAsync((int)v), IsWhole: true),
        new(SettingKeys.RadarRangeRingsCount, 4, 1, 8, s => s.RadarRangeRingsCount, (s, v) => s.SetRadarRangeRingsCountAsync((int)v), IsWhole: true),
        new(SettingKeys.RadarBearingCorrection, 0, -180, 180, s => s.RadarBearingCorrectionDeg, (s, v) => s.SetRadarBearingCorrectionDegAsync(v)),
        new(SettingKeys.ArrivalCircleMeters, 50, 5, 1000, s => s.ArrivalCircleMeters, (s, v) => s.SetArrivalCircleMetersAsync(v)),
    ];

    public static IEnumerable<Func<string>> Keys() => Cases.Select(c => (Func<string>)(() => c.Key));

    private static IEnumerable<(double Entered, double Held)> Entries(Case c) =>
    [
        (double.NaN, c.Default),
        (double.PositiveInfinity, c.Default),
        (double.NegativeInfinity, c.Default),
        (-100_000, c.Min),
        (100_000, c.Max),
    ];

    [Test]
    [MethodDataSource(nameof(Keys))]
    public async Task AStoredValue_IsHeldToTheRange(string key)
    {
        var c = Cases.Single(x => x.Key == key);
        foreach (var (entered, held) in Entries(c))
        {
            var kv = new InMemoryKv();
            foreach (var (other, value) in c.Given) await kv.SetAsync(other, value);
            await kv.SetAsync(key, entered.ToString(CultureInfo.InvariantCulture));
            var settings = SettingsServiceFactory.Create(kv);

            await settings.InitializeAsync();

            await Assert.That(c.Get(settings)).IsEqualTo(held).Because($"stored {entered}");
        }
    }

    [Test]
    public async Task AHighAlarmLimit_IsNotLowered()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.DepthAlarmThreshold, "60");
        await kv.SetAsync(SettingKeys.CpaSailingArea, "custom");
        await kv.SetAsync(SettingKeys.CpaAlarmNm, "6");
        var settings = SettingsServiceFactory.Create(kv);

        await settings.InitializeAsync();

        await Assert.That((settings.DepthAlarmThreshold, settings.CpaAlarmNm)).IsEqualTo((60.0, 6.0));
    }

    [Test]
    [MethodDataSource(nameof(Keys))]
    public async Task ASetValue_IsHeldToTheRange(string key)
    {
        var c = Cases.Single(x => x.Key == key);
        // A whole number has no NaN to hand over.
        foreach (var (entered, held) in Entries(c).Where(e => !c.IsWhole || double.IsFinite(e.Entered)))
        {
            var kv = new InMemoryKv();
            foreach (var (other, value) in c.Given) await kv.SetAsync(other, value);
            var settings = SettingsServiceFactory.Create(kv);
            await settings.InitializeAsync();

            await c.Set(settings, entered);

            await Assert.That(c.Get(settings)).IsEqualTo(held).Because($"set to {entered}");
        }
    }

    [Test]
    [Arguments("NaN|NaN|5")]
    [Arguments("NaN|2|5")]
    [Arguments("1|NaN|5")]
    [Arguments("1|2|Infinity")]
    [Arguments("Infinity|2|5")]
    public async Task AStoredMapView_WithAPartThatIsNotFinite_IsNoView(string stored)
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.MapView, stored);
        var settings = SettingsServiceFactory.Create(kv);

        await settings.InitializeAsync();

        await Assert.That((settings.MapViewLat, settings.MapViewLon, settings.MapViewZoom))
            .IsEqualTo(((double?)null, (double?)null, (int?)null));
    }
}
