using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// The COLREGS category and own duty in the encounter with one target. The
/// banner, the popup and the vessel list all ask here, so they name the same
/// duty for the same boat.
/// </summary>
internal static class EncounterColregs
{
    /// <summary>The classification, or null when there is none to name: own
    /// ship or the target lacks a position, course or speed, own fix or motion is
    /// lost, own ship counts as stopped or lies at anchor, the target is
    /// stopped, moored, at anchor or aground, or no rule fits.</summary>
    /// <param name="evaluator">Knows the encounter under way. Where nothing
    /// judges the target (Harbour mode, the CPA alarm switched off), or it sees
    /// no risk in it, the geometry of the moment stands.</param>
    /// <param name="own">Own ship.</param>
    /// <param name="settings">The helm's settings, for the own vessel type.</param>
    /// <param name="target">The target.</param>
    /// <param name="at">Where the target is at <paramref name="now"/>
    /// (dead-reckoned).</param>
    /// <param name="now">The instant.</param>
    public static Colregs.Result? Of(ICpaThreatEvaluator evaluator, NavigationData own, IAppSettings settings,
        AisVessel target, AisDeadReckoning.Position at, DateTime now)
    {
        // The last fix stays readable: a duty would rest on where the boat was.
        if (own.IsFixOrMotionLost) return null;
        // AIS courses are true, so the own course must be too: no duty is
        // named from an uncorrected magnetic one.
        if (own.CourseOverGroundTrueStrictLastKnown is not { } ownCog
            || target.CourseOverGround is not { } targetCog
            || target.SpeedOverGround is not { } targetSog)
            return null;
        // Stopped as the CPA judges it: at an armed anchor the boat sheers
        // about faster than a stopped one.
        if (CpaOwnState.From(own, settings.CpaZoneSet)?.Snap is not { SogMs: >= Cpa.StationaryMs } boat)
            return null;

        var state = NavigationStates.ClassOf(target.NavigationState);
        if (MooredVesselTracker.ReportsAtRest(state, targetSog)) return null;

        var result = Colregs.Classify(
            boat.Lat, boat.Lon, ownCog, boat.SogMs,
            at.Latitude, at.Longitude, targetCog, targetSog,
            settings.OwnVesselType,
            TypeOf(target, state),
            StatusOf(state),
            evaluator.EncounterOf(target.Context, now));
        return result.Category == Colregs.Category.Indeterminate ? null : result;
    }

    // The state "motoring" doesn't undo the type "sailing": many never change
    // the state they once set.
    private static Colregs.VesselType TypeOf(AisVessel target, NavigationStateClass state) =>
        state == NavigationStateClass.Sailing
            ? Colregs.VesselType.Sail
            : Colregs.FromAisShipType(target.ShipType);

    // By the reported state only: a boat of the type "fishing" that isn't
    // fishing has no priority.
    private static Colregs.TargetStatus StatusOf(NavigationStateClass state) => state switch
    {
        NavigationStateClass.Restricted or NavigationStateClass.Fishing => Colregs.TargetStatus.KeepClearOf,
        NavigationStateClass.ConstrainedByDraft => Colregs.TargetStatus.ConstrainedByDraft,
        NavigationStateClass.Unknown or NavigationStateClass.AtRest or NavigationStateClass.Aground
            or NavigationStateClass.Sailing or NavigationStateClass.UnderWay => Colregs.TargetStatus.Ordinary,
    };
}
