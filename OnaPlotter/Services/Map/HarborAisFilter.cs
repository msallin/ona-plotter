using OnaPlotter.Models;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The Harbour-mode filter of the chart's targets, kept out of
/// <see cref="AisLayerController"/> so the moored rule is testable by itself.
/// <para>Hiding is all the moored classification does here. Outside
/// Harbour mode a moored hull is still judged for CPA, on harbour limits
/// (<see cref="Utilities.CpaLimitSelector"/>), never exempted.</para>
/// </summary>
public static class HarborAisFilter
{
    /// <summary>
    /// The vessels to show on the chart: all of them outside Harbour mode.
    /// In it, those the tracker classifies as moored are dropped, except a
    /// distress beacon (<see cref="AisVessel.IsDistressBeacon"/>: a drifting
    /// SART reads as moored, and its position is the rescue) and what
    /// <paramref name="alwaysShow"/> keeps. The tracker forgets the vessels
    /// that are gone, so a long session does not grow it.
    /// </summary>
    /// <param name="vessels">Vessels with a position
    /// (<see cref="AisStore.GetVessels"/>).</param>
    /// <param name="alwaysShow">Vessels kept even when moored: a boat the
    /// banner is alarming on must stay on the chart. Null keeps none.</param>
    public static IReadOnlyList<AisVessel> Apply(
        AisVessel[] vessels,
        IMooredVesselTracker tracker,
        bool harbor,
        DateTime now,
        Func<AisVessel, bool>? alwaysShow = null)
    {
        if (!harbor) return vessels;

        tracker.Cleanup(vessels);

        var kept = new List<AisVessel>(vessels.Length);
        foreach (var v in vessels)
        {
            if (tracker.IsMoored(v, now)
                && !v.IsDistressBeacon
                && alwaysShow?.Invoke(v) != true) continue;
            kept.Add(v);
        }
        return kept;
    }
}
