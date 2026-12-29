using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Map;

/// <summary>
/// Per-tick values the Map page computes for the HUD (they come from
/// page-level services rather than <see cref="NavigationData"/>). The one way
/// they reach <see cref="MapHud"/>: with a page render or with a tick
/// (<see cref="MapHud.RefreshAsync"/>).
/// </summary>
/// <param name="LastHeading">The sticky last heading with its reference; draws
/// the compass needle, and the COG ghost is put in its reference.</param>
/// <param name="AnchorDragging">The anchor alarm is dragging outside its max
/// radius.</param>
/// <param name="DepthTrendMetersPerMinute">Depth trend over the last minute,
/// positive when getting deeper; null hides the trend glyph.</param>
/// <param name="WaypointArrivalRadiusMeters">The server's arrival circle in
/// metres; 0 when it publishes none, and the route card says so.</param>
/// <param name="CourseStopping">A Stop Navigation tap awaits the server's
/// course clear: the route card dims, so the helm does not tap again.</param>
/// <param name="ActiveRouteDistanceTotal">Leg-by-leg length of the active route
/// in metres, from its geometry; null until the route is there.</param>
/// <param name="PositionFormat">How the position is written.</param>
/// <param name="Units">The helm's units.</param>
public readonly record struct HudLiveInputs(
    DirectionReading? LastHeading,
    bool AnchorDragging,
    double? DepthTrendMetersPerMinute,
    double WaypointArrivalRadiusMeters,
    bool CourseStopping,
    double? ActiveRouteDistanceTotal,
    CoordinateFormat PositionFormat,
    UnitSystem Units);

/// <summary>
/// Everything the HUD displays, quantised to just below what the helm can
/// see: angles to ~0.6 deg (0.01 rad), speeds, depths and heights to the
/// displayed tenth of their unit, positions to the displayed precision,
/// distances to a metre or less. Equal
/// snapshots mean an identical HUD, so <see cref="MapHud"/> repaints only
/// when this changes; sensor noise (a fluxgate compass wobbling 0.1 deg,
/// GPS SOG jitter at rest) doesn't. Every value MapHud or its child cards
/// read belongs in here, including the time-derived ones (depth
/// freshness badge, tide countdown, ETA); a missing field is a HUD that
/// silently stops updating. <see cref="StaleInstruments"/> carries most
/// stale badges; it lacks a fix, heading or log not confirmed yet, so those have
/// their own fields in <see cref="MotionPart"/>.
/// </summary>
public readonly record struct HudSnapshot(
    HudSnapshot.MotionPart Motion,
    HudSnapshot.WindPart Wind,
    HudSnapshot.DepthPart Depth,
    HudSnapshot.CoursePart Course,
    HudSnapshot.AnchorPart Anchor,
    HudSnapshot.AutopilotPart Autopilot,
    HudSnapshot.LivePart Live,
    UnitSystem Units,
    long StaleInstruments,
    long MinuteBucket)
{
    public readonly record struct MotionPart(
        // Whether there is a log decides which speed the race card shows.
        long Sog, long SogMean, long Stw, long StwMean, bool HasLog,
        long Cog, long CogTrueMean, long CogMagneticMean,
        // Which references are published and the variation decide the
        // T / M suffixes, the alternate heading and the conversions
        // (Directions), so each change repaints.
        long CogTrue, long CogMagnetic, bool PreferMagneticCourse, long Variation,
        long Hdg, long HdgTrue, long HdgMagnetic, bool PreferMagneticHeading,
        CoordinateFormat PositionFormat, long Lat, long Lon, bool PositionStale, bool HeadingStale);

    public readonly record struct WindPart(
        long Awa, long AwaMean, long Aws, long AwsMean,
        long Twa, long TwaMean, long Tws, long TwsMean, long Twd);

    public readonly record struct DepthPart(
        long BelowKeel, long BelowTransducer, long Grounding, FieldFreshness Freshness, long Draft,
        long TideNow, long TideHigh, long TideLow, long TideTimeHigh, long TideTimeLow,
        string? TideStation, RoundedDistance? TideStationDistance, bool TideStationFar,
        long CurrentDrift, long CurrentSet);

    public readonly record struct CoursePart(
        bool Active, long NextDist, long NextBrg, long NextVmg, long NextTtg, long Xte,
        string? RouteHref, string? RouteName, int? RoutePtIdx, int? RoutePtTotal, bool? RouteReverse,
        long RouteDistRem, long RouteTtg);

    public readonly record struct AnchorPart(
        bool Active, long Current, long Max, long Peak, long Lat, long Lon, bool PluginSilent);

    public readonly record struct AutopilotPart(
        // What a card shows, and whether it is live or only last reported.
        bool Held, string? State, bool Live,
        long TargetHeading, bool TargetHeadingLive,
        long TargetHeadingMagnetic, bool TargetHeadingMagneticLive,
        long TargetWindAngle, bool TargetWindAngleLive, long Rudder);

    public readonly record struct LivePart(
        long LastHeading, NorthReference? LastHeadingReference, bool AnchorDragging, long DepthTrend,
        long ArrivalRadius, bool CourseStopping, long RouteDistTotal);

    /// <summary>Quantises a nullable value; <see cref="long.MinValue"/>
    /// stands in for null so value equality stays exact.</summary>
    public static long Q(double? v, int decimals)
    {
        if (v is not double d || !double.IsFinite(d)) return long.MinValue;
        return (long)Math.Round(d * Math.Pow(10, decimals));
    }

    /// <summary>An SI value quantised to a tenth of the unit it is shown
    /// in.</summary>
    public static long Tenths(Unit unit, double? si) => Q(si is double v ? unit.FromSi(v) : null, 1);

    private static long Ticks(DateTime? t) => t?.Ticks ?? long.MinValue;

    public static HudSnapshot From(
        NavigationData data, INavigationAverages avg, in HudLiveInputs live, DateTime nowUtc)
    {
        bool hasTide = data.TideHeightNow is not null
            || data.TideTimeHigh is not null
            || data.TideTimeLow is not null;
        // Tide countdown and ETA read the clock at minute precision; the
        // bucket only ticks while one of them is on screen so an idle
        // HUD doesn't repaint every minute.
        long minute = hasTide || data.HasActiveCourse
            ? nowUtc.Ticks / TimeSpan.TicksPerMinute
            : 0;

        var units = live.Units;
        long Speed(double? ms) => Tenths(units.Speed, ms);
        long Depth(double? m) => Tenths(units.Depth, m);
        long Height(double? m) => Tenths(units.Height, m);

        return new(
            new MotionPart(
                Speed(data.SpeedOverGround), Speed(avg.SogMean30Sec),
                Speed(data.SpeedThroughWater), Speed(avg.StwMean30Sec), data.HasReading(InstrumentChannel.SpeedThroughWater),
                Q(data.CourseOverGround, 2), Q(avg.CogTrueMean30Sec, 2), Q(avg.CogMagneticMean30Sec, 2),
                Q(data.CourseOverGroundTrue, 2), Q(data.CourseOverGroundMagnetic, 2),
                data.PreferMagneticCourse, Q(data.MagneticVariation, 3),
                Q(data.Heading, 2), Q(data.HeadingTrue, 2), Q(data.HeadingMagnetic, 2),
                data.PreferMagneticHeading,
                live.PositionFormat,
                CoordinateText.ShownLat(data.Latitude, live.PositionFormat),
                CoordinateText.ShownLon(data.Longitude, live.PositionFormat),
                data.IsPositionStale, data.IsHeadingStale),
            new WindPart(
                Q(data.WindAngleApparent, 2), Q(avg.AwaMean30Sec, 2),
                Speed(data.WindSpeedApparent), Speed(avg.AwsMean1Min),
                Q(data.WindAngleTrue, 2), Q(avg.TwaMean30Sec, 2),
                Speed(data.WindSpeedTrue), Speed(avg.TwsMean1Min),
                Q(data.WindDirectionTrue, 2)),
            new DepthPart(
                // Grounding: the threshold tint also reads depths the
                // card shows no number for (below surface, last known).
                Depth(data.DepthBelowKeel), Depth(data.Depth), Depth(data.FreshGroundingDepth),
                data.DepthFreshness, Q(data.DraftFromSignalK, 1),
                Height(data.TideHeightNow), Height(data.TideHeightHigh), Height(data.TideHeightLow),
                Ticks(data.TideTimeHigh), Ticks(data.TideTimeLow),
                // The number the HUD shows, so "10 km" -> "11 km" repaints
                // and 10.49 -> 10.51 km (both "10 km") doesn't.
                data.TideStationName, TidePrediction.RoundDistance(data.TideStationDistance, units),
                TidePrediction.IsStationFar(data.TideStationDistance),
                Speed(data.CurrentDrift), Q(data.CurrentSet, 2)),
            new CoursePart(
                data.HasActiveCourse,
                Q(data.CourseNextPointDistance, 0), Q(data.CourseNextPointBearing, 2),
                Speed(data.CourseNextPointVmg), Q(data.CourseNextPointTimeToGo, 0),
                Q(data.CrossTrackError, 1),
                data.ActiveRouteHref, data.ActiveRouteName,
                // Route-level fields drive the "WP 3 of 7" chip and route-total
                // row; without them a waypoint advance would lag.
                data.ActiveRoutePointIndex, data.ActiveRoutePointTotal, data.ActiveRouteReverse,
                Q(data.ActiveRouteDistanceRemaining, 0), Q(data.ActiveRouteTimeToGo, 0)),
            new AnchorPart(
                data.AnchorActive,
                Q(data.AnchorDistance, 1), Q(data.AnchorMaxRadius, 1), Q(data.AnchorPeakRadius, 1),
                Q(data.AnchorLatitude, 6), Q(data.AnchorLongitude, 6), data.IsAnchorPluginSilent),
            new AutopilotPart(
                data.HasReading(InstrumentChannel.AutopilotState),
                data.AutopilotStateReported, data.IsLive(InstrumentChannel.AutopilotState),
                Q(data.Reported(InstrumentChannel.AutopilotTargetHeadingTrue), 2),
                data.IsLive(InstrumentChannel.AutopilotTargetHeadingTrue),
                Q(data.Reported(InstrumentChannel.AutopilotTargetHeadingMagnetic), 2),
                data.IsLive(InstrumentChannel.AutopilotTargetHeadingMagnetic),
                Q(data.Reported(InstrumentChannel.AutopilotTargetWindAngle), 2),
                data.IsLive(InstrumentChannel.AutopilotTargetWindAngle),
                Q(data.RudderAngle, 2)),
            new LivePart(
                Q(live.LastHeading?.Rad, 2), live.LastHeading?.Reference, live.AnchorDragging, Depth(live.DepthTrendMetersPerMinute),
                Q(live.WaypointArrivalRadiusMeters, 0), live.CourseStopping,
                Q(live.ActiveRouteDistanceTotal, 0)),
            units,
            data.StaleInstruments,
            minute);
    }
}
