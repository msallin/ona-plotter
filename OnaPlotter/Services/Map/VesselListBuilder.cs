using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Builds the Layers-panel vessel list: every AIS target with range,
/// bearing, CPA / TCPA, threat band and COLREGS. Threats are on top, the more
/// severe band first; within a band the closing targets by TCPA, then the rest
/// by distance.
///
/// <para>Band, CPA figures and COLREGS duty come from
/// <see cref="TargetThreats"/>, as on the chart.</para>
///
/// <para>Cached: the panel binding runs on every page render, so the list
/// is rebuilt only when own ship moved more than ~50 m / 1 deg / 0.1 m/s,
/// a setting, snooze or server alarm changed, or the 3 s bucket rolled over. AIS changes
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

    private readonly TargetThreats _threats;
    private IReadOnlyList<VesselListEntry>? _cached;
    private CacheKey _cachedKey;

    public VesselListBuilder(TargetThreats threats) =>
        _threats = threats ?? throw new ArgumentNullException(nameof(threats));

    /// <summary>Everything a build reads, quantised. Own position to
    /// 0.0005 deg (~55 m north-south), COG to whole degrees, SOG to
    /// 0.1 m/s.</summary>
    private readonly record struct CacheKey(
        long OwnLat, long OwnLon, bool OwnFixStale, long OwnCog, long OwnSog,
        TargetThreats.Inputs Threats, long TimeBucket,
        // The bearings' reference: a preference flip or the first
        // variation rewrites every row.
        ShownReference Shown);

    /// <summary>Returns the cached list when nothing it depends on moved
    /// past its quantum, else rebuilds.</summary>
    public IReadOnlyList<VesselListEntry> Get(
        AisStore store, NavigationData own, IAppSettings settings, DateTime nowUtc)
    {
        var key = KeyFor(own, settings, nowUtc);
        if (_cached is not null && key == _cachedKey) return _cached;
        _cached = Build(store.GetVessels(), own, settings, nowUtc);
        _cachedKey = key;
        return _cached;
    }

    private CacheKey KeyFor(NavigationData own, IAppSettings settings, DateTime nowUtc) => new(
        Quantise(own.Latitude, 2000), Quantise(own.Longitude, 2000), own.IsPositionStale,
        Quantise(own.CourseOverGroundTrueResolved, 180.0 / Math.PI),
        Quantise(own.SpeedOverGroundLastKnown, 10),
        _threats.InputsOf(own, settings),
        nowUtc.Ticks / TimeBucket.Ticks,
        own.ShownReference);

    private static long Quantise(double? v, double scale) =>
        v is double d && double.IsFinite(d) ? (long)Math.Round(d * scale) : long.MinValue;

    internal List<VesselListEntry> Build(
        IReadOnlyList<AisVessel> vessels, NavigationData own, IAppSettings settings, DateTime nowUtc)
    {
        var entries = new List<VesselListEntry>(vessels.Count);
        if (vessels.Count == 0) return entries;

        // From a stale fix a range would be to where the boat was.
        var (ownLat, ownLon) = own.IsPositionStale ? (null, null) : (own.Latitude, own.Longitude);
        var threats = _threats.Begin(own, settings, nowUtc);

        foreach (var v in vessels)
        {
            if (v.Latitude is not double vLat || v.Longitude is not double vLon) continue;

            double? distNm = null, brgDeg = null;
            if (ownLat is double oLat && ownLon is double oLon)
            {
                distNm = GeoMath.HaversineMeters(oLat, oLon, vLat, vLon) / Format.MetersPerNm;
                brgDeg = GeoMath.BearingDeg(oLat, oLon, vLat, vLon);
            }

            var threat = threats.Judge(v);
            // CPA / TCPA only while the approach is ahead in time.
            var closing = threat.Passage is { TcpaMin: >= 0 } ? threat.Passage : null;

            entries.Add(new VesselListEntry(
                Context: v.Context,
                DisplayName: v.Name ?? v.Callsign ?? (v.Mmsi is not null ? $"MMSI {v.Mmsi}" : v.Context),
                Mmsi: v.Mmsi,
                CpaNm: closing?.CpaNm,
                TcpaMin: closing?.TcpaMin,
                DistanceNm: distNm,
                Bearing: own.ShowTrue(brgDeg * GeoMath.DegToRad),
                SogKn: v.SpeedOverGround * Format.MsToKnots,
                IsBuddy: v.IsBuddy,
                ColregsLabel: threat.Colregs is { } c ? Colregs.ShortLabel(c.Category) : null,
                ColregsRole: threat.Colregs is { } r ? Colregs.RoleLabel(r.Role) : null,
                LengthOverallMeters: v.LengthOverallMeters,
                BeamMeters: v.BeamMeters,
                Threat: threat.Band));
        }

        entries.Sort(static (a, b) =>
        {
            if (a.Threat != b.Threat) return ((int)b.Threat).CompareTo((int)a.Threat);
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
