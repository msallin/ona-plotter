using OnaPlotter.Engine.Radar;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Settings;

/// <summary>A number setting's default and the range it is held to.</summary>
public readonly record struct NumberRange(double Default, double Min, double Max)
{
    /// <summary>What <paramref name="value"/> counts as: the default when it
    /// is not finite, else the nearest value in the range.</summary>
    public double Hold(double value) => double.IsFinite(value) ? Math.Clamp(value, Min, Max) : Default;
}

/// <summary>
/// The default and limits of every setting, written here only. The settings
/// store, its fields on the pages and the test double read them.
/// </summary>
public static class SettingDefaults
{
    public const bool NightMode = false;
    public const bool NightModeAuto = false;
    public const bool ChartsSeeded = false;
    public const bool FollowBoat = true;
    public const bool LaylinesVisible = false;
    public const bool ShipLinesVisible = true;
    public const bool ServerTrackVisible = true;
    public const bool ServerTrackWithinBounds = true;
    public const bool AtonsVisible = true;
    public const bool AisLabelsVisible = true;
    // On, so tiles stay readable past a chart's finest zoom: a chart layer
    // fetches nothing above its maxZoom and would leave the screen grey.
    public const bool ChartUpscaleEnabled = true;
    public const bool VectorBaseSwitch = false;
    // Never stored: a forgotten Harbour mode must not ride into open water.
    public const bool HarborMode = false;
    public const bool SidebarCollapsed = false;
    public const bool CpaWarnAudible = false;
    public const bool BigType = false;
    public const bool ExpandAllHud = false;
    public const bool KeepScreenAwake = true;
    public const bool ServerSideApproachAlarms = true;
    public const bool UseServerCollisionAlerts = true;
    public const bool ShowKeyboardHints = false;
    public const bool ShowAutopilotHud = false;
    public const bool ShowRadarHud = false;
    // The card hides itself until the server has a weather provider.
    public const bool ShowWeatherHud = true;
    public const bool RouteForecastLabels = true;
    public const bool WindForecastVisible = false;
    public const bool TidalCurrentVisible = false;
    public const bool ShowDefaultHud = true;
    public const bool TideVisible = true;
    public const bool DistanceRingsEnabled = false;
    public const bool RadarRangeRingsEnabled = true;
    public const bool RadarUseWireBearing = false;
    public const bool RadarClutterFilter = false;
    public const bool PreferMagneticHeading = false;
    public const bool AutoAdvanceWaypoints = true;
    public const bool MarinePoiEnabled = false;
    public const bool CrowsNestEnabled = false;
    public const bool StandaloneMode = false;
    public const bool RememberSession = true;
    public const bool RememberPassword = false;

    public const string Theme = "system";
    public const WindReference WindHeroMode = WindReference.Apparent;
    public const string MapOrientation = "north";
    public const string ShipOrientationSource = ShipOrientationResolver.DefaultSetting;
    public const string ServerTrackDuration = "all";
    // Coarse enough that the track of all time still loads.
    public const string ServerTrackResolution = "15m";
    public const string SailingMode = "cruise";
    public const Colregs.VesselType OwnVesselType = Colregs.VesselType.Sail;
    public const string CogReadoutSource = CogSourceResolver.DefaultSetting;
    public const string OwnCogVectorSource = CogSourceResolver.DefaultSetting;
    public const string VectorBaseTileUrl = "";
    public const string StandaloneServerUrl = "";
    public const string StoredUsername = "";
    public const string StoredPassword = "";

    public const CpaSailingArea SailingArea = CpaSailingArea.Coastal;
    public const CoordinateFormat PositionFormat = CoordinateFormats.Default;
    public const ChartThemeChoice ChartTheme = ChartThemeChoices.Default;
    public const UnitChoice Units = UnitChoice.Server;

    public static readonly NumberRange FollowLookAheadPercent = new(
        FollowChoices.DefaultLookAheadPercent, FollowChoices.LookAheadPercents[0], FollowChoices.LookAheadPercents[^1]);
    public static readonly NumberRange FollowResumeSeconds = new(
        0, FollowChoices.ResumeSeconds[0], FollowChoices.ResumeSeconds[^1]);
    public static readonly NumberRange RainRadarOpacity = new(
        Utilities.RainRadarOpacity.DefaultFraction, Utilities.RainRadarOpacity.MinFraction, Utilities.RainRadarOpacity.MaxFraction);
    public static readonly NumberRange ChartContrastPercent = new(
        ChartFilter.DefaultPercent, ChartFilter.MinPercent, ChartFilter.MaxPercent);
    public static readonly NumberRange ChartSaturationPercent = ChartContrastPercent;
    public static readonly NumberRange ChartBrightnessPercent = ChartContrastPercent;
    public static readonly NumberRange ChartUpscaleLevels = new(
        ChartUpscale.DefaultLevels, ChartUpscale.MinLevels, ChartUpscale.MaxLevels);

    // The alarm limits lean less sensitive, so a fresh install does not nag:
    // 3 m of water would trip on every chop of a 4 to 5 m anchorage, 1 m over
    // low water hours before any risk, and a 15 degree wind shift is normal
    // sailing oscillation. The averaging time and the minimum wind keep gusts
    // and light air out of it. The maxima of depth, tide margin, CPA and TCPA
    // are far above any use: to lower such a limit is to warn later.
    public static readonly NumberRange DepthAlarmThresholdM = new(2, 0, 200);
    public static readonly NumberRange WindShiftAlarmThresholdDeg = new(30, 5, 90);
    public static readonly NumberRange WindShiftLookbackMinutes = new(10, 1, 30);
    public static readonly NumberRange WindShiftMinTrueWindKn = new(5, 0, 20);
    public static readonly NumberRange AnchorTideSafetyMarginM = new(0.5, 0, 20);

    // Whole hours: below one the alarm would miss a low it is about to reach,
    // and the tides resource holds 7 days.
    public static readonly NumberRange AnchorTideHorizonHours = new(TidePrediction.DefaultHorizonHours, 1, 168);

    // Whole minutes: at least one, so the alarm can't fire on the drop itself;
    // a longer gap than an hour with no drag check is no longer a reminder.
    public static readonly NumberRange AnchorIncompleteAlarmMinutes = new(5, 1, 60);

    public static readonly NumberRange AnchorAutoRadiusSafetyMarginM = new(5, 0, 20);

    /// <summary>0 is "not entered".</summary>
    public static readonly NumberRange AnchorChainLengthM = new(0, 0, 300);

    public static readonly NumberRange DeadmanTimeoutMinutes = new(0, 0, 120);
    public static readonly NumberRange DeadmanNightMinutes = new(15, 0, 120);

    // At least a minute: none would snooze for good, which is dismiss.
    public static readonly NumberRange SnoozeDurationMinutes = new(10, 1, 120);

    // The CPA limits start from the preset of the default sailing area.
    private static readonly (double WarnNm, double WarnMin, double AlarmNm, double AlarmMin) Preset =
        CpaZones.PresetNumbers(SailingArea)!.Value;
    public static readonly NumberRange CpaAlarmNm = new(Preset.AlarmNm, CpaZones.MinCpaNm, 20);
    public static readonly NumberRange CpaWarnNm = new(Preset.WarnNm, CpaZones.MinCpaNm, 20);
    public static readonly NumberRange TcpaAlarmMin = new(Preset.AlarmMin, CpaZones.MinTcpaMin, 240);
    public static readonly NumberRange TcpaWarnMin = new(Preset.WarnMin, CpaZones.MinTcpaMin, 240);

    public static readonly NumberRange OwnCogVectorMinutes = new(10, 1, 60);
    public static readonly NumberRange AisCogVectorMinutes = new(10, 1, 60);
    public static readonly NumberRange AisInactiveMinutes = new(10, 1, 240);
    public static readonly NumberRange AisRemoveMinutes = new(30, 1, 240);
    public static readonly NumberRange DistanceRingsBaseNm = new(0.5, 0.05, 50);
    public static readonly NumberRange DistanceRingsCount = new(4, 1, 8);
    public static readonly NumberRange RadarRangeRingsCount = new(4, 1, RadarOverlayLimits.MaxRangeRings);
    public static readonly NumberRange RadarBearingCorrectionDeg =
        new(0, -RadarSpokeMath.MaxBearingTrimDegrees, RadarSpokeMath.MaxBearingTrimDegrees);
    public static readonly NumberRange ArrivalCircleMeters = new(50, 5, 1000);
}
