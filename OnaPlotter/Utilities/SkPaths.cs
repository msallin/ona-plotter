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
    public const string Name = "name";
    public const string Mmsi = "mmsi";
    /// <summary>sbender9/signalk-buddylist-plugin: a vessel was added to the
    /// buddies or removed.</summary>
    public const string Buddy = "buddy";

    public static class Communication
    {
        public const string CallsignVhf = "communication.callsignVhf";
    }

    public static class Design
    {
        /// <summary>Draft in metres, of the voyage and at full load.</summary>
        public const string DraftCurrent = "design.draft.current";
        public const string DraftMaximum = "design.draft.maximum";
        public const string AisShipType = "design.aisShipType";
        /// <summary>By the schema an object with <c>overall</c>; some
        /// servers send that leaf itself.</summary>
        public const string Length = "design.length";
        public const string LengthOverall = "design.length.overall";
        public const string Beam = "design.beam";
    }

    /// <summary>The course provider's flags as notifications.</summary>
    public static class Notifications
    {
        public const string PerpendicularPassed = "notifications.navigation.course.perpendicularPassed";
        public const string ArrivalCircleEntered = "notifications.navigation.course.arrivalCircleEntered";
    }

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

    public static class Sensors
    {
        /// <summary>AIS transmitter class: "A", "B", "ATON", "BASE", "SAR".</summary>
        public const string AisClass = "sensors.ais.class";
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
        /// <summary>Radians, east positive.</summary>
        public const string MagneticVariation = "navigation.magneticVariation";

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
            public const string PreviousPoint = "navigation.course.previousPoint";
            public const string PreviousPointPosition = "navigation.course.previousPoint.position";
            // Server-published arrival-circle radius in metres. The
            // course-provider plugin uses this same value to fire
            // arrivalCircleEntered, so reading it here lets the local
            // chart ring + APPROACH alarm threshold agree with the
            // server's "you've arrived" boundary instead of the helm-
            // configured fallback drifting from it.
            public const string ArrivalCircle = "navigation.course.arrivalCircle";
            // When the server moves the route on by itself; servers without
            // the setting never send it.
            public const string AutoAdvance = "navigation.course.autoAdvance";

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
        /// <summary>"day", "dawn", "dusk" or "night".</summary>
        public const string Sun = "environment.sun";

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
            public const string HeightNow = "environment.tide.heightNow";
            public const string HeightHigh = "environment.tide.heightHigh";
            public const string HeightLow = "environment.tide.heightLow";
            public const string TimeHigh = "environment.tide.timeHigh";
            public const string TimeLow = "environment.tide.timeLow";
            public const string StationName = "environment.tide.stationName";
            /// <summary>Metres from the vessel to the tide station the
            /// prediction comes from (signalk-tides, only when the
            /// station was chosen by position; null otherwise).</summary>
            public const string StationDistance = "environment.tide.stationDistance";
        }
    }
}
