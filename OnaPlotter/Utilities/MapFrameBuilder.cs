using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// Builds the per-tick frame payload for
/// <see cref="OnaPlotter.Engine.Facades.IOwnShipLayer.ApplyFrame"/>.
/// Lives outside Map.razor's <c>HandleDataChanged</c> so the decision tree
/// (which figures belong on the chart now) is unit-testable without the
/// page.
/// <para>
/// A figure that does not belong on the chart is null in the frame, and the
/// chart takes it off. Only the trail runs across ticks: each segment is
/// from the last emitted position (<see cref="Prev"/>) to this tick's, at most one per
/// <see cref="TrackEmitIntervalMs"/>.
/// </para>
/// <para>
/// Map.razor holds one instance per page lifetime; <c>Dispose()</c>
/// isn't needed since the class has no unmanaged resources.
/// </para>
/// </summary>
public sealed class MapFrameBuilder(TimeProvider time)
{
    // Below this drift (m/s) the tidal current arrow is suppressed
    // (~0.1 kn).
    private const double MinCurrentDriftMs = 0.05;

    /// <summary>TWA the laylines assume on a boat that never publishes
    /// one: a typical close-hauled angle.</summary>
    public const double DefaultTwaRad = 45.0 * Math.PI / 180.0;

    // Track-segment emission cadence. Matches SignalkClient's 5 s
    // TrackBuffer sample interval so the drawn trail (capped at
    // TrackRuns.SegmentCap, 1000 segments) shows the same ~83 min of
    // history as the persisted buffer. Without this gate the chart
    // would receive a segment per frame (multi-Hz under bursty SignalK
    // feeds), exhausting 1000 segments in 1-2 minutes so the helm sees
    // only the last 10-20 s of trail; the two cadences have to match.
    private const int TrackEmitIntervalMs = 5_000;

    // UTC ticks of the last emitted track segment; 0 before the first.
    private long _lastTrackEmitTicks;

    private readonly WaypointUpBearing _waypointUp = new();

    /// <summary>Where the last emitted track segment ended; null before the
    /// first fix and after an outage.</summary>
    public (double Lat, double Lon)? Prev { get; private set; }

    /// <summary>
    /// Seeds <see cref="Prev"/> from the local
    /// track's last point when it is at most
    /// <see cref="InstrumentFreshness.PositionStaleAfter"/> old, so the
    /// trail continues the current run; an older tail would bridge the
    /// gap since with a straight segment and is left out. Returns whether
    /// it seeded.
    /// </summary>
    public bool SeedPrevFromTrackTail(TrackPoint last, DateTime nowUtc)
    {
        if (nowUtc - last.Timestamp > InstrumentFreshness.PositionStaleAfter) return false;
        Prev = (last.Latitude, last.Longitude);
        return true;
    }

    /// <summary>
    /// Emits a frame payload reflecting the current NavigationData
    /// snapshot. Also advances <see cref="Prev"/> so the next track segment continues the
    /// trail.
    ///
    /// <para>The chart is true north (Web Mercator), and so is AIS. Every
    /// angle that draws or turns something (own-boat icon, COG vector,
    /// head-up, course-up, waypoint-up, radar) is resolved to true here,
    /// whatever the helm prefers to read; a magnetic value is corrected with
    /// the published variation and left out without one. The readout the
    /// own-boat popup prints stays in the helm's preferred reference,
    /// carried apart in <see cref="FramePos.Readout"/>.</para>
    /// </summary>
    /// <param name="data">Live navigation snapshot.</param>
    /// <param name="sources">What the page says about this tick
    /// (<see cref="FrameSources"/>).</param>
    public FramePayload Build(NavigationData data, FrameSources sources = default)
    {
        // A stale fix keeps the boat at its last position, marked stale,
        // and nothing that starts from it is drawn: no COG vector, track
        // segment, course line, current arrow or laylines.
        bool positionStale = data.IsPositionStale;
        double? headingTrue = ChartRotation.HeadUpTrueRad(data);
        double? vectorTrue = positionStale ? null : CogSourceResolver.ResolveTrue(
            sources.Vector, data, sources.CogTrueMean, sources.CogMagneticMean);
        (double Lat, double Lon)? at = (data.Latitude, data.Longitude) is ({ } lat, { } lon) ? (lat, lon) : null;
        FramePos? pos = at is { } boat
            ? new FramePos(
                boat.Lat, boat.Lon,
                // A stale fix draws nothing that starts from it: the icon
                // keeps a live compass but no COG, and there is no vector.
                IconTrueRad: positionStale
                    ? headingTrue
                    : ShipOrientationResolver.ResolveTrue(
                        sources.Icon, data, sources.CogTrueMean, sources.CogMagneticMean),
                CogTrueRad: vectorTrue,
                SogMs: positionStale ? null : sources.SogMean ?? data.SpeedOverGround,
                HeadingTrueRad: headingTrue,
                Readout: new FrameReadout(
                    Heading: data.HeadingReading,
                    // A stale fix shows no COG, as the vector.
                    Cog: positionStale ? null : CogSourceResolver.ResolveReading(
                        sources.Readout, data, sources.CogTrueMean, sources.CogMagneticMean)),
                PositionStale: positionStale)
            : null;
        // Where everything that starts from the boat starts.
        var fix = positionStale ? null : at;

        // Track segment. Emitted only when BOTH
        // endpoints are known AND the configured cadence has elapsed since
        // the last emit. Without the cadence gate the trail's segment cap is
        // used up in 1-2 minutes on bursty feeds and the helm sees only the
        // last ~20 s of it (TrackEmitIntervalMs). Prev advances on
        // EMIT, not on every fix, so the next emitted segment connects
        // end-to-end with the previous one (no gaps and no zigzag from
        // intermediate skipped fixes).
        FrameTrack? track = null;
        long nowTicks = time.GetUtcNow().UtcTicks;
        long intervalTicks = (long)TrackEmitIntervalMs * TimeSpan.TicksPerMillisecond;
        bool gatePassed = _lastTrackEmitTicks == 0
            || (nowTicks - _lastTrackEmitTicks) >= intervalTicks;
        if (fix is { } now
            && Prev is { } prev
            && gatePassed
            && !sources.SuppressLocalTrack)
        {
            track = new FrameTrack(
                new TrackFix(now.Lat, now.Lon, SpeedBuckets.Bucket(data.SpeedOverGround)),
                prev.Lat, prev.Lon);
            Prev = now;
            _lastTrackEmitTicks = nowTicks;
        }
        else if (positionStale)
        {
            // GPS outage: the trail breaks here. The first fresh fix
            // after it seeds a new start instead of a straight segment
            // across a gap the boat didn't sail in a straight line.
            Prev = null;
        }
        else if (Prev is null)
        {
            // First fresh fix after boot or an outage: seed Prev so the
            // next gate-passed tick has an endpoint to draw from. No
            // segment emitted (one point isn't a line).
            Prev = fix;
        }

        // Course line (boat -> WP + arrival ring).
        //
        // No XTE perpendicular tick is drawn on the chart: a bar from
        // the boat to the side of the active leg, in the same colour
        // family as CPA + MOB overlays and with no AIS target / X / pin
        // at the end, reads as an unexplained "fat red line". The XTE
        // classifier (Xte.Classify), the alarm rule and the HUD pill
        // carry XTE instead.
        FrameCourseLine? course = null;
        if (fix is not null && (data.CourseNextPointLatitude, data.CourseNextPointLongitude) is ({ } wpLat, { } wpLon))
        {
            course = new FrameCourseLine(
                wpLat, wpLon,
                sources.ArrivalRadiusMeters, sources.CourseStopping);
        }

        // Tidal current arrow. Gated on drift cutoff so a resting
        // boat in a river doesn't draw a random 0.01 kn indicator.
        FrameCurrentArrow? current = null;
        if (fix is { } from && data.CurrentSet is double set && data.CurrentDrift is double drift
            && drift > MinCurrentDriftMs)
        {
            current = new FrameCurrentArrow(from.Lat, from.Lon, set, drift);
        }

        // No laylines while they are hidden or without a fresh fix and a
        // live true wind direction and angle, so the helm never steers by
        // laylines from wind that isn't known. A boat that never published
        // TWA gets the 45 deg default; one whose TWA went stale gets none.
        FrameLaylines? laylines = null;
        double? twaLive = data.WindAngleTrue;
        bool twaUsable = twaLive is not null || !data.HasReading(InstrumentChannel.WindAngleTrue);
        if (sources.LaylinesVisible && fix is { } start && twaUsable && data.WindDirectionTrue is double twd)
        {
            double twa = twaLive is double t ? Math.Abs(t) : DefaultTwaRad;
            laylines = new FrameLaylines(
                start.Lat, start.Lon,
                twd, twa,
                data.CourseNextPointLatitude, data.CourseNextPointLongitude);
        }

        // Worked out on every tick, whatever the orientation: near the next
        // point it holds the bearing the boat came in with.
        double? waypointUp = _waypointUp.Update(fix,
            (data.CourseNextPointLatitude, data.CourseNextPointLongitude) is ({ } nextLat, { } nextLon)
                ? (nextLat, nextLon) : null);

        // Built with or without a fix: head-up needs only a heading. A
        // stale fix gives course-up no angle (its COG is the GPS's too),
        // nor waypoint-up one.
        var rotation = new FrameRotation(
            HeadUpRad: headingTrue,
            CourseUpRad: vectorTrue,
            HeadingStale: data.IsHeadingStale,
            PositionStale: positionStale,
            SettledCourseRad: positionStale ? null : sources.CogTrueSettled
                ?? (sources.CogMagneticSettled is { } magnetic ? data.MagneticToTrue(magnetic) : null),
            WaypointUpRad: waypointUp,
            HasWaypoint: data.HasActiveCourse);

        return new FramePayload(pos, track, course, current, laylines, data.ShownReference, rotation);
    }
}

/// <summary>
/// One frame of the own ship and what is drawn from it
/// (<see cref="OnaPlotter.Engine.Facades.IOwnShipLayer.ApplyFrame"/>).
/// A null course, current or laylines is not on the chart.
/// Record-struct so tests get structural equality for free.
/// </summary>
/// <param name="Rotation">What course-up / head-up / waypoint-up turn by,
/// sent with or without a fix (<see cref="FrameRotation"/>).</param>
/// <param name="BearingRef">The reference bearings measured on the chart
/// (measure tool, MOB line) are labelled in
/// (<see cref="NavigationData.ShownReference"/>).</param>
public readonly record struct FramePayload(
    FramePos? Pos,
    FrameTrack? Track,
    FrameCourseLine? Course,
    FrameCurrentArrow? Current,
    FrameLaylines? Laylines,
    ShownReference BearingRef,
    FrameRotation Rotation);

/// <summary>The trail's next segment, from the last one's end to
/// <paramref name="Fix"/>.</summary>
public readonly record struct FrameTrack(TrackFix Fix, double PrevLat, double PrevLon);

/// <summary>
/// Own-boat part of the frame. The three angles are radians from TRUE
/// north and drive geometry only; each is null when nothing resolves to
/// true (a magnetic value without a published variation).
/// </summary>
/// <param name="IconTrueRad">Own-boat icon, from the helm's
/// <see cref="ShipOrientationSource"/> pick. Null: the own boat is drawn
/// as a ring with no bow rather than an arrow pointing at a guess.</param>
/// <param name="CogTrueRad">Own COG vector, from the helm's own-vector
/// <see cref="CogSource"/> pick (the same angle as
/// <see cref="FrameRotation.CourseUpRad"/>). Null: no vector.</param>
/// <param name="SogMs">Speed over ground for the vector length, m/s.</param>
/// <param name="HeadingTrueRad">True heading for the radar overlay
/// (<see cref="ChartRotation.HeadUpTrueRad"/>). Never COG: a radar picture
/// turned by the course is wrong by the leeway.</param>
/// <param name="Readout">What the own-boat popup prints, in the helm's
/// reference.</param>
/// <param name="PositionStale">The fix is stale
/// (<see cref="NavigationData.IsPositionStale"/>): the boat is dimmed at its last
/// position, the radar gets no position (NO FIX) and the popup is marked; COG /
/// SOG are null so no vector is drawn from it.</param>
public readonly record struct FramePos(
    double Lat, double Lon,
    double? IconTrueRad,
    double? CogTrueRad,
    double? SogMs,
    double? HeadingTrueRad,
    FrameReadout Readout,
    bool PositionStale = false);

/// <summary>
/// What the own-boat popup prints, in the reference the helm reads: heading
/// per <see cref="NavigationData.PreferMagneticHeading"/>, COG per the HUD COG
/// readout source, each with the reference of the value actually shown. The
/// popup writes the text, so none is formatted while it is closed. Display
/// only; nothing is drawn from it.
/// </summary>
public readonly record struct FrameReadout(DirectionReading? Heading, DirectionReading? Cog);

/// <summary>
/// What the page says about one <see cref="MapFrameBuilder.Build"/> besides
/// the instruments, read once per tick: the helm's source picks, the 30 s
/// means and what is to be drawn. <c>default</c> is heading-true icon and true
/// smoothed COG with no means yet, a trail, and neither laylines, arrival ring
/// nor stop dim.
/// </summary>
/// <param name="Icon">Settings: ship orientation source.</param>
/// <param name="Vector">Settings: own COG vector source.</param>
/// <param name="Readout">Settings: COG readout source (the HUD COG).</param>
/// <param name="CogTrueMean">30 s mean of the true COG, or null.</param>
/// <param name="CogMagneticMean">30 s mean of the magnetic COG, or null.</param>
/// <param name="SogMean">30 s mean SOG, or null for the live SOG.</param>
/// <param name="CogTrueSettled">The true COG while the boat holds a course
/// (<see cref="OnaPlotter.Services.INavigationAverages.CogTrueSettled"/>), or null.</param>
/// <param name="CogMagneticSettled">The magnetic COG likewise.</param>
/// <param name="ArrivalRadiusMeters">The server's arrival circle in metres, 0
/// when it publishes none (<see cref="FrameCourseLine.ArrivalRadiusMeters"/>).</param>
/// <param name="CourseStopping">A Stop Navigation waits for the server to clear
/// the course: the course line is drawn dimmed.</param>
/// <param name="SuppressLocalTrack">The ship track is hidden: no segment is
/// emitted, as the local trail is the part of it since the last refetch.</param>
/// <param name="LaylinesVisible">The helm's Laylines layer toggle.</param>
public readonly record struct FrameSources(
    ShipOrientationSource Icon,
    CogSource Vector,
    CogSource Readout,
    double? CogTrueMean,
    double? CogMagneticMean,
    double? SogMean,
    double? CogTrueSettled = null,
    double? CogMagneticSettled = null,
    double ArrivalRadiusMeters = 0,
    bool CourseStopping = false,
    bool SuppressLocalTrack = false,
    bool LaylinesVisible = false);

/// <summary>The line to the next waypoint.</summary>
/// <param name="WpLat">The waypoint.</param>
/// <param name="WpLon">The waypoint.</param>
/// <param name="ArrivalRadiusMeters">The server's arrival circle in metres.
/// Drives the circle around the destination so the helm sees what distance
/// counts as "arrived". 0 (or negative) when the server publishes none: no ring,
/// and the route HUD says so.</param>
/// <param name="Stopping">A Stop Navigation is pending: every part of the course
/// line is drawn dimmed until the server clears the course or the watchdog gives
/// up.</param>
public readonly record struct FrameCourseLine(
    double WpLat, double WpLon,
    double ArrivalRadiusMeters,
    bool Stopping);

public readonly record struct FrameCurrentArrow(
    double Lat, double Lon,
    double SetRad, double DriftMs);

public readonly record struct FrameLaylines(
    double Lat, double Lon,
    double TwdRad, double TwaRad,
    double? WpLat, double? WpLon);
