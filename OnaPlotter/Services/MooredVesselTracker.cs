using System.Runtime.InteropServices;
using OnaPlotter.Models;

namespace OnaPlotter.Services;

/// <summary>
/// Tells which AIS vessels are moored. A moored vessel is judged for CPA on
/// harbour limits, never exempted from it, and Harbour mode hides it.
/// <para>
/// The first that applies decides:
/// <list type="number">
/// <item>The vessel reports itself at rest (<see cref="ReportsAtRest"/>):
/// moored.</item>
/// <item>It reports a state of a vessel under way or restricted
/// (<see cref="NavigationStates"/>): not moored, however slow. A sailboat
/// ghosting in light wind isn't, nor is a drifting vessel not under
/// command.</item>
/// <item>Its speed: under <see cref="MooredSpeedThresholdMs"/> for
/// <see cref="MooredHoldSeconds"/>. Most small boats report no state.</item>
/// </list>
/// </para>
/// </summary>
public sealed class MooredVesselTracker : IMooredVesselTracker
{
    /// <summary>Below this SOG (m/s, ~1 kn) a vessel may be moored: a hull
    /// swinging at anchor, a ferry waiting for its berth.</summary>
    public const double MooredSpeedThresholdMs = 0.514;

    /// <summary>How long a vessel stays under
    /// <see cref="MooredSpeedThresholdMs"/> before it counts as moored: long
    /// enough that one that slows for a bridge or through a turn doesn't.</summary>
    public const int MooredHoldSeconds = 60;

    /// <summary>Above this SOG (m/s, ~2 kn) a vessel that reports itself at
    /// rest is under way: many forget to change the state after they leave.
    /// Twice the moored threshold, so a hull that sheers about its anchor is
    /// still believed.</summary>
    public const double MooredNavStateMaxSogMs = MooredSpeedThresholdMs * 2.0;

    private readonly Dictionary<string, DateTime> _lowSpeedSince = new(StringComparer.Ordinal);

    // Reused: the CPA rule cleans up every second, the harbour filter at every push.
    private readonly HashSet<string> _live = new(StringComparer.Ordinal);

    /// <summary>Visible for tests.</summary>
    public int TrackedCount => _lowSpeedSince.Count;

    /// <summary>Whether a vessel reports itself moored, anchored or aground,
    /// and its speed doesn't contradict it
    /// (<see cref="MooredNavStateMaxSogMs"/>).</summary>
    public static bool ReportsAtRest(NavigationStateClass state, double? sogMs)
        => state is NavigationStateClass.AtRest or NavigationStateClass.Aground
            && sogMs is null or <= MooredNavStateMaxSogMs;

    /// <inheritdoc/>
    public bool IsMoored(AisVessel v, DateTime now)
    {
        var state = NavigationStates.ClassOf(v.NavigationState);
        if (ReportsAtRest(state, v.SpeedOverGround))
        {
            _lowSpeedSince.Remove(v.Context);
            return true;
        }
        // A state at rest that the speed contradicts comes this far too; that
        // speed is above the threshold.
        if (state != NavigationStateClass.Unknown || v.SpeedOverGround is not < MooredSpeedThresholdMs)
        {
            _lowSpeedSince.Remove(v.Context);
            return false;
        }
        ref var since = ref CollectionsMarshal.GetValueRefOrAddDefault(_lowSpeedSince, v.Context, out bool tracked);
        if (!tracked) since = now;
        return (now - since).TotalSeconds >= MooredHoldSeconds;
    }

    /// <inheritdoc/>
    public void Cleanup(IReadOnlyCollection<AisVessel> vessels)
    {
        if (_lowSpeedSince.Count == 0) return;
        _live.Clear();
        foreach (var v in vessels) _live.Add(v.Context);
        foreach (var context in _lowSpeedSince.Keys)
        {
            if (!_live.Contains(context)) _lowSpeedSince.Remove(context);
        }
    }
}
