namespace OnaPlotter.Utilities;

/// <summary>
/// Centralised SignalK path-string constants. Lives here rather than
/// scattered across DTOs and switch cases so a typo in one place
/// (silent delta-ignore in production with no compile error) becomes
/// a compile-time mistake instead.
///
/// <para>Layout mirrors the SignalK path tree: nested static classes
/// match dot-separated path segments. Reading a call site as
/// <c>SkPaths.Navigation.Position</c> tracks the wire format
/// (<c>"navigation.position"</c>) one-for-one while staying typo-safe.</para>
///
/// <para>Only paths used in two or more files live here; one-shot
/// references stay inline at the use site since lifting them out
/// adds indirection without dedup payoff.</para>
/// </summary>
public static class SkPaths
{
    public static class Steering
    {
        /// <summary>Rudder angle, negative to port.</summary>
        public const string RudderAngle = "steering.rudderAngle";

        public static class Autopilot
        {
            /// <summary>"standby", "auto", "wind", "route", ...
            /// (<see cref="AutopilotStates"/>).</summary>
            public const string State = "steering.autopilot.state";
            public const string TargetHeadingTrue = "steering.autopilot.target.headingTrue";
            public const string TargetHeadingMagnetic = "steering.autopilot.target.headingMagnetic";
            public const string TargetWindAngleApparent = "steering.autopilot.target.windAngleApparent";
            /// <summary>Where some autopilot plugins publish the rudder
            /// instead of <see cref="Steering.RudderAngle"/>.</summary>
            public const string RudderAngle = "steering.autopilot.rudderAngle";
        }
    }

    public static class Navigation
    {
        public const string Position = "navigation.position";
        public const string SpeedOverGround = "navigation.speedOverGround";
        /// <summary>Speed through water in m/s (NMEA VHW / PGN 128259).
        /// Surfaced alongside SOG in the top-left HUD so the helm can
        /// read current effect at a glance (SOG-STW =~ current along
        /// track). Optional; servers without a paddlewheel / sonic-log
        /// transducer leave it absent and the row stays dormant.</summary>
        public const string SpeedThroughWater = "navigation.speedThroughWater";
        public const string CourseOverGroundTrue = "navigation.courseOverGroundTrue";
        public const string CourseOverGroundMagnetic = "navigation.courseOverGroundMagnetic";
        public const string HeadingTrue = "navigation.headingTrue";
        public const string HeadingMagnetic = "navigation.headingMagnetic";
        public const string State = "navigation.state";

        /// <summary>Per-target closest approach published by the Signal K
        /// Collision Alerts plugin on each target's own context:
        /// <c>{ distance: m, timeTo: s }</c> while the approach is ahead,
        /// null once the target diverges, leaves range or vanishes.</summary>
        public const string ClosestApproach = "navigation.closestApproach";

        /// <summary>Own-vessel paths of the Signal K Collision Alerts plugin.</summary>
        public static class CollisionAlerts
        {
            /// <summary>1 while the plugin's alarms are paused, 0 otherwise.
            /// A PUT of 1 pauses, 0 resumes.</summary>
            public const string Paused = "navigation.collisionAlerts.paused";

            /// <summary>Status heartbeat
            /// <c>{ evaluating, preset, quiet }</c>; absent on plugin
            /// versions that do not publish it.</summary>
            public const string Status = "navigation.collisionAlerts.status";
        }

        public static class Anchor
        {
            public const string Position = "navigation.anchor.position";
            public const string CurrentRadius = "navigation.anchor.currentRadius";
            public const string MaxRadius = "navigation.anchor.maxRadius";
            // v2.0.0+ paths - only published when the
            // signalk-anchoralarm-plugin is at least v2 and the helm
            // has the corresponding rode-counter / depth sensor wired.
            // Plumbing them all the way through means the HUD picks
            // the readouts up when they appear without a code change
            // landing first.
            public const string BearingTrue = "navigation.anchor.bearingTrue";
            public const string ApparentBearing = "navigation.anchor.apparentBearing";
            public const string RodeLength = "navigation.anchor.rodeLength";
            public const string DistanceFromBow = "navigation.anchor.distanceFromBow";
        }

        public static class Course
        {
            public const string ActiveRoute = "navigation.course.activeRoute";
            public const string ActiveRouteName = "navigation.course.activeRoute.name";
            public const string ActiveRouteHref = "navigation.course.activeRoute.href";
            public const string ActiveRoutePointIndex = "navigation.course.activeRoute.pointIndex";
            public const string ActiveRoutePointTotal = "navigation.course.activeRoute.pointTotal";
            public const string ActiveRouteReverse = "navigation.course.activeRoute.reverse";
            public const string NextPoint = "navigation.course.nextPoint";
            public const string NextPointPosition = "navigation.course.nextPoint.position";
            public const string PreviousPointPosition = "navigation.course.previousPoint.position";
            // Server-published arrival-circle radius in metres. The
            // course-provider plugin uses this same value to fire
            // arrivalCircleEntered, so reading it here lets the local
            // chart ring + APPROACH alarm threshold agree with the
            // server's "you've arrived" boundary instead of the helm-
            // configured fallback drifting from it.
            public const string ArrivalCircle = "navigation.course.arrivalCircle";

            public static class CalcValues
            {
                public const string BearingTrue = "navigation.course.calcValues.bearingTrue";
                public const string Distance = "navigation.course.calcValues.distance";
                public const string CrossTrackError = "navigation.course.calcValues.crossTrackError";
                public const string TimeToGo = "navigation.course.calcValues.timeToGo";
                public const string VelocityMadeGood = "navigation.course.calcValues.velocityMadeGood";
                public const string RouteDistance = "navigation.course.calcValues.route.distance";
                public const string RouteTimeToGo = "navigation.course.calcValues.route.timeToGo";
                public const string PerpendicularPassed = "navigation.course.calcValues.perpendicularPassed";
                public const string ArrivalCircleEntered = "navigation.course.calcValues.arrivalCircleEntered";
            }
        }
    }

    public static class Environment
    {
        public static class Wind
        {
            public const string AngleApparent = "environment.wind.angleApparent";
            public const string SpeedApparent = "environment.wind.speedApparent";
            public const string AngleTrueWater = "environment.wind.angleTrueWater";
            public const string SpeedTrue = "environment.wind.speedTrue";
            public const string DirectionTrue = "environment.wind.directionTrue";
        }

        public static class Current
        {
            /// <summary>True direction the current flows TO (radians).</summary>
            public const string SetTrue = "environment.current.setTrue";
            /// <summary>Current speed (m/s).</summary>
            public const string Drift = "environment.current.drift";
        }

        public static class Depth
        {
            /// <summary>Depth of water under the transducer (m). The
            /// SK driver subtracts the transducer mounting offset from
            /// the raw echo so this is the metres of water clear of
            /// the sensor face; downstream consumers add the helm-
            /// configured draft to get clearance under the keel.
            /// History API consumes this so the trip-detail panel +
            /// the on-map polyline hover can show recorded depth.</summary>
            public const string BelowTransducer = "environment.depth.belowTransducer";
            /// <summary>Metres from the keel bottom to the seabed.</summary>
            public const string BelowKeel = "environment.depth.belowKeel";
            /// <summary>Metres from the waterline to the seabed.</summary>
            public const string BelowSurface = "environment.depth.belowSurface";
        }

        public static class Tide
        {
            /// <summary>Metres from the vessel to the tide station the
            /// prediction comes from (signalk-tides, only when the
            /// station was chosen by position; null otherwise).</summary>
            public const string StationDistance = "environment.tide.stationDistance";
        }
    }
}
