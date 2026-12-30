using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// Own-ship inputs of one CPA evaluation, the same for every target.
/// </summary>
/// <param name="Snap">Own position and velocity; zero velocity at anchor.</param>
/// <param name="SogMs">Own speed over ground as reported (the limit
/// selector's "own stopped"); 0 when unknown at anchor, and 0 when a pin
/// without a radius makes own ship count as stopped (so the limits match
/// the zero-velocity projection).</param>
/// <param name="Anchored">The anchor alarm has a drop point set and own
/// ship makes under 1 kn.</param>
/// <param name="AnchorMaxRadiusM">The anchor alarm's swing radius, m.</param>
/// <param name="Zones">The helm's chosen sailing-area zones.</param>
/// <param name="CourseIsApproximate">The velocity rests on a magnetic COG
/// without a variation: good enough for the alarm, not for a duty.</param>
public readonly record struct CpaOwnState(
    Cpa.OwnSnapshot Snap, double SogMs, bool Anchored, double? AnchorMaxRadiusM, CpaZones.ZoneSet Zones,
    bool CourseIsApproximate)
{
    /// <summary>
    /// Own state from the navigation data, or null when the position or
    /// SOG is missing, or COG is missing while under way. Stopped (below
    /// <see cref="Cpa.StationaryMs"/>) or at anchor own ship's velocity
    /// counts as zero, so a GPS that drops COG at rest doesn't stop the
    /// evaluation; at anchor a missing SOG doesn't either. With the
    /// anchor alarm armed but making 1 kn or more (left on after weighing,
    /// or dragging) own ship is under way, not anchored. Dropped without an
    /// alarm radius (<c>NavigationData.AnchorIncomplete</c>) doesn't count:
    /// the helm is still letting out chain and backing down, so the boat
    /// moves and keeps the ordinary motion rules (a missing SOG / COG there
    /// still counts as stopped, so the evaluation goes on).
    /// </summary>
    public static CpaOwnState? From(NavigationData data, in CpaZones.ZoneSet zones)
    {
        if (data.Position is not var (lat, lon)) return null;
        // Pinned: an anchor is down and own ship isn't making way.
        bool pinned = data.AnchorActive
            && !(data.SpeedOverGroundLastKnown is double ds && ds >= CpaLimitSelector.AnchoredMaxSogMs);
        bool anchored = pinned && !data.AnchorIncomplete;
        // True-north COG: AIS target COG is true, so own COG must be too
        // regardless of the helm's magnetic display preference. The alarm
        // alone may use the uncorrected magnetic COG as an approximation
        // (CourseOverGroundIsApproximate): a warning off by the variation
        // beats none. Nothing is drawn or classified from it. COG and SOG
        // ride a short GPS gap on the last known motion, until it is lost.
        double? cog = data.CourseOverGroundTrueResolved;
        double? sog = data.SpeedOverGroundLastKnown;
        // A pin without a radius (backing down) keeps a measured motion,
        // but a missing SOG / COG there still counts as stopped, as at
        // anchor, so CPA keeps evaluating during the gap.
        bool stopped = anchored || sog is double s0 && s0 < Cpa.StationaryMs
            || pinned && (sog is null || cog is null);
        var snap = stopped
            ? Cpa.PrecomputeOwn(lat, lon, cog ?? 0, 0)
            : Cpa.PrecomputeOwn(lat, lon, cog, sog);
        if (snap is null) return null;
        // The limits must see the same speed the projection uses: a pin
        // without a radius that counts as stopped is stopped for the
        // passing protection too (an armed anchor has its own branch).
        double limitSog = stopped && !anchored ? 0
            : sog is double s && double.IsFinite(s) ? s : 0;
        return new CpaOwnState(snap.Value, limitSog, anchored, data.AnchorMaxRadius, zones,
            data.CourseOverGroundIsApproximate);
    }
}

/// <summary>One target's CPA judgement.</summary>
/// <param name="Threat">Band shown on the chip, the list and the banner.</param>
/// <param name="Passage">The encounter, null when nothing closes or the
/// target can't be projected.</param>
/// <param name="Limits">The zone set that judged it.</param>
/// <param name="From">Target position the passage starts from (dead-reckoned
/// to now); null when the fix is too old to project.</param>
public readonly record struct CpaAssessment(
    Cpa.Threat Threat, Cpa.Passage? Passage, CpaLimitSet Limits, AisDeadReckoning.Position? From);

/// <summary>
/// The one place a target's CPA threat band is decided, for the alarm rule,
/// the chart chip and the vessel list alike. Stateful: the band a target
/// holds feeds the hysteresis (<see cref="CpaZones.Assess"/>), and the
/// limit selector remembers whether a target was slow or being overtaken. It
/// also holds how the two boats met, for the COLREGS duty.
/// A second classifier anywhere else would let chip and banner disagree.
/// </summary>
public interface ICpaThreatEvaluator
{
    /// <summary>Judges <paramref name="v"/> at <paramref name="now"/>.
    /// Calling again at the same instant with the same own state returns
    /// the same answer without moving the state, so the rule (1 Hz) and
    /// the chart (its push rate) can both ask.</summary>
    CpaAssessment Assess(AisVessel v, in CpaOwnState own, DateTime now);

    /// <summary>The encounter under way with the target, which stands whatever
    /// the bearing becomes: an overtaking, or a crossing by the side it began
    /// on. <see cref="Colregs.Category.Indeterminate"/> when there is none, or
    /// once nothing has judged the target for a while.</summary>
    Colregs.Category EncounterOf(string context, DateTime now);

    /// <summary>Drops state for targets no longer in <paramref name="vessels"/>.</summary>
    void Cleanup(IReadOnlyCollection<AisVessel> vessels);
}

/// <inheritdoc cref="ICpaThreatEvaluator"/>
/// <remarks>
/// Gates on raising (never on holding or on a lower band):
/// <list type="bullet">
/// <item>A raise from a dead-reckoned position extrapolates at most
/// <see cref="RaiseMaxExtrapolation"/>; display and holding use the full
/// <see cref="AisDeadReckoning.MaxProjectionAge"/>.</item>
/// <item>A target under 3 kn judged on harbour limits (a class B boat
/// reports every 3 min below 2 kn) raises the alarm only once its last
/// reported position is inside the limits too, or that report is
/// <see cref="SlowReportConfirmAge"/> old: a dead-reckoned slow boat must
/// not sound the klaxon on a COG guess.</item>
/// </list>
/// State not refreshed for <see cref="StateExpiry"/> (Harbor mode, the
/// rule switched off, the chart closed) is discarded on the next
/// evaluation, so an old band never resurfaces.
/// </remarks>
public sealed class CpaThreatEvaluator : ICpaThreatEvaluator
{
    /// <summary>Longest extrapolation a raise may rest on.</summary>
    public static readonly TimeSpan RaiseMaxExtrapolation = TimeSpan.FromSeconds(60);

    /// <summary>Report age after which a slow target's dead-reckoned
    /// position alone may raise the alarm.</summary>
    public static readonly TimeSpan SlowReportConfirmAge = TimeSpan.FromSeconds(40);

    /// <summary>State older than this starts fresh.</summary>
    public static readonly TimeSpan StateExpiry = TimeSpan.FromSeconds(30);

    private sealed class State
    {
        public Cpa.Threat Level;
        public bool WasSlow;
        public bool WasOvertaken;
        /// <summary>Which boat overtakes; Indeterminate for neither.</summary>
        public Colregs.Category Overtaking;
        /// <summary>Since when both boats are under 3 kn; null when not.</summary>
        public DateTime? BothSlowSince;
        /// <summary>The zones <see cref="Level"/> was last judged on: a
        /// change of limit set holds the level until it is released on
        /// these as well.</summary>
        public CpaZones.ZoneSet? Zones;
        public DateTime At;
        public CpaOwnState Own;
        public CpaAssessment Last;
    }

    private readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);
    /// <summary>The side each crossing began on, and when the target was last
    /// in a band. Apart from <see cref="State"/>, which goes with the first
    /// report that lacks a course: a crossing doesn't end with a gap in the
    /// data, nor while noise takes the target out of its band for a moment.</summary>
    private readonly Dictionary<string, (Colregs.Category Side, DateTime At)> _crossings = new(StringComparer.Ordinal);
    private readonly IMooredVesselTracker _moored;

    public CpaThreatEvaluator(IMooredVesselTracker moored)
    {
        _moored = moored;
    }

    /// <summary>Targets with state, for tests.</summary>
    internal int TrackedCount => _states.Count;

    /// <summary>The course a target is projected on; null when it moves on an
    /// unknown one. A stopped target needs none: many transponders drop COG at
    /// rest, and the hull is still in the way.</summary>
    internal static double? CourseOf(AisVessel v) =>
        v.CourseOverGround ?? (v.SpeedOverGround < Cpa.StationaryMs ? 0.0 : null);

    /// <summary>Where the target is and how it moves; null for one that gets
    /// no CPA: a friend is never a threat, one without speed or course, or with
    /// a fix too old to extrapolate, can't be projected.</summary>
    private static (AisDeadReckoning.Position At, double Cog, double Sog)? MotionOf(AisVessel v, DateTime now) =>
        !v.IsBuddy && v.SpeedOverGround is { } sog && CourseOf(v) is { } cog
            && AisDeadReckoning.PositionAt(v, now) is { } at
                ? (at, cog, sog)
                : null;

    /// <summary>The encounter with <paramref name="v"/> as
    /// <see cref="Assess"/> sees it, in no band and without touching what is
    /// held for the target: for while nothing may alarm.</summary>
    public static CpaAssessment Project(AisVessel v, in CpaOwnState own, DateTime now) =>
        MotionOf(v, now) is { } m
            ? new CpaAssessment(Cpa.Threat.None,
                Cpa.ComputePassage(own.Snap, m.At.Latitude, m.At.Longitude, m.Cog, m.Sog),
                CpaLimitSet.Normal, m.At)
            : default;

    /// <inheritdoc/>
    public CpaAssessment Assess(AisVessel v, in CpaOwnState own, DateTime now)
    {
        if (MotionOf(v, now) is not var (pos, cog, sog))
        {
            Forget(v.Context);
            return default;
        }

        if (!_states.TryGetValue(v.Context, out var st))
        {
            st = new State();
            _states[v.Context] = st;
        }
        else if (st.At == now && st.Own == own)
        {
            return st.Last;
        }
        else if (now < st.At && st.At - now <= StateExpiry)
        {
            // A consumer still on an earlier instant (a push that captured
            // its clock before awaiting while the rule moved on): judge
            // it against the band held, but don't move the state backwards.
            var scratch = new State
            {
                Level = st.Level, WasSlow = st.WasSlow, WasOvertaken = st.WasOvertaken,
                Overtaking = st.Overtaking, BothSlowSince = st.BothSlowSince, Zones = st.Zones,
            };
            return Evaluate(v, own, now, pos, cog, sog, scratch);
        }
        else if (now - st.At > StateExpiry || now < st.At)
        {
            // Stale, or the clock stepped back for good: start fresh.
            st.Level = Cpa.Threat.None;
            st.WasSlow = st.WasOvertaken = false;
            st.Overtaking = Colregs.Category.Indeterminate;
            st.BothSlowSince = null;
            st.Zones = null;
        }

        var result = Evaluate(v, own, now, pos, cog, sog, st);
        st.Level = result.Threat;
        st.At = now;
        st.Own = own;
        st.Last = result;
        if (result.Threat != Cpa.Threat.None) HoldCrossing(v.Context, own, pos, cog, sog, now);
        return result;
    }

    /// <summary>Remembers the side of a crossing for as long as the target is
    /// in a band: before that there is no risk of collision, and either boat
    /// may still turn without a duty. An approximate own course tells no side:
    /// what is held stays.</summary>
    private void HoldCrossing(string context, in CpaOwnState own, AisDeadReckoning.Position at,
        double cog, double sog, DateTime now)
    {
        var snap = own.Snap;
        var held = EncounterOf(context, now);
        var category = own.CourseIsApproximate
            ? held
            : Colregs.CategoryOf(snap.Lat, snap.Lon, Math.Atan2(snap.Vx, snap.Vy), snap.SogMs,
                at.Latitude, at.Longitude, cog, sog, held);
        if (category is Colregs.Category.CrossingFromPort or Colregs.Category.CrossingFromStarboard)
            _crossings[context] = (category, now);
    }

    private CpaAssessment Evaluate(AisVessel v, in CpaOwnState own, DateTime now,
        AisDeadReckoning.Position pos, double cog, double sog, State st)
    {
        // The tracker's dwell clock must keep running whatever the outcome.
        bool moored = _moored.IsMoored(v, now);
        if (Cpa.ComputePassage(own.Snap, pos.Latitude, pos.Longitude, cog, sog) is not { } p)
        {
            st.WasSlow = st.WasOvertaken = false;
            st.Overtaking = Colregs.Category.Indeterminate;
            return new CpaAssessment(Cpa.Threat.None, null, CpaLimitSet.Normal, pos);
        }

        // An approximate own course neither begins nor ends an overtaking.
        if (!own.CourseIsApproximate)
        {
            // Rule 13(d) cuts both ways: a later change of the bearing makes no
            // overtaking of a crossing either, and relieves nobody of its duty.
            bool mayBegin = p.TcpaMin > 0 && CrossingOf(v.Context, now) == Colregs.Category.Indeterminate;
            st.Overtaking = OvertakingNow(own.Snap, p, cog, sog, st.Overtaking, mayBegin);
        }
        bool overtaken = CpaLimitSelector.IsOvertaken(own.Snap, p.TargetEastM, p.TargetNorthM, cog, sog, st.WasOvertaken);
        if (CpaLimitSelector.BothSlow(own.SogMs, sog, st.WasSlow)) st.BothSlowSince ??= now;
        else st.BothSlowSince = null;
        var limits = CpaLimitSelector.Select(new CpaLimitSelector.Inputs(
            own.SogMs, own.Anchored, sog, moored,
            NavigationStates.ClassOf(v.NavigationState)
                is NavigationStateClass.Restricted or NavigationStateClass.Aground,
            overtaken, st.WasSlow,
            st.BothSlowSince is DateTime since ? now - since : TimeSpan.Zero));
        st.WasSlow = limits == CpaLimitSet.Slow;
        st.WasOvertaken = overtaken;
        var zones = CpaLimitSelector.ZonesFor(limits, own.Zones,
            CpaLimitSelector.OwnStopped(own.SogMs, own.Anchored), own.Anchored, own.AnchorMaxRadiusM);

        var held = st.Level;
        var level = CpaZones.Assess(zones, p, held);
        if (level > held) level = GateRaise(v, own, now, cog, sog, zones, limits, held, level);
        // A switch of limit set (overtaking begins, both slow down) must
        // not drop a held band at once: it holds until released on the
        // zones it was held on as well.
        var holdZones = zones;
        if (level < held && st.Zones is { } previous && previous != zones)
        {
            var kept = CpaZones.Assess(previous, p, held);
            if (kept > held) kept = held;
            if (kept > level)
            {
                level = kept;
                holdZones = previous;
            }
        }
        st.Zones = holdZones;
        return new CpaAssessment(level, p, limits, pos);
    }

    /// <summary>
    /// The overtaking under way between the two boats, by one rule for both
    /// directions (<see cref="CpaLimitSelector.IsOvertaken"/>). It starts with
    /// the overtaking boat more than 22.5 deg abaft the other's beam, the
    /// closest approach still ahead and no crossing under way
    /// (<paramref name="mayBegin"/>), and lasts whatever the bearing becomes:
    /// until the two are a mile apart, or the overtaking boat no longer makes
    /// more way along the other's course.
    /// </summary>
    private static Colregs.Category OvertakingNow(in Cpa.OwnSnapshot own, in Cpa.Passage p,
        double cog, double sog, Colregs.Category held, bool mayBegin)
    {
        bool weDid = held == Colregs.Category.Overtaking;
        if ((weDid || mayBegin)
            && CpaLimitSelector.IsOvertaken(own, p.TargetEastM, p.TargetNorthM, cog, sog, weDid))
            return Colregs.Category.Overtaking;

        // The same with the boats swapped; the rule reads the velocity only.
        bool theyDid = held == Colregs.Category.BeingOvertaken;
        if (!theyDid && !mayBegin) return Colregs.Category.Indeterminate;
        var target = new Cpa.OwnSnapshot(0, 0, Math.Sin(cog) * sog, Math.Cos(cog) * sog, sog);
        return CpaLimitSelector.IsOvertaken(target, -p.TargetEastM, -p.TargetNorthM,
                Math.Atan2(own.Vx, own.Vy), own.SogMs, theyDid)
            ? Colregs.Category.BeingOvertaken
            : Colregs.Category.Indeterminate;
    }

    private static Cpa.Threat GateRaise(AisVessel v, in CpaOwnState own, DateTime now,
        double cog, double sog, in CpaZones.ZoneSet zones, CpaLimitSet limits,
        Cpa.Threat held, Cpa.Threat level)
    {
        var age = v.PositionUpdatedUtc is DateTime fix ? now - fix : TimeSpan.Zero;
        if (age > RaiseMaxExtrapolation)
        {
            var confirmed = LevelExtrapolated(v, now, RaiseMaxExtrapolation, own, cog, sog, zones, held);
            if (confirmed < level) level = confirmed > held ? confirmed : held;
        }
        if (level == Cpa.Threat.Alarm && limits == CpaLimitSet.Slow
            && sog < CpaLimitSelector.SlowSpeedMs && age < SlowReportConfirmAge && age > TimeSpan.Zero)
        {
            var reported = LevelExtrapolated(v, now, TimeSpan.Zero, own, cog, sog, zones, held);
            if (reported < Cpa.Threat.Alarm) level = Cpa.Threat.Warn;
        }
        return level;
    }

    /// <summary>The level with the target's last report extrapolated by at
    /// most <paramref name="atMost"/>.</summary>
    private static Cpa.Threat LevelExtrapolated(AisVessel v, DateTime now, TimeSpan atMost, in CpaOwnState own,
        double cog, double sog, in CpaZones.ZoneSet zones, Cpa.Threat held)
    {
        // Neither is null: how far a report is extrapolated decides neither its
        // age nor the velocities, and with those the target has a passage.
        var at = AisDeadReckoning.PositionAt(v, now, atMost)!.Value;
        return CpaZones.Assess(zones, Cpa.ComputePassage(own.Snap, at.Latitude, at.Longitude, cog, sog)!.Value, held);
    }

    /// <inheritdoc/>
    public Colregs.Category EncounterOf(string context, DateTime now)
    {
        if (_states.TryGetValue(context, out var st) && Lasts(st.At, now)
            && st.Overtaking != Colregs.Category.Indeterminate)
            return st.Overtaking;
        return CrossingOf(context, now);
    }

    /// <summary>The side of the crossing under way; Indeterminate for
    /// none.</summary>
    private Colregs.Category CrossingOf(string context, DateTime now) =>
        _crossings.TryGetValue(context, out var crossing) && Lasts(crossing.At, now)
            ? crossing.Side
            : Colregs.Category.Indeterminate;

    private static bool Lasts(DateTime at, DateTime now) => (now - at).Duration() <= StateExpiry;

    /// <inheritdoc/>
    public void Cleanup(IReadOnlyCollection<AisVessel> vessels)
    {
        if (_states.Count == 0 && _crossings.Count == 0) return;
        _live.Clear();
        foreach (var v in vessels) _live.Add(v.Context);
        foreach (var ctx in _states.Keys)
        {
            if (!_live.Contains(ctx)) _states.Remove(ctx);
        }
        foreach (var ctx in _crossings.Keys)
        {
            if (!_live.Contains(ctx)) _crossings.Remove(ctx);
        }
    }

    // Reused: the alarm rule and the chart's push both clean up.
    private readonly HashSet<string> _live = new(StringComparer.Ordinal);

    private void Forget(string context) => _states.Remove(context);
}
