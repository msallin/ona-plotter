namespace OnaPlotter.Utilities;

/// <summary>
/// Closest Point of Approach for two constant-velocity surface vessels.
/// Uses a local equirectangular projection centred on the midpoint - accurate
/// to a few percent for vessel separations up to a few tens of nautical miles,
/// which covers every collision-avoidance scenario we care about.
/// </summary>
public static class Cpa
{
    /// <summary>A vessel with SOG below this (m/s, ~0.5 kn) is treated
    /// as stationary: its velocity is taken as zero. A moored or anchored
    /// boat's GPS reports a few tenths of a knot in a random direction,
    /// which would otherwise project a closing course out of nothing.</summary>
    public const double StationaryMs = 0.26;

    /// <summary>
    /// CPA result bundle.
    /// <list type="bullet">
    /// <item><description><b>CpaNm</b> - projected closest-approach
    /// distance in nautical miles.</description></item>
    /// <item><description><b>TcpaMin</b> - time to closest approach
    /// in minutes (always positive when present; <see cref="Compute(in OwnSnapshot, double, double, double?, double?)"/>
    /// returns null when CPA is in the past).</description></item>
    /// <item><description><b>CurrentDistanceNm</b> - separation
    /// between own and target RIGHT NOW, nautical miles. Free
    /// byproduct of the equirectangular projection inside Compute, so
    /// the consumers (CpaAlarmRule, AisLayerController.BuildSnapshot)
    /// read it instead of each running GeoMath.HaversineMeters (on a
    /// 200-vessel push at 3 Hz that would be ~1200 redundant
    /// haversines/sec across both pipelines).</description></item>
    /// </list>
    /// </summary>
    public readonly record struct Result(double CpaNm, double TcpaMin, double CurrentDistanceNm);

    /// <summary>
    /// Pre-computed own-vessel state for the per-target loop in
    /// <see cref="CpaAlarmRule"/> / <see cref="OnaPlotter.Services.Map.AisLayerController"/>
    /// / Map.razor's CPA chip pass. The own-ship sin/cos of COG don't
    /// vary across the loop, so hoisting the trig out of the inner
    /// call avoids ~2 trig ops per AIS target per tick (200 vessels
    /// × ~3 Hz = ~1200 trig/sec on Pi 5 ARM).
    /// <para>Lat/Lon kept as separate fields rather than a tuple so
    /// the struct fits in two SSE registers; SOG is stored explicitly
    /// (rather than recovered from sqrt(Vx² + Vy²)) so the stationary
    /// guard in <see cref="Compute(in OwnSnapshot, double, double, double?, double?)"/>
    /// is a single comparison.</para>
    /// </summary>
    public readonly record struct OwnSnapshot(
        double Lat, double Lon,
        double Vx, double Vy,
        double SogMs);

    /// <summary>
    /// Returns the precomputed own-ship state used by the per-target
    /// <see cref="Compute(in OwnSnapshot, double, double, double?, double?)"/>
    /// overload. Returns null when own-ship inputs are missing or
    /// non-finite - the caller should skip the per-target loop
    /// entirely in that case.
    /// </summary>
    public static OwnSnapshot? PrecomputeOwn(
        double lat, double lon, double? cogRad, double? sogMs)
    {
        if (cogRad is null || sogMs is null) return null;
        if (!double.IsFinite(lat) || !double.IsFinite(lon)
            || !double.IsFinite(cogRad.Value) || !double.IsFinite(sogMs.Value))
            return null;
        double s = sogMs.Value;
        double c = cogRad.Value;
        return new OwnSnapshot(lat, lon, Math.Sin(c) * s, Math.Cos(c) * s, s);
    }

    /// <summary>
    /// Per-target CPA call against a pre-computed own-ship snapshot: the
    /// future half of <see cref="ComputePassage"/> (null once the closest
    /// approach is in the past).
    /// </summary>
    public static Result? Compute(
        in OwnSnapshot own, double lat2, double lon2,
        double? cog2Rad, double? sog2Ms)
    {
        if (ComputePassage(own, lat2, lon2, cog2Rad, sog2Ms) is not { } p) return null;
        if (p.TcpaMin < 0) return null; // CPA already happened.
        return new Result(p.CpaNm, p.TcpaMin, p.CurrentDistanceNm);
    }

    /// <summary>
    /// Where the target crosses own ship's course line, in own ship's
    /// frame: own ship stays at the origin heading along its COG, the
    /// target moves with the relative velocity.
    /// </summary>
    /// <param name="DistanceM">Signed distance along own course from own
    /// ship to the crossing point: positive ahead of the bow (measured
    /// from the GPS antenna), negative astern.</param>
    /// <param name="TimeS">Seconds until the crossing; negative when it is
    /// behind us.</param>
    public readonly record struct BowCrossing(double DistanceM, double TimeS);

    /// <summary>
    /// The whole encounter between own ship and one target, past and
    /// future, as the CPA zones judge it (<see cref="CpaZones.Assess"/>).
    /// </summary>
    /// <param name="CpaNm">Closest-approach distance on the straight-line
    /// projection, nautical miles.</param>
    /// <param name="TcpaMin">Minutes to the closest approach; negative once
    /// it has passed.</param>
    /// <param name="CurrentDistanceNm">Separation now, nautical miles.</param>
    /// <param name="RelativeSpeedMs">Speed of the target relative to own
    /// ship, m/s.</param>
    /// <param name="Bow">Where the target crosses own course line; null
    /// while own ship is stationary (it has no course line) or the target
    /// moves parallel to it (head-on, overtaking, abreast).</param>
    /// <param name="OwnStationary">Own SOG is below
    /// <see cref="StationaryMs"/>: there is no ahead or astern.</param>
    /// <param name="TargetEastM">Target position east of own ship now, m.</param>
    /// <param name="TargetNorthM">Target position north of own ship now, m.</param>
    public readonly record struct Passage(
        double CpaNm, double TcpaMin, double CurrentDistanceNm,
        double RelativeSpeedMs, BowCrossing? Bow, bool OwnStationary,
        double TargetEastM, double TargetNorthM);

    /// <summary>Below this relative speed (m/s) the target crosses own
    /// course line so slowly (or not at all) that no crossing is
    /// reported.</summary>
    private const double MinAcrossMs = 1e-3;

    /// <summary>
    /// Closest approach plus bow crossing for one target against a
    /// pre-computed own-ship snapshot. Null when inputs are missing or
    /// non-finite, or nothing closes (both stationary, or same course and
    /// speed: two boats abreast must not alarm on their steady distance).
    /// Either vessel below <see cref="StationaryMs"/> counts as stopped.
    /// <para>Bow crossing, with u the own course unit vector, r the target
    /// position and v its velocity relative to own ship (x east, y north):
    /// across = v.x*u.y - v.y*u.x; time = -(r.x*u.y - r.y*u.x) / across;
    /// distance = (r + v*time) . u. Example: own north at 5 m/s, target
    /// 600 m north and 600 m east heading west at 5 m/s: across = 5,
    /// time = 120 s, distance = 0 m (it crosses right at the bow).</para>
    /// </summary>
    public static Passage? ComputePassage(
        in OwnSnapshot own, double lat2, double lon2,
        double? cog2Rad, double? sog2Ms)
    {
        if (cog2Rad is null || sog2Ms is null) return null;
        // Defence-in-depth: PrecomputeOwn already gates non-finite
        // inputs on construction, but a caller could hand-build an
        // OwnSnapshot in tests or via reflection. The struct is
        // public; treat it as untrusted input and guard explicitly.
        if (!double.IsFinite(own.Lat) || !double.IsFinite(own.Lon)
            || !double.IsFinite(own.Vx) || !double.IsFinite(own.Vy)
            || !double.IsFinite(own.SogMs))
            return null;
        if (!double.IsFinite(lat2) || !double.IsFinite(lon2)
            || !double.IsFinite(sog2Ms.Value) || !double.IsFinite(cog2Rad.Value))
            return null;

        bool ownStationary = own.SogMs < StationaryMs;
        double ownVx = ownStationary ? 0 : own.Vx, ownVy = ownStationary ? 0 : own.Vy;
        double s2 = sog2Ms.Value < StationaryMs ? 0 : sog2Ms.Value;

        // Project to metres using an equirectangular patch at the midpoint.
        const double MetresPerDegLat = 111_320.0;
        double midLatRad = (own.Lat + lat2) * 0.5 * Math.PI / 180.0;
        double metresPerDegLon = MetresPerDegLat * Math.Cos(midLatRad);

        // Unwrap longitude so vessels straddling the antimeridian (one at
        // 179.9, the other at -179.9) show as ~20 km apart instead of
        // ~40 000 km apart. Without this the alarm never fires near the
        // dateline and the CPA geometry is nonsense for any Pacific
        // crossing. Normalised delta in (-180, 180].
        double dLonDeg = ((lon2 - own.Lon + 540.0) % 360.0) - 180.0;

        // Target position relative to own ship.
        double rx = dLonDeg * metresPerDegLon;
        double ry = (lat2 - own.Lat) * MetresPerDegLat;

        // Current separation falls out of the same projection - no need
        // for a second haversine call at the call site. Equirectangular
        // accuracy is good to a few percent at sub-100-nm separations,
        // which is exactly the regime collision-avoidance cares about.
        // Pinned in CpaTests against a haversine reference within 1%.
        double currentSepM = Math.Sqrt(rx * rx + ry * ry);

        // Target velocity relative to own ship: COG is bearing from
        // north, so Vx = sin(COG)*SOG.
        double c2 = cog2Rad.Value;
        double vx = Math.Sin(c2) * s2 - ownVx, vy = Math.Cos(c2) * s2 - ownVy;

        double a = vx * vx + vy * vy;

        // Parallel courses at same speed, or both stopped. Return null
        // rather than fabricating TCPA=0 with the current separation: the
        // alarm would then fire on two boats peacefully cruising abreast
        // at the same speed, or on two boats lying at anchor. Real
        // closing geometry has non-zero relative velocity.
        if (a < 1e-6) return null;

        // t that minimises |r + v*t|; negative when the CPA has passed.
        double t = -(rx * vx + ry * vy) / a;
        double cx = rx + vx * t;
        double cy = ry + vy * t;
        double cpa = Math.Sqrt(cx * cx + cy * cy);
        if (!double.IsFinite(cpa) || !double.IsFinite(t)) return null;

        BowCrossing? bow = null;
        if (!ownStationary)
        {
            double ux = ownVx / own.SogMs, uy = ownVy / own.SogMs;
            double across = vx * uy - vy * ux;
            if (Math.Abs(across) >= MinAcrossMs)
            {
                double tb = -(rx * uy - ry * ux) / across;
                double db = (rx + vx * tb) * ux + (ry + vy * tb) * uy;
                if (double.IsFinite(tb) && double.IsFinite(db)) bow = new BowCrossing(db, tb);
            }
        }

        return new Passage(cpa / 1852.0, t / 60.0, currentSepM / 1852.0,
            Math.Sqrt(a), bow, ownStationary, rx, ry);
    }

    /// <summary>
    /// Returns the closest point of approach, or null if the vessels are
    /// diverging (CPA is in the past) or the inputs are insufficient.
    /// Angles are in radians measured clockwise from true north.
    /// <para>Single-call site convenience wrapper around
    /// <see cref="PrecomputeOwn"/> + the OwnSnapshot overload.
    /// Per-tick loops with N targets should call PrecomputeOwn ONCE
    /// outside the loop and the OwnSnapshot overload N times - this
    /// wrapper does the trig per call.</para>
    /// </summary>
    public static Result? Compute(
        double lat1, double lon1, double? cog1Rad, double? sog1Ms,
        double lat2, double lon2, double? cog2Rad, double? sog2Ms)
    {
        var own = PrecomputeOwn(lat1, lon1, cog1Rad, sog1Ms);
        if (own is null) return null;
        return Compute(own.Value, lat2, lon2, cog2Rad, sog2Ms);
    }

    /// <summary>
    /// Threat band of one target, the same on the chart chip, the vessel
    /// list and the banner. Ordered, so a higher value is more urgent.
    /// <list type="bullet">
    ///   <item><b>None</b>: nothing to show.</item>
    ///   <item><b>Warn</b>: amber chip and CPA lines, a banner row that
    ///   is silent unless the helm turns its sound on.</item>
    ///   <item><b>Alarm</b>: the klaxon, red pulsing chip.</item>
    /// </list>
    /// </summary>
    public enum Threat { None, Warn, Alarm }
}
