namespace OnaPlotter.Models;

/// <summary>
/// Thread-safe, strongly-typed navigation state populated from SignalK delta updates.
/// All values use SI units per the SignalK spec (radians, m/s, meters).
/// Display conversion (knots, degrees, etc.) happens in the UI layer.
/// </summary>
public sealed class NavigationData
{
    private readonly Lock _lock = new();

    /// <summary>Bumped on every change to the course structure (active
    /// route, next / previous point, clear); see <see cref="CourseRevision"/>.</summary>
    private int _courseRevision;

    /// <summary>
    /// Changes whenever the course structure changes. Lets the REST course
    /// seed detect that a delta moved the course while its GET was in
    /// flight, so it can drop the older snapshot instead of clearing or
    /// resurrecting a route.
    /// </summary>
    public int CourseRevision => Volatile.Read(ref _courseRevision);

    public double? SpeedOverGround { get; private set; }
    /// <summary>Speed through water in m/s (from
    /// <c>navigation.speedThroughWater</c>, NMEA VHW / PGN 128259).
    /// Independent of SOG: STW reflects what a paddlewheel / sonic-log
    /// reads, so SOG-STW =~ current along the boat's heading. Surfaced
    /// alongside SOG in the top-left HUD card. Null on servers without
    /// a water-speed transducer.</summary>
    public double? SpeedThroughWater { get; private set; }
    public double? Latitude { get; private set; }
    public double? Longitude { get; private set; }
    /// <summary>Reading from <c>environment.depth.belowTransducer</c>
    /// (metres from the transducer to the seabed). Kept alongside
    /// <see cref="DepthBelowKeel"/> so consumers that need water-column
    /// depth (e.g. anchor-radius heuristic) still have it available
    /// even on installs that publish belowKeel as well.</summary>
    public double? Depth { get; private set; }

    /// <summary>Reading from <c>environment.depth.belowKeel</c>
    /// (metres from the keel bottom to the seabed). The helm-relevant
    /// "how much water under the boat" number. Null when the bus
    /// doesn't publish it; consumers fall back to <see cref="Depth"/>.
    /// Used directly by the HUD when present and by
    /// <c>AnchorTideAlarmRule</c> for the clean LW-clearance math
    /// (no draft / transducer-offset bookkeeping required).</summary>
    public double? DepthBelowKeel { get; private set; }

    /// <summary>Reading from <c>environment.depth.belowSurface</c>
    /// (metres from the waterline to the seabed). The least conservative
    /// depth for grounding decisions (it includes the draft), so it is
    /// only used when neither keel nor transducer depth is available.</summary>
    public double? DepthBelowSurface { get; private set; }

    /// <summary>Per-source freshness stamps for the depth readings, so a
    /// dead keel feed isn't masked by a live transducer feed (or vice
    /// versa). <see cref="DepthUpdatedUtc"/> remains the "any depth"
    /// stamp the HUD badges.</summary>
    public DateTime? DepthBelowKeelUpdatedUtc { get; private set; }
    public DateTime? DepthBelowTransducerUpdatedUtc { get; private set; }
    public DateTime? DepthBelowSurfaceUpdatedUtc { get; private set; }

    /// <summary>
    /// Water depth for grounding decisions: the first non-dead reading
    /// in order below-keel, below-transducer, below-surface (most to least
    /// conservative), or null when every published source is
    /// <see cref="FieldFreshness.Dead"/> or missing. A frozen sounder must
    /// not keep feeding a shallow-water alarm its last value.
    /// </summary>
    public double? FreshGroundingDepth
    {
        get
        {
            if (DepthBelowKeel is double k && FreshnessOf(DepthBelowKeelUpdatedUtc) != FieldFreshness.Dead) return k;
            if (Depth is double t && FreshnessOf(DepthBelowTransducerUpdatedUtc) != FieldFreshness.Dead) return t;
            if (DepthBelowSurface is double s && FreshnessOf(DepthBelowSurfaceUpdatedUtc) != FieldFreshness.Dead) return s;
            return null;
        }
    }

    // --- Per-field freshness timestamps ---
    // Safety-critical fields carry a UTC update time so HUDs can badge
    // "stale" / "Xs ago" rather than showing a frozen sensor value
    // indefinitely. Covers the "depth sensor dies, HUD reads 3.2m
    // forever" and "GPS loss while anchored" scenarios.
    //
    // Only safety-critical fields are instrumented; adding new ones
    // is a two-line change (timestamp field + setter assignment). A
    // blanket per-field dictionary would be more uniform but costs
    // allocation per tick; this explicit set is zero-alloc in the hot
    // path.
    public DateTime? DepthUpdatedUtc { get; private set; }
    public DateTime? PositionUpdatedUtc { get; private set; }
    public DateTime? AnchorRadiusUpdatedUtc { get; private set; }

    /// <summary>Clock used for *UpdatedUtc stamps and freshness.</summary>
    private readonly TimeProvider _time;

    /// <summary>System clock. DI and clock-sensitive tests use
    /// <see cref="NavigationData(TimeProvider)"/>.</summary>
    public NavigationData() : this(TimeProvider.System) { }

    public NavigationData(TimeProvider time)
    {
        _time = time;
    }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    /// <summary>Where a rejected input is reported; set by the SignalK
    /// client. Null (tests, design time) reports nothing.</summary>
    public Microsoft.Extensions.Logging.ILogger? Logger { get; set; }

    // One warning per instance: a misconfigured source repeats the value
    // every second.
    private bool _variationRejectionLogged;

    /// <summary>
    /// Returns a freshness category for a timestamped field. Lets the
    /// HUD render "live" / "stale" / "dead" without each card reinventing
    /// the thresholds.
    /// </summary>
    /// <summary>
    /// True when a position fix was received but has not been refreshed
    /// for 30 s or more (<see cref="FieldFreshness.Dead"/>). Position, SOG
    /// and COG then describe where the boat was, not where it is, so
    /// geometry-based alarms (CPA, hazard regions) must not run on them.
    /// </summary>
    public bool IsPositionFixLost => FreshnessOf(PositionUpdatedUtc) == FieldFreshness.Dead;

    public FieldFreshness FreshnessOf(DateTime? updatedUtc)
    {
        if (updatedUtc is null) return FieldFreshness.Missing;
        var age = UtcNow() - updatedUtc.Value;
        if (age < TimeSpan.FromSeconds(10)) return FieldFreshness.Live;
        if (age < TimeSpan.FromSeconds(30)) return FieldFreshness.Stale;
        return FieldFreshness.Dead;
    }

    // --- Heading / COG: true + magnetic variants ---
    // Servers vary in which heading/COG path they publish. Fluxgate
    // compasses typically emit .magnetic; GPS units with a magnetic-
    // variation fix emit .true. Storing both raw lets the HUD/SailSteer
    // pick whichever the crew wants (see PreferMagneticHeading /
    // PreferMagneticCourse) without losing the other one when it later
    // shows up. Falling back to the other side when the preferred one
    // is null keeps the HUD from going blank on a mis-configured server.

    /// <summary>Raw <c>navigation.headingTrue</c> value (radians, 0..2π).</summary>
    public double? HeadingTrue { get; private set; }

    /// <summary>Raw <c>navigation.headingMagnetic</c> value (radians, 0..2π).</summary>
    public double? HeadingMagnetic { get; private set; }

    /// <summary>Raw <c>navigation.courseOverGroundTrue</c> value (radians, 0..2π).</summary>
    public double? CourseOverGroundTrue { get; private set; }

    /// <summary>Raw <c>navigation.courseOverGroundMagnetic</c> value (radians, 0..2π).</summary>
    public double? CourseOverGroundMagnetic { get; private set; }

    /// <summary>When true, <see cref="Heading"/> resolves to
    /// <see cref="HeadingMagnetic"/> first with <see cref="HeadingTrue"/>
    /// as fallback. Toggled from Settings; the SignalkClient syncs it
    /// on app start and on setting changes.</summary>
    public bool PreferMagneticHeading { get; set; }

    /// <summary>When true, <see cref="CourseOverGround"/> resolves to
    /// <see cref="CourseOverGroundMagnetic"/> first with
    /// <see cref="CourseOverGroundTrue"/> as fallback.</summary>
    public bool PreferMagneticCourse { get; set; }

    /// <summary>Heading in radians, picking true or magnetic according to
    /// <see cref="PreferMagneticHeading"/>. Falls back to the other side
    /// if the preferred one isn't published so HUDs keep a number when
    /// only one of the two paths is live on the server.</summary>
    public double? Heading => HeadingReading?.Rad;

    /// <summary><see cref="Heading"/> with the north it is measured from:
    /// the fallback can make a helm who prefers magnetic read a true
    /// heading, and the readout has to say so.</summary>
    public DirectionReading? HeadingReading => PreferMagneticHeading
        ? Reading(HeadingMagnetic, NorthReference.Magnetic) ?? Reading(HeadingTrue, NorthReference.True)
        : Reading(HeadingTrue, NorthReference.True) ?? Reading(HeadingMagnetic, NorthReference.Magnetic);

    private static DirectionReading? Reading(double? rad, NorthReference reference) =>
        rad is double r ? new DirectionReading(r, reference) : null;

    /// <summary>
    /// A magnetic direction turned to true north with
    /// <see cref="MagneticVariation"/> (<see cref="OnaPlotter.Utilities.Directions.MagneticToTrue"/>),
    /// in 0..2π. Null without a variation: an uncorrected magnetic
    /// direction drawn on the true-north chart is off by the local
    /// variation, so a geometry consumer must not guess.
    /// </summary>
    public double? MagneticToTrue(double magneticRad) =>
        MagneticVariation is double v ? OnaPlotter.Utilities.Directions.MagneticToTrue(magneticRad, v) : null;

    /// <summary>The reference a bearing or course the app knows in true
    /// north is shown in: the helm's <see cref="PreferMagneticCourse"/>,
    /// magnetic only with a known variation
    /// (<see cref="OnaPlotter.Utilities.Directions.ShownReference"/>).</summary>
    public OnaPlotter.Utilities.ShownReference ShownReference =>
        OnaPlotter.Utilities.Directions.ShownReference(PreferMagneticCourse, MagneticVariation);

    /// <summary>A bearing or course known in true north as the helm reads
    /// it (<see cref="ShownReference"/>).</summary>
    public DirectionReading? ShowTrue(double? trueRad) => ShownReference.Show(trueRad);

    /// <summary>True-north heading in radians (0..2π), independent of the
    /// helm's <see cref="PreferMagneticHeading"/> display preference.
    /// Geometry consumers (radar spoke overlay) must rotate against true
    /// north because the chart is true north; the display-preference
    /// toggle only affects the numbers printed on HUD cards.
    /// Resolution order:
    /// <list type="number">
    /// <item><see cref="HeadingTrue"/> when published.</item>
    /// <item><see cref="HeadingMagnetic"/> + <see cref="MagneticVariation"/>
    /// when both are known.</item>
    /// </list>
    /// Null otherwise: an uncorrected magnetic heading would rotate a
    /// radar picture by the local variation, putting echoes beside the
    /// charted objects they belong to, so a consumer without a true
    /// heading must say so rather than guess.</summary>
    public double? HeadingTrueResolved =>
        HeadingTrue ?? (HeadingMagnetic is double m ? MagneticToTrue(m) : null);

    /// <summary>Course-over-ground in radians, picking true or magnetic
    /// per <see cref="PreferMagneticCourse"/>. Same fallback rule as
    /// <see cref="Heading"/>.</summary>
    public double? CourseOverGround => CourseOverGroundReading?.Rad;

    /// <summary><see cref="CourseOverGround"/> with the north it is
    /// measured from (the preferred path may be missing).</summary>
    public DirectionReading? CourseOverGroundReading => PreferMagneticCourse
        ? Reading(CourseOverGroundMagnetic, NorthReference.Magnetic) ?? Reading(CourseOverGroundTrue, NorthReference.True)
        : Reading(CourseOverGroundTrue, NorthReference.True) ?? Reading(CourseOverGroundMagnetic, NorthReference.Magnetic);

    /// <summary>Raw <c>navigation.magneticVariation</c> (radians, east
    /// positive, so true = magnetic + variation). Null when the server
    /// doesn't publish it.</summary>
    public double? MagneticVariation { get; private set; }

    /// <summary>True-north course over ground in radians (0..2π) for
    /// anything drawn or classified against true north: the own CPA
    /// point, COLREGS, the SailSteer course line, the recorded track.
    /// <see cref="CourseOverGroundTrue"/>, else
    /// <see cref="CourseOverGroundMagnetic"/> + <see cref="MagneticVariation"/>;
    /// null otherwise, never the uncorrected magnetic value.</summary>
    public double? CourseOverGroundTrueStrict =>
        CourseOverGroundTrue
        ?? (CourseOverGroundMagnetic is double m ? MagneticToTrue(m) : null);

    /// <summary>Course for the CPA ALARM only: <see cref="CourseOverGroundTrueStrict"/>,
    /// else the uncorrected <see cref="CourseOverGroundMagnetic"/> as an
    /// approximation (<see cref="CourseOverGroundIsApproximate"/>): off by
    /// the local variation, but a slightly wrong course still raises a
    /// collision warning where no course raises none. Nothing is drawn or
    /// classified from the approximation. Null when no COG is published.</summary>
    public double? CourseOverGroundTrueResolved =>
        CourseOverGroundTrueStrict ?? CourseOverGroundMagnetic;

    /// <summary>True when <see cref="CourseOverGroundTrueResolved"/> is the
    /// uncorrected magnetic COG (no true COG, no variation).</summary>
    public bool CourseOverGroundIsApproximate =>
        CourseOverGroundTrueStrict is null && CourseOverGroundMagnetic is not null;

    public double? WindAngleApparent { get; private set; }
    public double? WindSpeedApparent { get; private set; }
    public double? WindAngleTrue { get; private set; }       // TWA (radians, -PI to PI relative to bow)
    public double? WindSpeedTrue { get; private set; }       // TWS (m/s)
    public double? WindDirectionTrue { get; private set; }   // TWD (radians, 0 to 2PI from north)
    /// <summary>UTC timestamp of the most recent SignalK delta the
    /// client received. Updated regardless of which path(s) the delta
    /// carried, so it answers "when did we last hear from the server?"
    /// rather than "when was this specific value sampled?". Display
    /// callers should convert to local time for the helm.</summary>
    public DateTime? LastReceivedUtc { get; private set; }

    // Anchor alarm data (from signalk-anchoralarm-plugin)
    public double? AnchorLatitude { get; private set; }
    public double? AnchorLongitude { get; private set; }
    public double? AnchorMaxRadius { get; private set; }
    public double? AnchorCurrentRadius { get; private set; }
    /// <summary>The largest <see cref="AnchorCurrentRadius"/> observed
    /// since the anchor was dropped this session. Helm reads it as
    /// "we drifted to X m at peak; the alarm threshold is Y m" without
    /// having to remember the highest value they saw scrolling. Reset
    /// to null on <see cref="ClearAnchor"/>; only updated on the
    /// server-driven (plugin) path - manual anchors don't publish a
    /// currentRadius.</summary>
    public double? AnchorPeakRadius { get; private set; }

    /// <summary>True bearing FROM the boat back to the anchor (radians,
    /// 0..2pi), as published by signalk-anchoralarm-plugin v2.0.0+.
    /// HUD card renders a small needle at this bearing so the helm can
    /// sight the anchor at night when it's out of view. Null on the
    /// JS-only manual flow + on plugin v1.x; in those cases the HUD
    /// computes a substitute via GeoMath.BearingDeg.</summary>
    public double? AnchorBearingTrue { get; private set; }

    /// <summary>Apparent bearing - bearing back to anchor in
    /// vessel-relative frame (i.e. accounting for current heading).
    /// Useful for swing-on-rode reasoning. Same provenance as
    /// <see cref="AnchorBearingTrue"/>.</summary>
    public double? AnchorApparentBearing { get; private set; }

    /// <summary>Currently-deployed anchor rode length (metres). Helm-
    /// confirmed on the plugin side via the rode counter or the Set
    /// Rode Length flow; useful for the log + scope ratio readout
    /// ("60 m of chain in 8 m of water = 7.5:1").</summary>
    public double? AnchorRodeLength { get; private set; }

    /// <summary>Live distance from bow to anchor (metres). Different
    /// from <see cref="AnchorCurrentRadius"/>: that's GPS-to-anchor;
    /// this is bow-to-anchor (GPS antenna offset corrected by the
    /// plugin). Drives the "anchor 18 m back at 045°" HUD line.</summary>
    public double? AnchorDistanceFromBow { get; private set; }

    public bool AnchorActive => AnchorLatitude is not null && AnchorLongitude is not null;

    /// <summary>Anchor dropped but not armed: the plugin's v2 two-step
    /// flow has a pin (<c>navigation.anchor.position</c>) but no
    /// <c>maxRadius</c> yet. The plugin does no drag check in this state,
    /// so every surface (button, chart, HUD card, the ANCHOR NOT ARMED
    /// alarm) must read it as "alarm NOT active". The one definition;
    /// implies both anchor coordinates are set.</summary>
    public bool AnchorIncomplete => AnchorActive && AnchorMaxRadius is null;

    /// <summary>Signal K Collision Alerts plugin pause flag from
    /// <c>navigation.collisionAlerts.paused</c>: 1 while its alarms are
    /// paused, 0 otherwise. Null until the plugin has published it, which
    /// it does on start, so a value also means "the plugin is
    /// installed".</summary>
    public int? CollisionAlertsPaused { get; private set; }

    /// <summary>True once the Collision Alerts plugin itself (Signal K
    /// <c>$source</c> <c>collision-alerts</c>) published its pause flag or
    /// status heartbeat on this connection, live or in the connect-time
    /// REST seed. The proof that the plugin, not another publisher of
    /// <c>navigation.closestApproach</c> such as SK Derived Data, is on this
    /// server: no target is left to the plugin without it. Cleared on
    /// disconnect.</summary>
    public bool CollisionAlertsSeen
    {
        get { lock (_lock) return _collisionAlertsSeen; }
    }
    private bool _collisionAlertsSeen;

    /// <summary>Records that the plugin itself published; returns true the
    /// first time on this connection.</summary>
    public bool MarkCollisionAlertsSeen()
    {
        lock (_lock)
        {
            if (_collisionAlertsSeen) return false;
            _collisionAlertsSeen = true;
            return true;
        }
    }

    /// <summary>Forgets <see cref="CollisionAlertsSeen"/>: the connection
    /// dropped, and the next one has to show the plugin again.</summary>
    public void ForgetCollisionAlertsSeen()
    {
        lock (_lock) _collisionAlertsSeen = false;
    }

    /// <summary>Last status heartbeat of the Collision Alerts plugin
    /// (<c>navigation.collisionAlerts.status</c>); null on plugin versions
    /// that do not publish one.</summary>
    public CollisionAlertsStatus? CollisionAlertsStatus { get; private set; }

    /// <summary>Shortest of the last few gaps between status heartbeats,
    /// null until two have arrived in a row; tells how often the plugin
    /// sends them.</summary>
    public TimeSpan? CollisionAlertsStatusGap
    {
        get { lock (_lock) return _statusGaps.Shortest; }
    }
    private readonly RefreshGapHistory _statusGaps = new();

    /// <summary>Bumped by every live <c>navigation.collisionAlerts.paused</c>
    /// value, so a REST seed can tell a delta arrived while its request
    /// was in flight.</summary>
    public int CollisionAlertsPausedRevision => Volatile.Read(ref _collisionAlertsPausedRevision);
    private int _collisionAlertsPausedRevision;

    // Active course / route info
    public string? ActiveRouteHref { get; private set; }
    public string? ActiveRouteName { get; private set; }
    public double? CourseNextPointLatitude { get; private set; }
    public double? CourseNextPointLongitude { get; private set; }
    public double? CourseNextPointDistance { get; private set; }
    public double? CourseNextPointBearing { get; private set; }
    public double? CourseNextPointTimeToGo { get; private set; }
    public double? CourseNextPointVmg { get; private set; }
    public double? CrossTrackError { get; private set; }

    /// <summary>True when the boat has crossed the perpendicular line
    /// through the active-leg's destination waypoint. Published by the
    /// course-provider plugin at
    /// <c>navigation.course.calcValues.perpendicularPassed</c>. Drives
    /// the auto-advance logic: a true edge (false -> true) triggers an
    /// automatic call to <c>activeRoute/nextPoint</c> when the user has
    /// auto-advance enabled, matching commercial-chartplotter behaviour.
    /// Null when the plugin isn't installed or hasn't computed the
    /// value for the current leg yet.</summary>
    public bool? PerpendicularPassed { get; private set; }

    /// <summary>True when the boat is inside the arrival circle of the
    /// active-leg's destination. Published by the course-provider plugin
    /// at <c>navigation.course.calcValues.arrivalCircleEntered</c>.
    /// Same auto-advance trigger as <see cref="PerpendicularPassed"/>;
    /// either event fires the jump to the next waypoint. Arrival-circle
    /// radius is set per-waypoint by the route author.</summary>
    public bool? ArrivalCircleEntered { get; private set; }

    /// <summary>Server-published arrival-circle radius (metres) for the
    /// CURRENT leg. Sourced from <c>navigation.course.arrivalCircle</c>
    /// (SK v2 Course API). Used by the chart's arrival-ring overlay,
    /// the route HUD, and the client-side APPROACH alarm so all three
    /// agree with the radius the server uses to flip
    /// <see cref="ArrivalCircleEntered"/>. Null when the server doesn't
    /// publish the path; consumers fall back to the helm's local
    /// <c>WaypointArrivalRadiusMeters</c> setting in that case so a
    /// minimal SK install still gets a sensible arrival ring.</summary>
    public double? CourseArrivalCircleMeters { get; private set; }

    /// <summary>Distance remaining on the ENTIRE active route (metres).
    /// SignalK v2 path <c>navigation.course.calcValues.route.distance</c>.
    /// Null when there's no active route or when the SK server's
    /// course-provider plugin isn't installed.</summary>
    public double? ActiveRouteDistanceRemaining { get; private set; }

    /// <summary>Time-to-go on the ENTIRE active route (seconds). Analogue of
    /// CourseNextPointTimeToGo but for the route as a whole.</summary>
    public double? ActiveRouteTimeToGo { get; private set; }

    /// <summary>Current leg index (0-based) within the active route. Used
    /// by the HUD to render "WP 3 of 7" progress text.</summary>
    public int? ActiveRoutePointIndex { get; private set; }

    /// <summary>Total waypoints in the active route.</summary>
    public int? ActiveRoutePointTotal { get; private set; }

    /// <summary>True when the active route is followed in reverse
    /// (<c>navigation.course.activeRoute.reverse</c>); null when no route
    /// is active or the server did not say. <see cref="ActiveRoutePointIndex"/>
    /// counts in that direction, so restoring a route needs both.</summary>
    public bool? ActiveRouteReverse { get; private set; }
    public double? CoursePreviousPointLatitude { get; private set; }
    public double? CoursePreviousPointLongitude { get; private set; }
    /// <summary>True while a course is active, a route or a course to a
    /// point (Navigate Here): the server reports a next point. The one
    /// definition of "a course is active". An active route always
    /// carries a next point, and no next point clears the whole course,
    /// route included (a null <c>nextPoint</c> in <c>SelfDeltaHandler</c>,
    /// a snapshot without one in <c>SignalkCourseSeeder</c>), so no next
    /// point also means no active route. A route href without a next
    /// point is a course still arriving (a replay on connect), not yet an
    /// active one.</summary>
    public bool HasActiveCourse => CourseNextPointLatitude is not null && CourseNextPointLongitude is not null;
    public bool HasPreviousPoint => CoursePreviousPointLatitude is not null && CoursePreviousPointLongitude is not null;

    // Autopilot state
    public string? AutopilotState { get; private set; }        // "standby", "auto", "route", "wind"
    public double? AutopilotTargetHeading { get; private set; } // radians (from steering.autopilot.target.headingTrue)

    /// <summary>Autopilot target heading in radians sourced from
    /// <c>steering.autopilot.target.headingMagnetic</c>. Some helms
    /// steer the AP in magnetic (their plotter publishes the target on
    /// the magnetic path); others publish true. We track both so the
    /// extended HDG HUD can surface whichever the bus actually carries
    /// rather than silently dropping a target a helm can see on their
    /// hardware AP head. Null when the magnetic variant isn't
    /// published.</summary>
    public double? AutopilotTargetHeadingMagnetic { get; private set; }

    /// <summary>The autopilot's target heading in the helm's heading
    /// reference (<see cref="PreferMagneticHeading"/>), the other one
    /// standing in when the preferred one isn't published; same rule as
    /// <see cref="HeadingReading"/>, so the two compare directly.</summary>
    public DirectionReading? AutopilotTargetHeadingReading => PreferMagneticHeading
        ? Reading(AutopilotTargetHeadingMagnetic, NorthReference.Magnetic) ?? Reading(AutopilotTargetHeading, NorthReference.True)
        : Reading(AutopilotTargetHeading, NorthReference.True) ?? Reading(AutopilotTargetHeadingMagnetic, NorthReference.Magnetic);

    /// <summary>Autopilot target apparent wind angle in wind mode
    /// (<c>steering.autopilot.target.windAngleApparent</c>), radians,
    /// -PI..+PI relative to bow. Typical use: AP holds the boat at
    /// this AWA by steering; the extended HDG HUD shows it alongside
    /// the AP state so the crew can see "tracking wind at ~45 deg" at
    /// a glance. Null on servers without a wind-capable AP.</summary>
    public double? AutopilotTargetWindAngle { get; private set; }

    /// <summary>Current rudder angle in radians, negative = port.
    /// Sourced from <c>steering.rudderAngle</c> (most common) with
    /// a fallback to <c>steering.autopilot.rudderAngle</c> which some
    /// AP plugins publish instead. Used by the extended HDG HUD so
    /// the helm can watch how hard the AP is working to hold course.</summary>
    public double? RudderAngle { get; private set; }

    // Tidal current
    public double? CurrentSet { get; private set; }   // Direction current flows TO (radians)
    public double? CurrentDrift { get; private set; }  // Speed of current (m/s)

    // Tide height + next high/low (published by plugins like mxtide /
    // signalk-tides-api). Heights are metres above chart datum; times
    // are UTC. All optional - silent if no plugin is installed.
    public double? TideHeightNow { get; private set; }
    public double? TideHeightHigh { get; private set; }
    public double? TideHeightLow { get; private set; }
    public DateTime? TideTimeHigh { get; private set; }
    public DateTime? TideTimeLow { get; private set; }
    public string? TideStationName { get; private set; }
    /// <summary>Metres from the vessel to the tide station
    /// (<c>environment.tide.stationDistance</c>, signalk-tides only when
    /// it picked the station by position). Null when not published or
    /// withdrawn; the displays then show no distance.</summary>
    public double? TideStationDistance { get; private set; }
    /// <summary>Coming tide extremes from the <c>tides</c> resource,
    /// fetched by <c>SignalkTideForecastSeeder</c>. Null when no plugin
    /// serves the resource; consumers then use the next low above.</summary>
    public TideForecast? TideForecast { get; private set; }

    /// <summary>Solar state from SignalK's <c>environment.sun</c> string
    /// path. Typical values from signalk-solar / sun plugins: "day",
    /// "dawn", "dusk", "night". Drives auto-night mode directly - the
    /// plugin knows about civil / nautical / astronomical twilight so
    /// we don't reimplement those cutoffs here.</summary>
    public string? SunState { get; private set; }

    /// <summary>Boat draft in metres, sourced from SignalK's
    /// <c>design.draft.current</c> (preferred) or <c>design.draft.maximum</c>
    /// (fallback when the current figure isn't published). Null on
    /// servers that don't advertise design data; in that case the
    /// Settings page's manual override applies instead. Consumers
    /// should use <c>DraftFromSignalK</c> directly; stays dormant when null
    /// so a well-configured SK seat wins, but manual still works.</summary>
    public double? DraftFromSignalK { get; private set; }

    /// <summary>
    /// Applies a single SignalK path/value pair to the navigation state.
    /// Returns true if the value was recognized and applied.
    /// </summary>
    public bool Apply(string path, DeltaValue rawValue)
    {
        if (!rawValue.TryGetNumber(out var number))
            return false;
        double? value = number;

        lock (_lock)
        {
            // A new number / bool / string path needs a property above, a case
            // here and a subscription in SignalkClient.Tiers; see
            // SelfDeltaHandler for the other shapes.
            switch (path)
            {
                case OnaPlotter.Utilities.SkPaths.Navigation.SpeedOverGround:
                    SpeedOverGround = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.SpeedThroughWater:
                    SpeedThroughWater = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.CourseOverGroundTrue:
                    CourseOverGroundTrue = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.CourseOverGroundMagnetic:
                    CourseOverGroundMagnetic = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.HeadingTrue:
                    HeadingTrue = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.HeadingMagnetic:
                    HeadingMagnetic = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.CollisionAlerts.Paused:
                    // 0 / 1 on the wire; anything non-zero counts as
                    // paused so a stray 1.0 or 2 can't read as "on".
                    if (!double.IsFinite(value.Value)) return false;
                    CollisionAlertsPaused = value.Value == 0 ? 0 : 1;
                    _collisionAlertsPausedRevision++;
                    break;
                case "navigation.magneticVariation":
                    // Non-finite variation would poison every true-COG
                    // consumer; keep the previous value instead. Above pi
                    // in magnitude it isn't a variation in radians at all
                    // (a source publishing degrees: "12" would turn every
                    // true direction by 688 deg), so it is refused too.
                    if (!double.IsFinite(value.Value)) return false;
                    if (Math.Abs(value.Value) > Math.PI)
                    {
                        if (!_variationRejectionLogged)
                        {
                            _variationRejectionLogged = true;
                            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(
                                Logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                                "navigation.magneticVariation {Value} is outside -pi..pi radians (degrees?); ignored, true directions keep the last valid variation",
                                value.Value);
                        }
                        return false;
                    }
                    MagneticVariation = value;
                    break;
                case "environment.depth.belowTransducer":
                    Depth = value;
                    DepthUpdatedUtc = DepthBelowTransducerUpdatedUtc = UtcNow();
                    break;
                case "environment.depth.belowSurface":
                    DepthBelowSurface = value;
                    DepthUpdatedUtc = DepthBelowSurfaceUpdatedUtc = UtcNow();
                    break;
                case "environment.depth.belowKeel":
                    DepthBelowKeel = value;
                    // belowKeel updates also refresh the freshness
                    // timestamp the HUD reads. Otherwise a tab where
                    // the helm has only belowKeel (no belowTransducer
                    // on the bus) would show a fresh number badged
                    // "stale" because DepthUpdatedUtc never advanced.
                    DepthUpdatedUtc = DepthBelowKeelUpdatedUtc = UtcNow();
                    break;
                case "design.draft.current":
                    // Current is the "as-loaded" draft figure; we prefer
                    // it over maximum when both are published.
                    DraftFromSignalK = value;
                    break;
                case "design.draft.maximum":
                    // Only overwrite if we haven't seen .current yet.
                    // Most servers publish one or the other; a few
                    // publish both and .current is the live reading.
                    DraftFromSignalK ??= value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Environment.Wind.AngleApparent:
                    WindAngleApparent = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Environment.Wind.SpeedApparent:
                    WindSpeedApparent = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Environment.Wind.AngleTrueWater:
                    WindAngleTrue = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Environment.Wind.SpeedTrue:
                    WindSpeedTrue = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Environment.Wind.DirectionTrue:
                    WindDirectionTrue = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Anchor.MaxRadius:
                    AnchorMaxRadius = value;
                    AnchorRadiusUpdatedUtc = UtcNow();
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Anchor.CurrentRadius:
                    AnchorCurrentRadius = value;
                    AnchorRadiusUpdatedUtc = UtcNow();
                    // Track the peak observed distance so the helm can
                    // tell at a glance "we drifted to N m at the worst,
                    // alarm is M m" without watching the live value
                    // tick up and down. Monotonic until ClearAnchor()
                    // resets it on the next anchor drop.
                    if (AnchorPeakRadius is null || value > AnchorPeakRadius.Value)
                    {
                        AnchorPeakRadius = value;
                    }
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Anchor.BearingTrue:
                    AnchorBearingTrue = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Anchor.ApparentBearing:
                    AnchorApparentBearing = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Anchor.RodeLength:
                    AnchorRodeLength = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Anchor.DistanceFromBow:
                    AnchorDistanceFromBow = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.CalcValues.Distance:
                    CourseNextPointDistance = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.CalcValues.BearingTrue:
                    CourseNextPointBearing = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.CalcValues.TimeToGo:
                    CourseNextPointTimeToGo = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.CalcValues.VelocityMadeGood:
                    CourseNextPointVmg = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.CalcValues.CrossTrackError:
                    CrossTrackError = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.ArrivalCircle:
                    // Server's per-leg arrival-circle radius in metres.
                    // Drives the chart ring + APPROACH alarm threshold
                    // so they agree with the server's own arrivalCircleEntered
                    // boundary.
                    CourseArrivalCircleMeters = value;
                    break;
                case "steering.autopilot.target.headingTrue":
                    AutopilotTargetHeading = value;
                    break;
                case "steering.autopilot.target.headingMagnetic":
                    AutopilotTargetHeadingMagnetic = value;
                    break;
                case "steering.autopilot.target.windAngleApparent":
                    AutopilotTargetWindAngle = value;
                    break;
                case "steering.rudderAngle":
                    // Preferred source per SignalK spec; overwrites any
                    // value the autopilot fallback (below) may have set.
                    RudderAngle = value;
                    break;
                case "steering.autopilot.rudderAngle":
                    // Only use as a fallback so a server publishing both
                    // doesn't flap between them. steering.rudderAngle is
                    // the SignalK spec path for the actual rudder position.
                    RudderAngle ??= value;
                    break;
                case "environment.current.setTrue":
                    CurrentSet = value;
                    break;
                case "environment.current.drift":
                    CurrentDrift = value;
                    break;
                case "environment.tide.heightNow":
                    TideHeightNow = value;
                    break;
                case "environment.tide.heightHigh":
                    TideHeightHigh = value;
                    break;
                case "environment.tide.heightLow":
                    TideHeightLow = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Environment.Tide.StationDistance:
                    if (!double.IsFinite(value.Value) || value.Value < 0) return false;
                    TideStationDistance = value;
                    break;
                // "Metres left to cover for the rest of the active
                // route". course-provider-plugin computes this on the
                // SK server + publishes it here; we consume it straight.
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.CalcValues.RouteDistance:
                    ActiveRouteDistanceRemaining = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.CalcValues.RouteTimeToGo:
                    ActiveRouteTimeToGo = value;
                    break;
                // pointIndex / pointTotal come as numbers too; route them
                // through the number-apply path and cast back to int at
                // the UI boundary. Math.Round so a server publishing
                // 2.999999 (floating-point round-trip artefacts in some
                // course-provider plugins) lands as 3 not 2; finite-
                // guard so a NaN doesn't silently cast to 0 and reset
                // route progress mid-leg. Bare cast `(int)NaN` returns
                // 0 with no warning, which would dim the already-passed
                // leg history every time the server misbehaves.
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.ActiveRoutePointIndex:
                    ActiveRoutePointIndex = double.IsFinite(value.Value) ? (int)Math.Round(value.Value) : null;
                    _courseRevision++;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.ActiveRoutePointTotal:
                    ActiveRoutePointTotal = double.IsFinite(value.Value) ? (int)Math.Round(value.Value) : null;
                    _courseRevision++;
                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Applies a position update (latitude/longitude).
    /// </summary>
    public void ApplyPosition(double latitude, double longitude)
    {
        lock (_lock)
        {
            Latitude = latitude;
            Longitude = longitude;
            PositionUpdatedUtc = UtcNow();
        }
    }

    /// <summary>Marks the moment we just received any SignalK delta.
    /// Used by the dashboard to show "last update" in local time. The
    /// server's own timestamp on the delta is intentionally ignored -
    /// in practice it can be hours out of sync (boats with bad GPS,
    /// clients on a different timezone) and the helm cares about
    /// connection health, not the wire-format timestamp.</summary>
    public void MarkDataReceived()
    {
        lock (_lock)
        {
            LastReceivedUtc = UtcNow();
        }
    }

    public void ApplyAnchorPosition(double latitude, double longitude)
    {
        lock (_lock)
        {
            // Re-drop without an explicit ClearAnchor in between (plugin
            // upgrade, two clients racing the drop, "move anchor" workflow):
            // the previous-spot peak would otherwise persist into the new
            // location and the HUD would show "Peak 35 m" while the boat
            // is currently swinging at 5 m. >1 m delta is an arbitrary
            // floor that ignores GPS jitter on the same drop while still
            // catching a deliberate re-anchor a few metres over.
            const double ReDropResetMetres = 1.0;
            bool isReDrop = AnchorLatitude is double prevLat
                && AnchorLongitude is double prevLon
                && (Math.Abs(prevLat - latitude) > 1e-7
                    || Math.Abs(prevLon - longitude) > 1e-7)
                && OnaPlotter.Utilities.GeoMath.HaversineMeters(prevLat, prevLon, latitude, longitude) > ReDropResetMetres;
            AnchorLatitude = latitude;
            AnchorLongitude = longitude;
            if (isReDrop)
            {
                AnchorPeakRadius = null;
                AnchorCurrentRadius = null;
            }
        }
    }

    /// <summary>Stores the Collision Alerts status heartbeat; null makes
    /// it unknown (withdrawn, or the connection dropped).</summary>
    public void ApplyCollisionAlertsStatus(CollisionAlertsStatus? status)
    {
        lock (_lock)
        {
            if (status is null)
            {
                _statusGaps.Clear();
            }
            else if (CollisionAlertsStatus is { } prior)
            {
                // A replayed older heartbeat must not move the clock back.
                if (status.ReceivedUtc < prior.ReceivedUtc) return;
                if (status.ReceivedUtc > prior.ReceivedUtc)
                    _statusGaps.Add(status.ReceivedUtc - prior.ReceivedUtc);
            }
            CollisionAlertsStatus = status;
        }
    }

    /// <summary>Seeds the pause flag from REST unless a live value arrived
    /// since <paramref name="revisionBefore"/> was read. Returns true when
    /// the flag changed.</summary>
    public bool SeedCollisionAlertsPaused(double paused, int revisionBefore)
    {
        lock (_lock)
        {
            if (_collisionAlertsPausedRevision != revisionBefore) return false;
            if (!double.IsFinite(paused)) return false;
            int value = paused == 0 ? 0 : 1;
            if (CollisionAlertsPaused == value) return false;
            CollisionAlertsPaused = value;
            return true;
        }
    }

    /// <summary>Withdraws the station distance: signalk-tides publishes
    /// null when the station was configured rather than chosen by
    /// position, or when it has no station in range.</summary>
    public void ClearTideStationDistance()
    {
        lock (_lock)
        {
            TideStationDistance = null;
        }
    }

    /// <summary>Stores the tides-resource forecast; null drops it (no
    /// provider, or no station in range). Returns true when it changed.</summary>
    public bool ApplyTideForecast(TideForecast? forecast)
    {
        lock (_lock)
        {
            if (Equals(TideForecast, forecast)) return false;
            TideForecast = forecast;
            return true;
        }
    }

    /// <summary>Client-clock now, for handlers that stamp a received
    /// value with this instance's clock.</summary>
    internal DateTime Now => UtcNow();

    /// <summary>Drops the alarm radius only and keeps the pin: a null
    /// <c>navigation.anchor.maxRadius</c> means "not armed" in the
    /// plugin's two-step flow, which a fresh subscription replays right
    /// after the pin while the helm is between Drop and Set radius.</summary>
    public void ClearAnchorRadius()
    {
        lock (_lock)
        {
            AnchorMaxRadius = null;
            AnchorRadiusUpdatedUtc = UtcNow();
        }
    }

    public void ClearAnchor()
    {
        lock (_lock)
        {
            AnchorLatitude = null;
            AnchorLongitude = null;
            AnchorMaxRadius = null;
            AnchorCurrentRadius = null;
            // Peak resets so the next anchor drop starts from zero -
            // helm doesn't want yesterday's peak greeting them on
            // tonight's arrival.
            AnchorPeakRadius = null;
            // v2.0.0+ plugin-published fields: clear all so a raise
            // followed by a re-drop in a different anchorage doesn't
            // surface stale rode / bearing / distance from the
            // previous spot for one tick before the new ones land.
            // The HUD-side substitute (GeoMath.BearingDeg on lat/lon) also
            // stops rendering naturally once AnchorLatitude is null.
            AnchorBearingTrue = null;
            AnchorApparentBearing = null;
            AnchorRodeLength = null;
            AnchorDistanceFromBow = null;
            // Clear the freshness stamp too. Without this, a raise
            // followed by a fresh drop reports Live freshness the
            // moment the new position lands but BEFORE any radius
            // delta arrives - the HUD's staleness badge would
            // therefore show a Live anchor with null max/current
            // radius, masking the "Missing" state. The next radius
            // delta will set this stamp; until then it should be
            // null so FreshnessOf reads as Missing.
            AnchorRadiusUpdatedUtc = null;
        }
    }

    public void ApplyCourseNextPointPosition(double latitude, double longitude)
    {
        lock (_lock)
        {
            CourseNextPointLatitude = latitude;
            CourseNextPointLongitude = longitude;
            _courseRevision++;
        }
    }

    public void ApplyCoursePreviousPointPosition(double latitude, double longitude)
    {
        lock (_lock)
        {
            CoursePreviousPointLatitude = latitude;
            CoursePreviousPointLongitude = longitude;
            _courseRevision++;
        }
    }

    /// <summary>
    /// Resets all course/route fields when a route is deactivated.
    /// </summary>
    public void ClearCourse()
    {
        lock (_lock)
        {
            ActiveRouteHref = null;
            ActiveRouteName = null;
            CourseNextPointLatitude = null;
            CourseNextPointLongitude = null;
            CourseNextPointDistance = null;
            CourseNextPointBearing = null;
            CourseNextPointTimeToGo = null;
            CourseNextPointVmg = null;
            CrossTrackError = null;
            CoursePreviousPointLatitude = null;
            CoursePreviousPointLongitude = null;
            ActiveRouteDistanceRemaining = null;
            ActiveRouteTimeToGo = null;
            ActiveRoutePointIndex = null;
            ActiveRoutePointTotal = null;
            ActiveRouteReverse = null;
            PerpendicularPassed = null;
            ArrivalCircleEntered = null;
            CourseArrivalCircleMeters = null;
            _courseRevision++;
        }
    }

    /// <summary>
    /// Clears the active-route identity and route totals while keeping
    /// the next point: the server switched from a route to a single
    /// go-to waypoint. Returns true when anything was set before.
    /// </summary>
    public bool ClearActiveRoute()
    {
        lock (_lock)
        {
            bool had = ActiveRouteHref is not null || ActiveRouteName is not null
                || ActiveRoutePointIndex is not null || ActiveRoutePointTotal is not null || ActiveRouteReverse is not null
                || ActiveRouteDistanceRemaining is not null || ActiveRouteTimeToGo is not null;
            ActiveRouteHref = null;
            ActiveRouteName = null;
            ActiveRoutePointIndex = null;
            ActiveRoutePointTotal = null;
            ActiveRouteReverse = null;
            ActiveRouteDistanceRemaining = null;
            ActiveRouteTimeToGo = null;
            _courseRevision++;
            return had;
        }
    }

    /// <summary>Clears the previous-point position. Returns true when it
    /// was set before.</summary>
    public bool ClearCoursePreviousPoint()
    {
        lock (_lock)
        {
            bool had = HasPreviousPoint;
            CoursePreviousPointLatitude = null;
            CoursePreviousPointLongitude = null;
            _courseRevision++;
            return had;
        }
    }

    /// <summary>
    /// Applies a boolean-valued SignalK path. Returns true if recognised.
    /// Used for <c>perpendicularPassed</c> / <c>arrivalCircleEntered</c>
    /// from the course-provider plugin, where the wire type is a plain
    /// JSON true/false rather than a numeric 0/1.
    /// </summary>
    public bool ApplyBool(string path, bool value)
    {
        lock (_lock)
        {
            switch (path)
            {
                // Course Providers plugin emits these as notifications
                // (notifications.navigation.course.<flag>); the old
                // spec doc also lists the bare navigation.course.<flag>
                // path and some plugin builds put them under calcValues.
                // Accept all three so a plugin update doesn't silently
                // break auto-advance.
                case "notifications.navigation.course.perpendicularPassed":
                case "navigation.course.perpendicularPassed":
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.CalcValues.PerpendicularPassed:
                    PerpendicularPassed = value;
                    break;
                case "notifications.navigation.course.arrivalCircleEntered":
                case "navigation.course.arrivalCircleEntered":
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.CalcValues.ArrivalCircleEntered:
                    ArrivalCircleEntered = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.ActiveRouteReverse:
                    ActiveRouteReverse = value;
                    _courseRevision++;
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Applies a string-valued SignalK path (route href, route name).
    /// Returns true if recognized.
    /// </summary>
    public bool ApplyString(string path, string? value)
    {
        lock (_lock)
        {
            switch (path)
            {
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.ActiveRouteHref:
                    ActiveRouteHref = value;
                    _courseRevision++;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.ActiveRouteName:
                    ActiveRouteName = value;
                    _courseRevision++;
                    break;
                case "steering.autopilot.state":
                    AutopilotState = value;
                    break;
                case "environment.tide.timeHigh":
                    TideTimeHigh = ParseUtc(value);
                    break;
                case "environment.tide.timeLow":
                    TideTimeLow = ParseUtc(value);
                    break;
                case "environment.tide.stationName":
                    TideStationName = value;
                    break;
                case "environment.sun":
                    // Published by some solar plugins as a plain string
                    // ("day" / "dawn" / "dusk" / "night"). Normalised to
                    // lower-case so downstream comparisons don't trip on
                    // case drift between plugins.
                    SunState = string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    // Tide-plugin timestamps come as ISO 8601 strings. Accept either
    // "...Z" or an unqualified string (which we then pin to UTC) so
    // downstream code comparing against UtcNow doesn't get bitten by
    // Kind=Unspecified.
    private static DateTime? ParseUtc(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                out var dt))
            return null;
        return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
    }

}
