using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Shared IAppSettings stub for alarm-rule + service tests. Mutable
/// property setters so each test can customise the values it cares
/// about without redeclaring the interface surface. The no-op
/// Set*Async methods and empty OnSettingsChanged keep the interface
/// satisfied; tests that care about persistence or change
/// notification roll their own test double.
/// </summary>
internal sealed class FakeSettings : IAppSettings
{
    public bool NightMode { get; set; }
    public bool NightModeAuto { get; set; }
    public DateTime? LastManualNightToggleUtc { get; set; }
    public string? LastManualNightOverrideSunCluster { get; set; }
    public bool ChartsSeeded { get; set; }
    public string Theme { get; set; } = "dark";
    public string WindHeroMode { get; set; } = "apparent";
    public string MapOrientation { get; set; } = "north";
    public string ShipOrientationSource { get; set; } = "headingTrue";
    public bool FollowBoat { get; set; } = true;
    public bool LaylinesVisible { get; set; }
    public bool ShipLinesVisible { get; set; } = true;
    public bool ServerTrackVisible { get; set; } = true;
    public string ServerTrackDuration { get; set; } = "all";
    public string ServerTrackResolution { get; set; } = "15m";
    public bool ServerTrackWithinBounds { get; set; } = true;
    public bool RadarRangeRingsEnabled { get; set; } = true;
    public int RadarRangeRingsCount { get; set; } = 4;
    public bool DistanceRingsEnabled { get; set; } = false;
    public double DistanceRingsBaseNm { get; set; } = 0.5;
    public int DistanceRingsCount { get; set; } = 4;
    public bool RadarUseWireBearing { get; set; } = false;
    public bool RadarClutterFilter { get; set; } = false;
    public double RadarBearingCorrectionDeg { get; set; } = 0.0;
    public bool TideVisible { get; set; } = true;
    public bool AtonsVisible { get; set; } = true;
    public bool AisLabelsVisible { get; set; } = true;
    public bool ChartUpscaleEnabled { get; set; }
    public int ChartUpscaleLevels { get; set; } = 2;
    public double WeatherOverlayOpacity { get; set; } = 0.5;
    public int ChartContrastPercent { get; set; } = 100;
    public int ChartSaturationPercent { get; set; } = 100;
    public int ChartBrightnessPercent { get; set; } = 100;
    public bool HarborMode { get; set; }
    public bool SidebarCollapsed { get; set; }
    public double DepthAlarmThreshold { get; set; } = 3.0;
    // CPA: the Coastal preset, as in production. The numbers count only
    // with CpaSailingArea = Custom.
    public CpaSailingArea CpaSailingArea { get; set; } = CpaSailingArea.Coastal;
    public double CpaAlarmNm { get; set; } = 0.25;
    public double TcpaAlarmMin { get; set; } = 6.0;
    public double CpaWarnNm { get; set; } = 0.5;
    public double TcpaWarnMin { get; set; } = 12.0;
    public CpaZones.ZoneSet CpaZoneSet
        => CpaZones.ForArea(CpaSailingArea, CpaWarnNm, TcpaWarnMin, CpaAlarmNm, TcpaAlarmMin);
    public bool CpaWarnAudible { get; set; }
    public bool CpaModelNoticePending { get; set; }
    public double WindShiftAlarmThreshold { get; set; } = 15.0;
    public double WindShiftLookbackMinutes { get; set; } = 5.0;
    public double WindShiftMinTrueWindSpeed { get; set; } = 3.0;
    public double AnchorTideSafetyMargin { get; set; } = 1.0;
    public double AnchorTideHorizonHours { get; set; } = 24.0;
    public double AnchorIncompleteAlarmMinutes { get; set; } = 5.0;
    public double AnchorAutoRadiusSafetyMargin { get; set; } = 5.0;
    public double ManualAnchorRadiusMeters { get; set; } = 30.0;
    public double AnchorChainLengthMeters { get; set; } = 0.0;
    public double DeadmanTimeoutMinutes { get; set; } = 0.0;
    public double DeadmanNightMinutes { get; set; } = 15.0;
    public int SnoozeDurationMinutes { get; set; } = 10;
    public bool BigType { get; set; } = false;
    public bool ExpandAllHud { get; set; } = false;
    public string SailingMode { get; set; } = "cruise";
    public string OwnVesselType { get; set; } = "power";
    public bool KeepScreenAwake { get; set; } = true;
    // Production's default, so a test that does not think about the setting
    // runs what the helm runs.
    public bool ServerSideApproachAlarms { get; set; } = true;
    public bool UseServerCollisionAlerts { get; set; } = true;
    public bool ShowKeyboardHints { get; set; } = false;
    public bool ShowAutopilotHud { get; set; } = false;
    public bool ShowRadarHud { get; set; } = false;
    public bool ShowWeatherHud { get; set; } = true;
    public bool RouteForecastLabels { get; set; } = true;
    public bool ShowDefaultHud { get; set; } = true;
    public double OwnCogVectorMinutes { get; set; } = 10.0;
    public double AisCogVectorMinutes { get; set; } = 10.0;
    public double AisInactiveMinutes { get; set; } = 5.0;
    public double AisRemoveMinutes { get; set; } = 10.0;
    public bool PreferMagneticHeading { get; set; } = false;
    public bool PreferMagneticCourse { get; set; } = false;
    public bool AutoAdvanceWaypoints { get; set; } = true;
    public double ArrivalCircleMeters { get; set; } = 50.0;
    public string CogReadoutSource { get; set; } =
        OnaPlotter.Utilities.CogSourceResolver.DefaultSetting;
    public string OwnCogVectorSource { get; set; } =
        OnaPlotter.Utilities.CogSourceResolver.DefaultSetting;
    public bool MarinePoiFuelEnabled { get; set; } = false;
    public bool MarinePoiMarinaEnabled { get; set; } = false;
    public bool MarinePoiHarbourEnabled { get; set; } = false;
    public bool MarinePoiMooringEnabled { get; set; } = false;
    public bool MarinePoiSlipwayEnabled { get; set; } = false;
    public bool MarinePoiPierEnabled { get; set; } = false;
    public bool MarinePoiChandleryEnabled { get; set; } = false;
    public bool MarinePoiDrinkingWaterEnabled { get; set; } = false;
    public bool MarinePoiPumpOutEnabled { get; set; } = false;
    public IReadOnlySet<string> EnabledChartIds { get; set; } = new HashSet<string>();
    public IReadOnlySet<string> EnabledRouteIds { get; set; } = new HashSet<string>();
    public IReadOnlySet<string> QuickBarChartIds => new HashSet<string>();
    public IReadOnlyList<string> ChartOrder { get; private set; } = [];
    // Mutable backing so tests can pre-seed disabled rules; kept as
    // a HashSet because IReadOnlySet contains is what the production
    // AlarmManager.Evaluate path calls.
    public HashSet<string> DisabledAlarmRulesSet { get; } = new(StringComparer.Ordinal);
    public IReadOnlySet<string> DisabledAlarmRules => DisabledAlarmRulesSet;
    public double? MapViewLat { get; set; }
    public double? MapViewLon { get; set; }
    public int? MapViewZoom { get; set; }

    // Real event so SignalKBaseUrl + other settings-watchers can be
    // exercised in tests by calling InvokeOnSettingsChanged. The
    // production AppSettingsService fires this from every Set*Async;
    // FakeSettings doesn't auto-fire from its property setters (tests
    // commonly mutate them inline before the SUT's first read), so
    // drive the wire explicitly when a test needs to.
    public event Action? OnSettingsChanged;
    public void InvokeOnSettingsChanged() => OnSettingsChanged?.Invoke();

    public Task InitializeAsync() => Task.CompletedTask;
    public Task SetNightModeAsync(bool v) => Task.CompletedTask;
    public Task MarkManualNightToggleAsync(string? sunCluster)
    {
        LastManualNightToggleUtc = DateTime.UtcNow;
        LastManualNightOverrideSunCluster = sunCluster switch
        {
            "day" or "night" => sunCluster,
            _ => null,
        };
        return Task.CompletedTask;
    }
    public Task ClearManualNightOverrideAsync()
    {
        LastManualNightOverrideSunCluster = null;
        return Task.CompletedTask;
    }
    /// <summary>Marking the charts seeded fails with this.</summary>
    public Exception? ChartsSeededFault { get; set; }
    public Task MarkChartsSeededAsync()
    {
        if (ChartsSeededFault is { } fault) return Task.FromException(fault);
        ChartsSeeded = true;
        return Task.CompletedTask;
    }
    public Task SetNightModeAutoAsync(bool v) => Task.CompletedTask;
    public Task SetThemeAsync(string v) => Task.CompletedTask;
    public Task SetWindHeroModeAsync(string v) { WindHeroMode = v; return Task.CompletedTask; }
    public Task SetMapOrientationAsync(string v) => Task.CompletedTask;
    public Task SetShipOrientationSourceAsync(string v) { ShipOrientationSource = v; return Task.CompletedTask; }
    public Task SetFollowBoatAsync(bool v) => Task.CompletedTask;
    public Task SetLaylinesVisibleAsync(bool v) { LaylinesVisible = v; return Task.CompletedTask; }
    public Task SetShipLinesVisibleAsync(bool v) { ShipLinesVisible = v; return Task.CompletedTask; }
    public Task SetServerTrackVisibleAsync(bool v) { ServerTrackVisible = v; return Task.CompletedTask; }
    public Task SetServerTrackDurationAsync(string v) { ServerTrackDuration = v; return Task.CompletedTask; }
    public Task SetServerTrackResolutionAsync(string v) { ServerTrackResolution = v; return Task.CompletedTask; }
    public Task SetServerTrackWithinBoundsAsync(bool v) { ServerTrackWithinBounds = v; return Task.CompletedTask; }
    public Task SetRadarRangeRingsEnabledAsync(bool v) { RadarRangeRingsEnabled = v; return Task.CompletedTask; }
    public Task SetRadarRangeRingsCountAsync(int v) { RadarRangeRingsCount = v; return Task.CompletedTask; }
    public Task SetDistanceRingsEnabledAsync(bool v) { DistanceRingsEnabled = v; return Task.CompletedTask; }
    public Task SetDistanceRingsBaseNmAsync(double v) { DistanceRingsBaseNm = v; return Task.CompletedTask; }
    public Task SetDistanceRingsCountAsync(int v) { DistanceRingsCount = v; return Task.CompletedTask; }
    public Task SetRadarUseWireBearingAsync(bool v) { RadarUseWireBearing = v; return Task.CompletedTask; }
    public Task SetRadarClutterFilterAsync(bool v) { RadarClutterFilter = v; return Task.CompletedTask; }
    public Task SetRadarBearingCorrectionDegAsync(double v) { RadarBearingCorrectionDeg = v; return Task.CompletedTask; }
    public Task SetTideVisibleAsync(bool v) { TideVisible = v; return Task.CompletedTask; }
    public Task SetSidebarCollapsedAsync(bool v) { SidebarCollapsed = v; return Task.CompletedTask; }
    public Task SetAtonsVisibleAsync(bool v) { AtonsVisible = v; return Task.CompletedTask; }
    public Task SetAisLabelsVisibleAsync(bool v) { AisLabelsVisible = v; return Task.CompletedTask; }
    public Task SetChartUpscaleEnabledAsync(bool v) { ChartUpscaleEnabled = v; return Task.CompletedTask; }
    public Task SetChartUpscaleLevelsAsync(int v) { ChartUpscaleLevels = v; return Task.CompletedTask; }
    public Task SetWeatherOverlayOpacityAsync(double v) { WeatherOverlayOpacity = v; return Task.CompletedTask; }
    public Task SetChartContrastPercentAsync(int v) { ChartContrastPercent = v; return Task.CompletedTask; }
    public Task SetChartSaturationPercentAsync(int v) { ChartSaturationPercent = v; return Task.CompletedTask; }
    public Task SetChartBrightnessPercentAsync(int v) { ChartBrightnessPercent = v; return Task.CompletedTask; }
    public Task SetHarborModeAsync(bool v) { HarborMode = v; return Task.CompletedTask; }
    public Task ApplyMobileFirstRunDefaultsAsync(bool collapseRail)
    {
        if (collapseRail) SidebarCollapsed = true;
        return Task.CompletedTask;
    }
    public Task ApplyLargeScreenFirstRunDefaultsAsync(bool isLargeTouchScreen) => Task.CompletedTask;
    public Task SetDepthAlarmThresholdAsync(double v) => Task.CompletedTask;
    public Task SetCpaSailingAreaAsync(CpaSailingArea v)
    {
        CpaSailingArea = v;
        if (CpaZones.PresetNumbers(v) is { } p) (CpaWarnNm, TcpaWarnMin, CpaAlarmNm, TcpaAlarmMin) = p;
        return Task.CompletedTask;
    }
    public Task SetCpaAlarmNmAsync(double v) { CpaAlarmNm = v; CpaSailingArea = CpaSailingArea.Custom; return Task.CompletedTask; }
    public Task SetTcpaAlarmMinAsync(double v) { TcpaAlarmMin = v; CpaSailingArea = CpaSailingArea.Custom; return Task.CompletedTask; }
    public Task SetCpaWarnNmAsync(double v) { CpaWarnNm = v; CpaSailingArea = CpaSailingArea.Custom; return Task.CompletedTask; }
    public Task SetTcpaWarnMinAsync(double v) { TcpaWarnMin = v; CpaSailingArea = CpaSailingArea.Custom; return Task.CompletedTask; }
    public Task SetCpaWarnAudibleAsync(bool v) { CpaWarnAudible = v; return Task.CompletedTask; }
    public Task AcknowledgeCpaModelNoticeAsync() { CpaModelNoticePending = false; return Task.CompletedTask; }
    public Task SetWindShiftAlarmThresholdAsync(double v) => Task.CompletedTask;
    public Task SetWindShiftLookbackMinutesAsync(double v) => Task.CompletedTask;
    public Task SetWindShiftMinTrueWindSpeedAsync(double v) { WindShiftMinTrueWindSpeed = v; return Task.CompletedTask; }
    public Task SetAnchorTideSafetyMarginAsync(double v) => Task.CompletedTask;
    public Task SetAnchorTideHorizonHoursAsync(double v) { AnchorTideHorizonHours = v; return Task.CompletedTask; }
    public Task SetAnchorIncompleteAlarmMinutesAsync(double v) { AnchorIncompleteAlarmMinutes = v; return Task.CompletedTask; }
    public Task SetAnchorAutoRadiusSafetyMarginAsync(double v) { AnchorAutoRadiusSafetyMargin = v; return Task.CompletedTask; }
    public Task SetManualAnchorRadiusMetersAsync(double v) { ManualAnchorRadiusMeters = v; return Task.CompletedTask; }
    public Task SetAnchorChainLengthMetersAsync(double v) { AnchorChainLengthMeters = Math.Max(0, v); return Task.CompletedTask; }
    public Task SetDeadmanTimeoutMinutesAsync(double v) { DeadmanTimeoutMinutes = v; return Task.CompletedTask; }
    public Task SetDeadmanNightMinutesAsync(double v) { DeadmanNightMinutes = v; return Task.CompletedTask; }
    public Task SetSnoozeDurationMinutesAsync(int v) { SnoozeDurationMinutes = v; return Task.CompletedTask; }
    public Task SetBigTypeAsync(bool v) { BigType = v; return Task.CompletedTask; }
    public Task SetExpandAllHudAsync(bool v) { ExpandAllHud = v; return Task.CompletedTask; }
    public Task SetSailingModeAsync(string v) => Task.CompletedTask;
    public Task SetOwnVesselTypeAsync(string v) { OwnVesselType = v; return Task.CompletedTask; }
    public Task SetKeepScreenAwakeAsync(bool v) => Task.CompletedTask;
    public Task SetServerSideApproachAlarmsAsync(bool v) => Task.CompletedTask;
    public Task SetUseServerCollisionAlertsAsync(bool v)
    {
        UseServerCollisionAlerts = v;
        return Task.CompletedTask;
    }
    public Task SetShowKeyboardHintsAsync(bool v) { ShowKeyboardHints = v; return Task.CompletedTask; }
    public Task SetShowAutopilotHudAsync(bool v) { ShowAutopilotHud = v; return Task.CompletedTask; }
    public Task SetShowRadarHudAsync(bool v) { ShowRadarHud = v; return Task.CompletedTask; }
    public Task SetShowWeatherHudAsync(bool v) { ShowWeatherHud = v; return Task.CompletedTask; }
    public Task SetRouteForecastLabelsAsync(bool v) { RouteForecastLabels = v; return Task.CompletedTask; }
    public Task SetShowDefaultHudAsync(bool v) { ShowDefaultHud = v; return Task.CompletedTask; }
    public Task SetOwnCogVectorMinutesAsync(double v) { OwnCogVectorMinutes = v; return Task.CompletedTask; }
    public Task SetAisCogVectorMinutesAsync(double v) { AisCogVectorMinutes = v; return Task.CompletedTask; }
    public Task SetAisInactiveMinutesAsync(double v) { AisInactiveMinutes = v; return Task.CompletedTask; }
    public Task SetAisRemoveMinutesAsync(double v) { AisRemoveMinutes = v; return Task.CompletedTask; }
    public Task SetPreferMagneticHeadingAsync(bool v) { PreferMagneticHeading = v; return Task.CompletedTask; }
    public Task SetCogReadoutSourceAsync(string v) { CogReadoutSource = v; return Task.CompletedTask; }
    public Task SetOwnCogVectorSourceAsync(string v) { OwnCogVectorSource = v; return Task.CompletedTask; }
    public Task SetAutoAdvanceWaypointsAsync(bool v) { AutoAdvanceWaypoints = v; return Task.CompletedTask; }
    public Task SetArrivalCircleMetersAsync(double v) { ArrivalCircleMeters = v; return Task.CompletedTask; }
    public Task SetMarinePoiFuelEnabledAsync(bool v) { MarinePoiFuelEnabled = v; return Task.CompletedTask; }
    public Task SetMarinePoiMarinaEnabledAsync(bool v) { MarinePoiMarinaEnabled = v; return Task.CompletedTask; }
    public Task SetMarinePoiHarbourEnabledAsync(bool v) { MarinePoiHarbourEnabled = v; return Task.CompletedTask; }
    public Task SetMarinePoiMooringEnabledAsync(bool v) { MarinePoiMooringEnabled = v; return Task.CompletedTask; }
    public Task SetMarinePoiSlipwayEnabledAsync(bool v) { MarinePoiSlipwayEnabled = v; return Task.CompletedTask; }
    public Task SetMarinePoiPierEnabledAsync(bool v) { MarinePoiPierEnabled = v; return Task.CompletedTask; }
    public Task SetMarinePoiChandleryEnabledAsync(bool v) { MarinePoiChandleryEnabled = v; return Task.CompletedTask; }
    public Task SetMarinePoiDrinkingWaterEnabledAsync(bool v) { MarinePoiDrinkingWaterEnabled = v; return Task.CompletedTask; }
    public Task SetMarinePoiPumpOutEnabledAsync(bool v) { MarinePoiPumpOutEnabled = v; return Task.CompletedTask; }
    public Task SetAlarmRuleDisabledAsync(string title, bool disabled)
    {
        var key = (title ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(key)) return Task.CompletedTask;
        if (disabled) DisabledAlarmRulesSet.Add(key);
        else DisabledAlarmRulesSet.Remove(key);
        return Task.CompletedTask;
    }
    public Task SetMapViewAsync(double lat, double lon, int zoom)
    {
        MapViewLat = lat; MapViewLon = lon; MapViewZoom = zoom;
        return Task.CompletedTask;
    }
    public Task SetEnabledChartsAsync(IEnumerable<string> ids) => Task.CompletedTask;
    public Task SetEnabledRoutesAsync(IEnumerable<string> ids) { EnabledRouteIds = ids.ToHashSet(); return Task.CompletedTask; }
    public Task SetQuickBarChartsAsync(IEnumerable<string> ids) => Task.CompletedTask;
    public Task SetChartOrderAsync(IEnumerable<string> ids) { ChartOrder = [.. ids]; return Task.CompletedTask; }
    public bool StandaloneMode { get; set; }
    public string StandaloneServerUrl { get; set; } = "";
    public Task SetStandaloneModeAsync(bool v) { StandaloneMode = v; return Task.CompletedTask; }
    public Task SetStandaloneServerUrlAsync(string v) { StandaloneServerUrl = v; return Task.CompletedTask; }
    public bool RememberSession { get; set; } = true;
    public bool RememberPassword { get; set; }
    public string StoredUsername { get; set; } = "";
    public string StoredPassword { get; set; } = "";
    public Task SetRememberSessionAsync(bool v) { RememberSession = v; return Task.CompletedTask; }
    public Task SetRememberPasswordAsync(bool v)
    {
        RememberPassword = v;
        // Mirror production behaviour: opt-out wipes the persisted
        // password too. Tests for AuthSession.LogoutAsync rely on
        // this so the in-memory fake matches the real persistence
        // contract.
        if (!v) StoredPassword = "";
        return Task.CompletedTask;
    }
    public Task SetStoredUsernameAsync(string v) { StoredUsername = v ?? ""; return Task.CompletedTask; }
    public Task SetStoredPasswordAsync(string v) { StoredPassword = v ?? ""; return Task.CompletedTask; }

    // The map-engine pair stores what it is given (the boot guard reads
    // its own writes back) and counts the writes, so a test can pin
    // that a plain Leaflet boot writes nothing.
    public OnaPlotter.Services.Js.MapEngineKind MapEngine { get; set; }
    public int MapEngineBootAttempts { get; set; }
    public int MapEngineWrites { get; private set; }
    public Task SetMapEngineAsync(OnaPlotter.Services.Js.MapEngineKind v)
    { MapEngine = v; MapEngineWrites++; return Task.CompletedTask; }
    public Task SetMapEngineQuietAsync(OnaPlotter.Services.Js.MapEngineKind v) => SetMapEngineAsync(v);
    /// <summary>The storage is full: the boot counter is not stored.</summary>
    public bool StorageFull { get; set; }
    public Task<bool> SetMapEngineBootAttemptsAsync(int v)
    {
        if (StorageFull) return Task.FromResult(false);
        MapEngineBootAttempts = Math.Max(0, v);
        MapEngineWrites++;
        return BootAttemptsAnswer;
    }
    /// <summary>What a write of the boot counter resolves to; one that is
    /// pending keeps the writer waiting.</summary>
    public Task<bool> BootAttemptsAnswer { get; set; } = Task.FromResult(true);
}
