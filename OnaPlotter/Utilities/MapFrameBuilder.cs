using System.Text.Json.Serialization;
using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// Builds the per-tick frame payload for the JS <c>applyFrame</c>
/// interop call. Lives outside Map.razor's <c>HandleDataChanged</c>
/// so the decision tree (position present, course cleared this tick,
/// current-arrow cutoff, layline throttle) is unit-testable without
/// a JS runtime.
/// <para>
/// State is encapsulated instead of passed around because several
/// fields are inter-tick:
///   <list type="bullet">
///     <item><c>PrevLat</c> / <c>PrevLon</c> feed the track-segment
///           shape - each emitted segment is from last-tick to this-
///           tick position.</item>
///     <item><c>CourseLineDrawn</c> latches so a route teardown emits
///           a single clear-course frame rather than spamming them.</item>
///     <item><c>LaylinesSkip</c> counts ticks toward the next push,
///           matching the "every Nth fix" throttle; the first frame
///           that can draw laylines again pushes at once.</item>
///   </list>
/// </para>
/// <para>
/// Map.razor holds one instance per page lifetime; <c>Dispose()</c>
/// isn't needed since the class has no unmanaged resources.
/// </para>
/// </summary>
public sealed class MapFrameBuilder
{
    // Below this drift (m/s) the tidal current arrow is suppressed
    // (~0.1 kn). Matches the original Map.razor constant so extracting
    // the logic doesn't silently re-tune the threshold.
    public double MinCurrentDriftMs { get; init; } = 0.05;

    // Throttle: only include laylines in every Nth frame. The JS
    // draw involves vector math + SVG mutations that are measurable
    // on weak clients, so every 5th fix is enough.
    public int LaylinePushEveryNFixes { get; init; } = 5;

    /// <summary>TWA the laylines assume on a boat that never publishes
    /// one: a typical close-hauled angle.</summary>
    public const double DefaultTwaRad = 45.0 * Math.PI / 180.0;

    // Track-segment emission cadence. Matches SignalkClient's 5 s
    // TrackBuffer sample interval so the JS-side trackLayer (capped
    // at 1000 polyline segments) gets the same ~83 min visible
    // history as the persisted C# buffer. Without this gate the JS
    // side would receive a segment per applyFrame tick (multi-Hz under
    // bursty SignalK feeds), exhausting 1000 segments in 1-2 minutes
    // so the helm sees only the last 10-20 s of trail; the cadences of
    // the C# buffer and the JS frame emitter have to match.
    public int TrackEmitIntervalMs { get; init; } = 5_000;

    // User-toggle: laylines overlay visible on the map. When false
    // the layline field never populates (no work to do).
    public bool LaylinesVisible { get; set; }

    // Helm-configured waypoint arrival radius in metres. Threaded
    // into FrameCourseLine each tick so the JS course-line layer can
    // draw a circle of this radius at the active WP. Settings-sourced
    // value; the page sets this once per tick from
    // Settings.WaypointArrivalRadiusMeters.
    public double ArrivalRadiusMeters { get; set; }

    // True while a Stop Navigation waits for the server to clear the
    // course (ActiveRouteController.CourseStopPending); the page sets it
    // every tick and the course line is drawn dimmed meanwhile.
    public bool CourseStopping { get; set; }

    // True when the unified ship-track layer is hidden. The page
    // sets this from <c>!Settings.ServerTrackVisible</c> on every
    // tick - when the helm toggles the layer off, per-tick local
    // segment emission stops too (the local trail is the live
    // cursor that fills the gap between server-track refetches;
    // both halves of the unified toggle go dark together).
    public bool SuppressLocalTrack { get; set; }

    // Previous own-boat position; null before first fix. Build()
    // maintains these between calls; callers can also seed PrevLat /
    // PrevLon from the server-side track snapshot on page init, or
    // reset CourseLineDrawn when the active route href changes outside
    // the per-tick pipeline (SyncActiveRouteAsync). Public setters
    // are the cleanest fit for the handful of external-write sites.
    public double? PrevLat { get; set; }
    public double? PrevLon { get; set; }

    /// <summary>
    /// Seeds <see cref="PrevLat"/> / <see cref="PrevLon"/> from the local
    /// track's last point when it is at most
    /// <see cref="InstrumentFreshness.PositionStaleAfter"/> old, so the
    /// trail continues the current run; an older tail would bridge the
    /// gap since with a straight segment and is left out. Returns whether
    /// it seeded.
    /// </summary>
    public bool SeedPrevFromTrackTail(TrackPoint last, DateTime nowUtc)
    {
        if (nowUtc - last.Timestamp > InstrumentFreshness.PositionStaleAfter) return false;
        PrevLat = last.Latitude;
        PrevLon = last.Longitude;
        return true;
    }
    public bool CourseLineDrawn { get; set; }
    public int LaylinesSkip { get; private set; }
    // True while laylines can be drawn and a frame has pushed them; a
    // frame that can't draw them clears it, so the next one that can
    // pushes at once instead of on the Nth fix.
    private bool _laylinesDrawn;
    /// <summary>UTC ticks of the last emitted track segment. 0 means
    /// no segment has been emitted yet. Internal-set so tests can
    /// pin the gate; production callers don't touch this.</summary>
    public long LastTrackEmitTicks { get; set; }

    /// <summary>
    /// Forgets what the renderer was sent: it starts empty (map init).
    /// The next frame pushes laylines at once and no clear-course frame
    /// is owed.
    /// </summary>
    public void InvalidateRenderer()
    {
        InvalidateLaylines();
        CourseLineDrawn = false;
    }

    /// <summary>
    /// Forgets the laylines alone: the renderer dropped them (laylines
    /// toggle), so the next frame that can draw them pushes at once. The
    /// course line is untouched, so its clear is still owed.
    /// </summary>
    public void InvalidateLaylines()
    {
        _laylinesDrawn = false;
        LaylinesSkip = 0;
    }

    /// <summary>Clock seam for the track-emit gate. Defaults to
    /// <see cref="TimeProvider.System"/> so callers don't have to
    /// thread a time source through; tests that care about the
    /// 5-second cadence inject a <c>FakeTimeProvider</c>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Emits a frame payload reflecting the current NavigationData
    /// snapshot. Also advances the builder's internal state (PrevLat/
    /// Lon, LaylinesSkip, CourseLineDrawn) so the next call continues
    /// the inter-tick chain correctly.
    ///
    /// <para>The chart is true north (Web Mercator), and so is AIS. Every
    /// angle that draws or turns something (own-boat icon, COG vector,
    /// head-up, course-up, radar) is resolved to true here, whatever the
    /// helm prefers to read; a magnetic value is corrected with the
    /// published variation and left out without one. The readout the
    /// own-boat popup prints stays in the helm's preferred reference,
    /// carried apart in <see cref="FramePos.Readout"/>.</para>
    /// </summary>
    /// <param name="data">Live navigation snapshot.</param>
    /// <param name="sources">The helm's source picks and this tick's 30 s
    /// means; <c>default</c> is the out-of-the-box settings with no
    /// means yet.</param>
    public FramePayload Build(NavigationData data, FrameSources sources = default)
    {
        double? bLat = data.Latitude;
        double? bLon = data.Longitude;

        // A stale fix keeps the boat at its last position, marked stale,
        // and nothing that starts from it is drawn: no COG vector, track
        // segment, course line, current arrow or laylines.
        bool positionStale = data.IsPositionStale;
        FramePos? pos = (bLat is not null && bLon is not null)
            ? new FramePos(
                bLat.Value, bLon.Value,
                // A stale fix draws nothing that starts from it: the icon
                // keeps a live compass but no COG, and there is no vector.
                IconTrueRad: positionStale
                    ? ChartRotation.HeadUpTrueRad(data)
                    : ShipOrientationResolver.ResolveTrue(
                        sources.Icon, data, sources.CogTrueMean, sources.CogMagneticMean),
                CogTrueRad: positionStale ? null : CogSourceResolver.ResolveTrue(
                    sources.Vector, data, sources.CogTrueMean, sources.CogMagneticMean),
                SogMs: positionStale ? null : sources.SogMean ?? data.SpeedOverGround,
                HeadingTrueRad: ChartRotation.HeadUpTrueRad(data),
                Readout: new FrameReadout(
                    Heading: Directions.Text(data.HeadingReading),
                    // A stale fix shows no COG, as the vector.
                    Cog: Directions.Text(positionStale ? null : CogSourceResolver.ResolveReading(
                        sources.Readout, data, sources.CogTrueMean, sources.CogMagneticMean))),
                PositionStale: positionStale)
            : null;
        bool fix = pos is not null && !positionStale;

        // Track segment: [lat, lon, speedBucket, prevLat, prevLon]. The
        // bucket indexes SpeedColor.BucketPalette on the JS side. Emitted
        // only when BOTH endpoints are known AND the configured
        // cadence has elapsed since the last emit. Without the
        // cadence gate the JS-side trackLayer (1000-segment cap)
        // burned through its budget in 1-2 minutes on bursty feeds;
        // helm saw only the last ~20 s of trail. PrevLat/PrevLon
        // advance on EMIT, not on every fix, so the next emitted
        // segment connects end-to-end with the previous one (no
        // gaps and no zigzag from intermediate skipped fixes).
        double[]? track = null;
        long nowTicks = TimeProvider.GetUtcNow().UtcTicks;
        long intervalTicks = (long)TrackEmitIntervalMs * TimeSpan.TicksPerMillisecond;
        bool gatePassed = LastTrackEmitTicks == 0
            || (nowTicks - LastTrackEmitTicks) >= intervalTicks;
        if (fix
            && PrevLat is not null && PrevLon is not null
            && gatePassed
            && !SuppressLocalTrack)
        {
            track = new[]
            {
                bLat!.Value, bLon!.Value,
                SpeedBuckets.Bucket(data.SpeedOverGround),
                PrevLat.Value, PrevLon.Value
            };
            PrevLat = bLat;
            PrevLon = bLon;
            LastTrackEmitTicks = nowTicks;
        }
        else if (positionStale)
        {
            // GPS outage: the trail breaks here. The first fresh fix
            // after it seeds a new start instead of a straight segment
            // across a gap the boat didn't sail in a straight line.
            PrevLat = null;
            PrevLon = null;
        }
        else if (PrevLat is null && PrevLon is null && fix)
        {
            // First fresh fix after boot or an outage: seed Prev so the
            // next gate-passed tick has an endpoint to draw from. No
            // segment emitted (one point isn't a line).
            PrevLat = bLat;
            PrevLon = bLon;
        }

        // Course line (boat -> WP + arrival ring). Clear-flag fires on
        // the tick that transitions from "active course" to "no course";
        // after that nothing until course reappears.
        //
        // No XTE perpendicular tick is drawn on the chart: a bar from
        // the boat to the side of the active leg, in the same colour
        // family as CPA + MOB overlays and with no AIS target / X / pin
        // at the end, reads as an unexplained "fat red line". The XTE
        // classifier (Xte.Classify), the alarm rule and the HUD pill
        // carry XTE instead.
        FrameCourseLine? course = null;
        bool clearCourse = false;
        var wpLat = data.CourseNextPointLatitude;
        var wpLon = data.CourseNextPointLongitude;
        if (wpLat is not null && wpLon is not null && fix)
        {
            course = new FrameCourseLine(
                wpLat.Value, wpLon.Value,
                ArrivalRadiusMeters, CourseStopping);
            CourseLineDrawn = true;
        }
        else if (CourseLineDrawn)
        {
            clearCourse = true;
            CourseLineDrawn = false;
        }

        // Tidal current arrow. Gated on drift cutoff so a resting
        // boat in a river doesn't draw a random 0.01 kn indicator.
        // Every frame decides the arrow, so a frame without one clears
        // whatever an earlier frame drew (a stale set / drift included).
        FrameCurrentArrow? current = null;
        if (fix && data.CurrentSet is double set && data.CurrentDrift is double drift
            && drift > MinCurrentDriftMs)
        {
            current = new FrameCurrentArrow(bLat!.Value, bLon!.Value, set, drift);
        }

        // Laylines throttled to every Nth fix. Skip counter persists
        // across Build calls; resets on push. The first frame that can
        // draw them (toggled on, wind known again) pushes at once. A frame
        // between pushes carries none and leaves the drawn ones; a frame
        // that can't draw them (hidden, true wind direction or angle not
        // live, no fresh fix) clears them, so the helm never steers by
        // laylines from wind that isn't known. A boat that never published
        // TWA gets the 45 deg default; one whose TWA went stale gets none.
        FrameLaylines? laylines = null;
        bool clearLaylines = true;
        double? twaLive = data.WindAngleTrue;
        bool twaUsable = twaLive is not null || !data.HasReading(InstrumentChannel.WindAngleTrue);
        if (LaylinesVisible && fix && twaUsable && data.WindDirectionTrue is double twd)
        {
            clearLaylines = false;
            if (!_laylinesDrawn || ++LaylinesSkip >= LaylinePushEveryNFixes)
            {
                LaylinesSkip = 0;
                _laylinesDrawn = true;
                double twa = twaLive is double t ? Math.Abs(t) : DefaultTwaRad;
                laylines = new FrameLaylines(
                    bLat!.Value, bLon!.Value,
                    twd, twa,
                    data.HasActiveCourse ? data.CourseNextPointLatitude : null,
                    data.HasActiveCourse ? data.CourseNextPointLongitude : null);
            }
        }
        else
        {
            _laylinesDrawn = false;
        }

        // Built with or without a fix: head-up needs only a heading. A
        // stale fix gives course-up no angle (its COG is the GPS's too).
        var rotation = new FrameRotation(
            HeadUpRad: ChartRotation.HeadUpTrueRad(data),
            CourseUpRad: positionStale ? null : CogSourceResolver.ResolveTrue(
                sources.Vector, data, sources.CogTrueMean, sources.CogMagneticMean),
            HeadingStale: data.IsHeadingStale,
            PositionStale: positionStale);

        return new FramePayload(pos, track, course, clearCourse,
            current, ClearCurrent: current is null,
            laylines, clearLaylines,
            data.ShownReference.ToWire(), rotation);
    }
}

/// <summary>
/// Top-level frame object shipped to <c>applyFrame</c>. Field names
/// match the JS-side unpacking in leafletInterop.js. Record-struct so
/// tests get structural equality for free.
/// </summary>
/// <param name="Rotation">What course-up / head-up turn by, sent with
/// or without a fix (<see cref="FrameRotation"/>).</param>
/// <param name="BearingRef">The reference bearings measured on the chart
/// (measure tool, MOB line) are labelled in
/// (<see cref="NavigationData.ShownReference"/>); directionLabel.js only
/// applies it.</param>
public readonly record struct FramePayload(
    FramePos? Pos,
    double[]? Track,
    FrameCourseLine? Course,
    bool ClearCourse,
    FrameCurrentArrow? Current,
    /// <summary>True when no current arrow belongs on the chart (no
    /// set / drift or a stale one, drift at or below the cutoff, no fresh
    /// fix): JS removes the one drawn earlier. Omitted on the wire when
    /// false.</summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool ClearCurrent,
    /// <summary>Null on a frame that draws none; between throttled
    /// pushes the drawn laylines stay.</summary>
    FrameLaylines? Laylines,
    /// <summary>True when no laylines belong on the chart (hidden, no
    /// true wind direction or a stale one, no fresh fix): JS removes the
    /// drawn ones. Omitted on the wire when false.</summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool ClearLaylines,
    ShownReferenceWire BearingRef,
    FrameRotation Rotation);

/// <summary>
/// Own-boat part of the frame. The three angles are radians from TRUE
/// north and drive geometry only; each is null when nothing resolves to
/// true (a magnetic value without a published variation). Field names
/// match <c>applyFrame</c> in leafletInterop.js.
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
public readonly record struct FramePos(
    double Lat, double Lon,
    double? IconTrueRad,
    double? CogTrueRad,
    double? SogMs,
    double? HeadingTrueRad,
    FrameReadout Readout,
    /// <summary>The fix is stale (<see cref="NavigationData.IsPositionStale"/>):
    /// JS dims the boat at its last position, gives the radar no position
    /// (NO FIX) and marks the popup; COG / SOG are null so no vector is
    /// drawn from it. Omitted on the wire when false.</summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool PositionStale = false);

/// <summary>
/// Own-boat popup text, in the reference the helm reads: heading per
/// <see cref="NavigationData.PreferMagneticHeading"/>, COG per the HUD COG
/// readout source, each with the T / M of the value actually shown.
/// Display only; nothing is drawn from it.
/// </summary>
/// <param name="Heading">e.g. <c>"100°M"</c>, or <c>"--°"</c>.</param>
/// <param name="Cog">e.g. <c>"95°T"</c>, or <c>"--°"</c>.</param>
public readonly record struct FrameReadout(string Heading, string Cog);

/// <summary>
/// The helm's source picks and the 30 s means for one
/// <see cref="MapFrameBuilder.Build"/>, read once per tick by the page.
/// <c>default</c> matches the out-of-the-box settings (heading-true icon,
/// true smoothed COG) with no means yet.
/// </summary>
/// <param name="Icon">Settings: ship orientation source.</param>
/// <param name="Vector">Settings: own COG vector source.</param>
/// <param name="Readout">Settings: COG readout source (the HUD COG).</param>
/// <param name="CogTrueMean">30 s mean of the true COG, or null.</param>
/// <param name="CogMagneticMean">30 s mean of the magnetic COG, or null.</param>
/// <param name="SogMean">30 s mean SOG, or null for the live SOG.</param>
public readonly record struct FrameSources(
    ShipOrientationSource Icon,
    CogSource Vector,
    CogSource Readout,
    double? CogTrueMean,
    double? CogMagneticMean,
    double? SogMean);

public readonly record struct FrameCourseLine(
    double WpLat, double WpLon,
    /// <summary>Helm-configured waypoint arrival radius in metres. Drives
    /// the visible circle around the destination so the helm sees what
    /// distance counts as "arrived" without checking Settings. 0 (or
    /// negative) suppresses the ring - the route HUD also shows an
    /// "APPROACH alarm off (radius 0 m)" banner in that case so the
    /// helm knows the alarm is disabled.</summary>
    double ArrivalRadiusMeters,
    /// <summary>A Stop Navigation is pending: every part of the course
    /// line is drawn dimmed until the server clears the course or the
    /// watchdog gives up.</summary>
    bool Stopping);

public readonly record struct FrameCurrentArrow(
    double Lat, double Lon,
    double SetRad, double DriftMs);

public readonly record struct FrameLaylines(
    double Lat, double Lon,
    double TwdRad, double TwaRad,
    double? WpLat, double? WpLon);
