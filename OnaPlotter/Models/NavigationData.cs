using System.Text.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Models;

/// <summary>
/// Strongly-typed navigation state populated from SignalK delta updates.
/// All values use SI units per the SignalK spec (radians, m/s, meters).
/// Display conversion (knots, degrees, etc.) happens in the UI layer.
/// <para>What has rules of its own is kept in a class of its own behind the
/// properties here: <see cref="CourseState"/>, <see cref="AnchorWatchState"/>,
/// <see cref="CollisionAlertsState"/>, <see cref="InstrumentReadings"/>.</para>
/// <para>Writes take a lock; readers take none and rely on Blazor WASM
/// running on a single thread.</para>
/// </summary>
public sealed class NavigationData
{
    private readonly Lock _lock = new();

    private readonly CourseState _course;
    private readonly AnchorWatchState _anchor;
    private readonly CollisionAlertsState _collisionAlerts = new();

    /// <inheritdoc cref="CourseState.Revision"/>
    public int CourseRevision => _course.Revision;

    /// <summary>Speed over ground in m/s; null unless live
    /// (<see cref="InstrumentChannel.SpeedOverGround"/>).</summary>
    public double? SpeedOverGround => Live(InstrumentChannel.SpeedOverGround);
    /// <summary>Speed through water in m/s (from
    /// <c>navigation.speedThroughWater</c>, NMEA VHW / PGN 128259).
    /// Independent of SOG: STW reflects what a paddlewheel / sonic-log
    /// reads, so SOG-STW =~ current along the boat's heading. Surfaced
    /// alongside SOG in the top-left HUD card. Null on servers without
    /// a water-speed transducer, and unless live.</summary>
    public double? SpeedThroughWater => Live(InstrumentChannel.SpeedThroughWater);
    /// <summary>Last fix, stale or not (<see cref="IsPositionStale"/>):
    /// the chart keeps the boat there, marked stale, and MOB or a radio
    /// call still have a position.</summary>
    public double? Latitude => _fix.Position?.Lat;
    public double? Longitude => _fix.Position?.Lon;
    /// <summary>Reading from <c>environment.depth.belowTransducer</c>
    /// (metres from the transducer to the seabed); null unless live.
    /// Kept alongside <see cref="DepthBelowKeel"/> so consumers that need
    /// water-column depth (e.g. anchor-radius heuristic) still have it
    /// available even on installs that publish belowKeel as well.</summary>
    public double? Depth => Live(InstrumentChannel.DepthBelowTransducer);

    /// <summary>Reading from <c>environment.depth.belowKeel</c>
    /// (metres from the keel bottom to the seabed); null unless live. The
    /// helm-relevant "how much water under the boat" number. Consumers
    /// fall back to <see cref="Depth"/>. Used directly by the HUD when
    /// present and by <c>AnchorTideAlarmRule</c> for the clean
    /// LW-clearance math (no draft / transducer-offset bookkeeping
    /// required).</summary>
    public double? DepthBelowKeel => Live(InstrumentChannel.DepthBelowKeel);

    /// <summary>Last known <see cref="DepthBelowKeel"/> while younger than
    /// <see cref="InstrumentFreshness.LostAfter"/>: the grounding alarms ride
    /// through a sounder's short gaps on it.</summary>
    public double? DepthBelowKeelLastKnown => _instruments.LastKnown(InstrumentChannel.DepthBelowKeel);

    /// <summary>Last known <see cref="Depth"/> while younger than
    /// <see cref="InstrumentFreshness.LostAfter"/>, as
    /// <see cref="DepthBelowKeelLastKnown"/>.</summary>
    public double? DepthLastKnown => _instruments.LastKnown(InstrumentChannel.DepthBelowTransducer);

    /// <summary>Reading from <c>environment.depth.belowSurface</c>
    /// (metres from the waterline to the seabed); null unless live. The
    /// least conservative depth for grounding decisions (it includes the
    /// draft), so it is only used when neither keel nor transducer depth
    /// is available.</summary>
    public double? DepthBelowSurface => Live(InstrumentChannel.DepthBelowSurface);

    /// <summary>
    /// Water depth for grounding decisions, the first of:
    /// <list type="number">
    /// <item>live below-keel, then live below-transducer (a live
    /// transducer is judged before a keel reading that went quiet);</item>
    /// <item>last-known below-keel, then below-transducer
    /// (<see cref="InstrumentReadings.LastKnown"/>, younger than
    /// <see cref="InstrumentFreshness.LostAfter"/>): a keel or transducer
    /// depth a few seconds old is still nearer the hull than a live
    /// below-surface one, which reads deeper by the draft;</item>
    /// <item>live below-surface, then last-known below-surface.</item>
    /// </list>
    /// SHALLOW rides through a sounder's short gaps on it, and a frozen
    /// sounder stops feeding it once lost (<see cref="IsDepthLost"/>).
    /// </summary>
    public double? FreshGroundingDepth => GroundingDepth?.Meters;

    /// <summary><see cref="FreshGroundingDepth"/> with where it is measured
    /// from, so the helm can be told what SHALLOW compares.</summary>
    public (double Meters, DepthReference From)? GroundingDepth =>
        From(DepthBelowKeel, DepthReference.Keel)
        ?? From(Depth, DepthReference.Transducer)
        ?? From(DepthBelowKeelLastKnown, DepthReference.Keel)
        ?? From(DepthLastKnown, DepthReference.Transducer)
        ?? From(DepthBelowSurface, DepthReference.Surface)
        ?? From(_instruments.LastKnown(InstrumentChannel.DepthBelowSurface), DepthReference.Surface);

    private static (double Meters, DepthReference From)? From(double? meters, DepthReference reference)
        => meters is { } m ? (m, reference) : null;

    /// <summary>
    /// Every published depth channel is lost on its age
    /// (<see cref="InstrumentReadings.IsLost"/>, like
    /// <see cref="IsPositionFixLost"/>): the sounder is gone and SHALLOW
    /// has nothing to judge (DEPTH LOST). A cold start's cached depth
    /// ages from its arrival, so the alarm doesn't sound on every load.
    /// </summary>
    public bool IsDepthLost
    {
        get
        {
            bool any = false;
            foreach (var c in DepthChannels)
            {
                if (!_instruments.IsHeld(c)) continue;
                if (!_instruments.IsLost(c)) return false;
                any = true;
            }
            return any;
        }
    }

    private static readonly InstrumentChannel[] DepthChannels =
    [
        InstrumentChannel.DepthBelowKeel, InstrumentChannel.DepthBelowTransducer, InstrumentChannel.DepthBelowSurface,
    ];

    /// <summary>The depth every readout shows: the live one under the keel,
    /// which is what the helm reads the chart for, else under the
    /// transducer.</summary>
    public double? ShownDepth => DepthBelowKeel ?? Depth;

    /// <summary>The depth card's freshness: <see cref="FieldFreshness.Live"/>
    /// while <see cref="ShownDepth"/> is live,
    /// <see cref="FieldFreshness.Dead"/> once every published depth is
    /// lost, <see cref="FieldFreshness.Stale"/> in between and
    /// <see cref="FieldFreshness.Missing"/> without any depth.</summary>
    public FieldFreshness DepthFreshness
    {
        get
        {
            if (ShownDepth is not null) return FieldFreshness.Live;
            if ((_instruments.LostMask & InstrumentFreshness.DepthBits) != 0 && IsDepthLost) return FieldFreshness.Dead;
            bool held = _instruments.IsHeld(InstrumentChannel.DepthBelowKeel)
                || _instruments.IsHeld(InstrumentChannel.DepthBelowTransducer)
                || _instruments.IsHeld(InstrumentChannel.DepthBelowSurface);
            return held ? FieldFreshness.Stale : FieldFreshness.Missing;
        }
    }

    /// <summary>Wall-clock time of the last position fix, for display
    /// ("last fix 12:03"). Freshness decisions use the monotonic clock
    /// behind <see cref="IsStale"/> and <see cref="IsPositionFixLost"/>.</summary>
    public DateTime? PositionUpdatedUtc { get; private set; }

    /// <summary>Clock used for *UpdatedUtc stamps and freshness.</summary>
    private readonly TimeProvider _time;

    /// <summary>Freshness of every <see cref="InstrumentChannel"/>.
    /// Mutated under <see cref="_lock"/>.</summary>
    private readonly InstrumentReadings _instruments;

    private readonly OwnFix _fix;

    /// <summary>System clock. DI and clock-sensitive tests use
    /// <see cref="NavigationData(TimeProvider)"/>.</summary>
    public NavigationData() : this(TimeProvider.System) { }

    public NavigationData(TimeProvider time)
    {
        _time = time;
        _instruments = new InstrumentReadings(time);
        _fix = new OwnFix(_instruments);
        _course = new CourseState(_fix, time);
        _anchor = new AnchorWatchState(_instruments, _fix, time);
    }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    /// <summary>Where a rejected input is reported; set by the SignalK
    /// client. Null (tests, design time) reports nothing.</summary>
    public Microsoft.Extensions.Logging.ILogger? Logger { get; set; }

    // One warning per instance: a misconfigured source repeats the value
    // every second.
    private bool _variationRejectionLogged;

    // --- Instrument freshness ---
    // InstrumentReadings holds the state; see it for the rules (live,
    // provisional, stale, lost, replay, resume).

    /// <summary>Stale channels in the low 32 bits, lost ones in the high
    /// 32 (<see cref="InstrumentFreshness.Bit"/>). Equal values mean the
    /// same channels are stale and lost, so the HUD snapshot and the
    /// freshness watch compare it to tell a change.</summary>
    public long StaleInstruments =>
        (uint)_instruments.StaleMask | (long)_instruments.LostMask << 32;

    /// <summary>
    /// True when <paramref name="channel"/> is held but older than its
    /// <see cref="InstrumentFreshness.StaleAfter"/> (as of the last
    /// <see cref="RefreshFreshness"/>), withdrawn, or not heard since the
    /// device resumed. False for a channel never received (missing), a
    /// live one, and one held but still waiting for its first live
    /// reading (it reads null without the stale marking until its
    /// threshold passes).
    /// </summary>
    public bool IsStale(InstrumentChannel channel) => _instruments.IsStale(channel);

    /// <summary>True while <paramref name="channel"/>'s getter has a value.</summary>
    public bool IsLive(InstrumentChannel channel) => _instruments.IsLive(channel);

    /// <summary>The server published null for <paramref name="channel"/>
    /// since its last live reading (a sensor reporting "not available",
    /// derived data that lost an input), as opposed to going silent.</summary>
    public bool IsWithdrawn(InstrumentChannel channel) => _instruments.IsWithdrawn(channel);

    /// <summary>A reading of <paramref name="channel"/> was ever held (live,
    /// stale or provisional), as opposed to a boat without the sensor.</summary>
    public bool HasReading(InstrumentChannel channel) => _instruments.IsHeld(channel);

    /// <summary>A reading of <paramref name="channel"/> counted as live at
    /// some point; false for a cached value nobody confirmed (its age is
    /// unknown).</summary>
    public bool IsConfirmed(InstrumentChannel channel) => _instruments.IsConfirmed(channel);

    /// <summary>The fix is not live (stale, withdrawn or not yet
    /// confirmed after a subscribe): the chart keeps the boat at
    /// <see cref="Latitude"/> / <see cref="Longitude"/>, marked stale, and
    /// draws nothing that starts from it.</summary>
    public bool IsPositionStale =>
        _instruments.IsHeld(InstrumentChannel.Position) && !_instruments.IsLive(InstrumentChannel.Position);

    /// <summary>No live heading, but one was received: the compass went
    /// silent, was withdrawn, or isn't confirmed yet. Distinguishes that
    /// from a boat without a compass, which never shows the stale
    /// marking.</summary>
    public bool IsHeadingStale => Heading is null
        && (_instruments.IsHeld(InstrumentChannel.HeadingTrue)
            || _instruments.IsHeld(InstrumentChannel.HeadingMagnetic));

    /// <summary>
    /// Re-evaluates every channel against its thresholds. Returns true
    /// when the stale or lost set changed, so the caller can tell the
    /// views (and the alarms, at the 30 s lost edge).
    /// </summary>
    internal bool RefreshFreshness() => RefreshFreshness(ClockMoment.Now(_time));

    /// <inheritdoc cref="RefreshFreshness()"/>
    /// <param name="at">The time it is.</param>
    public bool RefreshFreshness(ClockMoment at)
    {
        lock (_lock) return _instruments.Refresh(at);
    }

    /// <summary>The client sent a new subscription: the server replays its
    /// cache, so each source's next reading is provisional
    /// (<see cref="ReadingKind.Provisional"/>).</summary>
    public void BeginSubscription()
    {
        lock (_lock) _instruments.BeginSubscription();
    }

    /// <summary>The page became visible again (iOS may have suspended it):
    /// every reading is stale until fresh data arrives, aged by the time
    /// the monotonic clock missed (<see cref="InstrumentReadings.Resume"/>).</summary>
    public void Resume()
    {
        lock (_lock) _instruments.Resume();
    }

    /// <summary>Whether what arrives now may date from before a sleep
    /// (<see cref="InstrumentReadings.Backlog"/>).</summary>
    public bool IsBacklog => _instruments.Backlog;

    /// <inheritdoc cref="InstrumentReadings.BeginBacklog"/>
    public void BeginBacklog()
    {
        lock (_lock) _instruments.BeginBacklog();
    }

    /// <inheritdoc cref="InstrumentReadings.EndBacklog"/>
    public void EndBacklog(bool linkLives)
    {
        lock (_lock) _instruments.EndBacklog(linkLives);
    }

    /// <summary>The live reading of <paramref name="channel"/>, null when
    /// it is not live.</summary>
    private double? Live(InstrumentChannel channel) => _instruments.Live(channel);

    /// <summary>The instrument channel a Signal K path feeds, or null. The
    /// one map for numbers (<see cref="ApplyReading"/>) and nulls
    /// (<see cref="Withdraw"/>): a path in only one of them would take
    /// readings that nothing withdraws.</summary>
    private static InstrumentChannel? ChannelOf(string path) => path switch
    {
        SkPaths.Navigation.Position => InstrumentChannel.Position,
        SkPaths.Navigation.SpeedOverGround => InstrumentChannel.SpeedOverGround,
        SkPaths.Navigation.CourseOverGroundTrue => InstrumentChannel.CourseOverGroundTrue,
        SkPaths.Navigation.CourseOverGroundMagnetic => InstrumentChannel.CourseOverGroundMagnetic,
        SkPaths.Navigation.HeadingTrue => InstrumentChannel.HeadingTrue,
        SkPaths.Navigation.HeadingMagnetic => InstrumentChannel.HeadingMagnetic,
        SkPaths.Environment.Wind.AngleApparent => InstrumentChannel.WindAngleApparent,
        SkPaths.Environment.Wind.SpeedApparent => InstrumentChannel.WindSpeedApparent,
        SkPaths.Environment.Wind.AngleTrueWater => InstrumentChannel.WindAngleTrue,
        SkPaths.Environment.Wind.SpeedTrue => InstrumentChannel.WindSpeedTrue,
        SkPaths.Environment.Wind.DirectionTrue => InstrumentChannel.WindDirectionTrue,
        SkPaths.Environment.Current.SetTrue => InstrumentChannel.CurrentSet,
        SkPaths.Environment.Current.Drift => InstrumentChannel.CurrentDrift,
        SkPaths.Environment.Depth.BelowKeel => InstrumentChannel.DepthBelowKeel,
        SkPaths.Environment.Depth.BelowTransducer => InstrumentChannel.DepthBelowTransducer,
        SkPaths.Environment.Depth.BelowSurface => InstrumentChannel.DepthBelowSurface,
        SkPaths.Navigation.Anchor.CurrentRadius => InstrumentChannel.AnchorCurrentRadius,
        SkPaths.Navigation.SpeedThroughWater => InstrumentChannel.SpeedThroughWater,
        SkPaths.Steering.Autopilot.State => InstrumentChannel.AutopilotState,
        SkPaths.Steering.Autopilot.TargetHeadingTrue => InstrumentChannel.AutopilotTargetHeadingTrue,
        SkPaths.Steering.Autopilot.TargetHeadingMagnetic => InstrumentChannel.AutopilotTargetHeadingMagnetic,
        SkPaths.Steering.Autopilot.TargetWindAngleApparent => InstrumentChannel.AutopilotTargetWindAngle,
        SkPaths.Steering.RudderAngle => InstrumentChannel.RudderAngle,
        SkPaths.Steering.Autopilot.RudderAngle => InstrumentChannel.AutopilotRudderAngle,
        _ => null,
    };

    /// <summary>
    /// The server published null on <paramref name="path"/>: the source
    /// has no value (sensor reports "not available", a derived value lost
    /// an input). The channel reads stale at once; its last reading keeps
    /// its age, so <see cref="IsPositionFixLost"/> still counts from the
    /// last real fix. Returns true when what the channel shows changed
    /// (<see cref="InstrumentReadings.Withdraw"/>).
    /// </summary>
    /// <param name="source">The null's <c>$source</c>: a null from another
    /// source than the live value's doesn't blank it.</param>
    public bool Withdraw(string path, string? source = null)
    {
        if (ChannelOf(path) is not { } channel) return false;
        lock (_lock) return _instruments.Withdraw(channel, source);
    }

    /// <summary>
    /// True when a fix is held but its last live reading (or, never
    /// confirmed, its arrival) is <see cref="InstrumentFreshness.LostAfter"/>
    /// (30 s) old or more, on the monotonic clock and read live. Position,
    /// SOG and COG then describe where the boat was, not where it is, so
    /// geometry-based alarms (CPA, hazard regions) must not run on them.
    /// A replayed or withdrawn fix doesn't restart the count.
    /// </summary>
    public bool IsPositionFixLost => _instruments.IsLost(InstrumentChannel.Position);

    /// <summary>
    /// Own motion is lost while the fix may still be live: SOG is lost, or
    /// every COG is lost (or withdrawn and lost) while the last known SOG
    /// says the boat moves. CPA then has no own motion to project
    /// (<see cref="SpeedOverGroundLastKnown"/>,
    /// <see cref="CourseOverGroundTrueResolved"/> read null), and POSITION
    /// LOST says so instead of the collision alarm going silent. A boat at
    /// rest whose GPS sends no track (RMC with an empty course) is not
    /// lost: CPA counts it as stopped.
    /// </summary>
    public bool IsMotionLost
    {
        get
        {
            // At anchor (armed) and lying to it, CPA counts own ship as
            // anchored and needs no motion: a GPS that sends no SOG while
            // swinging on the hook must not raise POSITION LOST and stop
            // the collision alarm. A boat that left the swing circle
            // (dragging, or under way with the alarm still armed) moves,
            // and needs its motion like any other.
            if (IsLyingToAnchor) return false;
            if (_instruments.IsLost(InstrumentChannel.SpeedOverGround)) return true;
            bool cogHeld = _instruments.IsHeld(InstrumentChannel.CourseOverGroundTrue)
                || _instruments.IsHeld(InstrumentChannel.CourseOverGroundMagnetic);
            if (!cogHeld || CourseOverGroundTrueResolved is not null) return false;
            return SpeedOverGroundLastKnown is double sog && sog >= Cpa.StationaryMs;
        }
    }

    /// <inheritdoc cref="AnchorWatchState.IsLyingToAnchor"/>
    public bool IsLyingToAnchor => _anchor.IsLyingToAnchor;

    /// <summary>The fix or the own motion is lost: CPA stops (the chip and
    /// the vessel list show no local band) and POSITION LOST shows.</summary>
    public bool IsFixOrMotionLost => IsPositionFixLost || IsMotionLost;

    /// <inheritdoc cref="AnchorWatchState.CurrentRadius"/>
    public double? AnchorCurrentRadius => _anchor.CurrentRadius;

    /// <inheritdoc cref="AnchorWatchState.CurrentRadiusLastKnown"/>
    public double? AnchorCurrentRadiusLastKnown => _anchor.CurrentRadiusLastKnown;

    /// <inheritdoc cref="AnchorWatchState.Distance"/>
    public double? AnchorDistance => _anchor.Distance;

    /// <inheritdoc cref="AnchorWatchState.DistanceLastKnown"/>
    public double? AnchorDistanceLastKnown => _anchor.DistanceLastKnown;

    /// <inheritdoc cref="AnchorWatchState.IsPluginSilent"/>
    public bool IsAnchorPluginSilent => _anchor.IsPluginSilent;

    // --- Heading / COG: true + magnetic variants ---
    // Servers vary in which heading/COG path they publish. Fluxgate
    // compasses typically emit .magnetic; GPS units with a magnetic-
    // variation fix emit .true. Storing both raw lets the HUD/SailSteer
    // pick whichever the crew wants (see PreferMagneticHeading /
    // PreferMagneticCourse) without losing the other one when it later
    // shows up. Falling back to the other side when the preferred one
    // is null keeps the HUD from going blank on a mis-configured server.

    /// <summary>Raw <c>navigation.headingTrue</c> value (radians, 0..2π);
    /// null once stale.</summary>
    public double? HeadingTrue => Live(InstrumentChannel.HeadingTrue);

    /// <summary>Raw <c>navigation.headingMagnetic</c> value (radians, 0..2π);
    /// null once stale.</summary>
    public double? HeadingMagnetic => Live(InstrumentChannel.HeadingMagnetic);

    /// <summary>Raw <c>navigation.courseOverGroundTrue</c> value (radians, 0..2π);
    /// null once stale.</summary>
    public double? CourseOverGroundTrue => Live(InstrumentChannel.CourseOverGroundTrue);

    /// <summary>Raw <c>navigation.courseOverGroundMagnetic</c> value (radians, 0..2π);
    /// null once stale.</summary>
    public double? CourseOverGroundMagnetic => Live(InstrumentChannel.CourseOverGroundMagnetic);

    /// <summary>When true, <see cref="Heading"/> resolves to
    /// <see cref="HeadingMagnetic"/> first with <see cref="HeadingTrue"/>
    /// as fallback. <c>HeadingPreferenceSync</c> keeps it at the
    /// helm's setting.</summary>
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
    public DirectionReading? HeadingReading => InHeadingReference(HeadingTrue, HeadingMagnetic);

    private DirectionReading? InHeadingReference(double? trueRad, double? magneticRad) =>
        Preferred(trueRad, magneticRad, PreferMagneticHeading);

    private static DirectionReading? Preferred(double? trueRad, double? magneticRad, bool preferMagnetic) =>
        preferMagnetic
            ? Reading(magneticRad, NorthReference.Magnetic) ?? Reading(trueRad, NorthReference.True)
            : Reading(trueRad, NorthReference.True) ?? Reading(magneticRad, NorthReference.Magnetic);

    private static DirectionReading? Reading(double? rad, NorthReference reference) =>
        rad is double r ? new DirectionReading(r, reference) : null;

    private double? TrueOrCorrected(double? trueRad, double? magneticRad) =>
        trueRad ?? (magneticRad is double m ? MagneticToTrue(m) : null);

    /// <summary>
    /// A magnetic direction turned to true north with
    /// <see cref="MagneticVariation"/> (<see cref="Directions.MagneticToTrue"/>),
    /// in 0..2π. Null without a variation: an uncorrected magnetic
    /// direction drawn on the true-north chart is off by the local
    /// variation, so a geometry consumer must not guess.
    /// </summary>
    public double? MagneticToTrue(double magneticRad) =>
        MagneticVariation is double v ? Directions.MagneticToTrue(magneticRad, v) : null;

    /// <summary>The reference a bearing or course the app knows in true
    /// north is shown in: the helm's <see cref="PreferMagneticCourse"/>,
    /// magnetic only with a known variation
    /// (<see cref="Directions.ShownReference"/>).</summary>
    public ShownReference ShownReference =>
        Directions.ShownReference(PreferMagneticCourse, MagneticVariation);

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
    public double? HeadingTrueResolved => TrueOrCorrected(HeadingTrue, HeadingMagnetic);

    /// <summary>Course-over-ground in radians, picking true or magnetic
    /// per <see cref="PreferMagneticCourse"/>. Same fallback rule as
    /// <see cref="Heading"/>.</summary>
    public double? CourseOverGround => CourseOverGroundReading?.Rad;

    /// <summary><see cref="CourseOverGround"/> with the north it is
    /// measured from (the preferred path may be missing).</summary>
    public DirectionReading? CourseOverGroundReading =>
        Preferred(CourseOverGroundTrue, CourseOverGroundMagnetic, PreferMagneticCourse);

    /// <summary>Raw <c>navigation.magneticVariation</c> (radians, east
    /// positive, so true = magnetic + variation). Null when the server
    /// doesn't publish it.</summary>
    public double? MagneticVariation => _magneticVariation.Value;

    /// <summary>True-north course over ground in radians (0..2π) for
    /// anything drawn against true north from the live course: the
    /// SailSteer course line (<c>ChartRotation.CourseTrueRad</c>).
    /// Live <see cref="CourseOverGroundTrue"/>, else live
    /// <see cref="CourseOverGroundMagnetic"/> + <see cref="MagneticVariation"/>;
    /// null otherwise, never the uncorrected magnetic value.</summary>
    public double? CourseOverGroundTrueStrict =>
        TrueOrCorrected(CourseOverGroundTrue, CourseOverGroundMagnetic);

    /// <summary>
    /// <see cref="CourseOverGroundTrueStrict"/> for the CPA family's
    /// geometry and COLREGS (the own CPA point, the vessel list, the
    /// COLREGS suffix), riding a short GPS gap on the last known course
    /// like <see cref="Latitude"/>, but only while younger than
    /// <see cref="InstrumentFreshness.LostAfter"/>; then
    /// <see cref="IsMotionLost"/> hands over to POSITION LOST. A live
    /// reading beats a last-known one; never the uncorrected magnetic value.
    /// <list type="number">
    /// <item>Live COG true.</item>
    /// <item>Live COG magnetic + <see cref="MagneticVariation"/>.</item>
    /// <item>Last-known COG true.</item>
    /// <item>Last-known COG magnetic + <see cref="MagneticVariation"/>.</item>
    /// </list>
    /// </summary>
    public double? CourseOverGroundTrueStrictLastKnown =>
        CourseOverGroundTrueStrict
        ?? TrueOrCorrected(
            _instruments.LastKnown(InstrumentChannel.CourseOverGroundTrue),
            _instruments.LastKnown(InstrumentChannel.CourseOverGroundMagnetic));

    /// <summary>Course for the CPA ALARM only:
    /// <see cref="CourseOverGroundTrueStrictLastKnown"/>, else the last
    /// known uncorrected magnetic COG as an approximation
    /// (<see cref="CourseOverGroundIsApproximate"/>): off by the local
    /// variation, but a slightly wrong course still raises a collision
    /// warning where no course raises none. Nothing is drawn or classified
    /// from the approximation. Null when no COG is known.</summary>
    public double? CourseOverGroundTrueResolved =>
        CourseOverGroundTrueStrictLastKnown ?? _instruments.LastKnown(InstrumentChannel.CourseOverGroundMagnetic);

    /// <summary>True when <see cref="CourseOverGroundTrueResolved"/> is the
    /// uncorrected magnetic COG (no true COG, no variation).</summary>
    public bool CourseOverGroundIsApproximate =>
        CourseOverGroundTrueStrictLastKnown is null
        && _instruments.LastKnown(InstrumentChannel.CourseOverGroundMagnetic) is not null;

    /// <summary>Last known speed over ground in m/s while younger than
    /// <see cref="InstrumentFreshness.LostAfter"/>: the CPA family's
    /// companion to <see cref="CourseOverGroundTrueResolved"/>.
    /// Everything else reads <see cref="SpeedOverGround"/>.</summary>
    public double? SpeedOverGroundLastKnown => _instruments.LastKnown(InstrumentChannel.SpeedOverGround);

    // Wind readings, each null once stale.
    public double? WindAngleApparent => Live(InstrumentChannel.WindAngleApparent);  // AWA (radians, -PI to PI relative to bow)
    public double? WindSpeedApparent => Live(InstrumentChannel.WindSpeedApparent);  // AWS (m/s)
    public double? WindAngleTrue => Live(InstrumentChannel.WindAngleTrue);          // TWA (radians, -PI to PI relative to bow)
    public double? WindSpeedTrue => Live(InstrumentChannel.WindSpeedTrue);          // TWS (m/s)
    public double? WindDirectionTrue => Live(InstrumentChannel.WindDirectionTrue);  // TWD (radians, 0 to 2PI from north)
    /// <summary>UTC timestamp of the most recent SignalK delta the
    /// client received. Updated regardless of which path(s) the delta
    /// carried, so it answers "when did we last hear from the server?"
    /// rather than "when was this specific value sampled?". Display
    /// callers should convert to local time for the helm.</summary>
    public DateTime? LastReceivedUtc { get; private set; }

    // Anchor alarm data (from signalk-anchoralarm-plugin)
    public double? AnchorLatitude => _anchor.Pin?.Lat;
    public double? AnchorLongitude => _anchor.Pin?.Lon;

    /// <inheritdoc cref="AnchorWatchState.MaxRadius"/>
    public double? AnchorMaxRadius => _anchor.MaxRadius;

    /// <inheritdoc cref="AnchorWatchState.PeakRadius"/>
    public double? AnchorPeakRadius => _anchor.PeakRadius;

    public bool AnchorActive => _anchor.IsActive;

    /// <summary>Anchor dropped but not armed: the plugin's v2 two-step
    /// flow has a pin (<c>navigation.anchor.position</c>) but no
    /// <c>maxRadius</c> yet. The plugin does no drag check in this state,
    /// so every surface (button, chart, HUD card, the ANCHOR NOT ARMED
    /// alarm) must read it as "alarm NOT active". The one definition;
    /// implies both anchor coordinates are set.</summary>
    public bool AnchorIncomplete => AnchorActive && AnchorMaxRadius is null;

    /// <inheritdoc cref="CollisionAlertsState.Paused"/>
    public int? CollisionAlertsPaused => _collisionAlerts.Paused;

    /// <inheritdoc cref="CollisionAlertsState.PausedRevision"/>
    public int CollisionAlertsPausedRevision => _collisionAlerts.PausedRevision;

    /// <inheritdoc cref="CollisionAlertsState.Seen"/>
    public bool CollisionAlertsSeen => _collisionAlerts.Seen;

    /// <inheritdoc cref="CollisionAlertsState.Status"/>
    public CollisionAlertsStatus? CollisionAlertsStatus => _collisionAlerts.Status;

    /// <inheritdoc cref="CollisionAlertsState.StatusGap"/>
    public TimeSpan? CollisionAlertsStatusGap => _collisionAlerts.StatusGap;

    /// <inheritdoc cref="CollisionAlertsState.MarkSeen"/>
    public bool MarkCollisionAlertsSeen()
    {
        lock (_lock) return _collisionAlerts.MarkSeen();
    }

    /// <inheritdoc cref="CollisionAlertsState.ForgetSeen"/>
    public void ForgetCollisionAlertsSeen()
    {
        lock (_lock) _collisionAlerts.ForgetSeen();
    }

    // Active course / route info
    public string? ActiveRouteHref => _course.ActiveRouteHref;
    public string? ActiveRouteName => _course.ActiveRouteName;
    public double? CourseNextPointLatitude => _course.NextPoint?.Lat;
    public double? CourseNextPointLongitude => _course.NextPoint?.Lon;
    public double? CourseNextPointDistance => _course.Distance;
    public double? CourseNextPointBearing => _course.Bearing;
    public double? CourseNextPointTimeToGo => _course.TimeToGo;
    public double? CourseNextPointVmg => _course.Vmg;
    public double? CrossTrackError => _course.CrossTrackError;

    /// <inheritdoc cref="CourseState.PerpendicularPassed"/>
    public bool? PerpendicularPassed => _course.PerpendicularPassed;

    /// <inheritdoc cref="CourseState.ArrivalCircleEntered"/>
    public bool? ArrivalCircleEntered => _course.ArrivalCircleEntered;

    /// <inheritdoc cref="CourseState.IsInsideNextCircle"/>
    internal bool IsInsideNextCircle => _course.IsInsideNextCircle;

    /// <inheritdoc cref="CourseState.LastArrival"/>
    public CourseArrival? LastArrival => _course.LastArrival;

    /// <inheritdoc cref="CourseState.ArrivalCircleMeters"/>
    public double? CourseArrivalCircleMeters => _course.ArrivalCircleMeters;

    /// <inheritdoc cref="CourseState.ActiveRouteDistanceRemaining"/>
    public double? ActiveRouteDistanceRemaining => _course.ActiveRouteDistanceRemaining;

    /// <inheritdoc cref="CourseState.ActiveRouteTimeToGo"/>
    public double? ActiveRouteTimeToGo => _course.ActiveRouteTimeToGo;

    /// <inheritdoc cref="CourseState.ActiveRoutePointIndex"/>
    public int? ActiveRoutePointIndex => _course.ActiveRoutePointIndex;

    /// <inheritdoc cref="CourseState.ActiveRoutePointTotal"/>
    public int? ActiveRoutePointTotal => _course.ActiveRoutePointTotal;

    /// <inheritdoc cref="CourseState.ActiveRouteReverse"/>
    public bool? ActiveRouteReverse => _course.ActiveRouteReverse;

    public double? CoursePreviousPointLatitude => _course.PreviousPoint?.Lat;
    public double? CoursePreviousPointLongitude => _course.PreviousPoint?.Lon;

    /// <summary>True while a course is active, a route or a course to a
    /// point (Navigate Here): the server reports a next point. The one
    /// definition of "a course is active". An active route always
    /// carries a next point, and no next point clears the whole course,
    /// route included (a null <c>nextPoint</c> in <c>SelfDeltaHandler</c>,
    /// a snapshot without one in <c>SignalkCourseSeeder</c>), so no next
    /// point also means no active route. A route href without a next
    /// point is a course still arriving (a replay on connect), not yet an
    /// active one.</summary>
    public bool HasActiveCourse => _course.NextPoint is not null;
    public bool HasPreviousPoint => _course.PreviousPoint is not null;

    /// <inheritdoc cref="CourseState.ServerAutoAdvance"/>
    public ServerAutoAdvance? ServerAutoAdvance => _course.ServerAutoAdvance;

    /// <inheritdoc cref="CourseState.ServerAutoAdvanceRevision"/>
    public int ServerAutoAdvanceRevision => _course.ServerAutoAdvanceRevision;

    // Autopilot. Its state and targets go stale like every instrument, but
    // a healthy pilot may send them only when they change, so each has two
    // getters: the live one, and the "Reported" one that keeps the last
    // word of such a pilot, to be shown as last reported.
    private string? _autopilotState;

    /// <summary>"standby", "auto", "route", "wind", ... while live, null
    /// otherwise.</summary>
    public string? AutopilotState => IsLive(InstrumentChannel.AutopilotState) ? _autopilotState : null;

    /// <summary><see cref="AutopilotState"/>, or while there is none the
    /// last state of a pilot that has only ever sent changes: it may be
    /// steering in that state or dead, nobody can tell. Null once a pilot
    /// that repeated its state fell silent, or withdrew it.</summary>
    public string? AutopilotStateReported =>
        _instruments.Reported(InstrumentChannel.AutopilotState) is null ? null : _autopilotState;

    /// <summary>The value of an autopilot target, live or last reported
    /// (<see cref="AutopilotStateReported"/>).</summary>
    public double? Reported(InstrumentChannel channel) => _instruments.Reported(channel);

    /// <summary>Autopilot target heading, radians, true
    /// (<c>steering.autopilot.target.headingTrue</c>). Null once stale.</summary>
    public double? AutopilotTargetHeading => Live(InstrumentChannel.AutopilotTargetHeadingTrue);

    /// <summary>Autopilot target heading in radians sourced from
    /// <c>steering.autopilot.target.headingMagnetic</c>. Some helms
    /// steer the AP in magnetic (their plotter publishes the target on
    /// the magnetic path); others publish true. We track both so the
    /// extended HDG HUD can surface whichever the bus actually carries
    /// rather than silently dropping a target a helm can see on their
    /// hardware AP head. Null when the magnetic variant isn't
    /// published, or stale.</summary>
    public double? AutopilotTargetHeadingMagnetic => Live(InstrumentChannel.AutopilotTargetHeadingMagnetic);

    /// <summary>The autopilot's target heading in the helm's heading
    /// reference (<see cref="PreferMagneticHeading"/>), the other one
    /// standing in when the preferred one isn't published; same rule as
    /// <see cref="HeadingReading"/>, so the two compare directly. Null
    /// without a live one.</summary>
    public DirectionReading? AutopilotTargetHeadingReading =>
        InHeadingReference(AutopilotTargetHeading, AutopilotTargetHeadingMagnetic);

    /// <summary><see cref="AutopilotTargetHeadingReading"/>, or while there
    /// is none the last reported one
    /// (<see cref="AutopilotStateReported"/>).</summary>
    public DirectionReading? AutopilotTargetHeadingReported => AutopilotTargetHeadingReading
        ?? InHeadingReference(
            Reported(InstrumentChannel.AutopilotTargetHeadingTrue),
            Reported(InstrumentChannel.AutopilotTargetHeadingMagnetic));

    /// <summary>Current rudder angle in radians, negative = port.
    /// Sourced from <c>steering.rudderAngle</c> (most common) with
    /// a fallback to <c>steering.autopilot.rudderAngle</c> which some
    /// AP plugins publish instead. Used by the extended HDG HUD so
    /// the helm can watch how hard the AP is working to hold course.
    /// Null without a live one of either.</summary>
    public double? RudderAngle =>
        Live(InstrumentChannel.RudderAngle) ?? Live(InstrumentChannel.AutopilotRudderAngle);

    // Tidal current
    // Null once stale.
    public double? CurrentSet => Live(InstrumentChannel.CurrentSet);      // Direction current flows TO (radians)
    public double? CurrentDrift => Live(InstrumentChannel.CurrentDrift);  // Speed of current (m/s)

    // Tide height + next high/low (published by plugins like mxtide /
    // signalk-tides-api). Heights are metres above chart datum; times
    // are UTC. All optional - silent if no plugin is installed.
    public double? TideHeightNow => _tideHeightNow.Value;
    public double? TideHeightHigh => _tideHeightHigh.Value;
    public double? TideHeightLow => _tideHeightLow.Value;
    public DateTime? TideTimeHigh => _tideTimeHigh.Value;
    public DateTime? TideTimeLow => _tideTimeLow.Value;
    public string? TideStationName => _tideStationName.Value;
    /// <summary>Metres from the vessel to the tide station
    /// (<c>environment.tide.stationDistance</c>, signalk-tides only when
    /// it picked the station by position). Null when not published or
    /// withdrawn; the displays then show no distance.</summary>
    public double? TideStationDistance { get; private set; }
    /// <summary>Coming tide extremes from the <c>tides</c> resource,
    /// fetched by <c>SignalkTideForecastSeeder</c>. Null when no plugin
    /// serves the resource; consumers then use the next low above.</summary>
    public TideForecast? TideForecast => _tideForecast.Value;

    /// <summary>Solar state from SignalK's <c>environment.sun</c> string
    /// path. Typical values from signalk-solar / sun plugins: "day",
    /// "dawn", "dusk", "night". Drives auto-night mode directly - the
    /// plugin knows about civil / nautical / astronomical twilight so
    /// we don't reimplement those cutoffs here.</summary>
    public string? SunState => _sunState.Value;

    /// <summary>Boat draft in metres, sourced from SignalK's
    /// <c>design.draft.current</c> (preferred) or <c>design.draft.maximum</c>
    /// (fallback when the current figure isn't published). Null on
    /// servers that don't advertise design data; in that case the
    /// Settings page's manual override applies instead. Consumers
    /// should use <c>DraftFromSignalK</c> directly; stays dormant when null
    /// so a well-configured SK seat wins, but manual still works.</summary>
    public double? DraftFromSignalK => _draftCurrent.Value ?? _draftMaximum.Value;

    private readonly VesselValue<double?> _magneticVariation = new();
    private readonly VesselValue<double?> _draftCurrent = new();
    private readonly VesselValue<double?> _draftMaximum = new();
    private readonly VesselValue<double?> _tideHeightNow = new();
    private readonly VesselValue<double?> _tideHeightHigh = new();
    private readonly VesselValue<double?> _tideHeightLow = new();
    private readonly VesselValue<DateTime?> _tideTimeHigh = new();
    private readonly VesselValue<DateTime?> _tideTimeLow = new();
    private readonly VesselValue<string?> _tideStationName = new();
    private readonly VesselValue<TideForecast?> _tideForecast = new();
    private readonly VesselValue<string?> _sunState = new();

    private IVesselValue[] VesselValues =>
    [
        _magneticVariation, _draftCurrent, _draftMaximum, _tideHeightNow, _tideHeightHigh, _tideHeightLow,
        _tideTimeHigh, _tideTimeLow, _tideStationName, _tideForecast, _sunState,
    ];

    /// <summary>The connection ended: what is here may be another vessel's
    /// than what comes on the next one (<see cref="ForgetVessel"/>).</summary>
    public void EndConnection()
    {
        lock (_lock)
        {
            foreach (var value in VesselValues) value.CarryOver();
            _anchor.EndConnection();
            _course.EndConnection();
            _collisionAlerts.EndConnection();
        }
    }

    /// <summary>Another vessel is own boat from here on, or it isn't known
    /// which one is: drops the draft, variation, tide, sun state and
    /// <see cref="ServerAutoAdvance"/> of an earlier connection. The server
    /// sends its own on connect; what is missing reads as unknown, never as the
    /// last boat's. Instrument readings age out by themselves, or go with the
    /// first ones of the next boat. The anchor stays, as this may be the same
    /// boat by another name: <see cref="ForgetLastAnchor"/>.</summary>
    public void ForgetVessel()
    {
        lock (_lock)
        {
            foreach (var value in VesselValues) value.ForgetCarriedOver();
            _course.ForgetVessel();
            _instruments.ChangeVessel();
        }
    }

    /// <summary>The server is another one, or own boat certainly is: drops the
    /// anchor watch of an earlier connection, and tells of it
    /// (<see cref="LastAnchorForgotten"/>).</summary>
    public void ForgetLastAnchor()
    {
        bool isWatchOver;
        lock (_lock) isWatchOver = _anchor.ForgetLastAnchor();
        if (isWatchOver) LastAnchorForgotten?.Invoke();
    }

    /// <summary>The anchor watch of the last server is gone without a raise.</summary>
    public event Action? LastAnchorForgotten;

    /// <summary>The server has no longer a draft of this kind; the other kind
    /// still counts.</summary>
    private bool WithdrawDraft(string path)
    {
        var draft = path switch
        {
            SkPaths.Design.DraftCurrent => _draftCurrent,
            SkPaths.Design.DraftMaximum => _draftMaximum,
            _ => null,
        };
        if (draft is null) return false;
        lock (_lock) draft.Value = null;
        return true;
    }

    /// <summary>The course provider has no longer a value: it sends null for a
    /// time to go while the boat gets no nearer. Returns whether one was held.</summary>
    private bool WithdrawCalculated(string path)
    {
        double? held;
        lock (_lock)
        {
            switch (path)
            {
                case SkPaths.Navigation.Course.CalcValues.Distance:
                    held = _course.Distance;
                    _course.ApplyDistance(null);
                    break;
                case SkPaths.Navigation.Course.CalcValues.BearingTrue:
                    (held, _course.Bearing) = (_course.Bearing, null);
                    break;
                case SkPaths.Navigation.Course.CalcValues.TimeToGo:
                    (held, _course.TimeToGo) = (_course.TimeToGo, null);
                    break;
                case SkPaths.Navigation.Course.CalcValues.VelocityMadeGood:
                    (held, _course.Vmg) = (_course.Vmg, null);
                    break;
                case SkPaths.Navigation.Course.CalcValues.CrossTrackError:
                    (held, _course.CrossTrackError) = (_course.CrossTrackError, null);
                    break;
                case SkPaths.Navigation.Course.CalcValues.RouteDistance:
                    (held, _course.ActiveRouteDistanceRemaining) = (_course.ActiveRouteDistanceRemaining, null);
                    break;
                case SkPaths.Navigation.Course.CalcValues.RouteTimeToGo:
                    (held, _course.ActiveRouteTimeToGo) = (_course.ActiveRouteTimeToGo, null);
                    break;
                default:
                    return false;
            }
        }
        return held is not null;
    }

    /// <summary>
    /// Applies a single SignalK path/value pair to the navigation state.
    /// Returns true if the value was recognized and applied. A null withdraws
    /// a reading (<see cref="Withdraw"/>), a draft or what the course provider
    /// calculated.
    /// </summary>
    /// <param name="sourceTicks">Ticks of the Signal K update's
    /// <c>timestamp</c> (server clock), 0 when it carried none. Tells a
    /// cache replay, an older reading or a provisional one from a live one
    /// (<see cref="InstrumentReadings.Record"/>); never used as a clock.</param>
    /// <param name="source">The update's <c>$source</c>; replays are told
    /// apart per source.</param>
    public bool Apply(string path, DeltaValue rawValue, long sourceTicks = 0, string? source = null)
    {
        if (!rawValue.TryGetNumber(out var number))
            return rawValue.IsNull && (WithdrawDraft(path) || WithdrawCalculated(path) || Withdraw(path, source));
        double? value = number;

        lock (_lock)
        {
            if (ChannelOf(path) is { } channel) return ApplyReading(channel, number, sourceTicks, source);

            // A new number / bool / string path needs a property above, a case
            // here and a subscription in SignalkSubscriptions.Tiers; see
            // SelfDeltaHandler for the other shapes. An instrument path that
            // goes stale is an InstrumentChannel and has its entry in
            // ChannelOf instead.
            switch (path)
            {
                case SkPaths.Navigation.CollisionAlerts.Paused:
                    return _collisionAlerts.ApplyPaused(number);
                case SkPaths.Navigation.MagneticVariation:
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
                    _magneticVariation.Value = value;
                    break;
                case SkPaths.Design.DraftCurrent:
                    _draftCurrent.Value = value;
                    break;
                case SkPaths.Design.DraftMaximum:
                    _draftMaximum.Value = value;
                    break;
                case SkPaths.Navigation.Anchor.MaxRadius:
                    _anchor.MaxRadius = value;
                    break;
                case SkPaths.Navigation.Course.CalcValues.Distance:
                    _course.ApplyDistance(number);
                    break;
                case SkPaths.Navigation.Course.CalcValues.BearingTrue:
                    _course.Bearing = value;
                    break;
                case SkPaths.Navigation.Course.CalcValues.TimeToGo:
                    _course.TimeToGo = value;
                    break;
                case SkPaths.Navigation.Course.CalcValues.VelocityMadeGood:
                    _course.Vmg = value;
                    break;
                case SkPaths.Navigation.Course.CalcValues.CrossTrackError:
                    _course.CrossTrackError = value;
                    break;
                case SkPaths.Navigation.Course.ArrivalCircle:
                    _course.ArrivalCircleMeters = value;
                    break;
                case SkPaths.Environment.Tide.HeightNow:
                    _tideHeightNow.Value = value;
                    break;
                case SkPaths.Environment.Tide.HeightHigh:
                    _tideHeightHigh.Value = value;
                    break;
                case SkPaths.Environment.Tide.HeightLow:
                    _tideHeightLow.Value = value;
                    break;
                case SkPaths.Environment.Tide.StationDistance:
                    if (!double.IsFinite(value.Value) || value.Value < 0) return false;
                    TideStationDistance = value;
                    break;
                case SkPaths.Navigation.Course.CalcValues.RouteDistance:
                    _course.ActiveRouteDistanceRemaining = value;
                    break;
                case SkPaths.Navigation.Course.CalcValues.RouteTimeToGo:
                    _course.ActiveRouteTimeToGo = value;
                    break;
                case SkPaths.Navigation.Course.ActiveRoutePointIndex:
                    _course.ApplyActiveRoutePointIndex(number);
                    break;
                case SkPaths.Navigation.Course.ActiveRoutePointTotal:
                    _course.ApplyActiveRoutePointTotal(number);
                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    /// <summary>A number on the path of <paramref name="channel"/> (caller
    /// holds the lock). Returns false for one that is no number.</summary>
    private bool ApplyReading(InstrumentChannel channel, double value, long sourceTicks, string? source)
    {
        switch (channel)
        {
            case InstrumentChannel.Position or InstrumentChannel.AutopilotState:
                return false;
            case InstrumentChannel.AutopilotTargetHeadingTrue
                or InstrumentChannel.AutopilotTargetHeadingMagnetic
                or InstrumentChannel.AutopilotTargetWindAngle:
                _instruments.Report(channel, value, sourceTicks, source);
                return true;
            case InstrumentChannel.AnchorCurrentRadius:
                if (_instruments.Record(channel, value, sourceTicks, source) == ReadingKind.Live)
                    _anchor.NotePluginDistance(value);
                return true;
            default:
                _instruments.Record(channel, value, sourceTicks, source);
                return true;
        }
    }

    /// <summary>
    /// Applies a position update (latitude/longitude). The coordinates
    /// stay readable once stale (the last fix); see
    /// <see cref="IsPositionStale"/>.
    /// </summary>
    /// <param name="sourceTicks">As for <see cref="Apply"/>.</param>
    /// <param name="source">As for <see cref="Apply"/>.</param>
    public void ApplyPosition(double latitude, double longitude, long sourceTicks = 0, string? source = null)
    {
        lock (_lock)
        {
            bool wasLive = _instruments.IsLive(InstrumentChannel.Position);
            bool wasHeld = _instruments.IsHeld(InstrumentChannel.Position);
            // One number per fix for the replay check: a change in either
            // coordinate changes it.
            var kind = _instruments.Record(InstrumentChannel.Position, latitude * 360.0 + longitude, sourceTicks, source);
            if (kind == ReadingKind.Ignored) return;
            _fix.Position = (latitude, longitude);
            _anchor.NoteFix(isLive: kind == ReadingKind.Live, wasLive);
            // The display time follows the clock the fix ages on: a live
            // fix, or the arrival of the first (provisional) one.
            if (kind == ReadingKind.Live || !wasHeld) PositionUpdatedUtc = UtcNow();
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
        lock (_lock) _anchor.ApplyPin(latitude, longitude);
    }

    /// <inheritdoc cref="CollisionAlertsState.ApplyStatus"/>
    public void ApplyCollisionAlertsStatus(CollisionAlertsStatus? status)
    {
        lock (_lock) _collisionAlerts.ApplyStatus(status);
    }

    /// <inheritdoc cref="CollisionAlertsState.SeedPaused"/>
    public bool SeedCollisionAlertsPaused(double paused, int revisionBefore)
    {
        lock (_lock) return _collisionAlerts.SeedPaused(paused, revisionBefore);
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
            bool changed = !Equals(TideForecast, forecast);
            // An equal one too: it is this boat's now.
            _tideForecast.Value = forecast;
            return changed;
        }
    }

    /// <summary>Drops the alarm radius only and keeps the pin: a null
    /// <c>navigation.anchor.maxRadius</c> means "not armed" in the
    /// plugin's two-step flow, which a fresh subscription replays right
    /// after the pin while the helm is between Drop and Set radius.</summary>
    public void ClearAnchorRadius()
    {
        lock (_lock) _anchor.MaxRadius = null;
    }

    public void ClearAnchor()
    {
        lock (_lock) _anchor.Clear();
    }

    /// <inheritdoc cref="CourseState.IsSameWaypoint"/>
    internal static bool IsSameWaypoint((double? Lat, double? Lon) a, (double? Lat, double? Lon) b) =>
        CourseState.IsSameWaypoint(a, b);

    /// <inheritdoc cref="CourseState.HasLeft"/>
    internal static bool HasLeft(double distance, double reach) => CourseState.HasLeft(distance, reach);

    public void ApplyCourseNextPointPosition(double latitude, double longitude)
    {
        lock (_lock) _course.ApplyNextPoint(latitude, longitude);
    }

    public void ApplyCoursePreviousPointPosition(double latitude, double longitude)
    {
        lock (_lock) _course.ApplyPreviousPoint(latitude, longitude);
    }

    /// <inheritdoc cref="CourseState.Clear"/>
    public void ClearCourse()
    {
        lock (_lock) _course.Clear();
    }

    /// <inheritdoc cref="CourseState.AcceptServerAutoAdvance"/>
    public void AcceptServerAutoAdvance(ServerAutoAdvance accepted, int revisionBefore)
    {
        lock (_lock) _course.AcceptServerAutoAdvance(accepted, revisionBefore);
    }

    /// <inheritdoc cref="CourseState.SeedServerAutoAdvance"/>
    public bool SeedServerAutoAdvance(ServerAutoAdvance? answer, int revisionBefore)
    {
        lock (_lock) return _course.SeedServerAutoAdvance(answer, revisionBefore);
    }

    /// <inheritdoc cref="CourseState.ApplyActiveRoute"/>
    public bool ApplyActiveRoute(JsonElement route)
    {
        lock (_lock) return _course.ApplyActiveRoute(route);
    }

    /// <inheritdoc cref="CourseState.ClearActiveRoute"/>
    public bool ClearActiveRoute()
    {
        lock (_lock) return _course.ClearActiveRoute();
    }

    /// <inheritdoc cref="CourseState.ClearPreviousPoint"/>
    public bool ClearCoursePreviousPoint()
    {
        lock (_lock) return _course.ClearPreviousPoint();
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
                // The course provider sends each flag as a notification and
                // as a calculated value.
                case SkPaths.Notifications.PerpendicularPassed:
                case SkPaths.Navigation.Course.CalcValues.PerpendicularPassed:
                    _course.ApplyPerpendicularPassed(value);
                    break;
                case SkPaths.Notifications.ArrivalCircleEntered:
                case SkPaths.Navigation.Course.CalcValues.ArrivalCircleEntered:
                    _course.ApplyArrivalCircleEntered(value);
                    break;
                case SkPaths.Navigation.Course.ActiveRouteReverse:
                    _course.ApplyActiveRouteReverse(value);
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Applies a string-valued SignalK path (route href, route name,
    /// autopilot state). Returns true if recognized.
    /// </summary>
    /// <param name="sourceTicks">As for <see cref="Apply"/>.</param>
    /// <param name="source">As for <see cref="Apply"/>.</param>
    public bool ApplyString(string path, string? value, long sourceTicks = 0, string? source = null)
    {
        lock (_lock)
        {
            switch (path)
            {
                case SkPaths.Navigation.Course.ActiveRouteHref:
                    _course.ApplyActiveRouteHref(value);
                    break;
                case SkPaths.Navigation.Course.ActiveRouteName:
                    _course.ApplyActiveRouteName(value);
                    break;
                case SkPaths.Navigation.Course.AutoAdvance:
                    if (string.IsNullOrEmpty(value)) return false;
                    _course.ApplyServerAutoAdvance(ServerAutoAdvance.Parse(value));
                    break;
                case SkPaths.Steering.Autopilot.State:
                    // An empty state names none, like a null.
                    if (string.IsNullOrEmpty(value)) return _instruments.Withdraw(InstrumentChannel.AutopilotState, source);
                    // The freshness state works on numbers, and only
                    // compares them: the hash stands for the text.
                    if (_instruments.Report(InstrumentChannel.AutopilotState,
                        string.GetHashCode(value, StringComparison.Ordinal), sourceTicks, source))
                        _autopilotState = value;
                    break;
                case SkPaths.Environment.Tide.TimeHigh:
                    _tideTimeHigh.Value = ParseUtc(value);
                    break;
                case SkPaths.Environment.Tide.TimeLow:
                    _tideTimeLow.Value = ParseUtc(value);
                    break;
                case SkPaths.Environment.Tide.StationName:
                    _tideStationName.Value = value;
                    break;
                case SkPaths.Environment.Sun:
                    // Published by some solar plugins as a plain string
                    // ("day" / "dawn" / "dusk" / "night"). Normalised to
                    // lower-case so downstream comparisons don't trip on
                    // case drift between plugins.
                    _sunState.Value = string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();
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
