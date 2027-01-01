using System.Runtime.CompilerServices;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class AppSettingsServiceTests
{
    [Test]
    public async Task SeveralAlarmRules_AreSwitchedWithOneSaveAndOneEvent()
    {
        var kv = new RecordingKv();
        var svc = SettingsServiceFactory.Create(kv);
        int events = 0;
        svc.OnSettingsChanged += () => events++;

        await svc.SetAlarmRulesDisabledAsync([" shallow ", "CPA", ""], disabled: true);

        await Assert.That(svc.DisabledAlarmRules).IsEquivalentTo(new HashSet<string> { "SHALLOW", "CPA" });
        await Assert.That((kv.Writes.Count, events)).IsEqualTo((1, 1));

        await svc.SetAlarmRulesDisabledAsync(["CPA", "SHALLOW"], disabled: true);
        await svc.SetAlarmRulesDisabledAsync([], disabled: false);

        await Assert.That((kv.Writes.Count, events)).IsEqualTo((1, 1));
    }

    // A German device writes a decimal comma; storage must not depend on it.
    [Test, TUnit.Core.Executors.Culture("de-DE")]
    public async Task EverySetting_IsKeptAcrossAReload()
    {
        var kv = new InMemoryKv();
        var writer = await LoadAsync(kv);
        List<Func<AppSettingsService, Task>> kept = [];
        List<Func<AppSettingsService, Task>> writes = [];
        void Keeps<T>(Func<AppSettingsService, T, Task> set, Func<AppSettingsService, T> read, T value,
            [CallerArgumentExpression(nameof(read))] string name = "")
        {
            writes.Add(s => set(s, value));
            kept.Add(async s => await Assert.That(read(s)).IsEqualTo(value).Because(name));
        }

        Keeps((s, v) => s.SetNightModeAsync(v), s => s.NightMode, true);
        Keeps((s, v) => s.SetNightModeAutoAsync(v), s => s.NightModeAuto, true);
        Keeps((s, _) => s.MarkChartsSeededAsync(), s => s.ChartsSeeded, true);
        Keeps((s, v) => s.SetThemeAsync(v), s => s.Theme, "light");
        Keeps((s, v) => s.SetWindHeroModeAsync(v), s => s.WindHeroMode, WindReference.True);
        Keeps((s, v) => s.SetMapOrientationAsync(v), s => s.MapOrientation, "course");
        Keeps((s, v) => s.SetShipOrientationSourceAsync(v), s => s.ShipOrientationSource, "cogTrue");
        Keeps((s, v) => s.SetFollowBoatAsync(v), s => s.FollowBoat, false);
        Keeps((s, v) => s.SetFollowLookAheadPercentAsync(v), s => s.FollowLookAheadPercent, 35);
        Keeps((s, v) => s.SetFollowResumeSecondsAsync(v), s => s.FollowResumeSeconds, 30);
        Keeps((s, v) => s.SetLaylinesVisibleAsync(v), s => s.LaylinesVisible, true);
        Keeps((s, v) => s.SetShipLinesVisibleAsync(v), s => s.ShipLinesVisible, false);
        Keeps((s, v) => s.SetServerTrackVisibleAsync(v), s => s.ServerTrackVisible, false);
        Keeps((s, v) => s.SetServerTrackWithinBoundsAsync(v), s => s.ServerTrackWithinBounds, false);
        Keeps((s, v) => s.SetAtonsVisibleAsync(v), s => s.AtonsVisible, false);
        Keeps((s, v) => s.SetAisLabelsVisibleAsync(v), s => s.AisLabelsVisible, false);
        Keeps((s, v) => s.SetRainRadarOpacityAsync(v), s => s.RainRadarOpacity, 0.7);
        Keeps((s, v) => s.SetChartContrastPercentAsync(v), s => s.ChartContrastPercent, 120);
        Keeps((s, v) => s.SetChartSaturationPercentAsync(v), s => s.ChartSaturationPercent, 130);
        Keeps((s, v) => s.SetChartBrightnessPercentAsync(v), s => s.ChartBrightnessPercent, 90);
        Keeps((s, v) => s.SetChartUpscaleEnabledAsync(v), s => s.ChartUpscaleEnabled, false);
        Keeps((s, v) => s.SetChartUpscaleLevelsAsync(v), s => s.ChartUpscaleLevels, 3);
        Keeps((s, v) => s.SetVectorBaseTileUrlAsync(v), s => s.VectorBaseTileUrl, "https://tiles.example/{z}/{x}/{y}.pbf");
        Keeps((s, v) => s.SetCpaWarnAudibleAsync(v), s => s.CpaWarnAudible, true);
        Keeps((s, v) => s.SetDepthAlarmThresholdAsync(v), s => s.DepthAlarmThreshold, 5.5);
        Keeps((s, v) => s.SetWindShiftAlarmThresholdAsync(v), s => s.WindShiftAlarmThreshold, 20.25);
        Keeps((s, v) => s.SetWindShiftLookbackMinutesAsync(v), s => s.WindShiftLookbackMinutes, 2.25);
        Keeps((s, v) => s.SetWindShiftMinTrueWindSpeedAsync(v), s => s.WindShiftMinTrueWindSpeed, 7.5);
        Keeps((s, v) => s.SetAnchorTideSafetyMarginAsync(v), s => s.AnchorTideSafetyMargin, 0.75);
        Keeps((s, v) => s.SetAnchorTideHorizonHoursAsync(v), s => s.AnchorTideHorizonHours, 48);
        Keeps((s, v) => s.SetAnchorIncompleteAlarmMinutesAsync(v), s => s.AnchorIncompleteAlarmMinutes, 8);
        Keeps((s, v) => s.SetAnchorAutoRadiusSafetyMarginAsync(v), s => s.AnchorAutoRadiusSafetyMargin, 7.5);
        Keeps((s, v) => s.SetAnchorChainLengthMetersAsync(v), s => s.AnchorChainLengthMeters, 45);
        Keeps((s, v) => s.SetDeadmanTimeoutMinutesAsync(v), s => s.DeadmanTimeoutMinutes, 30.25);
        Keeps((s, v) => s.SetDeadmanNightMinutesAsync(v), s => s.DeadmanNightMinutes, 12.75);
        Keeps((s, v) => s.SetSnoozeDurationMinutesAsync(v), s => s.SnoozeDurationMinutes, 15);
        Keeps((s, v) => s.SetBigTypeAsync(v), s => s.BigType, true);
        Keeps((s, v) => s.SetPositionFormatAsync(v), s => s.PositionFormat, CoordinateFormat.Dms);
        Keeps((s, v) => s.SetChartThemeAsync(v), s => s.ChartTheme, ChartThemeChoice.HighContrast);
        Keeps((s, v) => s.SetUnitsAsync(v), s => s.Units, UnitChoice.ImperialUk);
        Keeps((s, v) => s.SetExpandAllHudAsync(v), s => s.ExpandAllHud, true);
        Keeps((s, v) => s.SetSailingModeAsync(v), s => s.SailingMode, "race");
        Keeps((s, v) => s.SetOwnVesselTypeAsync(v), s => s.OwnVesselType, Colregs.VesselType.Power);
        Keeps((s, v) => s.SetKeepScreenAwakeAsync(v), s => s.KeepScreenAwake, false);
        Keeps((s, v) => s.SetServerSideApproachAlarmsAsync(v), s => s.ServerSideApproachAlarms, false);
        Keeps((s, v) => s.SetUseServerCollisionAlertsAsync(v), s => s.UseServerCollisionAlerts, false);
        Keeps((s, v) => s.SetShowKeyboardHintsAsync(v), s => s.ShowKeyboardHints, true);
        Keeps((s, v) => s.SetShowAutopilotHudAsync(v), s => s.ShowAutopilotHud, true);
        Keeps((s, v) => s.SetShowRadarHudAsync(v), s => s.ShowRadarHud, true);
        Keeps((s, v) => s.SetShowWeatherHudAsync(v), s => s.ShowWeatherHud, false);
        Keeps((s, v) => s.SetRouteForecastLabelsAsync(v), s => s.RouteForecastLabels, false);
        Keeps((s, v) => s.SetWindForecastVisibleAsync(v), s => s.WindForecastVisible, true);
        Keeps((s, v) => s.SetTidalCurrentVisibleAsync(v), s => s.TidalCurrentVisible, true);
        Keeps((s, v) => s.SetShowDefaultHudAsync(v), s => s.ShowDefaultHud, false);
        Keeps((s, v) => s.SetOwnCogVectorMinutesAsync(v), s => s.OwnCogVectorMinutes, 25);
        Keeps((s, v) => s.SetAisCogVectorMinutesAsync(v), s => s.AisCogVectorMinutes, 5);
        Keeps((s, v) => s.SetAisInactiveMinutesAsync(v), s => s.AisInactiveMinutes, 12);
        Keeps((s, v) => s.SetAisRemoveMinutesAsync(v), s => s.AisRemoveMinutes, 45);
        Keeps((s, v) => s.SetTideVisibleAsync(v), s => s.TideVisible, false);
        Keeps((s, v) => s.SetDistanceRingsEnabledAsync(v), s => s.DistanceRingsEnabled, true);
        Keeps((s, v) => s.SetDistanceRingsBaseNmAsync(v), s => s.DistanceRingsBaseNm, 0.25);
        Keeps((s, v) => s.SetDistanceRingsCountAsync(v), s => s.DistanceRingsCount, 6);
        Keeps((s, v) => s.SetRadarRangeRingsEnabledAsync(v), s => s.RadarRangeRingsEnabled, false);
        Keeps((s, v) => s.SetRadarRangeRingsCountAsync(v), s => s.RadarRangeRingsCount, 2);
        Keeps((s, v) => s.SetRadarUseWireBearingAsync(v), s => s.RadarUseWireBearing, true);
        Keeps((s, v) => s.SetRadarClutterFilterAsync(v), s => s.RadarClutterFilter, true);
        Keeps((s, v) => s.SetRadarBearingCorrectionDegAsync(v), s => s.RadarBearingCorrectionDeg, 5.5);
        Keeps((s, v) => s.SetPreferMagneticHeadingAsync(v), s => s.PreferMagneticHeading, true);
        Keeps((s, v) => s.SetAutoAdvanceWaypointsAsync(v), s => s.AutoAdvanceWaypoints, false);
        Keeps((s, v) => s.SetArrivalCircleMetersAsync(v), s => s.ArrivalCircleMeters, 120.5);
        Keeps((s, v) => s.SetCogReadoutSourceAsync(v), s => s.CogReadoutSource, "magneticSmoothed");
        Keeps((s, v) => s.SetOwnCogVectorSourceAsync(v), s => s.OwnCogVectorSource, "trueSmoothed");
        Keeps((s, v) => s.SetStandaloneModeAsync(v), s => s.StandaloneMode, true);
        Keeps((s, v) => s.SetStandaloneServerUrlAsync(v), s => s.StandaloneServerUrl, "http://boat.local:3000");
        Keeps((s, v) => s.SetRememberSessionAsync(v), s => s.RememberSession, false);
        Keeps((s, v) => s.SetRememberPasswordAsync(v), s => s.RememberPassword, true);
        Keeps((s, v) => s.SetStoredUsernameAsync(v), s => s.StoredUsername, "skipper");
        Keeps((s, v) => s.SetSidebarCollapsedAsync(v), s => s.SidebarCollapsed, true);
        Keeps((s, v) => s.SetEnabledRoutesAsync(v.Split(' ')), s => string.Join(' ', s.EnabledRouteIds), "r1");
        Keeps((s, v) => s.SetEnabledChartsAsync(v.Split(' ')), s => string.Join(' ', s.EnabledChartIds.Order()), "osm seamap");
        Keeps((s, v) => s.SetQuickBarChartsAsync(v.Split(' ')), s => string.Join(' ', s.QuickBarChartIds.Order()), "a b c");
        Keeps((s, v) => s.SetChartOrderAsync(v.Split(' ')), s => string.Join(' ', s.ChartOrder), "base seamap harbour");
        Keeps((s, v) => s.SetMapViewAsync(v.Item1, v.Item2, v.Item3), s => (s.MapViewLat!.Value, s.MapViewLon!.Value, s.MapViewZoom!.Value),
            (47.5231, -122.6402, 14));

        foreach (var write in writes) await write(writer);
        var reader = await LoadAsync(kv);

        foreach (var check in kept) await check(reader);
        // The course readout's source says the course preference too.
        await Assert.That(reader.PreferMagneticCourse).IsTrue();
        await Assert.That((kv.Values[SettingKeys.DepthAlarmThreshold], kv.Values[SettingKeys.MapView]))
            .IsEqualTo(("5.5", "47.5231|-122.6402|14"));
    }

    [Test]
    public async Task ASetOfIds_ReplacesTheOneBefore()
    {
        var svc = await LoadAsync(new InMemoryKv());

        foreach (string[] ids in (string[][])[["a", "b"], ["c"]])
        {
            await svc.SetEnabledChartsAsync(ids);
            await svc.SetQuickBarChartsAsync(ids);
            await svc.SetChartOrderAsync(ids);
            await svc.SetEnabledRoutesAsync(ids);
        }

        foreach (var held in (IEnumerable<string>[])[svc.EnabledChartIds, svc.QuickBarChartIds, svc.ChartOrder, svc.EnabledRouteIds])
            await Assert.That(held).IsEquivalentTo(["c"]);
    }

    [Test]
    public async Task AChartOrderSetBeforeTheStart_IsNotListedTwice()
    {
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.SetChartOrderAsync(["base", "seamap"]);

        await svc.InitializeAsync();

        await Assert.That(svc.ChartOrder).IsEquivalentTo(["base", "seamap"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Defaults_WhenStorageEmpty()
    {
        var svc = await LoadAsync(new InMemoryKv());

        await Assert.That(svc.NightMode).IsFalse();
        await Assert.That(svc.Theme).IsEqualTo("system");
        await Assert.That(svc.ChartTheme).IsEqualTo(ChartThemeChoice.SameAsApp);
        await Assert.That(svc.PositionFormat).IsEqualTo(CoordinateFormat.Ddm);
        await Assert.That(svc.SailingMode).IsEqualTo("cruise");
        await Assert.That(svc.MapOrientation).IsEqualTo("north");
        await Assert.That(svc.FollowBoat).IsTrue();
        await Assert.That(svc.LaylinesVisible).IsFalse();
        await Assert.That((svc.MapViewLat, svc.MapViewLon, svc.MapViewZoom))
            .IsEqualTo(((double?)null, (double?)null, (int?)null));
        await Assert.That(svc.ChartsSeeded).IsFalse();
        await Assert.That(svc.ChartOrder).IsEmpty();
        await Assert.That(svc.EnabledMarinePois).IsEmpty();
        // Past a chart's native zoom no tile is asked for, and the chart
        // would go blank without the upscale.
        await Assert.That(svc.ChartUpscaleEnabled).IsTrue();
        await Assert.That(svc.ChartUpscaleLevels).IsEqualTo(OnaPlotter.Utilities.ChartUpscale.DefaultLevels);
        await Assert.That(svc.RainRadarOpacity).IsEqualTo(0.5);
        await Assert.That(svc.RadarBearingCorrectionDeg).IsEqualTo(0.0);
        await Assert.That(svc.DistanceRingsEnabled).IsFalse();
        await Assert.That(svc.DistanceRingsBaseNm).IsEqualTo(0.5);
        await Assert.That(svc.DistanceRingsCount).IsEqualTo(4);
        await Assert.That(svc.AnchorChainLengthMeters).IsEqualTo(0.0);
        await Assert.That(svc.AnchorIncompleteAlarmMinutes).IsEqualTo(5);
        // A plotter that sleeps in the middle of a watch, an approach or a
        // waypoint nobody watches: each is switched off by choice only.
        await Assert.That(svc.KeepScreenAwake).IsTrue();
        await Assert.That(svc.ServerSideApproachAlarms).IsTrue();
        await Assert.That(svc.UseServerCollisionAlerts).IsTrue();
        await Assert.That(svc.AutoAdvanceWaypoints).IsTrue();
        // Few false alarms: 2 m of water, 30 degrees of wind shift.
        await Assert.That(svc.DepthAlarmThreshold).IsEqualTo(2.0);
        await Assert.That(svc.WindShiftAlarmThreshold).IsEqualTo(30.0);
        // The Coastal sailing area, its warning silent.
        await Assert.That(svc.CpaSailingArea).IsEqualTo(OnaPlotter.Utilities.CpaSailingArea.Coastal);
        await Assert.That(svc.CpaZoneSet).IsEqualTo(OnaPlotter.Utilities.CpaZones.Coastal);
        await Assert.That((svc.CpaAlarmNm, svc.TcpaAlarmMin, svc.CpaWarnNm, svc.TcpaWarnMin))
            .IsEqualTo((0.25, 6.0, 0.5, 12.0));
        await Assert.That(svc.CpaWarnAudible).IsFalse();
    }

    [Test]
    public async Task EachListedTrackChoice_SurvivesAStoreAndALoad()
    {
        var kv = new InMemoryKv();
        var writer = SettingsServiceFactory.Create(kv);
        foreach (var (duration, _) in TrackChoices.Durations)
        {
            await writer.SetServerTrackDurationAsync(duration);
            var reader = SettingsServiceFactory.Create(kv);
            await reader.InitializeAsync();
            await Assert.That(reader.ServerTrackDuration).IsEqualTo(duration);
        }
        foreach (var (resolution, _) in TrackChoices.Resolutions)
        {
            await writer.SetServerTrackResolutionAsync(resolution);
            var reader = SettingsServiceFactory.Create(kv);
            await reader.InitializeAsync();
            await Assert.That(reader.ServerTrackResolution).IsEqualTo(resolution);
        }
    }

    [Test]
    public async Task AnUnknownTrackChoice_BecomesTheDefault()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.ServerTrackDuration, "2d");
        await kv.SetAsync(SettingKeys.ServerTrackResolution, "2m");

        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await Assert.That((svc.ServerTrackDuration, svc.ServerTrackResolution))
            .IsEqualTo((SettingDefaults.ServerTrackDuration, SettingDefaults.ServerTrackResolution));
    }

    [Test]
    public async Task ThePassword_IsKeptForItsServerOnly()
    {
        var kv = new InMemoryKv();
        var before = SettingsServiceFactory.Create(kv);
        await before.InitializeAsync();
        await before.SetStoredPasswordAsync("http://boat.local:3000", "pass  word ");

        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.StoredPasswordFor("http://boat.local:3000")).IsEqualTo("pass  word ");
        await Assert.That(svc.StoredPasswordFor("http://boat.local:300")).IsEqualTo("");
        await Assert.That(svc.StoredPasswordFor("http://other.local:3000")).IsEqualTo("");

        await svc.SetRememberPasswordAsync(false);
        await Assert.That(svc.StoredPasswordFor("http://boat.local:3000")).IsEqualTo("");
        await Assert.That(kv.Values[SettingKeys.StandalonePassword]).IsEqualTo("");
    }

    // Stored by a build that kept no server with it: whose it is, nobody knows.
    [Test]
    public async Task APasswordWithoutItsServer_IsForgotten()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.RememberPassword, "true");
        await kv.SetAsync("standalonePassword.v1", "pwd");
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That(kv.Values.Values).DoesNotContain("pwd");
        await Assert.That(svc.RememberPassword).IsTrue();
    }

    [Test]
    public async Task InitializeAsync_FiresOnSettingsChangedOnce()
    {
        // DI singletons that construct BEFORE InitializeAsync runs
        // (SignalKBaseUrl is the canonical example) subscribe to
        // OnSettingsChanged and re-evaluate their cached state when it
        // fires. Without a fan-out at the end of init, a stored
        // StandaloneMode + StandaloneServerUrl never reaches the WS
        // pipeline on startup - the helm has to toggle the switch to
        // force a Set*Async fan-out before the URL takes effect.
        var kv = new InMemoryKv();
        await kv.SetAsync("standaloneMode.v1", "true");
        await kv.SetAsync("standaloneServerUrl.v1", "http://openplotter.local:3000");
        var svc = SettingsServiceFactory.Create(kv);
        int fired = 0;
        svc.OnSettingsChanged += () => fired++;

        await svc.InitializeAsync();

        await Assert.That(fired).IsEqualTo(1);
        await Assert.That(svc.StandaloneMode).IsTrue();
        await Assert.That(svc.StandaloneServerUrl).IsEqualTo("http://openplotter.local:3000");
    }

    [Test]
    public async Task InitializeAsync_SecondCallDoesNotRefire()
    {
        // The double-init guard short-circuits the second call entirely;
        // a second fan-out would surprise subscribers that paid the
        // first-load cost and don't expect a second pass on a no-op.
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        int fired = 0;
        svc.OnSettingsChanged += () => fired++;

        await svc.InitializeAsync();

        await Assert.That(fired).IsEqualTo(0);
    }

    [Test]
    public async Task ARadarBearingCorrection_IsHeldToHalfATurnEitherWay()
    {
        var svc = await LoadAsync(new InMemoryKv());

        await svc.SetRadarBearingCorrectionDegAsync(720);
        await Assert.That(svc.RadarBearingCorrectionDeg).IsEqualTo(180.0);

        await svc.SetRadarBearingCorrectionDegAsync(-720);
        await Assert.That(svc.RadarBearingCorrectionDeg).IsEqualTo(-180.0);
    }

    [Test]
    [Arguments(0.0, 0.05, "0.05")]
    [Arguments(1.5, 0.95, "0.95")]
    public async Task SetRainRadarOpacity_ClampsAndStores(double set, double clamped, string stored)
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetRainRadarOpacityAsync(set);
        await Assert.That(svc.RainRadarOpacity).IsEqualTo(clamped);
        await Assert.That(await kv.GetAsync("weatherOverlayOpacity.v1")).IsEqualTo(stored);
    }

    // A comma or garbage is no number: the default, not a figure ten times off.
    [Test]
    public async Task AStoredNumberThatIsNone_LoadsAsTheDefault()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.CpaSailingArea, "custom");
        await kv.SetAsync(SettingKeys.CpaAlarmNm, "0.42");
        await kv.SetAsync(SettingKeys.TcpaAlarmMin, "12,5");
        await kv.SetAsync(SettingKeys.WindShiftAlarmThreshold, "garbage");
        await kv.SetAsync(SettingKeys.RainRadarOpacity, "banana");

        var svc = await LoadAsync(kv);

        await Assert.That(svc.CpaAlarmNm).IsEqualTo(0.42);
        await Assert.That(svc.TcpaAlarmMin).IsEqualTo(6.0);
        await Assert.That(svc.WindShiftAlarmThreshold).IsEqualTo(30.0);
        await Assert.That(svc.RainRadarOpacity).IsEqualTo(0.5);
    }

    // The map, the toolbar and the server link redraw on this event.
    [Test]
    public async Task TheHelmsChanges_AreAnnounced()
    {
        var svc = await LoadAsync(new InMemoryKv());
        int events = 0;
        svc.OnSettingsChanged += () => events++;
        Func<Task>[] changes =
        [
            () => svc.SetNightModeAsync(true),
            () => svc.SetDepthAlarmThresholdAsync(6),
            () => svc.SetRainRadarOpacityAsync(0.7),
            () => svc.SetQuickBarChartsAsync(["a"]),
            () => svc.SetWindHeroModeAsync(WindReference.True),
            () => svc.SetMapOrientationAsync("course"),
            () => svc.SetAtonsVisibleAsync(false),
            () => svc.SetChartUpscaleEnabledAsync(false),
            () => svc.SetChartUpscaleLevelsAsync(3),
        ];

        for (int i = 0; i < changes.Length; i++)
        {
            await changes[i]();
            await Assert.That(events).IsEqualTo(i + 1).Because($"change {i}");
        }
    }

    // Builds up to v0.15 listed the vector base map by a switch and kept a
    // choice of it quietly while the switch was off.
    [Test]
    [Arguments("true", true, true)]
    [Arguments("true", false, false)]
    [Arguments("false", true, false)]
    [Arguments("false", false, false)]
    [Arguments(null, true, false)]
    [Arguments(null, false, false)]
    public async Task An_Older_Builds_Vector_Base_Map_Stays_Only_Where_It_Was_Drawn(string? oldSwitch, bool chosen, bool drawn)
    {
        var kv = new InMemoryKv();
        await SaveAsOlderBuildAsync(kv, oldSwitch, chosen);

        // The update, and a start after it.
        for (int start = 0; start < 2; start++)
        {
            var svc = await LoadAsync(kv);
            await Assert.That(svc.EnabledChartIds).IsEquivalentTo(drawn ? new[] { "osm", "osm-vector" } : ["osm"]);
            await Assert.That(svc.QuickBarChartIds.Contains("osm-vector")).IsEqualTo(oldSwitch == "true");
            await Assert.That(svc.ChartOrder).IsEquivalentTo(["osm-vector", "osm"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        }
        // An older build finds its switch as it was.
        await Assert.That(await kv.GetAsync(SettingKeys.VectorBaseSwitch)).IsEqualTo(oldSwitch);
    }

    [Test]
    [Arguments("true", true)]
    [Arguments("true", false)]
    [Arguments("false", true)]
    [Arguments("false", false)]
    [Arguments(null, true)]
    [Arguments(null, false)]
    public async Task The_Vector_Base_Map_Chosen_Now_Stays_Through_An_Older_Build_Until_Switched_Off_There(string? oldSwitch, bool chosen)
    {
        var kv = new InMemoryKv();
        await SaveAsOlderBuildAsync(kv, oldSwitch, chosen);
        var svc = await LoadAsync(kv);
        await svc.SetEnabledChartsAsync(["osm", "osm-vector"]);
        await svc.SetQuickBarChartsAsync(["osm", "osm-vector"]);

        await Assert.That((await LoadAsync(kv)).EnabledChartIds).Contains("osm-vector");
        // An older build draws it too.
        await Assert.That(await kv.GetAsync(SettingKeys.VectorBaseSwitch)).IsEqualTo("true");

        // There its switch goes off, the choice stays saved, and Ona is updated again.
        await kv.SetAsync(SettingKeys.VectorBaseSwitch, "false");
        var updated = await LoadAsync(kv);
        await Assert.That(updated.EnabledChartIds).IsEquivalentTo(["osm"]);
        await Assert.That(updated.QuickBarChartIds).IsEquivalentTo(["osm"]);
    }

    private static async Task SaveAsOlderBuildAsync(InMemoryKv kv, string? oldSwitch, bool chosen)
    {
        if (oldSwitch is not null) await kv.SetAsync(SettingKeys.VectorBaseSwitch, oldSwitch);
        await kv.SetAsync(SettingKeys.EnabledChartIds, chosen ? "osm\nosm-vector" : "osm");
        // Its chip stays when the map is switched off by it.
        await kv.SetAsync(SettingKeys.QuickBarChartIds, "osm\nosm-vector");
        await kv.SetAsync(SettingKeys.ChartOrder, "osm-vector\nosm");
    }

    private static async Task<AppSettingsService> LoadAsync(InMemoryKv kv)
    {
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        return svc;
    }

    // As after the helm cleared it: no entry, not one empty id.
    [Test]
    public async Task AnEmptyStoredList_IsEmpty()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.EnabledChartIds, "");

        var svc = await LoadAsync(kv);

        await Assert.That(svc.EnabledChartIds).IsEmpty();
    }

    [Test]
    public async Task Theme_GarbageFallsBackToSystem()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.Theme, "banana");
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.Theme).IsEqualTo("system");
    }

    [Test]
    public async Task ANegativeChainLength_IsNone()
    {
        var svc = await LoadAsync(new InMemoryKv());

        await svc.SetAnchorChainLengthMetersAsync(-10);

        await Assert.That(svc.AnchorChainLengthMeters).IsEqualTo(0.0);
    }

    // === Marine POI categories ===

    [Test]
    public async Task MarinePoi_EveryCategory_IsReadBackAfterAReload()
    {
        foreach (var category in Enum.GetValues<MarinePoiCategory>())
        {
            var kv = new InMemoryKv();
            var svc = SettingsServiceFactory.Create(kv);
            await svc.InitializeAsync();
            await svc.SetMarinePoiAsync(category, true);

            var reloaded = SettingsServiceFactory.Create(kv);
            await reloaded.InitializeAsync();

            await Assert.That(reloaded.EnabledMarinePois).IsEquivalentTo([category]).Because(category.ToString());
        }
    }

    // Whoever keeps the set compares references (IMarinePoiSettings).
    [Test]
    public async Task MarinePoi_TheSetIsReplacedAtAChange_AndKeptOtherwise()
    {
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        var none = svc.EnabledMarinePois;

        await svc.SetMarinePoiAsync(MarinePoiCategory.Fuel, true);
        var fuel = svc.EnabledMarinePois;
        await svc.SetMarinePoiAsync(MarinePoiCategory.Fuel, true);

        await Assert.That(none).IsEmpty();
        await Assert.That(fuel).IsEquivalentTo([MarinePoiCategory.Fuel]);
        await Assert.That(svc.EnabledMarinePois).IsSameReferenceAs(fuel);
        await svc.SetMarinePoiAsync(MarinePoiCategory.Fuel, false);
        await Assert.That(svc.EnabledMarinePois).IsEmpty();
        await Assert.That(fuel.Count).IsEqualTo(1);
    }

    // === Crow's Nest types ===

    [Test]
    public async Task CrowsNest_EveryType_IsReadBackAfterAReload()
    {
        foreach (var type in Enum.GetValues<CrowsNestType>())
        {
            var kv = new InMemoryKv();
            var svc = SettingsServiceFactory.Create(kv);
            await svc.InitializeAsync();
            await svc.SetCrowsNestAsync(type, true);

            var reloaded = SettingsServiceFactory.Create(kv);
            await reloaded.InitializeAsync();

            await Assert.That(reloaded.EnabledCrowsNest).IsEquivalentTo([type]).Because(type.ToString());
        }
    }

    // Whoever keeps the set compares references (ICrowsNestSettings).
    [Test]
    public async Task CrowsNest_TheSetIsReplacedAtAChange_AndKeptOtherwise()
    {
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        var none = svc.EnabledCrowsNest;

        await svc.SetCrowsNestAsync(CrowsNestType.Lock, true);
        var locks = svc.EnabledCrowsNest;
        await svc.SetCrowsNestAsync(CrowsNestType.Lock, true);

        await Assert.That(none).IsEmpty();
        await Assert.That(svc.EnabledCrowsNest).IsSameReferenceAs(locks);
        await svc.SetCrowsNestAsync(CrowsNestType.Lock, false);
        await Assert.That(svc.EnabledCrowsNest).IsEmpty();
    }

    // --- Stored values are held to the same range as the setters ------------

    [Test]
    [Arguments("999", 60.0)]
    [Arguments("0", 1.0)]
    [Arguments("-5", 1.0)]
    [Arguments("NaN", 10.0)]
    [Arguments("25", 25.0)]
    public async Task CogVectorMinutes_StoredOutOfRange_LoadClamped(string stored, double expected)
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.OwnCogVectorMinutes, stored);
        await kv.SetAsync(SettingKeys.AisCogVectorMinutes, stored);
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.OwnCogVectorMinutes).IsEqualTo(expected);
        await Assert.That(svc.AisCogVectorMinutes).IsEqualTo(expected);
    }

    [Test]
    [Arguments("500", 120)]
    [Arguments("0", 1)]
    [Arguments("-3", 1)]
    [Arguments("15", 15)]
    [Arguments("2.9", 2)]
    public async Task SnoozeDuration_StoredOutOfRange_LoadClamped(string stored, int expected)
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.SnoozeDurationMinutes, stored);
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.SnoozeDurationMinutes).IsEqualTo(expected);
    }

    [Test]
    public async Task NonNegativeSettings_StoredNegative_LoadAsZero()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.WindShiftMinTrueWindSpeed, "-4");
        await kv.SetAsync(SettingKeys.AnchorAutoRadiusSafetyMargin, "-1");
        await kv.SetAsync(SettingKeys.AnchorChainLengthMeters, "-20");
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.WindShiftMinTrueWindSpeed).IsEqualTo(0.0);
        await Assert.That(svc.AnchorAutoRadiusSafetyMargin).IsEqualTo(0.0);
        await Assert.That(svc.AnchorChainLengthMeters).IsEqualTo(0.0);
    }

    [Test]
    public async Task RainRadarOpacity_StoredOutOfRange_LoadClampedToTheSliderRange()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.RainRadarOpacity, "12.5");
        var high = SettingsServiceFactory.Create(kv);
        await high.InitializeAsync();

        await kv.SetAsync(SettingKeys.RainRadarOpacity, "-1");
        var low = SettingsServiceFactory.Create(kv);
        await low.InitializeAsync();

        await Assert.That(high.RainRadarOpacity).IsEqualTo(OnaPlotter.Utilities.RainRadarOpacity.MaxFraction);
        await Assert.That(low.RainRadarOpacity).IsEqualTo(OnaPlotter.Utilities.RainRadarOpacity.MinFraction);
    }

    [Test]
    public async Task DistanceAndRangeRings_StoredNonFinite_LoadAsUsableValues()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.DistanceRingsBaseNm, "NaN");
        await kv.SetAsync(SettingKeys.DistanceRingsCount, "NaN");
        await kv.SetAsync(SettingKeys.RadarRangeRingsCount, "NaN");
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.DistanceRingsBaseNm).IsEqualTo(0.5);
        await Assert.That(svc.DistanceRingsCount).IsEqualTo(4);
        await Assert.That(svc.RadarRangeRingsCount).IsEqualTo(4);
    }

    // --- Sailing mode ----------------------------------------------

    [Test]
    [Arguments("Race")]
    [Arguments("fishing")]
    [Arguments("")]
    public async Task SailingMode_RejectsUnknownValues_FallsBackToCruise(string input)
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetSailingModeAsync(input);

        await Assert.That(svc.SailingMode).IsEqualTo("cruise");
    }

    [Test]
    public async Task SailingMode_MalformedStoredValue_FallsBackToCruise()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.SailingMode, "supersail3000");
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.SailingMode).IsEqualTo("cruise");
    }

    [Test]
    public async Task ChartOrder_Dedupes_And_Drops_Empty()
    {
        // Defensive: a reorder path with duplicates or a stray empty id
        // would otherwise persist garbage. Dedupe on write so reload is
        // deterministic.
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();

        await svc.SetChartOrderAsync(["a", "b", "a", "", "c", "b"]);

        await Assert.That(svc.ChartOrder.Count).IsEqualTo(3);
        await Assert.That(svc.ChartOrder[0]).IsEqualTo("a");
        await Assert.That(svc.ChartOrder[1]).IsEqualTo("b");
        await Assert.That(svc.ChartOrder[2]).IsEqualTo("c");
    }

    // A caller may hand in a list made lazily from the one held.
    [Test]
    public async Task AListMadeFromTheOneHeld_KeepsWhatItHeld()
    {
        var svc = await LoadAsync(new InMemoryKv());

        foreach (var id in (string[])["a", "b", "c"])
        {
            await svc.SetChartOrderAsync(svc.ChartOrder.Append(id));
            await svc.SetEnabledChartsAsync(svc.EnabledChartIds.Append(id));
            await svc.SetQuickBarChartsAsync(svc.QuickBarChartIds.Append(id));
        }

        await Assert.That(svc.ChartOrder).IsEquivalentTo(["a", "b", "c"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(svc.EnabledChartIds).IsEquivalentTo(["a", "b", "c"]);
        await Assert.That(svc.QuickBarChartIds).IsEquivalentTo(["a", "b", "c"]);
    }

    // --- MapView persistence ------------------------------------------

    [Test]
    public async Task MapView_SomeTurnsRoundTheWorld_OpensThereAgain()
    {
        var kv = new InMemoryKv();
        await SettingsServiceFactory.Create(kv).SetMapViewAsync(10, 179 + 720, 8);

        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await Assert.That((svc.MapViewLat, svc.MapViewLon)).IsEqualTo((10, 179));
    }

    // --- Large-screen first-run Big screen mode ------------------------

    [Test]
    public async Task ApplyLargeScreenFirstRunDefaults_OnHelmScreenFirstRun_TurnsBigTypeOn()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.ApplyLargeScreenFirstRunDefaultsAsync(isLargeTouchScreen: true);

        await Assert.That(svc.BigType).IsTrue();
        await Assert.That(await kv.GetAsync("bigType.v1")).IsEqualTo("true");
    }

    [Test]
    public async Task ApplyLargeScreenFirstRunDefaults_OnOtherScreens_IsNoOp()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.ApplyLargeScreenFirstRunDefaultsAsync(isLargeTouchScreen: false);

        await Assert.That(svc.BigType).IsFalse();
        await Assert.That(await kv.GetAsync("bigType.v1")).IsNull();
    }

    [Test]
    public async Task ApplyLargeScreenFirstRunDefaults_RespectsStoredFalse()
    {
        // The helm switched Big screen mode off on the 24" screen; the
        // next visit must not switch it back on.
        var kv = new InMemoryKv();
        await kv.SetAsync("bigType.v1", "false");
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.ApplyLargeScreenFirstRunDefaultsAsync(isLargeTouchScreen: true);

        await Assert.That(svc.BigType).IsFalse();
    }

    [Test]
    public async Task ApplyLargeScreenFirstRunDefaults_AfterToggleInSession_IsNoOp()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await svc.SetBigTypeAsync(false);

        await svc.ApplyLargeScreenFirstRunDefaultsAsync(isLargeTouchScreen: true);

        await Assert.That(svc.BigType).IsFalse();
    }

    // --- Mobile first-run sidebar default ----------------------------

    [Test]
    public async Task ApplyMobileFirstRunDefaults_OnPhoneFirstRun_CollapsesAndPersists()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.ApplyMobileFirstRunDefaultsAsync(collapseRail: true);

        await Assert.That(svc.SidebarCollapsed).IsTrue();
        await Assert.That(await kv.GetAsync("sidebarCollapsed.v1")).IsEqualTo("true");
    }

    [Test]
    public async Task ApplyMobileFirstRunDefaults_OnDesktopFirstRun_LeavesExpanded()
    {
        // Same fresh-init flow but collapseRail=false: should be a no-op so
        // the desktop user lands in the expanded rail.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.ApplyMobileFirstRunDefaultsAsync(collapseRail: false);

        await Assert.That(svc.SidebarCollapsed).IsFalse();
        await Assert.That(await kv.GetAsync("sidebarCollapsed.v1")).IsNull();
    }

    [Test]
    public async Task ApplyMobileFirstRunDefaults_RespectsExplicitFalse()
    {
        // Helm has previously expanded the rail on phone (stored false).
        // The mobile auto-default must not flip it back to collapsed -
        // explicit user choice wins.
        var kv = new InMemoryKv();
        await kv.SetAsync("sidebarCollapsed.v1", "false");
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.ApplyMobileFirstRunDefaultsAsync(collapseRail: true);

        await Assert.That(svc.SidebarCollapsed).IsFalse();
        await Assert.That(await kv.GetAsync("sidebarCollapsed.v1")).IsEqualTo("false");
    }

    [Test]
    public async Task ApplyMobileFirstRunDefaults_RespectsExplicitTrue()
    {
        // Symmetric counterpart: stored true stays true regardless of
        // viewport hint.
        var kv = new InMemoryKv();
        await kv.SetAsync("sidebarCollapsed.v1", "true");
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.ApplyMobileFirstRunDefaultsAsync(collapseRail: false);

        await Assert.That(svc.SidebarCollapsed).IsTrue();
        await Assert.That(await kv.GetAsync("sidebarCollapsed.v1")).IsEqualTo("true");
    }

    [Test]
    public async Task ApplyMobileFirstRunDefaults_IsIdempotent()
    {
        // Calling twice on phone width must not re-fire OnSettingsChanged
        // or re-write the same value - the second call sees the
        // explicit flag now true and bails out.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        int fires = 0;
        svc.OnSettingsChanged += () => fires++;

        await svc.ApplyMobileFirstRunDefaultsAsync(collapseRail: true);
        await svc.ApplyMobileFirstRunDefaultsAsync(collapseRail: true);

        await Assert.That(svc.SidebarCollapsed).IsTrue();
        await Assert.That(fires).IsEqualTo(1);
    }

    [Test]
    public async Task SetSidebarCollapsed_StampsExplicit_BlocksLaterMobileDefault()
    {
        // User toggled the rail manually (explicit). A later
        // ApplyMobileFirstRunDefaults must not overwrite it, even
        // though the stored value happens to match what the auto-
        // default would set.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetSidebarCollapsedAsync(false);
        await svc.ApplyMobileFirstRunDefaultsAsync(collapseRail: true);

        await Assert.That(svc.SidebarCollapsed).IsFalse();
    }

    // --- QuickBarChartIds: independent of EnabledChartIds ---

    [Test]
    public async Task QuickBarChartIds_PresentKey_LoadsAsIs_EvenIfDifferentFromEnabled()
    {
        // The quick bar is independent of the enabled charts.
        // A user who removed a chart from the quick bar but kept it
        // enabled overall must see that choice respected on next load.
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.EnabledChartIds, "OSM\nOpenSeaMap\nCustomChart");
        await kv.SetAsync("quickBarChartIds.v1", "OSM");

        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.QuickBarChartIds.Count).IsEqualTo(1);
        await Assert.That(svc.QuickBarChartIds.Contains("OSM")).IsTrue();
    }

    [Test]
    [Arguments("true", WindReference.True)]
    [Arguments("apparent", WindReference.Apparent)]
    [Arguments("relative", WindReference.Apparent)]
    public async Task WindHeroMode_IsReadFromItsStoredText(string stored, WindReference reference)
    {
        var kv = new InMemoryKv();
        kv.Values[SettingKeys.WindHeroMode] = stored;
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.WindHeroMode).IsEqualTo(reference);
    }

    [Test]
    public async Task SetHarborMode_NotPersisted_FreshLoadResets()
    {
        // Documented invariant: Harbour mode is in-memory only because
        // a forgotten Harbour mode silently riding into open water
        // would silence collision alarms on the next session. Pin it
        // so a "make Harbour mode persistent like everything else"
        // refactor breaks here loudly, prompting the auditor to
        // re-justify the change.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetHarborModeAsync(true);
        await Assert.That(svc.HarborMode).IsTrue();
        await Assert.That(await kv.GetAsync("harborMode")).IsNull();
        await Assert.That(await kv.GetAsync("harborMode.v1")).IsNull();

        // Fresh load -> back to default false.
        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.HarborMode).IsFalse();
    }

    [Test]
    public async Task SetHarborMode_Unchanged_DoesNotFire()
    {
        // Idempotency on the no-op path: setting Harbour mode to its
        // current value must not fire OnSettingsChanged. Without the
        // early-return guard, every NoOp tap would cascade through
        // every settings subscriber for nothing.
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        int fires = 0;
        svc.OnSettingsChanged += () => fires++;

        await svc.SetHarborModeAsync(false);   // already default
        await Assert.That(fires).IsEqualTo(0);

        await svc.SetHarborModeAsync(true);
        await Assert.That(fires).IsEqualTo(1);

        // Setting again to the same value - no second fire.
        await svc.SetHarborModeAsync(true);
        await Assert.That(fires).IsEqualTo(1);
    }

    [Test]
    public async Task SetSnoozeDurationMinutes_ClampsInputs()
    {
        // The setter clamps to [1, 120]. Zero would snooze forever;
        // a runaway high value (negative cosmic-ray flip on a wire)
        // would silence an alarm for days after a reload.
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        // Below floor.
        await svc.SetSnoozeDurationMinutesAsync(0);
        await Assert.That(svc.SnoozeDurationMinutes).IsEqualTo(1);
        await svc.SetSnoozeDurationMinutesAsync(-5);
        await Assert.That(svc.SnoozeDurationMinutes).IsEqualTo(1);

        // Above ceiling.
        await svc.SetSnoozeDurationMinutesAsync(9999);
        await Assert.That(svc.SnoozeDurationMinutes).IsEqualTo(120);

        // Inside the band - accepted as-is.
        await svc.SetSnoozeDurationMinutesAsync(15);
        await Assert.That(svc.SnoozeDurationMinutes).IsEqualTo(15);
    }

    [Test]
    public async Task AnIncompleteAnchorAlarm_IsHeldBetweenAMinuteAndAnHour()
    {
        var svc = await LoadAsync(new InMemoryKv());

        await svc.SetAnchorIncompleteAlarmMinutesAsync(0);
        await Assert.That(svc.AnchorIncompleteAlarmMinutes).IsEqualTo(1);
        await svc.SetAnchorIncompleteAlarmMinutesAsync(500);
        await Assert.That(svc.AnchorIncompleteAlarmMinutes).IsEqualTo(60);
        await svc.SetAnchorIncompleteAlarmMinutesAsync(double.NaN);
        await Assert.That(svc.AnchorIncompleteAlarmMinutes).IsEqualTo(5);
    }

    // What a helm switched off stays off only while the key stays the same.
    [Test]
    public async Task AlarmChoices_AreStoredUnderTheirKeys()
    {
        var kv = new InMemoryKv();
        var svc = await LoadAsync(kv);

        await svc.SetServerSideApproachAlarmsAsync(false);
        await svc.SetUseServerCollisionAlertsAsync(false);

        await Assert.That((kv.Values["serverSideApproachAlarms.v1"], kv.Values["useServerCollisionAlerts.v1"]))
            .IsEqualTo(("false", "false"));
    }

    [Test]
    [Arguments("power", Colregs.VesselType.Power)]
    [Arguments("sail", Colregs.VesselType.Sail)]
    [Arguments("hovercraft", Colregs.VesselType.Sail)]
    public async Task OwnVesselType_Is_Read_From_Its_Stored_Text(string stored, Colregs.VesselType expected)
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.OwnVesselType, stored);
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.OwnVesselType).IsEqualTo(expected);
    }

    [Test]
    [Arguments(ChartThemeChoice.SameAsApp, "app")]
    [Arguments(ChartThemeChoice.Dark, "dark")]
    [Arguments(ChartThemeChoice.Light, "light")]
    [Arguments(ChartThemeChoice.HighContrast, "high-contrast")]
    public async Task ChartTheme_Is_Stored_By_Name_And_Kept(ChartThemeChoice choice, string stored)
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.ChartTheme).IsEqualTo(ChartThemeChoice.SameAsApp);

        await svc.SetChartThemeAsync(choice);

        await Assert.That(await kv.GetAsync(SettingKeys.ChartTheme)).IsEqualTo(stored);
        var next = SettingsServiceFactory.Create(kv);
        await next.InitializeAsync();
        await Assert.That(next.ChartTheme).IsEqualTo(choice);
    }

    [Test]
    public async Task ChartTheme_Of_An_Unknown_Text_Is_The_Apps()
    {
        var kv = new InMemoryKv();
        await kv.SetAsync(SettingKeys.ChartTheme, "sepia");
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.ChartTheme).IsEqualTo(ChartThemeChoice.SameAsApp);
    }

    // --- Storage that fails ------------------------------------------

    // Storage switched off (private browsing) and a tab that is closing.
    public static IEnumerable<Func<Func<Exception>>> StorageFailures()
    {
        yield return () => () => new Microsoft.JSInterop.JSException("storage disabled");
        yield return () => () => new Microsoft.JSInterop.JSDisconnectedException("tab closing");
    }

    [Test]
    [MethodDataSource(nameof(StorageFailures))]
    public async Task StorageThatFails_LeavesDefaults_AndKeepsWhatTheHelmSetsForTheSession(Func<Exception> failure)
    {
        var svc = SettingsServiceFactory.Create(new FailingKv(failure));
        await svc.InitializeAsync();
        await Assert.That(svc.NightMode).IsFalse();
        await Assert.That(svc.DepthAlarmThreshold).IsEqualTo(2.0);

        await svc.SetNightModeAsync(true);

        await Assert.That(svc.NightMode).IsTrue();
    }

    [Test]
    [MethodDataSource(nameof(StorageFailures))]
    public async Task AnOldPasswordThatCannotBeRemoved_DoesNotStopTheStart(Func<Exception> failure)
    {
        var kv = new FailingKv(failure);
        kv.Values[SettingKeys.LegacyStandalonePassword] = "pwd";
        kv.Values[SettingKeys.NightMode] = "true";
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That(svc.NightMode).IsTrue();
    }

    [Test]
    public async Task TwoStartsAtOnce_ReadTheStorageOnce()
    {
        var kv = new HeldKv();
        var svc = SettingsServiceFactory.Create(kv);
        int started = 0;
        svc.OnSettingsChanged += () => started++;

        var first = svc.InitializeAsync();
        var second = svc.InitializeAsync();
        kv.Release.SetResult();
        await Task.WhenAll(first, second);

        await Assert.That(kv.Reads).IsEqualTo(1);
        await Assert.That(started).IsEqualTo(1);
    }

    [Test]
    public async Task SwitchedOffAlarms_StayOffAfterAReload()
    {
        var kv = new InMemoryKv();
        await SettingsServiceFactory.Create(kv).SetAlarmRulesDisabledAsync(["SHALLOW", "CPA"], disabled: true);

        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.DisabledAlarmRules).IsEquivalentTo(new HashSet<string> { "SHALLOW", "CPA" });
    }

    [Test]
    [Arguments("north|8|5")]
    [Arguments("47|east|5")]
    [Arguments("47|8|near")]
    [Arguments("-91|8|5")]
    [Arguments("47|-541|5")]
    [Arguments("47|541|5")]
    [Arguments("47|8|-1")]
    [Arguments("47|8|26")]
    [Arguments("47|NaN|5")]
    [Arguments("not-a-tuple")]
    public async Task AStoredViewThatIsNone_IsNotOpened(string stored)
    {
        var kv = new InMemoryKv();
        kv.Values[SettingKeys.MapView] = stored;
        var svc = SettingsServiceFactory.Create(kv);

        await svc.InitializeAsync();

        await Assert.That((svc.MapViewLat, svc.MapViewLon, svc.MapViewZoom))
            .IsEqualTo(((double?)null, (double?)null, (int?)null));
    }

    [Test]
    [Arguments("https://Boat.local/admin", "https://boat.local:443")]
    [Arguments("http://boat.local", "http://boat.local:80")]
    [Arguments(" http://boat.local:3000/ ", "http://boat.local:3000")]
    [Arguments("ftp://boat.local", "")]
    [Arguments("boat local", "")]
    [Arguments("", "")]
    public async Task AServerAddress_IsStoredAsSchemeHostAndPort(string typed, string stored)
    {
        var svc = SettingsServiceFactory.Create(new InMemoryKv());

        await svc.SetStandaloneServerUrlAsync(typed);

        await Assert.That(svc.StandaloneServerUrl).IsEqualTo(stored);
    }

    [Test]
    public async Task MarkManualNightToggleAsync_PersistsTheSunCluster()
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await svc.MarkManualNightToggleAsync(sunCluster: "day");
        await Assert.That(svc.LastManualNightOverrideSunCluster).IsEqualTo("day");

        var svc2 = SettingsServiceFactory.Create(kv);
        await svc2.InitializeAsync();
        await Assert.That(svc2.LastManualNightOverrideSunCluster).IsEqualTo("day");

        // Cluster transition simulated: clearing the override must
        // null the persisted cluster so a fresh load doesn't reapply
        // a stale suppression.
        await svc2.ClearManualNightOverrideAsync();
        var svc3 = SettingsServiceFactory.Create(kv);
        await svc3.InitializeAsync();
        await Assert.That(svc3.LastManualNightOverrideSunCluster).IsNull();
    }

    // --- Chart upscale -----------------------------------------------

    [Test]
    [Arguments(-5, 0, "0")]
    [Arguments(99, 5, "5")]
    public async Task SetChartUpscaleLevels_ClampsAndStores(int set, int clamped, string stored)
    {
        var kv = new InMemoryKv();
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await svc.SetChartUpscaleLevelsAsync(set);

        await Assert.That(svc.ChartUpscaleLevels).IsEqualTo(clamped);
        await Assert.That(await kv.GetAsync("chartUpscaleLevels.v1")).IsEqualTo(stored);
    }

    [Test]
    [Arguments("-5", 0)]
    [Arguments("0", 0)]
    [Arguments("3", 3)]
    [Arguments("5", 5)]
    [Arguments("6", 5)]
    [Arguments("2.7", 2)]           // truncates toward zero
    [Arguments("-2.7", 0)]
    [Arguments("1e308", 5)]         // finite, past any integer
    [Arguments("-1e308", 0)]
    // No finite number: the default, not 0, which would switch the
    // overzoom off for a helm who has it on.
    [Arguments("NaN", OnaPlotter.Utilities.ChartUpscale.DefaultLevels)]
    [Arguments("Infinity", OnaPlotter.Utilities.ChartUpscale.DefaultLevels)]
    [Arguments("banana", OnaPlotter.Utilities.ChartUpscale.DefaultLevels)]
    [Arguments("2,5", OnaPlotter.Utilities.ChartUpscale.DefaultLevels)]
    public async Task ChartUpscaleLevels_StoredValue_LoadsClamped(
        string stored, int expected)
    {
        // Feeds literal localStorage values through the InitializeAsync
        // load path: truncation first, the range's clamp beside it.
        var kv = new InMemoryKv();
        await kv.SetAsync("chartUpscaleLevels.v1", stored);
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.ChartUpscaleLevels).IsEqualTo(expected);
    }

    [Test]
    [Arguments("false")]
    [Arguments("True")]
    [Arguments(" true")]
    [Arguments("1")]
    [Arguments("")]
    public async Task AnyStoredTextButTrue_IsOff(string stored)
    {
        var kv = new InMemoryKv();
        await kv.SetAsync("chartUpscaleEnabled.v1", stored);
        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();
        await Assert.That(svc.ChartUpscaleEnabled).IsFalse();
    }

    [Test]
    public async Task DistanceRingsCount_ClampsToOneEightOnSet()
    {
        // Defence against a UI binding that lets a typed-in 0 / 99 /
        // negative slip past the input's min/max attribute. The
        // setter is the canonical clamp - the input is just a hint.
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        await svc.SetDistanceRingsCountAsync(0);
        await Assert.That(svc.DistanceRingsCount).IsEqualTo(1);
        await svc.SetDistanceRingsCountAsync(-5);
        await Assert.That(svc.DistanceRingsCount).IsEqualTo(1);
        await svc.SetDistanceRingsCountAsync(42);
        await Assert.That(svc.DistanceRingsCount).IsEqualTo(8);
    }

    [Test]
    public async Task DistanceRingsBaseNm_ClampsAndRejectsNonFinite()
    {
        // Out-of-range and non-finite values would either disable
        // the rings via the radius-collapse path (0 / negative) or
        // paint outside any reasonable chart (huge). Pin to the
        // supported band on set so a corrupted bind can't degrade
        // the feature silently.
        var svc = SettingsServiceFactory.Create(new InMemoryKv());
        await svc.InitializeAsync();
        await svc.SetDistanceRingsBaseNmAsync(0.0);
        await Assert.That(svc.DistanceRingsBaseNm).IsEqualTo(0.05);
        await svc.SetDistanceRingsBaseNmAsync(-3.0);
        await Assert.That(svc.DistanceRingsBaseNm).IsEqualTo(0.05);
        await svc.SetDistanceRingsBaseNmAsync(9999.0);
        await Assert.That(svc.DistanceRingsBaseNm).IsEqualTo(50.0);
        await svc.SetDistanceRingsBaseNmAsync(double.NaN);
        await Assert.That(svc.DistanceRingsBaseNm).IsEqualTo(0.5);
    }

    [Test]
    public async Task DistanceRings_GarbagePersistedFalls_BackToDefaults()
    {
        // localStorage corruption / locale drift on an older build:
        // base stored with a comma, count stored as garbage. Loader
        // must fall back to the declared defaults rather than land
        // on NaN / zero that would silently disable the feature.
        var kv = new InMemoryKv();
        await kv.SetAsync("distanceRingsBaseNm.v1", "0,5");        // comma locale
        await kv.SetAsync("distanceRingsCount.v1", "banana");      // garbage
        await kv.SetAsync("distanceRingsEnabled.v1", "true");

        var svc = SettingsServiceFactory.Create(kv);
        await svc.InitializeAsync();

        await Assert.That(svc.DistanceRingsEnabled).IsTrue();
        await Assert.That(svc.DistanceRingsBaseNm).IsEqualTo(0.5);
        await Assert.That(svc.DistanceRingsCount).IsEqualTo(4);
    }

    /// <summary>Gives what was put in it, and fails at everything else.</summary>
    private sealed class FailingKv(Func<Exception> failure) : InMemoryKv
    {
        public override Task<string?> GetAsync(string key, CancellationToken ct = default) =>
            Values.TryGetValue(key, out var value) ? Task.FromResult<string?>(value) : throw failure();

        public override Task SetAsync(string key, string value, CancellationToken ct = default) => throw failure();

        public override Task RemoveAsync(string key, CancellationToken ct = default) => throw failure();
    }

    /// <summary>Answers the read of all settings when the test says.</summary>
    private sealed class HeldKv : IKeyValueStore
    {
        public TaskCompletionSource Release { get; } = new();
        public int Reads { get; private set; }

        public async Task<string?[]> GetManyAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
        {
            Reads++;
            await Release.Task;
            return new string?[keys.Count];
        }

        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task SetAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
    }
}
