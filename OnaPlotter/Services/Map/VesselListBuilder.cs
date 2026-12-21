using OnaPlotter.Models;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Builds the Layers-panel vessel list: every AIS target with range,
/// bearing, CPA / TCPA, threat band and COLREGS, sorted by TCPA (closing
/// targets first) then distance.
///
/// <para>The threat band comes from the shared
/// <see cref="ICpaThreatEvaluator"/>, the alarm rule's and the chart
/// chip's own judgement, and follows the chip's rules: nothing in Harbor
/// mode, with the CPA switch off or with own fix lost; capped at a warning
/// while the helm has the boat snoozed or the Collision Alerts plugin
/// covers it. CPA starts from the target
/// dead-reckoned to now; a fix too old to extrapolate gets no CPA.
/// COLREGS is classified (type-aware) only inside the threat band.</para>
///
/// <para>Cached: the panel binding runs on every page render, so the list
/// is rebuilt only when own ship moved more than ~50 m / 1 deg / 0.1 m/s,
/// a setting or snooze changed, or the 3 s bucket rolled over. AIS changes
/// ride the bucket rather than the store version: in traffic the version
/// moves on every AIS value, which would rebuild the 200-vessel list on
/// every render; the bucket matches the chart's 3 s AIS push.</para>
/// </summary>
public sealed class VesselListBuilder
{
    /// <summary>Dead-reckoned CPA drifts with time even when no input
    /// changes, and AIS targets update; the list follows both at the AIS
    /// push cadence.</summary>
    internal static readonly TimeSpan TimeBucket = TimeSpan.FromSeconds(3);

    private readonly ICpaThreatEvaluator _evaluator;
    private readonly ISnoozeLedger _snoozes;
    private readonly ICollisionAlertSource _collisionSource;
    private IReadOnlyList<VesselListEntry>? _cached;
    private CacheKey _cachedKey;

    public VesselListBuilder(ICpaThreatEvaluator evaluator, ISnoozeLedger snoozes, ICollisionAlertSource collisionSource)
    {
        _evaluator = evaluator ?? throw new ArgumentNullException(nameof(evaluator));
        _snoozes = snoozes ?? throw new ArgumentNullException(nameof(snoozes));
        _collisionSource = collisionSource ?? throw new ArgumentNullException(nameof(collisionSource));
    }

    /// <summary>Everything a build reads, quantised. Own position to
    /// 0.0005 deg (~55 m north-south), COG to whole degrees, SOG to
    /// 0.1 m/s.</summary>
    internal readonly record struct CacheKey(
        long OwnLat, long OwnLon, long OwnCog, bool OwnCogApproximate, long OwnSog,
        bool AnchorActive, double? AnchorMaxRadius,
        CpaZones.ZoneSet Zones, bool LocalCpaOff, int SnoozeVersion,
        string OwnVesselType, long TimeBucket,
        // The bearings' reference: a preference flip or the first
        // variation rewrites every row.
        ShownReference Shown);

    /// <summary>Returns the cached list when nothing it depends on moved
    /// past its quantum, else rebuilds.</summary>
    public IReadOnlyList<VesselListEntry> Get(
        AisStore store, NavigationData own, IAppSettings settings, DateTime nowUtc)
    {
        var key = KeyFor(own, settings, _snoozes.SnoozeVersion, nowUtc);
        if (_cached is not null && key == _cachedKey) return _cached;
        _cached = Build(store.GetVessels(), own, settings, nowUtc);
        _cachedKey = key;
        return _cached;
    }

    internal static CacheKey KeyFor(NavigationData own, IAppSettings settings, int snoozeVersion, DateTime nowUtc) => new(
        Quantise(own.Latitude, 2000), Quantise(own.Longitude, 2000),
        Quantise(own.CourseOverGroundTrueResolved, 180.0 / Math.PI),
        own.CourseOverGroundIsApproximate,
        Quantise(own.SpeedOverGroundLastKnown, 10),
        own.AnchorActive, own.AnchorMaxRadius,
        settings.CpaZoneSet, AisLayerController.LocalCpaOff(own, settings), snoozeVersion,
        settings.OwnVesselType,
        nowUtc.Ticks / TimeBucket.Ticks,
        own.ShownReference);

    private static long Quantise(double? v, double scale) =>
        v is double d && double.IsFinite(d) ? (long)Math.Round(d * scale) : long.MinValue;

    internal List<VesselListEntry> Build(
        IReadOnlyList<AisVessel> vessels, NavigationData own, IAppSettings settings, DateTime nowUtc)
    {
        var entries = new List<VesselListEntry>(vessels.Count);
        if (vessels.Count == 0) return entries;

        double? ownLat = own.Latitude, ownLon = own.Longitude;
        // True-north COG for COLREGS: AIS COG is true, so the own side must
        // be too; never the uncorrected magnetic approximation the alarm
        // band may use. Last known through a short GPS gap, as the alarm.
        double? ownCog = own.CourseOverGroundTrueStrictLastKnown;
        double? ownSog = own.SpeedOverGroundLastKnown;
        var cpaOwn = CpaOwnState.From(own, settings.CpaZoneSet);
        bool localOff = AisLayerController.LocalCpaOff(own, settings);
        var ownType = settings.OwnVesselType == "sail" ? Colregs.VesselType.Sail : Colregs.VesselType.Power;

        foreach (var v in vessels)
        {
            if (v.Latitude is not double vLat || v.Longitude is not double vLon) continue;

            double? distNm = null, brgDeg = null;
            if (ownLat is double oLat && ownLon is double oLon)
            {
                distNm = GeoMath.HaversineMeters(oLat, oLon, vLat, vLon) / Format.MetersPerNm;
                brgDeg = GeoMath.BearingDeg(oLat, oLon, vLat, vLon);
            }

            Cpa.Passage? passage = null;
            var threat = Cpa.Threat.None;
            Colregs.Result? colregs = null;
            if (cpaOwn is { } co)
            {
                // Harbor mode, the CPA switch off or a lost own fix silences
                // the local judgement (as on the chip); the figures stay.
                AisDeadReckoning.Position? from;
                if (localOff)
                {
                    from = v.IsBuddy ? null : AisDeadReckoning.PositionAt(v, nowUtc);
                    passage = from is { } f
                        ? Cpa.ComputePassage(co.Snap, f.Latitude, f.Longitude, v.CourseOverGround, v.SpeedOverGround)
                        : null;
                }
                else
                {
                    var a = _evaluator.Assess(v, co, nowUtc);
                    (threat, passage, from) = (a.Threat, a.Passage, a.From);
                    if (threat == Cpa.Threat.Alarm
                        && (_snoozes.IsSnoozed(v.Context) || _collisionSource.CoversTarget(v, nowUtc)))
                        threat = Cpa.Threat.Warn;
                }
                if (threat != Cpa.Threat.None && from is { } tgt
                    && ownCog is double oc && ownSog is double os
                    && v.CourseOverGround is double vCog && v.SpeedOverGround is double vSog)
                {
                    colregs = Colregs.Classify(
                        ownLat!.Value, ownLon!.Value, oc, os,
                        tgt.Latitude, tgt.Longitude, vCog, vSog,
                        ownType, Colregs.FromAisShipType(v.ShipType));
                }
            }
            // CPA / TCPA only while the approach is ahead in time.
            bool closing = passage is { TcpaMin: >= 0 };

            entries.Add(new VesselListEntry(
                Context: v.Context,
                DisplayName: v.Name ?? v.Callsign ?? (v.Mmsi is not null ? $"MMSI {v.Mmsi}" : v.Context),
                Mmsi: v.Mmsi,
                CpaNm: closing ? passage!.Value.CpaNm : null,
                TcpaMin: closing ? passage!.Value.TcpaMin : null,
                DistanceNm: distNm,
                Bearing: own.ShowTrue(brgDeg * GeoMath.DegToRad),
                SogKn: v.SpeedOverGround * Format.MsToKnots,
                ShipType: v.ShipType,
                IsBuddy: v.IsBuddy,
                ColregsLabel: colregs is { Category: var cat and not Colregs.Category.Indeterminate }
                    ? Colregs.ShortLabel(cat) : null,
                ColregsRole: colregs is { Role: var role and not Colregs.Role.None }
                    ? Colregs.RoleLabel(role) : null,
                LengthOverallMeters: v.LengthOverallMeters,
                BeamMeters: v.BeamMeters,
                Threat: threat));
        }

        // Closing targets by TCPA; the rest by distance.
        entries.Sort((a, b) =>
        {
            bool aHas = a.TcpaMin is not null;
            bool bHas = b.TcpaMin is not null;
            if (aHas && bHas) return a.TcpaMin!.Value.CompareTo(b.TcpaMin!.Value);
            if (aHas) return -1;
            if (bHas) return 1;
            return (a.DistanceNm ?? double.MaxValue).CompareTo(b.DistanceNm ?? double.MaxValue);
        });
        return entries;
    }
}
