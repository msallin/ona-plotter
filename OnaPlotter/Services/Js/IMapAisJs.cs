using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Js;

/// <summary>
/// The chart's AIS / AtoN / harbor-mode surface. Groups the per-tick AIS push, the AtoN snapshot push, the
/// own-MMSI seed, the AtoN visibility toggle, and the harbor-mode
/// name switch into one feature contract.
/// </summary>
public interface IMapAisJs
{
    /// <summary>Push an AIS update (full snapshot or versioned delta,
    /// see <see cref="AisUpdatePayload"/>).
    /// Returns false when the renderer refused it (it doesn't hold the
    /// delta's base, or it deferred the update mid-drag), in which case
    /// the caller must resend a full snapshot.</summary>
    Task<bool> UpdateAisTargetsAsync(AisUpdatePayload update);

    /// <summary>Push the current AtoN snapshot. The chart renders
    /// each entry as a static buoy / beacon symbol; static enough not
    /// to need a tick timer.</summary>
    Task SetAtonsAsync(OnaPlotter.Services.Map.AtonPayload[] atons);

    /// <summary>Toggle visibility of the AtoN layer without dropping
    /// the marker state, so flipping back doesn't have to refetch.</summary>
    Task SetAtonsVisibleAsync(bool visible);

    /// <summary>Toggle AIS vessel name labels (per-target tooltips).
    /// Disabling tears down all existing labels + suppresses creation
    /// on subsequent ticks. Harbor mode independently suppresses
    /// labels; the chart treats this flag as the persistent helm
    /// preference and harbor mode as the transient declutter, taking
    /// the AND of both.</summary>
    Task SetAisLabelsVisibleAsync(bool visible);

    /// <summary>Hand the chart the own-vessel MMSI once the SignalK
    /// hello resolves it. Used by the own boat's popup to fetch the
    /// country flag from the same endpoint AIS markers do.</summary>
    Task SetOwnMmsiAsync(string mmsi);

    /// <summary>Hand the chart the own-vessel VHF callsign when
    /// the SignalK feed delivers communication.callsignVhf on self.
    /// Surfaces in the ownship chart popup so the helm can read
    /// MMSI + callsign onto the VHF mic during distress comms
    /// without leaving the chart.</summary>
    Task SetOwnCallsignAsync(string callsign);

    /// <summary>Hides the name labels that yield to the declutter while
    /// Harbor mode is on (on the C# engine the AtoN and marine POI names
    /// too); labels that always show stay. Moored vessels and the local CPA
    /// band are left out of <see cref="UpdateAisTargetsAsync"/>'s payload,
    /// not by this call.</summary>
    Task SetHarborModeAsync(bool enabled);

    /// <summary>Pan to the AIS marker for the given vessel context and
    /// open its popup. Returns false when the marker isn't on the map
    /// (vessel aged out, AIS filter hid it, etc.) so the caller can
    /// surface a "vessel no longer on the chart" toast.</summary>
    Task<bool> FocusVesselAsync(string context);

}
