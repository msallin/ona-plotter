using OnaPlotter.Engine.Radar;
using OnaPlotter.Models;

namespace OnaPlotter.Services.Radar;

/// <summary>
/// The chart engine's radar overlays, as
/// <see cref="RadarOverlayManager"/> drives them: one per radar, each fed
/// by its spoke stream. Errors are reported back via the throw / no-throw
/// contract in each method's docs so the manager can decide whether to
/// toast or swallow.
/// </summary>
public interface IRadarOverlayHost
{
    /// <summary>Open the overlay and the spoke stream for one radar. True
    /// when the overlay was created or is already active; false when nothing
    /// could be opened yet (no engine attached, the map not ready, the page
    /// going away), so the manager does not count it as running and retries
    /// on its next pass. Throws <see cref="RadarOverlayException"/> on a
    /// failure so the manager can surface the message to the helm.</summary>
    Task<bool> StartOverlayAsync(RadarOverlayStartConfig cfg, CancellationToken ct = default);

    /// <summary>Tear down the overlay for one radar. Errors are
    /// swallowed - teardown is best-effort and should never block a
    /// UI flow (the user already moved on).</summary>
    Task StopOverlayAsync(string radarId, CancellationToken ct = default);

    /// <summary>Push a new range value to an active overlay. True when
    /// the overlay took it; false when it could not be delivered, so the
    /// manager pushes it again on its next pass. Never throws.</summary>
    Task<bool> UpdateRangeAsync(string radarId, int range, CancellationToken ct = default);

    /// <summary>Push where the radar's antenna sits from the GPS to an
    /// active overlay; delivery as <see cref="UpdateRangeAsync"/>.</summary>
    Task<bool> UpdateAntennaOffsetAsync(string radarId, RadarAntennaOffset offset, CancellationToken ct = default);

    /// <summary>Raised when an overlay's spoke stream changes state:
    /// (radarId, state).</summary>
    event Action<string, RadarStreamState>? SpokeStreamStateChanged;
}

/// <summary>What the engine needs to start one radar's overlay.</summary>
public sealed record RadarOverlayStartConfig(
    string RadarId,
    string SpokeDataUrl,
    int SpokesPerRevolution,
    int MaxSpokeLength,
    int Range,
    RadarLegend? Legend,
    double Opacity,
    /// <summary>Helm opt-in: trust the wire spoke's <c>bearing</c> field
    /// as true-north-referenced. Default false: mayara fills bearing
    /// from the radar's own heading input when one is wired, which may
    /// be magnetic.</summary>
    bool UseWireBearing = false,
    /// <summary>The radar sends fewer spokes per revolution than
    /// <see cref="SpokesPerRevolution"/> (capabilities
    /// <c>hasSparseSpokes</c>, e.g. Furuno); the overlay fills the gap
    /// between consecutive spokes.</summary>
    bool HasSparseSpokes = false,
    /// <summary>Helm setting "Hide weak radar returns": the overlay
    /// leaves normal returns below the legend's <c>mediumReturn</c>
    /// transparent.</summary>
    bool ClutterFilter = false,
    /// <summary>Where the antenna sits from the GPS: the picture is centred
    /// there, not on the own fix.</summary>
    RadarAntennaOffset AntennaOffset = default);

/// <summary>Surfaced to the manager when starting an overlay fails;
/// the manager translates this to a user-visible toast.</summary>
public sealed class RadarOverlayException(string message, Exception? inner = null)
    : Exception(message, inner);
