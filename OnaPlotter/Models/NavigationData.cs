using OnaPlotter.Utilities;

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
    public double? Latitude { get; private set; }
    public double? Longitude { get; private set; }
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
        ?? From(_instruments.LastKnown(InstrumentChannel.DepthBelowKeel), DepthReference.Keel)
        ?? From(_instruments.LastKnown(InstrumentChannel.DepthBelowTransducer), DepthReference.Transducer)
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

    /// <summary>The depth card's freshness: <see cref="FieldFreshness.Live"/>
    /// while the shown depth (keel, else transducer) is live,
    /// <see cref="FieldFreshness.Dead"/> once every published depth is
    /// lost, <see cref="FieldFreshness.Stale"/> in between and
    /// <see cref="FieldFreshness.Missing"/> without any depth.</summary>
    public FieldFreshness DepthFreshness
    {
        get
        {
            if (DepthBelowKeel is not null || Depth is not null) return FieldFreshness.Live;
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

    /// <summary>System clock. DI and clock-sensitive tests use
    /// <see cref="NavigationData(TimeProvider)"/>.</summary>
    public NavigationData() : this(TimeProvider.System) { }

    public NavigationData(TimeProvider time)
    {
        _time = time;
        _instruments = new InstrumentReadings(time);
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

    /// <summary>Records a reading of a number channel (caller holds the
    /// lock). A provisional reading only fills a channel that has no live
    /// value, so a cached replay never replaces a live one. Returns what
    /// the reading was.</summary>
    private ReadingKind Read(InstrumentChannel channel, double value, long sourceTicks, string? source)
    {
        bool wasLive = _instruments.IsLive(channel);
        var kind = _instruments.Record(channel, value, sourceTicks, source);
        if (kind == ReadingKind.Live || (kind == ReadingKind.Provisional && !wasLive))
            _instruments.Set(channel, value);
        return kind;
    }

    /// <summary>The instrument channel a Signal K path feeds, or null. Used
    /// for null values only (<see cref="Withdraw"/>); numbers take the
    /// matching <see cref="Apply"/> case, so a delta goes through one
    /// switch.</summary>
    private static InstrumentChannel? ChannelOf(string path) => path switch
    {
        OnaPlotter.Utilities.SkPaths.Navigation.Position => InstrumentChannel.Position,
        OnaPlotter.Utilities.SkPaths.Navigation.SpeedOverGround => InstrumentChannel.SpeedOverGround,
        OnaPlotter.Utilities.SkPaths.Navigation.CourseOverGroundTrue => InstrumentChannel.CourseOverGroundTrue,
        OnaPlotter.Utilities.SkPaths.Navigation.CourseOverGroundMagnetic => InstrumentChannel.CourseOverGroundMagnetic,
        OnaPlotter.Utilities.SkPaths.Navigation.HeadingTrue => InstrumentChannel.HeadingTrue,
        OnaPlotter.Utilities.SkPaths.Navigation.HeadingMagnetic => InstrumentChannel.HeadingMagnetic,
        OnaPlotter.Utilities.SkPaths.Environment.Wind.AngleApparent => InstrumentChannel.WindAngleApparent,
        OnaPlotter.Utilities.SkPaths.Environment.Wind.SpeedApparent => InstrumentChannel.WindSpeedApparent,
        OnaPlotter.Utilities.SkPaths.Environment.Wind.AngleTrueWater => InstrumentChannel.WindAngleTrue,
        OnaPlotter.Utilities.SkPaths.Environment.Wind.SpeedTrue => InstrumentChannel.WindSpeedTrue,
        OnaPlotter.Utilities.SkPaths.Environment.Wind.DirectionTrue => InstrumentChannel.WindDirectionTrue,
        OnaPlotter.Utilities.SkPaths.Environment.Current.SetTrue => InstrumentChannel.CurrentSet,
        OnaPlotter.Utilities.SkPaths.Environment.Current.Drift => InstrumentChannel.CurrentDrift,
        OnaPlotter.Utilities.SkPaths.Environment.Depth.BelowKeel => InstrumentChannel.DepthBelowKeel,
        OnaPlotter.Utilities.SkPaths.Environment.Depth.BelowTransducer => InstrumentChannel.DepthBelowTransducer,
        OnaPlotter.Utilities.SkPaths.Environment.Depth.BelowSurface => InstrumentChannel.DepthBelowSurface,
        OnaPlotter.Utilities.SkPaths.Navigation.Anchor.CurrentRadius => InstrumentChannel.AnchorCurrentRadius,
        OnaPlotter.Utilities.SkPaths.Navigation.SpeedThroughWater => InstrumentChannel.SpeedThroughWater,
        OnaPlotter.Utilities.SkPaths.Steering.Autopilot.State => InstrumentChannel.AutopilotState,
        OnaPlotter.Utilities.SkPaths.Steering.Autopilot.TargetHeadingTrue => InstrumentChannel.AutopilotTargetHeadingTrue,
        OnaPlotter.Utilities.SkPaths.Steering.Autopilot.TargetHeadingMagnetic => InstrumentChannel.AutopilotTargetHeadingMagnetic,
        OnaPlotter.Utilities.SkPaths.Steering.Autopilot.TargetWindAngleApparent => InstrumentChannel.AutopilotTargetWindAngle,
        OnaPlotter.Utilities.SkPaths.Steering.RudderAngle => InstrumentChannel.RudderAngle,
        OnaPlotter.Utilities.SkPaths.Steering.Autopilot.RudderAngle => InstrumentChannel.AutopilotRudderAngle,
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
            return SpeedOverGroundLastKnown is double sog && sog >= OnaPlotter.Utilities.Cpa.StationaryMs;
        }
    }

    /// <summary>
    /// The anchor is armed and the boat is within its alarm radius
    /// (<see cref="AnchorDistance"/>). Without a live distance, false.
    /// </summary>
    public bool IsLyingToAnchor =>
        AnchorActive && AnchorMaxRadius is double max && AnchorDistance is double distance && distance <= max;

    /// <summary>The fix or the own motion is lost: CPA stops (the chip and
    /// the vessel list show no local band) and POSITION LOST shows.</summary>
    public bool IsFixOrMotionLost => IsPositionFixLost || IsMotionLost;

    /// <summary>The anchor plugin's measured distance to the anchor
    /// (<c>navigation.anchor.currentRadius</c>); null unless live.</summary>
    public double? AnchorCurrentRadius => Live(InstrumentChannel.AnchorCurrentRadius);

    /// <summary>Last known <see cref="AnchorCurrentRadius"/> while younger
    /// than <see cref="InstrumentFreshness.LostAfter"/>.</summary>
    public double? AnchorCurrentRadiusLastKnown => _instruments.LastKnown(InstrumentChannel.AnchorCurrentRadius);

    /// <summary>How far the boat is from the anchor now: the plugin's
    /// <see cref="AnchorCurrentRadius"/>, or while the plugin is silent the
    /// distance of the own live fix from the pin. Null without either.</summary>
    public double? AnchorDistance =>
        AnchorCurrentRadius ?? (_instruments.IsLive(InstrumentChannel.Position) ? OwnAnchorDistance : null);

    /// <summary><see cref="AnchorDistance"/>, or the last known one while
    /// younger than <see cref="InstrumentFreshness.LostAfter"/>: the drag
    /// check rides through a short gap on it and stops on a frozen
    /// one.</summary>
    public double? AnchorDistanceLastKnown
    {
        get
        {
            if (AnchorDistance is double now) return now;
            double? own = _instruments.LastKnown(InstrumentChannel.Position) is not null ? OwnAnchorDistance : null;
            // The plugin measures by the same GPS, so its last word is no newer
            // than a fix that was live. One that never was may be the server's
            // cache of a dead source.
            return _wasFixLive ? own ?? AnchorCurrentRadiusLastKnown : AnchorCurrentRadiusLastKnown ?? own;
        }
    }

    /// <summary>The anchor is armed and its plugin has said nothing for
    /// <see cref="InstrumentFreshness.LostAfter"/> in which it could have: this
    /// plotter measures by itself (<see cref="AnchorDistance"/>), but the
    /// server's own anchor alarm may be dead. Without a live fix the plugin has
    /// nothing to measure either, so only the time since the fix came back
    /// counts.</summary>
    public bool IsAnchorPluginSilent =>
        AnchorActive && AnchorMaxRadius is not null && AnchorCurrentRadius is null && AnchorDistance is not null
        && _time.GetElapsedTime(_anchorPluginDueSince) >= InstrumentFreshness.LostAfter;

    // Since when a distance from the plugin is due: its last one, a new pin, its
    // arming, or the return of the fix.
    private long _anchorPluginDueSince;

    private double? OwnAnchorDistance =>
        _isFixOfPin && _anchorPin.Value is { } pin && Latitude is double lat && Longitude is double lon
            ? OnaPlotter.Utilities.GeoMath.HaversineMeters(lat, lon, pin.Lat, pin.Lon)
            : null;

    // Whether the held fix may be measured from the held pin. Not a fix of this
    // connection from a pin of an earlier one: that anchor may have been raised
    // in between, and the server says nothing of an anchor it doesn't have. Nor
    // a new pin from the fix before the connection: that is where the boat was
    // then, or another server's boat. The end of a connection changes nothing,
    // nor does the same pin sent again before a fix.
    private bool _isFixOfPin;
    private bool _isFixOfThisConnection;
    private bool _wasFixLive;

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
    public double? MagneticVariation => _magneticVariation.Value;

    /// <summary>True-north course over ground in radians (0..2π) for
    /// anything drawn against true north from the live course: the
    /// SailSteer course line (<c>ChartRotation.CourseTrueRad</c>).
    /// Live <see cref="CourseOverGroundTrue"/>, else live
    /// <see cref="CourseOverGroundMagnetic"/> + <see cref="MagneticVariation"/>;
    /// null otherwise, never the uncorrected magnetic value.</summary>
    public double? CourseOverGroundTrueStrict =>
        CourseOverGroundTrue
        ?? (CourseOverGroundMagnetic is double m ? MagneticToTrue(m) : null);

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
    public double? CourseOverGroundTrueStrictLastKnown
    {
        get
        {
            if (CourseOverGroundTrueStrict is double live) return live;
            if (_instruments.LastKnown(InstrumentChannel.CourseOverGroundTrue) is double t) return t;
            return _instruments.LastKnown(InstrumentChannel.CourseOverGroundMagnetic) is double m ? MagneticToTrue(m) : null;
        }
    }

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
    public double? AnchorLatitude => _anchorPin.Value?.Lat;
    public double? AnchorLongitude => _anchorPin.Value?.Lon;
    public double? AnchorMaxRadius => _anchorMaxRadius.Value;
    /// <summary>The largest <see cref="AnchorDistance"/> observed
    /// since the anchor was dropped this session. Helm reads it as
    /// "we drifted to X m at peak; the alarm threshold is Y m" without
    /// having to remember the highest value they saw scrolling. Reset
    /// to null on <see cref="ClearAnchor"/> and on a re-drop.</summary>
    public double? AnchorPeakRadius { get; private set; }

    public bool AnchorActive => _anchorPin.Value is not null;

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
    /// automatic move to the next <c>activeRoute/pointIndex</c> when the
    /// user has auto-advance enabled, matching commercial-chartplotter
    /// behaviour.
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

    /// <summary>The last waypoint the boat reached, or null. Kept when the
    /// course moves on: with auto-advance that can happen before anyone has
    /// looked at the flags. A waypoint is reached again only after the course
    /// went to another one or was ended for a while, or after the boat has
    /// clearly left it (<see cref="HasLeft"/>): at the edge of the circle the
    /// flags come and go, and after a connect the server repeats them.
    /// Without a distance from the server only the course tells. Entering the
    /// circle after the perpendicular was passed far outside it is an arrival
    /// of its own.
    /// <para>The flags don't name their leg. One that is still true from the
    /// leg before counts once the boat is inside the next waypoint's circle.
    /// If the server never resets them and publishes no circle, or the boat
    /// passes outside it, that arrival is missed.</para>
    /// <para>A server that moves the route on by itself sends the flags only at
    /// the last waypoint. At the others its step to the next leg is the
    /// arrival (<see cref="RouteStepWatch"/>).</para></summary>
    public CourseArrival? LastArrival { get; private set; }

    /// <summary>The waypoint of <see cref="LastArrival"/> can be reached
    /// again.</summary>
    private bool _leftLastArrival;

    /// <summary>An arrival at the next point was told since the course went
    /// there. Unlike <see cref="_leftLastArrival"/> the boat sailing on does
    /// not change it: whoever then moves the route on is late, not at the
    /// waypoint.</summary>
    private bool _toldAtNextPoint;

    /// <summary>The perpendicular was passed when the course was cleared, or
    /// may have been since, the boat being at the waypoint. The server
    /// repeats it after a connect.</summary>
    private bool _perpendicularMayRepeat;

    /// <summary>Within how many metres of its waypoint the boat was at
    /// <see cref="LastArrival"/>, 0 if not known: the circle's radius, or
    /// more where the perpendicular was passed outside it.</summary>
    private double _lastArrivalReach;

    /// <summary>When the course was ended, while there is none.</summary>
    private DateTime? _courseClearedUtc;

    /// <summary>A course that is gone for this long was ended. The replay
    /// after a connect can clear it for a moment before the server sends the
    /// same waypoint again; <see cref="Services.AutoAdvanceService.LiveSettle"/>
    /// allows for the same moment.</summary>
    private static readonly TimeSpan CourseEnded = TimeSpan.FromSeconds(3);

    /// <summary>The server reported an arrival before its waypoint was
    /// known.</summary>
    private bool _arrivalLacksWaypoint;

    private readonly RouteStepWatch _routeSteps = new();

    /// <summary>Server-published arrival-circle radius (metres) for the
    /// CURRENT leg. Sourced from <c>navigation.course.arrivalCircle</c>
    /// (SK v2 Course API). Used by the chart's arrival-ring overlay,
    /// the route HUD, and the client-side APPROACH alarm so all three
    /// agree with the radius the server uses to flip
    /// <see cref="ArrivalCircleEntered"/>. Null when the server doesn't
    /// publish the path; there is then no ring, and no APPROACH alarm that
    /// goes by the distance.</summary>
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

    private DirectionReading? InHeadingReference(double? trueRad, double? magneticRad) => PreferMagneticHeading
        ? Reading(magneticRad, NorthReference.Magnetic) ?? Reading(trueRad, NorthReference.True)
        : Reading(trueRad, NorthReference.True) ?? Reading(magneticRad, NorthReference.Magnetic);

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
    private readonly VesselValue<ServerAutoAdvance?> _serverAutoAdvance = new();
    private readonly VesselValue<(double Lat, double Lon)?> _anchorPin = new();
    private readonly VesselValue<double?> _anchorMaxRadius = new();

    // Without the anchor, which has a rule of its own (ForgetLastAnchor).
    private IVesselValue[] VesselValues =>
    [
        _magneticVariation, _draftCurrent, _draftMaximum, _tideHeightNow, _tideHeightHigh, _tideHeightLow,
        _tideTimeHigh, _tideTimeLow, _tideStationName, _tideForecast, _sunState,
        _serverAutoAdvance,
    ];

    /// <summary>The connection ended: what is here may be another vessel's
    /// than what comes on the next one (<see cref="ForgetVessel"/>).</summary>
    public void EndConnection()
    {
        lock (_lock)
        {
            foreach (var value in VesselValues) value.CarryOver();
            _anchorPin.CarryOver();
            _anchorMaxRadius.CarryOver();
            _isFixOfThisConnection = false;
            _serverAutoAdvanceRevision++;
        }
    }

    /// <summary>Another vessel is own boat from here on, or it isn't known
    /// which one is: drops the draft, variation, tide, sun state and
    /// <see cref="ServerAutoAdvance"/> of an earlier connection. The server sends its own on connect; what is
    /// missing reads as unknown, never as the last boat's. Instrument readings
    /// age out by themselves. The anchor stays, as this may be the same boat
    /// by another name: <see cref="ForgetLastAnchor"/>.</summary>
    public void ForgetVessel()
    {
        lock (_lock)
        {
            foreach (var value in VesselValues) value.ForgetCarriedOver();
        }
    }

    /// <summary>The server is another one, or own boat certainly is: drops the
    /// anchor watch of an earlier connection, and tells of it
    /// (<see cref="LastAnchorForgotten"/>).</summary>
    public void ForgetLastAnchor()
    {
        bool isWatchOver;
        lock (_lock)
        {
            // Over too when the next boat's pin came first: the last radius
            // made it look armed.
            isWatchOver = AnchorActive
                && (_anchorPin.IsCarriedOver || (AnchorMaxRadius is not null && _anchorMaxRadius.IsCarriedOver));
            if (AnchorActive && _anchorPin.IsCarriedOver) ForgetAnchorDistances();
            _anchorPin.ForgetCarriedOver();
            _anchorMaxRadius.ForgetCarriedOver();
        }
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
            "design.draft.current" => _draftCurrent,
            "design.draft.maximum" => _draftMaximum,
            _ => null,
        };
        if (draft is null) return false;
        lock (_lock) draft.Value = null;
        return true;
    }

    /// <summary>
    /// Applies a single SignalK path/value pair to the navigation state.
    /// Returns true if the value was recognized and applied. A null on an
    /// <see cref="InstrumentChannel"/> path or a draft withdraws it
    /// (<see cref="Withdraw"/>).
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
            return rawValue.IsNull && (WithdrawDraft(path) || Withdraw(path, source));
        double? value = number;

        lock (_lock)
        {
            // A new number / bool / string path needs a property above, a case
            // here and a subscription in SignalkClient.Tiers; see
            // SelfDeltaHandler for the other shapes. An instrument path that
            // goes stale is an InstrumentChannel: a Read case here plus its
            // ChannelOf entry for nulls.
            switch (path)
            {
                case OnaPlotter.Utilities.SkPaths.Navigation.SpeedOverGround:
                    Read(InstrumentChannel.SpeedOverGround, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.CourseOverGroundTrue:
                    Read(InstrumentChannel.CourseOverGroundTrue, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.CourseOverGroundMagnetic:
                    Read(InstrumentChannel.CourseOverGroundMagnetic, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.HeadingTrue:
                    Read(InstrumentChannel.HeadingTrue, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.HeadingMagnetic:
                    Read(InstrumentChannel.HeadingMagnetic, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Environment.Wind.AngleApparent:
                    Read(InstrumentChannel.WindAngleApparent, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Environment.Wind.SpeedApparent:
                    Read(InstrumentChannel.WindSpeedApparent, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Environment.Wind.AngleTrueWater:
                    Read(InstrumentChannel.WindAngleTrue, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Environment.Wind.SpeedTrue:
                    Read(InstrumentChannel.WindSpeedTrue, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Environment.Wind.DirectionTrue:
                    Read(InstrumentChannel.WindDirectionTrue, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Environment.Current.SetTrue:
                    Read(InstrumentChannel.CurrentSet, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Environment.Current.Drift:
                    Read(InstrumentChannel.CurrentDrift, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Environment.Depth.BelowKeel:
                    Read(InstrumentChannel.DepthBelowKeel, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Environment.Depth.BelowTransducer:
                    Read(InstrumentChannel.DepthBelowTransducer, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Environment.Depth.BelowSurface:
                    Read(InstrumentChannel.DepthBelowSurface, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Position:
                    // A bare number on navigation.position is malformed.
                    return false;
                case OnaPlotter.Utilities.SkPaths.Navigation.SpeedThroughWater:
                    Read(InstrumentChannel.SpeedThroughWater, number, sourceTicks, source);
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
                    _magneticVariation.Value = value;
                    break;
                case "design.draft.current":
                    _draftCurrent.Value = value;
                    break;
                case "design.draft.maximum":
                    _draftMaximum.Value = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Anchor.MaxRadius:
                    if (AnchorMaxRadius is null) _anchorPluginDueSince = _time.GetTimestamp();
                    _anchorMaxRadius.Value = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Anchor.CurrentRadius:
                    // Track the peak observed distance so the helm can
                    // tell at a glance "we drifted to N m at the worst,
                    // alarm is M m" without watching the live value
                    // tick up and down. Monotonic until ClearAnchor()
                    // resets it on the next anchor drop. Live readings
                    // only: a cached replay is no measurement.
                    if (Read(InstrumentChannel.AnchorCurrentRadius, number, sourceTicks, source) == ReadingKind.Live)
                    {
                        _anchorPluginDueSince = _time.GetTimestamp();
                        NoteAnchorDistance(number);
                    }
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.CalcValues.Distance:
                    CourseNextPointDistance = value;
                    NoteDistanceForRouteStep();
                    NoteLeavingLastArrival();
                    NoteArrivalInsideNextCircle();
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
                case OnaPlotter.Utilities.SkPaths.Steering.Autopilot.TargetHeadingTrue:
                    _instruments.Report(InstrumentChannel.AutopilotTargetHeadingTrue, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Steering.Autopilot.TargetHeadingMagnetic:
                    _instruments.Report(InstrumentChannel.AutopilotTargetHeadingMagnetic, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Steering.Autopilot.TargetWindAngleApparent:
                    _instruments.Report(InstrumentChannel.AutopilotTargetWindAngle, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Steering.RudderAngle:
                    Read(InstrumentChannel.RudderAngle, number, sourceTicks, source);
                    break;
                case OnaPlotter.Utilities.SkPaths.Steering.Autopilot.RudderAngle:
                    Read(InstrumentChannel.AutopilotRudderAngle, number, sourceTicks, source);
                    break;
                case "environment.tide.heightNow":
                    _tideHeightNow.Value = value;
                    break;
                case "environment.tide.heightHigh":
                    _tideHeightHigh.Value = value;
                    break;
                case "environment.tide.heightLow":
                    _tideHeightLow.Value = value;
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
                    int? pointIndex = double.IsFinite(value.Value) ? (int)Math.Round(value.Value) : null;
                    if (ActiveRoutePointIndex is not null && ActiveRoutePointIndex != pointIndex) ClearRouteTotals();
                    ActiveRoutePointIndex = pointIndex;
                    NoteArrivalBehind(_routeSteps.NoteIndex(ActiveRouteHref, ActiveRouteReverse, pointIndex, UtcNow()));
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
            if (kind == ReadingKind.Replay || (kind == ReadingKind.Provisional && wasLive)) return;
            Latitude = latitude;
            Longitude = longitude;
            if (!wasLive && kind == ReadingKind.Live) _anchorPluginDueSince = _time.GetTimestamp();
            _isFixOfThisConnection = true;
            _isFixOfPin = !_anchorPin.IsCarriedOver;
            _wasFixLive = kind == ReadingKind.Live;
            if (AnchorCurrentRadius is null && AnchorDistance is double distance) NoteAnchorDistance(distance);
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
            if (!AnchorActive || isReDrop) _anchorPluginDueSince = _time.GetTimestamp();
            if (_isFixOfThisConnection) _isFixOfPin = true;
            else if (!AnchorActive || isReDrop) _isFixOfPin = false;
            _anchorPin.Value = (latitude, longitude);
            if (isReDrop) ForgetAnchorDistances();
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
                if (status.ReceivedUtc > prior.ReceivedUtc && prior.ReceivedUtc != default)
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
        lock (_lock)
        {
            _anchorMaxRadius.Value = null;
        }
    }

    public void ClearAnchor()
    {
        lock (_lock)
        {
            _anchorPin.Value = null;
            _anchorMaxRadius.Value = null;
            ForgetAnchorDistances();
        }
    }

    private void NoteAnchorDistance(double meters)
    {
        if (AnchorPeakRadius is not double peak || meters > peak) AnchorPeakRadius = meters;
    }

    // How far the boat got from one anchor says nothing about the next.
    private void ForgetAnchorDistances()
    {
        AnchorPeakRadius = null;
        _instruments.Forget(InstrumentChannel.AnchorCurrentRadius);
    }

    // JSON round-trip + per-plugin recomputation can drift a few µ-deg
    // between deltas for the *same* waypoint. 1e-6 deg ≈ 11 cm - well under
    // any realistic arrival radius and well above round-trip jitter.
    private const double WaypointIdentityEpsilon = 1e-6;

    internal static bool IsSameWaypoint((double? Lat, double? Lon) a, (double? Lat, double? Lon) b) =>
        a.Lat is double aLat && a.Lon is double aLon && b.Lat is double bLat && b.Lon is double bLon
        && Math.Abs(aLat - bLat) < WaypointIdentityEpsilon
        && Math.Abs(aLon - bLon) < WaypointIdentityEpsilon;

    /// <summary>What the server calculated to one waypoint is wrong for
    /// another; the values for that one follow with its next
    /// calculation.</summary>
    private void ClearCalculatedToNextPoint()
    {
        CourseNextPointDistance = null;
        CourseNextPointBearing = null;
        CourseNextPointTimeToGo = null;
        CourseNextPointVmg = null;
        CrossTrackError = null;
    }

    /// <summary>Looks at one arrival flag before it is stored: the first of
    /// the two that becomes true is an arrival.</summary>
    private void NoteArrivalFlag(bool isCircle, bool? before, bool value, bool? other)
    {
        if (!value)
        {
            if (other != true) _arrivalLacksWaypoint = false;
            return;
        }
        if (before == true) return;
        // The perpendicular can stay passed while the boat comes back into
        // the circle. At another waypoint it may be of the leg before; there
        // the distance decides.
        if (other == true && !(isCircle && IsLastArrivalNextPoint())) return;
        if (!IsLastArrivalAgain(isCircle, wasUnknown: before is null)) NoteArrival(isCircle);
    }

    private bool IsLastArrivalNextPoint() => LastArrival is { } last && IsNextPoint(last);

    /// <summary>Whether a flag at the next point tells of
    /// <see cref="LastArrival"/> once more. The circle counts anew once the
    /// boat had left. The perpendicular stays passed however far the boat
    /// goes on, so one from before a connect comes again.</summary>
    private bool IsLastArrivalAgain(bool insideCircle, bool wasUnknown) =>
        IsLastArrivalNextPoint()
        && (insideCircle
            ? !_leftLastArrival && !WasLastArrivalFarOutsideCircle()
            : !_leftLastArrival || (wasUnknown && _perpendicularMayRepeat));

    /// <summary>The perpendicular was passed far outside the
    /// circle.</summary>
    private bool WasLastArrivalFarOutsideCircle() =>
        CourseArrivalCircleMeters is { } circle && HasLeft(_lastArrivalReach, circle);

    /// <summary>Whether a boat <paramref name="distance"/> metres from a
    /// waypoint has clearly left it, having reached it within
    /// <paramref name="reach"/> metres. The margin is for GPS scatter and a
    /// boat that swings or drifts at the edge of the circle.</summary>
    internal static bool HasLeft(double distance, double reach) =>
        distance > Math.Max(reach * 1.5, reach + 50);

    private void NoteLeavingLastArrival()
    {
        // The distance can be of the leg before, or come before the circle.
        if (IsInsideNextCircle || (CourseArrivalCircleMeters is null && _lastArrivalReach == 0)) return;
        if (CourseNextPointDistance is { } distance && IsLastArrivalNextPoint()
            && HasLeft(distance, Math.Max(CourseArrivalCircleMeters ?? 0, _lastArrivalReach)))
            _leftLastArrival = true;
    }

    /// <summary>A flag that is true when the course moves on may be of the
    /// leg before. The distance to the new waypoint tells whether the boat
    /// is there as well.</summary>
    private void NoteArrivalInsideNextCircle()
    {
        if ((PerpendicularPassed == true || ArrivalCircleEntered == true)
            && CourseNextPointDistance <= CourseArrivalCircleMeters
            && CourseArrivalCircleMeters > 0
            && !IsLastArrivalAgain(insideCircle: true, wasUnknown: false))
            NoteArrival(insideCircle: true);
    }

    /// <summary>The server has the boat inside the arrival circle, and that
    /// can be the circle of the next waypoint.
    /// <see cref="ArrivalCircleEntered"/> names no waypoint: a late one is of
    /// the waypoint before.</summary>
    internal bool IsInsideNextCircle => ArrivalCircleEntered == true && !IsFarOutsideCircle();

    /// <summary>By the boat's own position. False as well while one of the
    /// positions or the circle is not known.</summary>
    private bool IsFarOutsideCircle() =>
        CourseArrivalCircleMeters is { } circle
        && Latitude is { } lat && Longitude is { } lon
        && CourseNextPointLatitude is { } nextLat && CourseNextPointLongitude is { } nextLon
        && HasLeft(OnaPlotter.Utilities.GeoMath.HaversineMeters(lat, lon, nextLat, nextLon), circle);

    /// <summary>The waypoint of an arrival reported before it. After a
    /// connect the flags can come first; the waypoint then tells the replay
    /// of a known arrival from a new one.</summary>
    private void NoteArrivalOnceKnown()
    {
        bool insideCircle = ArrivalCircleEntered == true;
        if (IsLastArrivalAgain(insideCircle, wasUnknown: true)) _arrivalLacksWaypoint = false;
        else NoteArrival(insideCircle);
    }

    private bool IsNextPoint(CourseArrival arrival) =>
        IsSameWaypoint((arrival.Latitude, arrival.Longitude), (CourseNextPointLatitude, CourseNextPointLongitude));

    private void NoteArrival(bool insideCircle)
    {
        _arrivalLacksWaypoint = CourseNextPointLatitude is null || CourseNextPointLongitude is null;
        if (CourseNextPointLatitude is not { } lat || CourseNextPointLongitude is not { } lon) return;
        if (insideCircle && IsFarOutsideCircle()) return;
        LastArrival = new(lat, lon, UtcNow(), _routeSteps.IndexOfPoint(UtcNow()));
        _lastArrivalReach = insideCircle
            ? CourseArrivalCircleMeters ?? CourseNextPointDistance ?? 0
            : Math.Max(CourseArrivalCircleMeters ?? 0, CourseNextPointDistance ?? 0);
        _leftLastArrival = false;
        _toldAtNextPoint = true;
        _perpendicularMayRepeat = false;
    }

    /// <summary>The boat's place for <see cref="_routeSteps"/>.</summary>
    private RouteStepWatch.Sighting OwnPlace() => _instruments.IsLive(InstrumentChannel.Position)
        ? new(Latitude, Longitude, CourseArrivalCircleMeters)
        : new(null, null, CourseArrivalCircleMeters);

    private void NoteDistanceForRouteStep()
    {
        if (ServerAutoAdvance is { AdvancesRoutes: true })
            NoteArrivalBehind(_routeSteps.NoteDistance(
                OwnPlace() with { Distance = CourseNextPointDistance, CrossTrack = CrossTrackError }, UtcNow()));
    }

    /// <summary>The server moved the route on from a waypoint the boat had
    /// reached. On a server that does not do so it was the helm or a plotter,
    /// after a flag that told the arrival.</summary>
    private void NoteArrivalBehind(RouteStepWatch.Reached? behind)
    {
        if (behind is not { } reached || ServerAutoAdvance is not { AdvancesRoutes: true }) return;
        LastArrival = new(reached.Latitude, reached.Longitude, UtcNow(), reached.Index);
        _lastArrivalReach = CourseArrivalCircleMeters ?? 0;
        // The course is at another waypoint already.
        _leftLastArrival = true;
        _toldAtNextPoint = false;
        _perpendicularMayRepeat = false;
    }

    /// <summary>Forgets the route's totals: they are of the route, direction
    /// or leg before.</summary>
    private void ClearRouteTotals()
    {
        ActiveRouteDistanceRemaining = null;
        ActiveRouteTimeToGo = null;
    }

    /// <summary>Changes each time the next point is told, also the same one: the
    /// server tells it after the route it belongs to.</summary>
    public int NextPointRevision { get; private set; }

    public void ApplyCourseNextPointPosition(double latitude, double longitude)
    {
        lock (_lock)
        {
            bool isArrivalKnown = _toldAtNextPoint;
            if (HasActiveCourse
                && !IsSameWaypoint((CourseNextPointLatitude, CourseNextPointLongitude), (latitude, longitude)))
                ClearCalculatedToNextPoint();
            CourseNextPointLatitude = latitude;
            CourseNextPointLongitude = longitude;
            if (LastArrival is { } last && !IsNextPoint(last)
                || UtcNow() - _courseClearedUtc >= CourseEnded)
            {
                _leftLastArrival = true;
                _toldAtNextPoint = false;
                _perpendicularMayRepeat = false;
            }
            _courseClearedUtc = null;
            NextPointRevision++;
            NoteArrivalBehind(_routeSteps.NotePoint(latitude, longitude, isArrivalKnown, OwnPlace(), UtcNow()));
            if (_arrivalLacksWaypoint) NoteArrivalOnceKnown();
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
            ClearCalculatedToNextPoint();
            CoursePreviousPointLatitude = null;
            CoursePreviousPointLongitude = null;
            ClearRouteTotals();
            ActiveRoutePointIndex = null;
            ActiveRoutePointTotal = null;
            ActiveRouteReverse = null;
            _routeSteps.Forget();
            _perpendicularMayRepeat = (PerpendicularPassed ?? _perpendicularMayRepeat) || !_leftLastArrival;
            PerpendicularPassed = null;
            ArrivalCircleEntered = null;
            _arrivalLacksWaypoint = false;
            _courseClearedUtc ??= UtcNow();
            CourseArrivalCircleMeters = null;
            _courseRevision++;
        }
    }

    /// <summary>Whether, and when, the server moves the route on by itself.
    /// Null while this server has not told. Kept over a reconnect and when the
    /// course is cleared.</summary>
    public ServerAutoAdvance? ServerAutoAdvance => _serverAutoAdvance.Value;

    /// <summary>Changes when the stream tells <see cref="ServerAutoAdvance"/>,
    /// the server agrees to a change or a connection ends. An answer to a question asked before that is
    /// older than what is held.</summary>
    public int ServerAutoAdvanceRevision => Volatile.Read(ref _serverAutoAdvanceRevision);
    private int _serverAutoAdvanceRevision;

    /// <summary>Takes <see cref="ServerAutoAdvance"/> as this plotter just set
    /// it on the server, unless the stream told another value meanwhile. A
    /// question asked before is older from here on.</summary>
    /// <param name="accepted">What the server agreed to.</param>
    /// <param name="revisionBefore"><see cref="ServerAutoAdvanceRevision"/>
    /// when it was sent.</param>
    public void AcceptServerAutoAdvance(ServerAutoAdvance accepted, int revisionBefore)
    {
        lock (_lock)
        {
            if (_serverAutoAdvanceRevision != revisionBefore) return;
            _serverAutoAdvance.Value = accepted;
            _serverAutoAdvanceRevision++;
        }
    }

    /// <summary>Takes <see cref="ServerAutoAdvance"/> from a REST answer unless
    /// something newer is known.</summary>
    /// <param name="answer">Null when the server answered without it. What an earlier
    /// connection told is then forgotten, as this may be another version of the
    /// server; what this one told stays.</param>
    /// <param name="revisionBefore"><see cref="ServerAutoAdvanceRevision"/>
    /// when the server was asked.</param>
    /// <returns>Whether it changed.</returns>
    public bool SeedServerAutoAdvance(ServerAutoAdvance? answer, int revisionBefore)
    {
        lock (_lock)
        {
            if (_serverAutoAdvanceRevision != revisionBefore) return false;
            var before = ServerAutoAdvance;
            // An equal one is taken too: it is this connection's now.
            if (answer is null) _serverAutoAdvance.ForgetCarriedOver();
            else _serverAutoAdvance.Value = answer;
            return ServerAutoAdvance != before;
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
            _routeSteps.Forget();
            ClearRouteTotals();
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
                    NoteArrivalFlag(isCircle: false, PerpendicularPassed, value, other: ArrivalCircleEntered);
                    PerpendicularPassed = value;
                    break;
                case "notifications.navigation.course.arrivalCircleEntered":
                case "navigation.course.arrivalCircleEntered":
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.CalcValues.ArrivalCircleEntered:
                    NoteArrivalFlag(isCircle: true, ArrivalCircleEntered, value, other: PerpendicularPassed);
                    ArrivalCircleEntered = value;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.ActiveRouteReverse:
                    if (ActiveRouteReverse is not null && ActiveRouteReverse != value)
                    {
                        ClearRouteTotals();
                        _routeSteps.ForgetStep();
                    }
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
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.ActiveRouteHref:
                    if (ActiveRouteHref is not null && ActiveRouteHref != value)
                    {
                        // All of the route before. The next one's follow, and
                        // it may have none.
                        ClearRouteTotals();
                        _routeSteps.ForgetStep();
                        ActiveRouteName = null;
                        ActiveRoutePointIndex = null;
                        ActiveRoutePointTotal = null;
                        ActiveRouteReverse = null;
                    }
                    ActiveRouteHref = value;
                    _courseRevision++;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.ActiveRouteName:
                    ActiveRouteName = value;
                    _courseRevision++;
                    break;
                case OnaPlotter.Utilities.SkPaths.Navigation.Course.AutoAdvance:
                    if (string.IsNullOrEmpty(value)) return false;
                    _serverAutoAdvance.Value = ServerAutoAdvance.Parse(value);
                    _serverAutoAdvanceRevision++;
                    break;
                case OnaPlotter.Utilities.SkPaths.Steering.Autopilot.State:
                    // An empty state names none, like a null.
                    if (string.IsNullOrEmpty(value)) return _instruments.Withdraw(InstrumentChannel.AutopilotState, source);
                    // The freshness state works on numbers, and only
                    // compares them: the hash stands for the text.
                    if (_instruments.Report(InstrumentChannel.AutopilotState,
                        string.GetHashCode(value, StringComparison.Ordinal), sourceTicks, source))
                        _autopilotState = value;
                    break;
                case "environment.tide.timeHigh":
                    _tideTimeHigh.Value = ParseUtc(value);
                    break;
                case "environment.tide.timeLow":
                    _tideTimeLow.Value = ParseUtc(value);
                    break;
                case "environment.tide.stationName":
                    _tideStationName.Value = value;
                    break;
                case "environment.sun":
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
