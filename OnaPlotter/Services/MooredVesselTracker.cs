using OnaPlotter.Models;

namespace OnaPlotter.Services;

/// <summary>
/// Tracks how long each AIS vessel has held near-zero speed AND honours
/// SignalK's <c>navigation.state</c> when published. Once the dwell
/// crosses <see cref="MooredHoldSeconds"/> - or the vessel publishes a
/// moored-class <c>navigation.state</c> - it's considered moored
/// (harbour tug, anchored fishing boat, ferry holding for a berth) and
/// alarm logic / harbour-mode filtering can skip it.
/// <para>
/// Trust order (decisive at the first hit):
///   1. <c>navigation.state == "moored" / "anchored" / "aground"</c>
///      - moored regardless of dwell (while SOG is plausibly stationary).
///   2. <c>navigation.state ==</c> any "underway" / "sailing" /
///      "motoring" / "fishing" / "drifting" - NOT moored regardless of
///      speed (lets a sailboat ghost in light wind without being tagged).
///   3. SOG &lt; 1 kn for &gt;= 60 s straight - the fallback heuristic
///      that handles the typical case where a vessel doesn't publish
///      <c>navigation.state</c> at all.
/// </para>
/// <para>
/// Callers must invoke <see cref="Cleanup"/> periodically with the set
/// of currently visible AIS contexts; otherwise vessels that drop out
/// of AIS range would accumulate entries forever.
/// </para>
/// </summary>
public sealed class MooredVesselTracker : IMooredVesselTracker
{
    /// <summary>Below this SOG (m/s, ~1 kn) a vessel is treated as
    /// stopped. The cutoff bands slow-drifting anchored boats,
    /// fishing vessels jogging on station, and ferries waiting for a
    /// berth - the classic false-positive CPA sources.</summary>
    public const double MooredSpeedThresholdMs = 0.514;

    /// <summary>Dwell required before a stopped vessel is considered
    /// moored. 60 s is tight enough that anchored neighbours stop
    /// chattering the CPA alarm quickly, loose enough that a vessel
    /// briefly slowing through a turn or for a bridge doesn't get
    /// silently exempted from the projection.</summary>
    public const int MooredHoldSeconds = 60;

    // navigation.state classification. AIS message type 1/2/3 broadcasts
    // a numeric nav-status code; SK servers map it to a string. Values
    // here are the lower-case forms that AisVessel.Apply normalises to.
    private static readonly HashSet<string> _mooredStates = new(StringComparer.Ordinal)
    {
        "moored", "anchored", "aground",
    };

    // States that mark a vessel unable to keep out of the way (Rule 18
    // order of precedence) or a fixed hazard. Collision logic must never
    // treat these as harmless parked traffic, whatever their speed or
    // dwell; see IsRestrictedOrAground.
    private static readonly HashSet<string> _restrictedStates = new(StringComparer.Ordinal)
    {
        "not under command", "aground",
        "restricted manoeuverability", "restricted maneuverability",
        "restricted manoeuvrability",
    };

    /// <summary>True for navigation states (lower-case, as normalised by
    /// <see cref="AisVessel.Apply"/>) that describe a vessel not under
    /// command, restricted in her ability to manoeuvre, or aground.
    /// These are the targets the helm most needs to keep clear of, so
    /// the CPA alarm never exempts them even when <see cref="IsMoored"/>
    /// says they are stationary.</summary>
    public static bool IsRestrictedOrAground(string? navigationState) =>
        navigationState is not null && _restrictedStates.Contains(navigationState);
    private static readonly HashSet<string> _underwayStates = new(StringComparer.Ordinal)
    {
        // The whole AIS-message-5 "Navigation Status" set that says
        // "I'm operating, not parked". Any of these bypasses the
        // SOG-dwell heuristic so a sailboat ghosting under 1 kn in
        // light wind isn't tagged moored after a minute.
        "sailing", "motoring", "fishing", "drifting",
        "under way", "under way using engine", "under way sailing",
        "restricted manoeuverability", "restricted maneuverability",
        "constrained by her draught", "engaged in fishing",
        "power-driven vessel towing astern", "power-driven vessel towing alongside",
    };

    private readonly Dictionary<string, DateTime> _lowSpeedSince = [];

    /// <summary>SOG ceiling (m/s) above which a self-reported "moored"
    /// navigation state is treated as a lie / stale and we fall through
    /// to the SOG-dwell heuristic. 2× <see cref="MooredSpeedThresholdMs"/>
    /// (~2 kn) is generous enough that a real moored boat swinging at
    /// anchor still passes, but blocks a 4 kn craft from claiming the
    /// CPA exemption by broadcasting <c>navigation.state = "moored"</c>.
    /// Without this gate the AIS-spoof flagged in code review let any
    /// transmitter exempt itself from the collision klaxon.</summary>
    public const double MooredNavStateMaxSogMs = MooredSpeedThresholdMs * 2.0;

    public bool IsMoored(AisVessel v, DateTime now)
    {
        // Authoritative SK signal trumps the heuristic when published,
        // but only when the reported SOG is plausibly stationary - see
        // MooredNavStateMaxSogMs.
        var navState = v.NavigationState;
        if (navState is not null)
        {
            if (_mooredStates.Contains(navState))
            {
                bool plausiblyStationary =
                    v.SpeedOverGround is null
                    || v.SpeedOverGround.Value <= MooredNavStateMaxSogMs;
                if (plausiblyStationary)
                {
                    // Reset the dwell ring so a re-classification back to
                    // underway via heuristic doesn't carry stale dwell data.
                    _lowSpeedSince.Remove(v.Context);
                    return true;
                }
                // Spoof / stale signal: fall through. The heuristic at
                // the bottom of this method will see SOG above the
                // moored-threshold and correctly return false.
            }
            else if (_underwayStates.Contains(navState))
            {
                _lowSpeedSince.Remove(v.Context);
                return false;
            }
            // Unknown nav state value - fall through to the heuristic.
        }

        string key = v.Context;
        bool slow = v.SpeedOverGround is not null && v.SpeedOverGround.Value < MooredSpeedThresholdMs;
        if (!slow)
        {
            _lowSpeedSince.Remove(key);
            return false;
        }
        // Single dict lookup via CollectionsMarshal: returns a ref to
        // the slot, with `exists` indicating whether the key was
        // already present. Saves a TryGetValue + indexer-set roundtrip
        // on the first-tick path. Pi 5 doesn't notice; tidier shape.
        ref var since = ref System.Runtime.InteropServices.CollectionsMarshal
            .GetValueRefOrAddDefault(_lowSpeedSince, key, out bool exists);
        if (!exists)
        {
            since = now;
            return false;
        }
        return (now - since).TotalSeconds >= MooredHoldSeconds;
    }

    public void Cleanup(IReadOnlyCollection<string> activeContexts)
    {
        if (_lowSpeedSince.Count == 0) return;
        _scratch.Clear();
        foreach (var k in _lowSpeedSince.Keys)
            if (!activeContexts.Contains(k)) _scratch.Add(k);
        RemoveScratch();
    }

    public void Cleanup(IEnumerable<AisVessel> activeVessels)
    {
        // Hot-path overload: most ticks have no tracked dwellers, so we
        // can skip the HashSet build entirely. Only when something is
        // tracked do we materialise a context set to do O(1) lookups.
        if (_lowSpeedSince.Count == 0) return;
        // Runs at 1 Hz (CPA rule) and per AIS push (harbour filter) in
        // exactly the marinas with 200+ targets: reuse the set.
        var active = _activeScratch;
        active.Clear();
        try
        {
            foreach (var v in activeVessels) active.Add(v.Context);
        }
        catch (Exception ex)
        {
            // The enumeration tore - rare, but possible if the
            // upstream collection gets mutated mid-walk (Concurrent-
            // Dictionary throws "collection was modified" in that
            // case) or if a future caller hands us a custom
            // IEnumerable whose enumerator faults. A partial `active`
            // set would make the cleanup drop EVERY tracked
            // vessel that wasn't enumerated yet - an over-cleanup
            // that re-starts the SOG-dwell ring on a vessel that
            // genuinely is still moored. Abandon this tick's cleanup
            // and try again next tick; the tracker state is left
            // consistent.
            Console.WriteLine($"[moored] Cleanup enumeration faulted, skipping tick: {ex.GetType().Name}: {ex.Message}");
            return;
        }
        _scratch.Clear();
        foreach (var k in _lowSpeedSince.Keys)
            if (!active.Contains(k)) _scratch.Add(k);
        active.Clear();
        RemoveScratch();
    }

    // Reused across Cleanup calls (single-threaded like the rest of the
    // tracker): the active-context set and the keys to drop. The
    // steady-state "no churn" path stays allocation-free.
    private readonly HashSet<string> _activeScratch = new(StringComparer.Ordinal);
    private readonly List<string> _scratch = [];

    private void RemoveScratch()
    {
        foreach (var k in _scratch) _lowSpeedSince.Remove(k);
        _scratch.Clear();
    }

    /// <summary>Visible for tests.</summary>
    public int TrackedCount => _lowSpeedSince.Count;
}
