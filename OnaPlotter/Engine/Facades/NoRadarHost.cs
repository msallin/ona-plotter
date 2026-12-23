using OnaPlotter.Services.Radar;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// A radar host that opens nothing: the radar of a GL chart wired without
/// its radar layer (<see cref="NoOpLayers"/>). It says why
/// (<see cref="Unavailable"/>), so
/// <see cref="RadarOverlayManager"/> keeps retrying as for a map that is not
/// ready, and shows the reason once per session in a toast and on the
/// radar's chip (NO OVERLAY) through its warning path, never as an error
/// that repeats.
/// </summary>
public sealed class NoRadarHost : IRadarOverlayHost
{
    /// <summary>The toast; the chip's tooltip says the same.</summary>
    public const string Message = RadarStreamChip.NoEngineTitle;

    /// <summary>Says <see cref="Message"/>.</summary>
    public NoRadarHost() : this(Message)
    {
    }

    private NoRadarHost(string? reason) => Unavailable = reason;

    /// <summary>No engine yet (or none any more): opens nothing and gives no
    /// reason, as a map that is not ready, so the manager retries quietly.</summary>
    public static NoRadarHost NotStarted { get; } = new((string?)null);

    /// <summary>An engine without radar: says <see cref="Message"/>.</summary>
    public static NoRadarHost NoEngine { get; } = new();

    public string? Unavailable { get; }

    /// <summary>Never raised: no overlay, no stream.</summary>
    public event Action<string, string>? SpokeStreamStateChanged { add { } remove { } }

    public Task<bool> StartOverlayAsync(RadarOverlayStartConfig cfg, CancellationToken ct = default) => NotOpened;

    public Task StopOverlayAsync(string radarId, CancellationToken ct = default) => Task.CompletedTask;

    public Task<bool> UpdateRangeAsync(string radarId, int range, CancellationToken ct = default) => NotOpened;

    private static readonly Task<bool> NotOpened = Task.FromResult(false);
}
