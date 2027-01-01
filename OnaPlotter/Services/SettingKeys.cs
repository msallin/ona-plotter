namespace OnaPlotter.Services;

/// <summary>
/// Every <see cref="IKeyValueStore"/> key the settings services persist,
/// declared once so Load and Save sites cannot drift apart.
/// <para>
/// Naming: "&lt;camelCaseName&gt;.vN", where N is the schema version of the
/// stored value. Bump N on a breaking format change (bool to enum string,
/// scalar to struct) so a stale value reads as "missing, use default"
/// instead of a parse failure. Settings are not migrated: a renamed key or
/// a new format starts from the default.
/// </para>
/// </summary>
public static class SettingKeys
{
    public const string NightMode = "nightMode.v1";
    public const string NightModeAuto = "nightModeAuto.v1";
    public const string LastManualNightOverrideSunCluster = "lastManualNightOverrideSunCluster.v1";
    public const string ChartsSeeded = "chartsSeeded.v1";
    public const string Theme = "theme.v1";
    public const string WindHeroMode = "windHeroMode.v1";
    public const string MapOrientation = "mapOrientation.v1";
    public const string ShipOrientationSource = "shipOrientationSource.v1";
    public const string FollowBoat = "followBoat.v1";
    public const string FollowLookAheadPercent = "followLookAheadPercent.v1";
    public const string FollowResumeSeconds = "followResumeSeconds.v1";
    public const string LaylinesVisible = "laylinesVisible.v1";
    public const string ShipLinesVisible = "shipLinesVisible.v1";
    public const string ServerTrackVisible = "serverTrackVisible.v1";
    public const string ServerTrackDuration = "serverTrackDuration.v1";
    public const string ServerTrackResolution = "serverTrackResolution.v1";
    public const string ServerTrackWithinBounds = "serverTrackWithinBounds.v1";
    public const string AtonsVisible = "atonsVisible.v1";
    public const string AisLabelsVisible = "aisLabelsVisible.v1";
    public const string RainRadarOpacity = "weatherOverlayOpacity.v1";
    public const string ChartContrastPercent = "chartContrastPercent.v1";
    public const string ChartSaturationPercent = "chartSaturationPercent.v1";
    public const string ChartBrightnessPercent = "chartBrightnessPercent.v1";
    public const string ChartUpscaleEnabled = "chartUpscaleEnabled.v1";
    public const string ChartUpscaleLevels = "chartUpscaleLevels.v1";
    /// <summary>The Settings switch builds up to v0.15 listed the vector base
    /// map with. While it was off they kept a chosen map quietly. It is saved
    /// as on with every choice of the map, so a choice without it is such a
    /// leftover, and an older build finds the map it is to draw.</summary>
    public const string VectorBaseSwitch = "vectorBasePrototype.v1";
    public const string VectorBaseTileUrl = "vectorBaseTileUrl.v1";
    public const string SidebarCollapsed = "sidebarCollapsed.v1";
    public const string DepthAlarmThreshold = "depthAlarmThreshold.v1";
    public const string CpaAlarmNm = "cpaAlarmNm.v1";
    public const string TcpaAlarmMin = "tcpaAlarmMin.v1";
    public const string CpaSailingArea = "cpaSailingArea.v1";
    public const string CpaWarnNm = "cpaWarnNm.v1";
    public const string TcpaWarnMin = "tcpaWarnMin.v1";
    public const string CpaWarnAudible = "cpaWarnAudible.v1";
    public const string WindShiftAlarmThreshold = "windShiftAlarmThreshold.v1";
    public const string WindShiftLookbackMinutes = "windShiftLookbackMinutes.v1";
    public const string WindShiftMinTrueWindSpeed = "windShiftMinTrueWindSpeed.v1";
    public const string AnchorTideSafetyMargin = "anchorTideSafetyMargin.v1";
    public const string AnchorTideHorizonHours = "anchorTideHorizonHours.v1";
    public const string AnchorAutoRadiusSafetyMargin = "anchorAutoRadiusSafetyMargin.v1";
    public const string AnchorChainLengthMeters = "anchorChainLengthMeters.v1";
    public const string AnchorIncompleteAlarmMinutes = "anchorIncompleteAlarmMinutes.v1";
    public const string DeadmanTimeoutMinutes = "deadmanTimeoutMinutes.v1";
    public const string DeadmanNightMinutes = "deadmanNightMinutes.v1";
    public const string SnoozeDurationMinutes = "snoozeDurationMinutes.v1";
    public const string BigType = "bigType.v1";
    public const string PositionFormat = "positionFormat.v1";
    public const string ChartTheme = "chartTheme.v1";
    public const string Units = "units.v1";
    public const string ExpandAllHud = "expandAllHud.v1";
    public const string SailingMode = "sailingMode.v1";
    public const string OwnVesselType = "ownVesselType.v1";
    public const string KeepScreenAwake = "keepScreenAwake.v1";
    public const string ServerSideApproachAlarms = "serverSideApproachAlarms.v1";
    public const string UseServerCollisionAlerts = "useServerCollisionAlerts.v1";
    public const string ShowKeyboardHints = "showKeyboardHints.v1";
    public const string ShowAutopilotHud = "showAutopilotHud.v1";
    public const string ShowRadarHud = "showRadarHud.v1";
    public const string ShowWeatherHud = "showWeatherHud.v1";
    public const string RouteForecastLabels = "routeForecastLabels.v1";
    public const string WindForecastVisible = "windForecastVisible.v1";
    public const string TidalCurrentVisible = "tidalCurrentVisible.v1";
    public const string ShowDefaultHud = "showDefaultHud.v1";
    public const string OwnCogVectorMinutes = "ownCogVectorMinutes.v1";
    public const string AisCogVectorMinutes = "aisCogVectorMinutes.v1";
    public const string AisInactiveMinutes = "aisInactiveMinutes.v1";
    public const string AisRemoveMinutes = "aisRemoveMinutes.v1";
    public const string TideVisible = "tideVisible.v1";
    public const string RadarRangeRingsEnabled = "radarRangeRingsEnabled.v1";
    public const string RadarRangeRingsCount = "radarRangeRingsCount.v1";
    public const string DistanceRingsEnabled = "distanceRingsEnabled.v1";
    public const string DistanceRingsBaseNm = "distanceRingsBaseNm.v1";
    public const string DistanceRingsCount = "distanceRingsCount.v1";
    public const string RadarUseWireBearing = "radarUseWireBearing.v1";
    public const string RadarClutterFilter = "radarClutterFilter.v1";
    public const string RadarBearingCorrection = "radarBearingCorrection.v1";
    public const string PreferMagneticHeading = "preferMagneticHeading.v1";
    public const string CogReadoutSource = "cogReadoutSource.v1";
    public const string OwnCogVectorSource = "ownCogVectorSource.v1";
    public const string AutoAdvanceWaypoints = "autoAdvanceWaypoints.v1";
    public const string ArrivalCircleMeters = "arrivalCircleMeters.v1";
    public const string MarinePoiFuel = "marinePoi.fuel.v1";
    public const string MarinePoiMarina = "marinePoi.marina.v1";
    public const string MarinePoiHarbour = "marinePoi.harbour.v1";
    public const string MarinePoiMooring = "marinePoi.mooring.v1";
    public const string MarinePoiSlipway = "marinePoi.slipway.v1";
    public const string MarinePoiPier = "marinePoi.pier.v1";
    public const string MarinePoiChandlery = "marinePoi.chandlery.v1";
    public const string MarinePoiDrinkingWater = "marinePoi.drinkingWater.v1";
    public const string MarinePoiPumpOut = "marinePoi.pumpOut.v1";
    public const string CrowsNestMarina = "crowsNest.marina.v1";
    public const string CrowsNestBoatRamp = "crowsNest.boatRamp.v1";
    public const string CrowsNestAnchorage = "crowsNest.anchorage.v1";
    public const string CrowsNestHazard = "crowsNest.hazard.v1";
    public const string CrowsNestBusiness = "crowsNest.business.v1";
    public const string CrowsNestBridge = "crowsNest.bridge.v1";
    public const string CrowsNestLock = "crowsNest.lock.v1";
    public const string CrowsNestDam = "crowsNest.dam.v1";
    public const string CrowsNestFerry = "crowsNest.ferry.v1";
    public const string CrowsNestInlet = "crowsNest.inlet.v1";
    public const string CrowsNestLocalKnowledge = "crowsNest.localKnowledge.v1";
    public const string CrowsNestAirport = "crowsNest.airport.v1";
    public const string CrowsNestOther = "crowsNest.other.v1";
    public const string EnabledChartIds = "enabledChartIds.v1";
    public const string EnabledRouteIds = "enabledRouteIds.v1";
    public const string ChartOrder = "chartOrder.v1";
    public const string DisabledAlarmRules = "disabledAlarmRules.v1";
    public const string MapView = "mapView.v1";
    public const string QuickBarChartIds = "quickBarChartIds.v1";
    public const string StandaloneMode = "standaloneMode.v1";
    public const string StandaloneServerUrl = "standaloneServerUrl.v1";
    public const string RememberSession = "rememberSession.v1";
    public const string RememberPassword = "rememberPassword.v1";
    public const string StandaloneUsername = "standaloneUsername.v1";
    public const string StandalonePassword = "standalonePassword.v2";
    // The login (Auth.TokenStore), not one of the settings.
    public const string Login = "auth.login.v2";
    public const string Polar = "polar.v1";

    // The password without its server. Read at start-up only to remove it: it
    // may be the password of a server used before the current one.
    public const string LegacyStandalonePassword = "standalonePassword.v1";
}
