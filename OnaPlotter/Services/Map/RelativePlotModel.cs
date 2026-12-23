using System.Globalization;
using Microsoft.Extensions.Logging;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>Plot orientation, from the page's <c>"north"</c> /
/// <c>"course"</c> / <c>"head"</c> map orientation.</summary>
public enum RelativePlotOrientation
{
    North,
    Course,
    Head,
}

/// <summary>One range scale: the plot radius and the spacing of its
/// rings, in nautical miles.</summary>
public readonly record struct RelativePlotRange(double RangeNm, double RingNm)
{
    public int RingCount => (int)Math.Round(RangeNm / RingNm);
}

/// <summary>
/// Own boat for the relative plot: the last fix (stale or not) and the
/// chart's own rotation and bearing reference, so the plot turns and reads
/// as the chart does. Its geometry is true bearings, whatever the helm's
/// magnetic display preference.
/// </summary>
/// <param name="Rotation">The page's last frame's
/// <see cref="FramePayload.Rotation"/>: head-up's true heading, course-up's
/// true COG (the helm's own-vector source, null while the fix is stale),
/// and the stale flags that word the north-up fallback.</param>
/// <param name="Shown">The reference bearings print in
/// (<see cref="NavigationData.ShownReference"/>, as the chart's).</param>
public readonly record struct RelativePlotOwnShip(
    double Latitude, double Longitude,
    FrameRotation Rotation,
    ShownReference Shown)
{
    /// <summary>The fix is not live: positions are relative to the last
    /// one (<see cref="FrameRotation.PositionStale"/>).</summary>
    public bool PositionStale => Rotation.PositionStale;

    /// <summary>
    /// The plot's own boat from the store's last fix and the frame's
    /// <paramref name="rotation"/>; null without a finite position.
    /// <para>The angles are the frame's, never worked out again here, so
    /// the plot can't turn by another rule than the chart.</para>
    /// </summary>
    public static RelativePlotOwnShip? From(NavigationData data, FrameRotation rotation)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Latitude is not double lat || data.Longitude is not double lon
            || !double.IsFinite(lat) || !double.IsFinite(lon)) return null;
        return new RelativePlotOwnShip(lat, lon, rotation, data.ShownReference);
    }
}

/// <summary>An AIS target placed on the plot. <see cref="X"/> /
/// <see cref="Y"/> are metres from own boat in screen axes (x right, y
/// up); a <see cref="Pinned"/> target lies beyond the range and sits on
/// the rim at its bearing. <see cref="Opacity"/> is the chart marker's
/// staleness fade.</summary>
public readonly record struct RelativePlotTarget(
    string Context,
    double X, double Y,
    double DistanceM,
    double? RotationRad,
    AisTone Tone,
    Cpa.Threat Band,
    double Opacity,
    bool Pinned);

/// <summary>An AIS distress beacon (SART, AIS-MOB, EPIRB): as important as
/// a MOB, never capped or dropped. <see cref="Category"/> is
/// <c>AisSart</c>'s "SART" / "MOB" / "EPIRB". Only a <see cref="Placed"/>
/// beacon (an own fix to place it against) has meaningful relative
/// fields.</summary>
public readonly record struct RelativePlotBeacon(
    string Context, string Category,
    double X, double Y,
    double DistanceM,
    double BearingDeg,
    bool Placed,
    bool Pinned);

/// <summary>An active man-overboard. Only a <see cref="Placed"/> MOB (a
/// position and an own fix) has meaningful relative fields;
/// <see cref="Elapsed"/> is null when the raise time is unknown.</summary>
public readonly record struct RelativePlotMob(
    double? Latitude, double? Longitude,
    double X, double Y,
    double DistanceM,
    double BearingDeg,
    TimeSpan? Elapsed,
    bool Placed,
    bool Pinned);

/// <summary>The leg to the next waypoint: its end in screen metres, the
/// distance and the arrival radius. <see cref="Clipped"/> when the
/// waypoint lies beyond the plot and the line ends on the rim.</summary>
public readonly record struct RelativePlotLeg(double X, double Y, double DistanceM, double ArrivalRadiusM, bool Clipped);

/// <summary>The anchor watch circle in screen metres.</summary>
public readonly record struct RelativePlotAnchor(double X, double Y, double RadiusM, bool Incomplete, bool Raising);

/// <summary>
/// The picture the relative-plot fallback draws while the chart engine
/// has no GPU context: own boat at the centre with its orientation, the
/// AIS targets with the colour role, CPA band and staleness fade the chart
/// shows, distress beacons, range rings, the leg to the next waypoint,
/// the anchor circle and every active MOB with bearing, distance and time
/// since the raise.
/// <para><b>Nothing is judged here.</b> Targets come in as the AIS
/// controller built them (<see cref="AisLayerController.LatestTargets"/>),
/// the anchor as the anchor controller wants it drawn
/// (<see cref="ServerAnchorController.RingFor"/>), the leg as the page's
/// frame carries it. CPA bands come only from <c>CpaThreatEvaluator</c>
/// through the chip; this model never classifies.</para>
/// <para><b>Priority.</b> Distress beacons and MOBs are never capped or
/// dropped; beyond the largest range they are pinned to the rim. Targets
/// are ordered alarm, then warning, then the rest, nearest first within a
/// band, and capped at <see cref="MaxTargets"/>, so a cap drops the least
/// important; the renderer paints them in reverse, so the most dangerous
/// ends on top, then the own boat, the beacons and the MOBs last. The range
/// grows to show every MOB, beacon, alarm and warning target and the
/// anchor circle; a CPA-band target beyond the largest range is pinned,
/// other targets beyond the range are left off.</para>
/// <para><b>Use.</b> One instance per page, reused every update:
/// <see cref="Begin"/>, then any of <see cref="AddTarget"/> /
/// <see cref="AddTargets"/>, <see cref="AddMob"/>, <see cref="SetLeg"/>,
/// <see cref="SetAnchor"/>, then <see cref="End"/>. Buffers grow to the
/// largest picture seen and are reused, so a steady update allocates
/// nothing (the cap warning, logged once per episode, aside).
/// Single-threaded, like the rest of the page.</para>
/// </summary>
public sealed class RelativePlotModel
{
    /// <summary>Most targets drawn. Beyond it the least important go.</summary>
    public const int MaxTargets = 256;

    /// <summary>Range with nothing to keep in view and no anchor watch.</summary>
    public const double DefaultMinRangeNm = 1.5;

    /// <summary>A must-show item ends this far inside the rim
    /// (required distance × margin ≤ range).</summary>
    public const double RangeMargin = 1.15;

    /// <summary>The range shrinks a step only once everything fits within
    /// this fraction of the smaller range, so a target hovering at a
    /// boundary doesn't flip the scale every update.</summary>
    public const double ShrinkFraction = 0.8;

    /// <summary>An anchor watch counts (drawn, and sizing the scale) only
    /// while own boat is within this many swing radii of the anchor ...</summary>
    public const double AnchorReachRadii = 10;

    /// <summary>... or within this distance, whichever is larger: a boat
    /// that sailed off with the watch still set has no swing circle to
    /// watch, and must not have its plot zoomed out to the anchor.</summary>
    public const double AnchorReachMinNm = 0.5;

    /// <summary>AIS older than this is named in the text: the targets are
    /// where the last build left them.</summary>
    public static readonly TimeSpan AisStaleAfter = TimeSpan.FromSeconds(15);

    /// <summary>Range scales and ring spacings of IEC 62388 (marine radar),
    /// plus 48 nm: what a helm reads off a radar display.</summary>
    public static ReadOnlySpan<RelativePlotRange> Ladder => LadderSteps;

    private static readonly RelativePlotRange[] LadderSteps =
    [
        new(0.125, 0.025), new(0.25, 0.05), new(0.5, 0.1), new(0.75, 0.25), new(1.5, 0.25),
        new(3, 0.5), new(6, 1), new(12, 2), new(24, 4), new(48, 8),
    ];

    private readonly ILogger<RelativePlotModel> _logger;
    private RelativePlotTarget[] _targets = new RelativePlotTarget[32];
    private int _targetCount;
    private RelativePlotBeacon[] _beacons = new RelativePlotBeacon[4];
    private int _beaconCount;
    private RelativePlotMob[] _mobs = new RelativePlotMob[4];
    private int _mobCount;
    private double[] _packed = new double[RelativePlotLayout.HeaderLength];
    private int _packedLength;
    private int _rangeIndex = -1;
    private bool _building;
    private bool _capWarned;

    // Own boat for the update in progress.
    private double _ownLat, _ownLon;
    private DateTime _nowUtc;

    // Leg and anchor in true geometry until End knows the range.
    private bool _hasLeg;
    private double _legBearingRad, _legDistanceM, _legArrivalM;
    private bool _hasAnchor;
    private double _anchorBearingRad, _anchorDistanceM, _anchorRadiusM;
    private bool _anchorIncomplete, _anchorRaising;

    private static readonly Comparison<RelativePlotTarget> ByPriority = ComparePriority;

    public RelativePlotModel(ILogger<RelativePlotModel> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Bumped by every <see cref="End"/>, so a renderer pushes
    /// only a picture it hasn't pushed.</summary>
    public int Version { get; private set; }

    /// <summary>False before the first fix: nothing can be placed.</summary>
    public bool HasOwnPosition { get; private set; }

    /// <summary>The own fix is stale; positions are relative to the last
    /// one.</summary>
    public bool PositionStale { get; private set; }

    /// <summary>The reference the text prints bearings in.</summary>
    public ShownReference Shown { get; private set; }

    /// <summary>Why a course-up / head-up plot shows north up
    /// (<see cref="ChartRotation.FallbackFor"/>, the chart's chip):
    /// <see cref="ChartRotationFallback.None"/> while it turns as
    /// asked.</summary>
    public ChartRotationFallback RotationFallback { get; private set; }

    public RelativePlotOrientation Orientation { get; private set; }

    /// <summary>The true bearing pointing up the plot, radians.</summary>
    public double UpRad { get; private set; }

    /// <summary>Own-boat icon rotation on screen, radians clockwise from
    /// up (true heading, else true COG, as the chart icon); null with
    /// neither.</summary>
    public double? OwnRotationRad { get; private set; }

    public RelativePlotRange Range { get; private set; } = Ladder[^1];

    /// <summary>Age of the AIS build the targets came from; null when no
    /// build was added (none yet, or no AIS layer).</summary>
    public TimeSpan? AisAge { get; private set; }

    /// <summary>True when <see cref="AisAge"/> passed
    /// <see cref="AisStaleAfter"/>.</summary>
    public bool AisStale => AisAge > AisStaleAfter;

    public ReadOnlySpan<RelativePlotTarget> Targets => _targets.AsSpan(0, _targetCount);

    public ReadOnlySpan<RelativePlotBeacon> Beacons => _beacons.AsSpan(0, _beaconCount);

    public ReadOnlySpan<RelativePlotMob> Mobs => _mobs.AsSpan(0, _mobCount);

    public RelativePlotLeg? Leg { get; private set; }

    public RelativePlotAnchor? Anchor { get; private set; }

    /// <summary>The picture in <see cref="RelativePlotLayout"/> form, valid
    /// until the next <see cref="Begin"/>.</summary>
    public ReadOnlySpan<double> Packed => _packed.AsSpan(0, _packedLength);

    /// <summary>Starts an update. <paramref name="own"/> is from
    /// <see cref="RelativePlotOwnShip.From"/>, null without a fix;
    /// <paramref name="orientation"/> the map orientation as the page set
    /// it (null or unknown text reads as north up).</summary>
    public void Begin(RelativePlotOwnShip? own, string? orientation, DateTime nowUtc)
    {
        _building = true;
        _targetCount = 0;
        _beaconCount = 0;
        _mobCount = 0;
        _hasLeg = false;
        _hasAnchor = false;
        AisAge = null;
        _nowUtc = nowUtc;
        Orientation = ParseOrientation(orientation);
        HasOwnPosition = own is { } p && double.IsFinite(p.Latitude) && double.IsFinite(p.Longitude);
        PositionStale = own is { PositionStale: true };
        Shown = own?.Shown ?? default;
        if (own is { } o && HasOwnPosition)
        {
            _ownLat = o.Latitude;
            _ownLon = o.Longitude;
        }
        // Without the angle its mode needs the chart shows north up, with
        // a chip saying why (ChartRotation); so does the plot. Always true
        // angles: the geometry is true bearings.
        var given = own?.Rotation ?? default;
        var rotation = given with
        {
            HeadUpRad = given.HeadUpRad is double h && double.IsFinite(h) ? h : null,
            CourseUpRad = given.CourseUpRad is double c && double.IsFinite(c) ? c : null,
        };
        double? upFrom = Orientation switch
        {
            RelativePlotOrientation.North => 0.0,
            RelativePlotOrientation.Course => rotation.CourseUpRad,
            RelativePlotOrientation.Head => rotation.HeadUpRad,
            _ => throw new InvalidOperationException(Orientation.ToString()),
        };
        UpRad = upFrom ?? 0;
        // Without a position nothing is placed, and the panel says that.
        RotationFallback = !HasOwnPosition ? ChartRotationFallback.None : Orientation switch
        {
            RelativePlotOrientation.Course => ChartRotation.FallbackFor("course", rotation),
            RelativePlotOrientation.Head => ChartRotation.FallbackFor("head", rotation),
            _ => ChartRotationFallback.None,
        };
        double? iconRad = rotation.HeadUpRad ?? rotation.CourseUpRad;
        OwnRotationRad = iconRad is double r && double.IsFinite(r) ? r - UpRad : null;
    }

    /// <summary>Adds one target as the AIS controller built it. A distress
    /// beacon (<see cref="AisVesselStatic.SartCategory"/>) goes to
    /// <see cref="Beacons"/>.</summary>
    public void AddTarget(AisVesselPayload payload, AisVesselStatic identity)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(identity);
        EnsureBuilding();
        bool known = double.IsFinite(payload.Lat) && double.IsFinite(payload.Lon);
        if (identity.SartCategory is { } category)
        {
            // Listed before the first own fix too, like a MOB: unplaced.
            bool placed = known && HasOwnPosition;
            var (bx, by, bDistance, bBearing) = placed ? Place(payload.Lat, payload.Lon) : default;
            if (_beaconCount == _beacons.Length) Array.Resize(ref _beacons, _beacons.Length * 2);
            _beacons[_beaconCount++] = new RelativePlotBeacon(
                payload.Context, category, bx, by, bDistance, bBearing, placed, Pinned: false);
            return;
        }
        if (!HasOwnPosition || !known) return;
        var (x, y, distance, _) = Place(payload.Lat, payload.Lon);
        double? rotation = payload.RotationRad is double rot && double.IsFinite(rot) ? rot - UpRad : null;
        if (_targetCount == _targets.Length) Array.Resize(ref _targets, _targets.Length * 2);
        _targets[_targetCount++] = new RelativePlotTarget(
            payload.Context, x, y, distance, rotation, payload.MarkerTone,
            AisLayerController.ThreatFromWireString(payload.CpaThreat),
            ParseOpacity(payload.Opacity), Pinned: false);
    }

    /// <summary>Adds every target of the AIS controller's latest build and
    /// notes its age.</summary>
    public void AddTargets(AisLayerController.LatestTargetsView targets)
    {
        EnsureBuilding();
        if (targets.BuiltAtUtc is DateTime builtAt) AisAge = Max(_nowUtc - builtAt, TimeSpan.Zero);
        foreach (var t in targets) AddTarget(t.Payload, t.Static);
    }

    /// <summary>Adds an active MOB. Never dropped; without a position (or
    /// without an own fix) it is listed, not drawn.</summary>
    public void AddMob(double? latitude, double? longitude, DateTime? sinceUtc)
    {
        EnsureBuilding();
        bool known = latitude is double la && longitude is double lo && double.IsFinite(la) && double.IsFinite(lo);
        // A raise time from a clock ahead of this one reads as "just now".
        TimeSpan? elapsed = sinceUtc is DateTime since
            ? Max(_nowUtc - (since.Kind == DateTimeKind.Local ? since.ToUniversalTime() : since), TimeSpan.Zero)
            : null;
        double x = 0, y = 0, distance = 0, bearingDeg = 0;
        bool placed = known && HasOwnPosition;
        if (placed) (x, y, distance, bearingDeg) = Place(latitude!.Value, longitude!.Value);
        if (_mobCount == _mobs.Length) Array.Resize(ref _mobs, _mobs.Length * 2);
        _mobs[_mobCount++] = new RelativePlotMob(
            known ? latitude : null, known ? longitude : null, x, y, distance, bearingDeg, elapsed, placed, Pinned: false);
    }

    /// <summary>Sets the leg to the next waypoint from the page's frame
    /// (null: no active course).</summary>
    public void SetLeg(FrameCourseLine? course)
    {
        EnsureBuilding();
        _hasLeg = false;
        if (course is not { } c || !HasOwnPosition) return;
        if (!double.IsFinite(c.WpLat) || !double.IsFinite(c.WpLon)) return;
        _legDistanceM = GeoMath.HaversineMeters(_ownLat, _ownLon, c.WpLat, c.WpLon);
        _legBearingRad = GeoMath.BearingDeg(_ownLat, _ownLon, c.WpLat, c.WpLon) * Math.PI / 180.0;
        _legArrivalM = double.IsFinite(c.ArrivalRadiusMeters) && c.ArrivalRadiusMeters > 0 ? c.ArrivalRadiusMeters : 0;
        _hasLeg = true;
    }

    /// <summary>Sets the anchor watch circle (null: no anchor).</summary>
    public void SetAnchor(AnchorRing? ring)
    {
        EnsureBuilding();
        _hasAnchor = false;
        if (ring is not { } a || !HasOwnPosition) return;
        if (!double.IsFinite(a.Latitude) || !double.IsFinite(a.Longitude) || !double.IsFinite(a.RadiusMeters)) return;
        _anchorDistanceM = GeoMath.HaversineMeters(_ownLat, _ownLon, a.Latitude, a.Longitude);
        _anchorBearingRad = GeoMath.BearingDeg(_ownLat, _ownLon, a.Latitude, a.Longitude) * Math.PI / 180.0;
        _anchorRadiusM = Math.Max(a.RadiusMeters, 0);
        _anchorIncomplete = a.Incomplete;
        _anchorRaising = a.Raising;
        _hasAnchor = true;
    }

    /// <summary>Finishes the update: picks the range, pins or drops what
    /// lies beyond it, orders and caps the targets and packs the
    /// record.</summary>
    public void End()
    {
        EnsureBuilding();
        _building = false;
        bool anchorShown = AnchorShown();
        Range = PickRange(anchorShown);
        double rangeM = Range.RangeNm * Format.MetersPerNm;

        // Pin the CPA-band targets beyond the range, drop the others.
        int kept = 0;
        for (int i = 0; i < _targetCount; i++)
        {
            var t = _targets[i];
            if (t.DistanceM > rangeM)
            {
                if (t.Band == Cpa.Threat.None) continue;
                double k = rangeM / t.DistanceM;
                t = t with { X = t.X * k, Y = t.Y * k, Pinned = true };
            }
            _targets[kept++] = t;
        }
        _targetCount = kept;
        _targets.AsSpan(0, _targetCount).Sort(ByPriority);
        if (_targetCount > MaxTargets) Cap();
        else _capWarned = false;

        for (int i = 0; i < _beaconCount; i++)
        {
            ref var b = ref _beacons[i];
            if (b.Placed && b.DistanceM > rangeM)
            {
                double k = rangeM / b.DistanceM;
                b = b with { X = b.X * k, Y = b.Y * k, Pinned = true };
            }
        }
        for (int i = 0; i < _mobCount; i++)
        {
            ref var m = ref _mobs[i];
            if (m.Placed && m.DistanceM > rangeM)
            {
                double k = rangeM / m.DistanceM;
                m = m with { X = m.X * k, Y = m.Y * k, Pinned = true };
            }
        }

        Leg = null;
        if (_hasLeg)
        {
            bool clipped = _legDistanceM > rangeM;
            double d = clipped ? rangeM : _legDistanceM;
            var (x, y) = Screen(_legBearingRad, d);
            Leg = new RelativePlotLeg(x, y, _legDistanceM, _legArrivalM, clipped);
        }
        Anchor = null;
        if (anchorShown)
        {
            var (x, y) = Screen(_anchorBearingRad, _anchorDistanceM);
            Anchor = new RelativePlotAnchor(x, y, _anchorRadiusM, _anchorIncomplete, _anchorRaising);
        }

        Pack(rangeM);
        Version++;
    }

    /// <summary>The one rule for whether the anchor watch is part of the
    /// picture: it both sizes the range and is drawn.</summary>
    private bool AnchorShown() =>
        _hasAnchor
        && _anchorDistanceM <= Math.Max(AnchorReachRadii * _anchorRadiusM, AnchorReachMinNm * Format.MetersPerNm);

    /// <summary>Drops the targets past <see cref="MaxTargets"/> (the least
    /// important, the list being in priority order) and logs once per
    /// episode when that drops a CPA-band target.</summary>
    private void Cap()
    {
        int droppedInBand = 0;
        for (int i = MaxTargets; i < _targetCount; i++)
            if (_targets[i].Band != Cpa.Threat.None) droppedInBand++;
        _targetCount = MaxTargets;
        if (droppedInBand == 0)
        {
            _capWarned = false;
            return;
        }
        if (_capWarned) return;
        _capWarned = true;
        _logger.LogWarning(
            "Relative plot: {Dropped} targets in a CPA band left off; the plot shows at most {Max} targets",
            droppedInBand, MaxTargets);
    }

    private RelativePlotRange PickRange(bool anchorShown)
    {
        double requiredM = 0;
        foreach (ref readonly var t in Targets)
            if (t.Band != Cpa.Threat.None && t.DistanceM > requiredM) requiredM = t.DistanceM;
        foreach (ref readonly var b in Beacons)
            if (b.Placed && b.DistanceM > requiredM) requiredM = b.DistanceM;
        foreach (ref readonly var m in Mobs)
            if (m.Placed && m.DistanceM > requiredM) requiredM = m.DistanceM;
        if (anchorShown) requiredM = Math.Max(requiredM, _anchorDistanceM + _anchorRadiusM);

        // At anchor the swing circle sets the scale; under way a default
        // keeps the targets around the boat in view.
        double minM = anchorShown ? 0 : DefaultMinRangeNm * Format.MetersPerNm;
        double requiredNeedM = requiredM * RangeMargin;
        double needM = Math.Max(minM, requiredNeedM);
        var ladder = Ladder;
        int index = ladder.Length - 1;
        for (int i = 0; i < ladder.Length; i++)
        {
            if (ladder[i].RangeNm * Format.MetersPerNm >= needM) { index = i; break; }
        }
        // Hold one step while what must be shown sits near the smaller
        // range's rim. The floor never holds: it is a ladder value itself.
        if (_rangeIndex >= 0 && index < _rangeIndex
            && requiredNeedM > ShrinkFraction * ladder[index].RangeNm * Format.MetersPerNm)
        {
            index = Math.Min(index + 1, _rangeIndex);
        }
        _rangeIndex = index;
        return ladder[index];
    }

    /// <summary>Alarm, then warning, then the rest; nearest first; the
    /// context breaks ties so the order is stable.</summary>
    private static int ComparePriority(RelativePlotTarget a, RelativePlotTarget b)
    {
        // As ints: Enum.CompareTo takes an object and would box.
        int byBand = ((int)b.Band).CompareTo((int)a.Band);
        if (byBand != 0) return byBand;
        int byDistance = a.DistanceM.CompareTo(b.DistanceM);
        return byDistance != 0 ? byDistance : string.CompareOrdinal(a.Context, b.Context);
    }

    private void Pack(double rangeM)
    {
        int mobs = PlacedMobCount();
        int beacons = PlacedBeaconCount();
        int length = RelativePlotLayout.HeaderLength
            + _targetCount * RelativePlotLayout.TargetStride
            + beacons * RelativePlotLayout.BeaconStride
            + mobs * RelativePlotLayout.MobStride;
        if (_packed.Length < length) Array.Resize(ref _packed, Math.Max(length, _packed.Length * 2));
        var p = _packed;
        p[RelativePlotLayout.Flags] =
            (HasOwnPosition ? RelativePlotLayout.FlagOwnPosition : 0)
            | (PositionStale ? RelativePlotLayout.FlagFixLost : 0)
            | (OwnRotationRad is not null ? RelativePlotLayout.FlagOwnRotation : 0);
        p[RelativePlotLayout.RangeM] = rangeM;
        p[RelativePlotLayout.RingStepM] = Range.RingNm * Format.MetersPerNm;
        p[RelativePlotLayout.RingCount] = Range.RingCount;
        p[RelativePlotLayout.UpRad] = UpRad;
        p[RelativePlotLayout.OwnRotRad] = OwnRotationRad ?? 0;
        p[RelativePlotLayout.LegFlags] = Leg is { } leg
            ? RelativePlotLayout.LegPresent | (leg.Clipped ? RelativePlotLayout.LegClipped : 0)
            : 0;
        p[RelativePlotLayout.LegX] = Leg?.X ?? 0;
        p[RelativePlotLayout.LegY] = Leg?.Y ?? 0;
        p[RelativePlotLayout.LegArrivalM] = Leg?.ArrivalRadiusM ?? 0;
        p[RelativePlotLayout.AnchorFlags] = Anchor is { } anchor
            ? RelativePlotLayout.AnchorPresent
              | (anchor.Incomplete ? RelativePlotLayout.AnchorIncomplete : 0)
              | (anchor.Raising ? RelativePlotLayout.AnchorRaising : 0)
            : 0;
        p[RelativePlotLayout.AnchorX] = Anchor?.X ?? 0;
        p[RelativePlotLayout.AnchorY] = Anchor?.Y ?? 0;
        p[RelativePlotLayout.AnchorRadiusM] = Anchor?.RadiusM ?? 0;
        p[RelativePlotLayout.TargetCount] = _targetCount;
        p[RelativePlotLayout.MobCount] = mobs;
        p[RelativePlotLayout.BeaconCount] = beacons;

        int at = RelativePlotLayout.HeaderLength;
        foreach (ref readonly var t in Targets)
        {
            p[at] = t.X;
            p[at + 1] = t.Y;
            p[at + 2] = t.RotationRad ?? 0;
            p[at + 3] = Code(in t);
            p[at + 4] = t.Opacity;
            at += RelativePlotLayout.TargetStride;
        }
        foreach (ref readonly var b in Beacons)
        {
            if (!b.Placed) continue;
            p[at] = b.X;
            p[at + 1] = b.Y;
            p[at + 2] = b.Pinned ? RelativePlotLayout.MarkPinned : 0;
            at += RelativePlotLayout.BeaconStride;
        }
        foreach (ref readonly var m in Mobs)
        {
            if (!m.Placed) continue;
            p[at] = m.X;
            p[at + 1] = m.Y;
            p[at + 2] = m.Pinned ? RelativePlotLayout.MarkPinned : 0;
            at += RelativePlotLayout.MobStride;
        }
        _packedLength = at;
    }

    /// <summary>Beacons in the packed record: only placed ones. The text
    /// list shows every beacon regardless.</summary>
    private int PlacedBeaconCount()
    {
        int n = 0;
        foreach (ref readonly var b in Beacons)
            if (b.Placed) n++;
        return n;
    }

    /// <summary>MOBs in the packed record: only placed ones. The text list
    /// shows every MOB regardless.</summary>
    private int PlacedMobCount()
    {
        int n = 0;
        foreach (ref readonly var m in Mobs)
            if (m.Placed) n++;
        return n;
    }

    private static int Code(in RelativePlotTarget t)
    {
        int tone = t.Tone switch
        {
            AisTone.Ship => RelativePlotLayout.CodeToneShip,
            AisTone.Buddy => RelativePlotLayout.CodeToneBuddy,
            AisTone.Danger => RelativePlotLayout.CodeToneDanger,
            AisTone.Radar => RelativePlotLayout.CodeToneRadar,
            _ => throw new ArgumentOutOfRangeException(nameof(t), t.Tone, null),
        };
        int band = t.Band switch
        {
            Cpa.Threat.None => RelativePlotLayout.CodeBandNone,
            Cpa.Threat.Warn => RelativePlotLayout.CodeBandWarn,
            Cpa.Threat.Alarm => RelativePlotLayout.CodeBandAlarm,
            _ => throw new ArgumentOutOfRangeException(nameof(t), t.Band, null),
        };
        return tone
            | (band << RelativePlotLayout.CodeBandShift)
            | (t.Pinned ? RelativePlotLayout.CodePinned : 0)
            | (t.RotationRad is not null ? RelativePlotLayout.CodeHasRotation : 0);
    }

    /// <summary>The chart marker's staleness fade as
    /// <c>StalenessOpacity</c> wrote it; null (fresh) is full opacity.
    /// <code>null -> 1, "0.25" -> 0.25</code></summary>
    private static double ParseOpacity(string? opacity) =>
        opacity is not null && double.TryParse(opacity, NumberStyles.Float, CultureInfo.InvariantCulture, out double o)
            && o is >= 0 and <= 1
            ? o
            : 1.0;

    /// <summary>Screen metres, distance and true bearing of a position
    /// relative to own boat.</summary>
    private (double X, double Y, double DistanceM, double BearingDeg) Place(double lat, double lon)
    {
        double distance = GeoMath.HaversineMeters(_ownLat, _ownLon, lat, lon);
        double bearingDeg = GeoMath.BearingDeg(_ownLat, _ownLon, lat, lon);
        var (x, y) = Screen(bearingDeg * Math.PI / 180.0, distance);
        return (x, y, distance, bearingDeg);
    }

    /// <summary>A true bearing and distance in screen axes: x right, y up,
    /// the plot turned so <see cref="UpRad"/> points up.
    /// <code>up 0: bearing 90° 100 m -> (100, 0); up 90°: -> (0, 100)</code></summary>
    private (double X, double Y) Screen(double bearingRad, double distanceM)
    {
        double a = bearingRad - UpRad;
        return (distanceM * Math.Sin(a), distanceM * Math.Cos(a));
    }

    private void EnsureBuilding()
    {
        if (!_building) throw new InvalidOperationException("Call Begin before adding to the plot.");
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    /// <summary>Map orientation text as <see cref="MapControlState.Orientation"/> holds it.
    /// <code>"course" -> Course, "head" -> Head, "north" / null / other -> North</code></summary>
    internal static RelativePlotOrientation ParseOrientation(string? orientation) => orientation switch
    {
        "course" => RelativePlotOrientation.Course,
        "head" => RelativePlotOrientation.Head,
        _ => RelativePlotOrientation.North,
    };
}
