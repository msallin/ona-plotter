using OnaPlotter.Engine.Radar;
using OnaPlotter.Models;

namespace OnaPlotter.Services.Radar;

/// <summary>
/// Abstraction over the JS-side radar overlay (canvas + WebSocket
/// driver) that <see cref="RadarOverlayManager"/> talks to. Pulled
/// out of the manager so the orchestration loop can be tested
/// without bUnit, IJSRuntime, or a real browser - a fake host
/// captures the calls instead.
///
/// The production implementation (<see cref="JsRadarOverlayHost"/>)
/// wraps the loaded radar JS module. Errors are reported back via
/// the throw / no-throw contract in each method's docs so the
/// manager can decide whether to toast or swallow.
/// </summary>
public interface IRadarOverlayHost
{
    /// <summary>Open the overlay canvas and spoke WebSocket for one
    /// radar. True when the overlay was created or is already active;
    /// false when nothing could be opened yet (no JS module wired, the
    /// map not ready, the page going away), so the manager does not
    /// count it as running and retries on its next pass. Throws
    /// <see cref="RadarOverlayException"/> on a JS failure so the
    /// manager can surface the message to the helm.</summary>
    Task<bool> StartOverlayAsync(RadarOverlayStartConfig cfg, CancellationToken ct = default);

    /// <summary>Tear down the overlay for one radar. Errors are
    /// swallowed - teardown is best-effort and should never block a
    /// UI flow (the user already moved on).</summary>
    Task StopOverlayAsync(string radarId, CancellationToken ct = default);

    /// <summary>Push a new range value to an active overlay. True when
    /// the JS layer took it; false when it could not be delivered (no
    /// module, JS gone), so the manager pushes it again on its next
    /// pass. Never throws for a JS failure.</summary>
    Task<bool> UpdateRangeAsync(string radarId, int range, CancellationToken ct = default);

    /// <summary>Why this host can open no overlay at all (a chart engine
    /// that has no radar yet), or null for a host that can. While it is
    /// set, a start reports false as when the map is not ready, so the
    /// manager keeps retrying; the manager also toasts the reason once
    /// and shows it as the radar's chip
    /// (<see cref="RadarStreamChip.NoEngineState"/>).</summary>
    string? Unavailable { get; }

    /// <summary>Raised when an overlay's spoke stream changes state:
    /// (radarId, state) with state one of <see cref="SpokeStreamState"/>'s
    /// values. Reported by the JS layer.</summary>
    event Action<string, string>? SpokeStreamStateChanged;
}

/// <summary>Configuration handed to the JS layer when starting an
/// overlay. JSON-shape matches the JS module's <c>startRadarOverlay</c>
/// argument; named record so callers don't drift from the contract.</summary>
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
    /// <c>hasSparseSpokes</c>, e.g. Furuno); the JS layer fills the gap
    /// between consecutive spokes.</summary>
    bool HasSparseSpokes = false,
    /// <summary>Helm setting "Hide weak radar returns": the JS layer
    /// leaves normal returns below the legend's <c>mediumReturn</c>
    /// transparent.</summary>
    bool ClutterFilter = false);

/// <summary>Surfaced to the manager when starting an overlay fails;
/// the manager translates this to a user-visible toast.</summary>
public sealed class RadarOverlayException(string message, Exception? inner = null)
    : Exception(message, inner);
