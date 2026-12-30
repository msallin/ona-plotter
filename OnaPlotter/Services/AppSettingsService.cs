using System.Globalization;
using OnaPlotter.Services.Settings;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services;

/// <summary>
/// Singleton user preferences store. Reads initial values from
/// <see cref="IKeyValueStore"/> on first access and writes back on change.
/// <para>
/// Keys that cannot be read (storage disabled, private browsing) fall back
/// to defaults without surfacing the error - reading a missing preference
/// is not an error condition.
/// </para>
/// </summary>
public sealed class AppSettingsService : IAppSettings
{
    // Every setting declared below, added by the Setting factories. It comes
    // first: static fields are set in the order they are written.
    private static readonly List<IDeclaration> s_declared = [];

    // This service's values, at each declaration's Index.
    private readonly IPersisted[] _settings = [.. s_declared.Select(declared => declared.NewSetting())];
    private readonly IKeyValueStore _store;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    // True once the user (or the mobile first-run default) has stamped
    // a value for "sidebarCollapsed.v1" into the KV store. Used by
    // ApplyMobileFirstRunDefaultsAsync to distinguish "unset" from
    // "explicitly set to false" so the auto-collapse on phone width
    // doesn't fight an intentional desktop -> phone resize.
    private bool _sidebarCollapsedExplicit;

    // Same "unset vs. explicitly false" distinction for Big screen mode,
    // used by ApplyLargeScreenFirstRunDefaultsAsync.
    private bool _bigTypeExplicit;

    /// <summary>How one persisted preference is stored: its key, how stored
    /// text becomes a value and back, and its default. <c>Normalize</c> runs
    /// on load AND on every set, so a corrupt stored value is pinned into
    /// range exactly like a bad caller. <c>Index</c> finds each service's
    /// value of it.</summary>
    private sealed record Declaration<T>(
        int Index, string Key, T Initial,
        Func<string?, T> Parse, Func<T, string> Format, Func<T, T> Normalize) : IDeclaration
    {
        public IPersisted NewSetting() => new Setting<T>(this);
    }

    private interface IDeclaration
    {
        IPersisted NewSetting();
    }

    /// <summary>One service's value of a declared preference.</summary>
    private sealed class Setting<T>(Declaration<T> declared) : IPersisted
    {
        public string Key => declared.Key;
        public T Value { get; private set; } = declared.Initial;
        public string Stored => declared.Format(Value);
        public void Assign(T value) => Value = declared.Normalize(value);
        public void Load(string? stored) => Assign(declared.Parse(stored));
    }

    private interface IPersisted
    {
        string Key { get; }
        void Load(string? stored);
    }

    /// <summary>Declaration factories, one per storage shape; each adds what
    /// it declares to <see cref="s_declared"/>. Missing or unparseable stored
    /// text yields the default.</summary>
    private static class Setting
    {
        /// <summary>Stored as "true" / "false"; any other stored text reads
        /// as false rather than the default.</summary>
        public static Declaration<bool> Bool(string key, bool @default) => Choice(key, @default,
            s => s is null ? @default : s == "true",
            v => v ? "true" : "false", v => v);

        /// <summary><paramref name="format"/> is a numeric format string
        /// ("F1", "F2"); null stores the shortest round-trip text. A value
        /// that is entered in the helm's units takes none: 10 ft is 3.048 m,
        /// and a limit must not change by being stored.</summary>
        public static Declaration<double> Number(string key, NumberRange range,
            string? format = null, bool whole = false) => Choice(key, range.Default,
            s => ParseNumber(s, range.Default),
            v => v.ToString(format, CultureInfo.InvariantCulture),
            whole ? v => Math.Round(range.Hold(v), MidpointRounding.AwayFromZero) : range.Hold);

        /// <summary>Stored as an integer but read through the double parser
        /// (truncating), so a hand-edited "2.7" still loads.</summary>
        public static Declaration<int> Whole(string key, NumberRange range,
            Func<int, int>? normalize = null) => Choice(key, (int)range.Default,
            s => (int)range.Hold(ParseNumber(s, range.Default)),
            v => v.ToString(CultureInfo.InvariantCulture),
            normalize is null ? v => (int)range.Hold(v) : v => normalize((int)range.Hold(v)));

        public static Declaration<string> Text(string key, string @default,
            Func<string, string>? normalize = null) => Choice(key, @default,
            s => s ?? @default,
            v => v, normalize ?? (v => v));

        /// <summary>A shape of the caller's own.</summary>
        public static Declaration<T> Choice<T>(string key, T @default,
            Func<string?, T> parse, Func<T, string> format, Func<T, T> normalize)
        {
            Declaration<T> declared = new(s_declared.Count, key, normalize(@default), parse, format, normalize);
            s_declared.Add(declared);
            return declared;
        }
    }

    // "NaN" and "Infinity" parse: whoever reads a number holds it to its range.
    private static double ParseNumber(string? stored, double fallback)
        => stored is not null
            && double.TryParse(stored, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
            ? d : fallback;

    private Setting<T> Of<T>(Declaration<T> declared) => (Setting<T>)_settings[declared.Index];

    /// <summary>Normalise, store and fan out <see cref="OnSettingsChanged"/>.</summary>
    private async Task SetAsync<T>(Declaration<T> declared, T value)
    {
        await SetQuietAsync(declared, value);
        OnSettingsChanged?.Invoke();
    }

    /// <summary>Normalise and store without raising
    /// <see cref="OnSettingsChanged"/>. For values no other subscriber
    /// reads live.</summary>
    private Task SetQuietAsync<T>(Declaration<T> declared, T value)
    {
        var setting = Of(declared);
        setting.Assign(value);
        return Save(setting.Key, setting.Stored);
    }

    public bool NightMode => Of(s_nightMode).Value;
    private static readonly Declaration<bool> s_nightMode = Setting.Bool(SettingKeys.NightMode, SettingDefaults.NightMode);
    public bool NightModeAuto => Of(s_nightModeAuto).Value;
    private static readonly Declaration<bool> s_nightModeAuto = Setting.Bool(SettingKeys.NightModeAuto, SettingDefaults.NightModeAuto);
    public string? LastManualNightOverrideSunCluster { get; private set; }
    public bool ChartsSeeded => Of(s_chartsSeeded).Value;
    private static readonly Declaration<bool> s_chartsSeeded = Setting.Bool(SettingKeys.ChartsSeeded, SettingDefaults.ChartsSeeded);
    public string Theme => Of(s_theme).Value;
    private static readonly Declaration<string> s_theme = Setting.Text(
        SettingKeys.Theme, SettingDefaults.Theme, normalize: NormalizeTheme);
    public string WindHeroMode => Of(s_windHeroMode).Value;
    private static readonly Declaration<string> s_windHeroMode = Setting.Text(
        SettingKeys.WindHeroMode, SettingDefaults.WindHeroMode, normalize: NormalizeWindHeroMode);
    public string MapOrientation => Of(s_mapOrientation).Value;
    private static readonly Declaration<string> s_mapOrientation = Setting.Text(SettingKeys.MapOrientation, SettingDefaults.MapOrientation);
    public string ShipOrientationSource => Of(s_shipOrientationSource).Value;
    // Normalise via the resolver so an unknown string from a
    // forged dropdown call doesn't break later round-trips.
    private static readonly Declaration<string> s_shipOrientationSource = Setting.Text(
        SettingKeys.ShipOrientationSource,
        SettingDefaults.ShipOrientationSource,
        normalize: v => OnaPlotter.Utilities.ShipOrientationResolver.ToSetting(OnaPlotter.Utilities.ShipOrientationResolver.Parse(v)));
    public bool FollowBoat => Of(s_followBoat).Value;
    private static readonly Declaration<bool> s_followBoat = Setting.Bool(SettingKeys.FollowBoat, SettingDefaults.FollowBoat);
    public int FollowLookAheadPercent => Of(s_followLookAheadPercent).Value;
    private static readonly Declaration<int> s_followLookAheadPercent = Setting.Whole(
        SettingKeys.FollowLookAheadPercent, SettingDefaults.FollowLookAheadPercent, normalize: FollowChoices.LookAhead);
    public int FollowResumeSeconds => Of(s_followResumeSeconds).Value;
    private static readonly Declaration<int> s_followResumeSeconds = Setting.Whole(
        SettingKeys.FollowResumeSeconds, SettingDefaults.FollowResumeSeconds, normalize: FollowChoices.Resume);
    public bool LaylinesVisible => Of(s_laylinesVisible).Value;
    private static readonly Declaration<bool> s_laylinesVisible = Setting.Bool(SettingKeys.LaylinesVisible, SettingDefaults.LaylinesVisible);
    /// <summary>Master gate for own-ship indicator lines on the chart
    /// (COG vector, tidal current arrow).</summary>
    public bool ShipLinesVisible => Of(s_shipLinesVisible).Value;
    private static readonly Declaration<bool> s_shipLinesVisible = Setting.Bool(SettingKeys.ShipLinesVisible, SettingDefaults.ShipLinesVisible);

    /// <summary>Master ship-track visibility (gates BOTH the local
    /// in-memory SOG trail AND the SignalK history polyline; see
    /// <see cref="Settings.IMapDisplaySettings.ServerTrackVisible"/> for the
    /// unification rationale).</summary>
    public bool ServerTrackVisible => Of(s_serverTrackVisible).Value;
    private static readonly Declaration<bool> s_serverTrackVisible = Setting.Bool(SettingKeys.ServerTrackVisible, SettingDefaults.ServerTrackVisible);
    /// <summary>Helm-picked window (1h..7d / all).</summary>
    public string ServerTrackDuration => Of(s_serverTrackDuration).Value;
    private static readonly Declaration<string> s_serverTrackDuration = Setting.Text(
        SettingKeys.ServerTrackDuration, SettingDefaults.ServerTrackDuration, normalize: NormalizeServerTrackDuration);
    /// <summary>Sampling resolution (1s..4h).</summary>
    public string ServerTrackResolution => Of(s_serverTrackResolution).Value;
    private static readonly Declaration<string> s_serverTrackResolution = Setting.Text(
        SettingKeys.ServerTrackResolution, SettingDefaults.ServerTrackResolution, normalize: NormalizeServerTrackResolution);
    /// <summary>Clip the rendered polyline to the current viewport
    /// (re-clipped on pan/zoom without a re-fetch).</summary>
    public bool ServerTrackWithinBounds => Of(s_serverTrackWithinBounds).Value;
    private static readonly Declaration<bool> s_serverTrackWithinBounds = Setting.Bool(SettingKeys.ServerTrackWithinBounds, SettingDefaults.ServerTrackWithinBounds);
    public bool AtonsVisible => Of(s_atonsVisible).Value;
    private static readonly Declaration<bool> s_atonsVisible = Setting.Bool(SettingKeys.AtonsVisible, SettingDefaults.AtonsVisible);
    /// <summary>AIS vessel name labels (per-target tooltips on the chart).
    /// Independent of <see cref="HarborMode"/>: harbor mode
    /// also suppresses labels for as long as it's on, but the helm-set
    /// AisLabelsVisible flag is the persistent preference. Effective
    /// rule: labels render only when <c>AisLabelsVisible AND
    /// !HarborMode</c>, except a distress beacon's, which always
    /// renders. Toggling harbor mode off does NOT silently
    /// resurrect labels the helm previously hid via this setting.</summary>
    public bool AisLabelsVisible => Of(s_aisLabelsVisible).Value;
    private static readonly Declaration<bool> s_aisLabelsVisible = Setting.Bool(SettingKeys.AisLabelsVisible, SettingDefaults.AisLabelsVisible);
    public double RainRadarOpacity => Of(s_rainRadarOpacity).Value;
    private static readonly Declaration<double> s_rainRadarOpacity = Setting.Number(
        SettingKeys.RainRadarOpacity, SettingDefaults.RainRadarOpacity);
    /// <summary>Chart-display filter percentages - helm boosts /
    /// dampens contrast / saturation / brightness from the Layers panel
    /// to read washed-out raster charts. 100 is no filter; see
    /// <see cref="OnaPlotter.Utilities.ChartFilter"/>.</summary>
    public int ChartContrastPercent => Of(s_chartContrastPercent).Value;
    private static readonly Declaration<int> s_chartContrastPercent = Setting.Whole(
        SettingKeys.ChartContrastPercent, SettingDefaults.ChartContrastPercent);
    public int ChartSaturationPercent => Of(s_chartSaturationPercent).Value;
    private static readonly Declaration<int> s_chartSaturationPercent = Setting.Whole(
        SettingKeys.ChartSaturationPercent, SettingDefaults.ChartSaturationPercent);
    public int ChartBrightnessPercent => Of(s_chartBrightnessPercent).Value;
    private static readonly Declaration<int> s_chartBrightnessPercent = Setting.Whole(
        SettingKeys.ChartBrightnessPercent, SettingDefaults.ChartBrightnessPercent);
    // The escape hatch is Settings -> Display -> Chart upscale. OSM and
    // OpenSeaMap opt out (AllowUpscale = false) so the base map does not
    // flicker against an upscaled Signal K chart on top of it.
    //
    // Setting.Bool reads any stored value other than "true" as false, not as
    // the default: a corrupted entry lands the helm in upscale-off, which the
    // switch in Settings undoes.
    public bool ChartUpscaleEnabled => Of(s_chartUpscaleEnabled).Value;
    private static readonly Declaration<bool> s_chartUpscaleEnabled = Setting.Bool(SettingKeys.ChartUpscaleEnabled, SettingDefaults.ChartUpscaleEnabled);
    public int ChartUpscaleLevels => Of(s_chartUpscaleLevels).Value;
    private static readonly Declaration<int> s_chartUpscaleLevels = Setting.Whole(
        SettingKeys.ChartUpscaleLevels, SettingDefaults.ChartUpscaleLevels);
    private static readonly Declaration<bool> s_vectorBaseSwitch = Setting.Bool(SettingKeys.VectorBaseSwitch, SettingDefaults.VectorBaseSwitch);
    public string VectorBaseTileUrl => Of(s_vectorBaseTileUrl).Value;
    private static readonly Declaration<string> s_vectorBaseTileUrl = Setting.Text(SettingKeys.VectorBaseTileUrl, SettingDefaults.VectorBaseTileUrl);
    /// <summary>In-memory only - never persisted, never restored.
    /// See IAppSettings.HarborMode for the rationale (a forgotten
    /// Harbor mode silently riding into open water is the worst-case
    /// scenario, so every fresh visit starts with collision alarms
    /// armed).</summary>
    public bool HarborMode { get; private set; } = SettingDefaults.HarborMode;
    public bool SidebarCollapsed { get; private set; } = SettingDefaults.SidebarCollapsed;
    public double DepthAlarmThreshold => Of(s_depthAlarmThreshold).Value;
    private static readonly Declaration<double> s_depthAlarmThreshold = Setting.Number(
        SettingKeys.DepthAlarmThreshold, SettingDefaults.DepthAlarmThresholdM);
    public CpaSailingArea CpaSailingArea { get; private set; } = SettingDefaults.SailingArea;
    public double CpaAlarmNm { get; private set; } = SettingDefaults.CpaAlarmNm.Default;
    public double TcpaAlarmMin { get; private set; } = SettingDefaults.TcpaAlarmMin.Default;
    public double CpaWarnNm { get; private set; } = SettingDefaults.CpaWarnNm.Default;
    public double TcpaWarnMin { get; private set; } = SettingDefaults.TcpaWarnMin.Default;
    public CpaZones.ZoneSet CpaZoneSet
        => CpaZones.ForArea(CpaSailingArea, CpaWarnNm, TcpaWarnMin, CpaAlarmNm, TcpaAlarmMin);
    /// <summary>The warning tier is a silent heads-up; a helm who wants an
    /// ear on it turns the soft pulse on.</summary>
    public bool CpaWarnAudible => Of(s_cpaWarnAudible).Value;
    private static readonly Declaration<bool> s_cpaWarnAudible = Setting.Bool(SettingKeys.CpaWarnAudible, SettingDefaults.CpaWarnAudible);
    public double WindShiftAlarmThreshold => Of(s_windShiftAlarmThreshold).Value;
    private static readonly Declaration<double> s_windShiftAlarmThreshold = Setting.Number(
        SettingKeys.WindShiftAlarmThreshold, SettingDefaults.WindShiftAlarmThresholdDeg, format: "F1");
    public double WindShiftLookbackMinutes => Of(s_windShiftLookbackMinutes).Value;
    private static readonly Declaration<double> s_windShiftLookbackMinutes = Setting.Number(
        SettingKeys.WindShiftLookbackMinutes, SettingDefaults.WindShiftLookbackMinutes, format: "F1");
    public double WindShiftMinTrueWindSpeed => Of(s_windShiftMinTrueWindSpeed).Value;
    private static readonly Declaration<double> s_windShiftMinTrueWindSpeed = Setting.Number(
        SettingKeys.WindShiftMinTrueWindSpeed, SettingDefaults.WindShiftMinTrueWindKn);
    // Boat draft is read from SignalK (design.draft.current / .maximum)
    // via NavigationData.DraftFromSignalK; no manual override here.
    public double AnchorTideSafetyMargin => Of(s_anchorTideSafetyMargin).Value;
    private static readonly Declaration<double> s_anchorTideSafetyMargin = Setting.Number(
        SettingKeys.AnchorTideSafetyMargin, SettingDefaults.AnchorTideSafetyMarginM);
    public double AnchorTideHorizonHours => Of(s_anchorTideHorizonHours).Value;
    private static readonly Declaration<double> s_anchorTideHorizonHours = Setting.Number(
        SettingKeys.AnchorTideHorizonHours, SettingDefaults.AnchorTideHorizonHours, whole: true);
    /// <summary>Pad added on top of swing + tide-drop in the
    /// auto-anchor-radius preview; raise it for soft-mud anchorages.</summary>
    public double AnchorAutoRadiusSafetyMargin => Of(s_anchorAutoRadiusSafetyMargin).Value;
    private static readonly Declaration<double> s_anchorAutoRadiusSafetyMargin = Setting.Number(
        SettingKeys.AnchorAutoRadiusSafetyMargin, SettingDefaults.AnchorAutoRadiusSafetyMarginM);
    /// <summary>Helm-entered deployed rode length (metres). 0 = not
    /// entered; the Auto radius then ignores the chain term.</summary>
    public double AnchorChainLengthMeters => Of(s_anchorChainLengthMeters).Value;
    private static readonly Declaration<double> s_anchorChainLengthMeters = Setting.Number(
        SettingKeys.AnchorChainLengthMeters, SettingDefaults.AnchorChainLengthM);
    public double AnchorIncompleteAlarmMinutes => Of(s_anchorIncompleteAlarmMinutes).Value;
    private static readonly Declaration<double> s_anchorIncompleteAlarmMinutes = Setting.Number(
        SettingKeys.AnchorIncompleteAlarmMinutes, SettingDefaults.AnchorIncompleteAlarmMinutes, whole: true);
    public double DeadmanTimeoutMinutes => Of(s_deadmanTimeoutMinutes).Value;
    private static readonly Declaration<double> s_deadmanTimeoutMinutes = Setting.Number(
        SettingKeys.DeadmanTimeoutMinutes, SettingDefaults.DeadmanTimeoutMinutes, format: "F1");
    public double DeadmanNightMinutes => Of(s_deadmanNightMinutes).Value;
    private static readonly Declaration<double> s_deadmanNightMinutes = Setting.Number(
        SettingKeys.DeadmanNightMinutes, SettingDefaults.DeadmanNightMinutes, format: "F1");
    public int SnoozeDurationMinutes => Of(s_snoozeDurationMinutes).Value;
    private static readonly Declaration<int> s_snoozeDurationMinutes = Setting.Whole(
        SettingKeys.SnoozeDurationMinutes, SettingDefaults.SnoozeDurationMinutes);
    public bool BigType => Of(s_bigType).Value;
    private static readonly Declaration<bool> s_bigType = Setting.Bool(SettingKeys.BigType, SettingDefaults.BigType);
    public CoordinateFormat PositionFormat => Of(s_positionFormat).Value;
    private static readonly Declaration<CoordinateFormat> s_positionFormat = Setting.Choice(SettingKeys.PositionFormat,
        SettingDefaults.PositionFormat, CoordinateFormats.Parse, CoordinateFormats.ToSetting,
        normalize: v => Enum.IsDefined(v) ? v : SettingDefaults.PositionFormat);

    public ChartThemeChoice ChartTheme => Of(s_chartTheme).Value;
    private static readonly Declaration<ChartThemeChoice> s_chartTheme = Setting.Choice(SettingKeys.ChartTheme,
        SettingDefaults.ChartTheme, ChartThemeChoices.Parse, ChartThemeChoices.ToSetting,
        choice => Enum.IsDefined(choice) ? choice : SettingDefaults.ChartTheme);
    public UnitChoice Units => Of(s_units).Value;
    private static readonly Declaration<UnitChoice> s_units = Setting.Choice(SettingKeys.Units,
        SettingDefaults.Units, UnitChoices.Parse, UnitChoices.ToSetting,
        normalize: v => Enum.IsDefined(v) ? v : SettingDefaults.Units);
    public bool ExpandAllHud => Of(s_expandAllHud).Value;
    private static readonly Declaration<bool> s_expandAllHud = Setting.Bool(SettingKeys.ExpandAllHud, SettingDefaults.ExpandAllHud);
    public string SailingMode => Of(s_sailingMode).Value;
    private static readonly Declaration<string> s_sailingMode = Setting.Text(
        SettingKeys.SailingMode, SettingDefaults.SailingMode, normalize: NormalizeSailingMode);
    public Colregs.VesselType OwnVesselType => Of(s_ownVesselType).Value;
    private static readonly Declaration<Colregs.VesselType> s_ownVesselType = Setting.Choice(SettingKeys.OwnVesselType,
        SettingDefaults.OwnVesselType, ParseOwnVesselType, FormatOwnVesselType,
        normalize: v => Enum.IsDefined(v) ? v : SettingDefaults.OwnVesselType);
    public bool KeepScreenAwake => Of(s_keepScreenAwake).Value;
    private static readonly Declaration<bool> s_keepScreenAwake = Setting.Bool(SettingKeys.KeepScreenAwake, SettingDefaults.KeepScreenAwake);
    /// <inheritdoc/>
    public bool ServerSideApproachAlarms => Of(s_serverSideApproachAlarms).Value;
    private static readonly Declaration<bool> s_serverSideApproachAlarms = Setting.Bool(SettingKeys.ServerSideApproachAlarms, SettingDefaults.ServerSideApproachAlarms);
    /// <summary>Leave the targets the server's Collision
    /// Alerts plugin reports to its alarms. See
    /// <see cref="Settings.IAlarmThresholds.UseServerCollisionAlerts"/>.</summary>
    public bool UseServerCollisionAlerts => Of(s_useServerCollisionAlerts).Value;
    private static readonly Declaration<bool> s_useServerCollisionAlerts = Setting.Bool(SettingKeys.UseServerCollisionAlerts, SettingDefaults.UseServerCollisionAlerts);
    public bool ShowKeyboardHints => Of(s_showKeyboardHints).Value;
    private static readonly Declaration<bool> s_showKeyboardHints = Setting.Bool(SettingKeys.ShowKeyboardHints, SettingDefaults.ShowKeyboardHints);
    public bool ShowAutopilotHud => Of(s_showAutopilotHud).Value;
    private static readonly Declaration<bool> s_showAutopilotHud = Setting.Bool(SettingKeys.ShowAutopilotHud, SettingDefaults.ShowAutopilotHud);
    public bool ShowRadarHud => Of(s_showRadarHud).Value;
    private static readonly Declaration<bool> s_showRadarHud = Setting.Bool(SettingKeys.ShowRadarHud, SettingDefaults.ShowRadarHud);
    public bool ShowWeatherHud => Of(s_showWeatherHud).Value;
    private static readonly Declaration<bool> s_showWeatherHud = Setting.Bool(SettingKeys.ShowWeatherHud, SettingDefaults.ShowWeatherHud);
    public bool RouteForecastLabels => Of(s_routeForecastLabels).Value;
    private static readonly Declaration<bool> s_routeForecastLabels = Setting.Bool(SettingKeys.RouteForecastLabels, SettingDefaults.RouteForecastLabels);
    public bool WindForecastVisible => Of(s_windForecastVisible).Value;
    private static readonly Declaration<bool> s_windForecastVisible = Setting.Bool(SettingKeys.WindForecastVisible, SettingDefaults.WindForecastVisible);

    public bool TidalCurrentVisible => Of(s_tidalCurrentVisible).Value;
    private static readonly Declaration<bool> s_tidalCurrentVisible = Setting.Bool(SettingKeys.TidalCurrentVisible, SettingDefaults.TidalCurrentVisible);
    // Off for helms running external instruments or wanting a clean chart.
    public bool ShowDefaultHud => Of(s_showDefaultHud).Value;
    private static readonly Declaration<bool> s_showDefaultHud = Setting.Bool(SettingKeys.ShowDefaultHud, SettingDefaults.ShowDefaultHud);
    /// <summary>How far ahead own-vessel COG vector projects (minutes).
    /// Helms doing long passages bump to 20-30 for forward-planning, helms in
    /// thick traffic shorten to 3-5 to declutter their own predictor.</summary>
    public double OwnCogVectorMinutes => Of(s_ownCogVectorMinutes).Value;
    private static readonly Declaration<double> s_ownCogVectorMinutes = Setting.Number(
        SettingKeys.OwnCogVectorMinutes, SettingDefaults.OwnCogVectorMinutes);
    /// <summary>Same look-ahead horizon for AIS targets. Independent
    /// of own-vessel so a busy-harbour helm can shorten target vectors
    /// without losing their own predictor's reach.</summary>
    public double AisCogVectorMinutes => Of(s_aisCogVectorMinutes).Value;
    private static readonly Declaration<double> s_aisCogVectorMinutes = Setting.Number(
        SettingKeys.AisCogVectorMinutes, SettingDefaults.AisCogVectorMinutes);

    /// <summary>Helm-configured "AIS inactive" threshold in minutes. When a
    /// target's last AIS-evidence delta is older than this, the chart fades
    /// the marker to the stale-floor opacity and hides its name label.
    /// See
    /// <see cref="Settings.IMapDisplaySettings.AisInactiveMinutes"/>.</summary>
    public double AisInactiveMinutes { get; private set; } = SettingDefaults.AisInactiveMinutes.Default;

    /// <summary>Helm-configured "AIS remove" threshold in minutes. When a
    /// target's last AIS-evidence delta is older than this, the store
    /// drops it entirely so it vanishes from the chart and alarms.
    /// Setter clamps to &gt;= AisInactiveMinutes so the faded band always
    /// exists before removal.</summary>
    public double AisRemoveMinutes { get; private set; } = SettingDefaults.AisRemoveMinutes.Default;

    /// <summary>Show the tide row + extras on the depth HUD +
    /// Dashboard.</summary>
    public bool TideVisible => Of(s_tideVisible).Value;
    private static readonly Declaration<bool> s_tideVisible = Setting.Bool(SettingKeys.TideVisible, SettingDefaults.TideVisible);

    /// <summary>Helm-configured distance-ring overlay enabled (opt-in from
    /// Settings -> Display). Independent of the
    /// radar-range-rings flag below and of any alarm setting.</summary>
    public bool DistanceRingsEnabled => Of(s_distanceRingsEnabled).Value;
    private static readonly Declaration<bool> s_distanceRingsEnabled = Setting.Bool(SettingKeys.DistanceRingsEnabled, SettingDefaults.DistanceRingsEnabled);
    /// <summary>Base distance-ring radius in nautical miles; the Nth ring
    /// sits at BaseNm × N.</summary>
    public double DistanceRingsBaseNm => Of(s_distanceRingsBaseNm).Value;
    private static readonly Declaration<double> s_distanceRingsBaseNm = Setting.Number(
        SettingKeys.DistanceRingsBaseNm, SettingDefaults.DistanceRingsBaseNm);
    /// <summary>How many concentric distance rings to draw.</summary>
    public int DistanceRingsCount => Of(s_distanceRingsCount).Value;
    private static readonly Declaration<int> s_distanceRingsCount = Setting.Whole(
        SettingKeys.DistanceRingsCount, SettingDefaults.DistanceRingsCount);

    /// <summary>Radar range-ring overlay enabled.</summary>
    public bool RadarRangeRingsEnabled => Of(s_radarRangeRingsEnabled).Value;
    private static readonly Declaration<bool> s_radarRangeRingsEnabled = Setting.Bool(SettingKeys.RadarRangeRingsEnabled, SettingDefaults.RadarRangeRingsEnabled);
    /// <summary>How many concentric range rings to draw.</summary>
    public int RadarRangeRingsCount => Of(s_radarRangeRingsCount).Value;
    private static readonly Declaration<int> s_radarRangeRingsCount = Setting.Whole(
        SettingKeys.RadarRangeRingsCount, SettingDefaults.RadarRangeRingsCount);
    /// <summary>Trust the wire spoke <c>bearing</c> field as true-north
    /// (opt-in); see <see cref="Settings.IMapDisplaySettings.RadarUseWireBearing"/>
    /// for why most installs should leave it off.</summary>
    public bool RadarUseWireBearing => Of(s_radarUseWireBearing).Value;
    private static readonly Declaration<bool> s_radarUseWireBearing = Setting.Bool(SettingKeys.RadarUseWireBearing, SettingDefaults.RadarUseWireBearing);
    /// <summary>Hide normal radar returns below the legend's
    /// medium-return level; see
    /// <see cref="Settings.IMapDisplaySettings.RadarClutterFilter"/>.</summary>
    public bool RadarClutterFilter => Of(s_radarClutterFilter).Value;
    private static readonly Declaration<bool> s_radarClutterFilter = Setting.Bool(SettingKeys.RadarClutterFilter, SettingDefaults.RadarClutterFilter);
    /// <summary>Helm-side bearing trim in degrees, added to every spoke's
    /// canvas index on top of the radar's installation
    /// <c>bearingAlignment</c>. See
    /// <see cref="Settings.IMapDisplaySettings.RadarBearingCorrectionDeg"/>.</summary>
    public double RadarBearingCorrectionDeg => Of(s_radarBearingCorrectionDeg).Value;
    private static readonly Declaration<double> s_radarBearingCorrectionDeg = Setting.Number(
        SettingKeys.RadarBearingCorrection, SettingDefaults.RadarBearingCorrectionDeg);

    public bool PreferMagneticHeading => Of(s_preferMagneticHeading).Value;
    private static readonly Declaration<bool> s_preferMagneticHeading = Setting.Bool(SettingKeys.PreferMagneticHeading, SettingDefaults.PreferMagneticHeading);

    /// <summary>Helm-picked source for the HUD numerical COG
    /// readout. Persisted as <c>cogReadoutSource.v1</c>.
    /// <see cref="PreferMagneticCourse"/>, for readers that only need
    /// the reference, derives from this.</summary>
    public string CogReadoutSource => Of(s_cogReadoutSource).Value;
    private static readonly Declaration<string> s_cogReadoutSource = Setting.Text(
        SettingKeys.CogReadoutSource, SettingDefaults.CogReadoutSource,
        normalize: CanonicalCogSource);

    /// <summary>Helm-picked source for the on-map own-COG vector.
    /// Independent of <see cref="CogReadoutSource"/>: a helm doing
    /// close-quarter manoeuvres can pick a realtime variant for the
    /// vector while keeping the HUD readout smoothed.</summary>
    public string OwnCogVectorSource => Of(s_ownCogVectorSource).Value;
    private static readonly Declaration<string> s_ownCogVectorSource = Setting.Text(
        SettingKeys.OwnCogVectorSource, SettingDefaults.OwnCogVectorSource,
        normalize: CanonicalCogSource);

    // Round-trip through the parser so an unknown / corrupted value falls
    // back to the safe default rather than poisoning the persisted setting.
    private static string CanonicalCogSource(string value)
        => OnaPlotter.Utilities.CogSourceResolver.ToSetting(
            OnaPlotter.Utilities.CogSourceResolver.Parse(value));

    /// <summary>Boolean view of the True/Magnetic axis of
    /// <see cref="CogReadoutSource"/>; set by changing that source.</summary>
    public bool PreferMagneticCourse =>
        OnaPlotter.Utilities.CogSourceResolver.IsMagnetic(
            OnaPlotter.Utilities.CogSourceResolver.Parse(CogReadoutSource));
    public bool AutoAdvanceWaypoints => Of(s_autoAdvanceWaypoints).Value;
    private static readonly Declaration<bool> s_autoAdvanceWaypoints = Setting.Bool(SettingKeys.AutoAdvanceWaypoints, SettingDefaults.AutoAdvanceWaypoints);
    /// <summary>Helm-configured arrival-circle radius (metres) sent
    /// to the SignalK v2 Course API on Set-Destination /
    /// Set-Active-Route requests so the server adopts it as the
    /// effective <c>navigation.course.arrivalCircle</c>. Read sites
    /// for the EFFECTIVE circle (HUD ring, APPROACH alarm, auto-
    /// advance) keep using NavigationData.CourseArrivalCircleMeters
    /// (sourced from the SK delta) so a peer plotter changing it
    /// mid-passage still propagates here.</summary>
    public double ArrivalCircleMeters => Of(s_arrivalCircleMeters).Value;
    private static readonly Declaration<double> s_arrivalCircleMeters = Setting.Number(
        SettingKeys.ArrivalCircleMeters, SettingDefaults.ArrivalCircleMeters);

    // OSM marine-POI overlay categories. Off, so a fresh helm doesn't
    // trigger Overpass round-trips on first chart load; each is opt-in from
    // Layers > Marine services. The overlay is implicitly visible whenever
    // at least one category is enabled - no separate master flag.
    public bool MarinePoiFuelEnabled => Of(s_marinePoiFuelEnabled).Value;
    private static readonly Declaration<bool> s_marinePoiFuelEnabled = Setting.Bool(SettingKeys.MarinePoiFuel, SettingDefaults.MarinePoiEnabled);
    public bool MarinePoiMarinaEnabled => Of(s_marinePoiMarinaEnabled).Value;
    private static readonly Declaration<bool> s_marinePoiMarinaEnabled = Setting.Bool(SettingKeys.MarinePoiMarina, SettingDefaults.MarinePoiEnabled);
    public bool MarinePoiHarbourEnabled => Of(s_marinePoiHarbourEnabled).Value;
    private static readonly Declaration<bool> s_marinePoiHarbourEnabled = Setting.Bool(SettingKeys.MarinePoiHarbour, SettingDefaults.MarinePoiEnabled);
    public bool MarinePoiMooringEnabled => Of(s_marinePoiMooringEnabled).Value;
    private static readonly Declaration<bool> s_marinePoiMooringEnabled = Setting.Bool(SettingKeys.MarinePoiMooring, SettingDefaults.MarinePoiEnabled);
    public bool MarinePoiSlipwayEnabled => Of(s_marinePoiSlipwayEnabled).Value;
    private static readonly Declaration<bool> s_marinePoiSlipwayEnabled = Setting.Bool(SettingKeys.MarinePoiSlipway, SettingDefaults.MarinePoiEnabled);
    public bool MarinePoiPierEnabled => Of(s_marinePoiPierEnabled).Value;
    private static readonly Declaration<bool> s_marinePoiPierEnabled = Setting.Bool(SettingKeys.MarinePoiPier, SettingDefaults.MarinePoiEnabled);
    public bool MarinePoiChandleryEnabled => Of(s_marinePoiChandleryEnabled).Value;
    private static readonly Declaration<bool> s_marinePoiChandleryEnabled = Setting.Bool(SettingKeys.MarinePoiChandlery, SettingDefaults.MarinePoiEnabled);
    public bool MarinePoiDrinkingWaterEnabled => Of(s_marinePoiDrinkingWaterEnabled).Value;
    private static readonly Declaration<bool> s_marinePoiDrinkingWaterEnabled = Setting.Bool(SettingKeys.MarinePoiDrinkingWater, SettingDefaults.MarinePoiEnabled);
    public bool MarinePoiPumpOutEnabled => Of(s_marinePoiPumpOutEnabled).Value;
    private static readonly Declaration<bool> s_marinePoiPumpOutEnabled = Setting.Bool(SettingKeys.MarinePoiPumpOut, SettingDefaults.MarinePoiEnabled);

    private readonly HashSet<string> _enabledChartIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _enabledRouteIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _quickBarChartIds = new(StringComparer.Ordinal);
    private readonly List<string> _chartOrder = [];
    // Disabled alarm rules: per-rule kill-switch the helm flips from
    // Settings -> Alarms. Persisted as a newline-separated list. Empty
    // means every registered rule is armed (the default for fresh
    // installs). The set membership matches AlarmRuleIds.PersistedKey
    // exactly (uppercase, no whitespace) so AlarmManager.Evaluate can do a
    // single Contains check per rule.
    private readonly HashSet<string> _disabledAlarmRules = new(StringComparer.Ordinal);
    public IReadOnlySet<string> EnabledChartIds => _enabledChartIds;
    public IReadOnlySet<string> EnabledRouteIds => _enabledRouteIds;
    public IReadOnlySet<string> QuickBarChartIds => _quickBarChartIds;
    public IReadOnlyList<string> ChartOrder => _chartOrder;
    public IReadOnlySet<string> DisabledAlarmRules => _disabledAlarmRules;

    public double? MapViewLat { get; private set; }
    public double? MapViewLon { get; private set; }
    public int? MapViewZoom { get; private set; }

    /// <summary>Standalone-mode flag - when on, the SignalK base URL
    /// resolves to <see cref="StandaloneServerUrl"/> instead of the
    /// page origin. See <see cref="Settings.IServerSettings"/>. Off by default so
    /// the bundled-webapp install path (the common case) keeps its
    /// origin-matches-server behaviour without any helm action.</summary>
    public bool StandaloneMode => Of(s_standaloneMode).Value;
    private static readonly Declaration<bool> s_standaloneMode = Setting.Bool(SettingKeys.StandaloneMode, SettingDefaults.StandaloneMode);

    /// <summary>Origin of the SignalK server when standalone mode is
    /// on. Empty until the helm fills the field on Settings >
    /// Advanced > Standalone mode. Validated + normalised on
    /// <see cref="SetStandaloneServerUrlAsync"/>: scheme + host + port
    /// only, path/query/fragment stripped, host lower-cased.</summary>
    public string StandaloneServerUrl => Of(s_standaloneServerUrl).Value;
    // Normalise unconditionally so a trailing-slash / mixed-case
    // host / accidental copy-pasted path round-trips cleanly. An
    // empty / unparseable value is allowed and persists as "" -
    // SignalKBaseUrl falls back to the auto-detected origin in
    // that case rather than throwing.
    private static readonly Declaration<string> s_standaloneServerUrl = Setting.Text(
        SettingKeys.StandaloneServerUrl, SettingDefaults.StandaloneServerUrl, normalize: NormalizeStandaloneUrl);

    /// <summary>Persist the JWT across tab reloads. Default true: most
    /// helms expect "remember me" semantics out of the box and the JWT
    /// is rotated server-side at expiry anyway.</summary>
    public bool RememberSession => Of(s_rememberSession).Value;
    private static readonly Declaration<bool> s_rememberSession = Setting.Bool(SettingKeys.RememberSession, SettingDefaults.RememberSession);

    /// <summary>OPT-IN to persist the password too. Off by default.
    /// See <see cref="Settings.IServerSettings.RememberPassword"/> for the risk
    /// trade-off.</summary>
    public bool RememberPassword => Of(s_rememberPassword).Value;
    private static readonly Declaration<bool> s_rememberPassword = Setting.Bool(SettingKeys.RememberPassword, SettingDefaults.RememberPassword);

    /// <summary>Last-used standalone username. Persisted unconditionally.</summary>
    public string StoredUsername => Of(s_storedUsername).Value;
    private static readonly Declaration<string> s_storedUsername = Setting.Text(SettingKeys.StandaloneUsername, SettingDefaults.StoredUsername);

    /// <summary>Helm password for auto-login. Empty when
    /// <see cref="RememberPassword"/> is off or the password was given to
    /// another server.</summary>
    public string StoredPasswordFor(string server) =>
        Of(s_storedPassword).Value.StartsWith(server + " ", StringComparison.Ordinal)
            ? Of(s_storedPassword).Value[(server.Length + 1)..]
            : "";
    // Server and password in one value, so that two tabs saving at once cannot
    // pair one's password with the other's server. The address has no space:
    // "http://boat.local:3000 pass word" -> "pass word" for that server.
    private static readonly Declaration<string> s_storedPassword = Setting.Text(SettingKeys.StandalonePassword, SettingDefaults.StoredPassword);

    public event Action? OnSettingsChanged;

    public AppSettingsService(IKeyValueStore store, ILogger<AppSettingsService> logger)
    {
        _store = store;
        _logger = logger;
    }

    private readonly ILogger<AppSettingsService> _logger;

    /// <summary>The keys <see cref="InitializeAsync"/> reads by hand,
    /// besides those of the declared settings. One missing here is still
    /// read, with a JS call of its own.</summary>
    private static readonly string[] s_keysReadByHand =
    [
        SettingKeys.LastManualNightOverrideSunCluster,
        SettingKeys.BigType,
        SettingKeys.SidebarCollapsed,
        SettingKeys.CpaSailingArea,
        SettingKeys.CpaAlarmNm,
        SettingKeys.TcpaAlarmMin,
        SettingKeys.CpaWarnNm,
        SettingKeys.TcpaWarnMin,
        SettingKeys.LegacyStandalonePassword,
        SettingKeys.AisInactiveMinutes,
        SettingKeys.AisRemoveMinutes,
        SettingKeys.EnabledChartIds,
        SettingKeys.EnabledRouteIds,
        SettingKeys.ChartOrder,
        SettingKeys.DisabledAlarmRules,
        SettingKeys.MapView,
        SettingKeys.QuickBarChartIds,
    ];

    // The stored values InitializeAsync works from; null outside of it and
    // when they could not be read together.
    private Dictionary<string, string?>? _readTogether;

    private async Task<Dictionary<string, string?>?> ReadTogetherAsync()
    {
        string[] keys = [.. _settings.Select(setting => setting.Key).Union(s_keysReadByHand)];
        try
        {
            var values = await _store.GetManyAsync(keys);
            return keys.Zip(values).ToDictionary(pair => pair.First, pair => pair.Second);
        }
        catch (Microsoft.JSInterop.JSException) { return null; }
        catch (Microsoft.JSInterop.JSDisconnectedException) { return null; }
    }

    public async Task InitializeAsync()
    {
        // Key strings and the naming convention live in SettingKeys.
        if (_initialized) return;
        await _initLock.WaitAsync();
        try
        {
            if (_initialized) return;
            _readTogether = await ReadTogetherAsync();
            foreach (var setting in _settings)
                setting.Load(await LoadString(setting.Key));
            if (await LoadString(SettingKeys.LegacyStandalonePassword) is not null)
                await RemoveKey(SettingKeys.LegacyStandalonePassword);
            LastManualNightOverrideSunCluster = NormalizeSunCluster(
                await LoadString(SettingKeys.LastManualNightOverrideSunCluster));
            // Read raw to detect whether the key was ever stored, so
            // ApplyLargeScreenFirstRunDefaultsAsync only fills a gap.
            _bigTypeExplicit = await LoadString(SettingKeys.BigType) is not null;
            // Same for the sidebar: a missing value triggers
            // ApplyMobileFirstRunDefaultsAsync's viewport-aware default;
            // a stored "false" is respected.
            var sidebarRaw = await LoadString(SettingKeys.SidebarCollapsed);
            _sidebarCollapsedExplicit = sidebarRaw is not null;
            SidebarCollapsed = sidebarRaw == "true";
            await LoadCpaAsync();
            // AIS inactive / remove thresholds. The remove window is then
            // clamped to >= inactive so a corrupt or hand-edited storage
            // entry can't end up with remove < inactive (which would skip
            // the faded "still on chart" band entirely).
            AisInactiveMinutes = await LoadDouble(SettingKeys.AisInactiveMinutes, SettingDefaults.AisInactiveMinutes);
            AisRemoveMinutes = await LoadDouble(SettingKeys.AisRemoveMinutes, SettingDefaults.AisRemoveMinutes);
            if (AisRemoveMinutes < AisInactiveMinutes) AisRemoveMinutes = AisInactiveMinutes;
            LoadIdsInto(await LoadString(SettingKeys.EnabledChartIds), _enabledChartIds);
            ForgetVectorBaseSwitchedOff(_enabledChartIds);
            LoadIdsInto(await LoadString(SettingKeys.EnabledRouteIds), _enabledRouteIds);
            LoadIdsInto(await LoadString(SettingKeys.ChartOrder), _chartOrder);
            LoadIdsInto(await LoadString(SettingKeys.DisabledAlarmRules), _disabledAlarmRules);
            LoadMapView(await LoadString(SettingKeys.MapView));
            LoadIdsInto(await LoadString(SettingKeys.QuickBarChartIds), _quickBarChartIds);
            ForgetVectorBaseSwitchedOff(_quickBarChartIds);
            _initialized = true;
        }
        finally
        {
            _readTogether = null;
            _initLock.Release();
        }

        // Wake up subscribers that were constructed BEFORE init landed
        // (DI singletons like SignalKBaseUrl resolve their URL in the
        // ctor using whatever values the auto-properties had at that
        // moment - i.e. the type defaults, not the persisted KV). Without
        // this fan-out a stored StandaloneMode=true / StandaloneServerUrl
        // never reaches the WS pipeline on startup: the helm has to
        // toggle the switch off-and-on to trigger the next Set*Async,
        // the only other place the fan-out happens. Fires
        // outside the lock so a subscriber that calls back into the
        // service doesn't deadlock.
        OnSettingsChanged?.Invoke();
    }

    public Task SetNightModeAsync(bool value) => SetAsync(s_nightMode, value);

    public async Task MarkManualNightToggleAsync(string? sunCluster)
    {
        // Cluster suppression: store the env.sun cluster (day / night)
        // at toggle time so AutoNight can suppress until
        // the next sun-state transition. null when env.sun is unknown
        // - in that case auto-night isn't running anyway and the
        // override has nothing to fight.
        LastManualNightOverrideSunCluster = NormalizeSunCluster(sunCluster);
        await Save(SettingKeys.LastManualNightOverrideSunCluster,
            LastManualNightOverrideSunCluster ?? "");
    }

    /// <summary>Clear the manual-override cluster. Called when
    /// AutoNight sees env.sun transition out of the
    /// override cluster - the override has done its job and
    /// auto-night can resume.</summary>
    public async Task ClearManualNightOverrideAsync()
    {
        if (LastManualNightOverrideSunCluster is null) return;
        LastManualNightOverrideSunCluster = null;
        await Save(SettingKeys.LastManualNightOverrideSunCluster, "");
    }

    /// <summary>Whitelist guard: persist only the two cluster
    /// values the rest of the code understands. Anything else (an
    /// empty string from a cleared override, a future env.sun word
    /// the plugin starts emitting, a corrupt localStorage value)
    /// collapses to null = "no override".</summary>
    private static string? NormalizeSunCluster(string? raw) => raw switch
    {
        "day" or "night" => raw,
        _ => null,
    };

    // One-shot flag read only at startup, so there is nothing to fan out.
    public Task MarkChartsSeededAsync() => SetQuietAsync(s_chartsSeeded, true);

    public Task SetNightModeAutoAsync(bool value) => SetAsync(s_nightModeAuto, value);

    public Task SetThemeAsync(string value) => SetAsync(s_theme, value);

    private static string NormalizeTheme(string? raw) => raw switch
    {
        "light" or "dark" or "system" or "high-contrast" => raw,
        _ => SettingDefaults.Theme,
    };

    public Task SetWindHeroModeAsync(string value) => SetAsync(s_windHeroMode, value);

    private static string NormalizeWindHeroMode(string? raw) => raw switch
    {
        "apparent" or "true" => raw,
        _ => SettingDefaults.WindHeroMode,
    };

    public Task SetMapOrientationAsync(string value) => SetAsync(s_mapOrientation, value);

    public Task SetShipOrientationSourceAsync(string value) => SetAsync(s_shipOrientationSource, value);

    // The chart layer toggles below persist without raising
    // OnSettingsChanged: the Map page applies each change to the chart
    // itself when the helm flips it, and no other subscriber reads them
    // live.
    public Task SetFollowBoatAsync(bool value) => SetQuietAsync(s_followBoat, value);
    public Task SetFollowLookAheadPercentAsync(int value) => SetAsync(s_followLookAheadPercent, value);
    public Task SetFollowResumeSecondsAsync(int value) => SetAsync(s_followResumeSeconds, value);

    public Task SetLaylinesVisibleAsync(bool value) => SetQuietAsync(s_laylinesVisible, value);

    public Task SetShipLinesVisibleAsync(bool value) => SetQuietAsync(s_shipLinesVisible, value);

    public Task SetServerTrackVisibleAsync(bool value) => SetQuietAsync(s_serverTrackVisible, value);

    public Task SetServerTrackDurationAsync(string value) => SetQuietAsync(s_serverTrackDuration, value);

    public Task SetServerTrackResolutionAsync(string value) => SetQuietAsync(s_serverTrackResolution, value);

    public Task SetServerTrackWithinBoundsAsync(bool value) => SetQuietAsync(s_serverTrackWithinBounds, value);

    /// <summary>Whitelist guard so a corrupted localStorage value
    /// doesn't pin the helm to an invalid duration that the API
    /// rejects. Falls back to the new "all" default.</summary>
    private static string NormalizeServerTrackDuration(string? raw) => raw switch
    {
        "1h" or "6h" or "1d" or "3d" or "7d" or "all" => raw,
        _ => SettingDefaults.ServerTrackDuration,
    };

    /// <summary>Same whitelist pattern for the resolution ladder;
    /// matches the values the History page dropdown ships.</summary>
    private static string NormalizeServerTrackResolution(string? raw) => raw switch
    {
        "1s" or "30s" or "1m" or "5m" or "15m" or "30m" or "1h" or "4h" => raw,
        _ => SettingDefaults.ServerTrackResolution,
    };

    public Task SetAtonsVisibleAsync(bool value) => SetAsync(s_atonsVisible, value);

    public Task SetAisLabelsVisibleAsync(bool value) => SetAsync(s_aisLabelsVisible, value);

    public Task SetChartUpscaleEnabledAsync(bool value) => SetAsync(s_chartUpscaleEnabled, value);

    public Task SetChartUpscaleLevelsAsync(int value) => SetAsync(s_chartUpscaleLevels, value);

    public Task SetVectorBaseTileUrlAsync(string value) => SetQuietAsync(s_vectorBaseTileUrl, value);

    public Task SetRainRadarOpacityAsync(double value) => SetAsync(s_rainRadarOpacity, value);

    public Task SetChartContrastPercentAsync(int value) => SetAsync(s_chartContrastPercent, value);

    public Task SetChartSaturationPercentAsync(int value) => SetAsync(s_chartSaturationPercent, value);

    public Task SetChartBrightnessPercentAsync(int value) => SetAsync(s_chartBrightnessPercent, value);

    public Task SetHarborModeAsync(bool value)
    {
        // No persistence: Harbor mode is in-memory only. See
        // IAppSettings.HarborMode docstring - a forgotten Harbor
        // mode silently riding into open water is the worst-case
        // scenario, so every fresh visit starts with collision
        // alarms armed.
        if (HarborMode == value) return Task.CompletedTask;
        HarborMode = value;
        OnSettingsChanged?.Invoke();
        return Task.CompletedTask;
    }

    public async Task SetSidebarCollapsedAsync(bool value)
    {
        SidebarCollapsed = value;
        _sidebarCollapsedExplicit = true;
        await Save(SettingKeys.SidebarCollapsed, value ? "true" : "false");
        OnSettingsChanged?.Invoke();
    }

    public async Task ApplyMobileFirstRunDefaultsAsync(bool collapseRail)
    {
        // Already-set sidebar wins (user toggled it intentionally on a
        // previous visit, or the mobile-default ran on an earlier mount
        // - either way no overwrite). A wide viewport changes nothing;
        // the default is "expanded".
        if (_sidebarCollapsedExplicit) return;
        if (!collapseRail) return;
        SidebarCollapsed = true;
        _sidebarCollapsedExplicit = true;
        await Save(SettingKeys.SidebarCollapsed, "true");
        OnSettingsChanged?.Invoke();
    }

    public Task SetDepthAlarmThresholdAsync(double value) => SetAsync(s_depthAlarmThreshold, value);

    // --- CPA sailing area -------------------------------------------------

    /// <summary>
    /// Loads the CPA settings. Without a stored sailing area the limits are
    /// the Coastal preset; a preset re-reads its own numbers, Custom loads
    /// them as stored.
    /// </summary>
    private async Task LoadCpaAsync()
    {
        CpaSailingArea = ParseArea(await LoadString(SettingKeys.CpaSailingArea));
        var n = CpaZones.PresetNumbers(CpaSailingArea)
            ?? (await LoadDouble(SettingKeys.CpaWarnNm, SettingDefaults.CpaWarnNm),
                await LoadDouble(SettingKeys.TcpaWarnMin, SettingDefaults.TcpaWarnMin),
                await LoadDouble(SettingKeys.CpaAlarmNm, SettingDefaults.CpaAlarmNm),
                await LoadDouble(SettingKeys.TcpaAlarmMin, SettingDefaults.TcpaAlarmMin));
        AssignCpaNumbers(n.WarnNm, n.WarnMin, n.AlarmNm, n.AlarmMin);
    }

    private static CpaSailingArea ParseArea(string? raw) => raw switch
    {
        "harbour" => CpaSailingArea.Harbour,
        "offshore" => CpaSailingArea.Offshore,
        "custom" => CpaSailingArea.Custom,
        _ => CpaSailingArea.Coastal,
    };

    private static string AreaText(CpaSailingArea area) => area switch
    {
        CpaSailingArea.Harbour => "harbour",
        CpaSailingArea.Coastal => "coastal",
        CpaSailingArea.Offshore => "offshore",
        CpaSailingArea.Custom => "custom",
        _ => throw new ArgumentOutOfRangeException(nameof(area), area, null),
    };

    /// <summary>Sets the four numbers, each held to its range, and warning
    /// &gt;= alarm on both axes.</summary>
    private void AssignCpaNumbers(double warnNm, double warnMin, double alarmNm, double alarmMin)
    {
        CpaAlarmNm = SettingDefaults.CpaAlarmNm.Hold(alarmNm);
        TcpaAlarmMin = SettingDefaults.TcpaAlarmMin.Hold(alarmMin);
        CpaWarnNm = Math.Max(SettingDefaults.CpaWarnNm.Hold(warnNm), CpaAlarmNm);
        TcpaWarnMin = Math.Max(SettingDefaults.TcpaWarnMin.Hold(warnMin), TcpaAlarmMin);
    }

    private async Task SaveCpaAsync()
    {
        await Save(SettingKeys.CpaSailingArea, AreaText(CpaSailingArea));
        // Every digit: a limit entered as 500 m must not change by being
        // stored in miles.
        await Save(SettingKeys.CpaAlarmNm, CpaAlarmNm.ToString(CultureInfo.InvariantCulture));
        await Save(SettingKeys.TcpaAlarmMin, TcpaAlarmMin.ToString("0.#", CultureInfo.InvariantCulture));
        await Save(SettingKeys.CpaWarnNm, CpaWarnNm.ToString(CultureInfo.InvariantCulture));
        await Save(SettingKeys.TcpaWarnMin, TcpaWarnMin.ToString("0.#", CultureInfo.InvariantCulture));
    }

    public async Task SetCpaSailingAreaAsync(CpaSailingArea value)
    {
        if (!Enum.IsDefined(value)) return;
        CpaSailingArea = value;
        if (CpaZones.PresetNumbers(value) is { } preset)
            AssignCpaNumbers(preset.WarnNm, preset.WarnMin, preset.AlarmNm, preset.AlarmMin);
        await SaveCpaAsync();
        OnSettingsChanged?.Invoke();
    }

    /// <summary>A numeric edit makes the limits the helm's own. The tier
    /// edited wins: raising the alarm past the warning drags the warning
    /// along, lowering the warning below the alarm stops at the alarm.</summary>
    private async Task SetCpaNumberAsync(double warnNm, double warnMin, double alarmNm, double alarmMin)
    {
        CpaSailingArea = CpaSailingArea.Custom;
        AssignCpaNumbers(warnNm, warnMin, alarmNm, alarmMin);
        await SaveCpaAsync();
        OnSettingsChanged?.Invoke();
    }

    public Task SetCpaAlarmNmAsync(double value)
        => SetCpaNumberAsync(CpaWarnNm, TcpaWarnMin, value, TcpaAlarmMin);

    public Task SetTcpaAlarmMinAsync(double value)
        => SetCpaNumberAsync(CpaWarnNm, TcpaWarnMin, CpaAlarmNm, value);

    public Task SetCpaWarnNmAsync(double value)
        => SetCpaNumberAsync(value, TcpaWarnMin, CpaAlarmNm, TcpaAlarmMin);

    public Task SetTcpaWarnMinAsync(double value)
        => SetCpaNumberAsync(CpaWarnNm, value, CpaAlarmNm, TcpaAlarmMin);

    public Task SetCpaWarnAudibleAsync(bool value) => SetAsync(s_cpaWarnAudible, value);

    public Task SetWindShiftAlarmThresholdAsync(double value) => SetAsync(s_windShiftAlarmThreshold, value);

    public Task SetWindShiftLookbackMinutesAsync(double value) => SetAsync(s_windShiftLookbackMinutes, value);

    public Task SetWindShiftMinTrueWindSpeedAsync(double value) => SetAsync(s_windShiftMinTrueWindSpeed, value);

    public Task SetAnchorTideSafetyMarginAsync(double value) => SetAsync(s_anchorTideSafetyMargin, value);

    public Task SetAnchorTideHorizonHoursAsync(double value) => SetAsync(s_anchorTideHorizonHours, value);

    public Task SetAnchorAutoRadiusSafetyMarginAsync(double value) => SetAsync(s_anchorAutoRadiusSafetyMargin, value);

    public Task SetAlarmRuleDisabledAsync(string persistedKey, bool disabled)
        => SetAlarmRulesDisabledAsync([persistedKey], disabled);

    public async Task SetAlarmRulesDisabledAsync(IReadOnlyCollection<string> persistedKeys, bool disabled)
    {
        bool changed = false;
        foreach (var persistedKey in persistedKeys)
        {
            // Normalised as AlarmRuleIds.PersistedKey writes them. An empty
            // key would poison the set with "".
            var key = (persistedKey ?? string.Empty).Trim().ToUpperInvariant();
            if (key.Length == 0) continue;
            changed |= disabled ? _disabledAlarmRules.Add(key) : _disabledAlarmRules.Remove(key);
        }
        if (!changed) return;
        await Save(SettingKeys.DisabledAlarmRules,
            string.Join('\n', _disabledAlarmRules));
        OnSettingsChanged?.Invoke();
    }

    public Task SetSailingModeAsync(string value) => SetAsync(s_sailingMode, value);

    public Task SetKeepScreenAwakeAsync(bool value) => SetAsync(s_keepScreenAwake, value);

    public Task SetServerSideApproachAlarmsAsync(bool value) => SetAsync(s_serverSideApproachAlarms, value);

    public Task SetUseServerCollisionAlertsAsync(bool value) => SetAsync(s_useServerCollisionAlerts, value);

    public Task SetShowKeyboardHintsAsync(bool value) => SetAsync(s_showKeyboardHints, value);

    public Task SetShowAutopilotHudAsync(bool value) => SetAsync(s_showAutopilotHud, value);

    public Task SetShowRadarHudAsync(bool value) => SetAsync(s_showRadarHud, value);
    public Task SetShowWeatherHudAsync(bool value) => SetAsync(s_showWeatherHud, value);
    public Task SetRouteForecastLabelsAsync(bool value) => SetAsync(s_routeForecastLabels, value);
    public Task SetWindForecastVisibleAsync(bool value) => SetAsync(s_windForecastVisible, value);

    public Task SetTidalCurrentVisibleAsync(bool value) => SetAsync(s_tidalCurrentVisible, value);

    public Task SetShowDefaultHudAsync(bool value) => SetAsync(s_showDefaultHud, value);

    public Task SetOwnCogVectorMinutesAsync(double value) => SetAsync(s_ownCogVectorMinutes, value);

    public Task SetAisCogVectorMinutesAsync(double value) => SetAsync(s_aisCogVectorMinutes, value);

    public async Task SetAisInactiveMinutesAsync(double value)
    {
        value = SettingDefaults.AisInactiveMinutes.Hold(value);
        AisInactiveMinutes = value;
        // Inactive raised past current Remove would skip the faded band.
        // Bump Remove in lockstep so the invariant Inactive <= Remove holds
        // without forcing the helm to edit two fields in a specific order.
        if (AisRemoveMinutes < value)
        {
            AisRemoveMinutes = value;
            await Save(SettingKeys.AisRemoveMinutes, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        await Save(SettingKeys.AisInactiveMinutes, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        OnSettingsChanged?.Invoke();
    }

    public async Task SetAisRemoveMinutesAsync(double value)
    {
        value = SettingDefaults.AisRemoveMinutes.Hold(value);
        // Remove < Inactive would mean targets get pruned before they ever
        // hit the faded band. Clamp up so the helm-visible state stays
        // ordered; the inverse direction is handled in SetAisInactive.
        if (value < AisInactiveMinutes) value = AisInactiveMinutes;
        AisRemoveMinutes = value;
        await Save(SettingKeys.AisRemoveMinutes, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        OnSettingsChanged?.Invoke();
    }

    public Task SetTideVisibleAsync(bool value) => SetAsync(s_tideVisible, value);

    public Task SetRadarRangeRingsEnabledAsync(bool value) => SetAsync(s_radarRangeRingsEnabled, value);

    public Task SetRadarRangeRingsCountAsync(int value) => SetAsync(s_radarRangeRingsCount, value);

    public Task SetDistanceRingsEnabledAsync(bool value) => SetAsync(s_distanceRingsEnabled, value);

    public Task SetDistanceRingsBaseNmAsync(double value) => SetAsync(s_distanceRingsBaseNm, value);

    public Task SetDistanceRingsCountAsync(int value) => SetAsync(s_distanceRingsCount, value);

    public Task SetRadarUseWireBearingAsync(bool value) => SetAsync(s_radarUseWireBearing, value);

    public Task SetRadarClutterFilterAsync(bool value) => SetAsync(s_radarClutterFilter, value);

    public Task SetRadarBearingCorrectionDegAsync(double value) => SetAsync(s_radarBearingCorrectionDeg, value);

    public Task SetPreferMagneticHeadingAsync(bool value) => SetAsync(s_preferMagneticHeading, value);

    public Task SetCogReadoutSourceAsync(string value) => SetAsync(s_cogReadoutSource, value);

    public Task SetOwnCogVectorSourceAsync(string value) => SetAsync(s_ownCogVectorSource, value);

    public Task SetAutoAdvanceWaypointsAsync(bool value) => SetAsync(s_autoAdvanceWaypoints, value);

    public Task SetArrivalCircleMetersAsync(double value) => SetAsync(s_arrivalCircleMeters, value);

    // Marine POI category toggles. Same shape across all categories:
    // write the bool, persist under the canonical "marinePoi.<cat>.v1"
    // key, fan out OnSettingsChanged so MarinePoiController can
    // re-render. The overlay visibility is implicit: enabled iff at
    // least one category is on.
    public Task SetMarinePoiFuelEnabledAsync(bool value) => SetAsync(s_marinePoiFuelEnabled, value);
    public Task SetMarinePoiMarinaEnabledAsync(bool value) => SetAsync(s_marinePoiMarinaEnabled, value);
    public Task SetMarinePoiHarbourEnabledAsync(bool value) => SetAsync(s_marinePoiHarbourEnabled, value);
    public Task SetMarinePoiMooringEnabledAsync(bool value) => SetAsync(s_marinePoiMooringEnabled, value);
    public Task SetMarinePoiSlipwayEnabledAsync(bool value) => SetAsync(s_marinePoiSlipwayEnabled, value);
    public Task SetMarinePoiPierEnabledAsync(bool value) => SetAsync(s_marinePoiPierEnabled, value);
    public Task SetMarinePoiChandleryEnabledAsync(bool value) => SetAsync(s_marinePoiChandleryEnabled, value);
    public Task SetMarinePoiDrinkingWaterEnabledAsync(bool value) => SetAsync(s_marinePoiDrinkingWaterEnabled, value);
    public Task SetMarinePoiPumpOutEnabledAsync(bool value) => SetAsync(s_marinePoiPumpOutEnabled, value);

    public Task SetAnchorChainLengthMetersAsync(double value) => SetAsync(s_anchorChainLengthMeters, value);

    public Task SetDeadmanTimeoutMinutesAsync(double value) => SetAsync(s_deadmanTimeoutMinutes, value);
    public Task SetAnchorIncompleteAlarmMinutesAsync(double value) => SetAsync(s_anchorIncompleteAlarmMinutes, value);

    public Task SetDeadmanNightMinutesAsync(double value) => SetAsync(s_deadmanNightMinutes, value);

    public Task SetSnoozeDurationMinutesAsync(int value) => SetAsync(s_snoozeDurationMinutes, value);

    public Task SetPositionFormatAsync(CoordinateFormat value) => SetAsync(s_positionFormat, value);
    public Task SetChartThemeAsync(ChartThemeChoice value) => SetAsync(s_chartTheme, value);
    public Task SetUnitsAsync(UnitChoice value) => SetAsync(s_units, value);

    public Task SetBigTypeAsync(bool value)
    {
        _bigTypeExplicit = true;
        return SetAsync(s_bigType, value);
    }

    public Task ApplyLargeScreenFirstRunDefaultsAsync(bool isLargeTouchScreen)
    {
        if (_bigTypeExplicit || !isLargeTouchScreen) return Task.CompletedTask;
        return SetBigTypeAsync(true);
    }

    public Task SetExpandAllHudAsync(bool value) => SetAsync(s_expandAllHud, value);

    private static string NormalizeSailingMode(string? raw) => raw switch
    {
        "cruise" or "race" => raw,
        _ => SettingDefaults.SailingMode,
    };

    private static Colregs.VesselType ParseOwnVesselType(string? stored) => stored switch
    {
        "power" => Colregs.VesselType.Power,
        "sail" => Colregs.VesselType.Sail,
        _ => SettingDefaults.OwnVesselType,
    };

    private static string FormatOwnVesselType(Colregs.VesselType type) => type switch
    {
        Colregs.VesselType.Power => "power",
        Colregs.VesselType.Sail => "sail",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    public Task SetOwnVesselTypeAsync(Colregs.VesselType value) => SetAsync(s_ownVesselType, value);

    // SetEnabledCharts / SetEnabledRoutes persist without raising
    // OnSettingsChanged: the chart and route controllers own the live sets
    // and read these back only when the Map page mounts.
    public async Task SetEnabledChartsAsync(IEnumerable<string> ids)
    {
        // Materialise first - see SetChartOrderAsync for the aliasing
        // footgun this defends against.
        var copy = ids.ToList();
        _enabledChartIds.Clear();
        foreach (var id in copy) _enabledChartIds.Add(id);
        // Before the choice: one saved without it would be forgotten.
        if (!Of(s_vectorBaseSwitch).Value && _enabledChartIds.Contains(OnaPlotter.Utilities.BuiltInCharts.OsmVectorIdentifier))
            await SetQuietAsync(s_vectorBaseSwitch, true);
        await Save(SettingKeys.EnabledChartIds, string.Join('\n', _enabledChartIds));
    }

    // The map an older build kept while its switch was off must not come back
    // by itself (SettingKeys.VectorBaseSwitch). Its place in the draw order
    // stays, as with any chart switched off.
    private void ForgetVectorBaseSwitchedOff(HashSet<string> chartIds)
    {
        if (!Of(s_vectorBaseSwitch).Value) chartIds.Remove(OnaPlotter.Utilities.BuiltInCharts.OsmVectorIdentifier);
    }

    public async Task SetEnabledRoutesAsync(IEnumerable<string> ids)
    {
        var copy = ids.ToList();
        _enabledRouteIds.Clear();
        foreach (var id in copy) _enabledRouteIds.Add(id);
        await Save(SettingKeys.EnabledRouteIds, string.Join('\n', _enabledRouteIds));
    }

    public async Task SetQuickBarChartsAsync(IEnumerable<string> ids)
    {
        // Same materialise-first guard as SetChartOrderAsync - a caller
        // can hand us a LINQ view over _quickBarChartIds and the Clear()
        // would pull the rug out mid-iteration.
        var copy = ids.ToList();
        _quickBarChartIds.Clear();
        foreach (var id in copy) _quickBarChartIds.Add(id);
        await Save(SettingKeys.QuickBarChartIds, string.Join('\n', _quickBarChartIds));
        OnSettingsChanged?.Invoke();
    }

    public async Task SetChartOrderAsync(IEnumerable<string> ids)
    {
        // Materialise BEFORE clearing _chartOrder - otherwise a caller
        // passing `Settings.ChartOrder.Append(x)` (a LINQ enumerable
        // referencing _chartOrder) iterates an empty list and loses
        // every previously-ordered chart.
        var copy = ids.ToList();
        _chartOrder.Clear();
        foreach (var id in copy)
        {
            if (!string.IsNullOrEmpty(id) && !_chartOrder.Contains(id)) _chartOrder.Add(id);
        }
        await Save(SettingKeys.ChartOrder, string.Join('\n', _chartOrder));
        OnSettingsChanged?.Invoke();
    }

    // --- storage helpers: swallow read errors (missing key = default), propagate write errors ---

    private async Task Save(string key, string value)
    {
        try { await _store.SetAsync(key, value); }
        catch (Microsoft.JSInterop.JSException) { /* storage full or disabled - user sees nothing persisted; acceptable. */ }
        catch (Microsoft.JSInterop.JSDisconnectedException) { /* page tear-down race; tab closing while a settings toggle is in flight. */ }
    }

    private async Task RemoveKey(string key)
    {
        try { await _store.RemoveAsync(key); }
        catch (Microsoft.JSInterop.JSException) { /* storage disabled - nothing to remove. */ }
        catch (Microsoft.JSInterop.JSDisconnectedException) { /* page tear-down race. */ }
    }

    private async Task<string?> LoadString(string key)
    {
        if (_readTogether is { } values && values.TryGetValue(key, out var value)) return value;
        try { return await _store.GetAsync(key); }
        catch (Microsoft.JSInterop.JSException) { return null; }
        catch (Microsoft.JSInterop.JSDisconnectedException) { return null; }
    }

    private async Task<double> LoadDouble(string key, NumberRange range)
        => range.Hold(ParseNumber(await LoadString(key), range.Default));

    // A list keeps the stored order: the helm's draw order of the charts.
    private static void LoadIdsInto(string? raw, ICollection<string> target)
    {
        target.Clear();
        if (string.IsNullOrEmpty(raw)) return;
        foreach (var id in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            target.Add(id);
    }

    // Map view state is stored as "lat|lon|zoom" in one key. A single
    // tuple is cheaper to write (one JS interop per move) than three
    // separate keys, and the "|" delimiter is future-proof: a later
    // revision can append fields (bearing, pitch) without breaking
    // the parse of existing entries.
    //
    // Pragmatic policy: a malformed entry logs a single warning to
    // the browser console and leaves the three MapView* properties
    // null, which the Map page falls back on. We never surface the
    // parse error to the user.
    private void LoadMapView(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        var parts = raw.Split('|');
        if (parts.Length < 3)
        {
            _logger.LogWarning("[settings] mapView.v1 ignored: expected 'lat|lon|zoom', got '{Raw}'", raw);
            return;
        }
        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)
            || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var zoom))
        {
            _logger.LogWarning("[settings] mapView.v1 ignored: '{Raw}' is not three numbers", raw);
            return;
        }
        // Basic sanity bounds; out-of-range likely means a corrupt
        // entry rather than a legitimate pick. World-wrapping at 180
        // is handled by the chart itself.
        // Written to fail for "NaN", which parses.
        if (lat is not (>= -90 and <= 90) || lon is not (>= -540 and <= 540) || zoom is < 0 or > 25)
        {
            _logger.LogWarning("[settings] mapView.v1 ignored: '{Raw}' is out of range", raw);
            return;
        }
        MapViewLat = lat;
        MapViewLon = lon;
        MapViewZoom = zoom;
    }

    public async Task SetMapViewAsync(double lat, double lon, int zoom)
    {
        // The chart goes on past 180, turn after turn; read back, a longitude
        // beyond 540 counts as corrupt.
        lon = OnaPlotter.Utilities.ChartPosition.WithinHalfTurn(lon);
        MapViewLat = lat;
        MapViewLon = lon;
        MapViewZoom = zoom;
        var serialized = string.Format(CultureInfo.InvariantCulture,
            "{0:G9}|{1:G9}|{2}", lat, lon, zoom);
        await Save(SettingKeys.MapView, serialized);
        // No OnSettingsChanged fire here: the map view is purely
        // client-local and firing on every pan would cascade through
        // every settings subscriber for no gain.
    }

    // Fan-out: SignalKBaseUrl re-resolves its origin off the new flag;
    // SignalkClient drops + reopens its WebSocket.
    public Task SetStandaloneModeAsync(bool value) => SetAsync(s_standaloneMode, value);

    // The normaliser strips path / query and lower-cases the host, so a
    // trailing slash or copy-pasted path round-trips cleanly. An empty or
    // unparseable value persists as "" and SignalKBaseUrl falls back to the
    // auto-detected origin.
    public Task SetStandaloneServerUrlAsync(string value) => SetAsync(s_standaloneServerUrl, value);

    public Task SetRememberSessionAsync(bool value) => SetAsync(s_rememberSession, value);

    public async Task SetRememberPasswordAsync(bool value)
    {
        await SetQuietAsync(s_rememberPassword, value);
        // When the helm flips the flag OFF, also wipe any previously
        // persisted password. Without this, an opt-out leaves the
        // value sitting in localStorage where the next opt-in (or a
        // bug, or an XSS) could pick it up. The in-memory copy is
        // wiped too so the UI text field clears on the same render.
        if (!value) await ClearStoredPasswordAsync();
        OnSettingsChanged?.Invoke();
    }

    // The username is informational, not a credential, and storing the
    // password isn't a server-state change (the auto-login flow re-issues
    // a JWT on its own schedule), so neither fans out OnSettingsChanged;
    // that would cascade into the WS reconnect path for no reason.
    public Task SetStoredUsernameAsync(string value) => SetQuietAsync(s_storedUsername, value ?? "");

    public Task SetStoredPasswordAsync(string server, string password) =>
        SetQuietAsync(s_storedPassword, $"{server} {password}");

    public Task ClearStoredPasswordAsync() =>
        Of(s_storedPassword).Value.Length == 0 ? Task.CompletedTask : SetQuietAsync(s_storedPassword, "");

    /// <summary>Normalise a helm-supplied SignalK server URL into
    /// scheme + host + port (no path, no query, no fragment, host
    /// lower-cased). Returns an empty string for null / whitespace /
    /// unparseable input rather than throwing - the resolver falls
    /// back to the auto-detected origin in that case.</summary>
    internal static string NormalizeStandaloneUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var trimmed = raw.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return "";
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return "";
        // Uri.Port is -1 for the default-port case; substitute the
        // scheme default so we always emit an explicit port. Keeps
        // resolved BaseUrl strings comparable across reloads.
        var port = uri.IsDefaultPort
            ? (uri.Scheme == Uri.UriSchemeHttps ? 443 : 80)
            : uri.Port;
        return $"{uri.Scheme}://{uri.Host.ToLowerInvariant()}:{port}";
    }
}
