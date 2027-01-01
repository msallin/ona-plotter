namespace OnaPlotter.Utilities;

/// <summary>
/// The COLREGS category of an encounter and own duty in it, for a quick "who
/// turns?" at the helm.
/// <para>
/// Rule 13: overtaking is one vessel closing from more than 22.5° abaft the
/// other's beam, a relative bearing in (112.5°, 247.5°) from the overtaken
/// vessel's heading, whatever the heading difference. Rule 14: head-on is the
/// target within 22.5° of our bow on a reciprocal course. Rule 15: crossing is
/// every other target that closes, and one abeam in any case, by the side it
/// bears on: starboard up to 112.5°, port from 247.5°. Rule 18: see
/// <see cref="Classify"/>. Not covered: Rule 12 (two sailing vessels), 9 and 10
/// (channels, separation schemes), 19 (restricted visibility).
/// </para>
/// </summary>
public static class Colregs
{
    public enum Category
    {
        /// <summary>A vessel stopped, or no rule fits. Never shown.</summary>
        Indeterminate,
        /// <summary>Nearly reciprocal courses, target within ±22.5° of our bow.</summary>
        HeadOn,
        /// <summary>We are closing on the target from more than 22.5° abaft
        /// its beam (Rule 13): we keep out of the way.</summary>
        Overtaking,
        /// <summary>The target is closing on us from more than 22.5° abaft
        /// our beam (Rule 13): we stand on.</summary>
        BeingOvertaken,
        /// <summary>The target is, or was when the encounter began, on our port
        /// side on a crossing course.</summary>
        CrossingFromPort,
        /// <summary>The target is, or was when the encounter began, on our
        /// starboard side on a crossing course.</summary>
        CrossingFromStarboard,
    }

    public enum Role
    {
        /// <summary>No duty to name.</summary>
        None,
        /// <summary>We must keep clear. Head-on both do.</summary>
        GiveWay,
        /// <summary>We hold course and speed (Rule 17).</summary>
        StandOn,
    }

    /// <summary>Propulsion category used for Rule 18 priority. The
    /// classifier reads this off both vessels (from
    /// <c>IAppSettings.OwnVesselType</c> for own, from the target's
    /// <c>design.aisShipType</c> via <see cref="FromAisShipType"/> or its
    /// <c>navigation.state</c> for AIS targets). Unknown collapses to Power
    /// so the existing Rule 13-15 geometry classification still applies -
    /// never silently downgrade a give-way to stand-on just because a type
    /// field was empty.</summary>
    public enum VesselType
    {
        /// <summary>Power-driven vessel under way.</summary>
        Power,
        /// <summary>Vessel under sail.</summary>
        Sail,
    }

    /// <summary>Classify a SignalK <c>design.aisShipType</c> string into
    /// the propulsion category Rule 18 cares about. Conservative: only
    /// returns <see cref="VesselType.Sail"/> when the string clearly
    /// names a sailing vessel; anything else collapses to Power so a
    /// pleasure-yacht-with-sail-aboard-but-motoring isn't given sail
    /// priority by mistake. Null / unknown -&gt; Power.</summary>
    public static VesselType FromAisShipType(string? shipType)
    {
        if (string.IsNullOrEmpty(shipType)) return VesselType.Power;
        // OrdinalIgnoreCase comparisons avoid the per-call ToLowerInvariant
        // allocation.
        const StringComparison Cmp = StringComparison.OrdinalIgnoreCase;
        // SignalK / AIS type 36: 'sailing', anything with 'sailing vessel',
        // or a type that starts with 'sail '.
        if (shipType.Equals("sailing", Cmp)
            || shipType.Contains("sailing vessel", Cmp)
            || shipType.StartsWith("sail ", Cmp))
            return VesselType.Sail;
        return VesselType.Power;
    }

    /// <summary>What the target reports about herself that changes the
    /// duties of Rule 18.</summary>
    public enum TargetStatus
    {
        Ordinary,
        /// <summary>Not under command, restricted in her ability to
        /// manoeuvre, or fishing: sail and power both keep clear.</summary>
        KeepClearOf,
        /// <summary>Constrained by her draught: she must not be impeded, so
        /// nobody is told to stand on. She is not relieved of her own duty, so
        /// nobody is told to give way either unless the geometry says so.</summary>
        ConstrainedByDraft,
    }

    public readonly record struct Result(Category Category, Role Role);

    private const double HeadOnCone = 22.5;       // half-angle
    // Rule 13 sector: more than 22.5 deg abaft the beam, measured from
    // the overtaken vessel's heading.
    private const double AbaftBeamFrom = 90 + 22.5;    // 112.5
    private const double AbaftBeamTo = 270 - 22.5;     // 247.5
    // A bearing this near to the bow is within the error of two GPS fixes: it
    // has no side.
    private const double DeadAhead = 1;

    /// <summary>Who gives way. The geometry gives the category, so the helm
    /// sees why they meet. In a head-on or crossing encounter Rule 18 decides
    /// the role where it applies: a vessel to keep clear of, else power gives
    /// way to sail. Rule 13 stands above Rule 18: whoever overtakes gives way,
    /// whatever either vessel is. Two of the same kind go by Rules 13-15, two
    /// sailing vessels as well: Rule 12 needs a wind that isn't reliable
    /// enough.</summary>
    /// <param name="held">The encounter under way, as in
    /// <see cref="CategoryOf"/>.</param>
    public static Result Classify(
        double ownLat, double ownLon, double ownCogRad, double ownSogMs,
        double tgtLat, double tgtLon, double tgtCogRad, double tgtSogMs,
        VesselType ownType, VesselType tgtType, TargetStatus tgtStatus,
        Category held)
    {
        var category = CategoryOf(ownLat, ownLon, ownCogRad, ownSogMs,
            tgtLat, tgtLon, tgtCogRad, tgtSogMs, held);
        var role = category switch
        {
            Category.Overtaking => Role.GiveWay,
            Category.BeingOvertaken => Role.StandOn,
            Category.HeadOn or Category.CrossingFromStarboard => ByPriority(Role.GiveWay, ownType, tgtType, tgtStatus),
            Category.CrossingFromPort => ByPriority(Role.StandOn, ownType, tgtType, tgtStatus),
            Category.Indeterminate => Role.None,
        };
        return new Result(category, role);
    }

    /// <summary>The category by the geometry (Rules 13 to 15).</summary>
    /// <param name="held">The encounter under way, which one position can't
    /// tell, so the caller remembers it; <see cref="Category.Indeterminate"/>
    /// for none. An overtaking stands above the bearing of the moment: Rule
    /// 13(d), a later change of it makes neither a crossing vessel. A crossing
    /// keeps its side, however the bearing wanders over the bow or abaft the
    /// beam, unless they come to meet head-on or the target now comes from the
    /// other side.</param>
    public static Category CategoryOf(
        double ownLat, double ownLon, double ownCogRad, double ownSogMs,
        double tgtLat, double tgtLon, double tgtCogRad, double tgtSogMs,
        Category held)
    {
        // The rules assume two vessels under way. The course of a stopped one
        // is GPS noise, and with it any duty read from it.
        if (ownSogMs < Cpa.StationaryMs || tgtSogMs < Cpa.StationaryMs)
            return Category.Indeterminate;

        // Guard NaN/Infinity so a corrupt delta can't produce a crisp-looking
        // but meaningless classification.
        if (!double.IsFinite(ownLat) || !double.IsFinite(ownLon)
            || !double.IsFinite(tgtLat) || !double.IsFinite(tgtLon)
            || !double.IsFinite(ownCogRad) || !double.IsFinite(tgtCogRad)
            || !double.IsFinite(ownSogMs) || !double.IsFinite(tgtSogMs))
            return Category.Indeterminate;

        if (held is Category.Overtaking or Category.BeingOvertaken) return held;

        // Absolute bearing from own to target (0..360 degrees, 0 = north).
        double bearing = GeoMath.BearingDeg(ownLat, ownLon, tgtLat, tgtLon);

        // Relative bearing: 0 = dead ahead, 90 = starboard beam, 180 = dead astern.
        double ownCogDeg = Norm360(ownCogRad * GeoMath.RadToDeg);
        double relBearing = Norm360(bearing - ownCogDeg);

        // Heading alignment: smallest angle between the two COGs (0..180).
        double tgtCogDeg = Norm360(tgtCogRad * GeoMath.RadToDeg);
        double headingDiff = SmallestAngle(ownCogDeg, tgtCogDeg);

        bool targetAhead = relBearing < HeadOnCone || relBearing > 360 - HeadOnCone;
        // Rule 13 from both sides: is the target abaft OUR beam, and are
        // WE abaft the TARGET's beam (own's bearing seen from the target,
        // relative to the target's heading)?
        bool targetAbaftOurBeam = InAbaftBeamSector(relBearing);
        bool weAbaftTargetBeam = InAbaftBeamSector(Norm360(bearing + 180 - tgtCogDeg));
        bool closing = IsClosing(bearing, ownCogDeg, ownSogMs, tgtCogDeg, tgtSogMs);

        // Head-on: target ahead AND heading roughly reciprocal.
        if (targetAhead && headingDiff > 180 - HeadOnCone)
            return Category.HeadOn;

        // The side the target bears on, and the one its course comes from.
        var side = relBearing < 180 ? Category.CrossingFromStarboard : Category.CrossingFromPort;
        var origin = Norm360(tgtCogDeg - ownCogDeg) < 180 ? Category.CrossingFromPort : Category.CrossingFromStarboard;
        if (held is Category.CrossingFromPort or Category.CrossingFromStarboard && (side == held || origin == held))
            return held;

        // Overtaking / being overtaken (Rule 13): the overtaker comes up
        // from the other vessel's abaft-the-beam sector and closes.
        // Both conditions cannot hold at once while closing: each vessel
        // behind the other means opening range.
        if (closing && weAbaftTargetBeam) return Category.Overtaking;
        if (closing && targetAbaftOurBeam) return Category.BeingOvertaken;

        // Astern, or ahead and drawing away: no risk of collision.
        if (targetAbaftOurBeam || targetAhead && !closing) return Category.Indeterminate;

        bool deadAhead = relBearing < DeadAhead || relBearing > 360 - DeadAhead;
        return deadAhead ? origin : side;
    }

    /// <summary>The role in a head-on or crossing encounter: Rule 18 where it
    /// applies, else <paramref name="byGeometry"/>.</summary>
    private static Role ByPriority(Role byGeometry, VesselType own, VesselType target, TargetStatus status)
    {
        if (status == TargetStatus.KeepClearOf) return Role.GiveWay;
        var role = (own, target) switch
        {
            (VesselType.Power, VesselType.Sail) => Role.GiveWay,
            (VesselType.Sail, VesselType.Power) => Role.StandOn,
            (VesselType.Power, VesselType.Power) or (VesselType.Sail, VesselType.Sail) => byGeometry,
        };
        return status == TargetStatus.ConstrainedByDraft && role == Role.StandOn ? Role.None : role;
    }

    /// <summary>The label of a category, null for
    /// <see cref="Category.Indeterminate"/>. (P) / (S) because "(port)" widens
    /// the popup until the duty wraps onto a second line.</summary>
    public static string? ShortLabel(Category c) => c switch
    {
        Category.HeadOn => "Head-on",
        Category.Overtaking => "Overtaking",
        Category.BeingOvertaken => "Being overtaken",
        Category.CrossingFromPort => "Crossing (P)",
        Category.CrossingFromStarboard => "Crossing (S)",
        Category.Indeterminate => null
    };

    /// <summary>The label of a role, null for <see cref="Role.None"/>.</summary>
    public static string? RoleLabel(Role r) => r switch
    {
        Role.GiveWay => "Give way",
        Role.StandOn => "Stand on",
        Role.None => null
    };

    private static bool InAbaftBeamSector(double relDeg) =>
        relDeg > AbaftBeamFrom && relDeg < AbaftBeamTo;

    /// <summary>True when the range is decreasing: the relative velocity
    /// (target minus own) points against the line of sight from own to
    /// target. Flat-earth over the few miles a COLREGS encounter spans.</summary>
    private static bool IsClosing(double bearingDeg, double ownCogDeg, double ownSogMs,
        double tgtCogDeg, double tgtSogMs)
    {
        double b = bearingDeg * GeoMath.DegToRad, oc = ownCogDeg * GeoMath.DegToRad, tc = tgtCogDeg * GeoMath.DegToRad;
        // East / north components.
        double losE = Math.Sin(b), losN = Math.Cos(b);
        double relE = tgtSogMs * Math.Sin(tc) - ownSogMs * Math.Sin(oc);
        double relN = tgtSogMs * Math.Cos(tc) - ownSogMs * Math.Cos(oc);
        return losE * relE + losN * relN < 0;
    }

    private static double Norm360(double deg)
    {
        deg %= 360;
        return deg < 0 ? deg + 360 : deg;
    }

    private static double SmallestAngle(double a, double b)
    {
        double d = Math.Abs(Norm360(a - b));
        return d > 180 ? 360 - d : d;
    }
}
