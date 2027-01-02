using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Settings;

/// <summary>
/// Narrow surface for "what's drawn on the map" toggles. Excludes
/// chart selection (lives in <see cref="IChartSettings"/>) and
/// alarm thresholds (<see cref="IAlarmThresholds"/>) on purpose -
/// this is overlay visibility + opacity + harbour mode + display
/// density flags.
///
/// <para>Narrow slice of <see cref="IAppSettings"/>.
/// </para>
/// </summary>
public interface IMapDisplaySettings
{
    /// <summary>"north" / "course" / "head". Drives chart rotation.</summary>
    string MapOrientation { get; }

    /// <summary>Helm-picked source for the chart boat-icon
    /// rotation: <c>"headingTrue"</c>, <c>"headingMagnetic"</c>,
    /// <c>"cogTrue"</c>, <c>"cogMagnetic"</c>. Default:
    /// <see cref="SettingDefaults.ShipOrientationSource"/> (marine charts are
    /// north-true; digital compasses with a true-heading output are the
    /// most accurate live source). Distinct from
    /// <see cref="INavPreferences.PreferMagneticHeading"/>
    /// / <see cref="INavPreferences.PreferMagneticCourse"/>
    /// which decide which variant the HDG / COG NUMERIC readouts
    /// pick: this setting picks the FIELD that drives the boat-icon
    /// arrow. Falls back through the four fields in
    /// <see cref="OnaPlotter.Utilities.ShipOrientationResolver"/>'s
    /// chain when the picked source isn't published.</summary>
    string ShipOrientationSource { get; }

    /// <summary>When true, the map auto-pans to follow the boat.</summary>
    bool FollowBoat { get; }

    /// <summary>How far a followed boat is moved astern from the middle of
    /// the free chart, percent of its height or width, so that more chart lies
    /// ahead; one of
    /// <see cref="OnaPlotter.Utilities.FollowChoices.LookAheadPercents"/>, 0 is
    /// off. Default: <see cref="SettingDefaults.FollowLookAheadPercent"/>.</summary>
    int FollowLookAheadPercent { get; }

    /// <summary>How long after a pan of the helm's own the chart follows the
    /// boat again, seconds; one of
    /// <see cref="OnaPlotter.Utilities.FollowChoices.ResumeSeconds"/>, 0 is
    /// never. Default: <see cref="SettingDefaults.FollowResumeSeconds"/>.</summary>
    int FollowResumeSeconds { get; }

    /// <summary>Layline overlay visibility. Independent toggle from
    /// <see cref="ShipLinesVisible"/> - helms who motor never want
    /// laylines, helms who race want them visible without losing the
    /// COG vector + current arrow that the master gate covers. Same
    /// flag drives the Map and SailSteer layline overlays.</summary>
    bool LaylinesVisible { get; }

    /// <summary>Master gate for own-ship informational lines on the
    /// chart: COG vector (with tip + time/distance label) and tidal
    /// current arrow. Off declutters the chart for
    /// helms (or for racing) who want to see only the boat icon and
    /// active-route guidance. Default: <see cref="SettingDefaults.ShipLinesVisible"/>.
    /// <para>The bearing line is NOT gated by this flag -
    /// it's navigation guidance, not info, and hiding it mid-
    /// leg would be a foot-gun. It shows automatically when a route
    /// is active.</para></summary>
    bool ShipLinesVisible { get; }

    /// <summary>Ship-track visibility. Master gate for BOTH the
    /// local in-memory SOG-coloured trail AND the SignalK history
    /// polyline: the local trail is the "live cursor" that fills
    /// the window between server-track refetches, the server track
    /// is the periodic catch-up. One toggle covers both because the
    /// local trail has no value on its own (a perf optimisation to avoid hammering /history/values
    /// every second). Default: <see cref="SettingDefaults.ServerTrackVisible"/>, the
    /// trail-of-record on the chart out of the box.</summary>
    bool ServerTrackVisible { get; }

    /// <summary>Server-side ship-track helm-picked window, one of
    /// <see cref="OnaPlotter.Utilities.TrackChoices.Durations"/>.
    /// Default: <see cref="SettingDefaults.ServerTrackDuration"/> - a fresh helm
    /// sees their full history-of-record without having to dig into the
    /// dropdown.</summary>
    string ServerTrackDuration { get; }

    /// <summary>Server-side ship-track sampling resolution, one of
    /// <see cref="OnaPlotter.Utilities.TrackChoices.Resolutions"/>. Default:
    /// <see cref="SettingDefaults.ServerTrackResolution"/>, which pairs with the
    /// duration's default to keep the payload sane on a fresh helm's
    /// first load.</summary>
    string ServerTrackResolution { get; }

    /// <summary>Server-side ship-track clip-to-bounds filter. Default:
    /// <see cref="SettingDefaults.ServerTrackWithinBounds"/>, as the long polyline is
    /// interesting in the local area, not for paint-the-globe; the chart re-clips on pan/zoom
    /// without re-fetching.</summary>
    bool ServerTrackWithinBounds { get; }

    /// <summary>AIS Aids to Navigation visible on the map.</summary>
    bool AtonsVisible { get; }

    /// <summary>AIS vessel name labels (per-target tooltips) visible on
    /// the map. Default: <see cref="SettingDefaults.AisLabelsVisible"/>.
    /// <see cref="HarborMode"/> also suppresses
    /// labels while it's on; this flag is the persistent helm choice.
    /// Effective: labels render only when both are favourable
    /// (<c>AisLabelsVisible AND !HarborMode</c>); a distress beacon's
    /// label renders regardless.</summary>
    bool AisLabelsVisible { get; }

    /// <summary>The rain radar's opacity, a fraction. Default and range:
    /// <see cref="SettingDefaults.RainRadarOpacity"/>.</summary>
    double RainRadarOpacity { get; }

    /// <summary>Chart-display CSS contrast, percent;
    /// <see cref="OnaPlotter.Utilities.ChartFilter.DefaultPercent"/> is no
    /// filter. Default and range:
    /// <see cref="SettingDefaults.ChartContrastPercent"/>.
    /// Helm boosts this when raster chart PNGs read washed-out at
    /// noon or on a sunlit screen.</summary>
    int ChartContrastPercent { get; }

    /// <summary>Chart-display CSS saturation, percent, as contrast. Lowered
    /// to dampen over-saturated raster charts, raised to pop the depth-tinted
    /// areas of muddier ones.</summary>
    int ChartSaturationPercent { get; }

    /// <summary>Chart-display CSS brightness, percent, as contrast. The helm
    /// typically pulls this down at night, to take chart glare off a dark
    /// cockpit.</summary>
    int ChartBrightnessPercent { get; }

    /// <summary>Chart upscale ("overzoom") master flag. Default:
    /// <see cref="SettingDefaults.ChartUpscaleEnabled"/>, as past a chart's native
    /// zoom the helm would see grey. When true, the chart
    /// GPU-upscales a layer's tiles at <c>maxNativeZoom</c> when the helm
    /// zooms past it.</summary>
    bool ChartUpscaleEnabled { get; }

    /// <summary>Chart upscale levels, each one doubling a tile's size.
    /// Default and range: <see cref="SettingDefaults.ChartUpscaleLevels"/>.</summary>
    int ChartUpscaleLevels { get; }

    /// <summary>The chart's theme: the page's own or one of its own, which
    /// night mode wins over. Default: <see cref="SettingDefaults.ChartTheme"/>.</summary>
    ChartThemeChoice ChartTheme { get; }

    /// <summary>Harbour mode: bundled AIS + collision suppressions.
    /// In-memory only - never persisted (see settings rationale).</summary>
    bool HarborMode { get; }

    /// <summary>Big-type mode: scales corner HUD values up for
    /// across-cockpit readability.</summary>
    bool BigType { get; }

    /// <summary>How every readout writes a position. Default:
    /// <see cref="SettingDefaults.PositionFormat"/>, as on the paper chart and the
    /// VHF.</summary>
    CoordinateFormat PositionFormat { get; }

    /// <summary>Whose units this device shows and takes: the server's or a
    /// set of its own. What they are now is
    /// <see cref="IUnitPreferences.Current"/>'s. No value of a setting
    /// ever depends on it. Default: <see cref="SettingDefaults.Units"/>.</summary>
    UnitChoice Units { get; }

    /// <summary>When true, every corner HUD panel renders expanded
    /// regardless of click.</summary>
    bool ExpandAllHud { get; }

    /// <summary>When true, the dedicated Autopilot control card is
    /// rendered on the map.</summary>
    bool ShowAutopilotHud { get; }

    /// <summary>When true, the dedicated Radar control card is
    /// rendered on the map.</summary>
    bool ShowRadarHud { get; }

    /// <summary>When true, the weather forecast card is rendered on the
    /// map (only while the server has a weather provider).</summary>
    bool ShowWeatherHud { get; }

    /// <summary>When true, the active route's waypoint labels carry the
    /// forecast for each waypoint's ETA (not on a compact map).</summary>
    bool RouteForecastLabels { get; }

    /// <summary>When true, the chart shows the forecast wind, with the bar
    /// that chooses its time.</summary>
    bool WindForecastVisible { get; }

    /// <summary>When true, the chart shows the tidal current, for the time of
    /// the same bar.</summary>
    bool TidalCurrentVisible { get; }

    /// <summary>When true, the four corner HUD cards (top-left
    /// SOG/COG/Pos, top-right Wind, bottom-left Depth, bottom-right
    /// Heading) are rendered on the map. Default:
    /// <see cref="SettingDefaults.ShowDefaultHud"/>;
    /// a helm running an external instrument cluster (or doing a clean
    /// chart screenshot) can declutter the corners without losing
    /// the autopilot / radar / route HUDs which have their own
    /// switches.</summary>
    bool ShowDefaultHud { get; }

    /// <summary>How far ahead the OWN-vessel COG vector projects, in
    /// minutes. Drives the dashed predictor line + endpoint label
    /// ('Nmin / N.Nnm') on the chart. Helm-tunable so a coastal cruiser
    /// at 5 kn and a passage at 8 kn can pick a useful look-ahead
    /// independently of the AIS-target setting below. Default and range:
    /// <see cref="SettingDefaults.OwnCogVectorMinutes"/>.</summary>
    double OwnCogVectorMinutes { get; }

    /// <summary>How far ahead AIS-target COG vectors project, in
    /// minutes. Independent of <see cref="OwnCogVectorMinutes"/> so a
    /// helm in a busy harbour can shorten target vectors to declutter
    /// without affecting their own predictor. Default and range:
    /// <see cref="SettingDefaults.AisCogVectorMinutes"/>.</summary>
    double AisCogVectorMinutes { get; }

    /// <summary>
    /// When an AIS target stops emitting evidence (no position / motion /
    /// static-data delta) for this many minutes, the chart fades its marker
    /// to the stale-floor opacity and hides its name label. The threshold
    /// is keyed off <see cref="OnaPlotter.Models.AisVessel.LastAisSeen"/>
    /// so plugin-emitted derivative paths (sensors.ais.*, distance-to-self)
    /// don't disguise the silence. Default and range:
    /// <see cref="SettingDefaults.AisInactiveMinutes"/>. Pairs with
    /// <see cref="AisRemoveMinutes"/>, which must always be greater than or
    /// equal so the inactive band exists before the remove band kicks in.
    /// </summary>
    double AisInactiveMinutes { get; }

    /// <summary>
    /// Hard removal window: an AIS target whose
    /// <see cref="OnaPlotter.Models.AisVessel.LastAisSeen"/> is older than
    /// this is dropped from <see cref="OnaPlotter.Services.AisStore"/>
    /// entirely so it disappears from the chart, alarms, and HUD lists.
    /// Default and range: <see cref="SettingDefaults.AisRemoveMinutes"/>;
    /// at least <see cref="AisInactiveMinutes"/>, as a remove window
    /// below inactive would skip the faded "still on chart" band and look
    /// like a flicker to the helm.
    /// </summary>
    double AisRemoveMinutes { get; }

    /// <summary>Show the tide row + extras on the depth HUD card +
    /// Dashboard. Default: <see cref="SettingDefaults.TideVisible"/>;
    /// helms in non-tidal waters (lakes,
    /// inland canals) or who run a server without a tide plugin
    /// can hide the empty / irrelevant slot. Persisted as
    /// <c>tideVisible.v1</c>.</summary>
    bool TideVisible { get; }

    /// <summary>Whether the chart paints helm-configured concentric
    /// distance rings centred on own boat. Pure visual scaffolding -
    /// no alarm semantics. Ring N of
    /// <see cref="DistanceRingsCount"/> sits at N times
    /// <see cref="DistanceRingsBaseNm"/>. Default:
    /// <see cref="SettingDefaults.DistanceRingsEnabled"/>, a clean chart for a
    /// fresh helm; opt-in from Settings -> Display.</summary>
    bool DistanceRingsEnabled { get; }

    /// <summary>Base ring radius in nautical miles. Default and range:
    /// <see cref="SettingDefaults.DistanceRingsBaseNm"/>, held at the setter so a
    /// stray zero or negative can't collapse the rings, nor a fat-fingered
    /// entry paint them outside the visible chart.</summary>
    double DistanceRingsBaseNm { get; }

    /// <summary>Number of concentric distance rings to draw. Default and
    /// range: <see cref="SettingDefaults.DistanceRingsCount"/>; with no ring there
    /// is nothing to draw, with too many the chart turns into a
    /// bullseye.</summary>
    int DistanceRingsCount { get; }

    /// <summary>Whether the radar overlay paints concentric range
    /// rings centred on own boat. Each ring sits at an evenly-spaced
    /// fraction of the radar's current range (1/N, 2/N, ..., N/N).
    /// Helm aid: read "how far is the sweep showing me" at a glance
    /// without checking the range chip in the HUD. Default:
    /// <see cref="SettingDefaults.RadarRangeRingsEnabled"/>.</summary>
    bool RadarRangeRingsEnabled { get; }

    /// <summary>How many concentric rings to draw when
    /// <see cref="RadarRangeRingsEnabled"/> is true. Default and range:
    /// <see cref="SettingDefaults.RadarRangeRingsCount"/>; with no ring there is
    /// nothing to draw, with too many the chart turns into a
    /// bullseye.</summary>
    int RadarRangeRingsCount { get; }

    /// <summary>Helm-tunable trim in degrees, added to every spoke's
    /// angle on top of the radar's own <c>bearingAlignment</c>
    /// control. It corrects a misalignment the helm sees against the
    /// chart. Default and range:
    /// <see cref="SettingDefaults.RadarBearingCorrectionDeg"/>; persisted as
    /// <c>radarBearingCorrection.v1</c>.</summary>
    double RadarBearingCorrectionDeg { get; }

    /// <summary>When true, the radar overlay prefers the wire spoke's
    /// optional <c>bearing</c> field over own heading and paints it
    /// directly. When false, a spoke is placed at
    /// <c>angle</c> plus the boat's true heading, and the wire bearing
    /// is used only while the plotter has no true heading.
    /// <para>Default: <see cref="SettingDefaults.RadarUseWireBearing"/>, because
    /// mayara fills <c>bearing</c> as
    /// heading plus angle from the radar's own heading input when one is
    /// wired (which may be magnetic), else from the server's
    /// <c>navigation.headingTrue</c>, and omits it without either.
    /// Preferring it is right only when the radar's heading input is
    /// true.</para></summary>
    bool RadarUseWireBearing { get; }

    /// <summary>Helm setting "Hide weak radar returns": the overlay
    /// leaves normal returns below the radar legend's medium-return
    /// level transparent (sea clutter). Default:
    /// <see cref="SettingDefaults.RadarClutterFilter"/>: every return the radar
    /// reports is painted, because the weak ones are often the
    /// small craft and buoys at range. Persisted as
    /// <c>radarClutterFilter.v1</c>.</summary>
    bool RadarClutterFilter { get; }

    Task SetMapOrientationAsync(string value);
    Task SetShipOrientationSourceAsync(string value);
    Task SetFollowBoatAsync(bool value);
    Task SetFollowLookAheadPercentAsync(int value);
    Task SetFollowResumeSecondsAsync(int value);
    Task SetLaylinesVisibleAsync(bool value);
    Task SetShipLinesVisibleAsync(bool value);
    Task SetServerTrackVisibleAsync(bool value);
    Task SetServerTrackDurationAsync(string value);
    Task SetServerTrackResolutionAsync(string value);
    Task SetServerTrackWithinBoundsAsync(bool value);
    Task SetAtonsVisibleAsync(bool value);
    Task SetAisLabelsVisibleAsync(bool value);
    Task SetRainRadarOpacityAsync(double value);
    Task SetChartContrastPercentAsync(int value);
    Task SetChartSaturationPercentAsync(int value);
    Task SetChartBrightnessPercentAsync(int value);
    Task SetChartUpscaleEnabledAsync(bool value);
    Task SetChartUpscaleLevelsAsync(int value);
    Task SetChartThemeAsync(ChartThemeChoice value);
    Task SetHarborModeAsync(bool value);
    Task SetBigTypeAsync(bool value);
    Task SetPositionFormatAsync(CoordinateFormat value);
    Task SetUnitsAsync(UnitChoice value);
    Task SetExpandAllHudAsync(bool value);
    Task SetShowAutopilotHudAsync(bool value);
    Task SetShowRadarHudAsync(bool value);
    Task SetShowWeatherHudAsync(bool value);
    Task SetRouteForecastLabelsAsync(bool value);
    Task SetWindForecastVisibleAsync(bool value);
    Task SetTidalCurrentVisibleAsync(bool value);
    Task SetShowDefaultHudAsync(bool value);
    Task SetOwnCogVectorMinutesAsync(double value);
    Task SetAisCogVectorMinutesAsync(double value);
    Task SetAisInactiveMinutesAsync(double value);
    Task SetAisRemoveMinutesAsync(double value);
    Task SetDistanceRingsEnabledAsync(bool value);
    Task SetDistanceRingsBaseNmAsync(double value);
    Task SetDistanceRingsCountAsync(int value);
    Task SetRadarRangeRingsEnabledAsync(bool value);
    Task SetRadarRangeRingsCountAsync(int value);
    Task SetRadarUseWireBearingAsync(bool value);
    Task SetRadarClutterFilterAsync(bool value);
    Task SetRadarBearingCorrectionDegAsync(double value);
    Task SetTideVisibleAsync(bool value);
}
