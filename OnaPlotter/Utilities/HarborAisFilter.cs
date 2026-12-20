using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Utilities;

/// <summary>
/// Pure, side-effect-light helper for the Harbor-mode AIS filter. Kept
/// out of <c>Map.razor.PushAisTargets</c> so the moored-filter contract
/// is unit-testable without bUnit + JS interop; Map.razor delegates the
/// filtering decision and stays focused on the JS-payload assembly.
/// <para>Hiding is all the moored classification does here. Outside
/// Harbor mode a moored hull is still judged for CPA, on harbour limits
/// (<see cref="CpaLimitSelector"/>), never exempted.</para>
/// </summary>
public static class HarborAisFilter
{
    /// <summary>
    /// Returns the subset of vessels that should be rendered on the
    /// chart and pushed to the JS layer.
    /// <para>
    /// When <paramref name="harbor"/> is false, every vessel with a
    /// known position passes through.
    /// </para>
    /// <para>
    /// When <paramref name="harbor"/> is true:
    /// <list type="bullet">
    ///   <item><description>The tracker's <see cref="IMooredVesselTracker.Cleanup"/>
    ///   is called so dwell rings for vanished vessels don't leak
    ///   memory across long sessions.</description></item>
    ///   <item><description>Vessels classified moored (per the
    ///   tracker's nav.state + dwell rules) are dropped, except a
    ///   distress beacon (<see cref="AisSart.IsDistressBeacon"/>: a
    ///   drifting SART reads as moored, and its position is the rescue)
    ///   and what <paramref name="alwaysShow"/> keeps.</description></item>
    /// </list>
    /// </para>
    /// </summary>
    /// <param name="alwaysShow">Vessels kept even when moored: a boat the
    /// banner is alarming on must stay on the chart. Null keeps none.</param>
    public static IReadOnlyList<AisVessel> Apply(
        IReadOnlyCollection<AisVessel> vessels,
        IMooredVesselTracker tracker,
        bool harbor,
        DateTime now,
        Func<AisVessel, bool>? alwaysShow = null)
    {
        if (!harbor)
        {
            // Steady-state path: harbor mode is OFF on every tick the
            // helm isn't actively entering / leaving a marina. The
            // producer in production is AisStore.GetVessels(), which
            // already filters null-position vessels and returns an
            // AisVessel[]. When that invariant holds we can fast-return
            // the array as-is, avoiding a per-tick List<>(N) + copy
            // that would dominate this method's allocation cost on a
            // 200-vessel push.
            //
            // The null-position drop contract is preserved for
            // collections that DO contain nulls (test fixtures that
            // pass raw `new[] { ... }` literals): we scan once, and
            // if a null is found we fall through to the slow allocate
            // path to drop it. Producer-clean arrays (the only case
            // that matters in production) get the zero-alloc path.
            if (vessels is AisVessel[] arr)
            {
                bool allClean = true;
                for (int i = 0; i < arr.Length; i++)
                {
                    var v = arr[i];
                    if (v.Latitude is null || v.Longitude is null)
                    {
                        allClean = false;
                        break;
                    }
                }
                if (allClean) return arr;
            }
            var keptOff = new List<AisVessel>(vessels.Count);
            foreach (var v in vessels)
            {
                if (v.Latitude is null || v.Longitude is null) continue;
                keptOff.Add(v);
            }
            return keptOff;
        }

        // Harbor mode ON: cleanup + drop moored.
        // Vessels-collection overload skips the HashSet build when
        // nothing is tracked, which is most ticks.
        tracker.Cleanup(vessels);

        var kept = new List<AisVessel>(vessels.Count);
        foreach (var v in vessels)
        {
            // Position is the bedrock prerequisite - a vessel with
            // null lat / lon can't render on the chart regardless of
            // harbor mode. Mirror what Map.razor was doing inline.
            if (v.Latitude is null || v.Longitude is null) continue;
            if (tracker.IsMoored(v, now)
                && !AisSart.IsDistressBeacon(v.Mmsi, v.Context)
                && alwaysShow?.Invoke(v) != true) continue;
            kept.Add(v);
        }
        return kept;
    }
}
